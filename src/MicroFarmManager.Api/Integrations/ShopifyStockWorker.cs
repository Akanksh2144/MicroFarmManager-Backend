using System.Collections.Concurrent;
using MicroFarmManager.Infrastructure.Operations;
using Npgsql;

namespace MicroFarmManager.Api.Integrations;

/// <summary>Tells the worker that Shopify has something to hear, so it doesn't wait for its next look.</summary>
public sealed class ShopifyStockBell
{
    private readonly SemaphoreSlim _rings = new(0);
    private readonly ConcurrentQueue<Guid> _givenBack = new();

    public void Ring() => _rings.Release();

    /// <summary>
    /// What a checkout took and didn't sell. The worker gives it back, because the checkout still holds a database
    /// connection and mustn't wait for another. If the server stops first, the database does it after two minutes.
    /// </summary>
    public void GiveBack(Guid requestId)
    {
        _givenBack.Enqueue(requestId);
        Ring();
    }

    public bool TryNextGivenBack(out Guid requestId) => _givenBack.TryDequeue(out requestId);

    public async Task WaitAsync(TimeSpan longest, CancellationToken cancellationToken)
    {
        await _rings.WaitAsync(longest, cancellationToken);
        while (_rings.Wait(0, CancellationToken.None))
        {
            // One look answers all of them.
        }
    }
}

