using System.Globalization;
using System.Linq.Expressions;
using System.Security.Claims;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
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
            await TaskRecurrenceMaterializer
                .EnsureHorizonAsync(db, facilityId, scope, today, cancellationToken)
                .ConfigureAwait(false);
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

            var batchColumns = TaskBatchInfo.Columns(db);
            var storedRows = await query
                .Where(t => (t.DueDate >= targetDate && t.DueDate <= horizon)
                    || (t.DueDate < targetDate && t.Status != OperationalTaskStatus.Completed && t.Status != OperationalTaskStatus.Cancelled))
                .OrderBy(t => t.DueDate)
                .ThenBy(t => t.ScheduledStartAt)
                .Take(MaxListRows + 1)
                .Select(t => new
                {
                    Task = t,
                    Batch = db.Batches.Where(b => b.Id == t.BatchId).Select(batchColumns).FirstOrDefault(),
                })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            storedRows = EndpointPaging.Truncate(http, storedRows, MaxListRows);
            var storedTasks = storedRows.Select(r => r.Task).ToList();
            var zones = await FarmTimeZones.LoadAsync(db, cancellationToken).ConfigureAwait(false);

            var taskItems = new List<TaskResponse>();
            foreach (var row in storedRows)
            {
                var batch = row.Batch is { } batchRow ? TaskBatchInfo.From(batchRow, zones) : null;
                taskItems.Add(TaskResponse.From(row.Task, TaskDateWindow.Classify(row.Task.DueDate, today), batch));
            }

            // Synthesized batch steps are unassigned, so only callers who see every task get them.
            if (synthesizeFromBatches != false && canViewAll && statusFilter is null or OperationalTaskStatus.Pending
                && (categoryFilter is not { } onlyCategory || BatchAdvancingCategories.Contains(onlyCategory)))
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

                // Superset of the horizon in any zone; each step is checked against the farm-local horizon below.
                var cutoff = new DateTimeOffset(horizon.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                var activeBatches = await batchQuery
                    .Select(b => new
                    {
                        Batch = b,
                        NextAt = b.Status == BatchStatus.Planned ? b.PlannedSoakAt ?? (DateTimeOffset?)b.PlannedSowAt
                            : b.Status == BatchStatus.Soaking ? (DateTimeOffset?)b.PlannedSowAt
                            : b.Status == BatchStatus.Germinating ? b.PlannedLightAt
                            : (DateTimeOffset?)b.PlannedHarvestAt,
                    })
                    .Where(x => x.NextAt != null && x.NextAt < cutoff)
                    .OrderBy(x => x.NextAt)
                    .Take(MaxListRows + 1)
                    .Select(x => new
                    {
                        x.Batch.Id,
                        x.Batch.OrganizationId,
                        x.Batch.FacilityId,
                        x.Batch.BatchNumber,
                        x.Batch.Status,
                        x.Batch.GrowStageIndex,
                        x.Batch.RecipeName,
                        x.Batch.ProductionType,
                        x.Batch.TrayCountPlanned,
                        x.Batch.TrayCountStarted,
                        x.Batch.Notes,
                        x.Batch.PlannedSoakAt,
                        x.Batch.PlannedSowAt,
                        x.Batch.PlannedLightAt,
                        x.Batch.PlannedHarvestAt,
                        x.Batch.ActualSoakAt,
                        x.Batch.ActualSowAt,
                        x.Batch.ActualLightAt,
                        x.Batch.ActualHarvestAt,
                        StageCount = db.BatchGrowStages.Count(stage => stage.BatchId == x.Batch.Id),
                        CurrentName = db.BatchGrowStages
                            .Where(stage => stage.BatchId == x.Batch.Id && stage.Position == x.Batch.GrowStageIndex + 1)
                            .Select(stage => stage.Name)
                            .FirstOrDefault(),
                        CurrentUnit = db.BatchGrowStages
                            .Where(stage => stage.BatchId == x.Batch.Id && stage.Position == x.Batch.GrowStageIndex + 1)
                            .Select(stage => stage.Unit)
                            .FirstOrDefault(),
                        LaterHours = db.BatchGrowStages
                            .Where(stage => stage.BatchId == x.Batch.Id && stage.Position > x.Batch.GrowStageIndex + 1 && stage.Unit == "hours")
                            .Sum(stage => (decimal?)stage.Amount) ?? 0m,
                        LaterDays = db.BatchGrowStages
                            .Where(stage => stage.BatchId == x.Batch.Id && stage.Position > x.Batch.GrowStageIndex + 1 && stage.Unit != "hours")
                            .Sum(stage => (decimal?)(stage.Unit == "weeks" ? stage.Amount * 7m : stage.Unit == "months" ? stage.Amount * 30m : stage.Amount)) ?? 0m,
                        Crop = db.CropVarieties.Where(v => v.Id == x.Batch.CropVarietyId)
                            .Join(db.Crops, v => v.CropId, c => c.Id, (v, c) => c.Name)
                            .FirstOrDefault(),
                        Variety = db.CropVarieties.Where(v => v.Id == x.Batch.CropVarietyId).Select(v => v.Name).FirstOrDefault(),
                        TraysHarvested = x.Batch.Status == BatchStatus.Harvesting
                            ? db.HarvestLogs.Where(h => h.BatchId == x.Batch.Id).Sum(h => h.TraysHarvested)
                            : 0,
                    })
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                activeBatches = EndpointPaging.Truncate(http, activeBatches, MaxListRows);

                // Check which batch tasks already have persistent records
                var existingBatchCategories = storedTasks
                    .Where(t => t.BatchId.HasValue)
                    .Select(t => (t.BatchId!.Value, t.Category))
                    .ToHashSet();

                foreach (var b in activeBatches)
                {
                    var cropName = b.Crop is { } crop ? CropLabel.For(crop, b.Variety) : b.RecipeName;

                    var isBlend = b.ProductionType == BatchProductionType.PreHarvestBlend;
                    var zone = zones.For(b.FacilityId);
                    var plantedDateStr = b.ActualSowAt.HasValue
                        ? FarmClock.DateInZone(b.ActualSowAt.Value, zone).ToString("MMM d", CultureInfo.InvariantCulture)
                        : (b.PlannedSowAt != default ? FarmClock.DateInZone(b.PlannedSowAt, zone).ToString("MMM d", CultureInfo.InvariantCulture) : "-");
                    var harvestDateStr = FarmClock.DateInZone(b.PlannedHarvestAt, zone).ToString("MMM d", CultureInfo.InvariantCulture);

                    if (b.StageCount > 0)
                    {
                        if (b.GrowStageIndex >= 0 && b.GrowStageIndex < b.StageCount && b.CurrentName is not null)
                        {
                            var dueAt = b.PlannedHarvestAt
                                - TimeSpan.FromHours((double)b.LaterHours)
                                - TimeSpan.FromDays((double)b.LaterDays);
                            var dueDate = FarmClock.DateInZone(dueAt, zone);
                            var stageCategory = string.Equals(b.CurrentUnit, "hours", StringComparison.OrdinalIgnoreCase)
                                ? "seeding"
                                : b.GrowStageIndex == 0 ? "germination" : "light_cycle";
                            var alreadyStored = PgEnum.TryParse<TaskCategory>(stageCategory, out var categoryEnum)
                                && existingBatchCategories.Contains((b.Id, categoryEnum));
                            if (dueDate <= horizon && !alreadyStored)
                            {
                                taskItems.Add(new TaskResponse(
                                    Id: b.Id,
                                    BatchId: b.Id,
                                    BatchNumber: b.BatchNumber,
                                    TaskNumber: $"tsk-{dueDate:yyyyMMdd}-{EndpointHelpers.ToCode(EndpointHelpers.Tail(b.BatchNumber, 4))}",
                                    Name: b.CurrentName,
                                    Category: stageCategory,
                                    Priority: b.GrowStageIndex == b.StageCount - 1 ? "high" : "medium",
                                    Trays: b.TrayCountStarted ?? b.TrayCountPlanned,
                                    Crop: cropName,
                                    IsBlend: isBlend,
                                    DueDate: dueDate,
                                    DueAt: dueAt,
                                    DateStr: dueDate.ToString("ddd, MMM d", CultureInfo.InvariantCulture),
                                    DateType: TaskDateWindow.Classify(dueDate, today),
                                    PlantedDate: plantedDateStr,
                                    HarvestDate: harvestDateStr,
                                    RackLocation: stageCategory == "seeding" ? "Soak Area" : stageCategory == "germination" ? "Germination Stack" : "Light Rack",
                                    Completed: false,
                                    Description: b.Notes));
                            }
                        }

                        continue;
                    }

                    // 1. Soak task (if recipe requires soaking)
                    if (b.Status == BatchStatus.Planned && b.PlannedSoakAt.HasValue && !b.ActualSoakAt.HasValue)
                    {
                        var soakDate = FarmClock.DateInZone(b.PlannedSoakAt.Value, zone);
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
                                DateStr: soakDate.ToString("ddd, MMM d", CultureInfo.InvariantCulture),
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
                        var sowDate = FarmClock.DateInZone(b.PlannedSowAt, zone);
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
                                DateStr: sowDate.ToString("ddd, MMM d", CultureInfo.InvariantCulture),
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
                        var lightDate = FarmClock.DateInZone(b.PlannedLightAt.Value, zone);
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
                                DateStr: lightDate.ToString("ddd, MMM d", CultureInfo.InvariantCulture),
                                DateType: dateType,
                                PlantedDate: plantedDateStr,
                                HarvestDate: harvestDateStr,
                                RackLocation: "Light Rack",
                                Completed: false,
                                Description: b.Notes));
                        }
                    }

                    // 4. Harvest task, kept until the last tray is harvested
                    if (b.Status == BatchStatus.Harvesting || (b.Status == BatchStatus.Growing && !b.ActualHarvestAt.HasValue))
                    {
                        var trays = b.TrayCountStarted ?? b.TrayCountPlanned;
                        var harvestDate = FarmClock.DateInZone(b.PlannedHarvestAt, zone);
                        if (harvestDate <= horizon && !existingBatchCategories.Contains((b.Id, TaskCategory.Harvest)))
                        {
                            var dateType = TaskDateWindow.Classify(harvestDate, today);
                            taskItems.Add(new TaskResponse(
                                Id: b.Id,
                                BatchId: b.Id,
                                BatchNumber: b.BatchNumber,
                                TaskNumber: $"tsk-{harvestDate:yyyyMMdd}-{EndpointHelpers.ToCode(EndpointHelpers.Tail(b.BatchNumber, 4))}",
                                Name: "To cut",
                                Category: "harvest",
                                Priority: "high",
                                Trays: trays,
                                Crop: cropName,
                                IsBlend: isBlend,
                                DueDate: harvestDate,
                                DueAt: b.PlannedHarvestAt,
                                DateStr: harvestDate.ToString("ddd, MMM d", CultureInfo.InvariantCulture),
                                DateType: dateType,
                                PlantedDate: plantedDateStr,
                                HarvestDate: harvestDateStr,
                                RackLocation: "Harvest Station",
                                Completed: false,
                                Description: b.Notes,
                                TraysRemaining: Math.Max(0, trays - b.TraysHarvested)));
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
            var zone = (await FarmTimeZones.LoadAsync(db, cancellationToken).ConfigureAwait(false)).For(facilityId);
            var today = FarmCalendar.Today(zone);
            var windowStart = FarmClock.ToUtc(today.AddDays(-SeedPrepLookbackDays), TimeOnly.MinValue, zone);
            var windowEnd = FarmClock.ToUtc(today.AddDays(horizonDays + 1), TimeOnly.MinValue, zone);

            var query = db.Batches.AsNoTracking()
                .Where(b => b.Status == BatchStatus.Planned
                    && b.PlannedSowAt >= windowStart
                    && b.PlannedSowAt < windowEnd);

            if (facilityId.HasValue)
            {
                query = query.Where(b => b.FacilityId == facilityId.Value);
            }
            else if (!scope.AllFacilities)
            {
                var allowed = scope.FacilityIds;
                query = query.Where(b => allowed.Contains(b.FacilityId));
            }

            var upcomingBatches = await query
                .OrderBy(b => b.PlannedSowAt)
                .Take(MaxSeedPrepBatches)
                .Select(b => new
                {
                    b.CropVarietyId,
                    b.RecipeName,
                    b.SeedDensityGrams,
                    b.FacilityId,
                    b.TrayCountPlanned,
                    b.ProductionType,
                    Crop = db.CropVarieties.Where(v => v.Id == b.CropVarietyId)
                        .Join(db.Crops, v => v.CropId, c => c.Id, (v, c) => c.Name)
                        .FirstOrDefault(),
                    Variety = db.CropVarieties.Where(v => v.Id == b.CropVarietyId).Select(v => v.Name).FirstOrDefault(),
                    // Active seed of the batch's variety at its facility, in grams.
                    SeedTracked = (
                        from balance in db.InventoryBalances
                        join lot in db.SeedLots on balance.SeedLotId equals lot.Id
                        where lot.CropVarietyId == b.CropVarietyId && lot.Status == SeedLotStatus.Active && balance.FacilityId == b.FacilityId
                        select balance.Id).Any(),
                    SeedGrams = (
                        from balance in db.InventoryBalances
                        join lot in db.SeedLots on balance.SeedLotId equals lot.Id
                        where lot.CropVarietyId == b.CropVarietyId && lot.Status == SeedLotStatus.Active && balance.FacilityId == b.FacilityId
                        select (balance.QuantityOnHand - balance.QuantityReserved) * (balance.BaseUnit == "kg" ? 1000m : 1m)).Sum(),
                })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var grouped = upcomingBatches
                .GroupBy(b => (b.CropVarietyId, b.RecipeName, b.SeedDensityGrams))
                .Select(g =>
                {
                    var first = g.First();
                    var (cropName, varietyName) = first.Crop is { } crop
                        ? (crop, first.Variety ?? g.Key.RecipeName)
                        : (g.Key.RecipeName, g.Key.RecipeName);

                    var totalTrays = g.Sum(b => b.TrayCountPlanned);
                    var totalDrySeedGrams = totalTrays * g.Key.SeedDensityGrams;
                    decimal? stockGrams = null;
                    if (g.Key.CropVarietyId is not null)
                    {
                        foreach (var atFacility in g.GroupBy(b => b.FacilityId).Select(f => f.First()).Where(b => b.SeedTracked))
                        {
                            stockGrams = (stockGrams ?? 0m) + atFacility.SeedGrams;
                        }
                    }

                    return new SeedPrepResponse(
                        CropName: cropName,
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
                && await CheckAssigneeAsync(dataSource, assigneeId, tenant.FarmId.Value, facilityId, cancellationToken).ConfigureAwait(false) is { } assigneeError)
            {
                return assigneeError;
            }

            if (request.ScheduledEndAt is { } end && (request.ScheduledStartAt ?? request.DueAt) is { } start && end < start)
            {
                return EndpointHelpers.Invalid(nameof(request.ScheduledEndAt), "Scheduled end cannot be before the start.");
            }

            TaskRecurrenceFrequency? recurrenceFrequency = null;
            if (!string.IsNullOrWhiteSpace(request.RecurrenceFrequency))
            {
                if (!PgEnum.TryParse<TaskRecurrenceFrequency>(request.RecurrenceFrequency, out var parsedFrequency))
                {
                    return EndpointHelpers.Invalid(
                        nameof(request.RecurrenceFrequency),
                        $"Unknown recurrence. Expected one of: {string.Join(", ", PgEnum.Labels<TaskRecurrenceFrequency>())}.");
                }

                recurrenceFrequency = parsedFrequency;
            }

            if (recurrenceFrequency == TaskRecurrenceFrequency.EveryNDays)
            {
                if (request.RecurrenceIntervalDays is not { } interval || interval < 2)
                {
                    return EndpointHelpers.Invalid(
                        nameof(request.RecurrenceIntervalDays),
                        "Every N days needs an interval of 2 or more.");
                }
            }
            else if (request.RecurrenceIntervalDays is not null)
            {
                return EndpointHelpers.Invalid(
                    nameof(request.RecurrenceIntervalDays),
                    "Interval days is only used with every_n_days.");
            }

            if (recurrenceFrequency is not null && request.BatchId is not null)
            {
                return EndpointHelpers.Invalid(nameof(request.BatchId), "A recurring chore cannot be tied to a batch.");
            }

            var dueAt = request.ScheduledStartAt ?? request.DueAt;
            var zone = await FacilityTimeZoneAsync(db, facilityId, cancellationToken).ConfigureAwait(false);
            DateOnly dueDate;
            if (request.DueDate is { } requestedDate)
            {
                dueDate = requestedDate;
            }
            else if (dueAt is { } at)
            {
                dueDate = FarmCalendar.Today(zone, at);
            }
            else
            {
                dueDate = FarmCalendar.Today(zone);
            }

            if (request.RecurrenceEndDate is { } recurrenceEnd && recurrenceEnd < dueDate)
            {
                return EndpointHelpers.Invalid(nameof(request.RecurrenceEndDate), "End date cannot be before the start date.");
            }

            Guid.TryParse(user.FindFirstValue("sub"), out var userId);
            var updatedBy = userId != Guid.Empty ? userId : (Guid?)null;
            var category = PgEnum.ParseOrDefault(request.Category, TaskCategory.Other);
            var priority = PgEnum.ParseOrDefault(request.Priority, TaskPriority.Medium);
            var title = request.Title.Trim();
            var description = request.Description?.Trim();

            TaskRecord task;
            if (recurrenceFrequency is { } frequency)
            {
                var recurrence = new TaskRecurrenceRecord
                {
                    Id = Guid.NewGuid(),
                    OrganizationId = tenant.FarmId.Value,
                    FacilityId = facilityId,
                    Title = title,
                    Description = description,
                    Category = category,
                    Priority = priority,
                    Frequency = frequency,
                    IntervalDays = frequency == TaskRecurrenceFrequency.EveryNDays ? request.RecurrenceIntervalDays : null,
                    StartDate = dueDate,
                    EndDate = request.RecurrenceEndDate,
                    IsActive = true,
                    CreatedByUserId = updatedBy,
                };
                var zones = await FarmTimeZones.LoadAsync(db, cancellationToken).ConfigureAwait(false);
                task = await TaskRecurrenceMaterializer
                    .CreateSeriesAndMaterializeAsync(db, recurrence, zones, updatedBy, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                var scheduledStart = dueAt ?? FarmClock.ToUtc(dueDate, DefaultStartTime, zone);
                var taskNumber = $"tsk-{dueDate:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..6]}";
                task = new TaskRecord
                {
                    Id = Guid.NewGuid(),
                    OrganizationId = tenant.FarmId.Value,
                    FacilityId = facilityId,
                    BatchId = request.BatchId,
                    TaskNumber = taskNumber,
                    Category = category,
                    Priority = priority,
                    Status = OperationalTaskStatus.Pending,
                    Title = title,
                    Description = description,
                    DueDate = dueDate,
                    ScheduledStartAt = scheduledStart,
                    ScheduledEndAt = request.ScheduledEndAt,
                    AssignedToUserId = request.AssignedToUserId,
                    AssignedAt = request.AssignedToUserId.HasValue ? DateTimeOffset.UtcNow : null,
                    UpdatedByUserId = updatedBy,
                };
                db.Tasks.Add(task);
            }

            var today = await FarmCalendar.TodayAsync(db, facilityId, cancellationToken).ConfigureAwait(false);
            var taskBatch = await TaskBatchInfo.LoadAsync(db, task.BatchId, cancellationToken).ConfigureAwait(false);
            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Created($"/api/v1/tasks/{task.Id}", TaskResponse.From(task, TaskDateWindow.Classify(task.DueDate, today), taskBatch)),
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
            var facilityId = task?.FacilityId;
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

            BatchRecord? batch = null;
            if (batchId.HasValue)
            {
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"select 1 from public.batches where id = {batchId.Value} and organization_id = {organizationId} for update",
                    cancellationToken).ConfigureAwait(false);
                batch = await db.Batches.FirstOrDefaultAsync(b => b.Id == batchId.Value, cancellationToken).ConfigureAwait(false);

                if (task is null && batch is not null && !scope.Allows(batch.FacilityId))
                {
                    return Results.NotFound();
                }

                facilityId ??= batch?.FacilityId;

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
                    var growStages = task is null
                        ? await GrowStages.ReadForBatchAsync(db, organizationId, batch.Id, cancellationToken).ConfigureAwait(false)
                        : [];
                    if (task is null && growStages.Count > 0)
                    {
                        if (batch.GrowStageIndex < 0 || batch.GrowStageIndex >= growStages.Count)
                        {
                            return TaskConflict("This batch is already at To cut.");
                        }

                        var stage = growStages[batch.GrowStageIndex];
                        if (string.Equals(stage.Unit, "hours", StringComparison.OrdinalIgnoreCase) && batch.ActualSoakAt is null)
                        {
                            batch.Status = BatchStatus.Soaking;
                            batch.ActualSoakAt = completedAt;
                        }
                        else if (batch.ActualSowAt is null)
                        {
                            batch.Status = BatchStatus.Germinating;
                            batch.ActualSowAt = completedAt;
                            batch.TrayCountStarted ??= batch.TrayCountPlanned;
                        }
                        else if (batch.GrowStageIndex < growStages.Count - 1)
                        {
                            batch.Status = BatchStatus.Growing;
                            batch.ActualLightAt ??= completedAt;
                        }

                        batch.GrowStageIndex++;
                        if (batch.GrowStageIndex >= growStages.Count)
                        {
                            batch.Status = BatchStatus.Harvesting;
                            batch.ActualHarvestAt ??= completedAt;
                        }
                    }
                    else switch (step)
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

                            var connection = (NpgsqlConnection)db.Database.GetDbConnection();
                            var npgsqlTransaction = (NpgsqlTransaction)transaction.GetDbTransaction();
                            var traysLeft = await RemainingTrays
                                .CountAsync(connection, npgsqlTransaction, organizationId, batch.Id, cancellationToken)
                                .ConfigureAwait(false);
                            if (traysLeft > 0)
                            {
                                if (request?.CloseBatch != true)
                                {
                                    return Results.Ok(new CompleteTaskResponse(
                                        $"{traysLeft} {(traysLeft == 1 ? "tray is" : "trays are")} still growing, so the harvest stays open. Send closeBatch: true to close the batch.",
                                        CompletedAt: null,
                                        Completed: false,
                                        BatchStatus: PgEnum.Label(batch.Status),
                                        TraysRemaining: traysLeft));
                                }

                                if (!await permissions.HasAnyPermissionAsync(CloseBatchPermissions, cancellationToken).ConfigureAwait(false))
                                {
                                    return Results.Problem(
                                        title: "Forbidden",
                                        detail: $"Closing a batch with trays still growing requires one of these permissions: {string.Join(", ", CloseBatchPermissions)}.",
                                        statusCode: StatusCodes.Status403Forbidden);
                                }

                                await RemainingTrays.CullAsync(connection, npgsqlTransaction, organizationId, batch.Id, cancellationToken).ConfigureAwait(false);
                                var otherHarvestTasks = await db.Tasks
                                    .Where(t => t.BatchId == batch.Id && t.Id != id && t.Category == TaskCategory.Harvest
                                        && t.Status != OperationalTaskStatus.Completed && t.Status != OperationalTaskStatus.Cancelled)
                                    .ToListAsync(cancellationToken)
                                    .ConfigureAwait(false);
                                foreach (var other in otherHarvestTasks)
                                {
                                    other.Status = OperationalTaskStatus.Completed;
                                    other.CompletedAt = completedAt;
                                    other.CompletedByUserId = caller.UserId;
                                }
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
                facilityId,
                completedAt,
                status = "completed",
            });
            return Results.Ok(new CompleteTaskResponse(
                "Task completed successfully",
                completedAt,
                Completed: true,
                BatchStatus: batch is null ? null : PgEnum.Label(batch.Status)));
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
            var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
            Guid facilityId;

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

                facilityId = task.FacilityId;
                task.DueDate = request.NewDueDate;
                task.ScheduledStartAt = request.NewScheduledStartAt
                    ?? FarmClock.ToUtc(request.NewDueDate, DefaultStartTime, await FacilityTimeZoneAsync(db, facilityId, cancellationToken).ConfigureAwait(false));
            }
            else
            {
                var batch = await db.Batches.FirstOrDefaultAsync(b => b.Id == id, cancellationToken).ConfigureAwait(false);
                if (batch is null || !scope.Allows(batch.FacilityId))
                {
                    return Results.NotFound();
                }

                facilityId = batch.FacilityId;
                var newStart = request.NewScheduledStartAt
                    ?? FarmClock.ToUtc(request.NewDueDate, DefaultStartTime, await FacilityTimeZoneAsync(db, facilityId, cancellationToken).ConfigureAwait(false));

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
                        facilityId,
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

            string? batchStatus = null;
            if (task.BatchId.HasValue && BatchAdvancingCategories.Contains(task.Category))
            {
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"select 1 from public.batches where id = {task.BatchId.Value} and organization_id = {organizationId} for update",
                    cancellationToken).ConfigureAwait(false);
                var batch = await db.Batches.FirstOrDefaultAsync(b => b.Id == task.BatchId.Value, cancellationToken).ConfigureAwait(false);
                if (batch is not null)
                {
                    var refusal = await StepBackAsync(db, organizationId, batch, task, cancellationToken).ConfigureAwait(false);
                    if (refusal is not null)
                    {
                        return TaskConflict(refusal);
                    }

                    batchStatus = PgEnum.Label(batch.Status);
                }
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
                facilityId = task.FacilityId,
                status = PgEnum.Label(task.Status),
                batchStatus,
            });
            var taskBatch = await TaskBatchInfo.LoadAsync(db, task.BatchId, cancellationToken).ConfigureAwait(false);
            return Results.Ok(TaskResponse.From(task, TaskDateWindow.Classify(task.DueDate, today), taskBatch));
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
            if (request.AssignedToUserId is { } memberId
                && !await FacilityAccess.IsActiveMemberAsync(dataSource, memberId, organizationId, cancellationToken).ConfigureAwait(false))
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

                task = MaterializeBatchStep(batch, await FacilityTimeZoneAsync(db, batch.FacilityId, cancellationToken).ConfigureAwait(false));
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

            if (request.AssignedToUserId is { } assigneeId
                && await CheckAssigneeAsync(dataSource, assigneeId, organizationId, task.FacilityId, cancellationToken).ConfigureAwait(false) is { } assigneeError)
            {
                return assigneeError;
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
                facilityId = task.FacilityId,
                assignedToUserId = task.AssignedToUserId,
                status = PgEnum.Label(task.Status),
            });
            var taskBatch = await TaskBatchInfo.LoadAsync(db, task.BatchId, cancellationToken).ConfigureAwait(false);
            return Results.Ok(TaskResponse.From(task, TaskDateWindow.Classify(task.DueDate, today), taskBatch));
        })
        .WithName("AssignTask")
        .RequirePermission("tasks:edit")
        .WithIdempotency();

        group.MapPatch("/{id:guid}", async (
            Guid id,
            UpdateTaskRequest request,
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            [FromServices] ICallerContext caller,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
            var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);
            if (task is null)
            {
                return await SynthesizedStepOrNotFoundAsync(
                    db, scope, id, "Batch steps follow their batch. Change the batch from Production Batches instead.", cancellationToken)
                    .ConfigureAwait(false);
            }

            if (!scope.Allows(task.FacilityId))
            {
                return Results.NotFound();
            }

            if (task.Status is OperationalTaskStatus.Completed or OperationalTaskStatus.Cancelled)
            {
                return TaskConflict($"A {PgEnum.Label(task.Status)} task cannot be edited.");
            }

            if (request.Title is not null && string.IsNullOrWhiteSpace(request.Title))
            {
                return EndpointHelpers.Invalid(nameof(request.Title), "Task title is required.");
            }

            TaskCategory? category = null;
            if (request.Category is not null)
            {
                if (!PgEnum.TryParse<TaskCategory>(request.Category, out var parsed))
                {
                    return EndpointHelpers.Invalid(
                        nameof(request.Category),
                        $"Unknown category. Expected one of: {string.Join(", ", PgEnum.Labels<TaskCategory>())}.");
                }

                if (task.BatchId is not null && parsed != task.Category
                    && (BatchAdvancingCategories.Contains(task.Category) || BatchAdvancingCategories.Contains(parsed)))
                {
                    return EndpointHelpers.Invalid(nameof(request.Category), "A batch step keeps its category; it moves its batch along when done.");
                }

                category = parsed;
            }

            TaskPriority? priority = null;
            if (request.Priority is not null)
            {
                if (!PgEnum.TryParse<TaskPriority>(request.Priority, out var parsed))
                {
                    return EndpointHelpers.Invalid(
                        nameof(request.Priority),
                        $"Unknown priority. Expected one of: {string.Join(", ", PgEnum.Labels<TaskPriority>())}.");
                }

                priority = parsed;
            }

            if (request.Title is not null) task.Title = request.Title.Trim();
            if (category is { } c) task.Category = c;
            if (priority is { } p) task.Priority = p;
            if (request.Description is not null) task.Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();
            task.UpdatedByUserId = caller.UserId;

            var saved = await EndpointHelpers.SaveAsync(db, () => Results.Ok(), cancellationToken).ConfigureAwait(false);
            if (saved is not Ok)
            {
                return saved;
            }

            realtime.Publish(tenant.FarmId.Value, "task.updated", new
            {
                taskId = task.Id,
                batchId = task.BatchId,
                facilityId = task.FacilityId,
                status = PgEnum.Label(task.Status),
            });
            var today = await FarmCalendar.TodayAsync(db, task.FacilityId, cancellationToken).ConfigureAwait(false);
            var taskBatch = await TaskBatchInfo.LoadAsync(db, task.BatchId, cancellationToken).ConfigureAwait(false);
            return Results.Ok(TaskResponse.From(task, TaskDateWindow.Classify(task.DueDate, today), taskBatch));
        })
        .WithName("UpdateTask")
        .RequirePermission("tasks:edit");

        group.MapDelete("/{id:guid}", async (
            Guid id,
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
            var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);
            if (task is null)
            {
                return await SynthesizedStepOrNotFoundAsync(
                    db, scope, id, "Batch steps follow their batch. To drop one, terminate the batch from Production Batches.", cancellationToken)
                    .ConfigureAwait(false);
            }

            if (!scope.Allows(task.FacilityId))
            {
                return Results.NotFound();
            }

            if (task.Status == OperationalTaskStatus.Completed)
            {
                return TaskConflict("Completed tasks stay in the farm's record. Reopen the task first to delete it.");
            }

            // Deleting a stored step would only bring it back as a synthesized one.
            if (task.BatchId is not null && BatchAdvancingCategories.Contains(task.Category))
            {
                return TaskConflict("Batch steps follow their batch. To drop one, terminate the batch from Production Batches.");
            }

            db.Tasks.Remove(task);
            var saved = await EndpointHelpers.SaveAsync(db, () => Results.NoContent(), cancellationToken).ConfigureAwait(false);
            if (saved is NoContent)
            {
                realtime.Publish(tenant.FarmId.Value, "task.deleted", new
                {
                    taskId = task.Id,
                    batchId = task.BatchId,
                    facilityId = task.FacilityId,
                });
            }

            return saved;
        })
        .WithName("DeleteTask")
        .RequirePermission("tasks:delete");

        return app;
    }

    private static TaskRecord? MaterializeBatchStep(BatchRecord batch, string? timeZone)
    {
        var step = NextBatchStep(batch);
        (string Title, TaskPriority Priority, DateTimeOffset? At) plan = step switch
        {
            TaskCategory.Seeding => ("Pre-soak seed", TaskPriority.Medium, batch.PlannedSoakAt),
            TaskCategory.Germination => ("Plant and humidity dome", TaskPriority.High, batch.PlannedSowAt),
            TaskCategory.LightCycle => ("Under lights", TaskPriority.Medium, batch.PlannedLightAt),
            TaskCategory.Harvest => ("To cut", TaskPriority.High, batch.PlannedHarvestAt),
            _ => (string.Empty, TaskPriority.Medium, null),
        };

        if (step is not { } category || plan.At is not { } at)
        {
            return null;
        }

        var dueDate = FarmClock.DateInZone(at, timeZone);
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

    private const int MaxListRows = 500;
    private const int SeedPrepLookbackDays = 7;
    private const int MaxSeedPrepBatches = 200;

    private static readonly string[] ViewPermissions = ["tasks:view"];

    /// <summary>Null when the user is an active member who may work in the facility; otherwise the 400 to return.</summary>
    private static async Task<IResult?> CheckAssigneeAsync(
        NpgsqlDataSource dataSource,
        Guid userId,
        Guid organizationId,
        Guid facilityId,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            select m.all_facilities_access or exists (
                select 1 from public.facility_access fa
                where fa.membership_id = m.id and fa.organization_id = m.organization_id and fa.facility_id = @facility_id)
            from public.organization_memberships m
            where m.organization_id = @org_id and m.user_id = @user_id and m.status = 'active'
            """);
        command.Parameters.AddWithValue("org_id", NpgsqlTypes.NpgsqlDbType.Uuid, organizationId);
        command.Parameters.AddWithValue("user_id", NpgsqlTypes.NpgsqlDbType.Uuid, userId);
        command.Parameters.AddWithValue("facility_id", NpgsqlTypes.NpgsqlDbType.Uuid, facilityId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) switch
        {
            true => null,
            false => EndpointHelpers.Invalid("AssignedToUserId", "Assignee has no access to this facility."),
            _ => EndpointHelpers.Invalid("AssignedToUserId", "The assignee is not an active member of this farm."),
        };
    }

    private static readonly TaskCategory[] BatchAdvancingCategories =
        [TaskCategory.Seeding, TaskCategory.Germination, TaskCategory.LightCycle, TaskCategory.Harvest];

    private static readonly TimeOnly DefaultStartTime = new(8, 0);

    private static async Task<string?> FacilityTimeZoneAsync(MicroFarmDbContext db, Guid facilityId, CancellationToken cancellationToken) =>
        (await FarmTimeZones.LoadAsync(db, cancellationToken).ConfigureAwait(false)).For(facilityId);

    private static readonly string[] CompletePermissions = ["tasks:complete", "production:batch_edit", "production:yield_record"];

    private static readonly string[] CloseBatchPermissions = ["production:yield_record", "production:batch_edit"];

    private static IResult TaskConflict(string detail) =>
        Results.Problem(title: "Conflict", detail: detail, statusCode: StatusCodes.Status409Conflict);

    /// <summary>Synthesized batch steps carry their batch's id, so an unknown task id may be one.</summary>
    private static async Task<IResult> SynthesizedStepOrNotFoundAsync(
        MicroFarmDbContext db,
        FacilityAccessScope scope,
        Guid id,
        string conflict,
        CancellationToken cancellationToken)
    {
        var facilityId = await db.Batches.AsNoTracking()
            .Where(b => b.Id == id)
            .Select(b => (Guid?)b.FacilityId)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        return facilityId is { } f && scope.Allows(f) ? TaskConflict(conflict) : Results.NotFound();
    }

    private const string LaterStepDone = "A later step on this batch is already done; reopen that step first.";

    /// <summary>
    /// Moves the batch back over the step this task completed. Only the batch's latest step can
    /// go back, and only while the batch still carries that step's completion time; otherwise
    /// returns why the task cannot be reopened.
    /// </summary>
    private static async Task<string?> StepBackAsync(
        MicroFarmDbContext db,
        Guid organizationId,
        BatchRecord batch,
        TaskRecord task,
        CancellationToken cancellationToken)
    {
        var completedAt = task.CompletedAt;
        switch (task.Category)
        {
            case TaskCategory.Seeding when completedAt.HasValue && batch.ActualSoakAt == completedAt:
                if (batch.Status != BatchStatus.Soaking) return LaterStepDone;
                batch.Status = BatchStatus.Planned;
                batch.ActualSoakAt = null;
                return null;
            case TaskCategory.Germination when completedAt.HasValue && batch.ActualSowAt == completedAt:
                if (batch.Status != BatchStatus.Germinating) return LaterStepDone;
                batch.Status = batch.ActualSoakAt.HasValue ? BatchStatus.Soaking : BatchStatus.Planned;
                batch.ActualSowAt = null;
                return null;
            case TaskCategory.LightCycle when completedAt.HasValue && batch.ActualLightAt == completedAt:
                if (batch.Status != BatchStatus.Growing) return LaterStepDone;
                batch.Status = BatchStatus.Germinating;
                batch.ActualLightAt = null;
                return null;
            case TaskCategory.Harvest when completedAt.HasValue && batch.Status == BatchStatus.Completed && batch.CompletedAt == completedAt:
                var discardedTrays = await db.Database
                    .SqlQuery<bool>($"select exists (select 1 from public.batch_trays where batch_id = {batch.Id} and organization_id = {organizationId} and status = 'culled' and cull_reason = {RemainingTrays.CloseReason}) as \"Value\"")
                    .SingleAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (discardedTrays)
                {
                    return "Closing this batch discarded its unharvested trays, so its harvest cannot be reopened.";
                }

                // Logged harvests stay; the batch waits for the harvest to be ticked off again.
                batch.Status = BatchStatus.Harvesting;
                batch.CompletedAt = null;
                return null;
            default:
                return "Its batch has been changed since; adjust the batch from Production Batches instead.";
        }
    }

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
    /// <summary>daily, weekly, or every_n_days. Omit for a one-off task.</summary>
    public string? RecurrenceFrequency { get; init; }
    /// <summary>Required when <see cref="RecurrenceFrequency"/> is every_n_days (minimum 2).</summary>
    public int? RecurrenceIntervalDays { get; init; }
    public DateOnly? RecurrenceEndDate { get; init; }
}

public sealed record CompleteTaskRequest
{
    public DateTimeOffset? CompletedAt { get; init; }
    public decimal? ActualYieldGrams { get; init; }
    public decimal? WasteGrams { get; init; }
    public string? Notes { get; init; }

    /// <summary>
    /// For a harvest task whose batch still has trays growing: true culls them
    /// and closes the batch; omitted or false leaves the task open and the batch
    /// harvesting. Ignored when every tray is harvested.
    /// </summary>
    public bool? CloseBatch { get; init; }
}

/// <summary>
/// <see cref="Completed"/> is false when a harvest task stays open because
/// <see cref="TraysRemaining"/> trays are still growing.
/// </summary>
public sealed record CompleteTaskResponse(
    string Message,
    DateTimeOffset? CompletedAt,
    bool Completed,
    string? BatchStatus = null,
    int? TraysRemaining = null);

public sealed record AssignTaskRequest
{
    public Guid? AssignedToUserId { get; init; }
}

public sealed record RescheduleTaskRequest
{
    public DateOnly NewDueDate { get; init; }
    public DateTimeOffset? NewScheduledStartAt { get; init; }
}

/// <summary>
/// Fields left null stay as they are. The due date moves through reschedule and the
/// assignee through assign; an empty description clears it.
/// </summary>
public sealed record UpdateTaskRequest
{
    public string? Title { get; init; }
    public string? Category { get; init; }
    public string? Priority { get; init; }
    public string? Description { get; init; }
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
    string Status = "pending",
    int? TraysRemaining = null,
    Guid? TaskRecurrenceId = null)
{
    public static TaskResponse From(TaskRecord record, string dateType, TaskBatchInfo? batch) => new(
        record.Id,
        record.BatchId,
        batch?.BatchNumber,
        record.TaskNumber,
        ReadableTitle(record.Title, batch),
        PgEnum.Label(record.Category),
        PgEnum.Label(record.Priority),
        batch?.Trays ?? 0,
        batch?.Crop ?? string.Empty,
        batch?.IsBlend ?? false,
        record.DueDate,
        record.ScheduledStartAt ?? new DateTimeOffset(record.DueDate.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero),
        record.DueDate.ToString("ddd, MMM d", CultureInfo.InvariantCulture),
        dateType,
        batch?.SowDate?.ToString("MMM d", CultureInfo.InvariantCulture) ?? "-",
        batch?.HarvestDate?.ToString("MMM d", CultureInfo.InvariantCulture) ?? "-",
        null,
        record.Status == OperationalTaskStatus.Completed,
        record.Description,
        record.AssignedToUserId,
        PgEnum.Label(record.Status),
        record.Category == TaskCategory.Harvest ? batch?.TraysRemaining : null,
        record.TaskRecurrenceId);

    /// <summary>
    /// The batch number travels in its own field, so a title that repeats it names the crop
    /// instead: "Harvest SUN-2609-01 for The Green Fork" reads "Harvest Black Oil for The Green Fork",
    /// and "Water trays (SUN-2609-01)" reads "Water trays".
    /// </summary>
    public static string ReadableTitle(string title, TaskBatchInfo? batch)
    {
        if (batch is null || string.IsNullOrWhiteSpace(batch.BatchNumber)
            || !title.Contains(batch.BatchNumber, StringComparison.OrdinalIgnoreCase))
        {
            return title;
        }

        var code = Regex.Escape(batch.BatchNumber);
        var withoutBracketed = Regex.Replace(title, $@"\s*[(\[]\s*{code}\s*[)\]]", string.Empty, RegexOptions.IgnoreCase);
        var readable = withoutBracketed != title
            ? withoutBracketed
            : Regex.Replace(title, code, _ => batch.Crop, RegexOptions.IgnoreCase);
        readable = Regex.Replace(readable, @"\s{2,}", " ").Trim();
        return readable.Length > 0 ? readable : title;
    }
}

/// <summary>
/// <see cref="TraysRemaining"/> is the tray count less every logged harvest:
/// what a harvest task still has to cover.
/// </summary>
public sealed record TaskBatchInfo(
    string BatchNumber,
    int Trays,
    string Crop,
    bool IsBlend,
    int TraysRemaining,
    DateOnly? SowDate = null,
    DateOnly? HarvestDate = null)
{
    public static async Task<Dictionary<Guid, TaskBatchInfo>> LoadAsync(
        MicroFarmDbContext db,
        IEnumerable<Guid?> batchIds,
        CancellationToken cancellationToken)
    {
        var ids = batchIds.OfType<Guid>().Distinct().ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        var rows = await db.Batches.AsNoTracking()
            .Where(b => ids.Contains(b.Id))
            .Select(Columns(db))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var zones = await FarmTimeZones.LoadAsync(db, cancellationToken).ConfigureAwait(false);
        return rows.ToDictionary(r => r.Id, r => From(r, zones));
    }

    /// <summary>The batch columns a task shows, as a projection that can run inside the task query itself.</summary>
    public static Expression<Func<BatchRecord, TaskBatchRow>> Columns(MicroFarmDbContext db) => b => new TaskBatchRow
    {
        Id = b.Id,
        FacilityId = b.FacilityId,
        BatchNumber = b.BatchNumber,
        Trays = b.TrayCountStarted ?? b.TrayCountPlanned,
        Variety = db.CropVarieties.Where(v => v.Id == b.CropVarietyId).Select(v => v.Name).FirstOrDefault(),
        Crop = db.CropVarieties.Where(v => v.Id == b.CropVarietyId)
            .Join(db.Crops, v => v.CropId, c => c.Id, (v, c) => c.Name)
            .FirstOrDefault(),
        RecipeName = b.RecipeName,
        ProductionType = b.ProductionType,
        SowAt = b.ActualSowAt ?? (DateTimeOffset?)b.PlannedSowAt,
        PlannedHarvestAt = b.PlannedHarvestAt,
        TraysHarvested = db.HarvestLogs.Where(h => h.BatchId == b.Id).Sum(h => h.TraysHarvested),
    };

    public static TaskBatchInfo From(TaskBatchRow row, FarmTimeZones zones)
    {
        var zone = zones.For(row.FacilityId);
        return new TaskBatchInfo(
            row.BatchNumber,
            row.Trays,
            row.Crop is { } crop ? CropLabel.For(crop, row.Variety) : row.Variety ?? row.RecipeName,
            row.ProductionType == BatchProductionType.PreHarvestBlend,
            Math.Max(0, row.Trays - row.TraysHarvested),
            row.SowAt is { } sowAt && sowAt != default ? FarmClock.DateInZone(sowAt, zone) : null,
            row.PlannedHarvestAt != default ? FarmClock.DateInZone(row.PlannedHarvestAt, zone) : null);
    }

    public static async Task<TaskBatchInfo?> LoadAsync(MicroFarmDbContext db, Guid? batchId, CancellationToken cancellationToken) =>
        batchId is { } id && (await LoadAsync(db, [id], cancellationToken).ConfigureAwait(false)).TryGetValue(id, out var info)
            ? info
            : null;
}

public sealed class TaskBatchRow
{
    public Guid Id { get; init; }
    public Guid FacilityId { get; init; }
    public string BatchNumber { get; init; } = string.Empty;
    public int Trays { get; init; }
    public string? Crop { get; init; }
    public string? Variety { get; init; }
    public string RecipeName { get; init; } = string.Empty;
    public BatchProductionType ProductionType { get; init; }
    public DateTimeOffset? SowAt { get; init; }
    public DateTimeOffset PlannedHarvestAt { get; init; }
    public int TraysHarvested { get; init; }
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
