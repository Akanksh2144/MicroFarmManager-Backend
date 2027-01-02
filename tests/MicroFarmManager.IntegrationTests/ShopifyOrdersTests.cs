using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;
using Order = MicroFarmManager.IntegrationTests.Infrastructure.FakeShopifyOrders.Order;

namespace MicroFarmManager.IntegrationTests;

/// <summary>A brand's Shopify orders stay the same here and there, whoever changes them and whatever breaks.</summary>
[Collection(ApiCollection.Name)]
public sealed class ShopifyOrdersTests(ApiFactory factory)
{
    private const string Url = "/api/v1/integrations/shopify";
    private const string ApiSecret = "shpss_integration_secret";
    private const string Honey = "11";
    private const string Oil = "12";

    /// <summary>A brand with honey and oil, and one count for both with its Shopify store.</summary>
    private sealed record Store(TestFarm Brand, string Domain, Guid HoneyId, Guid OilId, FakeShopifyStock Stock, FakeShopifyOrders Shopify)
    {
        public HttpClient Client => Brand.Client;
    }

    // From Shopify to here ------------------------------------------------------------------

    [IntegrationFact]
    public async Task PaidInShopifyIsPaidHere()
    {
        var store = await StoreAsync("same-paid");
        var order = store.Shopify.Place(paid: false, (Honey, 2))!;
        await RoundAsync(store);
        var here = await HereAsync(store, order);
        Assert.Equal(("to_pack", "pending", 200m), (here.Text("step"), here.Text("paymentStatus"), here.Money("totalAmount")));
        Assert.Equal((order.Key, store.Domain), (here.GetProperty("shop").Text("shopOrderId"), here.GetProperty("shop").Text("shopDomain")));

        store.Shopify.Pay(order);
        await RoundAsync(store);
        here = await HereAsync(store, order);
        Assert.Equal("paid", here.Text("paymentStatus"));
        var paid = here.GetProperty("history").EnumerateArray().First();
        Assert.Equal(("paid", "shopify"), (paid.Text("kind"), paid.GetProperty("detail").Text("source")));

        // Nothing new, so nothing more is written down.
        var events = here.GetProperty("history").GetArrayLength();
        await RoundAsync(store);
        Assert.Equal(events, (await HereAsync(store, order)).GetProperty("history").GetArrayLength());
    }

    [IntegrationFact]
    public async Task ItemsFollowUntilItsPacked()
    {
        var store = await StoreAsync("same-items");
        var order = store.Shopify.Place(paid: true, 40m, (Honey, 3))!;
        await RoundAsync(store);
        Assert.Equal(340m, (await HereAsync(store, order)).Money("totalAmount"));

        store.Shopify.TakeOff(order, Honey, 1);
        store.Shopify.AddItem(order, Oil, 2);
        store.Shopify.Change(order, o => o.Address = "9 Lake Road");
        await RoundAsync(store);
        var here = await HereAsync(store, order);
        Assert.Equal(("to_pack", 440m, "9 Lake Road"), (here.Text("step"), here.Money("totalAmount"), here.Text("deliveryAddressLine1")));
        Assert.Equal([("Forest honey", 2), ("Cold pressed oil", 2)], Items(here));
        var changed = here.GetProperty("history").EnumerateArray().First(e => e.GetProperty("detail").TryGetProperty("items", out _));
        Assert.Equal(("changed", "shopify", 340m, 440m), (
            changed.Text("kind"), changed.GetProperty("detail").Text("source"), changed.GetProperty("detail").Money("from_total"), changed.GetProperty("detail").Money("to_total")));
        await AssertBothAsync(store, honey: 18, oil: 18);

        // Everything off is the same as cancelled.
        store.Shopify.TakeOff(order, Honey, 2);
        store.Shopify.TakeOff(order, Oil, 2, back: false);
        await RoundAsync(store);
        Assert.Equal("cancelled", (await HereAsync(store, order)).Text("step"));
        await AssertBothAsync(store, honey: 20, oil: 18);
    }

    [IntegrationFact]
    public async Task AfterPackingAPersonDecides()
    {
        var store = await StoreAsync("same-packed");
        var (one, two) = (store.Shopify.Place(paid: true, (Honey, 3))!, store.Shopify.Place(paid: true, (Honey, 1))!);
        await RoundAsync(store);
        await MoveAsync(store, one, "packed");
        await MoveAsync(store, two, "packed");
        foreach (var order in new[] { one, two })
        {
            store.Shopify.AddItem(order, Oil, 2);
        }

        store.Shopify.TakeOff(one, Honey, 1);
        store.Shopify.Change(one, o => o.Address = "9 Lake Road");
        await RoundAsync(store);
        var here = await HereAsync(store, one);
        Assert.Equal(("packed", 300m), (here.Text("step"), here.Money("totalAmount")));
        var look = here.GetProperty("shop").GetProperty("look");
        Assert.Equal(("changed", true, "Asha Rao, 9 Lake Road, Bengaluru, 560001"), (look.Text("kind"), look.GetProperty("canUpdate").GetBoolean(), look.Text("address")));
        Assert.Equal([("Forest honey", 3, 2), ("Cold pressed oil", 0, 2)], look.GetProperty("items").EnumerateArray().Select(i => (i.Text("name"), i.Int("from"), i.Int("to"))));
        Assert.Equal((300m, 400m), (look.GetProperty("total").Money("from"), look.GetProperty("total").Money("to")));
        var needs = (await StatusAsync(store)).GetProperty("needs").EnumerateArray().ToList();
        Assert.Equal([("changed", two.Name), ("changed", one.Name)], needs.Select(n => (n.Text("kind"), n.Text("name"))));
        var rows = (await store.Client.GetExpectingOkAsync("/api/v1/orders/list")).GetProperty("items").EnumerateArray().ToList();
        Assert.All(rows, row => Assert.Equal(("changed", true), (row.Text("shopLook"), row.GetProperty("tellsShop").GetBoolean())));

        // Shopify's count already has it, so ours isn't pushed there meanwhile.
        await AssertShopifyAsync(store, honey: 17, oil: 16);

        // Someone who looked at an older change has to look again.
        var stale = await store.Client.PostExpectingAsync(
            $"/api/v1/orders/{here.Id()}/shop/update", new { seen = DateTimeOffset.UtcNow.AddDays(-1) }, HttpStatusCode.Conflict);
        Assert.Equal("changed_again", stale.Text("code"));

        await ChooseAsync(store, one, "update");
        here = await HereAsync(store, one);
        Assert.Equal(("to_pack", 400m, "9 Lake Road"), (here.Text("step"), here.Money("totalAmount"), here.Text("deliveryAddressLine1")));
        Assert.Equal([("Forest honey", 2), ("Cold pressed oil", 2)], Items(here));
        Assert.Equal(JsonValueKind.Null, here.GetProperty("shop").GetProperty("look").ValueKind);

        await ChooseAsync(store, two, "leave");
        here = await HereAsync(store, two);
        Assert.Equal(("packed", 100m), (here.Text("step"), here.Money("totalAmount")));
        Assert.Equal([("Forest honey", 1)], Items(here));
        await RoundAsync(store);
        Assert.Equal(JsonValueKind.Null, (await HereAsync(store, two)).GetProperty("shop").GetProperty("look").ValueKind);
        Assert.Equal(0, (await StatusAsync(store)).GetProperty("needs").GetArrayLength());

        // Ours has two oils more than Shopify, because that parcel goes without them.
        await AssertBothAsync(store, honey: 17, oil: 18);
        var twice = await store.Client.PostExpectingAsync($"/api/v1/orders/{here.Id()}/shop/leave", new { seen = (string?)null }, HttpStatusCode.Conflict);
        Assert.Equal("nothing_to_do", twice.Text("code"));

        // A later change is asked about again.
        store.Shopify.AddItem(two, Oil, 1);
        await RoundAsync(store);
        look = (await HereAsync(store, two)).GetProperty("shop").GetProperty("look");
        Assert.Equal([("Cold pressed oil", 0, 3)], look.GetProperty("items").EnumerateArray().Select(i => (i.Text("name"), i.Int("from"), i.Int("to"))));
        await ChooseAsync(store, two, "update");
        Assert.Equal([("Forest honey", 1), ("Cold pressed oil", 3)], Items(await HereAsync(store, two)));
        await RoundAsync(store);
        await AssertBothAsync(store, honey: 17, oil: 15);
    }

