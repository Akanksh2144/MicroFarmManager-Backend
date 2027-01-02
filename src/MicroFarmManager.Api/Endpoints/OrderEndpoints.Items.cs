using System.Security.Claims;
using System.Text.Json;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Changing what's on a brand's order. It can change while the order is to pack and nobody has paid or been asked to.
/// What was already on it keeps the price it was sold at; what's added costs what it costs today.
/// </summary>
public static partial class OrderEndpoints
{
    /// <summary>An order aliased <c>so</c> sold a subscription, or is one of its boxes.</summary>
    internal const string IsPartOfPlanSql = """
        (so.channel = 'subscription' or so.subscription_delivery_purchase_id is not null
         or exists (select 1 from public.customer_subscription_purchases plan
                    where plan.sales_order_id = so.id and plan.organization_id = so.organization_id)
         or exists (select 1 from public.branded_subscription_purchases plan
                    where plan.sales_order_id = so.id and plan.organization_id = so.organization_id))
        """;

    /// <summary>The customer of an order aliased <c>so</c> may be paying right now.</summary>
    private const string HasOpenLinkSql = """
        exists (select 1 from public.payment_links link
                where link.sales_order_id = so.id and link.organization_id = so.organization_id
                  and link.status in ('created', 'partially_paid') and (link.expires_at is null or link.expires_at > now())
                  -- A checkout has no end, but one from a while ago was left without paying.
                  and (link.kind = 'link' or link.created_at > now() - interval '30 minutes'))
        """;

    /// <summary>An order aliased <c>so</c> has an invoice. Only a brand's own bills can be cancelled, or have credit notes.</summary>
    private const string HasInvoiceSql = """
        exists (select 1 from public.invoices bill
                where bill.sales_order_id = so.id and bill.organization_id = so.organization_id and bill.status <> 'void' and bill.bill_type is null)
        """;

    /// <summary>Why what's on an order aliased <c>so</c> can't change, or null when it can: one of <see cref="ItemsLocks"/>.</summary>
    private static readonly string ItemsLockedSql = $"""
        (case when so.channel in ('shopify', 'woocommerce') then '{ItemsLocks.Shop}'
              when so.channel = 'spreadsheet' then '{ItemsLocks.Spreadsheet}'
              when {IsPartOfPlanSql} then '{ItemsLocks.Subscription}'
              when so.status not in ('confirmed', 'in_preparation', 'packed') then '{ItemsLocks.Step}'
              when so.reduced_amount <> 0 then '{ItemsLocks.Refunded}'
              when {OrderPayments.PaidSql("so")} > 0
                or not (so.payment_status = 'pending' or (so.payment_status = 'paid' and so.total_amount = 0)) then '{ItemsLocks.Paid}'
              when {HasOpenLinkSql} then '{ItemsLocks.Link}'
              when {HasInvoiceSql} then '{ItemsLocks.Invoice}'
              -- Last, because it's the one that taking the order back a step undoes.
              when so.status = 'packed' then '{ItemsLocks.Packed}' end)
        """;

    /// <summary>What's on an order aliased <c>so</c>, as one short text, so two people don't change it over each other.</summary>
    private const string ItemsVersionSql = """
        (select coalesce(md5(string_agg(
            concat_ws(':', item.id, item.quantity_ordered, item.unit_price, item.discount_percent), ',' order by item.id)), '')
         from public.sales_order_lines item
         where item.sales_order_id = so.id and item.organization_id = so.organization_id)
        """;

    /// <summary>The coupon or offer used on an order aliased <c>so</c>.</summary>
    private const string OrderCouponJoin = """
        left join public.storefront_coupon_redemptions used
            on used.sales_order_id = so.id and used.organization_id = so.organization_id
        left join public.storefront_coupons coupon on coupon.id = used.coupon_id and coupon.organization_id = used.organization_id
        """;

    /// <summary>What it's called and its rule. Read with <see cref="ReadCoupon"/>, wherever it is in the row.</summary>
    private static readonly string OrderCouponSql = $"used.code, used.offer, coupon.min_amount, {StorefrontCouponPricing.RuleSql("coupon")}";

    private sealed record CouponOnOrder(string? Code, string? Offer, decimal? MinAmount, CouponRule Rule)
    {
        public OrderCoupon ToResponse() => new(
            Code, Offer, Rule.Percent, Rule.Amount, Rule.MaxDiscount, MinAmount, Rule.Reach.AppliesTo, Rule.Reach.ProductIds, BuyGetRule.Of(Rule.BuyGet), PriceSetRule.Of(Rule.Set));
    }

