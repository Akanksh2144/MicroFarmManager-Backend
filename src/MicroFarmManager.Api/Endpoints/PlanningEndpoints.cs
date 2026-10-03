using MicroFarmManager.Api.Contracts;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Application.Planning;
using MicroFarmManager.Domain.Scheduling;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Planning endpoints: stateless preview, live data-backed preview from stored
/// orders and active batches, and plan commit to materialize batches in the database.
/// </summary>
public static class PlanningEndpoints
{
    public static IEndpointRouteBuilder MapPlanningEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/planning").RequireAuthorization().RequireActiveMember();

        // Stateless what-if planning
        group.MapPost("/preview", (PlanPreviewRequest request) =>
        {
            var proposal = ProductionPlanner.Plan(request.ToDomain());
            return Results.Ok(PlanPreviewResponse.From(proposal));
        })
        .WithName("PreviewProductionPlanStateless")
        .RequirePermission("production:batch_view");

        // Live preview backed by current database orders and active batches
        group.MapGet("/live-preview", async (
            HttpContext http,
            [FromServices] IProductionPlanningService planningService,
            [FromServices] ITenantContext tenant,
            [FromServices] MicroFarmDbContext db,
            DateOnly? planningDate,
            DateOnly? horizonEnd,
            Guid? facilityId,
            CancellationToken cancellationToken) =>
        {
            var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
            if (facilityId is { } requestedFacility && !scope.Allows(requestedFacility))
            {
                return FacilityAccess.Denied();
            }

            // An organization-wide preview would include facilities outside a limited member's scope.
            if (facilityId is null && !scope.AllFacilities)
            {
                var (defaultFacility, facilityError) = await DefaultFacility
                    .ResolveAsync(db, scope, null, nameof(facilityId), cancellationToken)
                    .ConfigureAwait(false);
                if (facilityError is not null)
                {
                    return facilityError;
                }

                facilityId = defaultFacility;
            }

            var planDate = planningDate ?? await FarmCalendar.TodayAsync(db, facilityId, cancellationToken).ConfigureAwait(false);
            var horizon = horizonEnd ?? planDate.AddDays(14);

            if (horizon < planDate || horizon > planDate.AddDays(MaxHorizonDays))
            {
                return EndpointHelpers.Invalid(nameof(horizonEnd), $"Horizon end must be between the planning date and {MaxHorizonDays} days after it.");
            }

            var proposal = await planningService
                .PreviewAsync(tenant.FarmId, facilityId, planDate, horizon, cancellationToken)
                .ConfigureAwait(false);

            return Results.Ok(await WithVarietyNamesAsync(db, PlanPreviewResponse.From(proposal), cancellationToken).ConfigureAwait(false));
        })
        .WithName("PreviewProductionPlanLive")
        .RequirePermission("production:batch_view");

        // Commit plan: turns the calculated proposal into Planned batches
        group.MapPost("/commit", async (
            CommitPlanApiRequest request,
            HttpContext http,
            [FromServices] IProductionPlanningService planningService,
            [FromServices] ITenantContext tenant,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            if (request.FacilityId == Guid.Empty)
            {
                return EndpointHelpers.Invalid(nameof(request.FacilityId), "Facility is required.");
            }

            if (request.IdempotencyKey == Guid.Empty)
            {
                return EndpointHelpers.Invalid(nameof(request.IdempotencyKey), "An idempotency key is required so retries cannot create duplicate batches.");
            }

            var facilityExists = await db.Facilities
                .AsNoTracking()
                .AnyAsync(f => f.Id == request.FacilityId && f.IsActive, cancellationToken)
                .ConfigureAwait(false);

            if (!facilityExists)
            {
                return EndpointHelpers.Invalid(nameof(request.FacilityId), "Facility not found.");
            }

            if (!(await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false)).Allows(request.FacilityId))
            {
                return FacilityAccess.Denied();
            }

            var planDate = request.PlanningDate ?? await FarmCalendar.TodayAsync(db, request.FacilityId, cancellationToken).ConfigureAwait(false);
            var horizon = request.HorizonEnd ?? planDate.AddDays(14);

            if (horizon < planDate || horizon > planDate.AddDays(MaxHorizonDays))
            {
                return EndpointHelpers.Invalid(nameof(request.HorizonEnd), $"Horizon end must be between the planning date and {MaxHorizonDays} days after it.");
            }

            var outcome = await planningService
                .CommitPlanAsync(
                    new PlanCommitCommand(tenant.FarmId, request.FacilityId, planDate, horizon, request.IdempotencyKey, request.ApproveWarnings),
                    cancellationToken)
                .ConfigureAwait(false);

            return outcome.Status switch
            {
                PlanCommitStatus.Committed => Results.Json(outcome.Result, statusCode: StatusCodes.Status201Created),
                PlanCommitStatus.Replayed => Results.Ok(outcome.Result),
                PlanCommitStatus.KeyReusedWithDifferentRequest => Results.Problem(
                    title: "Idempotency key reused",
                    detail: "This idempotency key was already used for a different facility or horizon.",
                    statusCode: StatusCodes.Status409Conflict),
                _ => Results.Problem(
                    title: "Approval required",
                    detail: "The plan has warnings that need a grower decision. Review them and resubmit with approveWarnings set to true.",
                    statusCode: StatusCodes.Status409Conflict,
                    extensions: new Dictionary<string, object?>
                    {
                        ["code"] = "approval_required",
                        ["warnings"] = PlanPreviewResponse.From(outcome.Proposal!).Warnings,
                    }),
            };
        })
        .WithName("CommitProductionPlan")
        .RequirePermission("production:batch_create");

        return app;
    }

    private const int MaxHorizonDays = 90;

    internal static async Task<PlanPreviewResponse> WithVarietyNamesAsync(
        MicroFarmDbContext db,
        PlanPreviewResponse response,
        CancellationToken cancellationToken)
    {
        var varietyIds = response.Groups.Select(g => g.VarietyId)
            .Concat(response.Warnings.Where(w => w.VarietyId is not null).Select(w => w.VarietyId!.Value))
            .Distinct()
            .ToList();
        if (varietyIds.Count == 0)
        {
            return response;
        }

        var names = await (
            from v in db.CropVarieties.AsNoTracking()
            join c in db.Crops.AsNoTracking() on v.CropId equals c.Id
            where varietyIds.Contains(v.Id)
            select new { v.Id, Name = c.Name + " - " + v.Name })
            .ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken)
            .ConfigureAwait(false);

        return response with
        {
            Groups = response.Groups
                .Select(g => g with { VarietyName = names.GetValueOrDefault(g.VarietyId) })
                .ToList(),
            Warnings = response.Warnings
                .Select(w => w.VarietyId is { } id && names.TryGetValue(id, out var name)
                    ? w with { VarietyName = name, Message = w.Message.Replace($"variety {id}", name, StringComparison.OrdinalIgnoreCase) }
                    : w)
                .ToList(),
        };
    }
}

public sealed record CommitPlanApiRequest
{
    public Guid FacilityId { get; init; }

    public DateOnly? PlanningDate { get; init; }

    public DateOnly? HorizonEnd { get; init; }

    public Guid IdempotencyKey { get; init; }

    public bool ApproveWarnings { get; init; }
}
