using System.Net;
using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Application.Abstractions;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Integrations;

/// <param name="Counts">How many orders ended as each of <see cref="ImportStatuses"/>.</param>
/// <param name="IsComplete">Every new order was read. Otherwise the next run goes on where this one stopped.</param>
internal sealed record ShopifySyncResult(IReadOnlyDictionary<string, int> Counts, int AlreadyImported, bool IsComplete);

/// <summary>
/// Brings in a store's orders, and keeps a brand's the same here and in Shopify. What happens there is read from there:
/// see the part that follows. What happens here and matters there is that an order was sent: see the part that tells.
/// </summary>
internal sealed partial class ShopifyOrders(
    NpgsqlDataSource dataSource,
    IShopifyClient shopify,
    SecretBox secrets,
    ShopifyAccessTokens tokens,
    ShopifyOAuth oauth,
    StorefrontOrderImporter importer,
    ShopifyAlerts alerts,
    IRealtimeEventService realtime,
    TimeProvider time,
    ShopifyStockBell stockBell,
    ILogger<ShopifyOrders> logger)
{
    private const int MaxPages = 10;

    /// <summary>A store that was just connected brings its orders of this long.</summary>
    private static readonly TimeSpan FirstWindow = TimeSpan.FromDays(7);
    private static readonly TimeSpan Overlap = TimeSpan.FromHours(1);
    private static readonly TimeSpan LookBudget = TimeSpan.FromSeconds(60);

    private Task<string> TokenAsync(ShopifyConnection connection, CancellationToken cancellationToken) =>
        ShopifyConnections.AccessTokenAsync(new ShopifyTokenSource(shopify, secrets, tokens, oauth, dataSource), connection, cancellationToken);

    // Reading ---------------------------------------------------------------------------------

    /// <summary>
    /// Brings in the store's orders since the last time, oldest first. A farm's that are here already stay as they are.
    /// A brand's are read again whenever something happened to them.
    /// </summary>
    /// <param name="started">A timestamp from the clock, that <paramref name="budget"/> counts from.</param>
    public async Task<ShopifySyncResult> BringInAsync(
        ShopifyConnection connection, string token, long started, TimeSpan budget, CancellationToken cancellationToken)
    {
        var startedAt = DateTimeOffset.UtcNow;
        var since = (connection.LastSyncedAt ?? startedAt - FirstWindow) - Overlap;

        // Something can happen to an order from long before they connected. That one was never ours.
        var oldest = (connection.LastSyncedAt ?? connection.ConnectedAt ?? startedAt) - FirstWindow - Overlap;
        DateTimeOffset? At(JsonElement order) => connection.Follows ? ShopifyOrderNow.UpdatedAtOf(order) : ShopifyOrder.ProviderCreatedAt(order);
        var counts = new Dictionary<string, int>
        {
            [ImportStatuses.Imported] = 0,
            [ImportStatuses.NeedsMapping] = 0,
            [ImportStatuses.Failed] = 0,
            [ImportStatuses.Skipped] = 0,
        };
        var alreadyImported = 0;
        var isComplete = false;
        var resumePoint = new SyncResumePoint(startedAt);
        string? pageInfo = null;
        for (var page = 0; page < MaxPages && !isComplete && time.GetElapsedTime(started) <= budget; page++)
        {
            var result = connection.Follows
                ? await shopify.ListChangedOrdersAsync(connection.ShopDomain, token, since, pageInfo, cancellationToken)
                : await shopify.ListOrdersAsync(connection.ShopDomain, token, since, pageInfo, cancellationToken);
            var known = connection.Follows ? await KnownAsync(connection.Id, result.Orders, cancellationToken) : [];
            var outOfTime = false;
            for (var i = 0; i < result.Orders.Count; i++)
            {
                var order = result.Orders[i];
                if (time.GetElapsedTime(started) > budget)
                {
                    outOfTime = true;
                    resumePoint.Unfinished(result.Orders.Skip(i).Select(At));
                    break;
                }

                if (!connection.Follows || IsNews(order))
                {
                    var outcome = await TakeInAsync(connection, token, order, cancellationToken);
                    if (outcome.AlreadyRecorded)
                    {
                        alreadyImported++;
                    }
                    else
                    {
                        counts[outcome.Status]++;
                    }
                }

                resumePoint.Finished(At(order));
            }

            if (outOfTime)
            {
                break;
            }

            pageInfo = result.NextPageInfo;
            isComplete = pageInfo is null;

            bool IsNews(JsonElement order)
            {
                if (OrderId(order) is not { } id || !known.TryGetValue(id, out var ours))
                {
                    return !(ShopifyOrder.ProviderCreatedAt(order) < oldest);
                }

                if (ours.IsDone && ours.UpdatedAt is { } seen && !(ShopifyOrderNow.UpdatedAtOf(order) > seen))
                {
                    alreadyImported++;
                    return false;
                }

                return true;
            }
        }

        await ShopifyConnections.SetSyncStateAsync(
            dataSource,
            connection.Id,
            isComplete ? startedAt : resumePoint.Value,
            isComplete ? null : "More orders are waiting in Shopify; run Sync now again.",
            cancellationToken);
        return new(counts, alreadyImported, isComplete);
    }

    private static string? OrderId(JsonElement order) => order.ValueKind == JsonValueKind.Object ? StorefrontJson.Text(order, "id") : null;

    /// <summary>The ones that are here, when they had changed last, and whether they're done: in, or left out for good.</summary>
    private async Task<Dictionary<string, (DateTimeOffset? UpdatedAt, bool IsDone)>> KnownAsync(
        Guid connectionId, IReadOnlyList<JsonElement> orders, CancellationToken cancellationToken)
    {
        var known = new Dictionary<string, (DateTimeOffset? UpdatedAt, bool IsDone)>();
        await using var find = dataSource.CreateCommand("""
            select external_order_id, shop_updated_at, status in ('imported', 'skipped') and follow_at is null
            from public.integration_order_imports
            where connection_id = @id and external_order_id = any(@orders)
            """);
        find.Parameters.AddWithValue("id", connectionId);
        find.Parameters.AddWithValue("orders", orders.Select(OrderId).OfType<string>().ToArray());
        await using var reader = await find.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            known[reader.GetString(0)] = (reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1), reader.GetBoolean(2));
        }

        return known;
    }

    /// <summary>
    /// Shopify says an order was placed. One that's here already may be older news than we had, so only its next look
    /// counts. When something about it has to wait for Shopify, the job does that.
    /// </summary>
    public async Task<ImportOutcome?> PlacedAsync(ShopifyConnection connection, JsonElement order, CancellationToken cancellationToken)
    {
        try
        {
            return await TakeInAsync(connection, token: null, order, cancellationToken, onlyNew: true);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && ShopifyErrors.IsShopifys(exception))
        {
            return null;
        }
    }

    /// <summary>Saves an order as it is in Shopify now, whether it's new or here already.</summary>
    private async Task<ImportOutcome> TakeInAsync(
        ShopifyConnection connection, string? token, JsonElement order, CancellationToken cancellationToken, bool onlyNew = false)
    {
        var outcome = await importer.ImportAsync(connection.Target, order, cancellationToken);
        if (connection.Follows && outcome.SalesOrderId is not null && !(onlyNew && outcome.AlreadyRecorded) && OrderId(order) is { } id)
        {
            await TryFollowAsync(connection, token, id, order, cancellationToken);
        }

        return outcome;
    }

    /// <summary>Trouble with one order doesn't hold up the others. It's tried again, and their page says so when that doesn't help.</summary>
    private async Task TryFollowAsync(ShopifyConnection connection, string? token, string orderId, JsonElement order, CancellationToken cancellationToken)
    {
        try
        {
            await FollowAsync(connection, token, order, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(exception, "Shopify order {OrderId} of connection {ConnectionId} couldn't be followed.", orderId, connection.Id);
            await using var again = dataSource.CreateCommand("""
                update public.integration_order_imports
                set follow_tries = follow_tries + 1, follow_at = now() + interval '30 seconds' * power(2, least(follow_tries, 7))
                where connection_id = @id and external_order_id = @order_id
                """);
            again.Parameters.AddWithValue("id", connection.Id);
            again.Parameters.AddWithValue("order_id", orderId);
            await again.ExecuteNonQueryAsync(CancellationToken.None);
            if (ShopifyErrors.IsShopifys(exception))
            {
                throw;
            }
        }
    }

    /// <summary>Shopify says something happened to an order. Busy stores send many at once, so one look answers them all.</summary>
    public async Task HeardAsync(ShopifyConnection connection, CancellationToken cancellationToken)
    {
        await using var look = dataSource.CreateCommand("""
            update public.integration_connections
            set orders_look_at = least(orders_look_at, greatest(now() + interval '1 second', orders_looked_at + interval '10 seconds'))
            where id = @id and disconnected_at is null
            """);
        look.Parameters.AddWithValue("id", connection.Id);
        await look.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Everything is read and told again at the next chance.</summary>
    public async Task LookSoonAsync(Guid connectionId, CancellationToken cancellationToken)
    {
        await using var look = dataSource.CreateCommand("""
            with store as (
                update public.integration_connections set orders_look_at = now() where id = @id and disconnected_at is null returning id),
            again as (
                update public.integration_order_imports m set follow_at = now() from store where m.connection_id = store.id and m.follow_at is not null)
            update public.integration_order_sends s set tell_at = now() from store where s.connection_id = store.id and s.tell_at is not null
            """);
        look.Parameters.AddWithValue("id", connectionId);
        await look.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Items were linked, so orders that waited for them can change now. Ones that just came in catch up at once.</summary>
    public async Task LinkedAsync(Guid connectionId, IReadOnlyCollection<string> variantIds, CancellationToken cancellationToken)
    {
        await using var again = dataSource.CreateCommand("""
            update public.integration_order_imports set follow_at = now(), follow_tries = 0
            where connection_id = @id and status = 'imported' and (unmatched_keys <> '{}' or follow_at is not null)
              and payload -> 'line_items' @> any(@lines)
            """);
        again.Parameters.AddWithValue("id", connectionId);
        again.Parameters.AddTyped("lines", NpgsqlDbType.Array | NpgsqlDbType.Jsonb, ShopItemLinks.OrdersWith(variantIds));
        await again.ExecuteNonQueryAsync(cancellationToken);
    }

    // The job ---------------------------------------------------------------------------------

    /// <summary>Everything that's due for one store: orders to read again, orders Shopify has to hear about, and what's new there.</summary>
    /// <param name="lookAt">When this look was due until, as <see cref="ShopifyOrderWorker"/> claimed it. Null when it isn't time.</param>
    public async Task KeepInStepAsync(Guid connectionId, DateTimeOffset? lookAt, CancellationToken cancellationToken)
    {
        if (await ShopifyConnections.LoadByIdAsync(dataSource, connectionId, cancellationToken) is not { Follows: true } connection)
        {
            return;
        }

        try
        {
            var token = await TokenAsync(connection, cancellationToken);
            foreach (var orderId in await DueAsync("""
                select external_order_id from public.integration_order_imports
                where connection_id = @id and status = 'imported' and follow_at <= now()
                order by follow_at limit 50
                """, connection.Id, cancellationToken))
            {
                await ReadAgainAsync(connection, token, orderId, cancellationToken);
            }

            await TellAllAsync(connection, token, cancellationToken);
            if (lookAt is { } until)
            {
                await alerts.KeepListeningAsync(connection, token, connection.OrdersLookedAt, cancellationToken);
                var orders = await BringInAsync(connection, token, time.GetTimestamp(), LookBudget, cancellationToken);
                await LookedAsync(connection.Id, until, orders.IsComplete, cancellationToken);
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            if (exception is ShopifyApiException { Status: HttpStatusCode.Unauthorized })
            {
                tokens.Forget(connection.Id);
            }

            await NoteFailureAsync(connection.Id, exception);
            if (!ShopifyErrors.IsShopifys(exception))
            {
                throw;
            }

            logger.LogWarning(exception, "Orders of connection {ConnectionId} can't be kept in step with Shopify now.", connection.Id);
        }
    }

    private async Task<IReadOnlyList<string>> DueAsync(string question, Guid connectionId, CancellationToken cancellationToken)
    {
        var due = new List<string>();
        await using var find = dataSource.CreateCommand(question);
        find.Parameters.AddWithValue("id", connectionId);
        await using var reader = await find.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            due.Add(reader.GetString(0));
        }

        return due;
    }

    private async Task ReadAgainAsync(ShopifyConnection connection, string token, string orderId, CancellationToken cancellationToken)
    {
        if (await shopify.ReadOrderAsync(connection.ShopDomain, token, orderId, cancellationToken) is { } order)
        {
            await TryFollowAsync(connection, token, orderId, order, cancellationToken);
            return;
        }

        // It was deleted there, so there's nothing left to follow. What's here stays.
        await using var stop = dataSource.CreateCommand(
            "update public.integration_order_imports set follow_at = null, follow_tries = 0, look = null where connection_id = @id and external_order_id = @order_id");
        stop.Parameters.AddWithValue("id", connection.Id);
        stop.Parameters.AddWithValue("order_id", orderId);
        await stop.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task LookedAsync(Guid connectionId, DateTimeOffset lookAt, bool isComplete, CancellationToken cancellationToken)
    {
        // A look that was asked for meanwhile stays.
        await using var done = dataSource.CreateCommand("""
            update public.integration_connections c
            set orders_look_at = case when c.orders_look_at = @look_at then next.at else least(c.orders_look_at, next.at) end,
                orders_looked_at = now(), orders_failing_since = null, orders_error = null
            from (select now() + case when @complete then interval '5 minutes' else interval '0' end as at) next
            where c.id = @id
            """);
        done.Parameters.AddWithValue("id", connectionId);
        done.Parameters.AddWithValue("look_at", lookAt);
        done.Parameters.AddWithValue("complete", isComplete);
        await done.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>It's tried again after 15 seconds, and then less and less often, at least every 5 minutes.</summary>
    private async Task NoteFailureAsync(Guid connectionId, Exception exception)
    {
        await using var note = dataSource.CreateCommand("""
            update public.integration_connections
            set orders_failing_since = coalesce(orders_failing_since, now()), orders_error = @error,
                orders_look_at = now() + greatest(interval '15 seconds', least(now() - coalesce(orders_failing_since, now()), interval '5 minutes'))
            where id = @id
            """);
        note.Parameters.AddWithValue("id", connectionId);
        note.Parameters.AddWithValue("error", ShopifyErrors.Of(exception));
        await note.ExecuteNonQueryAsync(CancellationToken.None);
    }
}