    private static CouponOnOrder? ReadCoupon(NpgsqlDataReader reader, int at) => reader.IsDBNull(at) && reader.IsDBNull(at + 1)
        ? null
        : new CouponOnOrder(
            Text(reader, at), Text(reader, at + 1), reader.IsDBNull(at + 2) ? null : reader.GetDecimal(at + 2),
            StorefrontCouponPricing.ReadRule(reader, at + 3));

    private static async Task<IResult> ChangeItemsAsync(
        Guid id,
        ChangeOrderItemsRequest request,
        ClaimsPrincipal user,
        HttpContext http,
        [FromServices] MicroFarmDbContext db,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IPermissionChecker permissions,
        [FromServices] IRealtimeEventService realtime,
        [FromServices] ShopifyStock shopStock,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        if (InvalidItemsChange(request) is { } invalid)
        {
            return invalid;
        }

        // A farm plans its harvest from its orders, so it changes them on its own screens.
        if (await permissions.IsModuleEnabledAsync(Modules.Farm, cancellationToken))
        {
            return CantChangeItems(ItemsLocks.Step, "What's on a farm's order can't be changed here.");
        }

        var orgId = tenant.FarmId.Value;
        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken);
        Guid facilityId = default;
        var changed = false;

        // More of something is asked for like a new order. What's taken out goes back by itself.
        using var take = await shopStock.TakeAsync(
            orgId, id, await AddedItemsAsync(dataSource, orgId, id, request, cancellationToken), null, cancellationToken);
        if (take.NotEnough is { } notEnough)
        {
            return NotEnoughLeft(notEnough);
        }

