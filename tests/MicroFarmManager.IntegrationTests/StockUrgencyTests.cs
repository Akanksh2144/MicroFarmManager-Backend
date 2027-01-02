using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;

namespace MicroFarmManager.IntegrationTests;

/// <summary>What's low, by number or by how fast it sells, and which size comes first on each list.</summary>
[Collection(ApiCollection.Name)]
public sealed class StockUrgencyTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task LowLooksAtHowFastItSellsAndTheBellAgrees()
    {
        var brand = await factory.CreateBrandAsync("urgent-low");
        var customer = await brand.CreateCustomerAsync();
        var fast = await SoldAsync(brand, customer, "Groundnut oil", left: 18, sold: 60);
        var slow = await SoldAsync(brand, customer, "Rose water", left: 18, sold: 30);
        var barely = await SoldAsync(brand, customer, "Saffron", left: 18, sold: 4);
        var launched = await SoldAsync(brand, customer, "New chutney", left: 18, sold: 60, firstSale: 12);
        var cancelled = await SoldAsync(brand, customer, "Cashew", left: 60, sold: 5);
        var few = await SoldAsync(brand, customer, "Ragi flour", left: 3, sold: 0);
        var order = await OrderAsync(brand, customer, (cancelled, 50));
        await brand.Client.PostExpectingAsync($"/api/v1/orders/{order.Id()}/cancel", new { }, HttpStatusCode.OK);

        // 18 left at 2 a day is 9 days, just outside the brand's week.
        var list = await ListAsync(brand, "low");
        Assert.Equal(7, list.GetProperty("lowStockDays").GetInt32());
        Assert.Equal([(few, null)], Rows(list));
        await WarnAsync(brand, 5, 9);
        Assert.Equal([(fast, 9), (few, null)], Rows(await ListAsync(brand, "low")));
        Assert.Equal(2, (await ListAsync(brand, "low")).GetProperty("counts").GetProperty("low").GetInt32());
        Assert.Equal(
            ["Groundnut oil has 18 left to sell, about 9 days", "Ragi flour has 3 left to sell"],
            (await ScanAsync(brand)).Select(a => a.Text("message")).Order());

        // The number still counts for a size that won't run out soon, and nothing else says how long it lasts.
        var size = (await brand.Client.GetExpectingOkAsync($"/api/v1/stock/sizes/{slow}")).GetProperty("size");
        Assert.False(size.GetProperty("isLow").GetBoolean());
        Assert.Equal(9, (await brand.Client.GetExpectingOkAsync($"/api/v1/stock/sizes/{slow}")).GetProperty("brandLowStockDays").GetInt32());
        Assert.Equal(JsonValueKind.Null, size.GetProperty("daysLeft").ValueKind);
        await SizeWarnAsync(brand, slow, 20);
        Assert.Equal([(fast, 9), (slow, null), (few, null)], Rows(await ListAsync(brand, "low")));

        // Its own 0 is no warning at all, and the days can be off while the number is on.
        await SizeWarnAsync(brand, slow, null);
        await SizeWarnAsync(brand, fast, 0);
        Assert.Equal([(few, null)], Rows(await ListAsync(brand, "low")));
        await SizeWarnAsync(brand, fast, null);
        await WarnAsync(brand, 5, 0);
        Assert.Equal([(few, null)], Rows(await ListAsync(brand, "low")));
        Assert.Empty(await ScanAsync(brand));

        // Only the number off: what runs out soon still shows, and what sold out is still in the bell.
        await WarnAsync(brand, 0, 9);
        Assert.Equal([(fast, 9)], Rows(await ListAsync(brand, "low")));
        Assert.Equal("Groundnut oil has 18 left to sell, about 9 days", Assert.Single(await ScanAsync(brand)).Text("message"));
        await OrderAsync(brand, customer, (few, 3));
        Assert.Equal("Ragi flour is sold out", Assert.Single(await ScanAsync(brand)).Text("message"));
        await WarnAsync(brand, 0, 0);
        Assert.Empty(Rows(await ListAsync(brand, "low")));
        Assert.Empty(await ScanAsync(brand));

        // A page that doesn't know about the days leaves them alone.
        await WarnAsync(brand, 5, 9);
        await brand.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/stock/warning", new { lowStockAt = 6 }, HttpStatusCode.NoContent);
        list = await ListAsync(brand, "all");
        Assert.Equal((6, 9), (list.GetProperty("lowStockAt").GetInt32(), list.GetProperty("lowStockDays").GetInt32()));
        foreach (var days in new[] { -1, 366 })
        {
            await brand.Client.SendExpectingAsync(
                HttpMethod.Put, "/api/v1/stock/warning", new { lowStockAt = 5, lowStockDays = days }, HttpStatusCode.BadRequest);
        }

        Assert.DoesNotContain(barely, Rows(await ListAsync(brand, "low")).Select(r => r.Size));
        Assert.DoesNotContain(launched, Rows(await ListAsync(brand, "low")).Select(r => r.Size));
    }

    [IntegrationFact]
    public async Task EachListStartsWithTheMostUrgentAndKeepsThatOrderAcrossPages()
    {
        var brand = await factory.CreateBrandAsync("urgent-order");
        var customer = await brand.CreateCustomerAsync();
        var soon = await SoldAsync(brand, customer, "Zinger tea", left: 2, sold: 60);
        var later = await SoldAsync(brand, customer, "Apple jam", left: 10, sold: 60);
        var middle = await SoldAsync(brand, customer, "Mango jam", left: 6, sold: 60);
        var unknown = await SoldAsync(brand, customer, "Basil salt", left: 1, sold: 0);

        var first = await ListAsync(brand, "low", "&pageSize=2");
        var second = await ListAsync(brand, "low", "&pageSize=2&page=2");
        Assert.Equal(4, first.GetProperty("total").GetInt32());
        Assert.Equal([(soon, 1), (middle, 3)], Rows(first));
        Assert.Equal([(later, 5), (unknown, null)], Rows(second));
        Assert.Equal([(middle, 3), (later, 5)], Rows(await ListAsync(brand, "low", "&search=jam")));
        Assert.Equal([later, unknown, middle, soon], Rows(await ListAsync(brand, "all")).Select(r => r.Size));

        // Sold out: what sold most in 30 days first. One that never sold is last.
        await CountAsync(brand, (soon, 0), (later, 0), (unknown, 0));
        var most = await OrderAsync(brand, customer, (later, 5));
        Assert.Equal([later, soon, unknown], Rows(await ListAsync(brand, "sold_out")).Select(r => r.Size));
        await brand.Client.PostExpectingAsync($"/api/v1/orders/{most.Id()}/cancel", new { }, HttpStatusCode.OK);

        // Expiring: what has expired, then the earliest date.
        var (a, b, c) = (await SizeAsync(brand, "A", null), await SizeAsync(brand, "B", null), await SizeAsync(brand, "C", null));
        await ReceiveAsync(brand, a, 90, Today.AddDays(30));
        await ReceiveAsync(brand, b, 90, Today.AddDays(4));
        await ReceiveAsync(brand, c, 90, Today.AddDays(9));
        Assert.Equal([b, c, a], Rows(await ListAsync(brand, "expiring")).Select(r => r.Size));
        Assert.Equal([a], Rows(await ListAsync(brand, "expiring", "&pageSize=2&page=2")).Select(r => r.Size));
    }

    [IntegrationFact]
    public async Task SizesOfOneProductGoWhereTheyBelongAndAToZKeepsThemTogether()
    {
        var brand = await factory.CreateBrandAsync("urgent-sizes");
        var customer = await brand.CreateCustomerAsync();
        var oil = await brand.Client.PostExpectingAsync("/api/v1/product-groups", new
        {
            name = "Almond oil",
            optionNames = new[] { "Pack size" },
            sizes = new object[]
            {
                new { options = new[] { "100 ml" }, unitPrice = 250, netAmount = 100, netUnit = "ml" },
                new { options = new[] { "200 ml" }, unitPrice = 450, netAmount = 200, netUnit = "ml" },
            },
        }, HttpStatusCode.Created);
        var (small, big) = (oil.GetProperty("sizes")[0].Id(), oil.GetProperty("sizes")[1].Id());
        await SellAsync(brand, customer, small, left: 12, sold: 60);
        await SellAsync(brand, customer, big, left: 2, sold: 60);
        var honey = await SoldAsync(brand, customer, "Honey", left: 8, sold: 60);

        var low = await ListAsync(brand, "low");
        Assert.Equal([(big, 1), (honey, 4), (small, 6)], Rows(low));
        Assert.Equal(3, low.GetProperty("total").GetInt32());
        var all = await ListAsync(brand, "all", "&pageSize=1");
        Assert.Equal([small, big], Rows(all).Select(r => r.Size));
        Assert.Equal(2, all.GetProperty("total").GetInt32());

        // A category shows its products only. The numbers on top stay the whole brand's.
        var (oils, empty) = (await CategoryAsync(brand, "Oils", oil.Id()), await CategoryAsync(brand, "Snacks"));
        Assert.Equal([(big, 1), (small, 6)], Rows(await ListAsync(brand, "low", $"&categoryId={oils}")));
        var inOils = await ListAsync(brand, "all", $"&categoryId={oils}");
        Assert.Equal(oils, Assert.Single(inOils.GetProperty("items")[0].GetProperty("categoryIds").EnumerateArray()).GetGuid());
        // One with nothing in it isn't worth choosing.
        Assert.Equal("Oils", Assert.Single(inOils.GetProperty("categories").EnumerateArray()).Text("name"));
        Assert.Equal((1, 3), (inOils.GetProperty("total").GetInt32(), inOils.GetProperty("counts").GetProperty("all").GetInt32()));
        var none = await ListAsync(brand, "low", $"&categoryId={empty}");
        Assert.Empty(Rows(none));
        Assert.Equal((0, 3), (none.GetProperty("total").GetInt32(), none.GetProperty("counts").GetProperty("low").GetInt32()));

        var other = await factory.CreateBrandAsync("urgent-other");
        await SizeAsync(other, "Theirs", null);
        var theirs = await ListAsync(other, "all", $"&categoryId={oils}");
        Assert.Empty(Rows(theirs));
        Assert.Empty(theirs.GetProperty("categories").EnumerateArray());
    }

    // Helpers ------------------------------------------------------------------------------

    private static async Task<Guid> SoldAsync(TestFarm brand, Guid customer, string name, int left, int sold, int firstSale = 29)
    {
        var size = await SizeAsync(brand, name, null);
        await SellAsync(brand, customer, size, left, sold, firstSale);
        return size;
    }

    /// <summary>What it has left to sell, after selling the rest on one day.</summary>
    private static async Task SellAsync(TestFarm brand, Guid customer, Guid size, int left, int sold, int daysAgo = 29)
    {
        await ReceiveAsync(brand, size, left + sold);
        if (sold > 0)
        {
            var order = await OrderAsync(brand, customer, (size, sold));
            await IntegrationDatabase.ExecuteAsync(
                "update public.sales_orders set order_date = @day where id = @id", ("day", Today.AddDays(-daysAgo)), ("id", order.Id()));
        }
    }

    private static async Task CountAsync(TestFarm brand, params (Guid Size, int ToSell)[] sizes)
    {
        foreach (var (size, toSell) in sizes)
        {
            var now = (await brand.Client.GetExpectingOkAsync($"/api/v1/stock/sizes/{size}")).GetProperty("size");
            await brand.Client.PostExpectingAsync($"/api/v1/stock/sizes/{size}/change",
                new { kind = "damaged", units = toSell - now.GetProperty("toSell").GetInt32() }, HttpStatusCode.OK);
        }
    }

    private static Task<Guid> CategoryAsync(TestFarm brand, string name, params Guid[] products) =>
        IntegrationDatabase.ScalarAsync<Guid>("""
            with made as (
                insert into public.storefront_categories (organization_id, name, sort_order, publish_shiso)
                select @org, @name, 1 + count(*), true from public.storefront_categories where organization_id = @org returning id),
            linked as (
                insert into public.product_group_categories (organization_id, category_id, group_id, sort_order)
                select @org, made.id, p, 1 from made cross join unnest(@products::uuid[]) p)
            select id from made
            """, ("org", brand.OrganizationId), ("name", name), ("products", products));

    private static Task<JsonElement> ListAsync(TestFarm brand, string show, string more = "") =>
        brand.Client.GetExpectingOkAsync($"/api/v1/stock?show={show}{more}");

    private static List<(Guid Size, int? Days)> Rows(JsonElement list) =>
        [.. list.GetProperty("items").EnumerateArray().SelectMany(p => p.GetProperty("sizes").EnumerateArray()).Select(s => (
            s.GetProperty("productId").GetGuid(),
            s.GetProperty("daysLeft") is { ValueKind: JsonValueKind.Number } days ? days.GetInt32() : (int?)null))];

    private static Task<JsonElement> WarnAsync(TestFarm brand, int number, int days) => brand.Client.SendExpectingAsync(
        HttpMethod.Put, "/api/v1/stock/warning", new { lowStockAt = number, lowStockDays = days }, HttpStatusCode.NoContent);

    private static Task<JsonElement> SizeWarnAsync(TestFarm brand, Guid size, int? number) => brand.Client.SendExpectingAsync(
        HttpMethod.Put, $"/api/v1/stock/sizes/{size}/warning", new { lowStockAt = number }, HttpStatusCode.NoContent);

    private static async Task<List<JsonElement>> ScanAsync(TestFarm brand) =>
        (await brand.Client.PostExpectingAsync("/api/v1/notifications/scan", new { }, HttpStatusCode.OK))
            .GetProperty("alerts").EnumerateArray().Where(a => a.Text("alertType") == "low_stock").ToList();
}
