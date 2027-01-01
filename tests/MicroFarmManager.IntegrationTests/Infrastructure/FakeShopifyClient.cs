using System.Collections.Concurrent;
using System.Text.Json;
using MicroFarmManager.Api.Integrations;

namespace MicroFarmManager.IntegrationTests.Infrastructure;

/// <summary>Stands in for the Shopify Admin API; each test uses its own shop domain.</summary>
public sealed class FakeShopifyClient : IShopifyClient
{
    public const string ValidToken = "shpat_integration_token";

    private readonly ConcurrentDictionary<string, List<JsonElement>> _orders = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, List<JsonElement>> _products = new(StringComparer.OrdinalIgnoreCase);

    public const string ValidClientId = "integration-client-id";
    public const string NotInstalledClientId = "integration-not-installed";

    public Task<ShopifyAccessToken> RequestAccessTokenAsync(string shopDomain, string clientId, string clientSecret, CancellationToken cancellationToken)
    {
        if (clientId == NotInstalledClientId)
        {
            throw new ShopifyApiException("Your app isn't installed on this store yet.", System.Net.HttpStatusCode.BadRequest, ShopifyRefusals.NotInstalled);
        }

        if (clientId != ValidClientId)
        {
            throw new ShopifyApiException("Shopify did not accept the Client ID and secret.");
        }

        return Task.FromResult(new ShopifyAccessToken(ValidToken, DateTimeOffset.UtcNow.AddHours(24)));
    }

    public void AddOrder(string shopDomain, JsonElement order) =>
        _orders.GetOrAdd(shopDomain, _ => []).Add(order);

    public void AddProduct(string shopDomain, JsonElement product) =>
        _products.GetOrAdd(shopDomain, _ => []).Add(product);

    public Task<ShopifyShop> GetShopAsync(string shopDomain, string accessToken, CancellationToken cancellationToken) =>
        accessToken == ValidToken
            ? Task.FromResult(new ShopifyShop($"Shop {shopDomain}", "INR"))
            : throw new ShopifyApiException("Shopify did not accept the access token.");

    private readonly ConcurrentDictionary<string, (int PageSize, TimeSpan Delay)> _paging = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Serves the shop's orders <paramref name="pageSize"/> at a time, each page taking <paramref name="delay"/>.</summary>
    public void SetPaging(string shopDomain, int pageSize, TimeSpan delay) => _paging[shopDomain] = (pageSize, delay);

    private readonly ConcurrentDictionary<string, bool> _unsorted = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Lists the shop's orders in the order they were added instead of oldest first.</summary>
    public void ServeAsAdded(string shopDomain) => _unsorted[shopDomain] = true;

