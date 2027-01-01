using System.Diagnostics;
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

namespace MicroFarmManager.IntegrationTests;

/// <summary>One stock count for a brand and its Shopify store, whoever sells and whatever breaks.</summary>
[Collection(ApiCollection.Name)]
public sealed class ShopifyStockTests(ApiFactory factory)
{
    private const string Url = "/api/v1/integrations/shopify";
    private const string ApiSecret = "shpss_integration_secret";
    private const string Honey = "11";

    private static readonly string[] EveryTopic =
    [
        "app/uninstalled", "fulfillments/create", "fulfillments/update", "inventory_levels/update", "orders/cancelled", "orders/create",
        "orders/edited", "orders/updated", "refunds/create",
    ];

    /// <summary>A brand with honey on Shiso and in its own Shopify store.</summary>
    private sealed record Store(Shop Shop, string Domain, FakeShopifyStock Shopify)
    {
        public TestFarm Brand => Shop.Brand;
    }

    [IntegrationFact]
    public async Task EveryNumberShowsBeforeItChangesAndThenBothAreTheSame()
    {
        var store = await StoreAsync("one-on", shopify: 9, here: 12);
        var (brand, shopify) = (store.Brand, store.Shopify);
        var oil = await LinkedAsync(store, "12", "Cold pressed oil", "1 L", 14);
        var box = await LinkedAsync(store, "13", "Gift box", null, 0);
        shopify.DoesNotCount("13");

        var review = await brand.Client.PostExpectingAsync($"{Url}/stock/review", new { }, HttpStatusCode.OK);
        Assert.True(review.GetProperty("ready").GetBoolean());
        Assert.Equal(
            [("Cold pressed oil", null, 14, 14), ("Forest honey", 12, 9, 9)],
            review.GetProperty("sizes").EnumerateArray().Select(s => (
                s.Text("product"), s.GetProperty("here").ValueKind == JsonValueKind.Null ? null : (int?)s.GetProperty("here").GetInt32(),
                s.GetProperty("shopify").GetInt32(), s.GetProperty("willBe").GetInt32())));
        var leftOut = Assert.Single(review.GetProperty("leftOut").EnumerateArray());
        Assert.Equal(("Gift box", "not_counted"), (leftOut.Text("product"), leftOut.Text("why")));
        await AssertNumbersAsync(brand, store.Shop.ProductId, 12, 0, 12);

        var on = await TurnOnAsync(brand);
        Assert.Equal((true, 2, 0), (on.GetProperty("isShared").GetBoolean(), on.GetProperty("sizes").GetInt32(), on.GetProperty("keepBack").GetInt32()));
        Assert.Equal("not_counted", Assert.Single(on.GetProperty("needs").EnumerateArray()).Text("kind"));
        await AssertNumbersAsync(brand, store.Shop.ProductId, 9, 0, 9);
        await AssertNumbersAsync(brand, oil, 14, 0, 14);
        Assert.Equal((9, 14), (shopify[Honey], shopify["12"]));
        Assert.Equal(EveryTopic, factory.Shopify.Topics(store.Domain));

        // The stock pages know it, and nobody can stop counting or undo what Shopify did.
        var page = await brand.Client.GetExpectingOkAsync($"/api/v1/stock/sizes/{store.Shop.ProductId}");
        Assert.True(page.GetProperty("size").GetProperty("isShared").GetBoolean());
        Assert.False((await brand.Client.GetExpectingOkAsync($"/api/v1/stock/sizes/{box}")).GetProperty("size").GetProperty("isShared").GetBoolean());
        Assert.False((await brand.Client.GetExpectingOkAsync("/api/v1/stock")).GetProperty("sellsOnShopify").GetBoolean());
        var line = (await HistoryAsync(brand, store.Shop.ProductId))[0];
        Assert.Equal(("shopify", -3, 9, false), (line.Text("kind"), line.GetProperty("units").GetInt32(), line.GetProperty("inHand").GetInt32(), line.GetProperty("canUndo").GetBoolean()));
        var refused = await brand.Client.SendExpectingAsync(
            HttpMethod.Post, $"/api/v1/stock/sizes/{store.Shop.ProductId}/stop", new { }, HttpStatusCode.Conflict);
        Assert.Equal("shared_with_shopify", refused.Text("code"));

        var twice = await brand.Client.PostExpectingAsync($"{Url}/stock/on", new { }, HttpStatusCode.Conflict);
        Assert.Equal("already_shared", twice.Text("code"));
    }

    [IntegrationFact]
    public async Task OnlyAReadyStoreCanShare()
    {
        var store = await StoreAsync("one-ready", shopify: 5, here: 5);
        var brand = store.Brand;

        factory.Shopify.Allow(store.Domain, [.. ShopifyPermissions.Needed.Except(["write_inventory"])]);
        var missing = await brand.Client.PostExpectingAsync($"{Url}/stock/on", new { }, HttpStatusCode.BadRequest);
        Assert.Equal(("permissions", "write_inventory"), (missing.Text("code"), missing.GetProperty("missing")[0].GetString()));
        factory.Shopify.Allow(store.Domain, ShopifyPermissions.Needed);

        store.Shopify.IsDown = true;
        Assert.Equal("not_answering", (await brand.Client.PostExpectingAsync($"{Url}/stock/review", new { }, HttpStatusCode.BadGateway)).Text("code"));
        store.Shopify.IsDown = false;

        // Someone who only packs orders can't, and neither can another brand.
        using var packer = await factory.MemberAsync(brand, "orders", "edit");
        Assert.Equal(HttpStatusCode.Forbidden, (await packer.PostAsJsonAsync($"{Url}/stock/on", new { })).StatusCode);
        var other = await factory.CreateBrandAsync("one-other");
        await other.Client.PostExpectingAsync($"{Url}/stock/on", new { }, HttpStatusCode.NotFound);

        // Everything else needs it to be on.
        Assert.Equal("not_shared", (await brand.Client.PostExpectingAsync($"{Url}/stock/pause", new { }, HttpStatusCode.Conflict)).Text("code"));

        // A farm counts its stock on its own page.
        var farm = await factory.CreateFarmAsync("one-farm");
        await ConnectAsync(farm, NewDomain());
        Assert.Equal("farm_stock", (await farm.Client.PostExpectingAsync($"{Url}/stock/review", new { }, HttpStatusCode.Forbidden)).Text("code"));
    }

