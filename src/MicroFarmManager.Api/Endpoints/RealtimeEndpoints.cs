using MicroFarmManager.Api.Security;
using System.Text.Json;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;

namespace MicroFarmManager.Api.Endpoints;

public static class RealtimeEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapRealtimeEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/realtime").RequireAuthorization();

        group.MapGet("/stream", async (
            HttpContext context,
            [FromServices] ITenantContext tenant,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            var response = context.Response;
            response.Headers.ContentType = "text/event-stream; charset=utf-8";
            response.Headers.CacheControl = "no-cache, no-transform";
            response.Headers["Connection"] = "keep-alive";
            response.Headers["X-Accel-Buffering"] = "no";

            // 1. Initial connection handshake
            await response.WriteAsync($"event: connected\ndata: {{\"status\":\"connected\",\"farmId\":\"{tenant.FarmId.Value}\"}}\n\n", cancellationToken).ConfigureAwait(false);
            await response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);

            using var pingTimer = new PeriodicTimer(TimeSpan.FromSeconds(15));
            var eventsEnumerator = realtime.SubscribeAsync(tenant.FarmId.Value, cancellationToken).GetAsyncEnumerator(cancellationToken);

            try
            {
                var nextEventTask = eventsEnumerator.MoveNextAsync().AsTask();
                var nextPingTask = pingTimer.WaitForNextTickAsync(cancellationToken).AsTask();

                while (!cancellationToken.IsCancellationRequested)
                {
                    var completedTask = await Task.WhenAny(nextEventTask, nextPingTask).ConfigureAwait(false);

                    if (completedTask == nextPingTask)
                    {
                        if (!await nextPingTask.ConfigureAwait(false))
                        {
                            break;
                        }

                        // Send SSE comment as keep-alive heartbeat
                        await response.WriteAsync(": keepalive\n\n", cancellationToken).ConfigureAwait(false);
                        await response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);

                        nextPingTask = pingTimer.WaitForNextTickAsync(cancellationToken).AsTask();
                    }
                    else if (completedTask == nextEventTask)
                    {
                        var hasMore = await nextEventTask.ConfigureAwait(false);
                        if (!hasMore)
                        {
                            break;
                        }

                        var current = eventsEnumerator.Current;
                        var payloadJson = JsonSerializer.Serialize(current.Data, JsonOptions);
                        var sseChunk = $"event: {current.EventType}\ndata: {payloadJson}\n\n";

                        await response.WriteAsync(sseChunk, cancellationToken).ConfigureAwait(false);
                        await response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);

                        nextEventTask = eventsEnumerator.MoveNextAsync().AsTask();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Client closed SSE stream
            }
            finally
            {
                await eventsEnumerator.DisposeAsync().ConfigureAwait(false);
            }
        })
        .WithName("StreamRealtimeEvents")
        .RequireRateLimiting(RateLimiting.Realtime);

        return app;
    }
}