    [IntegrationFact]
    public async Task CancelledThereIsCancelledHereAndStockFollowsShopify()
    {
        var store = await StoreAsync("same-cancel");
        var orders = Enumerable.Range(0, 4).Select(_ => store.Shopify.Place(paid: true, (Honey, 2))!).ToList();
        await RoundAsync(store);
        await MoveAsync(store, orders[1], "packed");
        await MoveAsync(store, orders[2], "packed");
        await MoveAsync(store, orders[2], "out_for_delivery", new { courierName = "DTDC", trackingNumber = "D1" });
        await AssertBothAsync(store, honey: 12);

        store.Shopify.Cancel(orders[0], "inventory", back: false);
        store.Shopify.Cancel(orders[1]);
        store.Shopify.Cancel(orders[2]);
        await RoundAsync(store);
        var first = await HereAsync(store, orders[0]);
        Assert.Equal(("cancelled", "Out of stock", "refunded"), (first.Text("step"), first.Text("cancelReason"), first.Text("paymentStatus")));
        Assert.Equal("Customer asked", (await HereAsync(store, orders[1])).Text("cancelReason"));

        // That one is on its way, so a person has to hear it.
        var sent = await HereAsync(store, orders[2]);
        Assert.Equal(("sent", "cancelled"), (sent.Text("step"), sent.GetProperty("shop").GetProperty("look").Text("kind")));
        Assert.Equal("cancelled", Assert.Single((await StatusAsync(store)).GetProperty("needs").EnumerateArray()).Text("kind"));
        await AssertShopifyAsync(store, honey: 16);

        // It comes back, and they say so here.
        await store.Client.PostExpectingAsync(
            $"/api/v1/orders/{sent.Id()}/cancel", new { reason = "Customer asked", itemsCameBack = true }, HttpStatusCode.OK);
        await RoundAsync(store);
        Assert.Equal(JsonValueKind.Null, (await HereAsync(store, orders[2])).GetProperty("shop").GetProperty("look").ValueKind);
        await AssertBothAsync(store, honey: 16);
    }

    [IntegrationFact]
    public async Task RefundsAreShownAndNoMoneyMoves()
    {
        var store = await StoreAsync("same-refund");
        var orders = Enumerable.Range(0, 3).Select(_ => store.Shopify.Place(paid: true, 50m, (Honey, 2), (Oil, 1))!).ToList();
        await RoundAsync(store);

        // Before it's sent, the item comes off.
        store.Shopify.GiveBack(orders[0], null, note: "Broken lid", items: (Honey, 1));
        await RoundAsync(store);
        var here = await HereAsync(store, orders[0]);
        Assert.Equal([("Forest honey", 1), ("Cold pressed oil", 1)], Items(here));
        var money = await PaymentsAsync(store, orders[0]);
        var refund = Assert.Single(money.GetProperty("refunds").EnumerateArray());
        Assert.Equal(("shopify", 100m, "Broken lid", false), (refund.Text("source"), refund.Money("amount"), refund.Text("note"), refund.GetProperty("canUndo").GetBoolean()));
        Assert.Equal(("shopify", "refunded"), (refund.GetProperty("parts")[0].Text("method"), refund.GetProperty("parts")[0].Text("status")));
        Assert.Equal(0m, money.Money("toRefund"));
        await AssertBothAsync(store, honey: 15, oil: 17);

        // Money alone doesn't change what's sent.
        store.Shopify.GiveBack(orders[1], 30m);
        await RoundAsync(store);
        here = await HereAsync(store, orders[1]);
        Assert.Equal([("Forest honey", 2), ("Cold pressed oil", 1)], Items(here));
        Assert.Equal((30m, 30m), (here.Money("refundedAmount"), here.Money("reducedAmount")));
        money = await PaymentsAsync(store, orders[1]);
        Assert.Equal(0m, money.Money("toRefund"));

        // After it's sent, it stays on the order as refunded.
        await MoveAsync(store, orders[2], "packed");
        await MoveAsync(store, orders[2], "out_for_delivery");
        store.Shopify.Send(orders[2]);
        await RoundAsync(store);
        store.Shopify.GiveBack(orders[2], null, back: false, items: (Honey, 1));
        store.Shopify.GiveBack(orders[2], null, back: true, items: (Oil, 1));
        await RoundAsync(store);
        here = await HereAsync(store, orders[2]);
        Assert.Equal(("sent", 200m), (here.Text("step"), here.Money("refundedAmount")));
        Assert.Equal([(2, 1), (1, 1)], here.GetProperty("lines").EnumerateArray().Select(l => (l.Int("quantityOrdered"), l.Int("refundedQuantity"))));
        money = await PaymentsAsync(store, orders[2]);
        Assert.Equal((2, 0m), (money.GetProperty("refunds").GetArrayLength(), money.Money("toRefund")));
        await AssertBothAsync(store, honey: 15, oil: 18);

        // A refund that failed doesn't count, and one that's on its way does.
        store.Shopify.GiveBack(orders[1], 20m, status: "pending");
        var failed = store.Shopify.GiveBack(orders[1], 10m, status: "failure");
        await RoundAsync(store);
        Assert.Equal(50m, (await HereAsync(store, orders[1])).Money("refundedAmount"));
        money = await PaymentsAsync(store, orders[1]);
        Assert.Equal(
            ["failed", "on_its_way", "refunded"],
            money.GetProperty("refunds").EnumerateArray().Select(r => r.GetProperty("parts")[0].Text("status")).Order());

        // The same refund is never counted twice, and nobody can undo or refund it here.
        await RoundAsync(store);
        Assert.Equal(3, (await PaymentsAsync(store, orders[1])).GetProperty("refunds").GetArrayLength());
        Assert.True(failed.Money > 0);
        Assert.Equal(("shop", "shop"), (here.GetProperty("refund").Text("locked"), here.GetProperty("itemsChange").Text("locked")));
    }

    [IntegrationFact]
    public async Task SentThereIsSentHere()
    {
        var store = await StoreAsync("same-sent");
        var order = store.Shopify.Place(paid: true, (Honey, 2), (Oil, 1))!;
        await RoundAsync(store);

        // Half of it went, so it isn't sent yet.
        store.Shopify.Send(order, "Delhivery", "A1", (Honey, 2));
        await RoundAsync(store);
        Assert.Equal("to_pack", (await HereAsync(store, order)).Text("step"));

        var parcel = store.Shopify.Send(order, "Delhivery", "A2");
        await RoundAsync(store);
        var here = await HereAsync(store, order);
        Assert.Equal(("sent", "Delhivery", "A2"), (here.Text("step"), here.Text("courierName"), here.Text("trackingNumber")));
        var moved = here.GetProperty("history").EnumerateArray().First(e => e.Text("kind") == "moved");
        Assert.Equal(("out_for_delivery", "shopify"), (moved.Text("toStatus"), moved.GetProperty("detail").Text("source")));
        await AssertBothAsync(store, honey: 18, oil: 19);
        await AssertNumbersAsync(store.Brand, store.HoneyId, 18, 0, 18);

        // It told us, so it isn't told back.
        await RoundAsync(store);
        Assert.Equal(0, store.Shopify.Asked);

        store.Shopify.Change(order, _ => parcel.Number = "A3");
        await RoundAsync(store);
        Assert.Equal("A3", (await HereAsync(store, order)).Text("trackingNumber"));
        await MoveAsync(store, order, "delivered");
        await RoundAsync(store);
        Assert.Equal(("delivered", 0), ((await HereAsync(store, order)).Text("step"), store.Shopify.Asked));
    }

