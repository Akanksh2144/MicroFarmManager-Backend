using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MicroFarmManager.Api.Integrations;

public readonly record struct GeoPoint(double Latitude, double Longitude);

/// <summary>What Google understood an address to be.</summary>
public sealed record GeocodeHit(double Latitude, double Longitude, bool Partial, string Place);

public sealed record DriveLeg(int Seconds, int Meters);

/// <param name="WaypointOrder">Indexes into the waypoints that were sent, best order first.</param>
public sealed record DrivePath(IReadOnlyList<int> WaypointOrder, IReadOnlyList<DriveLeg> Legs);

/// <summary>Google could not order the route. The message is safe to show the driver.</summary>
public sealed class GoogleRoutesException(string message, HttpStatusCode? status = null, string? googleStatus = null) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;

    /// <summary>The status string Google returned, such as ZERO_RESULTS or INVALID_ARGUMENT.</summary>
    public string? GoogleStatus { get; } = googleStatus;
}

/// <summary>Geocoding and driving directions. The key stays on the API.</summary>
public interface IGoogleRoutes
{
    /// <summary>
    /// Forward lookup. Geocoding first; a miss falls through to Places Text Search.
    /// <paramref name="near"/> biases that search, about 30 km around a pin the caller already has.
    /// </summary>
    Task<GeocodeHit?> GeocodeAsync(string address, CancellationToken cancellationToken, GeoPoint? near = null);

    Task<GeocodeHit?> ReverseGeocodeAsync(GeoPoint pin, CancellationToken cancellationToken);

    Task<DrivePath> DriveAsync(GeoPoint origin, GeoPoint destination, IReadOnlyList<GeoPoint> waypoints, CancellationToken cancellationToken);

    /// <summary>The driving road through these places, in the order given. An encoded overview polyline.</summary>
    Task<string> TraceAsync(IReadOnlyList<GeoPoint> points, CancellationToken cancellationToken);
}

