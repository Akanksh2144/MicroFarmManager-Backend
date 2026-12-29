using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using MicroFarmManager.Api.Security;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>One delivery area's terms as they apply to an outlet.</summary>
/// <param name="DeliveryDays">0 (Sunday) to 6.</param>
public sealed record FarmOutletZone(
    string Name,
    short[] DeliveryDays,
    short CutoffDaysBefore,
    TimeOnly CutoffTime,
    decimal MinimumOrder,
    decimal DeliveryFee,
    decimal? FreeDeliveryAbove);

/// <summary>
/// A farm as it serves one of a buyer's approved outlets: the customer location it keeps for
/// the outlet, the prices and payment terms it set there, and its delivery area.
/// </summary>
/// <param name="LocalNow">The time at the facility that serves the outlet.</param>
/// <param name="CreditLimit">The limit this outlet's orders count against, null when none is set.</param>
public sealed record FarmOutlet(
    Guid OrganizationId,
    string FarmName,
    string? FarmLogoUrl,
    Guid CustomerId,
    string CustomerName,
    string? CustomerEmail,
    Guid CustomerLocationId,
    Guid BuyerLocationId,
    string OutletName,
    string AddressLine1,
    string? AddressLine2,
    string City,
    string? StateProvince,
    string PostalCode,
    string Country,
    string? ContactName,
    string? Phone,
    string? Instructions,
    string Currency,
    string PaymentTerms,
    int? PaymentTermsDays,
    string BillingMode,
    decimal? CreditLimit,
    decimal Discount,
    FarmOutletZone? Zone,
    Guid FacilityId,
    DateTime LocalNow,
    IReadOnlyList<string> PaymentProviders,
    string? UpiId = null)
{
    /// <summary>prepay, on_delivery or credit: how the farm wants this outlet to pay.</summary>
    public string PaymentMode => BuyerCatalogEndpoints.PaymentModeFor(PaymentTerms);

    public DateOnly Today => DateOnly.FromDateTime(LocalNow);

    /// <summary>When orders for a delivery date close, in farm time.</summary>
    public DateTime CutoffFor(DateOnly delivery) => Zone is { } zone
        ? delivery.AddDays(-zone.CutoffDaysBefore).ToDateTime(zone.CutoffTime)
        : delivery.AddDays(-1).ToDateTime(new TimeOnly(23, 59));

    public bool Delivers(DateOnly delivery) =>
        delivery > Today
        && (Zone is not { DeliveryDays.Length: > 0 } zone || zone.DeliveryDays.Contains((short)delivery.DayOfWeek))
        && CutoffFor(delivery) > LocalNow;

    /// <summary>The next delivery dates whose cutoff has not passed.</summary>
    public List<DateOnly> OpenDates(int count = 8)
    {
        var dates = new List<DateOnly>();
        for (var i = 1; i <= 42 && dates.Count < count; i++)
        {
            var day = Today.AddDays(i);
            if (Delivers(day))
            {
                dates.Add(day);
            }
        }

        return dates;
    }

    /// <summary>The area's fee, waived once the order (after discounts, before tax) reaches the free-delivery amount.</summary>
    public decimal DeliveryFeeFor(decimal netSubtotal) =>
        Zone is not { } zone || (zone.FreeDeliveryAbove is { } free && netSubtotal >= free) ? 0m : zone.DeliveryFee;
}

/// <summary>What a farm sells to one of a buyer's outlets, at that outlet's prices and terms.</summary>
public static class BuyerCatalogEndpoints
{
    public static class PaymentModes
    {
        public const string Prepay = "prepay";
        public const string OnDelivery = "on_delivery";
        public const string Credit = "credit";
    }

    private const int MaxProducts = 2000;

