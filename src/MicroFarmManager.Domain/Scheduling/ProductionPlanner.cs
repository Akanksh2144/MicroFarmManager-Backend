using MicroFarmManager.Domain.Common;

namespace MicroFarmManager.Domain.Scheduling;

/// <summary>
/// Deterministic reverse-scheduling engine.
///
/// dated demand + recipe versions + policy + existing supply + capacity
///     =&gt; pooled demand, tray equivalents, whole trays, dates, tasks,
///        surplus or shortfall, and an explanation of every step.
///
/// Pure: no clock, no database, no side effects on the input.
/// </summary>
public static class ProductionPlanner
{
    public static ProductionPlanProposal Plan(PlanningRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var warnings = new List<PlanWarning>(request.ProviderWarnings);
        var groups = new List<ProductionPlanGroup>();

        var recipes = new Dictionary<VarietyId, CultivationRecipe>();
        foreach (var recipe in request.Recipes)
        {
            recipes[recipe.VarietyId] = recipe;
        }

        var capacity = request.Capacity.Clone();
        var supply = request.ExistingSupply.Select(item => new SupplyLedger(item)).ToList();
        var buckets = BuildBuckets(request);

        if (buckets.Count == 0)
        {
            warnings.Add(new PlanWarning(
                PlanWarningCode.ZeroDemand,
                "There is no demand to plan in the requested horizon."));
        }

        foreach (var bucket in buckets)
        {
            if (!recipes.TryGetValue(bucket.VarietyId, out var recipe))
            {
                warnings.Add(new PlanWarning(
                    PlanWarningCode.MissingRecipe,
                    $"No recipe version was supplied for variety {bucket.VarietyId}.",
                    bucket.VarietyId,
                    bucket.HarvestDate));
                continue;
            }

            if (bucket.FulfillmentForm != FulfillmentForm.LiveTray
                && recipe.ExpectedSaleableYieldGramsPerTray <= 0m)
            {
                warnings.Add(new PlanWarning(
                    PlanWarningCode.InvalidRecipeYield,
                    $"The recipe for variety {bucket.VarietyId} has a non-positive expected yield per tray.",
                    bucket.VarietyId,
                    bucket.HarvestDate));
                continue;
            }

            var group = bucket.FulfillmentForm == FulfillmentForm.LiveTray
                ? BuildLiveTrayGroup(bucket, recipe, request)
                : BuildWeightGroup(bucket, recipe, request, supply);

            AddScheduleWarnings(group, request, capacity, warnings);
            groups.Add(group);
        }

        return new ProductionPlanProposal
        {
            FarmId = request.FarmId,
            PlanningDate = request.PlanningDate,
            Policy = request.Policy,
            Groups = groups,
            Warnings = warnings,
        };
    }

    /// <summary>
    /// Pool demand by variety and fulfillment form, then greedily group harvest
    /// dates that fall inside the configured pooling window.
    /// </summary>
    private static List<DemandBucket> BuildBuckets(PlanningRequest request)
    {
        var buckets = new List<DemandBucket>();

        var grouped = request.Demand
            .Where(item => item.QuantityGrams > 0m || item.LiveTrayCount > 0)
            .GroupBy(item => (item.VarietyId, item.FulfillmentForm));

        foreach (var group in grouped)
        {
            var ordered = group
                .Select(item => new
                {
                    Item = item,
                    HarvestDate = item.DeliveryDate.AddDays(-request.Policy.HarvestLeadDays),
                })
                .OrderBy(entry => entry.HarvestDate)
                .ToList();

            DemandBucket? current = null;
            foreach (var entry in ordered)
            {
                var startsNewBucket = current is null
                    || entry.HarvestDate.DayNumber - current.HarvestDate.DayNumber > request.Policy.PoolingWindowDays;

                if (startsNewBucket)
                {
                    current = new DemandBucket(group.Key.VarietyId, group.Key.FulfillmentForm, entry.HarvestDate);
                    buckets.Add(current);
                }

                current!.Items.Add(entry.Item);
            }
        }

        return buckets
            .OrderBy(bucket => bucket.HarvestDate)
            .ThenBy(bucket => bucket.VarietyId.Value)
            .ToList();
    }

