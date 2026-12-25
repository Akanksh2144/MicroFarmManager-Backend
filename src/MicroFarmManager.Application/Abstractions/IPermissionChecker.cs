namespace MicroFarmManager.Application.Abstractions;

/// <summary>
/// Organization-level RBAC check for the current caller. Mirrors the
/// database has_permission() function (active membership -> membership_roles
/// -> active role -> role_permissions -> permissions.code) but resolves the
/// membership from the request's claims instead of auth.uid(), which is
/// unavailable on the backend's privileged connection.
/// </summary>
public interface IPermissionChecker
{
    /// <summary>
    /// True when the caller holds an active membership in the current tenant.
    /// The farm_id claim outlives a removed membership until the token expires,
    /// so routes without a finer permission still need this check.
    /// </summary>
    Task<bool> IsActiveMemberAsync(CancellationToken cancellationToken = default);

    /// <summary>True when the caller holds the permission in the current tenant.</summary>
    Task<bool> HasPermissionAsync(string permissionCode, CancellationToken cancellationToken = default);

    /// <summary>True when the caller holds at least one of the permissions in the current tenant.</summary>
    Task<bool> HasAnyPermissionAsync(IReadOnlyCollection<string> permissionCodes, CancellationToken cancellationToken = default);

    /// <summary>
    /// True when the caller may act on the facility. Mirrors has_facility_access():
    /// all_facilities_access on the membership, or a facility_access row.
    /// </summary>
    Task<bool> HasFacilityAccessAsync(Guid facilityId, CancellationToken cancellationToken = default);

    /// <summary>True when the caller holds the active role with this code (e.g. "owner").</summary>
    Task<bool> HasRoleAsync(string roleCode, CancellationToken cancellationToken = default);

    /// <summary>
    /// True when the module (e.g. "farm") is on for the current tenant. False for non-members.
    /// </summary>
    Task<bool> IsModuleEnabledAsync(string moduleCode, CancellationToken cancellationToken = default);

    /// <summary>
    /// The facilities the caller may work in, for filtering reads: every facility
    /// (all_facilities_access) or only the listed ones. Nothing for non-members.
    /// </summary>
    Task<FacilityGrant> GetFacilityGrantAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(FacilityGrant.None);

    /// <summary>
    /// Drops grants cached for this request so the next check reads the database.
    /// Long-lived requests (the realtime stream) call this before re-checking.
    /// </summary>
    void Invalidate()
    {
    }
}

/// <summary>A membership's facility reach: all facilities, or only <see cref="FacilityIds"/>.</summary>
public sealed record FacilityGrant(bool AllFacilities, IReadOnlyCollection<Guid> FacilityIds)
{
    public static FacilityGrant None { get; } = new(false, []);
}
