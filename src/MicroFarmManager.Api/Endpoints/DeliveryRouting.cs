using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Orders one driver's stops from where they are, saves a drag, and records a
/// stop that was skipped or brought back. Google is called from here, never from the app.
/// </summary>
public static class DeliveryRouting
{
    /// <summary>
    /// Kept for docs/tests. Deliberate Optimize uses Single Vehicle Route Optimization for every
    /// multi-pin day (Spoke-quality). Compute Routes remains only for the one-pin pickup→stop drive.
    /// </summary>
    public const int MaxRoutesApiPins = 24;

    /// <summary>
    /// Stored when the numbers are nearest-next. The column check rejects a negative, and a real
    /// leg always has a duration, so zero metres and no seconds means check the order. A drag clears both.
    /// </summary>
    public const int ApproximateLegMeters = 0;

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
        [FromServices] ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        if (caller.UserId is not { } userId)
        {
            return Results.Unauthorized();
        }

        if (request.Origin is { } origin
            && (origin.Latitude is < -90 or > 90 || origin.Longitude is < -180 or > 180))
        {
            return EndpointHelpers.Invalid(nameof(request.Origin), "Location is out of range.");
        }

        var logger = loggerFactory.CreateLogger("DeliveryRouting");
        var orgId = tenant.FarmId.Value;
        var isDispatcher = await permissions.HasAnyPermissionAsync(Dispatchers, cancellationToken).ConfigureAwait(false);
        var day = request.Date ?? await FarmCalendar.TodayAsync(db, null, cancellationToken).ConfigureAwait(false);
        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);

        if (request.AllDrivers == true)
        {
            if (!isDispatcher)
            {
                return Results.Problem(
                    title: "Forbidden",
                    detail: "Only a dispatcher can optimize every driver's route.",
                    statusCode: StatusCodes.Status403Forbidden);
            }

            var drivers = await LoadAssignedDriversAsync(dataSource, orgId, day, scope, cancellationToken).ConfigureAwait(false);
            if (drivers.Count > 0)
            {
                var anyPickup = false;
                foreach (var facilityId in drivers.Select(driver => driver.FacilityId).Distinct())
                {
                    if (await DeliveryPickup.SavedOriginAsync(dataSource, orgId, facilityId, cancellationToken).ConfigureAwait(false) is not null)
                    {
                        anyPickup = true;
                        break;
                    }
                }

                if (!anyPickup)
                {
                    return EndpointHelpers.Invalid(
                        "pickup",
                        "Upload a spreadsheet (first row is the pickup), or set the hub pickup pin.");
                }
            }

            var unordered = new List<string>();
            var ordered = 0;
            foreach (var driver in drivers)
            {
                var outcome = await TryOptimizeAssignedDriverAsync(
                    http,
                    dataSource,
                    google,
                    realtime,
                    logger,
                    orgId,
                    userId,
                    driver.Id,
                    day,
                    driver.FacilityId,
                    keepSavedOrderOnFailure: true,
                    cancellationToken).ConfigureAwait(false);
                if (outcome.FromGoogle)
                {
                    ordered++;
                }
                else if (!unordered.Contains(outcome.DriverName))
                {
                    unordered.Add(outcome.DriverName);
                }
            }

            return Results.Ok(new OptimizeDayResponse(unordered.Count == 0, unordered, ordered));
        }

        var target = request.DriverUserId ?? userId;
        if (target != userId && !isDispatcher)
        {
            return Results.Problem(
                title: "Forbidden",
                detail: "You can only order your own stops.",
                statusCode: StatusCodes.Status403Forbidden);
        }

        if (target != userId && !await IsActiveDriverAsync(dataSource, orgId, target, cancellationToken).ConfigureAwait(false))
        {
            return EndpointHelpers.Invalid(nameof(request.DriverUserId), "That person is not an active driver in this organization.");
        }

        var stops = await LoadRouteAsync(dataSource, orgId, target, day, scope, cancellationToken).ConfigureAwait(false);
        if (stops.Count == 0)
        {
            return Results.Ok(new OptimizeRouteResponse(0, 0, 0, 0, [], [], true, null));
        }

        var facilityIds = stops.Select(stop => stop.FacilityId).Distinct().Take(2).ToList();
        var pickupOrigin = await DeliveryPickup.SavedOriginAsync(
            dataSource,
            orgId,
            facilityIds.Count == 1 ? facilityIds[0] : null,
            cancellationToken).ConfigureAwait(false);
        if (pickupOrigin is null && request.Origin is null)
        {
            return EndpointHelpers.Invalid(
                nameof(request.Origin),
                "Upload a spreadsheet (first row is the pickup), or set the hub pickup pin.");
        }

        var originLatitude = pickupOrigin?.Latitude ?? request.Origin!.Latitude;
        var originLongitude = pickupOrigin?.Longitude ?? request.Origin!.Longitude;

        var saved = await OrderAndSaveAsync(
            dataSource,
            google,
            realtime,
            logger,
            orgId,
            userId,
            target,
            stops,
            day,
            originLatitude,
            originLongitude,
            keepSavedOrderOnFailure: true,
            cancellationToken).ConfigureAwait(false);

        return Results.Ok(saved.Response);
    }

    /// <summary>
    /// Reorders one driver's open stops for the day from the facility pickup.
    /// A missing pickup pin is logged and reported. Google failures are saved as nearest-next
    /// unless <paramref name="keepSavedOrderOnFailure"/> is set, which keeps numbers already saved
    /// and puts a newly assigned stop last.
    /// </summary>
    internal static async Task<RouteOrderOutcome> TryOptimizeAssignedDriverAsync(
        HttpContext http,
        NpgsqlDataSource dataSource,
        IGoogleRoutes google,
        IRealtimeEventService realtime,
        ILogger logger,
        Guid orgId,
        Guid actorUserId,
        Guid driverUserId,
        DateOnly day,
        Guid facilityId,
        bool keepSavedOrderOnFailure,
        CancellationToken cancellationToken)
    {
        var driverName = await DriverNameAsync(dataSource, orgId, driverUserId, cancellationToken).ConfigureAwait(false);
        var origin = await DeliveryPickup.SavedOriginAsync(dataSource, orgId, facilityId, cancellationToken)
            .ConfigureAwait(false);
        if (origin is not { } pin)
        {
            logger.LogWarning("Delivery order skipped for driver {DriverId}: the facility has no pickup pin.", driverUserId);
            return new RouteOrderOutcome(false, driverName);
        }

        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
        var stops = await LoadRouteAsync(dataSource, orgId, driverUserId, day, scope, cancellationToken)
            .ConfigureAwait(false);
        if (stops.Count == 0)
        {
            return new RouteOrderOutcome(true, driverName);
        }

        try
        {
            var saved = await OrderAndSaveAsync(
                dataSource,
                google,
                realtime,
                logger,
                orgId,
                actorUserId,
                driverUserId,
                stops,
                day,
                pin.Latitude,
                pin.Longitude,
                keepSavedOrderOnFailure,
                cancellationToken).ConfigureAwait(false);
            return new RouteOrderOutcome(saved.FromGoogle, driverName);
        }
        catch (GoogleRoutesException ex)
        {
            logger.LogWarning(
                ex,
                "Google could not order stops for driver {DriverId}: {GoogleStatus}",
                driverUserId,
                ex.GoogleStatus ?? "none");
            await SaveFallbackAsync(
                dataSource,
                realtime,
                orgId,
                actorUserId,
                stops,
                pin.Latitude,
                pin.Longitude,
                keepSavedOrderOnFailure,
                cancellationToken).ConfigureAwait(false);
            return new RouteOrderOutcome(false, driverName);
        }
    }

    private static async Task<RouteSave> OrderAndSaveAsync(
        NpgsqlDataSource dataSource,
        IGoogleRoutes google,
        IRealtimeEventService realtime,
        ILogger logger,
        Guid orgId,
        Guid userId,
        Guid driverUserId,
        List<RouteStop> stops,
        DateOnly day,
        double originLatitude,
        double originLongitude,
        bool keepSavedOrderOnFailure,
        CancellationToken cancellationToken)
    {
        await PlaceStopsAsync(google, stops, cancellationToken).ConfigureAwait(false);

        var placed = stops.Where(s => s.Latitude is not null && s.Longitude is not null).ToList();
        var unplaced = stops.Where(s => s.Latitude is null).OrderBy(s => s.Sequence ?? int.MaxValue).ThenBy(s => s.Id).ToList();
        var floor = await DeliveredSequenceFloorAsync(dataSource, orgId, driverUserId, stops, day, cancellationToken).ConfigureAwait(false);
        var continueFrom = await LastDeliveredPinAsync(dataSource, orgId, driverUserId, stops, day, cancellationToken).ConfigureAwait(false);
        var startLat = continueFrom?.Latitude ?? originLatitude;
        var startLng = continueFrom?.Longitude ?? originLongitude;
        var (ordered, fromGoogle) = await ArrangeAsync(
            google,
            logger,
            driverUserId,
            placed,
            startLat,
            startLng,
            keepSavedOrderOnFailure,
            cancellationToken).ConfigureAwait(false);

        if (!fromGoogle && keepSavedOrderOnFailure && placed.Any(stop => stop.Sequence is not null))
        {
            var alreadyNumbered = placed.Where(stop => stop.Sequence is not null).Select(stop => stop.Id).ToHashSet();
            ordered = KeepSaved(placed);
            var next = Math.Max(floor, ordered.Where(stop => alreadyNumbered.Contains(stop.Id)).Max(stop => stop.Sequence!.Value));
            foreach (var stop in ordered.Where(stop => !alreadyNumbered.Contains(stop.Id)))
            {
                stop.Sequence = ++next;
            }

            fromGoogle = false;
        }
        else
        {
            var number = floor;
            foreach (var stop in ordered)
            {
                stop.Sequence = ++number;
            }
        }

        foreach (var stop in unplaced)
        {
            stop.Sequence = null;
            stop.LegSeconds = null;
            stop.LegMeters = null;
        }

        if (unplaced.Count > 0)
        {
            fromGoogle = false;
        }

        var saving = ordered.Concat(unplaced).ToList();
        if (saving.Count > 0)
        {
            await SaveRouteAsync(dataSource, orgId, userId, saving, cancellationToken).ConfigureAwait(false);
            foreach (var stop in saving)
            {
                realtime.Publish(orgId, "delivery.updated", new { orderId = stop.Id, orderNumber = stop.OrderNumber, facilityId = stop.FacilityId, status = stop.Status });
            }
        }

        var withNumbers = saving.Where(stop => stop.Sequence is not null).ToList();
        return new RouteSave(
            fromGoogle,
            new OptimizeRouteResponse(
                withNumbers.Sum(stop => stop.LegSeconds ?? 0),
                withNumbers.Where(stop => (stop.LegMeters ?? 0) > 0).Sum(stop => stop.LegMeters ?? 0),
                withNumbers.Count,
                0,
                unplaced.Select(stop => stop.OrderNumber).ToList(),
                saving.Select(stop => new OptimizedStopResponse(
                    stop.Id,
                    stop.Sequence ?? 0,
                    stop.LegSeconds,
                    stop.LegMeters,
                    stop.Partial,
                    stop.Partial ? stop.Place : null)).ToList(),
                fromGoogle,
                null));
    }

    private static async Task PlaceStopsAsync(
        IGoogleRoutes google, List<RouteStop> stops, CancellationToken cancellationToken)
    {
        foreach (var stop in stops)
        {
            if (stop.Latitude is not null && stop.Longitude is not null && stop.GeocodedAddress == stop.Address)
            {
                continue;
            }

            var hit = await google.GeocodeAsync(stop.Address, cancellationToken).ConfigureAwait(false);
            stop.Latitude = hit?.Latitude;
            stop.Longitude = hit?.Longitude;
            stop.GeocodedAddress = hit is null ? null : stop.Address;
            stop.Partial = hit?.Partial ?? false;
            stop.Place = hit?.Place;
        }
    }

    internal static async Task<int?> EstimateCompletedRouteAsync(
        NpgsqlDataSource dataSource,
        IGoogleRoutes google,
        ILogger logger,
        Guid organizationId,
        Guid driverId,
        Guid facilityId,
        IReadOnlyList<Guid> deliveredIds,
        CancellationToken cancellationToken)
    {
        if (deliveredIds.Count is < 1 or > 300) return null;

        var stops = await LoadByIdsAsync(dataSource, organizationId, deliveredIds, cancellationToken).ConfigureAwait(false);
        if (stops.Count != deliveredIds.Count
            || stops.Any(stop => stop.Status != "delivered" || stop.DriverUserId != driverId || stop.FacilityId != facilityId))
        {
            return null;
        }

        var pickup = await DeliveryPickup.SavedOriginAsync(dataSource, organizationId, facilityId, cancellationToken).ConfigureAwait(false);
        if (pickup is null) return null;

        try
        {
            await PlaceStopsAsync(google, stops, cancellationToken).ConfigureAwait(false);
            if (stops.Any(stop => stop.Latitude is null || stop.Longitude is null || stop.Partial)) return null;

            var (ordered, fromGoogle) = await ArrangeAsync(
                google, logger, driverId, stops, pickup.Value.Latitude, pickup.Value.Longitude,
                keepSavedOrderOnFailure: true, cancellationToken).ConfigureAwait(false);
            return fromGoogle && ordered.Count == stops.Count
                ? (int)Math.Min(ordered.Sum(stop => (long)(stop.LegMeters ?? 0)), int.MaxValue)
                : null;
        }
        catch (Exception ex) when (ex is GoogleRoutesException or HttpRequestException)
        {
            logger.LogWarning(ex, "Could not estimate completed route for driver {DriverId}", driverId);
            return null;
        }
    }

    private static async Task<(List<RouteStop> Ordered, bool FromGoogle)> ArrangeAsync(
        IGoogleRoutes google,
        ILogger logger,
        Guid driverUserId,
        List<RouteStop> placed,
        double startLatitude,
        double startLongitude,
        bool keepSavedOrderOnFailure,
        CancellationToken cancellationToken)
    {
        var pins = GroupPins(placed);
        if (pins.Count == 0)
        {
            return ([], true);
        }

        // Start at farm pickup; end at the last delivery (open tour). Multi-pin days use Route
        // Optimization — Compute Routes only for the one-pin drive to that stop.
        if (pins.Count == 1)
        {
            return await ArrangeWithComputeRoutesAsync(
                google,
                logger,
                driverUserId,
                placed,
                pins,
                startLatitude,
                startLongitude,
                keepSavedOrderOnFailure,
                cancellationToken).ConfigureAwait(false);
        }

        return await ArrangeWithRouteOptimizationAsync(
            google,
            logger,
            driverUserId,
            placed,
            pins,
            startLatitude,
            startLongitude,
            keepSavedOrderOnFailure,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(List<RouteStop> Ordered, bool FromGoogle)> ArrangeWithComputeRoutesAsync(
        IGoogleRoutes google,
        ILogger logger,
        Guid driverUserId,
        List<RouteStop> placed,
        List<RoutePin> pins,
        double startLatitude,
        double startLongitude,
        bool keepSavedOrderOnFailure,
        CancellationToken cancellationToken)
    {
        // One pin: drive pickup → that stop (no return to hub).
        var only = pins[0];
        DrivePath? path = null;
        try
        {
            path = await google.DriveAsync(
                new GeoPoint(startLatitude, startLongitude),
                new GeoPoint(only.Latitude, only.Longitude),
                [],
                cancellationToken).ConfigureAwait(false);
        }
        catch (GoogleRoutesException ex)
        {
            logger.LogWarning(
                ex,
                "Google could not order stops for driver {DriverId}: {GoogleStatus}",
                driverUserId,
                ex.GoogleStatus ?? "none");
        }

        if (path is not null && path.Legs.Count >= 1)
        {
            return (ExpandVisit([only], [path.Legs[0]]), true);
        }

        if (path is not null)
        {
            logger.LogWarning(
                "Compute Routes returned no leg for the single stop for driver {DriverId}.",
                driverUserId);
        }

        if (keepSavedOrderOnFailure && placed.Any(stop => stop.Sequence is not null))
        {
            return ([], false);
        }

        var fallback = NearestFrom(startLatitude, startLongitude, placed);
        MarkApproximate(fallback);
        return (fallback, false);
    }

    private static async Task<(List<RouteStop> Ordered, bool FromGoogle)> ArrangeWithRouteOptimizationAsync(
        IGoogleRoutes google,
        ILogger logger,
        Guid driverUserId,
        List<RouteStop> placed,
        List<RoutePin> pins,
        double startLatitude,
        double startLongitude,
        bool keepSavedOrderOnFailure,
        CancellationToken cancellationToken)
    {
        TourPath? tour = null;
        try
        {
            tour = await google.OptimizeTourAsync(
                new GeoPoint(startLatitude, startLongitude),
                pins.Select(pin => new GeoPoint(pin.Latitude, pin.Longitude)).ToList(),
                cancellationToken).ConfigureAwait(false);
        }
        catch (GoogleRoutesException ex)
        {
            logger.LogWarning(
                ex,
                "Route Optimization could not order stops for driver {DriverId}: {GoogleStatus}",
                driverUserId,
                ex.GoogleStatus ?? "none");
        }

        if (tour is not null
            && tour.VisitOrder.Count == pins.Count
            && tour.VisitOrder.Distinct().Count() == pins.Count
            && tour.VisitOrder.All(index => index >= 0 && index < pins.Count)
            && tour.Legs.Count == pins.Count)
        {
            var visit = tour.VisitOrder.Select(index => pins[index]).ToList();
            return (ExpandVisit(visit, tour.Legs), true);
        }

        if (tour is not null)
        {
            logger.LogWarning(
                "Route Optimization returned a visit list that does not cover {Stops} stops for driver {DriverId}.",
                pins.Sum(pin => pin.Stops.Count),
                driverUserId);
        }

        if (keepSavedOrderOnFailure && placed.Any(stop => stop.Sequence is not null))
        {
            return ([], false);
        }

        var fallback = NearestFrom(startLatitude, startLongitude, placed);
        MarkApproximate(fallback);
        return (fallback, false);
    }

    private static List<RouteStop> ExpandVisit(IReadOnlyList<RoutePin> visit, IReadOnlyList<DriveLeg> legs)
    {
        var ordered = new List<RouteStop>();
        for (var i = 0; i < visit.Count; i++)
        {
            var leg = legs[i];
            var first = true;
            foreach (var stop in visit[i].Stops)
            {
                if (first)
                {
                    stop.LegSeconds = leg.Seconds;
                    stop.LegMeters = leg.Meters;
                    first = false;
                }
                else
                {
                    stop.LegSeconds = 0;
                    stop.LegMeters = 0;
                }

                ordered.Add(stop);
            }
        }

        return ordered;
    }

    private static List<RoutePin> GroupPins(List<RouteStop> placed)
    {
        var groups = new Dictionary<(long Lat, long Lng), RoutePin>();
        foreach (var stop in placed.OrderBy(stop => stop.Sequence ?? int.MaxValue).ThenBy(stop => stop.Id))
        {
            var key = (Scale(stop.Latitude!.Value), Scale(stop.Longitude!.Value));
            if (!groups.TryGetValue(key, out var pin))
            {
                pin = new RoutePin(stop.Latitude!.Value, stop.Longitude!.Value);
                groups[key] = pin;
            }

            pin.Stops.Add(stop);
        }

        return groups.Values.ToList();
    }

    internal static long Scale(double degrees) => (long)Math.Round(degrees * 100_000);

    private static List<RouteStop> KeepSaved(List<RouteStop> placed)
    {
        var saved = placed.Where(stop => stop.Sequence is not null).OrderBy(stop => stop.Sequence).ThenBy(stop => stop.Id);
        var fresh = placed.Where(stop => stop.Sequence is null).OrderBy(stop => stop.Id);
        var ordered = saved.Concat(fresh).ToList();
        MarkApproximate(ordered);
        return ordered;
    }

    private static void MarkApproximate(List<RouteStop> stops)
    {
        foreach (var stop in stops)
        {
            stop.LegSeconds = null;
            stop.LegMeters = ApproximateLegMeters;
        }
    }

    private static async Task SaveFallbackAsync(
        NpgsqlDataSource dataSource,
        IRealtimeEventService realtime,
        Guid orgId,
        Guid userId,
        List<RouteStop> stops,
        double originLatitude,
        double originLongitude,
        bool keepSavedOrderOnFailure,
        CancellationToken cancellationToken)
    {
        var placed = stops.Where(stop => stop.Latitude is not null && stop.Longitude is not null).ToList();
        List<RouteStop> ordered;
        if (keepSavedOrderOnFailure && placed.Any(stop => stop.Sequence is not null))
        {
            var alreadyNumbered = placed.Where(stop => stop.Sequence is not null).Select(stop => stop.Id).ToHashSet();
            ordered = KeepSaved(placed);
            var next = ordered.Where(stop => alreadyNumbered.Contains(stop.Id)).Max(stop => stop.Sequence!.Value);
            foreach (var stop in ordered.Where(stop => !alreadyNumbered.Contains(stop.Id)))
            {
                stop.Sequence = ++next;
            }
        }
        else
        {
            ordered = NearestFrom(originLatitude, originLongitude, placed);
            MarkApproximate(ordered);
            var number = 0;
            foreach (var stop in ordered)
            {
                stop.Sequence = ++number;
            }
        }

        if (ordered.Count == 0)
        {
            return;
        }

        await SaveRouteAsync(dataSource, orgId, userId, ordered, cancellationToken).ConfigureAwait(false);
        foreach (var stop in ordered)
        {
            realtime.Publish(orgId, "delivery.updated", new { orderId = stop.Id, orderNumber = stop.OrderNumber, facilityId = stop.FacilityId, status = stop.Status });
        }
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

    private static async Task<string> DriverNameAsync(
        NpgsqlDataSource dataSource,
        Guid orgId,
        Guid driverUserId,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            select coalesce(nullif(btrim(m.display_name), ''), 'Driver')
            from public.organization_memberships m
            where m.organization_id = @org_id and m.user_id = @user_id
            limit 1
            """);
        command.Parameters.AddWithValue("org_id", orgId);
        command.Parameters.AddWithValue("user_id", driverUserId);
        var name = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        return string.IsNullOrWhiteSpace(name) ? "Driver" : name;
    }

    private static async Task<int> DeliveredSequenceFloorAsync(
        NpgsqlDataSource dataSource,
        Guid orgId,
        Guid driverUserId,
        List<RouteStop> open,
        DateOnly day,
        CancellationToken cancellationToken)
    {
        if (open.Count == 0)
        {
            return 0;
        }

        await using var command = dataSource.CreateCommand("""
            select coalesce(max(delivery_stop_sequence), 0)::int
            from public.sales_orders
            where organization_id = @org_id
              and assigned_driver_user_id = @driver
              and facility_id = @facility
              and target_delivery_date = @day
              and status = 'delivered'
            """);
        command.Parameters.AddWithValue("org_id", orgId);
        command.Parameters.AddWithValue("driver", driverUserId);
        command.Parameters.AddWithValue("facility", open[0].FacilityId);
        command.Parameters.AddWithValue("day", day);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is int floor ? floor : 0;
    }

    private static async Task<GeoPoint?> LastDeliveredPinAsync(
        NpgsqlDataSource dataSource,
        Guid orgId,
        Guid driverUserId,
        List<RouteStop> open,
        DateOnly day,
        CancellationToken cancellationToken)
    {
        if (open.Count == 0)
        {
            return null;
        }

        await using var command = dataSource.CreateCommand("""
            select delivery_latitude, delivery_longitude
            from public.sales_orders
            where organization_id = @org_id
              and assigned_driver_user_id = @driver
              and facility_id = @facility
              and target_delivery_date = @day
              and status = 'delivered'
              and delivery_latitude is not null
              and delivery_stop_sequence is not null
            order by delivery_stop_sequence desc
            limit 1
            """);
        command.Parameters.AddWithValue("org_id", orgId);
        command.Parameters.AddWithValue("driver", driverUserId);
        command.Parameters.AddWithValue("facility", open[0].FacilityId);
        command.Parameters.AddWithValue("day", day);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new GeoPoint(reader.GetDouble(0), reader.GetDouble(1));
    }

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
              {DeliveryStopFilters.NotAwaitingPrepaid}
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
        await using var command = dataSource.CreateCommand($"""
            select o.id, o.order_number, o.status::text, o.facility_id, o.delivery_stop_sequence,
                   o.delivery_address_line1, o.delivery_address_line2, o.delivery_city,
                   o.delivery_state_province, o.delivery_postal_code, o.delivery_country,
                   o.delivery_latitude, o.delivery_longitude, o.delivery_geocoded_address,
                   o.delivery_geocode_partial, o.delivery_geocoded_place, o.assigned_driver_user_id
            from public.sales_orders o
            where o.organization_id = @org_id and o.id = any(@ids)
              {DeliveryStopFilters.NotAwaitingPrepaid}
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

    /// <summary>
    /// Closes gaps in open stop numbers after a stop leaves this driver's route.
    /// Keeps relative order; clears drive legs so Optimize can measure again.
    /// </summary>
    internal static async Task CompactOpenStopsAsync(
        NpgsqlDataSource dataSource,
        IRealtimeEventService realtime,
        Guid orgId,
        Guid userId,
        Guid driverUserId,
        Guid facilityId,
        DateOnly day,
        CancellationToken cancellationToken)
    {
        var open = await LoadOpenStopsForDriverDayAsync(
            dataSource,
            orgId,
            driverUserId,
            facilityId,
            day,
            cancellationToken).ConfigureAwait(false);
        if (open.Count == 0)
        {
            return;
        }

        var floor = await DeliveredSequenceFloorAsync(
            dataSource,
            orgId,
            driverUserId,
            open,
            day,
            cancellationToken).ConfigureAwait(false);
        var ordered = open
            .OrderBy(stop => stop.Sequence ?? int.MaxValue)
            .ThenBy(stop => stop.Id)
            .ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            ordered[i].Sequence = floor + i + 1;
            ordered[i].LegSeconds = null;
            ordered[i].LegMeters = null;
        }

        await SaveRouteAsync(dataSource, orgId, userId, ordered, keepPins: true, cancellationToken).ConfigureAwait(false);
        foreach (var stop in ordered)
        {
            realtime.Publish(orgId, "delivery.updated", new { orderId = stop.Id, orderNumber = stop.OrderNumber, facilityId = stop.FacilityId, status = stop.Status });
        }
    }

    /// <summary>Next free stop number for this driver on that day (after delivered and open stops).</summary>
    internal static async Task<int> NextStopSequenceAsync(
        NpgsqlDataSource dataSource,
        Guid orgId,
        Guid driverUserId,
        Guid facilityId,
        DateOnly day,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            select coalesce(max(delivery_stop_sequence), 0)::int + 1
            from public.sales_orders
            where organization_id = @org_id
              and assigned_driver_user_id = @driver
              and facility_id = @facility
              and target_delivery_date = @day
              and status::text <> 'cancelled'
            """);
        command.Parameters.AddWithValue("org_id", orgId);
        command.Parameters.AddWithValue("driver", driverUserId);
        command.Parameters.AddWithValue("facility", facilityId);
        command.Parameters.AddWithValue("day", day);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is int next ? next : 1;
    }

    private static async Task<List<RouteStop>> LoadOpenStopsForDriverDayAsync(
        NpgsqlDataSource dataSource,
        Guid orgId,
        Guid driverUserId,
        Guid facilityId,
        DateOnly day,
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
              and o.facility_id = @facility
              and o.target_delivery_date = @day
              and o.status::text in ('confirmed', 'in_preparation', 'packed', 'out_for_delivery')
              {DeliveryStopFilters.NotAwaitingPrepaid}
            """);
        command.Parameters.AddWithValue("org_id", orgId);
        command.Parameters.AddWithValue("driver", driverUserId);
        command.Parameters.AddWithValue("facility", facilityId);
        command.Parameters.AddWithValue("day", day);
        return await ReadStopsAsync(command, cancellationToken).ConfigureAwait(false);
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
        command.Parameters.Add(new NpgsqlParameter("seqs", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = stops.Select(s => s.Sequence).ToArray() });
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

    private static async Task<List<(Guid Id, Guid FacilityId)>> LoadAssignedDriversAsync(
        NpgsqlDataSource dataSource,
        Guid orgId,
        DateOnly day,
        FacilityAccessScope scope,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"""
            select distinct o.assigned_driver_user_id, o.facility_id
            from public.sales_orders o
            where o.organization_id = @org_id
              and o.target_delivery_date = @day
              and o.assigned_driver_user_id is not null
              and o.status::text in ('confirmed', 'in_preparation', 'packed', 'out_for_delivery')
              and (@all_facilities or o.facility_id = any (@facility_ids))
              {DeliveryStopFilters.NotAwaitingPrepaid}
            """);
        command.Parameters.AddWithValue("org_id", orgId);
        command.Parameters.AddWithValue("day", day);
        command.Parameters.AddWithValue("all_facilities", scope.AllFacilities);
        command.Parameters.Add(new NpgsqlParameter("facility_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid)
        {
            Value = scope.FacilityIds.Length == 0 ? Array.Empty<Guid>() : scope.FacilityIds,
        });
        var drivers = new List<(Guid Id, Guid FacilityId)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            drivers.Add((reader.GetGuid(0), reader.GetGuid(1)));
        }

        return drivers;
    }

    private sealed class RoutePin(double latitude, double longitude)
    {
        public double Latitude { get; } = latitude;

        public double Longitude { get; } = longitude;

        public List<RouteStop> Stops { get; } = [];

        public Guid FirstId => Stops[0].Id;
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

internal readonly record struct RouteOrderOutcome(bool FromGoogle, string DriverName);

internal readonly record struct RouteSave(bool FromGoogle, OptimizeRouteResponse Response);

public sealed record OptimizeRouteRequest(
    DateOnly? Date,
    Guid? DriverUserId,
    RouteOrigin? Origin,
    bool? AllDrivers = null);

public sealed record RouteOrigin(double Latitude, double Longitude);

public sealed record OptimizeRouteResponse(
    int TotalSeconds,
    int TotalMeters,
    int Ordered,
    int LeftAfter,
    IReadOnlyList<string> Unplaced,
    IReadOnlyList<OptimizedStopResponse> Stops,
    bool FromGoogle = true,
    string? OverviewPolyline = null);

public sealed record OptimizeDayResponse(
    bool RoutesOrdered,
    IReadOnlyList<string> UnorderedDrivers,
    int DriversOrdered);

public sealed record OptimizedStopResponse(Guid Id, int Sequence, int? LegSeconds, int? LegMeters, bool CheckAddress, string? GeocodedPlace);

public sealed record OrderRouteRequest(IReadOnlyList<Guid>? StopIds);

public sealed record DeliveryAttemptRequest(string? Outcome, string? Reason, string? Note);
