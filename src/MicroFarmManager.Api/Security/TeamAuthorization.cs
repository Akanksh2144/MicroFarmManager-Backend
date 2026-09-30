using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Security;

/// <summary>A role the caller wants to grant, with the permission codes it carries.</summary>
public sealed record RoleGrant(string Code, IReadOnlyCollection<string> Permissions);

/// <summary>Why a team change was refused, as an HTTP status and a message for the user.</summary>
public sealed record TeamRuleViolation(int StatusCode, string Detail)
{
    public IResult ToResult() => Results.Problem(
        title: StatusCode == StatusCodes.Status409Conflict ? "Conflict" : "Forbidden",
        detail: Detail,
        statusCode: StatusCode);
}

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
            select distinct p.code::text
            from public.organization_memberships m
            join public.membership_roles mr on mr.membership_id = m.id and mr.organization_id = m.organization_id
            join public.roles r on r.id = mr.role_id and r.organization_id = mr.organization_id and r.is_active
            join public.role_permissions rp on rp.role_id = r.id and rp.organization_id = m.organization_id
            join public.permissions p on p.id = rp.permission_id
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