    private static ProductionPlanGroup BuildWeightGroup(
        DemandBucket bucket,
        CultivationRecipe recipe,
        PlanningRequest request,
        List<SupplyLedger> supply)
    {
        var policy = request.Policy;
        var explanation = new List<string>();

        var demandGrams = bucket.Items.Sum(item => item.QuantityGrams);
        var bufferedGrams = Round3(demandGrams * (1m + (policy.SafetyBufferPercent / 100m)));

        explanation.Add(
            $"Pooled {demandGrams:0.###} g of demand from {bucket.Items.Count} order line(s) harvesting on {bucket.HarvestDate:yyyy-MM-dd}.");
        explanation.Add(
            $"Applied a {policy.SafetyBufferPercent:0.##}% safety buffer, giving {bufferedGrams:0.###} g of buffered demand.");

        var covered = 0m;
        foreach (var ledger in supply)
        {
            if (ledger.Remaining <= 0m || ledger.Source.VarietyId != bucket.VarietyId)
            {
                continue;
            }

            var dayGap = Math.Abs(ledger.Source.ExpectedHarvestDate.DayNumber - bucket.HarvestDate.DayNumber);
            if (dayGap > policy.PoolingWindowDays)
            {
                continue;
            }

            var take = Math.Min(ledger.Remaining, bufferedGrams - covered);
            if (take <= 0m)
            {
                break;
            }

            ledger.Remaining -= take;
            covered += take;
        }

        if (covered > 0m)
        {
            explanation.Add($"Existing unallocated supply covers {covered:0.###} g of that requirement.");
        }

        var remainingGrams = Math.Max(0m, bufferedGrams - covered);
        var trayEquivalents = Round4(remainingGrams / recipe.ExpectedSaleableYieldGramsPerTray);
        var physicalTrays = (int)Math.Ceiling(trayEquivalents);
        var projectedOutput = Round3((physicalTrays * recipe.ExpectedSaleableYieldGramsPerTray) + covered);

        explanation.Add(
            $"{remainingGrams:0.###} g / {recipe.ExpectedSaleableYieldGramsPerTray:0.###} g per tray = {trayEquivalents:0.####} tray equivalents, rounded up to {physicalTrays} whole tray(s).");

        return BuildGroup(
            bucket,
            recipe,
            request,
            demandGrams,
            bufferedGrams,
            covered,
            trayEquivalents,
            physicalTrays,
            projectedOutput,
            Math.Max(0m, projectedOutput - demandGrams),
            Math.Max(0m, demandGrams - projectedOutput),
            explanation);
    }

    private static ProductionPlanGroup BuildLiveTrayGroup(
        DemandBucket bucket,
        CultivationRecipe recipe,
        PlanningRequest request)
    {
        var trays = bucket.Items.Sum(item => item.LiveTrayCount);
        var explanation = new List<string>
        {
            $"Live-tray demand of {trays} whole tray(s) from {bucket.Items.Count} order line(s); no yield conversion is applied.",
        };

        return BuildGroup(
            bucket,
            recipe,
            request,
            demandGrams: 0m,
            bufferedGrams: 0m,
            coveredGrams: 0m,
            trayEquivalents: trays,
            physicalTrays: trays,
            projectedOutputGrams: 0m,
            surplusGrams: 0m,
            shortfallGrams: 0m,
            explanation: explanation);
    }

