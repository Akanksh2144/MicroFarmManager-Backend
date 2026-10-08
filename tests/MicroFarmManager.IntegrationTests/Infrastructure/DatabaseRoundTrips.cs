using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;

namespace MicroFarmManager.IntegrationTests.Infrastructure;

/// <summary>
/// Records the database commands the API sends while serving one request; each Npgsql
/// command or batch is one round trip. The request carries its own trace id, so commands
/// from other tests and background workers are not counted.
/// </summary>
public sealed class DatabaseRoundTrips : IDisposable
{
    private readonly ConcurrentDictionary<ActivityTraceId, ConcurrentQueue<string>> _commands = new();
    private readonly ActivityListener _listener;

    public DatabaseRoundTrips()
    {
        // The API traces commands only under a recorded request activity, so the
        // hosting activity must be sampled as well as Npgsql's.
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name is "Npgsql" or "Microsoft.AspNetCore",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.Source.Name == "Npgsql" && _commands.TryGetValue(activity.TraceId, out var commands))
                {
                    commands.Enqueue(
                        activity.GetTagItem("db.query.text") as string
                        ?? activity.GetTagItem("db.statement") as string
                        ?? activity.DisplayName);
                }
            },
        };
        ActivitySource.AddActivityListener(_listener);
    }

    /// <summary>Sends a GET that must succeed and returns the commands it ran, in order.</summary>
    public async Task<IReadOnlyList<string>> GetAsync(HttpClient client, string url)
    {
        var traceId = ActivityTraceId.CreateRandom();
        var commands = _commands[traceId] = new ConcurrentQueue<string>();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("traceparent", $"00-{traceId}-{ActivitySpanId.CreateRandom()}-01");
            using var response = await client.SendAsync(request);
            await response.AssertStatusAsync(HttpStatusCode.OK);
            return [.. commands];
        }
        finally
        {
            _commands.TryRemove(traceId, out _);
        }
    }

    public void Dispose() => _listener.Dispose();
}
