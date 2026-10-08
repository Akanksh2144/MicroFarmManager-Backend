using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>Farm-local "today" for endpoints, resolved at the facility or the organization.</summary>
public static class FarmCalendar
{
    public static bool IsKnownTimeZone(string? id) => FarmClock.IsValidZone(id);

    public static DateOnly Today(string? timeZoneId, DateTimeOffset? now = null) =>
        FarmClock.TodayInZone(timeZoneId, now ?? DateTimeOffset.UtcNow);

    /// <summary>Today at the facility when one is given, otherwise at the organization.</summary>
    public static async Task<DateOnly> TodayAsync(MicroFarmDbContext db, Guid? facilityId, CancellationToken cancellationToken)
    {
        var zones = await FarmTimeZones.LoadAsync(db, cancellationToken).ConfigureAwait(false);
        return Today(zones.For(facilityId));
    }
}
