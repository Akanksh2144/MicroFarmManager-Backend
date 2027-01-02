using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>A device waiting to be set up. It shows a code, and the owner types that code in Settings.</summary>
internal static class PosPairing
{
    public const int CodeLength = 6;

    /// <summary>Without 0, 1, I, L, O and U, which are read wrong across a counter.</summary>
    private const string Alphabet = "23456789ABCDEFGHJKMNPQRSTVWXYZ";

    public static string NewCode() => RandomNumberGenerator.GetString(Alphabet, CodeLength);
}

/// <summary>
/// What a POS device can do, and all it can do: show who can sell, check a PIN, list what's for sale, find a customer by
/// their whole phone number, and sell. The sale itself is in <see cref="PosSales"/>, the shop's day is in
/// <see cref="PosDayEndpoints"/>, what customers bring back is in <see cref="PosReturnEndpoints"/>, and the Razorpay QR is in
/// <see cref="PosUpiQrEndpoints"/>.
/// </summary>
public static class PosEndpoints
{
    /// <summary>A device left open is locked by the POS itself after a few minutes. This is for one that never came back.</summary>
    internal const int LongestUnlockHours = 16;

    public static IEndpointRouteBuilder MapPosEndpoints(this IEndpointRouteBuilder app)
    {
        var pairings = app.MapGroup($"{PosDevices.Path}/pairings").AllowAnonymous();
        pairings.MapPost("/", StartPairingAsync).WithName("StartPosPairing").Produces<PosPairingResponse>();
        pairings.MapGet("/current", CheckPairingAsync).WithName("CheckPosPairing").Produces<PosPairingState>();

        var group = app.MapGroup(PosDevices.Path).RequireAuthorization(PosDevices.Policy).RequirePosSwitchedOn();
        group.MapGet("/start", StartAsync).WithName("StartPos").Produces<PosStartResponse>();
        group.MapPost("/unlock", UnlockAsync).WithName("UnlockPos").Produces<PosUnlockResponse>();
        group.MapPost("/lock", LockAsync).WithName("LockPos").Produces(StatusCodes.Status204NoContent);
        group.MapGet("/products", ProductsAsync).WithName("ListPosProducts").Produces<PosProductsResponse>();
        group.MapGet("/customers", CustomersAsync).WithName("FindPosCustomer").Produces<List<PosCustomerResponse>>();
        group.MapPost("/approvals", ApproveAsync).WithName("ApproveAtPos").Produces<PosApprovalResponse>();
        group.MapPost("/sales", SellAsync).WithName("SellAtPos").Produces<PosSaleResponse>();
        return app;
    }

    private static async Task<IResult> StartPairingAsync(
        PosPairingRequest request, [FromServices] NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        var token = PosDevices.Generate();
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var code = PosPairing.NewCode();
            await using var start = dataSource.CreateCommand("select private.start_pos_pairing(@code, @hash, @name)");
            start.Parameters
                .AddTyped("code", NpgsqlDbType.Text, code)
                .AddTyped("hash", NpgsqlDbType.Text, PosDevices.Hash(token))
                .AddTyped("name", NpgsqlDbType.Text, EndpointHelpers.TrimOrNull(request.DeviceName));
            if (await start.ExecuteScalarAsync(cancellationToken) is DateTime expires)
            {
                return Results.Ok(new PosPairingResponse(code, token, new DateTimeOffset(expires, TimeSpan.Zero)));
            }
        }

