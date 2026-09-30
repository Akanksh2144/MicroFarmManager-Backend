using MicroFarmManager.Api.Security;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MicroFarmManager.Api.Endpoints;

public sealed record FacilityCandidate(Guid Id, bool IsPrimary, DateTimeOffset CreatedAt);

/// <summary>
/// Resolves the facility for a new order, task or batch when the client sends
/// none: the primary facility, otherwise the oldest, limited to active
/// facilities the caller may access.
/// </summary>
public static class DefaultFacility
{
    public static Guid? Pick(IEnumerable<FacilityCandidate> activeFacilities, FacilityAccessScope scope) =>
        activeFacilities
            .Where(f => scope.Allows(f.Id))
            .OrderByDescending(f => f.IsPrimary)
            .ThenBy(f => f.CreatedAt)
            .Select(f => (Guid?)f.Id)
            .FirstOrDefault();

    public static async Task<(Guid FacilityId, IResult? Error)> ResolveAsync(
        MicroFarmDbContext db,
        FacilityAccessScope scope,
        Guid? requested,
        string field,
        CancellationToken cancellationToken)
    {
        if (requested is { } id && id != Guid.Empty)
        {
            if (!await db.Facilities.AsNoTracking().AnyAsync(f => f.Id == id && f.IsActive, cancellationToken).ConfigureAwait(false))
            {
                return (Guid.Empty, EndpointHelpers.Invalid(field, "Facility not found."));
            }

            return scope.Allows(id) ? (id, null) : (Guid.Empty, FacilityAccess.Denied());
        }

        var candidates = await db.Facilities
            .AsNoTracking()
            .Where(f => f.IsActive)
            .Select(f => new FacilityCandidate(f.Id, f.IsPrimary, f.CreatedAt))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return Pick(candidates, scope) is { } picked
            ? (picked, null)
            : (Guid.Empty, EndpointHelpers.Invalid(field, "There is no active facility you can access. Pass a facilityId."));
    }
}