public sealed class GoogleRoutesClient(HttpClient http, IConfiguration configuration, ILogger<GoogleRoutesClient> logger)
    : IGoogleRoutes
{
    private static readonly Uri BaseUri = new("https://maps.googleapis.com/maps/api/");
    private static readonly Uri ComputeRoutesUri = new("https://routes.googleapis.com/directions/v2:computeRoutes");
    private static readonly Uri SearchTextUri = new("https://places.googleapis.com/v1/places:searchText");
    private const double PlaceBiasMeters = 30_000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public async Task<GeocodeHit?> GeocodeAsync(string address, CancellationToken cancellationToken, GeoPoint? near = null)
    {
        var hit = await LookupAsync(
            "geocode/json?address=" + Uri.EscapeDataString(address)
                + "&region=in&key=" + Uri.EscapeDataString(Key()),
            address,
            cancellationToken).ConfigureAwait(false);
        return hit ?? await SearchPlaceAsync(address, near, cancellationToken).ConfigureAwait(false);
    }

    public Task<GeocodeHit?> ReverseGeocodeAsync(GeoPoint pin, CancellationToken cancellationToken) =>
        LookupAsync("geocode/json?latlng=" + Format(pin) + "&key=" + Uri.EscapeDataString(Key()), "Pinned place", cancellationToken);

    private async Task<GeocodeHit?> LookupAsync(string path, string fallback, CancellationToken cancellationToken)
    {
        using var json = await GetAsync(path, cancellationToken).ConfigureAwait(false);
        var status = json.RootElement.GetProperty("status").GetString();
        if (status is "ZERO_RESULTS")
        {
            return null;
        }

        if (status is not "OK" || json.RootElement.GetProperty("results").GetArrayLength() == 0)
        {
            throw new GoogleRoutesException("Google could not look up that address. Try again in a moment.");
        }

        var result = json.RootElement.GetProperty("results")[0];
        var location = result.GetProperty("geometry").GetProperty("location");
        return new GeocodeHit(
            location.GetProperty("lat").GetDouble(),
            location.GetProperty("lng").GetDouble(),
            result.TryGetProperty("partial_match", out var partial) && partial.GetBoolean(),
            result.GetProperty("formatted_address").GetString() ?? fallback);
    }

    /// <summary>
    /// What the Maps app search uses. A tower name with no area is a place, not a postal address.
    /// </summary>
    private async Task<GeocodeHit?> SearchPlaceAsync(string address, GeoPoint? near, CancellationToken cancellationToken)
    {
        var payload = new PlaceSearchRequest(
            address,
            "IN",
            near is { } pin
                ? new PlaceLocationBias(new PlaceCircle(new PlaceLatLng(pin.Latitude, pin.Longitude), PlaceBiasMeters))
                : null);

        using var request = new HttpRequestMessage(HttpMethod.Post, SearchTextUri)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload, Json), System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("X-Goog-Api-Key", Key());
        request.Headers.TryAddWithoutValidation("X-Goog-FieldMask", "places.location,places.formattedAddress");

        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || string.IsNullOrWhiteSpace(body))
        {
            logger.LogWarning("Places search for {Address} returned {Status}.", address, (int)response.StatusCode);
            return null;
        }

        using var json = JsonDocument.Parse(body);
        if (!json.RootElement.TryGetProperty("places", out var places) || places.ValueKind != JsonValueKind.Array || places.GetArrayLength() == 0)
        {
            return null;
        }

        var place = places[0];
        if (!place.TryGetProperty("location", out var location)
            || !location.TryGetProperty("latitude", out var latitude)
            || !location.TryGetProperty("longitude", out var longitude))
        {
            return null;
        }

        var formatted = place.TryGetProperty("formattedAddress", out var formattedAddress)
            ? formattedAddress.GetString()
            : null;
        return new GeocodeHit(latitude.GetDouble(), longitude.GetDouble(), false, string.IsNullOrWhiteSpace(formatted) ? address : formatted);
    }

    public async Task<DrivePath> DriveAsync(
        GeoPoint origin,
        GeoPoint destination,
        IReadOnlyList<GeoPoint> waypoints,
        CancellationToken cancellationToken)
    {
        var payload = new ComputeRouteRequest(
            Place(origin),
            Place(destination),
            "DRIVE",
            waypoints.Count > 0,
            waypoints.Count > 0 ? waypoints.Select(Place).ToArray() : null);

        using var request = new HttpRequestMessage(HttpMethod.Post, ComputeRoutesUri)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload, Json), System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("X-Goog-Api-Key", Key());
        request.Headers.TryAddWithoutValidation(
            "X-Goog-FieldMask",
            "routes.optimizedIntermediateWaypointIndex,routes.legs.duration,routes.legs.distanceMeters");

        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || string.IsNullOrWhiteSpace(body))
        {
            throw RouteNotOrdered(body, response.StatusCode, waypoints.Count);
        }

        using var json = JsonDocument.Parse(body);
        if (!json.RootElement.TryGetProperty("routes", out var routes) || routes.ValueKind != JsonValueKind.Array || routes.GetArrayLength() == 0)
        {
            logger.LogWarning("Compute Routes returned no route for {Waypoints} waypoints.", waypoints.Count);
            throw new GoogleRoutesException("Google could not order these stops. Try again in a moment.", response.StatusCode, "NO_ROUTE");
        }

        var route = routes[0];
        var order = route.TryGetProperty("optimizedIntermediateWaypointIndex", out var waypointOrder)
            ? waypointOrder.EnumerateArray().Select(item => item.GetInt32()).ToList()
            : [];
        var legs = route.TryGetProperty("legs", out var legArray)
            ? legArray.EnumerateArray().Select(leg => new DriveLeg(ReadDurationSeconds(leg), ReadMeters(leg))).ToList()
            : [];
        return new DrivePath(order, legs);
    }

    private GoogleRoutesException RouteNotOrdered(string body, HttpStatusCode status, int waypoints)
    {
        var parsed = ReadGoogleError(body);
        logger.LogWarning(
            "Compute Routes returned {Status} {GoogleStatus} for {Waypoints} waypoints: {Detail}",
            (int)status,
            parsed.Status ?? "none",
            waypoints,
            parsed.Message ?? "empty body");
        return new GoogleRoutesException(
            "Google could not order these stops. Try again in a moment.",
            status,
            parsed.Status);
    }

    private static int ReadDurationSeconds(JsonElement leg)
    {
        if (!leg.TryGetProperty("duration", out var duration))
        {
            return 0;
        }

        var text = duration.GetString();
        if (string.IsNullOrWhiteSpace(text) || !text.EndsWith('s'))
        {
            return 0;
        }

        return (int)Math.Round(double.Parse(text[..^1], CultureInfo.InvariantCulture));
    }

    private static int ReadMeters(JsonElement leg) =>
        leg.TryGetProperty("distanceMeters", out var meters) ? meters.GetInt32() : 0;

    private sealed record ComputeRouteRequest(
        TracePlace Origin,
        TracePlace Destination,
        string TravelMode,
        bool OptimizeWaypointOrder,
        IReadOnlyList<TracePlace>? Intermediates);

    public async Task<string> TraceAsync(IReadOnlyList<GeoPoint> points, CancellationToken cancellationToken)
    {
        if (points.Count < 2)
        {
            throw new GoogleRoutesException("A road needs two places.");
        }

        // A two-wheeler uses the short lanes a car route goes around. Routes is
        // often blocked on the platform key, so a miss falls back to Directions
        // step geometry, then a car route. Directions overview alone looks like
        // pin-to-pin chords, which is why that path keeps the step polylines.
        try
        {
            return await TraceWithRoutesAsync(points, "TWO_WHEELER", cancellationToken).ConfigureAwait(false);
        }
        catch (GoogleRoutesException ex)
        {
            logger.LogWarning(ex, "Two-wheeler route could not draw {Places} places; trying driving directions.", points.Count);
        }

        try
        {
            return await TraceWithDirectionsAsync(points, cancellationToken).ConfigureAwait(false);
        }
        catch (GoogleRoutesException ex)
        {
            logger.LogWarning(ex, "Directions could not draw {Places} places; trying a driving route.", points.Count);
            return await TraceWithRoutesAsync(points, "DRIVE", cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<string> TraceWithRoutesAsync(IReadOnlyList<GeoPoint> points, string travelMode, CancellationToken cancellationToken)
    {
        var payload = new TraceRequest(
            Place(points[0]),
            Place(points[^1]),
            travelMode,
            "TRAFFIC_UNAWARE",
            "HIGH_QUALITY",
            points.Count > 2 ? points.Skip(1).Take(points.Count - 2).Select(Place).ToArray() : null);

        using var request = new HttpRequestMessage(HttpMethod.Post, ComputeRoutesUri)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload, Json), System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("X-Goog-Api-Key", Key());
        request.Headers.TryAddWithoutValidation("X-Goog-FieldMask", "routes.polyline.encodedPolyline");

        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || string.IsNullOrWhiteSpace(body))
        {
            throw RoadNotDrawn(body, response.StatusCode);
        }

        using var json = JsonDocument.Parse(body);
        if (!json.RootElement.TryGetProperty("routes", out var routes) || routes.GetArrayLength() == 0)
        {
            logger.LogWarning("Google Routes returned no road for {Places} places.", points.Count);
            throw new GoogleRoutesException("Google could not draw that road. Try again in a moment.");
        }

        if (!routes[0].TryGetProperty("polyline", out var polyline)
            || !polyline.TryGetProperty("encodedPolyline", out var encoded)
            || encoded.GetString() is not { Length: > 0 } overview)
        {
            logger.LogWarning("Google Routes returned a road without an encoded polyline.");
            throw new GoogleRoutesException("Google could not draw that road. Try again in a moment.");
        }

        return overview;
    }

    private async Task<string> TraceWithDirectionsAsync(IReadOnlyList<GeoPoint> points, CancellationToken cancellationToken)
    {
        var origin = points[0];
        var destination = points[^1];
        var waypoints = points.Skip(1).Take(points.Count - 2).ToList();
        var query = new List<string>
        {
            "origin=" + Format(origin),
            "destination=" + Format(destination),
            "mode=driving",
            "key=" + Uri.EscapeDataString(Key()),
        };
        if (waypoints.Count > 0)
        {
            // Keep the given order. optimize:true is only for DriveAsync.
            query.Add("waypoints=" + Uri.EscapeDataString(string.Join("|", waypoints.Select(Format))));
        }

        using var json = await GetAsync("directions/json?" + string.Join("&", query), cancellationToken).ConfigureAwait(false);
        var status = json.RootElement.GetProperty("status").GetString();
        if (status is not "OK" || json.RootElement.GetProperty("routes").GetArrayLength() == 0)
        {
            throw new GoogleRoutesException("Google could not draw that road. Try again in a moment.");
        }

        // overview_polyline is simplified and looks like chords on the Ops map.
        // Step polylines follow the street geometry the driver actually drives.
        var dense = new List<GeoPoint>();
        foreach (var leg in json.RootElement.GetProperty("routes")[0].GetProperty("legs").EnumerateArray())
        {
            if (!leg.TryGetProperty("steps", out var steps))
            {
                continue;
            }

            foreach (var step in steps.EnumerateArray())
            {
                if (!step.TryGetProperty("polyline", out var polyline)
                    || !polyline.TryGetProperty("points", out var encoded)
                    || encoded.GetString() is not { Length: > 0 } pointsEncoded)
                {
                    continue;
                }

                var decoded = DecodePolyline(pointsEncoded);
                if (decoded.Count == 0)
                {
                    continue;
                }

                if (dense.Count > 0
                    && NearlySame(dense[^1], decoded[0]))
                {
                    dense.AddRange(decoded.Skip(1));
                }
                else
                {
                    dense.AddRange(decoded);
                }
            }
        }

        if (dense.Count > points.Count)
        {
            return EncodePolyline(dense);
        }

        var overview = json.RootElement.GetProperty("routes")[0]
            .GetProperty("overview_polyline")
            .GetProperty("points")
            .GetString();
        if (string.IsNullOrWhiteSpace(overview))
        {
            throw new GoogleRoutesException("Google could not draw that road. Try again in a moment.");
        }

        return overview;
    }

    private static bool NearlySame(GeoPoint a, GeoPoint b) =>
        Math.Abs(a.Latitude - b.Latitude) < 1e-6 && Math.Abs(a.Longitude - b.Longitude) < 1e-6;

    /// <summary>Google's encoded polyline → points. Precision is 1e-5 degrees.</summary>
    internal static List<GeoPoint> DecodePolyline(string encoded)
    {
        var points = new List<GeoPoint>();
        var index = 0;
        var latitude = 0;
        var longitude = 0;

        int Delta()
        {
            var result = 0;
            var shift = 0;
            int chunk;
            do
            {
                chunk = encoded[index++] - 63;
                result |= (chunk & 0x1f) << shift;
                shift += 5;
            }
            while (chunk >= 0x20 && index < encoded.Length);

            return (result & 1) != 0 ? ~(result >> 1) : result >> 1;
        }

        while (index < encoded.Length)
        {
            latitude += Delta();
            longitude += Delta();
            points.Add(new GeoPoint(latitude / 1e5, longitude / 1e5));
        }

        return points;
    }

    /// <summary>Points → Google's encoded polyline. Precision is 1e-5 degrees.</summary>
    internal static string EncodePolyline(IReadOnlyList<GeoPoint> points)
    {
        var builder = new System.Text.StringBuilder();
        var prevLat = 0;
        var prevLng = 0;

        static void Write(System.Text.StringBuilder target, int value)
        {
            var v = value < 0 ? ~(value << 1) : value << 1;
            while (v >= 0x20)
            {
                target.Append((char)((0x20 | (v & 0x1f)) + 63));
                v >>= 5;
            }

            target.Append((char)(v + 63));
        }

        foreach (var point in points)
        {
            var lat = (int)Math.Round(point.Latitude * 1e5);
            var lng = (int)Math.Round(point.Longitude * 1e5);
            Write(builder, lat - prevLat);
            Write(builder, lng - prevLng);
            prevLat = lat;
            prevLng = lng;
        }

        return builder.ToString();
    }

    private GoogleRoutesException RoadNotDrawn(string body, HttpStatusCode status)
    {
        var parsed = ReadGoogleError(body);
        logger.LogWarning(
            "Google Routes returned {Status} {GoogleStatus}: {Detail}",
            (int)status,
            parsed.Status ?? "none",
            parsed.Message ?? "empty body");
        return new GoogleRoutesException(
            parsed.Message ?? "Google could not draw that road. Try again in a moment.",
            status);
    }

    private static (string? Status, string? Message) ReadGoogleError(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return (null, null);
        }

        try
        {
            using var json = JsonDocument.Parse(body);
            if (!json.RootElement.TryGetProperty("error", out var error))
            {
                return (null, null);
            }

            var status = error.TryGetProperty("status", out var statusEl) ? statusEl.GetString() : null;
            var message = error.TryGetProperty("message", out var messageEl) ? messageEl.GetString() : null;
            return (
                string.IsNullOrWhiteSpace(status) ? null : status,
                string.IsNullOrWhiteSpace(message) ? null : message);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private static TracePlace Place(GeoPoint point) =>
        new(new TraceLocation(new TraceLatLng(point.Latitude, point.Longitude)));

    private sealed record TraceRequest(
        TracePlace Origin,
        TracePlace Destination,
        string TravelMode,
        string RoutingPreference,
        string PolylineQuality,
        IReadOnlyList<TracePlace>? Intermediates);

    private sealed record TracePlace(TraceLocation Location);

    private sealed record TraceLocation(TraceLatLng LatLng);

    private sealed record TraceLatLng(double Latitude, double Longitude);

    private sealed record PlaceSearchRequest(string TextQuery, string RegionCode, PlaceLocationBias? LocationBias);

    private sealed record PlaceLocationBias(PlaceCircle Circle);

    private sealed record PlaceCircle(PlaceLatLng Center, double Radius);

    private sealed record PlaceLatLng(double Latitude, double Longitude);

    private string Key() =>
        configuration["GOOGLE_MAPS_API_KEY"] is { Length: > 0 } key
            ? key
            : throw new GoogleRoutesException("Google Maps is not configured.");

    private async Task<JsonDocument> GetAsync(string path, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(new Uri(BaseUri, path), cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || string.IsNullOrWhiteSpace(body))
        {
            throw new GoogleRoutesException("Google could not order these stops. Try again in a moment.", response.StatusCode);
        }

        return JsonDocument.Parse(body);
    }

    private static string Format(GeoPoint point) =>
        string.Create(CultureInfo.InvariantCulture, $"{point.Latitude},{point.Longitude}");
}
