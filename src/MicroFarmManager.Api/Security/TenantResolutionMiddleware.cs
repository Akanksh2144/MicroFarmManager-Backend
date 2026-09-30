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

    public async Task InvokeAsync(
        HttpContext context,
        AmbientTenantContext tenantContext,
        CallerAccess callerAccess,
        IMembershipDirectory memberships)
    {
        if (context.User.Identity?.IsAuthenticated == true
            && Guid.TryParse(context.User.FindFirst("sub")?.Value, out var userId)
            && userId != Guid.Empty)
        {
            callerAccess.UserId = userId;
            Guid? organizationId = Guid.TryParse(context.User.FindFirst("farm_id")?.Value, out var farmId) && farmId != Guid.Empty
                ? farmId
                : await memberships.FindActiveOrganizationAsync(userId, context.RequestAborted);

            // The claim is minted at token issue; a membership removed or
            // suspended since then must stop working immediately.
            var membershipRevoked = false;
            if (organizationId is { } orgId)
            {
                callerAccess.Membership = await memberships.GetAccessAsync(userId, orgId, context.RequestAborted);
                if (callerAccess.Membership is not null)
                {
                    tenantContext.SetFarm(FarmId.From(orgId));
                }
                else
                {
                    membershipRevoked = true;
                }
            }

            if (!tenantContext.HasFarm
                && context.Request.Path.StartsWithSegments("/api")
                && !IsPreTenantRequest(context.Request))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(membershipRevoked
                    ? new
                    {
                        error = "membership_inactive",
                        message = "Your membership in this farm is no longer active. Switch farms or ask an owner to restore access.",
                    }
                    : new
                    {
                        error = "tenant_missing",
                        message = "The access token has no farm_id claim. Complete organization onboarding or refresh the token after joining a farm.",
                    });
                return;
            }
        }
        else if (context.User.Identity?.IsAuthenticated == true
            && context.Request.Path.StartsWithSegments("/api")
            && !IsPreTenantRequest(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        await _next(context);
    }

    /// <summary>
    /// The small set of API operations that legitimately run before the caller
    /// has a farm_id claim: creating the first organization, reading the
    /// session bootstrap, and choosing the active organization. The database
    /// RPCs and queries behind these routes scope everything to the verified
    /// sub claim instead of a tenant.
    /// </summary>
    public static bool IsPreTenantRequest(HttpRequest request) =>
        IsOrganizationOnboardingRequest(request) || IsSelfContextRequest(request);

    public static bool IsOrganizationOnboardingRequest(HttpRequest request) =>
        (HttpMethods.IsPost(request.Method)
            && (request.Path.Equals("/api/v1/onboarding/organization", StringComparison.OrdinalIgnoreCase)
                || request.Path.Equals("/api/v1/onboarding/complete", StringComparison.OrdinalIgnoreCase)))
        || (HttpMethods.IsGet(request.Method)
            && request.Path.Equals("/api/v1/onboarding", StringComparison.OrdinalIgnoreCase));

    public static bool IsSelfContextRequest(HttpRequest request) =>
        (HttpMethods.IsGet(request.Method)
            && request.Path.Equals("/api/v1/me", StringComparison.OrdinalIgnoreCase))
        || (HttpMethods.IsPost(request.Method)
            && request.Path.Equals("/api/v1/me/active-organization", StringComparison.OrdinalIgnoreCase))
        || request.Path.StartsWithSegments("/api/v1/me/invitations", StringComparison.OrdinalIgnoreCase);
}

public static class TenantResolutionMiddlewareExtensions
{
    public static IApplicationBuilder UseTenantResolution(this IApplicationBuilder app) =>
        app.UseMiddleware<TenantResolutionMiddleware>();
}
