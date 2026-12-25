using MicroFarmManager.Application.Abstractions;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Infrastructure.Security;

/// <summary>
/// SQL implementation of <see cref="IPermissionChecker"/>. Replicates the
/// has_permission() and has_facility_access() database functions (permissions
/// come from private.membership_permission_codes: roles + grants - denies) with an
/// explicit membership instead of auth.uid(): the membership_id claim is used
/// when present (verified active, owned by the sub claim's user and belonging
/// to the current tenant inside the query), otherwise the caller's active membership in the tenant is
/// resolved from the sub claim. The caller's grants are loaded once per
/// (scoped) instance — one catalog read per request at most.
/// </summary>
public sealed class SqlPermissionChecker(
    NpgsqlDataSource dataSource,
    ITenantContext tenantContext,
    ICallerContext callerContext) : IPermissionChecker
{
    private CallerGrants? _grants;

    public async Task<bool> IsActiveMemberAsync(CancellationToken cancellationToken = default)
    {
        var grants = await GetGrantsAsync(cancellationToken).ConfigureAwait(false);
        return grants.IsActiveMember;
    }

    /// <summary>Drops the cached grants so a long-lived request (the realtime stream) sees membership changes.</summary>
    public void Invalidate() => _grants = null;

    public async Task<bool> HasPermissionAsync(string permissionCode, CancellationToken cancellationToken = default)
    {
        var grants = await GetGrantsAsync(cancellationToken).ConfigureAwait(false);
        return grants.PermissionCodes.Contains(permissionCode);
    }

    public async Task<bool> HasAnyPermissionAsync(IReadOnlyCollection<string> permissionCodes, CancellationToken cancellationToken = default)
    {
        if (permissionCodes.Count == 0)
        {
            return false;
        }

        var grants = await GetGrantsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var code in permissionCodes)
        {
            if (grants.PermissionCodes.Contains(code))
            {
                return true;
            }
        }

        return false;
    }

    public async Task<bool> HasFacilityAccessAsync(Guid facilityId, CancellationToken cancellationToken = default)
    {
        if (facilityId == Guid.Empty)
        {
            return false;
        }

        var grants = await GetGrantsAsync(cancellationToken).ConfigureAwait(false);
        return grants.IsActiveMember && (grants.AllFacilitiesAccess || grants.FacilityIds.Contains(facilityId));
    }

    public async Task<bool> HasRoleAsync(string roleCode, CancellationToken cancellationToken = default)
    {
        var grants = await GetGrantsAsync(cancellationToken).ConfigureAwait(false);
        return grants.RoleCodes.Contains(roleCode);
    }

    public async Task<bool> IsModuleEnabledAsync(string moduleCode, CancellationToken cancellationToken = default)
    {
        var grants = await GetGrantsAsync(cancellationToken).ConfigureAwait(false);
        return grants.ModuleCodes.Contains(moduleCode);
    }

    public async Task<FacilityGrant> GetFacilityGrantAsync(CancellationToken cancellationToken = default)
    {
        var grants = await GetGrantsAsync(cancellationToken).ConfigureAwait(false);
        if (!grants.IsActiveMember)
        {
            return FacilityGrant.None;
        }

        return new FacilityGrant(grants.AllFacilitiesAccess, grants.FacilityIds);
    }

    private async Task<CallerGrants> GetGrantsAsync(CancellationToken cancellationToken)
    {
        if (_grants is not null)
        {
            return _grants;
        }

        if (!tenantContext.HasFarm)
        {
            return _grants = CallerGrants.None;
        }

        var farmId = tenantContext.FarmId.Value;

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            with caller_membership as (
                select m.id, m.organization_id, m.all_facilities_access
                from public.organization_memberships m
                where m.status = 'active'
                  and m.organization_id = @org_id
                  -- A membership claim never selects another user's membership.
                  and (@user_id is null or m.user_id = @user_id)
                  and (@user_id is not null or m.id = @membership_id)
                -- Prefer the claimed membership; fall back to the user
                -- resolution when the claim is stale relative to farm_id.
                order by (m.id = @membership_id) desc
                limit 1
            ),
            caller_roles as (
                select r.id, r.code
                from caller_membership cm
                join public.membership_roles mr
                  on mr.membership_id = cm.id and mr.organization_id = cm.organization_id
                join public.roles r
                  on r.id = mr.role_id and r.organization_id = cm.organization_id and r.is_active = true
            )
            select
                cm.all_facilities_access,
                array(
                    select code::text from private.membership_permission_codes(cm.id) as code
                ) as permission_codes,
                array(select distinct cr.code::text from caller_roles cr) as role_codes,
                array(
                    select fa.facility_id
                    from public.facility_access fa
                    where fa.membership_id = cm.id and fa.organization_id = cm.organization_id
                ) as facility_ids,
                array(
                    select code from private.organization_module_codes(cm.organization_id) as code
                ) as module_codes
            from caller_membership cm;
            """;
        cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, farmId);
        cmd.Parameters.Add(new NpgsqlParameter<Guid?>("membership_id", NpgsqlDbType.Uuid) { TypedValue = callerContext.MembershipId });
        cmd.Parameters.Add(new NpgsqlParameter<Guid?>("user_id", NpgsqlDbType.Uuid) { TypedValue = callerContext.UserId });

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return _grants = CallerGrants.None;
        }

        return _grants = new CallerGrants(
            IsActiveMember: true,
            AllFacilitiesAccess: reader.GetBoolean(0),
            PermissionCodes: new HashSet<string>(reader.GetFieldValue<string[]>(1), StringComparer.Ordinal),
            RoleCodes: new HashSet<string>(reader.GetFieldValue<string[]>(2), StringComparer.Ordinal),
            FacilityIds: new HashSet<Guid>(reader.GetFieldValue<Guid[]>(3)),
            ModuleCodes: new HashSet<string>(reader.GetFieldValue<string[]>(4), StringComparer.Ordinal));
    }

    private sealed record CallerGrants(
        bool IsActiveMember,
        bool AllFacilitiesAccess,
        HashSet<string> PermissionCodes,
        HashSet<string> RoleCodes,
        HashSet<Guid> FacilityIds,
        HashSet<string> ModuleCodes)
    {
        public static CallerGrants None { get; } = new(false, false, new(StringComparer.Ordinal), new(StringComparer.Ordinal), [], new(StringComparer.Ordinal));
    }
}
