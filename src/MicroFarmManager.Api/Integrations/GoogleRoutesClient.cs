using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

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

public sealed class GoogleRoutesClient(HttpClient http, IConfiguration configuration) : IGoogleRoutes
{
    private static readonly Uri BaseUri = new("https://maps.googleapis.com/maps/api/");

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

        var payload = new Dictionary<string, object?>
        {
            ["origin"] = Place(points[0]),
            ["destination"] = Place(points[^1]),
            ["travelMode"] = "DRIVE",
            ["routingPreference"] = "TRAFFIC_UNAWARE",
        };
        if (points.Count > 2)
        {
            payload["intermediates"] = points.Skip(1).Take(points.Count - 2).Select(Place).ToArray();
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://routes.googleapis.com/directions/v2:computeRoutes")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("X-Goog-Api-Key", Key());
        request.Headers.TryAddWithoutValidation("X-Goog-FieldMask", "routes.polyline.encodedPolyline");

        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || string.IsNullOrWhiteSpace(body))
        {
            throw new GoogleRoutesException("Google could not draw that road. Try again in a moment.", response.StatusCode);
        }

        using var json = JsonDocument.Parse(body);
        if (!json.RootElement.TryGetProperty("routes", out var routes) || routes.GetArrayLength() == 0)
        {
            throw new GoogleRoutesException("Google could not draw that road. Try again in a moment.");
        }

        return routes[0].GetProperty("polyline").GetProperty("encodedPolyline").GetString()
            ?? throw new GoogleRoutesException("Google could not draw that road. Try again in a moment.");
    }

    private static object Place(GeoPoint point) => new
    {
        location = new
        {
            latLng = new { latitude = point.Latitude, longitude = point.Longitude },
        },
    };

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
