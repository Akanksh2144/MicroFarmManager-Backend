using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Security;

/// <summary>A role the caller wants to grant, with the permission codes it carries.</summary>
public sealed record RoleGrant(string Code, IReadOnlyCollection<string> Permissions);

/// <summary>Why a team change was refused, as an HTTP status and a message for the user.</summary>
/// <param name="Field">The request field a 400 refers to.</param>
public sealed record TeamRuleViolation(int StatusCode, string Detail, string? Field = null)
{
    public IResult ToResult() => StatusCode == StatusCodes.Status400BadRequest
        ? Results.ValidationProblem(new Dictionary<string, string[]> { [Field ?? "request"] = [Detail] })
        : Results.Problem(
            title: StatusCode == StatusCodes.Status409Conflict ? "Conflict" : "Forbidden",
            detail: Detail,
            statusCode: StatusCode);
}

/// <summary>The facility access to write for a member, or why it was refused.</summary>
public sealed record FacilityGrantDecision(bool AllFacilities, Guid[] FacilityIds, TeamRuleViolation? Violation);

/// <summary>
/// Team-management rules. The schema's guard triggers (guard_membership_roles,
/// guard_organization_memberships, private.role_exceeds_caller) only run for the
/// authenticated role; the API connects as mfm_api, so these checks are the
/// enforcement point for API writes and must stay in step with those triggers.
/// </summary>
public static class TeamAuthorization
{
    public const string OwnerRole = "owner";

