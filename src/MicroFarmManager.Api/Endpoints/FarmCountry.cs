using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// The country a farm sells in when a customer or order doesn't say: the given facility's,
/// else the primary facility's, else the oldest active one's. "US" only for a farm with no facility.
/// </summary>
public static class FarmCountry
{
    public const string Fallback = "US";

    public static async Task<string> DefaultAsync(MicroFarmDbContext db, Guid? facilityId, CancellationToken cancellationToken)
    {
        var countries = await db.Facilities.AsNoTracking()
            .Where(f => f.IsActive)
            .OrderByDescending(f => f.Id == facilityId)
            .ThenByDescending(f => f.IsPrimary)
            .ThenBy(f => f.CreatedAt)
            .Select(f => f.Country)
            .Take(3)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return Pick(countries);
    }

    /// <summary>The first well-formed two-letter code, upper-cased.</summary>
    public static string Pick(IEnumerable<string?> candidates) =>
        candidates
            .Select(c => c?.Trim().ToUpperInvariant())
            .FirstOrDefault(c => c is { Length: 2 } && c.All(char.IsAsciiLetterUpper))
        ?? Fallback;
}
