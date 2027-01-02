using System.Security.Claims;
using System.Text.Json;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// A brand's team: who's in it, which roles they have, and how they join and leave. People join
/// with a private link (see <see cref="TeamJoinEndpoints"/>). Someone who leaves is kept, marked
/// as gone, so their past orders keep their name and they can come back. Farms use the routes
/// under /organization/members instead.
/// </summary>
public static partial class OrganizationEndpoints
{
    private const string Invited = "pending_invite";
    private const string Active = "active";
    private const string Paused = "suspended";
    private const string Removed = "deactivated";

    private const int HistoryPage = 30;

    public static IEndpointRouteBuilder MapTeamEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/organization/team").RequireAuthorization().RequireActiveMember();
        group.AddEndpointFilter(new TeamKindFilter(isForFarms: false));

        group.MapGet("/", ListTeamAsync)
            .WithName("ListTeam")
            .RequirePermission(StaffPermissions)
            .Produces<TeamPersonResponse[]>()
            .ProducesProblem(StatusCodes.Status403Forbidden);

        group.MapPost("/", AddPersonAsync)
            .WithName("AddTeamPerson")
            .RequirePermission("staff:invite")
            .Produces<AddedPersonResponse>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden);

        group.MapPatch("/{id:guid}", ChangePersonAsync)
            .WithName("ChangeTeamPerson")
            .RequirePermission("staff:manage_roles")
            .Produces<TeamPersonResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{id:guid}/link", RenewLinkAsync)
            .WithName("RenewTeamLink")
            .RequirePermission("staff:invite")
            .Produces<AddedPersonResponse>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/{id:guid}/work", GetOpenWorkAsync)
            .WithName("GetTeamPersonWork")
            .Produces<OpenWorkResponse>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/pause", PausePersonAsync)
            .WithName("PauseTeamPerson")
            .RequirePermission("staff:manage_roles")
            .Produces<TeamPersonResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{id:guid}/bring-back", BringBackAsync)
            .WithName("BringBackTeamPerson")
            .RequirePermission("staff:manage_roles")
            .Produces<TeamPersonResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{id:guid}/remove", RemovePersonAsync)
            .WithName("RemoveTeamPerson")
            .RequirePermission("staff:remove")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/leave", LeaveAsync)
            .WithName("LeaveTeam")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/history", GetTeamHistoryAsync)
            .WithName("GetTeamHistory")
            .RequirePermission(StaffPermissions)
            .Produces<TeamHistoryResponse>()
            .ProducesProblem(StatusCodes.Status403Forbidden);

        return app;
    }

    /// <summary>Who is changing the team, and what they may do themselves.</summary>
    private sealed record TeamCaller(Guid OrgId, Guid UserId, bool IsOwner, HashSet<string> Permissions, FacilityAccessScope Places);

    private delegate Task<IResult> TeamWork(NpgsqlConnection connection, NpgsqlTransaction transaction, TeamCaller caller);

    private static async Task<IResult> AsTeamCallerAsync(
        NpgsqlDataSource dataSource, ITenantContext tenant, ClaimsPrincipal user, TeamWork work, CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } callerId)
        {
            return Results.Unauthorized();
        }

        var orgId = tenant.FarmId.Value;
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, callerId, async (conn, tx) =>
        {
            // Anything that could leave the brand with no owner waits its turn here.
            await LockOwnerMembershipsAsync(conn, tx, orgId, cancellationToken);
            var roles = await OrganizationAuthorization.GetCallerRolesAsync(conn, tx, orgId, callerId, cancellationToken);
            var permissions = await TeamAuthorization.GetCallerPermissionsAsync(conn, tx, orgId, callerId, cancellationToken);
            var places = await TeamAuthorization.GetCallerFacilityScopeAsync(conn, tx, orgId, callerId, cancellationToken);
            return await work(conn, tx, new TeamCaller(orgId, callerId, roles.Contains(TeamAuthorization.OwnerRole), permissions, places));
        }, cancellationToken);
    }

    // Reading ------------------------------------------------------------------------------------

    private static async Task<IResult> ListTeamAsync(
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } callerId)
        {
            return Results.Unauthorized();
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await conn.BeginTransactionAsync(cancellationToken);
        return Results.Ok(await LoadPeopleAsync(conn, transaction, tenant.FarmId.Value, callerId, null, cancellationToken));
    }

    private static async Task<TeamPersonResponse[]> LoadPeopleAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid callerId, Guid? id, CancellationToken cancellationToken)
    {
        await using var load = EndpointHelpers.Sql(conn, tx, """
            select m.id, m.user_id,
                   coalesce(nullif(btrim(m.display_name), ''), split_part(coalesce(u.email, m.invited_email), '@', 1)),
                   m.phone, coalesce(u.email, m.invited_email), m.status::text,
                   (select coalesce(jsonb_agg(jsonb_build_object('id', r.id, 'code', r.code, 'name', r.name) order by r.is_system desc, r.name), '[]')
                    from public.membership_roles mr
                    join public.roles r on r.id = mr.role_id and r.is_active
                    where mr.membership_id = m.id and mr.organization_id = m.organization_id)::text,
                   array(select code::text from private.membership_permission_codes(m.id) as code),
                   m.created_at, m.accepted_at, m.last_seen_at,
                   (select i.ends_at from public.team_invites i
                    where i.membership_id = m.id and i.used_at is null and i.cancelled_at is null),
                   stopped.created_at, stopped.actor_name, stopped.kind = 'person_left',
                   m.delivery_pay_per_km_minor, m.delivery_pay_per_stop_minor, m.delivery_pay_combine
            from public.organization_memberships m
            left join auth.users u on u.id = m.user_id
            left join lateral (
                select h.created_at, h.actor_name, h.kind
                from public.team_history h
                where h.membership_id = m.id and h.organization_id = m.organization_id
                  and h.kind in ('person_paused', 'person_removed', 'person_left')
                order by h.id desc
                limit 1
            ) stopped on m.status in ('suspended', 'deactivated')
            where m.organization_id = @org_id and (@id is null or m.id = @id)
            order by m.created_at, m.id;
            """);
        load.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId).AddTyped("id", NpgsqlDbType.Uuid, id);

        var people = new List<TeamPersonResponse>();
        await using var reader = await load.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var roles = JsonSerializer.Deserialize<TeamRoleResponse[]>(reader.GetString(6), JsonSerializerOptions.Web) ?? [];
            var isOwner = roles.Any(r => r.Code == TeamAuthorization.OwnerRole);
            var userId = reader.IsDBNull(1) ? (Guid?)null : reader.GetGuid(1);
            var permissions = reader.GetFieldValue<string[]>(7).ToHashSet(StringComparer.Ordinal);
            people.Add(new TeamPersonResponse(
                reader.GetGuid(0),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetString(5) switch
                {
                    Invited => "invited",
                    Paused => "paused",
                    Removed => "removed",
                    _ => "active",
                },
                userId == callerId,
                isOwner,
                roles,
                isOwner ? MemberAccess.FullLevels() : MemberAccess.LevelsOf(permissions),
                reader.GetFieldValue<DateTimeOffset>(8),
                When(9),
                When(10),
                When(11),
                When(12),
                reader.IsDBNull(13) ? null : reader.GetString(13),
                !reader.IsDBNull(14) && reader.GetBoolean(14),
                new DeliveryPayRates(
                    reader.IsDBNull(15) ? null : reader.GetInt32(15),
                    reader.IsDBNull(16) ? null : reader.GetInt32(16),
                    reader.GetString(17))));
        }

        return [.. people];

        DateTimeOffset? When(int column) => reader.IsDBNull(column) ? null : reader.GetFieldValue<DateTimeOffset>(column);
    }

    private static async Task<IResult> OnePersonAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, TeamCaller caller, Guid id, CancellationToken cancellationToken) =>
        Results.Ok((await LoadPeopleAsync(conn, tx, caller.OrgId, caller.UserId, id, cancellationToken)).Single());

    // Adding, and links ----------------------------------------------------------------------------

    private static Task<IResult> AddPersonAsync(
        AddPersonRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        if (PersonProblem(request.Name, request.Phone, isNew: true) is { } problem)
        {
            return Task.FromResult(problem);
        }

        return AsTeamCallerAsync(dataSource, tenant, user, async (conn, tx, caller) =>
        {
            var id = Guid.NewGuid();
            await using (var add = EndpointHelpers.Sql(conn, tx, """
                insert into public.organization_memberships (
                    id, organization_id, status, display_name, phone, all_facilities_access, invited_at, updated_by_user_id)
                values (@id, @org_id, 'pending_invite', @name, @phone, @everywhere, now(), @caller_id);
                """))
            {
                add.Parameters
                    .AddTyped("id", NpgsqlDbType.Uuid, id)
                    .AddTyped("org_id", NpgsqlDbType.Uuid, caller.OrgId)
                    .AddTyped("name", NpgsqlDbType.Varchar, request.Name!.Trim())
                    .AddTyped("phone", NpgsqlDbType.Varchar, EndpointHelpers.TrimOrNull(request.Phone))
                    .AddTyped("everywhere", NpgsqlDbType.Boolean, caller.Places.AllFacilities)
                    .AddTyped("caller_id", NpgsqlDbType.Uuid, caller.UserId);
                await add.ExecuteNonQueryAsync(cancellationToken);
            }

            await ReplaceFacilityAccessAsync(conn, tx, caller.OrgId, id, PlacesToGive(caller), cancellationToken);
            var target = (await LockTargetAsync(conn, tx, caller.OrgId, id, cancellationToken))!;
            var (change, refused) = await GiveRolesAsync(conn, tx, caller, id, target, request.RoleIds, cancellationToken);
            if (refused is not null)
            {
                return refused;
            }

            await TeamHistory.AddPersonAsync(conn, tx, caller.OrgId, caller.UserId, TeamEvents.PersonAdded, id, change, cancellationToken);
            var link = await MakeLinkAsync(conn, tx, caller, id, cancellationToken);
            var person = (await LoadPeopleAsync(conn, tx, caller.OrgId, caller.UserId, id, cancellationToken)).Single();
            return Results.Created($"/api/v1/organization/team/{id}", new AddedPersonResponse(person, link));
        }, cancellationToken);
    }

    private static Task<IResult> RenewLinkAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken) =>
        AsTeamCallerAsync(dataSource, tenant, user, async (conn, tx, caller) =>
        {
            if (await LockTargetAsync(conn, tx, caller.OrgId, id, cancellationToken) is not { } target)
            {
                return Results.NotFound();
            }

            if (target.Status != Invited)
            {
                return TeamConflict("already_joined", "They've already joined, so they don't need a link.");
            }

            if (target.RoleCodes.Contains(TeamAuthorization.OwnerRole))
            {
                return TeamConflict("owner_by_link", OwnerByLink);
            }

            // Whoever makes a link could open it themselves, so it can't carry more than they have.
            if (!(await EffectiveAsync(conn, tx, caller.OrgId, id, target, cancellationToken)).IsSubsetOf(caller.Permissions))
            {
                return Forbidden(BeyondYou);
            }

            var link = await MakeLinkAsync(conn, tx, caller, id, cancellationToken);
            await TeamHistory.AddPersonAsync(conn, tx, caller.OrgId, caller.UserId, TeamEvents.InviteRenewed, id, AccessChange.None, cancellationToken);
            return Results.Ok(new AddedPersonResponse((await LoadPeopleAsync(conn, tx, caller.OrgId, caller.UserId, id, cancellationToken)).Single(), link));
        }, cancellationToken);

    /// <summary>A new link for someone. Any link they had stops. The caller has locked them, so two at once can't both stay open.</summary>
    private static async Task<TeamLinkResponse> MakeLinkAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, TeamCaller caller, Guid id, CancellationToken cancellationToken)
    {
        await CancelLinksAsync(conn, tx, caller.OrgId, id, null, cancellationToken);
        var code = TeamInvites.NewCode();
        var endsAt = TeamInvites.EndsAt(DateTimeOffset.UtcNow);
        await using var make = EndpointHelpers.Sql(conn, tx, """
            insert into public.team_invites (organization_id, membership_id, code_hash, made_by, ends_at)
            values (@org_id, @id, @hash, @caller_id, @ends_at);
            """);
        make.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, caller.OrgId)
            .AddTyped("id", NpgsqlDbType.Uuid, id)
            .AddTyped("hash", NpgsqlDbType.Bytea, TeamInvites.Hash(code))
            .AddTyped("caller_id", NpgsqlDbType.Uuid, caller.UserId)
            .AddTyped("ends_at", NpgsqlDbType.TimestampTz, endsAt);
        await make.ExecuteNonQueryAsync(cancellationToken);
        return new TeamLinkResponse(code, endsAt);
    }

    /// <param name="exceptBy">Leaves a link this person made.</param>
    private static async Task CancelLinksAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid id, Guid? exceptBy, CancellationToken cancellationToken)
    {
        await using var cancel = EndpointHelpers.Sql(conn, tx, """
            update public.team_invites set cancelled_at = now()
            where membership_id = @id and organization_id = @org_id and used_at is null and cancelled_at is null
              and (@except_by is null or made_by is distinct from @except_by);
            """);
        cancel.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId).AddTyped("except_by", NpgsqlDbType.Uuid, exceptBy);
        await cancel.ExecuteNonQueryAsync(cancellationToken);
    }

    // Changing someone ------------------------------------------------------------------------------

    private static Task<IResult> ChangePersonAsync(
        Guid id,
        ChangePersonRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        if (PersonProblem(request.Name, request.Phone, isNew: false) is { } problem)
        {
            return Task.FromResult(problem);
        }

        if (DeliveryPayValidator.Validate(request.DeliveryPay) is { Count: > 0 } payErrors)
        {
            return Task.FromResult(Results.ValidationProblem(payErrors));
        }

        return AsTeamCallerAsync(dataSource, tenant, user, async (conn, tx, caller) =>
        {
            if (await LockTargetAsync(conn, tx, caller.OrgId, id, cancellationToken) is not { } target)
            {
                return Results.NotFound();
            }

            // Your own name and number are yours to change. Your own role isn't.
            if (target.UserId != caller.UserId && MayChange(caller, target) is { } refused)
            {
                return refused;
            }

            if (target.Status == Removed)
            {
                return TeamConflict("removed", "They've left the team. Bring them back first.");
            }

            var pay = request.DeliveryPay is null ? null : DeliveryPayValidator.Normalize(request.DeliveryPay);
            await using (var change = EndpointHelpers.Sql(conn, tx, """
                update public.organization_memberships
                set display_name = coalesce(@name, display_name),
                    phone = case when @has_phone then @phone else phone end,
                    delivery_pay_per_km_minor = case when @has_pay then @per_km else delivery_pay_per_km_minor end,
                    delivery_pay_per_stop_minor = case when @has_pay then @per_stop else delivery_pay_per_stop_minor end,
                    delivery_pay_combine = case when @has_pay then @combine else delivery_pay_combine end
                where id = @id and organization_id = @org_id;
                """))
            {
                change.Parameters
                    .AddTyped("id", NpgsqlDbType.Uuid, id)
                    .AddTyped("org_id", NpgsqlDbType.Uuid, caller.OrgId)
                    .AddTyped("name", NpgsqlDbType.Varchar, request.Name?.Trim())
                    .AddTyped("has_phone", NpgsqlDbType.Boolean, request.Phone is not null)
                    .AddTyped("phone", NpgsqlDbType.Varchar, EndpointHelpers.TrimOrNull(request.Phone))
                    .AddTyped("has_pay", NpgsqlDbType.Boolean, pay is not null)
                    .AddTyped("per_km", NpgsqlDbType.Integer, pay?.PerKmMinor)
                    .AddTyped("per_stop", NpgsqlDbType.Integer, pay?.PerStopMinor)
                    .AddTyped("combine", NpgsqlDbType.Text, pay?.Combine);
                await change.ExecuteNonQueryAsync(cancellationToken);
            }

            if (request.RoleIds is not null)
            {
                var (access, notGiven) = await GiveRolesAsync(conn, tx, caller, id, target, request.RoleIds, cancellationToken);
                if (notGiven is not null)
                {
                    return notGiven;
                }

                if (!access.IsNothing)
                {
                    await TeamHistory.AddPersonAsync(conn, tx, caller.OrgId, caller.UserId, TeamEvents.AccessChanged, id, access, cancellationToken);

                    // Someone else made their link for the old access, and could open it themselves.
                    await CancelLinksAsync(conn, tx, caller.OrgId, id, caller.UserId, cancellationToken);
                }
            }

            return await OnePersonAsync(conn, tx, caller, id, cancellationToken);
        }, cancellationToken);
    }

    /// <summary>
    /// Gives someone these roles in place of what they had. Nobody gives access they don't have,
    /// changes their own, or takes the last owner away.
    /// </summary>
    private static async Task<(AccessChange Change, IResult? Refused)> GiveRolesAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, TeamCaller caller, Guid id, LockedMember target, Guid[]? roleIds, CancellationToken cancellationToken)
    {
        const string field = nameof(AddPersonRequest.RoleIds);
        if (roleIds is null or { Length: 0 })
        {
            return (AccessChange.None, EndpointHelpers.Invalid(field, "Choose a role."));
        }

        if (target.UserId == caller.UserId)
        {
            return (AccessChange.None, Forbidden("You can't change your own role. Ask another owner."));
        }

        var codes = await HoldRolesAsync(conn, tx, caller.OrgId, roleIds, cancellationToken);
        if (codes.Count != roleIds.Distinct().Count())
        {
            return (AccessChange.None, EndpointHelpers.Invalid(field, "That role isn't there any more. Choose another."));
        }

        var wasOwner = target.RoleCodes.Contains(TeamAuthorization.OwnerRole);
        var becomesOwner = codes.Contains(TeamAuthorization.OwnerRole);
        if (becomesOwner && target.Status == Invited)
        {
            return (AccessChange.None, EndpointHelpers.Invalid(field, OwnerByLink));
        }

        // An owner can already do everything, so no second role goes with it.
        codes = becomesOwner ? [TeamAuthorization.OwnerRole] : codes;
        if (becomesOwner != wasOwner && !caller.IsOwner)
        {
            return (AccessChange.None, Forbidden("Only an owner can make or change an owner."));
        }

        if (wasOwner && !becomesOwner && target.Status == Active && !await OtherOwnerExistsAsync(conn, tx, caller.OrgId, id, cancellationToken))
        {
            return (AccessChange.None, TeamConflict("last_owner", LastOwner));
        }

        var roles = await LoadRolesAsync(conn, tx, caller.OrgId, [.. target.RoleCodes.Union(codes)], cancellationToken);
        var before = await EffectiveAsync(conn, tx, caller.OrgId, id, target, cancellationToken);
        var after = PermissionsOf(codes.Select(c => roles[c]));
        if (!after.All(code => before.Contains(code) || caller.Permissions.Contains(code)))
        {
            return (AccessChange.None, Forbidden(BeyondYou));
        }

        await ApplyRoleChangesAsync(
            conn, tx, caller.OrgId, id, [.. target.RoleCodes.Except(codes)], [.. codes.Except(target.RoleCodes).Select(c => roles[c])], cancellationToken);
        await ReplaceAdjustmentsAsync(conn, tx, caller.OrgId, id, caller.UserId, [], [], cancellationToken);
        return (new AccessChange(RoleNames(roles, target.RoleCodes), RoleNames(roles, codes), before, after), null);
    }

    private static string[] RoleNames(Dictionary<string, OrgRole> roles, IEnumerable<string> codes) =>
        [.. codes.Where(roles.ContainsKey).Select(c => roles[c].Name).Order(StringComparer.Ordinal)];

    /// <summary>What someone can do today: their roles, with anything ticked for them before brands had roles.</summary>
    private static async Task<HashSet<string>> EffectiveAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid id, LockedMember target, CancellationToken cancellationToken)
    {
        var roles = await LoadRolesAsync(conn, tx, orgId, [.. target.RoleCodes], cancellationToken);
        var (grants, denies) = await LoadAdjustmentsAsync(conn, tx, orgId, id, cancellationToken);
        return MemberAccess.ComputeEffective(PermissionsOf(roles.Values), grants, denies, new Dictionary<string, string>(), reset: false);
    }

    // Pausing, leaving and coming back -----------------------------------------------------------------

    private static Task<IResult> PausePersonAsync(
        Guid id,
        StopPersonRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken) =>
        StopAsync(dataSource, tenant, user, realtime, async (conn, tx, caller, moved) =>
        {
            var (target, refused) = await TargetToStopAsync(conn, tx, caller, id, cancellationToken);
            if (refused is not null)
            {
                return refused;
            }

            if (target!.Status != Active)
            {
                return target.Status == Paused
                    ? await OnePersonAsync(conn, tx, caller, id, cancellationToken)
                    : TeamConflict("not_active", "They aren't in the team right now.");
            }

            await SetStatusAsync(conn, tx, caller.OrgId, id, Paused, cancellationToken);
            await StopKeysAsync(conn, tx, caller.OrgId, id, cancellationToken);
            await TeamHistory.AddPersonAsync(conn, tx, caller.OrgId, caller.UserId, TeamEvents.PersonPaused, id, AccessChange.None, cancellationToken);

            // Someone paused may be back tomorrow, so their work stays theirs unless it's given away.
            return await MoveWorkAsync(conn, tx, caller, id, target.UserId!.Value, request, Keep, moved, cancellationToken)
                ?? await OnePersonAsync(conn, tx, caller, id, cancellationToken);
        }, cancellationToken);

    private static Task<IResult> RemovePersonAsync(
        Guid id,
        StopPersonRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken) =>
        StopAsync(dataSource, tenant, user, realtime, async (conn, tx, caller, moved) =>
        {
            var (target, refused) = await TargetToStopAsync(conn, tx, caller, id, cancellationToken);
            if (refused is not null)
            {
                return refused;
            }

            switch (target!.Status)
            {
                case Invited:
                    // They never joined, so there's nothing to keep. The link stays, to say it was cancelled.
                    await CancelLinksAsync(conn, tx, caller.OrgId, id, null, cancellationToken);
                    await TeamHistory.AddPersonAsync(conn, tx, caller.OrgId, caller.UserId, TeamEvents.InviteCancelled, id, AccessChange.None, cancellationToken);
                    await using (var delete = EndpointHelpers.Sql(conn, tx, "delete from public.organization_memberships where id = @id and organization_id = @org_id;"))
                    {
                        delete.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, caller.OrgId);
                        await delete.ExecuteNonQueryAsync(cancellationToken);
                    }

                    return Results.NoContent();
                case Removed:
                    return Results.NoContent();
                default:
                    return await MoveWorkAsync(conn, tx, caller, id, target.UserId!.Value, request, Nobody, moved, cancellationToken)
                        ?? await TakeOutAsync(conn, tx, caller, id, target, TeamEvents.PersonRemoved, cancellationToken);
            }
        }, cancellationToken);

    private static Task<IResult> LeaveAsync(
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken) =>
        StopAsync(dataSource, tenant, user, realtime, async (conn, tx, caller, moved) =>
        {
            var id = await OwnMembershipAsync(conn, tx, caller, cancellationToken);
            var target = (await LockTargetAsync(conn, tx, caller.OrgId, id, cancellationToken))!;
            if (caller.IsOwner && !await OtherOwnerExistsAsync(conn, tx, caller.OrgId, id, cancellationToken))
            {
                return TeamConflict("last_owner", LastOwner);
            }

            // Who does the work next is for the people who stay.
            return await MoveWorkAsync(conn, tx, caller, id, caller.UserId, new StopPersonRequest(), Nobody, moved, cancellationToken)
                ?? await TakeOutAsync(conn, tx, caller, id, target, TeamEvents.PersonLeft, cancellationToken);
        }, cancellationToken);

    private static Task<IResult> BringBackAsync(
        Guid id,
        BringBackRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken) =>
        AsTeamCallerAsync(dataSource, tenant, user, async (conn, tx, caller) =>
        {
            if (await LockTargetAsync(conn, tx, caller.OrgId, id, cancellationToken) is not { } target)
            {
                return Results.NotFound();
            }

            if (MayChange(caller, target) is { } refused)
            {
                return refused;
            }

            if (target.Status is not (Paused or Removed))
            {
                return target.Status == Active
                    ? await OnePersonAsync(conn, tx, caller, id, cancellationToken)
                    : TeamConflict("not_joined", "They haven't joined yet.");
            }

            var change = AccessChange.None;
            if (target.Status == Removed)
            {
                await using (var places = EndpointHelpers.Sql(conn, tx, """
                    update public.organization_memberships set all_facilities_access = @everywhere where id = @id and organization_id = @org_id;
                    """))
                {
                    places.Parameters
                        .AddTyped("id", NpgsqlDbType.Uuid, id)
                        .AddTyped("org_id", NpgsqlDbType.Uuid, caller.OrgId)
                        .AddTyped("everywhere", NpgsqlDbType.Boolean, caller.Places.AllFacilities);
                    await places.ExecuteNonQueryAsync(cancellationToken);
                }

                await ReplaceFacilityAccessAsync(conn, tx, caller.OrgId, id, PlacesToGive(caller), cancellationToken);
                (change, var notGiven) = await GiveRolesAsync(conn, tx, caller, id, target, request.RoleIds, cancellationToken);
                if (notGiven is not null)
                {
                    return notGiven;
                }
            }
            else if (!(await EffectiveAsync(conn, tx, caller.OrgId, id, target, cancellationToken)).IsSubsetOf(caller.Permissions))
            {
                return Forbidden(BeyondYou);
            }

            await SetStatusAsync(conn, tx, caller.OrgId, id, Active, cancellationToken);
            await TeamHistory.AddPersonAsync(conn, tx, caller.OrgId, caller.UserId, TeamEvents.PersonBroughtBack, id, change, cancellationToken);
            return await OnePersonAsync(conn, tx, caller, id, cancellationToken);
        }, cancellationToken);

    private delegate Task<IResult> StopWork(NpgsqlConnection connection, NpgsqlTransaction transaction, TeamCaller caller, List<MovedDelivery> moved);

    /// <summary>Riders and dispatchers hear about moved deliveries only once it's saved.</summary>
    private static async Task<IResult> StopAsync(
        NpgsqlDataSource dataSource, ITenantContext tenant, ClaimsPrincipal user, IRealtimeEventService realtime, StopWork work, CancellationToken cancellationToken)
    {
        List<MovedDelivery> moved = [];
        var result = await AsTeamCallerAsync(dataSource, tenant, user, (conn, tx, caller) => work(conn, tx, caller, moved), cancellationToken);
        if (EndpointHelpers.IsSuccess(result))
        {
            var callerId = OrganizationAuthorization.CallerId(user);
            foreach (var delivery in moved)
            {
                realtime.Publish(tenant.FarmId.Value, "delivery.assigned", new
                {
                    orderId = delivery.OrderId,
                    orderNumber = delivery.OrderNumber,
                    facilityId = delivery.FacilityId,
                    deliveryDate = delivery.Day,
                    assignedDriverUserId = delivery.ToUserId,
                    assignedByUserId = callerId,
                });
            }
        }

        return result;
    }

    private static async Task<(LockedMember? Target, IResult? Refused)> TargetToStopAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, TeamCaller caller, Guid id, CancellationToken cancellationToken)
    {
        if (await LockTargetAsync(conn, tx, caller.OrgId, id, cancellationToken) is not { } target)
        {
            return (null, Results.NotFound());
        }

        if (MayChange(caller, target) is { } refused)
        {
            return (target, refused);
        }

        return target.Status == Active
            && target.RoleCodes.Contains(TeamAuthorization.OwnerRole)
            && !await OtherOwnerExistsAsync(conn, tx, caller.OrgId, id, cancellationToken)
            ? (target, TeamConflict("last_owner", LastOwner))
            : (target, null);
    }

    /// <summary>Marks someone as gone. Their record stays for the names on past orders. Everything that let them in goes.</summary>
    private static async Task<IResult> TakeOutAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, TeamCaller caller, Guid id, LockedMember target, string kind, CancellationToken cancellationToken)
    {
        var roles = await LoadRolesAsync(conn, tx, caller.OrgId, [.. target.RoleCodes], cancellationToken);
        await TeamHistory.AddPersonAsync(
            conn, tx, caller.OrgId, caller.UserId, kind, id,
            AccessChange.None with { RolesBefore = RoleNames(roles, target.RoleCodes) }, cancellationToken);
        await SetStatusAsync(conn, tx, caller.OrgId, id, Removed, cancellationToken);
        await StopKeysAsync(conn, tx, caller.OrgId, id, cancellationToken);
        await using var clear = EndpointHelpers.Sql(conn, tx, """
            delete from public.membership_roles where membership_id = @id and organization_id = @org_id;
            delete from public.membership_permissions where membership_id = @id and organization_id = @org_id;
            delete from public.facility_access where membership_id = @id and organization_id = @org_id;
            delete from public.user_active_organizations where membership_id = @id and organization_id = @org_id;
            """);
        clear.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, caller.OrgId);
        await clear.ExecuteNonQueryAsync(cancellationToken);
        return Results.NoContent();
    }

    private static async Task SetStatusAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid id, string status, CancellationToken cancellationToken)
    {
        await using var set = EndpointHelpers.Sql(conn, tx, """
            update public.organization_memberships set status = @status::public.membership_status where id = @id and organization_id = @org_id;
            """);
        set.Parameters.AddTyped("status", NpgsqlDbType.Text, status).AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        await set.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Stops their AI assistant tokens and calendar links for good, so bringing them back doesn't
    /// switch old ones on. Team links they made stop too, or they could use one to get back in.
    /// </summary>
    private static async Task StopKeysAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid id, CancellationToken cancellationToken)
    {
        await using var stop = EndpointHelpers.Sql(conn, tx, """
            update public.team_invites i set cancelled_at = now()
            from public.organization_memberships m
            where m.id = @id and i.organization_id = @org_id and i.made_by = m.user_id and i.used_at is null and i.cancelled_at is null;
            update public.mcp_tokens set revoked_at = now() where membership_id = @id and organization_id = @org_id and revoked_at is null;
            update public.calendar_feeds set revoked_at = now() where membership_id = @id and organization_id = @org_id and revoked_at is null;
            """);
        stop.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        await stop.ExecuteNonQueryAsync(cancellationToken);
    }

    // Open work ----------------------------------------------------------------------------------------

    private const string Keep = "keep";
    private const string Nobody = "nobody";

    private sealed record MovedDelivery(Guid OrderId, string OrderNumber, Guid FacilityId, DateOnly? Day, Guid? ToUserId);

    private sealed record WorkTaker(Guid Id, Guid UserId, string Name);

    private static Task<IResult> GetOpenWorkAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken) =>
        AsTeamCallerAsync(dataSource, tenant, user, async (conn, tx, caller) =>
        {
            if (await LockTargetAsync(conn, tx, caller.OrgId, id, cancellationToken, lockRow: false) is not { } target)
            {
                return Results.NotFound();
            }

            var isSelf = target.UserId == caller.UserId;
            if (!isSelf && !caller.Permissions.Overlaps(["staff:manage_roles", "staff:remove"]))
            {
                return PermissionAuthorizationExtensions.PermissionDenied("staff:manage_roles", "staff:remove");
            }

            if (target.UserId is not { } userId)
            {
                return Results.Ok(new OpenWorkResponse(0, 0, [], [], 0m));
            }

            await using var count = EndpointHelpers.Sql(conn, tx, $"""
                select (select count(*)::int from public.tasks t where {OpenTasks}), (select count(*)::int from public.sales_orders o where {OpenDeliveries}),
                       (select coalesce(sum(c.still_has), 0) from private.rider_cash(@org_id, @from) c);
                """);
            count.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, caller.OrgId).AddTyped("from", NpgsqlDbType.Uuid, userId);
            int tasks, deliveries;
            decimal holds;
            await using (var reader = await count.ExecuteReaderAsync(cancellationToken))
            {
                await reader.ReadAsync(cancellationToken);
                (tasks, deliveries, holds) = (reader.GetInt32(0), reader.GetInt32(1), reader.GetDecimal(2));
            }

            return Results.Ok(new OpenWorkResponse(
                tasks,
                deliveries,
                isSelf || tasks == 0 ? [] : await TakersAsync("tasks:view"),
                isSelf || deliveries == 0 ? [] : await TakersAsync("deliveries:complete"),
                holds));

            async Task<WorkTakerResponse[]> TakersAsync(string permission) =>
                [.. (await LoadTakersAsync(conn, tx, caller.OrgId, userId, permission, null, cancellationToken)).Select(t => new WorkTakerResponse(t.Id, t.Name))];
        }, cancellationToken);

    private const string OpenTasks = "t.organization_id = @org_id and t.assigned_to_user_id = @from and t.status not in ('completed', 'cancelled')";
    private const string OpenDeliveries = "o.organization_id = @org_id and o.assigned_driver_user_id = @from and o.status not in ('delivered', 'cancelled')";

    /// <summary>People in the team who can do this kind of work, and for tasks, in every place the tasks are.</summary>
    private static async Task<List<WorkTaker>> LoadTakersAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid from, string permission, Guid? id, CancellationToken cancellationToken)
    {
        await using var load = EndpointHelpers.Sql(conn, tx, $"""
            select m.id, m.user_id, coalesce(nullif(btrim(m.display_name), ''), split_part(u.email, '@', 1))
            from public.organization_memberships m
            join auth.users u on u.id = m.user_id
            where m.organization_id = @org_id and m.status = 'active' and m.user_id <> @from
              and (@id is null or m.id = @id)
              and @permission in (select private.membership_permission_codes(m.id))
              and (@permission <> 'tasks:view' or m.all_facilities_access or not exists (
                  select 1 from public.tasks t
                  where {OpenTasks} and not exists (
                      select 1 from public.facility_access fa where fa.membership_id = m.id and fa.facility_id = t.facility_id)))
            order by 3, m.id;
            """);
        load.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("from", NpgsqlDbType.Uuid, from)
            .AddTyped("id", NpgsqlDbType.Uuid, id)
            .AddTyped("permission", NpgsqlDbType.Text, permission);
        var takers = new List<WorkTaker>();
        await using var reader = await load.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            takers.Add(new WorkTaker(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2)));
        }

        return takers;
    }

    /// <summary>
    /// Gives someone's open work to others, or to nobody yet. Null once it's done, or why it can't be.
    /// It's saved together with the person stopping, so work is never left with someone who's gone.
    /// </summary>
    private static async Task<IResult?> MoveWorkAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, TeamCaller caller, Guid id, Guid from, StopPersonRequest request, string unsaid,
        List<MovedDelivery> moved, CancellationToken cancellationToken)
    {
        var (tasksTo, tasksProblem) = await ResolveAsync(request.TasksTo, nameof(request.TasksTo), "tasks:view", "They can't open tasks. Choose someone else.");
        var (deliveriesTo, deliveriesProblem) = await ResolveAsync(
            request.DeliveriesTo, nameof(request.DeliveriesTo), "deliveries:complete", "They can't do deliveries. Choose someone else.");
        if ((tasksProblem ?? deliveriesProblem) is { } problem)
        {
            return problem;
        }

        var tasks = 0;
        if (!tasksTo.Keeps)
        {
            await using var move = EndpointHelpers.Sql(conn, tx, $"""
                update public.tasks t
                set assigned_to_user_id = @to,
                    assigned_at = case when @to is null then null else now() end,
                    status = case when t.status in ('pending', 'assigned')
                                  then (case when @to is null then 'pending' else 'assigned' end)::public.task_status
                                  else t.status end
                where {OpenTasks};
                """);
            move.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, caller.OrgId).AddTyped("from", NpgsqlDbType.Uuid, from).AddTyped("to", NpgsqlDbType.Uuid, tasksTo.Taker?.UserId);
            tasks = await move.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!deliveriesTo.Keeps)
        {
            await using var move = EndpointHelpers.Sql(conn, tx, $"""
                update public.sales_orders o
                set assigned_driver_user_id = @to, delivery_stop_sequence = null, delivery_leg_seconds = null, delivery_leg_meters = null,
                    delivery_handback_reason = null, delivery_handback_at = null, updated_at = now()
                where {OpenDeliveries}
                returning o.id, o.order_number, o.facility_id, o.target_delivery_date;
                """);
            move.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, caller.OrgId).AddTyped("from", NpgsqlDbType.Uuid, from).AddTyped("to", NpgsqlDbType.Uuid, deliveriesTo.Taker?.UserId);
            await using var reader = await move.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                moved.Add(new MovedDelivery(
                    reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2), reader.IsDBNull(3) ? null : reader.GetFieldValue<DateOnly>(3), deliveriesTo.Taker?.UserId));
            }
        }

        // One line for each person who got something.
        foreach (var gift in new[] { (To: tasksTo.Taker, Tasks: tasks, Deliveries: 0), (To: deliveriesTo.Taker, Tasks: 0, Deliveries: moved.Count) }
            .Where(gift => gift.To is not null && gift.Tasks + gift.Deliveries > 0)
            .GroupBy(gift => gift.To!))
        {
            await TeamHistory.AddWorkAsync(
                conn, tx, caller.OrgId, caller.UserId, id,
                new WorkGiven(gift.Key.Name, gift.Sum(g => g.Tasks), gift.Sum(g => g.Deliveries)), cancellationToken);
        }

        return null;

        async Task<((bool Keeps, WorkTaker? Taker) To, IResult? Problem)> ResolveAsync(string? wanted, string field, string permission, string cannot)
        {
            switch (wanted ?? unsaid)
            {
                // Someone who's gone can't keep work.
                case Keep when unsaid == Keep:
                    return ((true, null), null);
                case Nobody:
                    return ((false, null), null);
                default:
                    var taker = Guid.TryParse(wanted, out var takerId)
                        ? (await LoadTakersAsync(conn, tx, caller.OrgId, from, permission, takerId, cancellationToken)).SingleOrDefault()
                        : null;
                    return taker is null ? ((false, null), EndpointHelpers.Invalid(field, cannot)) : ((false, taker), null);
            }
        }
    }

    // History --------------------------------------------------------------------------------------------

    /// <param name="person">Only what happened to this person.</param>
    /// <param name="before">Lines older than this one, for the next page.</param>
    private static async Task<IResult> GetTeamHistoryAsync(
        Guid? person,
        long? before,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        await using var load = dataSource.CreateCommand("""
            select h.id, h.created_at, h.kind, h.membership_id, h.person_name, h.role_id, h.role_name, h.roles_before, h.roles_after,
                   h.gained, h.lost, h.given_to_name, h.given_tasks, h.given_deliveries, h.actor_user_id, h.actor_name
            from public.team_history h
            where h.organization_id = @org_id
              and (@person is null or h.membership_id = @person)
              and (@before is null or h.id < @before)
            order by h.id desc
            limit @limit;
            """);
        load.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value)
            .AddTyped("person", NpgsqlDbType.Uuid, person)
            .AddTyped("before", NpgsqlDbType.Bigint, before)
            .AddTyped("limit", NpgsqlDbType.Integer, HistoryPage + 1);

        var callerId = OrganizationAuthorization.CallerId(user);
        var lines = new List<TeamHistoryLine>();
        await using var reader = await load.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            lines.Add(new TeamHistoryLine(
                reader.GetInt64(0),
                reader.GetFieldValue<DateTimeOffset>(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetGuid(3),
                Text(4),
                reader.IsDBNull(5) ? null : reader.GetGuid(5),
                Text(6),
                reader.GetFieldValue<string[]>(7),
                reader.GetFieldValue<string[]>(8),
                MemberAccess.Describe(reader.GetFieldValue<string[]>(9)),
                MemberAccess.Describe(reader.GetFieldValue<string[]>(10)),
                Text(11),
                reader.IsDBNull(12) ? 0 : reader.GetInt32(12),
                reader.IsDBNull(13) ? 0 : reader.GetInt32(13),
                !reader.IsDBNull(14) && reader.GetGuid(14) == callerId,
                Text(15)));
        }

        return Results.Ok(new TeamHistoryResponse([.. lines.Take(HistoryPage)], lines.Count > HistoryPage));

        string? Text(int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
    }

    // Rules and words --------------------------------------------------------------------------------------

    private const string OwnerByLink = "Owner can't be given by link, because links get passed on. Once they've joined, you can make them an owner.";
    private const string LastOwner = "Make someone else an owner first. A brand always needs one.";
    private const string BeyondYou = "You can't give access you don't have yourself.";

    private static IResult Forbidden(string detail) => Results.Problem(title: "Forbidden", detail: detail, statusCode: StatusCodes.Status403Forbidden);

    private static IResult TeamConflict(string code, string detail) => Results.Problem(
        title: "Conflict", detail: detail, statusCode: StatusCodes.Status409Conflict, extensions: new Dictionary<string, object?> { ["code"] = code });

    private static IResult? MayChange(TeamCaller caller, LockedMember target) =>
        target.UserId == caller.UserId ? Forbidden("You can't do this to yourself. Ask another owner.")
        : target.RoleCodes.Contains(TeamAuthorization.OwnerRole) && !caller.IsOwner ? Forbidden("Only an owner can change an owner.")
        : TeamAuthorization.EvaluateFacilityReach(caller.Places, new FacilityAccessScope(target.AllFacilities, target.FacilityIds))?.ToResult();

    private static Guid[] PlacesToGive(TeamCaller caller) => caller.Places.AllFacilities ? [] : [.. caller.Places.FacilityIds];

    private static IResult? PersonProblem(string? name, string? phone, bool isNew)
    {
        if ((isNew || name is not null) && string.IsNullOrWhiteSpace(name))
        {
            return EndpointHelpers.Invalid(nameof(AddPersonRequest.Name), "Enter their name.");
        }

        return MemberTextValidator.Validate(null, null, phone) is { Count: > 0 }
            ? EndpointHelpers.Invalid(nameof(AddPersonRequest.Phone), "Check this number.")
            : name?.Trim().Length > MemberTextMaxLength
                ? EndpointHelpers.Invalid(nameof(AddPersonRequest.Name), $"Use up to {MemberTextMaxLength} letters.")
                : null;
    }

    private static async Task<bool> OtherOwnerExistsAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid id, CancellationToken cancellationToken) =>
        (await LockOwnerMembershipsAsync(conn, tx, orgId, cancellationToken)).Any(owner => owner.Id != id && owner.Status == Active);

    private static async Task<Guid> OwnMembershipAsync(NpgsqlConnection conn, NpgsqlTransaction tx, TeamCaller caller, CancellationToken cancellationToken)
    {
        await using var find = EndpointHelpers.Sql(conn, tx, """
            select id from public.organization_memberships where organization_id = @org_id and user_id = @user_id;
            """);
        find.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, caller.OrgId).AddTyped("user_id", NpgsqlDbType.Uuid, caller.UserId);
        return (Guid)(await find.ExecuteScalarAsync(cancellationToken))!;
    }
}

