using System.Security.Claims;
using System.Text.Json;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Realtime;
using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.AspNetCore.Mvc;

namespace MicroFarmManager.Api.Endpoints;

public static class RealtimeEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(15);

    /// <summary>Membership is re-read every this many keep-alives (one minute).</summary>
    private const int MembershipRecheckEvery = 4;

    public static IEndpointRouteBuilder MapRealtimeEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/realtime").RequireAuthorization().RequireActiveMember();

        group.MapPost("/ticket", (
            ClaimsPrincipal user,
            [FromServices] ITenantContext tenant,
            [FromServices] RealtimeTicketStore tickets) =>
        {
            if (TokenExpiry(user) is { } tokenExpiresAt && tokenExpiresAt <= DateTimeOffset.UtcNow)
            {
                return Results.Unauthorized();
            }

            if (tickets.Issue(user, tenant.FarmId.Value) is not { } issued)
            {
                return Results.Problem(
                    title: "Busy, please retry",
                    detail: "Too many realtime connections are being opened. Try again shortly.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            return Results.Ok(new RealtimeTicketResponse(issued.Ticket, issued.ExpiresAt));
        })
        .WithName("CreateRealtimeTicket");

        group.MapGet("/stream", async (
            HttpContext context,
            [FromServices] ITenantContext tenant,
            [FromServices] IRealtimeEventService realtime,
            [FromServices] IPermissionChecker permissions,
            [FromServices] IHostApplicationLifetime lifetime,
            CancellationToken requestAborted) =>
        {
            var farmId = tenant.FarmId.Value;

            // The stream outlives the request's token check, so it ends when the token
            // expires; the client reconnects with a fresh token.
            using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, lifetime.ApplicationStopping);
            var tokenExpired = false;
            if (TokenExpiry(context.User) is { } expiresAt)
            {
                var remaining = expiresAt - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    return Results.Unauthorized();
                }

                streamCts.CancelAfter(remaining);
                streamCts.Token.Register(() => tokenExpired = !requestAborted.IsCancellationRequested
                    && !lifetime.ApplicationStopping.IsCancellationRequested);
            }

            var token = streamCts.Token;
            var response = context.Response;
            response.Headers.ContentType = "text/event-stream; charset=utf-8";
            response.Headers.CacheControl = "no-cache, no-transform";
            response.Headers["X-Accel-Buffering"] = "no";

            var facilityScope = await FacilityAccess.GetScopeAsync(permissions, token).ConfigureAwait(false);
            var events = realtime.SubscribeAsync(farmId, token).GetAsyncEnumerator(token);
            using var pingTimer = new PeriodicTimer(KeepAliveInterval);
            Task<bool>? nextEvent = null;
            string? closingEvent = null;

            try
            {
                await WriteAsync(response, $"event: connected\ndata: {{\"status\":\"connected\",\"farmId\":\"{farmId}\"}}\n\n", token).ConfigureAwait(false);

                nextEvent = events.MoveNextAsync().AsTask();
                var nextPing = pingTimer.WaitForNextTickAsync(token).AsTask();
                var pings = 0;

                while (true)
                {
                    var completed = await Task.WhenAny(nextEvent, nextPing).ConfigureAwait(false);

                    if (completed == nextPing)
                    {
                        if (!await nextPing.ConfigureAwait(false))
                        {
                            break;
                        }

                        if (++pings % MembershipRecheckEvery == 0)
                        {
                            permissions.Invalidate();
                            if (!await permissions.IsActiveMemberAsync(token).ConfigureAwait(false))
                            {
                                closingEvent = "revoked";
                                break;
                            }

                            facilityScope = await FacilityAccess.GetScopeAsync(permissions, token).ConfigureAwait(false);
                        }

                        await WriteAsync(response, ": keepalive\n\n", token).ConfigureAwait(false);
                        nextPing = pingTimer.WaitForNextTickAsync(token).AsTask();
                    }
                    else
                    {
                        if (!await nextEvent.ConfigureAwait(false))
                        {
                            break;
                        }

                        var current = events.Current;
                        if (facilityScope.AllowsOptional(RealtimeEventFacility.Of(current)))
                        {
                            var payloadJson = JsonSerializer.Serialize(current.Data, JsonOptions);
                            await WriteAsync(response, $"event: {current.EventType}\ndata: {payloadJson}\n\n", token).ConfigureAwait(false);
                        }

                        nextEvent = events.MoveNextAsync().AsTask();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                if (tokenExpired)
                {
                    closingEvent = "expired";
                }
            }
            finally
            {
                await streamCts.CancelAsync().ConfigureAwait(false);
                if (nextEvent is not null)
                {
                    try
                    {
                        await nextEvent.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }

                await events.DisposeAsync().ConfigureAwait(false);
            }

            if (closingEvent is not null && !requestAborted.IsCancellationRequested)
            {
                try
                {
                    await WriteAsync(response, $"event: {closingEvent}\ndata: {{}}\n\n", requestAborted).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }

            return Results.Empty;
        })
        .WithName("StreamRealtimeEvents")
        .DisableRequestTimeout();

        return app;
    }

    private static async Task WriteAsync(HttpResponse response, string chunk, CancellationToken cancellationToken)
    {
        await response.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
        await response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static DateTimeOffset? TokenExpiry(ClaimsPrincipal user) =>
        long.TryParse(user.FindFirstValue("exp"), out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;
}

public sealed record RealtimeTicketResponse(string Ticket, DateTimeOffset ExpiresAt);
