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
    public static IEndpointRouteBuilder MapTaskEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/tasks").RequireAuthorization();

        group.MapGet("/", async (
            [FromServices] MicroFarmDbContext db,
            DateOnly? date,
            string? status,
            string? category,
            Guid? facilityId,
            bool? synthesizeFromBatches,
            CancellationToken cancellationToken) =>
        {
            var targetDate = date ?? DateOnly.FromDateTime(DateTime.UtcNow);
            var today = DateOnly.FromDateTime(DateTime.UtcNow);

            var query = db.Tasks.AsNoTracking();

            if (facilityId.HasValue)
            {
                query = query.Where(t => t.FacilityId == facilityId.Value);
            }

            if (!string.IsNullOrWhiteSpace(status))
            {
                if (PgEnum.TryParse<OperationalTaskStatus>(status, out var parsedStatus))
                {
                    query = query.Where(t => t.Status == parsedStatus);
                }
            }

            if (!string.IsNullOrWhiteSpace(category))
            {
                if (PgEnum.TryParse<TaskCategory>(category, out var parsedCategory))
                {
                    query = query.Where(t => t.Category == parsedCategory);
                }
            }

            var storedTasks = await query
                .Where(t => t.DueDate <= targetDate || (t.Status == OperationalTaskStatus.Pending && t.DueDate < targetDate))
                .OrderBy(t => t.DueDate)
                .ThenBy(t => t.ScheduledStartAt)
                .Take(200)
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
                    if (b.PlannedSoakAt.HasValue && !b.ActualSoakAt.HasValue)
                    {
                        var soakDate = DateOnly.FromDateTime(b.PlannedSoakAt.Value.UtcDateTime);
                        if (soakDate <= targetDate && !existingBatchCategories.Contains((b.Id, TaskCategory.Seeding)))
                        {
                            var dateType = soakDate < today ? "overdue" : (soakDate == today ? "today" : "upcoming");
                            taskItems.Add(new TaskResponse(
                                Id: b.Id,
                                BatchId: b.Id,
                                BatchNumber: b.BatchNumber,
                                TaskNumber: $"TSK-{soakDate:yyyyMMdd}-{b.BatchNumber[^4..]}",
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
                        var sowDate = DateOnly.FromDateTime(b.PlannedSowAt.UtcDateTime);
                        if (sowDate <= targetDate && !existingBatchCategories.Contains((b.Id, TaskCategory.Germination)))
                        {
                            var dateType = sowDate < today ? "overdue" : (sowDate == today ? "today" : "upcoming");
                            taskItems.Add(new TaskResponse(
                                Id: b.Id,
                                BatchId: b.Id,
                                BatchNumber: b.BatchNumber,
                                TaskNumber: $"TSK-{sowDate:yyyyMMdd}-{b.BatchNumber[^4..]}",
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
                        var lightDate = DateOnly.FromDateTime(b.PlannedLightAt.Value.UtcDateTime);
                        if (lightDate <= targetDate && !existingBatchCategories.Contains((b.Id, TaskCategory.LightCycle)))
                        {
                            var dateType = lightDate < today ? "overdue" : (lightDate == today ? "today" : "upcoming");
                            taskItems.Add(new TaskResponse(
                                Id: b.Id,
                                BatchId: b.Id,
                                BatchNumber: b.BatchNumber,
                                TaskNumber: $"TSK-{lightDate:yyyyMMdd}-{b.BatchNumber[^4..]}",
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
                        var harvestDate = DateOnly.FromDateTime(b.PlannedHarvestAt.UtcDateTime);
                        if (harvestDate <= targetDate && !existingBatchCategories.Contains((b.Id, TaskCategory.Harvest)))
                        {
                            var dateType = harvestDate < today ? "overdue" : (harvestDate == today ? "today" : "upcoming");
                            taskItems.Add(new TaskResponse(
                                Id: b.Id,
                                BatchId: b.Id,
                                BatchNumber: b.BatchNumber,
                                TaskNumber: $"TSK-{harvestDate:yyyyMMdd}-{b.BatchNumber[^4..]}",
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
        .WithName("ListTasks");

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

                    return new SeedPrepResponse(
                        CropName: varietyName,
                        Variety: varietyName,
                        IsBlend: g.Any(b => b.ProductionType == BatchProductionType.PreHarvestBlend),
                        TraysNeeded: totalTrays,
                        SeedRateGrams: seedRate,
                        TotalDrySeedGrams: Math.Round(totalDrySeedGrams, 1),
                        InventoryStatus: "In Stock",
                        StockOnHandKg: 25.0m,
                        Prepped: false);
                })
                .OrderBy(s => s.CropName)
                .ToList();

            return Results.Ok(grouped);
        })
        .WithName("GetSeedPrep");

        group.MapPost("/", async (
            CreateTaskRequest request,
            ClaimsPrincipal user,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.Title))
            {
                return EndpointHelpers.Invalid(nameof(request.Title), "Task title is required.");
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

            var dueDate = request.DueDate ?? DateOnly.FromDateTime(DateTime.UtcNow);
            var scheduledStart = request.ScheduledStartAt ?? new DateTimeOffset(dueDate.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero);
            var taskNumber = $"TSK-{dueDate:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..4].ToUpperInvariant()}";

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
            var completedAt = request?.CompletedAt ?? DateTimeOffset.UtcNow;

            var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);
            Guid? batchId = task?.BatchId;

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

            if (task is not null)
            {
                task.Status = OperationalTaskStatus.Completed;
                task.CompletedAt = completedAt;
                task.CompletedByUserId = userId != Guid.Empty ? userId : null;
            }
            else
            {
                var batchCandidate = await db.Batches.FirstOrDefaultAsync(b => b.Id == id, cancellationToken).ConfigureAwait(false);
                if (batchCandidate is not null)
                {
                    batchId = batchCandidate.Id;
                }
            }

            if (batchId.HasValue)
            {
                var batch = await db.Batches.FirstOrDefaultAsync(b => b.Id == batchId.Value, cancellationToken).ConfigureAwait(false);
                if (batch is not null)
                {
                    var cat = task?.Category;

                    if (cat == TaskCategory.Seeding || (!cat.HasValue && batch.Status == BatchStatus.Planned && batch.PlannedSoakAt.HasValue))
                    {
                        batch.Status = BatchStatus.Soaking;
                        batch.ActualSoakAt = completedAt;
                    }
                    else if (cat == TaskCategory.Germination || (!cat.HasValue && (batch.Status == BatchStatus.Planned || batch.Status == BatchStatus.Soaking)))
                    {
                        batch.Status = BatchStatus.Germinating;
                        batch.ActualSowAt = completedAt;
                        batch.TrayCountStarted = batch.TrayCountPlanned;
                    }
                    else if (cat == TaskCategory.LightCycle || (!cat.HasValue && batch.Status == BatchStatus.Germinating))
                    {
                        batch.Status = BatchStatus.Growing;
                        batch.ActualLightAt = completedAt;
                    }
                    else if (cat == TaskCategory.Harvest || (!cat.HasValue && (batch.Status == BatchStatus.Growing || batch.Status == BatchStatus.Harvesting)))
                    {
                        batch.Status = BatchStatus.Completed;
                        batch.ActualHarvestAt = completedAt;
                        batch.CompletedAt = completedAt;
                        if (request?.ActualYieldGrams.HasValue == true)
                        {
                            batch.ActualYieldTotalGrams = Math.Round(request.ActualYieldGrams.Value, 1);
                        }
                        if (request?.WasteGrams.HasValue == true)
                        {
                            batch.WasteGrams = Math.Round(request.WasteGrams.Value, 1);
                        }
                    }
                }
            }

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
            CancellationToken cancellationToken) =>
        {
            var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);

            if (task is not null)
            {
                task.DueDate = request.NewDueDate;
                task.ScheduledStartAt = request.NewScheduledStartAt ?? new DateTimeOffset(request.NewDueDate.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero);
            }
            else
            {
                var batch = await db.Batches.FirstOrDefaultAsync(b => b.Id == id, cancellationToken).ConfigureAwait(false);
                if (batch is not null)
                {
                    var newDue = request.NewScheduledStartAt ?? new DateTimeOffset(request.NewDueDate.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero);
                    if (batch.Status == BatchStatus.Planned)
                    {
                        batch.PlannedSowAt = newDue;
                    }
                    else if (batch.Status == BatchStatus.Germinating)
                    {
                        batch.PlannedLightAt = newDue;
                    }
                    else if (batch.Status == BatchStatus.Growing)
                    {
                        batch.PlannedHarvestAt = newDue;
                    }
                }
                else
                {
                    return Results.NotFound();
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
