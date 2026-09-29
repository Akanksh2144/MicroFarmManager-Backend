using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MicroFarmManager.Infrastructure.Operations;

/// <summary>
/// Operational monitoring worker: periodically scans every farm for overdue batches,
/// pending order cutoffs, and expiring packaged stock, writing actionable alerts
/// to the database and broadcasting events to connected operators.
/// Every replica runs it; the scanner's advisory lock lets one pass run at a time.
/// </summary>
public sealed class OperationalAlertsWorker(
    ILogger<OperationalAlertsWorker> logger,
    IServiceScopeFactory scopeFactory,
    IRealtimeEventService realtime) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Operational alerts worker started.");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PerformOperationalCheckAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Error occurred during operational worker pass.");
            }

            try
            {
                await Task.Delay(Interval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        logger.LogInformation("Operational alerts worker stopped.");
    }

    private async Task PerformOperationalCheckAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MicroFarmDbContext>();

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        if (!await OperationalAlertScanner.TryLockAsync(db, cancellationToken).ConfigureAwait(false))
        {
            logger.LogDebug("Another replica is running the operational pass; skipping.");
            return;
        }

        var alerts = await OperationalAlertScanner.ScanAsync(db, organizationId: null, DateTimeOffset.UtcNow, cancellationToken)
            .ConfigureAwait(false);

        if (alerts.Count > 0)
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        foreach (var alert in alerts)
        {
            realtime.Publish(alert.OrganizationId, "alert.created", new
            {
                alertId = alert.Id,
                alertType = alert.AlertType,
                severity = alert.Severity,
                title = alert.Title,
                message = alert.Message,
            });
        }

        logger.LogInformation("Operational pass complete. New alerts: {AlertCount}.", alerts.Count);
    }
}
