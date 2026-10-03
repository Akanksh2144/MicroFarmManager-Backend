using MicroFarmManager.Domain.Scheduling;

namespace MicroFarmManager.Api.Contracts;

public sealed record PlanPreviewResponse
{
    public required Guid FarmId { get; init; }

    public required DateOnly PlanningDate { get; init; }

    public required int TotalTrays { get; init; }

    public required bool RequiresApproval { get; init; }

    public required IReadOnlyList<PlanGroupResponse> Groups { get; init; }

    public required IReadOnlyList<PlanWarningResponse> Warnings { get; init; }

    public static PlanPreviewResponse From(ProductionPlanProposal proposal) => new()
    {
        FarmId = proposal.FarmId.Value,
        PlanningDate = proposal.PlanningDate,
        TotalTrays = proposal.TotalTrays,
        RequiresApproval = proposal.RequiresApproval,
        Groups = proposal.Groups.Select(PlanGroupResponse.From).ToList(),
        Warnings = proposal.Warnings.Select(PlanWarningResponse.From).ToList(),
    };
}

public sealed record PlanGroupResponse
{
    public required Guid VarietyId { get; init; }

    public string? VarietyName { get; init; }

    public required string FulfillmentForm { get; init; }

    public required DateOnly HarvestDate { get; init; }

    public required DateOnly SowDate { get; init; }

    public required DateOnly LightStartDate { get; init; }

    public DateTime? SoakStartsAt { get; init; }

    public required IReadOnlyList<Guid> OrderLineIds { get; init; }

    public required decimal DemandGrams { get; init; }

    public required decimal BufferedDemandGrams { get; init; }

    public required decimal CoveredByExistingGrams { get; init; }

    public required decimal TrayEquivalents { get; init; }

    public required int PhysicalTrays { get; init; }

    public required decimal ProjectedOutputGrams { get; init; }

    public required decimal ProjectedSurplusGrams { get; init; }

    public required decimal ProjectedShortfallGrams { get; init; }

    public required IReadOnlyList<PlanTaskResponse> Tasks { get; init; }

    public required IReadOnlyList<string> Explanation { get; init; }

    public static PlanGroupResponse From(ProductionPlanGroup group) => new()
    {
        VarietyId = group.VarietyId.Value,
        FulfillmentForm = group.FulfillmentForm.ToString(),
        HarvestDate = group.HarvestDate,
        SowDate = group.SowDate,
        LightStartDate = group.LightStartDate,
        SoakStartsAt = group.SoakStartsAt,
        OrderLineIds = group.OrderLines.Select(orderLine => orderLine.Value).ToList(),
        DemandGrams = group.DemandGrams,
        BufferedDemandGrams = group.BufferedDemandGrams,
        CoveredByExistingGrams = group.CoveredByExistingGrams,
        TrayEquivalents = group.TrayEquivalents,
        PhysicalTrays = group.PhysicalTrays,
        ProjectedOutputGrams = group.ProjectedOutputGrams,
        ProjectedSurplusGrams = group.ProjectedSurplusGrams,
        ProjectedShortfallGrams = group.ProjectedShortfallGrams,
        Tasks = group.Tasks.Select(PlanTaskResponse.From).ToList(),
        Explanation = group.Explanation,
    };
}

public sealed record PlanTaskResponse
{
    public required string Type { get; init; }

    public required DateTime DueAtLocal { get; init; }

    public required int Trays { get; init; }

    public required Guid VarietyId { get; init; }

    public required string Description { get; init; }

    public static PlanTaskResponse From(PlannedTask task) => new()
    {
        Type = task.Type.ToString(),
        DueAtLocal = task.DueAtLocal,
        Trays = task.Trays,
        VarietyId = task.VarietyId.Value,
        Description = task.Description,
    };
}

public sealed record PlanWarningResponse
{
    public required string Code { get; init; }

    public required string Message { get; init; }

    public Guid? VarietyId { get; init; }

    public string? VarietyName { get; init; }

    public DateOnly? Date { get; init; }

    public static PlanWarningResponse From(PlanWarning warning) => new()
    {
        Code = warning.Code.ToString(),
        Message = warning.Message,
        VarietyId = warning.VarietyId?.Value,
        Date = warning.Date,
    };
}
