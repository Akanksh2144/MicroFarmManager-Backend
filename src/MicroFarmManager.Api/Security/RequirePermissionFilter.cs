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
            return Results.Problem(
                title: "Permission denied",
                detail: $"This action requires one of: {string.Join(", ", anyOf)}.",
                statusCode: StatusCodes.Status403Forbidden);
        }

        return await next(context).ConfigureAwait(false);
    }
}

public static class PermissionAuthorizationExtensions
{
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
    public static IResult PermissionDenied(string permissionCode) => Results.Problem(
        title: "Permission denied",
        detail: $"This action requires: {permissionCode}.",
        statusCode: StatusCodes.Status403Forbidden);

    /// <summary>403 problem when the caller's membership does not cover the facility.</summary>
    public static IResult FacilityAccessDenied() => Results.Problem(
        title: "Permission denied",
        detail: "Your membership does not have access to this facility.",
        statusCode: StatusCodes.Status403Forbidden);
}
