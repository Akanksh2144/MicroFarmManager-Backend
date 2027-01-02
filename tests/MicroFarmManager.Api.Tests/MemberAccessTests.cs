using MicroFarmManager.Api.Security;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class MemberAccessTests
{
    private static readonly HashSet<string> Driver =
        ["deliveries:view", "deliveries:complete", "orders:view", "customers:view"];

    private static readonly HashSet<string> Harvester =
        ["production:tray_view", "production:yield_record", "production:cull_record", "orders:view", "orders:edit", "orders:fulfill", "customers:view", "inventory:view", "tasks:view"];

    private static readonly HashSet<string> Manager =
        ["staff:view", "staff:invite", "staff:manage_roles", "staff:remove", "inventory:view", "inventory:receive", "inventory:adjust", "inventory:consume", "deliveries:view", "deliveries:complete", "orders:view"];

    private static Dictionary<string, string> Areas(params (string Code, string Level)[] areas) =>
        areas.ToDictionary(a => a.Code, a => a.Level);

    [Fact]
    public void Driver_given_inventory_view_gains_inventory_view()
    {
        var effective = MemberAccess.ComputeEffective(Driver, [], [], Areas(("inventory", "view")), reset: false);
        var (grants, denies) = MemberAccess.Adjustments(Driver, effective);

        Assert.Contains("inventory:view", effective);
        Assert.Equal(["inventory:view"], grants);
        Assert.Empty(denies);
    }

    [Fact]
    public void Deny_removes_a_permission_the_role_gives()
    {
        var effective = MemberAccess.ComputeEffective(Driver, [], [], Areas(("deliveries", "view")), reset: false);
        var (grants, denies) = MemberAccess.Adjustments(Driver, effective);

        Assert.DoesNotContain("deliveries:complete", effective);
        Assert.Contains("deliveries:view", effective);
        Assert.Empty(grants);
        Assert.Equal(["deliveries:complete"], denies);
    }

    [Fact]
    public void Areas_left_out_keep_their_current_state()
    {
        // Harvester has orders:edit without orders:create, so Orders reads as "view".
        // Changing only Inventory must not strip orders:edit.
        var effective = MemberAccess.ComputeEffective(Harvester, [], [], Areas(("inventory", "edit")), reset: false);

        Assert.Contains("orders:edit", effective);
        Assert.Contains("inventory:adjust", effective);
    }

    [Fact]
    public void Shared_codes_stay_when_another_requested_area_needs_them()
    {
        var effective = MemberAccess.ComputeEffective(Harvester, [], [], Areas(("orders", "off"), ("pack", "edit")), reset: false);

        Assert.Contains("orders:view", effective);
        Assert.DoesNotContain("orders:edit", effective);
    }

    [Fact]
    public void Existing_adjustments_are_kept_unless_reset()
    {
        var kept = MemberAccess.ComputeEffective(Driver, ["inventory:view"], ["deliveries:complete"], Areas(), reset: false);
        var reset = MemberAccess.ComputeEffective(Driver, ["inventory:view"], ["deliveries:complete"], Areas(), reset: true);

        Assert.Contains("inventory:view", kept);
        Assert.DoesNotContain("deliveries:complete", kept);
        Assert.Equal(Driver, reset);
    }

    [Fact]
    public void Level_of_reads_highest_complete_level()
    {
        var inventory = MemberAccess.Find("inventory")!;
        var orders = MemberAccess.Find("orders")!;

        Assert.Equal(AccessLevels.View, inventory.LevelOf(Harvester));
        Assert.Equal(AccessLevels.Off, inventory.LevelOf(Driver));
        Assert.Equal(AccessLevels.View, orders.LevelOf(Harvester));
        Assert.Equal(AccessLevels.Edit, MemberAccess.Find("deliveries")!.LevelOf(Driver));
    }

    [Fact]
    public void Manager_cannot_grant_beyond_their_own_permissions()
    {
        var effective = MemberAccess.ComputeEffective(Driver, [], [], Areas(("customers", "edit")), reset: false);

        var violation = MemberAccess.EvaluateAccessChange(false, Manager, targetIsOwner: false, hasAdjustments: false, Driver, effective);

        Assert.Equal(StatusCodes.Status403Forbidden, violation?.StatusCode);
        Assert.Contains("customers:manage", violation!.Detail);
    }

    [Fact]
    public void Manager_can_grant_what_they_hold_and_remove_access()
    {
        var effective = MemberAccess.ComputeEffective(Driver, [], [], Areas(("inventory", "edit"), ("deliveries", "off")), reset: false);

        Assert.Null(MemberAccess.EvaluateAccessChange(false, Manager, false, false, Driver, effective));
    }

    [Fact]
    public void Nobody_changes_their_own_access()
    {
        Assert.Equal(StatusCodes.Status403Forbidden, MemberAccess.EvaluateAccessChange(true, Manager, false, false, Driver, Driver)?.StatusCode);
    }

    [Fact]
    public void Access_changes_require_staff_manage_roles()
    {
        var violation = MemberAccess.EvaluateAccessChange(false, new HashSet<string> { "staff:view" }, false, false, Driver, Driver);

        Assert.Equal(StatusCodes.Status403Forbidden, violation?.StatusCode);
    }

    [Fact]
    public void Owner_access_cannot_be_adjusted()
    {
        var violation = MemberAccess.EvaluateAccessChange(false, Manager, targetIsOwner: true, hasAdjustments: true, Driver, Driver);

        Assert.Equal(StatusCodes.Status400BadRequest, violation?.StatusCode);
    }

    [Fact]
    public void Manager_cannot_change_an_owner()
    {
        var violation = TeamAuthorization.EvaluateRoleChange(
            isSelf: false, callerIsOwner: false, Manager,
            currentRoleCodes: new HashSet<string> { TeamAuthorization.OwnerRole },
            added: [], removed: [], targetIsActive: true, otherActiveOwnerExists: true);

        Assert.Equal(StatusCodes.Status403Forbidden, violation?.StatusCode);
    }

    [Fact]
    public void Unknown_areas_and_levels_are_rejected()
    {
        Assert.Equal(StatusCodes.Status400BadRequest, MemberAccess.ValidateAreas(Areas(("payroll", "view")))?.StatusCode);
        Assert.Equal(StatusCodes.Status400BadRequest, MemberAccess.ValidateAreas(Areas(("inventory", "admin")))?.StatusCode);
        Assert.Null(MemberAccess.ValidateAreas(Areas(("inventory", "edit"))));
    }

    [Fact]
    public void Pack_is_off_or_edit_and_reports_has_view_and_edit()
    {
        Assert.Equal(StatusCodes.Status400BadRequest, MemberAccess.ValidateAreas(Areas(("pack", "view")))?.StatusCode);
        Assert.Null(MemberAccess.ValidateAreas(Areas(("reports", "view"))));
        Assert.Null(MemberAccess.ValidateAreas(Areas(("reports", "edit"))));
        Assert.Equal(AccessLevels.Edit, MemberAccess.Find("pack")!.LevelOf(Harvester));
        Assert.Equal(AccessLevels.Off, MemberAccess.Find("pack")!.LevelOf(Driver));
        Assert.Equal(AccessLevels.Off, MemberAccess.Find("reports")!.LevelOf(Driver));
        Assert.Equal(
            AccessLevels.View,
            MemberAccess.Find("reports")!.LevelOf(new HashSet<string> { "analytics:production_view" }));
        Assert.Equal(
            AccessLevels.Edit,
            MemberAccess.Find("reports")!.LevelOf(new HashSet<string>
            {
                "analytics:production_view",
                "analytics:financial_view",
            }));
    }

    [Fact]
    public void Team_is_a_toggle_that_carries_every_staff_permission()
    {
        Assert.Equal(StatusCodes.Status400BadRequest, MemberAccess.ValidateAreas(Areas(("team", "view")))?.StatusCode);

        var effective = MemberAccess.ComputeEffective(new HashSet<string>(), [], [], Areas(("team", "edit")), reset: true);

        Assert.Equal(["roles:view", "staff:invite", "staff:manage_roles", "staff:remove", "staff:view"], effective.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Dispatch_is_a_toggle_that_adds_and_removes_assigning()
    {
        Assert.Equal(StatusCodes.Status400BadRequest, MemberAccess.ValidateAreas(Areas(("dispatch", "view")))?.StatusCode);

        var on = MemberAccess.ComputeEffective(Driver, [], [], Areas(("dispatch", "edit")), reset: false);
        var off = MemberAccess.ComputeEffective(on, [], [], Areas(("dispatch", "off"), ("deliveries", "edit")), reset: false);

        Assert.Contains("deliveries:assign", on);
        Assert.Equal(AccessLevels.Edit, MemberAccess.Find("dispatch")!.LevelOf(on));
        Assert.DoesNotContain("deliveries:assign", off);
        Assert.Contains("deliveries:view", off);
        Assert.Equal(AccessLevels.Off, MemberAccess.LevelsOf(Driver)["dispatch"]);
    }

    [Fact]
    public void Refunds_are_a_toggle_that_leaves_the_orders_alone()
    {
        Assert.Equal(StatusCodes.Status400BadRequest, MemberAccess.ValidateAreas(Areas(("refunds", "view")))?.StatusCode);

        var on = MemberAccess.ComputeEffective(Harvester, [], [], Areas(("refunds", "edit")), reset: false);
        var off = MemberAccess.ComputeEffective(on, [], [], Areas(("refunds", "off"), ("orders", "edit")), reset: false);

        Assert.Contains("orders:refund", on);
        Assert.Equal(AccessLevels.Edit, MemberAccess.Find("refunds")!.LevelOf(on));
        Assert.DoesNotContain("orders:refund", off);
        Assert.Contains("orders:view", off);
        // Editing orders doesn't bring refunds with it.
        Assert.Equal(AccessLevels.Off, MemberAccess.LevelsOf(Harvester)["refunds"]);
    }

    [Fact]
    public void Cancelling_bills_is_a_toggle_that_editing_orders_does_not_bring()
    {
        Assert.Equal(StatusCodes.Status400BadRequest, MemberAccess.ValidateAreas(Areas(("bills", "view")))?.StatusCode);

        var editor = MemberAccess.ComputeEffective(new HashSet<string>(), [], [], Areas(("orders", "edit")), reset: true);
        var on = MemberAccess.ComputeEffective(editor, [], [], Areas(("bills", "edit")), reset: false);
        var off = MemberAccess.ComputeEffective(on, [], [], Areas(("bills", "off"), ("orders", "edit")), reset: false);

        Assert.Equal(AccessLevels.Off, MemberAccess.LevelsOf(editor)["bills"]);
        Assert.Equal(AccessLevels.Edit, MemberAccess.LevelsOf(on)["bills"]);
        Assert.Equal(editor.Order(StringComparer.Ordinal), off.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Downloading_customers_is_a_toggle_that_editing_them_does_not_bring()
    {
        Assert.Equal(StatusCodes.Status400BadRequest, MemberAccess.ValidateAreas(Areas(("customer_downloads", "view")))?.StatusCode);

        var editor = MemberAccess.ComputeEffective(new HashSet<string>(), [], [], Areas(("customers", "edit")), reset: true);
        var on = MemberAccess.ComputeEffective(editor, [], [], Areas(("customer_downloads", "edit")), reset: false);
        var off = MemberAccess.ComputeEffective(on, [], [], Areas(("customer_downloads", "off"), ("customers", "view")), reset: false);

        Assert.Equal(AccessLevels.Off, MemberAccess.LevelsOf(editor)["customer_downloads"]);
        Assert.Equal(AccessLevels.Edit, MemberAccess.LevelsOf(on)["customer_downloads"]);
        Assert.Equal(["customers:view"], off);
    }

    [Fact]
    public void Member_without_roles_holds_exactly_the_ticked_areas()
    {
        var effective = MemberAccess.ComputeEffective(
            new HashSet<string>(), [], [], Areas(("catalog", "view"), ("tasks", "edit"), ("grow", "off")), reset: true);

        Assert.Equal(
            ["crops:view", "tasks:complete", "tasks:create", "tasks:delete", "tasks:edit", "tasks:view"],
            effective.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Levels_of_a_preset_read_each_area()
    {
        var levels = MemberAccess.LevelsOf(Driver);

        Assert.Equal(MemberAccess.Areas.Length, levels.Count);
        Assert.Equal(AccessLevels.Edit, levels["deliveries"]);
        Assert.Equal(AccessLevels.View, levels["orders"]);
        Assert.Equal(AccessLevels.Off, levels["team"]);
    }

    [Fact]
    public void Full_levels_give_every_area_its_highest_level()
    {
        var full = MemberAccess.FullLevels();

        Assert.Equal(AccessLevels.Edit, full["team"]);
        Assert.Equal(AccessLevels.Edit, full["catalog"]);
        Assert.Equal(AccessLevels.Edit, full["reports"]);
    }

    [Fact]
    public void Invites_skip_manage_roles_but_still_block_escalation()
    {
        var inviter = new HashSet<string> { "staff:invite", "tasks:view" };
        var tasks = MemberAccess.ComputeEffective(new HashSet<string>(), [], [], Areas(("tasks", "view")), reset: true);
        var inventory = MemberAccess.ComputeEffective(new HashSet<string>(), [], [], Areas(("inventory", "view")), reset: true);

        Assert.Null(MemberAccess.EvaluateAccessChange(false, inviter, false, false, new HashSet<string>(), tasks, requireManageRoles: false));
        Assert.Equal(
            StatusCodes.Status403Forbidden,
            MemberAccess.EvaluateAccessChange(false, inviter, false, false, new HashSet<string>(), inventory, requireManageRoles: false)?.StatusCode);
    }

    [Fact]
    public void Every_area_code_is_a_known_permission()
    {
        string[] known =
        [
            "tasks:view", "tasks:complete", "tasks:edit", "tasks:create", "tasks:delete",
            "crops:view", "crops:manage",
            "facilities:view", "facilities:manage", "labor:view", "labor:log", "labor:manage",
            "organization:view", "organization:manage", "billing:view", "roles:view",
            "production:batch_view", "production:tray_view", "production:batch_create", "production:batch_edit",
            "production:batch_terminate", "production:tray_move", "production:cull_record", "production:yield_record",
            "orders:view", "orders:fulfill", "orders:create", "orders:edit", "orders:refund", "bills:manage", "bills:download",
            "payments:manage", "apps:manage", "gst:manage",
            "inventory:view", "inventory:receive", "inventory:adjust", "inventory:consume",
            "customers:view", "customers:manage", "customers:export", "customers:message", "deliveries:view", "deliveries:complete", "deliveries:assign", "deliveries:manage",
            "analytics:view", "analytics:production_view", "analytics:financial_view",
            "audit:traceability_view", "staff:view", "staff:invite", "staff:manage_roles", "staff:remove",
        ];

        Assert.All(MemberAccess.Areas.SelectMany(a => a.AllCodes), code => Assert.Contains(code, known));
    }

    [Fact]
    public void ChangingOneAreaOfARoleLeavesTheOthersAlone()
    {
        HashSet<string> role = ["orders:view", "orders:create", "orders:edit", "orders:refund", "inventory:view", "inventory:consume", "labor:log"];

        var after = MemberAccess.Change(role, Areas(("refunds", "off"), ("customers", "view"), ("inventory", "view")));

        // Orders still needs orders:view, and stock was already at "view", so its extra code stays too.
        Assert.Equal(
            ["customers:view", "inventory:consume", "inventory:view", "labor:log", "orders:create", "orders:edit", "orders:view"],
            after.Order(StringComparer.Ordinal));
        Assert.Equal(["orders:view"], MemberAccess.Change(new HashSet<string>(), Areas(("orders", "view"), ("pack", "off"))));
        Assert.Empty(MemberAccess.Change(new HashSet<string> { "orders:view" }, Areas(("orders", "off"))));
    }

    [Fact]
    public void MoneySettingsAreNeverPartOfFarmSettings()
    {
        var settings = MemberAccess.Change(new HashSet<string>(), Areas(("settings", "edit")));
        Assert.DoesNotContain(settings, MoneySettings.Permissions.Contains);
        Assert.Equal(MoneySettings.Permissions.Order(), MemberAccess.Change(new HashSet<string>(), Areas(("money", "edit"))).Order());
    }
}
