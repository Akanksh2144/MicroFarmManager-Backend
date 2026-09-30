using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Tenancy;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Security;

/// <summary>The facilities a membership may work in: every facility, or only the listed ones.</summary>
public sealed record FacilityAccessScope(bool AllFacilities, Guid[] FacilityIds)
{
    public static readonly FacilityAccessScope Nothing = new(false, []);

    public static readonly FacilityAccessScope Everything = new(true, []);

    public bool Allows(Guid facilityId) => AllFacilities || Array.IndexOf(FacilityIds, facilityId) >= 0;

    /// <summary>Organization-wide rows (no facility) are visible to every member.</summary>
    public bool AllowsOptional(Guid? facilityId) => facilityId is not { } id || Allows(id);
}

/// <summary>
/// Mirrors public.has_facility_access: an active membership reaches every
/// facility when all_facilities_access is set, otherwise only the facilities
/// listed in facility_access. The API connects as a role that bypasses RLS,
/// so facility-bound reads and writes apply this scope themselves.
/// </summary>
public static class FacilityAccess
{
    private static readonly object CacheKey = new();

    public static async Task<FacilityAccessScope> GetScopeAsync(HttpContext http, CancellationToken cancellationToken)
    {
        if (http.Items.TryGetValue(CacheKey, out var cached) && cached is FacilityAccessScope cachedScope)
        {
            return cachedScope;
        }

        var caller = http.RequestServices.GetRequiredService<CallerAccess>();
        var tenant = http.RequestServices.GetRequiredService<ITenantContext>();
        var scope = caller.Membership is { } membership && tenant.HasFarm
            ? await LoadAsync(
                    http.RequestServices.GetRequiredService<NpgsqlDataSource>(),
                    tenant.FarmId.Value,
                    membership.MembershipId,
                    cancellationToken)
                .ConfigureAwait(false)
            : FacilityAccessScope.Nothing;

        http.Items[CacheKey] = scope;
        return scope;
    }

    public static async Task<FacilityAccessScope> LoadAsync(
        NpgsqlDataSource dataSource,
        Guid organizationId,
        Guid membershipId,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            select m.all_facilities_access,
                   coalesce(array_agg(fa.facility_id) filter (where fa.facility_id is not null), '{}')::uuid[]
            from public.organization_memberships m
            left join public.facility_access fa
              on fa.membership_id = m.id and fa.organization_id = m.organization_id
            where m.id = @membership_id and m.organization_id = @org_id and m.status = 'active'
            group by m.id;
            """;
        command.Parameters.AddWithValue("membership_id", NpgsqlDbType.Uuid, membershipId);
        command.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, organizationId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return FacilityAccessScope.Nothing;
        }

        return reader.GetBoolean(0)
            ? FacilityAccessScope.Everything
            : new FacilityAccessScope(false, reader.GetFieldValue<Guid[]>(1));
    }

    public static IResult Denied() => Results.Problem(
        title: "Forbidden",
        detail: "You do not have access to this facility.",
        statusCode: StatusCodes.Status403Forbidden);
}
