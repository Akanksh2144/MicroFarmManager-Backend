using MicroFarmManager.Domain.Common;
using MicroFarmManager.Domain.Scheduling;

namespace MicroFarmManager.Application.Planning;

public interface IProductionPlanningService
{
    /// <summary>Runs the engine against a caller-supplied request.</summary>
    ProductionPlanProposal Preview(PlanningRequest request);

    /// <summary>Loads farm data for the horizon and runs the engine.</summary>
    Task<ProductionPlanProposal> PreviewAsync(
        FarmId farmId,
        DateOnly planningDate,
        DateOnly horizonEnd,
        CancellationToken cancellationToken = default);
}