    public static async Task<HashSet<string>> GetCallerPermissionsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        Guid organizationId,
        Guid userId,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            select code::text
            from public.organization_memberships m
            cross join lateral private.membership_permission_codes(m.id) as code
            where m.organization_id = @org_id and m.user_id = @user_id and m.status = 'active';
            """;
        cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, organizationId);
        cmd.Parameters.AddWithValue("user_id", NpgsqlDbType.Uuid, userId);

        var permissions = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            permissions.Add(reader.GetString(0));
        }

        return permissions;
    }

    /// <summary>The caller's own facility access, read inside the team-change transaction.</summary>
    public static async Task<FacilityAccessScope> GetCallerFacilityScopeAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        Guid organizationId,
        Guid userId,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            select m.all_facilities_access,
                   array(
                       select fa.facility_id from public.facility_access fa
                       where fa.membership_id = m.id and fa.organization_id = m.organization_id)
            from public.organization_memberships m
            where m.organization_id = @org_id and m.user_id = @user_id and m.status = 'active';
            """;
        cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, organizationId);
        cmd.Parameters.AddWithValue("user_id", NpgsqlDbType.Uuid, userId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return FacilityAccessScope.Nothing;
        }

        return reader.GetBoolean(0)
            ? FacilityAccessScope.Everything
            : new FacilityAccessScope(false, reader.GetFieldValue<Guid[]>(1));
    }

    /// <summary>
    /// Facility access a caller may give: all facilities only from a caller who has
    /// all facilities, otherwise a non-empty set of the organization's active
    /// facilities that the caller can access. With <paramref name="currentTarget"/>
    /// (an existing member) a limited caller may only change members whose current
    /// facilities are all within the caller's own.
    /// </summary>
    public static FacilityGrantDecision EvaluateFacilityGrant(
        FacilityAccessScope caller,
        bool allFacilities,
        IReadOnlyCollection<Guid>? facilityIds,
        IReadOnlySet<Guid> activeFacilityIds,
        FacilityAccessScope? currentTarget = null)
    {
        if (currentTarget is not null
            && !caller.AllFacilities
            && (currentTarget.AllFacilities || currentTarget.FacilityIds.Any(id => !caller.Allows(id))))
        {
            return Refuse(new(
                StatusCodes.Status403Forbidden,
                "You can only change facility access for members whose facilities you can all access yourself."));
        }

        if (allFacilities)
        {
            return caller.AllFacilities
                ? new(true, [], null)
                : Refuse(new(StatusCodes.Status403Forbidden, "Only a member with access to every facility can grant access to every facility."));
        }

        var ids = (facilityIds ?? []).Where(id => id != Guid.Empty).Distinct().ToArray();
        if (ids.Length == 0)
        {
            return Refuse(new(
                StatusCodes.Status400BadRequest,
                "Choose at least one facility, or give access to all facilities.",
                "FacilityIds"));
        }

        if (ids.Any(id => !activeFacilityIds.Contains(id)))
        {
            return Refuse(new(StatusCodes.Status400BadRequest, "Every facility must be an active facility of this organization.", "FacilityIds"));
        }

        if (ids.Any(id => !caller.Allows(id)))
        {
            return Refuse(new(StatusCodes.Status403Forbidden, "You cannot grant access to facilities you cannot access yourself."));
        }

        return new(false, ids, null);

        static FacilityGrantDecision Refuse(TeamRuleViolation violation) => new(false, [], violation);
    }

    /// <summary>
    /// A caller limited to some facilities may only change members whose facilities they can all
    /// access; a member with every facility is out of their reach.
    /// </summary>
    public static TeamRuleViolation? EvaluateFacilityReach(FacilityAccessScope caller, FacilityAccessScope target) =>
        caller.AllFacilities || (!target.AllFacilities && target.FacilityIds.All(caller.Allows))
            ? null
            : new(
                StatusCodes.Status403Forbidden,
                "You can only manage members whose facilities you can all access yourself.");

    /// <summary>Mirrors private.role_exceeds_caller: the permissions of the role the caller does not hold.</summary>
    public static IReadOnlyList<string> PermissionsBeyondCaller(RoleGrant role, IReadOnlySet<string> callerPermissions) =>
        role.Permissions.Where(p => !callerPermissions.Contains(p)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

    public static TeamRuleViolation? EvaluateInvite(
        bool callerIsOwner,
        IReadOnlySet<string> callerPermissions,
        RoleGrant role)
    {
        if (!callerPermissions.Contains("staff:invite"))
        {
            return new(StatusCodes.Status403Forbidden, "Inviting members requires the staff:invite permission.");
        }

        if (role.Code == OwnerRole && !callerIsOwner)
        {
            return new(StatusCodes.Status403Forbidden, "Only an owner can invite another owner.");
        }

        return Escalation(role, callerPermissions);
    }

    public static TeamRuleViolation? EvaluateRoleChange(
        bool isSelf,
        bool callerIsOwner,
        IReadOnlySet<string> callerPermissions,
        IReadOnlySet<string> currentRoleCodes,
        IReadOnlyCollection<RoleGrant> added,
        IReadOnlyCollection<string> removed,
        bool targetIsActive,
        bool otherActiveOwnerExists)
    {
        if (isSelf)
        {
            return new(StatusCodes.Status403Forbidden, "You cannot change your own roles.");
        }

        if (!callerPermissions.Contains("staff:manage_roles"))
        {
            return new(StatusCodes.Status403Forbidden, "Changing roles requires the staff:manage_roles permission.");
        }

        var touchesOwner = currentRoleCodes.Contains(OwnerRole)
            || added.Any(r => r.Code == OwnerRole)
            || removed.Contains(OwnerRole);
        if (touchesOwner && !callerIsOwner)
        {
            return new(StatusCodes.Status403Forbidden, "Only an owner can change owner roles.");
        }

        foreach (var role in added)
        {
            if (Escalation(role, callerPermissions) is { } violation)
            {
                return violation;
            }
        }

        if (removed.Contains(OwnerRole) && targetIsActive && !otherActiveOwnerExists)
        {
            return new(StatusCodes.Status409Conflict, "An organization must keep at least one active owner.");
        }

        return null;
    }

    /// <summary>Status changes and removals of another member.</summary>
    public static TeamRuleViolation? EvaluateMemberChange(
        bool isSelf,
        IReadOnlySet<string> callerPermissions,
        string requiredPermission,
        bool callerIsOwner,
        bool targetIsOwner,
        bool targetIsActive,
        bool targetLosesActiveStatus,
        bool otherActiveOwnerExists)
    {
        if (isSelf)
        {
            return new(StatusCodes.Status403Forbidden, "You cannot change or remove your own membership.");
        }

        if (!callerPermissions.Contains(requiredPermission))
        {
            return new(StatusCodes.Status403Forbidden, $"This action requires the {requiredPermission} permission.");
        }

        if (targetIsOwner && !callerIsOwner)
        {
            return new(StatusCodes.Status403Forbidden, "Only an owner can change or remove an owner.");
        }

        if (targetIsOwner && targetIsActive && targetLosesActiveStatus && !otherActiveOwnerExists)
        {
            return new(StatusCodes.Status409Conflict, "An organization must keep at least one active owner.");
        }

        return null;
    }

    private static TeamRuleViolation? Escalation(RoleGrant role, IReadOnlySet<string> callerPermissions)
    {
        var beyond = PermissionsBeyondCaller(role, callerPermissions);
        return beyond.Count == 0
            ? null
            : new(
                StatusCodes.Status403Forbidden,
                $"You cannot grant the '{role.Code}' role because it carries permissions you do not have: {string.Join(", ", beyond)}.");
    }
}