    /// <summary>A brand can choose to bill its Shopify orders here. Then the bill follows what happens to the order there.</summary>
    [IntegrationTheory]
    [InlineData("registered")]
    [InlineData("unregistered")]
    public async Task ABillMadeHereFollowsItsShopifyOrder(string gstType)
    {
        var store = await StoreAsync($"same-bill-{gstType[..3]}");
        await store.Client.SendExpectingAsync(
            HttpMethod.Put, "/api/v1/gst-settings", new
            {
                gstType, gstNumber = gstType == "registered" ? "36ABCDE1234F1Z1" : null, usualTaxRatePercent = 5, billShopOrders = true,
            }, HttpStatusCode.OK);
        await IntegrationDatabase.ExecuteAsync("""
            update public.product_groups set hsn_sac_code = '0409' where organization_id = @id;
            update public.facilities set address_line1 = '4 Mill Road', city = 'Hyderabad', state_province = 'Telangana', postal_code = '500001' where organization_id = @id;
            """, ("id", store.Brand.OrganizationId));
        var order = store.Shopify.Place(paid: true, (Honey, 3))!;
        await RoundAsync(store);
        Assert.Equal("at_packing", await BillAsync());
        await MoveAsync(store, order, "packed");
        Assert.Equal("made, 300", await BillAsync());

        // Nothing changes until someone says so.
        store.Shopify.TakeOff(order, Honey, 1);
        await RoundAsync(store);
        Assert.Equal("made, 300", await BillAsync());

        // It goes back a step, and the old bill goes with it.
        await ChooseAsync(store, order, "update");
        Assert.Equal("at_packing, cancelled 300 Items changed", await BillAsync());
        await MoveAsync(store, order, "packed");
        Assert.Equal("made, 200, cancelled 300 Items changed", await BillAsync());

        // Once it's sent, a credit note takes off what was refunded there.
        await MoveAsync(store, order, "out_for_delivery");
        await RoundAsync(store);
        store.Shopify.GiveBack(order, null, back: true, items: (Honey, 1));
        await RoundAsync(store);
        Assert.Equal("made, 200, note 100 Items refunded, cancelled 300 Items changed", await BillAsync());

        // Left as it was packed, it only costs less.
        order = store.Shopify.Place(paid: true, (Honey, 2))!;
        await RoundAsync(store);
        await MoveAsync(store, order, "packed");
        store.Shopify.TakeOff(order, Honey, 1);
        await RoundAsync(store);
        Assert.Equal("made, 200", await BillAsync());
        await ChooseAsync(store, order, "leave");
        Assert.Equal("made, 100, cancelled 200 Price lowered", await BillAsync());

        // Cancelled there after it was sent, it has its bill until someone decides. Shopify's times are whole seconds, so
        // the order came in a minute ago, and the refund is clearly newer.
        order = store.Shopify.Place(paid: true, (Honey, 2))!;
        await RoundAsync(store);
        await IntegrationDatabase.ExecuteAsync(
            "update public.integration_order_imports set received_at = received_at - interval '1 minute', imported_at = imported_at - interval '1 minute' where organization_id = @id",
            ("id", store.Brand.OrganizationId));
        await MoveAsync(store, order, "packed");
        await MoveAsync(store, order, "out_for_delivery");
        await RoundAsync(store);
        store.Shopify.Cancel(order, back: false);
        await RoundAsync(store);
        Assert.Equal("made, 200", await BillAsync());
        await ChooseAsync(store, order, "leave");
        Assert.Equal("made, 200, note 200 Items refunded", await BillAsync());

        // Cancelled there before it was sent, its bill goes too.
        order = store.Shopify.Place(paid: true, (Honey, 2))!;
        await RoundAsync(store);
        await MoveAsync(store, order, "packed");
        store.Shopify.Cancel(order, back: true);
        await RoundAsync(store);
        Assert.Equal("none, cancelled 200 Order cancelled", await BillAsync());

        async Task<string> BillAsync()
        {
            var state = (await HereAsync(store, order)).GetProperty("bill");
            string?[] parts =
            [
                state.Text("when"),
                .. state.GetProperty("problems").EnumerateArray().Select(p => $"needs {p.Text("code")}"),
                state.GetProperty("bill") is { ValueKind: not JsonValueKind.Null } bill ? $"{bill.Money("total"):0.##}" : null,
                .. state.GetProperty("notes").EnumerateArray().Select(n => $"note {n.Money("total"):0.##} {n.Text("reason")}"),
                .. state.GetProperty("cancelled").EnumerateArray().Select(b => $"cancelled {b.Money("total"):0.##} {b.Text("reason")}"),
            ];
            return string.Join(", ", parts.OfType<string>());
        }
    }

    /// <summary>
    /// One is lost and one more is added before we read the order, so it looks the same to us. The lost one only
    /// shows in Shopify's count, and that is followed a minute later.
    /// </summary>
    [IntegrationFact]
    public async Task ALostItemHiddenByANewOneIsRightAMinuteLater()
    {
        var store = await StoreAsync("same-hidden");
        var order = store.Shopify.Place(paid: true, (Honey, 3))!;
        await RoundAsync(store);
        store.Shopify.TakeOff(order, Honey, 1, back: false);
        store.Shopify.AddItem(order, Honey, 1);
        await RoundAsync(store);
        await AMinuteLaterAsync(store);
        Assert.Equal([("Forest honey", 3)], Items(await HereAsync(store, order)));
        Assert.Equal(16, store.Stock[Honey]);
        await AssertBothAsync(store, honey: 16, oil: 20);
    }

    [IntegrationFact]
    public async Task SomethingNewThatIsntLinkedWaitsForItsLink()
    {
        var store = await StoreAsync("same-link");
        store.Stock["13"] = 20;
        factory.Shopify.Sells(store.Domain, [.. factory.Shopify.Sold(store.Domain), Item("13", "Gift box", null)]);
        await ReadAsync(store.Brand);
        var order = store.Shopify.Place(paid: true, (Honey, 1))!;
        await RoundAsync(store);
        store.Shopify.AddItem(order, "13", 1);
        store.Shopify.TakeOff(order, Honey, 1);
        await RoundAsync(store);
        var here = await HereAsync(store, order);
        var look = here.GetProperty("shop").GetProperty("look");
        Assert.Equal(("to_pack", "changed", false), (here.Text("step"), look.Text("kind"), look.GetProperty("canUpdate").GetBoolean()));
        Assert.Equal([("Forest honey", false), ("Item 13", true)], look.GetProperty("items").EnumerateArray().Select(i => (i.Text("name"), i.GetProperty("unlinked").GetBoolean())));
        Assert.Equal([("Forest honey", 1)], Items(here));

        // It's under the item that isn't linked, and not once more as an order.
        Assert.Equal(0, (await StatusAsync(store)).GetProperty("needs").GetArrayLength());
        var box = (await store.Client.GetExpectingOkAsync($"{Url}/items?show=not_linked")).GetProperty("items")[0];
        Assert.Equal(("Gift box", 1), (box.Text("title"), box.Int("waiting")));

        var product = await SizeAsync(store.Brand, "Gift box", null);
        await store.Client.PostExpectingAsync($"{Url}/items/link", new { links = new[] { new { variantId = "13", productId = product } } }, HttpStatusCode.OK);
        await RoundAsync(store);
        here = await HereAsync(store, order);
        Assert.Equal([("Item 13", 1)], Items(here));
        Assert.Equal(JsonValueKind.Null, here.GetProperty("shop").GetProperty("look").ValueKind);
        await AssertBothAsync(store, honey: 20);
    }

    [IntegrationFact]
    public async Task AddedAfterItWasSentIsOnlyShown()
    {
        var store = await StoreAsync("same-added");
        var order = store.Shopify.Place(paid: true, (Honey, 1))!;
        await RoundAsync(store);
        await MoveAsync(store, order, "packed");
        await MoveAsync(store, order, "out_for_delivery", new { courierName = "DTDC", trackingNumber = "D7" });
        await RoundAsync(store);
        store.Shopify.AddItem(order, Oil, 2);
        await RoundAsync(store);
        var here = await HereAsync(store, order);
        var look = here.GetProperty("shop").GetProperty("look");
        Assert.Equal(("sent", "added", false), (here.Text("step"), look.Text("kind"), look.GetProperty("canUpdate").GetBoolean()));
        await AssertShopifyAsync(store, honey: 19, oil: 18);
        var late = await store.Client.PostExpectingAsync($"/api/v1/orders/{here.Id()}/shop/update", new { seen = look.Text("seen") }, HttpStatusCode.Conflict);
        Assert.Equal("already_sent", late.Text("code"));

        await ChooseAsync(store, order, "leave");
        await RoundAsync(store);
        Assert.Equal(JsonValueKind.Null, (await HereAsync(store, order)).GetProperty("shop").GetProperty("look").ValueKind);
        await AssertBothAsync(store, honey: 19, oil: 20);
        Assert.Single(order.Sent);
    }

    // From here to Shopify ------------------------------------------------------------------

    [IntegrationFact]
    public async Task SentHereIsSentThere()
    {
        var store = await StoreAsync("same-tell");
        var order = store.Shopify.Place(paid: true, (Honey, 2), (Oil, 1))!;
        await RoundAsync(store);
        await MoveAsync(store, order, "packed");
        await MoveAsync(store, order, "out_for_delivery", new { courierName = "Delhivery", trackingNumber = "T1", trackingUrl = "https://example.com/T1" });

        // It waits a moment, so an Undo never reaches the customer.
        await RoundAsync(store, hurry: false);
        Assert.Equal(0, store.Shopify.Asked);
        await BackAsync(store, order);
        await RoundAsync(store);
        Assert.Equal((0, 0), (store.Shopify.Asked, order.Sent.Count));

        await MoveAsync(store, order, "out_for_delivery", new { courierName = "Delhivery", trackingNumber = "T1", trackingUrl = "https://example.com/T1" });
        await RoundAsync(store);
        var parcel = Assert.Single(order.Sent);
        Assert.Equal(("Delhivery", "T1", "https://example.com/T1", 3), (parcel.Courier, parcel.Number, parcel.Url, parcel.Items.Sum(i => i.Units)));
        Assert.Equal([true], parcel.Written);
        await RoundAsync(store);
        Assert.Equal(1, store.Shopify.Asked);

        // Another number, which Shopify hears once.
        await store.Client.SendExpectingAsync(
            HttpMethod.Patch, $"/api/v1/orders/{(await HereAsync(store, order)).Id()}", new { courierName = "Delhivery", trackingNumber = "T2" }, HttpStatusCode.OK);
        await RoundAsync(store);
        Assert.Equal(("T2", 2), (parcel.Number, store.Shopify.Asked));
        await RoundAsync(store);
        Assert.Equal(("T2", 2), ((await HereAsync(store, order)).Text("trackingNumber"), store.Shopify.Asked));

        // It wasn't sent after all.
        await BackAsync(store, order);
        await RoundAsync(store);
        Assert.True(parcel.IsUndone);
        Assert.Equal("packed", (await HereAsync(store, order)).Text("step"));
        await AssertBothAsync(store, honey: 18, oil: 19);

        // And then it was, without a message this time.
        await MoveAsync(store, order, "out_for_delivery", new { tellCustomer = false });
        await RoundAsync(store);
        Assert.Equal([false], Assert.Single(order.Sent).Written);
        Assert.Equal("sent", (await HereAsync(store, order)).Text("step"));
        await AssertBothAsync(store, honey: 18, oil: 19);
    }

