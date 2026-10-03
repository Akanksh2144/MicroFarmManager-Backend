using Npgsql;

namespace MicroFarmManager.Api.Integrations;

/// <summary>
/// Syncs every farm that has Zoho Books auto-sync on. Each farm's run takes an
/// advisory lock, so replicas and "Sync now" never send the same order twice.
/// </summary>
public sealed class ZohoBooksSyncWorker(
    ILogger<ZohoBooksSyncWorker> logger,
    IServiceScopeFactory scopeFactory,
    NpgsqlDataSource dataSource,
    ZohoBooksOAuth oauth) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!oauth.IsConfigured)
        {
            return;
        }

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(45), stoppingToken).ConfigureAwait(false);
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
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Zoho Books sync pass failed.");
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
                select organization_id from public.zoho_books_connections
                where auto_sync and not needs_reconnect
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
                var sync = scope.ServiceProvider.GetRequiredService<ZohoBooksSync>();
                await sync.SyncAsync(farm, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Zoho Books sync failed for farm {FarmId}.", farm);
            }
        }
    }
}
