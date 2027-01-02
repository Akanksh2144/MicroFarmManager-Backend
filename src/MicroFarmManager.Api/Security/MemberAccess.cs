namespace MicroFarmManager.Api.Security;

/// <summary>
/// An app area a member can be given off, view or edit access to. Each level
/// is a bundle of existing permission codes; <see cref="Edit"/> lists the codes
/// added on top of <see cref="View"/>. An area with no view codes only has off
/// and edit; one with no edit codes only has off and view.
/// </summary>
public sealed record AccessArea(string Code, string Label, string Description, string[] View, string[] Edit)
{
    public bool HasView => View.Length > 0;

    public bool HasEdit => Edit.Length > 0;

    public bool Supports(string level) => level switch
    {
        AccessLevels.View => HasView,
        AccessLevels.Edit => HasEdit,
        _ => level == AccessLevels.Off,
    };

    public IEnumerable<string> CodesFor(string level) => level switch
    {
        AccessLevels.Edit => View.Concat(Edit),
        AccessLevels.View => View,
        _ => [],
    };

    public IEnumerable<string> AllCodes => View.Concat(Edit);

    /// <summary>The highest level whose codes are all present.</summary>
    public string LevelOf(IReadOnlySet<string> permissions)
    {
        if (!View.All(permissions.Contains))
        {
            return AccessLevels.Off;
        }

        if (HasEdit && Edit.All(permissions.Contains))
        {
            return AccessLevels.Edit;
        }

        return HasView ? AccessLevels.View : AccessLevels.Off;
    }
}

public static class AccessLevels
{
    public const string Off = "off";
    public const string View = "view";
    public const string Edit = "edit";

    public static bool IsValid(string? level) => level is Off or View or Edit;
}

/// <param name="Level">"view" for seeing, "edit" for changing.</param>
public sealed record AreaLevel(string Area, string Level);

/// <summary>
/// What a team member can see and do, and who may change it. Owners hold every
/// permission through the owner role. Everyone else holds either the codes of
/// the roles chosen for them, or exactly the codes of the areas ticked for them,
/// stored as per-member grants. Roles also fill in that checklist as presets.
/// </summary>
public static class MemberAccess
{
    public static readonly AccessArea[] Areas =
    [
        new("tasks", "Tasks", "Today's work list",
            ["tasks:view"],
            ["tasks:complete", "tasks:edit", "tasks:create", "tasks:delete"]),
        new("grow", "Grow", "Batches, trays and culls",
            ["production:batch_view", "production:tray_view"],
            ["production:batch_create", "production:batch_edit", "production:batch_terminate", "production:tray_move", "production:cull_record"]),
        new("pack", "Pack", "Harvest weights and order packing",
            [],
            ["orders:view", "production:yield_record", "orders:fulfill"]),
        new("inventory", "Inventory", "Seed, media and packaging stock",
            ["inventory:view"],
            ["inventory:receive", "inventory:adjust", "inventory:consume"]),
        new("orders", "Orders", "Sales orders",
            ["orders:view"],
            ["orders:create", "orders:edit"]),
        new("customers", "Customers", "Customer records",
            ["customers:view"],
            ["customers:manage"]),
        new("deliveries", "Deliveries", "Routes, stops and proof of delivery",
            ["deliveries:view"],
            ["deliveries:complete"]),
        new("catalog", "Crops", "Crops, grow cycles and products",
            ["crops:view"],
            ["crops:manage"]),
        new("facilities", "Facilities", "Rooms, racks and shelves",
            ["facilities:view"],
            ["facilities:manage"]),
        new("reports", "Reports", "Yield, loss and financial analytics",
            ["analytics:production_view"],
            ["analytics:financial_view"]),
        new("settings", "Farm settings", "Organization details and plan",
            ["organization:view", "billing:view"],
            ["organization:manage"]),
        new(TeamArea, "Manage team", "Invite members and change their access",
            [],
            ["staff:view", "staff:invite", "staff:manage_roles", "staff:remove", "roles:view"]),
        new(DispatchArea, "Assign deliveries", "Give delivery stops to drivers",
            [],
            ["deliveries:view", "deliveries:assign"]),
        new(DeliverySetupArea, "Set up deliveries", "Change delivery areas, times and charges",
            [],
            ["deliveries:view", "deliveries:manage"]),
        new(RefundsArea, "Refund orders", "Give customers their money back",
            [],
            ["orders:view", "orders:refund"]),
        new(BillsArea, "Cancel bills", "Cancel a bill and make a new one",
            [],
            ["orders:view", "bills:manage"]),
        new(BillDownloadsArea, "Download bills", "Save a month's bills and GST as a file",
            [],
            ["orders:view", "bills:download"]),
        new(DownloadsArea, "Download customers", "Save the customer list as a file",
            [],
            ["customers:view", "customers:export"]),
        new(OffersArea, "Send offers", "Send offers to customers on WhatsApp, which the brand pays Meta for",
            [],
            ["customers:view", "customers:message"]),
        new(MoneyArea, "Money settings", "Payment accounts, the UPI ID, connected apps and GST",
            [],
            MoneySettings.Permissions),
    ];