        return Results.Problem(title: "Try again", detail: "We couldn't make a code. Try again.", statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    /// <summary>The device asks this every few seconds while its code is on the screen.</summary>
    private static async Task<IResult> CheckPairingAsync(
        HttpRequest http, [FromServices] NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        if (PosDevices.FromHeader(http) is not { } token || !PosDevices.IsWellFormed(token))
        {
            return Results.Unauthorized();
        }

        await using var check = dataSource.CreateCommand("""
            select case
                when exists (select 1 from public.pos_devices where token_hash = @hash and switched_off_at is null) then 'ready'
                when exists (select 1 from public.pos_pairings where token_hash = @hash and claimed_at is null and expires_at > now()) then 'waiting'
                else 'expired' end
            """);
        check.Parameters.AddTyped("hash", NpgsqlDbType.Text, PosDevices.Hash(token));
        return Results.Ok(new PosPairingState((string)(await check.ExecuteScalarAsync(cancellationToken))!));
    }

    private static async Task<IResult> StartAsync(
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if ((await PosShop.LoadAsync(conn, null, orgId, PosDevices.Of(user).Counter, cancellationToken)).SingleOrDefault() is not { } shop)
        {
            return Results.Unauthorized();
        }

        await using var list = new NpgsqlCommand("""
            select id, name, kind, pin_hash from public.pos_staff where organization_id = @org_id and archived_at is null order by lower(name), id
            """, conn);
        list.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        var staff = new List<PosStaffChoice>();
        await using (var reader = await list.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                staff.Add(new PosStaffChoice(reader.GetGuid(0), reader.GetString(1).Trim(), reader.GetString(2), PosPins.Mark(reader.GetString(3))));
            }
        }

        var (day, lastClose) = await PosDays.AtCounterAsync(conn, null, orgId, shop.CounterId, cancellationToken);
        return Results.Ok(new PosStartResponse(
            shop.Brand,
            shop.LogoUrl,
            shop.ShopName,
            shop.CounterName,
            shop.Currency,
            shop.TimeZone,
            shop.GstType,
            shop.DefaultTaxRate,
            // A UPI QR is in rupees.
            shop.Currency == "INR" ? shop.UpiId : null,
            shop.SellerDiscountPercent,
            shop.LockAfterMinutes,
            shop.NextBillNumber,
            staff,
            shop.Missing,
            orgId,
            DateTimeOffset.UtcNow,
            shop.CounterId,
            day,
            lastClose,
            shop.UsesRazorpayQr ? PosUpiBy.Razorpay : PosUpiBy.Own));
    }

    private static async Task<IResult> UnlockAsync(
        PosUnlockRequest request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] PosPins pins,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        var (person, refused) = await PosPinCheck.CheckAsync(dataSource, pins, orgId, request.StaffId, request.Pin, cancellationToken);
        if (person is null)
        {
            return refused!;
        }

