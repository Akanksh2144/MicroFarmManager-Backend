using System.Globalization;
using System.Security.Claims;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Delivery routes for the MFM Ops driver screens. Drivers see only stops
/// assigned to them; members who manage orders see every stop (including
/// unassigned). Proof photos and signatures are uploaded by the app straight to
/// the private delivery-proofs bucket under &lt;org&gt;/&lt;order&gt;/ and recorded here.
/// </summary>
public static class DeliveryEndpoints
{
    private static readonly string RouteDayFilter = $"""
                and (
                        (o.target_delivery_date = @day and o.status in ('confirmed', 'in_preparation', 'packed', 'out_for_delivery', 'delivered'))
                     or (o.target_delivery_date < @day
                         and o.status in ('packed', 'out_for_delivery')
                         and coalesce(o.internal_notes, '') not like '{DeliveryImport.NotesPrefix}%')
                  )
                """;

    private static readonly string[] Dispatchers = DeliveryDispatch.PermissionCodes;

    private const int MaxHandbackReason = 300;

    private const int MaxStops = 300;

    private readonly record struct MeasuredVisit(Guid Facility, short Sequence, long Latitude, long Longitude)
    {
        public static MeasuredVisit? From(Guid facility, short? sequence, double? latitude, double? longitude) =>
            sequence is { } number && latitude is { } lat && longitude is { } lng
                ? new(facility, number, DeliveryRouting.Scale(lat), DeliveryRouting.Scale(lng))
                : null;

        public static bool HasDistance(int? meters, int? seconds) =>
            meters is >= 0 && (meters > 0 || seconds is not null);

        // Older routes left both fields null on subsequent orders at the same visit.
        public static bool IsSharedStop(int? meters, int? seconds, MeasuredVisit? pin, MeasuredVisit? previous) =>
            meters is null && seconds is null && pin is { } current && previous is { } prior
            && current.Facility == prior.Facility && current.Sequence == prior.Sequence + 1
            && current.Latitude == prior.Latitude && current.Longitude == prior.Longitude;
    }

    private static readonly HashSet<string> ProofTypes = ["photo", "signature"];

    /// <summary>A driver takes payment once the order is packed, at the door or just after.</summary>
    private static readonly string[] CollectStatuses = ["packed", "out_for_delivery", "delivered"];

    public static IEndpointRouteBuilder MapDeliveryEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/deliveries").RequireAuthorization().RequireActiveMember();

        // A signed-in caller can draw a road without belonging to a farm. The key stays here.
        app.MapPost("/api/v1/deliveries/path", DeliveryPickup.TraceAsync)
            .WithName("TraceDeliveryPath")
            .RequireAuthorization();

        // Visit order for arbitrary pins (dispatch / delivery-test). Farm drag-order stays at /order.
        app.MapPost("/api/v1/deliveries/stop-order", DeliveryPickup.OrderAsync)
            .WithName("RankDeliveryStops")
            .RequireAuthorization();

        // Address → pin for spreadsheet import (dispatch office has no farm membership).
        app.MapGet("/api/v1/deliveries/place", DeliveryPickup.PlaceAsync)
            .WithName("PlaceDeliveryPin")
            .RequireAuthorization();

        app.MapPost(DemoDeliveryNotice.Path, DemoDeliveryNotice.SendAsync)
            .WithName("SendDemoDeliveryNotice")
            .RequireAuthorization();

