using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Infrastructure.Persistence;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Orders;

/// <summary>One line of an order, priced: a size, a card, or the delivery charge.</summary>
/// <param name="ShopLineId">The line's number in the online store it came from.</param>
/// <param name="IsGift">A coupon put it in for free. It never counts towards what they have to spend.</param>
internal sealed record OrderItem(
    Guid? ProductId, string Kind, string Name, string Sku, int Quantity, OrderLineAmounts Amounts, string? Note, string? ShopLineId = null,
    bool IsGift = false);

/// <param name="ProductSubtotalBeforeCoupon">What the items add up to as the shopper sees them, before a coupon and without a free gift.</param>
/// <param name="Coupon">The one it gets: a code they typed, or an offer that started by itself.</param>
/// <param name="CodeNotUsed">Why a good code they typed was left out.</param>
/// <param name="NextOffer">What to add for an offer, when they have nothing off yet.</param>
/// <param name="GiftNotUsed">Why the free gift they'd have without their code was left out.</param>
internal sealed record PricedOrder(
    decimal ProductSubtotalBeforeCoupon,
    decimal DeliveryFee,
    OrderHeaderAmounts Header,
    IReadOnlyList<OrderItem> Lines,
    StorefrontCouponPricing.AppliedCoupon? Coupon,
    string? CodeNotUsed = null,
    StorefrontCouponPricing.NextOffer? NextOffer = null,
    string? GiftNotUsed = null)
{
    public decimal Total => Header.Total;

    /// <summary>Tax to add to the prices as written.</summary>
    public decimal Tax => Header.TaxOnTop;
}

/// <param name="Scope">shiso or branded.</param>
/// <param name="PaymentMethod">online or cod. Null while they are still choosing.</param>
/// <param name="ReplacesUnpaid">This order takes the place of one they never paid for, so that one's use doesn't count.</param>
/// <param name="GiftProductId">The free gift they picked. Another one goes in when it's sold out.</param>
/// <param name="NoGift">They took the gift out, so the ones that start by themselves are left out.</param>
internal sealed record CouponRequest(
    string? Code, string Scope, Guid UserId, DateOnly Today, string? PaymentMethod, bool ReplacesUnpaid,
    Guid? GiftProductId = null, bool NoGift = false);

/// <param name="Geocoded">The address the map point was found for, when it is already known.</param>
internal sealed record OrderAddress(
    string Recipient,
    string? Phone,
    string? Email,
    string Line1,
    string? Line2,
    string City,
    string? StateProvince,
    string PostalCode,
    string Country,
    string? Instructions,
    decimal? Latitude = null,
    decimal? Longitude = null,
    string? Geocoded = null);

/// <summary>An order that is priced and ready to save, whoever it came from.</summary>
internal sealed record NewOrder
{
    public required Guid Id { get; init; }

    public required Guid OrganizationId { get; init; }

    public required Guid FacilityId { get; init; }

    public required Guid CustomerId { get; init; }

    public Guid? CustomerLocationId { get; init; }

    /// <summary>Whose order numbers to use: one of <see cref="OrderNumbers"/>.</summary>
    public required string NumberPrefix { get; init; }

    /// <summary>A number someone typed. Null draws the next free one.</summary>
    public string? Number { get; init; }

    /// <summary>One of <see cref="OrderSources"/>.</summary>
    public required string Channel { get; init; }

    public required SalesOrderStatus Status { get; init; }

    public required OrderPaymentStatus PaymentStatus { get; init; }

    /// <summary>What an online store had already given back. The order is worth that much less.</summary>
    public decimal Refunded { get; init; }

    public string? PaymentMethod { get; init; }

    public required DateOnly OrderDate { get; init; }

    public required DateOnly DeliveryDate { get; init; }

    public string? RouteCode { get; init; }

    /// <summary>What was chosen for delivery. Null when the order has only a date.</summary>
    public DeliveryPromise? Promise { get; init; }

    public required string Currency { get; init; }

    public required OrderAddress Address { get; init; }

    public string? CustomerNotes { get; init; }

    public string? InternalNotes { get; init; }

