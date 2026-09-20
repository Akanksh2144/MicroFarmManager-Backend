using MicroFarmManager.Domain.Common;
using MicroFarmManager.Domain.Scheduling;

namespace MicroFarmManager.Application.Planning;

public sealed class ProductionPlanningService(IPlanningDataProvider dataProvider) : IProductionPlanningService
{
    private readonly IPlanningDataProvider _dataProvider = dataProvider;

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
}