public sealed record TeamRoleResponse(Guid Id, string Code, string Name);

/// <param name="Email">What they sign in with. Null until they join by link.</param>
/// <param name="Status">"invited", "active", "paused" or "removed".</param>
/// <param name="Roles">Empty for someone added before brands had roles, who still has what was ticked for them.</param>
/// <param name="Areas">What they can do today, as a level for each access area.</param>
/// <param name="LastSeenAt">When they last opened the panel or an app, to about ten minutes.</param>
/// <param name="LinkEndsAt">When their open link stops. Null with no open link. The link itself is only shown when it's made.</param>
/// <param name="StoppedAt">When they were paused or left. Null while they're in the team.</param>
/// <param name="StoppedBy">Who paused or removed them.</param>
/// <param name="LeftThemselves">They left. Nobody removed them.</param>
public sealed record TeamPersonResponse(
    Guid Id,
    string Name,
    string? Phone,
    string? Email,
    string Status,
    bool IsYou,
    bool IsOwner,
    TeamRoleResponse[] Roles,
    Dictionary<string, string> Areas,
    DateTimeOffset AddedAt,
    DateTimeOffset? JoinedAt,
    DateTimeOffset? LastSeenAt,
    DateTimeOffset? LinkEndsAt,
    DateTimeOffset? StoppedAt,
    string? StoppedBy,
    bool LeftThemselves,
    DeliveryPayRates DeliveryPay);