    /// <summary>Set when a business buys and wants its GST number on the bill.</summary>
    public BillBuyerBusiness? Business { get; init; }

    /// <summary>Who saved it: the shopper in an app, otherwise the staff member.</summary>
    public Guid? UserId { get; init; }

    /// <summary>The shopper, for an order from an app.</summary>
    public Guid? ShopperId { get; init; }

    public string? AppScope { get; init; }

    public Guid? ClientRequestId { get; init; }

    /// <summary>How long they have to pay before it cancels itself. Null means it doesn't.</summary>
    public TimeSpan? PayWithin { get; init; }

    /// <summary>
    /// Refuses the order unless every counted item is there, and replaces what this shopper never paid for.
    /// Otherwise the order keeps what is there, and staff see what is short.
    /// </summary>
    public bool NeedsEveryItem { get; init; }

    /// <summary>What its items already took from the brand's Shopify store. See <see cref="Integrations.ShopifyStock"/>.</summary>
    public Guid? ShopTake { get; init; }

    /// <summary>The brand's own person who takes it, when that is already decided.</summary>
    public Guid? DriverId { get; init; }

    public required PricedOrder Priced { get; init; }
}

/// <summary>
/// The one way to add up an order and save it, so the same basket costs the same wherever it is bought. Each source
/// decides who may buy what, and what it charges for delivery; this does the rest: today's price, tax, coupon,
/// number, lines and stock. The database writes the order's history as it is saved. Nothing here calls a payment
/// gateway: that happens after the order is saved, so a slow one can't hold up other shoppers or lose an order.
/// </summary>
internal static class OrderPlacement
{
    private const int MaxNumberAttempts = 5;