/// <summary>
/// Keeps one stock count with every Shopify store that shares it. Every 3 seconds it sends what changed here, and every
/// 5 minutes, or as soon as Shopify says something changed, it compares all of it. What's due is in the database, so
/// nothing is lost when the server stops.
/// </summary>
public sealed class ShopifyStockWorker(
    ILogger<ShopifyStockWorker> logger,
    IServiceScopeFactory scopeFactory,
    ShopifyStockBell bell,
    WorkerHeartbeats heartbeats) : BackgroundService
{
    private const string Name = "Shopify stock";
    private const int StoresAtOnce = 4;
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(3);

    /// <summary>Nobody shares stock, so there's nothing to find until the bell rings.</summary>
    private static readonly TimeSpan QuietInterval = TimeSpan.FromMinutes(1);

    /// <summary>What's being done now, by store. A store that answers slowly doesn't hold up the others.</summary>
    private readonly Dictionary<Guid, Task> _busy = [];

    /// <summary>What was found for a store that's still busy, or that has to wait for its turn.</summary>
    private readonly Dictionary<Guid, Due> _next = [];

    private sealed record Due(Guid ConnectionId, DateTimeOffset? LookAt, Guid[] ProductIds)
    {
        public Due And(Due later) => new(ConnectionId, later.LookAt ?? LookAt, [.. ProductIds.Union(later.ProductIds)]);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        heartbeats.Expect(Name, QuietInterval * 10);
        while (!stoppingToken.IsCancellationRequested)
        {
            var isShared = true;
            try
            {
                (var due, isShared) = await FindAsync(scopeFactory, bell, stoppingToken).ConfigureAwait(false);
                StartDue(due, stoppingToken);
                heartbeats.Succeeded(Name);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                heartbeats.Failed(Name);
                logger.LogError(exception, "Keeping stock the same as in Shopify failed.");
            }

            try
            {
                await bell.WaitAsync(isShared || _next.Count > 0 ? Interval : QuietInterval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        // They stop by themselves, and what wasn't done is still due in the database.
        await Task.WhenAll(_busy.Values).ConfigureAwait(false);
    }

    private void StartDue(List<Due> due, CancellationToken stoppingToken)
    {
        foreach (var store in due)
        {
            _next[store.ConnectionId] = _next.TryGetValue(store.ConnectionId, out var waiting) ? waiting.And(store) : store;
        }

        foreach (var done in _busy.Where(store => store.Value.IsCompleted).Select(store => store.Key).ToList())
        {
            _busy.Remove(done);
        }

        foreach (var store in _next.Values.Where(store => !_busy.ContainsKey(store.ConnectionId)).Take(StoresAtOnce - _busy.Count).ToList())
        {
            _next.Remove(store.ConnectionId);
            _busy.Add(store.ConnectionId, KeepInStepAsync(scopeFactory, store, logger, stoppingToken));
        }
    }

    /// <summary>One round for every store that has something due, until all of them are done.</summary>
    public static async Task RunDueAsync(IServiceScopeFactory scopeFactory, ShopifyStockBell bell, ILogger logger, CancellationToken cancellationToken)
    {
        var (due, _) = await FindAsync(scopeFactory, bell, cancellationToken).ConfigureAwait(false);
        await Task.WhenAll(due.Select(store => KeepInStepAsync(scopeFactory, store, logger, cancellationToken))).ConfigureAwait(false);
    }

    /// <summary>Never throws, so one store's trouble doesn't stop the others.</summary>
    private static async Task KeepInStepAsync(IServiceScopeFactory scopeFactory, Due store, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            await scope.ServiceProvider.GetRequiredService<ShopifyStock>()
                .KeepInStepAsync(store.ConnectionId, store.LookAt, store.ProductIds, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(exception, "Keeping stock the same as in Shopify failed for connection {ConnectionId}.", store.ConnectionId);
            }
        }
    }

    /// <summary>What's due, and whether any store shares its stock.</summary>
    private static async Task<(List<Due> Due, bool IsShared)> FindAsync(
        IServiceScopeFactory scopeFactory, ShopifyStockBell bell, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var stock = scope.ServiceProvider.GetRequiredService<ShopifyStock>();
        while (bell.TryNextGivenBack(out var requestId))
        {
            await stock.GiveBackAsync(requestId).ConfigureAwait(false);
        }

        return await FindDueAsync(scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A look is handed out for two minutes, so two servers don't do the same one and a stopped one is done again.
    /// A store that's failing waits for its look, which tries everything again.
    /// </summary>
    private static async Task<(List<Due> Due, bool IsShared)> FindDueAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        await using var find = dataSource.CreateCommand("""
            with forgotten as materialized (select private.tell_forgotten_takes()),
            shared as materialized (
                select c.id, c.organization_id, c.stock_failing_since, c.stock_look_at
                from public.integration_connections c, forgotten
                where c.stock_shared_at is not null and c.stock_paused_at is null
            ),
            looks as (
                update public.integration_connections c set stock_look_at = now() + interval '2 minutes'
                where c.id in (
                    select s.id from public.integration_connections s
                    where s.id in (select shared.id from shared) and s.stock_look_at <= now()
                    for no key update skip locked)
                returning c.id, c.stock_look_at
            ),
            moved as (
                select shared.id, array_agg(distinct k.product_id) as product_ids
                from shared
                join public.packaged_stock_transactions t
                    on t.organization_id = shared.organization_id and t.transacted_at > now() - interval '30 seconds'
                join public.packaged_stock k on k.id = t.packaged_stock_id
                group by shared.id
            ),
            told as (
                select shared.id, array_agg(i.product_id) as product_ids
                from shared
                join public.integration_shop_items i on i.connection_id = shared.id
                where i.product_id is not null and i.stock_told_at > now() - interval '30 seconds'
                group by shared.id
            ),
            unanswered as (
                select distinct q.connection_id as id from public.integration_stock_requests q
                where q.try_at <= now() and q.created_at > now() - interval '23 hours'
            )
            select shared.id, looks.stock_look_at,
                case when shared.stock_failing_since is null
                    then coalesce(moved.product_ids, '{}') || coalesce(told.product_ids, '{}') else '{}' end,
                shared.stock_failing_since is null and unanswered.id is not null
            from shared
            left join looks on looks.id = shared.id
            left join moved on moved.id = shared.id
            left join told on told.id = shared.id
            left join unanswered on unanswered.id = shared.id
            """);
        var due = new List<Due>();
        var isShared = false;
        await using var reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            isShared = true;
            var store = new Due(
                reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1), [.. reader.GetFieldValue<Guid[]>(2).Distinct()]);
            if (store.LookAt is not null || store.ProductIds.Length > 0 || reader.GetBoolean(3))
            {
                due.Add(store);
            }
        }

        return (due, isShared);
    }
}