        await using var open = dataSource.CreateCommand("""
            with ended as (
                update public.pos_unlocks set ended_at = now()
                where device_id = @device_id and organization_id = @org_id and ended_at is null
            )
            insert into public.pos_unlocks (organization_id, device_id, staff_id) values (@org_id, @device_id, @staff_id) returning id
            """);
        open.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("device_id", NpgsqlDbType.Uuid, PosDevices.Of(user).Device)
            .AddTyped("staff_id", NpgsqlDbType.Uuid, person.Id);
        return Results.Ok(new PosUnlockResponse((Guid)(await open.ExecuteScalarAsync(cancellationToken))!, person.Id, person.Name, person.Kind));
    }

    private static async Task<IResult> LockAsync(
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var close = dataSource.CreateCommand("""
            update public.pos_unlocks set ended_at = now() where device_id = @device_id and organization_id = @org_id and ended_at is null
            """);
        close.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value)
            .AddTyped("device_id", NpgsqlDbType.Uuid, PosDevices.Of(user).Device);
        await close.ExecuteNonQueryAsync(cancellationToken);
        return Results.NoContent();
    }

    /// <summary>Everything for sale, at today's price with its GST in it, which is what staff say and customers pay.</summary>
    /// <param name="loose">
    /// The POS can weigh things. One that was open since before that would sell a gram of dal as one pack, so it isn't told of them.
    /// </param>
    private static async Task<IResult> ProductsAsync(
        bool? loose, [FromServices] ITenantContext tenant, [FromServices] NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            with in_categories as materialized (
                select category_id, group_id from private.category_products(@org_id)
            )
            select g.id, g.name, img.public_url, p.id, nullif(concat_ws(', ', p.option1, p.option2, p.option3), ''), p.name, p.sku, p.barcode,
                   p.unit_price,
                   private.product_price_on(p.unit_price, p.sale_price, p.sale_starts_on, p.sale_ends_on, private.brand_today(@org_id)),
                   p.mrp, p.tax_rate_percent, p.price_includes_tax, o.gst_type, p.sold_out,
                   case when p.counts_stock then coalesce(n.to_sell, 0) end,
                   array(select gc.category_id from in_categories gc where gc.group_id = g.id),
                   p.loose_unit, g.max_per_order::int
            from public.products p
            join public.organizations o on o.id = p.organization_id
            join public.product_groups g on g.id = p.group_id and g.organization_id = p.organization_id
            left join private.stock_numbers(@org_id) n on n.product_id = p.id
            left join lateral (
                select i.public_url from public.product_group_images i
                where i.group_id = g.id and i.organization_id = @org_id
                order by i.option_position is not null, i.sort_order
                limit 1
            ) img on true
            where p.organization_id = @org_id and p.is_active and g.removed_at is null and p.currency = o.currency
              and (p.loose_unit is null or @loose)
            order by lower(g.name), g.id, p.size_order, p.id;

            select c.id, c.name from public.storefront_categories c
            where c.organization_id = @org_id
              and c.id in (select gc.category_id from private.category_products(@org_id) gc)
            order by c.sort_order, lower(c.name), c.id;
            """);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value).AddTyped("loose", NpgsqlDbType.Boolean, loose == true);

        var items = new List<PosProduct>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
        while (await reader.ReadAsync(cancellationToken))
        {
            var groupId = reader.GetGuid(0);
            if (items.Count == 0 || items[^1].Id != groupId)
            {
                items.Add(new PosProduct(
                    groupId, reader.GetString(1), Text(2), reader.GetFieldValue<Guid[]>(16), [], reader.IsDBNull(18) ? null : reader.GetInt32(18)));
            }

            var (rate, inside, gstType) = (reader.GetDecimal(11), reader.GetBoolean(12), Text(13));
            decimal Counter(decimal price) => PosBill.CounterPrice(price, rate, inside, gstType);
            var (usual, today) = (Counter(reader.GetDecimal(8)), Counter(reader.GetDecimal(9)));
            items[^1].Sizes.Add(new PosSize(
                reader.GetGuid(3),
                Text(4),
                reader.GetString(5),
                reader.GetString(6),
                Text(7),
                today,
                today < usual ? usual : null,
                reader.IsDBNull(10) ? null : reader.GetDecimal(10),
                PosBill.RateFor(gstType, rate),
                reader.IsDBNull(15) ? null : reader.GetInt32(15),
                reader.GetBoolean(14),
                Text(17)));
        }

        var categories = new List<PosCategory>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            categories.Add(new PosCategory(reader.GetGuid(0), reader.GetString(1).Trim()));
        }

        return Results.Ok(new PosProductsResponse(items, categories));
    }

    /// <summary>
    /// Customers with this phone number. It has to be the whole number, so nobody at the counter can read through the
    /// customer list, and only a name comes back.
    /// </summary>
    private static async Task<IResult> CustomersAsync(
        string? phone,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (WhatsAppNumbers.Normalize(phone) is not { } number)
        {
            return EndpointHelpers.Invalid(nameof(phone), "Enter the whole phone number.");
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        return Results.Ok(await PosCustomers.FindAsync(conn, null, tenant.FarmId.Value, number, cancellationToken));
    }

    /// <summary>
    /// A manager agrees to a discount, or to giving money back, with their PIN. It's for one sale or one return, and only up to
    /// what they agreed to.
    /// </summary>
    private static async Task<IResult> ApproveAsync(
        PosApprovalRequest request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] PosPins pins,
        CancellationToken cancellationToken)
    {
        if (request.SaleId == Guid.Empty)
        {
            return EndpointHelpers.Invalid(nameof(request.SaleId), "Say which sale it's for.");
        }

        // What comes back can have been free. A discount of nothing needs nobody.
        var isReturn = request.Return is not null;
        if ((isReturn ? request.Return : request.Discount) is not { } amount || amount < 0 || (amount == 0 && !isReturn)
            || amount > PosSales.MostMoney || decimal.Round(amount, 2) != amount || (isReturn && request.Discount is not null))
        {
            return EndpointHelpers.Invalid(nameof(request.Discount), "Enter how much comes off, or how much goes back.");
        }

        var orgId = tenant.FarmId.Value;
        var (person, refused) = await PosPinCheck.CheckAsync(dataSource, pins, orgId, request.StaffId, request.Pin, cancellationToken);
        if (person is null)
        {
            return refused!;
        }

        if (!person.IsManager)
        {
            return PosProblems.Refused("not_manager", "A manager is needed", $"{person.Name} is a seller. A manager has to approve this.");
        }

        await using var approve = dataSource.CreateCommand("""
            insert into public.pos_approvals (organization_id, device_id, approved_by, sale_id, kind, amount)
            values (@org_id, @device_id, @staff_id, @sale_id, @kind, @amount)
            """);
        approve.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("device_id", NpgsqlDbType.Uuid, PosDevices.Of(user).Device)
            .AddTyped("staff_id", NpgsqlDbType.Uuid, person.Id)
            .AddTyped("sale_id", NpgsqlDbType.Uuid, request.SaleId)
            .AddTyped("kind", NpgsqlDbType.Text, isReturn ? PosReturns.Approval : "discount")
            .AddTyped("amount", NpgsqlDbType.Numeric, amount);
        await approve.ExecuteNonQueryAsync(cancellationToken);
        return Results.Ok(new PosApprovalResponse(person.Name, isReturn ? 0m : amount, isReturn ? amount : null));
    }

    private static async Task<IResult> SellAsync(
        PosSaleRequest request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] IRealtimeEventService realtime,
        [FromServices] PosUpiQrs qrs,
        CancellationToken cancellationToken)
    {
        if (PosSales.Check(request) is { } bad)
        {
            return bad;
        }

        // Staff can finish a sale when there's no internet to see that a QR is paid. Razorpay is asked now, before it's saved.
        foreach (var qrId in request.Payments!.Select(p => p.QrId).OfType<Guid>())
        {
            try
            {
                await qrs.CheckAsync(tenant.FarmId.Value, qrId, cancellationToken, forSale: true);
            }
            catch (RazorpayApiException exception) when (!GatewayRefunds.IsRefusal(exception))
            {
                return PosUpiQrEndpoints.NoAnswer();
            }
            catch (RazorpayApiException)
            {
                // The brand changed its account since, so Razorpay knows nothing of it. The sale is saved or refused without it.
            }
        }

        var (deviceId, counterId) = PosDevices.Of(user);
        Guid? facilityId = null;
        var result = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, null, async (conn, tx) =>
        {
            var (answer, soldAt) = await PosSales.SellAsync(
                conn, tx, tenant.FarmId.Value, deviceId, counterId, LongestUnlockHours, request, cancellationToken);
            facilityId = soldAt;
            return answer;
        }, cancellationToken);
        if (facilityId is { } facility && EndpointHelpers.IsSuccess(result))
        {
            OrderEndpoints.PublishOrder(realtime, tenant.FarmId.Value, OrderEndpoints.OrderCreated, request.Id, facility);
        }

        return result;
    }
}

/// <param name="DeviceName">What the owner will see in Settings, such as Android tablet.</param>
public sealed record PosPairingRequest(string? DeviceName);

/// <param name="Code">To show on the screen.</param>
/// <param name="Token">The device keeps this and signs in with it once the owner has typed the code. It's sent only here.</param>
public sealed record PosPairingResponse(string Code, string Token, DateTimeOffset ExpiresAt);

/// <param name="State">waiting, ready or expired.</param>
public sealed record PosPairingState(string State);

/// <param name="GstType">registered, composition or unregistered. Null until the brand says.</param>
/// <param name="OneOffTaxRate">The GST rate of an item that isn't in the list.</param>
/// <param name="UpiId">For the brand's own QR. Null when it hasn't one, so UPI isn't offered.</param>
/// <param name="Missing">What the owner has to fill in before this counter can sell. Empty when it can.</param>
/// <param name="BrandId">So sales kept while there was no internet are only sent for the brand they were made for.</param>
/// <param name="Now">The server's time. A device whose clock is wrong still writes the right time on what it sells without internet.</param>
/// <param name="Day">The day that's open at this counter. Null when nobody started one.</param>
/// <param name="LastClose">What the last closed day left in the drawer. Null before the first.</param>
/// <param name="UpiBy">own, or razorpay when each sale gets a QR that's marked paid by itself. That one needs internet.</param>
public sealed record PosStartResponse(
    string Brand,
    string? LogoUrl,
    string Shop,
    string Counter,
    string Currency,
    string? TimeZone,
    string? GstType,
    decimal OneOffTaxRate,
    string? UpiId,
    decimal SellerDiscountPercent,
    int LockAfterMinutes,
    string NextBillNumber,
    IReadOnlyList<PosStaffChoice> Staff,
    IReadOnlyList<string> Missing,
    Guid BrandId,
    DateTimeOffset Now,
    Guid CounterId,
    PosOpenDay? Day,
    PosLastClose? LastClose,
    string UpiBy);

/// <param name="PinMark">Changes when their PIN does, so a device forgets what it kept about the old one. It says nothing about the PIN.</param>
public sealed record PosStaffChoice(Guid Id, string Name, string Kind, string PinMark);

public sealed record PosUnlockRequest(Guid StaffId, string? Pin);

/// <param name="UnlockId">Goes with each sale, so the server knows who sold it.</param>
public sealed record PosUnlockResponse(Guid UnlockId, Guid StaffId, string Name, string Kind);

public sealed record PosProductsResponse(IReadOnlyList<PosProduct> Items, IReadOnlyList<PosCategory> Categories);

public sealed record PosCategory(Guid Id, string Name);

/// <param name="MaxPerOrder">The most of it a shopper can buy online in one order, all sizes together. The counter can go over it.</param>
public sealed record PosProduct(
    Guid Id, string Name, string? ImageUrl, IReadOnlyList<Guid> Categories, List<PosSize> Sizes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MaxPerOrder = null);

/// <param name="Size">Null when the product comes in one size.</param>
/// <param name="Price">Today's, with any GST in it. For a kg or a litre when it's sold loose.</param>
/// <param name="UsualPrice">Only while it's on offer.</param>
/// <param name="Left">Null when the brand doesn't count it. 0 can still be sold: the item is in the customer's hand.</param>
/// <param name="SoldOut">Someone switched it to sold out for the online stores.</param>
/// <param name="LooseUnit">g or ml when it's weighed at the counter. <paramref name="Left"/> is then in that.</param>
public sealed record PosSize(
    Guid Id,
    string? Size,
    string Name,
    string Sku,
    string? Barcode,
    decimal Price,
    decimal? UsualPrice,
    decimal? Mrp,
    decimal TaxRatePercent,
    int? Left,
    bool SoldOut,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LooseUnit = null);

public sealed record PosCustomerResponse(Guid Id, string Name);

/// <param name="SaleId">The id the device has given the sale, or the return.</param>
/// <param name="Discount">Everything that comes off the bill, in rupees.</param>
/// <param name="Return">Or what goes back to the customer, for a return.</param>
public sealed record PosApprovalRequest(Guid SaleId, Guid StaffId, string? Pin, decimal? Discount = null, decimal? Return = null);

/// <param name="Discount">0 when it's for a return.</param>
/// <param name="Return">Null when it's for a discount.</param>
public sealed record PosApprovalResponse(string ApprovedBy, decimal Discount, decimal? Return = null);
