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
    /// <summary>True when the caller holds the permission in the current tenant.</summary>
    Task<bool> HasPermissionAsync(string permissionCode, CancellationToken cancellationToken = default);

    /// <summary>True when the caller holds at least one of the permissions in the current tenant.</summary>
    Task<bool> HasAnyPermissionAsync(IReadOnlyCollection<string> permissionCodes, CancellationToken cancellationToken = default);
}
