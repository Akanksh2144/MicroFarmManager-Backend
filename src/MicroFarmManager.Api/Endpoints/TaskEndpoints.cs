using System.Security.Claims;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Daily operations checklist and task management for growers and farm technicians.
/// Fully aligned with the Supabase 'public.tasks' table and task enums.
/// </summary>
public static class TaskEndpoints
{
    public static IEndpointRouteBuilder MapTaskEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/tasks").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", async (
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            DateOnly? date,
            string? status,
            string? category,
            Guid? facilityId,
            bool? synthesizeFromBatches,
            CancellationToken cancellationToken) =>
        {
            var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
            if (facilityId is { } requestedFacility && !scope.Allows(requestedFacility))
            {
                return FacilityAccess.Denied();
            }

            var canViewAll = await permissions.HasAnyPermissionAsync(ViewPermissions, cancellationToken);
            if (!canViewAll && caller.UserId is null)
            {
                return Results.Problem(title: "Forbidden", detail: "Viewing tasks requires the tasks:view permission.", statusCode: StatusCodes.Status403Forbidden);
            }

            var today = await FarmCalendar.TodayAsync(db, facilityId, cancellationToken).ConfigureAwait(false);
            var targetDate = date ?? today;
            var horizon = TaskDateWindow.Horizon(targetDate);

            var query = db.Tasks.AsNoTracking();

            if (facilityId.HasValue)
            {
                query = query.Where(t => t.FacilityId == facilityId.Value);
            }
            else if (!scope.AllFacilities)
            {
                var allowed = scope.FacilityIds;
                query = query.Where(t => allowed.Contains(t.FacilityId));
            }

            if (!canViewAll)
            {
                var callerId = caller.UserId!.Value;
                query = query.Where(t => t.AssignedToUserId == callerId);
            }

            OperationalTaskStatus? statusFilter = null;
            if (!string.IsNullOrWhiteSpace(status))
            {
                if (!PgEnum.TryParse<OperationalTaskStatus>(status, out var parsedStatus))
                {
                    return EndpointHelpers.Invalid(
                        nameof(status),
                        $"Unknown status. Expected one of: {string.Join(", ", PgEnum.Labels<OperationalTaskStatus>())}.");
                }

                statusFilter = parsedStatus;
                query = query.Where(t => t.Status == parsedStatus);
            }

            TaskCategory? categoryFilter = null;
            if (!string.IsNullOrWhiteSpace(category))
            {
                if (!PgEnum.TryParse<TaskCategory>(category, out var parsedCategory))
                {
                    return EndpointHelpers.Invalid(
                        nameof(category),
                        $"Unknown category. Expected one of: {string.Join(", ", PgEnum.Labels<TaskCategory>())}.");
                }

                categoryFilter = parsedCategory;
                query = query.Where(t => t.Category == parsedCategory);
            }

            var storedTasks = await query
                .Where(t => (t.DueDate >= targetDate && t.DueDate <= horizon)
                    || (t.DueDate < targetDate && t.Status != OperationalTaskStatus.Completed && t.Status != OperationalTaskStatus.Cancelled))
                .OrderBy(t => t.DueDate)
                .ThenBy(t => t.ScheduledStartAt)
                .Take(200)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var taskItems = new List<TaskResponse>();

            foreach (var t in storedTasks)
            {
                taskItems.Add(TaskResponse.From(t, TaskDateWindow.Classify(t.DueDate, today), cropName: string.Empty));
            }

            // Synthesized batch steps are unassigned, so only callers who see every task get them.
            if (synthesizeFromBatches != false && canViewAll && statusFilter is null or OperationalTaskStatus.Pending)
            {
                var batchQuery = db.Batches.AsNoTracking()
                    .Where(b => b.Status != BatchStatus.Completed && b.Status != BatchStatus.Terminated);

                if (facilityId.HasValue)
                {
                    batchQuery = batchQuery.Where(b => b.FacilityId == facilityId.Value);
                }
                else if (!scope.AllFacilities)
                {
                    var allowed = scope.FacilityIds;
                    batchQuery = batchQuery.Where(b => allowed.Contains(b.FacilityId));
                }

                var activeBatches = await batchQuery
                    .Take(200)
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
                    if (b.Status == BatchStatus.Planned && b.PlannedSoakAt.HasValue && !b.ActualSoakAt.HasValue)
                    {
                        var soakDate = DateOnly.FromDateTime(b.PlannedSoakAt.Value.UtcDateTime);
                        if (soakDate <= horizon && !existingBatchCategories.Contains((b.Id, TaskCategory.Seeding)))
                        {
                            var dateType = TaskDateWindow.Classify(soakDate, today);
                            taskItems.Add(new TaskResponse(
                                Id: b.Id,
                                BatchId: b.Id,
                                BatchNumber: b.BatchNumber,
                                TaskNumber: $"tsk-{soakDate:yyyyMMdd}-{EndpointHelpers.ToCode(EndpointHelpers.Tail(b.BatchNumber, 4))}",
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
                                Completed: false,
                                Description: b.Notes));
                        }
                    }

                    // 2. Sow / Plant task
                    if (!b.ActualSowAt.HasValue
                        && (b.Status == BatchStatus.Soaking || (b.Status == BatchStatus.Planned && !b.PlannedSoakAt.HasValue)))
                    {
                        var sowDate = DateOnly.FromDateTime(b.PlannedSowAt.UtcDateTime);
                        if (sowDate <= horizon && !existingBatchCategories.Contains((b.Id, TaskCategory.Germination)))
                        {
                            var dateType = TaskDateWindow.Classify(sowDate, today);
                            taskItems.Add(new TaskResponse(
                                Id: b.Id,
                                BatchId: b.Id,
                                BatchNumber: b.BatchNumber,
                                TaskNumber: $"tsk-{sowDate:yyyyMMdd}-{EndpointHelpers.ToCode(EndpointHelpers.Tail(b.BatchNumber, 4))}",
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
                                Completed: false,
                                Description: b.Notes));
                        }
                    }

                    // 3. Move to light task
                    if (b.PlannedLightAt.HasValue && !b.ActualLightAt.HasValue && b.Status == BatchStatus.Germinating)
                    {
                        var lightDate = DateOnly.FromDateTime(b.PlannedLightAt.Value.UtcDateTime);
                        if (lightDate <= horizon && !existingBatchCategories.Contains((b.Id, TaskCategory.LightCycle)))
                        {
                            var dateType = TaskDateWindow.Classify(lightDate, today);
                            taskItems.Add(new TaskResponse(
                                Id: b.Id,
                                BatchId: b.Id,
                                BatchNumber: b.BatchNumber,
                                TaskNumber: $"tsk-{lightDate:yyyyMMdd}-{EndpointHelpers.ToCode(EndpointHelpers.Tail(b.BatchNumber, 4))}",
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
                                Completed: false,
                                Description: b.Notes));
                        }
                    }

                    // 4. Harvest task
                    if (!b.ActualHarvestAt.HasValue && b.Status is BatchStatus.Growing or BatchStatus.Harvesting)
                    {
                        var harvestDate = DateOnly.FromDateTime(b.PlannedHarvestAt.UtcDateTime);
                        if (harvestDate <= horizon && !existingBatchCategories.Contains((b.Id, TaskCategory.Harvest)))
                        {
                            var dateType = TaskDateWindow.Classify(harvestDate, today);
                            taskItems.Add(new TaskResponse(
                                Id: b.Id,
                                BatchId: b.Id,
                                BatchNumber: b.BatchNumber,
                                TaskNumber: $"tsk-{harvestDate:yyyyMMdd}-{EndpointHelpers.ToCode(EndpointHelpers.Tail(b.BatchNumber, 4))}",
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
                                Completed: false,
                                Description: b.Notes));
                        }
                    }
                }
            }

