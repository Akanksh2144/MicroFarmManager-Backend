using MicroFarmManager.Api.Security;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class B2RoleEscalationTests
{
    private static readonly HashSet<string> Manager =
        ["staff:invite", "staff:manage_roles", "staff:remove", "staff:view", "orders:view", "orders:create"];

    private static readonly RoleGrant Packer = new("packer", ["orders:view", "orders:fulfill"]);
    private static readonly RoleGrant Viewer = new("viewer", ["orders:view"]);
    private static readonly RoleGrant Owner = new(TeamAuthorization.OwnerRole, ["billing:manage", "orders:view"]);

    private static readonly HashSet<string> NoRoles = [];

    [Fact]
    public void Invite_with_role_carrying_permissions_the_caller_lacks_is_forbidden()
    {
        var violation = TeamAuthorization.EvaluateInvite(false, Manager, Packer);

        Assert.NotNull(violation);
        Assert.Equal(StatusCodes.Status403Forbidden, violation.StatusCode);
        Assert.Contains("orders:fulfill", violation.Detail);
    }

    [Fact]
    public void Invite_with_role_within_caller_permissions_is_allowed()
    {
        Assert.Null(TeamAuthorization.EvaluateInvite(false, Manager, Viewer));
    }

    [Fact]
    public void Invite_requires_staff_invite()
    {
        var violation = TeamAuthorization.EvaluateInvite(false, new HashSet<string> { "orders:view" }, Viewer);

        Assert.Equal(StatusCodes.Status403Forbidden, violation?.StatusCode);
    }

    [Fact]
    public void Only_owner_can_invite_owner()
    {
        var everything = new HashSet<string>(Manager) { "billing:manage" };

        Assert.Equal(StatusCodes.Status403Forbidden, TeamAuthorization.EvaluateInvite(false, everything, Owner)?.StatusCode);
        Assert.Null(TeamAuthorization.EvaluateInvite(true, everything, Owner));
    }

    [Fact]
    public void Granting_a_role_beyond_the_caller_is_forbidden()
    {
        var violation = TeamAuthorization.EvaluateRoleChange(
            isSelf: false, callerIsOwner: false, Manager, currentRoleCodes: NoRoles,
            added: [Packer], removed: [], targetIsActive: true, otherActiveOwnerExists: true);

        Assert.Equal(StatusCodes.Status403Forbidden, violation?.StatusCode);
    }

    [Fact]
    public void Changing_own_roles_is_forbidden_even_for_owner()
    {
        var violation = TeamAuthorization.EvaluateRoleChange(
            isSelf: true, callerIsOwner: true, Manager, currentRoleCodes: NoRoles,
            added: [Viewer], removed: [], targetIsActive: true, otherActiveOwnerExists: true);

        Assert.Equal(StatusCodes.Status403Forbidden, violation?.StatusCode);
    }

    [Fact]
    public void Non_owner_cannot_touch_an_owner()
    {
        var violation = TeamAuthorization.EvaluateRoleChange(
            isSelf: false, callerIsOwner: false, Manager, currentRoleCodes: new HashSet<string> { TeamAuthorization.OwnerRole },
            added: [Viewer], removed: [], targetIsActive: true, otherActiveOwnerExists: true);

        Assert.Equal(StatusCodes.Status403Forbidden, violation?.StatusCode);
    }

    [Fact]
    public void Removing_the_last_active_owner_conflicts()
    {
        var violation = TeamAuthorization.EvaluateRoleChange(
            isSelf: false, callerIsOwner: true, Manager, currentRoleCodes: new HashSet<string> { TeamAuthorization.OwnerRole },
            added: [Viewer], removed: [TeamAuthorization.OwnerRole], targetIsActive: true, otherActiveOwnerExists: false);

        Assert.Equal(StatusCodes.Status409Conflict, violation?.StatusCode);
    }

    [Fact]
    public void Removing_a_member_requires_staff_remove_and_keeps_an_owner()
    {
        Assert.Equal(
            StatusCodes.Status403Forbidden,
            TeamAuthorization.EvaluateMemberChange(false, new HashSet<string> { "staff:view" }, "staff:remove", false, false, true, true, true)?.StatusCode);

        Assert.Equal(
            StatusCodes.Status409Conflict,
            TeamAuthorization.EvaluateMemberChange(false, Manager, "staff:remove", true, true, true, true, false)?.StatusCode);

        Assert.Null(TeamAuthorization.EvaluateMemberChange(false, Manager, "staff:remove", false, false, true, true, false));
    }
}
