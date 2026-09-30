using System.Security.Claims;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// The grow loop. Batches are created by scheduling backwards from the target
/// harvest date, advanced through the lifecycle, then closed by capturing the
/// actual yield.
/// </summary>
public static class BatchEndpoints
{
    public static IEndpointRouteBuilder MapBatchEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/batches").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", async (
            [FromServices] MicroFarmDbContext db,
            string? status,
            Guid? facilityId,
            CancellationToken cancellationToken) =>
        {
            var query = db.Batches.AsNoTracking();

            if (!string.IsNullOrWhiteSpace(status))
            {
                if (!PgEnum.TryParse<BatchStatus>(status, out var parsed))
                {
                    return EndpointHelpers.Invalid(
                        nameof(status),
                        $"Unknown status. Expected one of: {string.Join(", ", PgEnum.Labels<BatchStatus>())}.");
                }

                query = query.Where(batch => batch.Status == parsed);
            }

            if (facilityId is { } facility)
            {
                query = query.Where(batch => batch.FacilityId == facility);
            }

            var active = await query
                .Where(batch => batch.Status != BatchStatus.Completed && batch.Status != BatchStatus.Terminated)
                .OrderBy(batch => batch.PlannedHarvestAt)
                .Take(500)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var finished = await query
                .Where(batch => batch.Status == BatchStatus.Completed || batch.Status == BatchStatus.Terminated)
                .OrderByDescending(batch => batch.PlannedHarvestAt)
                .Take(200)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var batches = active.Concat(finished.OrderBy(batch => batch.PlannedHarvestAt));

            return Results.Ok(batches.Select(BatchResponse.From).ToList());
        })
        .WithName("ListBatches")
        .RequirePermission(ReadAccess.Batches);

        group.MapGet("/{id:guid}", async (
            Guid id,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var batch = await db.Batches
                .AsNoTracking()
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);

            return batch is null
                ? Results.NotFound()
                : Results.Ok(BatchResponse.From(batch));
        })
        .WithName("GetBatch")
        .RequirePermission(ReadAccess.Batches);

        group.MapPost("/", async (
            CreateBatchRequest request,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            [FromServices] IPermissionChecker permissionChecker,
            CancellationToken cancellationToken) =>
        {
            if (request.TrayCount <= 0)
            {
                return EndpointHelpers.Invalid(nameof(request.TrayCount), "Tray count must be greater than zero.");
            }

            var recipe = await db.GrowingRecipes
                .AsNoTracking()
                .FirstOrDefaultAsync(record => record.Id == request.RecipeId, cancellationToken)
                .ConfigureAwait(false);

            if (recipe is null)
            {
                return EndpointHelpers.Invalid(nameof(request.RecipeId), "Recipe not found.");
            }

            var facilityId = request.FacilityId;
            if (facilityId == Guid.Empty)
            {
                var defaultFacility = await db.Facilities
                    .AsNoTracking()
                    .Where(f => f.OrganizationId == tenant.FarmId.Value)
                    .Select(f => (Guid?)f.Id)
                    .FirstOrDefaultAsync(cancellationToken)
                    .ConfigureAwait(false);

                if (defaultFacility.HasValue && defaultFacility.Value != Guid.Empty)
                {
                    facilityId = defaultFacility.Value;
                }
                else
                {
                    return EndpointHelpers.Invalid(nameof(request.FacilityId), "Facility is required.");
                }
            }
            else
            {
                var facilityExists = await db.Facilities
                    .AsNoTracking()
                    .AnyAsync(facility => facility.Id == facilityId, cancellationToken)
                    .ConfigureAwait(false);

                if (!facilityExists)
                {
                    return EndpointHelpers.Invalid(nameof(request.FacilityId), "Facility not found.");
                }
            }

            if (!await permissionChecker.HasFacilityAccessAsync(facilityId, cancellationToken).ConfigureAwait(false))
            {
                return PermissionAuthorizationExtensions.FacilityAccessDenied();
            }

            // Backwards scheduling, the same shape the planning engine uses:
            // harvest is the fixed point, everything else is derived from it.
            var plannedHarvestAt = request.TargetHarvestAt;
            var plannedSowAt = plannedHarvestAt - TimeSpan.FromDays((double)(recipe.GerminationDays + recipe.LightDays));
            var plannedLightAt = plannedSowAt + TimeSpan.FromDays((double)recipe.GerminationDays);
            DateTimeOffset? plannedSoakAt = recipe.SoakHours > 0
                ? plannedSowAt - TimeSpan.FromHours((double)recipe.SoakHours)
                : null;

            var batch = new BatchRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = tenant.FarmId.Value,
                FacilityId = facilityId,
                GrowingRecipeId = recipe.Id,

                // The schema requires a variety for single-variety production and
                // forbids one for blends, so both come from the recipe itself.
                ProductionType = recipe.RecipeType == RecipeType.PreHarvestBlend
                    ? BatchProductionType.PreHarvestBlend
                    : BatchProductionType.SingleVariety,
                CropVarietyId = recipe.RecipeType == RecipeType.PreHarvestBlend
                    ? null
                    : recipe.CropVarietyId,

                BatchNumber = string.IsNullOrWhiteSpace(request.BatchNumber)
                    ? GenerateBatchNumber(plannedSowAt)
                    : request.BatchNumber.Trim(),
                Status = BatchStatus.Planned,
                TrayCountPlanned = request.TrayCount,

                // Snapshot the recipe: later edits to the recipe must not rewrite
                // the history of a batch that already ran.
                RecipeName = recipe.Name,
                TraySize = recipe.TraySize,
                Medium = recipe.Medium,
                SeedDensityGrams = recipe.SeedDensityGrams,
                SoakHours = recipe.SoakHours,
                GerminationDays = recipe.GerminationDays,
                LightDays = recipe.LightDays,
                ExpectedYieldPerTrayGrams = recipe.ExpectedYieldGrams,
                TargetTempCelsius = recipe.TargetTempCelsius,
                TargetHumidityPercent = recipe.TargetHumidityPercent,
                TargetCo2Ppm = recipe.TargetCo2Ppm,
                LightHoursPerDay = recipe.LightHoursPerDay,

                PlannedSoakAt = plannedSoakAt,
                PlannedSowAt = plannedSowAt,
                PlannedLightAt = plannedLightAt,
                PlannedHarvestAt = plannedHarvestAt,
                ExpectedYieldTotalGrams = Math.Round(recipe.ExpectedYieldGrams * request.TrayCount, 1),
                Notes = request.Notes,
            };

            db.Batches.Add(batch);

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Created($"/api/v1/batches/{batch.Id}", BatchResponse.From(batch)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("CreateBatch")
        .RequirePermission("production:batch_create");

        group.MapPost("/{id:guid}/advance", async (
            Guid id,
            AdvanceBatchRequest request,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            var batch = await db.Batches
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (batch is null)
            {
                return Results.NotFound();
            }

            if (!PgEnum.TryParse<BatchStatus>(request.Status, out var target))
            {
                return EndpointHelpers.Invalid(
                    nameof(request.Status),
                    $"Unknown status. Expected one of: {string.Join(", ", PgEnum.Labels<BatchStatus>())}.");
            }

            if (!IsAllowedTransition(batch.Status, target))
            {
                return Results.Problem(
                    title: "Invalid stage transition",
                    detail: $"A batch cannot move from '{PgEnum.Label(batch.Status)}' to '{PgEnum.Label(target)}'.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            var occurredAt = request.OccurredAt ?? DateTimeOffset.UtcNow;

            switch (target)
            {
                case BatchStatus.Soaking:
                    batch.ActualSoakAt = occurredAt;
                    break;
                case BatchStatus.Germinating:
                    batch.ActualSowAt = occurredAt;
                    batch.TrayCountStarted = request.TrayCountStarted ?? batch.TrayCountStarted ?? batch.TrayCountPlanned;
                    break;
                case BatchStatus.Growing:
                    batch.ActualLightAt = occurredAt;
                    break;
            }

            batch.Status = target;

            return await EndpointHelpers.SaveAsync(
                db,
                () =>
                {
                    realtime.Publish(tenant.FarmId.Value, "batch.updated", new
                    {
                        batchId = batch.Id,
                        batchNumber = batch.BatchNumber,
                        status = PgEnum.Label(batch.Status),
                        action = "advanced",
                    });
                    return Results.Ok(BatchResponse.From(batch));
                },
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("AdvanceBatch")
        .RequirePermission("production:batch_edit");

        group.MapPost("/{id:guid}/harvest", async (
            Guid id,
            HarvestBatchRequest request,
            ClaimsPrincipal user,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            var batch = await db.Batches
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (batch is null)
            {
                return Results.NotFound();
            }

            if (batch.Status is BatchStatus.Completed or BatchStatus.Terminated)
            {
                return Results.Problem(
                    title: "Batch already closed",
                    detail: $"This batch is '{PgEnum.Label(batch.Status)}' and cannot be harvested again.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            if (request.ActualYieldGrams < 0)
            {
                return EndpointHelpers.Invalid(nameof(request.ActualYieldGrams), "Yield cannot be negative.");
            }

            var waste = request.WasteGrams ?? 0;
            if (waste < 0)
            {
                return EndpointHelpers.Invalid(nameof(request.WasteGrams), "Waste cannot be negative.");
            }

            if (request.ActualYieldGrams + waste <= 0)
            {
                return EndpointHelpers.Invalid(
                    nameof(request.ActualYieldGrams),
                    "Record the harvested weight. Use terminate for a batch that produced nothing.");
            }

            // Harvests the trays not already covered by earlier partial harvest logs.
            var remainingTrays = await HarvestRecorder.RemainingTraysAsync(db, batch, cancellationToken).ConfigureAwait(false);
            Guid.TryParse(user.FindFirstValue("sub"), out var userId);

            await HarvestRecorder.RecordAsync(
                db,
                batch,
                new HarvestEntry(
                    Math.Max(1, remainingTrays),
                    request.ActualYieldGrams + waste,
                    waste,
                    HarvestedAt: request.HarvestedAt,
                    Notes: request.Notes),
                userId == Guid.Empty ? null : userId,
                closeBatch: true,
                cancellationToken).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(request.Notes))
            {
                batch.Notes = string.IsNullOrWhiteSpace(batch.Notes)
                    ? request.Notes
                    : $"{batch.Notes}\n{request.Notes}";
            }

            return await EndpointHelpers.SaveAsync(
                db,
                () =>
                {
                    realtime.Publish(tenant.FarmId.Value, "batch.updated", new
                    {
                        batchId = batch.Id,
                        batchNumber = batch.BatchNumber,
                        status = PgEnum.Label(batch.Status),
                        actualYieldGrams = batch.ActualYieldTotalGrams,
                        action = "harvested",
                    });
                    return Results.Ok(BatchResponse.From(batch));
                },
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("HarvestBatch")
        .RequirePermission("production:yield_record");

        group.MapPost("/{id:guid}/terminate", async (
            Guid id,
            TerminateBatchRequest request,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            var batch = await db.Batches
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (batch is null)
            {
                return Results.NotFound();
            }

            // The schema refuses a terminated batch without a reason, so catch it
            // here with a clearer message than a constraint violation.
            if (string.IsNullOrWhiteSpace(request.Reason))
            {
                return EndpointHelpers.Invalid(nameof(request.Reason), "A termination reason is required.");
            }

            batch.Status = BatchStatus.Terminated;
            batch.TerminationReason = request.Reason.Trim();
            batch.CompletedAt = DateTimeOffset.UtcNow;
            batch.WasteGrams = request.WasteGrams is { } waste ? Math.Round(waste, 1) : batch.WasteGrams;

            return await EndpointHelpers.SaveAsync(
                db,
                () =>
                {
                    realtime.Publish(tenant.FarmId.Value, "batch.updated", new
                    {
                        batchId = batch.Id,
                        batchNumber = batch.BatchNumber,
                        status = PgEnum.Label(batch.Status),
                        action = "terminated",
                        reason = batch.TerminationReason,
                    });
                    return Results.Ok(BatchResponse.From(batch));
                },
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("TerminateBatch")
        .RequirePermission("production:batch_terminate");

        group.MapPatch("/{id:guid}", async (
            Guid id,
            UpdateBatchRequest request,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            [FromServices] IPermissionChecker permissionChecker,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            var batch = await db.Batches
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (batch is null)
            {
                return Results.NotFound();
            }

            if (batch.Status is BatchStatus.Completed or BatchStatus.Terminated)
            {
                return Results.Problem(
                    title: "Batch already closed",
                    detail: $"This batch is '{PgEnum.Label(batch.Status)}' and can no longer be edited.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            if (request.Status is not null && request.Status != PgEnum.Label(batch.Status))
            {
                return EndpointHelpers.Invalid(
                    nameof(request.Status),
                    "Change the stage with advance, harvest or terminate.");
            }

            var facilityChanges = request.FacilityId is { } newFacility && newFacility != batch.FacilityId;
            var replans = request.TrayCountPlanned.HasValue || request.PlannedSowAt.HasValue
                || request.PlannedHarvestAt.HasValue || facilityChanges;

            if (replans && batch.Status != BatchStatus.Planned)
            {
                return Results.Problem(
                    title: "Batch already started",
                    detail: "Trays, schedule and facility can only change while the batch is planned.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            if (request.BatchNumber is not null)
            {
                if (string.IsNullOrWhiteSpace(request.BatchNumber))
                {
                    return EndpointHelpers.Invalid(nameof(request.BatchNumber), "Batch number cannot be blank.");
                }

                batch.BatchNumber = request.BatchNumber.Trim();
            }

            if (request.TrayCountPlanned is { } trays)
            {
                if (trays <= 0)
                {
                    return EndpointHelpers.Invalid(nameof(request.TrayCountPlanned), "Tray count must be greater than zero.");
                }

                batch.TrayCountPlanned = trays;
                batch.ExpectedYieldTotalGrams = Math.Round(batch.ExpectedYieldPerTrayGrams * trays, 1);
            }

            var tasks = await db.Tasks
                .Where(task => task.BatchId == id)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            if (facilityChanges)
            {
                // Tasks reference the batch together with its facility, so the
                // schema cannot move one without the other.
                if (tasks.Count > 0)
                {
                    return EndpointHelpers.InUse(
                        "This batch already has scheduled tasks at its facility. Delete the batch and plan it again at the new facility.");
                }

                var facilityId = request.FacilityId!.Value;
                if (!await db.Facilities.AnyAsync(facility => facility.Id == facilityId, cancellationToken).ConfigureAwait(false))
                {
                    return EndpointHelpers.Invalid(nameof(request.FacilityId), "Facility not found.");
                }

                if (!await permissionChecker.HasFacilityAccessAsync(facilityId, cancellationToken).ConfigureAwait(false))
                {
                    return PermissionAuthorizationExtensions.FacilityAccessDenied();
                }

                batch.FacilityId = facilityId;
            }

            if (request.PlannedSowAt.HasValue || request.PlannedHarvestAt.HasValue)
            {
                var cycle = batch.PlannedHarvestAt - batch.PlannedSowAt;
                var sowAt = request.PlannedSowAt ?? request.PlannedHarvestAt!.Value - cycle;
                var harvestAt = request.PlannedHarvestAt ?? sowAt + cycle;

                if (harvestAt < sowAt)
                {
                    return EndpointHelpers.Invalid(nameof(request.PlannedHarvestAt), "Harvest cannot be before sowing.");
                }

                var shift = sowAt - batch.PlannedSowAt;
                var lightAt = sowAt + TimeSpan.FromDays((double)batch.GerminationDays);

                batch.PlannedSowAt = sowAt;
                batch.PlannedHarvestAt = harvestAt;
                batch.PlannedLightAt = lightAt > harvestAt ? harvestAt : lightAt;
                batch.PlannedSoakAt = batch.SoakHours > 0 ? sowAt - TimeSpan.FromHours((double)batch.SoakHours) : null;

                foreach (var task in tasks.Where(task => task.Status is OperationalTaskStatus.Pending or OperationalTaskStatus.Assigned))
                {
                    task.DueDate = DateOnly.FromDateTime((task.DueDate.ToDateTime(TimeOnly.MinValue) + shift).Date);
                    task.ScheduledStartAt += shift;
                    task.ScheduledEndAt += shift;
                }
            }

            if (request.Notes is not null) batch.Notes = EndpointHelpers.NullIfBlank(request.Notes);

            return await EndpointHelpers.SaveAsync(
                db,
                () =>
                {
                    realtime.Publish(tenant.FarmId.Value, "batch.updated", new
                    {
                        batchId = batch.Id,
                        batchNumber = batch.BatchNumber,
                        status = PgEnum.Label(batch.Status),
                        action = "edited",
                    });
                    return Results.Ok(BatchResponse.From(batch));
                },
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("UpdateBatch")
        .RequirePermission("production:batch_edit");

        // Only a plan can be withdrawn. Once seed has been soaked or sown the
        // batch is part of the production record and must be terminated.
        group.MapDelete("/{id:guid}", async (
            Guid id,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            var batch = await db.Batches
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (batch is null)
            {
                return Results.NotFound();
            }

            if (batch.Status != BatchStatus.Planned)
            {
                return EndpointHelpers.InUse(
                    $"This batch is '{PgEnum.Label(batch.Status)}'. Only planned batches can be deleted; terminate it instead.");
            }

            var tasks = await db.Tasks
                .Where(task => task.BatchId == id)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            if (tasks.Any(task => task.Status is OperationalTaskStatus.InProgress or OperationalTaskStatus.Completed))
            {
                return EndpointHelpers.InUse(
                    "Work has already been recorded against this batch's tasks. Terminate the batch instead.");
            }

            // The task-to-batch key is not in the EF model, so EF cannot order
            // these deletes itself.
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            db.Tasks.RemoveRange(tasks);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            db.Batches.Remove(batch);
            if (!await EndpointHelpers.TryDeleteAsync(db, cancellationToken).ConfigureAwait(false))
            {
                return EndpointHelpers.InUse(
                    "Stock, labour or harvest records point at this batch. Terminate it instead.");
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            realtime.Publish(tenant.FarmId.Value, "batch.updated", new
            {
                batchId = id,
                batchNumber = batch.BatchNumber,
                action = "deleted",
            });
            return Results.NoContent();
        })
        .WithName("DeleteBatch")
        .RequirePermission("production:batch_create");

        return app;
    }

    private static bool IsAllowedTransition(BatchStatus current, BatchStatus target) => (current, target) switch
    {
        (BatchStatus.Planned, BatchStatus.Soaking) => true,
        (BatchStatus.Planned, BatchStatus.Germinating) => true,
        (BatchStatus.Soaking, BatchStatus.Germinating) => true,
        (BatchStatus.Germinating, BatchStatus.Growing) => true,
        (BatchStatus.Growing, BatchStatus.Harvesting) => true,
        (BatchStatus.Harvesting, BatchStatus.Completed) => true,
        _ => false,
    };

    private static string GenerateBatchNumber(DateTimeOffset sowAt) =>
        $"B-{sowAt:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..4].ToUpperInvariant()}";
}

public sealed record CreateBatchRequest
{
    public Guid FacilityId { get; init; }

    public Guid RecipeId { get; init; }

    public int TrayCount { get; init; }

    /// <summary>The batch is scheduled backwards from this moment.</summary>
    public DateTimeOffset TargetHarvestAt { get; init; }

    public string? BatchNumber { get; init; }

    public string? Notes { get; init; }
}

public sealed record AdvanceBatchRequest
{
    public string Status { get; init; } = string.Empty;

    public DateTimeOffset? OccurredAt { get; init; }

    public int? TrayCountStarted { get; init; }
}

public sealed record HarvestBatchRequest
{
    public decimal ActualYieldGrams { get; init; }

    public decimal? WasteGrams { get; init; }

    public DateTimeOffset? HarvestedAt { get; init; }

    public string? Notes { get; init; }
}

public sealed record UpdateBatchRequest
{
    public string? BatchNumber { get; init; }

    public int? TrayCountPlanned { get; init; }

    public DateTimeOffset? PlannedSowAt { get; init; }

    public DateTimeOffset? PlannedHarvestAt { get; init; }

    public Guid? FacilityId { get; init; }

    public string? Notes { get; init; }

    /// <summary>Accepted only when unchanged; stages move through their own endpoints.</summary>
    public string? Status { get; init; }
}

public sealed record TerminateBatchRequest
{
    public string Reason { get; init; } = string.Empty;

    public decimal? WasteGrams { get; init; }
}

public sealed record BatchResponse(
    Guid Id,
    string BatchNumber,
    string Status,
    string ProductionType,
    Guid FacilityId,
    Guid? CropVarietyId,
    Guid? GrowingRecipeId,
    string RecipeName,
    string TraySize,
    string Medium,
    int TrayCountPlanned,
    int? TrayCountStarted,
    decimal ExpectedYieldPerTrayGrams,
    decimal ExpectedYieldTotalGrams,
    decimal? ActualYieldTotalGrams,
    decimal? WasteGrams,
    decimal? YieldVariancePercent,
    DateTimeOffset? PlannedSoakAt,
    DateTimeOffset PlannedSowAt,
    DateTimeOffset? PlannedLightAt,
    DateTimeOffset PlannedHarvestAt,
    DateTimeOffset? ActualSoakAt,
    DateTimeOffset? ActualSowAt,
    DateTimeOffset? ActualLightAt,
    DateTimeOffset? ActualHarvestAt,
    DateTimeOffset? CompletedAt,
    string? TerminationReason,
    string? Notes)
{
    public static BatchResponse From(BatchRecord record) => new(
        record.Id,
        record.BatchNumber,
        PgEnum.Label(record.Status),
        PgEnum.Label(record.ProductionType),
        record.FacilityId,
        record.CropVarietyId,
        record.GrowingRecipeId,
        record.RecipeName,
        PgEnum.Label(record.TraySize),
        PgEnum.Label(record.Medium),
        record.TrayCountPlanned,
        record.TrayCountStarted,
        record.ExpectedYieldPerTrayGrams,
        record.ExpectedYieldTotalGrams,
        record.ActualYieldTotalGrams,
        record.WasteGrams,
        CalculateVariance(record),
        record.PlannedSoakAt,
        record.PlannedSowAt,
        record.PlannedLightAt,
        record.PlannedHarvestAt,
        record.ActualSoakAt,
        record.ActualSowAt,
        record.ActualLightAt,
        record.ActualHarvestAt,
        record.CompletedAt,
        record.TerminationReason,
        record.Notes);

    /// <summary>
    /// Yield accuracy is the number growers judge a recipe by, so it travels
    /// with every batch rather than waiting for a report.
    /// </summary>
    private static decimal? CalculateVariance(BatchRecord record)
    {
        if (record.ActualYieldTotalGrams is not { } actual || record.ExpectedYieldTotalGrams <= 0)
        {
            return null;
        }

        return Math.Round(((actual - record.ExpectedYieldTotalGrams) / record.ExpectedYieldTotalGrams) * 100m, 1);
    }
}
