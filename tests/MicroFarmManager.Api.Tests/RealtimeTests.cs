using System.Text.Json;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Realtime;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class RealtimeTests
{
    [Fact]
    public void NotificationRoundTripPreservesEvent()
    {
        var organizationId = Guid.NewGuid();
        var alertId = Guid.NewGuid();
        var sent = new RealtimeEvent(organizationId, "alert.created", new { alertId, severity = "critical" }, DateTimeOffset.UtcNow);

        Assert.True(RealtimeNotification.TryDecode(RealtimeNotification.Encode(sent), out var received));

        Assert.Equal(organizationId, received.OrganizationId);
        Assert.Equal("alert.created", received.EventType);
        Assert.Equal(sent.TimestampUtc, received.TimestampUtc);
        var data = Assert.IsType<JsonElement>(received.Data);
        Assert.Equal(alertId, data.GetProperty("alertId").GetGuid());
        Assert.Equal("critical", data.GetProperty("severity").GetString());
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"organizationId":"00000000-0000-0000-0000-000000000000","eventType":"alert.created","data":{}}""")]
    [InlineData("""{"organizationId":"6f1c2f8e-3b1a-4c55-9d2e-0a4b5c6d7e8f","eventType":"","data":{}}""")]
    public void MalformedNotificationsAreRejected(string payload)
    {
        Assert.False(RealtimeNotification.TryDecode(payload, out _));
    }

    [Fact]
    public async Task HubDeliversOnlyToSubscribersOfTheSameOrganization()
    {
        var hub = new RealtimeEventHub(NullLogger<RealtimeEventHub>.Instance);
        var organizationA = Guid.NewGuid();
        var organizationB = Guid.NewGuid();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var subscriberA = hub.SubscribeAsync(organizationA, cts.Token).GetAsyncEnumerator(cts.Token);
        var subscriberB = hub.SubscribeAsync(organizationB, cts.Token).GetAsyncEnumerator(cts.Token);
        var nextA = subscriberA.MoveNextAsync().AsTask();
        var nextB = subscriberB.MoveNextAsync().AsTask();

        hub.Dispatch(new RealtimeEvent(organizationA, "task.updated", new { }, DateTimeOffset.UtcNow));

        Assert.True(await nextA);
        Assert.Equal(organizationA, subscriberA.Current.OrganizationId);
        Assert.False(nextB.IsCompleted);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => nextB);
        await subscriberA.DisposeAsync();
        await subscriberB.DisposeAsync();
    }

    [Fact]
    public void PublishQueuesEventsAndDropsOversizedPayloads()
    {
        var service = new PostgresRealtimeEventService(
            new RealtimeEventHub(NullLogger<RealtimeEventHub>.Instance),
            NullLogger<PostgresRealtimeEventService>.Instance);
        var organizationId = Guid.NewGuid();

        service.Publish(organizationId, "stock.adjusted", new { note = new string('x', RealtimeNotification.MaxPayloadBytes) });
        service.Publish(Guid.Empty, "stock.adjusted", new { });
        service.Publish(organizationId, "stock.adjusted", new { units = 3 });

        Assert.True(service.Outgoing.TryRead(out var payload));
        Assert.True(RealtimeNotification.TryDecode(payload, out var queued));
        Assert.Equal(organizationId, queued.OrganizationId);
        Assert.False(service.Outgoing.TryRead(out _));
    }
}
