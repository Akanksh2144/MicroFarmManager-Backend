using MicroFarmManager.Infrastructure.Tenancy;

namespace MicroFarmManager.Api.Tests;

/// <summary>
/// Treats every organization in <paramref name="activeOrganizations"/> as an
/// active membership; <paramref name="fallbackOrganization"/> answers the
/// no-farm_id-claim lookup.
/// </summary>
internal sealed class FakeMembershipDirectory(
    Guid? fallbackOrganization = null,
    params Guid[] activeOrganizations) : IMembershipDirectory
{
    public Task<Guid?> FindActiveOrganizationAsync(Guid userId, CancellationToken cancellationToken) =>
        Task.FromResult(fallbackOrganization);

    public Task<MembershipAccess?> GetAccessAsync(Guid userId, Guid organizationId, CancellationToken cancellationToken) =>
        Task.FromResult<MembershipAccess?>(
            organizationId == fallbackOrganization || activeOrganizations.Contains(organizationId)
                ? new MembershipAccess(Guid.NewGuid(), new HashSet<string> { "owner" }, new HashSet<string>())
                : null);

    public void Invalidate(Guid userId, Guid organizationId)
    {
    }
}