    [IntegrationFact]
    public async Task SalesEverywhereAndChangesOnBothSidesEndUpTheSame()
    {
        var store = await SharedAsync("one-day", 5);
        var (brand, shopify, productId) = (store.Brand, store.Shopify, store.Shop.ProductId);
        using var alerts = factory.CreateClient();

        // Someone buys 1 on Shopify.
        await BuyOnShopifyAsync(store, alerts, 1);
        await AssertBothAsync(store, 4);

        // Two in the app. Shopify knows before the order is saved.
        var asha = await factory.ShopperAsync();
        var key = Guid.NewGuid();
        var placed = await asha.Client.PostExpectingAsync("/api/v1/app/checkout", Checkout(store.Shop, asha, 2, "cod", key), HttpStatusCode.Created);
        Assert.Equal(2, shopify[Honey]);
        // Five on the shelf: one kept for the Shopify order still to pack, and two for this one.
        await AssertNumbersAsync(brand, productId, 5, 3, 2);

        // The same tap again takes nothing more, and the job has nothing to add.
        await asha.Client.PostExpectingAsync("/api/v1/app/checkout", Checkout(store.Shop, asha, 2, "cod", key), HttpStatusCode.OK);
        await RoundAsync();
        Assert.Equal(2, shopify[Honey]);

        // A new total has to be seen first, so nothing is taken from Shopify for it.
        var (asked, stale) = (shopify.Changes, Checkout(store.Shop, asha, 1, "cod", Guid.NewGuid(), expectedTotal: 1));
        var changed = await asha.Client.PostExpectingAsync("/api/v1/app/checkout", stale, HttpStatusCode.Conflict);
        Assert.Equal(("total_changed", asked, 2), (changed.Text("code"), shopify.Changes, shopify[Honey]));

        // More than there is: refused before Shopify hears anything.
        var tooMany = await asha.Client.PostExpectingAsync(
            "/api/v1/app/checkout", Checkout(store.Shop, asha, 3, "cod", Guid.NewGuid()), HttpStatusCode.Conflict);
        Assert.Contains("Only 2 of Forest honey, 500 g are left.", tooMany.GetRawText(), StringComparison.Ordinal);

        // Nobody pays for this one, so it comes back on both sides.
        var unpaid = await asha.Client.PostExpectingAsync(
            "/api/v1/app/checkout", Checkout(store.Shop, asha, 1, "online", Guid.NewGuid()), HttpStatusCode.Created);
        Assert.Equal(1, shopify[Honey]);
        await TimeRunsOutAsync(unpaid.GetProperty("orderId").GetGuid());
        await RoundAsync();
        await AssertBothAsync(store, 2);

        // 20 jars come in here, and staff cancel an order.
        await ReceiveAsync(brand, productId, 20);
        await StatusAsync(brand, placed.GetProperty("orderId").GetGuid(), "cancelled");
        await RoundAsync();
        await AssertBothAsync(store, 24);

        // Someone counts them in Shopify, a while after its last order. It's followed once it's still so a minute later.
        await AMinuteLaterAsync(store);
        shopify[Honey] = 18;
        await HearAsync(store, alerts, 18);
        await RoundAsync(store);
        await AssertNumbersAsync(brand, productId, 25, 1, 24);
        await AMinuteLaterAsync(store);
        await AssertBothAsync(store, 18);
        Assert.Equal(("shopify", -6), ((await HistoryAsync(brand, productId))[0].Text("kind"), (await HistoryAsync(brand, productId))[0].GetProperty("units").GetInt32()));

        // A Shopify order that leaves the shop is off the shelf here, and says where it was sold.
        var sold = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.sales_orders where organization_id = @id and channel = 'shopify'", brand.OrganizationId);
        foreach (var step in new[] { "packed", "out_for_delivery" })
        {
            await StatusAsync(brand, sold, step);
        }

        var left = (await HistoryAsync(brand, productId))[0];
        Assert.Equal(("sent", "shopify"), (left.Text("kind"), left.Text("channel")));
        await RoundAsync(store);
        await AssertBothAsync(store, 18);
    }

