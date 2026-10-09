using MicroFarmManager.Infrastructure.Operations;
using Npgsql;

namespace MicroFarmManager.Api.Integrations;

/// <summary>
/// Syncs every farm that has QuickBooks auto-sync on. Each farm's run takes an
/// advisory lock, so replicas and "Sync now" never send the same order twice.
/// </summary>
public sealed class QuickBooksSyncWorker(
    ILogger<QuickBooksSyncWorker> logger,
    IServiceScopeFactory scopeFactory,
    NpgsqlDataSource dataSource,
    QuickBooksOAuth oauth,
    WorkerHeartbeats heartbeats) : BackgroundService
{
    private const string Name = "QuickBooks";
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!oauth.IsConfigured)
        {
            return;
        }

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SyncAllAsync(stoppingToken).ConfigureAwait(false);
                heartbeats.Succeeded(Name);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                heartbeats.Failed(Name);
                logger.LogError(ex, "QuickBooks sync pass failed.");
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
    }

    private async Task SyncAllAsync(CancellationToken cancellationToken)
    {
        var farms = new List<Guid>();
        await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                select organization_id from public.quickbooks_connections
                where auto_sync and not needs_reconnect and income_account_id is not null
                order by last_synced_at nulls first
                """;
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                farms.Add(reader.GetGuid(0));
            }
        }

        foreach (var farm in farms)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var sync = scope.ServiceProvider.GetRequiredService<QuickBooksSync>();
                await sync.SyncAsync(farm, cancellationToken).ConfigureAwait(false);
                heartbeats.Succeeded($"{Name}:{farm}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWorkerFailure(heartbeats, $"{Name}:{farm}", ex, "QuickBooks sync failed for a farm.");
            }
        }
    }
}
