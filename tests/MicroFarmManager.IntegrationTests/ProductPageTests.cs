using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;

namespace MicroFarmManager.IntegrationTests;

/// <summary>What the product page shows around a product: its first stock, cost, recent sales and the products beside it.</summary>
[Collection(ApiCollection.Name)]
public sealed class ProductPageTests(ApiFactory factory)
{
    private const string Path = "/api/v1/product-groups";

    private static object Honey(params object[] sizes) => new { name = "Wild honey", optionNames = new[] { "Pack size" }, sizes };

    private static object Size(string option, decimal unitPrice, decimal? unitCost = null, int? openingStock = null, Guid? id = null) =>
        new { id, options = new[] { option }, unitPrice, unitCost, openingStock };

    private static Task<JsonElement> AddAsync(TestFarm brand, object product) =>
        brand.Client.PostExpectingAsync(Path, product, HttpStatusCode.Created);

    private static Task<JsonElement> ReadAsync(HttpClient client, JsonElement product) => client.GetExpectingOkAsync($"{Path}/{product.Id()}");

    private static async Task<JsonElement> SaveAsync(HttpClient client, JsonElement product, params object[] sizes) =>
        await client.SendExpectingAsync(HttpMethod.Put, $"{Path}/{product.Id()}", new
        {
            name = "Wild honey",
            optionNames = new[] { "Pack size" },
            sizes,
            version = (await ReadAsync(client, product)).Text("version"),
        }, HttpStatusCode.OK);

    private static Task ReceiveAtAsync(TestFarm brand, Guid productId, decimal? unitCost, DateOnly? receivedOn = null) =>
        brand.Client.PostExpectingAsync(
            "/api/v1/stock/received", new { receivedOn, lines = new[] { new { productId, units = 1, unitCost } } }, HttpStatusCode.OK);

    private static decimal?[] Costs(JsonElement product) =>
        [.. product.GetProperty("sizes").EnumerateArray().Select(s => s.GetProperty("unitCost") is { ValueKind: JsonValueKind.Number } c ? c.GetDecimal() : (decimal?)null)];

    private static string?[] Delivered(JsonElement product) =>
        [.. product.GetProperty("sizes").EnumerateArray().Select(s => s.GetProperty("costDeliveredOn").GetString())];

    [IntegrationFact]
    public async Task ANewProductSavesWithItsFirstStockAndCost()
    {
        var brand = await factory.CreateBrandAsync("page-new");
        var key = Guid.NewGuid();
        async Task<JsonElement> PressSaveAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Path)
            {
                Content = JsonContent.Create(Honey(Size("250 g", 299, 180, 20), Size("500 g", 549, 340, 6), Size("1 kg", 999, null, 0), Size("5 kg", 4500))),
            };
            request.Headers.Add("Idempotency-Key", key.ToString());
            using var response = await brand.Client.SendAsync(request);
            await response.AssertStatusAsync(HttpStatusCode.Created);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        var product = await PressSaveAsync();
        await PressSaveAsync();
        var sizes = product.GetProperty("sizes").EnumerateArray().ToList();
        Assert.Equal([180m, 340m, null, null], Costs(product));
        Assert.Equal([null, null, null, null], Delivered(product));

        // Pressing Save twice adds the stock once. 0 is counted and sold out, and an empty box isn't counted.
        await AssertNumbersAsync(brand, sizes[0].Id(), 20, 0, 20);
        await AssertNumbersAsync(brand, sizes[1].Id(), 6, 0, 6);
        await AssertNumbersAsync(brand, sizes[2].Id(), 0, 0, 0);
        Assert.Equal([false, false, true, false], sizes.Select(s => s.GetProperty("noneLeft").GetBoolean()));
        var big = await brand.Client.GetExpectingOkAsync($"/api/v1/stock/sizes/{sizes[3].Id()}");
        Assert.False(big.GetProperty("size").GetProperty("countsStock").GetBoolean());
        var delivery = (await brand.Client.GetExpectingOkAsync($"/api/v1/stock/sizes/{sizes[0].Id()}")).GetProperty("deliveries")[0];
        Assert.Equal(180m, delivery.GetProperty("unitCost").GetDecimal());