        var saved = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (connection, transaction) =>
        {
            // Whoever records a payment, makes a link or packs it locks the order too, so what's read next can't move.
            await using (var hold = EndpointHelpers.Sql(connection, transaction, """
                select facility_id from public.sales_orders where id = @id and organization_id = @org_id for update
                """))
            {
                hold.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                if (await hold.ExecuteScalarAsync(cancellationToken) is not Guid facility || !scope.Allows(facility))
                {
                    return Results.NotFound();
                }

                facilityId = facility;
            }

            var order = await LoadItemsAsync(connection, transaction, orgId, id, cancellationToken);
            if (order.Locked is { } reason)
            {
                return CantChangeItems(reason, ItemsLocks.Why(reason));
            }

            if (order.Version != request.Version)
            {
                return ItemsChangedMeanwhile();
            }

            if (request.DiscountPercent is not null && order.Coupon is not null)
            {
                return EndpointHelpers.Invalid(nameof(request.DiscountPercent), order.Coupon.Code is { } code
                    ? $"This order uses the coupon {code}, so it can't have another discount."
                    : $"This order has the offer \"{order.Coupon.Offer}\", so it can't have another discount.");
            }

            if (IsAsItWas(request, order))
            {
                return Results.Ok();
            }

            var (error, change) = await PriceChangeAsync(connection, transaction, orgId, request, order, cancellationToken);
            if (change is null)
            {
                return error!;
            }

            if (request.ExpectedTotal is { } expected && expected != change.Priced.Total)
            {
                return TotalChanged(change.Priced.Total, "changing");
            }

            await SaveCouponAsync(connection, transaction, orgId, id, change, cancellationToken);
            await SaveItemsAsync(connection, transaction, orgId, id, change, cancellationToken);
            await OrderPlacement.TellShopAsync(connection, transaction, take.RequestId, cancellationToken);
            // It was packed before and is back, so it may have a bill. Packing it again makes a new one.
            if (await OrderBills.LoadAsync(connection, transaction, orgId, id, cancellationToken) is { Live: { } bill } billed)
            {
                await OrderBills.LetGoAsync(connection, transaction, billed, bill, OrderBills.ItemsChanged, cancellationToken);
            }

            changed = true;
            return Results.Ok();
        }, cancellationToken);

        if (!EndpointHelpers.IsSuccess(saved))
        {
            return saved;
        }

        if (changed)
        {
            take.IsSaved = true;
            PublishOrder(realtime, orgId, OrderUpdated, id, facilityId);
        }

        return await OrderSummaryAsync(db, id, cancellationToken);
    }

    /// <summary>How many more of each product the order will have. Nothing for an order that can't be changed.</summary>
    private static async Task<IReadOnlyCollection<ShopTakeLine>> AddedItemsAsync(
        NpgsqlDataSource dataSource, Guid orgId, Guid orderId, ChangeOrderItemsRequest request, CancellationToken cancellationToken)
    {
        var has = new Dictionary<Guid, (Guid? ProductId, int Quantity)>();
        await using (var load = dataSource.CreateCommand($"""
            select l.id, l.product_id, l.quantity_ordered
            from public.sales_orders so
            join public.sales_order_lines l on l.sales_order_id = so.id and l.organization_id = so.organization_id
            where so.id = @id and so.organization_id = @org_id and {ItemsLockedSql} is null
            """))
        {
            load.Parameters.AddTyped("id", NpgsqlDbType.Uuid, orderId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await using var reader = await load.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                has.Add(reader.GetGuid(0), (reader.IsDBNull(1) ? null : reader.GetGuid(1), reader.GetInt32(2)));
            }
        }

        if (has.Count == 0)
        {
            return [];
        }

        var before = has.Values.Where(line => line.ProductId is not null).ToLookup(line => line.ProductId!.Value, line => line.Quantity);
        return [.. request.Lines!
            .Select(line => (ProductId: line.LineId is { } lineId ? has.GetValueOrDefault(lineId).ProductId : line.ProductId, line.Quantity, line.AcceptsShort))
            .Where(line => line.ProductId is not null)
            .GroupBy(line => line.ProductId!.Value)
            .Select(lines => new ShopTakeLine(lines.Key, lines.Sum(line => line.Quantity) - before[lines.Key].Sum(), lines.Any(line => line.AcceptsShort)))
            .Where(line => line.Units > 0)];
    }

    private static IResult? InvalidItemsChange(ChangeOrderItemsRequest request)
    {
        if (request.Lines is not { Count: > 0 } lines)
        {
            return NoItemsLeft();
        }

        if (lines.Count > MaxOrderLines)
        {
            return EndpointHelpers.Invalid(nameof(request.Lines), $"An order can have at most {MaxOrderLines} lines.");
        }

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.LineId is null == line.ProductId is null)
            {
                return EndpointHelpers.Invalid($"Lines[{i}]", "Send the line it already is, or the product to add.");
            }

            if (line.Quantity <= 0)
            {
                return EndpointHelpers.Invalid($"Lines[{i}].Quantity", "Quantity must be greater than zero.");
            }

            if (line.UnitPrice is { } price && (price < 0 || decimal.Round(price, 2) != price))
            {
                return EndpointHelpers.Invalid($"Lines[{i}].UnitPrice", "Enter a price of 0 or more, with at most two decimals.");
            }
        }

        if (lines.Where(l => l.LineId is not null).GroupBy(l => l.LineId).Any(g => g.Count() > 1))
        {
            return EndpointHelpers.Invalid(nameof(request.Lines), "Send each line once.");
        }

        if (request.DeliveryFee is { } fee && (fee is < 0 or > MaxDeliveryFee || decimal.Round(fee, 2) != fee))
        {
            return EndpointHelpers.Invalid(nameof(request.DeliveryFee), $"Enter a delivery charge from 0 to {MaxDeliveryFee:0}, with at most two decimals.");
        }

        return request.DiscountPercent is { } discount && (discount is < 0 or > 100 || decimal.Round(discount, 2) != discount)
            ? EndpointHelpers.Invalid(nameof(request.DiscountPercent), "Enter a discount from 0 to 100, with at most two decimals.")
            : null;
    }

    private static IResult NoItemsLeft() => EndpointHelpers.Invalid(
        nameof(ChangeOrderItemsRequest.Lines), "An order needs at least one item. To drop everything, cancel the order.");

    private sealed record ItemsOnOrder(
        string? Locked, string Version, string Currency, DateOnly Today, CouponOnOrder? Coupon, string? GstType, IReadOnlyList<LineOnOrder> Lines);

    private sealed record LineOnOrder(
        Guid Id, string Kind, Guid? ProductId, string Name, string Sku, int Quantity, decimal Price, decimal Tax, bool TaxInside, decimal Discount, bool IsGift);

    private static async Task<ItemsOnOrder> LoadItemsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid orderId, CancellationToken cancellationToken)
    {
        await using var load = EndpointHelpers.Sql(connection, transaction, $"""
            select {ItemsLockedSql}, {ItemsVersionSql}, btrim(so.currency), private.brand_today(so.organization_id),
                   (select o.gst_type from public.organizations o where o.id = so.organization_id),
                   {OrderCouponSql}
            from public.sales_orders so
            {OrderCouponJoin}
            where so.id = @id and so.organization_id = @org_id;

            select l.id, l.line_kind, l.product_id, l.product_name, l.product_sku, l.quantity_ordered, l.unit_price, l.tax_rate_percent,
                   l.price_includes_tax, l.discount_percent, l.is_gift
            from public.sales_order_lines l
            where l.sales_order_id = @id and l.organization_id = @org_id
            order by l.line_number;
            """);
        load.Parameters.AddTyped("id", NpgsqlDbType.Uuid, orderId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        await using var reader = await load.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var order = new ItemsOnOrder(
            Text(reader, 0), reader.GetString(1), reader.GetString(2), reader.GetFieldValue<DateOnly>(3), ReadCoupon(reader, 5), Text(reader, 4), []);
        var lines = new List<LineOnOrder>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            lines.Add(new LineOnOrder(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetGuid(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetInt32(5),
                reader.GetDecimal(6),
                reader.GetDecimal(7),
                reader.GetBoolean(8),
                reader.GetDecimal(9),
                reader.GetBoolean(10)));
        }

        return order with { Lines = lines };
    }

    /// <summary>Saving without a change leaves the order alone, even if its coupon's rule has changed since.</summary>
    private static bool IsAsItWas(ChangeOrderItemsRequest request, ItemsOnOrder order)
    {
        var items = order.Lines.Where(l => l.Kind == SalesOrderLineKinds.Product).ToDictionary(l => l.Id);
        var fee = order.Lines.Where(l => l.Kind == SalesOrderLineKinds.DeliveryFee).Sum(l => l.Price * l.Quantity);
        return request.Lines!.Count == items.Count
            && (request.DeliveryFee ?? fee) == fee
            && request.Lines.All(line => line.LineId is { } id
                && items.TryGetValue(id, out var was)
                && line.Quantity == was.Quantity
                && (line.UnitPrice ?? was.Price) == was.Price
                && (was.IsGift || (request.DiscountPercent ?? was.Discount) == was.Discount));
    }

    /// <param name="LineIds">The line each of <c>Priced.Lines</c> already is, or null for a new one.</param>
    /// <param name="CouponOff">The coupon that no longer fits.</param>
    /// <param name="CouponDiscount">What the coupon takes off now. Null when there is none.</param>
    private sealed record ItemsChange(PricedOrder Priced, IReadOnlyList<Guid?> LineIds, string? CouponOff, decimal? CouponDiscount);

    private static async Task<(IResult? Error, ItemsChange? Change)> PriceChangeAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        ChangeOrderItemsRequest request,
        ItemsOnOrder order,
        CancellationToken cancellationToken)
    {
        var before = order.Lines.Where(l => l.Kind == SalesOrderLineKinds.Product).ToDictionary(l => l.Id);
        var fees = order.Lines.Where(l => l.Kind == SalesOrderLineKinds.DeliveryFee).ToList();
        var products = await OrderPlacement.ProductsAsync(
            connection, transaction, orgId, request.Lines!.Where(l => l.ProductId is not null).Select(l => l.ProductId!.Value), order.Today, cancellationToken);

        // What's added gets the discount the whole order has. When its lines have different ones, there's none to give.
        var discounts = before.Values.Where(l => !l.IsGift).Select(l => l.Discount).Distinct().ToList();
        var newDiscount = request.DiscountPercent ?? (order.Coupon is null && discounts.Count == 1 ? discounts[0] : 0m);
        var items = new List<OrderItem>();
        for (var i = 0; i < request.Lines!.Count; i++)
        {
            var line = request.Lines[i];
            if (line.LineId is { } lineId)
            {
                if (!before.TryGetValue(lineId, out var was))
                {
                    return (EndpointHelpers.Invalid($"Lines[{i}].LineId", "That line isn't on this order."), null);
                }

                if (was.IsGift && (line.Quantity != was.Quantity || (line.UnitPrice ?? was.Price) != was.Price))
                {
                    return (EndpointHelpers.Invalid($"Lines[{i}]", "A free gift can't be changed. Take it off instead."), null);
                }

                var lineDiscount = was.IsGift ? was.Discount : request.DiscountPercent ?? was.Discount;
                items.Add(new OrderItem(was.ProductId, SalesOrderLineKinds.Product, was.Name, was.Sku, line.Quantity,
                    OrderAmounts.Line(line.Quantity, line.UnitPrice ?? was.Price, was.Tax, lineDiscount, was.TaxInside), null, IsGift: was.IsGift));
                continue;
            }

            var productId = line.ProductId!.Value;
            var pricing = OrderLinePricing.Resolve(
                new CreateOrderLineItem { ProductId = productId, QuantityOrdered = line.Quantity, UnitPrice = line.UnitPrice },
                products.GetValueOrDefault(productId), order.Currency, canOverride: true);
            if (pricing.Line is not { } priced)
            {
                return (EndpointHelpers.Invalid($"Lines[{i}].ProductId", pricing.Error!), null);
            }

            items.Add(OrderPlacement.Item(productId, priced, line.Quantity, newDiscount));
        }

        var bought = items.Where(i => !i.IsGift).ToList();
        if (bought.Count == 0)
        {
            return (NoItemsLeft(), null);
        }

        List<Guid?> lineIds = [.. request.Lines.Select(l => l.LineId)];
        string? couponOff = null;
        decimal? couponDiscount = null;
        if (order.Coupon is { } coupon)
        {
            // They already used it, so it stays whatever its last day is, as long as all the items still reach its
            // minimum and it works on one of them. A gift stays one even if the coupon has become something else.
            var rule = before.Values.Any(l => l.IsGift) ? coupon.Rule with { Counted = new FreeGift([]) } : coupon.Rule;
            var discount = bought.Sum(i => i.Amounts.Gross) < coupon.MinAmount ? 0m : rule.Worth(items);
            (couponOff, couponDiscount) = discount > 0m ? (null, discount) : (coupon.Code ?? coupon.Offer, (decimal?)null);
            if (discount == 0m)
            {
                lineIds = [.. lineIds.Where((_, i) => !items[i].IsGift)];
            }

            items = [.. discount > 0m ? rule.TakeOff(items) : OrderPlacement.TakeOff(bought, 0m, null)];
        }

        var total = OrderPlacement.Total(items, request.DeliveryFee ?? fees.Sum(f => f.Price * f.Quantity), gstType: order.GstType);
        // A charge stays the line it is while its GST rate does, because only its price can change.
        var charges = total.Lines.Skip(items.Count).Select(charge => fees
            .FirstOrDefault(f => f.Tax == charge.Amounts.TaxRatePercent && f.TaxInside == charge.Amounts.PriceIncludesTax)?.Id);
        return (null, new ItemsChange(
            total,
            [.. lineIds, .. charges],
            couponOff,
            couponDiscount));
    }

    /// <summary>A coupon that no longer fits comes off, and whoever used it can use it again.</summary>
    private static async Task SaveCouponAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid orderId, ItemsChange change, CancellationToken cancellationToken)
    {
        if (change is { CouponOff: null, CouponDiscount: null })
        {
            return;
        }

        await using var save = EndpointHelpers.Sql(connection, transaction, change.CouponOff is null
            ? "update public.storefront_coupon_redemptions set discount_amount = @discount where sales_order_id = @id and organization_id = @org_id"
            : "delete from public.storefront_coupon_redemptions where sales_order_id = @id and organization_id = @org_id");
        save.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, orderId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("discount", NpgsqlDbType.Numeric, change.CouponDiscount);
        await save.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The database changes the lines, moves the stock and writes the history together.</summary>
    private static async Task SaveItemsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid orderId, ItemsChange change, CancellationToken cancellationToken)
    {
        var lines = change.Priced.Lines.Select((line, i) => new Dictionary<string, object?>
        {
            ["id"] = change.LineIds[i],
            ["kind"] = line.Kind,
            ["product_id"] = line.ProductId,
            ["name"] = line.Name,
            ["sku"] = line.Sku,
            ["quantity"] = line.Quantity,
            ["price"] = line.Amounts.UnitPrice,
            ["tax"] = line.Amounts.TaxRatePercent,
            ["tax_inside"] = line.Amounts.PriceIncludesTax,
            ["discount"] = line.Amounts.DiscountPercent,
        });
        var header = change.Priced.Header;
        await using var save = EndpointHelpers.Sql(connection, transaction, """
            select private.change_order_items(@org_id, @id, @lines, @subtotal, @discount, @tax, @total, @coupon_off)
            """);
        save.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("id", NpgsqlDbType.Uuid, orderId)
            .AddTyped("lines", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(lines))
            .AddTyped("subtotal", NpgsqlDbType.Numeric, header.Subtotal)
            .AddTyped("discount", NpgsqlDbType.Numeric, header.Discount)
            .AddTyped("tax", NpgsqlDbType.Numeric, header.Tax)
            .AddTyped("total", NpgsqlDbType.Numeric, header.Total)
            .AddTyped("coupon_off", NpgsqlDbType.Text, change.CouponOff);
        await save.ExecuteNonQueryAsync(cancellationToken);
    }

    private static IResult CantChangeItems(string reason, string detail) => Results.Problem(
        title: "Can't change what's on this order",
        detail: detail,
        statusCode: StatusCodes.Status409Conflict,
        extensions: new Dictionary<string, object?> { ["code"] = "items_locked", ["reason"] = reason });

    private static IResult ItemsChangedMeanwhile() => Results.Problem(
        title: "Order changed",
        detail: "Someone else changed what's on this order. Look at it again before you change it.",
        statusCode: StatusCodes.Status409Conflict,
        extensions: new Dictionary<string, object?> { ["code"] = "items_changed" });
}

