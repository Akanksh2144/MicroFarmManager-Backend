using MicroFarmManager.Api.Orders;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// What a brand is for GST, what its bills say about it, and the number its next online bill gets. A save answers with
/// everything again, so the page never shows something old. Counters number their own bills, in the POS settings.
/// </summary>
public static class GstSettingsEndpoints
{
    private const int MaxLegalName = 150;
    private const int MaxBillNumber = 99_999;
    private const decimal SampleDelivery = 40m;

    public static IEndpointRouteBuilder MapGstSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/gst-settings").RequireAuthorization().RequireActiveMember();
        group.MapGet("/", GetAsync).WithName("GetGstSettings").RequirePermission("organization:manage", "gst:manage").Produces<GstSettingsResponse>();
        group.MapPut("/", SaveAsync).WithName("SaveGstSettings").RequirePermission("gst:manage")
            .Produces<GstSettingsResponse>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);
        return app;
    }

    private static async Task<IResult> GetAsync(
        [FromServices] ITenantContext tenant, [FromServices] NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        return Results.Ok(await LoadAsync(conn, null, tenant.FarmId.Value, cancellationToken));
    }

    private static async Task<IResult> SaveAsync(
        GstSettingsRequest request,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] IPermissionChecker permissions,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        var scope = await FacilityAccess.GetScopeAsync(permissions, cancellationToken);
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, caller.UserId, async (conn, tx) =>
        {
            var now = await LoadAsync(conn, tx, orgId, cancellationToken);
            var number = EndpointHelpers.TrimOrNull(request.GstNumber)?.ToUpperInvariant();
            var address = Tidy(request.Address);
            var errors = Check(request, now, number, address);
            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            await using (var save = EndpointHelpers.Sql(conn, tx, """
                update public.organizations
                set gst_type = @gst_type,
                    -- A brand that isn't registered may have its PAN here.
                    tax_id = case when @gst_type = 'unregistered' then tax_id else @gst_number end,
                    legal_name = case when @legal_name is null then legal_name else nullif(@legal_name, '') end,
                    fssai = case when @fssai is null then fssai else nullif(@fssai, '') end,
                    default_tax_rate_percent = coalesce(@rate, default_tax_rate_percent),
                    bill_shop_orders = coalesce(@shop_orders, bill_shop_orders)
                where id = @org_id
                """))
            {
                save.Parameters
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("gst_type", NpgsqlDbType.Text, request.GstType)
                    .AddTyped("gst_number", NpgsqlDbType.Text, number)
                    .AddTyped("legal_name", NpgsqlDbType.Text, request.LegalName?.Trim())
                    .AddTyped("fssai", NpgsqlDbType.Text, request.Fssai?.Trim())
                    .AddTyped("rate", NpgsqlDbType.Numeric, request.UsualTaxRatePercent)
                    .AddTyped("shop_orders", NpgsqlDbType.Boolean, request.BillShopOrders);
                await save.ExecuteNonQueryAsync(cancellationToken);
            }

            if (address is not null && address != Tidy(now.Address))
            {
                if (now.PlaceId is not { } placeId || !scope.Allows(placeId))
                {
                    return FacilityAccess.Denied();
                }

                // The place on the map is looked up again, unless someone put it there by hand.
                await using var move = EndpointHelpers.Sql(conn, tx, """
                    update public.facilities
                    set address_line1 = @line1, address_line2 = @line2, city = @city, state_province = @state, postal_code = @postal,
                        pickup_latitude = case when pickup_is_override then pickup_latitude end,
                        pickup_longitude = case when pickup_is_override then pickup_longitude end,
                        pickup_label = case when pickup_is_override then pickup_label end
                    where id = @id and organization_id = @org_id
                    """);
                move.Parameters
                    .AddTyped("id", NpgsqlDbType.Uuid, placeId)
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("line1", NpgsqlDbType.Varchar, address.Line1)
                    .AddTyped("line2", NpgsqlDbType.Varchar, address.Line2)
                    .AddTyped("city", NpgsqlDbType.Varchar, address.City)
                    .AddTyped("state", NpgsqlDbType.Varchar, address.State)
                    .AddTyped("postal", NpgsqlDbType.Varchar, address.PostalCode);
                await move.ExecuteNonQueryAsync(cancellationToken);
            }

            if (request.NextBill is { } next && next != now.NextBill.Number)
            {
                await using var carryOn = EndpointHelpers.Sql(conn, tx,
                    "select private.set_next_bill_number(@org_id, private.brand_today(@org_id), @next)");
                carryOn.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId).AddTyped("next", NpgsqlDbType.Integer, next);
                await carryOn.ExecuteNonQueryAsync(cancellationToken);
            }

            return Results.Ok(await LoadAsync(conn, tx, orgId, cancellationToken));
        }, cancellationToken);
    }

    private static Dictionary<string, string[]> Check(GstSettingsRequest request, GstSettingsResponse now, string? number, GstAddress? address)
    {
        var errors = new Dictionary<string, string[]>();
        if (request.GstType is null || !GstTypes.All.Contains(request.GstType))
        {
            errors[nameof(request.GstType)] = ["Say whether your brand is registered for GST."];
        }
        else if (request.GstType != GstTypes.Unregistered)
        {
            if (number is null)
            {
                errors[nameof(request.GstNumber)] = ["Type your GST number."];
            }
            // One saved before the last letter was checked still counts, until someone changes it.
            else if (number != now.GstNumber && (!Gstin.IsValid(number) || IndianStates.OfCode(Gstin.StateCode(number)) is null))
            {
                errors[nameof(request.GstNumber)] = ["A GST number has 15 letters and numbers, like 27AAPFU0939F1ZV."];
            }
            else if (number != now.GstNumber && !Gstin.HasRightLastLetter(number))
            {
                errors[nameof(request.GstNumber)] = ["One letter or number is wrong. Check it against your GST certificate."];
            }
        }

        if (request.LegalName is { } legal && legal.Trim().Length > MaxLegalName)
        {
            errors[nameof(request.LegalName)] = [$"Keep the name to {MaxLegalName} letters."];
        }

        if (request.Fssai is { } fssai && fssai.Trim().Length is not 0 and (< 5 or > 40))
        {
            errors[nameof(request.Fssai)] = ["An FSSAI number has 14 digits."];
        }

        if (request.UsualTaxRatePercent is { } rate && !ProductGroupRules.IsRate(rate))
        {
            errors[nameof(request.UsualTaxRatePercent)] = ["Enter a GST rate from 0 to 100."];
        }

        if (request.NextBill is { } next && next != now.NextBill.Number && (next < now.NextBill.Lowest || next > MaxBillNumber))
        {
            errors[nameof(request.NextBill)] = [now.NextBill.Lowest > 1
                ? $"Bill {now.NextBill.Lowest - 1} is already used. Type a number from {now.NextBill.Lowest} to {MaxBillNumber}."
                : $"Type a number from 1 to {MaxBillNumber}."];
        }

        if (address is not null)
        {
            void Need(string field, string? value, int most, string message)
            {
                if (value is null || value.Length > most)
                {
                    errors[$"{nameof(request.Address)}.{field}"] = [value is null ? message : $"Keep this to {most} letters."];
                }
            }

            Need(nameof(address.Line1), address.Line1, 255, "Type the address.");
            Need(nameof(address.City), address.City, 100, "Type the city.");
            Need(nameof(address.PostalCode), address.PostalCode, 20, "Type the PIN code.");
            Need(nameof(address.Line2), address.Line2 ?? string.Empty, 255, string.Empty);
            Need(nameof(address.State), address.State, 100, "Pick the state.");
        }

        return errors;
    }

    /// <summary>Null when nothing is typed, so an address nobody filled in doesn't stop the rest from saving.</summary>
    private static GstAddress? Tidy(GstAddress? address)
    {
        if (address is null)
        {
            return null;
        }

        var tidy = new GstAddress(
            EndpointHelpers.TrimOrNull(address.Line1), EndpointHelpers.TrimOrNull(address.Line2), EndpointHelpers.TrimOrNull(address.City),
            EndpointHelpers.TrimOrNull(address.State), EndpointHelpers.TrimOrNull(address.PostalCode));
        return tidy is { Line1: null, Line2: null, PostalCode: null } ? null : tidy;
    }

    private static async Task<GstSettingsResponse> LoadAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid orgId, CancellationToken cancellationToken)
    {
        await using var load = new NpgsqlCommand($"""
            select o.gst_type, o.tax_id, o.legal_name, o.name, o.logo_url, o.contact_phone, o.fssai, o.default_tax_rate_percent, o.bill_shop_orders,
                   exists (select 1 from public.integration_connections c where c.organization_id = o.id and c.provider in ('shopify', 'woocommerce') and c.disconnected_at is null),
                   coalesce(r.prefix, o.order_code), y.starts, coalesce(r.last_value, 0) + 1, coalesce(r.last_given, 0) + 1,
                   private.bill_number(coalesce(r.prefix, o.order_code), 'bill', y.starts, coalesce(r.last_value, 0) + 1), y.today,
                   (select count(*)::int from public.product_groups g
                    where g.organization_id = o.id and g.removed_at is null and {ProductGroupEndpoints.NeedsTaxRateSql}),
                   f.id, f.address_line1, f.address_line2, f.city, f.state_province, f.postal_code
            from public.organizations o
            cross join lateral (
                -- April is the first month of a tax year.
                select d.today, extract(year from d.today - interval '3 months')::int as starts
                from (select private.brand_today(o.id) as today) d
            ) y
            left join public.invoice_number_counters r on r.organization_id = o.id and r.fiscal_year_start = y.starts and r.kind = 'bill'
            left join lateral (
                select * from public.facilities p
                where p.organization_id = o.id and p.is_active
                order by p.is_primary desc, p.created_at
                limit 1
            ) f on true
            where o.id = @org_id;

            -- Two of its own products to try a bill with, the ones with GST first.
            select s.name, s.hsn_sac_code, s.price, s.price_includes_tax, s.rate
            from (
                select distinct on (g.id) g.id, p.name, p.hsn_sac_code, p.price_includes_tax, p.unit_price as price,
                       coalesce(g.tax_rate_percent, o.default_tax_rate_percent) as rate, g.created_at
                from public.product_groups g
                join public.organizations o on o.id = g.organization_id
                join public.products p on p.group_id = g.id and p.organization_id = g.organization_id
                where g.organization_id = @org_id and g.removed_at is null and p.is_active and p.unit_price > 0 and btrim(p.currency) = 'INR'
                  and p.loose_unit is null
                order by g.id, p.size_order, p.id
            ) s
            order by s.rate > 0 desc, s.created_at, s.id
            limit 2;
            """, conn, tx);
        load.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        await using var reader = await load.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        string? Text(int i) => reader.IsDBNull(i) ? null : EndpointHelpers.TrimOrNull(reader.GetString(i));
        var gstType = Text(0);
        var taxId = Text(1);
        var settings = new GstSettingsResponse(
            gstType,
            Gstin.IsValid(taxId) ? taxId : null,
            Text(2),
            reader.GetString(3).Trim(),
            Text(4),
            Text(5),
            Text(6),
            reader.GetDecimal(7),
            reader.GetBoolean(8),
            reader.GetBoolean(9),
            new GstNextBill(
                reader.GetString(10).ToUpperInvariant(), reader.GetInt32(11), reader.GetInt32(12), reader.GetInt32(13),
                reader.GetString(14).ToUpperInvariant()),
            reader.GetFieldValue<DateOnly>(15),
            reader.GetInt32(16),
            reader.IsDBNull(17) ? null : reader.GetGuid(17),
            new GstAddress(Text(18), Text(19), Text(20), IndianStates.Of(Text(21), Text(22)) ?? Text(21), Text(22)),
            [],
            false);

        var products = new List<GstSampleProduct>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            products.Add(new GstSampleProduct(reader.GetString(0).Trim(), Text(1), reader.GetDecimal(2), reader.GetBoolean(3), reader.GetDecimal(4)));
        }

        // Without a GST rate, or without products, the sample couldn't show what GST looks like.
        var isExample = !products.Any(p => p.Rate > 0m);
        return settings with { Samples = [.. GstTypes.All.Select(type => Sample(type, isExample ? Examples : products))], IsExample = isExample };
    }

    private static readonly GstSampleProduct[] Examples =
    [
        new("Forest honey (500 g)", "0409", 450m, true, 5m),
        new("Turmeric powder (100 g)", "0910", 120m, true, 5m),
    ];

    /// <summary>One of each item and a delivery charge, added up the way an order and its bill are.</summary>
    internal static GstSample Sample(string gstType, IReadOnlyList<GstSampleProduct> products)
    {
        var hsn = products.Select(p => p.Hsn).ToList();
        var items = products.Select(p => new OrderItem(
            null, SalesOrderLineKinds.Product, p.Name, string.Empty, 1,
            OrderAmounts.Line(1, p.Price, PosBill.RateFor(gstType, p.Rate), 0m, p.PriceIncludesTax), null)).ToList();
        var order = OrderPlacement.Total(items, SampleDelivery, gstType: gstType);
        return new GstSample(
            gstType,
            BillTypes.For(gstType, items.Select(i => i.Amounts.TaxRatePercent).ToList()),
            [.. items.Select((item, i) => new GstSampleLine(item.Name, hsn[i], item.Amounts.Total))],
            order.DeliveryFee,
            order.Total,
            gstType == GstTypes.Registered ? [.. GstSums.Of(order.Lines).Select(g => new GstSampleTax(g.TaxRatePercent, g.Taxable, g.Cgst, g.Sgst))] : []);
    }
}

