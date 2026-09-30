namespace MicroFarmManager.Application.Abstractions;

/// <summary>
/// Farm-local date/time conversions. Policy times (sow, harvest) and planning
/// dates are farm-wall values in the organization's IANA time zone; the
/// database stores UTC instants. Unknown or blank zones fall back to UTC so a
/// misconfigured timezone never breaks planning.
/// </summary>
public static class FarmClock
{
    public static DateOnly TodayInZone(string? timeZoneId, DateTimeOffset utcNow) =>
        DateInZone(utcNow, timeZoneId);

    public static DateOnly DateInZone(DateTimeOffset instant, string? timeZoneId) =>
        DateOnly.FromDateTime(LocalTimeInZone(instant, timeZoneId));

    public static DateTime LocalTimeInZone(DateTimeOffset instant, string? timeZoneId) =>
        TimeZoneInfo.ConvertTime(instant, FindZone(timeZoneId)).DateTime;

    public static DateTimeOffset ToUtc(DateOnly date, TimeOnly time, string? timeZoneId) =>
        ToUtc(new DateTime(date.Year, date.Month, date.Day, time.Hour, time.Minute, time.Second, DateTimeKind.Unspecified), timeZoneId);

    public static DateTimeOffset ToUtc(DateTime farmLocalTime, string? timeZoneId)
    {
        var zone = FindZone(timeZoneId);
        var local = DateTime.SpecifyKind(farmLocalTime, DateTimeKind.Unspecified);

        // Nudge forward out of DST gaps (at most a couple of hours wide).
        var guard = 0;
        while (zone.IsInvalidTime(local) && guard < 16)
        {
            local = local.AddMinutes(15);
            guard++;
        }

        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, zone), TimeSpan.Zero);
    }

    private static TimeZoneInfo FindZone(string? timeZoneId)
    {
        if (string.IsNullOrWhiteSpace(timeZoneId))
        {
            return TimeZoneInfo.Utc;
        }

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId.Trim());
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException || ex is InvalidTimeZoneException)
        {
            return TimeZoneInfo.Utc;
        }
    }
}
