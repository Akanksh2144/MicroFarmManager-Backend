using System.Security.Claims;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Security;

/// <summary>
/// Role checks for the caller in the current tenant. The API connects as a
/// privileged database role, so the schema's guard triggers do not run for
/// API writes; these checks are the enforcement point. Roles are read from
/// the database rather than the token so a demotion takes effect immediately.
/// </summary>
public static class OrganizationAuthorization
{
    public static readonly string[] AdminRoles = ["owner", "manager"];

    public static Guid? CallerId(ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirstValue("sub"), out var id) && id != Guid.Empty ? id : null;

    public static async Task<HashSet<string>> GetCallerRolesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        Guid organizationId,
        Guid userId,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            select r.code::text
            from public.organization_memberships m
            join public.membership_roles mr on mr.membership_id = m.id and mr.organization_id = m.organization_id
            join public.roles r on r.id = mr.role_id and r.organization_id = mr.organization_id
            where m.organization_id = @org_id
              and m.user_id = @user_id
              and m.status = 'active'
              and r.is_active;
            """;
        cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, organizationId);
        cmd.Parameters.AddWithValue("user_id", NpgsqlDbType.Uuid, userId);

        var roles = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            roles.Add(reader.GetString(0));
        }

        return roles;
    }

    public static async Task<bool> CallerHasAnyRoleAsync(
        NpgsqlDataSource dataSource,
        Guid organizationId,
        ClaimsPrincipal user,
        IReadOnlyCollection<string> roles,
        CancellationToken cancellationToken)
    {
        if (CallerId(user) is not { } userId || organizationId == Guid.Empty)
        {
            return false;
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var callerRoles = await GetCallerRolesAsync(connection, null, organizationId, userId, cancellationToken)
            .ConfigureAwait(false);
        return callerRoles.Overlaps(roles);
    }

    public static IResult Forbidden(string detail) => Results.Problem(
        title: "Insufficient role",
        detail: detail,
        statusCode: StatusCodes.Status403Forbidden);
}
