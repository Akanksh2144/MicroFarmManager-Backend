using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Keeps recurring floor chores materialised as real <see cref="TaskRecord"/> rows
/// through a rolling horizon so list/checklist endpoints stay unchanged.
/// </summary>
internal static class TaskRecurrenceMaterializer
{
    public const int HorizonDays = 30;

    private static readonly TimeOnly DefaultStartTime = new(8, 0);

    public static async Task EnsureHorizonAsync(
        MicroFarmDbContext db,
        Guid? facilityId,
        FacilityAccessScope scope,
        DateOnly today,
        CancellationToken cancellationToken)
    {
        var throughTarget = today.AddDays(HorizonDays);
        var query = db.TaskRecurrences.Where(r => r.IsActive);
        if (facilityId is { } onlyFacility)
        {
            query = query.Where(r => r.FacilityId == onlyFacility);
        }
        else if (!scope.AllFacilities)
        {
            var allowed = scope.FacilityIds;
            query = query.Where(r => allowed.Contains(r.FacilityId));
        }

        var series = await query
            .Where(r => r.MaterializedThrough == null || r.MaterializedThrough < throughTarget)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (series.Count == 0)
        {
            return;
        }

        var zones = await FarmTimeZones.LoadAsync(db, cancellationToken).ConfigureAwait(false);
        var changed = false;
        foreach (var recurrence in series)
        {
            var through = CapThrough(recurrence, throughTarget);
            if (through < recurrence.StartDate)
            {
                continue;
            }

            var added = await MaterializeThroughAsync(db, recurrence, through, zones, updatedByUserId: null, cancellationToken)
                .ConfigureAwait(false);
            if (added > 0 || recurrence.MaterializedThrough != through)
            {
                recurrence.MaterializedThrough = through;
                changed = true;
            }
        }

        if (changed)
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public static async Task<TaskRecord> CreateSeriesAndMaterializeAsync(
        MicroFarmDbContext db,
        TaskRecurrenceRecord recurrence,
        FarmTimeZones zones,
        Guid? updatedByUserId,
        CancellationToken cancellationToken)
    {
        db.TaskRecurrences.Add(recurrence);
        var through = CapThrough(recurrence, recurrence.StartDate.AddDays(HorizonDays));
        await MaterializeThroughAsync(db, recurrence, through, zones, updatedByUserId, cancellationToken)
            .ConfigureAwait(false);
        recurrence.MaterializedThrough = through;

        return db.Tasks.Local.First(t => t.TaskRecurrenceId == recurrence.Id && t.DueDate == recurrence.StartDate);
    }

    public static DateOnly CapThrough(TaskRecurrenceRecord recurrence, DateOnly preferredThrough)
    {
        if (recurrence.EndDate is { } end && end < preferredThrough)
        {
            return end;
        }

        return preferredThrough;
    }

    public static IEnumerable<DateOnly> OccurrenceDates(
        DateOnly start,
        DateOnly through,
        TaskRecurrenceFrequency frequency,
        int? intervalDays)
    {
        if (through < start)
        {
            yield break;
        }

        var step = frequency switch
        {
            TaskRecurrenceFrequency.Daily => 1,
            TaskRecurrenceFrequency.Weekly => 7,
            TaskRecurrenceFrequency.EveryNDays => intervalDays
                ?? throw new InvalidOperationException("interval_days is required for every_n_days."),
            _ => throw new InvalidOperationException($"Unknown frequency {frequency}."),
        };

        for (var day = start; day <= through; day = day.AddDays(step))
        {
            yield return day;
        }
    }

    private static async Task<int> MaterializeThroughAsync(
        MicroFarmDbContext db,
        TaskRecurrenceRecord recurrence,
        DateOnly through,
        FarmTimeZones zones,
        Guid? updatedByUserId,
        CancellationToken cancellationToken)
    {
        var desired = OccurrenceDates(recurrence.StartDate, through, recurrence.Frequency, recurrence.IntervalDays).ToList();
        if (desired.Count == 0)
        {
            return 0;
        }

        var existing = await db.Tasks
            .AsNoTracking()
            .Where(t => t.TaskRecurrenceId == recurrence.Id && t.DueDate >= recurrence.StartDate && t.DueDate <= through)
            .Select(t => t.DueDate)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var existingSet = existing.ToHashSet();
        foreach (var local in db.Tasks.Local.Where(t => t.TaskRecurrenceId == recurrence.Id))
        {
            existingSet.Add(local.DueDate);
        }

        var zone = zones.For(recurrence.FacilityId);
        var added = 0;
        foreach (var dueDate in desired)
        {
            if (!existingSet.Add(dueDate))
            {
                continue;
            }

            db.Tasks.Add(new TaskRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = recurrence.OrganizationId,
                FacilityId = recurrence.FacilityId,
                TaskRecurrenceId = recurrence.Id,
                TaskNumber = $"tsk-{dueDate:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..6]}",
                Category = recurrence.Category,
                Priority = recurrence.Priority,
                Status = OperationalTaskStatus.Pending,
                Title = recurrence.Title,
                Description = recurrence.Description,
                DueDate = dueDate,
                ScheduledStartAt = FarmClock.ToUtc(dueDate, DefaultStartTime, zone),
                UpdatedByUserId = updatedByUserId,
            });
            added++;
        }

        return added;
    }
}
