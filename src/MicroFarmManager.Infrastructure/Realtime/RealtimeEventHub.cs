using System.Collections.Concurrent;
using System.Threading.Channels;
using MicroFarmManager.Application.Abstractions;
using Microsoft.Extensions.Logging;

namespace MicroFarmManager.Infrastructure.Realtime;

/// <summary>
/// Fans events out to the stream subscribers connected to this process,
/// keyed by organization so one tenant never receives another's events.
/// Registered <see cref="IRealtimeEventObserver"/>s see every event first.
/// </summary>
public sealed class RealtimeEventHub(
    ILogger<RealtimeEventHub> logger,
    IEnumerable<IRealtimeEventObserver>? observers = null)
{
    private const int SubscriberBufferSize = 256;

    private readonly IRealtimeEventObserver[] _observers = observers?.ToArray() ?? [];

    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Guid, Channel<RealtimeEvent>>> _subscribers = new();

    public void Dispatch(RealtimeEvent @event)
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
        // A stalled client must not grow server memory; it loses the oldest events and
        // refetches on reconnect, which it has to do anyway after any gap.
        var channel = Channel.CreateBounded<RealtimeEvent>(new BoundedChannelOptions(SubscriberBufferSize)
        {
            SingleWriter = false,
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest,
        });

        var channels = _subscribers.GetOrAdd(organizationId, _ => new ConcurrentDictionary<Guid, Channel<RealtimeEvent>>());
        channels[subscriberId] = channel;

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
            // The per-organization map is kept even when empty: removing it could
            // orphan a subscriber registering concurrently on the same instance.
            if (channels.TryRemove(subscriberId, out _))
            {
                channel.Writer.TryComplete();
            }

            logger.LogDebug("Subscriber {SubscriberId} unregistered for organization {OrgId}.", subscriberId, organizationId);
        }
    }
}
