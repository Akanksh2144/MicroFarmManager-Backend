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
public sealed class GoogleRoutesException(string message, HttpStatusCode? status = null) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;
}

/// <summary>Geocoding and driving directions. The key stays on the API.</summary>
public interface IGoogleRoutes
{
    Task<GeocodeHit?> GeocodeAsync(string address, CancellationToken cancellationToken);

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
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public Task<GeocodeHit?> GeocodeAsync(string address, CancellationToken cancellationToken) =>
        LookupAsync("geocode/json?address=" + Uri.EscapeDataString(address) + "&key=" + Uri.EscapeDataString(Key()), address, cancellationToken);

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

    public async Task<DrivePath> DriveAsync(
        GeoPoint origin,
        GeoPoint destination,
        IReadOnlyList<GeoPoint> waypoints,
        CancellationToken cancellationToken)
    {
        var query = new List<string>
        {
            "origin=" + Format(origin),
            "destination=" + Format(destination),
            "mode=driving",
            "departure_time=now",
            "key=" + Uri.EscapeDataString(Key()),
        };
        if (waypoints.Count > 0)
        {
            query.Add("waypoints=" + Uri.EscapeDataString("optimize:true|" + string.Join("|", waypoints.Select(Format))));
        }

        using var json = await GetAsync("directions/json?" + string.Join("&", query), cancellationToken).ConfigureAwait(false);
        var status = json.RootElement.GetProperty("status").GetString();
        if (status is not "OK" || json.RootElement.GetProperty("routes").GetArrayLength() == 0)
        {
            throw new GoogleRoutesException("Google could not order these stops. Try again in a moment.");
        }

        var route = json.RootElement.GetProperty("routes")[0];
        var order = route.TryGetProperty("waypoint_order", out var waypointOrder)
            ? waypointOrder.EnumerateArray().Select(item => item.GetInt32()).ToList()
            : [];
        var legs = route.GetProperty("legs").EnumerateArray().Select(leg =>
        {
            var duration = leg.TryGetProperty("duration_in_traffic", out var traffic) ? traffic : leg.GetProperty("duration");
            return new DriveLeg(duration.GetProperty("value").GetInt32(), leg.GetProperty("distance").GetProperty("value").GetInt32());
        }).ToList();
        return new DrivePath(order, legs);
    }

    public async Task<string> TraceAsync(IReadOnlyList<GeoPoint> points, CancellationToken cancellationToken)
    {
        if (points.Count < 2)
        {
            throw new GoogleRoutesException("A road needs two places.");
        }

        try
        {
            return await TraceWithRoutesAsync(points, cancellationToken).ConfigureAwait(false);
        }
        catch (GoogleRoutesException ex)
        {
            // Directions already powers stop order. Use its overview when Routes is blocked or empty.
            logger.LogWarning(ex, "Routes could not draw {Places} places; trying Directions.", points.Count);
            return await TraceWithDirectionsAsync(points, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<string> TraceWithRoutesAsync(IReadOnlyList<GeoPoint> points, CancellationToken cancellationToken)
    {
        var payload = new TraceRequest(
            Place(points[0]),
            Place(points[^1]),
            "DRIVE",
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
