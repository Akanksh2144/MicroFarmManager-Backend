using MicroFarmManager.Application.Abstractions;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Infrastructure.Tenancy;

/// <summary>
/// Reads the user's explicit active-organization selection first, then falls
/// back to an active membership — mirroring how the custom access token hook
/// stamps the farm_id claim on the next token refresh. The selection only
/// counts while the user still holds an active membership in that org.
/// </summary>
public sealed class TenantMembershipLookup(NpgsqlDataSource dataSource) : ITenantMembershipLookup
{
    public async Task<Guid?> FindActiveOrganizationIdAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select m.organization_id
            from public.organization_memberships m
            left join public.user_active_organizations uao
              on uao.user_id = m.user_id and uao.organization_id = m.organization_id
            where m.user_id = @user_id and m.status = 'active'
            order by (uao.organization_id is not null) desc, m.created_at, m.organization_id
            limit 1;
            """;
        cmd.Parameters.AddWithValue("user_id", NpgsqlDbType.Uuid, userId);
        var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is Guid organizationId ? organizationId : null;
    }
}
