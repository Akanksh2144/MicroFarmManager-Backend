using MicroFarmManager.Application.Abstractions;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Places Tatsoi standing-order deliveries as their cutoffs come within two days. Every replica runs
/// it; each delivery is claimed with an advisory lock and recorded once, so none is placed twice.
/// </summary>
public sealed class StandingOrderWorker(
    ILogger<StandingOrderWorker> logger,
    NpgsqlDataSource dataSource,
    IRealtimeEventService realtime) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var tried = await BuyerStandingOrderEndpoints.PlaceDueAsync(dataSource, realtime, stoppingToken);
                if (tried > 0)
                {
                    logger.LogInformation("Standing orders: tried {Count} deliveries.", tried);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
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
