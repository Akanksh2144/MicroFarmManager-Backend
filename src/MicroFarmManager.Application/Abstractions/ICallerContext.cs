namespace MicroFarmManager.Application.Abstractions;

/// <summary>
/// Identity of the authenticated caller for the current request, resolved
/// from JWT claims by the tenant resolution middleware. Distinct from
/// <see cref="ITenantContext"/> (which is the organization) — this is the
/// person/membership acting inside it.
/// </summary>
public interface ICallerContext
{
    /// <summary>The Supabase auth user id (sub claim). Null when unauthenticated.</summary>
    Guid? UserId { get; }

    /// <summary>
    /// The organization_memberships row id from the membership_id claim
    /// (present on hook-issued tokens). Null for legacy tokens.
    /// </summary>
    Guid? MembershipId { get; }
}
