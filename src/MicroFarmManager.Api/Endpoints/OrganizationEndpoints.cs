using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Orders;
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
/// or staff:manage_roles. Members are owners (full access) or carry the access
/// areas ticked for them (see <see cref="MemberAccess"/>). Only owners may make,
/// change or remove an owner, and nobody may give access or facilities beyond
/// their own.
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

        group.MapPost("/members/{id:guid}/invite-email", ResendInviteAsync)
            .WithName("ResendOrganizationInvite")
            .RequirePermission("staff:invite")
            .Produces<InviteEmailResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapPatch("/members/{id:guid}", UpdateOrganizationMemberAsync)
            .WithName("UpdateOrganizationMember")
            .Produces(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/access-areas", GetAccessCatalogAsync)
            .WithName("GetAccessCatalog")
            .RequirePermission(StaffPermissions)
            .Produces<AccessCatalogResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        group.MapGet("/members/{id:guid}/access", GetMemberAccessAsync)
            .WithName("GetOrganizationMemberAccess")
            .RequirePermission(StaffPermissions)
            .Produces<MemberAccessResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPut("/members/{id:guid}/access", ReplaceMemberAccessAsync)
            .WithName("ReplaceOrganizationMemberAccess")
            .Produces<MemberAccessResponse>(StatusCodes.Status200OK)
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
        var found = await db.Organizations
            .AsNoTracking()
            .Select(organization => new
            {
                Organization = organization,
                Place = db.Facilities
                    .Where(place => place.OrganizationId == organization.Id && place.IsActive)
                    .OrderByDescending(place => place.IsPrimary)
                    .ThenBy(place => place.CreatedAt)
                    .Select(place => new { place.StateProvince, place.PostalCode })
                    .FirstOrDefault(),
            })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        return found is null
            ? Results.NotFound()
            : Results.Ok(OrganizationResponse.From(found.Organization) with
            {
                HomeState = Gstin.HomeState(
                    found.Organization.GstType, found.Organization.TaxId, found.Place?.StateProvince, found.Place?.PostalCode),
            });
    }

    private static async Task<IResult> UpdateOrganizationAsync(
        UpdateOrganizationRequest request,
        ClaimsPrincipal user,
        [FromServices] MicroFarmDbContext db,
        [FromServices] IPermissionChecker permissions,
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

        if (request.HeroImageUrl is not null)
        {
            organization.HeroImageUrl = string.IsNullOrWhiteSpace(request.HeroImageUrl) ? null : request.HeroImageUrl.Trim();
        }

        // The form sends every box, so only a changed one needs the extra permission.
        if (request.UpiId is not null && EndpointHelpers.TrimOrNull(request.UpiId) is var upiId && upiId != organization.UpiId)
        {
            if (!await permissions.HasPermissionAsync(MoneySettings.Payments, cancellationToken).ConfigureAwait(false))
            {
                return PermissionAuthorizationExtensions.PermissionDenied(MoneySettings.Payments);
            }

            organization.UpiId = upiId;
        }

        if (request.Tagline is not null)
        {
            organization.Tagline = EndpointHelpers.TrimOrNull(request.Tagline);
        }

        if (request.ContactPhone is not null)
        {
            organization.ContactPhone = EndpointHelpers.TrimOrNull(request.ContactPhone);
        }

        if (request.ContactEmail is not null)
        {
            organization.ContactEmail = EndpointHelpers.TrimOrNull(request.ContactEmail)?.ToLowerInvariant();
        }

        if (request.TaxId is not null && EndpointHelpers.TrimOrNull(request.TaxId)?.ToUpperInvariant() is var taxId && taxId != organization.TaxId)
        {
            if (!await permissions.HasPermissionAsync(MoneySettings.Gst, cancellationToken).ConfigureAwait(false))
            {
                return PermissionAuthorizationExtensions.PermissionDenied(MoneySettings.Gst);
            }

            organization.TaxId = taxId;
        }

        if (request.Fssai is not null)
        {
            organization.Fssai = EndpointHelpers.TrimOrNull(request.Fssai);
        }

        if (request.DefaultTaxRatePercent is { } taxRate)
        {
            organization.DefaultTaxRatePercent = taxRate;
        }

        if (request.OrderCode is not null)
        {
            organization.OrderCode = request.OrderCode.Trim().ToLowerInvariant();
        }

        if (string.Equals(request.BrandedAppStatus, "pending", StringComparison.OrdinalIgnoreCase))
        {
            if (organization.BrandedAppStatus == "active")
            {
                return EndpointHelpers.Invalid(nameof(request.BrandedAppStatus), "The branded app add-on is already on.");
            }

            organization.BrandedAppStatus = "pending";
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
                ) as facility_ids,
                m.phone,
                m.notes,
                array(select code::text from private.membership_permission_codes(m.id) as code) as permission_codes,
                m.delivery_pay_per_km_minor,
                m.delivery_pay_per_stop_minor,
                m.delivery_pay_combine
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
            var isOwner = roleCodes.Contains(TeamAuthorization.OwnerRole);
            var permissionCodes = reader.GetFieldValue<string[]>(13).ToHashSet(StringComparer.Ordinal);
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
                reader.GetFieldValue<Guid[]>(10),
                reader.IsDBNull(11) ? null : reader.GetString(11),
                reader.IsDBNull(12) ? null : reader.GetString(12),
                isOwner,
                isOwner ? MemberAccess.FullLevels() : MemberAccess.LevelsOf(permissionCodes),
                DeliveryPayPerKmMinor: reader.IsDBNull(14) ? null : reader.GetInt32(14),
                DeliveryPayPerStopMinor: reader.IsDBNull(15) ? null : reader.GetInt32(15),
                DeliveryPayCombine: reader.IsDBNull(16) ? DeliveryTripEarnings.CombineSum : reader.GetString(16)));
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
        [FromServices] IInviteEmailSender inviteEmails,
        CancellationToken cancellationToken)
    {
        var email = request.Email?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!EmailPattern().IsMatch(email) || email.Length > 255)
        {
            return EndpointHelpers.Invalid(nameof(request.Email), "A valid email address is required.");
        }

        if (MemberTextValidator.Validate(request.DisplayName, request.JobTitle, request.Phone, request.Notes) is { Count: > 0 } textErrors)
        {
            return Results.ValidationProblem(textErrors);
        }

        if (DeliveryPayValidator.Validate(request.DeliveryPay) is { Count: > 0 } payErrors)
        {
            return Results.ValidationProblem(payErrors);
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
        var phone = EndpointHelpers.TrimOrNull(request.Phone);
        var notes = EndpointHelpers.TrimOrNull(request.Notes);
        var deliveryPay = DeliveryPayValidator.Normalize(request.DeliveryPay);
        var makeOwner = request.Owner == true;
        var areas = request.Areas ?? new Dictionary<string, string>();
        if (MemberAccess.ValidateAreas(areas) is { } areaViolation)
        {
            return areaViolation.ToResult();
        }

        try
        {
            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var transaction = await conn.BeginTransactionAsync(cancellationToken);

            var callerRoles = await OrganizationAuthorization.GetCallerRolesAsync(conn, transaction, orgId, callerId, cancellationToken);
            var callerPermissions = await TeamAuthorization.GetCallerPermissionsAsync(conn, transaction, orgId, callerId, cancellationToken);
            OrgRole? ownerRole = null;
            if (makeOwner)
            {
                var roles = await LoadRolesAsync(conn, transaction, orgId, [TeamAuthorization.OwnerRole], cancellationToken);
                ownerRole = roles.GetValueOrDefault(TeamAuthorization.OwnerRole);
                if (ownerRole is null)
                {
                    return EndpointHelpers.Invalid(nameof(request.Owner), "This organization has no owner role.");
                }
            }

            var invitedGrant = ownerRole?.Grant ?? new RoleGrant(MemberRoleCode, []);
            if (TeamAuthorization.EvaluateInvite(callerRoles.Contains(TeamAuthorization.OwnerRole), callerPermissions, invitedGrant) is { } violation)
            {
                return violation.ToResult();
            }

            var effective = makeOwner
                ? ownerRole!.Grant.Permissions.ToHashSet(StringComparer.Ordinal)
                : MemberAccess.ComputeEffective(new HashSet<string>(), [], [], areas, reset: true);
            string[] grants = makeOwner ? [] : effective.Order(StringComparer.Ordinal).ToArray();
            if (MemberAccess.EvaluateAccessChange(
                    isSelf: false,
                    callerPermissions,
                    targetIsOwner: makeOwner,
                    hasAdjustments: false,
                    currentEffective: new HashSet<string>(),
                    newEffective: effective,
                    requireManageRoles: false) is { } accessViolation)
            {
                return accessViolation.ToResult();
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
                        id, organization_id, invited_email, status, display_name, job_title, phone, notes,
                        all_facilities_access, invited_at, updated_by_user_id,
                        delivery_pay_per_km_minor, delivery_pay_per_stop_minor, delivery_pay_combine
                    ) values (
                        @id, @org_id, @email, 'pending_invite'::membership_status, @display_name, @job_title, @phone, @notes,
                        @all_facilities, now(), @inviter_id,
                        @pay_per_km, @pay_per_stop, @pay_combine
                    );
                    """;
                cmd.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, membershipId);
                cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, orgId);
                cmd.Parameters.AddWithValue("email", NpgsqlDbType.Varchar, email);
                cmd.Parameters.AddWithValue("display_name", NpgsqlDbType.Varchar, displayName);
                cmd.Parameters.AddWithValue("job_title", NpgsqlDbType.Varchar, (object?)jobTitle ?? DBNull.Value);
                cmd.Parameters.AddWithValue("phone", NpgsqlDbType.Varchar, (object?)phone ?? DBNull.Value);
                cmd.Parameters.AddWithValue("notes", NpgsqlDbType.Text, (object?)notes ?? DBNull.Value);
                cmd.Parameters.AddWithValue("all_facilities", NpgsqlDbType.Boolean, grant.AllFacilities);
                cmd.Parameters.AddWithValue("inviter_id", NpgsqlDbType.Uuid, callerId);
                cmd.Parameters.AddWithValue("pay_per_km", NpgsqlDbType.Integer, (object?)deliveryPay.PerKmMinor ?? DBNull.Value);
                cmd.Parameters.AddWithValue("pay_per_stop", NpgsqlDbType.Integer, (object?)deliveryPay.PerStopMinor ?? DBNull.Value);
                cmd.Parameters.AddWithValue("pay_combine", NpgsqlDbType.Text, deliveryPay.Combine);
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            if (ownerRole is not null)
            {
                await InsertMembershipRolesAsync(conn, transaction, orgId, membershipId, [ownerRole.Id], cancellationToken);
            }

            await ReplaceFacilityAccessAsync(conn, transaction, orgId, membershipId, grant.FacilityIds, cancellationToken);
            await ReplaceAdjustmentsAsync(conn, transaction, orgId, membershipId, callerId, grants, [], cancellationToken);
            await TeamHistory.AddPersonAsync(
                conn, transaction, orgId, callerId, TeamEvents.PersonAdded, membershipId,
                AccessChange.None with { RolesAfter = ownerRole is null ? [] : [ownerRole.Name], After = effective }, cancellationToken);
            var organizationName = await LoadOrganizationNameAsync(conn, transaction, orgId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            // The invite stands even if the email fails; the response says so and Resend retries.
            var emailResult = await inviteEmails.SendAsync(email, organizationName, CancellationToken.None);

            return Results.Created($"/api/v1/organization/members/{membershipId}", new OrgMemberResponse(
                membershipId,
                null,
                email,
                "pending_invite",
                displayName,
                jobTitle,
                grant.AllFacilities,
                DateTimeOffset.UtcNow,
                ownerRole is null ? [] : [TeamAuthorization.OwnerRole],
                ownerRole is null ? [] : [ownerRole.Name],
                grant.FacilityIds,
                phone,
                notes,
                makeOwner,
                makeOwner ? MemberAccess.FullLevels() : MemberAccess.LevelsOf(effective),
                InviteEmailCode(emailResult),
                DeliveryPayPerKmMinor: deliveryPay.PerKmMinor,
                DeliveryPayPerStopMinor: deliveryPay.PerStopMinor,
                DeliveryPayCombine: deliveryPay.Combine));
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

    /// <summary>Emails a pending invite again and restarts its 30-day window.</summary>
    private static async Task<IResult> ResendInviteAsync(
        Guid id,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IInviteEmailSender inviteEmails,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        string email;
        string organizationName;
        await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken))
        {
            await using var transaction = await conn.BeginTransactionAsync(cancellationToken);
            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = transaction;
                cmd.CommandText = """
                    select invited_email, status::text from public.organization_memberships
                    where id = @id and organization_id = @org_id
                    for update;
                    """;
                cmd.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, id);
                cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, orgId);
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    return Results.Problem(title: "Member not found", statusCode: StatusCodes.Status404NotFound);
                }

                email = reader.GetString(0);
                if (reader.GetString(1) != "pending_invite")
                {
                    return Results.Problem(
                        title: "Already joined",
                        detail: $"{email} has already accepted this invite.",
                        statusCode: StatusCodes.Status409Conflict);
                }
            }

            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = transaction;
                cmd.CommandText = "update public.organization_memberships set invited_at = now() where id = @id and organization_id = @org_id;";
                cmd.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, id);
                cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, orgId);
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            organizationName = await LoadOrganizationNameAsync(conn, transaction, orgId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        return await inviteEmails.SendAsync(email, organizationName, CancellationToken.None) switch
        {
            InviteEmailResult.Sent => Results.Ok(new InviteEmailResponse(InviteEmailCode(InviteEmailResult.Sent))),
            InviteEmailResult.NotConfigured => Results.Problem(
                title: "Invite emails are not set up",
                detail: $"The invite is still open. Ask {email} to sign up with this email address and choose Join a farm.",
                statusCode: StatusCodes.Status503ServiceUnavailable),
            _ => Results.Problem(
                title: "Email not sent",
                detail: "The email service did not accept it. Wait a minute and try again.",
                statusCode: StatusCodes.Status502BadGateway),
        };
    }

    private static string InviteEmailCode(InviteEmailResult result) => result switch
    {
        InviteEmailResult.Sent => "sent",
        InviteEmailResult.NotConfigured => "not_configured",
        _ => "failed",
    };

    private static async Task<string> LoadOrganizationNameAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction transaction,
        Guid orgId,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "select name from public.organizations where id = @org_id;";
        cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, orgId);
        return await cmd.ExecuteScalarAsync(cancellationToken) as string ?? "your farm";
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

        if (MemberTextValidator.Validate(request.DisplayName, request.JobTitle, request.Phone, request.Notes) is { Count: > 0 } textErrors)
        {
            return Results.ValidationProblem(textErrors);
        }

        if (DeliveryPayValidator.Validate(request.DeliveryPay) is { Count: > 0 } payErrors)
        {
            return Results.ValidationProblem(payErrors);
        }

        if (OrganizationAuthorization.CallerId(user) is not { } callerId)
        {
            return Results.Unauthorized();
        }

        var orgId = tenant.FarmId.Value;
        var deliveryPay = request.DeliveryPay is null ? null : DeliveryPayValidator.Normalize(request.DeliveryPay);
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
                        phone = case when @phone_set then @phone else phone end,
                        notes = case when @notes_set then @notes else notes end,
                        all_facilities_access = coalesce(@all_facilities, all_facilities_access),
                        delivery_pay_per_km_minor = case when @pay_set then @pay_per_km else delivery_pay_per_km_minor end,
                        delivery_pay_per_stop_minor = case when @pay_set then @pay_per_stop else delivery_pay_per_stop_minor end,
                        delivery_pay_combine = case when @pay_set then @pay_combine else delivery_pay_combine end,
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
                cmd.Parameters.AddWithValue("phone_set", NpgsqlDbType.Boolean, request.Phone is not null);
                cmd.Parameters.AddWithValue("phone", NpgsqlDbType.Varchar, (object?)EndpointHelpers.TrimOrNull(request.Phone) ?? DBNull.Value);
                cmd.Parameters.AddWithValue("notes_set", NpgsqlDbType.Boolean, request.Notes is not null);
                cmd.Parameters.AddWithValue("notes", NpgsqlDbType.Text, (object?)EndpointHelpers.TrimOrNull(request.Notes) ?? DBNull.Value);
                cmd.Parameters.AddWithValue("pay_set", NpgsqlDbType.Boolean, deliveryPay is not null);
                cmd.Parameters.AddWithValue("pay_per_km", NpgsqlDbType.Integer, (object?)deliveryPay?.PerKmMinor ?? DBNull.Value);
                cmd.Parameters.AddWithValue("pay_per_stop", NpgsqlDbType.Integer, (object?)deliveryPay?.PerStopMinor ?? DBNull.Value);
                cmd.Parameters.AddWithValue("pay_combine", NpgsqlDbType.Text, (object?)deliveryPay?.Combine ?? DeliveryTripEarnings.CombineSum);
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            if (status is not null && (status == "active") != (target!.Status == "active"))
            {
                await TeamHistory.AddPersonAsync(
                    conn, transaction, orgId, callerId, status == "active" ? TeamEvents.PersonBroughtBack : TeamEvents.PersonPaused,
                    id, AccessChange.None, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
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

    private static async Task<IResult> GetAccessCatalogAsync(
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await conn.BeginTransactionAsync(cancellationToken);
        var roles = await LoadRolesAsync(conn, transaction, tenant.FarmId.Value, null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return Results.Ok(new AccessCatalogResponse(
            MemberAccess.Areas.Select(a => new AccessAreaResponse(a.Code, a.Label, a.Description, a.View, a.Edit)).ToArray(),
            roles.Values
                .Where(r => r.Grant.Code != TeamAuthorization.OwnerRole)
                .OrderBy(r => Array.IndexOf(PresetOrder, r.Grant.Code) is var i and >= 0 ? i : int.MaxValue)
                .ThenBy(r => r.Name, StringComparer.Ordinal)
                .Select(r => new AccessPresetResponse(
                    r.Grant.Code,
                    PresetName(r),
                    r.Description,
                    MemberAccess.LevelsOf(r.Grant.Permissions.ToHashSet(StringComparer.Ordinal))))
                .ToArray()));
    }

    private static readonly string[] PresetOrder =
        ["manager", "packer", "support", "products", "accountant", "grower", "harvester", "driver", "viewer"];

    /// <summary>Farms made before brands had their own roles still have the long names.</summary>
    private static string PresetName(OrgRole role) => role.Name switch
    {
        "Operations Manager" => "Manager",
        "Harvest & Pack Specialist" => "Harvest & pack",
        "Auditor / Viewer" => "Viewer",
        "Delivery Driver" => "Delivery Partner",
        _ => role.Name,
    };

    /// <summary>Stand-in for "no role" when an invite is checked like a role grant.</summary>
    private const string MemberRoleCode = "member";

    private static async Task<IResult> GetMemberAccessAsync(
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
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await conn.BeginTransactionAsync(cancellationToken);
        var target = await LockTargetAsync(conn, transaction, orgId, id, cancellationToken, lockRow: false);
        if (target is null)
        {
            return Results.NotFound();
        }

        var response = await BuildAccessResponseAsync(conn, transaction, orgId, callerId, id, target, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.Ok(response);
    }

    private static async Task<IResult> ReplaceMemberAccessAsync(
        Guid id,
        ReplaceMemberAccessRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        var areas = request.Areas ?? new Dictionary<string, string>();
        if (MemberAccess.ValidateAreas(areas) is { } areaViolation)
        {
            return areaViolation.ToResult();
        }

        if (request.RoleIds is not null && (areas.Count > 0 || request.Owner is not null))
        {
            return EndpointHelpers.Invalid(nameof(request.RoleIds), "Choose roles, or tick what they can do. Not both.");
        }

        if (request.RoleIds is { Length: 0 })
        {
            return EndpointHelpers.Invalid(nameof(request.RoleIds), "Choose at least one role.");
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

            var owners = await LockOwnerMembershipsAsync(conn, transaction, orgId, cancellationToken);
            var target = await LockTargetAsync(conn, transaction, orgId, id, cancellationToken);
            if (target is null)
            {
                return Results.NotFound();
            }

            var chosenCodes = request.RoleIds is null ? null : await HoldRolesAsync(conn, transaction, orgId, request.RoleIds, cancellationToken);
            if (chosenCodes is not null && chosenCodes.Count != request.RoleIds!.Distinct().Count())
            {
                return EndpointHelpers.Invalid(nameof(request.RoleIds), "That role isn't there any more. Choose another.");
            }

            var roles = await LoadRolesAsync(
                conn, transaction, orgId,
                target.RoleCodes.Append(TeamAuthorization.OwnerRole).Concat(chosenCodes ?? []).Distinct().ToArray(), cancellationToken);
            if (!roles.TryGetValue(TeamAuthorization.OwnerRole, out var ownerRole))
            {
                return EndpointHelpers.Invalid(nameof(request.Owner), "This organization has no owner role.");
            }

            var callerRoles = await OrganizationAuthorization.GetCallerRolesAsync(conn, transaction, orgId, callerId, cancellationToken);
            var callerPermissions = await TeamAuthorization.GetCallerPermissionsAsync(conn, transaction, orgId, callerId, cancellationToken);
            var isSelf = target.UserId == callerId;
            var isOwner = target.RoleCodes.Contains(TeamAuthorization.OwnerRole);
            var becomesOwner = chosenCodes?.Contains(TeamAuthorization.OwnerRole) ?? request.Owner ?? isOwner;

            if (!isSelf && await EvaluateFacilityReachAsync(conn, transaction, orgId, callerId, target, cancellationToken) is { } reach)
            {
                return reach;
            }

            if (becomesOwner != isOwner)
            {
                var roleViolation = TeamAuthorization.EvaluateRoleChange(
                    isSelf,
                    callerIsOwner: callerRoles.Contains(TeamAuthorization.OwnerRole),
                    callerPermissions,
                    target.RoleCodes,
                    becomesOwner ? [ownerRole.Grant] : [],
                    becomesOwner ? [] : [TeamAuthorization.OwnerRole],
                    targetIsActive: target.Status == "active",
                    otherActiveOwnerExists: owners.Any(o => o.Id != id && o.Status == "active"));
                if (roleViolation is not null)
                {
                    return roleViolation.ToResult();
                }
            }

            var (currentGrants, currentDenies) = await LoadAdjustmentsAsync(conn, transaction, orgId, id, cancellationToken);
            var currentBase = PermissionsOf(target.RoleCodes.Where(roles.ContainsKey).Select(c => roles[c]));
            var currentEffective = MemberAccess.ComputeEffective(currentBase, currentGrants, currentDenies, new Dictionary<string, string>(), reset: false);

            // Owners hold only the owner role. Without chosen roles, access is what's ticked.
            List<string> newCodes = becomesOwner ? [TeamAuthorization.OwnerRole] : chosenCodes ?? [];

            // A demoted owner starts from nothing rather than keeping every permission.
            var newEffective = becomesOwner || chosenCodes is not null
                ? PermissionsOf(newCodes.Select(c => roles[c]))
                : MemberAccess.ComputeEffective(isOwner ? new HashSet<string>() : currentEffective, [], [], areas, reset: false);

            var accessViolation = MemberAccess.EvaluateAccessChange(
                isSelf,
                callerPermissions,
                targetIsOwner: becomesOwner && isOwner,
                hasAdjustments: becomesOwner && isOwner && request.Owner is null && areas.Count > 0,
                currentEffective,
                newEffective);
            if (accessViolation is not null)
            {
                return accessViolation.ToResult();
            }

            var removed = target.RoleCodes.Except(newCodes).ToList();
            var added = newCodes.Except(target.RoleCodes).Select(c => roles[c]).ToList();
            string[] grants = newCodes.Count > 0 ? [] : newEffective.Order(StringComparer.Ordinal).ToArray();
            await ApplyRoleChangesAsync(conn, transaction, orgId, id, removed, added, cancellationToken);
            await ReplaceAdjustmentsAsync(conn, transaction, orgId, id, callerId, grants, [], cancellationToken);

            string[] Names(IEnumerable<string> codes) => codes.Where(roles.ContainsKey).Select(c => roles[c].Name).Order(StringComparer.Ordinal).ToArray();
            var change = new AccessChange(Names(target.RoleCodes), Names(newCodes), currentEffective, newEffective);
            if (!change.IsNothing)
            {
                await TeamHistory.AddPersonAsync(conn, transaction, orgId, callerId, TeamEvents.AccessChanged, id, change, cancellationToken);
            }

            var updated = target with { RoleCodes = newCodes.ToHashSet(StringComparer.Ordinal) };
            var response = await BuildAccessResponseAsync(conn, transaction, orgId, callerId, id, updated, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return Results.Ok(response);
        }
        catch (PostgresException exception)
        {
            return EndpointHelpers.DatabaseProblem(exception);
        }
    }

    private static HashSet<string> PermissionsOf(IEnumerable<OrgRole> roles) =>
        roles.SelectMany(r => r.Grant.Permissions).ToHashSet(StringComparer.Ordinal);

    private static async Task<MemberAccessResponse> BuildAccessResponseAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid callerId,
        Guid membershipId,
        LockedMember target,
        CancellationToken cancellationToken)
    {
        var roles = await LoadRolesAsync(conn, transaction, orgId, target.RoleCodes.ToArray(), cancellationToken);
        var (grants, denies) = await LoadAdjustmentsAsync(conn, transaction, orgId, membershipId, cancellationToken);
        var basePermissions = PermissionsOf(roles.Values);
        var effective = MemberAccess.ComputeEffective(basePermissions, grants, denies, new Dictionary<string, string>(), reset: false);

        var callerRoles = await OrganizationAuthorization.GetCallerRolesAsync(conn, transaction, orgId, callerId, cancellationToken);
        var callerPermissions = await TeamAuthorization.GetCallerPermissionsAsync(conn, transaction, orgId, callerId, cancellationToken);
        var callerIsOwner = callerRoles.Contains(TeamAuthorization.OwnerRole);
        var isOwner = target.RoleCodes.Contains(TeamAuthorization.OwnerRole);
        var isSelf = target.UserId == callerId;

        string? lockedReason = isSelf
            ? "You cannot change your own access."
            : !callerPermissions.Contains("staff:manage_roles")
                ? "Changing access requires team management access."
                : isOwner && !callerIsOwner
                    ? "Only an owner can change an owner."
                    : null;

        static string[] Sorted(IEnumerable<string> codes) => codes.Order(StringComparer.Ordinal).ToArray();

        return new MemberAccessResponse(
            membershipId,
            Sorted(target.RoleCodes),
            Sorted(basePermissions),
            Sorted(grants),
            Sorted(denies),
            Sorted(effective),
            isOwner,
            isSelf,
            lockedReason is null,
            lockedReason,
            Sorted(callerPermissions),
            callerIsOwner,
            isOwner ? MemberAccess.FullLevels() : MemberAccess.LevelsOf(effective));
    }

    private static async Task ApplyRoleChangesAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid membershipId,
        IReadOnlyCollection<string> removed,
        IReadOnlyCollection<OrgRole> added,
        CancellationToken cancellationToken)
    {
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
            delete.Parameters.AddWithValue("membership_id", NpgsqlDbType.Uuid, membershipId);
            delete.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, orgId);
            delete.Parameters.AddWithValue("codes", NpgsqlDbType.Array | NpgsqlDbType.Text, removed.ToArray());
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        if (added.Count > 0)
        {
            await InsertMembershipRolesAsync(conn, transaction, orgId, membershipId, added.Select(r => r.Id).ToArray(), cancellationToken);
        }
    }

    private static async Task<(string[] Grants, string[] Denies)> LoadAdjustmentsAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid membershipId,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            select p.code::text, mp.effect
            from public.membership_permissions mp
            join public.permissions p on p.id = mp.permission_id
            where mp.membership_id = @membership_id and mp.organization_id = @org_id;
            """;
        cmd.Parameters.AddWithValue("membership_id", NpgsqlDbType.Uuid, membershipId);
        cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, orgId);

        var grants = new List<string>();
        var denies = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            (reader.GetString(1) == "grant" ? grants : denies).Add(reader.GetString(0));
        }

        return (grants.ToArray(), denies.ToArray());
    }

    /// <summary>Makes the member's grant and deny rows exactly the given codes.</summary>
    private static async Task ReplaceAdjustmentsAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid membershipId,
        Guid callerId,
        string[] grants,
        string[] denies,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            delete from public.membership_permissions
            where membership_id = @membership_id and organization_id = @org_id;
            insert into public.membership_permissions (organization_id, membership_id, permission_id, effect, granted_by)
            select @org_id, @membership_id, p.id, 'grant', @caller_id
            from public.permissions p where p.code = any(@grants)
            union all
            select @org_id, @membership_id, p.id, 'deny', @caller_id
            from public.permissions p where p.code = any(@denies);
            """;
        cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, orgId);
        cmd.Parameters.AddWithValue("membership_id", NpgsqlDbType.Uuid, membershipId);
        cmd.Parameters.AddWithValue("caller_id", NpgsqlDbType.Uuid, callerId);
        cmd.Parameters.AddWithValue("grants", NpgsqlDbType.Array | NpgsqlDbType.Text, grants);
        cmd.Parameters.AddWithValue("denies", NpgsqlDbType.Array | NpgsqlDbType.Text, denies);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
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

            await TeamHistory.AddPersonAsync(
                conn, transaction, orgId, callerId, TeamEvents.PersonRemoved, id, AccessChange.None, cancellationToken);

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
        if (violation is not null)
        {
            return (target, violation.ToResult());
        }

        var reach = await EvaluateFacilityReachAsync(conn, transaction, orgId, callerId, target, cancellationToken);
        return (target, reach);
    }

    private static async Task<IResult?> EvaluateFacilityReachAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid callerId,
        LockedMember target,
        CancellationToken cancellationToken)
    {
        var callerScope = await TeamAuthorization.GetCallerFacilityScopeAsync(conn, transaction, orgId, callerId, cancellationToken);
        return TeamAuthorization.EvaluateFacilityReach(
            callerScope,
            new FacilityAccessScope(target.AllFacilities, target.FacilityIds))?.ToResult();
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
        CancellationToken cancellationToken,
        bool lockRow = true)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            select
                m.user_id,
                m.status::text,
                coalesce(
                    (select array_agg(r.code::text)
                     from public.membership_roles mr
                     join public.roles r on r.id = mr.role_id and r.organization_id = mr.organization_id
                     where mr.membership_id = m.id),
                    '{"{}"}'::text[]),
                m.all_facilities_access,
                array(
                    select fa.facility_id from public.facility_access fa
                    where fa.membership_id = m.id and fa.organization_id = m.organization_id)
            from public.organization_memberships m
            where m.id = @id and m.organization_id = @org_id
            {(lockRow ? "for update of m" : "")};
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
        string[]? codes,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            select r.id, r.code::text, r.name, r.description,
                   coalesce(array_agg(distinct p.code::text) filter (where p.code is not null), '{}'::text[])
            from public.roles r
            left join public.role_permissions rp on rp.role_id = r.id and rp.organization_id = r.organization_id
            left join public.permissions p on p.id = rp.permission_id
            where r.organization_id = @org_id and r.is_active and (@all_roles or r.code = any(@codes))
            group by r.id;
            """;
        cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, orgId);
        cmd.Parameters.AddWithValue("all_roles", NpgsqlDbType.Boolean, codes is null);
        cmd.Parameters.AddWithValue("codes", NpgsqlDbType.Array | NpgsqlDbType.Text, codes ?? []);

        var roles = new Dictionary<string, OrgRole>(StringComparer.Ordinal);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var code = reader.GetString(1);
            roles[code] = new OrgRole(
                reader.GetGuid(0),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                new RoleGrant(code, reader.GetFieldValue<string[]>(4)));
        }

        return roles;
    }

    /// <summary>
    /// The codes of the chosen roles that are on. They stay as they are until this transaction
    /// ends, so a role can't be switched off or changed while someone is being given it.
    /// </summary>
    private static async Task<List<string>> HoldRolesAsync(
        NpgsqlConnection conn, NpgsqlTransaction transaction, Guid orgId, Guid[] roleIds, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, transaction, """
            select code::text from public.roles
            where organization_id = @org_id and id = any (@ids) and is_active
            order by id
            for share;
            """);
        cmd.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId).AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, roleIds);

        var codes = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            codes.Add(reader.GetString(0));
        }

        return codes;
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

    private sealed record OrgRole(Guid Id, string Name, string? Description, RoleGrant Grant);

    [GeneratedRegex("^[a-z0-9._%+-]+@[a-z0-9.-]+\\.[a-z]{2,}$")]
    private static partial Regex EmailPattern();
}