    private static ProductionPlanGroup BuildGroup(
        DemandBucket bucket,
        CultivationRecipe recipe,
        PlanningRequest request,
        decimal demandGrams,
        decimal bufferedGrams,
        decimal coveredGrams,
        decimal trayEquivalents,
        int physicalTrays,
        decimal projectedOutputGrams,
        decimal surplusGrams,
        decimal shortfallGrams,
        List<string> explanation)
    {
        var policy = request.Policy;
        var sowDate = bucket.HarvestDate.AddDays(-recipe.DaysToHarvest);
        var lightStartDate = sowDate.AddDays(recipe.BlackoutDays);
        DateTime? soakStartsAt = recipe.SoakHours > 0m
            ? sowDate.ToDateTime(policy.SowTime).AddHours(-(double)recipe.SoakHours)
            : null;

        explanation.Add(
            $"Backwards schedule: harvest {bucket.HarvestDate:yyyy-MM-dd} minus {recipe.DaysToHarvest} day(s) to harvest gives sow {sowDate:yyyy-MM-dd}; lights on {lightStartDate:yyyy-MM-dd} after {recipe.BlackoutDays} blackout day(s).");

        if (soakStartsAt is { } soakStart)
        {
            explanation.Add($"Soak starts {soakStart:yyyy-MM-dd HH:mm} local, {recipe.SoakHours:0.##} hour(s) before sowing.");
        }

        var tasks = new List<PlannedTask>();
        if (physicalTrays > 0)
        {
            if (soakStartsAt is { } soak)
            {
                tasks.Add(new PlannedTask(
                    ProductionTaskType.Soak,
                    soak,
                    physicalTrays,
                    bucket.VarietyId,
                    $"Soak seed for {physicalTrays} tray(s)."));
            }

            tasks.Add(new PlannedTask(
                ProductionTaskType.Sow,
                sowDate.ToDateTime(policy.SowTime),
                physicalTrays,
                bucket.VarietyId,
                $"Sow {physicalTrays} tray(s)."));

            if (recipe.BlackoutDays > 0)
            {
                tasks.Add(new PlannedTask(
                    ProductionTaskType.MoveToLight,
                    lightStartDate.ToDateTime(policy.SowTime),
                    physicalTrays,
                    bucket.VarietyId,
                    $"Move {physicalTrays} tray(s) out of blackout and under light."));
            }

            tasks.Add(new PlannedTask(
                ProductionTaskType.Harvest,
                bucket.HarvestDate.ToDateTime(policy.HarvestTime),
                physicalTrays,
                bucket.VarietyId,
                $"Harvest {physicalTrays} tray(s)."));
        }

        return new ProductionPlanGroup
        {
            VarietyId = bucket.VarietyId,
            FulfillmentForm = bucket.FulfillmentForm,
            HarvestDate = bucket.HarvestDate,
            SowDate = sowDate,
            LightStartDate = lightStartDate,
            SoakStartsAt = soakStartsAt,
            OrderLines = bucket.Items.Select(item => item.OrderLineId).Distinct().ToList(),
            DemandGrams = demandGrams,
            BufferedDemandGrams = bufferedGrams,
            CoveredByExistingGrams = coveredGrams,
            TrayEquivalents = trayEquivalents,
            PhysicalTrays = physicalTrays,
            ProjectedOutputGrams = projectedOutputGrams,
            ProjectedSurplusGrams = surplusGrams,
            ProjectedShortfallGrams = shortfallGrams,
            Tasks = tasks,
            Explanation = explanation,
        };
    }

    private static void AddScheduleWarnings(
        ProductionPlanGroup group,
        PlanningRequest request,
        CapacitySnapshot capacity,
        List<PlanWarning> warnings)
    {
        if (group.PhysicalTrays > 0)
        {
            var earliestAction = group.SoakStartsAt is { } soak
                ? DateOnly.FromDateTime(soak)
                : group.SowDate;

            if (earliestAction < request.PlanningDate)
            {
                warnings.Add(new PlanWarning(
                    PlanWarningCode.SowDateInPast,
                    $"Work for variety {group.VarietyId} needed to start on {earliestAction:yyyy-MM-dd}, before the planning date {request.PlanningDate:yyyy-MM-dd}.",
                    group.VarietyId,
                    group.SowDate));
            }

            if (capacity.FindConflict(group.SowDate, group.HarvestDate, group.PhysicalTrays) is { } conflict)
            {
                warnings.Add(new PlanWarning(
                    PlanWarningCode.CapacityExceeded,
                    $"Capacity exceeded on {conflict.Date:yyyy-MM-dd}: {conflict.Required} tray slot(s) required against a capacity of {conflict.Capacity}.",
                    group.VarietyId,
                    conflict.Date));
            }

            capacity.Reserve(group.SowDate, group.HarvestDate, group.PhysicalTrays);
        }

        if (group.ProjectedShortfallGrams > 0m)
        {
            warnings.Add(new PlanWarning(
                PlanWarningCode.ProjectedShortfall,
                $"Projected shortfall of {group.ProjectedShortfallGrams:0.###} g for variety {group.VarietyId}.",
                group.VarietyId,
                group.HarvestDate));
        }
    }

    private static decimal Round3(decimal value) => Math.Round(value, 3, MidpointRounding.AwayFromZero);

    private static decimal Round4(decimal value) => Math.Round(value, 4, MidpointRounding.AwayFromZero);

    private sealed class DemandBucket(VarietyId varietyId, FulfillmentForm fulfillmentForm, DateOnly harvestDate)
    {
        public VarietyId VarietyId { get; } = varietyId;

        public FulfillmentForm FulfillmentForm { get; } = fulfillmentForm;

        public DateOnly HarvestDate { get; } = harvestDate;

        public List<DemandItem> Items { get; } = new();
    }

    private sealed class SupplyLedger(ExistingSupply source)
    {
        public ExistingSupply Source { get; } = source;

        public decimal Remaining { get; set; } = source.UnallocatedGrams;
    }
}
