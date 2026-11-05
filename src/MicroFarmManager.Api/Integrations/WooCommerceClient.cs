using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace MicroFarmManager.Api.Integrations;

/// <param name="Address">Where the store's REST API actually lives (host plus optional sub-folder), after redirects.</param>
public sealed record WooCommerceStore(string Name, string Address);

public sealed record WooCommerceCredentials(string ConsumerKey, string ConsumerSecret);

public sealed record WooCommerceOrderPage(IReadOnlyList<JsonElement> Orders, bool HasMore);

public sealed record WooCommerceStoreSettings(string Currency, string WeightUnit);

public sealed record WooCommerceProductPage(IReadOnlyList<JsonElement> Products, bool HasMore);

/// <summary>A WooCommerce REST API call failed; <see cref="Exception.Message"/> is safe to show the farm.</summary>
public sealed class WooCommerceApiException(string message, HttpStatusCode? status = null) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;
}

/// <summary>The WooCommerce REST API (wc/v3) calls the order import needs. Stores are always reached over HTTPS.</summary>
public interface IWooCommerceClient
{
    /// <summary>Checks the address is a WordPress site with WooCommerce's REST API and reads its name.</summary>
    Task<WooCommerceStore> GetStoreAsync(string storeAddress, CancellationToken cancellationToken);

    Task VerifyCredentialsAsync(string storeAddress, WooCommerceCredentials credentials, CancellationToken cancellationToken);

    /// <summary>Paid or in-progress orders changed after <paramref name="modifiedAfter"/>, oldest first, one page at a time from 1.</summary>
    Task<WooCommerceOrderPage> ListOrdersAsync(
        string storeAddress,
        WooCommerceCredentials credentials,
        DateTimeOffset modifiedAfter,
        int page,
        CancellationToken cancellationToken);

    /// <summary>The store's currency and the unit it uses for product weight.</summary>
    Task<WooCommerceStoreSettings> GetSettingsAsync(string storeAddress, WooCommerceCredentials credentials, CancellationToken cancellationToken);

    /// <summary>Published products, one page at a time from 1.</summary>
    Task<WooCommerceProductPage> ListProductsAsync(string storeAddress, WooCommerceCredentials credentials, int page, CancellationToken cancellationToken);

    /// <summary>Variations of one variable product, one page at a time from 1.</summary>
    Task<WooCommerceProductPage> ListVariationsAsync(string storeAddress, WooCommerceCredentials credentials, long productId, int page, CancellationToken cancellationToken);

    Task<long> CreateWebhookAsync(
        string storeAddress,
        WooCommerceCredentials credentials,
        string topic,
        string deliveryUrl,
        string secret,
        CancellationToken cancellationToken);

    /// <summary>A webhook the store already deleted is not an error.</summary>
    Task DeleteWebhookAsync(string storeAddress, WooCommerceCredentials credentials, long webhookId, CancellationToken cancellationToken);
}

public sealed class WooCommerceClient(HttpClient http) : IWooCommerceClient
{
    private const int PageSize = 50;
    public const string ImportableStatuses = "processing,on-hold,completed";

    public async Task<WooCommerceStore> GetStoreAsync(string storeAddress, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{storeAddress}/wp-json/");
        using var response = await SendRawAsync(request, storeAddress, cancellationToken);
        var finalUri = response.RequestMessage?.RequestUri;
        var address = finalUri is not null && finalUri.Scheme == Uri.UriSchemeHttps
            ? AddressOf(finalUri) ?? storeAddress
            : storeAddress;

        // Security plugins often hide the REST index from visitors; WooCommerce
        // still answers signed-in API calls, which are checked next.
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return new(address, address);
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new WooCommerceApiException(
                $"{storeAddress} has no WordPress REST API. Check the address, and that permalinks are not set to Plain in Settings → Permalinks.",
                response.StatusCode);
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new WooCommerceApiException($"{storeAddress} answered {(int)response.StatusCode}.", response.StatusCode);
        }

        JsonElement body;
        try
        {
            body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        }
        catch (JsonException)
        {
            throw new WooCommerceApiException($"{storeAddress} did not answer like a WordPress site. Check the address.");
        }

        if (body.ValueKind != JsonValueKind.Object)
        {
            throw new WooCommerceApiException($"{storeAddress} did not answer like a WordPress site. Check the address.");
        }

