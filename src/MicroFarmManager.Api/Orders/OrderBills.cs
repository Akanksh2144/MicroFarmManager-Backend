using System.Security.Cryptography;
using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Infrastructure.Persistence;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Orders;

/// <summary>Who a bill is for when a business buys: its name and its GST number.</summary>
internal sealed record BillBuyerBusiness(string Name, string GstNumber);

/// <summary>An order's bill, or one it had.</summary>
internal sealed record GivenBill(
    Guid Id,
    string Number,
    string BillType,
    DateOnly Date,
    decimal Total,
    string Code,
    bool IsCancelled,
    DateTimeOffset? CancelledAt,
    string? CancelReason,
    string? CancelledBy,
    BillTo To,
    decimal RoundedOff,
    decimal Gst,
    decimal Credited)
{
    /// <summary>What its credit notes left of it.</summary>
    public decimal Left => Total - Credited;

    /// <summary>They took off all of it, so the order can have a new bill.</summary>
    public bool IsCredited => Credited > 0m && Left == 0m;
}

/// <summary>Who is on a bill, and where the parcel goes.</summary>
/// <param name="StateCode">The two digits GST has for the state.</param>
internal sealed record BillTo(
    string Name, string? GstNumber, string Line1, string? Line2, string City, string? State, string PostalCode, string? StateCode);

/// <summary>Everything a bill for an order needs, as it is now.</summary>
internal sealed record OrderForBill(
    Guid Id,
    Guid OrganizationId,
    Guid FacilityId,
    Guid CustomerId,
    Guid? CustomerLocationId,
    SalesOrderStatus Status,
    bool IsFarm,
    bool IsCounterSale,
    bool IsFromShop,
    bool IsSubscription,
    string Currency,
    decimal Worth,
    string Country,
    BillTo To,
    BillBuyerBusiness? KnownBusiness,
    bool BillsShopOrders,
    string? GstType,
    string? GstNumber,
    BillSeller Seller,
    string? HomeStateCode,
    DateOnly Today,
    IReadOnlyList<BillableLine> Lines,
    IReadOnlyList<GivenBill> Bills,
    IReadOnlyList<GivenNote> Notes)
{
    public GivenBill? Live => Bills.FirstOrDefault(b => b is { IsCancelled: false, IsCredited: false });

    /// <summary>What the customer pays for it. A cancelled order is worth nothing, even when the brand keeps some of the money.</summary>
    public decimal Price => Status == SalesOrderStatus.Cancelled ? 0m : Worth;

    public bool IsUnsent => Status is SalesOrderStatus.Confirmed or SalesOrderStatus.InPreparation or SalesOrderStatus.Packed;

    public bool IsPackedOrLater => Status is SalesOrderStatus.Packed or SalesOrderStatus.OutForDelivery or SalesOrderStatus.Delivered;

    /// <summary>
    /// Whether a bill can still be cancelled. Someone may have reported last month's already, and one with a credit note
    /// has to stay for the note. Those get a credit note for what's left.
    /// </summary>
    public bool CanCancel(GivenBill bill) => !IsCounterSale && bill.Credited == 0m && (bill.Date.Year, bill.Date.Month) == (Today.Year, Today.Month);

    /// <summary>
    /// Whether we give this order its bill. A farm has invoices instead, a counter gives its own bills, and so may a shop.
    /// The boxes of a subscription were paid for with it, and have no prices.
    /// </summary>
    public bool MakesBills => this is { IsFarm: false, IsCounterSale: false, IsSubscription: false } && (!IsFromShop || BillsShopOrders);

    /// <summary>Everything on it was refunded, so there's nothing to bill.</summary>
    public bool IsEmpty => Worth <= 0m && (Lines.Any(l => l.Refunded > 0) || Bills.Any(b => b.IsCredited));
}

/// <summary>Why an order can't have its bill yet.</summary>
/// <param name="Items">The items it's about. Empty when it's about the order or the brand.</param>
public sealed record OrderBillProblem(string Code, IReadOnlyList<OrderBillProblemItem> Items);

/// <param name="ProductGroupId">The product to open. Null when the item isn't one of the brand's products.</param>
public sealed record OrderBillProblemItem(Guid? ProductGroupId, string Name);