    [IntegrationFact]
    public async Task ALostAnswerNeverSendsItTwice()
    {
        var store = await StoreAsync("same-lost");
        var order = store.Shopify.Place(paid: true, (Honey, 1))!;
        await RoundAsync(store);
        await MoveAsync(store, order, "packed");
        store.Shopify.LosesAnswers = true;
        await MoveAsync(store, order, "out_for_delivery", new { courierName = "DTDC", trackingNumber = "L1" });
        await RoundAsync(store);
        Assert.Equal(1, store.Shopify.Asked);
        Assert.Single(order.Sent);

        // While it's down it says so, but not before it was tried a few times.
        Assert.Equal(JsonValueKind.Null, (await HereAsync(store, order)).GetProperty("shop").GetProperty("tellError").ValueKind);
        store.Shopify.LosesAnswers = false;
        await RoundAsync(store);
        await RoundAsync(store);
        Assert.Single(order.Sent);
        Assert.Equal(1, store.Shopify.Asked);
        var here = await HereAsync(store, order);
        Assert.Equal(("sent", "L1"), (here.Text("step"), here.Text("trackingNumber")));

        // The parcel is known as ours, so it can be undone.
        await BackAsync(store, order);
        await RoundAsync(store);
        Assert.Empty(order.Sent);
    }

    [IntegrationFact]
    public async Task WhatShopifyRefusesIsShownAndTriedAgain()
    {
        var store = await StoreAsync("same-no");
        var (one, two) = (store.Shopify.Place(paid: true, (Honey, 1))!, store.Shopify.Place(paid: true, (Oil, 1))!);
        await RoundAsync(store);
        store.Shopify.Change(two, o => o.IsOnHold = true);
        store.Shopify.Refuses = "Something about this order.";
        await MoveAsync(store, one, "packed");
        await MoveAsync(store, one, "out_for_delivery");
        await RoundAsync(store);
        store.Shopify.Refuses = null;
        await MoveAsync(store, two, "packed");
        await MoveAsync(store, two, "out_for_delivery");
        await RoundAsync(store, hurry: false);
        await IntegrationDatabase.ExecuteAsync(
            "update public.integration_order_sends set tell_at = now() where sales_order_id = @id", ("id", (await HereAsync(store, two)).Id()));
        await RoundAsync(store, hurry: false);

        Assert.Equal("refused", (await HereAsync(store, one)).GetProperty("shop").Text("tellError"));
        Assert.Equal("on_hold", (await HereAsync(store, two)).GetProperty("shop").Text("tellError"));
        Assert.Equal(
            [("not_told", two.Name, "on_hold"), ("not_told", one.Name, "refused")],
            (await StatusAsync(store)).GetProperty("needs").EnumerateArray().Select(n => (n.Text("kind"), n.Text("name"), n.Text("error"))));

        // Asked again by hand, it says at once how that went.
        Assert.Equal("on_hold", (await TellAgainAsync(store, two)).Text("error"));
        Assert.Equal("on_hold", (await HereAsync(store, two)).GetProperty("shop").Text("tellError"));
        store.Shopify.Change(two, o => o.IsOnHold = false);
        foreach (var order in new[] { one, two })
        {
            Assert.Equal(JsonValueKind.Null, (await TellAgainAsync(store, order)).GetProperty("error").ValueKind);
            Assert.Equal(JsonValueKind.Null, (await HereAsync(store, order)).GetProperty("shop").GetProperty("tellError").ValueKind);
        }

        Assert.Equal((1, 1), (one.Sent.Count, two.Sent.Count));
        Assert.Equal(0, (await StatusAsync(store)).GetProperty("needs").GetArrayLength());
    }

    [IntegrationFact]
    public async Task NothingIsToldWhenItsTurnedOff()
    {
        var store = await StoreAsync("same-off");
        var order = store.Shopify.Place(paid: true, (Honey, 1))!;
        await RoundAsync(store);
        var off = await store.Client.SendExpectingAsync(HttpMethod.Patch, Url, new { tellWhenSent = false }, HttpStatusCode.OK);
        Assert.False(off.GetProperty("orders").GetProperty("tellWhenSent").GetBoolean());
        Assert.True(off.GetProperty("autoConfirm").GetBoolean());
        Assert.False((await HereAsync(store, order)).GetProperty("shop").GetProperty("tellsWhenSent").GetBoolean());
        await MoveAsync(store, order, "packed");
        await MoveAsync(store, order, "out_for_delivery");
        await RoundAsync(store);
        Assert.Equal(0, store.Shopify.Asked);

        // Sent there by hand later doesn't change anything here.
        store.Shopify.Send(order);
        await RoundAsync(store);
        Assert.Equal("sent", (await HereAsync(store, order)).Text("step"));
        await AssertBothAsync(store, honey: 19);
    }

    [IntegrationFact]
    public async Task ItemsFromTwoPlacesGoAsTwoParcels()
    {
        var store = await StoreAsync("same-two");
        var order = store.Shopify.Place(paid: true, (Honey, 1))!;
        store.Stock[Oil]--;
        store.Shopify.Change(order, o => o.Lines.Add(new() { Id = 7_000, VariantId = Oil, Title = "Cold pressed oil", Price = 100m, Ordered = 1, Location = "502" }));
        order.Paid = 200m;
        await RoundAsync(store);
        await MoveAsync(store, order, "packed");
        await MoveAsync(store, order, "out_for_delivery", new { courierName = "DTDC", trackingNumber = "W1" });
        await RoundAsync(store);
        Assert.Equal(["W1", "W1"], order.Sent.Select(p => p.Number));
        Assert.Equal(0, order.Lines.Sum(l => l.ToSend));
        await BackAsync(store, order);
        await RoundAsync(store);
        Assert.Empty(order.Sent);
    }

    [IntegrationFact]
    public async Task OnlyOneServerTellsShopifyAtATime()
    {
        var store = await StoreAsync("same-once");
        var order = store.Shopify.Place(paid: true, (Honey, 1))!;
        await RoundAsync(store);
        await MoveAsync(store, order, "packed");
        await MoveAsync(store, order, "out_for_delivery");
        var answers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reached = store.Shopify.HoldNext(answers.Task);
        var first = RoundAsync(store);
        await reached;

        // Another server has its round, and someone presses Try again.
        await ShopifyOrderWorker.RunDueAsync(factory.Services.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance, default);
        var busy = await store.Client.PostExpectingAsync($"/api/v1/orders/{(await HereAsync(store, order)).Id()}/shop/tell", new { }, HttpStatusCode.Conflict);
        Assert.Equal("telling", busy.Text("code"));
        answers.SetResult();
        await first;
        await RoundAsync(store);
        Assert.Equal((1, 1), (store.Shopify.Asked, order.Sent.Count));
    }

    [IntegrationFact]
    public async Task ANewNumberReachesEveryParcelWhateverWentWrong()
    {
        var store = await StoreAsync("same-number");
        var (held, lost) = (store.Shopify.Place(paid: true, (Honey, 1))!, store.Shopify.Place(paid: true, (Honey, 1))!);
        store.Stock[Oil]--;
        store.Shopify.Change(held, o => o.Lines.Add(new() { Id = 7_100, VariantId = Oil, Title = "Cold pressed oil", Price = 100m, Ordered = 1, Location = "502" }));
        store.Shopify.Change(held, o => (o.Paid, o.HeldAt) = (200m, "502"));
        await RoundAsync(store);

        // One part went and the other is on hold. Then the number changes, and something is added there that didn't go.
        await MoveAsync(store, held, "packed");
        await MoveAsync(store, held, "out_for_delivery", new { courierName = "DTDC", trackingNumber = "H1" });
        await RoundAsync(store);
        Assert.Equal("H1", Assert.Single(held.Sent).Number);
        await NumberAsync(store, held, "H2");
        store.Shopify.AddItem(held, Honey, 1);
        await RoundAsync(store);
        Assert.Equal("H2", Assert.Single(held.Sent).Number);
        Assert.Equal("on_hold", (await HereAsync(store, held)).GetProperty("shop").Text("tellError"));
        store.Shopify.Change(held, o => o.HeldAt = null);
        await RoundAsync(store);
        Assert.Equal(["H2", "H2"], held.Sent.Select(p => p.Number));
        Assert.Equal((1, 0), (held[Honey].ToSend, held[Oil].ToSend));

        // The answer got lost, and the number changed before it was tried again.
        store.Shopify.LosesAnswers = true;
        await MoveAsync(store, lost, "packed");
        await MoveAsync(store, lost, "out_for_delivery", new { courierName = "DTDC", trackingNumber = "L1" });
        await RoundAsync(store);
        store.Shopify.LosesAnswers = false;
        await NumberAsync(store, lost, "L2");
        await RoundAsync(store);
        Assert.Equal("L2", Assert.Single(lost.Sent).Number);
        await RoundAsync(store);
        Assert.Equal("L2", (await HereAsync(store, lost)).Text("trackingNumber"));
        await BackAsync(store, lost);
        await RoundAsync(store);
        Assert.Empty(lost.Sent);
    }