/// <summary>display_name and job_title are varchar(100), phone varchar(30), notes at most 1000 characters.</summary>
public static partial class MemberTextValidator
{
    public const int PhoneMaxLength = 30;

    public const int NotesMaxLength = 1000;

    public static Dictionary<string, string[]> Validate(string? displayName, string? jobTitle, string? phone = null, string? notes = null)
    {
        var errors = new Dictionary<string, string[]>();
        var trimmedPhone = phone?.Trim();
        if (!string.IsNullOrEmpty(trimmedPhone) && (trimmedPhone.Length > PhoneMaxLength || !PhonePattern().IsMatch(trimmedPhone)))
        {
            errors["Phone"] = [$"Phone must be at most {PhoneMaxLength} characters of digits, spaces and + ( ) - ."];
        }

        if (notes is not null && notes.Trim().Length > NotesMaxLength)
        {
            errors["Notes"] = [$"Notes must be at most {NotesMaxLength} characters."];
        }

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

    [GeneratedRegex(@"^\+?[0-9 ().-]{5,30}$")]
    private static partial Regex PhonePattern();
}

public static partial class OrganizationSettingsValidator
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

        if (!string.IsNullOrWhiteSpace(request.HeroImageUrl)
            && (request.HeroImageUrl.Trim().Length > 2048
                || !Uri.TryCreate(request.HeroImageUrl.Trim(), UriKind.Absolute, out var hero)
                || hero.Scheme is not ("http" or "https")))
        {
            errors[nameof(request.HeroImageUrl)] = ["Hero image URL must be an absolute http or https URL."];
        }

