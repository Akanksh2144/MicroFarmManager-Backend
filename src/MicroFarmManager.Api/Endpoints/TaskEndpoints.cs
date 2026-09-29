using System.Security.Claims;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using MicroFarmManager.Api.Security;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Daily operations checklist and task management for growers and farm technicians.
/// Fully aligned with the Supabase 'public.tasks' table and task enums.
/// </summary>
public static class TaskEndpoints
{
    private const int MaxListedTasks = 500;

    private static readonly TimeOnly DefaultTaskStart = new(8, 0);

    private static string BatchSuffix(string batchNumber) =>
        batchNumber.Length > 4 ? batchNumber[^4..] : batchNumber;

    /// <summary>Lifecycle order; task completion only ever moves a batch forward.</summary>
    private static int Stage(BatchStatus status) => status switch
    {
        BatchStatus.Planned => 0,
        BatchStatus.Soaking => 1,
        BatchStatus.Germinating => 2,
        BatchStatus.Growing => 3,
        BatchStatus.Harvesting => 4,
        _ => 5,
    };

    public static IEndpointRouteBuilder MapTaskEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/tasks").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", async (
            [FromServices] MicroFarmDbContext db,
            DateOnly? date,
            string? status,
            string? category,
            Guid? facilityId,
            bool? synthesizeFromBatches,
            CancellationToken cancellationToken) =>
        {
            var timeZone = await EndpointHelpers.FarmTimeZoneAsync(db, cancellationToken).ConfigureAwait(false);
            var today = FarmClock.TodayInZone(timeZone, DateTimeOffset.UtcNow);
            var targetDate = date ?? today;

            var query = db.Tasks.AsNoTracking();

            if (facilityId.HasValue)
            {
                query = query.Where(t => t.FacilityId == facilityId.Value);
            }

            if (!string.IsNullOrWhiteSpace(status))
            {
                if (!PgEnum.TryParse<OperationalTaskStatus>(status, out var parsedStatus))
                {
                    return EndpointHelpers.Invalid(nameof(status), $"Unknown status. Expected one of: {string.Join(", ", PgEnum.Labels<OperationalTaskStatus>())}.");
                }

                query = query.Where(t => t.Status == parsedStatus);
            }

            if (!string.IsNullOrWhiteSpace(category))
            {
                if (!PgEnum.TryParse<TaskCategory>(category, out var parsedCategory))
                {
                    return EndpointHelpers.Invalid(nameof(category), $"Unknown category. Expected one of: {string.Join(", ", PgEnum.Labels<TaskCategory>())}.");
                }

                query = query.Where(t => t.Category == parsedCategory);
            }

            // Open tasks stay on the list however overdue they are; finished ones
            // drop off after a week so history never pushes today's work out.
            var closedCutoff = targetDate.AddDays(-7);
            var storedTasks = await query
                .Where(t => t.DueDate <= targetDate
                    && (t.DueDate >= closedCutoff
                        || (t.Status != OperationalTaskStatus.Completed && t.Status != OperationalTaskStatus.Cancelled)))
                .OrderByDescending(t => t.DueDate)
                .ThenBy(t => t.ScheduledStartAt)
                .Take(MaxListedTasks)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var taskItems = new List<TaskResponse>();

            // Map stored tasks
            foreach (var t in storedTasks)
            {
                var dateType = t.DueDate < today ? "overdue" : (t.DueDate == today ? "today" : "upcoming");
                taskItems.Add(TaskResponse.From(t, dateType, cropName: string.Empty));
            }

            // Synthesize daily tasks from active batches if enabled
            if (synthesizeFromBatches != false)
            {
                var batchQuery = db.Batches.AsNoTracking()
                    .Where(b => b.Status != BatchStatus.Completed && b.Status != BatchStatus.Terminated);

                if (facilityId.HasValue)
                {
                    batchQuery = batchQuery.Where(b => b.FacilityId == facilityId.Value);
                }

                var activeBatches = await batchQuery
                    .OrderBy(b => b.PlannedHarvestAt)
                    .Take(MaxListedTasks)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

                // Fetch crop variety names
                var varietyIds = activeBatches
                    .Where(b => b.CropVarietyId.HasValue)
                    .Select(b => b.CropVarietyId!.Value)
                    .Distinct()
                    .ToList();

                var varietyMap = await db.CropVarieties
                    .AsNoTracking()
                    .Where(v => varietyIds.Contains(v.Id))
                    .ToDictionaryAsync(v => v.Id, v => v.Name, cancellationToken)
                    .ConfigureAwait(false);

                // Check which batch tasks already have persistent records
                var existingBatchCategories = storedTasks
                    .Where(t => t.BatchId.HasValue)
                    .Select(t => (t.BatchId!.Value, t.Category))
                    .ToHashSet();

                foreach (var b in activeBatches)
                {
                    var cropName = b.CropVarietyId.HasValue && varietyMap.TryGetValue(b.CropVarietyId.Value, out var name)
                        ? name
                        : b.RecipeName;

                    var isBlend = b.ProductionType == BatchProductionType.PreHarvestBlend;
                    var plantedDateStr = b.ActualSowAt.HasValue
                        ? b.ActualSowAt.Value.ToString("MMM dd")
                        : (b.PlannedSowAt != default ? b.PlannedSowAt.ToString("MMM dd") : "-");
                    var harvestDateStr = b.PlannedHarvestAt.ToString("MMM dd");

                    // 1. Soak task (if recipe requires soaking)
                    if (b.PlannedSoakAt.HasValue && !b.ActualSoakAt.HasValue)
                    {
                        var soakDate = FarmClock.DateInZone(b.PlannedSoakAt.Value, timeZone);
                        if (soakDate <= targetDate && !existingBatchCategories.Contains((b.Id, TaskCategory.Seeding)))
                        {
                            var dateType = soakDate < today ? "overdue" : (soakDate == today ? "today" : "upcoming");
                            taskItems.Add(new TaskResponse(
                                Id: b.Id,
                                BatchId: b.Id,
                                BatchNumber: b.BatchNumber,
                                TaskNumber: $"TSK-{soakDate:yyyyMMdd}-{BatchSuffix(b.BatchNumber)}",
                                Name: "Pre-soak seed",
                                Category: "seeding",
                                Priority: "medium",
                                Trays: b.TrayCountPlanned,
                                Crop: cropName,
                                IsBlend: isBlend,
                                DueDate: soakDate,
                                DueAt: b.PlannedSoakAt.Value,
                                DateStr: soakDate.ToString("ddd, MMM dd"),
                                DateType: dateType,
                                PlantedDate: plantedDateStr,
                                HarvestDate: harvestDateStr,
                                RackLocation: "Soak Area",
                                Completed: b.Status is BatchStatus.Soaking or BatchStatus.Germinating or BatchStatus.Growing or BatchStatus.Harvesting,
                                Description: b.Notes));
                        }
                    }

                    // 2. Sow / Plant task
                    if (!b.ActualSowAt.HasValue && b.Status is BatchStatus.Planned or BatchStatus.Soaking)
                    {
                        var sowDate = FarmClock.DateInZone(b.PlannedSowAt, timeZone);
                        if (sowDate <= targetDate && !existingBatchCategories.Contains((b.Id, TaskCategory.Germination)))
                        {
                            var dateType = sowDate < today ? "overdue" : (sowDate == today ? "today" : "upcoming");
                            taskItems.Add(new TaskResponse(
                                Id: b.Id,
                                BatchId: b.Id,
                                BatchNumber: b.BatchNumber,
                                TaskNumber: $"TSK-{sowDate:yyyyMMdd}-{BatchSuffix(b.BatchNumber)}",
                                Name: "Plant and humidity dome",
                                Category: "germination",
                                Priority: "high",
                                Trays: b.TrayCountPlanned,
                                Crop: cropName,
                                IsBlend: isBlend,
                                DueDate: sowDate,
                                DueAt: b.PlannedSowAt,
                                DateStr: sowDate.ToString("ddd, MMM dd"),
                                DateType: dateType,
                                PlantedDate: plantedDateStr,
                                HarvestDate: harvestDateStr,
                                RackLocation: "Germination Stack",
                                Completed: b.Status is BatchStatus.Germinating or BatchStatus.Growing or BatchStatus.Harvesting,
                                Description: b.Notes));
                        }
                    }

                    // 3. Move to light task
                    if (b.PlannedLightAt.HasValue && !b.ActualLightAt.HasValue && b.Status == BatchStatus.Germinating)
                    {
                        var lightDate = FarmClock.DateInZone(b.PlannedLightAt.Value, timeZone);
                        if (lightDate <= targetDate && !existingBatchCategories.Contains((b.Id, TaskCategory.LightCycle)))
                        {
                            var dateType = lightDate < today ? "overdue" : (lightDate == today ? "today" : "upcoming");
                            taskItems.Add(new TaskResponse(
                                Id: b.Id,
                                BatchId: b.Id,
                                BatchNumber: b.BatchNumber,
                                TaskNumber: $"TSK-{lightDate:yyyyMMdd}-{BatchSuffix(b.BatchNumber)}",
                                Name: "Under lights",
                                Category: "light_cycle",
                                Priority: "medium",
                                Trays: b.TrayCountStarted ?? b.TrayCountPlanned,
                                Crop: cropName,
                                IsBlend: isBlend,
                                DueDate: lightDate,
                                DueAt: b.PlannedLightAt.Value,
                                DateStr: lightDate.ToString("ddd, MMM dd"),
                                DateType: dateType,
                                PlantedDate: plantedDateStr,
                                HarvestDate: harvestDateStr,
                                RackLocation: "Light Rack",
                                Completed: b.Status is BatchStatus.Growing or BatchStatus.Harvesting,
                                Description: b.Notes));
                        }
                    }

                    // 4. Harvest task
                    if (!b.ActualHarvestAt.HasValue && b.Status is BatchStatus.Growing or BatchStatus.Harvesting)
                    {
                        var harvestDate = FarmClock.DateInZone(b.PlannedHarvestAt, timeZone);
                        if (harvestDate <= targetDate && !existingBatchCategories.Contains((b.Id, TaskCategory.Harvest)))
                        {
                            var dateType = harvestDate < today ? "overdue" : (harvestDate == today ? "today" : "upcoming");
                            taskItems.Add(new TaskResponse(
                                Id: b.Id,
                                BatchId: b.Id,
                                BatchNumber: b.BatchNumber,
                                TaskNumber: $"TSK-{harvestDate:yyyyMMdd}-{BatchSuffix(b.BatchNumber)}",
                                Name: "Harvest",
                                Category: "harvest",
                                Priority: "high",
                                Trays: b.TrayCountStarted ?? b.TrayCountPlanned,
                                Crop: cropName,
                                IsBlend: isBlend,
                                DueDate: harvestDate,
                                DueAt: b.PlannedHarvestAt,
                                DateStr: harvestDate.ToString("ddd, MMM dd"),
                                DateType: dateType,
                                PlantedDate: plantedDateStr,
                                HarvestDate: harvestDateStr,
                                RackLocation: "Harvest Station",
                                Completed: b.Status is BatchStatus.Harvesting or BatchStatus.Completed,
                                Description: b.Notes));
                        }
                    }
                }
            }

            // Order: overdue first, then today, then upcoming
            var ordered = taskItems
                .OrderBy(t => t.DateType switch { "overdue" => 0, "today" => 1, _ => 2 })
                .ThenBy(t => t.DueAt)
                .ToList();

            return Results.Ok(ordered);
        })
        .WithName("ListTasks")
        .RequirePermission(ReadAccess.Tasks);

        group.MapGet("/seed-prep", async (
            [FromServices] MicroFarmDbContext db,
            int? daysAhead,
            Guid? facilityId,
            CancellationToken cancellationToken) =>
        {
            var horizonDays = Math.Clamp(daysAhead ?? 7, 1, 30);
            var now = DateTimeOffset.UtcNow;
            var horizonEnd = now.AddDays(horizonDays);

            var query = db.Batches.AsNoTracking()
                .Where(b => (b.Status == BatchStatus.Planned || b.Status == BatchStatus.Soaking)
                    && b.PlannedSowAt <= horizonEnd);

            if (facilityId.HasValue)
            {
                query = query.Where(b => b.FacilityId == facilityId.Value);
            }

            var upcomingBatches = await query.ToListAsync(cancellationToken).ConfigureAwait(false);

            var varietyIds = upcomingBatches
                .Where(b => b.CropVarietyId.HasValue)
                .Select(b => b.CropVarietyId!.Value)
                .Distinct()
                .ToList();

            var varietyMap = await db.CropVarieties
                .AsNoTracking()
                .Where(v => varietyIds.Contains(v.Id))
                .ToDictionaryAsync(v => v.Id, v => v.Name, cancellationToken)
                .ConfigureAwait(false);

            // Seed on hand per variety: ledger balances where they exist, else
            // the lot's received quantity (as the inventory screen reports it).
            var seedLots = await db.SeedLots
                .AsNoTracking()
                .Where(s => s.Status == SeedLotStatus.Active && varietyIds.Contains(s.CropVarietyId))
                .Select(s => new { s.Id, s.CropVarietyId, s.InitialQuantityGrams })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            var seedLotIds = seedLots.Select(s => s.Id).ToList();
            var lotBalances = await db.InventoryBalances
                .AsNoTracking()
                .Where(b => b.SeedLotId != null && seedLotIds.Contains(b.SeedLotId.Value))
                .GroupBy(b => b.SeedLotId!.Value)
                .Select(g => new { LotId = g.Key, OnHand = g.Sum(b => b.QuantityOnHand) })
                .ToDictionaryAsync(x => x.LotId, x => x.OnHand, cancellationToken)
                .ConfigureAwait(false);
            var seedOnHandGrams = seedLots
                .GroupBy(s => s.CropVarietyId)
                .ToDictionary(
                    g => g.Key,
                    g => g.Sum(s => lotBalances.TryGetValue(s.Id, out var onHand) ? onHand : s.InitialQuantityGrams));

            var grouped = upcomingBatches
                .GroupBy(b => (b.CropVarietyId, b.RecipeName, b.SeedDensityGrams))
                .Select(g =>
                {
                    var varietyName = g.Key.CropVarietyId.HasValue && varietyMap.TryGetValue(g.Key.CropVarietyId.Value, out var vName)
                        ? vName
                        : g.Key.RecipeName;

                    var totalTrays = g.Sum(b => b.TrayCountPlanned);
                    var seedRate = g.Key.SeedDensityGrams > 0 ? g.Key.SeedDensityGrams : 25m;
                    var totalDrySeedGrams = totalTrays * seedRate;
                    var onHandGrams = g.Key.CropVarietyId is { } varietyId
                        ? seedOnHandGrams.GetValueOrDefault(varietyId, 0m)
                        : 0m;
                    var inventoryStatus = onHandGrams < totalDrySeedGrams
                        ? "Shortage"
                        : onHandGrams < totalDrySeedGrams * 2 ? "Low Stock" : "In Stock";

                    return new SeedPrepResponse(
                        CropName: varietyName,
                        Variety: varietyName,
                        IsBlend: g.Any(b => b.ProductionType == BatchProductionType.PreHarvestBlend),
                        TraysNeeded: totalTrays,
                        SeedRateGrams: seedRate,
                        TotalDrySeedGrams: Math.Round(totalDrySeedGrams, 1),
                        InventoryStatus: inventoryStatus,
                        StockOnHandKg: Math.Round(onHandGrams / 1000m, 3),
                        Prepped: false);
                })
                .OrderBy(s => s.CropName)
                .ToList();

            return Results.Ok(grouped);
        })
        .WithName("GetSeedPrep")
        .RequirePermission(ReadAccess.Tasks);

        group.MapPost("/", async (
            CreateTaskRequest request,
            ClaimsPrincipal user,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            [FromServices] IPermissionChecker permissionChecker,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.Title))
            {
                return EndpointHelpers.Invalid(nameof(request.Title), "Task title is required.");
            }

            if (request.Title.Trim().Length > 200)
            {
                return EndpointHelpers.Invalid(nameof(request.Title), "Task title must be 200 characters or fewer.");
            }

            var facilityId = request.FacilityId;
            if (facilityId == Guid.Empty)
            {
                var defaultFacility = await db.Facilities
                    .AsNoTracking()
                    .Where(f => f.IsActive)
                    .OrderByDescending(f => f.IsPrimary)
                    .ThenBy(f => f.CreatedAt)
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
            else if (!await db.Facilities.AnyAsync(f => f.Id == facilityId, cancellationToken).ConfigureAwait(false))
            {
                return EndpointHelpers.Invalid(nameof(request.FacilityId), "Facility not found.");
            }

            if (!await permissionChecker.HasFacilityAccessAsync(facilityId, cancellationToken).ConfigureAwait(false))
            {
                return PermissionAuthorizationExtensions.FacilityAccessDenied();
            }

            if (request.BatchId is { } requestBatchId
                && !await db.Batches.AnyAsync(b => b.Id == requestBatchId, cancellationToken).ConfigureAwait(false))
            {
                return EndpointHelpers.Invalid(nameof(request.BatchId), "Batch not found.");
            }

            if (!string.IsNullOrWhiteSpace(request.Category)
                && !PgEnum.TryParse<TaskCategory>(request.Category, out _))
            {
                return EndpointHelpers.Invalid(
                    nameof(request.Category),
                    $"Unknown category. Expected one of: {string.Join(", ", PgEnum.Labels<TaskCategory>())}.");
            }

            if (!string.IsNullOrWhiteSpace(request.Priority)
                && !PgEnum.TryParse<TaskPriority>(request.Priority, out _))
            {
                return EndpointHelpers.Invalid(
                    nameof(request.Priority),
                    $"Unknown priority. Expected one of: {string.Join(", ", PgEnum.Labels<TaskPriority>())}.");
            }

            var timeZone = await EndpointHelpers.FarmTimeZoneAsync(db, cancellationToken).ConfigureAwait(false);
            var dueDate = request.DueDate ?? FarmClock.TodayInZone(timeZone, DateTimeOffset.UtcNow);
            var scheduledStart = request.ScheduledStartAt ?? FarmClock.ToUtc(dueDate, DefaultTaskStart, timeZone);
            var taskNumber = $"tsk-{dueDate:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..4]}";

            Guid.TryParse(user.FindFirstValue("sub"), out var userId);

            var task = new TaskRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = tenant.FarmId.Value,
                FacilityId = facilityId,
                BatchId = request.BatchId,
                TaskNumber = taskNumber,
                Category = PgEnum.ParseOrDefault(request.Category, TaskCategory.Other),
                Priority = PgEnum.ParseOrDefault(request.Priority, TaskPriority.Medium),
                Status = OperationalTaskStatus.Pending,
                Title = request.Title.Trim(),
                Description = request.Description?.Trim(),
                DueDate = dueDate,
                ScheduledStartAt = scheduledStart,
                ScheduledEndAt = request.ScheduledEndAt,
                AssignedToUserId = request.AssignedToUserId,
                AssignedAt = request.AssignedToUserId.HasValue ? DateTimeOffset.UtcNow : null,
                UpdatedByUserId = userId != Guid.Empty ? userId : null,
            };

            db.Tasks.Add(task);

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Created($"/api/v1/tasks/{task.Id}", TaskResponse.From(task, "today", cropName: string.Empty)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("CreateTask")
        .RequirePermission("tasks:create");

        group.MapPost("/{id:guid}/complete", async (
            Guid id,
            CompleteTaskRequest? request,
            ClaimsPrincipal user,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            [FromServices] IRealtimeEventService realtime,
            [FromServices] IPermissionChecker permissionChecker,
            CancellationToken cancellationToken) =>
        {
            Guid.TryParse(user.FindFirstValue("sub"), out var userId);
            var now = DateTimeOffset.UtcNow;
            var completedAt = request?.CompletedAt ?? now;
            if (completedAt > now.AddMinutes(5))
            {
                return EndpointHelpers.Invalid(nameof(CompleteTaskRequest.CompletedAt), "Completion time cannot be in the future.");
            }

            if (request?.ActualYieldGrams < 0 || request?.WasteGrams < 0)
            {
                return EndpointHelpers.Invalid(nameof(CompleteTaskRequest.ActualYieldGrams), "Yield and waste cannot be negative.");
            }

            var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);

            // Batch-synthesized tasks carry the batch id as their task id.
            var batch = task is null
                ? await db.Batches.FirstOrDefaultAsync(b => b.Id == id, cancellationToken).ConfigureAwait(false)
                : task.BatchId is { } linkedBatchId
                    ? await db.Batches.FirstOrDefaultAsync(b => b.Id == linkedBatchId, cancellationToken).ConfigureAwait(false)
                    : null;

            if (task is null && batch is null)
            {
                return Results.NotFound(new { error = "Task not found" });
            }

            // Mirrors policy_tasks_update in RLS: the assignee can complete
            // their own task without holding tasks:complete.
            if (!await permissionChecker.HasPermissionAsync("tasks:complete", cancellationToken).ConfigureAwait(false))
            {
                var isAssignee = task is not null
                    && userId != Guid.Empty
                    && task.AssignedToUserId == userId;
                if (!isAssignee)
                {
                    return Results.Problem(
                        title: "Permission denied",
                        detail: "This action requires the tasks:complete permission, or being the task assignee.",
                        statusCode: StatusCodes.Status403Forbidden);
                }
            }

            var facilityId = task?.FacilityId ?? batch!.FacilityId;
            if (!await permissionChecker.HasFacilityAccessAsync(facilityId, cancellationToken).ConfigureAwait(false))
            {
                return PermissionAuthorizationExtensions.FacilityAccessDenied();
            }

            if (task?.Status == OperationalTaskStatus.Cancelled)
            {
                return Results.Problem(
                    title: "Task cancelled",
                    detail: "This task was cancelled and cannot be completed.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            // A double tap or a retry must not replay the batch transition.
            if (task?.Status == OperationalTaskStatus.Completed)
            {
                return Results.Ok(new { message = "Task already completed", completedAt = task.CompletedAt ?? completedAt });
            }

            if (task is not null)
            {
                task.Status = OperationalTaskStatus.Completed;
                task.CompletedAt = completedAt;
                task.CompletedByUserId = userId != Guid.Empty ? userId : null;
            }

            if (batch is not null && Stage(batch.Status) < Stage(BatchStatus.Completed))
            {
                var cat = task?.Category;

                if (cat == TaskCategory.Seeding || (!cat.HasValue && batch.Status == BatchStatus.Planned && batch.PlannedSoakAt.HasValue))
                {
                    if (Stage(batch.Status) < Stage(BatchStatus.Soaking))
                    {
                        batch.Status = BatchStatus.Soaking;
                        batch.ActualSoakAt = completedAt;
                    }
                }
                else if (cat == TaskCategory.Germination || (!cat.HasValue && (batch.Status == BatchStatus.Planned || batch.Status == BatchStatus.Soaking)))
                {
                    if (Stage(batch.Status) < Stage(BatchStatus.Germinating))
                    {
                        batch.Status = BatchStatus.Germinating;
                        batch.ActualSowAt = completedAt;
                        batch.TrayCountStarted ??= batch.TrayCountPlanned;
                    }
                }
                else if (cat == TaskCategory.LightCycle || (!cat.HasValue && batch.Status == BatchStatus.Germinating))
                {
                    if (Stage(batch.Status) < Stage(BatchStatus.Growing))
                    {
                        batch.Status = BatchStatus.Growing;
                        batch.ActualLightAt = completedAt;
                    }
                }
                else if (cat == TaskCategory.Harvest || (!cat.HasValue && (batch.Status == BatchStatus.Growing || batch.Status == BatchStatus.Harvesting)))
                {
                    if (request?.ActualYieldGrams is { } yieldGrams)
                    {
                        // A weighed harvest goes through the recorder so it gets a
                        // harvest log that packaged stock and traceability can use.
                        var waste = request.WasteGrams ?? 0m;
                        var remainingTrays = await HarvestRecorder.RemainingTraysAsync(db, batch, cancellationToken).ConfigureAwait(false);
                        await HarvestRecorder.RecordAsync(
                            db,
                            batch,
                            new HarvestEntry(
                                TraysHarvested: Math.Max(1, remainingTrays),
                                GrossYieldGrams: yieldGrams + waste,
                                CullWasteGrams: waste,
                                HarvestedAt: completedAt,
                                Notes: request.Notes),
                            userId != Guid.Empty ? userId : null,
                            closeBatch: true,
                            cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        batch.Status = BatchStatus.Completed;
                        batch.ActualHarvestAt = completedAt;
                        batch.CompletedAt = completedAt;
                        if (request?.WasteGrams is { } wasteGrams)
                        {
                            batch.WasteGrams = Math.Round(wasteGrams, 1);
                        }
                    }
                }
            }

            var batchId = batch?.Id;

            return await EndpointHelpers.SaveAsync(
                db,
                () =>
                {
                    realtime.Publish(tenant.FarmId.Value, "task.updated", new
                    {
                        taskId = id,
                        batchId,
                        completedAt,
                        status = "completed",
                    });
                    return Results.Ok(new { message = "Task completed successfully", completedAt });
                },
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("CompleteTask");

        group.MapPost("/{id:guid}/reschedule", async (
            Guid id,
            RescheduleTaskRequest request,
            ClaimsPrincipal user,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            [FromServices] IRealtimeEventService realtime,
            [FromServices] IPermissionChecker permissionChecker,
            CancellationToken cancellationToken) =>
        {
            if (request.NewDueDate == default)
            {
                return EndpointHelpers.Invalid(nameof(request.NewDueDate), "A new due date is required.");
            }

            var timeZone = await EndpointHelpers.FarmTimeZoneAsync(db, cancellationToken).ConfigureAwait(false);
            var newStart = request.NewScheduledStartAt ?? FarmClock.ToUtc(request.NewDueDate, DefaultTaskStart, timeZone);

            var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);

            if (task is not null)
            {
                if (task.Status is OperationalTaskStatus.Completed or OperationalTaskStatus.Cancelled)
                {
                    return Results.Problem(
                        title: "Task closed",
                        detail: $"This task is {PgEnum.Label(task.Status)} and cannot be rescheduled.",
                        statusCode: StatusCodes.Status409Conflict);
                }

                if (!await permissionChecker.HasFacilityAccessAsync(task.FacilityId, cancellationToken).ConfigureAwait(false))
                {
                    return PermissionAuthorizationExtensions.FacilityAccessDenied();
                }

                task.DueDate = request.NewDueDate;
                task.ScheduledStartAt = newStart;
            }
            else
            {
                var batch = await db.Batches.FirstOrDefaultAsync(b => b.Id == id, cancellationToken).ConfigureAwait(false);
                if (batch is null)
                {
                    return Results.NotFound(new { error = "Task not found" });
                }

                if (!await permissionChecker.HasFacilityAccessAsync(batch.FacilityId, cancellationToken).ConfigureAwait(false))
                {
                    return PermissionAuthorizationExtensions.FacilityAccessDenied();
                }

                // Moving one step moves every later step by the same amount, so
                // soak, sow, light and harvest stay in order.
                TimeSpan shift;
                switch (batch.Status)
                {
                    case BatchStatus.Planned:
                        shift = newStart - batch.PlannedSowAt;
                        batch.PlannedSoakAt += shift;
                        batch.PlannedSowAt += shift;
                        batch.PlannedLightAt += shift;
                        batch.PlannedHarvestAt += shift;
                        break;
                    case BatchStatus.Germinating when batch.PlannedLightAt.HasValue:
                        shift = newStart - batch.PlannedLightAt.Value;
                        batch.PlannedLightAt += shift;
                        batch.PlannedHarvestAt += shift;
                        break;
                    case BatchStatus.Growing:
                        batch.PlannedHarvestAt = newStart;
                        break;
                    default:
                        return Results.Problem(
                            title: "Cannot reschedule",
                            detail: $"A batch that is {PgEnum.Label(batch.Status)} has no step to reschedule.",
                            statusCode: StatusCodes.Status409Conflict);
                }
            }

            return await EndpointHelpers.SaveAsync(
                db,
                () =>
                {
                    realtime.Publish(tenant.FarmId.Value, "task.updated", new
                    {
                        taskId = id,
                        newDueDate = request.NewDueDate,
                        status = "rescheduled",
                    });
                    return Results.Ok(new { message = "Task rescheduled successfully", newDueDate = request.NewDueDate });
                },
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("RescheduleTask")
        .RequirePermission("tasks:edit");

        return app;
    }
}

public sealed record CreateTaskRequest
{
    public Guid FacilityId { get; init; }
    public Guid? BatchId { get; init; }
    public string? Category { get; init; }
    public string? Priority { get; init; }
    public string Title { get; init; } = string.Empty;
    public string? Description { get; init; }
    public DateOnly? DueDate { get; init; }
    public DateTimeOffset? ScheduledStartAt { get; init; }
    public DateTimeOffset? ScheduledEndAt { get; init; }
    public Guid? AssignedToUserId { get; init; }
}

public sealed record CompleteTaskRequest
{
    public DateTimeOffset? CompletedAt { get; init; }
    public decimal? ActualYieldGrams { get; init; }
    public decimal? WasteGrams { get; init; }
    public string? Notes { get; init; }
}

public sealed record RescheduleTaskRequest
{
    public DateOnly NewDueDate { get; init; }
    public DateTimeOffset? NewScheduledStartAt { get; init; }
}

public sealed record TaskResponse(
    Guid Id,
    Guid? BatchId,
    string? BatchNumber,
    string TaskNumber,
    string Name,
    string Category,
    string Priority,
    int Trays,
    string Crop,
    bool IsBlend,
    DateOnly DueDate,
    DateTimeOffset DueAt,
    string DateStr,
    string DateType,
    string PlantedDate,
    string HarvestDate,
    string? RackLocation,
    bool Completed,
    string? Description)
{
    public static TaskResponse From(TaskRecord record, string dateType, string cropName) => new(
        record.Id,
        record.BatchId,
        null,
        record.TaskNumber,
        record.Title,
        PgEnum.Label(record.Category),
        PgEnum.Label(record.Priority),
        0,
        cropName,
        false,
        record.DueDate,
        record.ScheduledStartAt ?? new DateTimeOffset(record.DueDate.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero),
        record.DueDate.ToString("ddd, MMM dd"),
        dateType,
        "-",
        "-",
        null,
        record.Status == OperationalTaskStatus.Completed,
        record.Description);
}

public sealed record SeedPrepResponse(
    string CropName,
    string Variety,
    bool IsBlend,
    int TraysNeeded,
    decimal SeedRateGrams,
    decimal TotalDrySeedGrams,
    string InventoryStatus,
    decimal StockOnHandKg,
    bool Prepped);
