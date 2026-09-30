using MicroFarmManager.Application.Abstractions;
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
/// Mirrors public.has_facility_access for facility-bound reads and writes: the
/// API connects as a role that bypasses RLS, so it applies the caller's scope
/// itself. The grants come from <see cref="IPermissionChecker"/>, which loads
/// them once per request.
/// </summary>
public static class FacilityAccess
{
    public static Task<FacilityAccessScope> GetScopeAsync(HttpContext http, CancellationToken cancellationToken) =>
        GetScopeAsync(http.RequestServices.GetRequiredService<IPermissionChecker>(), cancellationToken);

    public static async Task<FacilityAccessScope> GetScopeAsync(IPermissionChecker permissions, CancellationToken cancellationToken)
    {
        var grant = await permissions.GetFacilityGrantAsync(cancellationToken).ConfigureAwait(false);
        return grant.AllFacilities
            ? FacilityAccessScope.Everything
            : new FacilityAccessScope(false, grant.FacilityIds.ToArray());
    }

    /// <summary>True when the user holds an active membership in the organization (task assignees, drivers).</summary>
    public static async Task<bool> IsActiveMemberAsync(
        NpgsqlDataSource dataSource,
        Guid userId,
        Guid organizationId,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            select exists (
                select 1 from public.organization_memberships
                where organization_id = @org_id and user_id = @user_id and status = 'active');
            """);
        command.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, organizationId);
        command.Parameters.AddWithValue("user_id", NpgsqlDbType.Uuid, userId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    public static IResult Denied() => PermissionAuthorizationExtensions.FacilityAccessDenied();
}
