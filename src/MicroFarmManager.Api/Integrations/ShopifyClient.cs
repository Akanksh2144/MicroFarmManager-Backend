using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MicroFarmManager.Api.Integrations;

public sealed record ShopifyShop(string Name, string Currency);

/// <param name="NextPageInfo">Cursor for the next page, or null on the last page.</param>
public sealed record ShopifyOrderPage(IReadOnlyList<JsonElement> Orders, string? NextPageInfo);

/// <summary>A Shopify Admin API call failed; <see cref="Exception.Message"/> is safe to show the farm.</summary>
/// <param name="reason">One of <see cref="ShopifyRefusals"/> when Shopify said what was wrong with the app or its codes.</param>
public sealed class ShopifyApiException(string message, HttpStatusCode? status = null, string? reason = null) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;

    public string? Reason { get; } = reason;
}

/// <summary>Shopify understood, and won't do it. The message is its own.</summary>
public sealed class ShopifyRefusedException(string message) : Exception(message);

/// <summary>Why Shopify wouldn't let an app in, so the panel can point at the step that fixes it.</summary>
public static class ShopifyRefusals
{
    public const string NotInstalled = "not_installed";
    public const string OtherAccount = "other_account";
    public const string ClientId = "client_id";
    public const string Secret = "secret";
}

public sealed record ShopifyAccessToken(string Token, DateTimeOffset ExpiresAt);

/// <param name="ExpiresAt">Null for non-expiring offline tokens.</param>
/// <param name="RefreshToken">Only for expiring offline tokens.</param>
/// <param name="Scope">Comma-separated scopes the merchant granted.</param>
public sealed record ShopifyOAuthToken(string AccessToken, DateTimeOffset? ExpiresAt, string? RefreshToken, string Scope);

/// <summary>The Shopify Admin API calls the order and product imports need.</summary>
public interface IShopifyClient
{
    /// <summary>Client credentials grant for a Dev Dashboard app in the store's own organization.</summary>
    Task<ShopifyAccessToken> RequestAccessTokenAsync(string shopDomain, string clientId, string clientSecret, CancellationToken cancellationToken);

    Task<ShopifyShop> GetShopAsync(string shopDomain, string accessToken, CancellationToken cancellationToken);

    /// <summary>Orders created at or after <paramref name="createdAtMin"/>, oldest first; pass the previous page's cursor to continue.</summary>
    Task<ShopifyOrderPage> ListOrdersAsync(
        string shopDomain,
        string accessToken,
        DateTimeOffset createdAtMin,
        string? pageInfo,
        CancellationToken cancellationToken);

    /// <summary>The same by when something last happened to them, whenever they were placed.</summary>
    Task<ShopifyOrderPage> ListChangedOrdersAsync(
        string shopDomain, string accessToken, DateTimeOffset updatedAtMin, string? pageInfo, CancellationToken cancellationToken);

    /// <summary>One order, or null when the store doesn't have it any more.</summary>
    Task<JsonElement?> ReadOrderAsync(string shopDomain, string accessToken, string orderId, CancellationToken cancellationToken);

    Task<ShopifyOrderMoney?> ReadOrderMoneyAsync(string shopDomain, string accessToken, string orderId, CancellationToken cancellationToken);

    /// <summary>What's left to send of an order, and what was sent. Null when the store doesn't have it any more.</summary>
    Task<ShopifySending?> ReadSendingAsync(string shopDomain, string accessToken, string orderId, CancellationToken cancellationToken);

    /// <summary>
    /// Marks items as sent, all from one place, and returns the parcel's number. Asked twice it makes two parcels, so look
    /// at what's left first. Throws <see cref="ShopifyRefusedException"/> when Shopify says no.
    /// </summary>
    /// <param name="notify">Shopify writes to the customer.</param>
    Task<string> SendOrderAsync(
        string shopDomain, string accessToken, IReadOnlyList<ShopifyToSend> parts, string? courier, string? number, string? url, bool notify,
        CancellationToken cancellationToken);

    Task ChangeTrackingAsync(
        string shopDomain, string accessToken, string parcelId, string? courier, string? number, string? url, bool notify, CancellationToken cancellationToken);

    /// <summary>The parcel wasn't sent after all.</summary>
    Task UndoSendingAsync(string shopDomain, string accessToken, string parcelId, CancellationToken cancellationToken);

