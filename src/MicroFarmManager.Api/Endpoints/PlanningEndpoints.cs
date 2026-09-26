using MicroFarmManager.Api.Contracts;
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
        var group = app.MapGroup("/api/v1/planning").RequireAuthorization();

        // Stateless what-if planning
        group.MapPost("/preview", (PlanPreviewRequest request) =>
        {
            var proposal = ProductionPlanner.Plan(request.ToDomain());
            return Results.Ok(PlanPreviewResponse.From(proposal));
        })
        .WithName("PreviewProductionPlanStateless");

        // Live preview backed by current database orders and active batches
        group.MapGet("/live-preview", async (
            [FromServices] IProductionPlanningService planningService,
            [FromServices] ITenantContext tenant,
            DateOnly? planningDate,
            DateOnly? horizonEnd,
            CancellationToken cancellationToken) =>
        {
            var planDate = planningDate ?? DateOnly.FromDateTime(DateTime.UtcNow);
            var horizon = horizonEnd ?? planDate.AddDays(14);

            if (horizon < planDate)
            {
                return EndpointHelpers.Invalid(nameof(horizonEnd), "Horizon end must be on or after planning date.");
            }

            var proposal = await planningService
                .PreviewAsync(tenant.FarmId, planDate, horizon, cancellationToken)
                .ConfigureAwait(false);

            return Results.Ok(PlanPreviewResponse.From(proposal));
        })
        .WithName("PreviewProductionPlanLive");

        // Commit plan: turns the calculated proposal into database batches and allocates order demand
        group.MapPost("/commit", async (
            CommitPlanApiRequest request,
            [FromServices] IProductionPlanningService planningService,
            [FromServices] ITenantContext tenant,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            if (request.FacilityId == Guid.Empty)
            {
                return EndpointHelpers.Invalid(nameof(request.FacilityId), "Facility is required.");
            }

            var facilityExists = await db.Facilities
                .AsNoTracking()
                .AnyAsync(f => f.Id == request.FacilityId, cancellationToken)
                .ConfigureAwait(false);

            if (!facilityExists)
            {
                return EndpointHelpers.Invalid(nameof(request.FacilityId), "Facility not found.");
            }

            var planDate = request.PlanningDate ?? DateOnly.FromDateTime(DateTime.UtcNow);
            var horizon = request.HorizonEnd ?? planDate.AddDays(14);

            if (horizon < planDate)
            {
                return EndpointHelpers.Invalid(nameof(request.HorizonEnd), "Horizon end must be on or after planning date.");
            }

            var result = await planningService
                .CommitPlanAsync(tenant.FarmId, request.FacilityId, planDate, horizon, cancellationToken)
                .ConfigureAwait(false);

            return Results.Json(result, statusCode: StatusCodes.Status201Created);
        })
        .WithName("CommitProductionPlan");

        return app;
    }
}

public sealed record CommitPlanApiRequest
{
    public Guid FacilityId { get; init; }

    public DateOnly? PlanningDate { get; init; }

    public DateOnly? HorizonEnd { get; init; }
}
