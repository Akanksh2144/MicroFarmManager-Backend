using MicroFarmManager.Domain.Common;

namespace MicroFarmManager.Application.Abstractions;

/// <summary>
/// Every query and command is scoped to one farm. Tenancy is enforced in the
/// data layer, not in individual handlers.
/// </summary>
public interface ITenantContext
{
    FarmId FarmId { get; }

    bool HasFarm { get; }
}
