using System.Security.Claims;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Read-only access tokens for AI assistants (MCP clients such as Cursor or Claude
/// Desktop). Owners and managers create them; the token itself is shown once and only
/// its hash is kept. A token acts as its creator, so it reads what their role can.
/// </summary>
public static class McpTokenEndpoints
{
    public static readonly int[] ExpiryDays = [30, 90, 365];
    private const int MaxActiveTokens = 20;

    /// <param name="Name">What the farm calls it, e.g. "Claude on my laptop".</param>
    /// <param name="ExpiresInDays">30, 90 or 365; null for a token that lasts until it is revoked.</param>
    public sealed record CreateRequest(string? Name, int? ExpiresInDays);

    public sealed record TokenResponse(
        Guid Id,
        string Name,
        string Prefix,
        IReadOnlyList<string> Scopes,
        string? CreatedBy,
        DateTimeOffset CreatedAt,
        DateTimeOffset? ExpiresAt,
        DateTimeOffset? LastUsedAt,
        DateTimeOffset? RevokedAt,
        string Status);

    public sealed record CreatedTokenResponse(TokenResponse Token, string Secret);

    public static IEndpointRouteBuilder MapMcpTokenEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/mcp-tokens").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", async (
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            CancellationToken cancellationToken) =>
        {
            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            return Results.Ok(await LoadAsync(conn, tenant.FarmId.Value, null, cancellationToken));
        }).RequirePermission("organization:manage");

        group.MapPost("/", async (
            [FromBody] CreateRequest request,
            ClaimsPrincipal user,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            CancellationToken cancellationToken) =>
        {
            var name = EndpointHelpers.TrimOrNull(request.Name);
            if (name is null || name.Length > 80)
            {
                return EndpointHelpers.Invalid("name", "Name the token in 1 to 80 characters, e.g. \"Claude on my laptop\".");
            }

            if (request.ExpiresInDays is { } days && !ExpiryDays.Contains(days))
            {
                return EndpointHelpers.Invalid("expiresInDays", "Expiry must be 30, 90 or 365 days, or none.");
            }

            if (OrganizationAuthorization.CallerId(user) is not { } userId)
            {
                return Results.Unauthorized();
            }

            var orgId = tenant.FarmId.Value;
            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var tx = await conn.BeginTransactionAsync(cancellationToken);

            Guid? membershipId;
            await using (var member = conn.CreateCommand())
            {
                member.Transaction = tx;
                member.CommandText = """
                    select id from public.organization_memberships
                    where organization_id = @org and user_id = @user and status = 'active'
                    """;
                member.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, orgId);
                member.Parameters.AddWithValue("user", NpgsqlDbType.Uuid, userId);
                membershipId = await member.ExecuteScalarAsync(cancellationToken) as Guid?;
            }

            if (membershipId is null)
            {
                return PermissionAuthorizationExtensions.NotAMember();
            }

            await using (var count = conn.CreateCommand())
            {
                count.Transaction = tx;
                count.CommandText = """
                    select count(*) from public.mcp_tokens
                    where organization_id = @org and revoked_at is null and (expires_at is null or expires_at > now())
                    """;
                count.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, orgId);
                if ((long)(await count.ExecuteScalarAsync(cancellationToken))! >= MaxActiveTokens)
                {
                    return Results.Problem(
                        $"This farm already has {MaxActiveTokens} active tokens. Revoke one you no longer use first.",
                        statusCode: StatusCodes.Status409Conflict,
                        title: "Too many tokens");
                }
            }

            var secret = McpTokens.Generate();
            var id = Guid.NewGuid();
            await using (var insert = conn.CreateCommand())
            {
                insert.Transaction = tx;
                insert.CommandText = """
                    insert into public.mcp_tokens (id, organization_id, membership_id, name, token_hash, prefix, created_by, expires_at)
                    values (@id, @org, @membership, @name, @hash, @prefix, @user,
                            case when @days::int is null then null else now() + make_interval(days => @days::int) end)
                    """;
                insert.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, id);
                insert.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, orgId);
                insert.Parameters.AddWithValue("membership", NpgsqlDbType.Uuid, membershipId.Value);
                insert.Parameters.AddWithValue("name", NpgsqlDbType.Varchar, name);
                insert.Parameters.AddWithValue("hash", NpgsqlDbType.Bytea, McpTokens.Hash(secret));
                insert.Parameters.AddWithValue("prefix", NpgsqlDbType.Varchar, McpTokens.DisplayPrefix(secret));
                insert.Parameters.AddWithValue("user", NpgsqlDbType.Uuid, userId);
                insert.Parameters.AddWithValue("days", NpgsqlDbType.Integer, (object?)request.ExpiresInDays ?? DBNull.Value);
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);
            var token = (await LoadAsync(conn, orgId, id, cancellationToken)).Single();
            return Results.Created($"/api/v1/mcp-tokens/{id}", new CreatedTokenResponse(token, secret));
        }).RequirePermission("organization:manage");

        group.MapDelete("/{id:guid}", async (
            Guid id,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            CancellationToken cancellationToken) =>
        {
            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                update public.mcp_tokens set revoked_at = coalesce(revoked_at, now())
                where id = @id and organization_id = @org
                """;
            cmd.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, id);
            cmd.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, tenant.FarmId.Value);
            return await cmd.ExecuteNonQueryAsync(cancellationToken) == 0
                ? Results.Problem("Token not found.", statusCode: StatusCodes.Status404NotFound, title: "Not found")
                : Results.NoContent();
        }).RequirePermission("organization:manage");

        return app;
    }

    private static async Task<List<TokenResponse>> LoadAsync(NpgsqlConnection conn, Guid orgId, Guid? id, CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select t.id, t.name, t.prefix, t.scopes, coalesce(m.display_name, m.invited_email),
                   t.created_at, t.expires_at, t.last_used_at, t.revoked_at,
                   case when t.revoked_at is not null then 'revoked'
                        when t.expires_at is not null and t.expires_at <= now() then 'expired'
                        when m.status <> 'active' then 'inactive'
                        else 'active' end
            from public.mcp_tokens t
            join public.organization_memberships m on m.id = t.membership_id and m.organization_id = t.organization_id
            where t.organization_id = @org and (@id::uuid is null or t.id = @id::uuid)
            order by t.revoked_at is not null, t.created_at desc
            limit 100
            """;
        cmd.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, orgId);
        cmd.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, (object?)id ?? DBNull.Value);
        var tokens = new List<TokenResponse>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            tokens.Add(new TokenResponse(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetFieldValue<string[]>(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetFieldValue<DateTimeOffset>(5),
                reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
                reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7),
                reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8),
                reader.GetString(9)));
        }

        return tokens;
    }
}
