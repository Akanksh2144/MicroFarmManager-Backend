namespace MicroFarmManager.Application.Abstractions;

/// <summary>
/// Resolves which organization an authenticated user belongs to when the
/// access token does not yet carry a farm_id claim (pre-selection sessions).
/// Abstracted from Npgsql so the tenant middleware stays unit-testable.
/// </summary>
public interface ITenantMembershipLookup
{
    Task<Guid?> FindActiveOrganizationIdAsync(Guid userId, CancellationToken cancellationToken = default);
}