/// <summary>Why what's on an order can't change.</summary>
internal static class ItemsLocks
{
    public const string Shop = "shop";
    public const string Spreadsheet = "spreadsheet";
    public const string Subscription = "subscription";
    public const string Packed = "packed";
    public const string Step = "step";
    public const string Refunded = "refunded";
    public const string Paid = "paid";
    public const string Link = "link";
    public const string Invoice = "invoice";

    public static string Why(string reason) => reason switch
    {
        Shop => "This order came from your shop, so change it there.",
        Spreadsheet => "This order came from a spreadsheet, so change it there and import it again.",
        Subscription => "This is part of a subscription, so what's in it follows the plan.",
        Packed => "This order is packed. Move it back to To pack first.",
        Refunded => "Part of this order was refunded, so its total can't change.",
        Paid => "This order has a payment, so its total can't change.",
        Link => "The customer has been asked to pay this total. Cancel the payment link first.",
        Invoice => "This order has an invoice, so its total can't change.",
        _ => "What's on an order can only change while it's still to pack.",
    };
}

/// <param name="Lines">Everything that should be on the order. A line that isn't sent comes off.</param>
/// <param name="DiscountPercent">For every line. Null keeps what each line has. Not with a coupon.</param>
/// <param name="DeliveryFee">Null keeps it as it is.</param>
/// <param name="ExpectedTotal">The total the person saw. When it's no longer that, nothing is saved.</param>
/// <param name="Version">From the order's <c>itemsChange</c>, so nobody's change is lost.</param>
public sealed record ChangeOrderItemsRequest(
    IReadOnlyList<ChangeOrderLine>? Lines, decimal? DiscountPercent, decimal? DeliveryFee, decimal? ExpectedTotal, string? Version);