    /// <summary>The area shown as the "Can manage team" toggle: off or edit only.</summary>
    public const string TeamArea = "team";

    /// <summary>The area shown as the "Can assign deliveries" toggle: off or edit only.</summary>
    public const string DispatchArea = "dispatch";

    /// <summary>The area shown as the "Can set up deliveries" toggle: off or edit only.</summary>
    public const string DeliverySetupArea = "delivery_setup";

    /// <summary>The area shown as the "Can refund orders" toggle: off or edit only.</summary>
    public const string RefundsArea = "refunds";

    /// <summary>The area shown as the "Can cancel bills" toggle: off or edit only.</summary>
    public const string BillsArea = "bills";

    /// <summary>The area shown as the "Can download bills" toggle: off or edit only.</summary>
    public const string BillDownloadsArea = "bill_downloads";

    /// <summary>The area shown as the "Can change money settings" toggle: off or edit only.</summary>
    public const string MoneyArea = "money";

    /// <summary>The area shown as the "Can download customers" toggle: off or edit only.</summary>
    public const string DownloadsArea = "customer_downloads";

    /// <summary>The area shown as the "Can send offers" toggle: off or edit only.</summary>
    public const string OffersArea = "customer_offers";

    /// <summary>Each area at the highest level <paramref name="permissions"/> fully covers.</summary>
    public static Dictionary<string, string> LevelsOf(IReadOnlySet<string> permissions) =>
        Areas.ToDictionary(a => a.Code, a => a.LevelOf(permissions), StringComparer.Ordinal);

    /// <summary>Every area at its highest level: what an owner sees.</summary>
    public static Dictionary<string, string> FullLevels() =>
        Areas.ToDictionary(a => a.Code, a => a.HasEdit ? AccessLevels.Edit : AccessLevels.View, StringComparer.Ordinal);

    public static AccessArea? Find(string code) => Areas.FirstOrDefault(a => a.Code == code);

    /// <summary>
    /// The member's permissions after applying <paramref name="areas"/> to their
    /// current state. Codes of areas that are not mentioned keep their current
    /// state, so an unchanged area is never silently rewritten; codes shared
    /// between areas (orders:view sits in Pack and Orders) stay when any
    /// mentioned area still needs them.
    /// </summary>
    /// <param name="basePermissions">The permissions of the member's (new) roles.</param>
    /// <param name="grants">Existing per-member grants.</param>
    /// <param name="denies">Existing per-member denies.</param>
    /// <param name="reset">Drop existing adjustments and start from the role preset.</param>
    public static HashSet<string> ComputeEffective(
        IReadOnlySet<string> basePermissions,
        IEnumerable<string> grants,
        IEnumerable<string> denies,
        IReadOnlyDictionary<string, string> areas,
        bool reset)
    {
        var effective = new HashSet<string>(basePermissions, StringComparer.Ordinal);
        if (!reset)
        {
            effective.UnionWith(grants);
            effective.ExceptWith(denies);
        }

        var required = new HashSet<string>(StringComparer.Ordinal);
        var covered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (code, level) in areas)
        {
            if (Find(code) is not { } area)
            {
                continue;
            }

            covered.UnionWith(area.AllCodes);
            required.UnionWith(area.CodesFor(level));
        }

