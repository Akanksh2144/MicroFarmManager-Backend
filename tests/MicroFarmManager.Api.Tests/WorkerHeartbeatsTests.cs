using MicroFarmManager.Infrastructure.Operations;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class WorkerHeartbeatsTests
{
    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 10, 9, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<LogLevel> Levels { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Levels.Add(logLevel);
    }

    [Fact]
    public void AWorkerFailsOnlyAfterRepeatedFailuresAndRecoversOnSuccess()
    {
        var heartbeats = new WorkerHeartbeats(new ManualClock());

        heartbeats.Failed("BuyerPush");
        heartbeats.Failed("BuyerPush");
        Assert.Empty(heartbeats.Failing());

        heartbeats.Failed("BuyerPush");
        Assert.Equal(["BuyerPush"], heartbeats.Failing());

        heartbeats.Succeeded("BuyerPush");
        Assert.Empty(heartbeats.Failing());
    }

    [Fact]
    public void AnExpectedWorkerThatGoesQuietCountsAsFailing()
    {
        var clock = new ManualClock();
        var heartbeats = new WorkerHeartbeats(clock);
        heartbeats.Expect("OperationalAlerts", TimeSpan.FromMinutes(20));

        clock.Now += TimeSpan.FromMinutes(19);
        Assert.Empty(heartbeats.Failing());

        clock.Now += TimeSpan.FromMinutes(2);
        Assert.Equal(["OperationalAlerts"], heartbeats.Failing());

        heartbeats.Succeeded("OperationalAlerts");
        Assert.Empty(heartbeats.Failing());
    }

    [Fact]
    public void FailuresLogAtWarningUntilTheyRepeatThenAtError()
    {
        var heartbeats = new WorkerHeartbeats(new ManualClock());
        var logger = new RecordingLogger();

        for (var i = 0; i < 4; i++)
        {
            logger.LogWorkerFailure(heartbeats, "StaffPush", new InvalidOperationException("FCM down"), "Push failed.");
        }

        Assert.Equal([LogLevel.Warning, LogLevel.Warning, LogLevel.Error, LogLevel.Error], logger.Levels);
    }
}
