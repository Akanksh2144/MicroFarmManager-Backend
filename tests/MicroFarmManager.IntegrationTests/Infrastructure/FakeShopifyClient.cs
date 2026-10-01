using System.Collections.Concurrent;
using System.Text.Json;
using MicroFarmManager.Api.Integrations;

namespace MicroFarmManager.IntegrationTests.Infrastructure;

/// <summary>Stands in for the Shopify Admin API; each test uses its own shop domain.</summary>
public sealed class FakeShopifyClient : IShopifyClient
{
    public const string ValidToken = "shpat_integration_token";

    private readonly ConcurrentDictionary<string, List<JsonElement>> _orders = new(StringComparer.OrdinalIgnoreCase);

    public const string ValidClientId = "integration-client-id";

    public Task<ShopifyAccessToken> RequestAccessTokenAsync(string shopDomain, string clientId, string clientSecret, CancellationToken cancellationToken)
    {
        if (clientId != ValidClientId)
        {
            throw new ShopifyApiException("Shopify did not accept the Client ID and secret.");
        }

        return Task.FromResult(new ShopifyAccessToken(ValidToken, DateTimeOffset.UtcNow.AddHours(24)));
    }

    public void AddOrder(string shopDomain, JsonElement order) =>
        _orders.GetOrAdd(shopDomain, _ => []).Add(order);

    public Task<ShopifyShop> GetShopAsync(string shopDomain, string accessToken, CancellationToken cancellationToken) =>
        accessToken == ValidToken
            ? Task.FromResult(new ShopifyShop($"Shop {shopDomain}", "INR"))
            : throw new ShopifyApiException("Shopify did not accept the access token.");

    public Task<ShopifyOrderPage> ListOrdersAsync(
        string shopDomain,
        string accessToken,
        DateTimeOffset createdAtMin,
        string? pageInfo,
        CancellationToken cancellationToken) =>
        Task.FromResult(new ShopifyOrderPage(_orders.TryGetValue(shopDomain, out var orders) ? [.. orders] : [], null));

    public Task<long> CreateWebhookAsync(string shopDomain, string accessToken, string topic, string address, CancellationToken cancellationToken) =>
        Task.FromResult(42L);

    public Task DeleteWebhookAsync(string shopDomain, string accessToken, long webhookId, CancellationToken cancellationToken) =>
        Task.CompletedTask;
}
