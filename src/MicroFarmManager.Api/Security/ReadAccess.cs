using MicroFarmManager.Application.Abstractions;

namespace MicroFarmManager.Api.Security;

/// <summary>
/// Permission sets for read routes. A role that can act on an area can also
/// read it (a harvester fulfils orders without orders:view on some custom
/// roles), so each set lists the view code plus the codes whose screens need
/// the data. Mirrors the system roles in provision_organization_system_roles.
/// </summary>
public static class ReadAccess
{
    /// <summary>Whoever looks after customers, or picks one for a new order.</summary>
    public static readonly string[] Customers =
        ["customers:view", "customers:manage", "orders:create"];

    /// <summary>
    /// The customer list and one customer's details. A farm's order screens load the whole list,
    /// so seeing orders is enough there. A brand's don't, so a packer can't read everyone's details.
    /// </summary>
    public static async Task<bool> MaySeeCustomersAsync(IPermissionChecker permissions, CancellationToken cancellationToken) =>
        await permissions.HasAnyPermissionAsync(Customers, cancellationToken).ConfigureAwait(false)
        || (await permissions.HasPermissionAsync("orders:view", cancellationToken).ConfigureAwait(false)
            && await permissions.IsModuleEnabledAsync(Modules.Farm, cancellationToken).ConfigureAwait(false));

    public static async ValueTask<object?> RequireCustomersAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next) =>
        await MaySeeCustomersAsync(
            context.HttpContext.RequestServices.GetRequiredService<IPermissionChecker>(), context.HttpContext.RequestAborted).ConfigureAwait(false)
            ? await next(context).ConfigureAwait(false)
            : PermissionAuthorizationExtensions.PermissionDenied(Customers);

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
