using System.Security.Claims;
using System.Text.Json;
using MicroFarmManager.Api.Errors;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Session bootstrap for the web app: who is calling, which organizations they
/// belong to, and which one is active. This is the first call the client makes
/// after sign-in, so it must work before the token carries a farm_id claim —
/// the tenant middleware exempts it and every query is scoped to the verified
/// sub claim instead.
/// </summary>
public static class MeEndpoints
{
    public static IEndpointRouteBuilder MapMeEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/me", GetMeAsync)
            .WithName("GetCurrentSession")
            .RequireAuthorization()
            .Produces<SessionResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        app.MapPost("/api/v1/me/active-organization", SetActiveOrganizationAsync)
            .WithName("SetActiveOrganization")
            .RequireAuthorization()
            .Produces<SetActiveOrganizationResponse>(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        app.MapGet("/api/v1/me/invitations", ListInvitationsAsync)
            .WithName("ListMyInvitations")
            .RequireAuthorization()
            .Produces<IReadOnlyList<InvitationSummary>>(StatusCodes.Status200OK);

        app.MapPost("/api/v1/me/invitations/{id:guid}/accept", AcceptInvitationAsync)
            .WithName("AcceptInvitation")
            .RequireAuthorization()
            .Produces<AcceptInvitationResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        return app;
    }

    // Invitations match on the caller's confirmed email in auth.users, never on
    // a token claim, and expire after this window since the table has no expiry.
    private const string PendingInviteForCaller = """
        m.status = 'pending_invite'
        and m.invited_at > now() - interval '30 days'
        and u.id = @user_id
        and u.email_confirmed_at is not null
        and lower(u.email) = m.invited_email
        -- Brands' people join with a private link, never by having the right email.
        and 'farm' in (select private.organization_module_codes(m.organization_id))
        """;