    [IntegrationFact]
    public async Task WhatShopifyDoesntLetUsSendIsSaid()
    {
        var store = await StoreAsync("same-elsewhere");
        var order = store.Shopify.Place(paid: true, (Honey, 1))!;
        await RoundAsync(store);
        store.Shopify.Change(order, o => o.IsElsewhere = true);
        await MoveAsync(store, order, "packed");
        await MoveAsync(store, order, "out_for_delivery");
        await RoundAsync(store);
        Assert.Equal((0, "refused"), (store.Shopify.Asked, (await HereAsync(store, order)).GetProperty("shop").Text("tellError")));

        // They mark it sent there, so that's done. It's their parcel, so moving it back here leaves it alone.
        store.Shopify.Send(order);
        await RoundAsync(store);
        Assert.Equal(JsonValueKind.Null, (await HereAsync(store, order)).GetProperty("shop").GetProperty("tellError").ValueKind);
        await BackAsync(store, order);
        await RoundAsync(store);
        Assert.Single(order.Sent);
    }

    // When, and who --------------------------------------------------------------------------

    [IntegrationFact]
    public async Task ABusyStoreIsReadToTheEnd()
    {
        var store = await StoreAsync("same-busy");
        factory.Shopify.SetPaging(store.Domain, pageSize: 1, TimeSpan.Zero);
        var orders = Enumerable.Range(0, 14).Select(_ => store.Shopify.Place(paid: true, (Honey, 1))!).ToList();

        // Only the orders' own look. The stock job reads on from there, but not when they were placed in the second it read last.
        await IntegrationDatabase.ExecuteAsync(
            "update public.integration_connections set orders_look_at = now() where organization_id = @id", ("id", store.Brand.OrganizationId));
        await ShopifyOrderWorker.RunDueAsync(factory.Services.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance, default);
        var status = await store.Client.GetExpectingOkAsync(Url);
        Assert.Equal(JsonValueKind.Null, status.GetProperty("lastError").ValueKind);
        Assert.Equal(10, await CountAsync(store));
        await RoundAsync(store);
        Assert.Equal(14, await CountAsync(store));

        // All of them change, and the same hour isn't started over each time.
        foreach (var order in orders)
        {
            store.Shopify.Change(order, o => o.Note = "Ring the bell");
        }

        await RoundAsync(store);
        await RoundAsync(store);
        Assert.Equal(14, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.sales_orders where organization_id = @id and customer_notes = 'Ring the bell'", store.Brand.OrganizationId));
        await AssertBothAsync(store, honey: 6);
    }

    [IntegrationFact]
    public async Task OneBadOrderDoesntHoldUpTheOthers()
    {
        var store = await StoreAsync("same-bad");
        var (bad, good, gone) = (store.Shopify.Place(paid: true, (Honey, 2))!, store.Shopify.Place(paid: true, (Honey, 2))!, store.Shopify.Place(paid: true, (Oil, 1))!);
        await RoundAsync(store);
        store.Shopify.Broken.Add(bad);
        foreach (var order in new[] { bad, good })
        {
            store.Shopify.GiveBack(order, null, items: (Honey, 1));
            await MoveAsync(store, order, "packed");
        }

        await RoundAsync(store);
        Assert.Equal((2, 1), (Items(await HereAsync(store, bad)).Sum(i => i.Item2), (await HereAsync(store, good)).GetProperty("shop").GetProperty("look").GetProperty("items").GetArrayLength()));
        Assert.Equal(JsonValueKind.Null, (await StatusAsync(store)).GetProperty("failingSince").ValueKind);
        await RoundAsync(store);
        await RoundAsync(store);
        Assert.Contains(("not_followed", bad.Name), (await StatusAsync(store)).GetProperty("needs").EnumerateArray().Select(n => (n.Text("kind"), n.Text("name"))));
        store.Shopify.Broken.Clear();
        await RoundAsync(store);
        Assert.Equal("changed", (await HereAsync(store, bad)).GetProperty("shop").GetProperty("look").Text("kind"));

        // An order that was deleted here isn't asked about for ever.
        await IntegrationDatabase.ExecuteAsync(
            "update public.integration_order_imports set sales_order_id = null where organization_id = @id and external_order_id = @order",
            ("id", store.Brand.OrganizationId), ("order", gone.Key));
        await RoundAsync(store);
        await IntegrationDatabase.ExecuteAsync(
            "update public.integration_order_imports set follow_at = case when external_order_id = @order then now() end where organization_id = @id",
            ("id", store.Brand.OrganizationId), ("order", gone.Key));
        var reads = store.Shopify.ReadOnes;
        await RoundAsync(store);
        Assert.Equal(reads, store.Shopify.ReadOnes);
    }

    [IntegrationFact]
    public async Task AnAlertItWontSendDoesntCostTheOthers()
    {
        var store = await StoreAsync("same-topics");
        await IntegrationDatabase.ExecuteAsync("update public.integration_connections set webhook_ids = '{}' where organization_id = @id", ("id", store.Brand.OrganizationId));
        factory.Shopify.ForgetAlertsAndRefuse(store.Domain, "orders/edited");
        await RoundAsync(store);
        Assert.Equal(
            ["app/uninstalled", "inventory_levels/update", "orders/cancelled", "orders/create", "orders/updated", "refunds/create"],
            factory.Shopify.Webhooks(store.Domain).Select(alert => alert.Topic).Order(StringComparer.Ordinal));
        Assert.Equal(6, await IntegrationDatabase.ScalarAsync<int>(
            "select cardinality(webhook_ids) from public.integration_connections where organization_id = @id", store.Brand.OrganizationId));
        Assert.Equal(JsonValueKind.Null, (await StatusAsync(store)).GetProperty("failingSince").ValueKind);
    }

    [IntegrationFact]
    public async Task AlertsMakeItQuickAndNothingCountsOnThem()
    {
        var store = await StoreAsync("same-alert");
        using var alerts = factory.CreateClient();
        var order = store.Shopify.Place(paid: false, (Honey, 1))!;
        Assert.Equal(HttpStatusCode.OK, await PostAsync(store, alerts, "orders/create", store.Shopify.Write(order)));
        Assert.Equal("to_pack", (await HereAsync(store, order)).Text("step"));
        var first = store.Shopify.Write(order);
        store.Shopify.Pay(order);
        store.Shopify.TakeOff(order, Honey, 1);
        store.Shopify.AddItem(order, Oil, 1);

        // Not due for minutes, until Shopify says something happened.
        await IntegrationDatabase.ExecuteAsync(
            "update public.integration_connections set orders_look_at = now() + interval '5 minutes', orders_looked_at = now() - interval '1 minute' where organization_id = @id",
            ("id", store.Brand.OrganizationId));
        foreach (var topic in new[] { "orders/updated", "orders/paid", "refunds/create", "orders/edited" })
        {
            Assert.Equal(HttpStatusCode.OK, await PostAsync(store, alerts, topic, store.Shopify.Write(order)));
        }

        await Task.Delay(1_200);
        await ShopifyOrderWorker.RunDueAsync(factory.Services.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance, default);
        Assert.Equal([("Cold pressed oil", 1)], Items(await HereAsync(store, order)));

        // The first alert again, hours late, doesn't undo anything.
        Assert.Equal(HttpStatusCode.OK, await PostAsync(store, alerts, "orders/create", first));
        var here = await HereAsync(store, order);
        Assert.Equal([("Cold pressed oil", 1)], Items(here));
        Assert.Equal("paid", here.Text("paymentStatus"));

        // Without a right signature nothing is believed.
        Assert.Equal(HttpStatusCode.Unauthorized, await PostAsync(store, alerts, "orders/updated", first, secret: "wrong"));
    }

    [IntegrationFact]
    public async Task ADownStoreIsSaidOnceAndCatchesUp()
    {
        var store = await StoreAsync("same-down");
        var order = store.Shopify.Place(paid: true, (Honey, 2))!;
        await RoundAsync(store);
        store.Stock.IsDown = true;
        store.Shopify.TakeOff(order, Honey, 1);
        await RoundAsync(store);
        var status = await StatusAsync(store);
        Assert.Equal(("not_answering", true), (status.Text("error"), status.GetProperty("failingSince").ValueKind != JsonValueKind.Null));
        store.Stock.IsDown = false;

        // Someone who presses Check again doesn't have to wait for its next look.
        await store.Client.PostExpectingAsync($"{Url}/sync", new { }, HttpStatusCode.OK);
        Assert.Equal(JsonValueKind.Null, (await StatusAsync(store)).GetProperty("failingSince").ValueKind);
        Assert.Equal([("Forest honey", 1)], Items(await HereAsync(store, order)));
        await AssertBothAsync(store, honey: 19);
    }

    [IntegrationFact]
    public async Task OnlyTheirOwnPeopleDecideAndAFarmStaysAsItWas()
    {
        var store = await StoreAsync("same-who");
        var order = store.Shopify.Place(paid: true, (Honey, 1))!;
        await RoundAsync(store);
        await MoveAsync(store, order, "packed");
        store.Shopify.AddItem(order, Oil, 1);
        await RoundAsync(store);
        var here = await HereAsync(store, order);
        var seen = here.GetProperty("shop").GetProperty("look").Text("seen");

        var other = await factory.CreateBrandAsync("same-other");
        foreach (var what in new[] { "update", "leave", "tell" })
        {
            await other.Client.PostExpectingAsync($"/api/v1/orders/{here.Id()}/shop/{what}", new { seen }, HttpStatusCode.NotFound);
        }

        using var looker = await factory.MemberAsync(store.Brand, "orders", "view");
        Assert.Equal(HttpStatusCode.Forbidden, (await looker.PostAsJsonAsync($"/api/v1/orders/{here.Id()}/shop/update", new { seen })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await looker.SendAsync(new(HttpMethod.Patch, Url) { Content = JsonContent.Create(new { tellWhenSent = false }) })).StatusCode);
        using var packer = await factory.MemberAsync(store.Brand, "orders", "edit");
        await packer.PostExpectingAsync($"/api/v1/orders/{here.Id()}/shop/update", new { seen }, HttpStatusCode.OK);
        var moved = (await HereAsync(store, order)).GetProperty("history").EnumerateArray().First(e => e.Text("kind") == "moved");
        Assert.Equal(("confirmed", "Ravi"), (moved.Text("toStatus"), moved.Text("by")));

        // A farm's order comes in once, and nothing that happens there later touches it.
        var farm = await factory.CreateFarmAsync("same-farm");
        var domain = NewDomain();
        await farm.Client.SendExpectingAsync(HttpMethod.Put, Url, new { shopDomain = domain, clientId = FakeShopifyClient.ValidClientId, apiSecret = ApiSecret }, HttpStatusCode.OK);
        Assert.Equal(["app/uninstalled", "orders/create"], factory.Shopify.Topics(domain));
        Assert.Equal(JsonValueKind.Null, (await farm.Client.GetExpectingOkAsync(Url)).GetProperty("orders").ValueKind);
    }

    // Made-up days -----------------------------------------------------------------------------

    /// <summary>
    /// Customers, people in Shopify and people here do what they like, in any order, and alerts come or don't. Once
    /// everybody has answered what waits for them, both sides have the same orders and the same count.
    /// </summary>
    [IntegrationTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public async Task AnyDayEndsTheSameOnBothSides(int seed)
    {
        // Another number runs other days: SHOPIFY_DAYS=100 starts at 101.
        seed += int.Parse(Environment.GetEnvironmentVariable("SHOPIFY_DAYS") ?? "0", CultureInfo.InvariantCulture);
        var random = new Random(seed);
        var store = await StoreAsync($"day-{seed}", units: 200);
        var (log, left) = (new List<string>(), new HashSet<string>());
        var unheard = new Dictionary<string, int> { [Honey] = 0, [Oil] = 0 };
        var grown = new HashSet<string>();
        for (var step = 0; step < 60; step++)
        {
            await StepAsync(store, random, log, left, unheard, grown);
        }

        store.Stock.IsDown = store.Shopify.LosesAnswers = false;
        store.Shopify.Refuses = null;
        foreach (var held in store.Shopify.All.Where(o => o.IsOnHold))
        {
            store.Shopify.Change(held, o => o.IsOnHold = false);
        }

        for (var round = 0; round < 4; round++)
        {
            await RoundAsync(store);
            foreach (var order in store.Shopify.All)
            {
                if (await TryHereAsync(store, order) is { } open && open.GetProperty("shop").GetProperty("look") is { ValueKind: not JsonValueKind.Null } look)
                {
                    log.Add($"end: {order.Name} {look.Text("kind")}");
                    await AnswerAsync(store, order, look, random, log, left);
                }
            }
        }

        await RoundAsync(store);
        var story = string.Join("\n", log);
        foreach (var order in store.Shopify.All)
        {
            // Everything came off before we ever heard of it.
            if (await TryHereAsync(store, order) is not { } here)
            {
                Assert.Equal(0, order.Lines.Sum(l => l.Left));
                continue;
            }

            var why = $"Seed {seed}, {order.Name}, {here.Text("step")}\n{story}";
            Assert.True(here.GetProperty("shop").GetProperty("look").ValueKind == JsonValueKind.Null, why);
            if (here.Text("step") != "cancelled" && !left.Contains(order.Key))
            {
                Assert.True(order.CancelledAt is null, why);
                var theirs = order.Lines.Where(l => l.Left > 0).GroupBy(l => l.VariantId).ToDictionary(l => l.Key == Honey ? "Forest honey" : "Cold pressed oil", l => l.Sum(x => x.Left));
                var ours = Items(here).Where(i => i.Item2 > 0).GroupBy(i => i.Item1).ToDictionary(i => i.Key, i => i.Sum(x => x.Item2));
                Assert.True(theirs.OrderBy(i => i.Key).SequenceEqual(ours.OrderBy(i => i.Key)), $"{why}\nthere {Show(theirs)}, here {Show(ours)}");
                var money = await PaymentsAsync(store, order);
                var worth = Math.Max(0m, order.Now - order.Goodwill);
                Assert.True(worth == here.Money("totalAmount") - here.Money("reducedAmount"), $"{why}\nworth {worth} there, {here.Money("totalAmount")} less {here.Money("reducedAmount")} here");
                Assert.True(order.GivenBack == here.Money("refundedAmount"), $"{why}\ngiven back {order.GivenBack} there, {here.Money("refundedAmount")} here");

                // They paid in Shopify, so what goes back goes back there.
                Assert.True(money.Money("toRefund") == 0m, $"{why}\n{money}");
            }

            if (here.Text("step") == "sent" && order.CancelledAt is null && order.Lines.Sum(l => l.ToSend) > 0)
            {
                Assert.True(order.Sent.Count > 0, $"{why}\nnot sent there");
            }
        }

        // What Shopify didn't put back before we heard of the order looks like a count made there, so it's followed a minute later.
        await CompareCountsAsync(unheard);
        await AMinuteLaterAsync(store);
        await AssertBothAsync(store, store.Stock[Honey], store.Stock[Oil]);

        async Task CompareCountsAsync(Dictionary<string, int> more)
        {
            foreach (var (variant, product) in new[] { (Honey, store.HoneyId), (Oil, store.OilId) })
            {
                var size = (await store.Client.GetExpectingOkAsync($"/api/v1/stock/sizes/{product}")).GetProperty("size");
                var ours = size.Int("toSell") - size.Int("short");
                Assert.True(
                    ours == store.Stock[variant] + more[variant],
                    $"Seed {seed}, item {variant}: {ours} here, {store.Stock[variant]} there, {more[variant]} unheard\n{story}");
            }
        }

        static string Show(Dictionary<string, int> items) => string.Join(", ", items.Select(i => $"{i.Value} {i.Key}"));
    }

    private async Task StepAsync(Store store, Random random, List<string> log, HashSet<string> left, Dictionary<string, int> unheard, HashSet<string> grown)
    {
        var shopify = store.Shopify;
        var open = shopify.All.Where(o => o.CancelledAt is null && o.Lines.Sum(l => l.Left) > 0).ToList();
        var order = open.Count == 0 ? null : open[random.Next(open.Count)];
        var variant = random.Next(2) == 0 ? Honey : Oil;
        var line = order?.Lines.FirstOrDefault(l => l.VariantId == variant && l.Left > 0);
        var what = random.Next(20);
        var isHeard = order is not null && await TryHereAsync(store, order) is not null;

        // What was added and lost (or lost and added) before we took it over only shows in the count, like something
        // counted there. "-" is an order that lost something.
        var mayLose = order is not null && !(isHeard && grown.Contains(order.Key));
        void Lost(bool back)
        {
            if (!back && isHeard)
            {
                grown.Add("-" + order!.Key);
            }
        }

        if (order is null || what < 4)
        {
            var placed = shopify.Place(random.Next(4) > 0, random.Next(3) * 20m, random.Next(3) == 0
                ? [(Honey, random.Next(1, 4)), (Oil, random.Next(1, 4))]
                : [(variant, random.Next(1, 4))])!;
            log.Add($"{placed.Name} placed: {string.Join(", ", placed.Lines.Select(l => $"{l.Ordered} of {l.VariantId}"))}, paid {placed.Paid}");
            return;
        }

        switch (what)
        {
            case 4 when line is { ToSend: > 0 }:
                var off = random.Next(1, Math.Min(line.ToSend, line.Left) + 1);
                var putBack = random.Next(3) > 0 || !mayLose;
                shopify.TakeOff(order, variant, off, putBack);
                unheard[variant] += putBack || isHeard ? 0 : off;
                Lost(putBack);
                log.Add($"{order.Name} there: {off} of {variant} off, back {putBack}");
                break;
            case 5 or 6 when !(isHeard && grown.Contains("-" + order.Key)):
                var more = random.Next(1, 3);
                shopify.AddItem(order, variant, more);
                if (isHeard)
                {
                    grown.Add(order.Key);
                }

                log.Add($"{order.Name} there: {more} of {variant} added");
                break;
            case 7 when order.Paid > order.GivenBack && line is not null:
                var some = random.Next(1, line.Left + 1);
                var (returned, worth) = (random.Next(2) == 0 || !mayLose, Math.Round(line.Each * some, 2));
                if (order.Paid - order.GivenBack >= worth)
                {
                    shopify.GiveBack(order, null, back: returned, items: (variant, some));
                    unheard[variant] += returned || isHeard ? 0 : some;
                    Lost(returned);
                    log.Add($"{order.Name} there: {some} of {variant} refunded, back {returned}");
                }

                break;
            case 8 when order.Paid - order.GivenBack > 10m && order.Now - order.Goodwill > 10m:
                shopify.GiveBack(order, 10m);
                log.Add($"{order.Name} there: 10 rupees back");
                break;
            case 9:
                var restock = random.Next(2) == 0 || !mayLose;
                foreach (var one in order.Lines.Where(_ => !restock && !isHeard))
                {
                    unheard[one.VariantId] += one.Left;
                }

                shopify.Cancel(order, back: restock);
                log.Add($"{order.Name} there: cancelled, back {restock}");
                break;
            case 10 when order.Lines.Sum(l => l.ToSend) > 0 && !order.IsOnHold:
                shopify.Send(order, "DTDC", $"S{random.Next(1000)}");
                log.Add($"{order.Name} there: sent");
                break;
            case 11:
                shopify.Pay(order);
                log.Add($"{order.Name} there: paid");
                break;
            case 12 or 13 or 14 or 15:
                if (await TryHereAsync(store, order) is not { } here)
                {
                    break;
                }

                var look = here.GetProperty("shop").GetProperty("look");
                if (look.ValueKind != JsonValueKind.Null && random.Next(2) == 0)
                {
                    await AnswerAsync(store, order, look, random, log, left);
                    break;
                }

                var next = here.Text("step") switch { "to_pack" => "packed", "packed" => "out_for_delivery", "sent" => random.Next(3) == 0 ? "delivered" : "back", _ => null };
                if (next == "back")
                {
                    var back = await store.Client.PostAsJsonAsync($"/api/v1/orders/{here.Id()}/back", new { status = here.Text("status") });
                    log.Add($"{order.Name} here: back, {back.StatusCode}");
                }
                else if (next is not null)
                {
                    var moved = await store.Client.PostAsJsonAsync(
                        $"/api/v1/orders/{here.Id()}/status", new { status = next, courierName = "Delhivery", trackingNumber = $"H{random.Next(1000)}", packAnyway = true });
                    log.Add($"{order.Name} here: {next}, {moved.StatusCode}");
                }

                break;
            case 16:
                if (await TryHereAsync(store, order) is { } open2 && open2.Text("step") is "to_pack" or "packed" or "sent" && random.Next(3) == 0)
                {
                    // Cancelled here is never told, so the two differ until someone cancels it there.
                    var id = (await HereAsync(store, order)).Id();
                    var itemsCameBack = (await HereAsync(store, order)).Text("step") == "sent" && random.Next(2) == 0;
                    await store.Client.PostExpectingAsync($"/api/v1/orders/{id}/cancel", new { reason = "Other", itemsCameBack }, HttpStatusCode.OK);
                    left.Add(order.Key);
                    log.Add($"{order.Name} here: cancelled, came back {itemsCameBack}");
                }

                break;
            case 17:
                store.Stock.IsDown = random.Next(3) == 0;
                shopify.LosesAnswers = !store.Stock.IsDown && random.Next(3) == 0;
                shopify.Refuses = random.Next(4) == 0 ? "No." : null;
                log.Add($"down {store.Stock.IsDown}, loses answers {shopify.LosesAnswers}, refuses {shopify.Refuses is not null}");
                break;
            default:
                await RoundAsync(store, hurry: random.Next(3) > 0);
                log.Add("round");
                if (!store.Stock.IsDown)
                {
                    foreach (var key in grown.ToList())
                    {
                        var one = await HereAsync(store, shopify.All.Single(o => o.Key == key.TrimStart('-')));
                        if (one.GetProperty("shop").GetProperty("look").ValueKind == JsonValueKind.Null)
                        {
                            grown.Remove(key);
                        }
                    }
                }

                break;
        }
    }

    private async Task AnswerAsync(Store store, Order order, JsonElement look, Random random, List<string> log, HashSet<string> left)
    {
        var what = look.GetProperty("canUpdate").GetBoolean() && random.Next(2) == 0 ? "update" : "leave";
        var id = (await HereAsync(store, order)).Id();
        var answer = await store.Client.PostAsJsonAsync($"/api/v1/orders/{id}/shop/{what}", new { seen = look.Text("seen") });
        log.Add($"{order.Name} here: {look.Text("kind")}, {what}, {answer.StatusCode}");
        Assert.True(answer.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict, $"{await answer.Content.ReadAsStringAsync()}\n{string.Join("\n", log)}");
        if (what == "leave" && answer.IsSuccessStatusCode)
        {
            left.Add(order.Key);
        }
    }

    [IntegrationFact]
    public async Task WhatIsShownAlwaysFitsTheOrder()
    {
        var store = await StoreAsync("same-fits");
        var (one, two) = (store.Shopify.Place(paid: true, (Honey, 1), (Oil, 1))!, store.Shopify.Place(paid: true, (Honey, 1))!);
        await RoundAsync(store);
        foreach (var order in new[] { one, two })
        {
            await MoveAsync(store, order, "packed");
            store.Shopify.TakeOff(order, Honey, 1);
        }

        await RoundAsync(store);
        var look = (await HereAsync(store, one)).GetProperty("shop").GetProperty("look");
        Assert.Equal((true, false), (look.GetProperty("canUpdate").GetBoolean(), look.GetProperty("empties").GetBoolean()));
        look = (await HereAsync(store, two)).GetProperty("shop").GetProperty("look");
        Assert.Equal((true, true), (look.GetProperty("canUpdate").GetBoolean(), look.GetProperty("empties").GetBoolean()));

        // Nothing of it is left, so the same as there is cancelled.
        await ChooseAsync(store, two, "update");
        Assert.Equal("cancelled", (await HereAsync(store, two)).Text("step"));

        // Sent meanwhile, so what was shown doesn't fit any more, and it's gone everywhere before Shopify is asked again.
        await MoveAsync(store, one, "out_for_delivery");
        Assert.Equal(JsonValueKind.Null, (await HereAsync(store, one)).GetProperty("shop").GetProperty("look").ValueKind);
        Assert.DoesNotContain("changed", await LooksAsync(store));
        Assert.Equal(0, (await StatusAsync(store)).GetProperty("needs").GetArrayLength());

        // A store without a location isn't followed, so nothing can be answered there.
        store.Shopify.AddItem(one, Oil, 1);
        await RoundAsync(store);
        Assert.Contains("added", await LooksAsync(store));
        await IntegrationDatabase.ExecuteAsync(
            "update public.integration_connections set location_id = null, location_name = null, stock_shared_at = null where organization_id = @id", ("id", store.Brand.OrganizationId));
        Assert.DoesNotContain("added", await LooksAsync(store));
        Assert.Equal(JsonValueKind.Null, (await HereAsync(store, one)).GetProperty("shop").GetProperty("look").ValueKind);
    }

    [IntegrationFact]
    public async Task WhatShopifyKeptIsKnownOnceSomethingCameOff()
    {
        var store = await StoreAsync("same-kept");
        var order = store.Shopify.Place(paid: true, (Honey, 3))!;
        await RoundAsync(store);
        async Task<decimal?> KeptAsync() => (await HereAsync(store, order)).GetProperty("shop").GetProperty("kept") is { ValueKind: JsonValueKind.Number } kept ? kept.GetDecimal() : null;
        Assert.Null(await KeptAsync());

        // One came off and nobody gave the money back.
        store.Shopify.TakeOff(order, Honey, 1);
        await RoundAsync(store);
        Assert.Equal((200m, 300m), ((await HereAsync(store, order)).Money("totalAmount"), await KeptAsync()));
        store.Shopify.GiveBack(order, 100m);
        await RoundAsync(store);
        Assert.Equal(200m, await KeptAsync());
    }

    // Helpers -------------------------------------------------------------------------------

    private static Task<long> CountAsync(Store store) => IntegrationDatabase.ScalarAsync<long>(
        "select count(*) from public.integration_order_imports where organization_id = @id and status = 'imported'", store.Brand.OrganizationId);

    private static async Task<List<string?>> LooksAsync(Store store) =>
        [.. (await store.Client.GetExpectingOkAsync("/api/v1/orders/list")).GetProperty("items").EnumerateArray().Select(row => row.GetProperty("shopLook").GetString())];

    private static async Task<JsonElement> TellAgainAsync(Store store, Order order) =>
        await store.Client.PostExpectingAsync($"/api/v1/orders/{(await HereAsync(store, order)).Id()}/shop/tell", new { }, HttpStatusCode.OK);

    private static async Task NumberAsync(Store store, Order order, string number) => await store.Client.SendExpectingAsync(
        HttpMethod.Patch, $"/api/v1/orders/{(await HereAsync(store, order)).Id()}", new { courierName = "DTDC", trackingNumber = number }, HttpStatusCode.OK);

    private async Task<Store> StoreAsync(string label, int units = 20)
    {
        var brand = await factory.CreateBrandAsync(label);
        var domain = NewDomain();
        var (stock, orders) = (factory.Shopify.Stock(domain), factory.Shopify.Orders(domain));
        (stock[Honey], stock[Oil]) = (units, units);
        await brand.Client.SendExpectingAsync(
            HttpMethod.Put, Url, new { shopDomain = domain, clientId = FakeShopifyClient.ValidClientId, apiSecret = ApiSecret, locationId = "501" }, HttpStatusCode.OK);
        factory.Shopify.Sells(domain, Item(Honey, "Forest honey", "500 g"), Item(Oil, "Cold pressed oil", "1 L"));
        await ReadAsync(brand);
        var (honey, oil) = (await SizeAsync(brand, "Forest honey", "500 g"), await SizeAsync(brand, "Cold pressed oil", "1 L"));
        await brand.Client.PostExpectingAsync(
            $"{Url}/items/link", new { links = new[] { new { variantId = Honey, productId = honey }, new { variantId = Oil, productId = oil } } }, HttpStatusCode.OK);
        await brand.Client.PostExpectingAsync($"{Url}/stock/on", new { }, HttpStatusCode.OK);
        return new(brand, domain, honey, oil, stock, orders);
    }

    /// <summary>One round of both jobs for this store.</summary>
    /// <param name="hurry">What waits a moment or for its next try is due now too.</param>
    /// <summary>Nothing happens for a minute, so a count that still differs is one that somebody made.</summary>
    private async Task AMinuteLaterAsync(Store store)
    {
        for (var round = 0; round < 2; round++)
        {
            await IntegrationDatabase.ExecuteAsync("""
                update public.integration_shop_items i set stock_off_since = stock_off_since - interval '1 minute'
                from public.integration_connections c where c.id = i.connection_id and c.organization_id = @id;
                update public.integration_order_imports set received_at = received_at - interval '1 minute' where organization_id = @id;
                """, ("id", store.Brand.OrganizationId));
            await RoundAsync(store);
        }
    }

    private async Task RoundAsync(Store store, bool hurry = true)
    {
        await IntegrationDatabase.ExecuteAsync(
            "update public.integration_connections set orders_look_at = now(), stock_look_at = now() where organization_id = @id", ("id", store.Brand.OrganizationId));
        if (hurry)
        {
            await IntegrationDatabase.ExecuteAsync("""
                update public.integration_order_imports set follow_at = now() where organization_id = @id and follow_at is not null;
                update public.integration_order_sends set tell_at = now() where organization_id = @id and tell_at is not null;
                update public.integration_stock_requests set try_at = now() where organization_id = @id and answered_at is null;
                """, ("id", store.Brand.OrganizationId));
        }

        var scopes = factory.Services.GetRequiredService<IServiceScopeFactory>();
        await ShopifyOrderWorker.RunDueAsync(scopes, NullLogger.Instance, default);
        await ShopifyStockWorker.RunDueAsync(scopes, factory.Services.GetRequiredService<ShopifyStockBell>(), NullLogger.Instance, default);
    }

    private static async Task<JsonElement?> TryHereAsync(Store store, Order order) =>
        await IntegrationDatabase.ScalarAsync<long>(
            "select count(sales_order_id) from public.integration_order_imports where organization_id = @id and external_order_id = @order",
            ("id", store.Brand.OrganizationId), ("order", order.Key)) == 0 ? null : await HereAsync(store, order);

    private static async Task<JsonElement> HereAsync(Store store, Order order) =>
        await store.Client.GetExpectingOkAsync($"/api/v1/orders/{await IntegrationDatabase.ScalarAsync<Guid>(
            "select sales_order_id from public.integration_order_imports where organization_id = @id and external_order_id = @order",
            ("id", store.Brand.OrganizationId), ("order", order.Key))}");

    private static async Task<JsonElement> PaymentsAsync(Store store, Order order) =>
        await store.Client.GetExpectingOkAsync($"/api/v1/orders/{(await HereAsync(store, order)).Id()}/payments");

    private static async Task<JsonElement> StatusAsync(Store store) => (await store.Client.GetExpectingOkAsync(Url)).GetProperty("orders");

    private static async Task MoveAsync(Store store, Order order, string status, object? more = null)
    {
        var body = new Dictionary<string, object?> { ["status"] = status };
        foreach (var (name, value) in JsonSerializer.SerializeToElement(more ?? new { }).EnumerateObject().Select(p => (p.Name, p.Value)))
        {
            body[name] = value;
        }

        await store.Client.PostExpectingAsync($"/api/v1/orders/{(await HereAsync(store, order)).Id()}/status", body, HttpStatusCode.OK);
    }

    private static async Task BackAsync(Store store, Order order)
    {
        var here = await HereAsync(store, order);
        await store.Client.PostExpectingAsync($"/api/v1/orders/{here.Id()}/back", new { status = here.Text("status") }, HttpStatusCode.OK);
    }

    private static async Task ChooseAsync(Store store, Order order, string what)
    {
        var here = await HereAsync(store, order);
        await store.Client.PostExpectingAsync(
            $"/api/v1/orders/{here.Id()}/shop/{what}", new { seen = here.GetProperty("shop").GetProperty("look").Text("seen") }, HttpStatusCode.OK);
    }

    /// <summary>Its products, and how many of each are still on it.</summary>
    private static List<(string, int)> Items(JsonElement here) =>
        [.. here.GetProperty("lines").EnumerateArray()
            .Select(l => (l.Text("productName").Split(',')[0], l.Int("quantityOrdered") - l.Int("refundedQuantity")))];

    private static async Task AssertBothAsync(Store store, int? honey = null, int? oil = null)
    {
        foreach (var (variant, product, left) in new[] { (Honey, store.HoneyId, honey), (Oil, store.OilId, oil) }.Where(one => one.Item3 is not null))
        {
            var size = (await store.Client.GetExpectingOkAsync($"/api/v1/stock/sizes/{product}")).GetProperty("size");
            Assert.Equal((variant, left, left), (variant, size.Int("toSell") - size.Int("short"), store.Stock[variant]));
        }
    }

    private static Task AssertShopifyAsync(Store store, int? honey = null, int? oil = null)
    {
        Assert.Equal((honey ?? store.Stock[Honey], oil ?? store.Stock[Oil]), (store.Stock[Honey], store.Stock[Oil]));
        return Task.CompletedTask;
    }

    private static string NewDomain() => $"same-{Guid.NewGuid():N}"[..20] + ".myshopify.com";

    private static ShopifyShopItem Item(string id, string title, string? size) => new(
        id, $"9{id}", $"8{id}", ShopifyOrder.LineKey(null, id, title), title, size, null, null, null, false, true, false);

    private static async Task ReadAsync(TestFarm brand)
    {
        var answer = await brand.Client.PostExpectingAsync($"{Url}/items/refresh", new { }, HttpStatusCode.OK);
        while (!answer.GetProperty("done").GetBoolean())
        {
            answer = await brand.Client.PostExpectingAsync(
                $"{Url}/items/refresh", new { run = answer.GetProperty("run").GetGuid(), cursor = answer.Text("cursor") }, HttpStatusCode.OK);
        }
    }

    private static async Task<HttpStatusCode> PostAsync(Store store, HttpClient client, string topic, JsonElement payload, string secret = ApiSecret)
    {
        var connectionId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.integration_connections where organization_id = @id and provider = 'shopify'", store.Brand.OrganizationId);
        var body = Encoding.UTF8.GetBytes(payload.GetRawText());
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Url}/webhooks/{connectionId}") { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Add("X-Shopify-Topic", topic);
        request.Headers.Add("X-Shopify-Shop-Domain", store.Domain);
        request.Headers.Add("X-Shopify-Hmac-Sha256", Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body)));
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }
}

internal static class OrderJson
{
    public static decimal Money(this JsonElement owner, string property) => owner.GetProperty(property).GetDecimal();

    public static int Int(this JsonElement owner, string property) => owner.GetProperty(property).GetInt32();
}
