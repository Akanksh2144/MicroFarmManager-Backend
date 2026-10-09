using MicroFarmManager.Infrastructure.Operations;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MicroFarmManager.Infrastructure.Realtime;

/// <summary>
/// Holds one connection that LISTENs for realtime events and hands them to the
/// local hub. Requires a session-level connection: PgBouncer/Supavisor
/// transaction pooling (port 6543) does not deliver notifications.
/// </summary>
public sealed class RealtimeNotifyListener(
    RealtimeEventHub hub,
    NpgsqlDataSource dataSource,
    ILogger<RealtimeNotifyListener> logger,
    WorkerHeartbeats? heartbeats = null) : BackgroundService
{
    private const string Name = "RealtimeListener";
    private readonly WorkerHeartbeats _heartbeats = heartbeats ?? new WorkerHeartbeats(TimeProvider.System);

    private static readonly TimeSpan IdleProbeInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var retryDelay = TimeSpan.FromSeconds(1);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var connection = await dataSource.OpenConnectionAsync(stoppingToken).ConfigureAwait(false);
                connection.Notification += OnNotification;

                await using (var listen = new NpgsqlCommand($"LISTEN {RealtimeNotification.Channel}", connection))
                {
                    await listen.ExecuteNonQueryAsync(stoppingToken).ConfigureAwait(false);
                }

                logger.LogInformation("Listening for realtime events on channel {Channel}.", RealtimeNotification.Channel);
                retryDelay = TimeSpan.FromSeconds(1);
                _heartbeats.Succeeded(Name);

                while (!stoppingToken.IsCancellationRequested)
                {
                    // A dropped connection can sit silently in WaitAsync, so an idle
                    // period is followed by a round trip that fails fast if it is gone.
                    if (!await connection.WaitAsync(IdleProbeInterval, stoppingToken).ConfigureAwait(false))
                    {
                        await using var probe = new NpgsqlCommand("SELECT 1", connection);
                        await probe.ExecuteNonQueryAsync(stoppingToken).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWorkerFailure(_heartbeats, Name, ex, $"Realtime listener connection lost; reconnecting in {retryDelay}.");

                try
                {
                    await Task.Delay(retryDelay, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                retryDelay = TimeSpan.FromTicks(Math.Min(retryDelay.Ticks * 2, MaxRetryDelay.Ticks));
            }
        }
    }

    private void OnNotification(object sender, NpgsqlNotificationEventArgs args)
    {
        if (RealtimeNotification.TryDecode(args.Payload, out var @event))
        {
            hub.Dispatch(@event);
        }
        else
        {
            logger.LogWarning("Ignored malformed realtime notification on channel {Channel}.", args.Channel);
        }
    }
}