    private static async Task<IResult> ListInvitationsAsync(
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(user.FindFirstValue("sub"), out var userId) || userId == Guid.Empty)
        {
            return Results.Unauthorized();
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            select m.id, m.organization_id, o.name, m.display_name, m.invited_at,
                   coalesce(array_agg(r.code order by r.code) filter (where r.code is not null), '{"{}"}')
            from public.organization_memberships m
            join public.organizations o on o.id = m.organization_id
            join auth.users u on true
            left join public.membership_roles mr on mr.membership_id = m.id and mr.organization_id = m.organization_id
            left join public.roles r on r.id = mr.role_id and r.is_active
            where {PendingInviteForCaller}
            group by m.id, o.name
            order by m.invited_at desc;
            """;
        command.Parameters.AddWithValue("user_id", NpgsqlDbType.Uuid, userId);

        var invitations = new List<InvitationSummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            invitations.Add(new InvitationSummary(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetFieldValue<DateTimeOffset>(4),
                reader.GetFieldValue<string[]>(5)));
        }

        return Results.Ok(invitations);
    }

    private static async Task<IResult> AcceptInvitationAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(user.FindFirstValue("sub"), out var userId) || userId == Guid.Empty)
        {
            return Results.Unauthorized();
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        Guid organizationId;
        try
        {
            await using (var identityCommand = connection.CreateCommand())
            {
                identityCommand.Transaction = transaction;
                identityCommand.CommandText = "select set_config('request.jwt.claim.sub', @user_id, true)";
                identityCommand.Parameters.AddWithValue("user_id", NpgsqlDbType.Text, userId.ToString());
                await identityCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"""
                update public.organization_memberships m
                set user_id = @user_id, status = 'active', accepted_at = now()
                from auth.users u
                where m.id = @id and {PendingInviteForCaller}
                returning m.organization_id;
                """;
            command.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, id);
            command.Parameters.AddWithValue("user_id", NpgsqlDbType.Uuid, userId);

            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not Guid accepted)
            {
                return Results.Problem(
                    title: "Invitation not found",
                    detail: "No pending invitation with this id matches your confirmed email address, or it has expired.",
                    statusCode: StatusCodes.Status404NotFound);
            }

            organizationId = accepted;
            await TeamHistory.AddPersonAsync(
                connection, transaction, organizationId, userId, TeamEvents.PersonJoined, id, AccessChange.None, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Results.Problem(
                title: "Already a member",
                detail: "You already belong to this organization.",
                statusCode: StatusCodes.Status409Conflict);
        }
        catch (PostgresException exception)
        {
            return EndpointHelpers.DatabaseProblem(exception);
        }
        return Results.Ok(new AcceptInvitationResponse(id, organizationId, TokenRefreshRequired: true));
    }

    private static async Task<IResult> GetMeAsync(
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(user.FindFirstValue("sub"), out var userId) || userId == Guid.Empty)
        {
            return Results.Problem(
                title: "Invalid identity",
                detail: "The Supabase access token does not contain a valid subject.",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        var email = user.FindFirstValue("email");
        var tokenFarmId = Guid.TryParse(user.FindFirstValue("farm_id"), out var farmClaim)
            ? farmClaim
            : (Guid?)null;

        await using var batch = dataSource.CreateBatch();
        batch.BatchCommands.Add(UserCommand(MembershipsSql, userId));
        batch.BatchCommands.Add(UserCommand(ActiveSelectionSql, userId));
        batch.BatchCommands.Add(UserCommand($"select {PlatformTeam.IsMemberSql}", userId));
        batch.BatchCommands.Add(UserCommand(SeenSql, userId));

        var memberships = new List<MembershipSummary>();
        Guid? activeOrganizationId = null;
        Guid? activeMembershipId = null;
        List<string> permissions = [];
        List<string> modules = [];
        var isPlatformTeam = false;
        await using (var reader = await batch.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                memberships.Add(ReadMembership(reader));
            }

            await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                activeOrganizationId = reader.IsDBNull(0) ? null : reader.GetGuid(0);
                activeMembershipId = reader.IsDBNull(1) ? null : reader.GetGuid(1);
                permissions = [.. reader.GetFieldValue<string[]>(2)];
                modules = [.. reader.GetFieldValue<string[]>(3)];
            }

            await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
            isPlatformTeam = await reader.ReadAsync(cancellationToken).ConfigureAwait(false) && reader.GetBoolean(0);
        }

        var activeMembership = memberships.FirstOrDefault(m => m.MembershipId == activeMembershipId);
        var effectiveOrganizationId = activeMembership?.OrganizationId ?? activeOrganizationId;

        return Results.Ok(new SessionResponse(
            userId,
            email,
            memberships,
            effectiveOrganizationId,
            activeMembership?.MembershipId,
            activeMembership?.Roles ?? [],
            permissions,
            modules,
            RequiresOnboarding: !memberships.Any(m => m.Status == "active"),
            // Someone paused has no brand to be let in to, so a new token would say the same as this one.
            TokenRefreshRequired: activeMembership is not null && tokenFarmId != activeMembership.OrganizationId,
            IsPlatformTeam: isPlatformTeam));
    }

    private static NpgsqlBatchCommand UserCommand(string sql, Guid userId)
    {
        var command = new NpgsqlBatchCommand(sql);
        command.Parameters.AddWithValue("user_id", NpgsqlDbType.Uuid, userId);
        return command;
    }

    private const string MembershipsSql = """
        select
            m.id,
            m.organization_id,
            m.status::text,
            m.display_name,
            m.job_title,
            m.all_facilities_access,
            o.name,
            o.slug,
            coalesce(
                jsonb_agg(distinct r.code order by r.code)
                    filter (where r.code is not null),
                '[]'::jsonb
            ) as role_codes,
            o.logo_url,
            case when m.status = 'suspended' then coalesce(
                (select h.actor_name from public.team_history h
                 where h.membership_id = m.id and h.organization_id = m.organization_id and h.kind = 'person_paused'
                 order by h.id desc limit 1),
                (select coalesce(nullif(btrim(owner.display_name), ''), split_part(owner.invited_email, '@', 1))
                 from public.organization_memberships owner
                 join public.membership_roles owner_role on owner_role.membership_id = owner.id
                 join public.roles named on named.id = owner_role.role_id and named.code = 'owner'
                 where owner.organization_id = m.organization_id and owner.status = 'active'
                 order by owner.created_at limit 1)) end as ask_name
        from public.organization_memberships m
        join public.organizations o on o.id = m.organization_id
        left join public.membership_roles mr
          on mr.membership_id = m.id and mr.organization_id = m.organization_id
        left join public.roles r on r.id = mr.role_id and r.is_active
        where m.user_id = @user_id and m.status <> 'deactivated'
        group by m.id, o.name, o.slug, o.logo_url
        order by m.created_at, m.id;
        """;

    // Mirrors the token hook: an explicit active selection wins, otherwise the
    // earliest active membership, so pre-selection users still resolve to a
    // working tenant. Always returns one row.
    private const string ActiveSelectionSql = """
        with selection as (
            select organization_id, membership_id
            from public.user_active_organizations
            where user_id = @user_id
        ),
        active as (
            select m.id, m.organization_id
            from public.organization_memberships m
            where m.user_id = @user_id and m.status = 'active'
            order by (m.id = (select membership_id from selection)) is true desc, m.created_at, m.id
            limit 1
        )
        select
            (select organization_id from selection),
            a.id,
            case when a.id is null then '{}'::text[]
                 else array(select code::text from private.membership_permission_codes(a.id) as code order by 1)
            end,
            case when a.id is null then '{}'::text[]
                 else array(select code from private.organization_module_codes(a.organization_id) as code order by 1)
            end
        from (select 1) as one
        left join active a on true;
        """;

    // When someone last used the panel or an app, for their brand's team page. Every ten minutes
    // is close enough, and keeps this to one write for each visit.
    private const string SeenSql = """
        update public.organization_memberships m
        set last_seen_at = now()
        where m.id = (
                select active.id
                from public.organization_memberships active
                left join public.user_active_organizations chosen
                  on chosen.user_id = @user_id and chosen.membership_id = active.id
                where active.user_id = @user_id and active.status = 'active'
                order by (chosen.user_id is not null) desc, active.created_at, active.id
                limit 1)
          and (m.last_seen_at is null or m.last_seen_at < now() - interval '10 minutes');
        """;

    private static MembershipSummary ReadMembership(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetString(2),
        reader.IsDBNull(3) ? null : reader.GetString(3),
        reader.IsDBNull(4) ? null : reader.GetString(4),
        reader.GetBoolean(5),
        reader.GetString(6),
        reader.GetString(7),
        JsonSerializer.Deserialize<string[]>(reader.GetFieldValue<string>(8)) ?? [],
        reader.IsDBNull(9) ? null : reader.GetString(9),
        reader.IsDBNull(10) ? null : reader.GetString(10));

    private static async Task<IResult> SetActiveOrganizationAsync(
        SetActiveOrganizationRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (request.OrganizationId == Guid.Empty)
        {
            return EndpointHelpers.Invalid(nameof(request.OrganizationId), "Organization id is required.");
        }

        if (!Guid.TryParse(user.FindFirstValue("sub"), out var userId) || userId == Guid.Empty)
        {
            return Results.Problem(
                title: "Invalid identity",
                detail: "The Supabase access token does not contain a valid subject.",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken)
            .ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        try
        {
            // The RPC derives identity from auth.uid(), so forward the verified
            // sub claim transaction-locally exactly like onboarding does.
            await using (var identityCommand = connection.CreateCommand())
            {
                identityCommand.Transaction = transaction;
                identityCommand.CommandText = "select set_config('request.jwt.claim.sub', @user_id, true)";
                identityCommand.Parameters.AddWithValue("user_id", NpgsqlDbType.Text, userId.ToString());
                await identityCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            Guid membershipId;
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    with result as (
                        select public.set_active_organization(@organization_id) as payload
                    )
                    select
                        (payload ->> 'organization_id')::uuid,
                        (payload ->> 'membership_id')::uuid
                    from result;
                    """;
                command.Parameters.AddWithValue("organization_id", NpgsqlDbType.Uuid, request.OrganizationId);

                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    throw new InvalidOperationException("set_active_organization returned no result.");
                }

