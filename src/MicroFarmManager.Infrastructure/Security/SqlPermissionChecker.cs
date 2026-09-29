using MicroFarmManager.Application.Abstractions;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Infrastructure.Security;

/// <summary>
/// SQL implementation of <see cref="IPermissionChecker"/>. Replicates the
/// has_permission() database function with an explicit membership instead of
/// auth.uid(): the membership_id claim is used when present (verified active
/// and belonging to the current tenant inside the query), otherwise the
/// caller's active membership in the tenant is resolved from the sub claim.
/// Results are cached for the lifetime of the (scoped) instance — one
/// permission catalog read per request at most.
/// </summary>
public sealed class SqlPermissionChecker(
    NpgsqlDataSource dataSource,
    ITenantContext tenantContext,
    ICallerContext callerContext) : IPermissionChecker
{
    private HashSet<string>? _grantedCodes;

    public async Task<bool> HasPermissionAsync(string permissionCode, CancellationToken cancellationToken = default)
    {
        var granted = await GetGrantedCodesAsync(cancellationToken).ConfigureAwait(false);
        return granted.Contains(permissionCode);
    }

    public async Task<bool> HasAnyPermissionAsync(IReadOnlyCollection<string> permissionCodes, CancellationToken cancellationToken = default)
    {
        if (permissionCodes.Count == 0)
        {
            return false;
        }

        var granted = await GetGrantedCodesAsync(cancellationToken).ConfigureAwait(false);
        foreach (var code in permissionCodes)
        {
            if (granted.Contains(code))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<HashSet<string>> GetGrantedCodesAsync(CancellationToken cancellationToken)
    {
        if (_grantedCodes is not null)
        {
            return _grantedCodes;
        }

        if (!tenantContext.HasFarm)
        {
            return _grantedCodes = new HashSet<string>(StringComparer.Ordinal);
        }

        var farmId = tenantContext.FarmId.Value;

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            with caller_membership as (
                select m.id, m.organization_id
                from public.organization_memberships m
                where m.status = 'active'
                  and m.organization_id = @org_id
                  and (
                        (@membership_id is not null and m.id = @membership_id)
                     or (@user_id is not null and m.user_id = @user_id)
                  )
                -- Prefer the claimed membership; fall back to the user
                -- resolution when the claim is stale relative to farm_id.
                order by (m.id = @membership_id) desc
                limit 1
            )
            select p.code
            from caller_membership cm
            join public.membership_roles mr
              on mr.membership_id = cm.id and mr.organization_id = cm.organization_id
            join public.roles r
              on r.id = mr.role_id and r.organization_id = cm.organization_id and r.is_active = true
            join public.role_permissions rp
              on rp.role_id = r.id and rp.organization_id = cm.organization_id
            join public.permissions p on p.id = rp.permission_id;
            """;
        cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, farmId);
        cmd.Parameters.Add(new NpgsqlParameter<Guid?>("membership_id", NpgsqlDbType.Uuid) { TypedValue = callerContext.MembershipId });
        cmd.Parameters.Add(new NpgsqlParameter<Guid?>("user_id", NpgsqlDbType.Uuid) { TypedValue = callerContext.UserId });

        var granted = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            granted.Add(reader.GetString(0));
        }

        return _grantedCodes = granted;
    }
}