    /// <summary>Active and draft products by title, one page at a time. Pass the previous page's cursor to continue.</summary>
    Task<ShopifyCatalogPage> ListProductsAsync(string shopDomain, string accessToken, string? cursor, CancellationToken cancellationToken);

    /// <summary>What the store lets the app do.</summary>
    Task<IReadOnlyList<string>> ListPermissionsAsync(string shopDomain, string accessToken, CancellationToken cancellationToken);

    /// <summary>The places the store keeps stock that are in use.</summary>
    Task<IReadOnlyList<ShopifyLocation>> ListLocationsAsync(string shopDomain, string accessToken, CancellationToken cancellationToken);

    /// <summary>One of <see cref="ShopifyCustomerDetails"/>.</summary>
    Task<string> CheckCustomerDetailsAsync(string shopDomain, string accessToken, CancellationToken cancellationToken);

    /// <summary>Everything the store sells, one page at a time. Pass the previous page's cursor to continue.</summary>
    Task<ShopifyShopItemPage> ListShopItemsAsync(string shopDomain, string accessToken, string? cursor, CancellationToken cancellationToken);

    /// <summary>
    /// Adds to the store's counts or takes off them. The same <paramref name="code"/> counts once, for 24 hours. Throws when
    /// it isn't known whether Shopify did it.
    /// </summary>
    /// <param name="reason">One of Shopify's own words for why.</param>
    Task<ShopifyStockResult> ChangeStockAsync(
        string shopDomain, string accessToken, Guid code, string locationId, string reason, IReadOnlyList<ShopifyStockChange> changes,
        CancellationToken cancellationToken);

    /// <summary>What the store has for sale of these items at one location, in the same order.</summary>
    Task<IReadOnlyList<ShopifyStockCount>> ReadStockAsync(
        string shopDomain, string accessToken, string locationId, IReadOnlyList<string> variantIds, CancellationToken cancellationToken);

    /// <summary>What Shopify tells <paramref name="address"/> about. It drops them when we don't answer for hours.</summary>
    Task<IReadOnlyList<ShopifyWebhook>> ListWebhooksAsync(string shopDomain, string accessToken, string address, CancellationToken cancellationToken);

    Task<long> CreateWebhookAsync(string shopDomain, string accessToken, string topic, string address, CancellationToken cancellationToken);

    Task DeleteWebhookAsync(string shopDomain, string accessToken, long webhookId, CancellationToken cancellationToken);

    /// <summary>Authorization code grant for MicroFarm Manager's own app; asks for an expiring offline token.</summary>
    Task<ShopifyOAuthToken> ExchangeCodeAsync(string shopDomain, string clientId, string clientSecret, string code, CancellationToken cancellationToken);

    Task<ShopifyOAuthToken> RefreshTokenAsync(string shopDomain, string clientId, string clientSecret, string refreshToken, CancellationToken cancellationToken);

    /// <summary>Uninstalls the app from the store; a token Shopify already revoked is not an error.</summary>
    Task RevokeAsync(string shopDomain, string accessToken, CancellationToken cancellationToken);
}

public sealed partial class ShopifyClient(HttpClient http, IConfiguration configuration) : IShopifyClient
{
    public const string DefaultApiVersion = "2026-10";
    private const int PageSize = 50;
    private const int MaxCatalogAttempts = 5;

    private readonly string _apiVersion = configuration["Shopify:ApiVersion"] is { Length: > 0 } version ? version : DefaultApiVersion;

