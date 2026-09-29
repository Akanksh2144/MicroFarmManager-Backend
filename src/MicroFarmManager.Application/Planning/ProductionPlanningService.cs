using MicroFarmManager.Domain.Common;
using MicroFarmManager.Domain.Scheduling;

namespace MicroFarmManager.Application.Planning;

public sealed class ProductionPlanningService(
    IPlanningDataProvider dataProvider,
    IProductionPlanStore planStore) : IProductionPlanningService
{
    private readonly IPlanningDataProvider _dataProvider = dataProvider;
    private readonly IProductionPlanStore _planStore = planStore;

    public ProductionPlanProposal Preview(PlanningRequest request) => ProductionPlanner.Plan(request);

    public async Task<ProductionPlanProposal> PreviewAsync(
        FarmId farmId,
        DateOnly planningDate,
        DateOnly horizonEnd,
        CancellationToken cancellationToken = default)
    {
        var request = await _dataProvider
            .BuildRequestAsync(farmId, planningDate, horizonEnd, cancellationToken)
            .ConfigureAwait(false);

        return ProductionPlanner.Plan(request);
    }

    public async Task<PlanCommitResult> CommitPlanAsync(
        FarmId farmId,
        Guid facilityId,
        DateOnly planningDate,
        DateOnly horizonEnd,
        Guid idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        var proposal = await PreviewAsync(farmId, planningDate, horizonEnd, cancellationToken)
            .ConfigureAwait(false);

        return await _planStore
            .SaveBatchesAndAllocateDemandAsync(farmId, facilityId, proposal, idempotencyKey, horizonEnd, cancellationToken)
            .ConfigureAwait(false);
    }
}
