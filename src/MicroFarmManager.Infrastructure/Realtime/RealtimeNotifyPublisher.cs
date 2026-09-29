using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Infrastructure.Realtime;

/// <summary>
/// Sends queued realtime events to PostgreSQL with pg_notify.
/// </summary>
public sealed class RealtimeNotifyPublisher(
    PostgresRealtimeEventService events,
    NpgsqlDataSource dataSource,
    ILogger<RealtimeNotifyPublisher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var reader = events.Outgoing;

        try
        {
            while (await reader.WaitToReadAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    await using var connection = await dataSource.OpenConnectionAsync(stoppingToken).ConfigureAwait(false);
                    await using var command = new NpgsqlCommand("SELECT pg_notify(@channel, @payload)", connection);
                    command.Parameters.AddWithValue("channel", NpgsqlDbType.Text, RealtimeNotification.Channel);
                    var payload = command.Parameters.Add("payload", NpgsqlDbType.Text);

                    while (reader.TryRead(out var next))
                    {
                        payload.Value = next;
                        await command.ExecuteNonQueryAsync(stoppingToken).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Failed to send realtime events to PostgreSQL.");
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
