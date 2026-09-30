using System.Collections.Concurrent;
using System.Threading.Channels;
using MicroFarmManager.Application.Abstractions;
using Microsoft.Extensions.Logging;

namespace MicroFarmManager.Infrastructure.Realtime;

/// <summary>
/// Fans realtime events out to the SSE subscribers connected to this process.
/// Published events are queued for <see cref="PostgresRealtimeBridge"/>, which relays them
/// through Postgres NOTIFY so every API instance (and events raised by the worker) reach
/// all connected clients.
/// </summary>
public sealed class RealtimeEventService(
    ILogger<RealtimeEventService> logger,
    IEnumerable<IRealtimeEventObserver> observers) : IRealtimeEventService
{
    private readonly IRealtimeEventObserver[] _observers = observers.ToArray();

    private const int SubscriberBufferSize = 256;
    private const int OutboxSize = 4096;

    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Guid, Channel<RealtimeEvent>>> _subscribers = new();

    private readonly Channel<RealtimeEvent> _outbox = Channel.CreateBounded<RealtimeEvent>(new BoundedChannelOptions(OutboxSize)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
        SingleWriter = false,
    });

    internal ChannelReader<RealtimeEvent> Outbox => _outbox.Reader;

    public void Publish(Guid organizationId, string eventType, object data)
    {
        if (organizationId == Guid.Empty)
        {
            return;
        }

        var @event = new RealtimeEvent(organizationId, eventType, data, DateTimeOffset.UtcNow);
        if (!_outbox.Writer.TryWrite(@event))
        {
            logger.LogWarning("Realtime outbox closed; dropping {EventType}.", eventType);
        }
    }

    internal void DeliverLocal(RealtimeEvent @event)
    {
        foreach (var observer in _observers)
        {
            try
            {
                observer.OnEvent(@event);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Realtime observer {Observer} failed on {EventType}.", observer.GetType().Name, @event.EventType);
            }
        }

        if (!_subscribers.TryGetValue(@event.OrganizationId, out var channels) || channels.IsEmpty)
        {
            return;
        }

        foreach (var (subscriberId, channel) in channels)
        {
            if (!channel.Writer.TryWrite(@event))
            {
                logger.LogWarning("Failed to write realtime event {EventType} to subscriber {SubscriberId}.", @event.EventType, subscriberId);
            }
        }
    }

    public async IAsyncEnumerable<RealtimeEvent> SubscribeAsync(
        Guid organizationId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var subscriberId = Guid.NewGuid();
        var channel = Channel.CreateBounded<RealtimeEvent>(new BoundedChannelOptions(SubscriberBufferSize)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleWriter = false,
            SingleReader = true,
        });

        ConcurrentDictionary<Guid, Channel<RealtimeEvent>> channels;
        lock (_subscribers)
        {
            channels = _subscribers.GetOrAdd(organizationId, _ => new ConcurrentDictionary<Guid, Channel<RealtimeEvent>>());
            channels[subscriberId] = channel;
        }

        logger.LogDebug("Subscriber {SubscriberId} registered for organization {OrgId}.", subscriberId, organizationId);

        try
        {
            while (await channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (channel.Reader.TryRead(out var item))
                {
                    yield return item;
                }
            }
        }
        finally
        {
            lock (_subscribers)
            {
                if (channels.TryRemove(subscriberId, out _))
                {
                    channel.Writer.TryComplete();
                }

                if (channels.IsEmpty)
                {
                    _subscribers.TryRemove(organizationId, out _);
                }
            }

            logger.LogDebug("Subscriber {SubscriberId} unregistered for organization {OrgId}.", subscriberId, organizationId);
        }
    }
}
