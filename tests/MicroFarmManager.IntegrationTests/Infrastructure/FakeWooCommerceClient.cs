using System.Collections.Concurrent;
using System.Text.Json;
using MicroFarmManager.Api.Integrations;

namespace MicroFarmManager.IntegrationTests.Infrastructure;

/// <summary>Stands in for a store's WooCommerce REST API; each test uses its own store address.</summary>
public sealed class FakeWooCommerceClient : IWooCommerceClient
{
    public const string ValidKey = "ck_integration_key";
    public const string ValidSecret = "cs_integration_secret";

    private readonly ConcurrentDictionary<string, List<JsonElement>> _orders = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, List<JsonElement>> _products = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<long, List<JsonElement>>> _variations = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (string Currency, string WeightUnit)> _settings = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<long, (string Topic, string Url, string Secret)>> _webhooks =
        new(StringComparer.OrdinalIgnoreCase);
    private long _nextWebhookId = 100;

    public void AddOrder(string storeAddress, JsonElement order) =>
        _orders.GetOrAdd(storeAddress, _ => []).Add(order);

    public void AddProduct(string storeAddress, JsonElement product) =>
        _products.GetOrAdd(storeAddress, _ => []).Add(product);

    public void AddVariation(string storeAddress, long productId, JsonElement variation) =>
        _variations.GetOrAdd(storeAddress, _ => new()).GetOrAdd(productId, _ => []).Add(variation);

    public void SetSettings(string storeAddress, string currency, string weightUnit) =>
        _settings[storeAddress] = (currency, weightUnit);

    public IReadOnlyCollection<(string Topic, string Url, string Secret)> Webhooks(string storeAddress) =>
        _webhooks.TryGetValue(storeAddress, out var hooks) ? [.. hooks.Values] : [];

    public Task<WooCommerceStore> GetStoreAsync(string storeAddress, CancellationToken cancellationToken) =>
        storeAddress.StartsWith("not-woo", StringComparison.OrdinalIgnoreCase)
            ? throw new WooCommerceApiException("That address is a WordPress site without WooCommerce's REST API.")
            : Task.FromResult(new WooCommerceStore($"Store {storeAddress}", storeAddress));

    public Task VerifyCredentialsAsync(string storeAddress, WooCommerceCredentials credentials, CancellationToken cancellationToken)
    {
        Check(credentials);
        return Task.CompletedTask;
    }

    private readonly ConcurrentDictionary<string, (int PageSize, TimeSpan Delay)> _paging = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Serves the store's orders <paramref name="pageSize"/> at a time, each page taking <paramref name="delay"/>.</summary>
    public void SetPaging(string storeAddress, int pageSize, TimeSpan delay) => _paging[storeAddress] = (pageSize, delay);

    private readonly ConcurrentDictionary<string, bool> _unsorted = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Lists the store's orders in the order they were added instead of oldest first.</summary>
    public void ServeAsAdded(string storeAddress) => _unsorted[storeAddress] = true;

    public async Task<WooCommerceOrderPage> ListOrdersAsync(
        string storeAddress,
        WooCommerceCredentials credentials,
        DateTimeOffset modifiedAfter,
        int page,
        CancellationToken cancellationToken)
    {
        Check(credentials);
        var listed = _orders.TryGetValue(storeAddress, out var stored)
            ? stored.Where(o => (ModifiedAt(o) ?? DateTimeOffset.MaxValue) >= modifiedAfter)
            : [];
        List<JsonElement> all = _unsorted.ContainsKey(storeAddress)
            ? [.. listed]
            : [.. listed.OrderBy(o => WooCommerceOrder.ProviderCreatedAt(o) ?? DateTimeOffset.MinValue)];
        if (!_paging.TryGetValue(storeAddress, out var paging))
        {
            return new WooCommerceOrderPage(page == 1 ? all : [], false);
        }

        await Task.Delay(paging.Delay, cancellationToken);
        return new WooCommerceOrderPage([.. all.Skip((page - 1) * paging.PageSize).Take(paging.PageSize)], page * paging.PageSize < all.Count);
    }

    public Task<WooCommerceStoreSettings> GetSettingsAsync(string storeAddress, WooCommerceCredentials credentials, CancellationToken cancellationToken)
    {
        Check(credentials);
        var settings = _settings.TryGetValue(storeAddress, out var stored) ? stored : ("INR", "kg");
        return Task.FromResult(new WooCommerceStoreSettings(settings.Item1, settings.Item2));
    }

    public Task<WooCommerceProductPage> ListProductsAsync(string storeAddress, WooCommerceCredentials credentials, int page, CancellationToken cancellationToken)
    {
        Check(credentials);
        var products = _products.TryGetValue(storeAddress, out var stored) ? stored : [];
        return Task.FromResult(new WooCommerceProductPage(page == 1 ? products : [], false));
    }

    public Task<WooCommerceProductPage> ListVariationsAsync(string storeAddress, WooCommerceCredentials credentials, long productId, int page, CancellationToken cancellationToken)
    {
        Check(credentials);
        var variations = _variations.TryGetValue(storeAddress, out var byProduct) && byProduct.TryGetValue(productId, out var stored)
            ? stored
            : [];
        return Task.FromResult(new WooCommerceProductPage(page == 1 ? variations : [], false));
    }

    private static DateTimeOffset? ModifiedAt(JsonElement order) =>
        order.TryGetProperty("date_modified_gmt", out var modified)
            && modified.ValueKind == JsonValueKind.String
            && DateTime.TryParse(
                modified.GetString(),
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                out var utc)
            ? new DateTimeOffset(utc, TimeSpan.Zero)
            : WooCommerceOrder.ProviderCreatedAt(order);

    public Task<long> CreateWebhookAsync(
        string storeAddress,
        WooCommerceCredentials credentials,
        string topic,
        string deliveryUrl,
        string secret,
        CancellationToken cancellationToken)
    {
        Check(credentials);
        var id = Interlocked.Increment(ref _nextWebhookId);
        _webhooks.GetOrAdd(storeAddress, _ => new())[id] = (topic, deliveryUrl, secret);
        return Task.FromResult(id);
    }

    public Task DeleteWebhookAsync(string storeAddress, WooCommerceCredentials credentials, long webhookId, CancellationToken cancellationToken)
    {
        Check(credentials);
        if (_webhooks.TryGetValue(storeAddress, out var hooks))
        {
            hooks.TryRemove(webhookId, out _);
        }

        return Task.CompletedTask;
    }

    private static void Check(WooCommerceCredentials credentials)
    {
        if (credentials.ConsumerKey != ValidKey || credentials.ConsumerSecret != ValidSecret)
        {
            throw new WooCommerceApiException("WooCommerce did not accept MicroFarm Manager's keys.");
        }
    }
}