/// <param name="LineId">A line that is already there.</param>
/// <param name="ProductId">A size to add, instead of <paramref name="LineId"/>.</param>
/// <param name="UnitPrice">Null keeps the price it was sold at, or for a new one takes today's.</param>
/// <param name="AcceptsShort">Someone saw that there isn't enough, and adds it anyway.</param>
public sealed record ChangeOrderLine(Guid? LineId, Guid? ProductId, int Quantity, decimal? UnitPrice, bool AcceptsShort = false);

/// <param name="Locked">
/// Why nobody can change it: shop, spreadsheet, subscription, packed, step, refunded, paid, link or invoice. Null when it's open.
/// </param>
/// <param name="Version">Send it back with a change.</param>
public sealed record OrderItemsChange(bool CanChange, string? Locked, string Version, OrderCoupon? Coupon);

/// <summary>The coupon or offer on an order, with its rule, so the page can say what a change does to it.</summary>
/// <param name="Code">What the shopper typed. Null for an offer that started by itself.</param>
/// <param name="Offer">What such an offer said when they ordered. Null for a code.</param>
/// <param name="BuyGet">Filled for a buy X, get Y, with or without a code. Then there's no percent or amount.</param>
/// <param name="Set">Filled for a set at one price, the same way.</param>
/// <param name="AppliesTo">all, only or except.</param>
/// <param name="ProductIds">Every size of the products it works on, or leaves out.</param>
public sealed record OrderCoupon(
    string? Code,
    string? Offer,
    int? Percent,
    decimal? Amount,
    decimal? MaxDiscount,
    decimal? MinAmount,
    string AppliesTo,
    IReadOnlyCollection<Guid> ProductIds,
    BuyGetRule? BuyGet,
    PriceSetRule? Set);
