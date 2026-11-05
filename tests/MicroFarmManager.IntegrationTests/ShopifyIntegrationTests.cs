using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class ShopifyIntegrationTests(ApiFactory factory)
{
    private const string ApiSecret = "shpss_integration_secret";
    private const string ShopifyOrdersSql = """
        select count(*) from public.sales_orders
        where organization_id = @id and order_number ~ '^s[0-9]{6}-[a-z0-9]{3}$'
        """;

    [IntegrationFact]
    public async Task ConnectingStoresEncryptedCredentialsAndNeverReturnsThem()
    {
        var farm = await factory.CreateFarmAsync("shopify-connect");
        var domain = NewDomain();

        var status = await ConnectAsync(farm, domain, autoConfirm: true, legacyToken: true);

        Assert.True(status.GetProperty("connected").GetBoolean());
        Assert.Equal("custom_app_token", status.Text("credentialType"));
        Assert.Equal(domain, status.Text("shopDomain"));
        Assert.True(status.GetProperty("webhookActive").GetBoolean());
        var json = status.GetRawText();
        Assert.DoesNotContain(FakeShopifyClient.ValidToken, json, StringComparison.Ordinal);
        Assert.DoesNotContain(ApiSecret, json, StringComparison.Ordinal);

        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.integration_connections
            where organization_id = @id
              and (position(convert_to('shpat_', 'UTF8') in access_token_ciphertext) > 0
                or position(convert_to('shpss_', 'UTF8') in api_secret_ciphertext) > 0)
            """, farm.OrganizationId));

        await farm.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/integrations/shopify", new
        {
            shopDomain = NewDomain(),
            accessToken = "shpat_wrong",
            apiSecret = ApiSecret,
        }, HttpStatusCode.BadRequest);

        await farm.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/integrations/shopify", new
        {
            shopDomain = NewDomain(),
            clientId = "wrong-client",
            apiSecret = ApiSecret,
        }, HttpStatusCode.BadRequest);

        var app = await ConnectAsync(farm, domain, autoConfirm: true);
        Assert.Equal("client_credentials", app.Text("credentialType"));
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.integration_connections
            where organization_id = @id and client_id is not null and access_token_ciphertext is null
            """, farm.OrganizationId));
    }

    [IntegrationFact]
    public async Task SignedWebhookImportsAMatchedOrderOnce()
    {
        var farm = await factory.CreateFarmAsync("shopify-hook");
        await CreateProductWithSkuAsync(farm, "micro-mix");
        var domain = NewDomain();
        await ConnectAsync(farm, domain, autoConfirm: true);
        var connectionId = await ConnectionIdAsync(farm);
        var order = Order(1001, "Micro-Mix");

        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, await PostWebhookAsync(anonymous, connectionId, domain, order, "wrong-secret"));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(ShopifyOrdersSql, farm.OrganizationId));

        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(anonymous, connectionId, domain, order, ApiSecret));
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(anonymous, connectionId, domain, order, ApiSecret));

        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(ShopifyOrdersSql, farm.OrganizationId));
        Assert.Equal("confirmed", await IntegrationDatabase.ScalarAsync<string>("""
            select status::text from public.sales_orders
            where organization_id = @id and id = (select sales_order_id from public.integration_order_imports
                                                  where organization_id = @id and external_order_name = '#1001')
            """, farm.OrganizationId));
        Assert.Equal("paid", await IntegrationDatabase.ScalarAsync<string>("""
            select payment_status::text from public.sales_orders
            where organization_id = @id and id = (select sales_order_id from public.integration_order_imports
                                                  where organization_id = @id and external_order_name = '#1001')
            """, farm.OrganizationId));

        var status = await farm.Client.GetExpectingOkAsync("/api/v1/integrations/shopify");
        Assert.Equal(1, status.GetProperty("importedCount").GetInt64());
        var recent = Assert.Single(status.GetProperty("recentOrders").EnumerateArray());
        Assert.Equal("#1001", recent.Text("name"));
        Assert.Equal("confirmed", recent.Text("status"));
        Assert.True(recent.GetProperty("totalAmount").GetDecimal() > 0);
    }

    [IntegrationFact]
    public async Task AWebhookSecretThatNoLongerDecryptsIsUnauthorizedNotAServerError()
    {
        var farm = await factory.CreateFarmAsync("shopify-hook-key");
        var domain = NewDomain();
        await ConnectAsync(farm, domain, autoConfirm: true, legacyToken: true);
        var connectionId = await ConnectionIdAsync(farm);
        await IntegrationDatabase.ExecuteAsync(
            "update public.integration_connections set api_secret_ciphertext = '\\x00010203040506070809'::bytea where id = @id",
            ("id", connectionId));

        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, await PostWebhookAsync(anonymous, connectionId, domain, Order(1501, "micro-mix"), ApiSecret));
    }

    [IntegrationFact]
    public async Task UnmatchedItemsWaitForMappingThenImportAsDraftsWhenAutoConfirmIsOff()
    {
        var farm = await factory.CreateFarmAsync("shopify-map");
        var productId = await CreateProductWithSkuAsync(farm, "pea-shoots");
        var domain = NewDomain();
        await ConnectAsync(farm, domain, autoConfirm: false);
        var connectionId = await ConnectionIdAsync(farm);

        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(anonymous, connectionId, domain, Order(2002, "SHOP-PEAS-100"), ApiSecret));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(ShopifyOrdersSql, farm.OrganizationId));

        var waiting = await farm.Client.GetExpectingOkAsync("/api/v1/integrations/shopify/imports");
        var item = Assert.Single(waiting.EnumerateArray());
        Assert.Equal("needs_mapping", item.Text("status"));
        var unmatched = Assert.Single(item.GetProperty("unmatchedItems").EnumerateArray());
        Assert.Equal("shop-peas-100", unmatched.Text("key"));

        var retried = await farm.Client.PostExpectingAsync("/api/v1/integrations/shopify/mappings", new
        {
            mappings = new[] { new { externalKey = "shop-peas-100", externalTitle = "Pea shoots", productId } },
        }, HttpStatusCode.OK);
        Assert.Equal(1, retried.GetProperty("imported").GetInt32());

        Assert.Equal("draft", await IntegrationDatabase.ScalarAsync<string>("""
            select status::text from public.sales_orders
            where organization_id = @id and id = (select sales_order_id from public.integration_order_imports
                                                  where organization_id = @id and external_order_name = '#2002')
            """, farm.OrganizationId));

        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(anonymous, connectionId, domain, Order(2003, "shop-peas-100"), ApiSecret));
        Assert.Equal(2L, await IntegrationDatabase.ScalarAsync<long>(ShopifyOrdersSql, farm.OrganizationId));
    }

    [IntegrationFact]
    public async Task SyncNowPullsOrdersAndSkipsOnesAlreadyImported()
    {
        var farm = await factory.CreateFarmAsync("shopify-sync");
        await CreateProductWithSkuAsync(farm, "sunflower");
        var domain = NewDomain();
        await ConnectAsync(farm, domain, autoConfirm: true);
        factory.Shopify.AddOrder(domain, Order(3001, "sunflower"));
        factory.Shopify.AddOrder(domain, Order(3002, "sunflower", cancelled: true));

        var first = await farm.Client.PostExpectingAsync("/api/v1/integrations/shopify/sync", new { }, HttpStatusCode.OK);
        Assert.Equal(1, first.GetProperty("imported").GetInt32());
        Assert.Equal(1, first.GetProperty("skipped").GetInt32());

        var second = await farm.Client.PostExpectingAsync("/api/v1/integrations/shopify/sync", new { }, HttpStatusCode.OK);
        Assert.Equal(0, second.GetProperty("imported").GetInt32());
        Assert.Equal(2, second.GetProperty("alreadyImported").GetInt32());

        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(ShopifyOrdersSql, farm.OrganizationId));

        await farm.Client.SendExpectingAsync(HttpMethod.Delete, "/api/v1/integrations/shopify", null, HttpStatusCode.NoContent);
        var status = await farm.Client.GetExpectingOkAsync("/api/v1/integrations/shopify");
        Assert.False(status.GetProperty("connected").GetBoolean());
    }

    [IntegrationFact]
    public async Task SyncStopsAtItsTimeBudgetAndSaysMoreIsWaiting()
    {
        var farm = await factory.CreateFarmAsync("shopify-budget");
        await CreateProductWithSkuAsync(farm, "sunflower");
        var domain = NewDomain();
        await ConnectAsync(farm, domain, autoConfirm: true);
        var connectionId = await ConnectionIdAsync(farm);
        for (var number = 4001; number <= 4005; number++)
        {
            factory.Shopify.AddOrder(domain, Order(number, "sunflower", createdAt: BudgetOrderCreatedAt(number)));
        }

        factory.Shopify.SetPaging(domain, pageSize: 1, delay: TimeSpan.FromMilliseconds(400));
        var syncedBefore = await LastSyncedAsync(connectionId);

        int importedInPartial;
        await using (var budgeted = factory.WithWebHostBuilder(builder => builder.UseSetting("Integrations:SyncBudgetSeconds", "1")))
        {
            using var client = budgeted.CreateClient();
            client.DefaultRequestHeaders.Authorization = farm.Client.DefaultRequestHeaders.Authorization;
            var partial = await client.PostExpectingAsync("/api/v1/integrations/shopify/sync", new { }, HttpStatusCode.OK);
            Assert.False(partial.GetProperty("complete").GetBoolean());
            importedInPartial = partial.GetProperty("imported").GetInt32();
            Assert.InRange(importedInPartial, 1, 4);
        }

        Assert.Equal("More orders are waiting in Shopify; run Sync now again.", await IntegrationDatabase.ScalarAsync<string>(
            "select last_error from public.integration_connections where id = @id", connectionId));
        Assert.Equal(BudgetOrderCreatedAt(4000 + importedInPartial).UtcDateTime, await LastSyncedAtAsync(connectionId));
        var importedFirst = await IntegrationDatabase.ScalarAsync<long>(ShopifyOrdersSql, farm.OrganizationId);

        factory.Shopify.SetPaging(domain, pageSize: 1, delay: TimeSpan.Zero);
        var rest = await farm.Client.PostExpectingAsync("/api/v1/integrations/shopify/sync", new { }, HttpStatusCode.OK);
        Assert.True(rest.GetProperty("complete").GetBoolean());
        Assert.Equal(5 - importedFirst, rest.GetProperty("imported").GetInt32());
        Assert.Equal(importedFirst, rest.GetProperty("alreadyImported").GetInt32());
        Assert.Equal(5L, await IntegrationDatabase.ScalarAsync<long>(ShopifyOrdersSql, farm.OrganizationId));
        Assert.NotEqual(syncedBefore, await LastSyncedAsync(connectionId));
    }

    [IntegrationFact]
    public async Task ABacklogOverFiveHundredOrdersFinishesAcrossRuns()
    {
        const int pageSize = 10;
        const int backlog = 120;
        var farm = await factory.CreateFarmAsync("shopify-backlog");
        await CreateProductWithSkuAsync(farm, "sunflower");
        var domain = NewDomain();
        await ConnectAsync(farm, domain, autoConfirm: true);
        var connectionId = await ConnectionIdAsync(farm);
        var firstCreated = TruncatedNow().AddDays(-6);
        for (var i = 0; i < backlog; i++)
        {
            factory.Shopify.AddOrder(domain, Order(5001 + i, "sunflower", createdAt: firstCreated.AddMinutes(10 * i)));
        }

        factory.Shopify.SetPaging(domain, pageSize, TimeSpan.Zero);

        var first = await farm.Client.PostExpectingAsync("/api/v1/integrations/shopify/sync", new { }, HttpStatusCode.OK);
        Assert.False(first.GetProperty("complete").GetBoolean());
        Assert.Equal(MaxSyncPages * pageSize, first.GetProperty("imported").GetInt32());
        Assert.Equal(firstCreated.AddMinutes(10 * (MaxSyncPages * pageSize - 1)).UtcDateTime, await LastSyncedAtAsync(connectionId));

        var second = await farm.Client.PostExpectingAsync("/api/v1/integrations/shopify/sync", new { }, HttpStatusCode.OK);
        Assert.True(second.GetProperty("complete").GetBoolean());
        Assert.Equal(backlog - MaxSyncPages * pageSize, second.GetProperty("imported").GetInt32());
        Assert.Equal(7, second.GetProperty("alreadyImported").GetInt32());

        Assert.Equal((long)backlog, await IntegrationDatabase.ScalarAsync<long>(ShopifyOrdersSql, farm.OrganizationId));
        Assert.Equal((long)backlog, await IntegrationDatabase.ScalarAsync<long>(
            "select count(distinct external_order_id) from public.integration_order_imports where connection_id = @id", connectionId));
        Assert.Equal((long)backlog, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.integration_order_imports where connection_id = @id", connectionId));
    }

    [IntegrationFact]
    public async Task AMissingCreatedTimeNeverMovesTheResumePoint()
    {
        var farm = await factory.CreateFarmAsync("shopify-no-created");
        await CreateProductWithSkuAsync(farm, "sunflower");
        var domain = NewDomain();
        await ConnectAsync(farm, domain, autoConfirm: true);
        var connectionId = await ConnectionIdAsync(farm);
        factory.Shopify.AddOrder(domain, Order(6001, "sunflower", createdAt: null));
        for (var number = 6002; number <= 6015; number++)
        {
            factory.Shopify.AddOrder(domain, Order(number, "sunflower", createdAt: BudgetOrderCreatedAt(number - 2000)));
        }

        factory.Shopify.SetPaging(domain, pageSize: 1, TimeSpan.Zero);
        var syncedBefore = await LastSyncedAsync(connectionId);

        var partial = await farm.Client.PostExpectingAsync("/api/v1/integrations/shopify/sync", new { }, HttpStatusCode.OK);

        Assert.False(partial.GetProperty("complete").GetBoolean());
        Assert.Equal(MaxSyncPages, partial.GetProperty("imported").GetInt32());
        Assert.Equal(syncedBefore, await LastSyncedAsync(connectionId));
    }

    [IntegrationFact]
    public async Task AShopOutsideUtcSavesItsProgressAndFinishesItsBacklog()
    {
        const int pageSize = 10;
        const int backlog = 120;
        var farm = await factory.CreateFarmAsync("shopify-offset");
        await CreateProductWithSkuAsync(farm, "sunflower");
        var domain = NewDomain();
        await ConnectAsync(farm, domain, autoConfirm: true);
        var connectionId = await ConnectionIdAsync(farm);
        var firstCreated = TruncatedNow().AddDays(-6);
        for (var i = 0; i < backlog; i++)
        {
            var offset = i % 2 == 0 ? TimeSpan.FromMinutes(330) : TimeSpan.FromHours(-4);
            factory.Shopify.AddOrder(domain, Order(7001 + i, "sunflower", createdAt: firstCreated.AddMinutes(10 * i).ToOffset(offset)));
        }

        factory.Shopify.SetPaging(domain, pageSize, TimeSpan.Zero);

        var first = await farm.Client.PostExpectingAsync("/api/v1/integrations/shopify/sync", new { }, HttpStatusCode.OK);
        Assert.False(first.GetProperty("complete").GetBoolean());
        Assert.Equal(MaxSyncPages * pageSize, first.GetProperty("imported").GetInt32());
        Assert.Equal("More orders are waiting in Shopify; run Sync now again.", await IntegrationDatabase.ScalarAsync<string>(
            "select last_error from public.integration_connections where id = @id", connectionId));
        Assert.Equal(firstCreated.AddMinutes(10 * (MaxSyncPages * pageSize - 1)).UtcDateTime, await LastSyncedAtAsync(connectionId));

        var second = await farm.Client.PostExpectingAsync("/api/v1/integrations/shopify/sync", new { }, HttpStatusCode.OK);
        Assert.True(second.GetProperty("complete").GetBoolean());
        Assert.Equal(backlog - MaxSyncPages * pageSize, second.GetProperty("imported").GetInt32());
        Assert.Equal(7, second.GetProperty("alreadyImported").GetInt32());

        Assert.Equal((long)backlog, await IntegrationDatabase.ScalarAsync<long>(ShopifyOrdersSql, farm.OrganizationId));
        Assert.Equal((long)backlog, await IntegrationDatabase.ScalarAsync<long>(
            "select count(distinct external_order_id) from public.integration_order_imports where connection_id = @id", connectionId));
        Assert.Equal((long)backlog, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.integration_order_imports where connection_id = @id", connectionId));
    }

    [IntegrationFact]
    public async Task AnOutOfOrderPageNeverMovesTheResumePointPastOlderOrders()
    {
        var farm = await factory.CreateFarmAsync("shopify-unordered");
        await CreateProductWithSkuAsync(farm, "sunflower");
        var domain = NewDomain();
        await ConnectAsync(farm, domain, autoConfirm: true);
        var connectionId = await ConnectionIdAsync(farm);
        var firstCreated = TruncatedNow().AddDays(-6);
        DateTimeOffset CreatedAt(int n) => firstCreated.AddHours(2 * n);

        // The tenth page lists order 50 before 47 and 48, and order 49 only comes on the eleventh.
        int[] listed = [.. Enumerable.Range(0, 47), 50, 47, 48, 49, .. Enumerable.Range(51, 4)];
        foreach (var n in listed)
        {
            factory.Shopify.AddOrder(domain, Order(8001 + n, "sunflower", createdAt: CreatedAt(n)));
        }

        factory.Shopify.ServeAsAdded(domain);
        factory.Shopify.SetPaging(domain, pageSize: 5, TimeSpan.Zero);

        var first = await farm.Client.PostExpectingAsync("/api/v1/integrations/shopify/sync", new { }, HttpStatusCode.OK);
        Assert.False(first.GetProperty("complete").GetBoolean());
        Assert.Equal(50, first.GetProperty("imported").GetInt32());
        Assert.Equal(CreatedAt(47).UtcDateTime, await LastSyncedAtAsync(connectionId));

        var second = await farm.Client.PostExpectingAsync("/api/v1/integrations/shopify/sync", new { }, HttpStatusCode.OK);
        Assert.True(second.GetProperty("complete").GetBoolean());
        Assert.Equal(5, second.GetProperty("imported").GetInt32());
        Assert.Equal(3, second.GetProperty("alreadyImported").GetInt32());

        Assert.Equal((long)listed.Length, await IntegrationDatabase.ScalarAsync<long>(ShopifyOrdersSql, farm.OrganizationId));
        Assert.Equal((long)listed.Length, await IntegrationDatabase.ScalarAsync<long>(
            "select count(distinct external_order_id) from public.integration_order_imports where connection_id = @id", connectionId));
    }

    [IntegrationFact]
    public async Task ImportingTheCatalogCreatesShopProductsAndUpdatesAMatchingSku()
    {
        var farm = await factory.CreateFarmAsync("shopify-catalog");
        var domain = NewDomain();
        await ConnectAsync(farm, domain, autoConfirm: true);
        await CreateProductWithSkuAsync(farm, "sun-100");
        factory.Shopify.AddProduct(domain, CatalogJson("""
            {
              "id": 1, "title": "Sunflower shoots", "body_html": "<p>Cut today</p>", "status": "active",
              "variants": [
                {"id": 10, "title": "100g", "sku": "SUN-100", "price": "80.00", "grams": 100},
                {"id": 11, "title": "200g", "sku": "SUN-200", "price": "140.00", "grams": 200},
                {"id": 12, "title": "Default Title", "sku": "", "price": "1", "grams": 0}
              ],
              "images": [{"src": "https://cdn.example/sun.jpg"}]
            }
            """));
        factory.Shopify.AddProduct(domain, CatalogJson("""
            { "id": 2, "title": "Draft mix", "status": "draft", "variants": [
              {"id": 20, "sku": "draft-1", "price": "5", "grams": 50}
            ]}
            """));

        var result = await farm.Client.PostExpectingAsync("/api/v1/integrations/shopify/catalog", new { }, HttpStatusCode.OK);
        Assert.Equal(1, result.GetProperty("created").GetInt32());
        Assert.Equal(1, result.GetProperty("updated").GetInt32());
        Assert.Equal(1, result.GetProperty("skipped").GetInt32());
        Assert.True(result.GetProperty("complete").GetBoolean());

        Assert.Equal("Sunflower shoots", await IntegrationDatabase.ScalarAsync<string>(
            "select name from public.products where organization_id = @id and sku = 'sun-100'", farm.OrganizationId));
        Assert.Equal(80m, await IntegrationDatabase.ScalarAsync<decimal>(
            "select unit_price from public.products where organization_id = @id and sku = 'sun-100'", farm.OrganizationId));
        Assert.Equal("single_variety_cut", await IntegrationDatabase.ScalarAsync<string>(
            "select product_type::text from public.products where organization_id = @id and sku = 'sun-100'", farm.OrganizationId));

        Assert.Equal("other", await IntegrationDatabase.ScalarAsync<string>(
            "select product_type::text from public.products where organization_id = @id and sku = 'sun-200'", farm.OrganizationId));
        Assert.Equal(200m, await IntegrationDatabase.ScalarAsync<decimal>(
            "select target_net_weight_grams from public.products where organization_id = @id and sku = 'sun-200'", farm.OrganizationId));
        Assert.False(await IntegrationDatabase.ScalarAsync<bool>(
            "select publish_tatsoi from public.products where organization_id = @id and sku = 'sun-200'", farm.OrganizationId));
        Assert.False(await IntegrationDatabase.ScalarAsync<bool>(
            "select publish_shiso from public.products where organization_id = @id and sku = 'sun-200'", farm.OrganizationId));
        Assert.Equal("Cut today", await IntegrationDatabase.ScalarAsync<string>(
            "select description from public.products where organization_id = @id and sku = 'sun-200'", farm.OrganizationId));
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.product_images i join public.products p on p.id = i.product_id where p.organization_id = @id and p.sku = 'sun-200'", farm.OrganizationId));

        var again = await farm.Client.PostExpectingAsync("/api/v1/integrations/shopify/catalog", new { }, HttpStatusCode.OK);
        Assert.Equal(0, again.GetProperty("created").GetInt32());
        Assert.Equal(2, again.GetProperty("updated").GetInt32());
    }

    private static JsonElement CatalogJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private const int MaxSyncPages = 10;

    private static readonly DateTimeOffset RecentlyCreated = TruncatedNow().AddMinutes(-30);

    private static DateTimeOffset TruncatedNow()
    {
        var now = DateTimeOffset.UtcNow;
        return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond));
    }

    private static DateTimeOffset BudgetOrderCreatedAt(int number) => RecentlyCreated.AddMinutes(number - 4000);

    private static Task<string> LastSyncedAsync(Guid connectionId) =>
        IntegrationDatabase.ScalarAsync<string>(
            "select coalesce(last_synced_at::text, '') from public.integration_connections where id = @id", connectionId);

    private static Task<DateTime> LastSyncedAtAsync(Guid connectionId) =>
        IntegrationDatabase.ScalarAsync<DateTime>(
            "select last_synced_at from public.integration_connections where id = @id", connectionId);

    private static string NewDomain() => $"farm-{Guid.NewGuid():N}"[..20] + ".myshopify.com";

    /// <param name="legacyToken">Admin-created custom app instead of a Dev Dashboard app.</param>
    private static Task<JsonElement> ConnectAsync(TestFarm farm, string domain, bool autoConfirm, bool legacyToken = false) =>
        farm.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/integrations/shopify", new
        {
            shopDomain = domain,
            clientId = legacyToken ? null : FakeShopifyClient.ValidClientId,
            accessToken = legacyToken ? FakeShopifyClient.ValidToken : null,
            apiSecret = ApiSecret,
            autoConfirm,
        }, HttpStatusCode.OK);

    private static Task<Guid> ConnectionIdAsync(TestFarm farm) =>
        IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.integration_connections where organization_id = @id", farm.OrganizationId);

    private static async Task<Guid> CreateProductWithSkuAsync(TestFarm farm, string sku)
    {
        var cropId = await farm.CreateCropAsync();
        var varietyId = await farm.CreateVarietyAsync(cropId);
        var product = await farm.Client.PostExpectingAsync("/api/v1/products", new
        {
            name = $"Shopify {sku}",
            sku,
            cropId = varietyId,
            targetNetWeightGrams = 100m,
            unitPrice = 150m,
        }, HttpStatusCode.Created);
        return product.Id();
    }

    private static JsonElement Order(long number, string sku, bool cancelled = false) =>
        Order(number, sku, RecentlyCreated, cancelled);

    /// <param name="createdAt">Null leaves out <c>created_at</c>.</param>
    private static JsonElement Order(long number, string sku, DateTimeOffset? createdAt, bool cancelled = false)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(OrderJson(number, sku, cancelled))!.AsObject();
        if (createdAt is { } at)
        {
            node["created_at"] = at.ToString("yyyy-MM-ddTHH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture);
        }

        using var document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }

    private static string OrderJson(long number, string sku, bool cancelled) =>
        JsonSerializer.Serialize(new
        {
            id = 9_000_000_000L + number,
            name = $"#{number}",
            order_number = number,
            currency = "INR",
            financial_status = "paid",
            cancelled_at = cancelled ? "2026-10-01T10:00:00Z" : null,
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
        JsonElement order,
        string secret)
    {
        var body = Encoding.UTF8.GetBytes(order.GetRawText());
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/integrations/shopify/webhooks/{connectionId}")
        {
            Content = new ByteArrayContent(body),
        };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Add("X-Shopify-Topic", "orders/create");
        request.Headers.Add("X-Shopify-Shop-Domain", domain);
        request.Headers.Add("X-Shopify-Hmac-Sha256", Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body)));
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }
}
