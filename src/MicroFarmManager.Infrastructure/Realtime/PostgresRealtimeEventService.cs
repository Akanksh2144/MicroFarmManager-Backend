using System.Threading.Channels;
using MicroFarmManager.Application.Abstractions;
using Microsoft.Extensions.Logging;

namespace MicroFarmManager.Infrastructure.Realtime;

/// <summary>
/// Publishes realtime events through PostgreSQL NOTIFY so they reach stream
/// subscribers on every API instance, whichever process raised them.
/// Publishing only queues the event; <see cref="RealtimeNotifyPublisher"/> sends it.
/// </summary>
public sealed class PostgresRealtimeEventService(
    RealtimeEventHub hub,
    ILogger<PostgresRealtimeEventService> logger) : IRealtimeEventService
{
    private readonly Channel<string> _outgoing = Channel.CreateBounded<string>(new BoundedChannelOptions(1000)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
    });

    internal ChannelReader<string> Outgoing => _outgoing.Reader;

    public void Publish(Guid organizationId, string eventType, object data)
    {
        if (organizationId == Guid.Empty)
        {
            return;
        }

        var payload = RealtimeNotification.Encode(new RealtimeEvent(organizationId, eventType, data, DateTimeOffset.UtcNow));

        if (!RealtimeNotification.FitsInNotify(payload))
        {
            logger.LogWarning("Dropped realtime event {EventType}: payload exceeds the NOTIFY size limit.", eventType);
            return;
        }

        _outgoing.Writer.TryWrite(payload);
    }

    public IAsyncEnumerable<RealtimeEvent> SubscribeAsync(Guid organizationId, CancellationToken cancellationToken) =>
        hub.SubscribeAsync(organizationId, cancellationToken);
}
