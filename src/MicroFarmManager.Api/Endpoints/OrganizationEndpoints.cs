using System.Security.Claims;
using System.Text.Json;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Settings for the caller's current organization (the tenant resolved from
/// the farm_id claim). Reads are open to any member; writes are gated by the
/// RBAC permission catalog (organization:manage, staff:invite,
/// staff:manage_roles, staff:remove) plus the owner rules in
/// <see cref="MemberChangeGuard"/>.
/// </summary>
public static class OrganizationEndpoints
{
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
            .Produces<List<OrgMemberResponse>>(StatusCodes.Status200OK);

        group.MapPost("/members", InviteOrganizationMemberAsync)
            .WithName("InviteOrganizationMember")
            .RequirePermission("staff:invite")
            .Produces<OrgMemberResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest);

        group.MapPatch("/members/{id:guid}", UpdateOrganizationMemberAsync)
            .WithName("UpdateOrganizationMember")
            .RequirePermission("staff:manage_roles")
            .Produces(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapDelete("/members/{id:guid}", RemoveOrganizationMemberAsync)
            .WithName("RemoveOrganizationMember")
            .RequirePermission("staff:remove")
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

        if (Guid.TryParse(user.FindFirstValue("sub"), out var userId))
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
        CancellationToken cancellationToken)
    {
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
                ) as role_names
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
                roleNames));
        }

        return Results.Ok(members);
    }

    private static async Task<IResult> InviteOrganizationMemberAsync(
        InviteMemberRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IPermissionChecker permissionChecker,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Email))
            return EndpointHelpers.Invalid(nameof(request.Email), "Email is required.");

        var membershipId = Guid.NewGuid();
        var email = request.Email.Trim().ToLowerInvariant();
        if (email.Length > 255 || !System.Net.Mail.MailAddress.TryCreate(email, out var parsedEmail) || parsedEmail.Address != email)
            return EndpointHelpers.Invalid(nameof(request.Email), "Enter a valid email address.");
        if (request.DisplayName?.Trim().Length > 100 || request.JobTitle?.Trim().Length > 100)
            return EndpointHelpers.Invalid(nameof(request.DisplayName), "Display name and job title are limited to 100 characters.");
        var displayName = string.IsNullOrWhiteSpace(request.DisplayName) ? email.Split('@')[0] : request.DisplayName.Trim();
        var roleCode = string.IsNullOrWhiteSpace(request.Role) ? "grower" : request.Role.Trim().ToLowerInvariant();
        Guid.TryParse(user.FindFirstValue("sub"), out var inviterId);

        var callerIsOwner = await permissionChecker.HasRoleAsync(MemberChangeGuard.OwnerRole, cancellationToken).ConfigureAwait(false);
        if (MemberChangeGuard.CheckRoleGrant(callerIsOwner, roleCode) is { } grantError)
        {
            return grantError;
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);

        Guid roleId;
        string roleName;
        await using (var roleCmd = conn.CreateCommand())
        {
            roleCmd.CommandText = """
                select id, name
                from public.roles
                where organization_id = @org_id and code = @code and is_active
                limit 1;
                """;
            roleCmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
            roleCmd.Parameters.AddWithValue("code", NpgsqlDbType.Varchar, roleCode);
            await using var roleReader = await roleCmd.ExecuteReaderAsync(cancellationToken);
            if (!await roleReader.ReadAsync(cancellationToken))
            {
                return EndpointHelpers.Invalid(nameof(request.Role), $"Unknown role '{roleCode}'.");
            }

            roleId = roleReader.GetGuid(0);
            roleName = roleReader.GetString(1);
        }

        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            insert into public.organization_memberships (
                id, organization_id, invited_email, status, display_name, job_title, all_facilities_access,
                invited_at, created_at, updated_at, updated_by_user_id
            ) values (
                @id, @org_id, @email, 'active'::membership_status, @display_name, @job_title, true,
                now(), now(), now(), @inviter_id
            );
        """;
        cmd.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, membershipId);
        cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
        cmd.Parameters.AddWithValue("email", NpgsqlDbType.Varchar, email);
        cmd.Parameters.AddWithValue("display_name", NpgsqlDbType.Varchar, (object?)displayName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("job_title", NpgsqlDbType.Varchar, (object?)request.JobTitle ?? DBNull.Value);
        cmd.Parameters.AddWithValue("inviter_id", NpgsqlDbType.Uuid, inviterId == Guid.Empty ? DBNull.Value : (object)inviterId);
        try
        {
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (PostgresException postgres) when (postgres.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Results.Problem(
                title: "Already a member",
                detail: $"{email} is already a member of this farm or has a pending invite.",
                statusCode: StatusCodes.Status409Conflict);
        }

        await using (var mrCmd = conn.CreateCommand())
        {
            mrCmd.Transaction = tx;
            mrCmd.CommandText = """
                insert into public.membership_roles (id, organization_id, membership_id, role_id, created_at)
                values (@id, @org_id, @membership_id, @role_id, now());
            """;
            mrCmd.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, Guid.NewGuid());
            mrCmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
            mrCmd.Parameters.AddWithValue("membership_id", NpgsqlDbType.Uuid, membershipId);
            mrCmd.Parameters.AddWithValue("role_id", NpgsqlDbType.Uuid, roleId);
            await mrCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);

        return Results.Created($"/api/v1/organization/members/{membershipId}", new OrgMemberResponse(
            membershipId,
            null,
            email,
            "active",
            displayName,
            request.JobTitle,
            true,
            DateTimeOffset.UtcNow,
            [roleCode],
            [roleName]));
    }

    private static async Task<IResult> UpdateOrganizationMemberAsync(
        Guid id,
        UpdateMemberRequest request,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IPermissionChecker permissionChecker,
        CancellationToken cancellationToken)
    {
        var status = request.Status?.Trim().ToLowerInvariant();
        if (status is not (null or "active" or "suspended" or "deactivated"))
        {
            return EndpointHelpers.Invalid(nameof(request.Status), "Status must be active, suspended or deactivated.");
        }

        if (request.DisplayName?.Trim().Length > 100 || request.JobTitle?.Trim().Length > 100)
        {
            return EndpointHelpers.Invalid(nameof(request.DisplayName), "Display name and job title are limited to 100 characters.");
        }

        var roleCode = EndpointHelpers.NullIfBlank(request.Role)?.ToLowerInvariant();

        var callerIsOwner = await permissionChecker.HasRoleAsync(MemberChangeGuard.OwnerRole, cancellationToken).ConfigureAwait(false);
        if (roleCode is not null && MemberChangeGuard.CheckRoleGrant(callerIsOwner, roleCode) is { } grantError)
        {
            return grantError;
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        var target = await LoadMemberTargetAsync(conn, tx, tenant.FarmId.Value, id, cancellationToken).ConfigureAwait(false);
        if (target is null)
        {
            return Results.NotFound();
        }

        var removesAccess = status is "suspended" or "deactivated"
            || (roleCode is not null && roleCode != MemberChangeGuard.OwnerRole && target.HoldsOwnerRole);
        if (MemberChangeGuard.CheckMemberChange(callerIsOwner, target, removesAccess) is { } guardError)
        {
            return guardError;
        }

        if (roleCode is not null)
        {
            Guid? roleId = null;
            await using (var roleCmd = conn.CreateCommand())
            {
                roleCmd.Transaction = tx;
                roleCmd.CommandText = "select id from public.roles where organization_id = @org_id and code = @code and is_active limit 1;";
                roleCmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
                roleCmd.Parameters.AddWithValue("code", NpgsqlDbType.Varchar, roleCode);
                roleId = await roleCmd.ExecuteScalarAsync(cancellationToken) as Guid?;
            }

            if (roleId is null)
            {
                return EndpointHelpers.Invalid(nameof(request.Role), $"Unknown role '{roleCode}'.");
            }

            await using var assignCmd = conn.CreateCommand();
            assignCmd.Transaction = tx;
            assignCmd.CommandText = """
                delete from public.membership_roles where membership_id = @membership_id and organization_id = @org_id;
                insert into public.membership_roles (id, organization_id, membership_id, role_id, created_at)
                values (gen_random_uuid(), @org_id, @membership_id, @role_id, now());
                """;
            assignCmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
            assignCmd.Parameters.AddWithValue("membership_id", NpgsqlDbType.Uuid, id);
            assignCmd.Parameters.AddWithValue("role_id", NpgsqlDbType.Uuid, roleId.Value);
            await assignCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                update public.organization_memberships
                set status = coalesce(@status::membership_status, status),
                    display_name = coalesce(@display_name, display_name),
                    job_title = coalesce(@job_title, job_title),
                    updated_at = now()
                where id = @id and organization_id = @org_id;
            """;
            cmd.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, id);
            cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
            cmd.Parameters.AddWithValue("status", NpgsqlDbType.Text, (object?)status ?? DBNull.Value);
            cmd.Parameters.AddWithValue("display_name", NpgsqlDbType.Varchar, (object?)EndpointHelpers.NullIfBlank(request.DisplayName)?.Trim() ?? DBNull.Value);
            cmd.Parameters.AddWithValue("job_title", NpgsqlDbType.Varchar, (object?)request.JobTitle?.Trim() ?? DBNull.Value);
            var count = await cmd.ExecuteNonQueryAsync(cancellationToken);
            if (count == 0) return Results.NotFound();
        }

        await tx.CommitAsync(cancellationToken);
        return Results.Ok(new { message = "Member updated successfully." });
    }

    private static async Task<IResult> RemoveOrganizationMemberAsync(
        Guid id,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IPermissionChecker permissionChecker,
        CancellationToken cancellationToken)
    {
        var callerIsOwner = await permissionChecker.HasRoleAsync(MemberChangeGuard.OwnerRole, cancellationToken).ConfigureAwait(false);

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        var target = await LoadMemberTargetAsync(conn, tx, tenant.FarmId.Value, id, cancellationToken).ConfigureAwait(false);
        if (target is null)
        {
            return Results.NotFound();
        }

        if (MemberChangeGuard.CheckMemberChange(callerIsOwner, target, removesAccess: true) is { } guardError)
        {
            return guardError;
        }

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            delete from public.membership_roles where membership_id = @id and organization_id = @org_id;
            delete from public.organization_memberships where id = @id and organization_id = @org_id;
        """;
        cmd.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, id);
        cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
        var count = await cmd.ExecuteNonQueryAsync(cancellationToken);
        if (count == 0)
        {
            return Results.NotFound();
        }

        await tx.CommitAsync(cancellationToken);
        return Results.NoContent();
    }

    /// <summary>
    /// Reads the target membership's owner standing inside the caller's
    /// transaction. The organization row is locked first so concurrent member
    /// changes serialize and cannot each see "another owner remains".
    /// </summary>
    private static async Task<MemberTarget?> LoadMemberTargetAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid organizationId,
        Guid membershipId,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            with org_lock as (
                select id from public.organizations where id = @org_id for update
            ),
            owners as (
                select distinct m.id, m.status
                from public.organization_memberships m
                join public.membership_roles mr
                  on mr.membership_id = m.id and mr.organization_id = m.organization_id
                join public.roles r
                  on r.id = mr.role_id and r.organization_id = m.organization_id and r.is_active
                where m.organization_id = @org_id and r.code = 'owner'
            )
            select
                exists (select 1 from owners o where o.id = @id) as holds_owner_role,
                exists (select 1 from owners o where o.id = @id and o.status = 'active') as is_active_owner,
                (select count(*) from owners o where o.id <> @id and o.status = 'active') as other_active_owners
            from public.organization_memberships m
            cross join org_lock
            where m.id = @id and m.organization_id = @org_id;
            """;
        cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, organizationId);
        cmd.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, membershipId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new MemberTarget(reader.GetBoolean(0), reader.GetBoolean(1), reader.GetInt64(2));
    }

    /// <summary>
    /// The hook issues app_roles as a JSON array; JWT bearer may either split
    /// it into one claim per element or keep the raw array, so accept both.
    /// </summary>
    public static bool HasOrgAdminRole(ClaimsPrincipal user)
    {
        foreach (var claim in user.FindAll("app_roles"))
        {
            foreach (var role in ExpandRoles(claim.Value))
            {
                if (role is "owner" or "manager")
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static IEnumerable<string> ExpandRoles(string claimValue)
    {
        if (claimValue.StartsWith("[", StringComparison.Ordinal))
        {
            string[]? parsed = null;
            try
            {
                parsed = JsonSerializer.Deserialize<string[]>(claimValue);
            }
            catch (JsonException)
            {
                // Not JSON after all; treat the raw value as a single role.
            }

            if (parsed is not null)
            {
                return parsed;
            }
        }

        return [claimValue];
    }
}

/// <summary>Owner standing of a membership being changed or removed.</summary>
public sealed record MemberTarget(bool HoldsOwnerRole, bool IsActiveOwner, long OtherActiveOwners);

/// <summary>
/// Owner protections layered on top of the staff:* permissions: managers hold
/// staff:invite/manage_roles/remove too, so without these a manager could mint
/// or remove owners, and any admin could leave the organization ownerless.
/// </summary>
public static class MemberChangeGuard
{
    public const string OwnerRole = "owner";

    public static IResult? CheckRoleGrant(bool callerIsOwner, string roleCode) =>
        roleCode == OwnerRole && !callerIsOwner
            ? Forbidden("Only owners can grant the owner role.")
            : null;

    public static IResult? CheckMemberChange(bool callerIsOwner, MemberTarget target, bool removesAccess)
    {
        if (target.HoldsOwnerRole && !callerIsOwner)
        {
            return Forbidden("Only owners can change or remove another owner.");
        }

        if (removesAccess && target.IsActiveOwner && target.OtherActiveOwners == 0)
        {
            return Results.Problem(
                title: "Last owner",
                detail: "An organization must keep at least one active owner. Make another member an owner first.",
                statusCode: StatusCodes.Status409Conflict);
        }

        return null;
    }

    private static IResult Forbidden(string detail) => Results.Problem(
        title: "Permission denied",
        detail: detail,
        statusCode: StatusCodes.Status403Forbidden);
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

        return errors;
    }

    private static bool IsKnownTimeZone(string timezone)
    {
        try
        {
            _ = TimeZoneInfo.FindSystemTimeZoneById(timezone);
            return true;
        }
        catch (TimeZoneNotFoundException)
        {
            return false;
        }
        catch
        {
            // tz database unavailable in this environment; do not block the write.
            return true;
        }
    }
}

public sealed record UpdateOrganizationRequest
{
    public string? Name { get; init; }

    public string? Timezone { get; init; }

    public string? Currency { get; init; }

    public string? MeasurementSystem { get; init; }
}

public sealed record OrganizationResponse(
    Guid Id,
    string Name,
    string Slug,
    string? LogoUrl,
    string Currency,
    string MeasurementSystem,
    string Timezone,
    string Status)
{
    public static OrganizationResponse From(OrganizationRecord record) => new(
        record.Id,
        record.Name,
        record.Slug,
        record.LogoUrl,
        record.Currency.Trim(),
        record.MeasurementSystem,
        record.Timezone,
        record.Status);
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
    string[] RoleNames);

public sealed record InviteMemberRequest(
    string Email,
    string? DisplayName,
    string? Role,
    string? JobTitle);

public sealed record UpdateMemberRequest(
    string? Status,
    string? DisplayName,
    string? JobTitle,
    string? Role);

