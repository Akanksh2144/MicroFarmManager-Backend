using MicroFarmManager.Domain.Common;
using MicroFarmManager.Domain.Scheduling;
using Xunit;

namespace MicroFarmManager.Domain.Tests;

public class ProductionPlannerTests
{
    private static readonly VarietyId Pea = VarietyId.From(Guid.Parse("11111111-1111-1111-1111-111111111111"));
    private static readonly CustomerId Chef = CustomerId.From(Guid.Parse("22222222-2222-2222-2222-222222222222"));
    private static readonly CustomerId Cafe = CustomerId.From(Guid.Parse("33333333-3333-3333-3333-333333333333"));

    private static readonly DateOnly PlanningDate = new(2026, 9, 1);
    private static readonly DateOnly DeliveryDate = new(2026, 10, 15);

    private static CultivationRecipe Recipe(
        decimal yieldPerTray = 450m,
        int daysToHarvest = 10,
        int blackoutDays = 3,
        decimal soakHours = 0m) => new()
        {
            VarietyId = Pea,
            Version = 1,
            DaysToHarvest = daysToHarvest,
            BlackoutDays = blackoutDays,
            LightDays = daysToHarvest - blackoutDays,
            SoakHours = soakHours,
            ExpectedSaleableYieldGramsPerTray = yieldPerTray,
            SeedGramsPerTray = 120m,
        };

    private static DemandItem Demand(
        decimal grams,
        CustomerId? customer = null,
        DateOnly? deliveryDate = null,
        FulfillmentForm form = FulfillmentForm.FreshCut,
        int liveTrays = 0) => new()
        {
            OrderLineId = OrderLineId.New(),
            CustomerId = customer ?? Chef,
            VarietyId = Pea,
            DeliveryDate = deliveryDate ?? DeliveryDate,
            FulfillmentForm = form,
            QuantityGrams = grams,
            LiveTrayCount = liveTrays,
        };

    private static PlanningRequest Request(
        IReadOnlyList<DemandItem> demand,
        CultivationRecipe? recipe = null,
        PlanningPolicy? policy = null,
        CapacitySnapshot? capacity = null,
        IReadOnlyList<ExistingSupply>? supply = null,
        DateOnly? planningDate = null) => new()
        {
            FarmId = FarmId.New(),
            PlanningDate = planningDate ?? PlanningDate,
            Demand = demand,
            Recipes = new[] { recipe ?? Recipe() },
            Policy = policy ?? new PlanningPolicy { SafetyBufferPercent = 0m },
            Capacity = capacity ?? CapacitySnapshot.Unlimited(),
            ExistingSupply = supply ?? Array.Empty<ExistingSupply>(),
        };

    [Fact]
    public void Converts_grams_into_fractional_tray_equivalents_and_whole_trays()
    {
        var proposal = ProductionPlanner.Plan(Request(new[] { Demand(2100m) }));

        var group = Assert.Single(proposal.Groups);
        Assert.Equal(2100m, group.DemandGrams);
        Assert.Equal(4.6667m, group.TrayEquivalents);
        Assert.Equal(5, group.PhysicalTrays);
        Assert.Equal(2250m, group.ProjectedOutputGrams);
        Assert.Equal(150m, group.ProjectedSurplusGrams);
        Assert.Equal(0m, group.ProjectedShortfallGrams);
    }

    [Fact]
    public void Applies_the_safety_buffer_before_converting_to_trays()
    {
        var proposal = ProductionPlanner.Plan(Request(
            new[] { Demand(1000m) },
            recipe: Recipe(yieldPerTray: 250m),
            policy: new PlanningPolicy { SafetyBufferPercent = 10m }));

        var group = Assert.Single(proposal.Groups);
        Assert.Equal(1100m, group.BufferedDemandGrams);
        Assert.Equal(4.4m, group.TrayEquivalents);
        Assert.Equal(5, group.PhysicalTrays);
    }

    [Fact]
    public void Pools_demand_from_multiple_customers_into_one_production_group()
    {
        var proposal = ProductionPlanner.Plan(Request(new[]
        {
            Demand(500m, customer: Chef),
            Demand(500m, customer: Cafe),
        }));

        var group = Assert.Single(proposal.Groups);
        Assert.Equal(1000m, group.DemandGrams);
        Assert.Equal(2, group.OrderLines.Count);
        Assert.Equal(3, group.PhysicalTrays);
    }