/// <param name="GstType">registered, composition or unregistered. Always sent.</param>
/// <param name="GstNumber">Needed unless the brand isn't registered.</param>
/// <param name="LegalName">Null leaves it as it is; an empty string uses the brand's own name.</param>
/// <param name="Fssai">Null leaves it as it is; an empty string removes it.</param>
/// <param name="Address">Of the brand's main place, which is also where its parcels leave from. Null leaves it as it is.</param>
/// <param name="UsualTaxRatePercent">For products without their own rate. 0 is none.</param>
/// <param name="NextBill">The number the next online bill gets. Null leaves it as it is.</param>
public sealed record GstSettingsRequest(
    string? GstType,
    string? GstNumber = null,
    string? LegalName = null,
    string? Fssai = null,
    GstAddress? Address = null,
    decimal? UsualTaxRatePercent = null,
    bool? BillShopOrders = null,
    int? NextBill = null);

public sealed record GstAddress(string? Line1, string? Line2, string? City, string? State, string? PostalCode);

/// <param name="Letters">What this year's bills start with: the brand's code when the first one was made.</param>
/// <param name="Year">The year this tax year started in, so 2026 for 2026 to 2027.</param>
/// <param name="Lowest">It can't go below this, because the one before it is on a bill.</param>
/// <param name="Text">The whole number, as people see it.</param>
public sealed record GstNextBill(string Letters, int Year, int Number, int Lowest, string Text);