            var categoryLabel = categoryFilter is { } filter ? PgEnum.Label(filter) : null;
            var ordered = taskItems
                .Where(t => categoryLabel is null || t.Category == categoryLabel)
                .OrderBy(t => t.DateType switch { "overdue" => 0, "today" => 1, _ => 2 })
                .ThenBy(t => t.DueAt)
                .ToList();

            return Results.Ok(ordered);
        })
        .WithName("ListTasks");

        group.MapGet("/seed-prep", async (
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            int? daysAhead,
            Guid? facilityId,
            CancellationToken cancellationToken) =>
        {
            var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
            if (facilityId is { } requestedFacility && !scope.Allows(requestedFacility))
            {
                return FacilityAccess.Denied();
            }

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
            else if (!scope.AllFacilities)
            {
                var allowed = scope.FacilityIds;
                query = query.Where(b => allowed.Contains(b.FacilityId));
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

            var seedStockGrams = (await (
                    from balance in db.InventoryBalances.AsNoTracking()
                    join lot in db.SeedLots.AsNoTracking() on balance.SeedLotId equals lot.Id
                    where varietyIds.Contains(lot.CropVarietyId) && lot.Status == SeedLotStatus.Active
                    select new { lot.CropVarietyId, balance.QuantityOnHand, balance.QuantityReserved, balance.BaseUnit })
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false))
                .GroupBy(s => s.CropVarietyId)
                .ToDictionary(
                    g => g.Key,
                    g => g.Sum(s => (s.QuantityOnHand - s.QuantityReserved) * (s.BaseUnit == "kg" ? 1000m : 1m)));

            var grouped = upcomingBatches
                .GroupBy(b => (b.CropVarietyId, b.RecipeName, b.SeedDensityGrams))
                .Select(g =>
                {
                    var varietyName = g.Key.CropVarietyId.HasValue && varietyMap.TryGetValue(g.Key.CropVarietyId.Value, out var vName)
                        ? vName
                        : g.Key.RecipeName;

                    var totalTrays = g.Sum(b => b.TrayCountPlanned);
                    var totalDrySeedGrams = totalTrays * g.Key.SeedDensityGrams;
                    decimal? stockGrams = g.Key.CropVarietyId is { } varietyId && seedStockGrams.TryGetValue(varietyId, out var grams)
                        ? grams
                        : null;

                    return new SeedPrepResponse(
                        CropName: varietyName,
                        Variety: varietyName,
                        IsBlend: g.Any(b => b.ProductionType == BatchProductionType.PreHarvestBlend),
                        TraysNeeded: totalTrays,
                        SeedRateGrams: g.Key.SeedDensityGrams,
                        TotalDrySeedGrams: Math.Round(totalDrySeedGrams, 1),
                        InventoryStatus: stockGrams switch
                        {
                            null => "Not tracked",
                            <= 0m => "Out of Stock",
                            var s when s < totalDrySeedGrams => "Low Stock",
                            _ => "In Stock",
                        },
                        StockOnHandKg: stockGrams is { } onHand ? Math.Round(onHand / 1000m, 3) : null,
                        Prepped: false);
                })
                .OrderBy(s => s.CropName)
                .ToList();

            return Results.Ok(grouped);
        })
        .WithName("GetSeedPrep")
        .RequirePermission("tasks:view", "production:batch_view");

        group.MapPost("/", async (
            CreateTaskRequest request,
            ClaimsPrincipal user,
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.Title))
            {
                return EndpointHelpers.Invalid(nameof(request.Title), "Task title is required.");
            }

            var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
            var (facilityId, facilityError) = await DefaultFacility
                .ResolveAsync(db, scope, request.FacilityId, nameof(request.FacilityId), cancellationToken)
                .ConfigureAwait(false);
            if (facilityError is not null)
            {
                return facilityError;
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

            if (request.BatchId is { } batchId
                && !await db.Batches.AnyAsync(b => b.Id == batchId && b.FacilityId == facilityId, cancellationToken).ConfigureAwait(false))
            {
                return EndpointHelpers.Invalid(nameof(request.BatchId), "Batch not found in this facility.");
            }

            if (request.AssignedToUserId is { } assigneeId
                && !await FacilityAccess.IsActiveMemberAsync(dataSource, assigneeId, tenant.FarmId.Value, cancellationToken).ConfigureAwait(false))
            {
                return EndpointHelpers.Invalid(nameof(request.AssignedToUserId), "The assignee is not an active member of this farm.");
            }

            if (request.ScheduledEndAt is { } end && (request.ScheduledStartAt ?? request.DueAt) is { } start && end < start)
            {
                return EndpointHelpers.Invalid(nameof(request.ScheduledEndAt), "Scheduled end cannot be before the start.");
            }

            var dueAt = request.ScheduledStartAt ?? request.DueAt;
            DateOnly dueDate;
            if (request.DueDate is { } requestedDate)
            {
                dueDate = requestedDate;
            }
            else if (dueAt is { } at)
            {
                dueDate = FarmCalendar.Today(await FacilityTimeZoneAsync(db, facilityId, cancellationToken).ConfigureAwait(false), at);
            }
            else
            {
                dueDate = await FarmCalendar.TodayAsync(db, facilityId, cancellationToken).ConfigureAwait(false);
            }

            var scheduledStart = dueAt ?? new DateTimeOffset(dueDate.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero);
            var taskNumber = $"tsk-{dueDate:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..6]}";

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

            var today = await FarmCalendar.TodayAsync(db, facilityId, cancellationToken).ConfigureAwait(false);
            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Created($"/api/v1/tasks/{task.Id}", TaskResponse.From(task, TaskDateWindow.Classify(dueDate, today), cropName: string.Empty)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("CreateTask")
        .RequirePermission("tasks:create")
        .WithIdempotency();

        group.MapPost("/{id:guid}/complete", async (
            Guid id,
            CompleteTaskRequest? request,
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            var organizationId = tenant.FarmId.Value;
            var now = DateTimeOffset.UtcNow;
            var completedAt = request?.CompletedAt is { } requested && requested < now ? requested : now;

            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            await db.Database.ExecuteSqlInterpolatedAsync(
                $"select 1 from public.tasks where id = {id} and organization_id = {organizationId} for update",
                cancellationToken).ConfigureAwait(false);
            var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);
            var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
            if (task is not null && !scope.Allows(task.FacilityId))
            {
                return Results.NotFound();
            }

            var mayComplete = await permissions.HasAnyPermissionAsync(CompletePermissions, cancellationToken)
                || (task is not null && caller.UserId.HasValue && task.AssignedToUserId == caller.UserId);
            if (!mayComplete)
            {
                return Results.Problem(
                    title: "Forbidden",
                    detail: $"Completing this task requires being its assignee or one of these permissions: {string.Join(", ", CompletePermissions)}.",
                    statusCode: StatusCodes.Status403Forbidden);
            }

            Guid? batchId;
            if (task is not null)
            {
                if (task.Status is OperationalTaskStatus.Completed or OperationalTaskStatus.Cancelled)
                {
                    return TaskConflict($"Task is already {PgEnum.Label(task.Status)}.");
                }

                var incompleteSteps = await db.Database
                    .SqlQuery<int>($"select count(*)::int as \"Value\" from public.task_checklists where task_id = {id} and organization_id = {organizationId} and is_mandatory and not is_completed")
                    .SingleAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (incompleteSteps > 0)
                {
                    return TaskConflict("Mandatory checklist steps are incomplete.");
                }

                task.Status = OperationalTaskStatus.Completed;
                task.StartedAt ??= completedAt;
                task.CompletedAt = completedAt;
                task.CompletedByUserId = caller.UserId;
                batchId = task.BatchId;
            }
            else
            {
                // Synthesized batch tasks use the batch id as the task id.
                batchId = id;
            }

            if (batchId.HasValue)
            {
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"select 1 from public.batches where id = {batchId.Value} and organization_id = {organizationId} for update",
                    cancellationToken).ConfigureAwait(false);
                var batch = await db.Batches.FirstOrDefaultAsync(b => b.Id == batchId.Value, cancellationToken).ConfigureAwait(false);

                if (task is null && batch is not null && !scope.Allows(batch.FacilityId))
                {
                    return Results.NotFound();
                }

                if (batch is null)
                {
                    if (task is null)
                    {
                        return Results.NotFound();
                    }
                }
                else if (batch.Status is BatchStatus.Completed or BatchStatus.Terminated)
                {
                    if (task is null)
                    {
                        return TaskConflict($"Batch is already {PgEnum.Label(batch.Status)}.");
                    }
                }
                else
                {
                    var step = task is null ? NextBatchStep(batch) : task.Category;
                    switch (step)
                    {
                        case TaskCategory.Seeding when batch.Status == BatchStatus.Planned:
                            batch.Status = BatchStatus.Soaking;
                            batch.ActualSoakAt = completedAt;
                            break;
                        case TaskCategory.Germination when batch.Status is BatchStatus.Planned or BatchStatus.Soaking:
                            batch.Status = BatchStatus.Germinating;
                            batch.ActualSowAt = completedAt;
                            batch.TrayCountStarted ??= batch.TrayCountPlanned;
                            break;
                        case TaskCategory.LightCycle when batch.Status == BatchStatus.Germinating:
                            batch.Status = BatchStatus.Growing;
                            batch.ActualLightAt = completedAt;
                            break;
                        case TaskCategory.Harvest when batch.Status is BatchStatus.Growing or BatchStatus.Harvesting:
                            var harvested = await db.HarvestLogs
                                .AnyAsync(h => h.BatchId == batch.Id, cancellationToken)
                                .ConfigureAwait(false);
                            if (!harvested)
                            {
                                return TaskConflict("Log the harvest (POST /api/v1/harvest/log) before completing the harvest task.");
                            }

                            batch.Status = BatchStatus.Completed;
                            batch.ActualHarvestAt ??= completedAt;
                            batch.CompletedAt = completedAt;
                            if (request?.WasteGrams is { } waste)
                            {
                                if (waste < 0)
                                {
                                    return EndpointHelpers.Invalid(nameof(request.WasteGrams), "Waste cannot be negative.");
                                }

                                batch.WasteGrams = Math.Round(waste, 1);
                            }
                            break;
                        default:
                            if (task is null)
                            {
                                return TaskConflict($"Batch has no pending step in status {PgEnum.Label(batch.Status)}.");
                            }
                            break;
                    }
                }
            }

            var saved = await EndpointHelpers.SaveAsync(db, () => Results.Ok(), cancellationToken).ConfigureAwait(false);
            if (saved is not Ok)
            {
                return saved;
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            realtime.Publish(organizationId, "task.updated", new
            {
                taskId = id,
                batchId,
                completedAt,
                status = "completed",
            });
            return Results.Ok(new { message = "Task completed successfully", completedAt });
        })
        .WithName("CompleteTask")
        .WithIdempotency();

        group.MapPost("/{id:guid}/reschedule", async (
            Guid id,
            RescheduleTaskRequest request,
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            var newStart = request.NewScheduledStartAt
                ?? new DateTimeOffset(request.NewDueDate.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero);
            var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);

            var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);
            if (task is not null)
            {
                if (!scope.Allows(task.FacilityId))
                {
                    return Results.NotFound();
                }

                if (task.Status is OperationalTaskStatus.Completed or OperationalTaskStatus.Cancelled)
                {
                    return TaskConflict($"A {PgEnum.Label(task.Status)} task cannot be rescheduled.");
                }

                task.DueDate = request.NewDueDate;
                task.ScheduledStartAt = newStart;
            }
            else
            {
                var batch = await db.Batches.FirstOrDefaultAsync(b => b.Id == id, cancellationToken).ConfigureAwait(false);
                if (batch is null || !scope.Allows(batch.FacilityId))
                {
                    return Results.NotFound();
                }

                // Moving the next step moves every later planned step by the same amount.
                DateTimeOffset? current = NextBatchStep(batch) switch
                {
                    TaskCategory.Seeding => batch.PlannedSoakAt,
                    TaskCategory.Germination => batch.PlannedSowAt,
                    TaskCategory.LightCycle => batch.PlannedLightAt,
                    TaskCategory.Harvest => batch.PlannedHarvestAt,
                    _ => null,
                };

                if (current is null)
                {
                    return TaskConflict($"Batch has no pending step to reschedule in status {PgEnum.Label(batch.Status)}.");
                }

                var shift = newStart - current.Value;
                var step = NextBatchStep(batch);
                if (step == TaskCategory.Seeding && batch.PlannedSoakAt.HasValue) batch.PlannedSoakAt += shift;
                if (step is TaskCategory.Seeding or TaskCategory.Germination) batch.PlannedSowAt += shift;
                if ((step is TaskCategory.Seeding or TaskCategory.Germination or TaskCategory.LightCycle) && batch.PlannedLightAt.HasValue) batch.PlannedLightAt += shift;
                batch.PlannedHarvestAt += shift;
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
        .RequirePermission("tasks:edit", "production:batch_edit")
        .WithIdempotency();

        group.MapPost("/{id:guid}/reopen", async (
            Guid id,
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            var organizationId = tenant.FarmId.Value;
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            await db.Database.ExecuteSqlInterpolatedAsync(
                $"select 1 from public.tasks where id = {id} and organization_id = {organizationId} for update",
                cancellationToken).ConfigureAwait(false);
            var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);

            if (task is null)
            {
                return await db.Batches.AnyAsync(b => b.Id == id, cancellationToken).ConfigureAwait(false)
                    ? TaskConflict("Batch steps are not stored tasks and cannot be reopened; correct the batch instead.")
                    : Results.NotFound();
            }

            var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
            if (!scope.Allows(task.FacilityId))
            {
                return Results.NotFound();
            }

            var mayReopen = await permissions.HasAnyPermissionAsync(["tasks:edit"], cancellationToken)
                || (caller.UserId.HasValue && task.AssignedToUserId == caller.UserId);
            if (!mayReopen)
            {
                return Results.Problem(
                    title: "Forbidden",
                    detail: "Reopening this task requires being its assignee or the tasks:edit permission.",
                    statusCode: StatusCodes.Status403Forbidden);
            }

            if (task.Status != OperationalTaskStatus.Completed)
            {
                return TaskConflict($"Only completed tasks can be reopened; this task is {PgEnum.Label(task.Status)}.");
            }

            if (task.BatchId.HasValue && BatchAdvancingCategories.Contains(task.Category))
            {
                return TaskConflict("Completing this task advanced its batch, so it cannot be reopened.");
            }

            var now = DateTimeOffset.UtcNow;
            task.Status = task.AssignedToUserId.HasValue ? OperationalTaskStatus.Assigned : OperationalTaskStatus.Pending;
            task.AssignedAt = task.AssignedToUserId.HasValue ? task.AssignedAt ?? now : task.AssignedAt;
            task.CompletedAt = null;
            task.CompletedByUserId = null;
            task.UpdatedByUserId = caller.UserId;

            var saved = await EndpointHelpers.SaveAsync(db, () => Results.Ok(), cancellationToken).ConfigureAwait(false);
            if (saved is not Ok)
            {
                return saved;
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            var today = await FarmCalendar.TodayAsync(db, task.FacilityId, cancellationToken).ConfigureAwait(false);
            realtime.Publish(organizationId, "task.updated", new
            {
                taskId = id,
                batchId = task.BatchId,
                status = PgEnum.Label(task.Status),
            });
            return Results.Ok(TaskResponse.From(task, TaskDateWindow.Classify(task.DueDate, today), cropName: string.Empty));
        })
        .WithName("ReopenTask")
        .WithIdempotency();

        group.MapPost("/{id:guid}/assign", async (
            Guid id,
            AssignTaskRequest request,
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            var organizationId = tenant.FarmId.Value;
            if (request.AssignedToUserId is { } assigneeId
                && !await FacilityAccess.IsActiveMemberAsync(dataSource, assigneeId, organizationId, cancellationToken).ConfigureAwait(false))
            {
                return EndpointHelpers.Invalid(nameof(request.AssignedToUserId), "The assignee is not an active member of this farm.");
            }

            var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            await db.Database.ExecuteSqlInterpolatedAsync(
                $"select 1 from public.tasks where id = {id} and organization_id = {organizationId} for update",
                cancellationToken).ConfigureAwait(false);
            var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);

            if (task is null)
            {
                // Synthesized batch steps use the batch id; assigning one stores it as a real task.
                var batch = await db.Batches.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id, cancellationToken).ConfigureAwait(false);
                if (batch is null || !scope.Allows(batch.FacilityId))
                {
                    return Results.NotFound();
                }

                task = MaterializeBatchStep(batch);
                if (task is null)
                {
                    return TaskConflict($"Batch has no pending step to assign in status {PgEnum.Label(batch.Status)}.");
                }

                var alreadyStored = await db.Tasks.AnyAsync(
                    t => t.BatchId == batch.Id && t.Category == task.Category
                        && t.Status != OperationalTaskStatus.Completed && t.Status != OperationalTaskStatus.Cancelled,
                    cancellationToken).ConfigureAwait(false);
                if (alreadyStored)
                {
                    return TaskConflict("This batch step is already a stored task; reload and assign that task.");
                }

                task.OrganizationId = organizationId;
                db.Tasks.Add(task);
            }
            else if (!scope.Allows(task.FacilityId))
            {
                return Results.NotFound();
            }

            if (task.Status is OperationalTaskStatus.Completed or OperationalTaskStatus.Cancelled)
            {
                return TaskConflict($"A {PgEnum.Label(task.Status)} task cannot be reassigned.");
            }

            task.AssignedToUserId = request.AssignedToUserId;
            task.AssignedAt = request.AssignedToUserId.HasValue ? DateTimeOffset.UtcNow : null;
            if (task.Status is OperationalTaskStatus.Pending or OperationalTaskStatus.Assigned)
            {
                task.Status = request.AssignedToUserId.HasValue ? OperationalTaskStatus.Assigned : OperationalTaskStatus.Pending;
            }

            task.UpdatedByUserId = caller.UserId;

            var saved = await EndpointHelpers.SaveAsync(db, () => Results.Ok(), cancellationToken).ConfigureAwait(false);
            if (saved is not Ok)
            {
                return saved;
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            var today = await FarmCalendar.TodayAsync(db, task.FacilityId, cancellationToken).ConfigureAwait(false);
            realtime.Publish(organizationId, "task.updated", new
            {
                taskId = task.Id,
                batchId = task.BatchId,
                assignedToUserId = task.AssignedToUserId,
                status = PgEnum.Label(task.Status),
            });
            return Results.Ok(TaskResponse.From(task, TaskDateWindow.Classify(task.DueDate, today), cropName: string.Empty));
        })
        .WithName("AssignTask")
        .RequirePermission("tasks:edit")
        .WithIdempotency();

        return app;
    }

    private static TaskRecord? MaterializeBatchStep(BatchRecord batch)
    {
        var step = NextBatchStep(batch);
        (string Title, TaskPriority Priority, DateTimeOffset? At) plan = step switch
        {
            TaskCategory.Seeding => ("Pre-soak seed", TaskPriority.Medium, batch.PlannedSoakAt),
            TaskCategory.Germination => ("Plant and humidity dome", TaskPriority.High, batch.PlannedSowAt),
            TaskCategory.LightCycle => ("Under lights", TaskPriority.Medium, batch.PlannedLightAt),
            TaskCategory.Harvest => ("Harvest", TaskPriority.High, batch.PlannedHarvestAt),
            _ => (string.Empty, TaskPriority.Medium, null),
        };

        if (step is not { } category || plan.At is not { } at)
        {
            return null;
        }

        var dueDate = DateOnly.FromDateTime(at.UtcDateTime);
        return new TaskRecord
        {
            Id = Guid.NewGuid(),
            FacilityId = batch.FacilityId,
            BatchId = batch.Id,
            TaskNumber = $"tsk-{dueDate:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..6]}",
            Category = category,
            Priority = plan.Priority,
            Status = OperationalTaskStatus.Pending,
            Title = plan.Title,
            Description = batch.Notes,
            DueDate = dueDate,
            ScheduledStartAt = at,
        };
    }

    private static readonly string[] ViewPermissions = ["tasks:view"];

    private static readonly TaskCategory[] BatchAdvancingCategories =
        [TaskCategory.Seeding, TaskCategory.Germination, TaskCategory.LightCycle, TaskCategory.Harvest];

    private static async Task<string?> FacilityTimeZoneAsync(MicroFarmDbContext db, Guid facilityId, CancellationToken cancellationToken) =>
        await db.Facilities.AsNoTracking()
            .Where(f => f.Id == facilityId)
            .Select(f => f.Timezone)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false)
        ?? await db.Organizations.AsNoTracking()
            .Select(o => o.Timezone)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

    private static readonly string[] CompletePermissions = ["tasks:complete", "production:batch_edit", "production:yield_record"];

    private static IResult TaskConflict(string detail) =>
        Results.Problem(title: "Conflict", detail: detail, statusCode: StatusCodes.Status409Conflict);

    private static TaskCategory? NextBatchStep(BatchRecord batch) => batch.Status switch
    {
        BatchStatus.Planned when batch.PlannedSoakAt.HasValue && !batch.ActualSoakAt.HasValue => TaskCategory.Seeding,
        BatchStatus.Planned or BatchStatus.Soaking => TaskCategory.Germination,
        BatchStatus.Germinating => TaskCategory.LightCycle,
        BatchStatus.Growing or BatchStatus.Harvesting => TaskCategory.Harvest,
        _ => null,
    };
}

