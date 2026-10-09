using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace MicroFarmManager.Infrastructure.Operations;

/// <summary>
/// What each background worker last did, so a stuck or failing worker shows up in
/// <c>/health</c> and the Sentry heartbeat instead of only in the logs. Keys are a
/// worker name, or a worker and farm (<c>QuickBooks:{farmId}</c>) for per-farm work.
/// </summary>
public sealed class WorkerHeartbeats(TimeProvider clock)
{
    /// <summary>Failures in a row before a worker logs at Error and counts as failing.</summary>
    public const int AlertAfter = 3;

    private readonly ConcurrentDictionary<string, WorkerState> _states = new();
    private readonly ConcurrentDictionary<string, TimeSpan> _expected = new();

    /// <summary>
    /// Marks <paramref name="worker"/> as one that must succeed at least every
    /// <paramref name="maxQuiet"/>; a longer silence counts as failing.
    /// </summary>
    public void Expect(string worker, TimeSpan maxQuiet)
    {
        _expected[worker] = maxQuiet;
        _states.TryAdd(worker, new WorkerState(clock.GetUtcNow(), null, 0));
    }

    public void Succeeded(string worker) =>
        _states[worker] = new WorkerState(clock.GetUtcNow(), clock.GetUtcNow(), 0);

    /// <summary>Records a failure and returns how many happened in a row.</summary>
    public int Failed(string worker) =>
        _states.AddOrUpdate(
            worker,
            _ => new WorkerState(clock.GetUtcNow(), null, 1),
            (_, state) => state with { ConsecutiveFailures = state.ConsecutiveFailures + 1 })
            .ConsecutiveFailures;

    /// <summary>Workers that are failing now: too many failures in a row, or silent too long.</summary>
    public IReadOnlyList<string> Failing()
    {
        var now = clock.GetUtcNow();
        var failing = new List<string>();
        foreach (var (worker, state) in _states)
        {
            var quietSince = state.LastSuccess ?? state.Since;
            if (state.ConsecutiveFailures >= AlertAfter
                || (_expected.TryGetValue(worker, out var maxQuiet) && now - quietSince > maxQuiet))
            {
                failing.Add(worker);
            }
        }

        failing.Sort(StringComparer.Ordinal);
        return failing;
    }

    private sealed record WorkerState(DateTimeOffset Since, DateTimeOffset? LastSuccess, int ConsecutiveFailures);
}

public static class WorkerHeartbeatLogging
{
    /// <summary>
    /// Logs a worker failure at Warning, or at Error (which reaches Sentry) once it has
    /// failed <see cref="WorkerHeartbeats.AlertAfter"/> times in a row.
    /// </summary>
    public static void LogWorkerFailure(
        this ILogger logger, WorkerHeartbeats heartbeats, string worker, Exception exception, string message)
    {
        var failures = heartbeats.Failed(worker);
        var level = failures >= WorkerHeartbeats.AlertAfter ? LogLevel.Error : LogLevel.Warning;
#pragma warning disable CA2254 // The message is a fixed string per call site.
        logger.Log(level, exception, message + " ({Worker}: {Failures} failures in a row)", worker, failures);
#pragma warning restore CA2254
    }
}
