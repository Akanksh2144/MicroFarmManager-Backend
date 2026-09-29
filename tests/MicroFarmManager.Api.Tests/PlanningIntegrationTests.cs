using MicroFarmManager.Application.Planning;
using MicroFarmManager.Domain.Common;
using MicroFarmManager.Domain.Scheduling;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class PlanningIntegrationTests
{
    [Fact]
    public async Task ProductionPlanningServiceDelegatesToDataProviderAndStore()
    {
        var farmId = FarmId.From(Guid.NewGuid());
        var facilityId = Guid.NewGuid();
        var planningDate = new DateOnly(2026, 9, 26);
        var horizonEnd = new DateOnly(2026, 10, 10);
        var varietyId = VarietyId.From(Guid.NewGuid());

        var fakeDataProvider = new FakePlanningDataProvider(farmId, planningDate, varietyId);
        var fakePlanStore = new FakeProductionPlanStore();

        var service = new ProductionPlanningService(fakeDataProvider, fakePlanStore);

        // 1. Preview
        var proposal = await service.PreviewAsync(farmId, planningDate, horizonEnd);
        Assert.NotNull(proposal);
        Assert.Equal(farmId, proposal.FarmId);
        Assert.Single(proposal.Groups);
        Assert.True(proposal.TotalTrays > 0);

        // 2. Commit
        var commitResult = await service.CommitPlanAsync(farmId, facilityId, planningDate, horizonEnd, Guid.NewGuid());
        Assert.NotNull(commitResult);
        Assert.Equal(1, commitResult.BatchesCreated);
        Assert.Equal(proposal.TotalTrays, commitResult.TotalTraysPlanned);
        Assert.True(fakePlanStore.SaveBatchesCalled);
    }

    private sealed class FakePlanningDataProvider(FarmId farmId, DateOnly planningDate, VarietyId varietyId) : IPlanningDataProvider
    {
        public Task<PlanningRequest> BuildRequestAsync(
            FarmId fid,
            DateOnly planDate,
            DateOnly horizonEnd,
            CancellationToken cancellationToken = default)
        {
            var recipe = new CultivationRecipe
            {
                VarietyId = varietyId,
                Version = 1,
                SoakHours = 8m,
                BlackoutDays = 3,
                LightDays = 7,
                DaysToHarvest = 10,
                ExpectedSaleableYieldGramsPerTray = 250m,
                SeedGramsPerTray = 28m,
            };

            var demand = new DemandItem
            {
                OrderLineId = OrderLineId.From(Guid.NewGuid()),
                CustomerId = CustomerId.From(Guid.NewGuid()),
                VarietyId = varietyId,
                DeliveryDate = planningDate.AddDays(11),
                FulfillmentForm = FulfillmentForm.FreshCut,
                QuantityGrams = 500m,
                LiveTrayCount = 0,
            };

            return Task.FromResult(new PlanningRequest
            {
                FarmId = farmId,
                PlanningDate = planningDate,
                Demand = [demand],
                Recipes = [recipe],
                ExistingSupply = [],
                Policy = PlanningPolicy.Default,
                Capacity = CapacitySnapshot.Unlimited(),
            });
        }
    }

    private sealed class FakeProductionPlanStore : IProductionPlanStore
    {
        public bool SaveBatchesCalled { get; private set; }

        public Task<PlanCommitResult> SaveBatchesAndAllocateDemandAsync(
            FarmId farmId,
            Guid facilityId,
            ProductionPlanProposal proposal,
            Guid idempotencyKey,
            DateOnly horizonEnd,
            CancellationToken cancellationToken = default)
        {
            SaveBatchesCalled = true;

            var summaries = proposal.Groups.Select(g => new CommittedBatchSummary(
                Guid.NewGuid(),
                $"B-{g.SowDate:yyyyMMdd}-0001",
                g.VarietyId.Value,
                "Standard Recipe",
                g.PhysicalTrays,
                g.SowDate,
                g.HarvestDate,
                g.ProjectedOutputGrams)).ToList();

            return Task.FromResult(new PlanCommitResult(
                summaries.Count,
                proposal.TotalTrays,
                proposal.Groups.Sum(g => g.ProjectedOutputGrams),
                summaries));
        }
    }
}