    public static IEndpointRouteBuilder MapBuyerCatalogEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/buyer/farms/{orgId:guid}/catalog", GetAsync)
            .RequireAuthorization()
            .WithName("GetBuyerFarmCatalog");
        return app;
    }

    public static string PaymentModeFor(string paymentTerms) => paymentTerms switch
    {
        "prepaid" => PaymentModes.Prepay,
        "net" or "custom" => PaymentModes.Credit,
        _ => PaymentModes.OnDelivery,
    };

    private static async Task<IResult> GetAsync(
        Guid orgId,
        Guid? locationId,
        string? channel,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, null, user, cancellationToken) is not { } member)
        {
            return OrganizationAuthorization.CallerId(user) is null ? Results.Unauthorized() : BuyerAccess.NoBusiness();
        }

        if (locationId is not { } location)
        {
            return EndpointHelpers.Invalid("locationId", "Pick the outlet you are ordering for.");
        }

        if (!BuyerAccess.Covers(member.LocationIds, location))
        {
            return BuyerAccess.NotAllowed("You can only see prices for your own outlets.");
        }

        if (await LoadOutletAsync(conn, null, orgId, member.BusinessId, location, cancellationToken) is not { } outlet)
        {
            return NotServed();
        }

        var publish = (channel ?? "tatsoi").Trim().ToLowerInvariant() switch
        {
            "tatsoi" => "publish_tatsoi",
            "shiso" => "publish_shiso",
            "branded" => "publish_branded",
            _ => null,
        };
        if (publish is null)
        {
            return EndpointHelpers.Invalid("channel", "Channel must be tatsoi, shiso, or branded.");
        }

        if (publish == "publish_branded")
        {
            await using var status = new NpgsqlCommand(
                "select branded_app_status from public.organizations where id = @org_id", conn);
            status.Parameters.AddWithValue("org_id", orgId);
            if (await status.ExecuteScalarAsync(cancellationToken) is not "active")
            {
                return Results.NotFound();
            }
        }

        var products = await LoadProductsAsync(conn, null, outlet, null, cancellationToken, publish);
        var (outstanding, overdue) = await BalanceAsync(conn, null, outlet, cancellationToken);
        return Results.Ok(new BuyerCatalogResponse(
            outlet.OrganizationId,
            outlet.FarmName,
            outlet.FarmLogoUrl,
            outlet.BuyerLocationId,
            outlet.OutletName,
            outlet.Currency,
            outlet.Zone is { } zone
                ? new BuyerCatalogTerms(
                    zone.Name,
                    zone.DeliveryDays,
                    zone.CutoffDaysBefore,
                    zone.CutoffTime.ToString("HH:mm", CultureInfo.InvariantCulture),
                    zone.MinimumOrder,
                    zone.DeliveryFee,
                    zone.FreeDeliveryAbove)
                : null,
            outlet.OpenDates().Select(d => new BuyerDeliveryDate(d, outlet.CutoffFor(d))).ToList(),
            PaymentFor(outlet, outstanding, overdue),
            products.Values.OrderBy(p => p.Category).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList()));
    }

    public static BuyerPaymentTerms PaymentFor(FarmOutlet outlet, decimal outstanding, decimal overdue) => new(
        outlet.PaymentMode,
        outlet.PaymentMode == PaymentModes.Credit ? outlet.PaymentTermsDays ?? 0 : null,
        outlet.CreditLimit,
        outlet.CreditLimit is null ? 0m : outstanding,
        outlet.CreditLimit is { } limit ? Math.Max(0m, limit - outstanding) : null,
        outlet.PaymentProviders.Count > 0,
        outlet.PaymentProviders,
        overdue,
        outlet.PaymentMode == PaymentModes.Credit && overdue > 0,
        outlet.UpiId);

    /// <summary>
    /// A select expression: the farm's payment gateways the app can charge, as a sorted text[].
    /// Connected Razorpay or Stripe keys are enough; webhook delivery is confirmed separately in Settings.
    /// </summary>
    public static string PaymentProvidersSql(string organizationIdColumn) => $"""
        array(select ic.provider::text from public.integration_connections ic
              where ic.organization_id = {organizationIdColumn}
                and ((ic.provider = 'razorpay' and ic.credential_type = 'razorpay_keys')
                     or (ic.provider = 'stripe' and ic.credential_type = 'stripe_keys'))
              order by ic.provider)
        """;

    public static IResult NotServed() => Results.Problem(
        "This farm does not deliver to that outlet yet.",
        statusCode: StatusCodes.Status404NotFound,
        title: "Not connected");

    /// <summary>
    /// The farm's copy of the outlet, when the farm approved it for this business and it is
    /// still active.
    /// </summary>
    public static async Task<FarmOutlet?> LoadOutletAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid orgId,
        Guid businessId,
        Guid buyerLocationId,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand($"""
            select o.id, o.name, o.logo_url, c.id, c.name, nullif(btrim(coalesce(c.email, c.billing_email)), ''),
                   cl.id, cl.buyer_location_id, cl.name, cl.address_line1, cl.address_line2, cl.city, cl.state_province,
                   cl.postal_code, cl.country, cl.contact_name, cl.phone, cl.instructions,
                   coalesce(nullif(btrim(c.currency), ''), o.currency),
                   coalesce(cl.payment_terms, c.payment_terms)::text,
                   coalesce(cl.payment_terms_days, c.payment_terms_days)::int,
                   c.billing_mode,
                   case when c.billing_mode = 'per_location' then coalesce(cl.credit_limit, nullif(c.credit_limit, 0))
                        else nullif(c.credit_limit, 0) end,
                   coalesce(cl.standard_discount_percent, nullif(c.standard_discount_percent, 0), g.standard_discount_percent, 0),
                   z.name, z.delivery_days, z.cutoff_days_before, z.cutoff_time, z.minimum_order_amount, z.delivery_fee,
                   z.free_delivery_above,
                   f.id,
                   (now() at time zone coalesce(nullif(f.timezone, ''), nullif(o.timezone, ''), 'UTC')),
                   {PaymentProvidersSql("o.id")},
                   o.upi_id
            from public.customer_locations cl
            join public.customers c on c.id = cl.customer_id and c.is_active
            join public.organizations o on o.id = cl.organization_id and o.status = 'active'
            left join public.customer_groups g on g.id = c.group_id
            left join public.delivery_zones z on z.id = cl.delivery_zone_id and z.is_active
            join lateral (
                select fa.id, fa.timezone from public.facilities fa
                where fa.organization_id = o.id and fa.is_active
                order by (fa.id = z.facility_id) desc nulls last, fa.is_primary desc, fa.created_at
                limit 1
            ) f on true
            where cl.organization_id = @org_id and cl.buyer_location_id = @location_id and cl.status = 'active'
              and exists (
                  select 1 from public.buyer_connection_request_locations rl
                  join public.buyer_connection_requests r on r.id = rl.request_id
                  where rl.customer_location_id = cl.id and rl.decision = 'approved'
                    and r.buyer_business_id = @business_id and r.status = 'approved')
            order by cl.created_at
            limit 1
            """, conn, tx);
        cmd.Parameters.AddWithValue("org_id", orgId);
        cmd.Parameters.AddWithValue("location_id", buyerLocationId);
        cmd.Parameters.AddWithValue("business_id", businessId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
        var zone = reader.IsDBNull(24)
            ? null
            : new FarmOutletZone(
                reader.GetString(24),
                reader.GetFieldValue<short[]>(25),
                reader.GetInt16(26),
                reader.GetFieldValue<TimeOnly>(27),
                reader.GetDecimal(28),
                reader.GetDecimal(29),
                reader.IsDBNull(30) ? null : reader.GetDecimal(30));
        return new FarmOutlet(
            reader.GetGuid(0),
            reader.GetString(1),
            Text(2),
            reader.GetGuid(3),
            reader.GetString(4),
            Text(5),
            reader.GetGuid(6),
            reader.GetGuid(7),
            reader.GetString(8),
            reader.GetString(9),
            Text(10),
            reader.GetString(11),
            Text(12),
            reader.GetString(13),
            reader.GetString(14).Trim(),
            Text(15),
            Text(16),
            Text(17),
            reader.GetString(18).Trim(),
            reader.GetString(19),
            reader.IsDBNull(20) ? null : reader.GetInt32(20),
            reader.GetString(21),
            reader.IsDBNull(22) ? null : reader.GetDecimal(22),
            reader.GetDecimal(23),
            zone,
            reader.GetGuid(31),
            reader.GetDateTime(32),
            reader.GetFieldValue<string[]>(33),
            Text(34));
    }

    /// <summary>The farm's active products in the outlet's currency, priced for the outlet.</summary>
    public static async Task<Dictionary<Guid, BuyerProductResponse>> LoadProductsAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        FarmOutlet outlet,
        Guid[]? only,
        CancellationToken cancellationToken,
        string publishColumn = "publish_tatsoi")
    {
        if (publishColumn is not ("publish_tatsoi" or "publish_shiso" or "publish_branded"))
        {
            throw new ArgumentOutOfRangeException(nameof(publishColumn));
        }

        await using var cmd = new NpgsqlCommand($"""
            select p.id, p.name, p.sku, p.product_type::text, p.target_net_weight_grams, p.unit_price, p.tax_rate_percent,
                   p.description, p.expected_shelf_life_days, p.sold_out, p.back_on,
                   nullif(private.product_price_on(p.unit_price, p.sale_price, p.sale_starts_on, p.sale_ends_on, @today), p.unit_price),
                   coalesce((
                       select jsonb_agg(img.public_url
                                        order by private.size_photo_rank(img.option_position, img.option_value, p.option1, p.option2, p.option3),
                                                 img.sort_order)::text
                       from public.product_group_images img
                       where img.group_id = p.group_id and img.organization_id = p.organization_id), '[]'),
                   coalesce((
                       select jsonb_agg(jsonb_build_object('label', f.label, 'value', f.value) order by f.position)::text
                       from public.product_group_facts f
                       where f.group_id = p.group_id and f.organization_id = p.organization_id), '[]'),
                   p.price_includes_tax, p.mrp, p.group_id, p.net_amount, p.net_unit, p.pack_count
            from public.products p
            where p.organization_id = @org_id and p.is_active and p.currency = @currency
              and p.{publishColumn}
              and (@only::uuid[] is null or p.id = any(@only))
            order by p.name, p.size_order
            limit {MaxProducts}
            """, conn, tx);
        cmd.Parameters.AddWithValue("org_id", outlet.OrganizationId);
        cmd.Parameters.AddWithValue("currency", outlet.Currency);
        cmd.Parameters.AddWithValue("today", outlet.Today);
        cmd.Parameters.AddTyped("only", NpgsqlDbType.Array | NpgsqlDbType.Uuid, only);
        var products = new Dictionary<Guid, BuyerProductResponse>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var type = reader.GetString(3);
            var listPrice = OrderAmounts.Money(reader.GetDecimal(5));
            var sale = reader.IsDBNull(11) ? (decimal?)null : OrderAmounts.Money(reader.GetDecimal(11));
            var selling = sale ?? listPrice;
            products[reader.GetGuid(0)] = new BuyerProductResponse(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetString(2),
                CategoryFor(type),
                type == "live_tray" ? "live_tray" : "fresh_cut",
                ProductAmounts.Label(
                    reader.IsDBNull(17) ? null : reader.GetDecimal(17), reader.IsDBNull(18) ? null : reader.GetString(18), reader.GetInt16(19)) ?? "Each",
                OrderAmounts.Money(selling * (1 - OrderAmounts.Money(outlet.Discount) / 100m)),
                listPrice,
                reader.GetDecimal(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetInt16(8),
                reader.GetBoolean(9),
                reader.IsDBNull(10) ? null : reader.GetFieldValue<DateOnly>(10),
                SalePrice: sale,
                Images: JsonSerializer.Deserialize<List<string>>(reader.GetString(12)) ?? [],
                Facts: JsonSerializer.Deserialize<List<BuyerProductFact>>(reader.GetString(13), BuyerJson) ?? [],
                PriceIncludesTax: reader.GetBoolean(14),
                Mrp: reader.IsDBNull(15) ? null : reader.GetDecimal(15),
                GroupId: reader.GetGuid(16));
        }

        return products;
    }

    private static readonly JsonSerializerOptions BuyerJson = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// What the outlet (or, under one account, the whole customer) already owes the farm,
    /// counting orders still waiting for the farm to confirm them.
    /// </summary>
    public static async Task<decimal> OutstandingAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, FarmOutlet outlet, CancellationToken cancellationToken) =>
        (await BalanceAsync(conn, tx, outlet, cancellationToken)).Outstanding;

    /// <summary>
    /// What the outlet (or the whole customer, under one account) owes, as <see cref="OutstandingAsync"/>,
    /// and how much of it is on invoices past their due date.
    /// </summary>
    public static async Task<(decimal Outstanding, decimal Overdue)> BalanceAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, FarmOutlet outlet, CancellationToken cancellationToken)
    {
        var perOutlet = outlet.BillingMode == "per_location";
        var balances = await CustomerLocationEndpoints.OutletBalancesAsync(conn, tx, outlet.OrganizationId, outlet.CustomerId, cancellationToken);
        var mine = perOutlet ? balances.Where(b => b.LocationId == outlet.CustomerLocationId).ToList() : balances;
        var owed = mine.Sum(b => b.Outstanding);
        var overdue = mine.Sum(b => b.Overdue);

        await using var drafts = new NpgsqlCommand("""
            select coalesce(sum(total_amount), 0) from public.sales_orders
            where organization_id = @org_id and customer_id = @customer_id
              and (not @per_outlet or customer_location_id = @location_id)
              and status = 'draft' and payment_status in ('pending', 'partially_paid')
            """, conn, tx);
        drafts.Parameters.AddWithValue("org_id", outlet.OrganizationId);
        drafts.Parameters.AddWithValue("customer_id", outlet.CustomerId);
        drafts.Parameters.AddWithValue("per_outlet", perOutlet);
        drafts.Parameters.AddWithValue("location_id", outlet.CustomerLocationId);
        return (owed + (decimal)(await drafts.ExecuteScalarAsync(cancellationToken))!, overdue);
    }

    private static string CategoryFor(string productType) => productType switch
    {
        "single_variety_cut" => "Microgreens",
        "blend_mix_cut" => "Mixes",
        "live_tray" => "Live trays",
        "bulk_cut" => "Bulk",
        _ => "Other",
    };
}

