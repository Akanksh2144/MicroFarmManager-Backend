using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class WooCommerceIntegrationTests(ApiFactory factory)
{
    private const string Path = "/api/v1/integrations/woocommerce";
    private const string WebOrigin = "http://localhost:3000";
    private const string WooOrdersSql = """
        select count(*) from public.sales_orders
        where organization_id = @id and order_number ~ '^w[0-9]{6}-[a-z0-9]{3}$'
        """;

    [IntegrationFact]
    public async Task ApprovingInWooCommerceStoresEncryptedKeysAndSubscribesToOrders()
    {
        var farm = await factory.CreateFarmAsync("woo-connect");
        var store = NewStore();

        var authorizeUrl = await StartAsync(farm, $"https://{store}/wp-admin/");
        Assert.Equal(store, authorizeUrl.Host);
        Assert.Equal("/wc-auth/v1/authorize", authorizeUrl.AbsolutePath);
        var query = Query(authorizeUrl);
        Assert.Equal("read_write", query["scope"]);
        Assert.Equal($"{WebOrigin}/integrations/woocommerce/callback", query["return_url"]);
        Assert.Equal($"https://api.integration.test{Path}/oauth/callback", query["callback_url"]);

        var status = await ApproveAsync(farm, query["user_id"]);

        Assert.True(status.GetProperty("connected").GetBoolean());
        Assert.Equal(store, status.Text("storeUrl"));
        Assert.True(status.GetProperty("webhookActive").GetBoolean());
        Assert.DoesNotContain(FakeWooCommerceClient.ValidSecret, status.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.integration_connections
            where organization_id = @id and provider = 'woocommerce' and credential_type = 'woocommerce_keys'
              and webhook_secret_ciphertext is not null and cardinality(webhook_ids) = 2
              and position(convert_to('cs_', 'UTF8') in api_secret_ciphertext) = 0
              and position(convert_to('ck_', 'UTF8') in access_token_ciphertext) = 0
            """, farm.OrganizationId));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.integration_pending_credentials where organization_id = @id", farm.OrganizationId));

        var hooks = factory.WooCommerce.Webhooks(store);
        Assert.Equal(["order.created", "order.updated"], hooks.Select(h => h.Topic).Order());
        var connectionId = await ConnectionIdAsync(farm);
        Assert.All(hooks, h => Assert.Equal($"https://api.integration.test{Path}/webhooks/{connectionId}", h.Url));

        await farm.Client.SendExpectingAsync(
            HttpMethod.Post, $"{Path}/oauth/complete", new { userId = query["user_id"], success = "1" }, HttpStatusCode.BadRequest);

        await farm.Client.SendExpectingAsync(HttpMethod.Delete, Path, null, HttpStatusCode.NoContent);
        Assert.Empty(factory.WooCommerce.Webhooks(store));
        var after = await farm.Client.GetExpectingOkAsync(Path);
        Assert.False(after.GetProperty("connected").GetBoolean());
    }

    [IntegrationFact]
    public async Task ForgedExpiredOrForeignApprovalsAreRefused()
    {
        var farm = await factory.CreateFarmAsync("woo-guard");
        var other = await factory.CreateFarmAsync("woo-other");
        var store = NewStore();
        farm.Client.DefaultRequestHeaders.Add("Origin", WebOrigin);

        await farm.Client.PostExpectingAsync($"{Path}/oauth/start", new { storeUrl = "http://10.0.0.5" }, HttpStatusCode.BadRequest);
        await farm.Client.PostExpectingAsync($"{Path}/oauth/start", new { storeUrl = "shop.example.com:8443" }, HttpStatusCode.BadRequest);
        await farm.Client.PostExpectingAsync($"{Path}/oauth/start", new { storeUrl = $"not-woo-{store}" }, HttpStatusCode.BadRequest);

        var state = Query(await StartAsync(farm, store))["user_id"];
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.BadRequest, await PostCallbackAsync(anonymous, state[..^2] + "xx"));
        Assert.Equal(HttpStatusCode.BadRequest, await PostCallbackAsync(anonymous, state, permissions: "read"));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.integration_pending_credentials where organization_id = @id", farm.OrganizationId));

        Assert.Equal(HttpStatusCode.OK, await PostCallbackAsync(anonymous, state));
        await other.Client.SendExpectingAsync(
            HttpMethod.Post, $"{Path}/oauth/complete", new { userId = state, success = "1" }, HttpStatusCode.Forbidden);
        await farm.Client.SendExpectingAsync(
            HttpMethod.Post, $"{Path}/oauth/complete", new { userId = "not-a-state", success = "1" }, HttpStatusCode.BadRequest);
        await farm.Client.SendExpectingAsync(
            HttpMethod.Post, $"{Path}/oauth/complete", new { userId = state, success = "0" }, HttpStatusCode.BadRequest);

        var status = await farm.Client.GetExpectingOkAsync(Path);
        Assert.False(status.GetProperty("connected").GetBoolean());
    }

    [IntegrationFact]
    public async Task SignedWebhooksImportPaidOrdersOnceAndIgnoreCheckoutsInProgress()
    {
        var farm = await factory.CreateFarmAsync("woo-hook");
        await CreateProductWithSkuAsync(farm, "woo-mix");
        var store = NewStore();
        await ConnectAsync(farm, store);
        var connectionId = await ConnectionIdAsync(farm);
        var secret = factory.WooCommerce.Webhooks(store).First().Secret;

        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, await PostPingAsync(anonymous, connectionId));

        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(anonymous, connectionId, "order.created", Order(7001, "woo-mix", "pending"), secret));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(WooOrdersSql, farm.OrganizationId));

        var paid = Order(7001, "WOO-MIX", "processing");
        Assert.Equal(HttpStatusCode.Unauthorized, await PostWebhookAsync(anonymous, connectionId, "order.updated", paid, "wrong-secret"));
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(anonymous, connectionId, "order.updated", paid, secret));
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(anonymous, connectionId, "order.updated", paid, secret));

        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(WooOrdersSql, farm.OrganizationId));
        Assert.Equal("paid", await IntegrationDatabase.ScalarAsync<string>("""
            select payment_status::text from public.sales_orders
            where organization_id = @id and id = (select sales_order_id from public.integration_order_imports
                                                  where organization_id = @id and external_order_name = '#7001')
            """, farm.OrganizationId));

        var status = await farm.Client.GetExpectingOkAsync(Path);
        Assert.Equal(1, status.GetProperty("importedCount").GetInt64());
        Assert.Equal("#7001", Assert.Single(status.GetProperty("recentOrders").EnumerateArray()).Text("name"));
    }

    [IntegrationFact]
    public async Task SyncPullsOrdersAndUnmatchedItemsWaitForMapping()
    {
        var farm = await factory.CreateFarmAsync("woo-sync");
        var productId = await CreateProductWithSkuAsync(farm, "pea-shoots");
        var store = NewStore();
        await ConnectAsync(farm, store);
        factory.WooCommerce.AddOrder(store, Order(8001, "", "completed", productId: 55));
        factory.WooCommerce.AddOrder(store, Order(8002, "pea-shoots", "pending"));

        var synced = await farm.Client.PostExpectingAsync($"{Path}/sync", new { }, HttpStatusCode.OK);
        Assert.Equal(1, synced.GetProperty("needsMapping").GetInt32());
        Assert.True(synced.GetProperty("complete").GetBoolean());

        var waiting = await farm.Client.GetExpectingOkAsync($"{Path}/imports");
        var unmatched = Assert.Single(Assert.Single(waiting.EnumerateArray()).GetProperty("unmatchedItems").EnumerateArray());
        Assert.Equal("product-55", unmatched.Text("key"));

        var retried = await farm.Client.PostExpectingAsync($"{Path}/mappings", new
        {
            mappings = new[] { new { externalKey = "product-55", externalTitle = "Pea shoots", productId } },
        }, HttpStatusCode.OK);
        Assert.Equal(1, retried.GetProperty("imported").GetInt32());
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(WooOrdersSql, farm.OrganizationId));
    }

    [IntegrationFact]
    public async Task WaitingOrdersCanBeRetriedOrSkippedOnlyByTheirFarm()
    {
        var farm = await factory.CreateFarmAsync("woo-queue");
        var productId = await CreateProductWithSkuAsync(farm, "pea-shoots");
        var store = NewStore();
        await ConnectAsync(farm, store);
        factory.WooCommerce.AddOrder(store, Order(8201, "", "processing", productId: 71));
        factory.WooCommerce.AddOrder(store, Order(8202, "", "processing", productId: 72));
        await farm.Client.PostExpectingAsync($"{Path}/sync", new { }, HttpStatusCode.OK);

        var waiting = (await farm.Client.GetExpectingOkAsync($"{Path}/imports")).EnumerateArray().ToList();
        Assert.Equal(2, waiting.Count);
        var (toRetry, toSkip) = (waiting.Single(w => w.Text("externalOrderName") == "#8201").Id(), waiting.Single(w => w.Text("externalOrderName") == "#8202").Id());
        await farm.Client.SendExpectingAsync(HttpMethod.Get, $"{Path}/imports?status=everything", null, HttpStatusCode.BadRequest);

        var other = await factory.CreateFarmAsync("woo-queue-other");
        await other.Client.PostExpectingAsync($"{Path}/imports/{toSkip}/skip", new { }, HttpStatusCode.NotFound);
        await other.Client.PostExpectingAsync($"{Path}/mappings", new
        {
            mappings = new[] { new { externalKey = "product-71", externalTitle = "Pea shoots", productId } },
        }, HttpStatusCode.NotFound);
        await ConnectAsync(other, NewStore());
        await other.Client.PostExpectingAsync($"{Path}/imports/{toSkip}/skip", new { }, HttpStatusCode.NotFound);
        await other.Client.PostExpectingAsync($"{Path}/mappings", new
        {
            mappings = new[] { new { externalKey = "product-71", externalTitle = "Pea shoots", productId } },
        }, HttpStatusCode.BadRequest);

        await farm.Client.PostExpectingAsync($"{Path}/mappings", new { mappings = Array.Empty<object>() }, HttpStatusCode.BadRequest);

        var stillWaiting = await farm.Client.PostExpectingAsync($"{Path}/imports/{toRetry}/retry", new { }, HttpStatusCode.OK);
        Assert.Equal((1, 0, 1), (stillWaiting.GetProperty("attempted").GetInt32(), stillWaiting.GetProperty("imported").GetInt32(), stillWaiting.GetProperty("needsMapping").GetInt32()));

        await farm.Client.PostExpectingAsync($"{Path}/imports/{toSkip}/skip", new { }, HttpStatusCode.NoContent);
        await farm.Client.PostExpectingAsync($"{Path}/imports/{toSkip}/skip", new { }, HttpStatusCode.NotFound);
        await farm.Client.PostExpectingAsync($"{Path}/imports/{toSkip}/retry", new { }, HttpStatusCode.NotFound);
        Assert.Equal("#8202", Assert.Single((await farm.Client.GetExpectingOkAsync($"{Path}/imports?status=skipped")).EnumerateArray()).Text("externalOrderName"));

        var mapped = await farm.Client.PostExpectingAsync($"{Path}/mappings", new
        {
            mappings = new[] { new { externalKey = "product-71", externalTitle = "Pea shoots", productId } },
        }, HttpStatusCode.OK);
        Assert.Equal(1, mapped.GetProperty("imported").GetInt32());
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(WooOrdersSql, farm.OrganizationId));
    }

    [IntegrationFact]
    public async Task SyncStopsAtItsTimeBudgetAndSaysMoreIsWaiting()
    {
        var farm = await factory.CreateFarmAsync("woo-budget");
        await CreateProductWithSkuAsync(farm, "pea-shoots");
        var store = NewStore();
        await ConnectAsync(farm, store);
        var connectionId = await ConnectionIdAsync(farm);
        for (var number = 8101; number <= 8105; number++)
        {
            factory.WooCommerce.AddOrder(store, Order(number, "pea-shoots", "processing", createdAt: BudgetOrderCreatedAt(number)));
        }

        factory.WooCommerce.SetPaging(store, pageSize: 1, delay: TimeSpan.FromMilliseconds(400));
        var syncedBefore = await LastSyncedAsync(connectionId);

        int importedInPartial;
        await using (var budgeted = factory.WithWebHostBuilder(builder => builder.UseSetting("Integrations:SyncBudgetSeconds", "1")))
        {
            using var client = budgeted.CreateClient();
            client.DefaultRequestHeaders.Authorization = farm.Client.DefaultRequestHeaders.Authorization;
            var partial = await client.PostExpectingAsync($"{Path}/sync", new { }, HttpStatusCode.OK);
            Assert.False(partial.GetProperty("complete").GetBoolean());
            importedInPartial = partial.GetProperty("imported").GetInt32();
            Assert.InRange(importedInPartial, 1, 4);
        }

        Assert.Equal("More orders are waiting in WooCommerce; run Sync now again.", await IntegrationDatabase.ScalarAsync<string>(
            "select last_error from public.integration_connections where id = @id", connectionId));
        Assert.Equal(BudgetOrderCreatedAt(8100 + importedInPartial).UtcDateTime, await LastSyncedAtAsync(connectionId));
        var importedFirst = await IntegrationDatabase.ScalarAsync<long>(WooOrdersSql, farm.OrganizationId);

        factory.WooCommerce.SetPaging(store, pageSize: 1, delay: TimeSpan.Zero);
        var rest = await farm.Client.PostExpectingAsync($"{Path}/sync", new { }, HttpStatusCode.OK);
        Assert.True(rest.GetProperty("complete").GetBoolean());
        Assert.Equal(5 - importedFirst, rest.GetProperty("imported").GetInt32());
        Assert.Equal(importedFirst, rest.GetProperty("alreadyImported").GetInt32());
        Assert.Equal(5L, await IntegrationDatabase.ScalarAsync<long>(WooOrdersSql, farm.OrganizationId));
        Assert.NotEqual(syncedBefore, await LastSyncedAsync(connectionId));
    }

    [IntegrationFact]
    public async Task ABacklogOverFiveHundredOrdersFinishesAcrossRuns()
    {
        const int pageSize = 10;
        const int backlog = 120;
        var farm = await factory.CreateFarmAsync("woo-backlog");
        await CreateProductWithSkuAsync(farm, "pea-shoots");
        var store = NewStore();
        await ConnectAsync(farm, store);
        var connectionId = await ConnectionIdAsync(farm);
        var firstCreated = TruncatedNow().AddDays(-6);
        for (var i = 0; i < backlog; i++)
        {
            factory.WooCommerce.AddOrder(store, Order(8201 + i, "pea-shoots", "processing", createdAt: firstCreated.AddMinutes(10 * i)));
        }

        factory.WooCommerce.SetPaging(store, pageSize, TimeSpan.Zero);

        var first = await farm.Client.PostExpectingAsync($"{Path}/sync", new { }, HttpStatusCode.OK);
        Assert.False(first.GetProperty("complete").GetBoolean());
        Assert.Equal(MaxSyncPages * pageSize, first.GetProperty("imported").GetInt32());
        Assert.Equal(firstCreated.AddMinutes(10 * (MaxSyncPages * pageSize - 1)).UtcDateTime, await LastSyncedAtAsync(connectionId));

        var second = await farm.Client.PostExpectingAsync($"{Path}/sync", new { }, HttpStatusCode.OK);
        Assert.True(second.GetProperty("complete").GetBoolean());
        Assert.Equal(backlog - MaxSyncPages * pageSize, second.GetProperty("imported").GetInt32());
        Assert.Equal(7, second.GetProperty("alreadyImported").GetInt32());

        Assert.Equal((long)backlog, await IntegrationDatabase.ScalarAsync<long>(WooOrdersSql, farm.OrganizationId));
        Assert.Equal((long)backlog, await IntegrationDatabase.ScalarAsync<long>(
            "select count(distinct external_order_id) from public.integration_order_imports where connection_id = @id", connectionId));
        Assert.Equal((long)backlog, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.integration_order_imports where connection_id = @id", connectionId));
    }

    [IntegrationFact]
    public async Task AnOutOfOrderPageNeverMovesTheResumePointPastOlderOrders()
    {
        var farm = await factory.CreateFarmAsync("woo-unordered");
        await CreateProductWithSkuAsync(farm, "pea-shoots");
        var store = NewStore();
        await ConnectAsync(farm, store);
        var connectionId = await ConnectionIdAsync(farm);
        var firstCreated = TruncatedNow().AddDays(-6);
        DateTimeOffset CreatedAt(int n) => firstCreated.AddHours(2 * n);

        // The tenth page lists order 50 before 47 and 48, and order 49 only comes on the eleventh.
        int[] listed = [.. Enumerable.Range(0, 47), 50, 47, 48, 49, .. Enumerable.Range(51, 4)];
        foreach (var n in listed)
        {
            factory.WooCommerce.AddOrder(store, Order(8401 + n, "pea-shoots", "processing", createdAt: CreatedAt(n)));
        }

        factory.WooCommerce.ServeAsAdded(store);
        factory.WooCommerce.SetPaging(store, pageSize: 5, TimeSpan.Zero);

        var first = await farm.Client.PostExpectingAsync($"{Path}/sync", new { }, HttpStatusCode.OK);
        Assert.False(first.GetProperty("complete").GetBoolean());
        Assert.Equal(50, first.GetProperty("imported").GetInt32());
        Assert.Equal(CreatedAt(47).UtcDateTime, await LastSyncedAtAsync(connectionId));

        var second = await farm.Client.PostExpectingAsync($"{Path}/sync", new { }, HttpStatusCode.OK);
        Assert.True(second.GetProperty("complete").GetBoolean());
        Assert.Equal(5, second.GetProperty("imported").GetInt32());
        Assert.Equal(3, second.GetProperty("alreadyImported").GetInt32());

        Assert.Equal((long)listed.Length, await IntegrationDatabase.ScalarAsync<long>(WooOrdersSql, farm.OrganizationId));
        Assert.Equal((long)listed.Length, await IntegrationDatabase.ScalarAsync<long>(
            "select count(distinct external_order_id) from public.integration_order_imports where connection_id = @id", connectionId));
    }

    private const int MaxSyncPages = 10;

    private static readonly DateTimeOffset RecentlyCreated = TruncatedNow().AddMinutes(-30);

    private static DateTimeOffset TruncatedNow()
    {
        var now = DateTimeOffset.UtcNow;
        return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond));
    }

    private static DateTimeOffset BudgetOrderCreatedAt(int number) => RecentlyCreated.AddMinutes(number - 8100);

    private static Task<string> LastSyncedAsync(Guid connectionId) =>
        IntegrationDatabase.ScalarAsync<string>(
            "select coalesce(last_synced_at::text, '') from public.integration_connections where id = @id", connectionId);

    private static Task<DateTime> LastSyncedAtAsync(Guid connectionId) =>
        IntegrationDatabase.ScalarAsync<DateTime>(
            "select last_synced_at from public.integration_connections where id = @id", connectionId);

    private static string NewStore() => $"woo-{Guid.NewGuid():N}"[..16] + ".example.com";

    private static async Task<Uri> StartAsync(TestFarm farm, string storeUrl)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Path}/oauth/start")
        {
            Content = JsonContent.Create(new { storeUrl, autoConfirm = true }),
        };
        request.Headers.Add("Origin", WebOrigin);
        using var response = await farm.Client.SendAsync(request);
        await response.AssertStatusAsync(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return new Uri(body.Text("authorizeUrl"));
    }

    private async Task<JsonElement> ApproveAsync(TestFarm farm, string state)
    {
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, await PostCallbackAsync(anonymous, state));
        return await farm.Client.SendExpectingAsync(
            HttpMethod.Post, $"{Path}/oauth/complete", new { userId = state, success = "1" }, HttpStatusCode.OK);
    }

    private async Task ConnectAsync(TestFarm farm, string store) =>
        await ApproveAsync(farm, Query(await StartAsync(farm, store))["user_id"]);

    /// <summary>The keys WooCommerce posts from the store's server once the owner approves.</summary>
    private static async Task<HttpStatusCode> PostCallbackAsync(HttpClient client, string state, string permissions = "read_write")
    {
        using var response = await client.PostAsJsonAsync($"{Path}/oauth/callback", new
        {
            key_id = 12,
            user_id = state,
            consumer_key = FakeWooCommerceClient.ValidKey,
            consumer_secret = FakeWooCommerceClient.ValidSecret,
            key_permissions = permissions,
        });
        return response.StatusCode;
    }

    private static Dictionary<string, string> Query(Uri uri) =>
        uri.Query.TrimStart('?').Split('&')
            .Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));

    private static Task<Guid> ConnectionIdAsync(TestFarm farm) =>
        IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.integration_connections where organization_id = @id", farm.OrganizationId);

    private static async Task<Guid> CreateProductWithSkuAsync(TestFarm farm, string sku)
    {
        var cropId = await farm.CreateCropAsync();
        var varietyId = await farm.CreateVarietyAsync(cropId);
        var product = await farm.Client.PostExpectingAsync("/api/v1/products", new
        {
            name = $"Woo {sku}",
            sku,
            cropVarietyId = varietyId,
            targetNetWeightGrams = 100m,
            unitPrice = 150m,
        }, HttpStatusCode.Created);
        return product.Id();
    }

    private static JsonElement Order(long number, string sku, string status, long productId = 0, DateTimeOffset? createdAt = null)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            id = 70_000 + number,
            number = number.ToString(System.Globalization.CultureInfo.InvariantCulture),
            status,
            currency = "INR",
            date_created_gmt = (createdAt ?? RecentlyCreated).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
            date_paid_gmt = status == "pending" ? null : "2026-10-01T09:31:00",
            customer_note = "",
            billing = new { first_name = "Asha", last_name = "Rao", email = $"buyer-{number}@integration.test", phone = "9800000000" },
            shipping = new { first_name = "Asha", last_name = "Rao", address_1 = "12 MG Road", city = "Bengaluru", postcode = "560001", country = "IN" },
            line_items = new[]
            {
                new
                {
                    id = number * 10,
                    name = "Woo item",
                    product_id = productId,
                    variation_id = 0,
                    quantity = 2,
                    sku,
                    subtotal = "300.00",
                    subtotal_tax = "0.00",
                    total = "300.00",
                    total_tax = "0.00",
                },
            },
        }));
        return document.RootElement.Clone();
    }

    private static async Task<HttpStatusCode> PostWebhookAsync(HttpClient client, Guid connectionId, string topic, JsonElement payload, string secret)
    {
        var body = Encoding.UTF8.GetBytes(payload.GetRawText());
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Path}/webhooks/{connectionId}") { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Add("X-WC-Webhook-Topic", topic);
        request.Headers.Add("X-WC-Webhook-Signature", Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body)));
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    private static async Task<HttpStatusCode> PostPingAsync(HttpClient client, Guid connectionId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Path}/webhooks/{connectionId}")
        {
            Content = new StringContent("webhook_id=101", Encoding.UTF8, "application/x-www-form-urlencoded"),
        };
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }
}