    /// <summary>The same item, wanted by everyone at the same moment.</summary>
    [IntegrationFact]
    public async Task TheLastOneIsNeverSoldTwice()
    {
        var store = await SharedAsync("one-last", 1);
        var (brand, shopify, productId) = (store.Brand, store.Shopify, store.Shop.ProductId);
        shopify.Delay = TimeSpan.FromMilliseconds(15);
        var customer = await brand.CreateCustomerAsync();
        var shoppers = new List<Shopper>();
        for (var i = 0; i < 18; i++)
        {
            shoppers.Add(await factory.ShopperAsync());
        }

        using var alerts = factory.CreateClient();
        var total = 0;
        for (var round = 1; round <= 4; round++)
        {
            var left = shopify[Honey];
            async Task<int> AppAsync(Shopper who)
            {
                using var answer = await who.Client.PostAsJsonAsync("/api/v1/app/checkout", Checkout(store.Shop, who, 1, "cod", Guid.NewGuid()));
                Assert.True(answer.StatusCode is HttpStatusCode.Created or HttpStatusCode.Conflict, await answer.Content.ReadAsStringAsync());
                return answer.StatusCode == HttpStatusCode.Created ? 1 : 0;
            }

            async Task<int> StaffAsync()
            {
                using var answer = await brand.Client.PostAsJsonAsync("/api/v1/orders", StaffOrder(customer, productId, 1));
                Assert.True(answer.StatusCode is HttpStatusCode.Created or HttpStatusCode.Conflict, await answer.Content.ReadAsStringAsync());
                return answer.StatusCode == HttpStatusCode.Created ? 1 : 0;
            }

            async Task<int> ShopifyAsync(int after)
            {
                await Task.Delay(after);
                return await BuyOnShopifyAsync(store, alerts, 1) ? 1 : 0;
            }

            async Task<int> JobAsync(int after)
            {
                await Task.Delay(after);
                await RoundAsync(store);
                return 0;
            }

            var sold = (await Task.WhenAll([
                .. shoppers.Select(AppAsync),
                .. Enumerable.Range(0, 16).Select(_ => StaffAsync()),
                .. Enumerable.Range(0, 16).Select(i => ShopifyAsync(i * 4)),
                .. Enumerable.Range(0, 3).Select(i => JobAsync(i * 40)),
            ])).Sum();

            Assert.True(sold <= left, $"Round {round}: {left} left and {sold} sold.");
            total += sold;
            await SettleAsync(store);
            Assert.Equal(0, await ShortAsync(brand, productId));
            await AssertBothAsync(store, left - sold);

            // One more comes in for the next round, and three for the one after.
            var more = round == 2 ? 3 : 1;
            await ReceiveAsync(brand, productId, more);
            await RoundAsync();
            await AssertBothAsync(store, left - sold + more);
        }

        // Nobody is turned away for good: someone who tries again gets it.
        Assert.InRange(total, 1, 6);
        var orders = await IntegrationDatabase.ScalarAsync<long>("""
            select sum(l.quantity_ordered) from public.sales_order_lines l join public.sales_orders o on o.id = l.sales_order_id
            where l.product_id = @id and o.status <> 'cancelled'
            """, productId);
        Assert.Equal(total, orders);
    }

    [IntegrationFact]
    public async Task StaffCanStillAddWhatIsShortOnceTheyHaveSeenIt()
    {
        var store = await SharedAsync("one-short", 2);
        var (brand, shopify, productId) = (store.Brand, store.Shopify, store.Shop.ProductId);
        var customer = await brand.CreateCustomerAsync();

        var refused = await brand.Client.PostExpectingAsync("/api/v1/orders", StaffOrder(customer, productId, 3), HttpStatusCode.Conflict);
        Assert.Equal(("not_enough", "Only 2 of Forest honey, 500 g are left."), (refused.Text("code"), refused.Text("detail")));
        Assert.Equal(2, shopify[Honey]);

        var order = await brand.Client.PostExpectingAsync("/api/v1/orders", StaffOrder(customer, productId, 3, acceptsShort: true), HttpStatusCode.Created);
        Assert.Equal(-1, shopify[Honey]);
        var need = Assert.Single((await StockAsync(brand)).GetProperty("needs").EnumerateArray());
        Assert.Equal(("short", 1, order.Id()), (need.Text("kind"), need.GetProperty("units").GetInt32(), need.GetProperty("orderId").GetGuid()));
        await SettleAsync(store);
        Assert.Equal(-1, shopify[Honey]);

        // Two more come in: one for that order, one to sell.
        await ReceiveAsync(brand, productId, 2);
        await RoundAsync();
        await AssertBothAsync(store, 1);
        Assert.Empty((await StockAsync(brand)).GetProperty("needs").EnumerateArray());

        // Shopify just sold it, and its order isn't here yet. Shopify's word counts.
        Assert.True(shopify.Sell(Honey));
        var late = await brand.Client.PostExpectingAsync("/api/v1/orders", StaffOrder(customer, productId, 1), HttpStatusCode.Conflict);
        Assert.Equal("Forest honey, 500 g is sold out.", late.Text("detail"));
        await RoundAsync();
        Assert.Equal(0, shopify[Honey]);
    }

    [IntegrationFact]
    public async Task OrdersGoOnWhenShopifyIsSlowOrDownAndNothingCountsTwice()
    {
        var store = await SharedAsync("one-down", 20);
        var (brand, shopify, productId) = (store.Brand, store.Shopify, store.Shop.ProductId);
        var customer = await brand.CreateCustomerAsync();
        Task<JsonElement> SellAsync() => brand.Client.PostExpectingAsync("/api/v1/orders", StaffOrder(customer, productId, 1), HttpStatusCode.Created);

        // It did it, and the answer got lost.
        shopify.LosesAnswers = true;
        await SellAsync();
        Assert.Equal(19, shopify[Honey]);
        Assert.Equal("not_answering", (await StockAsync(brand)).Text("error"));
        shopify.LosesAnswers = false;
        await SettleAsync(store);
        await AssertBothAsync(store, 19);
        Assert.Equal(JsonValueKind.Null, (await StockAsync(brand)).GetProperty("error").ValueKind);

        // It takes longer than anyone should wait.
        shopify.Delay = TimeSpan.FromSeconds(6);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await SellAsync();
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(2.5), TimeSpan.FromSeconds(5));
        shopify.Delay = TimeSpan.Zero;
        await SettleAsync(store);
        await AssertBothAsync(store, 18);

        // It's gone for an hour. The first ones wait for it, and then nobody does.
        shopify.IsDown = true;
        await SellAsync();
        await IntegrationDatabase.ExecuteAsync(
            "update public.integration_connections set stock_failing_since = now() - interval '1 minute' where organization_id = @id and provider = 'shopify'", ("id", brand.OrganizationId));
        var asked = await RequestsAsync(brand);
        await SellAsync();
        Assert.Equal(asked, await RequestsAsync(brand));
        await ReceiveAsync(brand, productId, 5);
        await RoundAsync(store);
        Assert.Equal(18, shopify[Honey]);
        Assert.NotEqual(JsonValueKind.Null, (await StockAsync(brand)).GetProperty("failingSince").ValueKind);

