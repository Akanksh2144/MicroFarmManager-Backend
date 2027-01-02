using MicroFarmManager.Api.Orders;
using MicroFarmManager.Infrastructure.Operations;
using Npgsql;

namespace MicroFarmManager.Api.Integrations;

/// <summary>
/// Works out what each brand pays once a month is over, makes its bill, reminds its owner while it isn't paid, and sends the
/// emails. The pages that show a bill do the first three too, so they're right even when this server was asleep.
/// </summary>
public sealed class PlatformFeeWorker(
    ILogger<PlatformFeeWorker> logger,
    NpgsqlDataSource dataSource,
    IServiceScopeFactory scopes,
    IConfiguration configuration,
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
                await using (var connection = await dataSource.OpenConnectionAsync(stoppingToken).ConfigureAwait(false))
                {
                    await BillNotices.MakeDueAsync(connection, null, null, stoppingToken).ConfigureAwait(false);
                }

                await using (var scope = scopes.CreateAsyncScope())
                {
                    var (email, webUrl) = (scope.ServiceProvider.GetRequiredService<IEmailSender>(), SupabaseInviteEmailSender.WebUrl(configuration));
                    void Failed(Guid id, Exception exception)
                    {
                        allRight = false;
                        logger.LogError(exception, "Emailing a brand about bill or notice {Id} failed.", id);
                    }

                    await PlatformBills.EmailDueAsync(dataSource, email, webUrl, Failed, stoppingToken).ConfigureAwait(false);
                    await BillNotices.EmailDueAsync(dataSource, email, webUrl, null, Failed, stoppingToken).ConfigureAwait(false);
                }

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