        if (!string.IsNullOrWhiteSpace(request.UpiId) && !UpiIdPattern().IsMatch(request.UpiId.Trim()))
        {
            errors[nameof(request.UpiId)] = ["Enter a UPI ID like greens@okicici."];
        }

        if (request.Tagline is not null && request.Tagline.Trim().Length > 120)
        {
            errors[nameof(request.Tagline)] = ["Keep the tagline to 120 characters."];
        }

        if (!string.IsNullOrWhiteSpace(request.ContactPhone) && !PhonePattern().IsMatch(request.ContactPhone.Trim()))
        {
            errors[nameof(request.ContactPhone)] = ["Enter a phone number like +91 98765 43210."];
        }

        if (!string.IsNullOrWhiteSpace(request.ContactEmail)
            && (request.ContactEmail.Trim().Length > 254 || !EmailPattern().IsMatch(request.ContactEmail.Trim())))
        {
            errors[nameof(request.ContactEmail)] = ["Enter an email like orders@yourfarm.in."];
        }

        if (!string.IsNullOrWhiteSpace(request.TaxId) && !TaxIdPattern().IsMatch(request.TaxId.Trim().ToUpperInvariant()))
        {
            errors[nameof(request.TaxId)] = ["Enter a GSTIN, PAN or tax number using letters, digits, spaces, / or -."];
        }

