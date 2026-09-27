using MicroFarmManager.Application.Abstractions;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Infrastructure.Tenancy;

/// <summary>
/// Reads the user's explicit active-organization selection first, then falls
/// back to an active membership — mirroring how the custom access token hook
/// stamps the farm_id claim on the next token refresh.
/// </summary>
public sealed class TenantMembershipLookup(NpgsqlDataSource dataSource) : ITenantMembershipLookup
{
    public async Task<Guid?> FindActiveOrganizationIdAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select organization_id
            from public.user_active_organizations
            where user_id = @user_id
            union all
            select organization_id
            from public.organization_memberships
            where user_id = @user_id and status = 'active'
            limit 1;
            """;
        cmd.Parameters.AddWithValue("user_id", NpgsqlDbType.Uuid, userId);
        var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is Guid organizationId ? organizationId : null;
    }
}
