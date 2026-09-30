using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>Farm-local "today" for endpoints, resolved at the facility or the organization.</summary>
public static class FarmCalendar
{
    public static bool IsKnownTimeZone(string? id) =>
        !string.IsNullOrWhiteSpace(id) && TimeZoneInfo.TryFindSystemTimeZoneById(id.Trim(), out _);

    public static DateOnly Today(string? timeZoneId, DateTimeOffset? now = null) =>
        FarmClock.TodayInZone(timeZoneId, now ?? DateTimeOffset.UtcNow);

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

        if (string.IsNullOrWhiteSpace(zone))
        {
            zone = await db.Organizations.AsNoTracking()
                .Select(o => o.Timezone)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        return Today(zone);
    }
}