        if (request.Fssai is not null)
        {
            var fssai = request.Fssai.Trim();
            if (fssai.Length is not 0 and (< 5 or > 40))
            {
                errors[nameof(request.Fssai)] = ["FSSAI licence numbers are 5 to 40 characters."];
            }
        }

        if (request.DefaultTaxRatePercent is { } taxRate && !ProductGroupRules.IsRate(taxRate))
        {
            errors[nameof(request.DefaultTaxRatePercent)] = ["Enter a GST rate from 0 to 100."];
        }

        if (request.OrderCode is not null && !OrderCodePattern().IsMatch(request.OrderCode.Trim().ToLowerInvariant()))
        {
            errors[nameof(request.OrderCode)] = ["Use 2 to 4 letters or digits, starting with a letter, like GRN."];
        }

        if (request.BrandedAppStatus is not null
            && !string.Equals(request.BrandedAppStatus, "pending", StringComparison.OrdinalIgnoreCase))
        {
            errors[nameof(request.BrandedAppStatus)] = ["You can request the branded app. Turning it on happens after it is approved."];
        }

        return errors;
    }

    private static bool IsKnownTimeZone(string timezone) => FarmCalendar.IsKnownTimeZone(timezone);

    [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Za-z0-9._-]{2,255}@[A-Za-z][A-Za-z0-9.-]{1,63}$")]
    private static partial System.Text.RegularExpressions.Regex UpiIdPattern();

    [System.Text.RegularExpressions.GeneratedRegex(@"^\+?[0-9][0-9 ()-]{5,22}[0-9]$")]
    private static partial System.Text.RegularExpressions.Regex PhonePattern();

    [System.Text.RegularExpressions.GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")]
    private static partial System.Text.RegularExpressions.Regex EmailPattern();

    [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Z0-9][A-Z0-9 /-]{2,29}$")]
    private static partial System.Text.RegularExpressions.Regex TaxIdPattern();

    [System.Text.RegularExpressions.GeneratedRegex(@"^[a-z][a-z0-9]{1,3}$")]
    private static partial System.Text.RegularExpressions.Regex OrderCodePattern();
}

