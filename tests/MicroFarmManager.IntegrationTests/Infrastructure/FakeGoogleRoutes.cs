using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Integrations;

namespace MicroFarmManager.IntegrationTests.Infrastructure;

/// <summary>
/// Stands in for Google. An address containing pin:lat,lng is placed there.
/// "partial" in the address flags a partial match. Anything else cannot be placed.
/// Directions keep the waypoint order they were given and report an 8 minute, 1.2 km leg.
/// </summary>
public sealed class FakeGoogleRoutes : IGoogleRoutes
{
    private static readonly Regex Pin = new(@"pin:(-?\d+(?:\.\d+)?),(-?\d+(?:\.\d+)?)", RegexOptions.CultureInvariant);

    private int _geocodeCalls;

    public bool IsReady => true;

    public int GeocodeCalls => _geocodeCalls;

    public ConcurrentQueue<DriveCall> Drives { get; } = [];

    public ConcurrentQueue<TourCall> Tours { get; } = [];

    public Task<GeocodeHit?> ReverseGeocodeAsync(GeoPoint pin, CancellationToken cancellationToken) =>
        Task.FromResult<GeocodeHit?>(new GeocodeHit(pin.Latitude, pin.Longitude, false, "Gate"));

    public Task<GeocodeHit?> GeocodeAsync(string address, CancellationToken cancellationToken, GeoPoint? near = null)
    {
        Interlocked.Increment(ref _geocodeCalls);
        var pin = Pin.Match(address);
        if (!pin.Success)
        {
            return Task.FromResult<GeocodeHit?>(null);
        }

        var partial = address.Contains("partial", StringComparison.OrdinalIgnoreCase);
        return Task.FromResult<GeocodeHit?>(new GeocodeHit(
            double.Parse(pin.Groups[1].Value, CultureInfo.InvariantCulture),
            double.Parse(pin.Groups[2].Value, CultureInfo.InvariantCulture),
            partial,
            partial ? "Understood " + address : address));
    }

    public Task<DrivePath> DriveAsync(GeoPoint origin, GeoPoint destination, IReadOnlyList<GeoPoint> waypoints, CancellationToken cancellationToken)
    {
        Drives.Enqueue(new DriveCall(origin, destination, waypoints.ToList()));
        if (destination.Latitude == 64.04 || waypoints.Any(point => point.Latitude == 64.04))
        {
            throw new GoogleRoutesException("Google could not order these stops.", googleStatus: "INVALID_ARGUMENT");
        }

        var legs = Enumerable.Range(0, waypoints.Count + 1).Select(_ => new DriveLeg(480, 1200)).ToList();
        return Task.FromResult(new DrivePath(Enumerable.Range(0, waypoints.Count).ToList(), legs));
    }

    public Task<TourPath> OptimizeTourAsync(GeoPoint start, IReadOnlyList<GeoPoint> deliveries, CancellationToken cancellationToken)
    {
        Tours.Enqueue(new TourCall(start, deliveries.ToList()));
        if (deliveries.Any(point => point.Latitude == 64.04))
        {
            throw new GoogleRoutesException("Google could not order these stops.", googleStatus: "INVALID_ARGUMENT");
        }

        var order = Enumerable.Range(0, deliveries.Count).ToList();
        var legs = order.Select(_ => new DriveLeg(480, 1200)).ToList();
        var overview = Encode(new[] { start }.Concat(deliveries).ToList());
        return Task.FromResult(new TourPath(order, legs, overview));
    }

    public Task<string> TraceAsync(IReadOnlyList<GeoPoint> points, CancellationToken cancellationToken)
    {
        // Dense enough that Ops paintedRoad accepts the overview (more vertices than pins).
        var dense = new List<GeoPoint>();
        for (var i = 0; i < points.Count; i++)
        {
            dense.Add(points[i]);
            if (i < points.Count - 1)
            {
                dense.Add(new GeoPoint(
                    (points[i].Latitude + points[i + 1].Latitude) / 2,
                    (points[i].Longitude + points[i + 1].Longitude) / 2));
            }
        }

        return Task.FromResult(Encode(dense));
    }

    private static string Encode(IReadOnlyList<GeoPoint> points)
    {
        var previousLat = 0;
        var previousLng = 0;
        var encoded = new System.Text.StringBuilder();
        foreach (var point in points)
        {
            var lat = (int)Math.Round(point.Latitude * 1e5);
            var lng = (int)Math.Round(point.Longitude * 1e5);
            EncodeStep(lat - previousLat, encoded);
            EncodeStep(lng - previousLng, encoded);
            previousLat = lat;
            previousLng = lng;
        }

        return encoded.ToString();
    }

    private static void EncodeStep(int value, System.Text.StringBuilder encoded)
    {
        var shifted = value < 0 ? ~(value << 1) : value << 1;
        while (shifted >= 0x20)
        {
            encoded.Append((char)((0x20 | (shifted & 0x1f)) + 63));
            shifted >>= 5;
        }

        encoded.Append((char)(shifted + 63));
    }

    public sealed record DriveCall(GeoPoint Origin, GeoPoint Destination, IReadOnlyList<GeoPoint> Waypoints);

    public sealed record TourCall(GeoPoint Start, IReadOnlyList<GeoPoint> Deliveries);
}
