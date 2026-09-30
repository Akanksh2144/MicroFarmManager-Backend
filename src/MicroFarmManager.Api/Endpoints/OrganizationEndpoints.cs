using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Settings and team for the caller's current organization (the tenant
/// resolved from the farm_id claim). Reads are open to any member; settings
/// need organization:manage, and team changes need staff:invite, staff:remove
/// or staff:manage_roles. Only owners may grant, change or remove the owner
/// role, and nobody may grant a role carrying permissions they lack, or
/// facility access beyond their own.
/// </summary>
public static partial class OrganizationEndpoints
{
    private static readonly string[] MemberStatuses = ["active", "suspended", "deactivated"];

    private static readonly string[] StaffPermissions = ["staff:view", "staff:invite", "staff:manage_roles", "staff:remove"];

    public const int MemberTextMaxLength = 100;

    public static IEndpointRouteBuilder MapOrganizationEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/organization").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", GetOrganizationAsync)
            .WithName("GetOrganization")
            .Produces<OrganizationResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPatch("/", UpdateOrganizationAsync)
            .WithName("UpdateOrganization")
            .RequirePermission("organization:manage")
            .Produces<OrganizationResponse>(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/members", GetOrganizationMembersAsync)
            .WithName("ListOrganizationMembers")
            .RequirePermission("staff:view", "staff:invite", "staff:manage_roles", "staff:remove", "tasks:create", "tasks:edit")
            .Produces<List<OrgMemberResponse>>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        group.MapPost("/members", InviteOrganizationMemberAsync)
            .WithName("InviteOrganizationMember")
            .Produces<OrgMemberResponse>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPatch("/members/{id:guid}", UpdateOrganizationMemberAsync)
            .WithName("UpdateOrganizationMember")
            .Produces(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPut("/members/{id:guid}/roles", ReplaceMemberRolesAsync)
            .WithName("ReplaceOrganizationMemberRoles")
            .Produces<MemberRolesResponse>(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapDelete("/members/{id:guid}", RemoveOrganizationMemberAsync)
            .WithName("RemoveOrganizationMember")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        return app;
    }

    private static async Task<IResult> GetOrganizationAsync(
        [FromServices] MicroFarmDbContext db,
        CancellationToken cancellationToken)
    {
        // The global query filter already scopes this to the token's farm_id.
        var organization = await db.Organizations
            .AsNoTracking()
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        return organization is null
            ? Results.NotFound()
            : Results.Ok(OrganizationResponse.From(organization));
    }

    private static async Task<IResult> UpdateOrganizationAsync(
        UpdateOrganizationRequest request,
        ClaimsPrincipal user,
        [FromServices] MicroFarmDbContext db,
        CancellationToken cancellationToken)
    {
        var errors = OrganizationSettingsValidator.Validate(request);
        if (errors.Count != 0)
        {
            return Results.ValidationProblem(errors);
        }

        var organization = await db.Organizations
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (organization is null)
        {
            return Results.NotFound();
        }

        if (request.Name is not null)
        {
            organization.Name = request.Name.Trim();
        }

        if (request.Timezone is not null)
        {
            organization.Timezone = request.Timezone.Trim();
        }

        if (request.Currency is not null)
        {
            organization.Currency = request.Currency.Trim().ToUpperInvariant();
        }

        if (request.MeasurementSystem is not null)
        {
            organization.MeasurementSystem = request.MeasurementSystem.Trim().ToLowerInvariant();
        }

        if (request.LogoUrl is not null)
        {
            organization.LogoUrl = string.IsNullOrWhiteSpace(request.LogoUrl) ? null : request.LogoUrl.Trim();
        }

        if (OrganizationAuthorization.CallerId(user) is { } userId)
        {
            organization.UpdatedByUserId = userId;
        }

        return await EndpointHelpers.SaveAsync(
            db,
            () => Results.Ok(OrganizationResponse.From(organization)),
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult> GetOrganizationMembersAsync(
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IPermissionChecker permissions,
        CancellationToken cancellationToken)
    {
        // Task creators only need to pick an assignee, so they do not see contact details or access.
        var fullView = await permissions.HasAnyPermissionAsync(StaffPermissions, cancellationToken);

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select
                m.id,
                m.user_id,
                m.invited_email,
                m.status::text,
                m.display_name,
                m.job_title,
                m.all_facilities_access,
                m.created_at,
                coalesce(
                    jsonb_agg(distinct r.code order by r.code)
                        filter (where r.code is not null),
                    '[]'::jsonb
                ) as role_codes,
                coalesce(
                    jsonb_agg(distinct r.name order by r.name)
                        filter (where r.name is not null),
                    '[]'::jsonb
                ) as role_names,
                array(
                    select fa.facility_id from public.facility_access fa
                    where fa.membership_id = m.id and fa.organization_id = m.organization_id
                    order by fa.facility_id
                ) as facility_ids
            from public.organization_memberships m
            left join public.membership_roles mr on mr.membership_id = m.id and mr.organization_id = m.organization_id
            left join public.roles r on r.id = mr.role_id and r.is_active
            where m.organization_id = @org_id
            group by m.id
            order by m.created_at;
        """;
        cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);

        var members = new List<OrgMemberResponse>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var roleCodes = JsonSerializer.Deserialize<string[]>(reader.GetFieldValue<string>(8)) ?? [];
            var roleNames = JsonSerializer.Deserialize<string[]>(reader.GetFieldValue<string>(9)) ?? [];
            members.Add(new OrgMemberResponse(
                reader.GetGuid(0),
                reader.IsDBNull(1) ? null : reader.GetGuid(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.GetBoolean(6),
                reader.GetDateTime(7),
                roleCodes,
                roleNames,
                reader.GetFieldValue<Guid[]>(10)));
        }

        return fullView
            ? Results.Ok(members)
            : Results.Ok(members.Select(OrgMemberSummaryResponse.From).ToList());
    }

    private static async Task<IResult> InviteOrganizationMemberAsync(
        InviteMemberRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        var email = request.Email?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!EmailPattern().IsMatch(email) || email.Length > 255)
        {
            return EndpointHelpers.Invalid(nameof(request.Email), "A valid email address is required.");
        }

        if (MemberTextValidator.Validate(request.DisplayName, request.JobTitle) is { Count: > 0 } textErrors)
        {
            return Results.ValidationProblem(textErrors);
        }

        if (OrganizationAuthorization.CallerId(user) is not { } callerId)
        {
            return Results.Unauthorized();
        }

        var orgId = tenant.FarmId.Value;
        var displayName = string.IsNullOrWhiteSpace(request.DisplayName) ? email.Split('@')[0] : request.DisplayName.Trim();
        if (displayName.Length > MemberTextMaxLength)
        {
            displayName = displayName[..MemberTextMaxLength];
        }

        var jobTitle = EndpointHelpers.TrimOrNull(request.JobTitle);
        var roleCode = string.IsNullOrWhiteSpace(request.Role) ? "grower" : request.Role.Trim().ToLowerInvariant();

        try
        {
            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var transaction = await conn.BeginTransactionAsync(cancellationToken);

            var callerRoles = await OrganizationAuthorization.GetCallerRolesAsync(conn, transaction, orgId, callerId, cancellationToken);
            var callerPermissions = await TeamAuthorization.GetCallerPermissionsAsync(conn, transaction, orgId, callerId, cancellationToken);
            var roles = await LoadRolesAsync(conn, transaction, orgId, [roleCode], cancellationToken);
            if (!roles.TryGetValue(roleCode, out var role))
            {
                return EndpointHelpers.Invalid(nameof(request.Role), $"Unknown role '{roleCode}'.");
            }

            if (TeamAuthorization.EvaluateInvite(callerRoles.Contains(TeamAuthorization.OwnerRole), callerPermissions, role.Grant) is { } violation)
            {
                return violation.ToResult();
            }

            var allFacilities = request.AllFacilities ?? true;
            var callerScope = await TeamAuthorization.GetCallerFacilityScopeAsync(conn, transaction, orgId, callerId, cancellationToken);
            var activeFacilities = allFacilities ? new HashSet<Guid>() : await LoadActiveFacilityIdsAsync(conn, transaction, orgId, cancellationToken);
            var grant = TeamAuthorization.EvaluateFacilityGrant(callerScope, allFacilities, request.FacilityIds, activeFacilities);
            if (grant.Violation is { } facilityViolation)
            {
                return facilityViolation.ToResult();
            }

            var membershipId = Guid.NewGuid();
            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = transaction;
                cmd.CommandText = """
                    insert into public.organization_memberships (
                        id, organization_id, invited_email, status, display_name, job_title, all_facilities_access,
                        invited_at, updated_by_user_id
                    ) values (
                        @id, @org_id, @email, 'pending_invite'::membership_status, @display_name, @job_title, @all_facilities,
                        now(), @inviter_id
                    );
                    """;
                cmd.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, membershipId);
                cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, orgId);
                cmd.Parameters.AddWithValue("email", NpgsqlDbType.Varchar, email);
                cmd.Parameters.AddWithValue("display_name", NpgsqlDbType.Varchar, displayName);
                cmd.Parameters.AddWithValue("job_title", NpgsqlDbType.Varchar, (object?)jobTitle ?? DBNull.Value);
                cmd.Parameters.AddWithValue("all_facilities", NpgsqlDbType.Boolean, grant.AllFacilities);
                cmd.Parameters.AddWithValue("inviter_id", NpgsqlDbType.Uuid, callerId);
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await InsertMembershipRolesAsync(conn, transaction, orgId, membershipId, [role.Id], cancellationToken);
            await ReplaceFacilityAccessAsync(conn, transaction, orgId, membershipId, grant.FacilityIds, cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return Results.Created($"/api/v1/organization/members/{membershipId}", new OrgMemberResponse(
                membershipId,
                null,
                email,
                "pending_invite",
                displayName,
                jobTitle,
                grant.AllFacilities,
                DateTimeOffset.UtcNow,
                [roleCode],
                [role.Name],
                grant.FacilityIds));
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Results.Problem(
                title: "Already a member",
                detail: $"{email} is already a member of or invited to this organization.",
                statusCode: StatusCodes.Status409Conflict);
        }
        catch (PostgresException exception)
        {
            return EndpointHelpers.DatabaseProblem(exception);
        }
    }

    private static async Task<IResult> UpdateOrganizationMemberAsync(
        Guid id,
        UpdateMemberRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        var status = request.Status?.Trim().ToLowerInvariant();
        if (status is not null && !MemberStatuses.Contains(status))
        {
            return EndpointHelpers.Invalid(
                nameof(request.Status),
                $"Status must be one of: {string.Join(", ", MemberStatuses)}.");
        }

        if (request.DisplayName is not null && string.IsNullOrWhiteSpace(request.DisplayName))
        {
            return EndpointHelpers.Invalid(nameof(request.DisplayName), "Display name cannot be empty.");
        }

        if (MemberTextValidator.Validate(request.DisplayName, request.JobTitle) is { Count: > 0 } textErrors)
        {
            return Results.ValidationProblem(textErrors);
        }

        if (OrganizationAuthorization.CallerId(user) is not { } callerId)
        {
            return Results.Unauthorized();
        }

        var orgId = tenant.FarmId.Value;
        try
        {
            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var transaction = await conn.BeginTransactionAsync(cancellationToken);

            var (target, denial) = await LockMemberChangeAsync(
                conn, transaction, orgId, callerId, id, "staff:manage_roles",
                targetLosesActiveStatus: status is not null && status != "active",
                cancellationToken);
            if (denial is not null)
            {
                return denial;
            }

            FacilityGrantDecision? grant = null;
            if (request.AllFacilities is not null || request.FacilityIds is not null)
            {
                var allFacilities = request.AllFacilities ?? false;
                var callerScope = await TeamAuthorization.GetCallerFacilityScopeAsync(conn, transaction, orgId, callerId, cancellationToken);
                var activeFacilities = allFacilities ? new HashSet<Guid>() : await LoadActiveFacilityIdsAsync(conn, transaction, orgId, cancellationToken);
                grant = TeamAuthorization.EvaluateFacilityGrant(
                    callerScope,
                    allFacilities,
                    request.FacilityIds,
                    activeFacilities,
                    new FacilityAccessScope(target!.AllFacilities, target.FacilityIds));
                if (grant.Violation is { } facilityViolation)
                {
                    return facilityViolation.ToResult();
                }

                await ReplaceFacilityAccessAsync(conn, transaction, orgId, id, grant.FacilityIds, cancellationToken);
            }

            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = transaction;
                cmd.CommandText = """
                    update public.organization_memberships
                    set status = coalesce(@status::membership_status, status),
                        display_name = coalesce(@display_name, display_name),
                        job_title = case when @job_title_set then @job_title else job_title end,
                        all_facilities_access = coalesce(@all_facilities, all_facilities_access),
                        updated_by_user_id = @caller_id
                    where id = @id and organization_id = @org_id;
                    """;
                cmd.Parameters.AddWithValue("all_facilities", NpgsqlDbType.Boolean, (object?)grant?.AllFacilities ?? DBNull.Value);
                cmd.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, id);
                cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, orgId);
                cmd.Parameters.AddWithValue("caller_id", NpgsqlDbType.Uuid, callerId);
                cmd.Parameters.AddWithValue("status", NpgsqlDbType.Text, (object?)status ?? DBNull.Value);
                cmd.Parameters.AddWithValue("display_name", NpgsqlDbType.Varchar, (object?)request.DisplayName?.Trim() ?? DBNull.Value);
                cmd.Parameters.AddWithValue("job_title_set", NpgsqlDbType.Boolean, request.JobTitle is not null);
                cmd.Parameters.AddWithValue("job_title", NpgsqlDbType.Varchar, (object?)EndpointHelpers.TrimOrNull(request.JobTitle) ?? DBNull.Value);
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            if (target!.UserId is { } changedUserId)
            {
            }

            return Results.Ok(new { message = "Member updated successfully." });
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.CheckViolation && status is not null)
        {
            return EndpointHelpers.Invalid(
                nameof(request.Status),
                "A pending invite cannot change status until the invited person accepts it.");
        }
        catch (PostgresException exception)
        {
            return EndpointHelpers.DatabaseProblem(exception);
        }
    }

    private static async Task<IResult> ReplaceMemberRolesAsync(
        Guid id,
        ReplaceMemberRolesRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        var requested = (request.RoleCodes ?? [])
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (requested.Length == 0)
        {
            return EndpointHelpers.Invalid(nameof(request.RoleCodes), "A member needs at least one role.");
        }

        if (OrganizationAuthorization.CallerId(user) is not { } callerId)
        {
            return Results.Unauthorized();
        }

        var orgId = tenant.FarmId.Value;
        try
        {
            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var transaction = await conn.BeginTransactionAsync(cancellationToken);

            var roles = await LoadRolesAsync(conn, transaction, orgId, requested, cancellationToken);
            var unknown = requested.Where(c => !roles.ContainsKey(c)).ToArray();
            if (unknown.Length > 0)
            {
                return EndpointHelpers.Invalid(nameof(request.RoleCodes), $"Unknown role(s): {string.Join(", ", unknown)}.");
            }

            var owners = await LockOwnerMembershipsAsync(conn, transaction, orgId, cancellationToken);
            var target = await LockTargetAsync(conn, transaction, orgId, id, cancellationToken);
            if (target is null)
            {
                return Results.NotFound();
            }

            var callerRoles = await OrganizationAuthorization.GetCallerRolesAsync(conn, transaction, orgId, callerId, cancellationToken);
            var callerPermissions = await TeamAuthorization.GetCallerPermissionsAsync(conn, transaction, orgId, callerId, cancellationToken);

            var added = requested.Where(c => !target.RoleCodes.Contains(c)).Select(c => roles[c]).ToList();
            var removed = target.RoleCodes.Where(c => !requested.Contains(c)).ToList();

            var violation = TeamAuthorization.EvaluateRoleChange(
                isSelf: target.UserId == callerId,
                callerIsOwner: callerRoles.Contains(TeamAuthorization.OwnerRole),
                callerPermissions,
                target.RoleCodes,
                added.Select(r => r.Grant).ToList(),
                removed,
                targetIsActive: target.Status == "active",
                otherActiveOwnerExists: owners.Any(o => o.Id != id && o.Status == "active"));
            if (violation is not null)
            {
                return violation.ToResult();
            }

            if (removed.Count > 0)
            {
                await using var delete = conn.CreateCommand();
                delete.Transaction = transaction;
                delete.CommandText = """
                    delete from public.membership_roles mr
                    using public.roles r
                    where mr.membership_id = @membership_id
                      and mr.organization_id = @org_id
                      and r.id = mr.role_id
                      and r.organization_id = mr.organization_id
                      and r.code = any(@codes);
                    """;
                delete.Parameters.AddWithValue("membership_id", NpgsqlDbType.Uuid, id);
                delete.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, orgId);
                delete.Parameters.AddWithValue("codes", NpgsqlDbType.Array | NpgsqlDbType.Text, removed.ToArray());
                await delete.ExecuteNonQueryAsync(cancellationToken);
            }

            if (added.Count > 0)
            {
                await InsertMembershipRolesAsync(conn, transaction, orgId, id, added.Select(r => r.Id).ToArray(), cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            if (target.UserId is { } changedUserId)
            {
            }

            var ordered = requested.Order(StringComparer.Ordinal).ToArray();
            return Results.Ok(new MemberRolesResponse(id, ordered, ordered.Select(c => roles[c].Name).ToArray()));
        }
        catch (PostgresException exception)
        {
            return EndpointHelpers.DatabaseProblem(exception);
        }
    }

    private static async Task<IResult> RemoveOrganizationMemberAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } callerId)
        {
            return Results.Unauthorized();
        }

        var orgId = tenant.FarmId.Value;
        try
        {
            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var transaction = await conn.BeginTransactionAsync(cancellationToken);

            var (target, denial) = await LockMemberChangeAsync(
                conn, transaction, orgId, callerId, id, "staff:remove", targetLosesActiveStatus: true, cancellationToken);
            if (denial is not null)
            {
                return denial;
            }

            // membership_roles rows go with the membership via ON DELETE CASCADE.
            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = transaction;
                cmd.CommandText = "delete from public.organization_memberships where id = @id and organization_id = @org_id;";
                cmd.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, id);
                cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, orgId);
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            if (target!.UserId is { } removedUserId)
            {
            }

            return Results.NoContent();
        }
        catch (PostgresException exception)
        {
            return EndpointHelpers.DatabaseProblem(exception);
        }
    }

    /// <summary>
    /// Locks every owner membership, then the target, in that order so
    /// concurrent team changes serialize and cannot both remove the last owner.
    /// </summary>
    private static async Task<(LockedMember? Target, IResult? Denial)> LockMemberChangeAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid callerId,
        Guid membershipId,
        string requiredPermission,
        bool targetLosesActiveStatus,
        CancellationToken cancellationToken)
    {
        var owners = await LockOwnerMembershipsAsync(conn, transaction, orgId, cancellationToken);
        var target = await LockTargetAsync(conn, transaction, orgId, membershipId, cancellationToken);
        if (target is null)
        {
            return (null, Results.NotFound());
        }

        var callerRoles = await OrganizationAuthorization.GetCallerRolesAsync(conn, transaction, orgId, callerId, cancellationToken);
        var callerPermissions = await TeamAuthorization.GetCallerPermissionsAsync(conn, transaction, orgId, callerId, cancellationToken);

        var violation = TeamAuthorization.EvaluateMemberChange(
            isSelf: target.UserId == callerId,
            callerPermissions,
            requiredPermission,
            callerIsOwner: callerRoles.Contains(TeamAuthorization.OwnerRole),
            targetIsOwner: target.RoleCodes.Contains(TeamAuthorization.OwnerRole),
            targetIsActive: target.Status == "active",
            targetLosesActiveStatus,
            otherActiveOwnerExists: owners.Any(o => o.Id != membershipId && o.Status == "active"));

        return violation is null ? (target, null) : (target, violation.ToResult());
    }

    private static async Task<List<(Guid Id, string Status)>> LockOwnerMembershipsAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction transaction,
        Guid orgId,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            select m.id, m.status::text
            from public.organization_memberships m
            where m.organization_id = @org_id
              and exists (
                  select 1
                  from public.membership_roles mr
                  join public.roles r on r.id = mr.role_id and r.organization_id = mr.organization_id
                  where mr.membership_id = m.id and r.code = 'owner'
              )
            order by m.id
            for update of m;
            """;
        cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, orgId);

        var owners = new List<(Guid, string)>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            owners.Add((reader.GetGuid(0), reader.GetString(1)));
        }

        return owners;
    }

    private static async Task<LockedMember?> LockTargetAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid membershipId,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            select
                m.user_id,
                m.status::text,
                coalesce(
                    (select array_agg(r.code::text)
                     from public.membership_roles mr
                     join public.roles r on r.id = mr.role_id and r.organization_id = mr.organization_id
                     where mr.membership_id = m.id),
                    '{}'::text[]),
                m.all_facilities_access,
                array(
                    select fa.facility_id from public.facility_access fa
                    where fa.membership_id = m.id and fa.organization_id = m.organization_id)
            from public.organization_memberships m
            where m.id = @id and m.organization_id = @org_id
            for update of m;
            """;
        cmd.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, membershipId);
        cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, orgId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new LockedMember(
            reader.IsDBNull(0) ? null : reader.GetGuid(0),
            reader.GetString(1),
            reader.GetFieldValue<string[]>(2).ToHashSet(StringComparer.Ordinal),
            reader.GetBoolean(3),
            reader.GetFieldValue<Guid[]>(4));
    }

    private static async Task<HashSet<Guid>> LoadActiveFacilityIdsAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction transaction,
        Guid orgId,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "select id from public.facilities where organization_id = @org_id and is_active;";
        cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, orgId);

        var ids = new HashSet<Guid>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    /// <summary>Makes the member's facility_access rows exactly <paramref name="facilityIds"/> (none for all-facilities members).</summary>
    private static async Task ReplaceFacilityAccessAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid membershipId,
        Guid[] facilityIds,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            delete from public.facility_access
            where membership_id = @membership_id and organization_id = @org_id and not (facility_id = any(@facility_ids));
            insert into public.facility_access (organization_id, membership_id, facility_id)
            select @org_id, @membership_id, unnest(@facility_ids)
            on conflict (membership_id, facility_id) do nothing;
            """;
        cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, orgId);
        cmd.Parameters.AddWithValue("membership_id", NpgsqlDbType.Uuid, membershipId);
        cmd.Parameters.AddWithValue("facility_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, facilityIds);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<Dictionary<string, OrgRole>> LoadRolesAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction transaction,
        Guid orgId,
        string[] codes,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            select r.id, r.code::text, r.name,
                   coalesce(array_agg(distinct p.code::text) filter (where p.code is not null), '{}'::text[])
            from public.roles r
            left join public.role_permissions rp on rp.role_id = r.id and rp.organization_id = r.organization_id
            left join public.permissions p on p.id = rp.permission_id
            where r.organization_id = @org_id and r.is_active and r.code = any(@codes)
            group by r.id;
            """;
        cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, orgId);
        cmd.Parameters.AddWithValue("codes", NpgsqlDbType.Array | NpgsqlDbType.Text, codes);

        var roles = new Dictionary<string, OrgRole>(StringComparer.Ordinal);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var code = reader.GetString(1);
            roles[code] = new OrgRole(reader.GetGuid(0), reader.GetString(2), new RoleGrant(code, reader.GetFieldValue<string[]>(3)));
        }

        return roles;
    }

    private static async Task InsertMembershipRolesAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid membershipId,
        Guid[] roleIds,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            insert into public.membership_roles (organization_id, membership_id, role_id)
            select @org_id, @membership_id, unnest(@role_ids)
            on conflict do nothing;
            """;
        cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, orgId);
        cmd.Parameters.AddWithValue("membership_id", NpgsqlDbType.Uuid, membershipId);
        cmd.Parameters.AddWithValue("role_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, roleIds);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private sealed record LockedMember(Guid? UserId, string Status, HashSet<string> RoleCodes, bool AllFacilities, Guid[] FacilityIds);

    private sealed record OrgRole(Guid Id, string Name, RoleGrant Grant);

    [GeneratedRegex("^[a-z0-9._%+-]+@[a-z0-9.-]+\\.[a-z]{2,}$")]
    private static partial Regex EmailPattern();
}

/// <summary>display_name and job_title are varchar(100).</summary>
public static class MemberTextValidator
{
    public static Dictionary<string, string[]> Validate(string? displayName, string? jobTitle)
    {
        var errors = new Dictionary<string, string[]>();
        if (displayName is not null && displayName.Trim().Length > OrganizationEndpoints.MemberTextMaxLength)
        {
            errors["DisplayName"] = [$"Display name must be at most {OrganizationEndpoints.MemberTextMaxLength} characters."];
        }

        if (jobTitle is not null && jobTitle.Trim().Length > OrganizationEndpoints.MemberTextMaxLength)
        {
            errors["JobTitle"] = [$"Job title must be at most {OrganizationEndpoints.MemberTextMaxLength} characters."];
        }

        return errors;
    }
}

public static class OrganizationSettingsValidator
{
    public static Dictionary<string, string[]> Validate(UpdateOrganizationRequest request)
    {
        var errors = new Dictionary<string, string[]>();

        if (request.Name is not null && string.IsNullOrWhiteSpace(request.Name))
        {
            errors[nameof(request.Name)] = ["Name cannot be empty."];
        }

        if (request.Timezone is not null)
        {
            var timezone = request.Timezone.Trim();
            if (timezone.Length is 0 or > 100 || !IsKnownTimeZone(timezone))
            {
                errors[nameof(request.Timezone)] = ["Timezone must be a valid IANA time zone."];
            }
        }

        if (request.Currency is not null && request.Currency.Trim().Length != 3)
        {
            errors[nameof(request.Currency)] = ["Currency must be a 3-letter ISO code."];
        }

        var measurementSystem = request.MeasurementSystem?.Trim().ToLowerInvariant();
        if (request.MeasurementSystem is not null && measurementSystem is not ("metric" or "imperial"))
        {
            errors[nameof(request.MeasurementSystem)] = ["Measurement system must be metric or imperial."];
        }

        if (!string.IsNullOrWhiteSpace(request.LogoUrl)
            && (request.LogoUrl.Trim().Length > 2048
                || !Uri.TryCreate(request.LogoUrl.Trim(), UriKind.Absolute, out var logo)
                || logo.Scheme is not ("http" or "https")))
        {
            errors[nameof(request.LogoUrl)] = ["Logo URL must be an absolute http or https URL."];
        }

        return errors;
    }

    private static bool IsKnownTimeZone(string timezone) => FarmCalendar.IsKnownTimeZone(timezone);
}

public sealed record UpdateOrganizationRequest
{
    public string? Name { get; init; }

    public string? Timezone { get; init; }

    public string? Currency { get; init; }

    public string? MeasurementSystem { get; init; }

    /// <summary>Absolute http(s) URL; an empty string clears the logo.</summary>
    public string? LogoUrl { get; init; }
}

public sealed record OrganizationResponse(
    Guid Id,
    string Name,
    string Slug,
    string? LogoUrl,
    string Currency,
    string MeasurementSystem,
    string Timezone,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static OrganizationResponse From(OrganizationRecord record) => new(
        record.Id,
        record.Name,
        record.Slug,
        record.LogoUrl,
        record.Currency.Trim(),
        record.MeasurementSystem,
        record.Timezone,
        record.Status,
        record.CreatedAt,
        record.UpdatedAt);
}

public sealed record OrgMemberResponse(
    Guid Id,
    Guid? UserId,
    string Email,
    string Status,
    string? DisplayName,
    string? JobTitle,
    bool AllFacilitiesAccess,
    DateTimeOffset CreatedAt,
    string[] Roles,
    string[] RoleNames,
    Guid[] FacilityIds);

/// <summary>The member list for callers without staff permissions: enough to pick a task assignee.</summary>
public sealed record OrgMemberSummaryResponse(
    Guid Id,
    Guid? UserId,
    string Status,
    string? DisplayName,
    string? JobTitle,
    string[] Roles,
    string[] RoleNames)
{
    public static OrgMemberSummaryResponse From(OrgMemberResponse member) => new(
        member.Id,
        member.UserId,
        member.Status,
        member.DisplayName,
        member.JobTitle,
        member.Roles,
        member.RoleNames);
}

/// <param name="AllFacilities">Defaults to true when omitted.</param>
/// <param name="FacilityIds">Required, non-empty, when <paramref name="AllFacilities"/> is false.</param>
public sealed record InviteMemberRequest(
    string Email,
    string? DisplayName,
    string? Role,
    string? JobTitle,
    bool? AllFacilities = null,
    Guid[]? FacilityIds = null);

/// <param name="AllFacilities">Facility access is unchanged when this and <paramref name="FacilityIds"/> are both omitted.</param>
public sealed record UpdateMemberRequest(
    string? Status,
    string? DisplayName,
    string? JobTitle,
    bool? AllFacilities = null,
    Guid[]? FacilityIds = null);

public sealed record ReplaceMemberRolesRequest(string[]? RoleCodes);

public sealed record MemberRolesResponse(Guid Id, string[] Roles, string[] RoleNames);