public sealed record UpdateOrganizationRequest
{
    public string? Name { get; init; }

    public string? Timezone { get; init; }

    public string? Currency { get; init; }

    public string? MeasurementSystem { get; init; }

    /// <summary>Absolute http(s) URL; an empty string clears the logo.</summary>
    public string? LogoUrl { get; init; }

    /// <summary>Absolute http(s) URL of the wide farm photo; an empty string clears it.</summary>
    public string? HeroImageUrl { get; init; }

    /// <summary>The UPI ID customers can pay directly, e.g. mybrand@okicici; an empty string removes it.</summary>
    public string? UpiId { get; init; }

    /// <summary>Up to 120 characters; an empty string removes it.</summary>
    public string? Tagline { get; init; }

    /// <summary>The farm's contact phone; an empty string removes it.</summary>
    public string? ContactPhone { get; init; }

    /// <summary>The farm's contact email for invoices; an empty string removes it.</summary>
    public string? ContactEmail { get; init; }

    /// <summary>GSTIN, PAN or local tax number; stored upper-case; an empty string removes it.</summary>
    public string? TaxId { get; init; }

    /// <summary>GST rate for every product without its own. 0 for a brand that isn't registered for GST.</summary>
    public decimal? DefaultTaxRatePercent { get; init; }

