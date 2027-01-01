using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

/// <summary>Connecting a store with the brand's own app, picking its location, and linking what it sells.</summary>
[Collection(ApiCollection.Name)]
public sealed class ShopifyItemsTests(ApiFactory factory)
{
    private const string Url = "/api/v1/integrations/shopify";
    private const string ApiSecret = "shpss_integration_secret";

    [IntegrationFact]
    public async Task CheckingAStoreSaysWhatIsMissingAndSavesNothing()
    {
        var brand = await factory.CreateFarmAsync("shop-check");
        var domain = NewDomain();
        factory.Shopify.Allow(domain, "read_products", "read_orders", "read_locations");
        factory.Shopify.SetCustomerDetails(domain, ShopifyCustomerDetails.No);

        var refused = await CheckAsync(brand, domain, FakeShopifyClient.NotInstalledClientId, HttpStatusCode.BadRequest);
        Assert.Equal(ShopifyRefusals.NotInstalled, refused.Text("code"));

        var check = await CheckAsync(brand, domain);
        Assert.Equal($"Shop {domain}", check.Text("shopName"));
        Assert.Equal("no", check.Text("customerDetails"));
        Assert.Equal(
            ["read_inventory", "write_inventory", "read_merchant_managed_fulfillment_orders", "write_merchant_managed_fulfillment_orders"],
            check.GetProperty("missingPermissions").EnumerateArray().Select(p => p.GetString()!));
        Assert.Equal(["Main shop", "Warehouse"], check.GetProperty("locations").EnumerateArray().Select(l => l.Text("name")));

        var tooEarly = await ConnectAsync(brand, domain, FakeShopifyClient.MainShop.Id, HttpStatusCode.BadRequest);
        Assert.Equal("permissions", tooEarly.Text("code"));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.integration_connections where organization_id = @id", brand.OrganizationId));
    }

    [IntegrationFact]
    public async Task ConnectingRemembersTheLocationAndItCanChange()
    {
        var brand = await factory.CreateFarmAsync("shop-location");
        var domain = NewDomain();
        await ConnectAsync(brand, domain, "999", HttpStatusCode.BadRequest);

        var status = await ConnectAsync(brand, domain);
        Assert.Equal(("501", "Main shop"), (status.Text("locationId"), status.Text("locationName")));
        Assert.Equal("yes", status.Text("customerDetails"));
        Assert.Empty(status.GetProperty("missingPermissions").EnumerateArray());
        Assert.Equal(7, status.GetProperty("permissions").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, status.GetProperty("itemsReadAt").ValueKind);

        Assert.Equal(2, (await brand.Client.GetExpectingOkAsync($"{Url}/locations")).GetArrayLength());
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, Url, new { locationId = "999" }, HttpStatusCode.BadRequest);
        var changed = await brand.Client.SendExpectingAsync(HttpMethod.Patch, Url, new { locationId = "502" }, HttpStatusCode.OK);
        Assert.Equal("Warehouse", changed.Text("locationName"));
        Assert.True(changed.GetProperty("autoConfirm").GetBoolean());