/// <param name="GstNumber">Null when there is none, or when it isn't a GST number.</param>
/// <param name="HasShop">Shopify or WooCommerce is connected, so whether to bill its orders matters.</param>
/// <param name="ProductsWithoutRate">Products nobody gave a GST rate, when the brand has no usual one.</param>
/// <param name="Samples">A bill for each GST type.</param>
/// <param name="IsExample">The samples have made-up items, because the brand has none with GST yet.</param>
public sealed record GstSettingsResponse(
    string? GstType,
    string? GstNumber,
    string? LegalName,
    string BrandName,
    string? LogoUrl,
    string? Phone,
    string? Fssai,
    decimal UsualTaxRatePercent,
    bool BillShopOrders,
    bool HasShop,
    GstNextBill NextBill,
    DateOnly Today,
    int ProductsWithoutRate,
    Guid? PlaceId,
    GstAddress Address,
    IReadOnlyList<GstSample> Samples,
    bool IsExample);

/// <param name="BillType">tax_invoice, bill_of_supply, invoice_cum_bill_of_supply or receipt.</param>
/// <param name="Delivery">With its GST inside, like the items.</param>
public sealed record GstSample(
    string GstType, string BillType, IReadOnlyList<GstSampleLine> Lines, decimal Delivery, decimal Total, IReadOnlyList<GstSampleTax> Taxes);

public sealed record GstSampleLine(string Name, string? Hsn, decimal Amount);

public sealed record GstSampleTax(decimal TaxRatePercent, decimal Taxable, decimal Cgst, decimal Sgst);

internal sealed record GstSampleProduct(string Name, string? Hsn, decimal Price, bool PriceIncludesTax, decimal Rate);