    /// <summary>FSSAI licence number for storefronts; an empty string removes it.</summary>
    public string? Fssai { get; init; }

    /// <summary>2 to 4 letters or digits starting with a letter; starts every new invoice number. Unique across farms (409 when taken).</summary>
    public string? OrderCode { get; init; }

    /// <summary>Only "pending" is accepted: the farm is asking for the branded app add-on.</summary>
    public string? BrandedAppStatus { get; init; }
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
    DateTimeOffset UpdatedAt,
    string? UpiId = null,
    string? Tagline = null,
    string? ContactPhone = null,
    string? ContactEmail = null,
    string? TaxId = null,
    string? OrderCode = null,
    string? HeroImageUrl = null,
    string BrandedAppStatus = "none",
    string? Fssai = null,
    decimal DefaultTaxRatePercent = 0,
    IReadOnlyList<string>? Sells = null,
    string? GstType = null)
{
    /// <summary>The Indian state it sells from. Only when the brand is read, not after a change.</summary>
    public string? HomeState { get; init; }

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
        record.UpdatedAt,
        record.UpiId,
        record.Tagline,
        record.ContactPhone,
        record.ContactEmail,
        record.TaxId,
        record.OrderCode,
        record.HeroImageUrl,
        record.BrandedAppStatus,
        record.Fssai,
        record.DefaultTaxRatePercent,
        SellsIn(record.OnboardingDetails),
        record.GstType);

    /// <summary>What the brand said it sells, such as food or beauty. Empty when it never said.</summary>
    internal static string[] SellsIn(string? details)
    {
        if (details is null)
        {
            return [];
        }

        using var json = JsonDocument.Parse(details);
        return json.RootElement.ValueKind == JsonValueKind.Object
            && json.RootElement.TryGetProperty("sells", out var sells)
            && sells.ValueKind == JsonValueKind.Array
            ? [.. sells.EnumerateArray().Where(code => code.ValueKind == JsonValueKind.String).Select(code => code.GetString()!)]
            : [];
    }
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
    Guid[] FacilityIds,
    string? Phone,
    string? Notes,
    bool IsOwner,
    Dictionary<string, string> Areas,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? InviteEmail = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? DeliveryPayPerKmMinor = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? DeliveryPayPerStopMinor = null,
    string DeliveryPayCombine = DeliveryTripEarnings.CombineSum);

