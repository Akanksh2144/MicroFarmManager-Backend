using System.Net;
using System.Text;
using System.Text.Json;
using MicroFarmManager.Api.Integrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class GoogleRoutesTests
{
    private static readonly GeoPoint Pickup = new(17.4065, 78.3892);
    private static readonly GeoPoint Stop = new(17.43, 78.41);
    private static readonly GeoPoint Last = new(17.448, 78.392);

    [Fact]
    public async Task ABuildingNameMissedByGeocodingIsFoundAsAPlaceNearThePickup()
    {
        var handler = new StubHandler(url =>
        {
            if (url.Contains("geocode/json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, """{"status":"ZERO_RESULTS","results":[]}""");
            }

            return Json(HttpStatusCode.OK, """{"places":[{"location":{"latitude":17.39,"longitude":78.35},"formattedAddress":"NCC Urban, Manikonda"}]}""");
        });

        var hit = await Client(handler).GeocodeAsync("T6 1705 NCC Urban", CancellationToken.None, Pickup);

        Assert.NotNull(hit);
        Assert.Equal(17.39, hit.Latitude);
        Assert.Equal(78.35, hit.Longitude);
        Assert.Equal("NCC Urban, Manikonda", hit.Place);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("geocode/json", handler.Requests[0].Url, StringComparison.Ordinal);
        Assert.Contains("T6%201705%20NCC%20Urban", handler.Requests[0].Url, StringComparison.Ordinal);
        var places = handler.Requests[1];
        Assert.Contains("places.googleapis.com/v1/places:searchText", places.Url, StringComparison.Ordinal);
        Assert.Equal("test-maps-key", places.ApiKey);
        Assert.Equal("places.location,places.formattedAddress", places.FieldMask);
        Assert.Contains("\"textQuery\":\"T6 1705 NCC Urban\"", places.Body, StringComparison.Ordinal);
        Assert.Contains("\"regionCode\":\"IN\"", places.Body, StringComparison.Ordinal);
        Assert.Contains("\"locationBias\"", places.Body, StringComparison.Ordinal);
        Assert.Contains("17.4065", places.Body, StringComparison.Ordinal);
        Assert.Contains("78.3892", places.Body, StringComparison.Ordinal);
        Assert.Contains("30000", places.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADrawnRoadPrefersATwoWheelerRoute()
    {
        var handler = new StubHandler(url =>
        {
            if (url.Contains("routes.googleapis.com", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, """{"routes":[{"polyline":{"encodedPolyline":"twoWheelerRoad"}}]}""");
            }

            return Json(HttpStatusCode.Forbidden, """{"error":{"message":"blocked"}}""");
        });

        var overview = await Client(handler).TraceAsync([Pickup, Stop, Last], CancellationToken.None);

        Assert.Equal("twoWheelerRoad", overview);
        var sent = Assert.Single(handler.Requests);
        Assert.Contains("routes.googleapis.com", sent.Url, StringComparison.Ordinal);
        Assert.Contains("\"travelMode\":\"TWO_WHEELER\"", sent.Body, StringComparison.Ordinal);
        Assert.Contains("\"routingPreference\":\"TRAFFIC_UNAWARE\"", sent.Body, StringComparison.Ordinal);
        Assert.Contains("\"polylineQuality\":\"HIGH_QUALITY\"", sent.Body, StringComparison.Ordinal);
        Assert.Contains("17.43", sent.Body, StringComparison.Ordinal);
        Assert.Contains("78.41", sent.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RoutesFailureFallsBackToDirectionsStepGeometry()
    {
        var step = GoogleRoutesClient.EncodePolyline([Pickup, new(17.42, 78.39), Last]);
        var handler = new StubHandler(url =>
        {
            if (url.Contains("directions/json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, DirectionsBody(step));
            }

            return Json(HttpStatusCode.Forbidden, """{"error":{"message":"blocked"}}""");
        });

        var overview = await Client(handler).TraceAsync([Pickup, Last], CancellationToken.None);

        Assert.Equal(step, overview);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("\"travelMode\":\"TWO_WHEELER\"", handler.Requests[0].Body, StringComparison.Ordinal);
        Assert.Contains("directions/json", handler.Requests[1].Url, StringComparison.Ordinal);
        Assert.Contains("key=test-maps-key", handler.Requests[1].Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StopsBetweenPickupAndLastAreSentAsDirectionsWaypoints()
    {
        var step = GoogleRoutesClient.EncodePolyline([Pickup, Stop, Last]);
        var handler = new StubHandler(url =>
        {
            if (url.Contains("directions/json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, DirectionsBody(step));
            }

            return Json(HttpStatusCode.Forbidden, """{"error":{"message":"blocked"}}""");
        });

        await Client(handler).TraceAsync([Pickup, Stop, Last], CancellationToken.None);

        var url = handler.Requests.Single(request => request.Url.Contains("directions/json", StringComparison.Ordinal)).Url;
        Assert.Contains("waypoints=", url, StringComparison.Ordinal);
        Assert.Contains(Uri.EscapeDataString($"{Stop.Latitude.ToString(System.Globalization.CultureInfo.InvariantCulture)},{Stop.Longitude.ToString(System.Globalization.CultureInfo.InvariantCulture)}"), url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DirectionsStepPolylinesAreJoinedIntoADenseRoad()
    {
        // Two tiny step encodings that expand to more vertices than the stops.
        var stepA = GoogleRoutesClient.EncodePolyline([Pickup, new(17.42, 78.39), new(17.43, 78.40)]);
        var stepB = GoogleRoutesClient.EncodePolyline([new(17.43, 78.40), new(17.44, 78.391), Last]);
        var handler = new StubHandler(url =>
        {
            if (url.Contains("maps.googleapis.com/maps/api/directions/json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, DirectionsBody(stepA, stepB));
            }

            return Json(HttpStatusCode.Forbidden, """{"error":{"message":"Routes blocked.","status":"PERMISSION_DENIED"}}""");
        });

        var overview = await Client(handler).TraceAsync([Pickup, Last], CancellationToken.None);
        var decoded = GoogleRoutesClient.DecodePolyline(overview);

        Assert.True(decoded.Count > 2, "step geometry should beat a two-point chord");
        Assert.Contains("routes.googleapis.com", handler.Requests[0].Url, StringComparison.Ordinal);
        Assert.Contains("maps.googleapis.com/maps/api/directions/json", handler.Requests[1].Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DirectionsFailureFallsBackToADrivingRoute()
    {
        var routesCalls = 0;
        var handler = new StubHandler(url =>
        {
            if (url.Contains("maps.googleapis.com/maps/api/directions/json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, """{"status":"REQUEST_DENIED","error_message":"Directions blocked."}""");
            }

            routesCalls++;
            if (routesCalls == 1)
            {
                return Json(HttpStatusCode.Forbidden, """{"error":{"message":"Two-wheeler blocked."}}""");
            }

            return Json(
                HttpStatusCode.OK,
                """{"routes":[{"polyline":{"encodedPolyline":"_p~iF~ps|U_ulLnnqC"}}]}""");
        });

        var overview = await Client(handler).TraceAsync([Pickup, Last], CancellationToken.None);

        Assert.Equal("_p~iF~ps|U_ulLnnqC", overview);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Contains("\"travelMode\":\"TWO_WHEELER\"", handler.Requests[0].Body, StringComparison.Ordinal);
        Assert.Contains("maps.googleapis.com/maps/api/directions/json", handler.Requests[1].Url, StringComparison.Ordinal);
        Assert.Contains("\"travelMode\":\"DRIVE\"", handler.Requests[2].Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PolylineRoundTrips()
    {
        var original = new List<GeoPoint> { Pickup, Stop, Last };
        var again = GoogleRoutesClient.DecodePolyline(GoogleRoutesClient.EncodePolyline(original));
        Assert.Equal(original.Count, again.Count);
        for (var i = 0; i < original.Count; i++)
        {
            Assert.Equal(original[i].Latitude, again[i].Latitude, 5);
            Assert.Equal(original[i].Longitude, again[i].Longitude, 5);
        }
    }

    private static string DirectionsBody(params string[] stepPolylines)
    {
        var steps = string.Join(",", stepPolylines.Select(points =>
            "{\"polyline\":{\"points\":" + JsonSerializer.Serialize(points) + "}}"));
        return "{\"status\":\"OK\",\"routes\":[{\"legs\":[{\"steps\":[" + steps
            + "]}],\"overview_polyline\":{\"points\":\"short\"}}]}";
    }

    private static void AssertLatLng(JsonElement place, GeoPoint point)
    {
        var latLng = place.GetProperty("location").GetProperty("latLng");
        Assert.Equal(point.Latitude, latLng.GetProperty("latitude").GetDouble());
        Assert.Equal(point.Longitude, latLng.GetProperty("longitude").GetDouble());
    }

    private static GoogleRoutesClient Client(StubHandler handler) =>
        new(
            new HttpClient(handler),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GOOGLE_MAPS_API_KEY"] = "test-maps-key",
            }).Build(),
            NullLogger<GoogleRoutesClient>.Instance);

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed record SentRequest(string Url, string? ApiKey, string? FieldMask, string Body);

    private sealed class StubHandler(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<SentRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new(
                request.RequestUri!.AbsoluteUri,
                request.Headers.TryGetValues("X-Goog-Api-Key", out var keys) ? keys.Single() : null,
                request.Headers.TryGetValues("X-Goog-FieldMask", out var masks) ? masks.Single() : null,
                body));
            return respond(request.RequestUri.AbsoluteUri);
        }
    }
}
