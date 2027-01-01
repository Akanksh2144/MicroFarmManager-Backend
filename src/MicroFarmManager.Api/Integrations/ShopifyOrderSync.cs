using Npgsql;

namespace MicroFarmManager.Api.Integrations;

/// <param name="Counts">How many orders ended as each of <see cref="ImportStatuses"/>.</param>
/// <param name="IsComplete">Every new order was read. Otherwise the next run goes on where this one stopped.</param>
internal sealed record ShopifySyncResult(IReadOnlyDictionary<string, int> Counts, int AlreadyImported, bool IsComplete);

/// <summary>Brings in the store's orders since the last time, oldest first. Orders that are here already stay as they are.</summary>
internal static class ShopifyOrderSync
{
    private const int MaxPages = 10;
    private static readonly TimeSpan FirstWindow = TimeSpan.FromDays(7);
    private static readonly TimeSpan Overlap = TimeSpan.FromHours(1);

    /// <param name="started">A timestamp from <paramref name="time"/>, that <paramref name="budget"/> counts from.</param>
    public static async Task<ShopifySyncResult> RunAsync(
        IShopifyClient shopify,
        string token,
        NpgsqlDataSource dataSource,
        StorefrontOrderImporter importer,
        ShopifyConnection connection,
        TimeProvider time,
        long started,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        var startedAt = DateTimeOffset.UtcNow;
        var since = (connection.LastSyncedAt ?? startedAt - FirstWindow) - Overlap;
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
            var result = await shopify.ListOrdersAsync(connection.ShopDomain, token, since, pageInfo, cancellationToken);
            var outOfTime = false;
            for (var i = 0; i < result.Orders.Count; i++)
            {
                var order = result.Orders[i];
                if (time.GetElapsedTime(started) > budget)
                {
                    outOfTime = true;
                    resumePoint.Unfinished(result.Orders.Skip(i).Select(ShopifyOrder.ProviderCreatedAt));
                    break;
                }

                var outcome = await importer.ImportAsync(connection.Target, order, cancellationToken);
                if (outcome.AlreadyRecorded)
                {
                    alreadyImported++;
                }
                else
                {
                    counts[outcome.Status]++;
                }

                resumePoint.Finished(ShopifyOrder.ProviderCreatedAt(order));
            }

            if (outOfTime)
            {
                break;
            }

            pageInfo = result.NextPageInfo;
            isComplete = pageInfo is null;
        }

        await ShopifyConnections.SetSyncStateAsync(
            dataSource,
            connection.Id,
            isComplete ? startedAt : resumePoint.Value,
            isComplete ? null : "More orders are waiting in Shopify; run Sync now again.",
            cancellationToken);
        return new(counts, alreadyImported, isComplete);
    }
}
