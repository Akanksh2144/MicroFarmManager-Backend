using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Infrastructure.Tenancy;

/// <summary>An active membership and the role and permission codes it grants.</summary>
public sealed record MembershipAccess(
    Guid MembershipId,
    IReadOnlySet<string> Roles,
    IReadOnlySet<string> Permissions);

/// <summary>
/// Membership facts the API must read from the database on every request:
/// the API connects as <c>mfm_api</c>, which bypasses RLS, so <c>has_permission</c>
/// never run and a token's <c>farm_id</c> claim can outlive the membership.
/// </summary>
public interface IMembershipDirectory
{
    /// <summary>
    /// The tenant for a token without a farm_id claim: the user's chosen
    /// active organization, otherwise their oldest active membership.
    /// </summary>
    Task<Guid?> FindActiveOrganizationAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>The caller's active membership in the organization, or null.</summary>
    Task<MembershipAccess?> GetAccessAsync(Guid userId, Guid organizationId, CancellationToken cancellationToken);

    void Invalidate(Guid userId, Guid organizationId);
}

public sealed class MembershipDirectory(
    NpgsqlDataSource dataSource,
    ILogger<MembershipDirectory> logger) : IMembershipDirectory
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<(Guid UserId, Guid OrganizationId), (MembershipAccess? Access, DateTimeOffset ExpiresAt)> _cache = new();

    public async Task<Guid?> FindActiveOrganizationAsync(Guid userId, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                select m.organization_id
                from public.organization_memberships m
                left join public.user_active_organizations a
                  on a.user_id = m.user_id and a.organization_id = m.organization_id
                where m.user_id = @user_id and m.status = 'active'
                order by (a.organization_id is not null) desc, m.created_at
                limit 1;
                """;
            command.Parameters.AddWithValue("user_id", NpgsqlDbType.Uuid, userId);
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is Guid orgId && orgId != Guid.Empty
                ? orgId
                : null;
        }
        catch (NpgsqlException exception)
        {
            logger.LogError(exception, "Tenant fallback lookup failed for user {UserId}.", userId);
            return null;
        }
    }

    public async Task<MembershipAccess?> GetAccessAsync(Guid userId, Guid organizationId, CancellationToken cancellationToken)
    {
        var key = (userId, organizationId);
        if (_cache.TryGetValue(key, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
        {
            return cached.Access;
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            select m.id,
                   coalesce(array_agg(distinct r.code) filter (where r.code is not null), '{}'),
                   coalesce(array_agg(distinct p.code) filter (where p.code is not null), '{}')
            from public.organization_memberships m
            left join public.membership_roles mr
              on mr.membership_id = m.id and mr.organization_id = m.organization_id
            left join public.roles r
              on r.id = mr.role_id and r.organization_id = m.organization_id and r.is_active
            left join public.role_permissions rp
              on rp.role_id = r.id and rp.organization_id = m.organization_id
            left join public.permissions p on p.id = rp.permission_id
            where m.organization_id = @org_id and m.user_id = @user_id and m.status = 'active'
            group by m.id;
            """;
        command.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, organizationId);
        command.Parameters.AddWithValue("user_id", NpgsqlDbType.Uuid, userId);

        MembershipAccess? access = null;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                access = new MembershipAccess(
                    reader.GetGuid(0),
                    new HashSet<string>(reader.GetFieldValue<string[]>(1), StringComparer.Ordinal),
                    new HashSet<string>(reader.GetFieldValue<string[]>(2), StringComparer.Ordinal));
            }
        }

        _cache[key] = (access, DateTimeOffset.UtcNow.Add(CacheLifetime));
        return access;
    }

    public void Invalidate(Guid userId, Guid organizationId) => _cache.TryRemove((userId, organizationId), out _);
}

/// <summary>Scoped per request; set by the tenant middleware.</summary>
public sealed class CallerAccess
{
    public Guid? UserId { get; set; }

    public MembershipAccess? Membership { get; set; }

    public bool HasAnyPermission(IEnumerable<string> codes) =>
        Membership is { } membership && codes.Any(membership.Permissions.Contains);
}
