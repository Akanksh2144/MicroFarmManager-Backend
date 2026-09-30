using MicroFarmManager.Domain.Scheduling;
using MicroFarmManager.Infrastructure.Persistence;

namespace MicroFarmManager.Infrastructure.Planning;

/// <summary>
/// Demand for a single variety derived from ordered product units.
/// One order line produces one entry per attributed variety (blends split).
/// </summary>
public sealed record ConvertedDemand(
    Guid ProductId,
    Guid VarietyId,
    decimal Grams,
    int Units,
    decimal? GramsPerUnit,
    FulfillmentForm Form);

public sealed record DemandConversion(
    IReadOnlyList<ConvertedDemand> Demands,
    IReadOnlyList<PlanWarning> Warnings);

/// <summary>
/// Single conversion path from product units to planner grams, shared by the
/// planning data provider (demand + supply netting) and the plan store
/// (proportional allocation). Pure: no clock, no database.
/// </summary>
public static class ProductDemandConverter
{
    public static DemandConversion ConvertUnits(
        ProductRecord product,
        IReadOnlyList<ProductRecipeItemRecord> recipeItems,
        int units)
    {
        var warnings = new List<PlanWarning>();
        var demands = new List<ConvertedDemand>();

        if (units <= 0)
        {
            return new DemandConversion(demands, warnings);
        }

        switch (product.ProductType)
        {
            case ProductType.LiveTray:
                // Live trays are planned as whole trays; no yield conversion applies.
                if (product.CropVarietyId is null)
                {
                    warnings.Add(new PlanWarning(
                        PlanWarningCode.UnplannableProduct,
                        $"Product '{product.Name}' ({product.Sku}) is a live tray with no variety, so its demand cannot be scheduled."));
                    break;
                }

                demands.Add(new ConvertedDemand(
                    product.Id,
                    product.CropVarietyId.Value,
                    0m,
                    units,
                    null,
                    FulfillmentForm.LiveTray));
                break;

            case ProductType.BlendMixCut:
                if (!HasNetWeight(product))
                {
                    warnings.Add(MissingWeightWarning(product));
                    break;
                }

                if (recipeItems.Count == 0)
                {
                    warnings.Add(new PlanWarning(
                        PlanWarningCode.UnplannableProduct,
                        $"Product '{product.Name}' ({product.Sku}) is a blend with no recipe items, so its demand cannot be split across varieties."));
                    break;
                }

                foreach (var item in recipeItems.OrderBy(item => item.CropVarietyId))
                {
                    var grams = Math.Round(units * product.TargetNetWeightGrams!.Value * (item.Percentage / 100m), 3, MidpointRounding.AwayFromZero);
                    if (grams <= 0m)
                    {
                        continue;
                    }

                    demands.Add(new ConvertedDemand(
                        product.Id,
                        item.CropVarietyId,
                        grams,
                        units,
                        product.TargetNetWeightGrams.Value,
                        FulfillmentForm.FreshCut));
                }
                break;

            default:
                // Single-variety cut, bulk cut, and anything else with an
                // attributable variety and net weight converts unit to grams.
                if (product.CropVarietyId is null)
                {
                    warnings.Add(new PlanWarning(
                        PlanWarningCode.UnplannableProduct,
                        $"Product '{product.Name}' ({product.Sku}) has no variety, so its demand cannot be attributed to a crop."));
                    break;
                }

                if (!HasNetWeight(product))
                {
                    warnings.Add(MissingWeightWarning(product));
                    break;
                }

                demands.Add(new ConvertedDemand(
                    product.Id,
                    product.CropVarietyId.Value,
                    Math.Round(units * product.TargetNetWeightGrams!.Value, 3, MidpointRounding.AwayFromZero),
                    units,
                    product.TargetNetWeightGrams.Value,
                    FulfillmentForm.FreshCut));
                break;
        }

        return new DemandConversion(demands, warnings);
    }

    private static bool HasNetWeight(ProductRecord product) =>
        product.TargetNetWeightGrams is { } weight && weight > 0m;

    private static PlanWarning MissingWeightWarning(ProductRecord product) => new(
        PlanWarningCode.MissingProductWeight,
        $"Product '{product.Name}' ({product.Sku}) has no net weight, so {product.ProductType} units cannot be converted to grams.");
}