        // It can be saved again straight away, with the version that came back.
        await brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Path}/{product.Id()}", new
        {
            name = "Wild honey",
            optionNames = new[] { "Pack size" },
            sizes = sizes.Select(s => Size(s.GetProperty("options")[0].GetString()!, 299, id: s.Id())),
            version = product.Text("version"),
        }, HttpStatusCode.OK);
    }

    [IntegrationFact]
    public async Task FirstStockIsOnlyForNewProductsOfPeopleWhoMayAddIt()
    {
        var brand = await factory.CreateBrandAsync("page-first");
        var wrong = await brand.Client.PostExpectingAsync(Path, Honey(Size("250 g", 299, -1, 1_000_001)), HttpStatusCode.BadRequest);
        Assert.True(wrong.GetProperty("errors").TryGetProperty("Sizes[0].OpeningStock", out _));
        Assert.True(wrong.GetProperty("errors").TryGetProperty("Sizes[0].UnitCost", out _));

        using var editor = await factory.MemberAsync(brand, "catalog", "edit");
        await editor.PostExpectingAsync(Path, Honey(Size("250 g", 299, null, 5)), HttpStatusCode.Forbidden);
        Assert.Empty((await brand.Client.GetExpectingOkAsync(Path)).GetProperty("items").EnumerateArray());

        // When the stock can't be saved, the product isn't either.
        await IntegrationDatabase.ExecuteAsync("update public.facilities set is_active = false where organization_id = @id", ("id", brand.OrganizationId));
        using (var response = await brand.Client.PostAsJsonAsync(Path, Honey(Size("250 g", 299, null, 5))))
        {
            Assert.False(response.IsSuccessStatusCode);
        }

        Assert.Empty((await brand.Client.GetExpectingOkAsync(Path)).GetProperty("items").EnumerateArray());
        await IntegrationDatabase.ExecuteAsync("update public.facilities set is_active = true where organization_id = @id", ("id", brand.OrganizationId));

        var product = await AddAsync(brand, Honey(Size("250 g", 299, null, 5)));
        var again = await brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Path}/{product.Id()}", new
        {
            name = "Wild honey",
            optionNames = new[] { "Pack size" },
            sizes = new[] { Size("250 g", 299, null, 9, product.GetProperty("sizes")[0].Id()) },
            version = product.Text("version"),
        }, HttpStatusCode.BadRequest);
        Assert.Contains("Stock", again.GetProperty("errors").GetProperty("Sizes[0].OpeningStock")[0].GetString());

        var farm = await factory.CreateFarmAsync("page-farm");
        await farm.Client.PostExpectingAsync(Path, Honey(Size("250 g", 299, null, 5)), HttpStatusCode.BadRequest);
        await farm.Client.PostExpectingAsync(Path, Honey(Size("250 g", 299, 180)), HttpStatusCode.Created);
    }

    [IntegrationFact]
    public async Task TheNewestCostCountsWhetherTypedOrDelivered()
    {
        var brand = await factory.CreateBrandAsync("page-cost");
        var product = await AddAsync(brand, Honey(Size("250 g", 299), Size("500 g", 549)));
        var (small, big) = (product.GetProperty("sizes")[0].Id(), product.GetProperty("sizes")[1].Id());
        Assert.Equal([null, null], Costs(product));

        var yesterday = Today.AddDays(-1);
        await ReceiveAtAsync(brand, small, 175, yesterday);
        var read = await ReadAsync(brand.Client, product);
        Assert.Equal([175m, null], Costs(read));
        Assert.Equal([yesterday.ToString("yyyy-MM-dd"), null], Delivered(read));

        // Saving what the delivery already says isn't a new cost.
        read = await SaveAsync(brand.Client, product, Size("250 g", 299, 175, id: small), Size("500 g", 549, 340, id: big));
        Assert.Equal([175m, 340m], Costs(read));
        Assert.Equal([yesterday.ToString("yyyy-MM-dd"), null], Delivered(read));

        read = await SaveAsync(brand.Client, product, Size("250 g", 299, 180.50m, id: small), Size("500 g", 549, id: big));
        Assert.Equal([180.50m, 340m], Costs(read));
        Assert.Equal([null, null], Delivered(read));

        // 0 empties it, and the next delivery fills it in again.
        read = await SaveAsync(brand.Client, product, Size("250 g", 299, 0, id: small), Size("500 g", 549, id: big));
        Assert.Equal([null, 340m], Costs(read));
        await ReceiveAtAsync(brand, small, 190);
        Assert.Equal([190m, 340m], Costs(await ReadAsync(brand.Client, product)));
    }

    [IntegrationFact]
    public async Task CostsStayWithPeopleWhoCanOpenStock()
    {
        var shop = await factory.ShopAsync("page-secret");
        var brand = shop.Brand;
        var product = await AddAsync(brand, new
        {
            name = "Secret cost honey",
            publishShiso = true,
            images = new[] { new { publicUrl = "https://cdn.example/a.jpg", storagePath = "photos/a.jpg" } },
            sizes = new[] { new { unitPrice = 299, unitCost = 187.65m, openingStock = 3 } },
        });
        var size = product.GetProperty("sizes")[0].Id();
        Assert.Equal([187.65m], Costs(product));

        // Someone who edits products but can't open Stock neither sees it nor changes it.
        using var editor = await factory.MemberAsync(brand, "catalog", "edit");
        Assert.Equal([null], Costs(await ReadAsync(editor, product)));
        var saved = await editor.SendExpectingAsync(HttpMethod.Put, $"{Path}/{product.Id()}", new
        {
            name = "Secret cost honey",
            sizes = new[] { new { id = size, unitPrice = 310, unitCost = 1 } },
            version = (await ReadAsync(editor, product)).Text("version"),
        }, HttpStatusCode.OK);
        Assert.Equal([null], Costs(saved));
        Assert.Equal([187.65m], Costs(await ReadAsync(brand.Client, product)));
        using var stock = await factory.MemberAsync(brand, "inventory", "view");
        Assert.Equal([187.65m], Costs(await ReadAsync(stock, product)));

        // Nor does it leave with any list, or reach a shopper.
        var who = await factory.ShopperAsync();
        foreach (var (client, url) in new[]
        {
            (editor, Path), (editor, $"{Path}/full"), (editor, "/api/v1/products"),
            (who.Client, $"/api/v1/app/{brand.OrganizationId}/shop?scope=shiso"), (who.Client, $"/api/v1/app/{brand.OrganizationId}/products/{product.Id()}?scope=shiso"),
        })
        {
            using var response = await client.GetAsync(url);
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"{url} returned {(int)response.StatusCode}");
            Assert.Contains("Secret cost honey", body, StringComparison.Ordinal);
            Assert.DoesNotContain("187.65", body, StringComparison.Ordinal);
        }

        using var refused = await editor.GetAsync($"{Path}/costs");
        await refused.AssertStatusAsync(HttpStatusCode.Forbidden);
        using var shopper = await who.Client.GetAsync($"{Path}/costs");
        Assert.False(shopper.IsSuccessStatusCode);
        Assert.Equal((size, 187.65m), Assert.Single(await EveryCostAsync(stock)));
    }

    private static async Task<List<(Guid Id, decimal Cost)>> EveryCostAsync(HttpClient client) =>
        [.. (await client.GetExpectingOkAsync($"{Path}/costs")).EnumerateArray().Select(c => (c.Id(), c.GetProperty("unitCost").GetDecimal()))];

    [IntegrationFact]
    public async Task EveryCostComesAtOnceForTheWarningAboutSellingBelowIt()
    {
        var brand = await factory.CreateBrandAsync("page-costs");
        Assert.Empty(await EveryCostAsync(brand.Client));
        var honey = await AddAsync(brand, Honey(Size("250 g", 299, 180), Size("500 g", 549)));
        var ghee = await AddAsync(brand, new { name = "Ghee", sizes = new[] { new { unitPrice = 700, unitCost = 450m } } });
        var (small, big) = (honey.GetProperty("sizes")[0].Id(), honey.GetProperty("sizes")[1].Id());
        var jar = ghee.GetProperty("sizes")[0].Id();
        Assert.Equal(new[] { (small, 180m), (jar, 450m) }.Order(), (await EveryCostAsync(brand.Client)).Order());

        // The newest one, typed or delivered, as on the product's own page.
        await ReceiveAtAsync(brand, small, 175m);
        await ReceiveAtAsync(brand, big, 340m);
        Assert.Equal(new[] { (small, 175m), (big, 340m), (jar, 450m) }.Order(), (await EveryCostAsync(brand.Client)).Order());

        // Another brand's never come along, and a product that's gone doesn't either.
        var other = await factory.CreateBrandAsync("page-costs-other");
        Assert.Empty(await EveryCostAsync(other.Client));
        await brand.Client.SendExpectingAsync(HttpMethod.Delete, $"{Path}/{ghee.Id()}", null, HttpStatusCode.OK);
        Assert.Equal(new[] { (small, 175m), (big, 340m) }.Order(), (await EveryCostAsync(brand.Client)).Order());
    }

    [IntegrationFact]
    public async Task SalesCountTheLast30DaysWithoutCancelledOrUnpaidOrders()
    {
        var shop = await factory.ShopAsync("page-sales");
        var brand = shop.Brand;
        var product = await AddAsync(brand, Honey(Size("250 g", 299), Size("500 g", 549), Size("1 kg", 999)));
        var sizes = product.GetProperty("sizes").EnumerateArray().Select(s => s.Id()).ToList();
        var none = await SalesOfAsync(brand.Client, product.Id());
        Assert.Equal((0, 0m, 0), (none.GetProperty("units").GetInt32(), none.GetProperty("amount").GetDecimal(), none.GetProperty("sizes").GetArrayLength()));
        Assert.Equal(Today.AddDays(-29).ToString("yyyy-MM-dd"), none.Text("from"));
        Assert.Equal(Today.ToString("yyyy-MM-dd"), none.Text("to"));

        var customer = await brand.CreateCustomerAsync();
        await OrderAsync(brand, customer, (sizes[0], 8), (sizes[1], 1));
        var delivered = await OrderAsync(brand, customer, (sizes[1], 3), (shop.ProductId, 5));
        await DateAsync(delivered, -29);
        await IntegrationDatabase.ExecuteAsync("update public.sales_orders set status = 'delivered' where id = @id", ("id", delivered.Id()));
        var old = await OrderAsync(brand, customer, (sizes[0], 50));
        await DateAsync(old, -30);
        var cancelled = await OrderAsync(brand, customer, (sizes[2], 70));
        await brand.Client.PostExpectingAsync($"/api/v1/orders/{cancelled.Id()}/cancel", new { }, HttpStatusCode.OK);

        var sales = await SalesOfAsync(brand.Client, product.Id());
        Assert.Equal(12, sales.GetProperty("units").GetInt32());
        Assert.Equal(8 * 299m + 4 * 549m, sales.GetProperty("amount").GetDecimal());
        Assert.Equal("INR", sales.Text("currency"));
        Assert.Equal([(sizes[0], 8, 2392m), (sizes[1], 4, 2196m)], sales.GetProperty("sizes").EnumerateArray()
            .Select(s => (s.Id(), s.GetProperty("units").GetInt32(), s.GetProperty("amount").GetDecimal())));

        // An online order counts once it's paid.
        var sold = await IntegrationDatabase.ScalarAsync<Guid>("select group_id from public.products where id = @id", shop.ProductId);
        var who = await factory.ShopperAsync();
        var order = await who.Client.PostExpectingAsync(
            "/api/v1/app/checkout", Checkout(shop, who, 2, "online", Guid.NewGuid()), HttpStatusCode.Created);
        Assert.Equal(5, (await SalesOfAsync(brand.Client, sold)).GetProperty("units").GetInt32());
        await factory.PayAsync(who, order.GetProperty("orderId").GetGuid(), order.GetProperty("payment").Text("razorpayOrderId"));
        Assert.Equal(7, (await SalesOfAsync(brand.Client, sold)).GetProperty("units").GetInt32());

        // Only for people who can see reports, and only their own locations and brand.
        using var editor = await factory.MemberAsync(brand, "catalog", "edit");
        await editor.SendExpectingAsync(HttpMethod.Get, $"{Path}/{product.Id()}/sales", null, HttpStatusCode.Forbidden);
        var other = await factory.CreateBrandAsync("page-sales-other");
        await other.Client.SendExpectingAsync(HttpMethod.Get, $"{Path}/{product.Id()}/sales", null, HttpStatusCode.NotFound);

        static Task<JsonElement> SalesOfAsync(HttpClient client, Guid id) => client.GetExpectingOkAsync($"{Path}/{id}/sales");
        static Task DateAsync(JsonElement placed, int days) => IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set order_date = @day where id = @id", ("day", Today.AddDays(days)), ("id", placed.Id()));
    }

    [IntegrationFact]
    public async Task TheArrowsFollowTheListItsFiltersAndItsOrder()
    {
        var brand = await factory.CreateBrandAsync("page-arrows");
        var other = await factory.CreateBrandAsync("page-arrows-other");
        await AddAsync(other, new { name = "Not ours", sizes = new[] { new { unitPrice = 1 } } });
        var ids = new Dictionary<string, Guid>();
        foreach (var name in new[] { "Almond oil", "Ghee", "Jaggery", "Millet" })
        {
            ids[name] = (await AddAsync(brand, new
            {
                name,
                sizes = new[] { new { unitPrice = 100 } },
                images = name == "Jaggery" ? new[] { new { publicUrl = "https://cdn.example/a.jpg", storagePath = "photos/a.jpg" } } : [],
            })).Id();
        }

        // The panel's list is newest first.
        await AssertBesideAsync("Millet", "sort=newest", null, "Jaggery", 1, 4);
        await AssertBesideAsync("Ghee", "sort=newest", "Jaggery", "Almond oil", 3, 4);
        await AssertBesideAsync("Almond oil", "sort=newest", "Ghee", null, 4, 4);
        await AssertBesideAsync("Almond oil", "", null, "Ghee", 1, 4);

        // Without a photo: Jaggery is skipped, and from Jaggery itself the arrows still go on from its place.
        await AssertBesideAsync("Millet", "sort=newest&needsPhoto=true", null, "Ghee", 1, 3);
        await AssertBesideAsync("Jaggery", "sort=newest&needsPhoto=true", "Millet", "Ghee", null, 3);
        await AssertBesideAsync("Ghee", "sort=newest&search=ghee", null, null, 1, 1);

        // The same order as the list, whatever the filter.
        foreach (var query in new[] { "sort=newest", "sort=newest&needsPhoto=true", "search=e", "status=on_sale" })
        {
            var listed = (await brand.Client.GetExpectingOkAsync($"{Path}?{query}")).GetProperty("items").EnumerateArray().Select(p => p.Id()).ToList();
            for (var i = 0; i < listed.Count; i++)
            {
                var beside = await brand.Client.GetExpectingOkAsync($"{Path}/{listed[i]}/neighbours?{query}");
                Assert.Equal((i + 1, listed.Count), (beside.GetProperty("position").GetInt32(), beside.GetProperty("total").GetInt32()));
                Assert.Equal(i + 1 < listed.Count ? listed[i + 1] : null, beside.GetProperty("next") is { ValueKind: JsonValueKind.Object } next ? next.Id() : (Guid?)null);
            }
        }

        await brand.Client.SendExpectingAsync(HttpMethod.Get, $"{Path}/{ids["Ghee"]}/neighbours?status=wrong", null, HttpStatusCode.BadRequest);
        await other.Client.SendExpectingAsync(HttpMethod.Get, $"{Path}/{ids["Ghee"]}/neighbours", null, HttpStatusCode.NotFound);

        async Task AssertBesideAsync(string name, string query, string? previous, string? next, int? position, int total)
        {
            var beside = await brand.Client.GetExpectingOkAsync($"{Path}/{ids[name]}/neighbours?{query}");
            string? Name(string side) => beside.GetProperty(side) is { ValueKind: JsonValueKind.Object } found ? found.Text("name") : null;
            Assert.Equal((previous, next), (Name("previous"), Name("next")));
            Assert.Equal(position, beside.GetProperty("position") is { ValueKind: JsonValueKind.Number } at ? at.GetInt32() : (int?)null);
            Assert.Equal(total, beside.GetProperty("total").GetInt32());
        }
    }
}