    public async Task<ShopifyAccessToken> RequestAccessTokenAsync(
        string shopDomain,
        string clientId,
        string clientSecret,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://{shopDomain}/admin/oauth/access_token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = clientId,
                ["client_secret"] = clientSecret,
            }),
        };

        using var response = await SendRawAsync(request, shopDomain, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw Refused(response.StatusCode, await response.Content.ReadAsStringAsync(cancellationToken));
        }

        var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        var token = body.TryGetProperty("access_token", out var t) ? t.GetString() : null;
        if (string.IsNullOrEmpty(token))
        {
            throw new ShopifyApiException("Shopify did not return an access token.");
        }

        var seconds = body.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var s) ? s : 3600;
        return new(token, DateTimeOffset.UtcNow.AddSeconds(seconds));
    }

    /// <summary>
    /// Shopify names what's wrong somewhere in its answer, which can be a web page or JSON.
    /// See "Troubleshooting" on its page about the client credentials grant.
    /// </summary>
    internal static ShopifyApiException Refused(HttpStatusCode status, string answer)
    {
        bool Says(string word) => answer.Contains(word, StringComparison.OrdinalIgnoreCase);
        if (Says("app_not_installed"))
        {
            return new("Your app isn't installed on this store yet. Open it in Shopify, press Install app and pick your store.",
                status, ShopifyRefusals.NotInstalled);
        }

        if (Says("shop_not_permitted"))
        {
            return new("This app and this store belong to different Shopify accounts. Make the app in the account that owns the store.",
                status, ShopifyRefusals.OtherAccount);
        }

        if (Says("application_cannot_be_found"))
        {
            return new("Shopify doesn't know this Client ID. Copy it again from your app's Settings.", status, ShopifyRefusals.ClientId);
        }

        if (Says("invalid_client"))
        {
            return new("Shopify didn't accept the Client secret. Copy it again from your app's Settings.", status, ShopifyRefusals.Secret);
        }

        return status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound
            ? new("Shopify did not accept the Client ID and secret. Check them, and that the app is installed on this store and belongs to the same Shopify organization.", status)
            : new($"Shopify answered {(int)status} when asked for an access token.", status);
    }

    public async Task<ShopifyShop> GetShopAsync(string shopDomain, string accessToken, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, shopDomain, accessToken, "shop.json", null, cancellationToken);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        var shop = body.GetProperty("shop");
        return new(
            shop.TryGetProperty("name", out var name) ? name.GetString() ?? shopDomain : shopDomain,
            shop.TryGetProperty("currency", out var currency) ? currency.GetString() ?? "USD" : "USD");
    }

    public async Task<ShopifyOrderPage> ListOrdersAsync(
        string shopDomain,
        string accessToken,
        DateTimeOffset createdAtMin,
        string? pageInfo,
        CancellationToken cancellationToken)
    {
        // Shopify rejects other filters alongside page_info; the cursor carries them.
        var path = pageInfo is null
            ? $"orders.json?status=any&limit={PageSize}&order=created_at%20asc&created_at_min={Uri.EscapeDataString(createdAtMin.ToString("o"))}"
            : $"orders.json?limit={PageSize}&page_info={Uri.EscapeDataString(pageInfo)}";
        return await ReadOrdersAsync(shopDomain, accessToken, path, cancellationToken);
    }

    private async Task<ShopifyOrderPage> ReadOrdersAsync(string shopDomain, string accessToken, string path, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, shopDomain, accessToken, path, null, cancellationToken);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        var orders = body.GetProperty("orders").EnumerateArray().Select(o => o.Clone()).ToList();
        return new(orders, NextPageInfo(response));
    }

    /// <summary>
    /// Shopify gives each store a budget of points. A page that costs too much is asked for again
    /// in smaller parts, and one that comes too soon is asked for again after a short wait.
    /// </summary>
    public async Task<ShopifyCatalogPage> ListProductsAsync(string shopDomain, string accessToken, string? cursor, CancellationToken cancellationToken)
    {
        var first = ShopifyCatalog.PageSize;
        for (var attempt = 1; ; attempt++)
        {
            var payload = new { query = ShopifyCatalog.Query, variables = new { first, after = cursor, isFirst = cursor is null } };
            using var response = await SendAsync(HttpMethod.Post, shopDomain, accessToken, "graphql.json", payload, cancellationToken);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            switch (ShopifyCatalog.ErrorCode(body))
            {
                case null when body.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object:
                    return ShopifyCatalog.Parse(data);
                case "MAX_COST_EXCEEDED" when first > 1:
                    first /= 2;
                    break;
                case "THROTTLED" when attempt < MaxCatalogAttempts:
                    await Task.Delay(ShopifyCatalog.Wait(body), cancellationToken);
                    break;
                case "THROTTLED":
                    throw new ShopifyApiException("Shopify is busy. Try again in a minute.", HttpStatusCode.TooManyRequests);
                case "ACCESS_DENIED":
                    throw new ShopifyApiException(
                        "The Shopify app can't read products. Give it the read_products permission, then connect Shopify again.",
                        HttpStatusCode.Forbidden);
                default:
                    throw new ShopifyApiException("Shopify sent back something other than a list of products.");
            }
        }
    }

    public async Task<IReadOnlyList<string>> ListPermissionsAsync(string shopDomain, string accessToken, CancellationToken cancellationToken) =>
        ShopifyStore.Permissions(Data(await AskAsync(shopDomain, accessToken, ShopifyStore.PermissionsQuery, null, cancellationToken), "its permissions"));

    public async Task<IReadOnlyList<ShopifyLocation>> ListLocationsAsync(string shopDomain, string accessToken, CancellationToken cancellationToken) =>
        ShopifyStore.Locations(Data(await AskAsync(shopDomain, accessToken, ShopifyStore.LocationsQuery, null, cancellationToken), "its locations"));

    public async Task<string> CheckCustomerDetailsAsync(string shopDomain, string accessToken, CancellationToken cancellationToken) =>
        ShopifyStore.CustomerDetails(await AskAsync(shopDomain, accessToken, ShopifyStore.CustomersQuery, null, cancellationToken));

    public async Task<ShopifyShopItemPage> ListShopItemsAsync(string shopDomain, string accessToken, string? cursor, CancellationToken cancellationToken)
    {
        for (var first = ShopifyStore.ItemPageSize; ; first /= 2)
        {
            var body = await AskAsync(shopDomain, accessToken, ShopifyStore.ItemsQuery, new { first, after = cursor }, cancellationToken);
            if (first == 1 || ShopifyCatalog.ErrorCode(body) != "MAX_COST_EXCEEDED")
            {
                return ShopifyStore.Items(Data(body, "its products"));
            }
        }
    }

    /// <summary>One question to Shopify, asked again after a short wait when it came too soon.</summary>
    private async Task<JsonElement> AskAsync(string shopDomain, string accessToken, string query, object? variables, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var response = await SendAsync(HttpMethod.Post, shopDomain, accessToken, "graphql.json", new { query, variables }, cancellationToken);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            if (ShopifyCatalog.ErrorCode(body) != "THROTTLED")
            {
                return body;
            }

            if (attempt == MaxCatalogAttempts)
            {
                throw new ShopifyApiException("Shopify is busy. Try again in a minute.", HttpStatusCode.TooManyRequests);
            }

            await Task.Delay(ShopifyCatalog.Wait(body), cancellationToken);
        }
    }

    private static JsonElement Data(JsonElement body, string what) => ShopifyCatalog.ErrorCode(body) switch
    {
        null when body.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object => data,
        "ACCESS_DENIED" => throw new ShopifyApiException($"Shopify didn't let us read {what}. Check the permissions of your app.", HttpStatusCode.Forbidden),
        _ => throw new ShopifyApiException($"Couldn't read {what} from Shopify. Try again in a minute."),
    };

    public async Task<long> CreateWebhookAsync(string shopDomain, string accessToken, string topic, string address, CancellationToken cancellationToken)
    {
        var payload = new { webhook = new { topic, address, format = "json" } };
        using var response = await SendAsync(HttpMethod.Post, shopDomain, accessToken, "webhooks.json", payload, cancellationToken);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        return body.GetProperty("webhook").GetProperty("id").GetInt64();
    }

    public async Task DeleteWebhookAsync(string shopDomain, string accessToken, long webhookId, CancellationToken cancellationToken)
    {
        try
        {
            using var _ = await SendAsync(HttpMethod.Delete, shopDomain, accessToken, $"webhooks/{webhookId}.json", null, cancellationToken);
        }
        catch (ShopifyApiException exception) when (exception.Status == HttpStatusCode.NotFound)
        {
        }
    }

    public Task<ShopifyOAuthToken> ExchangeCodeAsync(
        string shopDomain,
        string clientId,
        string clientSecret,
        string code,
        CancellationToken cancellationToken) =>
        RequestOAuthTokenAsync(
            shopDomain,
            new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["client_secret"] = clientSecret,
                ["code"] = code,
                ["expiring"] = "1",
            },
            "Shopify did not accept the sign-in. Start connecting again from MicroFarm Manager.",
            cancellationToken);

    public Task<ShopifyOAuthToken> RefreshTokenAsync(
        string shopDomain,
        string clientId,
        string clientSecret,
        string refreshToken,
        CancellationToken cancellationToken) =>
        RequestOAuthTokenAsync(
            shopDomain,
            new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["client_secret"] = clientSecret,
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken,
            },
            "Shopify no longer accepts MicroFarm Manager's access. Disconnect and connect Shopify again.",
            cancellationToken);

    public async Task RevokeAsync(string shopDomain, string accessToken, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"https://{shopDomain}/admin/api_permissions/current.json");
        request.Headers.Add("X-Shopify-Access-Token", accessToken);
        using var response = await SendRawAsync(request, shopDomain, cancellationToken);
        if (!response.IsSuccessStatusCode
            && response.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound))
        {
            throw new ShopifyApiException($"Shopify answered {(int)response.StatusCode} when removing the app.", response.StatusCode);
        }
    }

    private async Task<ShopifyOAuthToken> RequestOAuthTokenAsync(
        string shopDomain,
        Dictionary<string, string> form,
        string rejectedMessage,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://{shopDomain}/admin/oauth/access_token")
        {
            Content = new FormUrlEncodedContent(form),
        };

        using var response = await SendRawAsync(request, shopDomain, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new ShopifyApiException(
                response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    ? rejectedMessage
                    : $"Shopify answered {(int)response.StatusCode} when asked for an access token.",
                response.StatusCode);
        }

        var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        var token = body.TryGetProperty("access_token", out var t) ? t.GetString() : null;
        if (string.IsNullOrEmpty(token))
        {
            throw new ShopifyApiException("Shopify did not return an access token.");
        }

        DateTimeOffset? expiresAt = body.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var seconds)
            ? DateTimeOffset.UtcNow.AddSeconds(seconds)
            : null;
        var refresh = body.TryGetProperty("refresh_token", out var r) ? r.GetString() : null;
        var scope = body.TryGetProperty("scope", out var s) ? s.GetString() ?? "" : "";
        return new(token, expiresAt, string.IsNullOrEmpty(refresh) ? null : refresh, scope);
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string shopDomain,
        string accessToken,
        string path,
        object? payload,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, $"https://{shopDomain}/admin/api/{_apiVersion}/{path}");
        request.Headers.Add("X-Shopify-Access-Token", accessToken);
        if (payload is not null)
        {
            request.Content = JsonContent.Create(payload);
        }

        var response = await SendRawAsync(request, shopDomain, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        var status = response.StatusCode;
        var detail = await ErrorDetailAsync(response, cancellationToken);
        response.Dispose();
        throw new ShopifyApiException(status switch
        {
            HttpStatusCode.Unauthorized => "Shopify rejected the Admin API access token.",
            HttpStatusCode.Forbidden => "The Shopify app is missing a permission. Give it the read_orders scope (and access to customer data), then reinstall it.",
            HttpStatusCode.NotFound => $"Shopify could not find {path.Split('?')[0]} on {shopDomain}.",
            HttpStatusCode.TooManyRequests => "Shopify is rate limiting requests. Try again in a minute.",
            _ => $"Shopify answered {(int)status}{(detail is null ? "" : $": {detail}")}.",
        }, status);
    }

    private async Task<HttpResponseMessage> SendRawAsync(HttpRequestMessage request, string shopDomain, CancellationToken cancellationToken)
    {
        try
        {
            return await http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException)
        {
            throw new ShopifyApiException($"Could not reach {shopDomain}. Check the store domain.");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ShopifyApiException("Shopify did not answer in time. Try again.");
        }
    }

    private static async Task<string?> ErrorDetailAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            if (body.TryGetProperty("errors", out var errors))
            {
                var text = errors.ValueKind == JsonValueKind.String ? errors.GetString() : errors.GetRawText();
                return text is { Length: > 300 } ? text[..300] : text;
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    private static string? NextPageInfo(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Link", out var links))
        {
            return null;
        }

        foreach (var link in string.Join(",", links).Split(','))
        {
            if (link.Contains("rel=\"next\"", StringComparison.Ordinal) && PageInfoPattern().Match(link) is { Success: true } match)
            {
                return Uri.UnescapeDataString(match.Groups[1].Value);
            }
        }

        return null;
    }

    [GeneratedRegex(@"[?&]page_info=([^&>]+)")]
    private static partial Regex PageInfoPattern();
}
