using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Operations;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Places Tatsoi standing-order deliveries as their cutoffs come within two days. Every replica runs
/// it; each delivery is claimed with an advisory lock and recorded once, so none is placed twice.
/// </summary>
public sealed class StandingOrderWorker(
    ILogger<StandingOrderWorker> logger,
    NpgsqlDataSource dataSource,
    IRealtimeEventService realtime,
    WorkerHeartbeats heartbeats) : BackgroundService
{
    private const string Name = "StandingOrders";
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        heartbeats.Expect(Name, Interval * 3);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var tried = await BuyerStandingOrderEndpoints.PlaceDueAsync(dataSource, realtime, stoppingToken);
                if (tried > 0)
                {
                    logger.LogInformation("Standing orders: tried {Count} deliveries.", tried);
                }

                heartbeats.Succeeded(Name);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                heartbeats.Failed(Name);
                logger.LogError(ex, "Standing order pass failed.");
            }

            try
            {
                await Task.Delay(Interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
