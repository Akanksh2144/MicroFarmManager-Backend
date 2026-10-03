using System.Security.Cryptography;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Push;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class PushDispatcherTests
{
    [Fact]
    public void AFullQueueCountsDroppedEventsAndWarnsOnce()
    {
        using var rsa = RSA.Create(2048);
        using var sender = new FcmSender(
            new FirebaseServiceAccount("test-project", "push@test-project.iam.gserviceaccount.com", rsa.ExportPkcs8PrivateKeyPem(), "http://127.0.0.1:1/token"),
            NullLogger<FcmSender>.Instance);
        using var dataSource = NpgsqlDataSource.Create("Host=127.0.0.1;Database=unused");
        var logger = new CapturingLogger();
        using var dispatcher = new PushDispatcher(dataSource, sender, logger);
        var organizationId = Guid.NewGuid();

        for (var i = 0; i < 2000; i++)
        {
            dispatcher.OnEvent(new RealtimeEvent(organizationId, "order.updated", new { }, DateTimeOffset.UtcNow));
        }

        Assert.Equal(0, dispatcher.DroppedEvents);

        for (var i = 0; i < 1030; i++)
        {
            dispatcher.OnEvent(new RealtimeEvent(organizationId, AlertCreatedEvent.EventType, new { title = "secret title" }, DateTimeOffset.UtcNow));
        }

        Assert.Equal(6, dispatcher.DroppedEvents);
        var warning = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("dropped", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret title", warning.Message, StringComparison.Ordinal);
    }

    private sealed class CapturingLogger : ILogger<PushDispatcher>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