        shopify.IsDown = false;
        await SettleAsync(store);
        await AssertBothAsync(store, 21);
        Assert.Equal(JsonValueKind.Null, (await StockAsync(brand)).GetProperty("failingSince").ValueKind);
    }

    /// <summary>Nothing of ours runs for an hour: no alerts arrive, no job, and a checkout stopped halfway.</summary>
    [IntegrationFact]
    public async Task AfterAnHourWithOurServerOffBothMatchAgain()
    {
        var store = await SharedAsync("one-off", 30);
        var (brand, shopify, productId) = (store.Brand, store.Shopify, store.Shop.ProductId);
        using var alerts = factory.CreateClient();

        // We stopped between asking Shopify and saving the order.
        var half = JsonSerializer.Deserialize<JsonElement>(await IntegrationDatabase.ScalarAsync<string>(
            "select private.start_shop_take(@id, gen_random_uuid(), array[@product], array[4])::text", ("id", brand.OrganizationId), ("product", productId)));
        await factory.Shopify.ChangeStockAsync(
            store.Domain, FakeShopifyClient.ValidToken, half.GetProperty("request_id").GetGuid(), "501", "other", [new(Honey, $"8{Honey}", -4)], default);
        await IntegrationDatabase.ExecuteAsync(
            "update public.integration_stock_requests set created_at = created_at - interval '1 hour', try_at = now() where organization_id = @id",
            ("id", brand.OrganizationId));
        Assert.Equal(26, shopify[Honey]);

        // Meanwhile Shopify sells 7, someone there adds 3, and its alerts go nowhere.
        for (var i = 0; i < 7; i++)
        {
            Assert.True(await BuyOnShopifyAsync(store, null, 1));
        }

        shopify[Honey] += 3;
        factory.Shopify.ForgetWebhooks(store.Domain);
        await IntegrationDatabase.ExecuteAsync(
            "update public.integration_connections set stock_looked_at = now() - interval '1 hour' where organization_id = @id and provider = 'shopify'", ("id", brand.OrganizationId));
        Assert.Equal(22, shopify[Honey]);

        await SettleAsync(store);
        await AssertBothAsync(store, 26);
        Assert.Equal(7L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.sales_orders where organization_id = @id and channel = 'shopify'", brand.OrganizationId));
        Assert.Equal(EveryTopic, factory.Shopify.Topics(store.Domain));
    }

    [IntegrationFact]
    public async Task AnAlertOnlyBringsALookForwardWhenTheNumberIsWrong()
    {
        var store = await SharedAsync("one-alert", 10);
        var (brand, shopify) = (store.Brand, store.Shopify);
        using var alerts = factory.CreateClient();
        await RoundAsync(store);
        await IntegrationDatabase.ExecuteAsync(
            "update public.integration_connections set stock_looked_at = now() - interval '1 minute' where organization_id = @id and provider = 'shopify'", ("id", brand.OrganizationId));
        Task<double> SecondsAsync() => IntegrationDatabase.ScalarAsync<double>(
            "select extract(epoch from stock_look_at - now())::float8 from public.integration_connections where organization_id = @id and provider = 'shopify'", brand.OrganizationId);
        Assert.InRange(await SecondsAsync(), 200, 300);

        await HearAsync(store, alerts, 10);
        await HearAsync(store, alerts, 3, location: "502");
        await HearAsync(store, alerts, 3, item: "999");
        Assert.InRange(await SecondsAsync(), 200, 300);

        await HearAsync(store, alerts, 3);
        Assert.InRange(await SecondsAsync(), 0, 6);

        // It was old news: by now Shopify says 10 again, so nothing changes here.
        await RoundAsync(store);
        await AMinuteLaterAsync(store);
        await AssertBothAsync(store, 10);
    }

    [IntegrationFact]
    public async Task PausingStopsBothWaysAndForgetsNothing()
    {
        var store = await SharedAsync("one-pause", 10);
        var (brand, shopify, productId) = (store.Brand, store.Shopify, store.Shop.ProductId);
        var customer = await brand.CreateCustomerAsync();
        using var alerts = factory.CreateClient();

        var paused = (await brand.Client.PostExpectingAsync($"{Url}/stock/pause", new { }, HttpStatusCode.OK)).GetProperty("stock");
        Assert.NotEqual(JsonValueKind.Null, paused.GetProperty("pausedAt").ValueKind);
        await brand.Client.PostExpectingAsync("/api/v1/orders", StaffOrder(customer, productId, 2), HttpStatusCode.Created);
        await ReceiveAsync(brand, productId, 5);
        shopify[Honey] = 7;
        await HearAsync(store, alerts, 7);
        await SettleAsync(store);
        Assert.Equal(7, shopify[Honey]);
        await AssertNumbersAsync(brand, productId, 15, 2, 13);

        await brand.Client.PostExpectingAsync($"{Url}/stock/resume", new { }, HttpStatusCode.OK);
        await SettleAsync(store);
        await AssertBothAsync(store, 10);
    }

    [IntegrationFact]
    public async Task SomeAreKeptBackForTheCounter()
    {
        var store = await SharedAsync("one-keep", 10);
        var (brand, shopify, productId) = (store.Brand, store.Shopify, store.Shop.ProductId);
        await brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Url}/stock/keep-back", new { units = 1001 }, HttpStatusCode.BadRequest);
        var saved = await brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Url}/stock/keep-back", new { units = 3 }, HttpStatusCode.OK);
        Assert.Equal(3, saved.GetProperty("stock").GetProperty("keepBack").GetInt32());
        await RoundAsync(store);
        Assert.Equal(7, shopify[Honey]);
        await AssertNumbersAsync(brand, productId, 10, 0, 10);
        Assert.Equal(3, (await brand.Client.GetExpectingOkAsync($"/api/v1/stock/sizes/{productId}")).GetProperty("size").GetProperty("heldBack").GetInt32());

        // Online only sees 7. The list for a new order says the same.
        var choice = (await brand.Client.GetExpectingOkAsync("/api/v1/orders/products")).EnumerateArray()
            .SelectMany(p => p.GetProperty("sizes").EnumerateArray()).Single(s => s.GetProperty("productId").GetGuid() == productId);
        Assert.Equal(7, choice.GetProperty("toSell").GetInt32());
        var asha = await factory.ShopperAsync();
        var refused = await asha.Client.PostExpectingAsync(
            "/api/v1/app/checkout", Checkout(store.Shop, asha, 8, "cod", Guid.NewGuid()), HttpStatusCode.Conflict);
        Assert.Contains("Only 7 of Forest honey, 500 g are left.", refused.GetRawText(), StringComparison.Ordinal);
        await asha.Client.PostExpectingAsync("/api/v1/app/checkout", Checkout(store.Shop, asha, 7, "cod", Guid.NewGuid()), HttpStatusCode.Created);
        Assert.Equal(0, shopify[Honey]);
        await AssertNumbersAsync(brand, productId, 10, 7, 3);
        await SettleAsync(store);
        Assert.Equal(0, shopify[Honey]);

        // Turning it off gives Shopify what was kept back, and then each side goes its own way.
        var off = (await brand.Client.PostExpectingAsync($"{Url}/stock/off", new { }, HttpStatusCode.OK)).GetProperty("stock");
        Assert.Equal((false, 0), (off.GetProperty("isShared").GetBoolean(), off.GetProperty("keepBack").GetInt32()));
        Assert.Equal(3, shopify[Honey]);
        await ReceiveAsync(brand, productId, 5);
        await RoundAsync();
        Assert.Equal(3, shopify[Honey]);
        Assert.True((await brand.Client.GetExpectingOkAsync("/api/v1/stock")).GetProperty("sellsOnShopify").GetBoolean());

        // And on again, with Shopify's number.
        await TurnOnAsync(brand);
        await AssertBothAsync(store, 3);
    }

    [IntegrationFact]
    public async Task WhatShopifySellsAtZeroIsPointedOutUntilSomeoneSaysItsFine()
    {
        var store = await SharedAsync("one-zero", 1);
        var (brand, shopify) = (store.Brand, store.Shopify);
        shopify.KeepsSelling(Honey);
        await RoundAsync(store);
        var need = Assert.Single((await StockAsync(brand)).GetProperty("needs").EnumerateArray());
        Assert.Equal(("sells_at_zero", Honey, $"9{Honey}"), (need.Text("kind"), need.Text("variantId"), need.Text("shopProductId")));

        var left = await brand.Client.PostExpectingAsync($"{Url}/stock/items/{Honey}/sell-at-zero", new { }, HttpStatusCode.OK);
        Assert.Empty(left.GetProperty("stock").GetProperty("needs").EnumerateArray());

        // Shopify stops counting it: it shares nothing any more, and says so.
        shopify.DoesNotCount(Honey);
        await RoundAsync(store);
        Assert.Equal("not_counted", Assert.Single((await StockAsync(brand)).GetProperty("needs").EnumerateArray()).Text("kind"));
        await ReceiveAsync(brand, store.Shop.ProductId, 5);
        await RoundAsync(store);
        Assert.Equal(1, shopify[Honey]);
        Assert.Equal(JsonValueKind.Null, (await StockAsync(brand)).GetProperty("error").ValueKind);
    }

    /// <summary>A size that's linked while sharing is on joins in with Shopify's number.</summary>
    [IntegrationFact]
    public async Task ANewLinkJoinsIn()
    {
        var store = await SharedAsync("one-join", 4);
        var oil = await LinkedAsync(store, "12", "Cold pressed oil", "1 L", 6);
        await RoundAsync(store);
        Assert.Equal(2, (await StockAsync(store.Brand)).GetProperty("sizes").GetInt32());
        await AssertNumbersAsync(store.Brand, oil, 6, 0, 6);

        // Another location has another count, so it stops and someone turns it on again.
        var moved = await store.Brand.Client.SendExpectingAsync(HttpMethod.Patch, Url, new { locationId = "502" }, HttpStatusCode.OK);
        Assert.False(moved.GetProperty("stock").GetProperty("isShared").GetBoolean());
    }

    /// <summary>What's kept back for the counter isn't lost, whatever happens to the link.</summary>
    [IntegrationFact]
    public async Task LinkingAgainLosesNothing()
    {
        var store = await KeepingBackAsync("one-relink", 10, 3);
        var (brand, shopify, productId) = (store.Brand, store.Shopify, store.Shop.ProductId);
        var customer = await brand.CreateCustomerAsync();
        var link = new { links = new[] { new { variantId = Honey, productId } } };

        // The same link once more changes nothing.
        var sent = await RequestsAsync(brand);
        await brand.Client.PostExpectingAsync($"{Url}/items/link", link, HttpStatusCode.OK);
        await SettleAsync(store);
        Assert.Equal((sent, 7), (await RequestsAsync(brand), shopify[Honey]));
        await AssertNumbersAsync(brand, productId, 10, 0, 10);

        // Unlinked, Shopify can sell them all. What's sold here meanwhile is told when it's linked again.
        await brand.Client.PostExpectingAsync($"{Url}/items/unlink", new { variantIds = new[] { Honey } }, HttpStatusCode.OK);
        await RoundAsync();
        Assert.Equal(10, shopify[Honey]);
        await brand.Client.PostExpectingAsync("/api/v1/orders", StaffOrder(customer, productId, 1), HttpStatusCode.Created);
        await SettleAsync(store);
        Assert.Equal(10, shopify[Honey]);
        await brand.Client.PostExpectingAsync($"{Url}/items/link", link, HttpStatusCode.OK);
        await SettleAsync(store);
        Assert.Equal(6, shopify[Honey]);
        await AssertNumbersAsync(brand, productId, 10, 1, 9);
    }

    /// <summary>Nobody can tell Shopify anything once it's off, so it hears the last changes first, or a person decides.</summary>
    [IntegrationFact]
    public async Task TurningItOffTellsShopifyTheLast()
    {
        var store = await KeepingBackAsync("one-last", 10, 3);
        var (brand, shopify, productId) = (store.Brand, store.Shopify, store.Shop.ProductId);
        await ReceiveAsync(brand, productId, 2);

        shopify.IsDown = true;
        var refused = await brand.Client.PostExpectingAsync($"{Url}/stock/off", new { }, HttpStatusCode.Conflict);
        Assert.Equal("not_told", refused.Text("code"));
        Assert.Equal("not_told", (await brand.Client.SendExpectingAsync(HttpMethod.Delete, Url, null, HttpStatusCode.Conflict)).Text("code"));
        var still = await StockAsync(brand);
        Assert.Equal((true, 3), (still.GetProperty("isShared").GetBoolean(), still.GetProperty("keepBack").GetInt32()));

        // Paused or not, it all arrives.
        shopify.IsDown = false;
        await brand.Client.PostExpectingAsync($"{Url}/stock/pause", new { }, HttpStatusCode.OK);
        await brand.Client.PostExpectingAsync($"{Url}/stock/off", new { }, HttpStatusCode.OK);
        Assert.Equal(12, shopify[Honey]);

        // Another location, and disconnecting, do the same.
        await TurnOnAsync(brand);
        await KeepBackAsync(store, 4);
        Assert.Equal(8, shopify[Honey]);
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, Url, new { locationId = "502" }, HttpStatusCode.OK);
        Assert.Equal(12, shopify[Honey]);
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, Url, new { locationId = "501" }, HttpStatusCode.OK);
        await TurnOnAsync(brand);
        await KeepBackAsync(store, 5);
        Assert.Equal(7, shopify[Honey]);
        await brand.Client.SendExpectingAsync(HttpMethod.Delete, Url, null, HttpStatusCode.NoContent);
        Assert.Equal(12, shopify[Honey]);
    }

    [IntegrationFact]
    public async Task ItCanBeTurnedOffAnyway()
    {
        var store = await KeepingBackAsync("one-anyway", 10, 3);
        store.Shopify.IsDown = true;
        var off = (await store.Brand.Client.PostExpectingAsync($"{Url}/stock/off?anyway=true", new { }, HttpStatusCode.OK)).GetProperty("stock");
        Assert.Equal((false, 0), (off.GetProperty("isShared").GetBoolean(), off.GetProperty("keepBack").GetInt32()));

        store.Shopify.IsDown = false;
        await TurnOnAsync(store.Brand);
        store.Shopify.IsDown = true;
        await store.Brand.Client.SendExpectingAsync(HttpMethod.Delete, $"{Url}?anyway=true", null, HttpStatusCode.NoContent);
    }

    /// <summary>Shopify refuses a whole basket when it can't count one thing in it. The last of the others still can't be sold twice.</summary>
    [IntegrationFact]
    public async Task OneItemShopifyWontCountDoesntLetTheOthersSellTwice()
    {
        var store = await SharedAsync("one-bad", 2);
        var (brand, shopify, productId) = (store.Brand, store.Shopify, store.Shop.ProductId);
        var oil = await LinkedAsync(store, "12", "Cold pressed oil", "1 L", 6);
        await RoundAsync(store);
        var customer = await brand.CreateCustomerAsync();
        object Both(int honey) => new
        {
            customerId = customer,
            status = "confirmed",
            targetDeliveryDate = Today.AddDays(1),
            lines = new[] { new { productId, quantityOrdered = honey }, new { productId = oil, quantityOrdered = 1 } },
        };

        shopify.DoesNotCount("12");
        Assert.True(shopify.Sell(Honey));
        var late = await brand.Client.PostExpectingAsync("/api/v1/orders", Both(2), HttpStatusCode.Conflict);
        Assert.Equal("Only 1 of Forest honey, 500 g is left.", late.Text("detail"));
        await RoundAsync();
        Assert.Equal(1, shopify[Honey]);
        await brand.Client.PostExpectingAsync("/api/v1/orders", Both(1), HttpStatusCode.Created);
        Assert.Equal(0, shopify[Honey]);
        Assert.Equal("not_counted", Assert.Single((await StockAsync(brand)).GetProperty("needs").EnumerateArray()).Text("kind"));
    }

    [IntegrationFact]
    public async Task AddingToAnOrderAsksShopifyFirst()
    {
        var store = await SharedAsync("one-more", 5);
        var (brand, shopify, productId) = (store.Brand, store.Shopify, store.Shop.ProductId);
        var id = (await brand.Client.PostExpectingAsync(
            "/api/v1/orders", StaffOrder(await brand.CreateCustomerAsync(), productId, 2), HttpStatusCode.Created)).Id();
        Assert.Equal(3, shopify[Honey]);

        // Shopify sells two, and we haven't heard yet.
        Assert.True(shopify.Sell(Honey, 2));
        var refused = await ChangeAsync(4, HttpStatusCode.Conflict);
        Assert.Equal(("not_enough", "Only 1 of Forest honey, 500 g is left."), (refused.Text("code"), refused.Text("detail")));
        await RoundAsync();
        Assert.Equal(1, shopify[Honey]);

        await ChangeAsync(3, HttpStatusCode.OK);
        Assert.Equal(0, shopify[Honey]);
        await ChangeAsync(4, HttpStatusCode.OK, acceptsShort: true);
        Assert.Equal(-1, shopify[Honey]);

        // Fewer go back by themselves.
        await ChangeAsync(1, HttpStatusCode.OK);
        await RoundAsync();
        Assert.Equal(2, shopify[Honey]);

        async Task<JsonElement> ChangeAsync(int quantity, HttpStatusCode expected, bool acceptsShort = false)
        {
            var order = await brand.Client.GetExpectingOkAsync($"/api/v1/orders/{id}");
            return await brand.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/orders/{id}/items", new
            {
                version = order.GetProperty("itemsChange").Text("version"),
                lines = new[] { new { lineId = order.GetProperty("lines")[0].Id(), quantity, acceptsShort } },
            }, expected);
        }
    }

    /// <summary>The job itself, with one store that takes its time.</summary>
    [IntegrationFact]
    public async Task ASlowStoreDoesntHoldUpAnother()
    {
        var slow = await SharedAsync("one-slow", 10);
        var quick = await SharedAsync("one-quick", 10);
        await ReceiveAsync(slow.Brand, slow.Shop.ProductId, 1);
        slow.Shopify.Delay = TimeSpan.FromSeconds(12);

        using var job = Job();
        await job.StartAsync(default);
        try
        {
            await ReachesAsync(slow, 11);
            await ReceiveAsync(quick.Brand, quick.Shop.ProductId, 5);
            await ReachesAsync(quick, 15);

            // And what happens in the slow one meanwhile isn't forgotten.
            await ReceiveAsync(slow.Brand, slow.Shop.ProductId, 1);
            slow.Shopify.Delay = TimeSpan.Zero;
            await ReachesAsync(slow, 12, seconds: 20);
        }
        finally
        {
            await job.StopAsync(default);
        }
    }

    [IntegrationFact]
    public async Task ManyStoresDontWaitForTheNextRound()
    {
        // Four at a time, and a round every 3 seconds: 16 stores would need more than 9 seconds if each four waited for one.
        var stores = new List<Store>();
        for (var i = 0; i < 16; i++)
        {
            stores.Add(await SharedAsync($"many-{i}", 10));
            await ReceiveAsync(stores[i].Brand, stores[i].Shop.ProductId, 1);
        }

        using var job = Job();
        await job.StartAsync(default);
        try
        {
            var since = Stopwatch.GetTimestamp();
            foreach (var store in stores)
            {
                await ReachesAsync(store, 11);
            }

            Assert.InRange(Stopwatch.GetElapsedTime(since).TotalSeconds, 0, 8);
        }
        finally
        {
            await job.StopAsync(default);
        }
    }

    // Helpers -------------------------------------------------------------------------------

    private ShopifyStockWorker Job() => new(
        NullLogger<ShopifyStockWorker>.Instance, factory.Services.GetRequiredService<IServiceScopeFactory>(),
        factory.Services.GetRequiredService<ShopifyStockBell>(), new(TimeProvider.System));

    private static async Task ReachesAsync(Store store, int count, int seconds = 9)
    {
        for (var i = 0; i < seconds * 10 && store.Shopify[Honey] != count; i++)
        {
            await Task.Delay(100);
        }

        Assert.Equal(count, store.Shopify[Honey]);
    }

    private async Task<Store> KeepingBackAsync(string label, int units, int keepBack)
    {
        var store = await SharedAsync(label, units);
        await KeepBackAsync(store, keepBack);
        Assert.Equal(units - keepBack, store.Shopify[Honey]);
        return store;
    }

    private async Task KeepBackAsync(Store store, int units)
    {
        await store.Brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Url}/stock/keep-back", new { units }, HttpStatusCode.OK);
        await RoundAsync(store);
    }

    private async Task<Store> StoreAsync(string label, int shopify, int here)
    {
        var shop = await factory.ShopAsync(label);
        var domain = NewDomain();
        var stock = factory.Shopify.Stock(domain);
        stock[Honey] = shopify;
        await ConnectAsync(shop.Brand, domain);
        factory.Shopify.Sells(domain, Item(Honey, "Forest honey", "500 g"));
        await ReadAsync(shop.Brand);
        await shop.Brand.Client.PostExpectingAsync(
            $"{Url}/items/link", new { links = new[] { new { variantId = Honey, productId = shop.ProductId } } }, HttpStatusCode.OK);
        if (here > 0)
        {
            await ReceiveAsync(shop.Brand, shop.ProductId, here);
        }

        return new(shop, domain, stock);
    }

    private async Task<Store> SharedAsync(string label, int units)
    {
        var store = await StoreAsync(label, units, 0);
        await TurnOnAsync(store.Brand);
        await AssertBothAsync(store, units);
        return store;
    }

    private async Task<Guid> LinkedAsync(Store store, string variantId, string name, string? size, int count)
    {
        store.Shopify[variantId] = count;
        var productId = await SizeAsync(store.Brand, name, size);
        factory.Shopify.Sells(
            store.Domain, [.. factory.Shopify.Sold(store.Domain), Item(variantId, name, size)]);
        await ReadAsync(store.Brand);
        await store.Brand.Client.PostExpectingAsync(
            $"{Url}/items/link", new { links = new[] { new { variantId, productId } } }, HttpStatusCode.OK);
        return productId;
    }

    private static async Task<JsonElement> TurnOnAsync(TestFarm brand) =>
        (await brand.Client.PostExpectingAsync($"{Url}/stock/on", new { }, HttpStatusCode.OK)).GetProperty("stock");

    private static async Task<JsonElement> StockAsync(TestFarm brand) => (await brand.Client.GetExpectingOkAsync(Url)).GetProperty("stock");

    private static async Task<List<JsonElement>> HistoryAsync(TestFarm brand, Guid productId) =>
        [.. (await brand.Client.GetExpectingOkAsync($"/api/v1/stock/sizes/{productId}/history")).GetProperty("items").EnumerateArray()];

    private static object StaffOrder(Guid customerId, Guid productId, int units, bool acceptsShort = false) => new
    {
        customerId,
        status = "confirmed",
        targetDeliveryDate = Today.AddDays(1),
        lines = new[] { new { productId, quantityOrdered = units, acceptsShort } },
    };

    /// <summary>One round of the job. With a store, it also compares that one's counts now.</summary>
    private async Task RoundAsync(Store? store = null)
    {
        if (store is not null)
        {
            await IntegrationDatabase.ExecuteAsync("""
                update public.integration_connections set stock_look_at = now() where organization_id = @id and stock_shared_at is not null;
                update public.integration_stock_requests set try_at = now() where organization_id = @id and answered_at is null and created_at < now() - interval '5 seconds';
                """, ("id", store.Brand.OrganizationId));
        }

        await ShopifyStockWorker.RunDueAsync(factory.Services.GetRequiredService<IServiceScopeFactory>(), factory.Services.GetRequiredService<ShopifyStockBell>(), NullLogger.Instance, default);
    }

    private async Task AMinuteLaterAsync(Store store)
    {
        await IntegrationDatabase.ExecuteAsync("""
            update public.integration_shop_items i set stock_off_since = stock_off_since - interval '1 minute'
            from public.integration_connections c where c.id = i.connection_id and c.organization_id = @id
            """, ("id", store.Brand.OrganizationId));
        await IntegrationDatabase.ExecuteAsync(
            "update public.integration_order_imports set received_at = received_at - interval '1 minute' where organization_id = @id", ("id", store.Brand.OrganizationId));
        await RoundAsync(store);
    }

    /// <summary>Some minutes pass and nobody sells anything.</summary>
    private async Task SettleAsync(Store store)
    {
        await IntegrationDatabase.ExecuteAsync("""
            update public.integration_stock_requests set created_at = created_at - interval '3 minutes' where organization_id = @id and answered_at is null
            """, ("id", store.Brand.OrganizationId));
        for (var i = 0; i < 3; i++)
        {
            await AMinuteLaterAsync(store);
        }
    }

    /// <summary>A customer pays in the Shopify store, which then tells us, unless <paramref name="alerts"/> is null.</summary>
    private async Task<bool> BuyOnShopifyAsync(Store store, HttpClient? alerts, int units)
    {
        if (!store.Shopify.Sell(Honey, units))
        {
            return false;
        }

        var number = Random.Shared.NextInt64(1, 1_000_000_000);
        var order = Json(new
        {
            id = 9_100_000_000L + number,
            name = $"#{number}",
            order_number = number,
            created_at = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
            currency = "INR",
            financial_status = "paid",
            email = $"buyer-{number}@integration.test",
            shipping_address = new { name = "Asha Rao", address1 = "12 MG Road", city = "Bengaluru", zip = "560001", country_code = "IN" },
            taxes_included = true,
            line_items = new[] { new { id = number * 10, variant_id = long.Parse(Honey, CultureInfo.InvariantCulture), sku = "", title = "Forest honey", quantity = units, price = "299.00" } },
        });
        factory.Shopify.AddOrder(store.Domain, order);
        if (alerts is not null)
        {
            Assert.Equal(HttpStatusCode.OK, await PostAsync(store, alerts, "orders/create", order));
        }

        return true;
    }

    private static async Task HearAsync(Store store, HttpClient alerts, int available, string location = "501", string item = $"8{Honey}") =>
        Assert.Equal(HttpStatusCode.OK, await PostAsync(store, alerts, "inventory_levels/update", Json(new
        {
            inventory_item_id = long.Parse(item, CultureInfo.InvariantCulture),
            location_id = long.Parse(location, CultureInfo.InvariantCulture),
            available,
        })));

    /// <summary>What's left to sell is the same here and there, without anything kept for the counter.</summary>
    private static async Task AssertBothAsync(Store store, int left)
    {
        var size = (await store.Brand.Client.GetExpectingOkAsync($"/api/v1/stock/sizes/{store.Shop.ProductId}")).GetProperty("size");
        Assert.Equal((left, left), (size.GetProperty("toSell").GetInt32() - size.GetProperty("short").GetInt32(), store.Shopify[Honey]));
    }

    private static async Task<int> ShortAsync(TestFarm brand, Guid productId) =>
        (await brand.Client.GetExpectingOkAsync($"/api/v1/stock/sizes/{productId}")).GetProperty("size").GetProperty("short").GetInt32();

    private static Task<long> RequestsAsync(TestFarm brand) => IntegrationDatabase.ScalarAsync<long>(
        "select count(*) from public.integration_stock_requests where organization_id = @id", brand.OrganizationId);

    private static string NewDomain() => $"one-{Guid.NewGuid():N}"[..20] + ".myshopify.com";

    private static ShopifyShopItem Item(string id, string title, string? size) => new(
        id, $"9{id}", $"8{id}", ShopifyOrder.LineKey(null, id, title), title, size, null, null, null, false, true, false);

    private static Task<JsonElement> ConnectAsync(TestFarm brand, string domain) =>
        brand.Client.SendExpectingAsync(HttpMethod.Put, Url, new
        {
            shopDomain = domain,
            clientId = FakeShopifyClient.ValidClientId,
            apiSecret = ApiSecret,
            locationId = "501",
        }, HttpStatusCode.OK);

    private static async Task ReadAsync(TestFarm brand)
    {
        var answer = await brand.Client.PostExpectingAsync($"{Url}/items/refresh", new { }, HttpStatusCode.OK);
        while (!answer.GetProperty("done").GetBoolean())
        {
            answer = await brand.Client.PostExpectingAsync(
                $"{Url}/items/refresh", new { run = answer.GetProperty("run").GetGuid(), cursor = answer.Text("cursor") }, HttpStatusCode.OK);
        }
    }

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    private static async Task<HttpStatusCode> PostAsync(Store store, HttpClient client, string topic, JsonElement payload)
    {
        var connectionId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.integration_connections where organization_id = @id and provider = 'shopify'", store.Brand.OrganizationId);
        var body = Encoding.UTF8.GetBytes(payload.GetRawText());
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Url}/webhooks/{connectionId}") { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Add("X-Shopify-Topic", topic);
        request.Headers.Add("X-Shopify-Shop-Domain", store.Domain);
        request.Headers.Add("X-Shopify-Hmac-Sha256", Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(ApiSecret), body)));
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }
}
