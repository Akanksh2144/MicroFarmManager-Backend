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
}

public sealed record PlanWarning(
    PlanWarningCode Code,
    string Message,
    VarietyId? VarietyId = null,
    DateOnly? Date = null);
