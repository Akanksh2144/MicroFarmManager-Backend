using MicroFarmManager.Infrastructure.Operations;
using Npgsql;

namespace MicroFarmManager.Api.Integrations;

/// <summary>
/// Asks Razorpay about refunds it hasn't finished, in case its message never comes. The database hands out each
/// one to a single server at a time, soon after it was made and then less and less often.
/// </summary>
public sealed class RefundCheckWorker(
    ILogger<RefundCheckWorker> logger,
    IServiceScopeFactory scopeFactory,
    WorkerHeartbeats heartbeats) : BackgroundService
{
    private const string Name = "Refunds";
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        heartbeats.Expect(Name, Interval * 10);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                await CheckDueAsync(
                    scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>(),
                    scope.ServiceProvider.GetRequiredService<GatewayRefunds>(),
                    stoppingToken).ConfigureAwait(false);
                heartbeats.Succeeded(Name);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                heartbeats.Failed(Name);
                logger.LogError(exception, "Checking refunds with Razorpay failed.");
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

    public static async Task<int> CheckDueAsync(NpgsqlDataSource dataSource, GatewayRefunds refunds, CancellationToken cancellationToken)
    {
        var due = new List<GatewayRefundPart>();
        await using (var claim = dataSource.CreateCommand("""
            select refund_payment_id, organization_id, order_id, status, amount, gateway_payment_id, gateway_refund_id
            from private.claim_refund_checks()
            """))
        {
            await using var reader = await claim.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                due.Add(new GatewayRefundPart(
                    reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3), reader.GetDecimal(4), reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6)));
            }
        }

        foreach (var part in due)
        {
            await refunds.CheckAsync(part, cancellationToken).ConfigureAwait(false);
        }

        return due.Count;
    }
}
