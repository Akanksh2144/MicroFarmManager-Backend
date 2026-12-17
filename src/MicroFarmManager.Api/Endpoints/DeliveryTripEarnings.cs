namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Planned route distance billed the same way Ops shows it: whole metres under 1 km as a
/// fraction of a kilometre, one decimal from 1 to 10 km, whole kilometres at 10 km and above.
/// </summary>
public static class DeliveryTripEarnings
{
    public const string CombineSum = "sum";
    public const string CombineMax = "max";

    public static bool IsCombine(string? value) =>
        value is CombineSum or CombineMax;

    public static decimal BillableKilometers(int meters)
    {
        if (meters < 0) meters = 0;
        if (meters < 1000) return meters / 1000m;
        var km = meters / 1000m;
        return km >= 10m
            ? Math.Round(km, MidpointRounding.AwayFromZero)
            : Math.Round(km, 1, MidpointRounding.AwayFromZero);
    }

    public static int LineMinor(decimal quantity, int rateMinor) =>
        (int)Math.Round(quantity * rateMinor, MidpointRounding.AwayFromZero);

    public static (bool Complete, bool RequiresDistance, DeliveryTripEarningsResponse? Earnings) ForSummary(
        int? plannedMeters, int successful, int pending, int? perKmMinor, int? perStopMinor,
        string combine, string currency)
    {
        if (pending != 0 || successful == 0) return (false, false, null);
        if (perKmMinor is not null && plannedMeters is null) return (true, true, null);
        return (true, false, Compute(plannedMeters, successful, perKmMinor, perStopMinor, combine, currency));
    }

    /// <summary>Builds the trip pay rollup. Null when every gate is off.</summary>
    public static DeliveryTripEarningsResponse? Compute(
        int? plannedMeters,
        int successfulStops,
        int? perKmMinor,
        int? perStopMinor,
        string combine,
        string currency)
    {
        if (perKmMinor is null && perStopMinor is null)
        {
            return null;
        }

        var mode = combine == CombineMax ? CombineMax : CombineSum;
        int? distanceMinor = null;
        int? stopsMinor = null;
        var billableKm = plannedMeters is { } meters ? BillableKilometers(meters) : 0m;

        if (perKmMinor is { } kmRate)
        {
            distanceMinor = plannedMeters is null ? 0 : LineMinor(billableKm, kmRate);
        }

        if (perStopMinor is { } stopRate)
        {
            stopsMinor = LineMinor(successfulStops, stopRate);
        }

        var distanceCounted = false;
        var stopsCounted = false;
        int total;
        if (mode == CombineMax)
        {
            var distance = distanceMinor ?? 0;
            var stops = stopsMinor ?? 0;
            if (distanceMinor is not null && stopsMinor is not null)
            {
                if (distance > stops)
                {
                    distanceCounted = true;
                    total = distance;
                }
                else if (stops > distance)
                {
                    stopsCounted = true;
                    total = stops;
                }
                else
                {
                    distanceCounted = true;
                    stopsCounted = true;
                    total = distance;
                }
            }
            else if (distanceMinor is not null)
            {
                distanceCounted = true;
                total = distance;
            }
            else
            {
                stopsCounted = true;
                total = stops;
            }
        }
        else
        {
            distanceCounted = distanceMinor is not null;
            stopsCounted = stopsMinor is not null;
            total = (distanceMinor ?? 0) + (stopsMinor ?? 0);
        }

        return new DeliveryTripEarningsResponse(
            Currency: currency,
            Combine: mode,
            PerKmMinor: perKmMinor,
            PerStopMinor: perStopMinor,
            BillableKilometers: perKmMinor is null ? null : billableKm,
            SuccessfulStops: perStopMinor is null ? null : successfulStops,
            DistanceMinor: distanceMinor,
            StopsMinor: stopsMinor,
            DistanceCounted: distanceCounted,
            StopsCounted: stopsCounted,
            TotalMinor: total);
    }
}

/// <summary>Trip pay for one driver day. Amounts are minor units of <see cref="Currency"/>.</summary>
public sealed record DeliveryTripEarningsResponse(
    string Currency,
    string Combine,
    int? PerKmMinor,
    int? PerStopMinor,
    decimal? BillableKilometers,
    int? SuccessfulStops,
    int? DistanceMinor,
    int? StopsMinor,
    bool DistanceCounted,
    bool StopsCounted,
    int TotalMinor);
