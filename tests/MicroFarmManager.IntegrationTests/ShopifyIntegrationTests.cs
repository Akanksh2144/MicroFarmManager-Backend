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
        Assert.Equal("shopify", await IntegrationDatabase.ScalarAsync<string>(
            "select string_agg(distinct channel, ',') from public.sales_orders where organization_id = @id", farm.OrganizationId));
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
    public async Task AnOrderFindsItsCustomerByEmailThenPhone()
    {
        var farm = await factory.CreateFarmAsync("shopify-who");
        await CreateProductWithSkuAsync(farm, "micro-mix");
        var domain = NewDomain();
        await ConnectAsync(farm, domain, autoConfirm: true);
        var connectionId = await ConnectionIdAsync(farm);
        var byEmail = await AddAsync("Meera", null, "meera@integration.test");
        var byPhone = await AddAsync("Asha R", "98480 12345", null);

        using var anonymous = factory.CreateClient();
        Assert.Equal(byPhone, await OrderFromAsync(2001, "Asha Rao", "asha@integration.test", "+919848012345"));
        Assert.Equal(byPhone, await OrderFromAsync(2002, "Asha", null, "+919848012345"));
        // The email counts before the phone.
        Assert.Equal(byEmail, await OrderFromAsync(2003, "Asha Rao", "meera@integration.test", "+919848012345"));
        // Two people in one home share a number, but not a name or an email.
        await IntegrationDatabase.ExecuteAsync("update public.customers set email = 'asha.r@integration.test' where id = @id", ("id", byPhone));
        var ravi = await OrderFromAsync(2004, "Ravi", "ravi@integration.test", "+919848012345");
        Assert.DoesNotContain(ravi, new[] { byEmail, byPhone });
        // A name alone never joins two people who have different numbers.
        var namesake = await OrderFromAsync(2005, "Asha R", null, "+919000011111");
        Assert.DoesNotContain(namesake, new[] { byEmail, byPhone, ravi });
        Assert.Equal(byEmail, await OrderFromAsync(2006, "Meera", null, null));

        async Task<Guid> AddAsync(string name, string? phone, string? email) => (await farm.Client.PostExpectingAsync(
            "/api/v1/customers", new { name, phone, email, customerType = "direct_consumer", currency = "INR", deliveryCountry = "IN" }, HttpStatusCode.Created)).Id();

        async Task<Guid> OrderFromAsync(long number, string name, string? email, string? phone)
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(Order(number, "Micro-Mix").GetRawText())!.AsObject();
            (node["email"], node["phone"]) = (email, phone);
            node["customer"] = new System.Text.Json.Nodes.JsonObject { ["first_name"] = name };
            using var document = JsonDocument.Parse(node.ToJsonString());
            Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(anonymous, connectionId, domain, document.RootElement, ApiSecret));
            return await IntegrationDatabase.ScalarAsync<Guid>("""
                select o.customer_id from public.sales_orders o
                join public.integration_order_imports i on i.sales_order_id = o.id
                where i.organization_id = @id and i.external_order_name = @name
                """, ("id", farm.OrganizationId), ("name", $"#{number}"));
        }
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
    public async Task AnOldPanelTabIsToldWhereProductsAreBroughtInNow()
    {
        var farm = await factory.CreateFarmAsync("shopify-catalog");
        await ConnectAsync(farm, NewDomain(), autoConfirm: true);

        var off = await farm.Client.PostExpectingAsync("/api/v1/integrations/shopify/catalog", new { }, HttpStatusCode.Conflict);

        Assert.Contains("on the Products page now", off.Text("detail"), StringComparison.Ordinal);
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.products where organization_id = @id", farm.OrganizationId));
    }

    [IntegrationFact]
    public async Task AHiddenProductStillTakesItsShopifyOrders()
    {
        var farm = await factory.CreateFarmAsync("shopify-hidden");
        var domain = NewDomain();
        await ConnectAsync(farm, domain, autoConfirm: true);
        await farm.Client.PostExpectingAsync("/api/v1/product-groups", new
        {
            name = "Forest honey",
            status = "hidden",
            optionNames = new[] { "Pack size" },
            sizes = new[]
            {
                new { options = new[] { "250 g" }, sku = "honey-250", unitPrice = 299m },
                new { options = new[] { "500 g" }, sku = "honey-500", unitPrice = 549m },
            },
        }, HttpStatusCode.Created);
        using var shopify = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(shopify, await ConnectionIdAsync(farm), domain, Order(7001, "HONEY-500"), ApiSecret));

        Assert.Equal("honey-500", await IntegrationDatabase.ScalarAsync<string>("""
            select p.sku from public.sales_order_lines l
            join public.products p on p.id = l.product_id
            where l.organization_id = @id and l.line_kind = 'product'
            """, farm.OrganizationId));
    }

    [IntegrationFact]
    public async Task AProductBroughtInFromShopifyTakesItsOrdersEvenWithoutASku()
    {
        var farm = await factory.CreateFarmAsync("shopify-products");
        var domain = NewDomain();
        await farm.Client.SendExpectingAsync(HttpMethod.Get, "/api/v1/integrations/shopify/products", null, HttpStatusCode.NotFound);
        await ConnectAsync(farm, domain, autoConfirm: true);
        factory.Shopify.AddProduct(domain, CatalogProduct("Forest honey", ("250 g", 720100, ""), ("500 g", 720200, "HONEY 500")));
        factory.Shopify.AddProduct(domain, CatalogProduct("Turmeric", ("100 g", 720300, "")));

        // The order came before the product did, so it waits.
        using var shopify = factory.CreateClient();
        var connectionId = await ConnectionIdAsync(farm);
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(shopify, connectionId, domain, Order(7201, ""), ApiSecret));

        var first = await farm.Client.GetExpectingOkAsync("/api/v1/integrations/shopify/products");
        Assert.Equal(2, first.GetProperty("total").GetInt32());
        Assert.Empty(first.GetProperty("linked").EnumerateArray());
        var honey = Assert.Single(first.GetProperty("products").EnumerateArray());
        var variants = honey.GetProperty("variants").EnumerateArray().ToList();
        Assert.Equal(["variant-720100", "honey-500"], variants.Select(v => v.Text("externalKey")));
        var second = await farm.Client.GetExpectingOkAsync($"/api/v1/integrations/shopify/products?cursor={first.Text("nextCursor")}");
        Assert.Equal("Turmeric", second.GetProperty("products")[0].Text("title"));
        Assert.Equal(JsonValueKind.Null, second.GetProperty("nextCursor").ValueKind);

        var import = await farm.Client.PostExpectingAsync("/api/v1/product-imports", new { source = "shopify" }, HttpStatusCode.Created);
        var items = variants.Select(v => new
        {
            options = v.GetProperty("options").EnumerateArray().Select(o => o.GetString()!.ToUpperInvariant()),
            key = v.Text("externalKey"),
            title = "Forest honey",
        }).ToArray();
        var product = new
        {
            name = "Forest honey",
            optionNames = new[] { "Pack size" },
            sizes = new[] { new { options = new[] { "250 g" }, unitPrice = 299m }, new { options = new[] { "500 g" }, unitPrice = 549m } },
        };
        await farm.Client.PostExpectingAsync($"/api/v1/product-imports/{import.Id()}/products", new
        {
            product,
            storeItems = new[] { new { options = new[] { "2 kg" }, key = "variant-1" } },
        }, HttpStatusCode.BadRequest);
        var saved = await farm.Client.PostExpectingAsync(
            $"/api/v1/product-imports/{import.Id()}/products", new { product, storeItems = items }, HttpStatusCode.OK);

        var finished = await farm.Client.PostExpectingAsync($"/api/v1/product-imports/{import.Id()}/finish", new { }, HttpStatusCode.OK);
        Assert.Equal((1, 0), (finished.GetProperty("ordersBroughtIn").GetInt32(), finished.GetProperty("ordersWaiting").GetInt32()));
        Assert.Equal("Forest honey, 250 g", await IntegrationDatabase.ScalarAsync<string>("""
            select p.name from public.sales_order_lines l
            join public.products p on p.id = l.product_id
            where l.organization_id = @id and l.line_kind = 'product'
            """, farm.OrganizationId));

        // Next time the store item is recognised, even if the product was renamed here.
        var again = await farm.Client.GetExpectingOkAsync("/api/v1/integrations/shopify/products");
        var linked = again.GetProperty("linked").EnumerateArray().ToList();
        Assert.Equal(2, linked.Count);
        Assert.All(linked, link => Assert.Equal(saved.Id(), link.GetProperty("groupId").GetGuid()));

        // Linking alone leaves the product as it is.
        var onlyLinks = await farm.Client.PostExpectingAsync(
            $"/api/v1/product-imports/{import.Id()}/products", new { groupId = saved.Id(), storeItems = items }, HttpStatusCode.OK);
        Assert.False(onlyLinks.GetProperty("added").GetBoolean());
        Assert.Equal(0, (await farm.Client.GetExpectingOkAsync("/api/v1/product-imports"))[0].GetProperty("updated").GetInt32());
    }

    private static JsonElement CatalogProduct(string title, params (string Size, long Id, string Sku)[] variants) =>
        JsonSerializer.SerializeToElement(new
        {
            id = $"gid://shopify/Product/{variants[0].Id}",
            title,
            descriptionHtml = "",
            status = "ACTIVE",
            options = new[] { new { name = "Pack size", position = 1 } },
            media = new { nodes = Array.Empty<object>() },
            variants = new
            {
                pageInfo = new { hasNextPage = false },
                nodes = variants.Select(v => new
                {
                    id = $"gid://shopify/ProductVariant/{v.Id}",
                    sku = v.Sku,
                    price = "299.00",
                    selectedOptions = new[] { new { name = "Pack size", value = v.Size } },
                }),
            },
        });

    [IntegrationFact]
    public async Task RemovingASizeKeepsItsStoreLink()
    {
        var farm = await factory.CreateFarmAsync("shopify-link");
        await ConnectAsync(farm, NewDomain(), autoConfirm: true);
        var product = await farm.Client.PostExpectingAsync("/api/v1/product-groups", new
        {
            name = "Forest honey",
            optionNames = new[] { "Pack size" },
            sizes = new[] { new { options = new[] { "250 g" }, unitPrice = 299m }, new { options = new[] { "500 g" }, unitPrice = 549m } },
        }, HttpStatusCode.Created);
        var linked = product.GetProperty("sizes")[1].Id();
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.integration_product_mappings (connection_id, organization_id, external_key, product_id)
            values (@connection, @id, 'variant:1', @product)
            """, ("connection", await ConnectionIdAsync(farm)), ("id", farm.OrganizationId), ("product", linked));

        await farm.Client.SendExpectingAsync(HttpMethod.Put, $"/api/v1/product-groups/{product.Id()}", new
        {
            name = "Forest honey",
            optionNames = new[] { "Pack size" },
            version = product.Text("version"),
            sizes = new[] { new { id = product.GetProperty("sizes")[0].Id(), options = new[] { "250 g" }, unitPrice = 299m } },
        }, HttpStatusCode.OK);

        Assert.False(await IntegrationDatabase.ScalarAsync<bool>("select is_active from public.products where id = @id", linked));
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.integration_product_mappings where product_id = @id", linked));

        var deleted = await farm.Client.SendExpectingAsync(HttpMethod.Delete, $"/api/v1/product-groups/{product.Id()}", null, HttpStatusCode.OK);
        Assert.Equal("removed", deleted.Text("outcome"));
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
