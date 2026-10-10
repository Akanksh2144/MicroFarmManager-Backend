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

    public int GeocodeCalls => _geocodeCalls;

    public ConcurrentBag<DriveCall> Drives { get; } = [];

    public Task<GeocodeHit?> GeocodeAsync(string address, CancellationToken cancellationToken)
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
        Drives.Add(new DriveCall(origin, destination, waypoints.ToList()));
        var legs = Enumerable.Range(0, waypoints.Count + 1).Select(_ => new DriveLeg(480, 1200)).ToList();
        return Task.FromResult(new DrivePath(Enumerable.Range(0, waypoints.Count).ToList(), legs));
    }

    public sealed record DriveCall(GeoPoint Origin, GeoPoint Destination, IReadOnlyList<GeoPoint> Waypoints);
}
