using MicroFarmManager.Api.Orders;
using MicroFarmManager.Infrastructure.Operations;
using Npgsql;

namespace MicroFarmManager.Api.Integrations;

/// <summary>
/// Works out what each brand pays once a month is over. The pages that show it do the same first, so they're right even when
/// this server was asleep on the 1st.
/// </summary>
public sealed class PlatformFeeWorker(
    ILogger<PlatformFeeWorker> logger,
    NpgsqlDataSource dataSource,
    WorkerHeartbeats heartbeats) : BackgroundService
{
    private const string Name = "Brand fees";
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        heartbeats.Expect(Name, Interval * 3);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var allRight = true;
                await PlatformFees.CloseDueAsync(dataSource, (id, exception) =>
                {
                    allRight = false;
                    logger.LogError(exception, "Working out a month for {Organization} failed.", id);
                }, stoppingToken).ConfigureAwait(false);
                if (allRight)
                {
                    heartbeats.Succeeded(Name);
                }
                else
                {
                    heartbeats.Failed(Name);
                }
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                heartbeats.Failed(Name);
                logger.LogError(exception, "Working out what brands pay failed.");
            }

            try
            {
                await Task.Delay(Interval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