/// <summary>What happened to an order's bill when the order moved on.</summary>
/// <param name="Number">Null when there's no bill yet.</param>
/// <param name="Code">The part of its web address that can't be guessed.</param>
/// <param name="IsWaiting">It can't be made until something is filled in.</param>
public sealed record OrderBillNote(string? Number, string? Code, bool IsWaiting)
{
    /// <summary>What came off it just now.</summary>
    public IReadOnlyList<CreditNoteMade> CreditNotes { get; init; } = [];
}

/// <summary>The codes of <see cref="OrderBillProblem"/>.</summary>
internal static class BillProblems
{
    /// <summary>The brand hasn't said whether it's registered for GST.</summary>
    public const string GstType = "gst_type";
    public const string GstNumber = "gst_number";
    public const string SellerAddress = "seller_address";

    /// <summary>Nobody can tell which state the parcel goes to, and that decides the GST.</summary>
    public const string State = "state";

    /// <summary>It goes to another country, which needs another kind of bill.</summary>
    public const string Abroad = "abroad";

    /// <summary>Nobody has said what GST some of its products have.</summary>
    public const string TaxRate = "tax_rate";

    /// <summary>A business needs the HSN code of each item to claim its GST.</summary>
    public const string Hsn = "hsn";

    /// <summary>GST was added on top of a price, and the brand can't charge it any more.</summary>
    public const string ChargedGst = "charged_gst";

    private const int ShortestHsn = 4;

    /// <summary>What the brand itself has to fill in. Each keeps every order waiting.</summary>
    public static readonly string[] OfBrand = [GstType, GstNumber, SellerAddress];

    public static bool IsOfBrand(string code) => OfBrand.Contains(code);

    public static IReadOnlyList<OrderBillProblem> Of(OrderForBill order, RatedOrder rated)
    {
        if (order.GstType is not { } gstType)
        {
            return [new(GstType, [])];
        }

        var problems = new List<OrderBillProblem>();
        void Add(string code, IEnumerable<BillableLine>? lines = null) => problems.Add(new(
            code, [.. (lines ?? []).Select(l => new OrderBillProblemItem(l.ProductGroupId, l.Name.Trim())).Distinct()]));

        var registered = gstType == GstTypes.Registered;
        if (gstType != GstTypes.Unregistered && order.GstNumber is null)
        {
            Add(GstNumber);
        }

        if (order.Seller is { Line1: "" } or { City: "" } or { PostalCode: "" })
        {
            Add(SellerAddress);
        }

        if (order.Country != "IN")
        {
            Add(Abroad);
        }
        else if (registered && order.To.StateCode is null)
        {
            Add(State);
        }

        var sold = rated.Goods.Where(l => l is { Left: > 0, IsNote: false }).ToList();
        if (registered && sold.Where(l => l is { NeedsRate: true, TaxRatePercent: 0m }).ToList() is { Count: > 0 } unrated)
        {
            Add(TaxRate, unrated);
        }

        if (registered && order.To.GstNumber is not null && sold.Where(l => (l.Hsn?.Trim().Length ?? 0) < ShortestHsn).ToList() is { Count: > 0 } withoutHsn)
        {
            Add(Hsn, withoutHsn);
        }

        if (!registered && sold.Where(l => l.TaxRatePercent > 0m).ToList() is { Count: > 0 } charged)
        {
            Add(ChargedGst, charged);
        }

        return problems;
    }
}

/// <summary>
/// The bill of an order that wasn't sold at a counter. It's made by itself when the order is packed, right after that is
/// saved, so nobody's packing ever waits for it or fails because of it. A bill never changes: when what's on it does, it's
/// cancelled, keeps its number, and a new one is made. Once it can't be cancelled any more, a credit note takes it off.
/// </summary>
internal static class OrderBills
{
    public const string ItemsChanged = "Items changed";
    public const string ItemsRefunded = "Items refunded";
    public const string DetailsChanged = "Customer details changed";

