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
        Guid? facilityId,
        DateOnly planningDate,
        DateOnly horizonEnd,
        CancellationToken cancellationToken = default)
    {
        var request = await _dataProvider
            .BuildRequestAsync(farmId, facilityId, planningDate, horizonEnd, cancellationToken)
            .ConfigureAwait(false);

        return ProductionPlanner.Plan(request);
    }

    public Task<PlanCommitOutcome> CommitPlanAsync(
        PlanCommitCommand command,
        CancellationToken cancellationToken = default) =>
        _planStore.CommitAsync(
            command,
            ct => PreviewAsync(command.FarmId, command.FacilityId, command.PlanningDate, command.HorizonEnd, ct),
            cancellationToken);
}