/// <param name="InviteEmail">"sent", "not_configured" or "failed".</param>
public sealed record InviteEmailResponse(string InviteEmail);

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
/// <param name="Areas">Area code to off, view or edit; areas left out are off. Ignored for owners.</param>
/// <param name="Owner">Invite as a co-owner with full access; owners only.</param>
/// <param name="DeliveryPay">Trip pay gates for a delivery partner. Null rates turn a gate off.</param>
public sealed record InviteMemberRequest(
    string Email,
    string? DisplayName,
    string? JobTitle,
    bool? AllFacilities = null,
    Guid[]? FacilityIds = null,
    Dictionary<string, string>? Areas = null,
    string? Phone = null,
    string? Notes = null,
    bool? Owner = null,
    DeliveryPayRatesRequest? DeliveryPay = null);

/// <param name="AllFacilities">Facility access is unchanged when this and <paramref name="FacilityIds"/> are both omitted.</param>
/// <param name="Phone">Omit to keep; an empty string clears. Same for <paramref name="Notes"/> and <paramref name="JobTitle"/>.</param>
/// <param name="DeliveryPay">When present, replaces both pay gates and the combine mode. Null rates turn a gate off.</param>
public sealed record UpdateMemberRequest(
    string? Status,
    string? DisplayName,
    string? JobTitle,
    bool? AllFacilities = null,
    Guid[]? FacilityIds = null,
    string? Phone = null,
    string? Notes = null,
    DeliveryPayRatesRequest? DeliveryPay = null);