    private const string CodeAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
    private const int CodeLength = 22;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Makes sure an order has the right bill after something happened to it: makes the missing one, replaces one that no
    /// longer fits while nothing was sent, and makes a credit note for what came off after that. It never throws, because
    /// what happened to the order is already saved. Null when the order has no bills of ours, or when it didn't work; the
    /// order's page then offers to make it.
    /// </summary>
    /// <param name="reason">Why a bill that no longer fits is cancelled.</param>
    /// <param name="itemsChanged">What's on the order changed, even if it still costs the same.</param>
    public static async Task<OrderBillNote?> FollowAsync(
        NpgsqlDataSource dataSource, ILogger log, Guid organizationId, Guid orderId, Guid? userId, string reason = DetailsChanged, bool itemsChanged = false)
    {
        OrderBillNote? note = null;
        try
        {
            var saved = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (connection, transaction) =>
            {
                note = await LoadAsync(connection, transaction, organizationId, orderId, CancellationToken.None) is { } order
                    ? await FollowAsync(connection, transaction, order, reason, itemsChanged, CancellationToken.None)
                    : null;
                return Results.Ok();
            }, CancellationToken.None);
            if (EndpointHelpers.IsSuccess(saved))
            {
                return note;
            }

            log.LogError("Couldn't make the bill of order {OrderId}.", orderId);
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
        {
            log.LogError(exception, "Couldn't make the bill of order {OrderId}.", orderId);
        }

        return null;
    }

