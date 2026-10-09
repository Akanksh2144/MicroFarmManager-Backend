using MicroFarmManager.Infrastructure.Operations;

namespace MicroFarmManager.Api.Hosting;

/// <summary>
/// Checks in to the Sentry cron monitor <c>api-workers</c> every five minutes: OK while
/// every background worker is healthy, error while one is failing. A crashed or frozen
/// API stops checking in at all, which Sentry reports as a missed check-in.
/// </summary>
public sealed class WorkerHeartbeatReporter(WorkerHeartbeats heartbeats, ILogger<WorkerHeartbeatReporter> logger) : BackgroundService
{
    public const string MonitorSlug = "api-workers";
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        IReadOnlyList<string> lastFailing = [];
        using var timer = new PeriodicTimer(Interval);
        do
        {
            var failing = heartbeats.Failing();
            if (failing.Count > 0 && !failing.SequenceEqual(lastFailing))
            {
                logger.LogError("Background workers failing: {Workers}.", string.Join(", ", failing));
            }
            else if (failing.Count == 0 && lastFailing.Count > 0)
            {
                logger.LogInformation("Background workers recovered.");
            }

            lastFailing = failing;

            if (SentrySdk.IsEnabled)
            {
                SentrySdk.CaptureCheckIn(
                    MonitorSlug,
                    failing.Count == 0 ? CheckInStatus.Ok : CheckInStatus.Error,
                    configureMonitorOptions: options =>
                    {
                        options.Interval(5, SentryMonitorInterval.Minute);
                        options.CheckInMargin = TimeSpan.FromMinutes(5);
                        options.FailureIssueThreshold = 2;
                        options.RecoveryThreshold = 1;
                    });
            }
        }
        while (await WaitAsync(timer, stoppingToken).ConfigureAwait(false));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken stoppingToken)
    {
        try
        {
            return await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
