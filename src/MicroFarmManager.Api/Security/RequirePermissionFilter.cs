using MicroFarmManager.Application.Abstractions;

namespace MicroFarmManager.Api.Security;

/// <summary>
/// Endpoint filter that authorizes the caller against the organization-level
/// RBAC catalog (the same permissions the database RLS policies enforce via
/// has_permission). The caller passes when they hold at least one of the
/// supplied codes in the current tenant; otherwise the request ends with a
/// 403 problem response before the handler runs.
/// </summary>
public sealed class RequirePermissionFilter(params string[] anyOf) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var checker = context.HttpContext.RequestServices.GetRequiredService<IPermissionChecker>();
        var allowed = await checker.HasAnyPermissionAsync(anyOf, context.HttpContext.RequestAborted).ConfigureAwait(false);
        if (!allowed)
        {
            return PermissionAuthorizationExtensions.PermissionDenied(anyOf);
        }

        return await next(context).ConfigureAwait(false);
    }
}

/// <summary>
/// Endpoint filter for routes that any member of the farm may use (reference
/// data, notifications). Rejects callers whose token still names the farm
/// after their membership was removed or suspended.
/// </summary>
public sealed class RequireActiveMemberFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var checker = context.HttpContext.RequestServices.GetRequiredService<IPermissionChecker>();
        if (!await checker.IsActiveMemberAsync(context.HttpContext.RequestAborted).ConfigureAwait(false))
        {
            return PermissionAuthorizationExtensions.NotAMember();
        }

        return await next(context).ConfigureAwait(false);
    }
}

/// <summary>
/// Endpoint filter for routes that belong to a module. A brand that has the module
/// switched off gets a 403 with code "module_off", so the panel can tell it apart
/// from a missing permission.
/// </summary>
public sealed class RequireModuleFilter(string moduleCode) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var checker = context.HttpContext.RequestServices.GetRequiredService<IPermissionChecker>();
        if (!await checker.IsModuleEnabledAsync(moduleCode, context.HttpContext.RequestAborted).ConfigureAwait(false))
        {
            return PermissionAuthorizationExtensions.ModuleOff(moduleCode);
        }

        return await next(context).ConfigureAwait(false);
    }
}

/// <summary>
/// Farms add people by email and tick what they can do. Brands use links and roles. Each has its
/// own routes, and this keeps one from being changed with the other's: the operations app still
/// has the farm's screens, and a brand added to with those would get someone who can't join.
/// </summary>
public sealed class TeamKindFilter(bool isForFarms) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var checker = context.HttpContext.RequestServices.GetRequiredService<IPermissionChecker>();
        if (await checker.IsModuleEnabledAsync(Modules.Farm, context.HttpContext.RequestAborted).ConfigureAwait(false) == isForFarms)
        {
            return await next(context).ConfigureAwait(false);
        }

        // A brand's own pages have nothing for a farm, and no farm's screen asks for them.
        return isForFarms
            ? Results.Problem(
                title: "Change your team on the website",
                detail: "Open Settings, Team on the website to change your team.",
                statusCode: StatusCodes.Status409Conflict,
                extensions: new Dictionary<string, object?> { ["code"] = "team_on_website" })
            : Results.Problem(title: "Not found", detail: "Farms add people by email in Settings, Team.", statusCode: StatusCodes.Status404NotFound);
    }
}

public static class PermissionAuthorizationExtensions
{
    /// <summary>For farms only, or for brands only. Put it after the permission check, so a stranger learns nothing.</summary>
    public static RouteHandlerBuilder ForTeamsOf(this RouteHandlerBuilder builder, bool farms) => builder.AddEndpointFilter(new TeamKindFilter(farms));

    /// <summary>Requires an active membership in the resolved tenant for every route in the group.</summary>
    public static TBuilder RequireActiveMember<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddEndpointFilter(new RequireActiveMemberFilter());
    }

    /// <summary>Requires the module to be on for the resolved tenant.</summary>
    public static TBuilder RequireModule<TBuilder>(this TBuilder builder, string moduleCode)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleCode);
        return builder.AddEndpointFilter(new RequireModuleFilter(moduleCode));
    }

    public static IResult ModuleOff(string moduleCode) => Results.Problem(
        title: "Not switched on",
        detail: "This part of the product is switched off for your brand.",
        statusCode: StatusCodes.Status403Forbidden,
        extensions: new Dictionary<string, object?> { ["code"] = "module_off", ["module"] = moduleCode });

    public static IResult NotAMember() => Results.Problem(
        title: "Not a member of this brand",
        detail: "Your access to this brand has been removed or paused. Ask an owner to restore it, or switch brands.",
        statusCode: StatusCodes.Status403Forbidden);

    /// <summary>
    /// Requires the caller to hold at least one of the given permission codes
    /// in the resolved tenant. Runs after tenant resolution, before the handler.
    /// </summary>
    public static RouteHandlerBuilder RequirePermission(this RouteHandlerBuilder builder, params string[] anyOf)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (anyOf.Length == 0)
        {
            throw new ArgumentException("At least one permission code is required.", nameof(anyOf));
        }

        return builder.AddEndpointFilter(new RequirePermissionFilter(anyOf));
    }

    /// <summary>403 problem for handlers that check a permission after loading the target.</summary>
    public static IResult PermissionDenied(params string[] anyOf) => Results.Problem(
        title: "Permission denied",
        detail: anyOf.All(MoneySettings.Permissions.Contains)
            ? MoneySettings.Denied
            : anyOf.Length == 1 ? $"This action requires: {anyOf[0]}." : $"This action requires one of: {string.Join(", ", anyOf)}.",
        statusCode: StatusCodes.Status403Forbidden);

    /// <summary>403 problem when the caller's membership does not cover the facility.</summary>
    public static IResult FacilityAccessDenied() => Results.Problem(
        title: "Permission denied",
        detail: "Your membership does not have access to this facility.",
        statusCode: StatusCodes.Status403Forbidden);
}
