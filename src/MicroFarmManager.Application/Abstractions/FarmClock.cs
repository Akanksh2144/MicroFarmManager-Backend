using NodaTime;
using NodaTime.TimeZones;

namespace MicroFarmManager.Application.Abstractions;

/// <summary>
/// Farm-local date/time conversions. Policy times (sow, harvest) and planning
/// dates are farm-wall values in the organization's IANA time zone; the
/// database stores UTC instants. Zones resolve against the bundled TZDB so
/// results do not depend on the host OS. Writes must reject unknown zones via
/// <see cref="IsValidZone"/>; on read, blank or unknown stored zones fall back
/// to UTC so a misconfigured timezone never breaks planning.
/// </summary>
public static class FarmClock
{
    private static readonly ZoneLocalMappingResolver GapForwardAmbiguousLater =
        Resolvers.CreateMappingResolver(Resolvers.ReturnLater, Resolvers.ReturnStartOfIntervalAfter);

    public static bool IsValidZone(string? timeZoneId) =>
        !string.IsNullOrWhiteSpace(timeZoneId)
        && DateTimeZoneProviders.Tzdb.GetZoneOrNull(timeZoneId.Trim()) is not null;

    public static DateTimeZone ResolveZone(string? timeZoneId) =>
        (string.IsNullOrWhiteSpace(timeZoneId) ? null : DateTimeZoneProviders.Tzdb.GetZoneOrNull(timeZoneId.Trim()))
        ?? DateTimeZone.Utc;

    public static DateOnly TodayInZone(string? timeZoneId, DateTimeOffset utcNow) =>
        DateInZone(utcNow, timeZoneId);

    public static DateOnly DateInZone(DateTimeOffset instant, string? timeZoneId) =>
        DateOnly.FromDateTime(LocalTimeInZone(instant, timeZoneId));

    public static DateTime LocalTimeInZone(DateTimeOffset instant, string? timeZoneId) =>
        Instant.FromDateTimeOffset(instant).InZone(ResolveZone(timeZoneId)).LocalDateTime.ToDateTimeUnspecified();

    public static DateTimeOffset ToUtc(DateOnly date, TimeOnly time, string? timeZoneId) =>
        ToUtc(new DateTime(date.Year, date.Month, date.Day, time.Hour, time.Minute, time.Second, DateTimeKind.Unspecified), timeZoneId);

    /// <summary>
    /// Wall times inside a DST gap move to the first instant after it; ambiguous
    /// wall times (clocks going back) resolve to the later occurrence.
    /// </summary>
    public static DateTimeOffset ToUtc(DateTime farmLocalTime, string? timeZoneId)
    {
        var local = LocalDateTime.FromDateTime(DateTime.SpecifyKind(farmLocalTime, DateTimeKind.Unspecified));
        return ResolveZone(timeZoneId).ResolveLocal(local, GapForwardAmbiguousLater).ToInstant().ToDateTimeOffset();
    }
}
