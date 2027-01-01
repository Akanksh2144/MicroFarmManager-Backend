using MicroFarmManager.Infrastructure.Operations;
using Npgsql;

namespace MicroFarmManager.Api.Integrations;

/// <summary>
/// Keeps every brand's Shopify orders in step. Every few seconds it does what's due: orders to read again, orders Shopify
/// has to hear about, and a look at what changed there, every 5 minutes or as soon as Shopify says something did. What's
/// due is in the database, so nothing is lost when the server stops.
/// </summary>
public sealed class ShopifyOrderWorker(
    ILogger<ShopifyOrderWorker> logger,
    IServiceScopeFactory scopeFactory,
    WorkerHeartbeats heartbeats) : BackgroundService
{
    private const string Name = "Shopify orders";
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    /// <summary>No brand has a store yet, so there's nothing to hurry for.</summary>
    private static readonly TimeSpan QuietInterval = TimeSpan.FromMinutes(1);

    private sealed record Due(Guid ConnectionId, DateTimeOffset? LookAt);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        heartbeats.Expect(Name, QuietInterval * 10);
        var stores = new ShopifyStoreQueue<Due>(
            due => due.ConnectionId, (earlier, later) => later.LookAt is null ? earlier : later,
            (due, token) => KeepInStepAsync(scopeFactory, due, logger, token));
        while (!stoppingToken.IsCancellationRequested)
        {
            var anyStore = true;
            try
            {
                (var due, anyStore) = await FindDueAsync(scopeFactory, stoppingToken).ConfigureAwait(false);
                stores.Add(due, stoppingToken);
                heartbeats.Succeeded(Name);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                heartbeats.Failed(Name);
                logger.LogError(exception, "Keeping orders in step with Shopify failed.");
            }

            try
            {
                await Task.Delay(anyStore ? Interval : QuietInterval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        await stores.FinishAsync().ConfigureAwait(false);
    }

    /// <summary>One round for every store that has something due, until all of them are done.</summary>
    public static async Task RunDueAsync(IServiceScopeFactory scopeFactory, ILogger logger, CancellationToken cancellationToken)
    {
        var (due, _) = await FindDueAsync(scopeFactory, cancellationToken).ConfigureAwait(false);
        await Task.WhenAll(due.Select(store => KeepInStepAsync(scopeFactory, store, logger, cancellationToken))).ConfigureAwait(false);
    }

    /// <summary>Never throws, so one store's trouble doesn't stop the others.</summary>
    private static async Task KeepInStepAsync(IServiceScopeFactory scopeFactory, Due store, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            await scope.ServiceProvider.GetRequiredService<ShopifyOrders>()
                .KeepInStepAsync(store.ConnectionId, store.LookAt, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(exception, "Keeping orders in step with Shopify failed for connection {ConnectionId}.", store.ConnectionId);
            }
        }
    }

    /// <summary>
    /// What's due, and whether any brand has a store. A look is handed out for two minutes, so two servers don't do the
    /// same one and a stopped one is done again. A store that's failing waits for its look, which tries everything again.
    /// </summary>
    private static async Task<(List<Due> Due, bool AnyStore)> FindDueAsync(IServiceScopeFactory scopeFactory, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        await using var find = scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>().CreateCommand("""
            with stores as materialized (
                select c.id, c.orders_failing_since from public.integration_connections c
                where c.provider = 'shopify' and c.location_id is not null and c.disconnected_at is null
            ),
            looks as (
                update public.integration_connections c set orders_look_at = now() + interval '2 minutes'
                where c.id in (
                    select s.id from public.integration_connections s
                    where s.id in (select stores.id from stores) and coalesce(s.orders_look_at, now()) <= now()
                    for no key update skip locked)
                returning c.id, c.orders_look_at
            ),
            due as (
                select m.connection_id from public.integration_order_imports m where m.follow_at <= now() and m.status = 'imported' and m.sales_order_id is not null
                union
                select s.connection_id from public.integration_order_sends s where s.tell_at <= now() and coalesce(s.telling_until, now()) <= now()
            )
            select stores.id, looks.orders_look_at, due.connection_id is not null and stores.orders_failing_since is null
            from stores
            left join looks on looks.id = stores.id
            left join due on due.connection_id = stores.id
            """);
        var found = new List<Due>();
        var anyStore = false;
        await using var reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            anyStore = true;
            var store = new Due(reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1));
            if (store.LookAt is not null || reader.GetBoolean(2))
            {
                found.Add(store);
            }
        }

        return (found, anyStore);
    }
}