/// <summary>
/// The task list covers the target date plus the next <see cref="UpcomingDays"/>
/// days, and every still-open task that is already overdue.
/// </summary>
public static class TaskDateWindow
{
    public const int UpcomingDays = 7;

    public static DateOnly Horizon(DateOnly targetDate) => targetDate.AddDays(UpcomingDays);

    public static bool InWindow(DateOnly dueDate, DateOnly targetDate, bool isOpen) =>
        (dueDate >= targetDate && dueDate <= Horizon(targetDate)) || (isOpen && dueDate < targetDate);

    public static string Classify(DateOnly dueDate, DateOnly today) =>
        dueDate < today ? "overdue" : dueDate == today ? "today" : "upcoming";
}

public sealed record CreateTaskRequest
{
    public Guid? FacilityId { get; init; }
    public DateTimeOffset? DueAt { get; init; }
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

public sealed record AssignTaskRequest
{
    public Guid? AssignedToUserId { get; init; }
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
    string? Description,
    Guid? AssignedToUserId = null,
    string Status = "pending")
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
        record.Description,
        record.AssignedToUserId,
        PgEnum.Label(record.Status));
}

public sealed record SeedPrepResponse(
    string CropName,
    string Variety,
    bool IsBlend,
    int TraysNeeded,
    decimal SeedRateGrams,
    decimal TotalDrySeedGrams,
    string InventoryStatus,
    decimal? StockOnHandKg,
    bool Prepped);
