using System.Security.Claims;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// The grow loop. Batches are created by scheduling backwards from the target
/// harvest date, advanced through the lifecycle, then closed by capturing the
/// actual yield.
/// </summary>
public static class BatchEndpoints
{
    private const int MaxListLimit = 500;

    public static IEndpointRouteBuilder MapBatchEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/batches").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", async (
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            string? status,
            Guid? facilityId,
            bool? includeClosed,
            int? limit,
            CancellationToken cancellationToken) =>
        {
            var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
            if (facilityId is { } requestedFacility && !scope.Allows(requestedFacility))
            {
                return FacilityAccess.Denied();
            }

            if (limit is <= 0 or > MaxListLimit)
            {
                return EndpointHelpers.Invalid(nameof(limit), $"Limit must be between 1 and {MaxListLimit}.");
            }

            var take = limit ?? MaxListLimit;
            var query = db.Batches.AsNoTracking();
            if (!scope.AllFacilities)
            {
                var allowed = scope.FacilityIds;
                query = query.Where(batch => allowed.Contains(batch.FacilityId));
            }

            bool? closedStatus = null;
            if (!string.IsNullOrWhiteSpace(status))
            {
                if (!PgEnum.TryParse<BatchStatus>(status, out var parsed))
                {
                    return EndpointHelpers.Invalid(
                        nameof(status),
                        $"Unknown status. Expected one of: {string.Join(", ", PgEnum.Labels<BatchStatus>())}.");
                }

                query = query.Where(batch => batch.Status == parsed);
                closedStatus = parsed is BatchStatus.Completed or BatchStatus.Terminated;
            }

            if (facilityId is { } facility)
            {
                query = query.Where(batch => batch.FacilityId == facility);
            }

            var withClosed = closedStatus ?? includeClosed == true;
            var batches = closedStatus == true
                ? []
                : await query
                    .Where(batch => batch.Status != BatchStatus.Completed && batch.Status != BatchStatus.Terminated)
                    .OrderBy(batch => batch.PlannedHarvestAt)
                    .ThenBy(batch => batch.Id)
                    .Take(take + 1)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

            if (withClosed && batches.Count <= take)
            {
                var closed = await query
                    .Where(batch => batch.Status == BatchStatus.Completed || batch.Status == BatchStatus.Terminated)
                    .OrderByDescending(batch => batch.CompletedAt ?? batch.UpdatedAt)
                    .ThenBy(batch => batch.Id)
                    .Take(take + 1 - batches.Count)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                batches.AddRange(closed);
            }

            batches = EndpointPaging.Truncate(http, batches, take);
            var allocations = await AllocationsByBatchAsync(
                    db,
                    batches.Select(batch => batch.Id).ToList(),
                    cancellationToken)
                .ConfigureAwait(false);
            return Results.Ok(batches
                .Select(batch => BatchResponse.From(batch, allocations.GetValueOrDefault(batch.Id)))
                .ToList());
        })
        .WithName("ListBatches")
        .RequirePermission("production:batch_view");

        group.MapGet("/{id:guid}", async (
            Guid id,
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var batch = await db.Batches
                .AsNoTracking()
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (batch is null || !await InScopeAsync(http, batch, cancellationToken).ConfigureAwait(false))
            {
                return Results.NotFound();
            }

            var allocations = await AllocationsByBatchAsync(db, [batch.Id], cancellationToken).ConfigureAwait(false);
            return Results.Ok(BatchResponse.From(batch, allocations.GetValueOrDefault(batch.Id)));
        })
        .WithName("GetBatch")
        .RequirePermission("production:batch_view");

        group.MapPost("/", async (
            CreateBatchRequest request,
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            if (request.TrayCount <= 0)
            {
                return EndpointHelpers.Invalid(nameof(request.TrayCount), "Tray count must be greater than zero.");
            }

            var status = BatchStatus.Planned;
            if (!string.IsNullOrWhiteSpace(request.Status)
                && (!PgEnum.TryParse(request.Status, out status)
                    || status is not (BatchStatus.Planned or BatchStatus.Growing or BatchStatus.Completed)))
            {
                return EndpointHelpers.Invalid(
                    nameof(request.Status),
                    "Status must be planned, growing, or completed.");
            }

            var recipe = await db.GrowingRecipes
                .AsNoTracking()
                .FirstOrDefaultAsync(record => record.Id == request.RecipeId, cancellationToken)
                .ConfigureAwait(false);

            if (recipe is null)
            {
                return EndpointHelpers.Invalid(nameof(request.RecipeId), "Recipe not found.");
            }

            var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
            var (facilityId, facilityError) = await DefaultFacility
                .ResolveAsync(
                    db,
                    scope,
                    request.FacilityId == Guid.Empty ? null : request.FacilityId,
                    nameof(request.FacilityId),
                    cancellationToken)
                .ConfigureAwait(false);
            if (facilityError is not null)
            {
                return facilityError;
            }

            var requestedAllocations = request.Allocations ?? [];
            if (requestedAllocations.Any(row => row.CustomerId == Guid.Empty || row.TrayCount <= 0))
            {
                return EndpointHelpers.Invalid(
                    nameof(request.Allocations),
                    "Each customer allocation needs a customer and at least one tray.");
            }

            if (requestedAllocations.Select(row => row.CustomerId).Distinct().Count() != requestedAllocations.Count)
            {
                return EndpointHelpers.Invalid(
                    nameof(request.Allocations),
                    "The same customer can only be listed once.");
            }

            if (requestedAllocations.Sum(row => row.TrayCount) > request.TrayCount)
            {
                return EndpointHelpers.Invalid(
                    nameof(request.Allocations),
                    "Allocated trays cannot exceed the batch tray count.");
            }

            Dictionary<Guid, string> customerNames = [];
            if (requestedAllocations.Count > 0)
            {
                var customerIds = requestedAllocations.Select(row => row.CustomerId).ToList();
                customerNames = await db.Customers
                    .AsNoTracking()
                    .Where(customer => customerIds.Contains(customer.Id))
                    .ToDictionaryAsync(customer => customer.Id, customer => customer.Name, cancellationToken)
                    .ConfigureAwait(false);
                if (customerNames.Count != customerIds.Count)
                {
                    return EndpointHelpers.Invalid(nameof(request.Allocations), "Customer not found.");
                }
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
                Status = status,
                TrayCountPlanned = request.TrayCount,
                TrayCountStarted = status is BatchStatus.Growing or BatchStatus.Completed ? request.TrayCount : null,
                ActualSowAt = status is BatchStatus.Growing or BatchStatus.Completed ? plannedSowAt : null,
                ActualHarvestAt = status == BatchStatus.Completed ? plannedHarvestAt : null,
                CompletedAt = status == BatchStatus.Completed ? DateTimeOffset.UtcNow : null,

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

            var allocationRecords = requestedAllocations.Select(row => new BatchCustomerAllocationRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = tenant.FarmId.Value,
                BatchId = batch.Id,
                CustomerId = row.CustomerId,
                TrayCount = row.TrayCount,
            }).ToList();
            if (allocationRecords.Count > 0)
            {
                db.BatchCustomerAllocations.AddRange(allocationRecords);
            }

            var allocationResponse = allocationRecords
                .Select(row => new BatchCustomerAllocationResponse(
                    row.CustomerId,
                    customerNames.GetValueOrDefault(row.CustomerId) ?? "",
                    row.TrayCount))
                .ToList();

            var saved = await EndpointHelpers.SaveAsync(
                db,
                () => Results.Created($"/api/v1/batches/{batch.Id}", BatchResponse.From(batch, allocationResponse)),
                cancellationToken).ConfigureAwait(false);
            if (EndpointHelpers.IsSuccess(saved))
            {
                await GrowStages.CopyRecipeToBatchAsync(
                    db,
                    tenant.FarmId.Value,
                    recipe.Id,
                    batch.Id,
                    cancellationToken).ConfigureAwait(false);
            }

            return saved;
        })
        .WithName("CreateBatch")
        .RequirePermission("production:batch_create")
        .WithIdempotency();

        group.MapPost("/{id:guid}/advance", async (
            Guid id,
            AdvanceBatchRequest request,
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            var batch = await db.Batches
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (batch is null || !await InScopeAsync(http, batch, cancellationToken).ConfigureAwait(false))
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

            var now = DateTimeOffset.UtcNow;
            var occurredAt = request.OccurredAt is { } requested && requested < now ? requested : now;

            if (request.TrayCountStarted is <= 0)
            {
                return EndpointHelpers.Invalid(nameof(request.TrayCountStarted), "Trays started must be greater than zero.");
            }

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
                        facilityId = batch.FacilityId,
                        status = PgEnum.Label(batch.Status),
                        action = "advanced",
                    });
                    return Results.Ok(BatchResponse.From(batch));
                },
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("AdvanceBatch")
        .RequirePermission("production:batch_edit")
        .WithIdempotency();

        group.MapPost("/{id:guid}/harvest", async (
            Guid id,
            HarvestBatchRequest request,
            HttpContext http,
            ClaimsPrincipal user,
            [FromServices] MicroFarmDbContext db,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            var batch = await db.Batches
                .AsNoTracking()
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);

            var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
            if (batch is null || !scope.Allows(batch.FacilityId))
            {
                return Results.NotFound();
            }

            if (RejectClosed(batch, "harvested again") is { } closed)
            {
                return closed;
            }

            var waste = request.WasteGrams ?? 0m;
            if (request.ActualYieldGrams < 0 || waste < 0)
            {
                return EndpointHelpers.Invalid(nameof(request.ActualYieldGrams), "Yield and waste cannot be negative.");
            }

            if (request.ActualYieldGrams + waste <= 0)
            {
                return EndpointHelpers.Invalid(
                    nameof(request.ActualYieldGrams),
                    "Record the harvested weight. Use terminate for a batch that produced nothing.");
            }

            var orgId = tenant.FarmId.Value;
            var userId = OrganizationAuthorization.CallerId(user);
            var logRequest = new LogHarvestRequest
            {
                BatchId = id,
                GrossYieldGrams = request.ActualYieldGrams + waste,
                CullWasteGrams = waste,
                Notes = request.Notes,
            };

            HarvestLogResponse? created = null;
            var result = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (connection, transaction) =>
            {
                var outcome = await HarvestAllocationEndpoints.RecordHarvestAsync(
                    connection, transaction, orgId, userId, scope, logRequest, cancellationToken, allRemainingTrays: true).ConfigureAwait(false);
                created = outcome.Response;
                return outcome.Result;
            }, cancellationToken).ConfigureAwait(false);

            if (created is null || !EndpointHelpers.IsSuccess(result))
            {
                return result;
            }

            var harvested = await db.Batches
                .AsNoTracking()
                .FirstAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);

            realtime.Publish(orgId, "harvest.logged", new
            {
                harvestLogId = created.Id,
                batchId = created.BatchId,
                facilityId = harvested.FacilityId,
                lotNumber = created.HarvestLotNumber,
                traysHarvested = created.TraysHarvested,
                grossYieldGrams = created.GrossYieldGrams,
                netYieldGrams = created.NetYieldGrams,
                batchStatus = created.BatchStatus,
            });
            realtime.Publish(orgId, "batch.updated", new
            {
                batchId = harvested.Id,
                batchNumber = harvested.BatchNumber,
                facilityId = harvested.FacilityId,
                status = PgEnum.Label(harvested.Status),
                actualYieldGrams = harvested.ActualYieldTotalGrams,
                action = "harvested",
            });
            return Results.Ok(BatchResponse.From(harvested));
        })
        .WithName("HarvestBatch")
        .WithDescription("Harvests every remaining tray as one harvest log and closes the batch. The UI should record harvests through POST /api/v1/harvest/log.")
        .RequirePermission("production:yield_record", "production:batch_edit")
        .WithIdempotency();

        group.MapPost("/{id:guid}/terminate", async (
            Guid id,
            TerminateBatchRequest request,
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            var batch = await db.Batches
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (batch is null || !await InScopeAsync(http, batch, cancellationToken).ConfigureAwait(false))
            {
                return Results.NotFound();
            }

            // The schema refuses a terminated batch without a reason, so catch it
            // here with a clearer message than a constraint violation.
            if (string.IsNullOrWhiteSpace(request.Reason))
            {
                return EndpointHelpers.Invalid(nameof(request.Reason), "A termination reason is required.");
            }

            if (RejectClosed(batch, "terminated") is { } closed)
            {
                return closed;
            }

            if (request.WasteGrams < 0)
            {
                return EndpointHelpers.Invalid(nameof(request.WasteGrams), "Waste cannot be negative.");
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
                        facilityId = batch.FacilityId,
                        status = PgEnum.Label(batch.Status),
                        action = "terminated",
                        reason = batch.TerminationReason,
                    });
                    return Results.Ok(BatchResponse.From(batch));
                },
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("TerminateBatch")
        .RequirePermission("production:batch_terminate")
        .WithIdempotency();

        group.MapPatch("/{id:guid}", async (
            Guid id,
            UpdateBatchRequest request,
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            var batch = await db.Batches
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (batch is null || !await InScopeAsync(http, batch, cancellationToken).ConfigureAwait(false))
            {
                return Results.NotFound();
            }

            if (RejectClosed(batch, "edited") is { } closed)
            {
                return closed;
            }

            if (request.Status is not null && request.Status != PgEnum.Label(batch.Status))
            {
                return EndpointHelpers.Invalid(nameof(request.Status), "Change the stage with advance, harvest or terminate.");
            }

            var notStarted = batch.Status is BatchStatus.Planned or BatchStatus.Soaking;

            if (!string.IsNullOrWhiteSpace(request.BatchNumber))
            {
                batch.BatchNumber = request.BatchNumber.Trim();
            }

            if (request.TrayCountPlanned is { } trayCountPlanned && trayCountPlanned != batch.TrayCountPlanned)
            {
                if (trayCountPlanned <= 0)
                {
                    return EndpointHelpers.Invalid(nameof(request.TrayCountPlanned), "Planned trays must be positive.");
                }

                if (!notStarted)
                {
                    return EndpointHelpers.InUse("Planned trays can only change before sowing.");
                }

                batch.TrayCountPlanned = trayCountPlanned;
                batch.ExpectedYieldTotalGrams = Math.Round(batch.ExpectedYieldPerTrayGrams * batch.TrayCountPlanned, 1);
            }

            if (request.TrayCountStarted.HasValue)
            {
                if (request.TrayCountStarted.Value <= 0 || notStarted)
                {
                    return EndpointHelpers.Invalid(nameof(request.TrayCountStarted), "Trays started must be positive and can only be set after sowing.");
                }

                batch.TrayCountStarted = request.TrayCountStarted.Value;
                batch.ExpectedYieldTotalGrams = Math.Round(batch.ExpectedYieldPerTrayGrams * batch.TrayCountStarted.Value, 1);
            }

            if (request.FacilityId is { } facilityId && facilityId != Guid.Empty && facilityId != batch.FacilityId)
            {
                if (!(await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false)).Allows(facilityId))
                {
                    return FacilityAccess.Denied();
                }

                if (!notStarted
                    || !await db.Facilities.AnyAsync(f => f.Id == facilityId && f.IsActive, cancellationToken).ConfigureAwait(false))
                {
                    return EndpointHelpers.Invalid(nameof(request.FacilityId), "Batches can only move to an active facility before sowing.");
                }

                batch.FacilityId = facilityId;
            }

            var timeline = BatchTimeline.Recompute(
                new PlannedTimeline(batch.PlannedSoakAt, batch.PlannedSowAt, batch.PlannedLightAt, batch.PlannedHarvestAt),
                request.PlannedSowAt,
                request.PlannedHarvestAt,
                request.PlannedSoakAt,
                request.PlannedLightAt,
                batch.SoakHours,
                batch.GerminationDays);
            if (BatchTimeline.Validate(timeline) is { } timelineError)
            {
                return EndpointHelpers.Invalid(timelineError.Field, timelineError.Message);
            }

            var shift = timeline.SowAt - batch.PlannedSowAt;
            if (shift != TimeSpan.Zero)
            {
                var openTasks = await db.Tasks
                    .Where(task => task.BatchId == id
                        && (task.Status == OperationalTaskStatus.Pending || task.Status == OperationalTaskStatus.Assigned))
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                foreach (var task in openTasks)
                {
                    task.DueDate = DateOnly.FromDateTime((task.DueDate.ToDateTime(TimeOnly.MinValue) + shift).Date);
                    task.ScheduledStartAt += shift;
                    task.ScheduledEndAt += shift;
                }
            }

            batch.PlannedSoakAt = timeline.SoakAt;
            batch.PlannedSowAt = timeline.SowAt;
            batch.PlannedLightAt = timeline.LightAt;
            batch.PlannedHarvestAt = timeline.HarvestAt;

            if (request.Notes != null)
            {
                batch.Notes = request.Notes;
            }

            return await EndpointHelpers.SaveAsync(
                db,
                () =>
                {
                    realtime.Publish(tenant.FarmId.Value, "batch.updated", new
                    {
                        batchId = batch.Id,
                        batchNumber = batch.BatchNumber,
                        facilityId = batch.FacilityId,
                        action = "updated",
                    });
                    return Results.Ok(BatchResponse.From(batch));
                },
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("UpdateBatch")
        .RequirePermission("production:batch_edit");

        group.MapDelete("/{id:guid}", async (
            Guid id,
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            var batch = await db.Batches
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (batch is null || !await InScopeAsync(http, batch, cancellationToken).ConfigureAwait(false))
            {
                return Results.NotFound();
            }

            if (batch.Status != BatchStatus.Planned
                || await db.HarvestLogs.AnyAsync(h => h.BatchId == id, cancellationToken).ConfigureAwait(false))
            {
                return Results.Problem(
                    title: "Batch cannot be deleted",
                    detail: "Only planned batches without production history can be deleted. Terminate the batch instead.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            // batch_recipe_components is audit-protected: its BEFORE DELETE trigger
            // raises, so a blend batch with a seed-mix snapshot can never be deleted.
            var blendComponents = await db.Database
                .SqlQuery<int>($"select count(*)::int as \"Value\" from public.batch_recipe_components where batch_id = {id} and organization_id = {tenant.FarmId.Value}")
                .SingleAsync(cancellationToken)
                .ConfigureAwait(false);
            if (blendComponents > 0)
            {
                return Results.Problem(
                    title: "Batch cannot be deleted",
                    detail: "This blend batch keeps a seed-mix record that cannot be removed. Terminate the batch instead.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            var tasks = await db.Tasks
                .Where(t => t.BatchId == id)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            // The task-to-batch key is not in the EF model, so EF cannot order
            // these deletes itself.
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            db.Tasks.RemoveRange(tasks);
            if (!await EndpointHelpers.TryDeleteAsync(db, cancellationToken).ConfigureAwait(false))
            {
                return EndpointHelpers.InUse("Work has already been recorded against this batch's tasks. Terminate the batch instead.");
            }

            db.Batches.Remove(batch);
            if (!await EndpointHelpers.TryDeleteAsync(db, cancellationToken).ConfigureAwait(false))
            {
                return EndpointHelpers.InUse("Stock, labour or harvest records point at this batch. Terminate it instead.");
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            realtime.Publish(tenant.FarmId.Value, "batch.deleted", new
            {
                batchId = id,
                batchNumber = batch.BatchNumber,
                facilityId = batch.FacilityId,
            });
            return Results.NoContent();
        })
        .WithName("DeleteBatch")
        .RequirePermission("production:batch_terminate");

        group.MapGet("/losses", async (
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
            var losses = await db.BatchLosses
                .AsNoTracking()
                .OrderByDescending(loss => loss.LoggedAt)
                .ThenBy(loss => loss.Id)
                .Take(500)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            if (!scope.AllFacilities)
            {
                losses = losses.Where(loss => scope.Allows(loss.FacilityId)).ToList();
            }

            var batchIds = losses.Select(loss => loss.BatchId).Distinct().ToArray();
            var batches = await db.Batches
                .AsNoTracking()
                .Where(batch => batchIds.Contains(batch.Id))
                .ToDictionaryAsync(batch => batch.Id, cancellationToken)
                .ConfigureAwait(false);

            return Results.Ok(losses.Select(loss => BatchLossResponse.From(loss, batches.GetValueOrDefault(loss.BatchId))).ToList());
        })
        .WithName("ListBatchLosses")
        .RequirePermission("production:batch_view");

        group.MapPost("/{id:guid}/losses", async (
            Guid id,
            RecordBatchLossRequest request,
            ClaimsPrincipal user,
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            var batch = await db.Batches
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (batch is null || !await InScopeAsync(http, batch, cancellationToken).ConfigureAwait(false))
            {
                return Results.NotFound();
            }

            if (RejectClosed(batch, "culled") is { } closed)
            {
                return closed;
            }

            if (request.TraysLost <= 0)
            {
                return EndpointHelpers.Invalid(nameof(request.TraysLost), "Trays lost must be greater than zero.");
            }

            if (string.IsNullOrWhiteSpace(request.Reason))
            {
                return EndpointHelpers.Invalid(nameof(request.Reason), "A reason is required.");
            }

            var onBatch = batch.TrayCountStarted ?? batch.TrayCountPlanned;
            if (request.TraysLost > onBatch)
            {
                return EndpointHelpers.Invalid(nameof(request.TraysLost), $"Only {onBatch} trays are still on this batch.");
            }

            var remaining = onBatch - request.TraysLost;
            var terminates = remaining == 0;
            var reason = request.Reason.Trim();
            var notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim();
            if (!string.IsNullOrWhiteSpace(notes))
            {
                reason = $"{reason} — {notes}";
            }

            batch.TrayCountStarted = remaining;
            batch.UpdatedByUserId = OrganizationAuthorization.CallerId(user);
            if (terminates)
            {
                batch.Status = BatchStatus.Terminated;
                batch.TerminationReason = reason;
                batch.CompletedAt = DateTimeOffset.UtcNow;
            }
            else if (remaining > 0)
            {
                var expected = Math.Round(batch.ExpectedYieldPerTrayGrams * remaining, 1);
                if (expected > 0)
                {
                    batch.ExpectedYieldTotalGrams = expected;
                }
            }

            var loss = new BatchLossRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = tenant.FarmId.Value,
                FacilityId = batch.FacilityId,
                BatchId = batch.Id,
                TraysLost = request.TraysLost,
                Reason = request.Reason.Trim(),
                Notes = notes,
                TerminatedBatch = terminates,
                LoggedByUserId = OrganizationAuthorization.CallerId(user),
            };
            db.BatchLosses.Add(loss);

            return await EndpointHelpers.SaveAsync(
                db,
                () =>
                {
                    realtime.Publish(tenant.FarmId.Value, "batch.updated", new
                    {
                        batchId = batch.Id,
                        batchNumber = batch.BatchNumber,
                        facilityId = batch.FacilityId,
                        status = PgEnum.Label(batch.Status),
                        action = terminates ? "terminated" : "culled",
                        traysLost = request.TraysLost,
                    });
                    return Results.Ok(new RecordBatchLossResponse(BatchLossResponse.From(loss, batch), BatchResponse.From(batch)));
                },
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("RecordBatchLoss")
        .RequirePermission("production:cull_record", "production:batch_terminate")
        .WithIdempotency();

        return app;
    }

    private static bool IsAllowedTransition(BatchStatus current, BatchStatus target) => (current, target) switch
    {
        (BatchStatus.Planned, BatchStatus.Soaking) => true,
        (BatchStatus.Planned, BatchStatus.Germinating) => true,
        (BatchStatus.Soaking, BatchStatus.Germinating) => true,
        (BatchStatus.Germinating, BatchStatus.Growing) => true,
        (BatchStatus.Growing, BatchStatus.Harvesting) => true,
        _ => false,
    };

    private static IResult? RejectClosed(BatchRecord batch, string action) =>
        batch.Status is BatchStatus.Completed or BatchStatus.Terminated
            ? Results.Problem(
                title: "Batch already closed",
                detail: $"This batch is '{PgEnum.Label(batch.Status)}' and cannot be {action}.",
                statusCode: StatusCodes.Status409Conflict)
            : null;

    private static string GenerateBatchNumber(DateTimeOffset sowAt) =>
        $"B-{sowAt:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}";

    private static async Task<bool> InScopeAsync(HttpContext http, BatchRecord batch, CancellationToken cancellationToken) =>
        (await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false)).Allows(batch.FacilityId);

    private static async Task<Dictionary<Guid, List<BatchCustomerAllocationResponse>>> AllocationsByBatchAsync(
        MicroFarmDbContext db,
        IReadOnlyCollection<Guid> batchIds,
        CancellationToken cancellationToken)
    {
        if (batchIds.Count == 0)
        {
            return [];
        }

        var rows = await db.BatchCustomerAllocations
            .AsNoTracking()
            .Where(row => batchIds.Contains(row.BatchId))
            .OrderBy(row => row.CreatedAt)
            .ThenBy(row => row.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (rows.Count == 0)
        {
            return [];
        }

        var customerIds = rows.Select(row => row.CustomerId).Distinct().ToList();
        var names = await db.Customers
            .AsNoTracking()
            .Where(customer => customerIds.Contains(customer.Id))
            .ToDictionaryAsync(customer => customer.Id, customer => customer.Name, cancellationToken)
            .ConfigureAwait(false);

        return rows
            .GroupBy(row => row.BatchId)
            .ToDictionary(
                group => group.Key,
                group => group
                    .Select(row => new BatchCustomerAllocationResponse(
                        row.CustomerId,
                        names.GetValueOrDefault(row.CustomerId) ?? "",
                        row.TrayCount))
                    .ToList());
    }
}

public sealed record PlannedTimeline(DateTimeOffset? SoakAt, DateTimeOffset SowAt, DateTimeOffset? LightAt, DateTimeOffset HarvestAt);

public sealed record TimelineError(string Field, string Message);

/// <summary>
/// Keeps the planned timeline consistent when sow or harvest move: soak is
/// re-derived from the sow date and the recipe's soak hours, light from sow
/// plus germination days (never after harvest), unless the caller sets them.
/// Validate mirrors chk_batches_planned_timeline.
/// </summary>
public static class BatchTimeline
{
    public static PlannedTimeline Recompute(
        PlannedTimeline current,
        DateTimeOffset? sowAt,
        DateTimeOffset? harvestAt,
        DateTimeOffset? soakAt,
        DateTimeOffset? lightAt,
        decimal soakHours,
        decimal germinationDays)
    {
        var sow = sowAt ?? current.SowAt;
        var harvest = harvestAt ?? current.HarvestAt;
        var sowChanged = sow != current.SowAt;
        var harvestChanged = harvest != current.HarvestAt;

        var soak = soakAt
            ?? (sowChanged
                ? soakHours > 0 ? sow - TimeSpan.FromHours((double)soakHours) : null
                : current.SoakAt);

        DateTimeOffset? light = lightAt;
        if (light is null)
        {
            if (sowChanged || harvestChanged)
            {
                var derived = sow + TimeSpan.FromDays((double)germinationDays);
                light = derived > harvest ? harvest : derived;
            }
            else
            {
                light = current.LightAt;
            }
        }

        return new PlannedTimeline(soak, sow, light, harvest);
    }

    public static TimelineError? Validate(PlannedTimeline timeline)
    {
        if (timeline.HarvestAt < timeline.SowAt)
        {
            return new(nameof(UpdateBatchRequest.PlannedHarvestAt), "Planned harvest cannot be before the planned sow date.");
        }

        if (timeline.SoakAt is { } soak && soak > timeline.SowAt)
        {
            return new(nameof(UpdateBatchRequest.PlannedSoakAt), "Planned soak cannot be after the planned sow date.");
        }

        if (timeline.LightAt is { } light && (light < timeline.SowAt || light > timeline.HarvestAt))
        {
            return new(nameof(UpdateBatchRequest.PlannedLightAt), "Planned light must fall between the planned sow and harvest dates.");
        }

        return null;
    }
}

public sealed record CreateBatchRequest
{
    public Guid? FacilityId { get; init; }

    public Guid RecipeId { get; init; }

    public int TrayCount { get; init; }

    /// <summary>The batch is scheduled backwards from this moment.</summary>
    public DateTimeOffset TargetHarvestAt { get; init; }

    public string? BatchNumber { get; init; }

    public string? Notes { get; init; }

    /// <summary>planned, growing, or completed. Omitted is planned.</summary>
    public string? Status { get; init; }

    public IReadOnlyList<CreateBatchAllocationRequest>? Allocations { get; init; }
}

public sealed record CreateBatchAllocationRequest
{
    public Guid CustomerId { get; init; }

    public int TrayCount { get; init; }
}

public sealed record BatchCustomerAllocationResponse(Guid CustomerId, string CustomerName, int TrayCount);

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

    public string? Notes { get; init; }
}

public sealed record TerminateBatchRequest
{
    public string Reason { get; init; } = string.Empty;

    public decimal? WasteGrams { get; init; }
}

public sealed record RecordBatchLossRequest
{
    public int TraysLost { get; init; }

    public string Reason { get; init; } = string.Empty;

    public string? Notes { get; init; }
}

public sealed record BatchLossResponse(
    Guid Id,
    Guid BatchId,
    string? BatchNumber,
    string? CropName,
    int TraysLost,
    string Reason,
    string? Notes,
    bool TerminatedBatch,
    DateTimeOffset LoggedAt)
{
    public static BatchLossResponse From(BatchLossRecord loss, BatchRecord? batch) => new(
        loss.Id,
        loss.BatchId,
        batch?.BatchNumber,
        batch?.RecipeName,
        loss.TraysLost,
        loss.Reason,
        loss.Notes,
        loss.TerminatedBatch,
        loss.LoggedAt == default ? DateTimeOffset.UtcNow : loss.LoggedAt);
}

public sealed record RecordBatchLossResponse(BatchLossResponse Loss, BatchResponse Batch);

public sealed record UpdateBatchRequest
{
    public string? BatchNumber { get; init; }
    public int? TrayCountPlanned { get; init; }
    public int? TrayCountStarted { get; init; }
    public DateTimeOffset? PlannedSowAt { get; init; }
    public DateTimeOffset? PlannedHarvestAt { get; init; }
    public DateTimeOffset? PlannedLightAt { get; init; }
    public DateTimeOffset? PlannedSoakAt { get; init; }
    public Guid? FacilityId { get; init; }
    public string? Notes { get; init; }
    public string? Status { get; init; }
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
    string? Notes,
    IReadOnlyList<BatchCustomerAllocationResponse> Allocations)
{
    public static BatchResponse From(BatchRecord record, IReadOnlyList<BatchCustomerAllocationResponse>? allocations = null) => new(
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
        record.Notes,
        allocations ?? []);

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