/// <param name="Price">This outlet's price per unit, after its discount.</param>
/// <param name="ListPrice">The farm's price before the outlet's discount.</param>
/// <param name="SoldOut">The farm has none for now; it cannot be ordered.</param>
/// <param name="BackOn">When the farm expects it again, if it said.</param>
/// <param name="Watching">The caller asked to be told when it is back for this outlet.</param>
public sealed record BuyerProductResponse(
    Guid Id,
    string Name,
    string Sku,
    string Category,
    string Form,
    string Unit,
    decimal Price,
    decimal ListPrice,
    decimal TaxRatePercent,
    string? Description,
    short? ShelfLifeDays,
    bool SoldOut = false,
    DateOnly? BackOn = null,
    bool Watching = false,
    decimal? SalePrice = null,
    IReadOnlyList<string>? Images = null,
    IReadOnlyList<BuyerProductFact>? Facts = null,
    bool PriceIncludesTax = false,
    decimal? Mrp = null,
    Guid? GroupId = null)
{
    /// <summary>What an order charges before the outlet discount: the sale price while it is on, otherwise the list price.</summary>
    public decimal SellingPrice => SalePrice ?? ListPrice;
}

public sealed record BuyerProductFact(string Label, string Value);

/// <param name="DeliveryDays">0 (Sunday) to 6.</param>
/// <param name="CutoffTime">Farm time, HH:mm.</param>
public sealed record BuyerCatalogTerms(
    string AreaName,
    short[] DeliveryDays,
    short CutoffDaysBefore,
    string CutoffTime,
    decimal MinimumOrder,
    decimal DeliveryFee,
    decimal? FreeDeliveryAbove);

