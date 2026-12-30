using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

/// <summary>
/// Stock for a brand that doesn't grow what it sells: from adding it, through an order, to it leaving.
/// The database repo tests the counting itself; these check that every road through the API follows it.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class StockTests(ApiFactory factory)
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5.5));

    [IntegrationFact]
    public async Task AddingStockStartsTheCountAndUndoTakesItBack()
    {
        var brand = await factory.CreateBrandAsync("stock-add");
        var (honey, jam) = (await SizeAsync(brand, "Forest honey", "500 g"), await SizeAsync(brand, "Mango jam", "250 g"));

        var before = await brand.Client.GetExpectingOkAsync("/api/v1/stock");
        Assert.Equal(2, before.GetProperty("counts").GetProperty("notCounted").GetInt32());
        Assert.False(Size(before, honey).GetProperty("countsStock").GetBoolean());

        var received = await brand.Client.PostExpectingAsync("/api/v1/stock/received", new
        {
            supplierName = "Coorg Hives",
            billNumber = "B-77",
            lines = new object[]
            {
                new { productId = honey, units = 12, unitCost = 210.50m, bestBy = Today.AddDays(200) },
                new { productId = honey, units = 8, bestBy = Today.AddDays(20) },
                new { productId = jam, units = 3 },
            },
        }, HttpStatusCode.OK);
        Assert.Equal(23, received.GetProperty("units").GetInt32());
        Assert.Equal(2, received.GetProperty("sizes").GetInt32());

        var list = await brand.Client.GetExpectingOkAsync("/api/v1/stock");
        AssertNumbers(Size(list, honey), inHand: 20, forOrders: 0, toSell: 20);
        Assert.True(Size(list, honey).GetProperty("isExpiring").GetBoolean());
        Assert.True(Size(list, jam).GetProperty("isLow").GetBoolean());
        Assert.Equal(1, list.GetProperty("counts").GetProperty("low").GetInt32());
        var low = await brand.Client.GetExpectingOkAsync("/api/v1/stock?show=low&search=mango");
        Assert.Equal(jam, low.GetProperty("items")[0].GetProperty("sizes")[0].GetProperty("productId").GetGuid());
        Assert.Empty((await brand.Client.GetExpectingOkAsync("/api/v1/stock?show=low&search=honey")).GetProperty("items").EnumerateArray());

        // The earliest expiry goes first, and the page lists them that way.
        var size = await brand.Client.GetExpectingOkAsync($"/api/v1/stock/sizes/{honey}");
        var deliveries = size.GetProperty("deliveries").EnumerateArray().ToList();
        Assert.Equal([8, 12], deliveries.Select(d => d.GetProperty("inHand").GetInt32()));
        Assert.Equal("Coorg Hives", deliveries[0].Text("supplier"));
        Assert.Equal(JsonValueKind.Null, deliveries[0].GetProperty("unitCost").ValueKind);
        Assert.Equal(210.50m, deliveries[1].GetProperty("unitCost").GetDecimal());

        var suppliers = await brand.Client.GetExpectingOkAsync("/api/v1/stock/suppliers");
        Assert.Equal("Coorg Hives", Assert.Single(suppliers.EnumerateArray()).Text("name"));

        var undo = $"/api/v1/stock/changes/{received.GetProperty("changeId").GetGuid()}/undo";
        await brand.Client.PostExpectingAsync(undo, new { }, HttpStatusCode.NoContent);
        Assert.Equal("already_undone", (await brand.Client.PostExpectingAsync(undo, new { }, HttpStatusCode.Conflict)).Text("code"));
        Assert.False(Size(await brand.Client.GetExpectingOkAsync("/api/v1/stock"), honey).GetProperty("countsStock").GetBoolean());
        var history = (await brand.Client.GetExpectingOkAsync($"/api/v1/stock/sizes/{honey}/history")).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["undone", "received"], history.Select(h => h.Text("kind")));
        Assert.Equal([0, 20], history.Select(h => h.GetProperty("inHand").GetInt32()));
        Assert.True(history[1].GetProperty("undone").GetBoolean());
        Assert.False(history[1].GetProperty("canUndo").GetBoolean());
    }

    [IntegrationFact]
    public async Task AnOrderKeepsItsItemsUntilTheyLeaveAndACancelledOneGivesThemBack()
    {
        var brand = await factory.CreateBrandAsync("stock-trip");
        var honey = await SizeAsync(brand, "Forest honey", "500 g");
        var uncounted = await SizeAsync(brand, "Gift card", null);
        await ReceiveAsync(brand, honey, 20);
        var customer = await brand.CreateCustomerAsync();

        var order = await OrderAsync(brand, customer, (honey, 3), (uncounted, 2));
        Assert.Equal(0, order.GetProperty("lines")[0].GetProperty("unitsShort").GetInt32());
        Assert.True(order.GetProperty("lines")[0].GetProperty("countsStock").GetBoolean());
        await AssertNumbersAsync(brand, honey, inHand: 20, forOrders: 3, toSell: 17);
        var second = await OrderAsync(brand, customer, (honey, 5));
        await AssertNumbersAsync(brand, honey, 20, 8, 12);
        await brand.Client.PostExpectingAsync($"/api/v1/orders/{second.Id()}/cancel", new { }, HttpStatusCode.OK);
        await AssertNumbersAsync(brand, honey, 20, 3, 17);

        // One tap from new to ready: there's nothing to prepare and no packs to choose.
        await StatusAsync(brand, order.Id(), "packed");
        await AssertNumbersAsync(brand, honey, 20, 3, 17);
        await StatusAsync(brand, order.Id(), "out_for_delivery");
        await AssertNumbersAsync(brand, honey, 17, 0, 17);
        await StatusAsync(brand, order.Id(), "delivered");
        await AssertNumbersAsync(brand, honey, 17, 0, 17);
        Assert.Equal("fulfilled", (await brand.Client.GetExpectingOkAsync($"/api/v1/orders/{order.Id()}")).Text("fulfillmentStatus"));

        // Handed over at the shop, without a driver in between.
        var counter = await OrderAsync(brand, customer, (honey, 2));
        await StatusAsync(brand, counter.Id(), "packed");
        await StatusAsync(brand, counter.Id(), "delivered");
        await AssertNumbersAsync(brand, honey, 15, 0, 15);

        var history = (await brand.Client.GetExpectingOkAsync($"/api/v1/stock/sizes/{honey}/history")).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["sent", "sent", "received"], history.Select(h => h.Text("kind")));
        Assert.Equal([15, 17, 20], history.Select(h => h.GetProperty("inHand").GetInt32()));
        Assert.Equal(order.Text("orderNumber"), history[1].Text("orderNumber"));
        var first = await brand.Client.GetExpectingOkAsync($"/api/v1/stock/sizes/{honey}/history?limit=1");
        Assert.True(first.GetProperty("more").GetBoolean());
        var next = await brand.Client.GetExpectingOkAsync(
            $"/api/v1/stock/sizes/{honey}/history?limit=1&before={first.GetProperty("items")[0].GetProperty("entry").GetInt64()}");
        Assert.Equal(17, next.GetProperty("items")[0].GetProperty("inHand").GetInt32());
    }

    [IntegrationFact]
    public async Task AShortOrderSaysSoWaitsForStockAndCanBePackedAnyway()
    {
        var brand = await factory.CreateBrandAsync("stock-short");
        var honey = await SizeAsync(brand, "Forest honey", "500 g");
        await ReceiveAsync(brand, honey, 2);
        var customer = await brand.CreateCustomerAsync();
        var first = await OrderAsync(brand, customer, (honey, 3));
        var second = await OrderAsync(brand, customer, (honey, 4));
        Assert.Equal(1, first.GetProperty("lines")[0].GetProperty("unitsShort").GetInt32());

        var open = (await brand.Client.GetExpectingOkAsync("/api/v1/orders?view=open")).EnumerateArray().ToList();
        Assert.Equal(4, open.Single(o => o.Id() == second.Id()).GetProperty("unitsShort").GetInt32());
        var refused = await brand.Client.PostExpectingAsync(
            $"/api/v1/orders/{first.Id()}/status", new { status = "packed" }, HttpStatusCode.Conflict);
        Assert.Equal("short_of_stock", refused.Text("code"));
        Assert.Equal(1, refused.GetProperty("items")[0].GetProperty("units").GetInt32());

        // New stock goes to the one that waited longest.
        await ReceiveAsync(brand, honey, 1);
        await StatusAsync(brand, first.Id(), "packed");
        var packed = await brand.Client.PostExpectingAsync(
            $"/api/v1/orders/{second.Id()}/status", new { status = "packed", packAnyway = true }, HttpStatusCode.OK);
        Assert.Equal(0, packed.GetProperty("unitsShort").GetInt32());
        await AssertNumbersAsync(brand, honey, 7, 7, 0);
        var line = (await brand.Client.GetExpectingOkAsync($"/api/v1/stock/sizes/{honey}/history")).GetProperty("items")[0];
        Assert.Equal("found", line.Text("kind"));
        Assert.Equal(4, line.GetProperty("units").GetInt32());
        Assert.False(line.GetProperty("canUndo").GetBoolean());
    }

    [IntegrationFact]
    public async Task ACountSaysWhenSomethingSoldMeanwhileAndEveryChangeNeedsAReasonThatFits()
    {
        var brand = await factory.CreateBrandAsync("stock-count");
        var (honey, jam) = (await SizeAsync(brand, "Forest honey", "500 g"), await SizeAsync(brand, "Mango jam", "250 g"));
        await ReceiveAsync(brand, honey, 15);

        var moved = await brand.Client.PostExpectingAsync("/api/v1/stock/count", new
        {
            lines = new object[] { new { productId = honey, counted = 12, expected = 14 }, new { productId = jam, counted = 6 } },
        }, HttpStatusCode.Conflict);
        Assert.Equal("stock_moved", moved.Text("code"));
        Assert.Equal(15, Assert.Single(moved.GetProperty("items").EnumerateArray()).GetProperty("inHand").GetInt32());
        Assert.False(Size(await brand.Client.GetExpectingOkAsync("/api/v1/stock"), jam).GetProperty("countsStock").GetBoolean());

        await brand.Client.PostExpectingAsync("/api/v1/stock/count", new
        {
            lines = new object[] { new { productId = honey, counted = 12, expected = 15 }, new { productId = jam, counted = 0 } },
        }, HttpStatusCode.OK);
        await AssertNumbersAsync(brand, honey, 12, 0, 12);
        Assert.True(Size(await brand.Client.GetExpectingOkAsync("/api/v1/stock"), jam).GetProperty("isSoldOut").GetBoolean());

        var change = $"/api/v1/stock/sizes/{honey}/change";
        await brand.Client.PostExpectingAsync(change, new { kind = "damaged", units = 2 }, HttpStatusCode.BadRequest);
        await brand.Client.PostExpectingAsync(change, new { kind = "other", units = 1 }, HttpStatusCode.BadRequest);
        var tooMany = await brand.Client.PostExpectingAsync(change, new { kind = "damaged", units = -13 }, HttpStatusCode.Conflict);
        Assert.Equal("not_that_many", tooMany.Text("code"));
        var broken = await brand.Client.PostExpectingAsync(change, new { kind = "damaged", units = -2, note = "Dropped" }, HttpStatusCode.OK);
        await AssertNumbersAsync(brand, honey, 10, 0, 10);
        await brand.Client.PostExpectingAsync($"/api/v1/stock/changes/{broken.GetProperty("changeId").GetGuid()}/undo", new { }, HttpStatusCode.NoContent);
        await AssertNumbersAsync(brand, honey, 12, 0, 12);

        await brand.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/stock/warning", new { lowStockAt = 12 }, HttpStatusCode.NoContent);
        Assert.True(Size(await brand.Client.GetExpectingOkAsync("/api/v1/stock"), honey).GetProperty("isLow").GetBoolean());
        await brand.Client.SendExpectingAsync(HttpMethod.Put, $"/api/v1/stock/sizes/{honey}/warning", new { lowStockAt = 0 }, HttpStatusCode.NoContent);
        Assert.False(Size(await brand.Client.GetExpectingOkAsync("/api/v1/stock"), honey).GetProperty("isLow").GetBoolean());

        await brand.Client.PostExpectingAsync($"/api/v1/stock/sizes/{honey}/stop", new { }, HttpStatusCode.NoContent);
        Assert.False(Size(await brand.Client.GetExpectingOkAsync("/api/v1/stock"), honey).GetProperty("countsStock").GetBoolean());
        await brand.Client.PostExpectingAsync(change, new { kind = "damaged", units = -1 }, HttpStatusCode.Conflict);
    }

    [IntegrationFact]
    public async Task TwoShoppersCantBothBuyTheLastOneAndARepeatedTapFindsItsOrder()
    {
        var shop = await ShopAsync("stock-last");
        var (asha, ravi) = (await ShopperAsync(shop), await ShopperAsync(shop));
        for (var round = 0; round < 5; round++)
        {
            await ReceiveAsync(shop.Brand, shop.ProductId, 1);
            var keys = new[] { Guid.NewGuid(), Guid.NewGuid() };
            var answers = await Task.WhenAll(
                asha.Client.PostAsJsonAsync("/api/v1/app/checkout", Checkout(shop, asha, 1, "cod", keys[0])),
                ravi.Client.PostAsJsonAsync("/api/v1/app/checkout", Checkout(shop, ravi, 1, "cod", keys[1])));
            var winner = Assert.Single(answers, a => a.StatusCode == HttpStatusCode.Created);
            var loser = Assert.Single(answers, a => a.StatusCode == HttpStatusCode.Conflict);
            Assert.Contains("is sold out", await loser.Content.ReadAsStringAsync(), StringComparison.Ordinal);

            var (who, key) = winner == answers[0] ? (asha, keys[0]) : (ravi, keys[1]);
            var again = await who.Client.PostExpectingAsync("/api/v1/app/checkout", Checkout(shop, who, 1, "cod", key), HttpStatusCode.OK);
            Assert.Equal((await winner.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("orderId").GetGuid(), again.GetProperty("orderId").GetGuid());
        }

        await AssertNumbersAsync(shop.Brand, shop.ProductId, 5, 5, 0);
        Assert.True(await SoldOutInTheAppAsync(shop, asha));
        var quote = await asha.Client.PostExpectingAsync("/api/v1/app/quote", Basket(shop, asha, 1), HttpStatusCode.Conflict);
        Assert.Contains("is sold out", quote.Text("detail"), StringComparison.Ordinal);
        await ReceiveAsync(shop.Brand, shop.ProductId, 2);
        quote = await asha.Client.PostExpectingAsync("/api/v1/app/quote", Basket(shop, asha, 3), HttpStatusCode.Conflict);
        Assert.StartsWith("Only 2 of ", quote.Text("detail"), StringComparison.Ordinal);
        Assert.EndsWith(" are left.", quote.Text("detail"), StringComparison.Ordinal);
    }

    [IntegrationFact]
    public async Task AnUnpaidOrderLetsGoAfterItsTimeAndComesBackWhenTheMoneyDoes()
    {
        var shop = await ShopAsync("stock-unpaid");
        var (asha, ravi) = (await ShopperAsync(shop), await ShopperAsync(shop));
        await ReceiveAsync(shop.Brand, shop.ProductId, 2);
        var key = Guid.NewGuid();
        var placed = await asha.Client.PostExpectingAsync("/api/v1/app/checkout", Checkout(shop, asha, 2, "online", key), HttpStatusCode.Created);
        var orderId = placed.GetProperty("orderId").GetGuid();
        await AssertNumbersAsync(shop.Brand, shop.ProductId, 2, 2, 0);
        Assert.True(await SoldOutInTheAppAsync(shop, ravi));
        // The shopper who keeps them still sees them, because checking out again replaces their order.
        Assert.False(await SoldOutInTheAppAsync(shop, asha));

        await TimeRunsOutAsync(orderId);
        Assert.Equal("cancelled", await OrderStatusAsync(orderId));
        await AssertNumbersAsync(shop.Brand, shop.ProductId, 2, 0, 2);
        var late = await asha.Client.PostExpectingAsync($"/api/v1/app/orders/{orderId}/payment", new { }, HttpStatusCode.Conflict);
        Assert.Contains("wasn't paid in time", late.Text("detail"), StringComparison.Ordinal);

        // Ravi buys one, then Asha's payment arrives after all. She paid, so her order is back, one short.
        await ravi.Client.PostExpectingAsync("/api/v1/app/checkout", Checkout(shop, ravi, 1, "cod", Guid.NewGuid()), HttpStatusCode.Created);
        await PayAsync(asha, orderId, placed.GetProperty("payment").Text("razorpayOrderId"));
        Assert.Equal("confirmed", await OrderStatusAsync(orderId));
        var seen = await shop.Brand.Client.GetExpectingOkAsync($"/api/v1/orders/{orderId}");
        Assert.Equal("paid", seen.Text("paymentStatus"));
        Assert.Equal("partially_allocated", seen.Text("fulfillmentStatus"));
        Assert.Equal(1, seen.GetProperty("lines")[0].GetProperty("unitsShort").GetInt32());
        await AssertNumbersAsync(shop.Brand, shop.ProductId, 2, 2, 0);
    }

    [IntegrationFact]
    public async Task CheckingOutAgainReplacesTheUnpaidOrderAndGivesTheCouponBack()
    {
        var shop = await ShopAsync("stock-again");
        var asha = await ShopperAsync(shop);
        await ReceiveAsync(shop.Brand, shop.ProductId, 3);
        await shop.Brand.Client.PostExpectingAsync("/api/v1/storefront/coupons", new
        {
            code = "ONCE10", percent = 10, publishShiso = true, publishBranded = false, maxUses = 1, maxUsesPerUser = 1,
        }, HttpStatusCode.NoContent);

        var key = Guid.NewGuid();
        var first = await asha.Client.PostExpectingAsync("/api/v1/app/checkout", Checkout(shop, asha, 3, "online", key, "ONCE10"), HttpStatusCode.Created);
        var second = await asha.Client.PostExpectingAsync("/api/v1/app/checkout", Checkout(shop, asha, 2, "online", Guid.NewGuid(), "ONCE10"), HttpStatusCode.Created);
        Assert.Equal("cancelled", await OrderStatusAsync(first.GetProperty("orderId").GetGuid()));
        await AssertNumbersAsync(shop.Brand, shop.ProductId, 3, 2, 1);

        // Their time ran out, and the app sends the same request again: that's a new order.
        await TimeRunsOutAsync(second.GetProperty("orderId").GetGuid());
        var third = await asha.Client.PostExpectingAsync("/api/v1/app/checkout", Checkout(shop, asha, 3, "online", key, "ONCE10"), HttpStatusCode.Created);
        Assert.NotEqual(first.GetProperty("orderId").GetGuid(), third.GetProperty("orderId").GetGuid());
        await AssertNumbersAsync(shop.Brand, shop.ProductId, 3, 3, 0);
        await PayAsync(asha, third.GetProperty("orderId").GetGuid(), third.GetProperty("payment").Text("razorpayOrderId"));
        var used = await asha.Client.SendExpectingAsync(
            HttpMethod.Post, "/api/v1/app/checkout", Checkout(shop, asha, 1, "online", Guid.NewGuid(), "ONCE10"), HttpStatusCode.BadRequest);
        Assert.Contains("max_uses", used.ToString(), StringComparison.Ordinal);
    }

    [IntegrationFact]
    public async Task WhenTheGatewayFailsNothingIsKeptAndTheSameTapWorksAgain()
    {
        var shop = await ShopAsync("stock-gateway");
        var asha = await ShopperAsync(shop);
        await ReceiveAsync(shop.Brand, shop.ProductId, 1);
        var key = Guid.NewGuid();
        factory.Razorpay.FailNextOrder();
        using (var failed = await asha.Client.PostAsJsonAsync("/api/v1/app/checkout", Checkout(shop, asha, 1, "online", key)))
        {
            Assert.False(failed.IsSuccessStatusCode);
        }

        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.sales_orders where organization_id = @id", shop.Brand.OrganizationId));
        await AssertNumbersAsync(shop.Brand, shop.ProductId, 1, 0, 1);
        await asha.Client.PostExpectingAsync("/api/v1/app/checkout", Checkout(shop, asha, 1, "online", key), HttpStatusCode.Created);
        await AssertNumbersAsync(shop.Brand, shop.ProductId, 1, 1, 0);
    }

    [IntegrationFact]
    public async Task NobodyPaysTwiceWhileTheirFirstPaymentIsBeingChecked()
    {
        var shop = await ShopAsync("stock-twice");
        var asha = await ShopperAsync(shop);
        await ReceiveAsync(shop.Brand, shop.ProductId, 5);
        var key = Guid.NewGuid();
        var first = await asha.Client.PostExpectingAsync("/api/v1/app/checkout", Checkout(shop, asha, 1, "online", key), HttpStatusCode.Created);
        var firstId = first.GetProperty("orderId").GetGuid();
        factory.Razorpay.AuthorizeOrder(first.GetProperty("payment").Text("razorpayOrderId"));

        // A new basket, and the same request after the time ran out. Both could take the money again.
        foreach (var method in new[] { "online", "cod" })
        {
            var wait = await asha.Client.PostExpectingAsync("/api/v1/app/checkout", Checkout(shop, asha, 2, method, Guid.NewGuid()), HttpStatusCode.Conflict);
            Assert.Contains("still being checked", wait.Text("detail"), StringComparison.Ordinal);
        }

        await TimeRunsOutAsync(firstId);
        await asha.Client.PostExpectingAsync("/api/v1/app/checkout", Checkout(shop, asha, 1, "online", key), HttpStatusCode.Conflict);
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.sales_orders where organization_id = @id", shop.Brand.OrganizationId));

        await PayAsync(asha, firstId, first.GetProperty("payment").Text("razorpayOrderId"));
        Assert.Equal("confirmed", await OrderStatusAsync(firstId));
        await asha.Client.PostExpectingAsync("/api/v1/app/checkout", Checkout(shop, asha, 2, "cod", Guid.NewGuid()), HttpStatusCode.Created);
    }

    [IntegrationFact]
    public async Task ACouponUsedAgainBeforeALatePaymentIsShownToTheBrand()
    {
        var shop = await ShopAsync("stock-coupon");
        var asha = await ShopperAsync(shop);
        await ReceiveAsync(shop.Brand, shop.ProductId, 5);
        await shop.Brand.Client.PostExpectingAsync("/api/v1/storefront/coupons", new
        {
            code = "ONCE10", percent = 10, publishShiso = true, publishBranded = false, maxUses = 1, maxUsesPerUser = 1,
        }, HttpStatusCode.NoContent);
        var orders = new List<JsonElement>();
        for (var i = 0; i < 2; i++)
        {
            orders.Add(await asha.Client.PostExpectingAsync(
                "/api/v1/app/checkout", Checkout(shop, asha, 1, "online", Guid.NewGuid(), "ONCE10"), HttpStatusCode.Created));
        }

        // The second order replaced the first, but its payment page was still open.
        await PayAsync(asha, orders[1].GetProperty("orderId").GetGuid(), orders[1].GetProperty("payment").Text("razorpayOrderId"));
        await PayAsync(asha, orders[0].GetProperty("orderId").GetGuid(), orders[0].GetProperty("payment").Text("razorpayOrderId"));
        var late = orders[0].GetProperty("orderId").GetGuid();
        Assert.Equal("confirmed", await OrderStatusAsync(late));
        Assert.Equal(late, await IntegrationDatabase.ScalarAsync<Guid>(
            "select entity_id from public.system_alerts where organization_id = @id and alert_type = 'coupon_used_again'", shop.Brand.OrganizationId));
    }

    [IntegrationFact]
    public async Task ABrandThatCountsStockCantSwitchTheFarmPartOn()
    {
        var brand = await factory.CreateBrandAsync("stock-grows");
        var honey = await SizeAsync(brand, "Forest honey", "500 g");
        await ReceiveAsync(brand, honey, 3);
        var refused = await brand.Client.SendExpectingAsync(
            HttpMethod.Put, "/api/v1/organization/modules/farm", new { enabled = true }, HttpStatusCode.Conflict);
        Assert.Equal("counts_stock", refused.Text("code"));
        Assert.Contains("Stock page", refused.Text("detail"), StringComparison.Ordinal);
        await brand.Client.PostExpectingAsync($"/api/v1/stock/sizes/{honey}/stop", new { }, HttpStatusCode.NoContent);
        await brand.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/organization/modules/farm", new { enabled = true }, HttpStatusCode.OK);
    }

    [IntegrationFact]
    public async Task ASlowGatewayDoesntHoldUpOtherShoppersOfTheSameProduct()
    {
        var shop = await ShopAsync("stock-slow");
        var (asha, ravi) = (await ShopperAsync(shop), await ShopperAsync(shop));
        await ReceiveAsync(shop.Brand, shop.ProductId, 10);
        factory.Razorpay.SlowOrders(shop.KeyId, TimeSpan.FromSeconds(4));

        var clock = Stopwatch.StartNew();
        var slow = asha.Client.PostAsJsonAsync("/api/v1/app/checkout", Checkout(shop, asha, 1, "online", Guid.NewGuid()));
        await Task.Delay(700);
        await ravi.Client.PostExpectingAsync("/api/v1/app/checkout", Checkout(shop, ravi, 1, "cod", Guid.NewGuid()), HttpStatusCode.Created);
        var other = clock.Elapsed;
        using var answered = await slow;
        await answered.AssertStatusAsync(HttpStatusCode.Created);
        Assert.True(clock.Elapsed > TimeSpan.FromSeconds(3.5), "The gateway was meant to be slow.");
        Assert.True(other < TimeSpan.FromSeconds(3), $"The other shopper waited {other.TotalSeconds:0.0} s.");
    }

    [IntegrationFact]
    public async Task OneBrandCantSeeOrTouchAnothersStockAndAFarmKeepsItsInventory()
    {
        var mine = await factory.CreateBrandAsync("stock-mine");
        var other = await factory.CreateBrandAsync("stock-other");
        var honey = await SizeAsync(mine, "Forest honey", "500 g");
        var received = await ReceiveAsync(mine, honey, 9);
        var stockId = (await mine.Client.GetExpectingOkAsync($"/api/v1/stock/sizes/{honey}")).GetProperty("deliveries")[0].Id();
        await IntegrationDatabase.ExecuteAsync(
            "insert into public.suppliers (organization_id, name) values (@id, 'Mine only')", ("id", mine.OrganizationId));
        var supplier = await IntegrationDatabase.ScalarAsync<Guid>("select id from public.suppliers where organization_id = @id", mine.OrganizationId);
        var theirs = await SizeAsync(other, "Own tea", "100 g");
        await ReceiveAsync(other, theirs, 4);

        foreach (var url in new[] { $"/api/v1/stock/sizes/{honey}", $"/api/v1/stock/sizes/{honey}/history" })
        {
            await other.Client.SendExpectingAsync(HttpMethod.Get, url, null, HttpStatusCode.NotFound);
        }

        Assert.DoesNotContain(honey.ToString(), (await other.Client.GetExpectingOkAsync("/api/v1/stock")).ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(honey.ToString(), (await other.Client.GetExpectingOkAsync("/api/v1/stock/left")).ToString(), StringComparison.Ordinal);
        var writes = new (HttpMethod Method, string Url, object Body)[]
        {
            (HttpMethod.Post, "/api/v1/stock/received", new { lines = new[] { new { productId = honey, units = 1 } } }),
            (HttpMethod.Post, "/api/v1/stock/received", new { supplierId = supplier, lines = new[] { new { productId = theirs, units = 1 } } }),
            (HttpMethod.Post, "/api/v1/stock/count", new { lines = new[] { new { productId = honey, counted = 1, expected = 9 } } }),
            (HttpMethod.Post, $"/api/v1/stock/sizes/{honey}/change", new { kind = "damaged", units = -1 }),
            (HttpMethod.Post, $"/api/v1/stock/sizes/{theirs}/change", new { kind = "damaged", units = -1, stockId }),
            (HttpMethod.Post, $"/api/v1/stock/sizes/{honey}/stop", new { }),
            (HttpMethod.Post, $"/api/v1/stock/changes/{received}/undo", new { }),
            (HttpMethod.Put, $"/api/v1/stock/sizes/{honey}/warning", new { lowStockAt = 1 }),
        };
        foreach (var (method, url, body) in writes)
        {
            using var request = new HttpRequestMessage(method, url) { Content = JsonContent.Create(body) };
            using var response = await other.Client.SendAsync(request);
            Assert.True(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest, $"{method} {url} returned {(int)response.StatusCode}");
        }

        await AssertNumbersAsync(mine, honey, 9, 0, 9);
        await AssertNumbersAsync(other, theirs, 4, 0, 4);

        var farm = await factory.CreateFarmAsync("stock-farm");
        var refused = await farm.Client.SendExpectingAsync(HttpMethod.Get, "/api/v1/stock", null, HttpStatusCode.Forbidden);
        Assert.Equal("farm_stock", refused.Text("code"));
    }

    [IntegrationFact]
    public async Task SomeoneWhoCanOnlyLookCantChangeAnything()
    {
        var brand = await factory.CreateBrandAsync("stock-view");
        var honey = await SizeAsync(brand, "Forest honey", "500 g");
        var received = await ReceiveAsync(brand, honey, 9);
        using var viewer = await ViewerAsync(brand);

        await viewer.GetExpectingOkAsync("/api/v1/stock");
        await viewer.GetExpectingOkAsync($"/api/v1/stock/sizes/{honey}/history");
        foreach (var (method, url) in new[]
        {
            (HttpMethod.Post, "/api/v1/stock/received"), (HttpMethod.Post, "/api/v1/stock/count"),
            (HttpMethod.Post, $"/api/v1/stock/sizes/{honey}/change"), (HttpMethod.Post, $"/api/v1/stock/sizes/{honey}/stop"),
            (HttpMethod.Post, $"/api/v1/stock/changes/{received}/undo"), (HttpMethod.Put, "/api/v1/stock/warning"),
            (HttpMethod.Put, $"/api/v1/stock/sizes/{honey}/warning"),
        })
        {
            await viewer.SendExpectingAsync(method, url, new { }, HttpStatusCode.Forbidden);
        }

        await AssertNumbersAsync(brand, honey, 9, 0, 9);
    }

    [IntegrationFact]
    public async Task TheBellSaysWhatRunsLowOnceAndAgainAfterARefill()
    {
        var brand = await factory.CreateBrandAsync("stock-bell");
        var honey = await SizeAsync(brand, "Forest honey", "500 g");
        await ReceiveAsync(brand, honey, 6);
        Assert.Empty(await ScanAsync(brand));
        var customer = await brand.CreateCustomerAsync();
        await OrderAsync(brand, customer, (honey, 2));
        Assert.Equal("Forest honey, 500 g has 4 left to sell", Assert.Single(await ScanAsync(brand)).Text("message"));
        Assert.Empty(await ScanAsync(brand));

        await ReceiveAsync(brand, honey, 10);
        Assert.Empty(await ScanAsync(brand));
        await OrderAsync(brand, customer, (honey, 15));
        var alerts = (await ScanAsync(brand)).ToDictionary(a => a.Text("alertType"));
        Assert.Equal("Sold out", alerts["low_stock"].Text("title"));
        Assert.Equal("Order is 1 short", alerts["order_short"].Text("title"));

        // A first count can find many at once. That's one line in the bell, not sixty.
        var many = new List<object>();
        for (var i = 0; i < 6; i++)
        {
            many.Add(new { productId = await SizeAsync(brand, $"Tea {i}", "100 g"), counted = i });
        }

        await brand.Client.PostExpectingAsync("/api/v1/stock/count", new { lines = many }, HttpStatusCode.OK);
        Assert.Equal("6 sizes are low or sold out", Assert.Single(await ScanAsync(brand)).Text("message"));
        Assert.Empty(await ScanAsync(brand));
        await ReceiveAsync(brand, honey, 1, Today.AddDays(30));
        Assert.Equal("Expiring soon", Assert.Single(await ScanAsync(brand)).Text("title"));
    }

    // Helpers ------------------------------------------------------------------------------

    private sealed record Shop(TestFarm Brand, Guid ProductId, string KeyId);

    private sealed record Shopper(HttpClient Client, Guid AddressId);

    private static async Task<Guid> SizeAsync(TestFarm brand, string name, string? size) =>
        await IntegrationDatabase.ScalarAsync<Guid>("""
            with made as (
                insert into public.product_groups (organization_id, name, option_names, publish_shiso)
                values (@id, @name, case when @size::text is null then '{}'::text[] else array['Size'] end, true) returning id)
            insert into public.products (organization_id, group_id, name, sku, product_type, option1, unit_price, currency, tax_rate_percent, publish_shiso)
            select @id, made.id, @name || coalesce(', ' || @size::text, ''), 's' || substr(md5(random()::text), 1, 12), 'other', @size::text, 100, 'INR', 0, true
            from made returning id
            """, ("id", brand.OrganizationId), ("name", name), ("size", size));

    private static async Task<Guid> ReceiveAsync(TestFarm brand, Guid productId, int units, DateOnly? bestBy = null) =>
        (await brand.Client.PostExpectingAsync(
            "/api/v1/stock/received", new { lines = new[] { new { productId, units, bestBy } } }, HttpStatusCode.OK)).GetProperty("changeId").GetGuid();

    private static JsonElement Size(JsonElement list, Guid productId) =>
        list.GetProperty("items").EnumerateArray().SelectMany(p => p.GetProperty("sizes").EnumerateArray())
            .Single(s => s.GetProperty("productId").GetGuid() == productId);

    private static async Task AssertNumbersAsync(TestFarm brand, Guid productId, int inHand, int forOrders, int toSell) =>
        AssertNumbers((await brand.Client.GetExpectingOkAsync($"/api/v1/stock/sizes/{productId}")).GetProperty("size"), inHand, forOrders, toSell);

    private static void AssertNumbers(JsonElement size, int inHand, int forOrders, int toSell) =>
        Assert.Equal(
            (inHand, forOrders, toSell),
            (size.GetProperty("inHand").GetInt32(), size.GetProperty("forOrders").GetInt32(), size.GetProperty("toSell").GetInt32()));

    private static Task<JsonElement> OrderAsync(TestFarm brand, Guid customerId, params (Guid ProductId, int Quantity)[] lines) =>
        brand.Client.PostExpectingAsync("/api/v1/orders", new
        {
            customerId,
            status = "confirmed",
            targetDeliveryDate = Today.AddDays(1),
            lines = lines.Select(l => new { productId = l.ProductId, quantityOrdered = l.Quantity }),
        }, HttpStatusCode.Created);

    private static Task<JsonElement> StatusAsync(TestFarm brand, Guid orderId, string status) =>
        brand.Client.PostExpectingAsync($"/api/v1/orders/{orderId}/status", new { status }, HttpStatusCode.OK);

    private static async Task<List<JsonElement>> ScanAsync(TestFarm brand) =>
        (await brand.Client.PostExpectingAsync("/api/v1/notifications/scan", new { }, HttpStatusCode.OK))
            .GetProperty("alerts").EnumerateArray().Where(a => a.Text("alertType") != "order_cutoff").ToList();

    private async Task<Shop> ShopAsync(string label)
    {
        var brand = await factory.CreateBrandAsync(label);
        await ApiFactory.EnablePaymentsSandboxAsync(brand.OrganizationId);
        var productId = await SizeAsync(brand, "Forest honey", "500 g");
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.branded_app_settings (organization_id, delivery_charge, online_payments_enabled, cod_enabled)
            values (@id, 0, true, true)
            """, ("id", brand.OrganizationId));
        await brand.AddDeliveryAreaAsync("560001");
        var keyId = FakeRazorpayClient.NewKeyId();
        var connected = await brand.Client.SendExpectingAsync(
            HttpMethod.Put, "/api/v1/integrations/razorpay", new { keyId, keySecret = FakeRazorpayClient.ValidSecret }, HttpStatusCode.OK);
        await RazorpayWebhook.ProveAsync(factory, brand.OrganizationId, connected);
        return new Shop(brand, productId, keyId);
    }

    private async Task<Shopper> ShopperAsync(Shop shop)
    {
        var email = $"house-{Guid.NewGuid():N}@example.com";
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.shiso_customers (user_id, name, phone, email) values (@id, 'Asha Rao', @phone, @email);
            insert into public.app_accounts (user_id, app_id) values (@id, 'shiso');
            insert into public.app_customer_addresses (user_id, label, line1, city, pincode)
            values (@id, 'Home', '12 Lake Road', 'Bengaluru', '560001');
            """, ("id", userId), ("phone", $"+919{Random.Shared.NextInt64(0, 1_000_000_000):000000000}"), ("email", email));
        return new Shopper(
            factory.CreateClient(TestTokens.Issue(userId, email)),
            await IntegrationDatabase.ScalarAsync<Guid>("select id from public.app_customer_addresses where user_id = @id", userId));
    }

    private static object Basket(Shop shop, Shopper who, int quantity) => new
    {
        scope = "shiso",
        organizationId = shop.Brand.OrganizationId,
        addressId = who.AddressId,
        deliveryDate = Today.AddDays(1),
        lines = new[] { new { productId = shop.ProductId, quantity } },
    };

    private static object Checkout(Shop shop, Shopper who, int quantity, string method, Guid key, string? couponCode = null) => new
    {
        scope = "shiso",
        organizationId = shop.Brand.OrganizationId,
        addressId = who.AddressId,
        deliveryDate = Today.AddDays(1),
        lines = new[] { new { productId = shop.ProductId, quantity } },
        method,
        clientRequestId = key,
        couponCode,
    };

    private static async Task<bool> SoldOutInTheAppAsync(Shop shop, Shopper who) =>
        (await who.Client.GetExpectingOkAsync($"/api/v1/app/{shop.Brand.OrganizationId}/shop?scope=shiso"))
            .GetProperty("products").EnumerateArray().Single(p => p.Id() == shop.ProductId).GetProperty("soldOut").GetBoolean();

    /// <summary>Someone who may see stock and nothing more.</summary>
    private async Task<HttpClient> ViewerAsync(TestFarm brand)
    {
        var email = $"member-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
        var invite = await brand.Client.PostExpectingAsync("/api/v1/organization/members", new
        {
            email,
            displayName = "Ravi",
            areas = new Dictionary<string, string> { ["inventory"] = "view" },
            owner = false,
            allFacilities = true,
        }, HttpStatusCode.Created);
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        using (var preTenant = factory.CreateClient(TestTokens.Issue(userId, email)))
        {
            await preTenant.PostExpectingAsync($"/api/v1/me/invitations/{invite.Id()}/accept", new { }, HttpStatusCode.OK);
        }

        return factory.CreateClient(TestTokens.Issue(userId, email, brand.OrganizationId, invite.Id()));
    }

    private static Task<string> OrderStatusAsync(Guid orderId) =>
        IntegrationDatabase.ScalarAsync<string>("select status::text from public.sales_orders where id = @id", orderId);

    /// <summary>What the every-minute job does, without waiting for it.</summary>
    private static async Task TimeRunsOutAsync(Guid orderId)
    {
        await IntegrationDatabase.ExecuteAsync("update public.sales_orders set pay_by = now() - interval '1 second' where id = @id", ("id", orderId));
        await IntegrationDatabase.ExecuteAsync("select private.cancel_unpaid_orders()");
    }

    private async Task PayAsync(Shopper who, Guid orderId, string razorpayOrderId)
    {
        var paid = factory.Razorpay.PayOrder(razorpayOrderId);
        var signature = Convert.ToHexString(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(FakeRazorpayClient.ValidSecret), Encoding.UTF8.GetBytes($"{razorpayOrderId}|{paid.Id}"))).ToLowerInvariant();
        await who.Client.PostExpectingAsync(
            $"/api/v1/app/orders/{orderId}/payment/verify",
            new { razorpayOrderId, razorpayPaymentId = paid.Id, razorpaySignature = signature },
            HttpStatusCode.OK);
    }
}
