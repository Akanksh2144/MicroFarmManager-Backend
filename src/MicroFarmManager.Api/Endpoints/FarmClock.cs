using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using NodaTime;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Farm-local dates. Uses the bundled IANA database so time zones resolve the
/// same on every host, including Windows with invariant globalization.
/// </summary>
public static class FarmClock
{
    public static bool IsKnownTimeZone(string? id) =>
        !string.IsNullOrWhiteSpace(id) && DateTimeZoneProviders.Tzdb.GetZoneOrNull(id.Trim()) is not null;

    public static DateOnly Today(string? timeZoneId, DateTimeOffset? now = null)
    {
        var zone = (string.IsNullOrWhiteSpace(timeZoneId) ? null : DateTimeZoneProviders.Tzdb.GetZoneOrNull(timeZoneId.Trim()))
            ?? DateTimeZone.Utc;
        var local = Instant.FromDateTimeOffset(now ?? DateTimeOffset.UtcNow).InZone(zone).Date;
        return new DateOnly(local.Year, local.Month, local.Day);
    }

    /// <summary>Today at the facility when one is given, otherwise at the organization.</summary>
    public static async Task<DateOnly> TodayAsync(MicroFarmDbContext db, Guid? facilityId, CancellationToken cancellationToken)
    {
        string? zone = null;
        if (facilityId is { } id && id != Guid.Empty)
        {
            zone = await db.Facilities.AsNoTracking()
                .Where(f => f.Id == id)
                .Select(f => f.Timezone)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        zone ??= await db.Organizations.AsNoTracking()
            .Select(o => o.Timezone)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        return Today(zone);
    }
}
