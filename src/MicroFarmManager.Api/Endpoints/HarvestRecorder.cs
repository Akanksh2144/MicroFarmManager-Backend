using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MicroFarmManager.Api.Endpoints;

public sealed record HarvestEntry(
    int TraysHarvested,
    decimal GrossYieldGrams,
    decimal CullWasteGrams,
    HarvestQualityGrade QualityGrade = HarvestQualityGrade.GradeA,
    bool IsWashed = false,
    decimal? WashWaterSanitizerPpm = null,
    decimal? PostHarvestTempCelsius = null,
    DateTimeOffset? HarvestedAt = null,
    string? Notes = null);

/// <summary>
/// The one place a harvest is recorded. Every harvest writes an immutable
/// harvest log (the traceability record packaged stock points at) and rolls
/// its yield into the batch, whichever endpoint the grower used.
/// </summary>
internal static class HarvestRecorder
{
    /// <summary>Trays still to harvest on the batch, counting earlier partial harvests.</summary>
    public static async Task<int> RemainingTraysAsync(
        MicroFarmDbContext db,
        BatchRecord batch,
        CancellationToken cancellationToken)
    {
        var harvested = await HarvestedTraysAsync(db, batch, cancellationToken).ConfigureAwait(false);
        return Math.Max(0, TrayTarget(batch) - harvested);
    }

    /// <summary>
    /// Adds the harvest log, updates the batch and closes its open harvest tasks.
    /// The batch completes when <paramref name="closeBatch"/> is set or every
    /// tray has now been harvested. The caller saves.
    /// </summary>
    public static async Task<HarvestLogRecord> RecordAsync(
        MicroFarmDbContext db,
        BatchRecord batch,
        HarvestEntry entry,
        Guid? userId,
        bool closeBatch,
        CancellationToken cancellationToken)
    {
        var previousTrays = await HarvestedTraysAsync(db, batch, cancellationToken).ConfigureAwait(false);
        var harvestedAt = entry.HarvestedAt ?? DateTimeOffset.UtcNow;
        var gross = Math.Round(entry.GrossYieldGrams, 1);
        var cull = Math.Round(entry.CullWasteGrams, 1);

        var log = new HarvestLogRecord
        {
            Id = Guid.NewGuid(),
            OrganizationId = batch.OrganizationId,
            FacilityId = batch.FacilityId,
            BatchId = batch.Id,
            HarvestLotNumber = $"HL-{batch.BatchNumber}-{harvestedAt:yyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..4]}",
            TraysHarvested = entry.TraysHarvested,
            GrossYieldGrams = gross,
            CullWasteGrams = cull,
            QualityGrade = entry.QualityGrade,
            IsWashed = entry.IsWashed,
            WashWaterSanitizerPpm = entry.IsWashed ? entry.WashWaterSanitizerPpm : null,
            PostHarvestTempCelsius = entry.PostHarvestTempCelsius,
            HarvestedAt = harvestedAt,
            HarvestedByUserId = userId,
            Notes = string.IsNullOrWhiteSpace(entry.Notes) ? null : entry.Notes.Trim(),
            CreatedAt = harvestedAt,
        };

        db.HarvestLogs.Add(log);

        batch.ActualHarvestAt = harvestedAt;
        batch.ActualYieldTotalGrams = (batch.ActualYieldTotalGrams ?? 0) + (gross - cull);
        batch.WasteGrams = (batch.WasteGrams ?? 0) + cull;

        if (closeBatch || previousTrays + entry.TraysHarvested >= TrayTarget(batch))
        {
            batch.Status = BatchStatus.Completed;
            batch.CompletedAt = harvestedAt;
        }
        else
        {
            batch.Status = BatchStatus.Harvesting;
        }

        var harvestTasks = await db.Tasks
            .Where(t => t.BatchId == batch.Id
                && t.Category == TaskCategory.Harvest
                && t.Status != OperationalTaskStatus.Completed)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var task in harvestTasks)
        {
            task.Status = OperationalTaskStatus.Completed;
            task.CompletedAt = harvestedAt;
            task.CompletedByUserId = userId ?? task.CompletedByUserId;
        }

        return log;
    }

    private static int TrayTarget(BatchRecord batch) => batch.TrayCountStarted ?? batch.TrayCountPlanned;

    private static Task<int> HarvestedTraysAsync(
        MicroFarmDbContext db,
        BatchRecord batch,
        CancellationToken cancellationToken) =>
        db.HarvestLogs
            .Where(log => log.BatchId == batch.Id)
            .SumAsync(log => log.TraysHarvested, cancellationToken);
}
