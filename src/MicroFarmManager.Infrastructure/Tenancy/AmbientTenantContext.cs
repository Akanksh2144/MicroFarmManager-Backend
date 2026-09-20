using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Domain.Common;

namespace MicroFarmManager.Infrastructure.Tenancy;

/// <summary>
/// Scoped per request. Auth middleware sets the farm once; everything
/// downstream reads it, including the global query filters.
/// </summary>
public sealed class AmbientTenantContext : ITenantContext
{
    public FarmId FarmId { get; private set; }

    public bool HasFarm => FarmId.Value != Guid.Empty;

    public void SetFarm(FarmId farmId) => FarmId = farmId;
}