    public async Task<ShopifyOrderPage> ListOrdersAsync(
        string shopDomain,
        string accessToken,
        DateTimeOffset createdAtMin,
        string? pageInfo,
        CancellationToken cancellationToken)
    {
        var listed = _orders.TryGetValue(shopDomain, out var stored)
            ? stored.Where(o => (ShopifyOrder.ProviderCreatedAt(o) ?? DateTimeOffset.MaxValue) >= createdAtMin)
            : [];
        List<JsonElement> orders = _unsorted.ContainsKey(shopDomain)
            ? [.. listed]
            : [.. listed.OrderBy(o => ShopifyOrder.ProviderCreatedAt(o) ?? DateTimeOffset.MinValue)];
        if (!_paging.TryGetValue(shopDomain, out var paging))
        {
            return new ShopifyOrderPage(orders, null);
        }

        await Task.Delay(paging.Delay, cancellationToken);
        var page = pageInfo is null ? 0 : int.Parse(pageInfo, System.Globalization.CultureInfo.InvariantCulture);
        var next = (page + 1) * paging.PageSize < orders.Count ? (page + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        return new ShopifyOrderPage([.. orders.Skip(page * paging.PageSize).Take(paging.PageSize)], next);
    }

    /// <summary>Hands out one product a page, as Shopify would write it.</summary>
    public Task<ShopifyCatalogPage> ListProductsAsync(string shopDomain, string accessToken, string? cursor, CancellationToken cancellationToken)
    {
        if (accessToken != ValidToken)
        {
            throw new ShopifyApiException("Shopify did not accept the access token.");
        }

        var products = _products.TryGetValue(shopDomain, out var stored) ? stored : [];
        var at = cursor is null ? 0 : int.Parse(cursor, System.Globalization.CultureInfo.InvariantCulture);
        return Task.FromResult(ShopifyCatalog.Parse(JsonSerializer.SerializeToElement(new
        {
            shop = new { currencyCode = "INR", taxesIncluded = true },
            productsCount = new { count = products.Count },
            products = new
            {
                pageInfo = new { hasNextPage = at + 1 < products.Count, endCursor = (at + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) },
                nodes = products.Skip(at).Take(1),
            },
        })));
    }

    private readonly ConcurrentDictionary<string, string[]> _permissions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _customerDetails = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IReadOnlyList<ShopifyLocation>> _locations = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IReadOnlyList<ShopifyShopItem>> _items = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A store that lets the app do everything has these two places.</summary>
    public static readonly ShopifyLocation MainShop = new("501", "Main shop", "12 MG Road, Hyderabad, 500001", true);
    public static readonly ShopifyLocation Warehouse = new("502", "Warehouse", null, false);

    public void Allow(string shopDomain, params string[] permissions) => _permissions[shopDomain] = permissions;

    public void SetCustomerDetails(string shopDomain, string value) => _customerDetails[shopDomain] = value;

    public void SetLocations(string shopDomain, params ShopifyLocation[] locations) => _locations[shopDomain] = locations;

    /// <summary>Everything the store sells now. Handed out two at a time.</summary>
    public void Sells(string shopDomain, params ShopifyShopItem[] items) => _items[shopDomain] = items;

    public Task<IReadOnlyList<string>> ListPermissionsAsync(string shopDomain, string accessToken, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>(_permissions.GetValueOrDefault(shopDomain, ShopifyPermissions.Needed));

    public Task<IReadOnlyList<ShopifyLocation>> ListLocationsAsync(string shopDomain, string accessToken, CancellationToken cancellationToken) =>
        Task.FromResult(_locations.GetValueOrDefault(shopDomain, [MainShop, Warehouse]));

    public Task<string> CheckCustomerDetailsAsync(string shopDomain, string accessToken, CancellationToken cancellationToken) =>
        Task.FromResult(_customerDetails.GetValueOrDefault(shopDomain, ShopifyCustomerDetails.Yes));

    public Task<ShopifyShopItemPage> ListShopItemsAsync(string shopDomain, string accessToken, string? cursor, CancellationToken cancellationToken)
    {
        if (accessToken != ValidToken)
        {
            throw new ShopifyApiException("Shopify did not accept the access token.");
        }

        const int size = 2;
        var items = _items.GetValueOrDefault(shopDomain, []);
        var at = cursor is null ? 0 : int.Parse(cursor, System.Globalization.CultureInfo.InvariantCulture);
        return Task.FromResult(new ShopifyShopItemPage(
            [.. items.Skip(at).Take(size)],
            at + size < items.Count ? (at + size).ToString(System.Globalization.CultureInfo.InvariantCulture) : null));
    }

    public Task<long> CreateWebhookAsync(string shopDomain, string accessToken, string topic, string address, CancellationToken cancellationToken) =>
        Task.FromResult(42L);

    public Task DeleteWebhookAsync(string shopDomain, string accessToken, long webhookId, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    /// <summary>Codes the fake accepts: a normal grant, one that expires within minutes, and one missing read_orders.</summary>
    public const string ValidCode = "oauth-code";
    public const string ExpiringCode = "oauth-code-expiring";
    public const string NarrowCode = "oauth-code-narrow";

    private readonly ConcurrentDictionary<string, int> _refreshes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _revoked = new(StringComparer.OrdinalIgnoreCase);

    public int RefreshCount(string shopDomain) => _refreshes.GetValueOrDefault(shopDomain);

    public bool WasRevoked(string shopDomain) => _revoked.ContainsKey(shopDomain);

    public Task<ShopifyOAuthToken> ExchangeCodeAsync(string shopDomain, string clientId, string clientSecret, string code, CancellationToken cancellationToken) =>
        code switch
        {
            ValidCode => Task.FromResult(new ShopifyOAuthToken(ValidToken, DateTimeOffset.UtcNow.AddHours(1), "shprt_refresh_1", "read_orders,read_products")),
            ExpiringCode => Task.FromResult(new ShopifyOAuthToken(ValidToken, DateTimeOffset.UtcNow.AddMinutes(1), "shprt_refresh_1", "read_orders,read_products")),
            NarrowCode => Task.FromResult(new ShopifyOAuthToken(ValidToken, null, null, "read_products")),
            _ => throw new ShopifyApiException("Shopify did not accept the sign-in."),
        };

    public Task<ShopifyOAuthToken> RefreshTokenAsync(string shopDomain, string clientId, string clientSecret, string refreshToken, CancellationToken cancellationToken)
    {
        _refreshes.AddOrUpdate(shopDomain, 1, (_, n) => n + 1);
        return Task.FromResult(new ShopifyOAuthToken(ValidToken, DateTimeOffset.UtcNow.AddHours(1), "shprt_refresh_2", "read_orders,read_products"));
    }

    public Task RevokeAsync(string shopDomain, string accessToken, CancellationToken cancellationToken)
    {
        _revoked[shopDomain] = true;
        return Task.CompletedTask;
    }
}
