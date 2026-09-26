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
        Npgsql.NpgsqlDataSource dataSource)
    {
        if (context.User.Identity?.IsAuthenticated == true)
        {
            var farmClaim = context.User.FindFirst("farm_id")?.Value;

            if (Guid.TryParse(farmClaim, out var farmId) && farmId != Guid.Empty)
            {
                tenantContext.SetFarm(FarmId.From(farmId));
            }
            else if (Guid.TryParse(context.User.FindFirst("sub")?.Value, out var userId) && userId != Guid.Empty)
            {
                try
                {
                    await using var conn = await dataSource.OpenConnectionAsync(context.RequestAborted);
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = """
                        select organization_id
                        from public.user_active_organizations
                        where user_id = @user_id
                        union all
                        select organization_id
                        from public.organization_memberships
                        where user_id = @user_id and status = 'active'
                        limit 1;
                        """;
                    cmd.Parameters.AddWithValue("user_id", NpgsqlTypes.NpgsqlDbType.Uuid, userId);
                    var orgIdObj = await cmd.ExecuteScalarAsync(context.RequestAborted);
                    if (orgIdObj is Guid activeOrgId && activeOrgId != Guid.Empty)
                    {
                        tenantContext.SetFarm(FarmId.From(activeOrgId));
                    }
                }
                catch
                {
                    // Fallthrough to pre-tenant check
                }
            }

            if (!tenantContext.HasFarm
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
    /// The small set of API operations that legitimately run before the caller
    /// has a farm_id claim: creating the first organization, reading the
    /// session bootstrap, and choosing the active organization. The database
    /// RPCs and queries behind these routes scope everything to the verified
    /// sub claim instead of a tenant.
    /// </summary>
    public static bool IsPreTenantRequest(HttpRequest request) =>
        IsOrganizationOnboardingRequest(request) || IsSelfContextRequest(request);

    public static bool IsOrganizationOnboardingRequest(HttpRequest request) =>
        HttpMethods.IsPost(request.Method)
        && request.Path.Equals("/api/v1/onboarding/organization", StringComparison.OrdinalIgnoreCase);

    public static bool IsSelfContextRequest(HttpRequest request) =>
        (HttpMethods.IsGet(request.Method)
            && request.Path.Equals("/api/v1/me", StringComparison.OrdinalIgnoreCase))
        || (HttpMethods.IsPost(request.Method)
            && request.Path.Equals("/api/v1/me/active-organization", StringComparison.OrdinalIgnoreCase));
}

public static class TenantResolutionMiddlewareExtensions
{
    public static IApplicationBuilder UseTenantResolution(this IApplicationBuilder app) =>
        app.UseMiddleware<TenantResolutionMiddleware>();
}
