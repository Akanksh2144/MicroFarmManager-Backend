using MicroFarmManager.Domain.Common;

namespace MicroFarmManager.Domain.Scheduling;

public enum PlanWarningCode
{
    ZeroDemand = 0,
    MissingRecipe = 1,
    InvalidRecipeYield = 2,
    SowDateInPast = 3,
    CapacityExceeded = 4,
    ProjectedShortfall = 5,
    /// <summary>A product's order units cannot be converted to grams (no net weight).</summary>
    MissingProductWeight = 6,
    /// <summary>Demand cannot be attributed to a variety (e.g. variety-less live tray).</summary>
    UnplannableProduct = 7,
}

public sealed record PlanWarning(
    PlanWarningCode Code,
    string Message,
    VarietyId? VarietyId = null,
    DateOnly? Date = null);
