using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Application.Abstractions;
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
        AmbientCallerContext callerContext,
        ITenantMembershipLookup membershipLookup)
    {
        if (context.User.Identity?.IsAuthenticated == true)
        {
            Guid? callerUserId = Guid.TryParse(context.User.FindFirst("sub")?.Value, out var subId) && subId != Guid.Empty
                ? subId
                : null;
            Guid? callerMembershipId = Guid.TryParse(context.User.FindFirst("membership_id")?.Value, out var membershipId) && membershipId != Guid.Empty
                ? membershipId
                : null;
            callerContext.Set(callerUserId, callerMembershipId);

            var farmClaim = context.User.FindFirst("farm_id")?.Value;

            if (Guid.TryParse(farmClaim, out var farmId) && farmId != Guid.Empty)
            {
                tenantContext.SetFarm(FarmId.From(farmId));
            }
            else if (callerUserId is { } userId && !IsSelfContextRequest(context.Request))
            {
                // Self-context handlers scope every query to the sub claim and never read the tenant.
                // A database outage must surface as a 5xx, not as a misleading
                // "no farm" 403 that sends the user back to onboarding.
                var activeOrgId = await membershipLookup.FindActiveOrganizationIdAsync(userId, context.RequestAborted);
                if (activeOrgId is { } orgId && orgId != Guid.Empty)
                {
                    tenantContext.SetFarm(FarmId.From(orgId));
                }
            }

            if (!tenantContext.HasFarm
                && !MatchedNoRoute(context)
                && context.Request.Path.StartsWithSegments("/api")
                && !IsPreTenantRequest(context.Request))
            {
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

    /// <summary>
    /// Endpoint routing ran and found nothing, so the request ends as the app's
    /// 404 rather than a "no farm" 403 that hides the typo.
    /// </summary>
    private static bool MatchedNoRoute(HttpContext context) =>
        context.GetEndpoint() is null && context.RequestServices?.GetService<EndpointDataSource>() is not null;

    /// <summary>
    /// The small set of API operations that legitimately run before the caller
    /// has a farm_id claim: the onboarding wizard (read, create the first
    /// organization, complete), reading the session bootstrap, choosing the
    /// active organization, listing or accepting invitations, and joining a team by link. The database RPCs and queries behind these routes
    /// scope everything to the verified sub claim instead of a tenant. Checking a referral code on the
    /// signup screen and the platform-admin referral review are not farm-scoped either.
    /// Shiso and branded-app checkout is the same kind of call: a household token, not a farm member.
    /// Device register is the same: the body carries appScope (shiso or branded:org), not a staff farm_id.
    /// </summary>
    public static bool IsPreTenantRequest(HttpRequest request) =>
        IsOrganizationOnboardingRequest(request) || IsSelfContextRequest(request) || IsReferralPlatformRequest(request)
        || IsPlatformTeamRequest(request)
        || IsAppCheckoutRequest(request)
        || IsDeliveryPathRequest(request)
        || IsDeliveryStopOrderRequest(request) || IsDemoDeliveryNoticeRequest(request);

    /// The driving line through places the phone already has. It does not read a farm.
    public static bool IsDeliveryPathRequest(HttpRequest request) =>
        HttpMethods.IsPost(request.Method)
        && request.Path.Equals("/api/v1/deliveries/path", StringComparison.OrdinalIgnoreCase);

    /// Visit order for those places. It does not read a farm.
    public static bool IsDeliveryStopOrderRequest(HttpRequest request) =>
        HttpMethods.IsPost(request.Method)
        && request.Path.Equals("/api/v1/deliveries/stop-order", StringComparison.OrdinalIgnoreCase);

    /// <summary>A demo stop notice. It does not read a farm; the owner address is server config.</summary>
    public static bool IsDemoDeliveryNoticeRequest(HttpRequest request) =>
        HttpMethods.IsPost(request.Method)
        && request.Path.Equals(DemoDeliveryNotice.Path, StringComparison.OrdinalIgnoreCase);

    /// <summary>Shiso and branded-app checkout. The caller is a household, not a farm member.</summary>
    public static bool IsAppCheckoutRequest(HttpRequest request) =>
        request.Path.StartsWithSegments("/api/v1/app", StringComparison.OrdinalIgnoreCase);

    public static bool IsReferralPlatformRequest(HttpRequest request) =>
        (HttpMethods.IsGet(request.Method)
            && request.Path.StartsWithSegments("/api/v1/referrals/validate", StringComparison.OrdinalIgnoreCase))
        || request.Path.StartsWithSegments("/api/v1/admin/referrals", StringComparison.OrdinalIgnoreCase);

    /// <summary>Our own team's pages. They're about every brand, and <see cref="PlatformTeam"/> decides who gets in.</summary>
    public static bool IsPlatformTeamRequest(HttpRequest request) =>
        request.Path.StartsWithSegments("/api/v1/admin/brands", StringComparison.OrdinalIgnoreCase)
        || request.Path.StartsWithSegments("/api/v1/admin/our-details", StringComparison.OrdinalIgnoreCase);

    public static bool IsOrganizationOnboardingRequest(HttpRequest request) =>
        (HttpMethods.IsPost(request.Method)
            && (request.Path.Equals("/api/v1/onboarding/organization", StringComparison.OrdinalIgnoreCase)
                || request.Path.Equals("/api/v1/onboarding/complete", StringComparison.OrdinalIgnoreCase)))
        || (HttpMethods.IsGet(request.Method)
            && (request.Path.Equals("/api/v1/onboarding", StringComparison.OrdinalIgnoreCase)
                || request.Path.Equals("/api/v1/onboarding/handle-availability", StringComparison.OrdinalIgnoreCase)));

    public static bool IsSelfContextRequest(HttpRequest request) =>
        (HttpMethods.IsGet(request.Method)
            && request.Path.Equals("/api/v1/me", StringComparison.OrdinalIgnoreCase))
        || (HttpMethods.IsPost(request.Method)
            && request.Path.Equals("/api/v1/me/active-organization", StringComparison.OrdinalIgnoreCase))
        || request.Path.StartsWithSegments("/api/v1/me/invitations", StringComparison.OrdinalIgnoreCase)
        || request.Path.StartsWithSegments(TeamJoinEndpoints.Path, StringComparison.OrdinalIgnoreCase)
        || request.Path.StartsWithSegments("/api/v1/me/devices", StringComparison.OrdinalIgnoreCase);
}

public static class TenantResolutionMiddlewareExtensions
{
    public static IApplicationBuilder UseTenantResolution(this IApplicationBuilder app) =>
        app.UseMiddleware<TenantResolutionMiddleware>();
}
