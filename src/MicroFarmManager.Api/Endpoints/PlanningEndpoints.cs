using MicroFarmManager.Api.Contracts;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Application.Planning;
using MicroFarmManager.Domain.Scheduling;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using MicroFarmManager.Api.Security;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Planning endpoints: stateless preview, live data-backed preview from stored
/// orders and active batches, and idempotent plan commit to materialize batches
/// in the database.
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
        .WithName("PreviewProductionPlanStateless")
        .RequirePermission("production:batch_view");

        // Live preview backed by current database orders and active batches
        group.MapGet("/live-preview", async (
            [FromServices] IProductionPlanningService planningService,
            [FromServices] ITenantContext tenant,
            [FromServices] MicroFarmDbContext db,
            DateOnly? planningDate,
            DateOnly? horizonEnd,
            CancellationToken cancellationToken) =>
        {
            var planDate = planningDate ?? await FarmTodayAsync(db, cancellationToken).ConfigureAwait(false);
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
        .WithName("PreviewProductionPlanLive")
        .RequirePermission("production:batch_view");

        // Commit plan: turns the calculated proposal into database batches and allocates order demand
        group.MapPost("/commit", async (
            CommitPlanApiRequest request,
            [FromServices] IProductionPlanningService planningService,
            [FromServices] ITenantContext tenant,
            [FromServices] MicroFarmDbContext db,
            [FromServices] IPermissionChecker permissionChecker,
            CancellationToken cancellationToken) =>
        {
            if (request.FacilityId == Guid.Empty)
            {
                return EndpointHelpers.Invalid(nameof(request.FacilityId), "Facility is required.");
            }

            if (request.IdempotencyKey == Guid.Empty)
            {
                return EndpointHelpers.Invalid(nameof(request.IdempotencyKey), "Idempotency key is required.");
            }

            var facilityExists = await db.Facilities
                .AsNoTracking()
                .AnyAsync(f => f.Id == request.FacilityId, cancellationToken)
                .ConfigureAwait(false);

            if (!facilityExists)
            {
                return EndpointHelpers.Invalid(nameof(request.FacilityId), "Facility not found.");
            }

            if (!await permissionChecker.HasFacilityAccessAsync(request.FacilityId, cancellationToken).ConfigureAwait(false))
            {
                return PermissionAuthorizationExtensions.FacilityAccessDenied();
            }

            var planDate = request.PlanningDate ?? await FarmTodayAsync(db, cancellationToken).ConfigureAwait(false);
            var horizon = request.HorizonEnd ?? planDate.AddDays(14);

            if (horizon < planDate)
            {
                return EndpointHelpers.Invalid(nameof(request.HorizonEnd), "Horizon end must be on or after planning date.");
            }

            var result = await TryCommitAsync().ConfigureAwait(false);
            if (result is not null)
            {
                return Results.Json(result, statusCode: StatusCodes.Status201Created);
            }

            return Results.Problem(
                title: "Idempotency key reused",
                detail: "Idempotency key was already used with a different request.",
                statusCode: StatusCodes.Status409Conflict);

            async Task<PlanCommitResult?> TryCommitAsync()
            {
                try
                {
                    return await planningService
                        .CommitPlanAsync(tenant.FarmId, request.FacilityId, planDate, horizon, request.IdempotencyKey, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (InvalidOperationException ex) when (ex.Message.StartsWith(
                    "Idempotency key was already used", StringComparison.Ordinal))
                {
                    return null;
                }
            }
        })
        .WithName("CommitProductionPlan")
        .RequirePermission("production:batch_create");

        return app;
    }

    /// <summary>Today in the farm's local time zone (UTC when unconfigured).</summary>
    private static async Task<DateOnly> FarmTodayAsync(MicroFarmDbContext db, CancellationToken cancellationToken)
    {
        var timeZone = await db.Organizations
            .AsNoTracking()
            .Select(o => o.Timezone)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        return FarmClock.TodayInZone(timeZone, DateTimeOffset.UtcNow);
    }
}

public sealed record CommitPlanApiRequest
{
    public Guid FacilityId { get; init; }

    public Guid IdempotencyKey { get; init; }

    public DateOnly? PlanningDate { get; init; }

    public DateOnly? HorizonEnd { get; init; }
}
