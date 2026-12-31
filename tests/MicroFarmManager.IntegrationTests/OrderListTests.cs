using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;

namespace MicroFarmManager.IntegrationTests;

/// <summary>A brand's orders in one list, whichever way they came in, and what happens to each one.</summary>
[Collection(ApiCollection.Name)]
public sealed class OrderListTests(ApiFactory factory)
{
    private const string List = "/api/v1/orders/list";

    [IntegrationFact]
    public async Task EveryOrderIsInOneListWithHowManyWaitAtEachStep()
    {
        var shop = await factory.ShopAsync("orders-list");
        var (brand, honey) = (shop.Brand, shop.ProductId);
        var asha = await factory.ShopperAsync("+919845012345");
        var cafe = await brand.CreateCustomerAsync("Green Bowl Cafe");
        await ReceiveAsync(brand, honey, 5);

        var cod = await PlaceAsync(shop, asha, 1, "cod");
        var unpaid = await PlaceAsync(shop, asha, 1, "online");
        await TimeRunsOutAsync(unpaid);
        var waiting = await PlaceAsync(shop, asha, 1, "online");
        var typed = (await OrderAsync(brand, cafe, (honey, 2))).Id();
        var late = (await OrderAsync(brand, cafe, (honey, 3))).Id();
        await IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set order_date = @day, target_delivery_date = @day where id = @id",
            ("day", Today.AddDays(-2)), ("id", late));
        var packed = (await OrderAsync(brand, cafe, (honey, 1))).Id();
        await brand.Client.PostExpectingAsync($"/api/v1/orders/{packed}/status", new { status = "packed", packAnyway = true }, HttpStatusCode.OK);
        var sent = await MoveAsync(brand, cafe, honey, "packed", "out_for_delivery");
        var owed = await MoveAsync(brand, cafe, honey, "packed", "delivered");
        var paid = await MoveAsync(brand, cafe, honey, "packed", "delivered");
        await IntegrationDatabase.ExecuteAsync("update public.sales_orders set payment_status = 'paid' where id = @id", ("id", paid));
        var draft = (await brand.Client.PostExpectingAsync("/api/v1/orders", new
        {
            customerId = cafe, lines = new[] { new { productId = honey, quantityOrdered = 1 } },
        }, HttpStatusCode.Created)).Id();
        var cancelled = (await OrderAsync(brand, cafe, (honey, 1))).Id();
        await brand.Client.PostExpectingAsync($"/api/v1/orders/{cancelled}/cancel", new { reason = "Closed" }, HttpStatusCode.OK);

        var all = await brand.Client.GetExpectingOkAsync(List);
        Assert.Equal(10, all.GetProperty("total").GetInt32());
        Assert.Equal([cancelled, draft, paid, owed, sent, packed, late, typed, waiting, cod], Ids(all));
        var counts = all.GetProperty("counts");
        Assert.Equal(
            (10, 1, 1, 3, 1, 1, 1, 0),
            (Count(counts, "all"), Count(counts, "waitingForPayment"), Count(counts, "toConfirm"), Count(counts, "toPack"),
                Count(counts, "packed"), Count(counts, "sent"), Count(counts, "notPaid"), Count(counts, "toRefund")));
        Assert.False(all.GetProperty("hasSubscriptions").GetBoolean());