        var hasWooCommerce = body.TryGetProperty("namespaces", out var namespaces)
            && namespaces.ValueKind == JsonValueKind.Array
            && namespaces.EnumerateArray().Any(n => n.ValueKind == JsonValueKind.String && n.GetString() == "wc/v3");
        if (!hasWooCommerce)
        {
            throw new WooCommerceApiException($"WooCommerce is not active on {address}. Install and activate WooCommerce, then try again.");
        }

        var name = body.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(n.GetString())
            ? WebUtility.HtmlDecode(n.GetString()!.Trim())
            : address;
        return new(name.Length > 200 ? name[..200] : name, address);
    }

    public async Task VerifyCredentialsAsync(string storeAddress, WooCommerceCredentials credentials, CancellationToken cancellationToken)
    {
        using var _ = await SendAsync(HttpMethod.Get, storeAddress, credentials, "orders?per_page=1", null, cancellationToken);
    }

    public async Task<WooCommerceOrderPage> ListOrdersAsync(
        string storeAddress,
        WooCommerceCredentials credentials,
        DateTimeOffset modifiedAfter,
        int page,
        CancellationToken cancellationToken)
    {
        var after = modifiedAfter.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        var path = $"orders?per_page={PageSize}&page={page}&orderby=date&order=asc&status={ImportableStatuses}"
            + $"&modified_after={Uri.EscapeDataString(after)}&dates_are_gmt=true";
        using var response = await SendAsync(HttpMethod.Get, storeAddress, credentials, path, null, cancellationToken);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        if (body.ValueKind != JsonValueKind.Array)
        {
            throw new WooCommerceApiException("WooCommerce sent back something other than a list of orders.");
        }

        var orders = body.EnumerateArray().Select(o => o.Clone()).ToList();
        var totalPages = response.Headers.TryGetValues("X-WP-TotalPages", out var values)
            && int.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var total)
            ? total
            : page;
        return new(orders, page < totalPages && orders.Count > 0);
    }

    public async Task<WooCommerceStoreSettings> GetSettingsAsync(string storeAddress, WooCommerceCredentials credentials, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, storeAddress, credentials, "settings/general", null, cancellationToken);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        if (body.ValueKind != JsonValueKind.Array)
        {
            throw new WooCommerceApiException("WooCommerce sent back something other than its settings.");
        }

        var currency = "USD";
        var weightUnit = "kg";
        foreach (var setting in body.EnumerateArray())
        {
            var id = StorefrontJson.Text(setting, "id");
            var value = StorefrontJson.Text(setting, "value");
            if (id == "woocommerce_currency" && value is not null)
            {
                currency = value.ToUpperInvariant();
            }
            else if (id == "woocommerce_weight_unit" && value is not null)
            {
                weightUnit = value;
            }
        }

        return new(currency, weightUnit);
    }

    public Task<WooCommerceProductPage> ListProductsAsync(string storeAddress, WooCommerceCredentials credentials, int page, CancellationToken cancellationToken) =>
        ListCatalogAsync(storeAddress, credentials, $"products?per_page={PageSize}&page={page}&status=publish&orderby=id&order=asc", page, cancellationToken);

    public Task<WooCommerceProductPage> ListVariationsAsync(string storeAddress, WooCommerceCredentials credentials, long productId, int page, CancellationToken cancellationToken) =>
        ListCatalogAsync(storeAddress, credentials, $"products/{productId}/variations?per_page={PageSize}&page={page}&orderby=id&order=asc", page, cancellationToken);

    private async Task<WooCommerceProductPage> ListCatalogAsync(
        string storeAddress,
        WooCommerceCredentials credentials,
        string path,
        int page,
        CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, storeAddress, credentials, path, null, cancellationToken);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        if (body.ValueKind != JsonValueKind.Array)
        {
            throw new WooCommerceApiException("WooCommerce sent back something other than a list of products.");
        }

        var products = body.EnumerateArray().Select(p => p.Clone()).ToList();
        var totalPages = response.Headers.TryGetValues("X-WP-TotalPages", out var values)
            && int.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var total)
            ? total
            : page;
        return new(products, page < totalPages && products.Count > 0);
    }

    public async Task<long> CreateWebhookAsync(
        string storeAddress,
        WooCommerceCredentials credentials,
        string topic,
        string deliveryUrl,
        string secret,
        CancellationToken cancellationToken)
    {
        var payload = new
        {
            name = $"{WooCommerceAuth.AppName}: {topic}",
            topic,
            delivery_url = deliveryUrl,
            secret,
            status = "active",
        };
        using var response = await SendAsync(HttpMethod.Post, storeAddress, credentials, "webhooks", payload, cancellationToken);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        return body.TryGetProperty("id", out var id) && id.TryGetInt64(out var value)
            ? value
            : throw new WooCommerceApiException("WooCommerce did not return the new webhook's id.");
    }

    public async Task DeleteWebhookAsync(string storeAddress, WooCommerceCredentials credentials, long webhookId, CancellationToken cancellationToken)
    {
        try
        {
            using var _ = await SendAsync(HttpMethod.Delete, storeAddress, credentials, $"webhooks/{webhookId}?force=true", null, cancellationToken);
        }
        catch (WooCommerceApiException exception) when (exception.Status is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
        }
    }

    /// <summary>
    /// Sends the keys as HTTP Basic auth; some hosts strip that header before
    /// PHP sees it, so a 401 is retried once with the keys as query parameters,
    /// which WooCommerce also accepts over HTTPS.
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string storeAddress,
        WooCommerceCredentials credentials,
        string path,
        object? payload,
        CancellationToken cancellationToken)
    {
        var url = $"https://{storeAddress}/wp-json/wc/v3/{path}";
        var response = await SendRawAsync(Build(method, url, payload, credentials, inQuery: false), storeAddress, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            response.Dispose();
            response = await SendRawAsync(Build(method, url, payload, credentials, inQuery: true), storeAddress, cancellationToken);
        }

        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        var status = response.StatusCode;
        var detail = await ErrorDetailAsync(response, cancellationToken);
        response.Dispose();
        throw new WooCommerceApiException(status switch
        {
            HttpStatusCode.Unauthorized => "WooCommerce did not accept MicroFarm Manager's API key. Disconnect and connect the store again.",
            HttpStatusCode.Forbidden => "WooCommerce refused the request. Make sure the MicroFarm Manager key in WooCommerce → Settings → Advanced → REST API has Read/Write access.",
            HttpStatusCode.NotFound => $"WooCommerce could not find {path.Split('?')[0]} on {storeAddress}.",
            HttpStatusCode.TooManyRequests => "The store is rate limiting requests. Try again in a minute.",
            _ => $"WooCommerce answered {(int)status}{(detail is null ? "" : $": {detail}")}.",
        }, status);
    }

    private static HttpRequestMessage Build(HttpMethod method, string url, object? payload, WooCommerceCredentials credentials, bool inQuery)
    {
        if (inQuery)
        {
            url += (url.Contains('?') ? "&" : "?")
                + $"consumer_key={Uri.EscapeDataString(credentials.ConsumerKey)}&consumer_secret={Uri.EscapeDataString(credentials.ConsumerSecret)}";
        }

        var request = new HttpRequestMessage(method, url);
        if (!inQuery)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue(
                "Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{credentials.ConsumerKey}:{credentials.ConsumerSecret}")));
        }

        if (payload is not null)
        {
            request.Content = JsonContent.Create(payload);
        }

        return request;
    }

    private async Task<HttpResponseMessage> SendRawAsync(HttpRequestMessage request, string storeAddress, CancellationToken cancellationToken)
    {
        try
        {
            return await http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException)
        {
            throw new WooCommerceApiException($"Could not reach {storeAddress} over HTTPS. Check the store address.");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new WooCommerceApiException($"{storeAddress} did not answer in time. Try again.");
        }
        finally
        {
            request.Dispose();
        }
    }

    private static string? AddressOf(Uri restIndex)
    {
        var path = restIndex.AbsolutePath;
        var at = path.LastIndexOf("/wp-json", StringComparison.Ordinal);
        if (at < 0)
        {
            return null;
        }

        var prefix = path[..at].TrimEnd('/');
        return $"{restIndex.Host.ToLowerInvariant()}{prefix}";
    }

    private static async Task<string?> ErrorDetailAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
            {
                var text = message.GetString();
                return text is { Length: > 300 } ? text[..300] : text;
            }
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
        }

        return null;
    }
}