/// <param name="Code">The end of the link. It can't be read again, only made again.</param>
public sealed record TeamLinkResponse(string Code, DateTimeOffset EndsAt);

public sealed record AddedPersonResponse(TeamPersonResponse Person, TeamLinkResponse Link);

public sealed record AddPersonRequest(string? Name, string? Phone = null, Guid[]? RoleIds = null);

/// <param name="Phone">Left out keeps it. Empty removes it.</param>
/// <param name="RoleIds">The roles they have from now on, in place of the ones they had.</param>
public sealed record ChangePersonRequest(
    string? Name = null, string? Phone = null, Guid[]? RoleIds = null, DeliveryPayRatesRequest? DeliveryPay = null);

/// <param name="TasksTo">Who gets their open tasks: someone's id, "nobody", or for a pause, "keep".</param>
/// <param name="DeliveriesTo">The same, for open deliveries. Left out means "keep" for a pause and "nobody" for a removal.</param>
public sealed record StopPersonRequest(string? TasksTo = null, string? DeliveriesTo = null);

/// <param name="RoleIds">Needed for someone who was removed. Someone paused still has theirs.</param>
public sealed record BringBackRequest(Guid[]? RoleIds = null);

public sealed record WorkTakerResponse(Guid Id, string Name);

/// <param name="TaskTakers">Who can take the tasks. Empty with no tasks, and when it's your own work.</param>
/// <param name="Holds">Cash from customers they still have to bring back.</param>
public sealed record OpenWorkResponse(int Tasks, int Deliveries, WorkTakerResponse[] TaskTakers, WorkTakerResponse[] DeliveryTakers, decimal Holds);

/// <param name="Gained">What the person or role can do since this change, as areas and levels.</param>
/// <param name="ByYou">The reader did it.</param>
public sealed record TeamHistoryLine(
    long Id,
    DateTimeOffset At,
    string Kind,
    Guid? PersonId,
    string? PersonName,
    Guid? RoleId,
    string? RoleName,
    string[] RolesBefore,
    string[] RolesAfter,
    AreaLevel[] Gained,
    AreaLevel[] Lost,
    string? GivenToName,
    int GivenTasks,
    int GivenDeliveries,
    bool ByYou,
    string? ByName);

public sealed record TeamHistoryResponse(TeamHistoryLine[] Lines, bool HasOlder);
