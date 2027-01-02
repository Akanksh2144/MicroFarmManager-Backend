using System.Security.Claims;
using MicroFarmManager.Api.Security;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Joining a brand's team with a private link. Opening the link changes nothing, because
/// WhatsApp opens links to draw a preview: only pressing Join uses it up. The code goes in the
/// body, never the address, so it stays out of logs.
/// </summary>
public static class TeamJoinEndpoints
{
    public const string Path = "/api/v1/team-invites";

    public static IEndpointRouteBuilder MapTeamJoinEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost($"{Path}/open", OpenAsync).AllowAnonymous()
            .WithName("OpenTeamInvite")
            .Produces<TeamInviteResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        app.MapPost($"{Path}/join", JoinAsync).RequireAuthorization()
            .WithName("JoinTeam")
            .Produces<JoinedTeamResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        return app;
    }

    private sealed record Invite(
        Guid Id, Guid OrganizationId, Guid? MembershipId, DateTimeOffset EndsAt, string State,
        string BrandName, string? LogoUrl, string? PersonName, string? InvitedBy, string[] Roles);

    private static async Task<Invite?> FindAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string? code, bool forUpdate, CancellationToken cancellationToken)
    {
        if (!TeamInvites.IsWellFormed(code))
        {
            return null;
        }

        await using var find = EndpointHelpers.Sql(conn, tx, $"""
            select i.id, i.organization_id, i.membership_id, i.ends_at, i.used_at, i.cancelled_at, o.name, o.logo_url,
                   coalesce(nullif(btrim(m.display_name), ''), split_part(m.invited_email, '@', 1)),
                   (select coalesce(nullif(btrim(maker.display_name), ''), split_part(maker.invited_email, '@', 1))
                    from public.organization_memberships maker
                    where maker.organization_id = i.organization_id and maker.user_id = i.made_by),
                   array(select r.name
                         from public.membership_roles mr
                         join public.roles r on r.id = mr.role_id and r.is_active
                         where mr.membership_id = i.membership_id and mr.organization_id = i.organization_id
                         order by r.is_system desc, r.name)
            from public.team_invites i
            join public.organizations o on o.id = i.organization_id
            left join public.organization_memberships m on m.id = i.membership_id and m.organization_id = i.organization_id
            where i.code_hash = @hash
            {(forUpdate ? "for update of i" : "")};
            """);
        find.Parameters.AddTyped("hash", NpgsqlDbType.Bytea, TeamInvites.Hash(code!));
        await using var reader = await find.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var membershipId = reader.IsDBNull(2) ? (Guid?)null : reader.GetGuid(2);
        var endsAt = reader.GetFieldValue<DateTimeOffset>(3);
        return new Invite(
            reader.GetGuid(0),
            reader.GetGuid(1),
            membershipId,
            endsAt,
            TeamInviteStates.Of(
                endsAt,
                reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4),
                reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5),
                membershipId is not null,
                DateTimeOffset.UtcNow),
            reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetString(9),
            reader.GetFieldValue<string[]>(10));
    }

    /// <summary>What the link is for, or why it doesn't work, and whether whoever opened it is already in the team.</summary>
    private static async Task<IResult> OpenAsync(
        TeamCodeRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if (await FindAsync(conn, tx, request.Code, forUpdate: false, cancellationToken) is not { } invite)
        {
            return Unknown();
        }

        var mine = OrganizationAuthorization.CallerId(user) is { } userId
            ? await MineAsync(conn, tx, invite.OrganizationId, userId, cancellationToken)
            : null;
        var isOpen = invite.State == TeamInviteStates.Open;
        return Results.Ok(new TeamInviteResponse(
            invite.State,
            invite.BrandName,
            invite.LogoUrl,
            invite.InvitedBy,
            isOpen ? invite.PersonName : null,
            isOpen ? invite.Roles : [],
            mine?.Status switch
            {
                "active" => "in",
                "suspended" => "paused",
                _ => "out",
            }));
    }

    private static Task<IResult> JoinAsync(
        TeamCodeRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Task.FromResult(Results.Unauthorized());
        }

        return EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (conn, tx) =>
        {
            // Two people with the same link: the second waits here, then finds it used.
            if (await FindAsync(conn, tx, request.Code, forUpdate: true, cancellationToken) is not { } invite)
            {
                return Unknown();
            }

            // Checked first, so someone who opens a friend's link doesn't use it up.
            var mine = await MineAsync(conn, tx, invite.OrganizationId, userId, cancellationToken);
            if (mine is { Status: "active" })
            {
                return Refused("already_in", "You're already in this team.");
            }

            if (mine is { Status: "suspended" })
            {
                return Refused("paused", "Your access is paused. Ask an owner to bring you back.");
            }

            if (invite is not { State: TeamInviteStates.Open, MembershipId: { } invitedId })
            {
                return Refused(invite.State, invite.State switch
                {
                    TeamInviteStates.Used => "This link was already used.",
                    TeamInviteStates.Ended => "This link is too old. Ask for a new one.",
                    _ => "This invite was cancelled.",
                });
            }

            // Someone who left before comes back to their old record, so their past stays in one place.
            var membershipId = mine?.Id ?? invitedId;
            await using (var join = EndpointHelpers.Sql(conn, tx, mine is null
                ? """
                  update public.organization_memberships
                  set user_id = @user_id, status = 'active', accepted_at = now()
                  where id = @invited_id and organization_id = @org_id and status = 'pending_invite';
                  """
                : """
                  update public.organization_memberships old
                  set status = 'active', display_name = new.display_name, phone = coalesce(new.phone, old.phone),
                      all_facilities_access = new.all_facilities_access
                  from public.organization_memberships new
                  where old.id = @id and old.organization_id = @org_id
                    and new.id = @invited_id and new.organization_id = @org_id and new.status = 'pending_invite';
                  delete from public.membership_roles where membership_id = @id and organization_id = @org_id;
                  delete from public.membership_permissions where membership_id = @id and organization_id = @org_id;
                  delete from public.facility_access where membership_id = @id and organization_id = @org_id;
                  update public.membership_roles set membership_id = @id where membership_id = @invited_id and organization_id = @org_id;
                  update public.facility_access set membership_id = @id where membership_id = @invited_id and organization_id = @org_id;
                  """))
            {
                join.Parameters
                    .AddTyped("user_id", NpgsqlDbType.Uuid, userId)
                    .AddTyped("id", NpgsqlDbType.Uuid, membershipId)
                    .AddTyped("invited_id", NpgsqlDbType.Uuid, invitedId)
                    .AddTyped("org_id", NpgsqlDbType.Uuid, invite.OrganizationId);
                if (await join.ExecuteNonQueryAsync(cancellationToken) == 0)
                {
                    return Refused(TeamInviteStates.Used, "This link was already used.");
                }
            }

            await using (var use = EndpointHelpers.Sql(conn, tx, $"""
                update public.team_invites set used_at = now(), used_by = @user_id where id = @invite_id;
                {(mine is null ? "" : "delete from public.organization_memberships where id = @invited_id and organization_id = @org_id;")}
                select public.set_active_organization(@org_id);
                """))
            {
                use.Parameters
                    .AddTyped("user_id", NpgsqlDbType.Uuid, userId)
                    .AddTyped("invite_id", NpgsqlDbType.Uuid, invite.Id)
                    .AddTyped("invited_id", NpgsqlDbType.Uuid, invitedId)
                    .AddTyped("org_id", NpgsqlDbType.Uuid, invite.OrganizationId);
                await use.ExecuteNonQueryAsync(cancellationToken);
            }

            await TeamHistory.AddPersonAsync(
                conn, tx, invite.OrganizationId, userId, TeamEvents.PersonJoined, membershipId, AccessChange.None, cancellationToken);
            return Results.Ok(new JoinedTeamResponse(invite.OrganizationId, membershipId, invite.BrandName, invite.Roles));
        }, cancellationToken);
    }

    private static async Task<(Guid Id, string Status)?> MineAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid userId, CancellationToken cancellationToken)
    {
        await using var find = EndpointHelpers.Sql(conn, tx, """
            select id, status::text from public.organization_memberships where organization_id = @org_id and user_id = @user_id;
            """);
        find.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId).AddTyped("user_id", NpgsqlDbType.Uuid, userId);
        await using var reader = await find.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? (reader.GetGuid(0), reader.GetString(1)) : null;
    }

    private static IResult Unknown() => Results.Problem(
        title: "Not found",
        detail: "This link doesn't work. Open the full link from your message.",
        statusCode: StatusCodes.Status404NotFound,
        extensions: new Dictionary<string, object?> { ["code"] = "unknown" });

    private static IResult Refused(string code, string detail) => Results.Problem(
        title: "Conflict", detail: detail, statusCode: StatusCodes.Status409Conflict, extensions: new Dictionary<string, object?> { ["code"] = code });
}

public sealed record TeamCodeRequest(string? Code);

/// <param name="State">"open", "used", "ended" or "cancelled".</param>
/// <param name="InvitedBy">Who made the link, and who to ask when it doesn't work.</param>
/// <param name="You">Where whoever opened it stands: "in" the team already, "paused", or "out".</param>
public sealed record TeamInviteResponse(
    string State, string BrandName, string? LogoUrl, string? InvitedBy, string? PersonName, string[] Roles, string You);

public sealed record JoinedTeamResponse(Guid OrganizationId, Guid MembershipId, string BrandName, string[] Roles);