/// <param name="CutoffAt">Farm time.</param>
public sealed record BuyerDeliveryDate(DateOnly Date, DateTime CutoffAt);

/// <param name="Mode">prepay, on_delivery or credit.</param>
/// <param name="OnlinePayment">The farm takes payment in the app (Razorpay's webhook is live, or Stripe is connected).</param>
/// <param name="PaymentProviders">razorpay and/or stripe.</param>
/// <param name="Overdue">What the outlet owes on invoices past their due date.</param>
/// <param name="CreditPaused">Credit terms are paused by an overdue invoice: new orders are billed on delivery until it is paid.</param>
/// <param name="UpiId">The farm's UPI ID for paying it directly, then reporting the payment on the invoice.</param>
public sealed record BuyerPaymentTerms(
    string Mode,
    int? NetDays,
    decimal? CreditLimit,
    decimal Outstanding,
    decimal? Available,
    bool OnlinePayment,
    IReadOnlyList<string> PaymentProviders,
    decimal Overdue = 0,
    bool CreditPaused = false,
    string? UpiId = null);

public sealed record BuyerCatalogResponse(
    Guid FarmId,
    string FarmName,
    string? FarmLogoUrl,
    Guid LocationId,
    string LocationName,
    string Currency,
    BuyerCatalogTerms? Terms,
    IReadOnlyList<BuyerDeliveryDate> DeliveryDates,
    BuyerPaymentTerms Payment,
    IReadOnlyList<BuyerProductResponse> Products);
