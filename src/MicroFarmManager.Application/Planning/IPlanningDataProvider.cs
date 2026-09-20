using MicroFarmManager.Domain.Common;
using MicroFarmManager.Domain.Scheduling;

namespace MicroFarmManager.Application.Planning;

/// <summary>
/// Materializes stored orders, recipes, batches and capacity into the pure
/// input the scheduling engine expects.
/// </summary>
public interface IPlanningDataProvider
{
    Task<PlanningRequest> BuildRequestAsync(
        FarmId farmId,
        DateOnly planningDate,
        DateOnly horizonEnd,
        CancellationToken cancellationToken = default);
}