/// <summary>Minor-unit rates. A null amount turns that gate off.</summary>
public sealed record DeliveryPayRatesRequest(
    int? PerKmMinor = null,
    int? PerStopMinor = null,
    string? Combine = null);

/// <summary>Validated delivery pay payload ready to write.</summary>
public sealed record DeliveryPayRates(int? PerKmMinor, int? PerStopMinor, string Combine);

public static class DeliveryPayValidator
{
    public static Dictionary<string, string[]>? Validate(DeliveryPayRatesRequest? request)
    {
        if (request is null)
        {
            return null;
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (request.PerKmMinor is < 0)
        {
            errors["deliveryPay.perKmMinor"] = ["Per kilometre pay cannot be negative."];
        }

        if (request.PerStopMinor is < 0)
        {
            errors["deliveryPay.perStopMinor"] = ["Per stop pay cannot be negative."];
        }

        if (request.Combine is not null && !DeliveryTripEarnings.IsCombine(request.Combine))
        {
            errors["deliveryPay.combine"] = ["Choose add them together (sum) or whichever is higher (max)."];
        }

        return errors.Count == 0 ? null : errors;
    }

    public static DeliveryPayRates Normalize(DeliveryPayRatesRequest? request)
    {
        if (request is null)
        {
            return new DeliveryPayRates(null, null, DeliveryTripEarnings.CombineSum);
        }

        var combine = request.Combine is not null && DeliveryTripEarnings.IsCombine(request.Combine)
            ? request.Combine
            : DeliveryTripEarnings.CombineSum;
        return new DeliveryPayRates(request.PerKmMinor, request.PerStopMinor, combine);
    }
}

/// <param name="Areas">Area code to off, view or edit. Areas left out keep their current access; ignored for owners.</param>
/// <param name="Owner">True makes the member an owner, false makes an owner a regular member; owners only.</param>
/// <param name="RoleIds">The roles the person has from now on, in place of anything ticked for them.</param>
public sealed record ReplaceMemberAccessRequest(
    Dictionary<string, string>? Areas = null,
    bool? Owner = null,
    Guid[]? RoleIds = null);

public sealed record AccessAreaResponse(string Code, string Label, string Description, string[] View, string[] Edit);

/// <summary>A starting point for the access checklist; nothing links a member to it afterwards.</summary>
public sealed record AccessPresetResponse(string Code, string Name, string? Description, Dictionary<string, string> Areas);

public sealed record AccessCatalogResponse(AccessAreaResponse[] Areas, AccessPresetResponse[] Presets);

/// <param name="BasePermissions">What the member's roles carry.</param>
/// <param name="EffectivePermissions">Base permissions plus grants minus denies.</param>
/// <param name="CallerPermissions">Lets the editor show which levels the caller can give.</param>
public sealed record MemberAccessResponse(
    Guid MembershipId,
    string[] Roles,
    string[] BasePermissions,
    string[] Grants,
    string[] Denies,
    string[] EffectivePermissions,
    bool IsOwner,
    bool IsSelf,
    bool CanEdit,
    string? LockedReason,
    string[] CallerPermissions,
    bool CallerIsOwner,
    Dictionary<string, string> Areas);