        // Late ones come first to pack, then by the day they're due.
        var toPack = await brand.Client.GetExpectingOkAsync($"{List}?step=to_pack");
        Assert.Equal([late, cod, typed], Ids(toPack));
        Assert.Equal([true, false, false], toPack.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("late").GetBoolean()));
        var first = toPack.GetProperty("items")[0];
        Assert.Equal((3, 1, "staff", "to_pack"), (Count(first, "units"), Count(first, "lines"), first.Text("source"), first.Text("step")));
        Assert.Equal(2, Count(first, "unitsShort"));
        Assert.Equal(10, Count(toPack.GetProperty("counts"), "all"));

        await AssertStepAsync(brand, "packed", packed);
        await AssertStepAsync(brand, "sent", sent);
        await AssertStepAsync(brand, "not_paid", owed);
        await AssertStepAsync(brand, "delivered", paid, owed);
        await AssertStepAsync(brand, "to_confirm", draft);
        await AssertStepAsync(brand, "waiting_for_payment", waiting);
        await AssertStepAsync(brand, "cancelled", cancelled, unpaid);
        var item = (await brand.Client.GetExpectingOkAsync($"{List}?step=waiting_for_payment")).GetProperty("items")[0];
        Assert.InRange(item.GetProperty("payBy").GetDateTimeOffset(), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(16));

        // Search finds a number, a name and a phone, however it's typed. A checkout nobody paid for only shows there.
        var number = all.GetProperty("items").EnumerateArray().Single(i => i.Id() == typed).Text("orderNumber");
        Assert.Equal([typed], Ids(await FindAsync(brand, "#" + number.ToUpperInvariant().Replace("-", " ", StringComparison.Ordinal))));
        Assert.Equal([waiting, unpaid, cod], Ids(await FindAsync(brand, "asha")));
        Assert.Equal([waiting, unpaid, cod], Ids(await FindAsync(brand, "098450-12345")));
        Assert.Equal([waiting, unpaid, cod], Ids(await FindAsync(brand, "+91 9845012345")));
        Assert.Empty(Ids(await FindAsync(brand, "%")));

        Assert.Equal([waiting, cod], Ids(await brand.Client.GetExpectingOkAsync($"{List}?source=shiso")));
        Assert.Equal([late], Ids(await brand.Client.GetExpectingOkAsync($"{List}?to={Today.AddDays(-1):yyyy-MM-dd}")));
        Assert.Equal(8, (await brand.Client.GetExpectingOkAsync($"{List}?customerId={cafe}")).GetProperty("total").GetInt32());
        var page = await brand.Client.GetExpectingOkAsync($"{List}?limit=2&offset=1");
        Assert.Equal([draft, paid], Ids(page));
        Assert.Equal(10, page.GetProperty("total").GetInt32());
        var beyond = await brand.Client.GetExpectingOkAsync($"{List}?offset=50");
        Assert.Empty(Ids(beyond));
        Assert.Equal((10, 10), (beyond.GetProperty("total").GetInt32(), Count(beyond.GetProperty("counts"), "all")));
        foreach (var bad in new[] { "step=lost", "source=fax", "limit=101", "limit=0", "offset=-1", "from=2027-02-02&to=2027-02-01", $"q={new string('a', 101)}" })
        {
            await brand.Client.SendExpectingAsync(HttpMethod.Get, $"{List}?{bad}", null, HttpStatusCode.BadRequest);
        }
    }

    [IntegrationFact]
    public async Task ABrandOnlySeesItsOwnOrdersAndSubscriptionBoxesAreNotInTheList()
    {
        var mine = await factory.CreateBrandAsync("orders-mine");
        var other = await factory.CreateBrandAsync("orders-other");
        var honey = await SizeAsync(mine, "Forest honey", "500 g");
        var order = (await OrderAsync(mine, await mine.CreateCustomerAsync(), (honey, 1))).Id();
        Assert.Equal(0, (await other.Client.GetExpectingOkAsync(List)).GetProperty("total").GetInt32());
        Assert.Equal(0, (await FindAsync(other, "green")).GetProperty("total").GetInt32());
        await other.Client.SendExpectingAsync(HttpMethod.Get, $"/api/v1/orders/{order}", null, HttpStatusCode.NotFound);
        await other.Client.PostExpectingAsync($"/api/v1/orders/{order}/back", new { status = "confirmed" }, HttpStatusCode.NotFound);

        await IntegrationDatabase.ExecuteAsync("""
            insert into public.sales_orders (organization_id, facility_id, customer_id, order_number, status, target_delivery_date, currency,
                delivery_recipient_name, delivery_address_line1, delivery_city, delivery_postal_code, delivery_country, channel, internal_notes)
            select organization_id, facility_id, customer_id, 'o' || substr(md5(random()::text), 1, 8), 'packed', target_delivery_date, currency,
                'Stop', 'Lane 4', 'Bengaluru', '560001', 'IN', 'spreadsheet', 'spreadsheet:1'
            from public.sales_orders where id = @id
            """, ("id", order));
        Assert.Equal([order], Ids(await mine.Client.GetExpectingOkAsync(List)));

        using var packer = await factory.MemberAsync(mine, "pack", "edit");
        using var counter = await factory.MemberAsync(mine, "inventory", "view");
        await packer.GetExpectingOkAsync(List);
        await counter.SendExpectingAsync(HttpMethod.Get, List, null, HttpStatusCode.Forbidden);
    }

    [IntegrationFact]
    public async Task AnOrderRemembersWhoDidWhatAndCanGoBackAStep()
    {
        var brand = await factory.CreateBrandAsync("orders-back");
        var honey = await SizeAsync(brand, "Forest honey", "500 g");
        await ReceiveAsync(brand, honey, 10);
        var order = (await OrderAsync(brand, await brand.CreateCustomerAsync(), (honey, 4))).Id();
        var path = $"/api/v1/orders/{order}";
        using var packer = await factory.MemberAsync(brand, "pack", "edit", "Meena");

        var seen = await packer.GetExpectingOkAsync(path);
        Assert.Equal(("staff", "to_pack"), (seen.Text("source"), seen.Text("step")));
        Assert.Equal(("packed", JsonValueKind.Null), (seen.GetProperty("actions").Text("nextStatus"), seen.GetProperty("actions").GetProperty("backStatus").ValueKind));
        Assert.False(seen.GetProperty("actions").GetProperty("canCancel").GetBoolean());
        Assert.False(seen.GetProperty("actions").GetProperty("canEdit").GetBoolean());

        await packer.PostExpectingAsync($"{path}/status", new { status = "packed" }, HttpStatusCode.OK);
        foreach (var bad in new object[]
        {
            new { status = "out_for_delivery", trackingUrl = "javascript:alert(1)" },
            new { status = "out_for_delivery", trackingUrl = "track.example.com/1" },
            new { status = "out_for_delivery", courierName = new string('a', 81) },
        })
        {
            await packer.PostExpectingAsync($"{path}/status", bad, HttpStatusCode.BadRequest);
        }

        await packer.PostExpectingAsync($"{path}/status", new
        {
            status = "out_for_delivery", courierName = " Delhivery ", trackingNumber = "123456", trackingUrl = "https://track.example.com/123456",
        }, HttpStatusCode.OK);
        await AssertNumbersAsync(brand, honey, 6, 0, 6);
        seen = await brand.Client.GetExpectingOkAsync(path);
        Assert.Equal(("Delhivery", "123456", "sent"), (seen.Text("courierName"), seen.Text("trackingNumber"), seen.Text("step")));
        Assert.Equal(("delivered", "packed"), (seen.GetProperty("actions").Text("nextStatus"), seen.GetProperty("actions").Text("backStatus")));
        var history = seen.GetProperty("history").EnumerateArray().ToList();
        Assert.Equal(["moved", "moved", "placed"], history.Select(h => h.Text("kind")));
        Assert.Equal("Delhivery", history[0].GetProperty("detail").Text("courier"));
        Assert.Equal("Meena", history[0].Text("by"));
        Assert.Equal(brand.Email.Split('@')[0], history[2].Text("by"));

        // Undo, twice. Its items are back on the shelf as soon as it isn't on its way.
        await packer.PostExpectingAsync($"{path}/back", new { status = "out_for_delivery" }, HttpStatusCode.OK);
        await AssertNumbersAsync(brand, honey, 10, 4, 6);
        var twice = await packer.PostExpectingAsync($"{path}/back", new { status = "out_for_delivery" }, HttpStatusCode.Conflict);
        Assert.Equal("Order changed", twice.Text("title"));
        Assert.Equal("confirmed", (await packer.PostExpectingAsync($"{path}/back", new { status = "packed" }, HttpStatusCode.OK)).Text("status"));
        var refused = await packer.PostExpectingAsync($"{path}/back", new { status = "confirmed" }, HttpStatusCode.Conflict);
        Assert.Equal("cant_go_back", refused.Text("code"));
        await packer.PostExpectingAsync($"{path}/back", new { status = "lost" }, HttpStatusCode.BadRequest);
        await packer.PostExpectingAsync($"{path}/cancel", new { }, HttpStatusCode.Forbidden);

        // Collected at the shop: it was never sent, so undoing Delivered goes back to Packed.
        await StatusAsync(brand, order, "packed");
        await StatusAsync(brand, order, "delivered");
        Assert.Equal("packed", (await packer.PostExpectingAsync($"{path}/back", new { status = "delivered" }, HttpStatusCode.OK)).Text("status"));
        await AssertNumbersAsync(brand, honey, 10, 4, 6);
        await StatusAsync(brand, order, "out_for_delivery");
        await StatusAsync(brand, order, "delivered");
        Assert.Equal("out_for_delivery", (await packer.PostExpectingAsync($"{path}/back", new { status = "delivered" }, HttpStatusCode.OK)).Text("status"));
        await AssertNumbersAsync(brand, honey, 6, 0, 6);
        seen = await brand.Client.GetExpectingOkAsync(path);
        Assert.Equal(JsonValueKind.Null, seen.GetProperty("courierName").ValueKind);
        Assert.Equal(JsonValueKind.Null, seen.GetProperty("actualDeliveryDate").ValueKind);

        // Changing it says what changed, and the tracking number can come later.
        await brand.Client.SendExpectingAsync(
            HttpMethod.Patch, path, new { courierName = "India Post", trackingNumber = "EE1", deliveryAddressLine1 = "14 Hill Road" }, HttpStatusCode.OK);
        var changed = (await brand.Client.GetExpectingOkAsync(path)).GetProperty("history")[0];
        Assert.Equal("changed", changed.Text("kind"));
        Assert.Equal(["address", "courier"], changed.GetProperty("detail").GetProperty("fields").EnumerateArray().Select(f => f.GetString()));
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, path, new { trackingUrl = "ftp://x" }, HttpStatusCode.BadRequest);
    }

    [IntegrationFact]
    public async Task CancellingASentOrderPutsItsItemsBackOnlyWhenTheyCameBack()
    {
        var brand = await factory.CreateBrandAsync("orders-cancel");
        var honey = await SizeAsync(brand, "Forest honey", "500 g");
        await ReceiveAsync(brand, honey, 10);
        var customer = await brand.CreateCustomerAsync();
        var lost = await MoveAsync(brand, customer, honey, "packed", "out_for_delivery");
        var returned = await MoveAsync(brand, customer, honey, "packed", "out_for_delivery");
        await AssertNumbersAsync(brand, honey, 8, 0, 8);

        await brand.Client.PostExpectingAsync($"/api/v1/orders/{lost}/cancel", new { reason = new string('a', 501) }, HttpStatusCode.BadRequest);
        await brand.Client.PostExpectingAsync($"/api/v1/orders/{lost}/cancel", new { reason = "Lost on the way" }, HttpStatusCode.OK);
        await AssertNumbersAsync(brand, honey, 8, 0, 8);
        await brand.Client.PostExpectingAsync($"/api/v1/orders/{returned}/cancel", new { reason = "Refused", itemsCameBack = true }, HttpStatusCode.OK);
        await AssertNumbersAsync(brand, honey, 9, 0, 9);

        var seen = await brand.Client.GetExpectingOkAsync($"/api/v1/orders/{returned}");
        Assert.Equal(("cancelled", "Refused"), (seen.Text("step"), seen.Text("cancelReason")));
        Assert.Equal(JsonValueKind.Null, seen.GetProperty("internalNotes").ValueKind);
        Assert.Equal(["cancelled", "came_back"], seen.GetProperty("history").EnumerateArray().Take(2).Select(h => h.Text("kind")));
        var actions = seen.GetProperty("actions");
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (actions.GetProperty("nextStatus").ValueKind, actions.GetProperty("backStatus").ValueKind));
        Assert.False(actions.GetProperty("canCancel").GetBoolean());
        await brand.Client.PostExpectingAsync($"/api/v1/orders/{returned}/back", new { status = "cancelled" }, HttpStatusCode.Conflict);
    }

    [IntegrationFact]
    public async Task AnUnpaidAppOrderCantBeConfirmedByHandAndPayingItIsInItsHistory()
    {
        var shop = await factory.ShopAsync("orders-app");
        var asha = await factory.ShopperAsync();
        var placed = await asha.Client.PostExpectingAsync(
            "/api/v1/app/checkout", Checkout(shop, asha, 2, "online", Guid.NewGuid()), HttpStatusCode.Created);
        var id = placed.GetProperty("orderId").GetGuid();
        var path = $"/api/v1/orders/{id}";
        var refused = await shop.Brand.Client.PostExpectingAsync($"{path}/status", new { status = "confirmed" }, HttpStatusCode.Conflict);
        Assert.Equal("waiting_for_payment", refused.Text("code"));
        var seen = await shop.Brand.Client.GetExpectingOkAsync(path);
        Assert.Equal(("shiso", "shiso", "online", "waiting_for_payment"), (seen.Text("source"), seen.Text("channel"), seen.Text("paymentMethod"), seen.Text("step")));
        Assert.False(seen.GetProperty("actions").GetProperty("canCancel").GetBoolean());

        await factory.PayAsync(asha, id, placed.GetProperty("payment").Text("razorpayOrderId"));
        seen = await shop.Brand.Client.GetExpectingOkAsync(path);
        Assert.Equal("to_pack", seen.Text("step"));
        var history = seen.GetProperty("history").EnumerateArray().ToList();
        Assert.Equal(["moved", "paid", "placed"], history.Select(h => h.Text("kind")).Order());
        Assert.All(history, h => Assert.Equal(JsonValueKind.Null, h.GetProperty("by").ValueKind));
        var paid = history.Single(h => h.Text("kind") == "paid").GetProperty("detail");
        Assert.Equal((200m, "razorpay"), (paid.GetProperty("amount").GetDecimal(), paid.Text("gateway")));

        var late = await PlaceAsync(shop, asha, 1, "online");
        await TimeRunsOutAsync(late);
        seen = await shop.Brand.Client.GetExpectingOkAsync($"/api/v1/orders/{late}");
        Assert.True(seen.GetProperty("neverPaid").GetBoolean());
        Assert.True(seen.GetProperty("history")[0].GetProperty("detail").GetProperty("not_paid_in_time").GetBoolean());
    }

    [IntegrationFact]
    public async Task OpenPagesHearAboutEveryChange()
    {
        var brand = await factory.CreateBrandAsync("orders-live");
        var honey = await SizeAsync(brand, "Forest honey", "500 g");
        var customer = await brand.CreateCustomerAsync();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var heard = new List<string>();
        var ready = new TaskCompletionSource();
        var listening = Task.Run(async () =>
        {
            var events = factory.Services.GetRequiredService<IRealtimeEventService>().SubscribeAsync(brand.OrganizationId, stop.Token).GetAsyncEnumerator(stop.Token);
            var next = events.MoveNextAsync();
            ready.SetResult();
            while (heard.Count < 5 && await next)
            {
                if (events.Current.EventType.StartsWith("order.", StringComparison.Ordinal))
                {
                    heard.Add(events.Current.EventType);
                }

                next = heard.Count < 5 ? events.MoveNextAsync() : ValueTask.FromResult(false);
            }
        }, stop.Token);
        await ready.Task;

        var order = (await OrderAsync(brand, customer, (honey, 1))).Id();
        await StatusAsync(brand, order, "packed");
        await brand.Client.PostExpectingAsync($"/api/v1/orders/{order}/back", new { status = "packed" }, HttpStatusCode.OK);
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/orders/{order}", new { customerNotes = "Ring twice" }, HttpStatusCode.OK);
        await brand.Client.PostExpectingAsync($"/api/v1/orders/{order}/cancel", new { }, HttpStatusCode.OK);
        await listening;
        Assert.Equal(["order.created", "order.updated", "order.updated", "order.updated", "order.updated"], heard);
    }

    [IntegrationFact]
    public async Task ACancelledOrderGivesItsCouponBackAndTwoPeopleCantBothUseTheLastOne()
    {
        var shop = await factory.ShopAsync("orders-coupon");
        await shop.Brand.Client.PostExpectingAsync("/api/v1/storefront/coupons", new
        {
            code = "LAST1", percent = 10, publishShiso = true, publishBranded = false, maxUses = 1,
        }, HttpStatusCode.NoContent);
        var (asha, ravi) = (await factory.ShopperAsync(), await factory.ShopperAsync());
        for (var round = 0; round < 5; round++)
        {
            var answers = await Task.WhenAll(
                asha.Client.PostAsJsonAsync("/api/v1/app/checkout", Checkout(shop, asha, 1, "cod", Guid.NewGuid(), "LAST1")),
                ravi.Client.PostAsJsonAsync("/api/v1/app/checkout", Checkout(shop, ravi, 1, "cod", Guid.NewGuid(), "LAST1")));
            var winner = Assert.Single(answers, a => a.StatusCode == HttpStatusCode.Created);
            var loser = Assert.Single(answers, a => a.StatusCode == HttpStatusCode.BadRequest);
            Assert.Contains("max_uses", await loser.Content.ReadAsStringAsync(), StringComparison.Ordinal);

            // The brand cancels it, so the coupon is free for the next one.
            var id = (await winner.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("orderId").GetGuid();
            await shop.Brand.Client.PostExpectingAsync($"/api/v1/orders/{id}/cancel", new { reason = "Out of jars" }, HttpStatusCode.OK);
        }
    }

    [IntegrationFact]
    public async Task AFarmKeepsItsOwnStepsAndItsDriverIsInTheHistory()
    {
        var farm = await factory.CreateFarmAsync("orders-farm");
        var product = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));
        var order = (await farm.Client.PostExpectingAsync("/api/v1/orders", new
        {
            customerId = await farm.CreateCustomerAsync(), status = "confirmed", lines = new[] { new { productId = product, quantityOrdered = 1 } },
        }, HttpStatusCode.Created)).Id();
        await IntegrationDatabase.ExecuteAsync("update public.sales_orders set status = 'packed' where id = @id", ("id", order));
        var refused = await farm.Client.PostExpectingAsync($"/api/v1/orders/{order}/back", new { status = "packed" }, HttpStatusCode.Conflict);
        Assert.Equal("cant_go_back", refused.Text("code"));

        await farm.Client.PostExpectingAsync($"/api/v1/deliveries/{order}/start", new { }, HttpStatusCode.NoContent);
        await farm.Client.PostExpectingAsync($"/api/v1/deliveries/{order}/attempt", new { outcome = "failed", reason = "shut" }, HttpStatusCode.NoContent);
        var seen = await farm.Client.GetExpectingOkAsync($"/api/v1/orders/{order}");
        Assert.Equal(("farm", "staff", "packed"), (seen.Text("channel"), seen.Text("source"), seen.Text("step")));
        Assert.Equal(JsonValueKind.Null, seen.GetProperty("actions").ValueKind);
        var moves = seen.GetProperty("history").EnumerateArray().Take(2).ToList();
        Assert.Equal(["packed", "out_for_delivery"], moves.Select(m => m.Text("toStatus")));
        Assert.All(moves, m => Assert.Equal(farm.Email.Split('@')[0], m.Text("by")));
        Assert.Equal([order], Ids(await farm.Client.GetExpectingOkAsync($"{List}?step=packed")));
    }

    private static async Task<Guid> PlaceAsync(Shop shop, Shopper who, int quantity, string method) =>
        (await who.Client.PostExpectingAsync(
            "/api/v1/app/checkout", Checkout(shop, who, quantity, method, Guid.NewGuid()), HttpStatusCode.Created)).GetProperty("orderId").GetGuid();

    private static async Task<Guid> MoveAsync(TestFarm brand, Guid customer, Guid product, params string[] statuses)
    {
        var id = (await OrderAsync(brand, customer, (product, 1))).Id();
        foreach (var status in statuses)
        {
            await brand.Client.PostExpectingAsync($"/api/v1/orders/{id}/status", new { status, packAnyway = true }, HttpStatusCode.OK);
        }

        return id;
    }

    private static Task<JsonElement> FindAsync(TestFarm brand, string q) =>
        brand.Client.GetExpectingOkAsync($"{List}?q={Uri.EscapeDataString(q)}");

    private static async Task AssertStepAsync(TestFarm brand, string step, params Guid[] expected) =>
        Assert.Equal(expected, Ids(await brand.Client.GetExpectingOkAsync($"{List}?step={step}")));

    private static List<Guid> Ids(JsonElement list) => list.GetProperty("items").EnumerateArray().Select(i => i.Id()).ToList();

    private static int Count(JsonElement counts, string name) => counts.GetProperty(name).GetInt32();
}
