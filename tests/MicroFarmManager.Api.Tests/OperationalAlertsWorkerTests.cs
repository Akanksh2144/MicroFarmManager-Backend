using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class OperationalAlertsWorkerTests
{
    private sealed class CancellingScopeFactory : IServiceScopeFactory
    {
        public int Calls { get; private set; }

        public IServiceScope CreateScope()
        {
            Calls++;
            throw new OperationCanceledException("A database command timed out.");
        }
    }

    private sealed class NoRealtime : IRealtimeEventService
    {
        public void Publish(Guid organizationId, string eventType, object data)
        {
        }

        public IAsyncEnumerable<RealtimeEvent> SubscribeAsync(Guid organizationId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task ACancellationThatIsNotShutdownDoesNotStopTheWorker()
    {
        var scopes = new CancellingScopeFactory();
        using var worker = new OperationalAlertsWorker(NullLogger<OperationalAlertsWorker>.Instance, scopes, new NoRealtime());

        await worker.StartAsync(CancellationToken.None);
        await Task.Delay(200);

        Assert.Equal(1, scopes.Calls);
        Assert.False(worker.ExecuteTask!.IsCompleted);

        await worker.StopAsync(CancellationToken.None);
        Assert.True(worker.ExecuteTask.IsCompletedSuccessfully);
    }
}
