using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Orders one driver's stops from where they are, saves a drag, and records a
/// stop that was skipped or brought back. Google is called from here, never from the app.
/// </summary>
public static class DeliveryRouting
{
    public const int MaxOptimized = 25;

    private static readonly string[] Dispatchers = DeliveryDispatch.PermissionCodes;

    private static readonly HashSet<string> Outcomes = ["skip", "failed"];

    private static readonly HashSet<string> Reasons = ["shut", "not_home", "wrong_address", "refused", "other"];

    private const int MaxNote = 300;

    public static RouteGroupBuilder Map(RouteGroupBuilder group)
    {
        group.MapPost("/optimize", OptimizeAsync)
            .WithName("OptimizeDeliveries")
            .RequirePermission([.. Dispatchers, "deliveries:complete"])
            .WithIdempotency();

        group.MapPost("/order", OrderAsync)
            .WithName("OrderDeliveries")
            .RequirePermission([.. Dispatchers, "deliveries:complete"])
            .WithIdempotency();

        group.MapPost("/{id:guid}/attempt", AttemptAsync)
            .WithName("AttemptDelivery")
            .RequirePermission([.. Dispatchers, "deliveries:complete"])
            .WithIdempotency();

        group.MapGet("/pickup", DeliveryPickup.GetAsync)
            .WithName("GetDeliveryPickup")
            .RequirePermission("deliveries:view");

        group.MapPost("/pickup", DeliveryPickup.MarkAsync)
            .WithName("MarkDeliveryPickup")
            .RequirePermission([.. Dispatchers, "deliveries:complete"])
            .WithIdempotency();

        group.MapPut("/pickup-point", DeliveryPickup.SetAsync)
            .WithName("SetDeliveryPickupPoint")
            .RequirePermission("facilities:manage");

        group.MapPost("/import", DeliveryImport.ImportAsync)
            .WithName("ImportDeliveries")
            .RequirePermission(Dispatchers)
            .WithIdempotency();

        group.MapGet("/spreadsheet-template", DeliverySpreadsheetTemplate.Get)
            .WithName("DownloadDeliverySpreadsheetTemplate")
            .RequirePermission(Dispatchers);

        return group;
    }

    private static async Task<IResult> OptimizeAsync(
        OptimizeRouteRequest request,
        HttpContext http,
        [FromServices] MicroFarmDbContext db,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] IPermissionChecker permissions,
        [FromServices] IGoogleRoutes google,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        if (caller.UserId is not { } userId)
        {
            return Results.Unauthorized();
        }

        if (request.Origin is null)
        {
            return EndpointHelpers.Invalid(nameof(request.Origin), "Say where the driver is starting from.");
        }

        if (request.Origin.Latitude is < -90 or > 90 || request.Origin.Longitude is < -180 or > 180)
        {
            return EndpointHelpers.Invalid(nameof(request.Origin), "Location is out of range.");
        }

        var target = request.DriverUserId ?? userId;
        if (target != userId && !await permissions.HasAnyPermissionAsync(Dispatchers, cancellationToken).ConfigureAwait(false))
        {
            return Results.Problem(
                title: "Forbidden",
                detail: "You can only order your own stops.",
                statusCode: StatusCodes.Status403Forbidden);
        }

        var orgId = tenant.FarmId.Value;
        if (target != userId && !await IsActiveDriverAsync(dataSource, orgId, target, cancellationToken).ConfigureAwait(false))
        {
            return EndpointHelpers.Invalid(nameof(request.DriverUserId), "That person is not an active driver in this organization.");
        }

        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
        var day = request.Date ?? await FarmCalendar.TodayAsync(db, null, cancellationToken).ConfigureAwait(false);
        var stops = await LoadRouteAsync(dataSource, orgId, target, day, scope, cancellationToken).ConfigureAwait(false);
        if (stops.Count == 0)
        {
            return Results.Ok(new OptimizeRouteResponse(0, 0, 0, 0, [], []));
        }

