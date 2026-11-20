using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// The place a driver collects the day's orders. The hub address is geocoded
/// once and kept; an owner can replace it until they clear it.
/// </summary>
public static class DeliveryPickup
{
    private const int MaxLabel = 200;

    public static async Task<IResult> GetAsync(
        HttpContext http,
        [FromServices] MicroFarmDbContext db,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] IGoogleRoutes google,
        DateOnly? date,
        Guid? facilityId,
        CancellationToken cancellationToken)
    {
        if (caller.UserId is not { } userId)
        {
            return Results.Unauthorized();
        }

        var day = date ?? await FarmCalendar.TodayAsync(db, facilityId, cancellationToken).ConfigureAwait(false);
        return await ReadAsync(http, dataSource, google, tenant.FarmId.Value, userId, facilityId, day, placeHub: true, cancellationToken)
            .ConfigureAwait(false);
    }

    public static async Task<IResult> MarkAsync(
        PickupDayRequest request,
        HttpContext http,
        [FromServices] MicroFarmDbContext db,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] IGoogleRoutes google,
        CancellationToken cancellationToken)
    {
        if (caller.UserId is not { } userId)
        {
            return Results.Unauthorized();
        }

        var day = request.Date ?? await FarmCalendar.TodayAsync(db, request.FacilityId, cancellationToken).ConfigureAwait(false);
        var loaded = await LoadAsync(http, dataSource, google, tenant.FarmId.Value, userId, request.FacilityId, day, placeHub: true, cancellationToken)
            .ConfigureAwait(false);
        if (loaded.Result is not null)
        {
            return loaded.Result;
        }

        var point = loaded.Point!;
        await using var command = dataSource.CreateCommand("""
            insert into public.delivery_pickups (organization_id, facility_id, driver_user_id, route_date)
            values (@org_id, @facility_id, @driver_id, @day)
            on conflict (organization_id, facility_id, driver_user_id, route_date) do nothing
            """);
        command.Parameters.AddWithValue("org_id", tenant.FarmId.Value);
        command.Parameters.AddWithValue("facility_id", point.FacilityId);
        command.Parameters.AddWithValue("driver_id", userId);
        command.Parameters.AddWithValue("day", day);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return Results.Ok(point with { PickedUp = true });
    }

    public static async Task<IResult> SetAsync(
        SetPickupPointRequest request,
        HttpContext http,
        [FromServices] MicroFarmDbContext db,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] IGoogleRoutes google,
        CancellationToken cancellationToken)
    {
        if (caller.UserId is not { } userId)
        {
            return Results.Unauthorized();
        }

        var day = await FarmCalendar.TodayAsync(db, request.FacilityId, cancellationToken).ConfigureAwait(false);
        var loaded = await LoadAsync(http, dataSource, google, tenant.FarmId.Value, userId, request.FacilityId, day, placeHub: false, cancellationToken)
            .ConfigureAwait(false);
        if (loaded.Result is not null)
        {
            return loaded.Result;
        }

        var row = loaded.Row!;
        var address = request.Address?.Trim();
        if (request.Forget)
        {
            await SaveAsync(dataSource, tenant.FarmId.Value, row.Id, null, null, null, isOverride: false, cancellationToken)
                .ConfigureAwait(false);
            var collected = await PickedUpAsync(dataSource, tenant.FarmId.Value, row.Id, userId, day, cancellationToken)
                .ConfigureAwait(false);
            return Results.Ok(new PickupPointResponse(row.Id, row.Name, null, null, null, false, collected));
        }

        if (request.Latitude is double latitude && request.Longitude is double longitude)
        {
            if (latitude is < -90 or > 90 || longitude is < -180 or > 180)
            {
                return EndpointHelpers.Invalid(nameof(request.Latitude), "Location is out of range.");
            }

            if (address is { Length: > MaxLabel })
            {
                return EndpointHelpers.Invalid(nameof(request.Address), "The pickup place must be 200 characters or fewer.");
            }

            var isOverride = request.IsOverride ?? !string.IsNullOrEmpty(address);
            var label = !string.IsNullOrEmpty(address)
                ? address
                : isOverride
                    ? row.Label ?? HubLabel(row)
                    : HubLabel(row);
            await SaveAsync(dataSource, tenant.FarmId.Value, row.Id, latitude, longitude, label, isOverride, cancellationToken)
                .ConfigureAwait(false);
            var collected = await PickedUpAsync(dataSource, tenant.FarmId.Value, row.Id, userId, day, cancellationToken)
                .ConfigureAwait(false);
            return Results.Ok(new PickupPointResponse(row.Id, row.Name, label, latitude, longitude, isOverride, collected));
        }

        if (request.Clear || string.IsNullOrEmpty(address))
        {
            await SaveAsync(dataSource, tenant.FarmId.Value, row.Id, null, null, null, isOverride: false, cancellationToken)
                .ConfigureAwait(false);
            return await ReadAsync(http, dataSource, google, tenant.FarmId.Value, userId, row.Id, day, placeHub: true, cancellationToken)
                .ConfigureAwait(false);
        }

        if (address.Length > MaxLabel)
        {
            return EndpointHelpers.Invalid(nameof(request.Address), "The pickup place must be 200 characters or fewer.");
        }

        GeocodeHit? hit;
        try
        {
            hit = await google.GeocodeAsync(address, cancellationToken).ConfigureAwait(false);
        }
        catch (GoogleRoutesException ex)
        {
            return GoogleProblem(ex);
        }

        if (hit is null)
        {
            return EndpointHelpers.Invalid(nameof(request.Address), "That address could not be placed on the map.");
        }

        await SaveAsync(dataSource, tenant.FarmId.Value, row.Id, hit.Latitude, hit.Longitude, address, isOverride: true, cancellationToken)
            .ConfigureAwait(false);
        var pickedUp = await PickedUpAsync(dataSource, tenant.FarmId.Value, row.Id, userId, day, cancellationToken).ConfigureAwait(false);
        return Results.Ok(new PickupPointResponse(row.Id, row.Name, address, hit.Latitude, hit.Longitude, true, pickedUp));
    }

    /// <summary>Forward geocode of an address, or the street under a pin. The key stays here.</summary>
    public static async Task<IResult> PlaceAsync(
        string? address,
        double? latitude,
        double? longitude,
        double? nearLatitude,
        double? nearLongitude,
        [FromServices] IGoogleRoutes google,
        CancellationToken cancellationToken)
    {
        var typed = address?.Trim();
        var hasPin = latitude is not null || longitude is not null;
        var hasNear = nearLatitude is not null || nearLongitude is not null;
        if (string.IsNullOrEmpty(typed) && !hasPin)
        {
            return EndpointHelpers.Invalid(nameof(address), "Enter a place or a pin.");
        }

        if (hasPin && (latitude is null or < -90 or > 90 || longitude is null or < -180 or > 180))
        {
            return EndpointHelpers.Invalid(nameof(latitude), "Location is out of range.");
        }

        if (hasNear && (nearLatitude is null or < -90 or > 90 || nearLongitude is null or < -180 or > 180))
        {
            return EndpointHelpers.Invalid(nameof(nearLatitude), "Location is out of range.");
        }

        try
        {
            var near = hasNear ? new GeoPoint(nearLatitude!.Value, nearLongitude!.Value) : (GeoPoint?)null;
            var hit = string.IsNullOrEmpty(typed) || hasPin
                ? await google.ReverseGeocodeAsync(new GeoPoint(latitude!.Value, longitude!.Value), cancellationToken).ConfigureAwait(false)
                : await google.GeocodeAsync(typed, cancellationToken, near).ConfigureAwait(false);
            if (hit is null)
            {
                return EndpointHelpers.Invalid(nameof(address), "That place could not be found on the map.");
            }

            return Results.Ok(new PlaceResponse(hit.Latitude, hit.Longitude, hit.Place));
        }
        catch (GoogleRoutesException ex)
        {
            return GoogleProblem(ex);
        }
    }

    public static async Task<IResult> TraceAsync(
        TracePathRequest request,
        [FromServices] IGoogleRoutes google,
        [FromServices] ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("MicroFarmManager.Api.Deliveries.Path");
        var points = request.Points;
        if (points is null || points.Count < 2)
        {
            return EndpointHelpers.Invalid(nameof(request.Points), "A road needs two places.");
        }

        // Pickup + up to 300 delivery stops (same ceiling as a delivery day).
        if (points.Count > 301)
        {
            return EndpointHelpers.Invalid(nameof(request.Points), "That is more places than one road can hold.");
        }

        foreach (var point in points)
        {
            if (point.Latitude is < -90 or > 90 || point.Longitude is < -180 or > 180)
            {
                return EndpointHelpers.Invalid(nameof(request.Points), "Location is out of range.");
            }
        }

        try
        {
            logger.LogInformation("Drawing a road through {Places} places.", points.Count);
            var overview = await google.TraceAsync(
                points.Select(point => new GeoPoint(point.Latitude, point.Longitude)).ToList(),
                cancellationToken).ConfigureAwait(false);
            logger.LogInformation("Drew a road through {Places} places, {Chars} chars.", points.Count, overview.Length);
            return Results.Ok(new TracePathResponse(overview));
        }
        catch (GoogleRoutesException ex)
        {
            return Results.Problem(
                title: "Road not drawn",
                detail: ex.Message,
                statusCode: ex.Status is null ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status502BadGateway);
        }
    }

    /// <summary>
    /// Best visit order for drops after a pickup pin. Same Google optimize the farm route uses.
    /// Signed-in callers only; does not read a farm.
    /// </summary>
    public static async Task<IResult> OrderAsync(
        TracePathRequest request,
        [FromServices] IGoogleRoutes google,
        [FromServices] ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("MicroFarmManager.Api.Deliveries.Order");
        var points = request.Points;
        if (points is null || points.Count < 2)
        {
            return EndpointHelpers.Invalid(nameof(request.Points), "Ordering needs a pickup and at least one stop.");
        }

        if (points.Count > 27)
        {
            return EndpointHelpers.Invalid(nameof(request.Points), "That is more places than one route can hold.");
        }

        foreach (var point in points)
        {
            if (point.Latitude is < -90 or > 90 || point.Longitude is < -180 or > 180)
            {
                return EndpointHelpers.Invalid(nameof(request.Points), "Location is out of range.");
            }
        }

        var origin = new GeoPoint(points[0].Latitude, points[0].Longitude);
        var stops = points.Skip(1).Select(point => new GeoPoint(point.Latitude, point.Longitude)).ToList();
        if (stops.Count == 1)
        {
            return Results.Ok(new OrderStopsResponse([0]));
        }

        try
        {
            logger.LogInformation("Ordering {Stops} stops from the pickup.", stops.Count);
            var destinationIndex = 0;
            var farthest = 0.0;
            for (var i = 0; i < stops.Count; i++)
            {
                var meters = HaversineMeters(origin.Latitude, origin.Longitude, stops[i].Latitude, stops[i].Longitude);
                if (meters >= farthest)
                {
                    farthest = meters;
                    destinationIndex = i;
                }
            }

            var destination = stops[destinationIndex];
            var waypointIndexes = Enumerable.Range(0, stops.Count).Where(index => index != destinationIndex).ToList();
            var waypoints = waypointIndexes.Select(index => stops[index]).ToList();
            var path = await google.DriveAsync(origin, destination, waypoints, cancellationToken).ConfigureAwait(false);
            var ordered = new List<int>();
            if (path.WaypointOrder.Count == waypoints.Count
                && path.WaypointOrder.All(index => index >= 0 && index < waypoints.Count))
            {
                foreach (var index in path.WaypointOrder)
                {
                    ordered.Add(waypointIndexes[index]);
                }
            }
            else
            {
                ordered.AddRange(waypointIndexes);
            }

            ordered.Add(destinationIndex);
            if (ordered.Count != stops.Count || ordered.Distinct().Count() != stops.Count)
            {
                ordered = [.. Enumerable.Range(0, stops.Count)];
            }

            return Results.Ok(new OrderStopsResponse(ordered));
        }
        catch (GoogleRoutesException ex)
        {
            return Results.Problem(
                title: "Route not ordered",
                detail: ex.Message,
                statusCode: ex.Status is null ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status502BadGateway);
        }
    }

    private static double HaversineMeters(double lat1, double lon1, double lat2, double lon2)
    {
        const double earth = 6371000;
        static double Rad(double degrees) => degrees * Math.PI / 180;
        var dLat = Rad(lat2 - lat1);
        var dLon = Rad(lon2 - lon1);
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2)
            + Math.Cos(Rad(lat1)) * Math.Cos(Rad(lat2)) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * earth * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }

    /// <summary>Coordinates already saved for this driver's stops, when the hub has been placed.</summary>
    public static async Task<GeoPoint?> SavedOriginAsync(
        NpgsqlDataSource dataSource,
        Guid organizationId,
        Guid? facilityId,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            select pickup_latitude, pickup_longitude
            from public.facilities
            where organization_id = @org_id
              and ((@facility_id is null and is_primary) or id = @facility_id)
              and pickup_latitude is not null
              and pickup_longitude is not null
            limit 1
            """);
        command.Parameters.AddWithValue("org_id", organizationId);
        command.Parameters.AddTyped("facility_id", NpgsqlDbType.Uuid, facilityId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new GeoPoint(reader.GetDouble(0), reader.GetDouble(1));
    }

    private static async Task<IResult> ReadAsync(
        HttpContext http,
        NpgsqlDataSource dataSource,
        IGoogleRoutes google,
        Guid organizationId,
        Guid userId,
        Guid? facilityId,
        DateOnly day,
        bool placeHub,
        CancellationToken cancellationToken)
    {
        var loaded = await LoadAsync(http, dataSource, google, organizationId, userId, facilityId, day, placeHub, cancellationToken)
            .ConfigureAwait(false);
        return loaded.Result ?? Results.Ok(loaded.Point);
    }

    private static async Task<LoadedPickup> LoadAsync(
        HttpContext http,
        NpgsqlDataSource dataSource,
        IGoogleRoutes google,
        Guid organizationId,
        Guid userId,
        Guid? facilityId,
        DateOnly day,
        bool placeHub,
        CancellationToken cancellationToken)
    {
        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
        if (facilityId is { } requested && !scope.Allows(requested))
        {
            return new LoadedPickup(FacilityAccess.Denied(), null, null);
        }

        await using var command = dataSource.CreateCommand("""
            select id, name, address_line1, address_line2, city, state_province, postal_code, country,
                   pickup_latitude, pickup_longitude, pickup_label, pickup_is_override
            from public.facilities
            where organization_id = @org_id
              and (@all_facilities or id = any(@facility_ids))
              and ((@facility_id is null and is_primary) or id = @facility_id)
            limit 1
            """);
        command.Parameters.AddWithValue("org_id", organizationId);
        command.Parameters.AddWithValue("all_facilities", scope.AllFacilities);
        command.Parameters.Add(new NpgsqlParameter("facility_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = scope.FacilityIds });
        command.Parameters.AddTyped("facility_id", NpgsqlDbType.Uuid, facilityId);
        FacilityRow? row = null;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string? Text(int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
                row = new FacilityRow(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    Text(2),
                    Text(3),
                    Text(4),
                    Text(5),
                    Text(6),
                    reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetDouble(8),
                    reader.IsDBNull(9) ? null : reader.GetDouble(9),
                    Text(10),
                    reader.GetBoolean(11));
            }
        }

        if (row is null)
        {
            return new LoadedPickup(EndpointHelpers.NotFound("Facility not found."), null, null);
        }

        if (placeHub && !row.IsOverride && row.Latitude is null)
        {
            var address = AddressOf(row);
            if (address.Length > 0)
            {
                GeocodeHit? hit;
                try
                {
                    hit = await google.GeocodeAsync(address, cancellationToken).ConfigureAwait(false);
                }
                catch (GoogleRoutesException ex)
                {
                    return new LoadedPickup(GoogleProblem(ex), null, null);
                }

                if (hit is not null)
                {
                    var label = row.Name.Length <= MaxLabel ? row.Name : row.Name[..MaxLabel];
                    await SaveAsync(dataSource, organizationId, row.Id, hit.Latitude, hit.Longitude, label, isOverride: false, cancellationToken)
                        .ConfigureAwait(false);
                    row = row with { Latitude = hit.Latitude, Longitude = hit.Longitude, Label = label };
                }
            }
        }

        var pickedUp = await PickedUpAsync(dataSource, organizationId, row.Id, userId, day, cancellationToken).ConfigureAwait(false);
        var point = new PickupPointResponse(row.Id, row.Name, row.Label ?? row.Name, row.Latitude, row.Longitude, row.IsOverride, pickedUp);
        return new LoadedPickup(null, point, row);
    }

    private static async Task<bool> PickedUpAsync(
        NpgsqlDataSource dataSource,
        Guid organizationId,
        Guid facilityId,
        Guid userId,
        DateOnly day,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            select exists (
                select 1 from public.delivery_pickups
                where organization_id = @org_id
                  and facility_id = @facility_id
                  and driver_user_id = @driver_id
                  and route_date = @day)
            """);
        command.Parameters.AddWithValue("org_id", organizationId);
        command.Parameters.AddWithValue("facility_id", facilityId);
        command.Parameters.AddWithValue("driver_id", userId);
        command.Parameters.AddWithValue("day", day);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? false);
    }

    private static async Task SaveAsync(
        NpgsqlDataSource dataSource,
        Guid organizationId,
        Guid facilityId,
        double? latitude,
        double? longitude,
        string? label,
        bool isOverride,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            update public.facilities
            set pickup_latitude = @latitude,
                pickup_longitude = @longitude,
                pickup_label = @label,
                pickup_is_override = @is_override
            where organization_id = @org_id and id = @facility_id
            """);
        command.Parameters.AddTyped("latitude", NpgsqlDbType.Double, latitude);
        command.Parameters.AddTyped("longitude", NpgsqlDbType.Double, longitude);
        command.Parameters.AddTyped("label", NpgsqlDbType.Text, label);
        command.Parameters.AddWithValue("is_override", isOverride);
        command.Parameters.AddWithValue("org_id", organizationId);
        command.Parameters.AddWithValue("facility_id", facilityId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string HubLabel(FacilityRow row) =>
        row.Name.Length <= MaxLabel ? row.Name : row.Name[..MaxLabel];

    private static string AddressOf(FacilityRow row) =>
        string.Join(", ", new[] { row.Line1, row.Line2, row.City, row.State, row.Postal, row.Country }
            .Where(part => !string.IsNullOrWhiteSpace(part))
            .Select(part => part!.Trim()));

    private static IResult GoogleProblem(GoogleRoutesException ex) =>
        Results.Problem(
            title: "Pickup not placed",
            detail: ex.Message,
            statusCode: ex.Status is null ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status502BadGateway);

    private sealed record LoadedPickup(IResult? Result, PickupPointResponse? Point, FacilityRow? Row);

    private sealed record FacilityRow(
        Guid Id,
        string Name,
        string? Line1,
        string? Line2,
        string? City,
        string? State,
        string? Postal,
        string Country,
        double? Latitude,
        double? Longitude,
        string? Label,
        bool IsOverride);
}

public sealed record PickupDayRequest(DateOnly? Date, Guid? FacilityId);

public sealed record SetPickupPointRequest(
    Guid? FacilityId,
    string? Address,
    bool Clear = false,
    double? Latitude = null,
    double? Longitude = null,
    bool Forget = false,
    bool? IsOverride = null);

public sealed record PlaceResponse(double Latitude, double Longitude, string Place);

public sealed record TracePathRequest(IReadOnlyList<RouteOrigin>? Points);

public sealed record TracePathResponse(string Overview);

/// <param name="Order">Indexes into the stops after the pickup, best visit order first.</param>
public sealed record OrderStopsResponse(IReadOnlyList<int> Order);

public sealed record PickupPointResponse(
    Guid FacilityId,
    string Name,
    string? Label,
    double? Latitude,
    double? Longitude,
    bool IsOverride,
    bool PickedUp);
