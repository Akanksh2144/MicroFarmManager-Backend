using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Application.Abstractions;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Integrations;

/// <param name="ShortIsFine">Someone was told there isn't enough, and sells it anyway.</param>
internal sealed record ShopTakeLine(Guid ProductId, int Units, bool ShortIsFine = false);

/// <summary>What a new order took from Shopify. It's given back when this is disposed before the order was saved.</summary>
/// <param name="requestId">Goes into <see cref="NewOrder.ShopTake"/>. Null when there was nothing to ask.</param>
/// <param name="notEnough">Why the order can't be placed, such as "Only 2 of Honey 500 g are left."</param>
internal sealed class ShopTake(Guid? requestId, string? notEnough, ShopifyStockBell? bell = null) : IDisposable
{
    public Guid? RequestId => requestId;

    public string? NotEnough => notEnough;

    public bool IsSaved { get; set; }

    public void Dispose()
    {
        if (requestId is { } id && !IsSaved)
        {
            bell?.GiveBack(id);
        }
    }
}

/// <summary>One linked size: what's here, and what Shopify should say.</summary>
/// <param name="Here">Left to sell, less what orders still wait for. Null when it isn't counted here.</param>
/// <param name="Ours">The same without what Shopify's own orders did.</param>
/// <param name="Waiting">Units in its orders that aren't saved here yet.</param>
internal sealed record ShopStockRow(string VariantId, Guid ProductId, int? Here, int? Ours, int Waiting, int? Told);

/// <param name="StartedAt">From just before. What changes here later isn't in it.</param>
internal sealed record ShopStockReading(
    DateTimeOffset StartedAt, IReadOnlyList<ShopStockRow> Rows, IReadOnlyDictionary<string, ShopifyStockCount> Counts);

/// <param name="Changed">The sizes whose count here moved.</param>
/// <param name="Waiting">How many have to be looked at again in a minute.</param>
internal sealed record ShopStockFollowed(IReadOnlyList<Guid> Changed, int Waiting);

/// <summary>Why one count isn't working now, for <c>integration_connections.stock_error</c>.</summary>
internal static class ShopifyStockErrors
{
    public const string NotAnswering = "not_answering";
    public const string NoPermission = "no_permission";
    public const string SignedOut = "signed_out";
    public const string Refused = "refused";

    /// <summary>It was us, not Shopify.</summary>
    public const string Trouble = "trouble";

    public static string Of(Exception exception) => exception switch
    {
        ShopifyRefusedStockException => Refused,
        CryptographicException => SignedOut,
        ShopifyApiException { Reason: not null } or ShopifyApiException { Status: HttpStatusCode.Unauthorized } => SignedOut,
        ShopifyApiException { Status: HttpStatusCode.Forbidden } => NoPermission,
        ShopifyApiException or OperationCanceledException or JsonException => NotAnswering,
        _ => Trouble,
    };
}

/// <summary>Shopify answered, and won't change a count without saying what's wrong with it.</summary>
internal sealed class ShopifyRefusedStockException(string message) : Exception(message);

