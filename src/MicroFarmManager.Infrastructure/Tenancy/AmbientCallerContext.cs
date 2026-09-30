using MicroFarmManager.Application.Abstractions;

namespace MicroFarmManager.Infrastructure.Tenancy;

/// <summary>
/// Scoped caller identity populated by TenantResolutionMiddleware from the
/// request's JWT claims. Mutable like <see cref="AmbientTenantContext"/> so
/// the middleware can fill it before endpoint filters and handlers run.
/// </summary>
public sealed class AmbientCallerContext : ICallerContext
{
    public Guid? UserId { get; private set; }

    public Guid? MembershipId { get; private set; }

    public void Set(Guid? userId, Guid? membershipId)
    {
        UserId = userId;
        MembershipId = membershipId;
    }
}
