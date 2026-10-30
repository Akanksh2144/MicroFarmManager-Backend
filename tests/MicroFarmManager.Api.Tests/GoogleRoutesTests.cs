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
    public async Task ADrawnRoadReturnsTheEncodedOverview()
    {
        var handler = new StubHandler(_ => Json(
            HttpStatusCode.OK,
            """{"routes":[{"polyline":{"encodedPolyline":"_p~iF~ps|U_ulLnnqC"}}]}"""));

        var overview = await Client(handler).TraceAsync([Pickup, Last], CancellationToken.None);

        Assert.Equal("_p~iF~ps|U_ulLnnqC", overview);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://routes.googleapis.com/directions/v2:computeRoutes", request.Url);
        Assert.Equal("test-maps-key", request.ApiKey);
        Assert.Equal("routes.polyline.encodedPolyline", request.FieldMask);
        using var body = JsonDocument.Parse(request.Body);
        var root = body.RootElement;
        Assert.Equal("DRIVE", root.GetProperty("travelMode").GetString());
        Assert.Equal("TRAFFIC_UNAWARE", root.GetProperty("routingPreference").GetString());
        Assert.Equal("HIGH_QUALITY", root.GetProperty("polylineQuality").GetString());
        Assert.False(root.TryGetProperty("intermediates", out _));
        AssertLatLng(root.GetProperty("origin"), Pickup);
        AssertLatLng(root.GetProperty("destination"), Last);
    }

    [Fact]
    public async Task StopsBetweenPickupAndLastAreSentAsIntermediates()
    {
        var handler = new StubHandler(_ => Json(
            HttpStatusCode.OK,
            """{"routes":[{"polyline":{"encodedPolyline":"abc"}}]}"""));

        await Client(handler).TraceAsync([Pickup, Stop, Last], CancellationToken.None);

        using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body);
        var intermediates = body.RootElement.GetProperty("intermediates");
        Assert.Equal(1, intermediates.GetArrayLength());
        AssertLatLng(intermediates[0], Stop);
        AssertLatLng(body.RootElement.GetProperty("origin"), Pickup);
        AssertLatLng(body.RootElement.GetProperty("destination"), Last);
    }

    [Fact]
    public async Task ABlockedRoutesKeyFallsBackToDirectionsOverview()
    {
        var handler = new StubHandler(url =>
        {
            if (url.Contains("routes.googleapis.com", StringComparison.Ordinal))
            {
                return Json(
                    HttpStatusCode.Forbidden,
                    """{"error":{"code":403,"message":"Requests to this API routes.googleapis.com method google.maps.routing.v2.Routes.ComputeRoutes are blocked.","status":"PERMISSION_DENIED"}}""");
            }

            return Json(
                HttpStatusCode.OK,
                """{"status":"OK","routes":[{"overview_polyline":{"points":"_p~iF~ps|U_ulLnnqC"}}]}""");
        });

        var overview = await Client(handler).TraceAsync([Pickup, Last], CancellationToken.None);

        Assert.Equal("_p~iF~ps|U_ulLnnqC", overview);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("routes.googleapis.com", handler.Requests[0].Url, StringComparison.Ordinal);
        Assert.Contains("maps.googleapis.com/maps/api/directions/json", handler.Requests[1].Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DirectionsFallbackFailureSurfacesTheMessage()
    {
        var handler = new StubHandler(url =>
        {
            if (url.Contains("routes.googleapis.com", StringComparison.Ordinal))
            {
                return Json(
                    HttpStatusCode.Forbidden,
                    """{"error":{"code":403,"message":"Routes blocked.","status":"PERMISSION_DENIED"}}""");
            }

            return Json(HttpStatusCode.OK, """{"status":"REQUEST_DENIED","error_message":"Directions blocked."}""");
        });

        var error = await Assert.ThrowsAsync<GoogleRoutesException>(
            () => Client(handler).TraceAsync([Pickup, Last], CancellationToken.None));

        Assert.Contains("could not draw", error.Message, StringComparison.OrdinalIgnoreCase);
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