        group.MapGet("/", async (
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            DateOnly? date,
            Guid? facilityId,
            CancellationToken cancellationToken) =>
        {
            if (caller.UserId is not { } userId)
            {
                return Results.Unauthorized();
            }

            var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
            if (facilityId is { } requestedFacility && !scope.Allows(requestedFacility))
            {
                return FacilityAccess.Denied();
            }

            var day = date ?? await FarmCalendar.TodayAsync(db, facilityId, cancellationToken).ConfigureAwait(false);

            await using var command = dataSource.CreateCommand($"""
                select o.id, o.order_number, o.status::text, o.fulfillment_status::text, o.facility_id,
                       o.target_delivery_date,
                       coalesce(nullif(btrim(o.delivery_recipient_name), ''), c.name),
                       o.delivery_recipient_name, o.delivery_phone,
                       o.delivery_address_line1, o.delivery_address_line2, o.delivery_city,
                       o.delivery_state_province, o.delivery_postal_code, o.delivery_country,
                       o.delivery_instructions, o.assigned_driver_user_id, o.delivery_stop_sequence,
                       o.delivery_started_at, o.delivered_at,
                       (select count(*) from public.sales_order_lines l where l.sales_order_id = o.id and l.line_kind = 'product')::int,
                       (select coalesce(sum(l.quantity_ordered), 0) from public.sales_order_lines l
                        where l.sales_order_id = o.id and l.line_kind = 'product')::int,
                       (select count(*) from public.delivery_proofs p where p.sales_order_id = o.id)::int,
                       o.delivery_handback_reason, o.delivery_handback_at,
                       o.total_amount, o.currency, o.payment_status::text, {OrderPayments.PaidSql("o")},
                       {string.Format(CultureInfo.InvariantCulture, TrayMovements.LiveTraysSql, "o")}, tm.dropped, tm.collected,
                       o.delivery_latitude, o.delivery_longitude, o.delivery_geocode_partial, o.delivery_geocoded_place,
                       o.delivery_leg_seconds, o.delivery_leg_meters,
                       attempt.outcome, attempt.reason, attempt.driver_user_id,
                       coalesce(o.internal_notes, '') like '{DeliveryImport.NotesPrefix}%'
                from public.sales_orders o
                join public.customers c on c.id = o.customer_id
                left join public.customer_tray_movements tm on tm.sales_order_id = o.id
                left join lateral (
                    select a.outcome, a.reason, a.driver_user_id
                    from public.delivery_attempts a
                    where a.sales_order_id = o.id and a.organization_id = o.organization_id
                    order by a.created_at desc
                    limit 1
                ) attempt on true
                where o.organization_id = @org_id
                  and (@all_facilities or o.facility_id = any(@facility_ids))
                  and (@facility_id is null or o.facility_id = @facility_id)
                  {RouteDayFilter}
                  {DeliveryStopFilters.NotAwaitingPrepaid}
                  and (@see_all or o.assigned_driver_user_id = @user_id)
                order by o.delivery_stop_sequence nulls last, o.delivery_postal_code, o.created_at, o.id
                limit @limit
                """);
            command.Parameters.AddWithValue("limit", MaxStops + 1);
            command.Parameters.AddWithValue("org_id", tenant.FarmId.Value);
            command.Parameters.AddWithValue("all_facilities", scope.AllFacilities);
            command.Parameters.Add(new NpgsqlParameter("facility_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = scope.FacilityIds });
            command.Parameters.AddTyped("facility_id", NpgsqlDbType.Uuid, facilityId);
            command.Parameters.AddWithValue("day", day);
            command.Parameters.AddWithValue("see_all", await permissions.HasAnyPermissionAsync(Dispatchers, cancellationToken));
            command.Parameters.AddWithValue("user_id", userId);

            var stops = new List<DeliveryStopResponse>();
            var previousVisits = new Dictionary<(Guid Driver, Guid Facility), MeasuredVisit>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
                var stop = new DeliveryStopResponse(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetGuid(4),
                    reader.GetFieldValue<DateOnly>(5),
                    reader.GetString(6),
                    Text(7) ?? "",
                    Text(8),
                    reader.GetString(9),
                    Text(10),
                    reader.GetString(11),
                    Text(12),
                    reader.GetString(13),
                    reader.GetString(14).Trim(),
                    Text(15),
                    reader.IsDBNull(16) ? null : reader.GetGuid(16),
                    reader.IsDBNull(17) ? null : reader.GetInt16(17),
                    reader.IsDBNull(18) ? null : reader.GetFieldValue<DateTimeOffset>(18),
                    reader.IsDBNull(19) ? null : reader.GetFieldValue<DateTimeOffset>(19),
                    reader.GetInt32(20),
                    reader.GetInt32(21),
                    reader.GetInt32(22),
                    Text(23),
                    reader.IsDBNull(24) ? null : reader.GetFieldValue<DateTimeOffset>(24),
                    reader.GetDecimal(25),
                    reader.GetString(26).Trim(),
                    reader.GetString(27),
                    reader.GetDecimal(28),
                    reader.GetInt32(29),
                    reader.IsDBNull(30) ? null : reader.GetInt32(30),
                    reader.IsDBNull(31) ? null : reader.GetInt32(31),
                    reader.IsDBNull(32) ? null : reader.GetDouble(32),
                    reader.IsDBNull(33) ? null : reader.GetDouble(33),
                    reader.GetBoolean(34),
                    Text(35),
                    reader.IsDBNull(36) ? null : reader.GetInt32(36),
                    reader.IsDBNull(37) ? null : reader.GetInt32(37),
                    Text(38),
                    Text(39),
                    reader.IsDBNull(40) ? null : reader.GetGuid(40),
                    reader.GetBoolean(41));
                if (stop.AssignedDriverUserId is { } driver)
                {
                    var key = (driver, stop.FacilityId);
                    var pin = MeasuredVisit.From(stop.FacilityId, stop.StopSequence, stop.Latitude, stop.Longitude);
                    var previous = previousVisits.TryGetValue(key, out var visit) ? visit : (MeasuredVisit?)null;
                    if (MeasuredVisit.IsSharedStop(stop.LegMeters, stop.LegSeconds, pin, previous))
                    {
                        stop = stop with { LegMeters = 0, LegSeconds = 0 };
                    }

                    if (MeasuredVisit.HasDistance(stop.LegMeters, stop.LegSeconds) && pin is { } measured)
                    {
                        previousVisits[key] = measured;
                    }
                    else
                    {
                        previousVisits.Remove(key);
                    }
                }

                stops.Add(stop);
            }

            return Results.Ok(EndpointPaging.Truncate(http, stops, MaxStops));
        })
        .WithName("ListDeliveries")
        .RequirePermission("deliveries:view");

        group.MapGet("/day-summary", async (
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] IGoogleRoutes google,
            [FromServices] ILoggerFactory logs,
            [FromServices] ITenantContext tenant,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            DateOnly? date,
            Guid? driverUserId,
            Guid? facilityId,
            bool? estimateDistance,
            CancellationToken cancellationToken) =>
        {
            if (caller.UserId is not { } userId)
            {
                return Results.Unauthorized();
            }

            var isDispatcher = await permissions.HasAnyPermissionAsync(Dispatchers, cancellationToken).ConfigureAwait(false);
            var driverId = driverUserId ?? userId;
            if (driverId != userId && !isDispatcher)
            {
                return Results.Problem(
                    title: "Forbidden",
                    detail: "You can only view your own trip summary.",
                    statusCode: StatusCodes.Status403Forbidden);
            }

            var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
            if (facilityId is { } requestedFacility && !scope.Allows(requestedFacility))
            {
                return FacilityAccess.Denied();
            }

            var day = date ?? await FarmCalendar.TodayAsync(db, facilityId, cancellationToken).ConfigureAwait(false);
            var orgId = tenant.FarmId.Value;

            await using var command = dataSource.CreateCommand($"""
                select o.id, o.status::text, o.assigned_driver_user_id,
                       o.delivery_started_at, o.delivered_at, o.delivery_leg_meters,
                       attempt.outcome, o.delivery_leg_seconds, o.facility_id, o.delivery_stop_sequence,
                       o.delivery_latitude, o.delivery_longitude
                from public.sales_orders o
                left join lateral (
                    select a.outcome
                    from public.delivery_attempts a
                    where a.sales_order_id = o.id and a.organization_id = o.organization_id
                    order by a.created_at desc
                    limit 1
                ) attempt on true
                where o.organization_id = @org_id
                  {RouteDayFilter}
                  and (@all_facilities or o.facility_id = any(@facility_ids))
                  and (@facility_id is null or o.facility_id = @facility_id)
                  {DeliveryStopFilters.NotAwaitingPrepaid}
                  and (
                        o.assigned_driver_user_id = @driver_id
                     or exists (
                            select 1 from public.delivery_attempts a
                            where a.sales_order_id = o.id
                              and a.organization_id = o.organization_id
                              and a.driver_user_id = @driver_id)
                  )
                order by o.facility_id, o.delivery_stop_sequence nulls last, o.id
                """);
            command.Parameters.AddWithValue("org_id", orgId);
            command.Parameters.AddWithValue("day", day);
            command.Parameters.AddWithValue("all_facilities", scope.AllFacilities);
            command.Parameters.Add(new NpgsqlParameter("facility_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = scope.FacilityIds });
            command.Parameters.AddTyped("facility_id", NpgsqlDbType.Uuid, facilityId);
            command.Parameters.AddWithValue("driver_id", driverId);

            var successful = 0;
            var failed = 0;
            var skipped = 0;
            var openAssigned = 0;
            long? plannedMeters = null;
            var missingLeg = false;
            DateTimeOffset? startedAt = null;
            DateTimeOffset? endedAt = null;
            var deliveredAt = new List<DateTimeOffset>();
            var deliveredIds = new List<Guid>();
            var deliveredFacilities = new HashSet<Guid>();
            MeasuredVisit? previousMeasuredStop = null;

            await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var status = reader.GetString(1);
                    var assigned = reader.IsDBNull(2) ? (Guid?)null : reader.GetGuid(2);
                    var started = reader.IsDBNull(3) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(3);
                    var delivered = reader.IsDBNull(4) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(4);
                    var meters = reader.IsDBNull(5) ? (int?)null : reader.GetInt32(5);
                    var outcome = reader.IsDBNull(6) ? null : reader.GetString(6);

                    if (assigned == driverId)
                    {
                        var seconds = reader.IsDBNull(7) ? (int?)null : reader.GetInt32(7);
                        var legKnown = MeasuredVisit.HasDistance(meters, seconds);
                        var stopPin = MeasuredVisit.From(reader.GetGuid(8),
                            reader.IsDBNull(9) ? null : reader.GetInt16(9),
                            reader.IsDBNull(10) ? null : reader.GetDouble(10),
                            reader.IsDBNull(11) ? null : reader.GetDouble(11));
                        var sharedVisit = MeasuredVisit.IsSharedStop(meters, seconds, stopPin, previousMeasuredStop);
                        if (legKnown || sharedVisit)
                        {
                            plannedMeters = (plannedMeters ?? 0) + (meters ?? 0);
                        }
                        else
                        {
                            missingLeg = true;
                        }

                        previousMeasuredStop = legKnown || sharedVisit ? stopPin : null;
                    }

                    if (assigned == driverId && status is not ("delivered" or "cancelled"))
                    {
                        openAssigned++;
                    }

                    if (status == "delivered" && assigned == driverId)
                    {
                        successful++;
                        deliveredIds.Add(reader.GetGuid(0));
                        deliveredFacilities.Add(reader.GetGuid(8));
                        if (delivered is { } at)
                        {
                            deliveredAt.Add(at);
                            endedAt = endedAt is null || at > endedAt ? at : endedAt;
                        }
                    }

                    if (outcome == "failed")
                    {
                        failed++;
                    }
                    else if (outcome == "skip" && status != "delivered" && assigned == driverId)
                    {
                        skipped++;
                    }

                    if (assigned == driverId && started is { } start)
                    {
                        startedAt = startedAt is null || start < startedAt ? start : startedAt;
                    }
                }
            }

            await using (var pickup = dataSource.CreateCommand("""
                select min(picked_up_at)
                from public.delivery_pickups
                where organization_id = @org_id
                  and driver_user_id = @driver_id
                  and route_date = @day
                  and (@all_facilities or facility_id = any(@facility_ids))
                  and (@facility_id is null or facility_id = @facility_id)
                """))
            {
                pickup.Parameters.AddWithValue("org_id", orgId);
                pickup.Parameters.AddWithValue("driver_id", driverId);
                pickup.Parameters.AddWithValue("day", day);
                pickup.Parameters.AddWithValue("all_facilities", scope.AllFacilities);
                pickup.Parameters.Add(new NpgsqlParameter("facility_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = scope.FacilityIds });
                pickup.Parameters.AddTyped("facility_id", NpgsqlDbType.Uuid, facilityId);
                var picked = await pickup.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                if (picked is DateTimeOffset pickupAt)
                {
                    startedAt = startedAt is null || pickupAt < startedAt ? pickupAt : startedAt;
                }
                else if (picked is DateTime pickupUtc)
                {
                    var pickupAtOffset = new DateTimeOffset(DateTime.SpecifyKind(pickupUtc, DateTimeKind.Utc));
                    startedAt = startedAt is null || pickupAtOffset < startedAt ? pickupAtOffset : startedAt;
                }
            }

            int? avgSeconds = null;
            if (deliveredAt.Count >= 2)
            {
                deliveredAt.Sort();
                long total = 0;
                for (var i = 1; i < deliveredAt.Count; i++)
                {
                    total += (long)(deliveredAt[i] - deliveredAt[i - 1]).TotalSeconds;
                }

                avgSeconds = (int)Math.Round(total / (double)(deliveredAt.Count - 1));
            }

            int? perKmMinor = null;
            int? perStopMinor = null;
            var combine = DeliveryTripEarnings.CombineSum;
            var currency = "INR";
            await using (var rates = dataSource.CreateCommand("""
                select m.delivery_pay_per_km_minor, m.delivery_pay_per_stop_minor, m.delivery_pay_combine,
                       btrim(o.currency)
                from public.organizations o
                left join public.organization_memberships m
                  on m.organization_id = o.id and m.user_id = @driver_id and m.status = 'active'
                where o.id = @org_id
                """))
            {
                rates.Parameters.AddWithValue("org_id", orgId);
                rates.Parameters.AddWithValue("driver_id", driverId);
                await using var rateReader = await rates.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (await rateReader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    perKmMinor = rateReader.IsDBNull(0) ? null : rateReader.GetInt32(0);
                    perStopMinor = rateReader.IsDBNull(1) ? null : rateReader.GetInt32(1);
                    if (!rateReader.IsDBNull(2))
                    {
                        combine = rateReader.GetString(2);
                    }

                    if (!rateReader.IsDBNull(3))
                    {
                        var code = rateReader.GetString(3);
                        if (!string.IsNullOrWhiteSpace(code))
                        {
                            currency = code;
                        }
                    }
                }
            }

            var planned = missingLeg || plannedMeters is null ? null : (int?)Math.Min(plannedMeters.Value, int.MaxValue);
            var distanceReconstructed = false;
            if (estimateDistance == true && planned is null && openAssigned == 0 && failed == 0 && deliveredFacilities.Count == 1)
            {
                planned = await DeliveryRouting.EstimateCompletedRouteAsync(
                    dataSource, google, logs.CreateLogger(nameof(DeliveryRouting)), orgId, driverId,
                    deliveredFacilities.Single(), deliveredIds, cancellationToken).ConfigureAwait(false);
                distanceReconstructed = planned is not null;
            }
            var (complete, needsDistance, earnings) = DeliveryTripEarnings.ForSummary(
                planned, successful, openAssigned, perKmMinor, perStopMinor, combine, currency);

            return Results.Ok(new DeliveryDaySummaryResponse(
                day,
                driverId,
                planned,
                successful,
                failed,
                skipped,
                avgSeconds,
                startedAt,
                endedAt,
                Complete: complete,
                TotalOrders: successful + openAssigned,
                PendingOrders: openAssigned,
                DistanceReconstructed: distanceReconstructed,
                EarningsRequireDistance: needsDistance,
                Earnings: earnings));
        })
        .WithName("GetDeliveryDaySummary")
        .RequirePermission("deliveries:view");

        group.MapGet("/drivers", async (
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            await using var command = dataSource.CreateCommand("""
                select distinct m.user_id, coalesce(nullif(btrim(m.display_name), ''), split_part(u.email, '@', 1), 'Driver')
                from public.organization_memberships m
                join auth.users u on u.id = m.user_id
                where m.organization_id = @org_id and m.status = 'active' and m.user_id is not null
                  and 'deliveries:complete' in (select private.membership_permission_codes(m.id))
                order by 2
                """);
            command.Parameters.AddWithValue("org_id", tenant.FarmId.Value);

            var drivers = new List<DriverResponse>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                drivers.Add(new DriverResponse(reader.GetGuid(0), reader.GetString(1)));
            }

            return Results.Ok(drivers);
        })
        .WithName("ListDrivers")
        .RequirePermission(Dispatchers);

        group.MapPost("/{id:guid}/assign", async (
            Guid id,
            AssignDeliveryRequest request,
            HttpContext http,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            if (caller.UserId is not { } userId)
            {
                return Results.Unauthorized();
            }

            if (request.StopSequence is < 1 or > 999)
            {
                return EndpointHelpers.Invalid(nameof(request.StopSequence), "Stop number must be between 1 and 999.");
            }

            var orgId = tenant.FarmId.Value;
            var stop = await LoadStopAsync(dataSource, orgId, id, cancellationToken).ConfigureAwait(false);
            if (stop is null || !(await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false)).Allows(stop.FacilityId))
            {
                return Results.NotFound();
            }

            // Drivers who hold a stop can only ask to hand it back. Dispatchers can move it.
            if (stop.DriverUserId == userId
                && request.DriverUserId != userId
                && !await permissions.HasAnyPermissionAsync(Dispatchers, cancellationToken).ConfigureAwait(false))
            {
                return Results.Problem(
                    title: "Forbidden",
                    detail: "This stop is on your route. Tell a dispatcher you can't do it so they can reassign it.",
                    statusCode: StatusCodes.Status403Forbidden);
            }

            if (!await permissions.HasAnyPermissionAsync(Dispatchers, cancellationToken).ConfigureAwait(false))
            {
                return Results.Problem(
                    title: "Forbidden",
                    detail: "Only a dispatcher can assign a stop to a driver.",
                    statusCode: StatusCodes.Status403Forbidden);
            }

            if (stop.Status is "delivered" or "cancelled")
            {
                return Results.Problem(
                    title: "Order closed",
                    detail: $"This order is already {stop.Status}.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            if (request.DriverUserId is { } driverId
                && !await IsDriverAsync(dataSource, orgId, driverId, cancellationToken).ConfigureAwait(false))
            {
                return EndpointHelpers.Invalid(nameof(request.DriverUserId), "That person is not an active driver in this organization.");
            }

            var previousDriver = stop.DriverUserId;
            var leavingPrevious = previousDriver is { } left
                && left != request.DriverUserId;
            var sameDriver = previousDriver is not null
                && previousDriver == request.DriverUserId;

            short? sequenceToWrite;
            var clearSequence = false;
            var clearLegs = false;
            if (request.DriverUserId is null)
            {
                clearSequence = true;
                clearLegs = true;
                sequenceToWrite = null;
            }
            else if (request.StopSequence is { } explicitSequence)
            {
                sequenceToWrite = (short)explicitSequence;
                clearLegs = leavingPrevious || previousDriver is null;
            }
            else if (sameDriver)
            {
                // Keep the number it has (e.g. confirming a handback).
                sequenceToWrite = null;
            }
            else
            {
                sequenceToWrite = (short)await DeliveryRouting.NextStopSequenceAsync(
                    dataSource,
                    orgId,
                    request.DriverUserId.Value,
                    stop.FacilityId,
                    stop.TargetDeliveryDate,
                    cancellationToken).ConfigureAwait(false);
                clearLegs = true;
            }

            await using var command = dataSource.CreateCommand("""
                update public.sales_orders
                set assigned_driver_user_id = @driver,
                    delivery_stop_sequence = case
                        when @clear_sequence then null
                        when @sequence is not null then @sequence
                        else delivery_stop_sequence
                    end,
                    delivery_leg_seconds = case when @clear_legs then null else delivery_leg_seconds end,
                    delivery_leg_meters = case when @clear_legs then null else delivery_leg_meters end,
                    delivery_handback_reason = null,
                    delivery_handback_at = null,
                    updated_by_user_id = @user_id,
                    updated_at = now()
                where id = @id and organization_id = @org_id
                  and assigned_driver_user_id is not distinct from @checked_driver
                  and status::text not in ('delivered', 'cancelled')
                """);
            command.Parameters.AddTyped("driver", NpgsqlDbType.Uuid, request.DriverUserId);
            command.Parameters.AddTyped("sequence", NpgsqlDbType.Smallint, sequenceToWrite);
            command.Parameters.AddWithValue("clear_sequence", clearSequence);
            command.Parameters.AddWithValue("clear_legs", clearLegs);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("org_id", orgId);
            command.Parameters.AddTyped("checked_driver", NpgsqlDbType.Uuid, previousDriver);
            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                return Results.Problem(
                    title: "Order changed",
                    detail: "Someone else changed this stop at the same time. Reload and try again.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            if (leavingPrevious && previousDriver is { } previous)
            {
                await DeliveryRouting.CompactOpenStopsAsync(
                    dataSource,
                    realtime,
                    orgId,
                    userId,
                    previous,
                    stop.FacilityId,
                    stop.TargetDeliveryDate,
                    cancellationToken).ConfigureAwait(false);
            }

            realtime.Publish(orgId, "delivery.assigned", new
            {
                orderId = id,
                orderNumber = stop.OrderNumber,
                facilityId = stop.FacilityId,
                deliveryDate = stop.TargetDeliveryDate,
                assignedDriverUserId = request.DriverUserId,
                assignedByUserId = userId,
            });

            // Assign updates the driver and closes gaps on the previous route. Optimize is still deliberate.
            return Results.NoContent();
        })
        .WithName("AssignDelivery")
        .RequirePermission([.. Dispatchers, "deliveries:complete"])
        .WithIdempotency();

        group.MapPost("/{id:guid}/handback", async (
            Guid id,
            HandbackDeliveryRequest request,
            HttpContext http,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            [FromServices] ICallerContext caller,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            if (caller.UserId is not { } userId)
            {
                return Results.Unauthorized();
            }

            var reason = EndpointHelpers.TrimOrNull(request.Reason);
            if (reason is null || reason.Length > MaxHandbackReason)
            {
                return EndpointHelpers.Invalid(nameof(request.Reason), $"Say why in 1 to {MaxHandbackReason} characters.");
            }

            var orgId = tenant.FarmId.Value;
            var stop = await LoadStopAsync(dataSource, orgId, id, cancellationToken).ConfigureAwait(false);
            if (stop is null || !(await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false)).Allows(stop.FacilityId))
            {
                return Results.NotFound();
            }

            if (stop.DriverUserId != userId)
            {
                return Results.Problem(
                    title: "Forbidden",
                    detail: "Only the driver on this stop can hand it back.",
                    statusCode: StatusCodes.Status403Forbidden);
            }

            if (stop.Status is "delivered" or "cancelled")
            {
                return Results.Problem(
                    title: "Order closed",
                    detail: $"This order is already {stop.Status}.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            await using var command = dataSource.CreateCommand("""
                update public.sales_orders
                set delivery_handback_reason = @reason,
                    delivery_handback_at = now(),
                    updated_by_user_id = @user_id,
                    updated_at = now()
                where id = @id and organization_id = @org_id and assigned_driver_user_id = @user_id
                """);
            command.Parameters.AddWithValue("reason", reason);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("org_id", orgId);
            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                return Results.Problem(
                    title: "Order changed",
                    detail: "The stop changed while this request was in flight. Reload and try again.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            realtime.Publish(orgId, DeliveryDispatch.HandbackEvent, new
            {
                orderId = id,
                orderNumber = stop.OrderNumber,
                facilityId = stop.FacilityId,
                deliveryDate = stop.TargetDeliveryDate,
                driverUserId = userId,
                reason,
            });
            return Results.NoContent();
        })
        .WithName("HandBackDelivery")
        .RequirePermission("deliveries:complete")
        .WithIdempotency();

        group.MapPost("/{id:guid}/start", async (
            Guid id,
            HttpContext http,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            if (caller.UserId is not { } userId)
            {
                return Results.Unauthorized();
            }

            var orgId = tenant.FarmId.Value;
            var (stop, denied) = await AuthorizeDriverAsync(http, dataSource, permissions, orgId, id, userId, cancellationToken).ConfigureAwait(false);
            if (denied is not null)
            {
                return denied;
            }

            if (stop!.Status is "out_for_delivery" or "delivered")
            {
                return Results.NoContent();
            }

            if (stop.Status != "packed")
            {
                return Results.Problem(
                    title: "Not ready",
                    detail: stop.Status == "cancelled" ? "This order was cancelled." : "This order has not been packed yet.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            await using var command = dataSource.CreateCommand("""
                update public.sales_orders
                set status = 'out_for_delivery',
                    assigned_driver_user_id = coalesce(assigned_driver_user_id, @user_id),
                    delivery_started_at = now(),
                    updated_by_user_id = @user_id,
                    updated_at = now()
                where id = @id and organization_id = @org_id and status = 'packed'
                """);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("org_id", orgId);
            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                return Results.Problem(
                    title: "Order changed",
                    detail: "The order changed while this request was in flight. Reload and try again.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            realtime.Publish(orgId, "delivery.updated", new { orderId = id, orderNumber = stop.OrderNumber, facilityId = stop.FacilityId, status = "out_for_delivery" });
            return Results.NoContent();
        })
        .WithName("StartDelivery")
        .RequirePermission("deliveries:complete")
        .WithIdempotency();

        group.MapPost("/{id:guid}/proof", async (
            Guid id,
            DeliveryProofRequest request,
            HttpContext http,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            CancellationToken cancellationToken) =>
        {
            if (caller.UserId is not { } userId)
            {
                return Results.Unauthorized();
            }

            var orgId = tenant.FarmId.Value;
            var errors = new Dictionary<string, string[]>();
            var proofType = request.ProofType?.Trim().ToLowerInvariant() ?? string.Empty;
            if (!ProofTypes.Contains(proofType))
            {
                errors[nameof(request.ProofType)] = ["Proof type must be photo or signature."];
            }

            var path = request.StoragePath?.Trim() ?? string.Empty;
            if (!path.StartsWith($"{orgId}/{id}/", StringComparison.Ordinal) || path.Contains("..", StringComparison.Ordinal) || path.Length > 300)
            {
                errors[nameof(request.StoragePath)] = ["The file must be stored under this organization and order."];
            }

            if (request.Latitude is < -90 or > 90 || request.Longitude is < -180 or > 180)
            {
                errors[nameof(request.Latitude)] = ["Location is out of range."];
            }

            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            var (stop, denied) = await AuthorizeDriverAsync(http, dataSource, permissions, orgId, id, userId, cancellationToken).ConfigureAwait(false);
            if (denied is not null)
            {
                return denied;
            }

            if (stop!.Status == "cancelled")
            {
                return Results.Problem(title: "Order closed", detail: "This order was cancelled.", statusCode: StatusCodes.Status409Conflict);
            }

            await using var command = dataSource.CreateCommand("""
                insert into public.delivery_proofs (organization_id, sales_order_id, proof_type, storage_path,
                    recipient_name, notes, latitude, longitude, captured_at, created_by_user_id)
                values (@org_id, @id, @type, @path, @recipient, @notes, @lat, @lng, coalesce(@captured_at, now()), @user_id)
                on conflict (storage_path) do nothing
                """);
            command.Parameters.AddWithValue("org_id", orgId);
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("type", proofType);
            command.Parameters.AddWithValue("path", path);
            command.Parameters.AddTyped("recipient", NpgsqlDbType.Text, EndpointHelpers.TrimOrNull(request.RecipientName));
            command.Parameters.AddTyped("notes", NpgsqlDbType.Text, EndpointHelpers.TrimOrNull(request.Notes));
            command.Parameters.AddTyped("lat", NpgsqlDbType.Double, request.Latitude);
            command.Parameters.AddTyped("lng", NpgsqlDbType.Double, request.Longitude);
            command.Parameters.AddTyped("captured_at", NpgsqlDbType.TimestampTz, request.CapturedAt);
            command.Parameters.AddWithValue("user_id", userId);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return Results.NoContent();
        })
        .WithName("RecordDeliveryProof")
        .RequirePermission("deliveries:complete")
        .WithIdempotency();

        group.MapPost("/{id:guid}/deliver", async (
            Guid id,
            CompleteDeliveryRequest? request,
            HttpContext http,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            [FromServices] IRealtimeEventService realtime,
            [FromServices] IInteraktWhatsApp whatsApp,
            [FromServices] IEmailSender email,
            [FromServices] ILoggerFactory logs,
            CancellationToken cancellationToken) =>
        {
            if (caller.UserId is not { } userId)
            {
                return Results.Unauthorized();
            }

            var orgId = tenant.FarmId.Value;
            var (stop, denied) = await AuthorizeDriverAsync(http, dataSource, permissions, orgId, id, userId, cancellationToken).ConfigureAwait(false);
            if (denied is not null)
            {
                return denied;
            }

            if (stop!.Status == "delivered")
            {
                return Results.NoContent();
            }

            if (stop.Status is not ("packed" or "out_for_delivery"))
            {
                return Results.Problem(
                    title: "Not ready",
                    detail: stop.Status == "cancelled" ? "This order was cancelled." : "This order has not been packed yet.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            if (request?.TraysCollected is < 0 or > TrayMovements.MaxCount)
            {
                return EndpointHelpers.Invalid("traysCollected", $"Trays collected must be from 0 to {TrayMovements.MaxCount}.");
            }

            var recipient = EndpointHelpers.TrimOrNull(request?.RecipientName);
            var notes = string.Join(" ", new[] { recipient is null ? null : $"Received by {recipient}.", EndpointHelpers.TrimOrNull(request?.Notes) }
                .Where(n => n is not null));
            var delivered = await OrderEndpoints.DeliverViaDatabaseAsync(
                dataSource, orgId, userId, id, stop.Status, notes, cancellationToken).ConfigureAwait(false);
            if (delivered is not Ok)
            {
                return delivered;
            }

            await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
            {
                await TrayMovements.RecordAsync(conn, null, orgId, id, null, request?.TraysCollected, userId, cancellationToken).ConfigureAwait(false);
            }

            await MgmDeliveredWhatsApp.TryNotifyAsync(
                whatsApp, email, dataSource, orgId, id, logs.CreateLogger("MgmDeliveredWhatsApp"), cancellationToken)
                .ConfigureAwait(false);

            realtime.Publish(orgId, "delivery.updated", new { orderId = id, orderNumber = stop.OrderNumber, facilityId = stop.FacilityId, status = "delivered" });
            return Results.NoContent();
        })
        .WithName("CompleteDelivery")
        .RequirePermission("deliveries:complete")
        .WithIdempotency();

        group.MapPost("/{id:guid}/payments", async (
            Guid id,
            RecordPaymentRequest request,
            HttpContext http,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            if (caller.UserId is not { } userId)
            {
                return Results.Unauthorized();
            }

            var orgId = tenant.FarmId.Value;
            var (_, denied) = await AuthorizeDriverAsync(http, dataSource, permissions, orgId, id, userId, cancellationToken).ConfigureAwait(false);
            if (denied is not null)
            {
                return denied;
            }

            return await OrderPayments.RecordAsync(dataSource, realtime, orgId, id, userId, request, CollectStatuses, cancellationToken)
                .ConfigureAwait(false);
        })
        .WithName("CollectDeliveryPayment")
        .RequirePermission("deliveries:complete")
        .WithIdempotency();

        group.MapPut("/{id:guid}/trays", async (
            Guid id,
            DeliveryTraysRequest request,
            HttpContext http,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            [FromServices] ICallerContext caller,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            if (caller.UserId is not { } userId)
            {
                return Results.Unauthorized();
            }

            if (request.Dropped is < 0 or > TrayMovements.MaxCount || request.Collected is < 0 or > TrayMovements.MaxCount)
            {
                return EndpointHelpers.Invalid("trays", $"Tray counts must be from 0 to {TrayMovements.MaxCount}.");
            }

            var orgId = tenant.FarmId.Value;
            var stop = await LoadStopAsync(dataSource, orgId, id, cancellationToken).ConfigureAwait(false);
            if (stop is null || !(await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false)).Allows(stop.FacilityId))
            {
                return Results.NotFound();
            }

            if (stop.Status != "delivered")
            {
                return Results.Problem(
                    title: "Not delivered",
                    detail: "Trays are counted when the stop is delivered.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            var counts = await TrayMovements.RecordAsync(conn, null, orgId, id, request.Dropped, request.Collected, userId, cancellationToken)
                .ConfigureAwait(false) ?? (0, 0);
            realtime.Publish(orgId, "delivery.updated", new { orderId = id, orderNumber = stop.OrderNumber, facilityId = stop.FacilityId, status = "delivered" });
            return Results.Ok(new DeliveryTraysResponse(id, counts.Dropped, counts.Collected));
        })
        .WithName("CorrectDeliveryTrays")
        .RequirePermission("orders:edit");

        DeliveryRouting.Map(group);
        return app;
    }

    /// <summary>Drivers act only on stops assigned to them; dispatchers on any stop in their facilities.</summary>
    private static async Task<(StopState? Stop, IResult? Denied)> AuthorizeDriverAsync(
        HttpContext http,
        NpgsqlDataSource dataSource,
        IPermissionChecker permissions,
        Guid orgId,
        Guid orderId,
        Guid userId,
        CancellationToken cancellationToken)
    {
        var stop = await LoadStopAsync(dataSource, orgId, orderId, cancellationToken).ConfigureAwait(false);
        if (stop is null || !(await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false)).Allows(stop.FacilityId))
        {
            return (null, Results.NotFound());
        }

        if (await permissions.HasAnyPermissionAsync(Dispatchers, cancellationToken).ConfigureAwait(false))
        {
            return (stop, null);
        }

        if (stop.DriverUserId != userId)
        {
            return (null, Results.Problem(
                title: "Forbidden",
                detail: stop.DriverUserId is null
                    ? "This stop is not assigned yet. A dispatcher must assign it first."
                    : "This stop is assigned to another driver.",
                statusCode: StatusCodes.Status403Forbidden));
        }

        return (stop, null);
    }

    private static async Task<StopState?> LoadStopAsync(NpgsqlDataSource dataSource, Guid orgId, Guid orderId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"""
            select facility_id, status::text, order_number, assigned_driver_user_id, target_delivery_date
            from public.sales_orders o
            where id = @id and organization_id = @org_id
            {DeliveryStopFilters.NotAwaitingPrepaid}
            """);
        command.Parameters.AddWithValue("id", orderId);
        command.Parameters.AddWithValue("org_id", orgId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new StopState(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetGuid(3),
                reader.GetFieldValue<DateOnly>(4))
            : null;
    }

    private static async Task<bool> IsDriverAsync(NpgsqlDataSource dataSource, Guid orgId, Guid userId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            select exists (
                select 1
                from public.organization_memberships m
                where m.organization_id = @org_id and m.user_id = @user_id and m.status = 'active'
                  and 'deliveries:complete' in (select private.membership_permission_codes(m.id)))
            """);
        command.Parameters.AddWithValue("org_id", orgId);
        command.Parameters.AddWithValue("user_id", userId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    private sealed record StopState(Guid FacilityId, string Status, string OrderNumber, Guid? DriverUserId, DateOnly TargetDeliveryDate);
}

public sealed record DeliveryStopResponse(
    Guid Id,
    string OrderNumber,
    string Status,
    string FulfillmentStatus,
    Guid FacilityId,
    DateOnly TargetDeliveryDate,
    string CustomerName,
    string RecipientName,
    string? Phone,
    string AddressLine1,
    string? AddressLine2,
    string City,
    string? StateProvince,
    string PostalCode,
    string Country,
    string? Instructions,
    Guid? AssignedDriverUserId,
    short? StopSequence,
    DateTimeOffset? StartedAt,
    DateTimeOffset? DeliveredAt,
    int LineCount,
    int Units,
    int ProofCount,
    string? HandbackReason,
    DateTimeOffset? HandbackAt,
    decimal TotalAmount,
    string Currency,
    string PaymentStatus,
    decimal AmountPaid,
    int LiveTrays = 0,
    int? TraysDropped = null,
    int? TraysCollected = null,
    double? Latitude = null,
    double? Longitude = null,
    bool CheckAddress = false,
    string? GeocodedPlace = null,
    int? LegSeconds = null,
    int? LegMeters = null,
    string? AttemptOutcome = null,
    string? AttemptReason = null,
    Guid? AttemptByUserId = null,
    bool FromSpreadsheet = false);

/// <summary>Post-run rollup for one driver on one calendar day. Distance is planned RO legs.</summary>
public sealed record DeliveryDaySummaryResponse(
    DateOnly Date,
    Guid DriverUserId,
    int? PlannedMeters,
    int Successful,
    int Failed,
    int Skipped,
    int? AvgSecondsBetweenStops,
    DateTimeOffset? StartedAt,
    DateTimeOffset? EndedAt,
    bool Complete,
    int TotalOrders,
    int PendingOrders,
    bool DistanceReconstructed,
    bool EarningsRequireDistance,
    DeliveryTripEarningsResponse? Earnings = null);

public sealed record DriverResponse(Guid UserId, string Name);

public sealed record AssignDeliveryRequest(Guid? DriverUserId, int? StopSequence);

public sealed record HandbackDeliveryRequest(string? Reason);

public sealed record DeliveryProofRequest(
    string? ProofType,
    string? StoragePath,
    string? RecipientName,
    string? Notes,
    double? Latitude,
    double? Longitude,
    DateTimeOffset? CapturedAt);

/// <param name="TraysCollected">Empty live trays the driver took back.</param>
public sealed record CompleteDeliveryRequest(string? RecipientName, string? Notes, int? TraysCollected = null);

/// <summary>Corrected live-tray counts for a delivered stop.</summary>
public sealed record DeliveryTraysRequest(int Dropped, int Collected);

public sealed record DeliveryTraysResponse(Guid OrderId, int Dropped, int Collected);