                membershipId = reader.GetGuid(1);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            // The client must refresh its Supabase session so the hook-issued
            // token picks up the newly selected farm_id claim.
            return Results.Ok(new SetActiveOrganizationResponse(
                request.OrganizationId,
                membershipId,
                TokenRefreshRequired: true));
        }
        catch (PostgresException exception)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);

            if (exception.SqlState != PostgresErrorCodes.RaiseException)
            {
                return EndpointHelpers.DatabaseProblem(exception);
            }

            var detail = PostgresProblems.AuthoredMessage(exception.MessageText);
            var isMembershipMissing = detail.Contains("membership", StringComparison.OrdinalIgnoreCase);

            return Results.Problem(
                title: isMembershipMissing ? "No active membership" : "Could not switch organization",
                detail: detail,
                statusCode: isMembershipMissing
                    ? StatusCodes.Status403Forbidden
                    : StatusCodes.Status400BadRequest);
        }
    }
}

/// <param name="AskName">For someone paused: who to ask to bring them back.</param>
public sealed record MembershipSummary(
    Guid MembershipId,
    Guid OrganizationId,
    string Status,
    string? DisplayName,
    string? JobTitle,
    bool AllFacilitiesAccess,
    string OrganizationName,
    string OrganizationSlug,
    IReadOnlyList<string> Roles,
    string? LogoUrl,
    string? AskName);

/// <param name="IsPlatformTeam">They run this product, so the menu shows our own pages. Those check it again.</param>
public sealed record SessionResponse(
    Guid UserId,
    string? Email,
    IReadOnlyList<MembershipSummary> Memberships,
    Guid? ActiveOrganizationId,
    Guid? ActiveMembershipId,
    IReadOnlyList<string> AppRoles,
    IReadOnlyList<string> Permissions,
    IReadOnlyList<string> Modules,
    bool RequiresOnboarding,
    bool TokenRefreshRequired,
    bool IsPlatformTeam);

public sealed record SetActiveOrganizationRequest
{
    public Guid OrganizationId { get; init; }
}

public sealed record InvitationSummary(
    Guid MembershipId,
    Guid OrganizationId,
    string OrganizationName,
    string? DisplayName,
    DateTimeOffset InvitedAt,
    IReadOnlyList<string> Roles);

public sealed record AcceptInvitationResponse(
    Guid MembershipId,
    Guid OrganizationId,
    bool TokenRefreshRequired);

public sealed record SetActiveOrganizationResponse(
    Guid OrganizationId,
    Guid MembershipId,
    bool TokenRefreshRequired);
