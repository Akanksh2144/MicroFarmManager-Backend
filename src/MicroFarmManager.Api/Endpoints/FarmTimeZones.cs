using System.Runtime.CompilerServices;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// The organization's IANA time zone and each facility's, read in one query and kept for
/// the lifetime of the DbContext (one request), so a handler that needs several zones
/// pays a single database round trip. Null or unknown zones read as UTC in FarmClock.
/// </summary>
public sealed class FarmTimeZones
{
    // A zone changed later in the same request is not seen; no handler reads a zone after changing one.
    private static readonly ConditionalWeakTable<MicroFarmDbContext, FarmTimeZones> Loaded = new();

    private readonly IReadOnlyDictionary<Guid, string> _byFacility;

    private FarmTimeZones(string? organization, IReadOnlyDictionary<Guid, string> byFacility)
    {
        Organization = organization;
        _byFacility = byFacility;
    }

    public string? Organization { get; }

    /// <summary>The facility's zone when it has one, otherwise the organization's.</summary>
    public string? For(Guid? facilityId) =>
        facilityId is { } id && _byFacility.TryGetValue(id, out var zone) && !string.IsNullOrWhiteSpace(zone)
            ? zone
            : Organization;

    public static async Task<FarmTimeZones> LoadAsync(MicroFarmDbContext db, CancellationToken cancellationToken)
    {
        if (Loaded.TryGetValue(db, out var cached))
        {
            return cached;
        }

        var row = await db.Organizations.AsNoTracking()
            .Select(o => new
            {
                o.Timezone,
                Facilities = db.Facilities.Select(f => new { f.Id, f.Timezone }).ToList(),
            })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        var zones = new FarmTimeZones(
            row?.Timezone,
            row?.Facilities.ToDictionary(f => f.Id, f => f.Timezone) ?? []);
        Loaded.AddOrUpdate(db, zones);
        return zones;
    }
}
