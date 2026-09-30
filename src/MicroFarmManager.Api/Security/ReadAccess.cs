namespace MicroFarmManager.Api.Security;

/// <summary>
/// Permission sets for read routes. A role that can act on an area can also
/// read it (a harvester fulfils orders without orders:view on some custom
/// roles), so each set lists the view code plus the codes whose screens need
/// the data. Mirrors the system roles in provision_organization_system_roles.
/// </summary>
public static class ReadAccess
{
    public static readonly string[] Customers =
        ["customers:view", "customers:manage", "orders:view", "orders:create"];

    public static readonly string[] Orders =
        ["orders:view", "orders:create", "orders:edit", "orders:fulfill", "production:batch_create"];

    public static readonly string[] Inventory =
        ["inventory:view", "inventory:adjust", "inventory:consume", "inventory:receive"];

    public static readonly string[] PackagedStock =
        ["inventory:view", "orders:view", "orders:fulfill"];

    public static readonly string[] Harvest =
        ["production:yield_record", "production:batch_view", "orders:view", "orders:fulfill"];

    public static readonly string[] Batches =
        ["production:batch_view", "production:tray_view", "production:yield_record", "tasks:view"];

    public static readonly string[] Tasks =
        ["tasks:view", "tasks:complete", "tasks:create", "production:batch_view"];

    public static readonly string[] Reports = ["analytics:view"];

    public static readonly string[] Traceability = ["audit:traceability_view", "analytics:view"];
}
