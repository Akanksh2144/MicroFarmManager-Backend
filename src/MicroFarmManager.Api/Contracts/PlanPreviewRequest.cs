using MicroFarmManager.Domain.Scheduling;
using DomainBatchId = MicroFarmManager.Domain.Common.BatchId;
using DomainCustomerId = MicroFarmManager.Domain.Common.CustomerId;
using DomainExistingSupply = MicroFarmManager.Domain.Scheduling.ExistingSupply;
using DomainFarmId = MicroFarmManager.Domain.Common.FarmId;
using DomainFulfillmentForm = MicroFarmManager.Domain.Scheduling.FulfillmentForm;
using DomainOrderLineId = MicroFarmManager.Domain.Common.OrderLineId;
using DomainVarietyId = MicroFarmManager.Domain.Common.VarietyId;

namespace MicroFarmManager.Api.Contracts;

/// <summary>
/// Stateless planning preview. The engine runs entirely from the request body,
/// so the endpoint is useful for what-if analysis before any data is stored.
/// </summary>
public sealed record PlanPreviewRequest
{
    public Guid FarmId { get; init; }

    public DateOnly PlanningDate { get; init; }

    public decimal SafetyBufferPercent { get; init; } = 10m;

    public int HarvestLeadDays { get; init; }

    public int PoolingWindowDays { get; init; }

    /// <summary>Total tray slots. Null means capacity is not constrained.</summary>
    public int? TotalTraySlots { get; init; }

    public IReadOnlyList<RecipeRequest> Recipes { get; init; } = Array.Empty<RecipeRequest>();

    public IReadOnlyList<DemandRequest> Demand { get; init; } = Array.Empty<DemandRequest>();

    public IReadOnlyList<ExistingSupplyRequest> ExistingSupply { get; init; } = Array.Empty<ExistingSupplyRequest>();

    public PlanningRequest ToDomain() => new()
    {
        FarmId = DomainFarmId.From(FarmId),
        PlanningDate = PlanningDate,
        Policy = new PlanningPolicy
        {
            SafetyBufferPercent = SafetyBufferPercent,
            HarvestLeadDays = HarvestLeadDays,
            PoolingWindowDays = PoolingWindowDays,
        },
        Capacity = TotalTraySlots is { } slots
            ? new CapacitySnapshot(slots)
            : CapacitySnapshot.Unlimited(),
        Recipes = Recipes.Select(recipe => recipe.ToDomain()).ToList(),
        Demand = this.Demand.Select(item => item.ToDomain()).ToList(),
        ExistingSupply = this.ExistingSupply.Select(item => item.ToDomain()).ToList(),
    };
}

public sealed record RecipeRequest
{
    public Guid VarietyId { get; init; }

    public int Version { get; init; } = 1;

    public decimal SoakHours { get; init; }

    public int BlackoutDays { get; init; }

    public int LightDays { get; init; }

    public int DaysToHarvest { get; init; }

    public decimal ExpectedSaleableYieldGramsPerTray { get; init; }

    public decimal SeedGramsPerTray { get; init; }

    public CultivationRecipe ToDomain() => new()
    {
        VarietyId = DomainVarietyId.From(VarietyId),
        Version = Version,
        SoakHours = SoakHours,
        BlackoutDays = BlackoutDays,
        LightDays = LightDays,
        DaysToHarvest = DaysToHarvest,
        ExpectedSaleableYieldGramsPerTray = ExpectedSaleableYieldGramsPerTray,
        SeedGramsPerTray = SeedGramsPerTray,
    };
}

public sealed record DemandRequest
{
    public Guid OrderLineId { get; init; }

    public Guid CustomerId { get; init; }

    public Guid VarietyId { get; init; }

    public DateOnly DeliveryDate { get; init; }

    /// <summary>FreshCut, LiveTray or HarvestedStock.</summary>
    public string FulfillmentForm { get; init; } = "FreshCut";

    public decimal QuantityGrams { get; init; }

    public int LiveTrayCount { get; init; }

    public DemandItem ToDomain() => new()
    {
        OrderLineId = DomainOrderLineId.From(OrderLineId == Guid.Empty ? Guid.NewGuid() : OrderLineId),
        CustomerId = DomainCustomerId.From(CustomerId),
        VarietyId = DomainVarietyId.From(VarietyId),
        DeliveryDate = DeliveryDate,
        FulfillmentForm = ParseForm(FulfillmentForm),
        QuantityGrams = QuantityGrams,
        LiveTrayCount = LiveTrayCount,
    };

    private static DomainFulfillmentForm ParseForm(string value) =>
        Enum.TryParse<DomainFulfillmentForm>(value, ignoreCase: true, out var parsed)
            ? parsed
            : DomainFulfillmentForm.FreshCut;
}

public sealed record ExistingSupplyRequest
{
    public Guid BatchId { get; init; }

    public Guid VarietyId { get; init; }

    public DateOnly ExpectedHarvestDate { get; init; }

    public decimal UnallocatedGrams { get; init; }

    public DomainExistingSupply ToDomain() => new()
    {
        BatchId = DomainBatchId.From(BatchId),
        VarietyId = DomainVarietyId.From(VarietyId),
        ExpectedHarvestDate = ExpectedHarvestDate,
        UnallocatedGrams = UnallocatedGrams,
    };
}