    /// <summary>
    /// The sizes in an order with what they cost on <paramref name="day"/>. Ones this brand doesn't have are left out, and so
    /// are loose ones, which have no packs to order.
    /// </summary>
    /// <param name="withLoose">Only a counter asks for these, because that's where someone weighs them.</param>
    public static async Task<Dictionary<Guid, ProductPricing>> ProductsAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid organizationId,
        IEnumerable<Guid> productIds,
        DateOnly day,
        CancellationToken cancellationToken,
        bool withLoose = false)
    {
        await using var cmd = new NpgsqlCommand("""
            select id, name, sku, unit_price, tax_rate_percent, currency::text, is_active, price_includes_tax,
                   private.product_price_on(unit_price, sale_price, sale_starts_on, sale_ends_on, @day),
                   sold_out, publish_shiso, publish_branded, hsn_sac_code, loose_unit
            from public.products
            where organization_id = @org_id and id = any(@ids) and (loose_unit is null or @with_loose)
            """, conn, tx);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        cmd.Parameters.AddWithValue("ids", productIds.Distinct().ToArray());
        cmd.Parameters.AddWithValue("day", day);
        cmd.Parameters.AddWithValue("with_loose", withLoose);
        var products = new Dictionary<Guid, ProductPricing>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            products[reader.GetGuid(0)] = new ProductPricing(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetDecimal(3),
                reader.GetDecimal(4),
                reader.GetString(5),
                reader.GetBoolean(6),
                reader.GetBoolean(7),
                reader.GetDecimal(8),
                reader.GetBoolean(9),
                reader.GetBoolean(10),
                reader.GetBoolean(11),
                reader.IsDBNull(12) ? null : reader.GetString(12),
                reader.IsDBNull(13) ? null : reader.GetString(13));
        }

        return products;
    }

    public static OrderItem Item(Guid productId, PricedOrderLine line, int quantity, decimal discountPercent, string? note = null) => new(
        productId,
        SalesOrderLineKinds.Product,
        line.ProductName,
        line.ProductSku,
        quantity,
        OrderAmounts.Line(quantity, line.UnitPrice, line.TaxRatePercent, discountPercent, line.PriceIncludesTax),
        note);

    /// <summary>
    /// Adds up an order: its items, then the delivery charge, which is never discounted. A brand that charges GST has it
    /// inside the charge, so nobody pays more. Goods with different rates then give it a line for each.
    /// </summary>
    /// <param name="gstType">One of <see cref="GstTypes"/>, or null for a brand that hasn't said.</param>
    /// <param name="deliveryTaxPercent">What an online store already has inside its charge.</param>
    public static PricedOrder Total(
        IReadOnlyList<OrderItem> items,
        decimal deliveryFee,
        decimal? subtotalBeforeCoupon = null,
        StorefrontCouponPricing.AppliedCoupon? coupon = null,
        decimal deliveryTaxPercent = 0m,
        string? gstType = null)
    {
        var lines = items.ToList();
        var fee = 0m;
        if (deliveryFee > 0)
        {
            var charges = gstType == GstTypes.Registered && items.Count > 0
                ? GstSums.Delivery(items, deliveryFee)
                : [OrderAmounts.DeliveryFee(deliveryFee, deliveryTaxPercent)];
            fee = charges.Sum(c => c.Total);
            lines.AddRange(charges.Select(amounts => new OrderItem(
                null, SalesOrderLineKinds.DeliveryFee, SalesOrderLineKinds.DeliveryFeeName, string.Empty, 1, amounts, null)));
        }

        return new PricedOrder(
            subtotalBeforeCoupon ?? items.Sum(i => i.Amounts.Shown), fee, OrderAmounts.Header(lines.Select(l => l.Amounts)), lines, coupon);
    }

    /// <summary>
    /// Takes <paramref name="discount"/> off the items, shared by what each costs, so what comes off them adds up to
    /// all of it. This is the only discount they get.
    /// </summary>
    /// <param name="percent">Given to every item as it is, when that comes to the same.</param>
    public static IReadOnlyList<OrderItem> TakeOff(IReadOnlyList<OrderItem> items, decimal discount, int? percent)
    {
        var gross = items.Sum(i => i.Amounts.Gross);
        if (percent is { } same)
        {
            var plain = items.Select(item => WithDiscount(item, same)).ToList();
            if (plain.Sum(i => i.Amounts.Discount) == discount)
            {
                return plain;
            }
        }

        // Each gets what the discount comes to up to it, less what the ones before it got.
        decimal soFar = 0m, given = 0m;
        return items.Select(item =>
        {
            soFar += item.Amounts.Gross;
            var share = gross <= 0m ? 0m : OrderAmounts.Money(discount * soFar / gross) - given;
            given += share;
            return WithDiscount(item, OrderAmounts.PercentOff(share, item.Amounts.Gross));
        }).ToList();
    }

    /// <summary>The same, off only the items the coupon works on. The others keep their place and their full price.</summary>
    public static IReadOnlyList<OrderItem> TakeOff(
        IReadOnlyList<OrderItem> items, decimal discount, int? percent, CouponReach reach)
    {
        var covered = new Queue<OrderItem>(TakeOff([.. items.Where(reach.Covers)], discount, percent));
        return [.. items.Select(item => reach.Covers(item) ? covered.Dequeue() : WithDiscount(item, 0m))];
    }

    /// <summary>Takes its own amount off each item.</summary>
    public static IReadOnlyList<OrderItem> TakeOff(IReadOnlyList<OrderItem> items, IReadOnlyList<decimal> off) =>
        [.. items.Select((item, i) => WithDiscount(item, OrderAmounts.PercentOff(off[i], item.Amounts.Gross)))];

    private static OrderItem WithDiscount(OrderItem item, decimal percent) => item with
    {
        Amounts = OrderAmounts.Line(
            item.Quantity, item.Amounts.UnitPrice, item.Amounts.TaxRatePercent, percent, item.Amounts.PriceIncludesTax, item.Amounts.Unit),
    };

    /// <summary>
    /// Adds up an order with its one discount: their code, or the best offer that starts by itself. It comes off the
    /// items and never off the delivery charge.
    /// </summary>
    public static async Task<(IResult? Error, PricedOrder? Order)> TotalWithCouponAsync(
        NpgsqlConnection conn,
        Guid organizationId,
        IReadOnlyList<OrderItem> items,
        decimal deliveryFee,
        string? gstType,
        CouponRequest request,
        CancellationToken cancellationToken)
    {
        var used = await StorefrontCouponPricing.FindAsync(conn, organizationId, request, items, cancellationToken);
        if (used.Error is not null)
        {
            return (used.Error, null);
        }

        IReadOnlyList<OrderItem> all = used.Applied?.Gift is { } gift ? [.. items, gift.Given.Item] : items;
        var priced = Total(
            used.Applied?.Rule.TakeOff(all) ?? all, deliveryFee, items.Sum(i => i.Amounts.Shown), used.Applied, gstType: gstType);
        return (null, priced with { CodeNotUsed = used.CodeNotUsed, NextOffer = used.Next, GiftNotUsed = used.GiftNotUsed });
    }

    /// <summary>
    /// Saves the order, its lines and its coupon, and keeps its stock. Returns why it can't be placed, or null.
    /// The caller commits. Nothing is left behind when it rolls back.
    /// </summary>
    public static async Task<IResult?> SaveAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, NewOrder order, CancellationToken cancellationToken)
    {
        if (order.ShopperId is not null && await BrandPauses.RefuseAsync(conn, tx, order.OrganizationId, cancellationToken) is { } paused)
        {
            return paused;
        }

        var coupon = order.Priced.Coupon;
        if (coupon is not null
            && await StorefrontCouponPricing.HoldLimitedAsync(
                conn, tx, order.OrganizationId, Shopper(order), coupon, order.NeedsEveryItem, cancellationToken) is { } usedUp)
        {
            return usedUp;
        }

        await InsertOrderAsync(conn, tx, order, cancellationToken);
        await InsertLinesAsync(conn, tx, order, cancellationToken);
        if (order.Business is { } business)
        {
            await RememberBusinessAsync(conn, tx, order, business, cancellationToken);
        }

        if (coupon is not null)
        {
            await StorefrontCouponPricing.InsertRedemptionAsync(
                conn, tx, order.OrganizationId, order.Id, Shopper(order), coupon, cancellationToken);
        }

        if (order.NeedsEveryItem && await KeepEveryItemAsync(conn, tx, order, cancellationToken) is { } notEnough)
        {
            return NotEnough(notEnough);
        }

        await TellShopAsync(conn, tx, order.ShopTake, cancellationToken);
        return null;
    }

    /// <summary>Notes what Shopify took for an order, together with the order, so what it took and what we sold never disagree.</summary>
    /// <param name="take">From <see cref="Integrations.ShopTake.RequestId"/>. Null when Shopify wasn't asked.</param>
    public static async Task TellShopAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid? take, CancellationToken cancellationToken)
    {
        if (take is { } requestId)
        {
            await using var tell = EndpointHelpers.Sql(conn, tx, "select private.tell_shop_take(@id)");
            tell.Parameters.AddWithValue("id", requestId);
            await tell.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public static IResult NotEnough(string detail) =>
        Results.Problem(detail, statusCode: StatusCodes.Status409Conflict, title: "Cannot check out");

    /// <summary>Reads rows of name and how many are left. Null when there are none.</summary>
    public static async Task<string?> ReadNotEnoughAsync(NpgsqlCommand cmd, CancellationToken cancellationToken)
    {
        var items = new List<(string Name, int Left)>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add((reader.GetString(0).Trim(), reader.GetInt32(1)));
        }

        return NotEnoughText(items);
    }

    public static string? NotEnoughText(IEnumerable<(string Name, int Left)> items)
    {
        var text = string.Join(" ", items.Select(item => item.Left switch
        {
            <= 0 => $"{item.Name} is sold out.",
            1 => $"Only 1 of {item.Name} is left.",
            var left => $"Only {left} of {item.Name} are left.",
        }));
        return text.Length == 0 ? null : text;
    }

    private static Guid Shopper(NewOrder order) =>
        order.ShopperId ?? throw new InvalidOperationException("Only a shopper's order can use a coupon or replace an unpaid one.");

    /// <summary>So nobody types it again for this customer. What's already kept for them stays.</summary>
    private static async Task RememberBusinessAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, NewOrder order, BillBuyerBusiness business, CancellationToken cancellationToken)
    {
        await using var save = EndpointHelpers.Sql(conn, tx, """
            update public.customers
            set tax_identifier = @gst_number, company_name = coalesce(nullif(btrim(company_name), ''), @business), updated_at = now()
            where id = @customer_id and organization_id = @org_id and nullif(btrim(tax_identifier), '') is null
            """);
        save.Parameters
            .AddTyped("gst_number", NpgsqlDbType.Varchar, business.GstNumber)
            .AddTyped("business", NpgsqlDbType.Varchar, business.Name)
            .AddTyped("customer_id", NpgsqlDbType.Uuid, order.CustomerId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, order.OrganizationId);
        await save.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertOrderAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, NewOrder order, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            await tx.SaveAsync("order_number", cancellationToken);
            try
            {
                await using var insert = EndpointHelpers.Sql(conn, tx, """
                    insert into public.sales_orders (
                        id, organization_id, facility_id, customer_id, customer_location_id, order_number,
                        status, payment_status, payment_method, channel,
                        order_date, target_delivery_date, delivery_route_code, currency,
                        subtotal_amount, discount_amount, tax_amount, total_amount, refunded_amount, reduced_amount,
                        delivery_recipient_name, delivery_phone, delivery_email,
                        delivery_address_line1, delivery_address_line2, delivery_city, delivery_state_province, delivery_postal_code,
                        delivery_country, delivery_instructions, delivery_latitude, delivery_longitude, delivery_geocoded_address,
                        assigned_driver_user_id, customer_notes, internal_notes, updated_by_user_id, consumer_user_id, app_scope, client_request_id, pay_by,
                        billing_name, billing_tax_identifier,
                        delivery_choice, carried_by, delivery_zone_id, delivery_slot_id, promised_from, promised_until)
                    values (
                        @id, @org_id, @facility_id, @customer_id, @location_id, coalesce(@number, public.next_order_number(@org_id, @prefix)),
                        @status, @payment_status, @method, @channel,
                        @order_date, @delivery_date, @route, @currency,
                        @subtotal, @discount, @tax, @total, @refunded, @refunded,
                        @recipient, @phone, @email,
                        @line1, @line2, @city, @state, @postal,
                        @country, @instructions, @lat, @lng, @geocoded,
                        @driver_id, @customer_notes, @internal_notes, @user_id, @shopper_id, @scope, @request_id, now() + @pay_within,
                        @business, @gst_number,
                        @choice, @carried_by, @zone_id, @slot_id, @promised_from, @promised_until)
                    """);
                var (header, address) = (order.Priced.Header, order.Address);
                insert.Parameters.AddWithValue("id", order.Id);
                insert.Parameters.AddWithValue("org_id", order.OrganizationId);
                insert.Parameters.AddWithValue("facility_id", order.FacilityId);
                insert.Parameters.AddWithValue("customer_id", order.CustomerId);
                insert.Parameters.AddTyped("location_id", NpgsqlDbType.Uuid, order.CustomerLocationId);
                insert.Parameters.AddTyped("number", NpgsqlDbType.Varchar, order.Number);
                insert.Parameters.AddWithValue("prefix", order.NumberPrefix);
                insert.Parameters.AddWithValue("status", order.Status);
                insert.Parameters.AddWithValue("payment_status", order.PaymentStatus);
                insert.Parameters.AddTyped("method", NpgsqlDbType.Text, order.PaymentMethod);
                insert.Parameters.AddWithValue("channel", order.Channel);
                insert.Parameters.AddWithValue("order_date", order.OrderDate);
                insert.Parameters.AddWithValue("delivery_date", order.DeliveryDate);
                insert.Parameters.AddTyped("route", NpgsqlDbType.Varchar, order.RouteCode);
                insert.Parameters.AddWithValue("currency", order.Currency);
                insert.Parameters.AddWithValue("subtotal", header.Subtotal);
                insert.Parameters.AddWithValue("discount", header.Discount);
                insert.Parameters.AddWithValue("tax", header.Tax);
                insert.Parameters.AddWithValue("total", header.Total);
                insert.Parameters.AddWithValue("refunded", order.Refunded);
                insert.Parameters.AddWithValue("recipient", address.Recipient);
                insert.Parameters.AddTyped("phone", NpgsqlDbType.Varchar, address.Phone);
                insert.Parameters.AddTyped("email", NpgsqlDbType.Varchar, address.Email);
                insert.Parameters.AddWithValue("line1", address.Line1);
                insert.Parameters.AddTyped("line2", NpgsqlDbType.Varchar, address.Line2);
                insert.Parameters.AddWithValue("city", address.City);
                insert.Parameters.AddTyped("state", NpgsqlDbType.Varchar, StateOf(address));
                insert.Parameters.AddWithValue("postal", address.PostalCode);
                insert.Parameters.AddWithValue("country", address.Country);
                insert.Parameters.AddTyped("instructions", NpgsqlDbType.Text, address.Instructions);
                insert.Parameters.AddTyped("lat", NpgsqlDbType.Numeric, address.Latitude);
                insert.Parameters.AddTyped("lng", NpgsqlDbType.Numeric, address.Longitude);
                insert.Parameters.AddTyped("geocoded", NpgsqlDbType.Text, address.Geocoded);
                insert.Parameters.AddTyped("driver_id", NpgsqlDbType.Uuid, order.DriverId);
                insert.Parameters.AddTyped("customer_notes", NpgsqlDbType.Text, order.CustomerNotes);
                insert.Parameters.AddTyped("internal_notes", NpgsqlDbType.Text, order.InternalNotes);
                insert.Parameters.AddTyped("user_id", NpgsqlDbType.Uuid, order.UserId);
                insert.Parameters.AddTyped("shopper_id", NpgsqlDbType.Uuid, order.ShopperId);
                insert.Parameters.AddTyped("scope", NpgsqlDbType.Text, order.AppScope);
                insert.Parameters.AddTyped("request_id", NpgsqlDbType.Uuid, order.ClientRequestId);
                insert.Parameters.AddTyped("pay_within", NpgsqlDbType.Interval, order.PayWithin);
                insert.Parameters.AddTyped("business", NpgsqlDbType.Varchar, order.Business?.Name);
                insert.Parameters.AddTyped("gst_number", NpgsqlDbType.Varchar, order.Business?.GstNumber);
                insert.Parameters.AddTyped("choice", NpgsqlDbType.Text, order.Promise?.Choice);
                insert.Parameters.AddTyped("carried_by", NpgsqlDbType.Text, order.Promise?.CarriedBy);
                insert.Parameters.AddTyped("zone_id", NpgsqlDbType.Uuid, order.Promise?.AreaId);
                insert.Parameters.AddTyped("slot_id", NpgsqlDbType.Uuid, order.Promise?.SlotId);
                insert.Parameters.AddTyped("promised_from", NpgsqlDbType.TimestampTz, order.Promise?.From);
                insert.Parameters.AddTyped("promised_until", NpgsqlDbType.TimestampTz, order.Promise?.Until);
                await insert.ExecuteNonQueryAsync(cancellationToken);
                return;
            }
            catch (PostgresException exception) when (
                order.Number is null
                && attempt < MaxNumberAttempts
                && exception is { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "uq_sales_orders_org_number" })
            {
                // Someone else took the number between drawing it and saving it.
                await tx.RollbackAsync("order_number", cancellationToken);
            }
        }
    }

    /// <summary>
    /// The state decides which GST an order has, and apps don't ask for it, so the PIN code says. An address that's
    /// already on the map is left as it was found, or it would be looked up again.
    /// </summary>
    private static string? StateOf(OrderAddress address) =>
        EndpointHelpers.TrimOrNull(address.StateProvince)
        ?? (address is { Country: "IN", Geocoded: null } ? IndianStates.ForPin(address.PostalCode) : null);

    private static async Task InsertLinesAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, NewOrder order, CancellationToken cancellationToken)
    {
        await using var insert = EndpointHelpers.Sql(conn, tx, """
            insert into public.sales_order_lines (
                organization_id, sales_order_id, line_number, product_id, line_kind, product_name, product_sku,
                quantity_ordered, quantity_allocated, unit_price, tax_rate_percent, price_includes_tax, discount_percent, notes,
                external_line_id, is_gift, unit, updated_by_user_id)
            select @org_id, @order_id, l.number, l.product_id, l.kind, l.name, l.sku,
                   l.quantity, case when l.kind = @fee_kind then 1 else 0 end, l.price, l.tax, l.tax_inside, l.discount, l.notes,
                   l.shop_line_id, l.is_gift, l.unit, @user_id
            from unnest(@product_ids, @kinds, @names, @skus, @quantities, @prices, @taxes, @taxes_inside, @discounts, @notes, @shop_line_ids, @gifts,
                        @units)
                with ordinality as l(product_id, kind, name, sku, quantity, price, tax, tax_inside, discount, notes, shop_line_id, is_gift, unit,
                                     number)
            """);
        var lines = order.Priced.Lines;
        insert.Parameters.AddWithValue("org_id", order.OrganizationId);
        insert.Parameters.AddWithValue("order_id", order.Id);
        insert.Parameters.AddWithValue("fee_kind", SalesOrderLineKinds.DeliveryFee);
        insert.Parameters.AddTyped("user_id", NpgsqlDbType.Uuid, order.UserId);
        insert.Parameters.AddWithValue("product_ids", lines.Select(l => l.ProductId).ToArray());
        insert.Parameters.AddWithValue("kinds", lines.Select(l => l.Kind).ToArray());
        insert.Parameters.AddWithValue("names", lines.Select(l => l.Name).ToArray());
        insert.Parameters.AddWithValue("skus", lines.Select(l => l.Sku).ToArray());
        insert.Parameters.AddWithValue("quantities", lines.Select(l => l.Quantity).ToArray());
        insert.Parameters.AddWithValue("prices", lines.Select(l => l.Amounts.UnitPrice).ToArray());
        insert.Parameters.AddWithValue("taxes", lines.Select(l => l.Amounts.TaxRatePercent).ToArray());
        insert.Parameters.AddWithValue("taxes_inside", lines.Select(l => l.Amounts.PriceIncludesTax).ToArray());
        insert.Parameters.AddWithValue("discounts", lines.Select(l => l.Amounts.DiscountPercent).ToArray());
        insert.Parameters.AddTyped("notes", NpgsqlDbType.Array | NpgsqlDbType.Text, lines.Select(l => l.Note).ToArray());
        insert.Parameters.AddTyped("shop_line_ids", NpgsqlDbType.Array | NpgsqlDbType.Text, lines.Select(l => l.ShopLineId).ToArray());
        insert.Parameters.AddWithValue("gifts", lines.Select(l => l.IsGift).ToArray());
        insert.Parameters.AddTyped("units", NpgsqlDbType.Array | NpgsqlDbType.Text, lines.Select(l => l.Amounts.Unit).ToArray());
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Keeps everything a new basket needs, or returns what there isn't enough of. An earlier order
    /// this shopper never paid for is replaced by this one, so its items count as theirs.
    /// </summary>
    private static async Task<string?> KeepEveryItemAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, NewOrder order, CancellationToken cancellationToken)
    {
        // Orders first and then their sizes, all at once: the order every other change takes its locks in.
        await using (var replace = EndpointHelpers.Sql(conn, tx, """
            with earlier as materialized (
                select id from public.sales_orders
                where organization_id = @org_id and consumer_user_id = @user_id and id <> @order_id
                  and status = 'draft' and pay_by is not null and payment_status = 'pending'
                order by id
                for update),
            locked as materialized (
                select private.lock_order_stock((select array_agg(id) from earlier) || @order_id)
                where exists (select 1 from earlier))
            update public.sales_orders so
            set status = 'cancelled', fulfillment_status = 'cancelled', unpaid_cancelled_at = now()
            from earlier, (select count(*) from locked) as after_locks
            where so.id = earlier.id
            """))
        {
            replace.Parameters.AddWithValue("org_id", order.OrganizationId);
            replace.Parameters.AddWithValue("user_id", Shopper(order));
            replace.Parameters.AddWithValue("order_id", order.Id);
            await replace.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var keep = EndpointHelpers.Sql(conn, tx, """
            select product_name, left_to_sell from private.keep_checkout_stock(@order_id)
            """);
        keep.Parameters.AddWithValue("order_id", order.Id);
        return await ReadNotEnoughAsync(keep, cancellationToken);
    }
}