    [Fact]
    public void Schedules_backwards_from_the_harvest_date()
    {
        var proposal = ProductionPlanner.Plan(Request(
            new[] { Demand(900m) },
            recipe: Recipe(daysToHarvest: 10, blackoutDays: 3, soakHours: 12m)));

        var group = Assert.Single(proposal.Groups);
        Assert.Equal(new DateOnly(2026, 10, 15), group.HarvestDate);
        Assert.Equal(new DateOnly(2026, 10, 5), group.SowDate);
        Assert.Equal(new DateOnly(2026, 10, 8), group.LightStartDate);
        Assert.Equal(new DateTime(2026, 10, 4, 20, 0, 0), group.SoakStartsAt);

        Assert.Collection(
            group.Tasks,
            task => Assert.Equal(ProductionTaskType.Soak, task.Type),
            task => Assert.Equal(ProductionTaskType.Sow, task.Type),
            task => Assert.Equal(ProductionTaskType.MoveToLight, task.Type),
            task => Assert.Equal(ProductionTaskType.Harvest, task.Type));
    }

    [Fact]
    public void Warns_and_requires_approval_when_work_should_already_have_started()
    {
        var proposal = ProductionPlanner.Plan(Request(
            new[] { Demand(900m) },
            planningDate: new DateOnly(2026, 10, 6)));

        Assert.Contains(proposal.Warnings, warning => warning.Code == PlanWarningCode.SowDateInPast);
        Assert.True(proposal.RequiresApproval);
    }

    [Fact]
    public void Warns_when_rack_capacity_is_exceeded()
    {
        var proposal = ProductionPlanner.Plan(Request(
            new[] { Demand(2100m) },
            capacity: new CapacitySnapshot(3)));

        var warning = Assert.Single(proposal.Warnings, w => w.Code == PlanWarningCode.CapacityExceeded);
        Assert.Equal(new DateOnly(2026, 10, 5), warning.Date);
        Assert.True(proposal.RequiresApproval);
    }

    [Fact]
    public void Consumes_existing_unallocated_supply_before_planning_new_trays()
    {
        var supply = new[]
        {
            new ExistingSupply
            {
                BatchId = BatchId.New(),
                VarietyId = Pea,
                ExpectedHarvestDate = DeliveryDate,
                UnallocatedGrams = 600m,
            },
        };

        var proposal = ProductionPlanner.Plan(Request(
            new[] { Demand(1000m) },
            recipe: Recipe(yieldPerTray: 500m),
            supply: supply));

        var group = Assert.Single(proposal.Groups);
        Assert.Equal(600m, group.CoveredByExistingGrams);
        Assert.Equal(0.8m, group.TrayEquivalents);
        Assert.Equal(1, group.PhysicalTrays);
        Assert.Equal(1100m, group.ProjectedOutputGrams);
    }

    [Fact]
    public void Plans_live_trays_in_whole_trays_without_yield_conversion()
    {
        var proposal = ProductionPlanner.Plan(Request(new[]
        {
            Demand(0m, form: FulfillmentForm.LiveTray, liveTrays: 4),
        }));

        var group = Assert.Single(proposal.Groups);
        Assert.Equal(FulfillmentForm.LiveTray, group.FulfillmentForm);
        Assert.Equal(0m, group.DemandGrams);
        Assert.Equal(4, group.PhysicalTrays);
        Assert.Equal(new DateOnly(2026, 10, 5), group.SowDate);
    }

    [Fact]
    public void Reports_missing_recipes_instead_of_silently_skipping_demand()
    {
        var request = new PlanningRequest
        {
            FarmId = FarmId.New(),
            PlanningDate = PlanningDate,
            Demand = new[] { Demand(500m) },
            Recipes = Array.Empty<CultivationRecipe>(),
        };

        var proposal = ProductionPlanner.Plan(request);

        Assert.Empty(proposal.Groups);
        Assert.Contains(proposal.Warnings, warning => warning.Code == PlanWarningCode.MissingRecipe);
    }
}
