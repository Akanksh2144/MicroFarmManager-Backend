using MicroFarmManager.Infrastructure.Tenancy;

namespace MicroFarmManager.Api.Security;

public static class PermissionEndpointExtensions
{
    /// <summary>
    /// Requires the caller's active membership to grant at least one of the
    /// permission codes (the same codes <c>has_permission</c> checks in SQL).
    /// </summary>
    public static TBuilder RequirePermission<TBuilder>(this TBuilder builder, params string[] anyOf)
        where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (context, next) =>
        {
            var access = context.HttpContext.RequestServices.GetRequiredService<CallerAccess>();
            if (!access.HasAnyPermission(anyOf))
            {
                return Results.Problem(
                    title: "Forbidden",
                    detail: $"This action requires one of these permissions: {string.Join(", ", anyOf)}.",
                    statusCode: StatusCodes.Status403Forbidden);
            }

            return await next(context);
        });
}
