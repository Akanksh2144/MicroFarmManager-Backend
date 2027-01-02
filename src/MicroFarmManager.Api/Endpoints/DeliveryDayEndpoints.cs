using System.Globalization;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// The day of a brand that delivers with its own riders: who has which order, and what happened at the door. Farms and
/// the driver apps use <see cref="DeliveryEndpoints"/>.
/// </summary>
public static partial class DeliveryDayEndpoints
{
    private const int MaxStops = 500;
    private const int MaxAtOnce = 100;
    private const int MaxNote = 300;

    private static readonly string[] Dispatchers = DeliveryDispatch.PermissionCodes;

    /// <summary>Riders do these for their own stops.</summary>
    private static readonly string[] AtTheDoor = [.. DeliveryDispatch.PermissionCodes, "deliveries:complete"];

    private static readonly string[] Reasons = ["shut", "not_home", "wrong_address", "refused", "other"];

    public static IEndpointRouteBuilder MapDeliveryDayEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/deliveries").RequireAuthorization().RequireActiveMember().RequireModule(Modules.Riders);
        group.MapGet("/day", DayAsync).WithName("GetDeliveryDay").RequirePermission("deliveries:view");
        group.MapPost("/day/give", GiveAsync).WithName("GiveDeliveryStops").RequirePermission(Dispatchers).WithIdempotency();
        group.MapPost("/day/set-off", SetOffAsync).WithName("SetOffWithStops").RequirePermission(AtTheDoor).WithIdempotency();
        group.MapPost("/day/set-off/undo", UndoSetOffAsync).WithName("UndoSetOff").RequirePermission(AtTheDoor).WithIdempotency();
        group.MapPost("/day/places", FindPlacesAsync).WithName("FindDeliveryPlaces").RequirePermission(Dispatchers).WithIdempotency();
        group.MapPost("/{id:guid}/delivered", DeliveredAsync).WithName("MarkStopDelivered").RequirePermission(AtTheDoor).WithIdempotency();
        group.MapPost("/{id:guid}/not-delivered", NotDeliveredAsync).WithName("MarkStopNotDelivered").RequirePermission(AtTheDoor).WithIdempotency();
        group.MapGet("/{id:guid}/times", TimesAsync).WithName("ListNewDeliveryTimes").RequirePermission(AtTheDoor);
        group.MapPost("/{id:guid}/time", ChangeTimeAsync).WithName("ChangeDeliveryTime").RequirePermission(AtTheDoor).WithIdempotency();
        group.MapPut("/{id:guid}/carrier", ChangeCarrierAsync).WithName("ChangeDeliveryCarrier").RequirePermission(Dispatchers);
        group.MapPut("/{id:guid}/place", SetPlaceAsync).WithName("SetDeliveryPlace").RequirePermission(AtTheDoor);
        return app;
    }

    private static async Task<IResult> DayAsync(
        DateOnly? date,
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] IPermissionChecker permissions,
        [FromServices] IGoogleRoutes google,
        CancellationToken cancellationToken)
    {
        if (caller.UserId is not { } userId)
        {
            return Results.Unauthorized();
        }

        var orgId = tenant.FarmId.Value;
        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken);
        // Somebody who only looks sees the whole day, but not what riders hold. A rider sees their own stops and cash.
        var dispatches = await permissions.HasAnyPermissionAsync(Dispatchers, cancellationToken);
        var seesAll = dispatches || !await permissions.HasPermissionAsync("deliveries:complete", cancellationToken);

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        var timezone = await TimezoneAsync(conn, null, orgId, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var today = FarmClock.DateInZone(now, timezone);
        var day = date ?? today;

        await using var cmd = new NpgsqlCommand($"""
            select o.id, o.order_number, o.status::text, o.target_delivery_date,
                   coalesce(nullif(btrim(o.delivery_recipient_name), ''), c.name), o.delivery_phone,
                   o.delivery_address_line1, o.delivery_address_line2, o.delivery_city, o.delivery_postal_code, o.delivery_instructions,
                   o.delivery_zone_id, z.name, o.delivery_choice, o.promised_from, o.promised_until,
                   o.assigned_driver_user_id, o.delivery_stop_sequence,
                   greatest({OrderPayments.DueSql("o")}, 0), upper(btrim(o.currency)),
                   (select coalesce(sum(l.quantity_ordered - l.refunded_quantity), 0) from public.sales_order_lines l
                    where l.sales_order_id = o.id and l.organization_id = o.organization_id and l.line_kind = 'product')::int,
                   o.delivery_latitude, o.delivery_longitude, o.delivery_geocoded_address, o.delivery_geocode_partial, o.delivery_leg_meters,
                   o.delivery_started_at, o.delivered_at, o.delivery_handback_reason,
                   attempt.outcome, attempt.reason, attempt.note, attempt.created_at,
                   o.delivery_state_province, o.delivery_country
            from public.sales_orders o
            join public.customers c on c.id = o.customer_id and c.organization_id = o.organization_id
            left join public.delivery_zones z on z.id = o.delivery_zone_id and z.organization_id = o.organization_id
            left join lateral (
                select a.outcome, a.reason, a.note, a.created_at
                from public.delivery_attempts a
                where a.sales_order_id = o.id and a.organization_id = o.organization_id
                order by a.created_at desc
                limit 1
            ) attempt on true
            where o.organization_id = @org_id
              and (@all_facilities or o.facility_id = any(@facility_ids))
              and (
                  o.status in ('confirmed', 'in_preparation', 'packed', 'out_for_delivery')
                      and (o.target_delivery_date = @day or @is_today and o.target_delivery_date < @day)
                  -- Done on the day it was done, even when it should have gone before.
                  or o.status = 'delivered' and o.delivered_at >= @day_start and o.delivered_at < @day_end
                  or o.status = 'delivered' and o.delivered_at is null and o.target_delivery_date = @day)
              {DeliveryStopFilters.NotAwaitingPrepaid}
              and (@sees_all or o.assigned_driver_user_id = @user_id)
            order by o.target_delivery_date desc, o.id
            limit @limit;

            select m.user_id, coalesce(nullif(btrim(m.display_name), ''), split_part(u.email, '@', 1), 'Rider'), nullif(btrim(m.phone), ''),
                   m.status = 'active' and 'deliveries:complete' = any(codes.held),
                   codes.held <@ array['deliveries:view', 'deliveries:complete'],
                   private.rider_is_off(m.organization_id, m.user_id, @day),
                   case when @sees_cash or m.user_id = @user_id then coalesce(cash.holds, 0) end
            from public.organization_memberships m
            join auth.users u on u.id = m.user_id
            cross join lateral (
                select coalesce(array_agg(code::text), array[]::text[]) as held from private.membership_permission_codes(m.id) code) codes
            left join (
                select c.user_id, sum(c.still_has) as holds from private.rider_cash(@org_id) c group by c.user_id) cash on cash.user_id = m.user_id
            where m.organization_id = @org_id and (@sees_all or m.user_id = @user_id)
            order by 2, 1;
            """, conn);
        cmd.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("user_id", NpgsqlDbType.Uuid, userId)
            .AddTyped("all_facilities", NpgsqlDbType.Boolean, scope.AllFacilities)
            .AddTyped("facility_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, scope.FacilityIds)
            .AddTyped("day", NpgsqlDbType.Date, day)
            .AddTyped("is_today", NpgsqlDbType.Boolean, day == today)
            .AddTyped("day_start", NpgsqlDbType.TimestampTz, FarmClock.ToUtc(day, TimeOnly.MinValue, timezone).ToUniversalTime())
            .AddTyped("day_end", NpgsqlDbType.TimestampTz, FarmClock.ToUtc(day.AddDays(1), TimeOnly.MinValue, timezone).ToUniversalTime())
            .AddTyped("sees_all", NpgsqlDbType.Boolean, seesAll)
            .AddTyped("sees_cash", NpgsqlDbType.Boolean, dispatches)
            .AddTyped("limit", NpgsqlDbType.Integer, MaxStops + 1);

        var rows = new List<(DeliveryDayStop Stop, short? Saved)>();
        var riders = new List<DeliveryDayRider>();
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add((ReadStop(reader), reader.IsDBNull(17) ? null : reader.GetInt16(17)));
            }

            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                riders.Add(new DeliveryDayRider(
                    reader.GetGuid(0), reader.GetString(1), Text(reader, 2), reader.GetBoolean(3), reader.GetBoolean(4),
                    reader.GetBoolean(5), reader.IsDBNull(6) ? null : reader.GetDecimal(6)));
            }
        }

        var isCut = rows.Count > MaxStops;
        var stops = DeliveryDay.InOrder(day, rows.Take(MaxStops));
        var busy = stops.Select(s => s.RiderId).OfType<Guid>().ToHashSet();
        var start = await DeliveryPickup.SavedOriginAsync(dataSource, orgId, null, cancellationToken);
        http.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new DeliveryDayResponse(
            day, today, now, timezone, google.IsReady,
            start is { } point ? new DeliveryPoint(point.Latitude, point.Longitude) : null,
            riders.Where(r => r.CanDeliver || busy.Contains(r.Id)).ToList(), stops, isCut));
    }

    private static DeliveryDayStop ReadStop(NpgsqlDataReader reader)
    {
        DateTimeOffset? At(int i) => reader.IsDBNull(i) ? null : reader.GetFieldValue<DateTimeOffset>(i);
        Guid? Id(int i) => reader.IsDBNull(i) ? null : reader.GetGuid(i);
        var status = reader.GetString(2);
        var isOpen = status != "delivered";
        var (choice, from, until, rider) = (Text(reader, 13), At(14), At(15), Id(16));
        var address = DeliveryRouting.AddressOf(
            reader.GetString(6), Text(reader, 7), reader.GetString(8), Text(reader, 33), reader.GetString(9), reader.GetString(34));
        // The point of an address that was changed since is somewhere else.
        var isPlaced = !reader.IsDBNull(21) && !reader.IsDBNull(22) && (Text(reader, 23) is not { } placed || placed == address);
        var lastTry = Text(reader, 29) is { } outcome
            ? new DeliveryTry(outcome, reader.GetString(30), Text(reader, 31), reader.GetFieldValue<DateTimeOffset>(32))
            : null;
        return new DeliveryDayStop(
            reader.GetGuid(0), reader.GetString(1), status, reader.GetFieldValue<DateOnly>(3), reader.GetString(4), Text(reader, 5),
            reader.GetString(6), Text(reader, 7), reader.GetString(8), reader.GetString(9), Text(reader, 10),
            Id(11), Text(reader, 12), choice, from, until,
            rider, null, DeliveryDay.RiderNeededBy(isOpen, rider, choice, from),
            reader.GetDecimal(18), reader.GetString(19), reader.GetInt32(20),
            isPlaced ? reader.GetDouble(21) : null, isPlaced ? reader.GetDouble(22) : null, isPlaced && reader.GetBoolean(24),
            reader.IsDBNull(25) ? null : reader.GetInt32(25),
            At(26), At(27), lastTry, isOpen && rider is null && lastTry is { Outcome: "failed" }, Text(reader, 28));
    }

    /// <summary>Gives stops to riders, moves them, or takes them away. Undoing sends back what it returned.</summary>
    private static async Task<IResult> GiveAsync(
        GiveStopsRequest request,
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        if (caller.UserId is not { } userId)
        {
            return Results.Unauthorized();
        }

        var given = (request.Stops ?? []).DistinctBy(s => s.OrderId).ToList();
        if (given.Count is 0 or > MaxAtOnce)
        {
            return EndpointHelpers.Invalid("stops", $"Pick 1 to {MaxAtOnce} orders.");
        }

        if (given.Any(s => s.Place is < 1 or > 999))
        {
            return EndpointHelpers.Invalid("stops", "A place in line is from 1 to 999.");
        }

        var orgId = tenant.FarmId.Value;
        var riders = given.Select(s => s.RiderId).OfType<Guid>().Distinct().ToList();
        if (riders.Count > 0 && !await DeliveryRiders.CanDeliverAsync(dataSource, orgId, riders, cancellationToken))
        {
            return EndpointHelpers.Invalid("stops", "They can't deliver for you any more. Pick someone else.");
        }

        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken);
        List<StopNow> stops = [];
        var saved = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (conn, tx) =>
        {
            stops = await HoldAsync(conn, tx, orgId, given.Select(s => s.OrderId).ToArray(), cancellationToken);
            var problem = WhyNot(stops, given.Count, scope)
                ?? (stops.Any(s => s.Status == "out_for_delivery" && given.First(g => g.OrderId == s.Id).RiderId is null)
                    ? Conflict("It's on the way, so somebody has to have it. Mark it not delivered to bring it back.", "on_the_way")
                    : null);
            if (problem is not null)
            {
                return problem;
            }

            await using var update = EndpointHelpers.Sql(conn, tx, """
                update public.sales_orders o
                set assigned_driver_user_id = g.rider_id, delivery_stop_sequence = g.place, updated_by_user_id = @user_id, updated_at = now()
                from unnest(@ids, @riders, @places) as g (id, rider_id, place)
                where o.id = g.id and o.organization_id = @org_id
                """);
            update.Parameters
                .AddTyped("user_id", NpgsqlDbType.Uuid, userId)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, given.Select(s => s.OrderId).ToArray())
                .AddTyped("riders", NpgsqlDbType.Array | NpgsqlDbType.Uuid, given.Select(s => s.RiderId).ToArray())
                .AddTyped("places", NpgsqlDbType.Array | NpgsqlDbType.Smallint, given.Select(s => s.Place).ToArray());
            await update.ExecuteNonQueryAsync(cancellationToken);
            return Results.Ok(new GiveStopsResponse(stops.Select(s => new GivenStop(s.Id, s.RiderId, s.Place)).ToList()));
        }, cancellationToken);

        if (EndpointHelpers.IsSuccess(saved))
        {
            foreach (var stop in stops)
            {
                realtime.Publish(orgId, "delivery.assigned", new
                {
                    orderId = stop.Id,
                    orderNumber = stop.OrderNumber,
                    facilityId = stop.FacilityId,
                    deliveryDate = stop.Date,
                    assignedDriverUserId = given.First(g => g.OrderId == stop.Id).RiderId,
                    assignedByUserId = userId,
                });
            }
        }

        return saved;
    }

    private static Task<IResult> SetOffAsync(
        SetOffRequest request,
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] IPermissionChecker permissions,
        [FromServices] IRealtimeEventService realtime,
        [FromServices] ILoggerFactory logs,
        CancellationToken cancellationToken) =>
        MoveTogetherAsync(request, isBack: false, http, dataSource, tenant, caller, permissions, realtime, logs, cancellationToken);

    private static Task<IResult> UndoSetOffAsync(
        SetOffRequest request,
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] IPermissionChecker permissions,
        [FromServices] IRealtimeEventService realtime,
        [FromServices] ILoggerFactory logs,
        CancellationToken cancellationToken) =>
        MoveTogetherAsync(request, isBack: true, http, dataSource, tenant, caller, permissions, realtime, logs, cancellationToken);

    /// <summary>A rider sets off with several packed orders, or hasn't after all.</summary>
    private static async Task<IResult> MoveTogetherAsync(
        SetOffRequest request,
        bool isBack,
        HttpContext http,
        NpgsqlDataSource dataSource,
        ITenantContext tenant,
        ICallerContext caller,
        IPermissionChecker permissions,
        IRealtimeEventService realtime,
        ILoggerFactory logs,
        CancellationToken cancellationToken)
    {
        if (caller.UserId is not { } userId)
        {
            return Results.Unauthorized();
        }

        var ids = (request.OrderIds ?? []).Distinct().ToArray();
        if (ids.Length is 0 or > MaxAtOnce)
        {
            return EndpointHelpers.Invalid("orderIds", $"Pick 1 to {MaxAtOnce} orders.");
        }

        var orgId = tenant.FarmId.Value;
        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken);
        var ownOnly = await OwnOnlyAsync(permissions, userId, cancellationToken);
        var (from, to) = isBack ? ("out_for_delivery", "packed") : ("packed", "out_for_delivery");
        List<StopNow> stops = [];
        var moved = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (conn, tx) =>
        {
            stops = await HoldAsync(conn, tx, orgId, ids, cancellationToken);
            if (WhyNot(stops, ids.Length, scope, ownOnly) is { } problem)
            {
                return problem;
            }

            if (stops.Any(s => s.Status != from))
            {
                return isBack
                    ? Changed()
                    : Conflict("Some of these aren't packed yet. Pack them first.", "not_packed");
            }

            if (stops.Any(s => s.RiderId is null))
            {
                return Conflict("Give these to a rider first.", "no_rider");
            }

            if (isBack && stops.Any(s => s.HasRefundedItems))
            {
                return Conflict("Items on one of these were refunded after it was sent, so it can't be packed again.", "cant_go_back");
            }

            await using var update = EndpointHelpers.Sql(conn, tx, """
                update public.sales_orders
                set status = @to::public.sales_order_status, delivery_started_at = case when @is_back then null else now() end,
                    updated_by_user_id = @user_id, updated_at = now()
                where id = any(@ids) and organization_id = @org_id
                """);
            update.Parameters
                .AddTyped("to", NpgsqlDbType.Text, to)
                .AddTyped("is_back", NpgsqlDbType.Boolean, isBack)
                .AddTyped("user_id", NpgsqlDbType.Uuid, userId)
                .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await update.ExecuteNonQueryAsync(cancellationToken);
            return Results.NoContent();
        }, cancellationToken);
        if (!EndpointHelpers.IsSuccess(moved))
        {
            return moved;
        }

        foreach (var stop in stops)
        {
            if (!isBack)
            {
                // Made when it was packed. One that couldn't be made then is tried again.
                await OrderBills.FollowAsync(dataSource, logs.CreateLogger("OrderBills"), orgId, stop.Id, userId);
            }

            Publish(realtime, orgId, stop, to);
        }

        return moved;
    }

    /// <summary>Delivered, with the money taken at the door. Both are saved or neither.</summary>
    private static async Task<IResult> DeliveredAsync(
        Guid id,
        StopDeliveredRequest request,
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] IPermissionChecker permissions,
        [FromServices] IRealtimeEventService realtime,
        [FromServices] ILoggerFactory logs,
        CancellationToken cancellationToken)
    {
        if (caller.UserId is not { } userId)
        {
            return Results.Unauthorized();
        }

        var method = EndpointHelpers.TrimOrNull(request.Method)?.ToLowerInvariant();
        if (method is not (null or "cash" or "upi"))
        {
            return EndpointHelpers.Invalid("method", "Say cash or upi.");
        }

        var amount = request.Amount ?? 0m;
        if (method is not null && (amount <= 0 || decimal.Round(amount, 2) != amount))
        {
            return EndpointHelpers.Invalid("amount", "Enter an amount above zero with at most two decimals.");
        }

        var orgId = tenant.FarmId.Value;
        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken);
        var ownOnly = await OwnOnlyAsync(permissions, userId, cancellationToken);
        StopNow? stop = null;
        string? paid = null;
        var saved = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (conn, tx) =>
        {
            var held = await HoldAsync(conn, tx, orgId, [id], cancellationToken);
            if (WhyNot(held, 1, scope, ownOnly) is { } problem)
            {
                return problem;
            }

            stop = held[0];
            if (stop.Status is not ("packed" or "out_for_delivery"))
            {
                return Conflict("It isn't packed yet. Pack it first.", "not_packed");
            }

            if (method is not null)
            {
                var (refused, status) = await OrderPayments.TakeAsync(
                    conn, tx, orgId, id, method, amount, null, userId, ["packed", "out_for_delivery"], cancellationToken, riderHasIt: true);
                if (refused is not null)
                {
                    return refused;
                }

                paid = status;
            }

            var delivered = await OrderEndpoints.DeliverAsync(conn, tx, orgId, userId, id, stop.Status, null, cancellationToken);
            return EndpointHelpers.IsSuccess(delivered) ? Results.NoContent() : delivered;
        }, cancellationToken);
        if (!EndpointHelpers.IsSuccess(saved) || stop is null)
        {
            return saved;
        }

        await OrderBills.FollowAsync(dataSource, logs.CreateLogger("OrderBills"), orgId, id, userId);
        if (method is not null)
        {
            realtime.Publish(orgId, GatewayPayments.PaymentEvent, new { orderId = id, linkStatus = (string?)null, paymentStatus = paid });
        }

        Publish(realtime, orgId, stop, "delivered");
        return saved;
    }

    /// <summary>Nobody took it. It's tried again at a new time, or comes back to the shop and waits for staff.</summary>
    private static async Task<IResult> NotDeliveredAsync(
        Guid id,
        StopNotDeliveredRequest request,
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] IPermissionChecker permissions,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        if (caller.UserId is not { } userId)
        {
            return Results.Unauthorized();
        }

        var reason = request.Reason?.Trim().ToLowerInvariant();
        var note = EndpointHelpers.TrimOrNull(request.Note);
        if (reason is null || !Reasons.Contains(reason))
        {
            return EndpointHelpers.Invalid("reason", "Pick what happened.");
        }

        if (note is { Length: > MaxNote } || (reason == "other" && note is null))
        {
            return EndpointHelpers.Invalid("note", note is null ? "Say what happened." : $"Keep it to {MaxNote} characters.");
        }

        if (reason == "refused" && request.Next is not null)
        {
            return EndpointHelpers.Invalid("next", "They don't want it, so it comes back to the shop.");
        }

        var orgId = tenant.FarmId.Value;
        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken);
        var ownOnly = await OwnOnlyAsync(permissions, userId, cancellationToken);
        StopNow? stop = null;
        var movedTo = "packed";
        var saved = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (conn, tx) =>
        {
            var held = await HoldAsync(conn, tx, orgId, [id], cancellationToken);
            if (WhyNot(held, 1, scope, ownOnly) is { } problem)
            {
                return problem;
            }

            stop = held[0];
            if (stop.Status is not ("packed" or "out_for_delivery"))
            {
                return Conflict("It isn't packed yet, so nobody has taken it to the door.", "not_packed");
            }

            Agreed? agreed = null;
            if (request.Next is { } next)
            {
                var (wrong, time) = await AgreeAsync(conn, tx, orgId, stop, next, cancellationToken);
                if (wrong is not null)
                {
                    return wrong;
                }

                agreed = time;
            }

            // Later today it stays with the rider. Items refunded on the way can't be packed again.
            movedTo = stop.Status == "out_for_delivery" && (stop.HasRefundedItems || agreed is { IsToday: true }) ? "out_for_delivery" : "packed";
            if (agreed is not null)
            {
                await SaveTimeAsync(conn, tx, orgId, userId, id, agreed, cancellationToken);
            }

            await using var update = EndpointHelpers.Sql(conn, tx, """
                update public.sales_orders
                set status = @status::public.sales_order_status,
                    assigned_driver_user_id = case when @keeps_rider then assigned_driver_user_id end,
                    delivery_stop_sequence = null, delivery_leg_seconds = null, delivery_leg_meters = null,
                    delivery_started_at = case when @status = 'packed' then null else delivery_started_at end,
                    updated_by_user_id = @user_id, updated_at = now()
                where id = @id and organization_id = @org_id;

                insert into public.delivery_attempts
                    (organization_id, sales_order_id, driver_user_id, outcome, reason, note, next_date, next_from, next_until)
                values (@org_id, @id, @rider, case when @next_date is null then 'failed' else 'again' end, @reason, @note, @next_date, @next_from, @next_until);
                """);
            update.Parameters
                .AddTyped("status", NpgsqlDbType.Text, movedTo)
                .AddTyped("keeps_rider", NpgsqlDbType.Boolean, agreed is not null)
                .AddTyped("user_id", NpgsqlDbType.Uuid, userId)
                .AddTyped("id", NpgsqlDbType.Uuid, id)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("rider", NpgsqlDbType.Uuid, stop.RiderId)
                .AddTyped("reason", NpgsqlDbType.Text, reason)
                .AddTyped("note", NpgsqlDbType.Text, note)
                .AddTyped("next_date", NpgsqlDbType.Date, agreed?.Date)
                .AddTyped("next_from", NpgsqlDbType.TimestampTz, agreed?.From?.ToUniversalTime())
                .AddTyped("next_until", NpgsqlDbType.TimestampTz, agreed?.Until?.ToUniversalTime());
            await update.ExecuteNonQueryAsync(cancellationToken);
            return agreed is null ? Results.NoContent() : Results.Ok(new AgreedTimeResponse(agreed.Date, agreed.From, agreed.Until));
        }, cancellationToken);
        if (EndpointHelpers.IsSuccess(saved) && stop is not null)
        {
            Publish(realtime, orgId, stop, movedTo);
        }

        return saved;
    }

    private static async Task<IResult> TimesAsync(
        Guid id,
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] IPermissionChecker permissions,
        CancellationToken cancellationToken)
    {
        if (caller.UserId is not { } userId)
        {
            return Results.Unauthorized();
        }

        http.Response.Headers.CacheControl = "no-store";
        var orgId = tenant.FarmId.Value;
        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken);
        var ownOnly = await OwnOnlyAsync(permissions, userId, cancellationToken);
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        var held = await HoldAsync(conn, tx, orgId, [id], cancellationToken);
        return WhyNot(held, 1, scope, ownOnly) ?? Results.Ok(new { days = (await NewTimesAsync(conn, tx, orgId, held[0], cancellationToken)).Days });
    }

    /// <summary>A new time staff agreed with the customer. It's free, and it can be one that closed or is full.</summary>
    private static async Task<IResult> ChangeTimeAsync(
        Guid id,
        AgreedTime request,
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] IPermissionChecker permissions,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        if (caller.UserId is not { } userId)
        {
            return Results.Unauthorized();
        }

        var orgId = tenant.FarmId.Value;
        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken);
        var ownOnly = await OwnOnlyAsync(permissions, userId, cancellationToken);
        StopNow? stop = null;
        var saved = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (conn, tx) =>
        {
            var held = await HoldAsync(conn, tx, orgId, [id], cancellationToken);
            if (WhyNot(held, 1, scope, ownOnly) is { } problem)
            {
                return problem;
            }

            stop = held[0];
            var (wrong, agreed) = await AgreeAsync(conn, tx, orgId, stop, request, cancellationToken);
            if (wrong is not null || agreed is null)
            {
                return wrong ?? Changed();
            }

            if (stop.Status == "out_for_delivery" && !agreed.IsToday)
            {
                return Conflict("It's on the way. Mark it not delivered to try another day.", "on_the_way");
            }

            await SaveTimeAsync(conn, tx, orgId, userId, id, agreed, cancellationToken);
            return Results.Ok(new AgreedTimeResponse(agreed.Date, agreed.From, agreed.Until));
        }, cancellationToken);
        if (EndpointHelpers.IsSuccess(saved) && stop is not null)
        {
            Publish(realtime, orgId, stop, stop.Status);
        }

        return saved;
    }

    /// <summary>A courier takes it instead, or the brand's own riders after all. Returns what it was, to undo it with.</summary>
    private static async Task<IResult> ChangeCarrierAsync(
        Guid id,
        StopCarrier request,
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        if (caller.UserId is not { } userId)
        {
            return Results.Unauthorized();
        }

        if (request.CarriedBy is not (DeliveryCarriers.Own or DeliveryCarriers.Courier))
        {
            return EndpointHelpers.Invalid("carriedBy", "Say own or courier.");
        }

        var orgId = tenant.FarmId.Value;
        var isOwn = request.CarriedBy == DeliveryCarriers.Own;
        if (isOwn && request.RiderId is { } rider && !await DeliveryRiders.CanDeliverAsync(dataSource, orgId, [rider], cancellationToken))
        {
            return EndpointHelpers.Invalid("riderId", "They can't deliver for you any more. Pick someone else.");
        }

        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken);
        StopNow? stop = null;
        var saved = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (conn, tx) =>
        {
            var held = await HoldAsync(conn, tx, orgId, [id], cancellationToken);
            if (WhyNot(held, 1, scope, mayBeCourier: true) is { } problem)
            {
                return problem;
            }

            stop = held[0];
            if (stop.Status == "out_for_delivery")
            {
                return Conflict("It's already on the way.", "on_the_way");
            }

            await using var update = EndpointHelpers.Sql(conn, tx, """
                update public.sales_orders o
                set carried_by = @carried_by,
                    assigned_driver_user_id = case when @is_own then @rider end,
                    delivery_stop_sequence = case when @is_own then @place::smallint end,
                    -- The time it had before, if that's still one of its area's.
                    delivery_slot_id = case when @is_own and o.delivery_choice is not null then coalesce((
                        select s.id from public.delivery_slots s
                        where s.id = @slot and s.zone_id = o.delivery_zone_id and s.organization_id = o.organization_id), o.delivery_slot_id)
                        else o.delivery_slot_id end,
                    courier_name = null, tracking_number = null, tracking_url = null,
                    updated_by_user_id = @user_id, updated_at = now()
                where o.id = @id and o.organization_id = @org_id
                """);
            update.Parameters
                .AddTyped("carried_by", NpgsqlDbType.Text, request.CarriedBy)
                .AddTyped("is_own", NpgsqlDbType.Boolean, isOwn)
                .AddTyped("rider", NpgsqlDbType.Uuid, request.RiderId)
                .AddTyped("place", NpgsqlDbType.Smallint, request.Place)
                .AddTyped("slot", NpgsqlDbType.Uuid, request.SlotId)
                .AddTyped("user_id", NpgsqlDbType.Uuid, userId)
                .AddTyped("id", NpgsqlDbType.Uuid, id)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await update.ExecuteNonQueryAsync(cancellationToken);
            return Results.Ok(new StopCarrier(stop.CarriedBy ?? DeliveryCarriers.Own, stop.RiderId, stop.Place, stop.SlotId));
        }, cancellationToken);
        if (EndpointHelpers.IsSuccess(saved) && stop is not null)
        {
            Publish(realtime, orgId, stop, stop.Status);
        }

        return saved;
    }

    /// <summary>Staff put the order on the map themselves.</summary>
    private static async Task<IResult> SetPlaceAsync(
        Guid id,
        DeliveryPoint request,
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] IPermissionChecker permissions,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        if (caller.UserId is not { } userId)
        {
            return Results.Unauthorized();
        }

        if (request.Latitude is not (>= -90 and <= 90) || request.Longitude is not (>= -180 and <= 180))
        {
            return EndpointHelpers.Invalid("latitude", "That place isn't on the map.");
        }

        var orgId = tenant.FarmId.Value;
        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken);
        var ownOnly = await OwnOnlyAsync(permissions, userId, cancellationToken);
        StopNow? stop = null;
        var saved = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (conn, tx) =>
        {
            var held = await HoldAsync(conn, tx, orgId, [id], cancellationToken);
            if (WhyNot(held, 1, scope, ownOnly) is { } problem)
            {
                return problem;
            }

            stop = held[0];
            await SavePlacesAsync(conn, tx, orgId, userId, [(stop, new GeocodeHit(request.Latitude, request.Longitude, false, string.Empty))], cancellationToken);
            return Results.NoContent();
        }, cancellationToken);
        if (EndpointHelpers.IsSuccess(saved) && stop is not null)
        {
            Publish(realtime, orgId, stop, stop.Status);
        }

        return saved;
    }

    /// <summary>Looks up where these addresses are, for the map. One that wasn't found isn't asked about again.</summary>
    private static async Task<IResult> FindPlacesAsync(
        PlaceStopsRequest request,
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] IGoogleRoutes google,
        [FromServices] ILoggerFactory logs,
        CancellationToken cancellationToken)
    {
        if (caller.UserId is not { } userId)
        {
            return Results.Unauthorized();
        }

        var ids = (request.OrderIds ?? []).Distinct().ToArray();
        if (ids.Length is 0 or > MaxAtOnce)
        {
            return EndpointHelpers.Invalid("orderIds", $"Pick 1 to {MaxAtOnce} orders.");
        }

        if (!google.IsReady)
        {
            return Results.Ok(new PlaceStopsResponse(0));
        }

        var orgId = tenant.FarmId.Value;
        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken);
        List<StopNow> stops;
        await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken))
        {
            stops = (await HoldAsync(conn, null, orgId, ids, cancellationToken))
                .Where(s => scope.Allows(s.FacilityId) && s.PlacedAddress != s.Address && !(s.IsPlaced && s.PlacedAddress is null))
                .ToList();
        }

        var found = new (StopNow Stop, GeocodeHit? Hit)[stops.Count];
        try
        {
            await Parallel.ForAsync(0, stops.Count, new ParallelOptions { MaxDegreeOfParallelism = 5, CancellationToken = cancellationToken }, async (i, token) =>
                found[i] = (stops[i], await google.GeocodeAsync(stops[i].Address, token)));
        }
        catch (Exception exception) when (exception is GoogleRoutesException or HttpRequestException)
        {
            // The map still works. These stay in the list under it until the next time.
            logs.CreateLogger("DeliveryDay").LogWarning(exception, "Couldn't look up where {Count} orders go.", stops.Count);
            found = found.Where(f => f.Hit is not null).ToArray();
        }

        if (found.Length > 0)
        {
            var saved = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (conn, tx) =>
            {
                await SavePlacesAsync(conn, tx, orgId, userId, found, cancellationToken);
                return Results.NoContent();
            }, cancellationToken);
            if (!EndpointHelpers.IsSuccess(saved))
            {
                return saved;
            }
        }

        return Results.Ok(new PlaceStopsResponse(found.Count(f => f.Hit is not null)));
    }

    private static async Task SavePlacesAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid userId, IReadOnlyCollection<(StopNow Stop, GeocodeHit? Hit)> places, CancellationToken cancellationToken)
    {
        await using var update = EndpointHelpers.Sql(conn, tx, """
            update public.sales_orders o
            set delivery_latitude = p.latitude, delivery_longitude = p.longitude, delivery_geocoded_address = p.address,
                delivery_geocode_partial = p.is_rough, delivery_geocoded_place = p.place,
                delivery_leg_seconds = null, delivery_leg_meters = null, updated_by_user_id = @user_id, updated_at = now()
            from unnest(@ids, @latitudes, @longitudes, @addresses, @rough, @places) as p (id, latitude, longitude, address, is_rough, place)
            where o.id = p.id and o.organization_id = @org_id
            """);
        update.Parameters
            .AddTyped("user_id", NpgsqlDbType.Uuid, userId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, places.Select(p => p.Stop.Id).ToArray())
            .AddTyped("latitudes", NpgsqlDbType.Array | NpgsqlDbType.Double, places.Select(p => p.Hit?.Latitude).ToArray())
            .AddTyped("longitudes", NpgsqlDbType.Array | NpgsqlDbType.Double, places.Select(p => p.Hit?.Longitude).ToArray())
            .AddTyped("addresses", NpgsqlDbType.Array | NpgsqlDbType.Text, places.Select(p => p.Stop.Address).ToArray())
            .AddTyped("rough", NpgsqlDbType.Array | NpgsqlDbType.Boolean, places.Select(p => p.Hit?.Partial ?? false).ToArray())
            .AddTyped("places", NpgsqlDbType.Array | NpgsqlDbType.Text, places.Select(p => EndpointHelpers.TrimOrNull(p.Hit?.Place)).ToArray());
        await update.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>An order as it is now, held until the transaction ends.</summary>
    private sealed record StopNow(
        Guid Id, string OrderNumber, Guid FacilityId, string Status, DateOnly Date, Guid? RiderId, short? Place,
        string? CarriedBy, Guid? AreaId, Guid? SlotId, bool HasRefundedItems, string Address, string? PlacedAddress, bool IsPlaced);

    private static async Task<List<StopNow>> HoldAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid orgId, Guid[] ids, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand($"""
            select o.id, o.order_number, o.facility_id, o.status::text, o.target_delivery_date, o.assigned_driver_user_id, o.delivery_stop_sequence,
                   o.carried_by, o.delivery_zone_id, o.delivery_slot_id,
                   exists (select 1 from public.sales_order_lines l
                           where l.sales_order_id = o.id and l.organization_id = o.organization_id and l.refunded_quantity > 0),
                   o.delivery_address_line1, o.delivery_address_line2, o.delivery_city, o.delivery_state_province, o.delivery_postal_code,
                   o.delivery_country, o.delivery_geocoded_address, o.delivery_latitude is not null
            from public.sales_orders o
            where o.id = any(@ids) and o.organization_id = @org_id and o.channel <> 'pos' and not o.subscription_delivery_hidden
            order by o.id
            {(tx is null ? string.Empty : "for update of o")}
            """, conn, tx);
        cmd.Parameters.AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        var stops = new List<StopNow>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            stops.Add(new StopNow(
                reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2), reader.GetString(3), reader.GetFieldValue<DateOnly>(4),
                reader.IsDBNull(5) ? null : reader.GetGuid(5), reader.IsDBNull(6) ? null : reader.GetInt16(6), Text(reader, 7),
                reader.IsDBNull(8) ? null : reader.GetGuid(8), reader.IsDBNull(9) ? null : reader.GetGuid(9), reader.GetBoolean(10),
                DeliveryRouting.AddressOf(
                    reader.GetString(11), Text(reader, 12), reader.GetString(13), Text(reader, 14), reader.GetString(15), reader.GetString(16)),
                Text(reader, 17), reader.GetBoolean(18)));
        }

        return stops;
    }

    /// <summary>Why these can't be changed here now. Null when they can.</summary>
    /// <param name="ownOnly">A rider, who may only touch what they have.</param>
    private static IResult? WhyNot(List<StopNow> stops, int asked, FacilityAccessScope scope, Guid? ownOnly = null, bool mayBeCourier = false)
    {
        if (stops.Count != asked || stops.Any(s => !scope.Allows(s.FacilityId)))
        {
            return Results.NotFound();
        }

        if (ownOnly is { } rider && stops.Any(s => s.RiderId != rider))
        {
            return Results.Problem(title: "Forbidden", detail: "Somebody else has this order.", statusCode: StatusCodes.Status403Forbidden);
        }

        if (stops.FirstOrDefault(s => s.Status is "delivered" or "cancelled" or "draft") is { } closed)
        {
            return Conflict(closed.Status switch
            {
                "delivered" => "It's already delivered.",
                "cancelled" => "This order is cancelled.",
                _ => "This order isn't confirmed yet.",
            }, "order_closed");
        }

        return !mayBeCourier && stops.Any(s => s.CarriedBy == DeliveryCarriers.Courier)
            ? Conflict("A courier is taking it.", "with_courier")
            : null;
    }

    /// <summary>The caller, when they're a rider who may only touch their own stops.</summary>
    private static async Task<Guid?> OwnOnlyAsync(IPermissionChecker permissions, Guid userId, CancellationToken cancellationToken) =>
        await permissions.HasAnyPermissionAsync(Dispatchers, cancellationToken) ? null : userId;

    private sealed record Agreed(DateOnly Date, string Choice, Guid? SlotId, DateTimeOffset? From, DateTimeOffset? Until, bool IsToday);

    private static async Task<(List<DeliveryNewDay> Days, DateOnly Today, string? Timezone)> NewTimesAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, StopNow stop, CancellationToken cancellationToken)
    {
        var timezone = await TimezoneAsync(conn, tx, orgId, cancellationToken);
        var now = FarmClock.LocalTimeInZone(DateTimeOffset.UtcNow, timezone);
        await using var cmd = new NpgsqlCommand("""
            select delivery_days from public.delivery_zones where id = @area and organization_id = @org_id;

            select id, days, starts_at, ends_at, cutoff_days_before, cutoff_time, most_orders
            from public.delivery_slots
            where zone_id = @area and organization_id = @org_id
            order by starts_at, ends_at, id;

            select slot_id, delivery_date, orders from private.delivery_slot_orders(@org_id, @area, @from, @until);
            """, conn, tx);
        cmd.Parameters
            .AddTyped("area", NpgsqlDbType.Uuid, stop.AreaId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("from", NpgsqlDbType.Date, DateOnly.FromDateTime(now))
            .AddTyped("until", NpgsqlDbType.Date, DateOnly.FromDateTime(now).AddDays(DeliveryDay.NewTimeDaysAhead));
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var areaDays = await reader.ReadAsync(cancellationToken) ? reader.GetFieldValue<short[]>(0) : [];
        var slots = new List<DeliverySlot>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            slots.Add(DeliveryChoices.ReadSlot(reader, 0));
        }

        var orders = new Dictionary<(Guid, DateOnly), int>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            orders[(reader.GetGuid(0), reader.GetFieldValue<DateOnly>(1))] = reader.GetInt32(2);
        }

        // The order is in its own time already, so that one isn't fuller because of it.
        if (stop.SlotId is { } own && orders.TryGetValue((own, stop.Date), out var count))
        {
            orders[(own, stop.Date)] = count - 1;
        }

        return (DeliveryDay.NewTimes(areaDays, slots, orders, now), DateOnly.FromDateTime(now), timezone);
    }

    private static async Task<(IResult? Wrong, Agreed? Time)> AgreeAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, StopNow stop, AgreedTime asked, CancellationToken cancellationToken)
    {
        if (asked.Date is not { } date)
        {
            return (EndpointHelpers.Invalid("date", "Pick a day."), null);
        }

        var (days, today, timezone) = await NewTimesAsync(conn, tx, orgId, stop, cancellationToken);
        if (days.FirstOrDefault(d => d.Date == date) is not { } day)
        {
            return (EndpointHelpers.Invalid("date", "You can't deliver there that day. Pick another."), null);
        }

        var choice = date == today ? DeliveryKinds.Today : date == today.AddDays(1) ? DeliveryKinds.Tomorrow : DeliveryKinds.PickDay;
        if (asked.SlotId is not { } slotId)
        {
            return (null, new Agreed(date, choice, null, null, null, date == today));
        }

        if (day.Times.FirstOrDefault(t => t.SlotId == slotId) is not { } time)
        {
            return (Conflict("That time is over. Pick another.", DeliveryChoices.NotAvailable), null);
        }

        DateTimeOffset At(string text) =>
            FarmClock.ToUtc(date, TimeOnly.ParseExact(text, "HH:mm", CultureInfo.InvariantCulture), timezone);
        return (null, new Agreed(date, choice, slotId, At(time.From), At(time.Until), date == today));
    }

    private static async Task SaveTimeAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid userId, Guid orderId, Agreed time, CancellationToken cancellationToken)
    {
        await using var update = EndpointHelpers.Sql(conn, tx, """
            update public.sales_orders
            set target_delivery_date = @date,
                -- An order that only ever had a date keeps it that way until it gets a time.
                delivery_choice = case when delivery_choice is null and @slot is null then null else @choice end,
                carried_by = case when delivery_choice is null and @slot is null then carried_by else 'own' end,
                delivery_slot_id = @slot, promised_from = @from, promised_until = @until,
                updated_by_user_id = @user_id, updated_at = now()
            where id = @id and organization_id = @org_id
            """);
        update.Parameters
            .AddTyped("date", NpgsqlDbType.Date, time.Date)
            .AddTyped("choice", NpgsqlDbType.Text, time.Choice)
            .AddTyped("slot", NpgsqlDbType.Uuid, time.SlotId)
            .AddTyped("from", NpgsqlDbType.TimestampTz, time.From?.ToUniversalTime())
            .AddTyped("until", NpgsqlDbType.TimestampTz, time.Until?.ToUniversalTime())
            .AddTyped("user_id", NpgsqlDbType.Uuid, userId)
            .AddTyped("id", NpgsqlDbType.Uuid, orderId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        await update.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<string?> TimezoneAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, Guid orgId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("select timezone from public.organizations where id = @org_id", conn, tx);
        cmd.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        return await cmd.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static void Publish(IRealtimeEventService realtime, Guid orgId, StopNow stop, string status) =>
        realtime.Publish(orgId, "delivery.updated", new { orderId = stop.Id, orderNumber = stop.OrderNumber, facilityId = stop.FacilityId, status });

    private static IResult Changed() => Conflict("Somebody changed this order just now. Look again.", "order_changed");

    private static IResult Conflict(string detail, string code) => Results.Problem(
        title: "Can't do that now",
        detail: detail,
        statusCode: StatusCodes.Status409Conflict,
        extensions: new Dictionary<string, object?> { ["code"] = code });

    private static string? Text(NpgsqlDataReader reader, int at) => reader.IsDBNull(at) ? null : reader.GetString(at);
}
