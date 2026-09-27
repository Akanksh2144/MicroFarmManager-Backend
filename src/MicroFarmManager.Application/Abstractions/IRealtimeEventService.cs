namespace MicroFarmManager.Application.Abstractions;

public sealed record RealtimeEvent(
    Guid OrganizationId,
    string EventType,
    object Data,
    DateTimeOffset TimestampUtc);

public interface IRealtimeEventService
{
    void Publish(Guid organizationId, string eventType, object data);

    IAsyncEnumerable<RealtimeEvent> SubscribeAsync(Guid organizationId, CancellationToken cancellationToken);
}