        // It was closed in Shopify, so the next check asks for another one.
        factory.Shopify.SetLocations(domain, FakeShopifyClient.MainShop);
        factory.Shopify.Allow(domain, [.. ShopifyPermissions.Needed.Except(["read_orders"])]);
        await ReadAsync(brand);
        var later = await brand.Client.GetExpectingOkAsync(Url);
        Assert.Equal(JsonValueKind.Null, later.GetProperty("locationId").ValueKind);
        Assert.Equal(["read_orders"], later.GetProperty("missingPermissions").EnumerateArray().Select(p => p.GetString()!));
        Assert.Equal("yes", later.Text("customerDetails"));
    }

    [IntegrationFact]
    public async Task SureOnesAreLinkedAndTheRestWaitForAPerson()
    {
        var brand = await factory.CreateFarmAsync("shop-link");
        var domain = NewDomain();
        await ConnectAsync(brand, domain);
        var honey = await ProductAsync(brand, "Forest honey", ("250 g", "fh-250"), ("500 g", "fh-500"));
        var turmeric = await ProductAsync(brand, "Turmeric", ("100 g", "tur-1"));
        factory.Shopify.Sells(
            domain,
            Item("11", "Forest honey", "500 g", "FH 500"),
            Item("12", "Turmeric powder", "100 g"),
            Item("13", "Gift box"),
            Item("14", "Old soap") with { IsDraft = true });
        using var shopify = factory.CreateClient();
        var connectionId = await ConnectionIdAsync(brand);
        await OrderAsync(shopify, connectionId, domain, 1, (12, "", "Turmeric powder"));
        await OrderAsync(shopify, connectionId, domain, 2, (12, "", "Turmeric powder"), (0, "", "Typed in by hand"));
        Assert.Equal(0L, await OrdersAsync(brand));

        // Two items a page, and it's read to the end.
        var read = await ReadAsync(brand);
        Assert.Equal((4, 1), (read.GetProperty("read").GetInt32(), read.GetProperty("linked").GetInt32()));

        var all = await ListAsync(brand);
        Assert.Equal((1, 3, 0, 2), Counts(all));
        Assert.Equal(["Turmeric powder", "Forest honey", "Gift box", "Old soap"], all.GetProperty("items").EnumerateArray().Select(i => i.Text("title")));
        var linked = Row(all, "11");
        Assert.Equal(("linked", "sku", "Forest honey", "500 g"), (linked.Text("state"), linked.Text("linkedBy"), linked.GetProperty("here").Text("product"), linked.GetProperty("here").Text("label")));
        var similar = Row(all, "12");
        Assert.Equal(("not_linked", "none", 2), (similar.Text("state"), similar.Text("why"), similar.GetProperty("waiting").GetInt32()));
        Assert.Equal(turmeric[0], similar.GetProperty("maybe").Id());
        Assert.Equal(JsonValueKind.Null, Row(all, "13").GetProperty("maybe").ValueKind);
        Assert.True(Row(all, "14").GetProperty("isDraft").GetBoolean());
        var ordered = Assert.Single(all.GetProperty("ordered").EnumerateArray());
        Assert.Equal(("Typed in by hand", 1), (ordered.Text("title"), ordered.GetProperty("waiting").GetInt32()));
        Assert.Equal(2, (await ListAsync(brand, "show=only_here")).GetProperty("onlyHere").GetArrayLength());
        Assert.Equal("Gift box", Assert.Single((await ListAsync(brand, "show=not_linked&search=gift")).GetProperty("items").EnumerateArray()).Text("title"));

        // Everything here to pick from, with what each one already is.
        var sizes = (await brand.Client.GetExpectingOkAsync($"{Url}/items/sizes")).EnumerateArray().ToList();
        Assert.Equal(["250 g", "500 g", "100 g"], sizes.Select(s => s.Text("label")));
        Assert.Equal("Forest honey, 500 g", sizes[1].Text("linkedTo"));
        Assert.Equal(JsonValueKind.Null, sizes[0].GetProperty("linkedTo").ValueKind);

        // Saying yes brings in the order that had nothing else missing.
        var yes = await LinkAsync(brand, "12", turmeric[0]);
        Assert.Equal((1, 1), (yes.GetProperty("orders").GetProperty("imported").GetInt32(), yes.GetProperty("orders").GetProperty("needsMapping").GetInt32()));
        Assert.Equal(1L, await OrdersAsync(brand));

        // One size is one item there. Moving it says so first.
        var taken = await LinkAsync(brand, "13", honey[1], expected: HttpStatusCode.Conflict);
        Assert.Equal(("already_linked", "Forest honey, 500 g"), (taken.Text("code"), taken.Text("item")));
        await LinkAsync(brand, "13", honey[1], move: true);
        Assert.Equal((2, 2, 0, 1), Counts(await ListAsync(brand)));

        // What a person undid isn't done again by itself.
        await ReadAsync(brand);
        var undone = Row(await ListAsync(brand), "11");
        Assert.Equal(("not_linked", "unlinked"), (undone.Text("state"), undone.Text("why")));

        // And its orders wait, though our SKU is the same.
        await OrderAsync(shopify, connectionId, domain, 3, (11, "FH 500", "Forest honey"));
        Assert.Equal(1L, await OrdersAsync(brand));
        Assert.Equal(1, Row(await ListAsync(brand), "11").GetProperty("waiting").GetInt32());
    }

    [IntegrationFact]
    public async Task SkippedItemsStaySkippedUntilSomeoneBringsThemBack()
    {
        var brand = await factory.CreateFarmAsync("shop-skip");
        var domain = NewDomain();
        await ConnectAsync(brand, domain);
        await ProductAsync(brand, "Forest honey", ("500 g", "fh-500"));
        factory.Shopify.Sells(domain, Item("11", "Gift card"), Item("12", "Honey", null, "FH-500"));
        await ReadAsync(brand);

        Assert.Equal(1, (await DecideAsync(brand, "skip", "11")).GetProperty("changed").GetInt32());
        Assert.Equal(1, (await DecideAsync(brand, "skip", "12")).GetProperty("changed").GetInt32());
        Assert.Equal((0, 0, 2, 1), Counts(await ListAsync(brand)));
        await ReadAsync(brand);
        Assert.Equal((0, 0, 2, 1), Counts(await ListAsync(brand)));

        // Brought back, it may be found by its SKU again.
        await DecideAsync(brand, "unskip", "12");
        await ReadAsync(brand);
        Assert.Equal((1, 0, 1, 0), Counts(await ListAsync(brand)));

        Assert.Equal(1, (await DecideAsync(brand, "unlink", "12")).GetProperty("changed").GetInt32());
        Assert.Equal((0, 1, 1, 1), Counts(await ListAsync(brand)));
        await DecideAsync(brand, "unlink", expected: HttpStatusCode.BadRequest);
    }

    [IntegrationFact]
    public async Task TwoItemsWithOneSkuEachTakeTheirOwnOrders()
    {
        var brand = await factory.CreateFarmAsync("shop-same-sku");
        var domain = NewDomain();
        await ConnectAsync(brand, domain);
        var jars = await ProductAsync(brand, "Forest honey", ("250 g", "fh-250"), ("500 g", "fh-500"));
        factory.Shopify.Sells(domain, Item("21", "Forest honey", "250 g", "FH-500"), Item("22", "Forest honey", "500 g", "FH-500"));
        await ReadAsync(brand);
        Assert.Equal("same_sku", Row(await ListAsync(brand), "21").Text("why"));

        await brand.Client.PostExpectingAsync($"{Url}/items/link", new
        {
            links = new[] { new { variantId = "21", productId = jars[0] }, new { variantId = "22", productId = jars[1] } },
        }, HttpStatusCode.OK);
        using var shopify = factory.CreateClient();
        await OrderAsync(shopify, await ConnectionIdAsync(brand), domain, 1, (21, "FH-500", "Forest honey"), (22, "FH-500", "Forest honey"));

        Assert.Equal("fh-250,fh-500", await IntegrationDatabase.ScalarAsync<string>("""
            select string_agg(p.sku, ',' order by p.sku) from public.sales_order_lines l
            join public.products p on p.id = l.product_id
            where l.organization_id = @id and l.line_kind = 'product'
            """, brand.OrganizationId));

        // They can also trade places.
        await brand.Client.PostExpectingAsync($"{Url}/items/link", new
        {
            links = new[] { new { variantId = "21", productId = jars[1] }, new { variantId = "22", productId = jars[0] } },
        }, HttpStatusCode.OK);
        Assert.Equal(jars[1], Row(await ListAsync(brand), "21").GetProperty("here").Id());
    }

    [IntegrationFact]
    public async Task AnItemThatLeavesTheStoreFindsItsLinkWhenItComesBack()
    {
        var brand = await factory.CreateFarmAsync("shop-gone");
        var domain = NewDomain();
        await ConnectAsync(brand, domain);
        var honey = await ProductAsync(brand, "Forest honey", ("500 g", "fh-500"));
        var first = Item("31", "Forest honey", "500 g", "FH-500");
        var second = Item("32", "Honey jar");
        factory.Shopify.Sells(domain, first, second);
        await ReadAsync(brand);

        factory.Shopify.Sells(domain, second);
        await ReadAsync(brand);
        Assert.Equal((0, 1, 0, 1), Counts(await ListAsync(brand)));
        factory.Shopify.Sells(domain, first, second);
        await ReadAsync(brand);
        Assert.Equal("linked", Row(await ListAsync(brand), "31").Text("state"));

        // While it was away, its size became another item. That one keeps it.
        factory.Shopify.Sells(domain, second);
        await ReadAsync(brand);
        await LinkAsync(brand, "32", honey[0]);
        factory.Shopify.Sells(domain, first, second);
        await ReadAsync(brand);
        var list = await ListAsync(brand);
        Assert.Equal((1, 1, 0, 0), Counts(list));
        Assert.Equal("taken", Row(list, "31").Text("why"));
    }

    [IntegrationFact]
    public async Task AProductTakenOffTheListHereIsNoLongerLinked()
    {
        var brand = await factory.CreateFarmAsync("shop-removed");
        var domain = NewDomain();
        await ConnectAsync(brand, domain);
        var honey = await ProductAsync(brand, "Forest honey", ("500 g", "fh-500"));
        factory.Shopify.Sells(domain, Item("41", "Forest honey", "500 g", "FH-500"));
        await ReadAsync(brand);

        var groupId = await IntegrationDatabase.ScalarAsync<Guid>("select group_id from public.products where id = @id", honey[0]);
        var deleted = await brand.Client.SendExpectingAsync(HttpMethod.Delete, $"/api/v1/product-groups/{groupId}", null, HttpStatusCode.OK);

        Assert.Equal("removed", deleted.Text("outcome"));
        Assert.Equal(("not_linked", "removed_here"), (Row(await ListAsync(brand), "41").Text("state"), Row(await ListAsync(brand), "41").Text("why")));
        await LinkAsync(brand, "41", honey[0], expected: HttpStatusCode.BadRequest);
    }

    [IntegrationFact]
    public async Task PickingAProductForAWaitingOrderAlsoLinksTheItem()
    {
        var brand = await factory.CreateFarmAsync("shop-mapping");
        var domain = NewDomain();
        await ConnectAsync(brand, domain);
        var honey = await ProductAsync(brand, "Forest honey", ("500 g", "fh-500"));
        factory.Shopify.Sells(domain, Item("51", "Jar"), Item("52", "Box"));
        await ReadAsync(brand);
        await DecideAsync(brand, "skip", "52");
        using var shopify = factory.CreateClient();
        var connectionId = await ConnectionIdAsync(brand);
        await OrderAsync(shopify, connectionId, domain, 1, (51, "", "Jar"));
        await OrderAsync(shopify, connectionId, domain, 2, (52, "", "Box"));

        await MapAsync(brand, "variant-51", honey[0]);
        Assert.Equal(1L, await OrdersAsync(brand));
        Assert.Equal(("linked", "person"), (Row(await ListAsync(brand), "51").Text("state"), Row(await ListAsync(brand), "51").Text("linkedBy")));

        // The size already is an item there, so only the orders follow.
        await MapAsync(brand, "variant-52", honey[0]);
        Assert.Equal(2L, await OrdersAsync(brand));
        Assert.Equal("not_linked", Row(await ListAsync(brand), "52").Text("state"));
    }

    [IntegrationFact]
    public async Task ANewerCheckTakesOverFromAnOlderOne()
    {
        var brand = await factory.CreateFarmAsync("shop-two-checks");
        var domain = NewDomain();
        await ConnectAsync(brand, domain);
        await IntegrationDatabase.ExecuteAsync(
            "update public.integration_connections set items_reading = gen_random_uuid(), items_reading_since = now() where organization_id = @id",
            ("id", brand.OrganizationId));
        factory.Shopify.Sells(domain, Item("61", "Jar"));

        var old = await brand.Client.PostExpectingAsync($"{Url}/items/refresh", new { run = Guid.NewGuid(), cursor = "0" }, HttpStatusCode.Conflict);
        Assert.Equal("another_reading", old.Text("code"));
        Assert.Equal(0, (await ListAsync(brand)).GetProperty("total").GetInt32());
        await brand.Client.PostExpectingAsync($"{Url}/items/refresh", new { cursor = "0" }, HttpStatusCode.BadRequest);

        await ReadAsync(brand);
        Assert.Equal(1, (await ListAsync(brand)).GetProperty("total").GetInt32());
    }

    [IntegrationFact]
    public async Task DisconnectingKeepsTheLinksAndForgetsTheKeys()
    {
        var brand = await factory.CreateFarmAsync("shop-again");
        var domain = NewDomain();
        await ConnectAsync(brand, domain);
        await ProductAsync(brand, "Forest honey", ("500 g", "fh-500"));
        factory.Shopify.Sells(domain, Item("71", "Forest honey", "500 g", "FH-500"));
        await ReadAsync(brand);
        var order = Order(1, (71, "FH-500", "Forest honey"));
        factory.Shopify.AddOrder(domain, order);
        Assert.Equal(1, (await SyncAsync(brand)).GetProperty("imported").GetInt32());

        await brand.Client.SendExpectingAsync(HttpMethod.Delete, Url, null, HttpStatusCode.NoContent);
        Assert.False((await brand.Client.GetExpectingOkAsync(Url)).GetProperty("connected").GetBoolean());
        await brand.Client.SendExpectingAsync(HttpMethod.Get, $"{Url}/items", null, HttpStatusCode.NotFound);
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.integration_connections
            where organization_id = @id and disconnected_at is not null and not removed_in_shop and client_id is null and api_secret_ciphertext is null
            """, brand.OrganizationId));

        // The same store: the links are there, and last week's orders don't come in twice.
        await ConnectAsync(brand, domain);
        Assert.Equal((1, 0, 0, 0), Counts(await ListAsync(brand)));
        var again = await SyncAsync(brand);
        Assert.Equal((0, 1), (again.GetProperty("imported").GetInt32(), again.GetProperty("alreadyImported").GetInt32()));
        Assert.Equal(1L, await OrdersAsync(brand));

        // Once it's let go, another brand can connect it. Until then it can't.
        var other = await factory.CreateFarmAsync("shop-again-other");
        await CheckAsync(other, domain, expected: HttpStatusCode.Conflict);
        await ConnectAsync(other, domain, expected: HttpStatusCode.Conflict);
        await brand.Client.SendExpectingAsync(HttpMethod.Delete, Url, null, HttpStatusCode.NoContent);
        await ConnectAsync(other, domain);
        await ConnectAsync(brand, domain, expected: HttpStatusCode.Conflict);

        // Another store has nothing to do with the old links.
        await ConnectAsync(brand, NewDomain());
        Assert.Equal((0, 0, 0, 1), Counts(await ListAsync(brand)));
    }

    [IntegrationFact]
    public async Task RemovingTheAppInShopifyDisconnectsUnlessItWasAddedAgain()
    {
        var brand = await factory.CreateFarmAsync("shop-uninstalled");
        var domain = NewDomain();
        await ConnectAsync(brand, domain);
        var connectionId = await ConnectionIdAsync(brand);
        using var shopify = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, await PostAsync(
            shopify, connectionId, domain, "app/uninstalled", Json(new { id = 1 }), DateTimeOffset.UtcNow.AddHours(-1)));
        Assert.True((await brand.Client.GetExpectingOkAsync(Url)).GetProperty("connected").GetBoolean());

        Assert.Equal(HttpStatusCode.OK, await PostAsync(
            shopify, connectionId, domain, "app/uninstalled", Json(new { id = 1 }), DateTimeOffset.UtcNow.AddMinutes(1)));
        Assert.False((await brand.Client.GetExpectingOkAsync(Url)).GetProperty("connected").GetBoolean());
        Assert.True(await IntegrationDatabase.ScalarAsync<bool>(
            "select removed_in_shop from public.integration_connections where organization_id = @id", brand.OrganizationId));

        // Shopify stops sending orders once it's told there's nobody here.
        Assert.Equal(HttpStatusCode.Gone, await PostAsync(shopify, connectionId, domain, "orders/create", Order(1, (1, "", "Jar"))));
    }

    [IntegrationFact]
    public async Task OneBrandCannotLinkAnothersProducts()
    {
        var brand = await factory.CreateFarmAsync("shop-mine");
        var other = await factory.CreateFarmAsync("shop-theirs");
        var domain = NewDomain();
        await ConnectAsync(brand, domain);
        var theirs = await ProductAsync(other, "Forest honey", ("500 g", "fh-500"));
        factory.Shopify.Sells(domain, Item("81", "Forest honey", "500 g", "FH-500"));
        await ReadAsync(brand);

        var mine = await ListAsync(brand);
        Assert.Equal((0, 1, 0, 0), Counts(mine));
        Assert.Equal(JsonValueKind.Null, Row(mine, "81").GetProperty("maybe").ValueKind);
        await LinkAsync(brand, "81", theirs[0], expected: HttpStatusCode.BadRequest);

        // The other brand has a store too, and can't touch this one's items.
        await ConnectAsync(other, NewDomain());
        await LinkAsync(other, "81", theirs[0], expected: HttpStatusCode.BadRequest);
        Assert.Equal(0, (await DecideAsync(other, "skip", "81")).GetProperty("changed").GetInt32());
        Assert.Equal(0, (await ListAsync(other)).GetProperty("total").GetInt32());
    }

    // Helpers -------------------------------------------------------------------------------

    private static string NewDomain() => $"shop-{Guid.NewGuid():N}"[..20] + ".myshopify.com";

    private static ShopifyShopItem Item(string id, string title, string? size = null, string? sku = null) => new(
        id, $"9{id}", $"8{id}", ShopifyOrder.LineKey(sku, id, title), title, size, sku, null, null, false, true, false);

    private static Task<JsonElement> CheckAsync(
        TestFarm brand, string domain, string clientId = FakeShopifyClient.ValidClientId, HttpStatusCode expected = HttpStatusCode.OK) =>
        brand.Client.PostExpectingAsync($"{Url}/check", new { shopDomain = domain, clientId, apiSecret = ApiSecret }, expected);

    private static Task<JsonElement> ConnectAsync(
        TestFarm brand, string domain, string locationId = "501", HttpStatusCode expected = HttpStatusCode.OK) =>
        brand.Client.SendExpectingAsync(HttpMethod.Put, Url, new
        {
            shopDomain = domain,
            clientId = FakeShopifyClient.ValidClientId,
            apiSecret = ApiSecret,
            locationId,
        }, expected);

    /// <summary>Asks until the whole store has been read, as the panel does.</summary>
    private static async Task<JsonElement> ReadAsync(TestFarm brand)
    {
        var answer = await brand.Client.PostExpectingAsync($"{Url}/items/refresh", new { }, HttpStatusCode.OK);
        while (!answer.GetProperty("done").GetBoolean())
        {
            answer = await brand.Client.PostExpectingAsync(
                $"{Url}/items/refresh", new { run = answer.GetProperty("run").GetGuid(), cursor = answer.Text("cursor") }, HttpStatusCode.OK);
        }

        return answer;
    }

    private static Task<JsonElement> ListAsync(TestFarm brand, string query = "") => brand.Client.GetExpectingOkAsync($"{Url}/items?{query}");

    private static (int Linked, int NotLinked, int Skipped, int OnlyHere) Counts(JsonElement list)
    {
        var counts = list.GetProperty("counts");
        return (counts.GetProperty("linked").GetInt32(), counts.GetProperty("notLinked").GetInt32(),
            counts.GetProperty("skipped").GetInt32(), counts.GetProperty("onlyHere").GetInt32());
    }

    private static JsonElement Row(JsonElement list, string variantId) =>
        list.GetProperty("items").EnumerateArray().Single(i => i.Text("variantId") == variantId);

    private static Task<JsonElement> LinkAsync(
        TestFarm brand, string variantId, Guid productId, bool move = false, HttpStatusCode expected = HttpStatusCode.OK) =>
        brand.Client.PostExpectingAsync($"{Url}/items/link", new { links = new[] { new { variantId, productId } }, move }, expected);

    private static Task<JsonElement> DecideAsync(TestFarm brand, string what, string? variantId = null, HttpStatusCode expected = HttpStatusCode.OK) =>
        brand.Client.PostExpectingAsync($"{Url}/items/{what}", new { variantIds = variantId is null ? [] : new[] { variantId } }, expected);

    private static Task<JsonElement> MapAsync(TestFarm brand, string key, Guid productId) =>
        brand.Client.PostExpectingAsync($"{Url}/mappings", new { mappings = new[] { new { externalKey = key, productId } } }, HttpStatusCode.OK);

    private static Task<JsonElement> SyncAsync(TestFarm brand) => brand.Client.PostExpectingAsync($"{Url}/sync", new { }, HttpStatusCode.OK);

    private static async Task<Guid[]> ProductAsync(TestFarm brand, string name, params (string Size, string Sku)[] sizes)
    {
        var product = await brand.Client.PostExpectingAsync("/api/v1/product-groups", new
        {
            name,
            optionNames = new[] { "Pack size" },
            sizes = sizes.Select(s => new { options = new[] { s.Size }, sku = s.Sku, unitPrice = 299m }).ToArray(),
        }, HttpStatusCode.Created);
        return [.. product.GetProperty("sizes").EnumerateArray().Select(s => s.Id())];
    }

    private static Task<Guid> ConnectionIdAsync(TestFarm brand) => IntegrationDatabase.ScalarAsync<Guid>(
        "select id from public.integration_connections where organization_id = @id", brand.OrganizationId);

    private static Task<long> OrdersAsync(TestFarm brand) => IntegrationDatabase.ScalarAsync<long>(
        "select count(*) from public.sales_orders where organization_id = @id", brand.OrganizationId);

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    /// <param name="lines">An item with number 0 was typed in by hand, so it has none.</param>
    private static JsonElement Order(long number, params (long VariantId, string Sku, string Title)[] lines) => Json(new
    {
        id = 9_100_000_000L + number,
        name = $"#{number}",
        order_number = number,
        created_at = DateTimeOffset.UtcNow.AddMinutes(-10).ToString("yyyy-MM-ddTHH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture),
        currency = "INR",
        financial_status = "paid",
        email = $"buyer-{number}@integration.test",
        shipping_address = new { name = "Asha Rao", address1 = "12 MG Road", city = "Bengaluru", zip = "560001", country_code = "IN" },
        taxes_included = true,
        line_items = lines.Select((l, i) => new
        {
            id = (number * 10) + i, variant_id = l.VariantId == 0 ? (long?)null : l.VariantId, sku = l.Sku, title = l.Title, quantity = 1, price = "299.00",
        }),
    });

    private static async Task OrderAsync(
        HttpClient client, Guid connectionId, string domain, long number, params (long VariantId, string Sku, string Title)[] lines) =>
        Assert.Equal(HttpStatusCode.OK, await PostAsync(client, connectionId, domain, "orders/create", Order(number, lines)));

    private static async Task<HttpStatusCode> PostAsync(
        HttpClient client, Guid connectionId, string domain, string topic, JsonElement payload, DateTimeOffset? triggeredAt = null)
    {
        var body = Encoding.UTF8.GetBytes(payload.GetRawText());
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Url}/webhooks/{connectionId}") { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Add("X-Shopify-Topic", topic);
        request.Headers.Add("X-Shopify-Shop-Domain", domain);
        request.Headers.Add("X-Shopify-Hmac-Sha256", Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(ApiSecret), body)));
        if (triggeredAt is { } at)
        {
            request.Headers.Add("X-Shopify-Triggered-At", at.ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ", System.Globalization.CultureInfo.InvariantCulture));
        }

        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }
}