        covered.ExceptWith(required);
        effective.ExceptWith(covered);
        effective.UnionWith(required);
        return effective;
    }

    /// <summary>
    /// What a role can do after only the named areas change. An area that isn't named, or is
    /// already at its level, keeps exactly the codes it has, and a code another area still
    /// needs stays: taking refunds away must not hide orders.
    /// </summary>
    public static HashSet<string> Change(IReadOnlySet<string> permissions, IReadOnlyDictionary<string, string> areas)
    {
        var levels = LevelsOf(permissions);
        var changed = Areas.Where(a => areas.TryGetValue(a.Code, out var level) && level != levels[a.Code]).ToList();
        var needed = Areas.SelectMany(a => a.CodesFor(areas.GetValueOrDefault(a.Code, levels[a.Code]))).ToHashSet(StringComparer.Ordinal);

        var after = new HashSet<string>(permissions, StringComparer.Ordinal);
        after.ExceptWith(changed.SelectMany(a => a.AllCodes).Where(code => !needed.Contains(code)));
        after.UnionWith(changed.SelectMany(a => a.CodesFor(areas[a.Code])));
        return after;
    }

    /// <summary>The grant and deny rows that turn <paramref name="basePermissions"/> into <paramref name="effective"/>.</summary>
    public static (string[] Grants, string[] Denies) Adjustments(IReadOnlySet<string> basePermissions, IReadOnlySet<string> effective) => (
        effective.Where(p => !basePermissions.Contains(p)).Order(StringComparer.Ordinal).ToArray(),
        basePermissions.Where(p => !effective.Contains(p)).Order(StringComparer.Ordinal).ToArray());

    /// <summary>Validates the request shape: known areas and levels.</summary>
    public static TeamRuleViolation? ValidateAreas(IReadOnlyDictionary<string, string>? areas)
    {
        foreach (var (code, level) in areas ?? new Dictionary<string, string>())
        {
            if (Find(code) is not { } area)
            {
                return new(StatusCodes.Status400BadRequest, $"Unknown access area '{code}'.", "Areas");
            }

            if (!AccessLevels.IsValid(level) || !area.Supports(level))
            {
                var levels = string.Join(", ", new[] { AccessLevels.Off, AccessLevels.View, AccessLevels.Edit }.Where(area.Supports));
                return new(StatusCodes.Status400BadRequest, $"Access for '{code}' must be one of: {levels}.", "Areas");
            }
        }

        return null;
    }

    /// <summary>
    /// What some permissions mean in the words people see: which areas, and whether it's seeing or
    /// changing. A code only needed for looking, such as orders:view, never counts as changing.
    /// </summary>
    public static AreaLevel[] Describe(IReadOnlyCollection<string> codes) =>
    [
        .. Areas
            .Select(area => new AreaLevel(area.Code,
                area.Edit.Any(code => !LookingCodes.Contains(code) && codes.Contains(code)) ? AccessLevels.Edit
                : area.View.Any(codes.Contains) ? AccessLevels.View
                : AccessLevels.Off))
            .Where(area => area.Level != AccessLevels.Off),
    ];

    private static readonly HashSet<string> LookingCodes = Areas.SelectMany(area => area.View).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Per-member access: owners always keep full access, nobody changes their
    /// own, and permissions the member gains must all be held by the caller.
    /// Owner changes are checked separately by <see cref="TeamAuthorization.EvaluateRoleChange"/>.
    /// </summary>
    /// <param name="requireManageRoles">False for invites, which are gated by staff:invite instead.</param>
    public static TeamRuleViolation? EvaluateAccessChange(
        bool isSelf,
        IReadOnlySet<string> callerPermissions,
        bool targetIsOwner,
        bool hasAdjustments,
        IReadOnlySet<string> currentEffective,
        IReadOnlySet<string> newEffective,
        bool requireManageRoles = true)
    {
        if (isSelf)
        {
            return new(StatusCodes.Status403Forbidden, "You cannot change your own access.");
        }

        if (requireManageRoles && !callerPermissions.Contains("staff:manage_roles"))
        {
            return new(StatusCodes.Status403Forbidden, "Changing access requires the staff:manage_roles permission.");
        }

        if (targetIsOwner && hasAdjustments)
        {
            return new(StatusCodes.Status400BadRequest, "Owners always have full access; their access cannot be narrowed or widened.", "Areas");
        }

        var beyond = newEffective
            .Where(p => !currentEffective.Contains(p) && !callerPermissions.Contains(p))
            .Order(StringComparer.Ordinal)
            .ToList();
        return beyond.Count == 0
            ? null
            : new(StatusCodes.Status403Forbidden, $"You cannot give access you do not have yourself: {string.Join(", ", beyond)}.");
    }
}
