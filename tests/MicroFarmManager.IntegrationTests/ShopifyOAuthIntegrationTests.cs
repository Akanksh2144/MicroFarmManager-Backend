using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class ShopifyOAuthIntegrationTests(ApiFactory factory)
{
    private const string Path = "/api/v1/integrations/shopify";

    [IntegrationFact]
    public async Task ConnectingThroughShopifyStoresTheTokenAndVerifiesWebhooksWithTheAppSecret()
    {
        var farm = await factory.CreateFarmAsync("shopify-oauth");
        var domain = NewDomain();
        await CreateProductWithSkuAsync(farm, "oauth-mix");

        var status = await ConnectAsync(farm, domain, FakeShopifyClient.ValidCode);

        Assert.True(status.GetProperty("connected").GetBoolean());
        Assert.True(status.GetProperty("oauthAvailable").GetBoolean());
        Assert.Equal("oauth", status.Text("credentialType"));
        Assert.True(status.GetProperty("webhookActive").GetBoolean());
        Assert.DoesNotContain(FakeShopifyClient.ValidToken, status.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.integration_connections
            where organization_id = @id and credential_type = 'oauth' and api_secret_ciphertext is null
              and refresh_token_ciphertext is not null and granted_scopes = 'read_orders,read_products'
              and position(convert_to('shpat_', 'UTF8') in access_token_ciphertext) = 0
            """, farm.OrganizationId));

        var connectionId = await ConnectionIdAsync(farm);
        using var anonymous = factory.CreateClient();
        var order = Order(5001, "oauth-mix");
        Assert.Equal(HttpStatusCode.Unauthorized, await PostWebhookAsync(anonymous, connectionId, domain, "orders/create", order, "shpss_someone_else"));
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(anonymous, connectionId, domain, "orders/create", order, ApiFactory.ShopifyAppClientSecret));
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.sales_orders so
            join public.integration_order_imports i on i.sales_order_id = so.id and i.organization_id = so.organization_id
            where so.organization_id = @id and i.external_order_name = '#5001' and so.order_number ~ '^s[0-9]{6}-[a-z0-9]{3}$'
            """, farm.OrganizationId));

        // The topic header is not signed: a replayed order body sent as app/uninstalled keeps the connection.
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(anonymous, connectionId, domain, "app/uninstalled", order, ApiFactory.ShopifyAppClientSecret));
        Assert.True((await farm.Client.GetExpectingOkAsync(Path)).GetProperty("connected").GetBoolean());

        factory.Shopify.Uninstall(domain);
        var uninstalled = JsonDocument.Parse($$"""{"domain":"{{domain}}"}""").RootElement;
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(anonymous, connectionId, domain, "app/uninstalled", uninstalled, ApiFactory.ShopifyAppClientSecret));
        var after = await farm.Client.GetExpectingOkAsync(Path);
        Assert.False(after.GetProperty("connected").GetBoolean());
    }

    [IntegrationFact]
    public async Task TamperedForeignOrUnderScopedRedirectsAreRefused()
    {
        var farm = await factory.CreateFarmAsync("shopify-oauth-guard");
        var other = await factory.CreateFarmAsync("shopify-oauth-other");
        var domain = NewDomain();

        var state = await StartAsync(farm, domain);
        var tampered = Signed(domain, state, FakeShopifyClient.ValidCode);
        tampered["code"] = "swapped";
        await farm.Client.SendExpectingAsync(HttpMethod.Post, $"{Path}/oauth/complete", new { @params = tampered }, HttpStatusCode.BadRequest);

        await other.Client.SendExpectingAsync(
            HttpMethod.Post, $"{Path}/oauth/complete", new { @params = Signed(domain, state, FakeShopifyClient.ValidCode) }, HttpStatusCode.Forbidden);

        await farm.Client.SendExpectingAsync(
            HttpMethod.Post, $"{Path}/oauth/complete", new { @params = Signed(NewDomain(), state, FakeShopifyClient.ValidCode) }, HttpStatusCode.BadRequest);

        var narrow = await farm.Client.SendExpectingAsync(
            HttpMethod.Post, $"{Path}/oauth/complete", new { @params = Signed(domain, state, FakeShopifyClient.NarrowCode) }, HttpStatusCode.BadRequest);
        Assert.Contains("read_orders", narrow.GetRawText(), StringComparison.Ordinal);

        await farm.Client.SendExpectingAsync(
            HttpMethod.Post, $"{Path}/oauth/complete", new { @params = Signed(domain, "not-a-state", FakeShopifyClient.ValidCode) }, HttpStatusCode.BadRequest);

        var status = await farm.Client.GetExpectingOkAsync(Path);
        Assert.False(status.GetProperty("connected").GetBoolean());
    }

    [IntegrationFact]
    public async Task ExpiringTokensRefreshOnceAndDisconnectingUninstallsTheApp()
    {
        var farm = await factory.CreateFarmAsync("shopify-oauth-refresh");
        var domain = NewDomain();
        await ConnectAsync(farm, domain, FakeShopifyClient.ExpiringCode);

        await farm.Client.PostExpectingAsync($"{Path}/sync", new { }, HttpStatusCode.OK);
        await farm.Client.PostExpectingAsync($"{Path}/sync", new { }, HttpStatusCode.OK);

        Assert.Equal(1, factory.Shopify.RefreshCount(domain));
        Assert.True(await IntegrationDatabase.ScalarAsync<bool>("""
            select access_token_expires_at > now() + interval '30 minutes'
            from public.integration_connections where organization_id = @id
            """, farm.OrganizationId));

        await farm.Client.SendExpectingAsync(HttpMethod.Delete, Path, null, HttpStatusCode.NoContent);
        Assert.True(factory.Shopify.WasRevoked(domain));
    }

    [IntegrationFact]
    public async Task ComplianceWebhooksAreSignedAndRedactCustomerData()
    {
        var farm = await factory.CreateFarmAsync("shopify-oauth-privacy");
        var domain = NewDomain();
        await ConnectAsync(farm, domain, FakeShopifyClient.ValidCode);
        var connectionId = await ConnectionIdAsync(farm);

        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(
            anonymous, connectionId, domain, "orders/create", Order(6001, "no-such-sku"), ApiFactory.ShopifyAppClientSecret));
        const string HasEmailSql = """
            select count(*) from public.integration_order_imports i
            join public.integration_connections c on c.id = i.connection_id
            where c.organization_id = @id and i.payload ? 'email'
            """;
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(HasEmailSql, farm.OrganizationId));

        var redact = Json(new { shop_domain = domain, customer = new { id = 1 }, orders_to_redact = new[] { 9_000_006_001L } });
        Assert.Equal(HttpStatusCode.Unauthorized, await PostComplianceAsync(anonymous, "customers/redact", redact, "shpss_wrong"));
        Assert.Equal(HttpStatusCode.OK, await PostComplianceAsync(anonymous, "customers/redact", redact, ApiFactory.ShopifyAppClientSecret));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(HasEmailSql, farm.OrganizationId));

        Assert.Equal(HttpStatusCode.OK, await PostComplianceAsync(
            anonymous, "customers/data_request", Json(new { shop_domain = domain }), ApiFactory.ShopifyAppClientSecret));
        Assert.Equal(HttpStatusCode.OK, await PostComplianceAsync(
            anonymous, "shop/redact", Json(new { shop_domain = domain }), ApiFactory.ShopifyAppClientSecret));
        var status = await farm.Client.GetExpectingOkAsync(Path);
        Assert.False(status.GetProperty("connected").GetBoolean());
    }

    private static string NewDomain() => $"oauth-{Guid.NewGuid():N}"[..20] + ".myshopify.com";

    private static async Task<string> StartAsync(TestFarm farm, string domain)
    {
        var started = await farm.Client.PostExpectingAsync($"{Path}/oauth/start", new { shopDomain = domain }, HttpStatusCode.OK);
        var url = new Uri(started.Text("authorizeUrl")!);
        Assert.Equal(domain, url.Host);
        Assert.Equal("/admin/oauth/authorize", url.AbsolutePath);
        var query = url.Query.TrimStart('?').Split('&')
            .Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
        Assert.Equal(ApiFactory.ShopifyAppClientId, query["client_id"]);
        Assert.Equal("read_orders,read_products", query["scope"]);
        return query["state"];
    }

    private static async Task<JsonElement> ConnectAsync(TestFarm farm, string domain, string code)
    {
        var state = await StartAsync(farm, domain);
        return await farm.Client.SendExpectingAsync(
            HttpMethod.Post, $"{Path}/oauth/complete", new { @params = Signed(domain, state, code) }, HttpStatusCode.OK);
    }

    /// <summary>The redirect query Shopify would send, signed with the app's client secret.</summary>
    private static Dictionary<string, string> Signed(string domain, string state, string code)
    {
        var query = new Dictionary<string, string>
        {
            ["code"] = code,
            ["shop"] = domain,
            ["state"] = state,
            ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        var message = string.Join("&", query.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}"));
        query["hmac"] = Convert.ToHexStringLower(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(ApiFactory.ShopifyAppClientSecret), Encoding.UTF8.GetBytes(message)));
        return query;
    }

    private static Task<Guid> ConnectionIdAsync(TestFarm farm) =>
        IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.integration_connections where organization_id = @id", farm.OrganizationId);

    private static async Task CreateProductWithSkuAsync(TestFarm farm, string sku)
    {
        var cropId = await farm.CreateCropAsync();
        var varietyId = await farm.CreateVarietyAsync(cropId);
        await farm.Client.PostExpectingAsync("/api/v1/products", new
        {
            name = $"Shopify {sku}",
            sku,
            cropVarietyId = varietyId,
            targetNetWeightGrams = 100m,
            unitPrice = 150m,
        }, HttpStatusCode.Created);
    }

    private static JsonElement Json(object value)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(value));
        return document.RootElement.Clone();
    }

    private static JsonElement Order(long number, string sku) => Json(new
    {
        id = 9_000_000_000L + number,
        name = $"#{number}",
        order_number = number,
        currency = "INR",
        financial_status = "paid",
        email = $"buyer-{number}@integration.test",
        customer = new { first_name = "Asha", last_name = "Rao" },
        shipping_address = new { address1 = "12 MG Road", city = "Bengaluru", zip = "560001", country_code = "IN" },
        taxes_included = false,
        line_items = new[]
        {
            new { id = number * 10, variant_id = number * 100, sku, title = "Shopify item", quantity = 2, price = "150.00" },
        },
    });

    private static async Task<HttpStatusCode> PostWebhookAsync(
        HttpClient client,
        Guid connectionId,
        string domain,
        string topic,
        JsonElement payload,
        string secret)
    {
        using var request = Signed($"{Path}/webhooks/{connectionId}", topic, payload, secret);
        request.Headers.Add("X-Shopify-Shop-Domain", domain);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    private static async Task<HttpStatusCode> PostComplianceAsync(HttpClient client, string topic, JsonElement payload, string secret)
    {
        using var request = Signed($"{Path}/compliance", topic, payload, secret);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    private static HttpRequestMessage Signed(string url, string topic, JsonElement payload, string secret)
    {
        var body = Encoding.UTF8.GetBytes(payload.GetRawText());
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Add("X-Shopify-Topic", topic);
        request.Headers.Add("X-Shopify-Hmac-Sha256", Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body)));
        return request;
    }
}
