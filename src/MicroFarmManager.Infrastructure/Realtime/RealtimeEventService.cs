using System.Collections.Concurrent;
using System.Threading.Channels;
using MicroFarmManager.Application.Abstractions;
using Microsoft.Extensions.Logging;

namespace MicroFarmManager.Infrastructure.Realtime;

public sealed class RealtimeEventService(ILogger<RealtimeEventService> logger) : IRealtimeEventService
{
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Guid, Channel<RealtimeEvent>>> _subscribers = new();

    public void Publish(Guid organizationId, string eventType, object data)
    {
        if (organizationId == Guid.Empty)
        {
            return;
        }

        if (!_subscribers.TryGetValue(organizationId, out var channels) || channels.IsEmpty)
        {
            return;
        }

        var @event = new RealtimeEvent(organizationId, eventType, data, DateTimeOffset.UtcNow);

        foreach (var (subscriberId, channel) in channels)
        {
            if (!channel.Writer.TryWrite(@event))
            {
                logger.LogWarning("Failed to write realtime event {EventType} to subscriber {SubscriberId}.", eventType, subscriberId);
            }
        }
    }

    public async IAsyncEnumerable<RealtimeEvent> SubscribeAsync(
        Guid organizationId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var subscriberId = Guid.NewGuid();
        var channel = Channel.CreateUnbounded<RealtimeEvent>(new UnboundedChannelOptions
        {
            SingleWriter = false,
            SingleReader = true,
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
            if (channels.TryRemove(subscriberId, out _))
            {
                channel.Writer.TryComplete();
            }

            if (channels.IsEmpty)
            {
                _subscribers.TryRemove(organizationId, out _);
            }

            logger.LogDebug("Subscriber {SubscriberId} unregistered for organization {OrgId}.", subscriberId, organizationId);
        }
    }
}