        var facilityIds = stops.Select(stop => stop.FacilityId).Distinct().Take(2).ToList();
        var pickupOrigin = await DeliveryPickup.SavedOriginAsync(
            dataSource,
            orgId,
            facilityIds.Count == 1 ? facilityIds[0] : null,
            cancellationToken).ConfigureAwait(false);
        var originLatitude = pickupOrigin?.Latitude ?? request.Origin.Latitude;
        var originLongitude = pickupOrigin?.Longitude ?? request.Origin.Longitude;

        OptimizeRouteResponse response;
        try
        {
            response = await OrderAndSaveAsync(
                dataSource,
                google,
                realtime,
                orgId,
                userId,
                stops,
                originLatitude,
                originLongitude,
                cancellationToken).ConfigureAwait(false);
        }
        catch (GoogleRoutesException ex)
        {
            return GoogleProblem(ex);
        }

        return Results.Ok(response);
    }

    /// <summary>
    /// Reorders one driver's open stops for the day from the facility pickup.
    /// Used after assign. Skips when the hub has no pin or the driver has no stops.
    /// </summary>
    internal static async Task TryOptimizeAssignedDriverAsync(
        HttpContext http,
        NpgsqlDataSource dataSource,
        IGoogleRoutes google,
        IRealtimeEventService realtime,
        Guid orgId,
        Guid actorUserId,
        Guid driverUserId,
        DateOnly day,
        Guid facilityId,
        CancellationToken cancellationToken)
    {
        var origin = await DeliveryPickup.SavedOriginAsync(dataSource, orgId, facilityId, cancellationToken)
            .ConfigureAwait(false);
        if (origin is not { } pin)
        {
            return;
        }

        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
        var stops = await LoadRouteAsync(dataSource, orgId, driverUserId, day, scope, cancellationToken)
            .ConfigureAwait(false);
        if (stops.Count == 0)
        {
            return;
        }

        try
        {
            await OrderAndSaveAsync(
                dataSource,
                google,
                realtime,
                orgId,
                actorUserId,
                stops,
                pin.Latitude,
                pin.Longitude,
                cancellationToken).ConfigureAwait(false);
        }
        catch (GoogleRoutesException)
        {
            // Assign already landed; the last stop numbers stay until the driver opens the route.
        }
    }

    private static async Task<OptimizeRouteResponse> OrderAndSaveAsync(
        NpgsqlDataSource dataSource,
        IGoogleRoutes google,
        IRealtimeEventService realtime,
        Guid orgId,
        Guid userId,
        List<RouteStop> stops,
        double originLatitude,
        double originLongitude,
        CancellationToken cancellationToken)
    {
        foreach (var stop in stops)
        {
            if (stop.Latitude is not null && stop.GeocodedAddress == stop.Address)
            {
                continue;
            }

            var hit = await google.GeocodeAsync(stop.Address, cancellationToken).ConfigureAwait(false);
            if (hit is null)
            {
                stop.Latitude = null;
                stop.Longitude = null;
                stop.GeocodedAddress = null;
                stop.Partial = false;
                stop.Place = null;
            }
            else
            {
                stop.Latitude = hit.Latitude;
                stop.Longitude = hit.Longitude;
                stop.GeocodedAddress = stop.Address;
                stop.Partial = hit.Partial;
                stop.Place = hit.Place;
            }
        }

        var placed = stops.Where(s => s.Latitude is { } && s.Longitude is { }).ToList();
        var unplaced = stops.Where(s => s.Latitude is null).OrderBy(s => s.Sequence ?? int.MaxValue).ThenBy(s => s.Id).ToList();
        var pool = placed.OrderBy(s => s.Sequence ?? int.MaxValue).ThenBy(s => s.Id).Take(MaxOptimized).ToList();
        var leftover = placed.OrderBy(s => s.Sequence ?? int.MaxValue).ThenBy(s => s.Id).Skip(MaxOptimized).ToList();

        var ordered = new List<RouteStop>();
        DrivePath? path = null;
        if (pool.Count > 0)
        {
            var destination = pool.MaxBy(s => Meters(originLatitude, originLongitude, s.Latitude!.Value, s.Longitude!.Value))!;
            var waypoints = pool.Where(s => s.Id != destination.Id).ToList();
            path = await google.DriveAsync(
                new GeoPoint(originLatitude, originLongitude),
                new GeoPoint(destination.Latitude!.Value, destination.Longitude!.Value),
                waypoints.Select(s => new GeoPoint(s.Latitude!.Value, s.Longitude!.Value)).ToList(),
                cancellationToken).ConfigureAwait(false);

            if (path.WaypointOrder.Count == waypoints.Count && path.WaypointOrder.All(index => index >= 0 && index < waypoints.Count))
            {
                ordered.AddRange(path.WaypointOrder.Select(index => waypoints[index]));
            }
            else
            {
                // Google sometimes omits waypoint_order; do not keep assign-order zig-zags.
                ordered.AddRange(NearestFrom(originLatitude, originLongitude, waypoints));
            }

            ordered.Add(destination);
        }

        ordered.AddRange(leftover);
        ordered.AddRange(unplaced);

        var legs = path?.Legs;
        var legCountMatches = legs is not null && pool.Count > 0 && legs.Count == pool.Count;
        for (var i = 0; i < ordered.Count; i++)
        {
            ordered[i].Sequence = i + 1;
            if (legCountMatches && i < pool.Count)
            {
                ordered[i].LegSeconds = legs![i].Seconds;
                ordered[i].LegMeters = legs[i].Meters;
            }
            else
            {
                ordered[i].LegSeconds = null;
                ordered[i].LegMeters = null;
            }
        }

        await SaveRouteAsync(dataSource, orgId, userId, ordered, cancellationToken).ConfigureAwait(false);
        foreach (var stop in ordered)
        {
            realtime.Publish(orgId, "delivery.updated", new { orderId = stop.Id, orderNumber = stop.OrderNumber, facilityId = stop.FacilityId, status = stop.Status });
        }

        return new OptimizeRouteResponse(
            ordered.Sum(s => s.LegSeconds ?? 0),
            ordered.Sum(s => s.LegMeters ?? 0),
            pool.Count,
            leftover.Count,
            unplaced.Select(s => s.OrderNumber).ToList(),
            ordered.Select(s => new OptimizedStopResponse(s.Id, s.Sequence!.Value, s.LegSeconds, s.LegMeters, s.Partial, s.Partial ? s.Place : null)).ToList());
    }

    private static async Task<IResult> OrderAsync(
        OrderRouteRequest request,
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

        var ids = request.StopIds?.Distinct().ToList() ?? [];
        if (ids.Count is < 1 or > 300)
        {
            return EndpointHelpers.Invalid(nameof(request.StopIds), "Send the stops in the order to drive them.");
        }

        var orgId = tenant.FarmId.Value;
        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
        var stops = await LoadByIdsAsync(dataSource, orgId, ids, cancellationToken).ConfigureAwait(false);
        if (stops.Count != ids.Count || stops.Any(s => !scope.Allows(s.FacilityId)))
        {
            return Results.NotFound();
        }

        if (stops.Any(s => s.Status is "delivered" or "cancelled"))
        {
            return Results.Problem(
                title: "Order closed",
                detail: "Delivered stops stay where they are.",
                statusCode: StatusCodes.Status409Conflict);
        }

        var driverId = stops[0].DriverUserId;
        if (driverId is null || stops.Any(s => s.DriverUserId != driverId))
        {
            return Results.Problem(
                title: "Not one route",
                detail: "Number the stops of one driver.",
                statusCode: StatusCodes.Status409Conflict);
        }

        if (driverId != userId && !await permissions.HasAnyPermissionAsync(Dispatchers, cancellationToken).ConfigureAwait(false))
        {
            return Results.Problem(
                title: "Forbidden",
                detail: "You can only order your own stops.",
                statusCode: StatusCodes.Status403Forbidden);
        }

        var byId = stops.ToDictionary(s => s.Id);
        var ordered = ids.Select(id => byId[id]).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            ordered[i].Sequence = i + 1;
            ordered[i].LegSeconds = null;
            ordered[i].LegMeters = null;
        }

        await SaveRouteAsync(dataSource, orgId, userId, ordered, keepPins: true, cancellationToken).ConfigureAwait(false);
        foreach (var stop in ordered)
        {
            realtime.Publish(orgId, "delivery.updated", new { orderId = stop.Id, orderNumber = stop.OrderNumber, facilityId = stop.FacilityId, status = stop.Status });
        }

        return Results.NoContent();
    }

    private static async Task<IResult> AttemptAsync(
        Guid id,
        DeliveryAttemptRequest request,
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

        var outcome = request.Outcome?.Trim().ToLowerInvariant() ?? string.Empty;
        var reason = request.Reason?.Trim().ToLowerInvariant() ?? string.Empty;
        var note = EndpointHelpers.TrimOrNull(request.Note);
        var errors = new Dictionary<string, string[]>();
        if (!Outcomes.Contains(outcome))
        {
            errors[nameof(request.Outcome)] = ["Say whether to try again later or bring the order back."];
        }

        if (!Reasons.Contains(reason))
        {
            errors[nameof(request.Reason)] = ["Pick a reason: shut, not home, wrong address, refused, or other."];
        }

        if (reason == "other" && note is null)
        {
            errors[nameof(request.Note)] = ["Say what happened."];
        }

        if (note is { Length: > MaxNote })
        {
            errors[nameof(request.Note)] = [$"Keep the note to {MaxNote} characters."];
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var orgId = tenant.FarmId.Value;
        var stop = await LoadOneAsync(dataSource, orgId, id, cancellationToken).ConfigureAwait(false);
        if (stop is null || !(await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false)).Allows(stop.FacilityId))
        {
            return Results.NotFound();
        }

        var isDispatcher = await permissions.HasAnyPermissionAsync(Dispatchers, cancellationToken).ConfigureAwait(false);
        if (stop.DriverUserId != userId && !isDispatcher)
        {
            return Results.Problem(
                title: "Forbidden",
                detail: "Only the driver on this stop can record what happened.",
                statusCode: StatusCodes.Status403Forbidden);
        }

        if (stop.Status is not ("packed" or "out_for_delivery"))
        {
            return Results.Problem(
                title: "Not on the route",
                detail: stop.Status == "cancelled" ? "This order was cancelled." : "This order has not been packed yet.",
                statusCode: StatusCodes.Status409Conflict);
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var update = new NpgsqlCommand(outcome == "skip"
            ? """
              update public.sales_orders
              set status = 'out_for_delivery',
                  updated_by_user_id = @user_id,
                  updated_at = now()
              where id = @id and organization_id = @org_id
                and status in ('packed', 'out_for_delivery')
                and assigned_driver_user_id is not distinct from @driver
              """
            : """
              update public.sales_orders
              set status = 'packed',
                  assigned_driver_user_id = null,
                  delivery_stop_sequence = null,
                  delivery_handback_reason = null,
                  delivery_handback_at = null,
                  delivery_leg_seconds = null,
                  delivery_leg_meters = null,
                  delivery_started_at = null,
                  updated_by_user_id = @user_id,
                  updated_at = now()
              where id = @id and organization_id = @org_id
                and status in ('packed', 'out_for_delivery')
                and assigned_driver_user_id is not distinct from @driver
              """, connection, transaction))
        {
            update.Parameters.AddWithValue("user_id", userId);
            update.Parameters.AddWithValue("id", id);
            update.Parameters.AddWithValue("org_id", orgId);
            update.Parameters.AddTyped("driver", NpgsqlDbType.Uuid, stop.DriverUserId);
            if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                return Results.Problem(
                    title: "Order changed",
                    detail: "The stop changed while this request was in flight. Reload and try again.",
                    statusCode: StatusCodes.Status409Conflict);
            }
        }

        await using (var insert = new NpgsqlCommand("""
            insert into public.delivery_attempts (organization_id, sales_order_id, driver_user_id, outcome, reason, note)
            values (@org_id, @id, @user_id, @outcome, @reason, @note)
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("org_id", orgId);
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("user_id", userId);
            insert.Parameters.AddWithValue("outcome", outcome);
            insert.Parameters.AddWithValue("reason", reason);
            insert.Parameters.AddTyped("note", NpgsqlDbType.Text, note);
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        realtime.Publish(orgId, "delivery.updated", new
        {
            orderId = id,
            orderNumber = stop.OrderNumber,
            facilityId = stop.FacilityId,
            status = outcome == "skip" ? "out_for_delivery" : "packed",
        });
        return Results.NoContent();
    }

    private static IResult GoogleProblem(GoogleRoutesException ex) =>
        Results.Problem(
            title: "Route not ordered",
            detail: ex.Message,
            statusCode: ex.Status is null ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status502BadGateway);

    internal static string AddressOf(string line1, string? line2, string city, string? state, string postal, string country) =>
        string.Join(", ", new[] { line1, line2, city, state, postal, country }.Where(part => !string.IsNullOrWhiteSpace(part)).Select(part => part!.Trim()));

    private static double Meters(double lat1, double lng1, double lat2, double lng2)
    {
        const double earth = 6_371_000d;
        var dLat = Radians(lat2 - lat1);
        var dLng = Radians(lng2 - lng1);
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2)
            + Math.Cos(Radians(lat1)) * Math.Cos(Radians(lat2)) * Math.Sin(dLng / 2) * Math.Sin(dLng / 2);
        return 2 * earth * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }

    private static double Radians(double degrees) => degrees * Math.PI / 180d;

    /// <summary>Visit order from the hub: each next stop is the nearest one left.</summary>
    private static List<RouteStop> NearestFrom(double latitude, double longitude, List<RouteStop> stops)
    {
        var remaining = stops.ToList();
        var ordered = new List<RouteStop>(remaining.Count);
        var lat = latitude;
        var lng = longitude;
        while (remaining.Count > 0)
        {
            var next = remaining
                .OrderBy(stop => Meters(lat, lng, stop.Latitude!.Value, stop.Longitude!.Value))
                .ThenBy(stop => stop.Id)
                .First();
            remaining.Remove(next);
            ordered.Add(next);
            lat = next.Latitude!.Value;
            lng = next.Longitude!.Value;
        }

        return ordered;
    }

    private static async Task<List<RouteStop>> LoadRouteAsync(
        NpgsqlDataSource dataSource,
        Guid orgId,
        Guid driverId,
        DateOnly day,
        FacilityAccessScope scope,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"""
            select o.id, o.order_number, o.status::text, o.facility_id, o.delivery_stop_sequence,
                   o.delivery_address_line1, o.delivery_address_line2, o.delivery_city,
                   o.delivery_state_province, o.delivery_postal_code, o.delivery_country,
                   o.delivery_latitude, o.delivery_longitude, o.delivery_geocoded_address,
                   o.delivery_geocode_partial, o.delivery_geocoded_place, o.assigned_driver_user_id
            from public.sales_orders o
            where o.organization_id = @org_id
              and o.assigned_driver_user_id = @driver
              and (@all_facilities or o.facility_id = any(@facility_ids))
              and o.status in ('confirmed', 'in_preparation', 'packed', 'out_for_delivery')
              and (
                    o.target_delivery_date = @day
                 or (o.target_delivery_date < @day
                     and o.status in ('packed', 'out_for_delivery')
                     and coalesce(o.internal_notes, '') not like '{DeliveryImport.NotesPrefix}%')
              )
            """);
        command.Parameters.AddWithValue("org_id", orgId);
        command.Parameters.AddWithValue("driver", driverId);
        command.Parameters.AddWithValue("all_facilities", scope.AllFacilities);
        command.Parameters.Add(new NpgsqlParameter("facility_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = scope.FacilityIds });
        command.Parameters.AddWithValue("day", day);
        return await ReadStopsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<List<RouteStop>> LoadByIdsAsync(
        NpgsqlDataSource dataSource,
        Guid orgId,
        IReadOnlyList<Guid> ids,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            select o.id, o.order_number, o.status::text, o.facility_id, o.delivery_stop_sequence,
                   o.delivery_address_line1, o.delivery_address_line2, o.delivery_city,
                   o.delivery_state_province, o.delivery_postal_code, o.delivery_country,
                   o.delivery_latitude, o.delivery_longitude, o.delivery_geocoded_address,
                   o.delivery_geocode_partial, o.delivery_geocoded_place, o.assigned_driver_user_id
            from public.sales_orders o
            where o.organization_id = @org_id and o.id = any(@ids)
            """);
        command.Parameters.AddWithValue("org_id", orgId);
        command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = ids.ToArray() });
        return await ReadStopsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<RouteStop?> LoadOneAsync(NpgsqlDataSource dataSource, Guid orgId, Guid id, CancellationToken cancellationToken)
    {
        var stops = await LoadByIdsAsync(dataSource, orgId, [id], cancellationToken).ConfigureAwait(false);
        return stops.SingleOrDefault();
    }

    private static async Task<List<RouteStop>> ReadStopsAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var stops = new List<RouteStop>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
            var line1 = reader.GetString(5);
            var line2 = Text(6);
            var city = reader.GetString(7);
            var state = Text(8);
            var postal = reader.GetString(9);
            var country = reader.GetString(10).Trim();
            stops.Add(new RouteStop
            {
                Id = reader.GetGuid(0),
                OrderNumber = reader.GetString(1),
                Status = reader.GetString(2),
                FacilityId = reader.GetGuid(3),
                Sequence = reader.IsDBNull(4) ? null : reader.GetInt16(4),
                Address = AddressOf(line1, line2, city, state, postal, country),
                Latitude = reader.IsDBNull(11) ? null : reader.GetDouble(11),
                Longitude = reader.IsDBNull(12) ? null : reader.GetDouble(12),
                GeocodedAddress = Text(13),
                Partial = reader.GetBoolean(14),
                Place = Text(15),
                DriverUserId = reader.IsDBNull(16) ? null : reader.GetGuid(16),
            });
        }

        return stops;
    }

    private static async Task SaveRouteAsync(
        NpgsqlDataSource dataSource,
        Guid orgId,
        Guid userId,
        List<RouteStop> stops,
        CancellationToken cancellationToken) =>
        await SaveRouteAsync(dataSource, orgId, userId, stops, keepPins: false, cancellationToken).ConfigureAwait(false);

    private static async Task SaveRouteAsync(
        NpgsqlDataSource dataSource,
        Guid orgId,
        Guid userId,
        List<RouteStop> stops,
        bool keepPins,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(keepPins
            ? """
              update public.sales_orders o
              set delivery_stop_sequence = v.seq,
                  delivery_leg_seconds = v.leg_seconds,
                  delivery_leg_meters = v.leg_meters,
                  updated_by_user_id = @user_id,
                  updated_at = now()
              from unnest(@ids::uuid[], @seqs::int[], @leg_seconds::int[], @leg_meters::int[])
                as v(id, seq, leg_seconds, leg_meters)
              where o.id = v.id and o.organization_id = @org_id
              """
            : """
              update public.sales_orders o
              set delivery_latitude = v.lat,
                  delivery_longitude = v.lng,
                  delivery_geocoded_address = v.address,
                  delivery_geocode_partial = v.partial,
                  delivery_geocoded_place = v.place,
                  delivery_stop_sequence = v.seq,
                  delivery_leg_seconds = v.leg_seconds,
                  delivery_leg_meters = v.leg_meters,
                  updated_by_user_id = @user_id,
                  updated_at = now()
              from unnest(@ids::uuid[], @lats::float8[], @lngs::float8[], @addresses::text[], @partials::bool[], @places::text[], @seqs::int[], @leg_seconds::int[], @leg_meters::int[])
                as v(id, lat, lng, address, partial, place, seq, leg_seconds, leg_meters)
              where o.id = v.id and o.organization_id = @org_id
              """, connection, transaction);
        command.Parameters.AddWithValue("org_id", orgId);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = stops.Select(s => s.Id).ToArray() });
        command.Parameters.Add(new NpgsqlParameter("seqs", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = stops.Select(s => s.Sequence ?? 0).ToArray() });
        command.Parameters.Add(new NpgsqlParameter("leg_seconds", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = stops.Select(s => s.LegSeconds).ToArray() });
        command.Parameters.Add(new NpgsqlParameter("leg_meters", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = stops.Select(s => s.LegMeters).ToArray() });
        if (!keepPins)
        {
            command.Parameters.Add(new NpgsqlParameter("lats", NpgsqlDbType.Array | NpgsqlDbType.Double) { Value = stops.Select(s => s.Latitude).ToArray() });
            command.Parameters.Add(new NpgsqlParameter("lngs", NpgsqlDbType.Array | NpgsqlDbType.Double) { Value = stops.Select(s => s.Longitude).ToArray() });
            command.Parameters.Add(new NpgsqlParameter("addresses", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = stops.Select(s => s.GeocodedAddress).ToArray() });
            command.Parameters.Add(new NpgsqlParameter("partials", NpgsqlDbType.Array | NpgsqlDbType.Boolean) { Value = stops.Select(s => s.Partial).ToArray() });
            command.Parameters.Add(new NpgsqlParameter("places", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = stops.Select(s => s.Place).ToArray() });
        }

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> IsActiveDriverAsync(NpgsqlDataSource dataSource, Guid orgId, Guid userId, CancellationToken cancellationToken)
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

    private sealed class RouteStop
    {
        public Guid Id { get; init; }

        public string OrderNumber { get; init; } = string.Empty;

        public string Status { get; init; } = string.Empty;

        public Guid FacilityId { get; init; }

        public int? Sequence { get; set; }

        public string Address { get; init; } = string.Empty;

        public double? Latitude { get; set; }

        public double? Longitude { get; set; }

        public string? GeocodedAddress { get; set; }

        public bool Partial { get; set; }

        public string? Place { get; set; }

        public int? LegSeconds { get; set; }

        public int? LegMeters { get; set; }

        public Guid? DriverUserId { get; init; }
    }
}

public sealed record OptimizeRouteRequest(DateOnly? Date, Guid? DriverUserId, RouteOrigin? Origin);

public sealed record RouteOrigin(double Latitude, double Longitude);

public sealed record OptimizeRouteResponse(
    int TotalSeconds,
    int TotalMeters,
    int Ordered,
    int LeftAfter,
    IReadOnlyList<string> Unplaced,
    IReadOnlyList<OptimizedStopResponse> Stops);

public sealed record OptimizedStopResponse(Guid Id, int Sequence, int? LegSeconds, int? LegMeters, bool CheckAddress, string? GeocodedPlace);

public sealed record OrderRouteRequest(IReadOnlyList<Guid>? StopIds);

public sealed record DeliveryAttemptRequest(string? Outcome, string? Reason, string? Note);
