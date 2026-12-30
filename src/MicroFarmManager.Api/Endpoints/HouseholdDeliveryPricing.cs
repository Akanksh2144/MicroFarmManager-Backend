namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Resolves household delivery fees from per-channel profiles (flat or distance bands).
/// </summary>
public static class HouseholdDeliveryPricing
{
    public const string ChannelOneTime = "one_time";
    public const string ChannelSubscription = "subscription";

    public sealed record Origin(double Latitude, double Longitude);

    public sealed record Band(decimal FromKm, decimal? ToKm, decimal Fee);

    public sealed record Rate(
        string Name,
        string PricingMode,
        decimal? FlatFee,
        IReadOnlyList<Band> Bands);

    public sealed record Profile(
        decimal? FreeDeliveryLimit,
        decimal? MinimumOrderAmount,
        IReadOnlyList<Rate> Rates);

    public sealed record Resolution(
        decimal DisplayCharge,
        decimal AppliedFee,
        string? RateName,
        decimal? DistanceKm);

    public static decimal DisplayCharge(Profile? profile)
    {
        if (profile is null)
        {
            return 0m;
        }

        var active = profile.Rates.Where(r => true).ToList();
        if (active.Count == 0)
        {
            return 0m;
        }

        var flats = active
            .Where(r => r.PricingMode == "flat")
            .Select(r => r.FlatFee ?? 0m)
            .ToList();
        if (flats.Count > 0)
        {
            return flats.Min();
        }

        var banded = active.FirstOrDefault(r => r.PricingMode == "distance_bands" && r.Bands.Count > 0);
        return banded is null ? 0m : banded.Bands.OrderBy(b => b.FromKm).First().Fee;
    }

    public static Resolution Resolve(
        Profile? profile,
        Origin? origin,
        double? addressLatitude,
        double? addressLongitude,
        decimal productSubtotal)
    {
        if (profile is null || profile.Rates.Count == 0)
        {
            return new Resolution(0m, 0m, null, null);
        }

        decimal? distanceKm = null;
        if (origin is { } o && addressLatitude is { } alat && addressLongitude is { } alng)
        {
            distanceKm = (decimal)HaversineKm(o.Latitude, o.Longitude, alat, alng);
        }

        var candidates = new List<(string Name, decimal Fee)>();
        foreach (var rate in profile.Rates)
        {
            if (rate.PricingMode == "flat")
            {
                candidates.Add((rate.Name, rate.FlatFee ?? 0m));
                continue;
            }

            if (rate.PricingMode != "distance_bands" || rate.Bands.Count == 0)
            {
                continue;
            }

            if (distanceKm is { } km)
            {
                // Further out than the last distance costs what the last one costs, not nothing.
                var band = rate.Bands.FirstOrDefault(b => km >= b.FromKm && (b.ToKm is null || km < b.ToKm))
                    ?? rate.Bands.Where(b => km >= b.FromKm).MaxBy(b => b.FromKm)
                    ?? rate.Bands.MinBy(b => b.FromKm)!;
                candidates.Add((rate.Name, band.Fee));
                continue;
            }

            // No coordinates: use the highest open-ended band fee so carts still price.
            var fallback = rate.Bands
                .OrderByDescending(b => b.ToKm is null)
                .ThenByDescending(b => b.FromKm)
                .First();
            candidates.Add((rate.Name, fallback.Fee));
        }

        if (candidates.Count == 0)
        {
            return new Resolution(0m, 0m, null, distanceKm);
        }

        var best = candidates.OrderBy(c => c.Fee).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase).First();
        var display = best.Fee;
        var applied = display;
        if (display > 0 && profile.FreeDeliveryLimit is { } limit && productSubtotal >= limit)
        {
            applied = 0m;
        }

        return new Resolution(display, applied, best.Name, distanceKm);
    }

    public static double HaversineKm(double lat1, double lon1, double lat2, double lon2)
    {
        const double earthKm = 6371.0;
        var φ1 = DegreesToRadians(lat1);
        var φ2 = DegreesToRadians(lat2);
        var Δφ = DegreesToRadians(lat2 - lat1);
        var Δλ = DegreesToRadians(lon2 - lon1);
        var a = Math.Sin(Δφ / 2) * Math.Sin(Δφ / 2)
            + Math.Cos(φ1) * Math.Cos(φ2) * Math.Sin(Δλ / 2) * Math.Sin(Δλ / 2);
        var c = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
        return Math.Round(earthKm * c, 3);
    }

    private static double DegreesToRadians(double degrees) => degrees * Math.PI / 180.0;
}