    /// <summary>The same, in a transaction that holds the order.</summary>
    public static async Task<OrderBillNote?> FollowAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, OrderForBill order, string reason, bool itemsChanged, CancellationToken cancellationToken)
    {
        IReadOnlyList<CreditNoteMade> notes = [];
        if (order.Live is { } live)
        {
            // Nothing else may take its place once it was sent, or at a counter.
            var hasToStay = !order.IsUnsent || order.IsCounterSale;
            var fits = live.Left == order.Price && (hasToStay || (live.To == order.To && !(itemsChanged && order.CanCancel(live))));
            if (!fits && !hasToStay && (order.CanCancel(live) || live.To != order.To || live.Left < order.Price))
            {
                notes = await LetGoAsync(connection, transaction, order, live, reason, cancellationToken);
            }
            else
            {
                if (live.Left > order.Price)
                {
                    var why = order.Status == SalesOrderStatus.Cancelled ? CreditNotes.OrderCancelled : reason;
                    notes = await CreditNotes.MakeAsync(connection, transaction, order, live, live.Left - order.Price, why, cancellationToken);
                }

                return new OrderBillNote(live.Number, live.Code, IsWaiting: false) { CreditNotes = notes };
            }
        }

        if (!order.MakesBills || !order.IsPackedOrLater || order.IsEmpty)
        {
            return notes.Count == 0 ? null : new OrderBillNote(null, null, IsWaiting: false) { CreditNotes = notes };
        }

        var (bill, _) = await MakeAsync(connection, transaction, order, today: false, cancellationToken);
        return new OrderBillNote(bill?.Number, bill?.Code, IsWaiting: bill is null) { CreditNotes = notes };
    }

    /// <summary>What keeps the order from having its bill now. Empty when nothing does.</summary>
    public static IReadOnlyList<OrderBillProblem> ProblemsOf(OrderForBill order) => BillProblems.Of(order, Rate(order, today: false));

    private static RatedOrder Rate(OrderForBill order, bool today) => BillMath.Rate(order.GstType ?? GstTypes.Unregistered, order.Lines, today);

    /// <summary>
    /// Takes a bill that no longer fits off its order, so it can have a new one. It's cancelled when that's still possible.
    /// Otherwise a credit note takes off what's left of it. The caller holds the order.
    /// </summary>
    public static async Task<IReadOnlyList<CreditNoteMade>> LetGoAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, OrderForBill order, GivenBill bill, string reason, CancellationToken cancellationToken)
    {
        if (!order.CanCancel(bill))
        {
            return [await CreditNotes.TakeOffAsync(connection, transaction, order, bill, reason, cancellationToken)];
        }

        await using var cancel = EndpointHelpers.Sql(connection, transaction, "select private.cancel_order_bill(@org_id, @id, @reason)");
        cancel.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, order.OrganizationId)
            .AddTyped("id", NpgsqlDbType.Uuid, order.Id)
            .AddTyped("reason", NpgsqlDbType.Text, reason);
        await cancel.ExecuteScalarAsync(cancellationToken);
        return [];
    }

    /// <summary>
    /// Makes the bill of an order that has none. The caller holds the order. Returns what's missing when it can't, and
    /// then no number is used.
    /// </summary>
    /// <param name="today">Use the GST rates the products have today, for a new bill after a wrong one.</param>
    public static async Task<(OrderBillNote? Bill, IReadOnlyList<OrderBillProblem> Problems)> MakeAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, OrderForBill order, bool today, CancellationToken cancellationToken)
    {
        var rated = Rate(order, today);
        if (BillProblems.Of(order, rated) is { Count: > 0 } problems)
        {
            return (null, problems);
        }

        if (rated.Changed)
        {
            await SaveGstAsync(connection, transaction, order, rated, cancellationToken);
        }

        var toOtherState = order.To.StateCode is { } to && order.HomeStateCode is { } home && to != home;
        var bill = BillMath.Work(order.GstType!, rated, order.Worth, toOtherState);
        var number = await NextNumberAsync(connection, transaction, order, "bill", cancellationToken);
        var code = NewCode();
        await SaveAsync(connection, transaction, order, bill, number, code, cancellationToken);
        return (new OrderBillNote(number.ToUpperInvariant(), code, IsWaiting: false), []);
    }

    public static string NewCode() => RandomNumberGenerator.GetString(CodeAlphabet, CodeLength);

    /// <param name="kind">bill or credit_note. Each has its own run of numbers.</param>
    public static async Task<string> NextNumberAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, OrderForBill order, string kind, CancellationToken cancellationToken)
    {
        await using var next = EndpointHelpers.Sql(connection, transaction, "select private.next_bill_number(@org_id, @kind, @today)");
        next.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, order.OrganizationId)
            .AddTyped("kind", NpgsqlDbType.Text, kind)
            .AddTyped("today", NpgsqlDbType.Date, order.Today);
        return (string)(await next.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>The order gets the rates its bill has, so its page, the bill and the accountant's file all say the same.</summary>
    private static async Task SaveGstAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, OrderForBill order, RatedOrder rated, CancellationToken cancellationToken)
    {
        var was = order.Lines.ToDictionary(l => l.Id);
        var lines = rated.Goods.Where(g => g != was[g.Id]).Select(g => new Dictionary<string, object?> { ["id"] = g.Id, ["rate"] = g.TaxRatePercent })
            .Concat(rated.Delivery.Select(d => new Dictionary<string, object?>
            {
                ["name"] = SalesOrderLineKinds.DeliveryFeeName,
                ["price"] = d.UnitPrice,
                ["rate"] = d.TaxRatePercent,
                ["inside"] = d.PriceIncludesTax,
            }));
        var header = rated.Header;
        await using var save = EndpointHelpers.Sql(connection, transaction, "select private.set_order_gst(@org_id, @id, @lines, @subtotal, @discount, @tax)");
        save.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, order.OrganizationId)
            .AddTyped("id", NpgsqlDbType.Uuid, order.Id)
            .AddTyped("lines", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(lines))
            .AddTyped("subtotal", NpgsqlDbType.Numeric, header.Subtotal)
            .AddTyped("discount", NpgsqlDbType.Numeric, header.Discount)
            .AddTyped("tax", NpgsqlDbType.Numeric, header.Tax);
        await save.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task SaveAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, OrderForBill order, WorkedOutBill bill, string number, string code,
        CancellationToken cancellationToken)
    {
        await using var save = EndpointHelpers.Sql(connection, transaction, """
            insert into public.invoices (
                id, organization_id, facility_id, customer_id, customer_location_id, sales_order_id, invoice_number, status, invoice_date, due_date,
                currency, subtotal_amount, discount_amount, tax_amount, total_amount, bill_type, seller, public_code, place_of_supply,
                billing_name, billing_tax_identifier, billing_address_line1, billing_address_line2, billing_city, billing_state_province,
                billing_postal_code, billing_country)
            values (
                @id, @org_id, @facility_id, @customer_id, @location_id, @order_id, @number, 'draft', @today, @today,
                @currency, @subtotal, @discount, @tax, @total, @bill_type, @seller, @code, @place,
                @name, @gst_number, @line1, @line2, @city, @state,
                @postal, @country);

            -- Each part of the delivery charge has its own rate, so the rate says which of the order's lines it is.
            insert into public.invoice_lines (
                organization_id, invoice_id, sales_order_line_id, product_id, line_number, line_kind, description, quantity, unit, unit_price,
                discount_percent, tax_rate_percent, price_includes_tax, hsn_sac_code)
            select @org_id, @id,
                   coalesce(l.order_line_id, (select f.id from public.sales_order_lines f
                                              where l.kind = 'delivery_fee' and f.sales_order_id = @order_id and f.line_kind = 'delivery_fee'
                                                and f.tax_rate_percent = l.rate)),
                   l.product_id, l.number, l.kind, l.name, l.quantity, l.unit, l.price, l.discount, l.rate, l.inside, l.hsn
            from unnest(@line_ids::uuid[], @product_ids::uuid[], @kinds::text[], @names::text[], @quantities::int[], @prices::numeric[],
                        @discounts::numeric[], @rates::numeric[], @insides::boolean[], @hsns::text[], @units::text[])
                with ordinality as l(order_line_id, product_id, kind, name, quantity, price, discount, rate, inside, hsn, unit, number);

            insert into public.invoice_taxes (organization_id, invoice_id, tax_rate_percent, taxable_amount, cgst_amount, sgst_amount, igst_amount)
            select @org_id, @id, g.rate, g.taxable, g.cgst, g.sgst, g.igst
            from unnest(@gst_rates::numeric[], @taxables::numeric[], @cgsts::numeric[], @sgsts::numeric[], @igsts::numeric[])
                as g(rate, taxable, cgst, sgst, igst);

            update public.invoices set status = 'issued' where id = @id and organization_id = @org_id;
            """);
        const NpgsqlDbType Numbers = NpgsqlDbType.Array | NpgsqlDbType.Numeric;
        const NpgsqlDbType Texts = NpgsqlDbType.Array | NpgsqlDbType.Text;
        const NpgsqlDbType Ids = NpgsqlDbType.Array | NpgsqlDbType.Uuid;
        save.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, Guid.NewGuid())
            .AddTyped("org_id", NpgsqlDbType.Uuid, order.OrganizationId)
            .AddTyped("facility_id", NpgsqlDbType.Uuid, order.FacilityId)
            .AddTyped("customer_id", NpgsqlDbType.Uuid, order.CustomerId)
            .AddTyped("location_id", NpgsqlDbType.Uuid, order.CustomerLocationId)
            .AddTyped("order_id", NpgsqlDbType.Uuid, order.Id)
            .AddTyped("number", NpgsqlDbType.Varchar, number)
            .AddTyped("today", NpgsqlDbType.Date, order.Today)
            .AddTyped("currency", NpgsqlDbType.Text, order.Currency)
            .AddTyped("subtotal", NpgsqlDbType.Numeric, bill.Subtotal)
            .AddTyped("discount", NpgsqlDbType.Numeric, bill.Discount)
            .AddTyped("tax", NpgsqlDbType.Numeric, bill.Tax)
            .AddTyped("total", NpgsqlDbType.Numeric, bill.Total)
            .AddTyped("bill_type", NpgsqlDbType.Text, bill.BillType)
            .AddTyped("seller", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(order.Seller, Json))
            .AddTyped("code", NpgsqlDbType.Text, code)
            .AddTyped("place", NpgsqlDbType.Text, order.To.StateCode)
            .AddTyped("name", NpgsqlDbType.Varchar, order.To.Name)
            .AddTyped("gst_number", NpgsqlDbType.Varchar, order.To.GstNumber)
            .AddTyped("line1", NpgsqlDbType.Varchar, order.To.Line1)
            .AddTyped("line2", NpgsqlDbType.Varchar, order.To.Line2)
            .AddTyped("city", NpgsqlDbType.Varchar, order.To.City)
            .AddTyped("state", NpgsqlDbType.Varchar, order.To.State)
            .AddTyped("postal", NpgsqlDbType.Varchar, order.To.PostalCode)
            .AddTyped("country", NpgsqlDbType.Text, order.Country)
            .AddTyped("line_ids", Ids, bill.Items.Select(i => i.LineId).ToArray())
            .AddTyped("product_ids", Ids, bill.Items.Select(i => i.Item.ProductId).ToArray())
            .AddTyped("kinds", Texts, bill.Items.Select(i => i.Item.Kind).ToArray())
            .AddTyped("names", Texts, bill.Items.Select(i => i.Item.Name).ToArray())
            .AddTyped("quantities", NpgsqlDbType.Array | NpgsqlDbType.Integer, bill.Items.Select(i => i.Item.Quantity).ToArray())
            .AddTyped("prices", Numbers, bill.Items.Select(i => i.Amounts.UnitPrice).ToArray())
            .AddTyped("discounts", Numbers, bill.Items.Select(i => i.Amounts.DiscountPercent).ToArray())
            .AddTyped("rates", Numbers, bill.Items.Select(i => i.Amounts.TaxRatePercent).ToArray())
            .AddTyped("insides", NpgsqlDbType.Array | NpgsqlDbType.Boolean, bill.Items.Select(i => i.Amounts.PriceIncludesTax).ToArray())
            .AddTyped("hsns", Texts, bill.Items.Select(i => i.Hsn).ToArray())
            .AddTyped("units", Texts, bill.Items.Select(i => i.Amounts.Unit).ToArray())
            .AddTyped("gst_rates", Numbers, bill.Gst.Select(g => g.TaxRatePercent).ToArray())
            .AddTyped("taxables", Numbers, bill.Gst.Select(g => g.Taxable).ToArray())
            .AddTyped("cgsts", Numbers, bill.Gst.Select(g => g.Cgst).ToArray())
            .AddTyped("sgsts", Numbers, bill.Gst.Select(g => g.Sgst).ToArray())
            .AddTyped("igsts", Numbers, bill.Gst.Select(g => g.Igst).ToArray());
        await save.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Reads an order with everything its bill needs. In a <paramref name="transaction"/> it also holds the order, so two
    /// people packing it at once make one bill. Null when there's no such order.
    /// </summary>
    public static async Task<OrderForBill?> LoadAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid organizationId, Guid orderId, CancellationToken cancellationToken)
    {
        if (transaction is not null)
        {
            // First, so what's read next is what whoever had it before left.
            await using var hold = EndpointHelpers.Sql(connection, transaction, """
                select 1 from public.sales_orders where id = @id and organization_id = @org_id for update
                """);
            hold.Parameters.AddTyped("id", NpgsqlDbType.Uuid, orderId).AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
            await hold.ExecuteScalarAsync(cancellationToken);
        }

        return (await LoadManyAsync(connection, transaction, organizationId, [orderId], cancellationToken)).FirstOrDefault();
    }

    /// <summary>Reads many orders at once, in the order of their ids. It holds none of them.</summary>
    public static async Task<List<OrderForBill>> LoadManyAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid organizationId, Guid[] orderIds, CancellationToken cancellationToken)
    {
        await using var load = new NpgsqlCommand($"""
            select so.facility_id, so.customer_id, so.customer_location_id, so.status::text, so.channel, {OrderEndpoints.IsPartOfPlanSql},
                   '{Modules.Farm}' in (select private.organization_module_codes(so.organization_id)), btrim(so.currency),
                   so.total_amount - so.reduced_amount, upper(btrim(so.delivery_country)),
                   so.delivery_recipient_name, so.delivery_address_line1, so.delivery_address_line2, so.delivery_city,
                   so.delivery_state_province, so.delivery_postal_code, so.billing_name, so.billing_tax_identifier,
                   o.name, o.legal_name, o.logo_url, o.contact_phone, o.fssai, o.gst_type, o.tax_id, o.bill_shop_orders,
                   private.brand_today(o.id), f.address_line1, f.address_line2, f.city, f.state_province, f.postal_code,
                   c.company_name, c.tax_identifier, so.id
            from public.sales_orders so
            join public.organizations o on o.id = so.organization_id
            left join public.customers c on c.id = so.customer_id and c.organization_id = so.organization_id
            left join lateral (
                select * from public.facilities p
                where p.organization_id = o.id and p.is_active
                order by p.is_primary desc, p.created_at
                limit 1
            ) f on true
            where so.id = any(@ids) and so.organization_id = @org_id;

            select l.id, l.product_id, l.line_kind, l.product_name, p.hsn_sac_code, l.quantity_ordered, l.refunded_quantity, l.unit_price,
                   l.tax_rate_percent, l.discount_percent, l.price_includes_tax,
                   coalesce(p.tax_rate_percent, o.default_tax_rate_percent),
                   case when g.id is null then coalesce(p.tax_rate_percent, o.default_tax_rate_percent) = 0 else {ProductGroupEndpoints.NeedsTaxRateSql} end,
                   g.id, l.sales_order_id, l.unit
            from public.sales_order_lines l
            join public.organizations o on o.id = l.organization_id
            left join public.products p on p.id = l.product_id and p.organization_id = l.organization_id
            left join public.product_groups g on g.id = p.group_id and g.organization_id = p.organization_id
            where l.sales_order_id = any(@ids) and l.organization_id = @org_id
            order by l.line_number;

            select i.id, i.invoice_number, i.bill_type, i.invoice_date, i.total_amount, i.public_code, i.status = 'void', i.cancelled_at,
                   i.cancel_reason, coalesce(nullif(btrim(m.display_name), ''), split_part(u.email, '@', 1)),
                   i.billing_name, i.billing_tax_identifier, i.billing_address_line1, i.billing_address_line2, i.billing_city,
                   i.billing_state_province, i.billing_postal_code, i.place_of_supply, i.rounded_off, i.tax_amount, i.amount_credited, i.sales_order_id
            from public.invoices i
            left join auth.users u on u.id = i.cancelled_by
            left join public.organization_memberships m on m.user_id = u.id and m.organization_id = i.organization_id
            where i.sales_order_id = any(@ids) and i.organization_id = @org_id and i.bill_type is not null and i.status <> 'draft'
            order by i.created_at desc, i.invoice_number desc;

            select n.invoice_id, n.refund_id, n.credit_note_number, n.credit_note_date, n.total_amount, n.tax_amount, n.lowers_gst, n.public_code,
                   n.reason, n.status = 'void', n.cancelled_at, n.cancel_reason, i.sales_order_id
            from public.credit_notes n
            join public.invoices i on i.id = n.invoice_id and i.organization_id = n.organization_id
            where i.sales_order_id = any(@ids) and i.organization_id = @org_id and n.public_code is not null and n.status <> 'draft'
            order by n.created_at, n.credit_note_number;
            """, connection, transaction);
        load.Parameters.AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, orderIds).AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
        await using var reader = await load.ExecuteReaderAsync(cancellationToken);
        string? Text(int i) => reader.IsDBNull(i) ? null : EndpointHelpers.TrimOrNull(reader.GetString(i));
        var orders = new Dictionary<Guid, OrderForBill>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var order = ReadOrder(reader, organizationId);
            orders[order.Id] = order;
        }

        var lines = new List<(Guid Order, BillableLine Line)>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            lines.Add((reader.GetGuid(14), new BillableLine(
                reader.GetGuid(0),
                reader.IsDBNull(1) ? null : reader.GetGuid(1),
                reader.GetString(2),
                reader.GetString(3),
                Text(4),
                reader.GetInt32(5),
                reader.GetInt32(6),
                reader.GetDecimal(7),
                reader.GetDecimal(8),
                reader.GetDecimal(9),
                reader.GetBoolean(10),
                reader.GetDecimal(11),
                reader.GetBoolean(12))
            {
                ProductGroupId = reader.IsDBNull(13) ? null : reader.GetGuid(13),
                Unit = Text(15),
            }));
        }

        var bills = new List<(Guid Order, GivenBill Bill)>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            bills.Add((reader.GetGuid(21), new GivenBill(
                reader.GetGuid(0),
                reader.GetString(1).ToUpperInvariant(),
                reader.GetString(2),
                reader.GetFieldValue<DateOnly>(3),
                reader.GetDecimal(4),
                reader.GetString(5),
                reader.GetBoolean(6),
                reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7),
                Text(8),
                Text(9),
                To(Text(10), Text(11), Text(12), Text(13), Text(14), Text(15), Text(16), Text(17)),
                reader.GetDecimal(18),
                reader.GetDecimal(19),
                reader.GetDecimal(20))));
        }

        var notes = new List<(Guid Order, GivenNote Note)>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            notes.Add((reader.GetGuid(12), new GivenNote(
                reader.GetGuid(0),
                reader.IsDBNull(1) ? null : reader.GetGuid(1),
                reader.GetString(2).ToUpperInvariant(),
                reader.GetFieldValue<DateOnly>(3),
                reader.GetDecimal(4),
                reader.GetDecimal(5),
                reader.GetBoolean(6),
                reader.GetString(7),
                reader.GetString(8),
                reader.GetBoolean(9),
                reader.IsDBNull(10) ? null : reader.GetFieldValue<DateTimeOffset>(10),
                Text(11))));
        }

        return [.. orderIds.Where(orders.ContainsKey).Select(id => orders[id] with
        {
            Lines = [.. lines.Where(l => l.Order == id).Select(l => l.Line)],
            Bills = [.. bills.Where(b => b.Order == id).Select(b => b.Bill)],
            Notes = [.. notes.Where(n => n.Order == id).Select(n => n.Note)],
        })];
    }

    private static OrderForBill ReadOrder(NpgsqlDataReader reader, Guid organizationId)
    {
        string? Text(int i) => reader.IsDBNull(i) ? null : EndpointHelpers.TrimOrNull(reader.GetString(i));
        PgEnum.TryParse<SalesOrderStatus>(reader.GetString(3), out var status);
        var channel = Text(4);
        var gstType = Text(23);
        var taxId = Text(24);
        var gstNumber = gstType is GstTypes.Registered or GstTypes.Composition && Gstin.IsValid(taxId) ? taxId : null;
        var homeState = Gstin.HomeState(gstType, taxId, Text(30), Text(31));
        return new OrderForBill(
            reader.GetGuid(34),
            organizationId,
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.IsDBNull(2) ? null : reader.GetGuid(2),
            status,
            IsFarm: reader.GetBoolean(6),
            IsCounterSale: channel == OrderSources.Pos,
            IsFromShop: channel is "shopify" or "woocommerce",
            IsSubscription: reader.GetBoolean(5),
            reader.GetString(7),
            Math.Max(reader.GetDecimal(8), 0m),
            reader.GetString(9),
            To(
                Text(17) is null ? Text(10) : Text(16) ?? Text(10), Text(17), Text(11), Text(12), Text(13),
                IndianStates.Of(Text(14), Text(15)) ?? Text(14), Text(15), IndianStates.CodeOf(IndianStates.Of(Text(14), Text(15)))),
            Text(33) is { } known && Gstin.IsValid(known) ? new BillBuyerBusiness(Text(32) ?? string.Empty, known) : null,
            reader.GetBoolean(25),
            gstType,
            gstNumber,
            new BillSeller(
                reader.GetString(18).Trim(), string.Empty, string.Empty, Text(27) ?? string.Empty, Text(28), Text(29) ?? string.Empty,
                homeState ?? Text(30), Gstin.StateCode(gstNumber) ?? IndianStates.CodeOf(homeState), Text(31) ?? string.Empty, "IN", Text(21), gstNumber,
                Text(22), Text(20), gstType, Text(19)),
            IndianStates.CodeOf(homeState),
            reader.GetFieldValue<DateOnly>(26),
            [],
            [],
            []);
    }

    private static BillTo To(
        string? name, string? gstNumber, string? line1, string? line2, string? city, string? state, string? postalCode, string? stateCode) =>
        new(name ?? string.Empty, gstNumber, line1 ?? string.Empty, line2, city ?? string.Empty, state, postalCode ?? string.Empty, stateCode);
}
