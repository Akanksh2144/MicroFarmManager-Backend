using System.Globalization;
using System.Net;
using MicroFarmManager.Api.Endpoints;
using Npgsql;

namespace MicroFarmManager.Api.Integrations;

/// <summary>What a store tells us about by itself. Everything it says is also read every few minutes, so a lost alert only makes it later.</summary>
internal sealed class ShopifyAlerts(
    NpgsqlDataSource dataSource, IShopifyClient shopify, IConfiguration configuration, TimeProvider time, ILogger<ShopifyAlerts> logger)
{
    public const string NewOrder = "orders/create";
    public const string Uninstalled = "app/uninstalled";
    public const string Stock = "inventory_levels/update";

    /// <summary>
    /// Something happened to an order. Shopify doesn't say what "updated" covers, so the ones it names are asked for too.
    /// Which one it was doesn't matter here: the order is read again. The ones about parcels need a permission that brands
    /// don't give, and a parcel updates its order anyway.
    /// </summary>
    public static readonly string[] OrderChanges = ["orders/updated", "orders/edited", "orders/cancelled", "refunds/create"];

    /// <summary>Shopify stops its alerts when we don't answer for hours, so once an hour they're put back.</summary>
    /// <param name="lookedAt">When this was last done.</param>
    public async Task KeepListeningAsync(ShopifyConnection connection, string token, DateTimeOffset? lookedAt, CancellationToken cancellationToken)
    {
        static string Hour(DateTimeOffset at) => at.UtcDateTime.ToString("yyyyMMddHH", CultureInfo.InvariantCulture);
        var topics = Topics(connection, connection.StockSharedAt is not null);
        if ((lookedAt is { } last && Hour(last) == Hour(time.GetUtcNow()) && connection.WebhookIds.Length >= topics.Length)
            || EndpointHelpers.TrimOrNull(configuration["Integrations:PublicBaseUrl"]) is not { } address)
        {
            return;
        }

        try
        {
            await ListenAsync(connection, token, address, topics, cancellationToken);
        }
        catch (ShopifyApiException exception)
        {
            logger.LogWarning(exception, "Couldn't ask Shopify for alerts for connection {ConnectionId}.", connection.Id);
        }
    }

    /// <summary>Asks for the ones that are missing, with the ones about stock.</summary>
    public Task ListenToStockAsync(ShopifyConnection connection, string token, string baseUrl, CancellationToken cancellationToken) =>
        ListenAsync(connection, token, baseUrl, Topics(connection, sharesStock: true), cancellationToken);

    private static string[] Topics(ShopifyConnection connection, bool sharesStock) =>
        [NewOrder, Uninstalled, .. connection.Follows ? OrderChanges : [], .. sharesStock ? (string[])[Stock] : []];

    private async Task ListenAsync(ShopifyConnection connection, string token, string baseUrl, string[] topics, CancellationToken cancellationToken)
    {
        var address = ShopifyEndpoints.WebhookAddress(baseUrl, connection.Id);
        if (!address.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var alerts = (await shopify.ListWebhooksAsync(connection.ShopDomain, token, address, cancellationToken)).ToList();
        ShopifyApiException? refused = null;
        foreach (var topic in topics.Where(topic => alerts.TrueForAll(alert => alert.Topic != topic)).ToList())
        {
            try
            {
                alerts.Add(new(await shopify.CreateWebhookAsync(connection.ShopDomain, token, topic, address, cancellationToken), topic));
            }
            catch (ShopifyApiException exception) when (exception.Status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity)
            {
                // It won't send this one. The others still help.
                refused = exception;
            }
        }

        var ids = alerts.Select(alert => alert.Id).Order().ToArray();
        if (!ids.SequenceEqual(connection.WebhookIds.Order()))
        {
            await using var save = dataSource.CreateCommand(
                "update public.integration_connections set webhook_ids = @ids where id = @id and disconnected_at is null");
            save.Parameters.AddWithValue("id", connection.Id);
            save.Parameters.AddWithValue("ids", ids);
            await save.ExecuteNonQueryAsync(cancellationToken);
        }

        if (refused is not null)
        {
            throw refused;
        }
    }
}
