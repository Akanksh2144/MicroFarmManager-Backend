using MicroFarmManager.Domain.Common;
using MicroFarmManager.Domain.Scheduling;

namespace MicroFarmManager.Application.Planning;

/// <summary>
/// Materializes stored orders, recipes, batches and capacity into the pure
/// input the scheduling engine expects.
/// </summary>
public interface IPlanningDataProvider
{
    /// <param name="facilityId">Restricts demand and supply to one facility; null plans the whole farm.</param>
    Task<PlanningRequest> BuildRequestAsync(
        FarmId farmId,
        Guid? facilityId,
        DateOnly planningDate,
        DateOnly horizonEnd,
        CancellationToken cancellationToken = default);
}
