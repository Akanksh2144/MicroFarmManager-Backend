using MicroFarmManager.Domain.Common;
using MicroFarmManager.Infrastructure.Tenancy;

namespace MicroFarmManager.Api.Security;

/// <summary>
/// Copies the farm_id JWT claim into the scoped tenant context. Runs after
/// authentication; the EF Core global query filters read the tenant from here,
/// so no handler ever writes a FarmId predicate by hand.
/// </summary>
public sealed class TenantResolutionMiddleware
{
    private readonly RequestDelegate _next;

    public TenantResolutionMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext context, AmbientTenantContext tenantContext)
    {
        if (context.User.Identity?.IsAuthenticated == true)
        {
            var farmClaim = context.User.FindFirst("farm_id")?.Value;

            if (Guid.TryParse(farmClaim, out var farmId) && farmId != Guid.Empty)
            {
                tenantContext.SetFarm(FarmId.From(farmId));
            }
            else if (context.Request.Path.StartsWithSegments("/api")
                && !IsPreTenantEndpoint(context.Request.Path))
            {
                // Fail loudly instead of letting the query filters silently hide
                // every row, which would surface as confusing "no data" responses.
                // Organization onboarding is the one authenticated API flow that
                // must run before the user has a farm_id claim.
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new
                {
                    error = "tenant_missing",
                    message = "The access token has no farm_id claim. Complete organization onboarding or refresh the token after joining a farm.",
                });
                return;
            }
        }

        await _next(context);
    }

    private static bool IsPreTenantEndpoint(PathString path) =>
        path.StartsWithSegments("/api/v1/onboarding");
}

public static class TenantResolutionMiddlewareExtensions
{
    public static IApplicationBuilder UseTenantResolution(this IApplicationBuilder app) =>
        app.UseMiddleware<TenantResolutionMiddleware>();
}