/// <summary>
/// Keeps one count with a brand's Shopify store. The database knows what Shopify was told and works out what it hasn't
/// heard; this does the talking. Every change is written down with a one-time code before it's sent, so an answer that
/// got lost is asked for again and never counts twice.
/// </summary>
internal sealed class ShopifyStock(
    NpgsqlDataSource dataSource,
    IShopifyClient shopify,
    SecretBox secrets,
    ShopifyAccessTokens tokens,
    ShopifyOAuth oauth,
    StorefrontOrderImporter importer,
    IRealtimeEventService realtime,
    IConfiguration configuration,
    TimeProvider time,
    ShopifyStockBell bell,
    ILogger<ShopifyStock> logger)
{
    public const string WebhookTopic = "inventory_levels/update";

    /// <summary>How long a shopper waits for Shopify. After that the order goes by our own count.</summary>
    public static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(3);

    /// <summary>Two of Shopify's own words for why a count changes.</summary>
    private const string ChangeReason = "correction";
    private const string OrderReason = "other";

    private const int MostAttempts = 3;

    private static readonly TimeSpan OrdersBudget = TimeSpan.FromSeconds(60);

    /// <summary>How long turning it off waits for Shopify.</summary>
    private static readonly TimeSpan LastWords = TimeSpan.FromSeconds(20);
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    // Checkout --------------------------------------------------------------------------------

    /// <summary>
    /// Takes an order's items off Shopify's count before the order is saved, so the last one can't be sold on both
    /// sides. Shopify counts for us: whoever makes its count go below 0 is too late and gives it back. When Shopify
    /// doesn't answer in time, the order goes by our own count, and the same question is asked again later.
    /// </summary>
    /// <param name="shopperId">Their own order that isn't paid yet makes room for this one. Null for a staff order.</param>
    public async Task<ShopTake> TakeAsync(
        Guid organizationId, Guid orderId, IReadOnlyCollection<ShopTakeLine> lines, Guid? shopperId, CancellationToken cancellationToken)
    {
        if (!secrets.IsConfigured || lines.Count == 0)
        {
            return new(null, null);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(LongestWait);
        for (var attempt = 1; ; attempt++)
        {
            if (await StartTakeAsync(organizationId, orderId, lines, shopperId, cancellationToken) is not { } asked)
            {
                return new(null, null);
            }

            if (asked.NotEnough is { Count: > 0 } few)
            {
                return new(null, OrderPlacement.NotEnoughText(few.Select(item => (item.Name, item.Left))));
            }

            var (requestId, connectionId) = (asked.RequestId, asked.ConnectionId);
            try
            {
                ShopifyStockResult result;
                try
                {
                    if (await ShopifyConnections.LoadByIdAsync(dataSource, connectionId, limit.Token) is not { } connection)
                    {
                        await GiveBackAsync(requestId);
                        return new(null, null);
                    }

                    var token = await TokenAsync(connection, limit.Token);
                    result = await shopify.ChangeStockAsync(
                        connection.ShopDomain, token, requestId, asked.LocationId, OrderReason,
                        [.. Ordered(asked.Items, item => item.VariantId).Select(item => new ShopifyStockChange(item.VariantId, item.StockItemId, item.Units))],
                        limit.Token);
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested && IsShopifys(exception))
                {
                    logger.LogWarning(exception, "Shopify didn't answer checkout {OrderId} in time. It goes by our own count.", orderId);
                    await NoteFailureAsync(connectionId, exception);
                    return new(requestId, null, bell);
                }

                await AnswerAsync(requestId, result);

                // One item it can't count held back the others. That one isn't asked for again, and the rest still are.
                if (attempt < MostAttempts && result.Answers.All(answer => !answer.IsTaken)
                    && result.Answers.Any(answer => answer.Problem is not null) && result.Answers.Any(answer => answer.Problem is null))
                {
                    continue;
                }

                var answers = result.Answers.ToDictionary(answer => answer.VariantId);
                IReadOnlyList<TakeItem> gone = [.. asked.Items
                    .Where(item => !item.ShortOk && answers.GetValueOrDefault(item.VariantId) is { IsTaken: true, CountAfter: < 0 })
                    .Select(item => item with { Left = answers[item.VariantId].CountAfter!.Value - item.Units + item.Own })];
                if (gone.Count == 0)
                {
                    return new(requestId, null, bell);
                }

                // Shopify has sold some that we haven't heard about.
                await GiveBackAsync(requestId);
                await LookSoonAsync(connectionId, CancellationToken.None);
                return new(null, OrderPlacement.NotEnoughText(gone.Select(item => (item.Name, item.Left))));
            }
            catch
            {
                await GiveBackAsync(requestId);
                bell.Ring();
                throw;
            }
        }
    }

    /// <summary>There's no order after all. Does nothing for an order that was saved, whatever went wrong after.</summary>
    public async Task GiveBackAsync(Guid requestId)
    {
        await using var give = dataSource.CreateCommand("select private.tell_shop_take(@id)");
        give.Parameters.AddWithValue("id", requestId);
        await give.ExecuteNonQueryAsync(CancellationToken.None);
    }

    // Turning it on and off -------------------------------------------------------------------

    public Task<string> TokenAsync(ShopifyConnection connection, CancellationToken cancellationToken) =>
        ShopifyConnections.AccessTokenAsync(new ShopifyTokenSource(shopify, secrets, tokens, oauth, dataSource), connection, cancellationToken);

    public Task<ShopifySyncResult> BringInOrdersAsync(
        ShopifyConnection connection, string token, TimeSpan budget, CancellationToken cancellationToken) =>
        ShopifyOrderSync.RunAsync(
            shopify, token, dataSource, importer, connection, time, time.GetTimestamp(), budget, cancellationToken);

    /// <summary>What every linked size has here and in Shopify now.</summary>
    public async Task<ShopStockReading> ReadAsync(ShopifyConnection connection, string token, CancellationToken cancellationToken)
    {
        DateTimeOffset startedAt;
        await using (var clock = dataSource.CreateCommand("select clock_timestamp()"))
        {
            startedAt = new DateTimeOffset((DateTime)(await clock.ExecuteScalarAsync(cancellationToken))!);
        }

        var rows = new List<ShopStockRow>();
        await using (var read = dataSource.CreateCommand(
            "select variant_id, product_id, here, ours, waiting, told from private.shop_stock(@id) order by variant_id"))
        {
            read.Parameters.AddWithValue("id", connection.Id);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(new(
                    reader.GetString(0), reader.GetGuid(1), WholeOrNull(reader, 2), WholeOrNull(reader, 3), reader.GetInt32(4), WholeOrNull(reader, 5)));
            }
        }

        var counts = rows.Count == 0
            ? []
            : await shopify.ReadStockAsync(
                connection.ShopDomain, token, connection.LocationId!, [.. rows.Select(row => row.VariantId)], cancellationToken);
        return new(startedAt, rows, counts.ToDictionary(count => count.VariantId));
    }

    /// <summary>
    /// Every linked size takes Shopify's number, and both stay the same from now on. Null when someone else just turned
    /// it on. Its orders have to be in already, or what they took would be taken again.
    /// </summary>
    public async Task<ShopStockFollowed?> ShareAsync(ShopifyConnection connection, ShopStockReading reading, CancellationToken cancellationToken)
    {
        var followed = await FollowAsync(connection, "share_shop_stock", reading, cancellationToken);
        bell.Ring();
        return followed;
    }

    /// <summary>
    /// Turns one count off, or nothing when it is off. Shopify first gets what it hasn't heard and what was kept back for
    /// the counter, even while it's paused, because nobody can tell it later.
    /// </summary>
    /// <param name="anyway">Turn it off even when Shopify doesn't answer.</param>
    /// <param name="token">New codes that were just tried. Null for the store's own.</param>
    /// <returns>False when Shopify couldn't be told, and it's still on.</returns>
    public async Task<bool> StopSharingAsync(ShopifyConnection connection, bool anyway, CancellationToken cancellationToken, string? token = null)
    {
        if (connection.StockSharedAt is null)
        {
            return true;
        }

        // Kept at 0 from here, so the job can't take it off Shopify again.
        await KeepBackAsync(0);
        if (!await TellLastAsync(connection, token, cancellationToken) && !anyway)
        {
            await KeepBackAsync(connection.StockKeepBack);
            bell.Ring();
            return false;
        }

        await using var stop = dataSource.CreateCommand("update public.integration_connections set stock_shared_at = null where id = @id");
        stop.Parameters.AddWithValue("id", connection.Id);
        await stop.ExecuteNonQueryAsync(CancellationToken.None);
        return true;

        async Task KeepBackAsync(int units)
        {
            if (connection.StockKeepBack > 0)
            {
                await using var keep = dataSource.CreateCommand(
                    "update public.integration_connections set stock_keep_back = @units where id = @id and stock_shared_at is not null");
                keep.Parameters.AddWithValue("id", connection.Id);
                keep.Parameters.AddWithValue("units", units);
                await keep.ExecuteNonQueryAsync(CancellationToken.None);
            }
        }
    }

    private async Task<bool> TellLastAsync(ShopifyConnection connection, string? token, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(LastWords);
        try
        {
            token ??= await TokenAsync(connection, limit.Token);
            foreach (var requestId in await UnansweredAsync(connection.Id, isLast: true, limit.Token))
            {
                await AskAsync(connection, token, requestId, limit.Token);
            }

            await SendAsync(connection, token, null, limit.Token, isLast: true);

            // A checkout that's being saved right now holds on to what it took.
            await using var rest = dataSource.CreateCommand("select not exists (select 1 from private.shop_stock(@id) where to_send > 0)");
            rest.Parameters.AddWithValue("id", connection.Id);
            return await rest.ExecuteScalarAsync(limit.Token) is true;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && IsShopifys(exception))
        {
            logger.LogWarning(exception, "Shopify didn't hear the last changes of connection {ConnectionId} before sharing stopped.", connection.Id);
            return false;
        }
    }

    /// <summary>Compares both counts at the next chance instead of in a few minutes.</summary>
    public async Task LookSoonAsync(Guid connectionId, CancellationToken cancellationToken)
    {
        await using var look = dataSource.CreateCommand("""
            update public.integration_connections set stock_look_at = least(stock_look_at, now())
            where id = @id and stock_shared_at is not null and stock_paused_at is null
            """);
        look.Parameters.AddWithValue("id", connectionId);
        await look.ExecuteNonQueryAsync(cancellationToken);
        bell.Ring();
    }

    /// <summary>
    /// Shopify says a count changed. Most of the time that's something we told it or an order we have, so it's only
    /// looked at when the number isn't what it should be.
    /// </summary>
    public async Task HeardAsync(ShopifyConnection connection, JsonElement alert, CancellationToken cancellationToken)
    {
        if (connection.StockSharedAt is null || connection.StockPausedAt is not null
            || NumberText(alert, "inventory_item_id") is not { } item || NumberText(alert, "location_id") != connection.LocationId
            || !alert.TryGetProperty("available", out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var available))
        {
            return;
        }

        // Not more often than every 20 seconds: a busy store sends one for each thing it sells.
        await using var look = dataSource.CreateCommand("""
            update public.integration_connections c
            set stock_look_at = least(c.stock_look_at, greatest(now() + interval '5 seconds', c.stock_looked_at + interval '20 seconds'))
            where c.id = @id and c.stock_shared_at is not null and c.stock_paused_at is null and exists (
                select 1 from private.shop_stock(c.id, array(
                    select i.product_id from public.integration_shop_items i
                    where i.connection_id = c.id and i.stock_item_id = @item and i.product_id is not null)) s
                where s.expected is distinct from @available)
            """);
        look.Parameters.AddWithValue("id", connection.Id);
        look.Parameters.AddWithValue("item", item);
        look.Parameters.AddWithValue("available", available);
        await look.ExecuteNonQueryAsync(cancellationToken);
    }

    // The job ---------------------------------------------------------------------------------

    /// <summary>
    /// Everything that's due for one store: asks again what Shopify never answered, compares both counts when it's
    /// time, and sends what changed here. A store that doesn't answer is tried again after 5 seconds, then less and
    /// less often, at least every 5 minutes.
    /// </summary>
    /// <param name="lookAt">When this look was due until, as <see cref="ShopifyStockWorker"/> claimed it. Null when it isn't time.</param>
    /// <param name="productIds">The sizes that may have changed here. All of them when it's time to look.</param>
    public async Task KeepInStepAsync(Guid connectionId, DateTimeOffset? lookAt, Guid[] productIds, CancellationToken cancellationToken)
    {
        if (await ShopifyConnections.LoadByIdAsync(dataSource, connectionId, cancellationToken) is not { StockSharedAt: not null, StockPausedAt: null } connection)
        {
            return;
        }

        try
        {
            var token = await TokenAsync(connection, cancellationToken);
            foreach (var requestId in await UnansweredAsync(connection.Id, isLast: false, cancellationToken))
            {
                await AskAsync(connection, token, requestId, cancellationToken);
            }

            if (lookAt is null)
            {
                await SendAsync(connection, token, productIds, cancellationToken);
                return;
            }

            await ListenAsync(connection, token, cancellationToken);
            var reading = await ReadAsync(connection, token, cancellationToken);
            var orders = await BringInOrdersAsync(connection, token, OrdersBudget, cancellationToken);
            var followed = orders.IsComplete ? await FollowAsync(connection, "follow_shop_stock", reading, cancellationToken) : null;
            await SendAsync(connection, token, null, cancellationToken);
            await LookedAsync(connection.Id, lookAt.Value, orders.IsComplete, followed?.Waiting > 0, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && IsShopifys(exception))
        {
            logger.LogWarning(exception, "One count with Shopify isn't working for connection {ConnectionId}.", connection.Id);
            await NoteFailureAsync(connection.Id, exception);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Their page says that it isn't working, whoever's fault it is.
            await NoteFailureAsync(connection.Id, exception);
            throw;
        }
    }

    private async Task LookedAsync(Guid connectionId, DateTimeOffset lookAt, bool isComplete, bool isWaiting, CancellationToken cancellationToken)
    {
        // Something that was off is looked at again once it's been so for a minute. A look someone asked for meanwhile stays.
        await using var done = dataSource.CreateCommand("""
            with next as (
                select case
                    when not @complete then now()
                    when @waiting then greatest(now() + interval '5 seconds', coalesce(
                        (select min(i.stock_off_since) + interval '61 seconds' from public.integration_shop_items i where i.connection_id = @id),
                        now() + interval '65 seconds'))
                    else now() + interval '5 minutes' end as at)
            update public.integration_connections c
            set stock_look_at = case when c.stock_look_at = @look_at then next.at else least(c.stock_look_at, next.at) end,
                stock_looked_at = case when @complete then now() else c.stock_looked_at end, stock_failing_since = null, stock_error = null
            from next
            where c.id = @id and c.stock_shared_at is not null
            """);
        done.Parameters.AddWithValue("id", connectionId);
        done.Parameters.AddWithValue("look_at", lookAt);
        done.Parameters.AddWithValue("complete", isComplete);
        done.Parameters.AddWithValue("waiting", isWaiting);
        await done.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Shopify stops its alerts when we don't answer for hours, so once an hour they're put back.</summary>
    private async Task ListenAsync(ShopifyConnection connection, string token, CancellationToken cancellationToken)
    {
        if (connection.StockLookedAt is { } last && last.UtcDateTime.ToString("yyyyMMddHH", CultureInfo.InvariantCulture)
                == time.GetUtcNow().UtcDateTime.ToString("yyyyMMddHH", CultureInfo.InvariantCulture)
            && connection.WebhookIds.Length >= Topics.Length)
        {
            return;
        }

        if (EndpointHelpers.TrimOrNull(configuration["Integrations:PublicBaseUrl"]) is not { } address)
        {
            return;
        }

        try
        {
            await ListenAsync(connection, token, address, cancellationToken);
        }
        catch (ShopifyApiException exception)
        {
            // Counts are compared every few minutes anyway.
            logger.LogWarning(exception, "Couldn't ask Shopify for alerts for connection {ConnectionId}.", connection.Id);
        }
    }

    private static readonly string[] Topics = [ShopifyEndpoints.WebhookTopic, ShopifyEndpoints.UninstalledTopic, WebhookTopic];

    public async Task ListenAsync(ShopifyConnection connection, string token, string baseUrl, CancellationToken cancellationToken)
    {
        var address = ShopifyEndpoints.WebhookAddress(baseUrl, connection.Id);
        if (!address.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var alerts = (await shopify.ListWebhooksAsync(connection.ShopDomain, token, address, cancellationToken)).ToList();
        foreach (var topic in Topics.Where(topic => alerts.TrueForAll(alert => alert.Topic != topic)))
        {
            alerts.Add(new(await shopify.CreateWebhookAsync(connection.ShopDomain, token, topic, address, cancellationToken), topic));
        }

        var ids = alerts.Select(alert => alert.Id).Order().ToArray();
        if (ids.SequenceEqual(connection.WebhookIds.Order()))
        {
            return;
        }

        await using var save = dataSource.CreateCommand(
            "update public.integration_connections set webhook_ids = @ids where id = @id and disconnected_at is null");
        save.Parameters.AddWithValue("id", connection.Id);
        save.Parameters.AddWithValue("ids", ids);
        await save.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <param name="function">follow_shop_stock or share_shop_stock.</param>
    private async Task<ShopStockFollowed?> FollowAsync(
        ShopifyConnection connection, string function, ShopStockReading reading, CancellationToken cancellationToken)
    {
        var items = JsonSerializer.Serialize(reading.Rows.Where(row => reading.Counts.ContainsKey(row.VariantId)).Select(row =>
        {
            var count = reading.Counts[row.VariantId];
            return new
            {
                row.VariantId,
                row.ProductId,
                row.Ours,
                count.Count,
                count.Problem,
                SellsAtZero = count.IsGone ? (bool?)null : count.SellsAtZero,
                Gone = count.IsGone,
            };
        }), Json);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var follow = dataSource.CreateCommand($"select private.{function}(@id, @started, @items)::text");
                follow.Parameters.AddWithValue("id", connection.Id);
                follow.Parameters.AddWithValue("started", reading.StartedAt);
                follow.Parameters.AddTyped("items", NpgsqlDbType.Jsonb, items);
                if (await follow.ExecuteScalarAsync(cancellationToken) is not string answer)
                {
                    return null;
                }

                var followed = JsonSerializer.Deserialize<ShopStockFollowed>(answer, Json)!;
                if (followed.Changed.Count > 0)
                {
                    realtime.Publish(connection.OrganizationId, "stock.changed", new { productIds = followed.Changed });
                }

                return followed;
            }
            catch (PostgresException exception) when (
                attempt < 3 && exception.SqlState is PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected)
            {
                // Something else was busy with the same stock, so nothing was saved yet.
            }
        }
    }

    // Telling Shopify -------------------------------------------------------------------------

    /// <param name="productIds">Only these, or null for everything Shopify hasn't heard.</param>
    /// <param name="isLast">Sharing is being turned off, so it's sent even while it's paused.</param>
    private async Task SendAsync(
        ShopifyConnection connection, string token, Guid[]? productIds, CancellationToken cancellationToken, bool isLast = false)
    {
        if (productIds is { Length: 0 })
        {
            return;
        }

        while (await StartSendingAsync(connection.Id, productIds, isLast, cancellationToken) is { } requestId)
        {
            var refused = await AskAsync(connection, token, requestId, cancellationToken);
            if (refused.Count == 0)
            {
                continue;
            }

            // Shopify doesn't say which one it minds, so they go one by one and the others still get through.
            var error = refused.Count == 1 ? refused[0].Error : null;
            foreach (var one in refused.Count == 1 ? [] : refused)
            {
                if (await StartSendingAsync(connection.Id, [one.ProductId], isLast, cancellationToken) is { } alone)
                {
                    error = (await AskAsync(connection, token, alone, cancellationToken)).FirstOrDefault().Error ?? error;
                }
            }

            if (error is not null)
            {
                throw new ShopifyRefusedStockException(error);
            }
        }
    }

    /// <summary>
    /// Asks Shopify to change its counts, with the code the request was written down with. Returns what it refused
    /// without a reason that's about the item itself.
    /// </summary>
    private async Task<IReadOnlyList<(Guid ProductId, string Error)>> AskAsync(
        ShopifyConnection connection, string token, Guid requestId, CancellationToken cancellationToken)
    {
        var (kind, locationId) = ("", "");
        var changes = new List<(Guid ProductId, ShopifyStockChange Change)>();
        await using (var load = dataSource.CreateCommand("""
            select q.kind, q.location_id, i.product_id, i.variant_id, i.stock_item_id, i.units
            from public.integration_stock_requests q
            join public.integration_stock_request_items i on i.request_id = q.id
            where q.id = @id and q.answered_at is null
            """))
        {
            load.Parameters.AddWithValue("id", requestId);
            await using var reader = await load.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                (kind, locationId) = (reader.GetString(0), reader.GetString(1));
                changes.Add((reader.GetGuid(2), new(reader.GetString(3), reader.GetString(4), reader.GetInt32(5))));
            }
        }

        if (changes.Count == 0)
        {
            return [];
        }

        ShopifyStockResult result;
        try
        {
            result = await shopify.ChangeStockAsync(
                connection.ShopDomain, token, requestId, locationId, kind == "order" ? OrderReason : ChangeReason,
                [.. Ordered(changes, change => change.Change.VariantId).Select(change => change.Change)], cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && IsShopifys(exception))
        {
            await PutOffAsync(requestId, exception.Message);
            throw;
        }

        await AnswerAsync(requestId, result);
        var refused = result.Answers.Where(answer => answer is { IsTaken: false, Problem: null }).Select(answer => answer.VariantId).ToHashSet();

        // One bad item can hold back the whole lot. Without it, the rest goes through on the next round.
        return result.Answers.Any(answer => answer.Problem is not null)
            ? []
            : [.. changes.Where(change => refused.Contains(change.Change.VariantId)).Select(change => (change.ProductId, result.Error ?? "Refused"))];
    }

    private async Task<Guid?> StartSendingAsync(Guid connectionId, Guid[]? productIds, bool isLast, CancellationToken cancellationToken)
    {
        await using var send = dataSource.CreateCommand("select private.send_shop_stock(@id, @product_ids, @is_last)");
        send.Parameters.AddWithValue("is_last", isLast);
        send.Parameters.AddWithValue("id", connectionId);
        send.Parameters.AddTyped("product_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, productIds);
        return await send.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    /// <summary>Its code works for a day. After that, the next look tells from Shopify's count whether it was heard.</summary>
    /// <param name="isLast">All of them, whether it's time to ask again or not.</param>
    private async Task<IReadOnlyList<Guid>> UnansweredAsync(Guid connectionId, bool isLast, CancellationToken cancellationToken)
    {
        var due = new List<Guid>();
        await using var find = dataSource.CreateCommand("""
            select id from public.integration_stock_requests
            where connection_id = @id and (try_at <= now() or (@is_last and try_at is not null)) and created_at > now() - interval '23 hours'
            order by created_at, id limit 100
            """);
        find.Parameters.AddWithValue("is_last", isLast);
        find.Parameters.AddWithValue("id", connectionId);
        await using var reader = await find.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            due.Add(reader.GetGuid(0));
        }

        return due;
    }

    private async Task PutOffAsync(Guid requestId, string error)
    {
        await using var wait = dataSource.CreateCommand("""
            update public.integration_stock_requests
            set tries = tries + 1, error = @error, try_at = now() + interval '5 seconds' * power(2, least(tries, 6))
            where id = @id and answered_at is null
            """);
        wait.Parameters.AddWithValue("id", requestId);
        wait.Parameters.AddWithValue("error", error);
        await wait.ExecuteNonQueryAsync(CancellationToken.None);
    }

    /// <summary>Not tied to the request: Shopify changed its count already, so this has to be written down.</summary>
    private async Task AnswerAsync(Guid requestId, ShopifyStockResult result)
    {
        await using var answer = dataSource.CreateCommand("select private.answer_shop_request(@id, @items, @error)");
        answer.Parameters.AddWithValue("id", requestId);
        answer.Parameters.AddTyped("items", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(
            result.Answers.Select(item => new { item.VariantId, Taken = item.IsTaken, item.CountAfter, item.Problem }), Json));
        answer.Parameters.AddTyped("error", NpgsqlDbType.Text, result.Error);
        await answer.ExecuteNonQueryAsync(CancellationToken.None);
    }

    /// <summary>Checkouts stop waiting for a store that hasn't answered for 15 seconds.</summary>
    private async Task NoteFailureAsync(Guid connectionId, Exception exception)
    {
        if (exception is ShopifyApiException { Status: HttpStatusCode.Unauthorized })
        {
            tokens.Forget(connectionId);
        }

        await using var note = dataSource.CreateCommand("""
            update public.integration_connections
            set stock_failing_since = coalesce(stock_failing_since, now()), stock_error = @error,
                stock_look_at = now() + greatest(interval '5 seconds', least(now() - coalesce(stock_failing_since, now()), interval '5 minutes'))
            where id = @id and stock_shared_at is not null
            """);
        note.Parameters.AddWithValue("id", connectionId);
        note.Parameters.AddWithValue("error", ShopifyStockErrors.Of(exception));
        await note.ExecuteNonQueryAsync(CancellationToken.None);
    }

    // Helpers ---------------------------------------------------------------------------------

    private sealed record TakeItem(string VariantId, string StockItemId, string Name, int Units, int Own, int Left, bool ShortOk);

    private sealed record StartedTake(IReadOnlyList<TakeItem>? NotEnough, Guid RequestId, Guid ConnectionId, string LocationId, IReadOnlyList<TakeItem> Items);

    private async Task<StartedTake?> StartTakeAsync(
        Guid organizationId, Guid orderId, IReadOnlyCollection<ShopTakeLine> lines, Guid? shopperId, CancellationToken cancellationToken)
    {
        await using var start = dataSource.CreateCommand(
            "select private.start_shop_take(@org_id, @order_id, @product_ids, @units, @short_ok, @shopper_id)::text");
        start.Parameters.AddWithValue("org_id", organizationId);
        start.Parameters.AddWithValue("order_id", orderId);
        start.Parameters.AddWithValue("product_ids", lines.Select(line => line.ProductId).ToArray());
        start.Parameters.AddWithValue("units", lines.Select(line => line.Units).ToArray());
        start.Parameters.AddWithValue("short_ok", lines.Where(line => line.ShortIsFine).Select(line => line.ProductId).Distinct().ToArray());
        start.Parameters.AddTyped("shopper_id", NpgsqlDbType.Uuid, shopperId);
        return await start.ExecuteScalarAsync(cancellationToken) is string started ? JsonSerializer.Deserialize<StartedTake>(started, Json) : null;
    }

    private static bool IsShopifys(Exception exception) =>
        exception is ShopifyApiException or ShopifyRefusedStockException or CryptographicException or OperationCanceledException or JsonException;

    /// <summary>The same code has to ask for exactly the same, in the same order.</summary>
    private static IOrderedEnumerable<T> Ordered<T>(IEnumerable<T> items, Func<T, string> variantId) => items.OrderBy(variantId, StringComparer.Ordinal);

    private static int? WholeOrNull(NpgsqlDataReader reader, int at) => reader.IsDBNull(at) ? null : reader.GetInt32(at);

    private static string? NumberText(JsonElement owner, string property) =>
        owner.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetRawText() : null;
}
