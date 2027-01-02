using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;

namespace MicroFarmManager.IntegrationTests;

/// <summary>Ordering more: what to order and from whom, what's on its way, and what came.</summary>
[Collection(ApiCollection.Name)]
public sealed class StockRestockTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task TheListSaysHowManyAndRemembersWhereItComesFrom()
    {
        var brand = await factory.CreateBrandAsync("restock-list");
        var customer = await brand.CreateCustomerAsync();
        var oil = await SizeAsync(brand, "Groundnut oil", null);
        var pickle = await SizeAsync(brand, "Mango pickle", null);
        var ragi = await SizeAsync(brand, "Ragi flour", null);
        var honey = await SizeAsync(brand, "Honey", null);
        await SellAsync(brand, customer, oil, left: 18, sold: 240, supplier: "Sri Lakshmi Oils");
        await SellAsync(brand, customer, pickle, left: 0, sold: 30);
        await ReceiveAsync(brand, ragi, 3);
        await ReceiveAsync(brand, honey, 400);

        // Sold out first. One that never sold has no number, because there's nothing to go on.
        var items = await RestockAsync(brand);
        Assert.Equal([(pickle, 30), (oil, 222), (ragi, null)], items.Select(Suggested));
        Assert.Equal("Sri Lakshmi Oils", items[1].GetProperty("supplier").Text("name"));
        Assert.Equal(2, items[1].GetProperty("daysLeft").GetInt32());
        Assert.Equal(JsonValueKind.Null, items[0].GetProperty("supplier").ValueKind);

        // Said once, and remembered.
        await SourceAsync(brand, new { productIds = new[] { pickle }, madeHere = true });
        await SourceAsync(brand, new { productIds = new[] { ragi }, supplierName = " Ravi Traders " });
        items = await RestockAsync(brand);
        Assert.True(items[0].GetProperty("madeHere").GetBoolean());
        var ravi = items[2].GetProperty("supplier");
        Assert.Equal(("Ravi Traders", JsonValueKind.Null), (ravi.Text("name"), ravi.GetProperty("phone").ValueKind));
        await PhoneAsync(brand, ravi.Id(), "+919876543210", HttpStatusCode.NoContent);
        Assert.Equal("+919876543210", (await RestockAsync(brand))[2].GetProperty("supplier").Text("phone"));
        await PhoneAsync(brand, ravi.Id(), "ask Ravi", HttpStatusCode.BadRequest);
        var pages = new[] { await PageAsync(brand, pickle), await PageAsync(brand, ragi), await PageAsync(brand, honey) };
        Assert.Equal([true, false, false], pages.Select(p => p.GetProperty("madeHere").GetBoolean()));
        Assert.Equal("Ravi Traders", pages[1].GetProperty("supplier").Text("name"));
        Assert.Equal(JsonValueKind.Null, pages[2].GetProperty("supplier").ValueKind);
        foreach (var wrong in new object[]
        {
            new { productIds = new[] { ragi } },
            new { productIds = new[] { ragi }, supplierName = "Ravi Traders", madeHere = true },
            new { productIds = Array.Empty<Guid>(), madeHere = true },
            new { productIds = new[] { ragi }, supplierId = Guid.NewGuid() },
        })
        {
            await SourceAsync(brand, wrong, HttpStatusCode.BadRequest);
        }

        // Anything else can be added by hand, also when there's plenty.
        items = await RestockAsync(brand, honey, oil);
        Assert.Equal([(pickle, 30), (oil, 222), (ragi, null), (honey, null)], items.Select(Suggested));
    }

    [IntegrationFact]
    public async Task WhatIsOrderedShowsAsComingAndNobodyOrdersItTwice()
    {
        var brand = await factory.CreateBrandAsync("restock-coming");
        var customer = await brand.CreateCustomerAsync();
        var oil = await SizeAsync(brand, "Groundnut oil", null);
        var pickle = await SizeAsync(brand, "Mango pickle", null);
        await SellAsync(brand, customer, oil, left: 18, sold: 240, supplier: "Sri Lakshmi Oils");
        await SellAsync(brand, customer, pickle, left: 2, sold: 30);
        var supplier = (await RestockAsync(brand)).Single(i => i.GetProperty("productId").GetGuid() == oil).GetProperty("supplier").Id();

        await PlaceAsync(brand, new { kind = "buy", supplierId = supplier, lines = new[] { new { productId = oil, units = 250 } } });
        var made = await PlaceAsync(brand, new { kind = "make", lines = new[] { new { productId = pickle, units = 20 } } });
        var list = await brand.Client.GetExpectingOkAsync("/api/v1/stock?show=low");
        Assert.Equal(2, list.GetProperty("openOrders").GetInt32());
        var sizes = list.GetProperty("items").EnumerateArray().SelectMany(p => p.GetProperty("sizes").EnumerateArray()).ToList();
        Assert.Equal(
            [(pickle, 0, 20), (oil, 250, 0)],
            sizes.Select(s => (s.GetProperty("productId").GetGuid(), s.GetProperty("coming").GetInt32(), s.GetProperty("beingMade").GetInt32())));

        // Enough oil is coming. Too little pickle is being made, so it stays for the rest.
        var left = Assert.Single(await RestockAsync(brand));
        Assert.Equal((pickle, 8), Suggested(left));
        Assert.Equal(20, left.GetProperty("beingMade").GetInt32());

        // Someone else had the page open from before.
        var late = await brand.Client.PostExpectingAsync("/api/v1/stock/restock-orders",
            new { kind = "buy", supplierId = supplier, lines = new[] { new { productId = oil, units = 250 } } }, HttpStatusCode.Conflict);
        Assert.Equal("restock_moved", late.Text("code"));
        var orders = await OrdersAsync(brand);
        Assert.Equal(["buy", "make"], orders.Select(o => o.Text("kind")));
        Assert.Equal("Sri Lakshmi Oils", orders[0].GetProperty("supplier").Text("name"));
        Assert.Equal((250, 0), Line(orders[0], oil));

        // Ordered by mistake.
        await StopAsync(brand, made, HttpStatusCode.NoContent);
        Assert.Equal((pickle, 28), Suggested(Assert.Single(await RestockAsync(brand))));
        Assert.Single(await OrdersAsync(brand));
        foreach (var wrong in new object[]
        {
            new { kind = "buy", lines = new[] { new { productId = oil, units = 5, coming = 250 } } },
            new { kind = "borrow", lines = new[] { new { productId = oil, units = 5, coming = 250 } } },
            new { kind = "make", lines = new[] { new { productId = oil, units = 0, coming = 250 } } },
            new { kind = "make", lines = Array.Empty<object>() },
            new { kind = "buy", supplierId = Guid.NewGuid(), lines = new[] { new { productId = oil, units = 5, coming = 250 } } },
        })
        {
            await brand.Client.PostExpectingAsync("/api/v1/stock/restock-orders", wrong, HttpStatusCode.BadRequest);
        }
    }

    [IntegrationFact]
    public async Task PartOfAnOrderComesThenTheRestAndUndoOpensItAgain()
    {
        var brand = await factory.CreateBrandAsync("restock-came");
        var oil = await SizeAsync(brand, "Groundnut oil", null);
        var ghee = await SizeAsync(brand, "Ghee", null);
        await SourceAsync(brand, new { productIds = new[] { oil, ghee }, supplierName = "Sri Lakshmi Oils" });
        var supplier = (await RestockAsync(brand, oil))[0].GetProperty("supplier").Id();
        var order = await PlaceAsync(brand, new
        {
            kind = "buy", supplierId = supplier, lines = new[] { new { productId = oil, units = 40 }, new { productId = ghee, units = 10 } },
        });

        await CameAsync(brand, order, keepWaiting: true, supplier, (oil, 25));
        var open = Assert.Single(await OrdersAsync(brand));
        Assert.Equal((40, 25), Line(open, oil));
        Assert.Equal((10, 0), Line(open, ghee));
        await AssertNumbersAsync(brand, oil, 25, 0, 25);

        // The rest never comes.
        var last = await CameAsync(brand, order, keepWaiting: false, supplier, (oil, 5), (ghee, 10));
        Assert.Empty(await OrdersAsync(brand));
        var again = await brand.Client.PostExpectingAsync("/api/v1/stock/received",
            new { restockOrderId = order, lines = new[] { new { productId = oil, units = 10 } } }, HttpStatusCode.Conflict);
        Assert.Equal("restock_ended", again.Text("code"));
        await AssertNumbersAsync(brand, oil, 30, 0, 30);

        await brand.Client.PostExpectingAsync($"/api/v1/stock/changes/{last}/undo", new { }, HttpStatusCode.NoContent);
        Assert.Equal((40, 25), Line(Assert.Single(await OrdersAsync(brand)), oil));

        // Everything, and one more than was asked for.
        await CameAsync(brand, order, keepWaiting: true, supplier, (oil, 16), (ghee, 10));
        Assert.Empty(await OrdersAsync(brand));
        var size = (await brand.Client.GetExpectingOkAsync($"/api/v1/stock/sizes/{oil}")).GetProperty("size");
        Assert.Equal(0, size.GetProperty("coming").GetInt32());
        AssertNumbers(size, 41, 0, 41);
    }

    [IntegrationFact]
    public async Task BrandsAreApartAndOnlyPeopleWhoAddStockCanOrder()
    {
        var brand = await factory.CreateBrandAsync("restock-mine");
        var other = await factory.CreateBrandAsync("restock-theirs");
        var oil = await SizeAsync(brand, "Groundnut oil", null);
        await SourceAsync(brand, new { productIds = new[] { oil }, supplierName = "Sri Lakshmi Oils" });
        var supplier = (await RestockAsync(brand, oil))[0].GetProperty("supplier").Id();
        var order = await PlaceAsync(brand, new { kind = "buy", supplierId = supplier, lines = new[] { new { productId = oil, units = 40 } } });

        Assert.Empty(await OrdersAsync(other));
        Assert.Empty(await RestockAsync(other, oil));
        await StopAsync(other, order, HttpStatusCode.NotFound);
        await PhoneAsync(other, supplier, "+919876543210", HttpStatusCode.NotFound);
        await SourceAsync(other, new { productIds = new[] { oil }, madeHere = true }, HttpStatusCode.NotFound);
        var theirs = await SizeAsync(other, "Theirs", null);
        await SourceAsync(other, new { productIds = new[] { theirs }, supplierId = supplier }, HttpStatusCode.BadRequest);
        await other.Client.PostExpectingAsync("/api/v1/stock/received",
            new { restockOrderId = order, lines = new[] { new { productId = theirs, units = 40 } } }, HttpStatusCode.BadRequest);
        await other.Client.PostExpectingAsync("/api/v1/stock/restock-orders",
            new { kind = "buy", supplierId = supplier, lines = new[] { new { productId = theirs, units = 4 } } }, HttpStatusCode.BadRequest);
        Assert.Single(await OrdersAsync(brand));

        var looks = await factory.MemberAsync(brand, "inventory", "view");
        Assert.Equal(1, (await looks.GetExpectingOkAsync("/api/v1/stock")).GetProperty("openOrders").GetInt32());
        await looks.SendExpectingAsync(HttpMethod.Get, "/api/v1/stock/restock", null, HttpStatusCode.Forbidden);
        await looks.SendExpectingAsync(HttpMethod.Get, "/api/v1/stock/restock-orders", null, HttpStatusCode.Forbidden);
        await looks.PostExpectingAsync($"/api/v1/stock/restock-orders/{order}/stop", new { }, HttpStatusCode.Forbidden);
    }

    // Helpers ------------------------------------------------------------------------------

    private static async Task SellAsync(TestFarm brand, Guid customer, Guid size, int left, int sold, string? supplier = null)
    {
        await brand.Client.PostExpectingAsync("/api/v1/stock/received",
            new { lines = new[] { new { productId = size, units = left + sold } }, supplierName = supplier }, HttpStatusCode.OK);
        var order = await OrderAsync(brand, customer, (size, sold));
        await IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set order_date = @day where id = @id", ("day", Today.AddDays(-29)), ("id", order.Id()));
    }

    private static async Task<List<JsonElement>> RestockAsync(TestFarm brand, params Guid[] also) =>
        [.. (await brand.Client.GetExpectingOkAsync($"/api/v1/stock/restock?{string.Join("&", also.Select(id => $"also={id}"))}")).EnumerateArray()];

    private static Task<JsonElement> PageAsync(TestFarm brand, Guid size) => brand.Client.GetExpectingOkAsync($"/api/v1/stock/sizes/{size}");

    private static async Task<List<JsonElement>> OrdersAsync(TestFarm brand) =>
        [.. (await brand.Client.GetExpectingOkAsync("/api/v1/stock/restock-orders")).EnumerateArray()];

    private static (Guid, int?) Suggested(JsonElement item) => (
        item.GetProperty("productId").GetGuid(),
        item.GetProperty("suggested") is { ValueKind: JsonValueKind.Number } units ? units.GetInt32() : null);

    private static (int Units, int Received) Line(JsonElement order, Guid size)
    {
        var line = order.GetProperty("lines").EnumerateArray().Single(l => l.GetProperty("productId").GetGuid() == size);
        return (line.GetProperty("units").GetInt32(), line.GetProperty("received").GetInt32());
    }

    private static async Task<Guid> PlaceAsync(TestFarm brand, object order) =>
        (await brand.Client.PostExpectingAsync("/api/v1/stock/restock-orders", order, HttpStatusCode.OK)).GetProperty("orderId").GetGuid();

    private static async Task<Guid> CameAsync(TestFarm brand, Guid order, bool keepWaiting, Guid supplier, params (Guid Size, int Units)[] lines) =>
        (await brand.Client.PostExpectingAsync("/api/v1/stock/received",
            new { restockOrderId = order, keepWaiting, supplierId = supplier, lines = lines.Select(l => new { productId = l.Size, units = l.Units }) },
            HttpStatusCode.OK)).GetProperty("changeId").GetGuid();

    private static Task<JsonElement> StopAsync(TestFarm brand, Guid order, HttpStatusCode expected) =>
        brand.Client.PostExpectingAsync($"/api/v1/stock/restock-orders/{order}/stop", new { }, expected);

    private static Task<JsonElement> SourceAsync(TestFarm brand, object body, HttpStatusCode expected = HttpStatusCode.NoContent) =>
        brand.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/stock/sources", body, expected);

    private static Task<JsonElement> PhoneAsync(TestFarm brand, Guid supplier, string phone, HttpStatusCode expected) =>
        brand.Client.SendExpectingAsync(HttpMethod.Put, $"/api/v1/stock/suppliers/{supplier}/phone", new { phone }, expected);
}
