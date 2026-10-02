using System.Security.Claims;
using MicroFarmManager.Api.Calendar;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Each member's private calendar link. Turning it on (or resetting it) returns the
/// URL once; only its hash is kept, so a lost link is reset rather than shown again.
/// The feed itself is served at /calendar/{token}.ics.
/// </summary>
public static class CalendarFeedEndpoints
{
    public sealed record FeedResponse(
        bool Enabled,
        string? Prefix,
        DateTimeOffset? CreatedAt,
        DateTimeOffset? LastFetchedAt,
        IReadOnlyList<string> Includes);

    public sealed record CreatedFeedResponse(FeedResponse Feed, string Url);

    public static IEndpointRouteBuilder MapCalendarFeedEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/calendar-feed").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", async (
            ClaimsPrincipal user,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] FarmCalendarFeed feed,
            CancellationToken cancellationToken) =>
        {
            if (OrganizationAuthorization.CallerId(user) is not { } userId)
            {
                return Results.Unauthorized();
            }

            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            var includes = (await feed.SectionsAsync(cancellationToken)).Names;
            return Results.Ok(await LoadAsync(conn, tenant.FarmId.Value, userId, includes, cancellationToken));
        });

        group.MapPost("/", async (
            ClaimsPrincipal user,
            HttpContext http,
            [FromServices] IConfiguration configuration,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] FarmCalendarFeed feed,
            CancellationToken cancellationToken) =>
        {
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
                    for update
                    """;
                member.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, orgId);
                member.Parameters.AddWithValue("user", NpgsqlDbType.Uuid, userId);
                membershipId = await member.ExecuteScalarAsync(cancellationToken) as Guid?;
            }

            if (membershipId is null)
            {
                return PermissionAuthorizationExtensions.NotAMember();
            }

            var secret = CalendarFeeds.Generate();
            await using (var replace = conn.CreateCommand())
            {
                replace.Transaction = tx;
                replace.CommandText = """
                    update public.calendar_feeds set revoked_at = now()
                    where membership_id = @membership and organization_id = @org and revoked_at is null;
                    insert into public.calendar_feeds (organization_id, membership_id, token_hash, prefix)
                    values (@org, @membership, @hash, @prefix);
                    """;
                replace.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, orgId);
                replace.Parameters.AddWithValue("membership", NpgsqlDbType.Uuid, membershipId.Value);
                replace.Parameters.AddWithValue("hash", NpgsqlDbType.Bytea, CalendarFeeds.Hash(secret));
                replace.Parameters.AddWithValue("prefix", NpgsqlDbType.Varchar, CalendarFeeds.DisplayPrefix(secret));
                await replace.ExecuteNonQueryAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);
            var includes = (await feed.SectionsAsync(cancellationToken)).Names;
            var url = $"{StorefrontImportEndpoints.PublicBaseUrl(http, configuration)}{CalendarFeeds.Path}/{secret}{CalendarFeeds.Extension}";
            return Results.Ok(new CreatedFeedResponse(await LoadAsync(conn, orgId, userId, includes, cancellationToken), url));
        });

        group.MapDelete("/", async (
            ClaimsPrincipal user,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            CancellationToken cancellationToken) =>
        {
            if (OrganizationAuthorization.CallerId(user) is not { } userId)
            {
                return Results.Unauthorized();
            }

            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                update public.calendar_feeds f set revoked_at = now()
                from public.organization_memberships m
                where m.id = f.membership_id and m.organization_id = f.organization_id
                  and f.organization_id = @org and m.user_id = @user and f.revoked_at is null
                """;
            cmd.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, tenant.FarmId.Value);
            cmd.Parameters.AddWithValue("user", NpgsqlDbType.Uuid, userId);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            return Results.NoContent();
        });

        app.MapGet($"{CalendarFeeds.Path}/{{file}}", async (
            ClaimsPrincipal user,
            HttpContext http,
            [FromServices] FarmCalendarFeed feed,
            CancellationToken cancellationToken) =>
        {
            if (OrganizationAuthorization.CallerId(user) is not { } userId)
            {
                return Results.NotFound();
            }

            var ics = await feed.BuildAsync(userId, cancellationToken);
            http.Response.Headers.CacheControl = "private, max-age=900";
            http.Response.Headers.ContentDisposition = "inline; filename=\"microfarm.ics\"";
            return Results.Text(ics, "text/calendar; charset=utf-8");
        })
            .RequireAuthorization(CalendarFeeds.Policy)
            .ExcludeFromDescription();

        return app;
    }

    private static async Task<FeedResponse> LoadAsync(
        NpgsqlConnection conn, Guid orgId, Guid userId, IReadOnlyList<string> includes, CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select f.prefix, f.created_at, f.last_fetched_at
            from public.calendar_feeds f
            join public.organization_memberships m on m.id = f.membership_id and m.organization_id = f.organization_id
            where f.organization_id = @org and m.user_id = @user and f.revoked_at is null
            """;
        cmd.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, orgId);
        cmd.Parameters.AddWithValue("user", NpgsqlDbType.Uuid, userId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new FeedResponse(
                true,
                reader.GetString(0),
                reader.GetFieldValue<DateTimeOffset>(1),
                reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2),
                includes)
            : new FeedResponse(false, null, null, null, includes);
    }
}
