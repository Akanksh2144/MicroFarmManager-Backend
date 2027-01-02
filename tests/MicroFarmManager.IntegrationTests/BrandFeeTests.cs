using System.Globalization;
using System.Net;
using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Npgsql;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;

namespace MicroFarmManager.IntegrationTests;

/// <summary>
/// What a brand pays us: which orders count and for how much, that a month that's over never changes, that nothing counts twice,
/// and who can see and set it.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed partial class BrandFeeTests(ApiFactory factory)
{
    private const string Plan = "/api/v1/brand-plan";
    private const string Brands = "/api/v1/admin/brands";
    private const string Orders = "/api/v1/orders";

    private static readonly object UsualPrice = new { ratePercent = 3m, minimumAmount = 4_000m, maximumAmount = 25_000m };
    private static DateOnly Month => new(Today.Year, Today.Month, 1);

    // The price ----------------------------------------------------------------------------------

    [IntegrationFact]
    public async Task NothingCountsUntilTheOwnerAgreesToThePriceTheySaw()
    {
        var brand = await factory.CreateBrandAsync("fee-agree");
        await SoldAsync(brand, "web_store", [new(1_000m)]);
        var plan = await brand.Client.GetExpectingOkAsync(Plan);
        Assert.Equal((3m, 4_000m, 25_000m), PriceOf(plan.GetProperty("price")));
        Assert.All(["agreedAt", "agreedBy", "startsOn", "nextPrice", "thisMonth"], f => Assert.Equal(JsonValueKind.Null, plan.GetProperty(f).ValueKind));
        Assert.Equal(0, plan.GetProperty("months").GetArrayLength());

        // Someone who may look can't agree, and someone who may not look sees nothing.
        var manager = await factory.MemberAsync(brand, "settings", "view");
        await manager.SendExpectingAsync(HttpMethod.Post, $"{Plan}/agree", UsualPrice, HttpStatusCode.Forbidden);

        // Our team set another price while the page was open.
        var team = await TeamAsync();
        await team.SendExpectingAsync(HttpMethod.Put, $"{Brands}/{brand.OrganizationId}/price", new { minimumAmount = 3_000m, maximumAmount = 20_000m, reason = "First brand" }, HttpStatusCode.OK);
        var refused = await brand.Client.SendExpectingAsync(HttpMethod.Post, $"{Plan}/agree", UsualPrice, HttpStatusCode.Conflict);
        Assert.Equal("price_changed", refused.Text("code"));
        Assert.Equal(JsonValueKind.Null, (await brand.Client.GetExpectingOkAsync(Plan)).GetProperty("agreedAt").ValueKind);

        // Two presses at once are one yes.
        var mine = new { ratePercent = 3m, minimumAmount = 3_000m, maximumAmount = 20_000m };
        var both = await Task.WhenAll(
            brand.Client.PostExpectingAsync($"{Plan}/agree", mine, HttpStatusCode.OK), brand.Client.PostExpectingAsync($"{Plan}/agree", mine, HttpStatusCode.OK));
        Assert.All(both, b => Assert.Equal((3m, 3_000m, 20_000m), PriceOf(b.GetProperty("price"))));
        Assert.Equal(both[0].Text("agreedAt"), both[1].Text("agreedAt"));
        Assert.False(string.IsNullOrWhiteSpace(both[0].Text("agreedBy")));
        Assert.Equal(1, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.platform_fee_prices where organization_id = @id and cancelled_at is null", brand.OrganizationId));

        // What was sold before they agreed doesn't start it, and doesn't count.
        Assert.Equal(JsonValueKind.Null, both[0].GetProperty("startsOn").ValueKind);
    }

    [IntegrationFact]
    public async Task ItStartsWithTheFirstPaidOrderThatIsntAnotherShops()
    {
        var brand = await AgreedAsync("fee-start", startsOn: null);
        foreach (var other in new[] { "shopify", "woocommerce", "spreadsheet" })
        {
            await SoldAsync(brand, other, [new(1_000m)]);
        }

        await SoldAsync(brand, "web_store", [new(1_000m)], status: "confirmed");
        Assert.Equal(JsonValueKind.Null, (await PlanAsync(brand)).GetProperty("startsOn").ValueKind);

        // A payment is enough, before anything is delivered. A test payment isn't.
        var paid = await SoldAsync(brand, "web_store", [new(1_000m)], status: "confirmed");
        await PayAsync(brand, paid, live: false);
        Assert.Equal(JsonValueKind.Null, (await PlanAsync(brand)).GetProperty("startsOn").ValueKind);
        await PayAsync(brand, paid, live: true);
        var plan = await PlanAsync(brand);
        Assert.Equal(Written(Today), plan.Text("startsOn"));
        Assert.Equal((0m, 0, Written(Month.AddMonths(1))),
            (Money(ThisMonth(plan), "sales"), ThisMonth(plan).GetProperty("orders").GetInt32(), ThisMonth(plan).Text("endsOn")));
        Assert.Equal(MinimumFrom(Today), Money(ThisMonth(plan), "amount"));

        // So is a sale at a counter, which doesn't count itself.
        var shop = await AgreedAsync("fee-start-pos", startsOn: null);
        await SoldAsync(shop, "pos", [new(500m)]);
        Assert.Equal((Written(Today), 0m), ((await PlanAsync(shop)).Text("startsOn"), Money(ThisMonth(await PlanAsync(shop)), "sales")));
    }

    [IntegrationFact]
    public async Task AFarmOrABrandThatSellsInAnotherCurrencyHasNoPlan()
    {
        var farm = await factory.CreateFarmAsync("fee-farm");
        await farm.Client.SendExpectingAsync(HttpMethod.Get, Plan, null, HttpStatusCode.NotFound);
        await farm.Client.SendExpectingAsync(HttpMethod.Post, $"{Plan}/agree", UsualPrice, HttpStatusCode.NotFound);
        var abroad = await factory.CreateBrandAsync("fee-abroad");
        await IntegrationDatabase.ExecuteAsync("update public.organizations set currency = 'USD' where id = @id", ("id", abroad.OrganizationId));
        await abroad.Client.SendExpectingAsync(HttpMethod.Get, $"{Plan}/orders", null, HttpStatusCode.NotFound);
        var team = await TeamAsync();
        var listed = await ListedAsync(team);
        Assert.DoesNotContain(farm.OrganizationId, listed.Keys);
        Assert.DoesNotContain(abroad.OrganizationId, listed.Keys);
        await team.SendExpectingAsync(HttpMethod.Get, $"{Brands}/{farm.OrganizationId}", null, HttpStatusCode.NotFound);
    }

    // What counts --------------------------------------------------------------------------------

    [IntegrationFact]
    public async Task OnlyWhatSoldOnlineAndArrivedCountsForItsItemsBeforeGst()
    {
        var brand = await AgreedAsync("fee-counts", startsOn: Today.AddDays(-20));
        // The order in the plan: ₹1,050 with GST inside, 10% off, ₹60 delivery. It counts for ₹900.
        var example = await SoldAsync(brand, "web_store", [new(1_050m, Rate: 5m, Discount: 10m)], fee: 60m, at: Now);
        Assert.Equal((900m, 27m), Sales(await PlanAsync(brand)));

        // GST on top, more than one of it, and money off the whole order that no line knows about.
        await SoldAsync(brand, "app", [new(200m, 3, 18m, Inside: false), new(99.99m, 7, 12m)], at: Now);
        var second = 600m + (699.93m - Math.Round(699.93m * 12m / 112m, 2, MidpointRounding.AwayFromZero));
        Assert.Equal(900m + second, Sales(await PlanAsync(brand)).Sales);
        await SoldAsync(brand, "instagram", [new(500m)], fee: 100m, total: 300m, at: Now);
        await SoldAsync(brand, "shiso", [new(40m)], at: Now);
        await SoldAsync(brand, "whatsapp", [new(60m)], at: Now);
        var online = 900m + second + 250m + 100m;
        Assert.Equal(online, Sales(await PlanAsync(brand)).Sales);

        // Everything else doesn't, and each says why.
        var others = new List<(Guid Id, string Why)>();
        foreach (var (channel, why) in new[] { ("staff", "by_hand"), ("spreadsheet", "file"), ("pos", "pos"), ("shopify", "shop"), ("woocommerce", "shop") })
        {
            others.Add((await SoldAsync(brand, channel, [new(1_000m)], at: Now), why));
        }

        await SoldAsync(brand, "web_store", [new(1_000m)], status: "confirmed");
        await SoldAsync(brand, "web_store", [new(1_000m)], status: "packed");
        await SoldAsync(brand, "web_store", [new(1_000m)], status: "cancelled");
        await SoldAsync(brand, "web_store", [new(0m)], at: Now);
        // An order nobody marked delivered counts once it's 15 days since it was sent.
        await SoldAsync(brand, "web_store", [new(1_000m)], status: "out_for_delivery", at: Now.AddDays(-15).AddMinutes(5));
        var plan = await PlanAsync(brand);
        Assert.Equal((online, 5), (Sales(plan).Sales, ThisMonth(plan).GetProperty("orders").GetInt32()));
        var left = await SoldAsync(brand, "web_store", [new(1_000m)], status: "out_for_delivery", at: Now.AddDays(-15).AddMinutes(-5));
        Assert.Equal(online + 1_000m, Sales(await PlanAsync(brand)).Sales);

        var counted = await OrdersAsync(brand.Client);
        Assert.Equal((6, 5, online + 1_000m), (counted.GetProperty("counted").GetInt32(), counted.GetProperty("notCounted").GetInt32(), Money(counted, "sales")));
        Assert.Equal(online + 1_000m, Items(counted).Sum(i => Money(i, "amount")));
        Assert.Contains(Items(counted), i => i.GetProperty("orderId").GetGuid() == left && i.Text("kind") == "sold");
        var row = Items(counted).Single(i => i.GetProperty("orderId").GetGuid() == example);
        Assert.Equal(("web_store", "sold", 900m, JsonValueKind.Null), (row.Text("channel"), row.Text("kind"), Money(row, "amount"), row.GetProperty("reason").ValueKind));
        var not = await OrdersAsync(brand.Client, "show=not_counted");
        Assert.Equal(others.OrderBy(o => o.Id), Items(not).Select(i => (i.GetProperty("orderId").GetGuid(), i.Text("reason"))).OrderBy(o => o.Item1));
        Assert.All(Items(not), i => Assert.Equal(("not_counted", 1_000m), (i.Text("kind"), Money(i, "amount"))));

        // Our own page says the same, with how much of it was typed in by hand: two of them, but not the counter's or the shop's.
        var team = await TeamAsync();
        var mine = (await ListedAsync(team))[brand.OrganizationId];
        Assert.Equal((online + 1_000m, 2_000m, "counting"), (Money(mine, "sales"), Money(mine, "byHand"), mine.Text("step")));
        Assert.Equal((int)Math.Round(2_000m / (online + 3_000m) * 100m, MidpointRounding.AwayFromZero), mine.GetProperty("byHandPercent").GetInt32());

        // A page at a time, in the same order.
        var all = Items(counted).Select(i => i.Text("orderNumber")).ToList();
        Assert.Equal(all.Skip(2).Take(2), Items(await OrdersAsync(brand.Client, "limit=2&offset=2")).Select(i => i.Text("orderNumber")));
        Assert.Equal((6, 0), ((await OrdersAsync(brand.Client, "offset=90")).GetProperty("counted").GetInt32(), Items(await OrdersAsync(brand.Client, "offset=90")).Count));
        foreach (var wrong in new[] { "month=2027-13", "month=april", "show=all", "limit=0", "limit=101", "offset=-1" })
        {
            await brand.Client.SendExpectingAsync(HttpMethod.Get, $"{Plan}/orders?{wrong}", null, HttpStatusCode.BadRequest);
        }

        await brand.Client.SendExpectingAsync(HttpMethod.Get, $"{Plan}/orders?month=2020-01", null, HttpStatusCode.NotFound);
    }

    [IntegrationFact]
    public async Task ARefundAndAStepTakenBackComeOffAndNothingIsHiddenForIt()
    {
        var brand = await AgreedAsync("fee-steps", startsOn: Today);
        var honey = await SizeAsync(brand, "Honey", null);
        await IntegrationDatabase.ExecuteAsync("""
            update public.product_groups set tax_rate_percent = 5 where id = (select group_id from public.products where id = @id);
            update public.products set unit_price = 105, price_includes_tax = true, counts_stock = false where id = @id;
            """, ("id", honey));
        var asha = await brand.CreateCustomerAsync("Asha Rao");
        var order = (await OrderAsync(brand, asha, (honey, 3))).Id();
        await IntegrationDatabase.ExecuteAsync("update public.sales_orders set channel = 'whatsapp' where id = @id", ("id", order));
        foreach (var step in new[] { "packed", "out_for_delivery" })
        {
            await StatusAsync(brand, order, step);
            Assert.Equal(0m, Sales(await PlanAsync(brand)).Sales);
        }

        await StatusAsync(brand, order, "delivered");
        Assert.Equal((300m, 9m), Sales(await PlanAsync(brand)));
        await brand.Client.PostExpectingAsync($"{Orders}/{order}/back", new { status = "delivered" }, HttpStatusCode.OK);
        Assert.Equal(0m, Sales(await PlanAsync(brand)).Sales);
        await StatusAsync(brand, order, "delivered");
        await RefundAsync(brand, order, 1);
        var plan = await PlanAsync(brand);
        Assert.Equal((200m, 300m, 100m, 1), (Sales(plan).Sales, Money(ThisMonth(plan), "sold"), Money(ThisMonth(plan), "returned"), ThisMonth(plan).GetProperty("orders").GetInt32()));
        Assert.Equal([("refund", -100m), ("sold", 300m)], Items(await OrdersAsync(brand.Client)).Select(i => (i.Text("kind"), Money(i, "amount"))));

        // Money off without an item comes off the items only as far as it was for them, and before GST.
        await RefundAsync(brand, order, 0, 21m);
        Assert.Equal(180m, Sales(await PlanAsync(brand)).Sales);
        Assert.DoesNotContain("Asha", (await OrdersAsync(brand.Client)).GetRawText());
    }

    [IntegrationFact]
    public async Task ABoxCountsForItsShareOfTheSubscriptionWhenItArrives()
    {
        var brand = await AgreedAsync("fee-boxes", startsOn: Today);
        // ₹1,000 before GST in three boxes, bought in the app next to something else.
        var bought = await SoldAsync(brand, "app", [new(1_050m, Rate: 5m, IsPlan: true), new(210m, Rate: 5m)], at: Now);
        var subscription = await SubscriptionAsync(brand, bought, 3, 1_050m);
        Assert.Equal(200m, Sales(await PlanAsync(brand)).Sales);
        var first = await BoxAsync(brand, subscription, 1, "delivered");
        Assert.Equal(533.33m, Sales(await PlanAsync(brand)).Sales);
        await BoxAsync(brand, subscription, 2, "delivered");
        Assert.Equal(866.67m, Sales(await PlanAsync(brand)).Sales);
        await BoxAsync(brand, subscription, 3, "packed");
        Assert.Equal(866.67m, Sales(await PlanAsync(brand)).Sales);
        Assert.Equal("app", Items(await OrdersAsync(brand.Client)).Single(i => i.GetProperty("orderId").GetGuid() == first).Text("channel"));
        await IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set status = 'delivered' where organization_id = @id and status = 'packed'", ("id", brand.OrganizationId));
        Assert.Equal(1_200m, Sales(await PlanAsync(brand)).Sales);

        // Money back for part of it comes off the last box first, and a month that's over doesn't matter for that.
        await AMonthPassesAsync(brand);
        Assert.Equal(1_200m, Money(Months(await PlanAsync(brand))[0], "sales"));
        await IntegrationDatabase.ExecuteAsync("update public.sales_orders set refunded_amount = 630 where id = @id", ("id", bought));
        var plan = await PlanAsync(brand);
        Assert.Equal((0m, -500m, 500m), (Sales(plan).Sales, Money(ThisMonth(plan), "sold") - Money(ThisMonth(plan), "returned"), Money(ThisMonth(plan), "returned")));

        // One our staff sold themselves doesn't count, and neither do its boxes.
        var other = await AgreedAsync("fee-boxes-staff", startsOn: Today);
        var byHand = await SoldAsync(other, "staff", [new(1_000m, IsPlan: true)], at: Now);
        await BoxAsync(other, await SubscriptionAsync(other, byHand, 2, 1_000m), 1, "delivered");
        await BoxAsync(other, await SubscriptionAsync(other, null, 2, 1_000m), 1, "delivered");
        Assert.Equal(0m, Sales(await PlanAsync(other)).Sales);
    }

    // Months that are over --------------------------------------------------------------------------

    [IntegrationFact]
    public async Task AMonthThatsOverStaysAndWhatChangesLaterIsInTheNextOne()
    {
        var brand = await AgreedAsync("fee-months", startsOn: Today);
        var (kept, returned) = (await SoldAsync(brand, "web_store", [new(150_000m)], at: Now), await SoldAsync(brand, "app", [new(50_000m)], at: Now));
        await AMonthPassesAsync(brand);

        // Ten pages opened at once close it once.
        var plans = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => PlanAsync(brand)));
        Assert.All(plans, p => Assert.Equal((200_000m, 6_000m, 2), (Money(Months(p)[0], "sales"), Money(Months(p)[0], "amount"), Months(p)[0].GetProperty("orders").GetInt32())));
        Assert.Equal((0m, 4_000m), (Sales(plans[0]).Sales, Money(ThisMonth(plans[0]), "amount")));
        var last = Written(Month.AddMonths(-1))[..7];
        Assert.Equal(last, Months(plans[0])[0].Text("month"));

        // All of it goes back: the month that's over stays, this one can't take it off and the next one goes on with it.
        await IntegrationDatabase.ExecuteAsync("""
            update public.sales_order_lines set refunded_quantity = quantity_ordered where sales_order_id = @id;
            update public.sales_orders set reduced_amount = total_amount where id = @id;
            """, ("id", returned));
        var plan = await PlanAsync(brand);
        Assert.Equal((0m, 50_000m, 4_000m, 0), (Sales(plan).Sales, Money(ThisMonth(plan), "returned"), Money(ThisMonth(plan), "amount"), ThisMonth(plan).GetProperty("orders").GetInt32()));
        Assert.Equal(6_000m, Money(Months(plan)[0], "amount"));
        Assert.Equal([("refund", -50_000m)], Items(await OrdersAsync(brand.Client)).Select(i => (i.Text("kind"), Money(i, "amount"))));
        Assert.Equal(200_000m, Items(await OrdersAsync(brand.Client, $"month={last}")).Sum(i => Money(i, "amount")));

        await AMonthPassesAsync(brand);
        // Taken back a step a month late, and delivered again the month after. Nobody opened a page in between.
        await IntegrationDatabase.ExecuteAsync("update public.sales_orders set status = 'packed' where id = @id", ("id", kept));
        plan = await PlanAsync(brand);
        Assert.Equal((-50_000m, 0m), (Money(ThisMonth(plan), "carriedIn"), Sales(plan).Sales));
        Assert.Equal("taken_back", Items(await OrdersAsync(brand.Client)).Single().Text("kind"));
        await AMonthPassesAsync(brand);
        await IntegrationDatabase.ExecuteAsync("update public.sales_orders set status = 'delivered' where id = @id", ("id", kept));
        plan = await PlanAsync(brand);
        Assert.Equal(3, Months(plan).Count);
        Assert.Equal(200_000m - 50_000m, Months(plan).Sum(m => Money(m, "sold") - Money(m, "returned")) + Money(ThisMonth(plan), "sold") - Money(ThisMonth(plan), "returned"));
        Assert.Equal((-200_000m, 0m), (Money(ThisMonth(plan), "carriedIn"), Sales(plan).Sales));
        await AddsUpAsync(brand);
    }

    [IntegrationFact]
    public async Task ServerAsleepForMonthsCatchesUpAndADeliveryHeardOfLateCountsOnce()
    {
        var brand = await AgreedAsync("fee-asleep", startsOn: Today);
        await SoldAsync(brand, "web_store", [new(10_000m)], at: Now);
        var sent = await SoldAsync(brand, "web_store", [new(7_000m)], status: "out_for_delivery", at: Now);
        for (var i = 0; i < 3; i++)
        {
            await AMonthPassesAsync(brand, opens: false);
        }

        var team = await TeamAsync();
        await team.GetExpectingOkAsync(Brands);
        var months = Months(await PlanAsync(brand));
        Assert.Equal(3, months.Count);
        Assert.Equal(17_000m, months.Sum(m => Money(m, "sales")));
        Assert.Equal([4_000m, 4_000m], months.Take(2).Select(m => Money(m, "amount")));
        // Marked delivered now, long after it counted.
        await IntegrationDatabase.ExecuteAsync("update public.sales_orders set status = 'delivered' where id = @id", ("id", sent));
        Assert.Equal(0m, Sales(await PlanAsync(brand)).Sales);

        // A rider's phone without signal tells us about a delivery in a month that's over.
        var late = await SoldAsync(brand, "web_store", [new(900m)], status: "packed");
        await IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set status = 'delivered', delivered_at = now() - interval '40 days' where id = @id", ("id", late));
        Assert.Equal(900m, Sales(await PlanAsync(brand)).Sales);
        await AddsUpAsync(brand);
    }

    [IntegrationTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task WhateverHappensInWhicheverMonthEveryOrderEndsUpCountedForWhatItsWorth(int seed)
    {
        var random = new Random(seed);
        // Before the oldest order here, because 15 days aren't the same part of every month.
        var brand = await AgreedAsync($"fee-random-{seed}", startsOn: Today.AddDays(-25));
        // What's before this month is over before the first order.
        await PlanAsync(brand);
        var had = new Dictionary<Guid, decimal>();
        string[] channels = ["web_store", "app", "shiso", "whatsapp", "instagram", "staff", "pos", "shopify"];
        decimal[] rates = [0m, 5m, 12m, 18m];
        for (var month = 0; month < 5; month++)
        {
            for (var round = 0; round < 3; round++)
            {
                for (var i = 0; i < 6; i++)
                {
                    var lines = Enumerable.Range(0, 1 + random.Next(3)).Select(_ => new Item(
                        random.Next(100, 90_000) / 100m, 1 + random.Next(4), rates[random.Next(4)], random.Next(2) == 0, random.Next(3) == 0 ? random.Next(0, 5_000) / 100m : 0m)).ToArray();
                    string[] steps = ["delivered", "delivered", "out_for_delivery", "packed"];
                    await SoldAsync(brand, channels[random.Next(channels.Length)], lines, random.Next(3) * 30m, steps[random.Next(4)], Now.AddDays(-random.Next(0, 18)),
                        less: random.Next(4) == 0 ? random.Next(0, 90) : 0m);
                }

                foreach (var order in await ReadAsync(brand))
                {
                    var change = random.Next(12) switch
                    {
                        0 when order.Status == "out_for_delivery" => "update public.sales_orders set status = 'delivered' where id = @id",
                        1 when order.Status == "delivered" && order.Channel is not ("pos" or "shopify") => "update public.sales_orders set status = 'out_for_delivery' where id = @id",
                        2 when order.Status is "packed" => "update public.sales_orders set status = 'out_for_delivery' where id = @id",
                        // One item back with its price, if it isn't worth less than that by now.
                        3 or 4 when order.Status is "delivered" or "out_for_delivery" => """
                            with one as (
                                select l.id, l.sales_order_id, round(l.line_total / l.quantity_ordered, 2) as price from public.sales_order_lines l
                                join public.sales_orders so on so.id = l.sales_order_id
                                where l.sales_order_id = @id and l.line_kind = 'product' and l.refunded_quantity < l.quantity_ordered
                                  and so.total_amount - so.reduced_amount >= l.line_total / l.quantity_ordered
                                order by l.line_number limit 1),
                            line as (update public.sales_order_lines l set refunded_quantity = refunded_quantity + 1 from one where l.id = one.id)
                            update public.sales_orders so set reduced_amount = reduced_amount + one.price from one where so.id = one.sales_order_id
                            """,
                        5 when order.Status is "delivered" or "out_for_delivery" => "update public.sales_orders set reduced_amount = least(reduced_amount + 25, total_amount) where id = @id",
                        // Every refund on it is taken back.
                        6 when order.Reduced > 0m => """
                            update public.sales_order_lines set refunded_quantity = 0 where sales_order_id = @id;
                            update public.sales_orders set reduced_amount = 0 where id = @id;
                            """,
                        _ => null,
                    };
                    if (change is not null)
                    {
                        await IntegrationDatabase.ExecuteAsync(change, ("id", order.Id));
                    }
                }

                var expected = Expected(await ReadAsync(brand), had, await StartedAsync(brand), until: null).Sum(o => o.Adds);
                var plan = await PlanAsync(brand);
                Assert.Equal(expected, Money(ThisMonth(plan), "sold") - Money(ThisMonth(plan), "returned"));
                Assert.Equal(Math.Max(expected + Money(ThisMonth(plan), "carriedIn"), 0m), Sales(plan).Sales);
                Assert.Equal(expected, await AllRowsAsync(brand));
            }

            await AMonthPassesAsync(brand, opens: false);
            var closes = Expected(await ReadAsync(brand), had, await StartedAsync(brand), until: Month);
            var closed = Months(await PlanAsync(brand))[0];
            Assert.Equal(closes.OrderBy(o => o.Id), await KeptAsync(brand, Month.AddMonths(-1)));
            Assert.Equal(closes.Sum(o => o.Adds), Money(closed, "sold") - Money(closed, "returned"));
            foreach (var (id, adds) in closes)
            {
                had[id] = had.GetValueOrDefault(id) + adds;
            }

            await AddsUpAsync(brand);
        }
    }

    // Our own team -----------------------------------------------------------------------------------

    [IntegrationFact]
    public async Task OnlyOurOwnTeamSeesEveryBrandAndSetsItsPrice()
    {
        var brand = await factory.CreateBrandAsync("fee-team");
        foreach (var (method, path, body) in new (HttpMethod, string, object?)[]
                 {
                     (HttpMethod.Get, Brands, null), (HttpMethod.Get, $"{Brands}/{brand.OrganizationId}", null),
                     (HttpMethod.Put, $"{Brands}/{brand.OrganizationId}/price", new { minimumAmount = 0m, maximumAmount = 0m }),
                     (HttpMethod.Put, $"{Brands}/{brand.OrganizationId}/start", new { startsOn = Today }),
                     (HttpMethod.Delete, $"{Brands}/{brand.OrganizationId}/price/next", null), (HttpMethod.Get, $"{Brands}/{brand.OrganizationId}/orders", null),
                 })
        {
            // The owner of the brand isn't one of us.
            await brand.Client.SendExpectingAsync(method, path, body, HttpStatusCode.Forbidden);
            using var nobody = factory.CreateClient();
            using var request = new HttpRequestMessage(method, path);
            Assert.Equal(HttpStatusCode.Unauthorized, (await nobody.SendAsync(request)).StatusCode);
        }

        Assert.False((await brand.Client.GetExpectingOkAsync("/api/v1/me")).GetProperty("isPlatformTeam").GetBoolean());
        var (team, email, userId) = await TeamLoginAsync();
        Assert.True((await team.GetExpectingOkAsync("/api/v1/me")).GetProperty("isPlatformTeam").GetBoolean());
        Assert.Equal("not_agreed", (await ListedAsync(team))[brand.OrganizationId].Text("step"));
        var path1 = $"{Brands}/{brand.OrganizationId}";

        // Before the owner agreed, a new price is the one they'll be asked about.
        foreach (var wrong in new object[] { new { minimumAmount = 5_000m, maximumAmount = 4_000m }, new { minimumAmount = -1m, maximumAmount = 4_000m }, new { minimumAmount = 1.005m, maximumAmount = 4_000m }, new { maximumAmount = 4_000m } })
        {
            await team.SendExpectingAsync(HttpMethod.Put, $"{path1}/price", wrong, HttpStatusCode.BadRequest);
        }

        await team.SendExpectingAsync(HttpMethod.Put, $"{path1}/price", new { minimumAmount = 2_000m, maximumAmount = 10_000m, reason = "  First brand " }, HttpStatusCode.OK);
        Assert.Equal((3m, 2_000m, 10_000m), PriceOf((await PlanAsync(brand)).GetProperty("price")));
        Assert.Equal("not_agreed", (await team.SendExpectingAsync(HttpMethod.Put, $"{path1}/start", new { startsOn = Today }, HttpStatusCode.Conflict)).Text("code"));
        await brand.Client.PostExpectingAsync($"{Plan}/agree", new { ratePercent = 3m, minimumAmount = 2_000m, maximumAmount = 10_000m }, HttpStatusCode.OK);
        Assert.Equal("not_started", (await ListedAsync(team))[brand.OrganizationId].Text("step"));

        // After that it holds from the next month. Another one takes its place, and it can be taken back.
        var next = Month.AddMonths(1);
        var changed = await team.SendExpectingAsync(HttpMethod.Put, $"{path1}/price", new { minimumAmount = 5_000m, maximumAmount = 30_000m }, HttpStatusCode.OK);
        Assert.Equal((Written(next), 3m, 5_000m, 30_000m), NextOf(changed));
        await team.SendExpectingAsync(HttpMethod.Put, $"{path1}/price", new { minimumAmount = 6_000m, maximumAmount = 30_000m, reason = "More orders" }, HttpStatusCode.OK);
        var plan = await PlanAsync(brand);
        Assert.Equal((Written(next), 3m, 6_000m, 30_000m), NextOf(plan));
        Assert.Equal((3m, 2_000m, 10_000m), PriceOf(plan.GetProperty("price")));
        Assert.DoesNotContain("More orders", plan.GetRawText());
        changed = await team.SendExpectingAsync(HttpMethod.Delete, $"{path1}/price/next", null, HttpStatusCode.OK);
        Assert.Equal(JsonValueKind.Null, changed.GetProperty("nextPrice").ValueKind);
        // Saving what it is today also takes the coming one away.
        await team.SendExpectingAsync(HttpMethod.Put, $"{path1}/price", new { minimumAmount = 7_000m, maximumAmount = 30_000m }, HttpStatusCode.OK);
        changed = await team.SendExpectingAsync(HttpMethod.Put, $"{path1}/price", new { minimumAmount = 2_000m, maximumAmount = 10_000m }, HttpStatusCode.OK);
        Assert.Equal(JsonValueKind.Null, changed.GetProperty("nextPrice").ValueKind);
        var prices = changed.GetProperty("prices").EnumerateArray().ToList();
        Assert.Equal([(7_000m, true), (6_000m, true), (5_000m, true), (2_000m, false)], prices.Select(p => (Money(p, "minimumAmount"), p.GetProperty("isCancelled").GetBoolean())));
        Assert.Equal(("First brand", email), (prices[3].Text("reason"), prices[3].Text("setBy")));
        Assert.Equal((3m, 2_000m, 10_000m), PriceOf(changed.GetProperty("agreed")));

        // The day it starts.
        await team.SendExpectingAsync(HttpMethod.Put, $"{path1}/start", new { startsOn = Today.AddDays(-1) }, HttpStatusCode.BadRequest);
        await team.SendExpectingAsync(HttpMethod.Put, $"{path1}/start", new { startsOn = Today.AddYears(2) }, HttpStatusCode.BadRequest);
        changed = await team.SendExpectingAsync(HttpMethod.Put, $"{path1}/start", new { startsOn = Today.AddDays(40) }, HttpStatusCode.OK);
        Assert.Equal(("not_started", true, JsonValueKind.Null), (changed.GetProperty("brand").Text("step"), changed.GetProperty("startChosen").GetBoolean(), changed.GetProperty("thisMonth").ValueKind));
        Assert.Equal(JsonValueKind.Null, (await PlanAsync(brand)).GetProperty("thisMonth").ValueKind);
        await team.SendExpectingAsync(HttpMethod.Put, $"{path1}/start", new { startsOn = (DateOnly?)null }, HttpStatusCode.OK);
        Assert.Equal(JsonValueKind.Null, (await PlanAsync(brand)).GetProperty("startsOn").ValueKind);
        changed = await team.SendExpectingAsync(HttpMethod.Put, $"{path1}/start", new { startsOn = Today }, HttpStatusCode.OK);
        Assert.Equal(("counting", true), (changed.GetProperty("brand").Text("step"), changed.GetProperty("canMoveStart").GetBoolean()));

        // Our team sees which orders, and never who bought.
        await SoldAsync(brand, "web_store", [new(700m)], at: Now);
        var orders = await team.GetExpectingOkAsync($"{path1}/orders");
        Assert.Equal(700m, Money(Items(orders).Single(), "amount"));
        Assert.DoesNotContain("Shopper", orders.GetRawText());

        // A price that starts on the 1st is the one the month after uses, and what's over keeps its own.
        await team.SendExpectingAsync(HttpMethod.Put, $"{path1}/price", new { minimumAmount = 8_000m, maximumAmount = 9_000m }, HttpStatusCode.OK);
        await AMonthPassesAsync(brand);
        plan = await PlanAsync(brand);
        Assert.Equal((8_000m, 9_000m), (Money(ThisMonth(plan), "minimumAmount"), Money(ThisMonth(plan), "maximumAmount")));
        Assert.Equal(10_000m, Money(Months(plan)[0], "maximumAmount"));
        Assert.Equal("month_over", (await team.SendExpectingAsync(HttpMethod.Put, $"{path1}/start", new { startsOn = Today }, HttpStatusCode.Conflict)).Text("code"));

        // Off the list is out at once.
        await IntegrationDatabase.ExecuteAsync("delete from public.platform_admins where user_id = @id", ("id", userId));
        await team.SendExpectingAsync(HttpMethod.Get, Brands, null, HttpStatusCode.Forbidden);
    }

    // Brands, their orders and time ------------------------------------------------------------------

    private static DateTimeOffset Now => DateTimeOffset.UtcNow;

    /// <param name="Inside">The price has its GST in it.</param>
    /// <param name="IsPlan">A subscription, which counts box by box.</param>
    private sealed record Item(decimal Price, int Quantity = 1, decimal Rate = 0m, bool Inside = true, decimal Discount = 0m, bool IsPlan = false);

    private async Task<TestFarm> AgreedAsync(string label, DateOnly? startsOn)
    {
        var brand = await factory.CreateBrandAsync(label);
        await AgreeAsync(brand, startsOn);
        return brand;
    }

    private static async Task AgreeAsync(TestFarm brand, DateOnly? startsOn)
    {
        await brand.Client.PostExpectingAsync($"{Plan}/agree", UsualPrice, HttpStatusCode.OK);
        if (startsOn is not null)
        {
            await IntegrationDatabase.ExecuteAsync(
                "update public.platform_fee_accounts set starts_on = @day, agreed_at = least(agreed_at, @day::timestamp at time zone 'Asia/Kolkata') where organization_id = @id",
                ("id", brand.OrganizationId), ("day", startsOn));
            await IntegrationDatabase.ExecuteAsync(
                "update public.platform_fee_prices set starts_on = date_trunc('month', @day::date) where organization_id = @id", ("id", brand.OrganizationId), ("day", startsOn));
        }
    }

    /// <summary>An order as the app, the web store or staff save it.</summary>
    /// <param name="at">When it was delivered, or sent when it isn't delivered.</param>
    /// <param name="total">What it came to, when it's less than its lines.</param>
    private static async Task<Guid> SoldAsync(
        TestFarm brand, string channel, Item[] items, decimal fee = 0m, string status = "delivered", DateTimeOffset? at = null, decimal? total = null, decimal less = 0m)
    {
        var id = await IntegrationDatabase.ScalarAsync<Guid>("""
            with place as (select id from public.facilities where organization_id = @org order by is_primary desc limit 1),
            buyer as (
                insert into public.customers (organization_id, name, account_number, currency, customer_type, delivery_address_line1, delivery_city, delivery_postal_code, delivery_country)
                values (@org, 'Shopper', 'c-' || gen_random_uuid(), 'INR', 'direct_consumer', '', '', '', 'IN') returning id)
            insert into public.sales_orders (organization_id, facility_id, customer_id, order_number, status, channel, order_date, currency, target_delivery_date,
                delivery_recipient_name, delivery_address_line1, delivery_city, delivery_postal_code, delivery_country, delivered_at, delivery_started_at)
            select @org, place.id, buyer.id, 'f-' || substr(md5(random()::text), 1, 10), 'confirmed', @channel, current_date, 'INR', current_date, 'Shopper', '', '', '', 'IN', null, null
            from place, buyer returning id
            """, ("org", brand.OrganizationId), ("channel", channel));
        var number = 0;
        var product = await IntegrationDatabase.ScalarAsync<Guid>("""
            with there as (select id from public.products where organization_id = @org and name = 'Thing'),
            made as (insert into public.products (organization_id, name, sku, product_type, unit_price, currency, counts_stock)
                     select @org, 'Thing', 'thing', 'other', 1, 'INR', false where not exists (select 1 from there) returning id)
            select id from there union all select id from made
            """, ("org", brand.OrganizationId));
        foreach (var item in fee > 0m ? [.. items, new Item(fee)] : items)
        {
            var isFee = number == items.Length;
            await IntegrationDatabase.ExecuteAsync("""
                insert into public.sales_order_lines (organization_id, sales_order_id, line_number, line_kind, product_id, product_name, product_sku, quantity_ordered, unit_price,
                    tax_rate_percent, discount_percent, price_includes_tax)
                values (@org, @id, @number, @kind, @product, 'Thing', 'thing', @quantity, @price, @rate, @discount, @inside)
                """,
                ("org", brand.OrganizationId), ("id", id), ("number", ++number), ("kind", isFee ? "delivery_fee" : "product"),
                ("product", isFee || item.IsPlan ? null : product), ("quantity", item.Quantity), ("price", item.Price), ("rate", item.Rate), ("discount", item.Discount),
                ("inside", item.Inside));
        }

        await IntegrationDatabase.ExecuteAsync("""
            update public.sales_orders so
            set total_amount = coalesce(@total::numeric, greatest(l.total - @less, 0))
            from (select sum(line_total) as total from public.sales_order_lines where sales_order_id = @id) l where so.id = @id;
            """, ("id", id), ("total", total), ("less", less));
        if (status != "confirmed")
        {
            await IntegrationDatabase.ExecuteAsync("""
                update public.sales_orders
                set status = @status::public.sales_order_status,
                    delivered_at = case when @status = 'delivered' then @at::timestamptz end,
                    delivery_started_at = case when @status in ('delivered', 'out_for_delivery') then @at::timestamptz end
                where id = @id
                """, ("id", id), ("status", status), ("at", at ?? Now));
        }

        return id;
    }

    private static Task PayAsync(TestFarm brand, Guid order, bool live) => IntegrationDatabase.ExecuteAsync("""
        insert into public.payments (organization_id, customer_id, payment_number, payment_method, status, currency, amount, amount_allocated, payment_date,
            gateway_provider, gateway_transaction_id, sales_order_id, gateway_live)
        select organization_id, customer_id, 'p-' || substr(md5(random()::text), 1, 10), 'credit_card', 'succeeded', 'INR', 10, 0, current_date,
               'razorpay', 'pay_' || md5(random()::text), id, @live
        from public.sales_orders where id = @id
        """, ("id", order), ("live", live));

    private static async Task<Guid> SubscriptionAsync(TestFarm brand, Guid? order, int boxes, decimal paid)
    {
        var id = Guid.NewGuid();
        // What it's a subscription to doesn't matter here.
        await IntegrationDatabase.ExecuteAsync("""
            set session_replication_role = replica;
            insert into public.branded_subscription_purchases (id, organization_id, plan_id, customer_id, consumer_user_id, status, boxes_total, boxes_done, box_size_grams, first_delivery_date,
                delivery_weekday, varieties, paid_amount, sales_order_id)
            values (@id, @org, gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), 'active', @boxes, 0, 500, current_date, 1, '{}', @paid, @order);
            set session_replication_role = origin;
            """, ("id", id), ("org", brand.OrganizationId), ("boxes", boxes), ("paid", paid), ("order", order));
        return id;
    }

    private static async Task<Guid> BoxAsync(TestFarm brand, Guid subscription, int number, string status)
    {
        var id = await SoldAsync(brand, "subscription", [new(0m)], status: "confirmed");
        await IntegrationDatabase.ExecuteAsync("""
            set session_replication_role = replica;
            update public.sales_orders set subscription_delivery_source = 'branded', subscription_delivery_purchase_id = @plan, subscription_delivery_number = @number,
                status = @status::public.sales_order_status, delivered_at = case when @status = 'delivered' then now() end, updated_at = now()
            where id = @id;
            set session_replication_role = origin;
            """, ("id", id), ("plan", subscription), ("number", number), ("status", status));
        return id;
    }

    private static async Task RefundAsync(TestFarm brand, Guid id, int quantity, decimal? amount = null)
    {
        var order = await brand.Client.GetExpectingOkAsync($"{Orders}/{id}");
        object lines = quantity == 0 ? Array.Empty<object>() : new[] { new { lineId = order.GetProperty("lines")[0].Id(), quantity } };
        var quote = await brand.Client.PostExpectingAsync($"{Orders}/{id}/refunds/quote", new { lines, amount }, HttpStatusCode.OK);
        await brand.Client.PostExpectingAsync($"{Orders}/{id}/refunds", new
        {
            lines,
            amount,
            reason = "quality",
            handMethod = "cash",
            version = quote.Text("version"),
            expectedAmount = Money(quote, "back"),
            cancelsOrder = quote.GetProperty("cancelsOrder").GetBoolean(),
        }, HttpStatusCode.OK);
    }

    /// <summary>Everything that happened to the brand is a month earlier, so the month it was is over.</summary>
    private static async Task AMonthPassesAsync(TestFarm brand, bool opens = true)
    {
        const string Ago = "at time zone 'Asia/Kolkata' - interval '1 month') at time zone 'Asia/Kolkata'";
        await IntegrationDatabase.ExecuteAsync($"""
            set session_replication_role = replica;
            update public.sales_orders set delivered_at = (delivered_at {Ago}, delivery_started_at = (delivery_started_at {Ago}, updated_at = (updated_at {Ago}
            where organization_id = @id;
            update public.platform_fee_accounts set agreed_at = (agreed_at {Ago}, starts_on = starts_on - interval '1 month' where organization_id = @id;
            update public.platform_fee_prices set starts_on = starts_on + interval '100 years' where organization_id = @id;
            update public.platform_fee_prices set starts_on = starts_on - interval '1201 months' where organization_id = @id;
            update public.platform_fee_month_orders set month = month + interval '100 years' where organization_id = @id;
            update public.platform_fee_month_orders set month = month - interval '1201 months', counted_at = (counted_at {Ago} where organization_id = @id;
            update public.platform_fee_months set month = month + interval '100 years', from_date = from_date + interval '100 years' where organization_id = @id;
            update public.platform_fee_months set month = month - interval '1201 months', from_date = from_date - interval '1201 months', closed_at = (closed_at {Ago} where organization_id = @id;
            update public.platform_bills set month = month + interval '100 years', billed_on = billed_on + interval '100 years', due_on = due_on + interval '100 years' where organization_id = @id;
            update public.platform_bills set month = month - interval '1201 months', billed_on = billed_on - interval '1201 months', due_on = due_on - interval '1201 months' where organization_id = @id;
            update public.platform_fee_extras set added_at = (added_at {Ago} where organization_id = @id;
            update public.platform_fee_breaks set stops_on = stops_on - interval '1 month', resumes_on = resumes_on - interval '1 month' where organization_id = @id;
            set session_replication_role = origin;
            """, ("id", brand.OrganizationId));
        if (opens)
        {
            await PlanAsync(brand);
        }
    }

    // What it should come to, worked out the long way ----------------------------------------------------

    private sealed record Known(Guid Id, string Channel, string Status, DateTimeOffset? Delivered, DateTimeOffset? Sent, decimal Total, decimal Reduced, List<KnownLine> Lines);

    private sealed record KnownLine(bool IsItem, int Ordered, int Refunded, decimal Price, decimal Rate, decimal Discount, bool Inside);

    private static async Task<List<Known>> ReadAsync(TestFarm brand)
    {
        await using var conn = await IntegrationDatabase.OpenAsync();
        await using var load = new NpgsqlCommand("""
            select so.id, so.channel, so.status::text, so.delivered_at, so.delivery_started_at, so.total_amount, so.reduced_amount,
                   l.line_kind = 'product', l.quantity_ordered, l.refunded_quantity, l.unit_price, l.tax_rate_percent, l.discount_percent, l.price_includes_tax
            from public.sales_orders so join public.sales_order_lines l on l.sales_order_id = so.id
            where so.organization_id = @id order by so.created_at, so.id, l.line_number
            """, conn);
        load.Parameters.AddWithValue("id", brand.OrganizationId);
        var orders = new Dictionary<Guid, Known>();
        await using var reader = await load.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var id = reader.GetGuid(0);
            if (!orders.TryGetValue(id, out var order))
            {
                DateTimeOffset? At(int i) => reader.IsDBNull(i) ? null : reader.GetFieldValue<DateTimeOffset>(i);
                orders[id] = order = new(id, reader.GetString(1), reader.GetString(2), At(3), At(4), reader.GetDecimal(5), reader.GetDecimal(6), []);
            }

            order.Lines.Add(new(
                reader.GetBoolean(7), reader.GetInt32(8), reader.GetInt32(9), reader.GetDecimal(10), reader.GetDecimal(11), reader.GetDecimal(12), reader.GetBoolean(13)));
        }

        return [.. orders.Values];
    }

    /// <summary>What each order adds to a month, looking at every order the brand ever had.</summary>
    /// <param name="until">The month's end, or null for the month that isn't over.</param>
    private static List<(Guid Id, decimal Adds)> Expected(List<Known> orders, Dictionary<Guid, decimal> had, DateOnly starts, DateOnly? until)
    {
        var end = until is { } day ? InIndia(day) : DateTimeOffset.MaxValue;
        var adds = new List<(Guid, decimal)>();
        foreach (var order in orders.Where(o => o.Channel is "web_store" or "app" or "shiso" or "whatsapp" or "instagram"))
        {
            DateTimeOffset? arrived = order.Status switch
            {
                "delivered" => order.Delivered,
                "out_for_delivery" when order.Sent <= Now.AddDays(-15) => order.Sent!.Value.AddDays(15),
                _ => null,
            };
            var counts = arrived >= InIndia(starts) && (arrived < end || had.ContainsKey(order.Id));
            var worth = counts ? Worth(order) : 0m;
            var adding = worth - had.GetValueOrDefault(order.Id);
            if (adding != 0m)
            {
                adds.Add((order.Id, adding));
            }
        }

        return adds;
    }

    private static Task<DateOnly> StartedAsync(TestFarm brand) =>
        IntegrationDatabase.ScalarAsync<DateOnly>("select starts_on from public.platform_fee_accounts where organization_id = @id", brand.OrganizationId);

    private static DateTimeOffset InIndia(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(5.5));

    private static decimal Worth(Known order)
    {
        decimal Of(KnownLine line, bool withTax)
        {
            var amounts = OrderAmounts.Line(line.Ordered - line.Refunded, line.Price, line.Rate, line.Discount, line.Inside);
            return withTax ? amounts.Total : amounts.Subtotal;
        }

        decimal Full(KnownLine line, bool withTax) => Of(line with { Refunded = 0 }, withTax);
        var (items, all) = (order.Lines.Where(l => l.IsItem).Sum(l => Of(l, false)), order.Lines.Sum(l => Of(l, true)));
        var (itemsSold, allSold) = (order.Lines.Where(l => l.IsItem).Sum(l => Full(l, false)), order.Lines.Sum(l => Full(l, true)));
        static decimal Part(decimal of, decimal worth, decimal whole) =>
            whole <= 0m ? 0m : Math.Round(of * Math.Min(1m, worth / whole), 2, MidpointRounding.AwayFromZero);
        return Math.Min(Part(items, Math.Max(order.Total - order.Reduced, 0m), all), Part(itemsSold, order.Total, allSold));
    }

    // Reading the answers ----------------------------------------------------------------------------------

    /// <summary>Every month's rows add up to it, its money follows from them, and no order has counted for more than once.</summary>
    private static async Task AddsUpAsync(TestFarm brand)
    {
        Assert.Equal(0, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.platform_fee_months m
            left join lateral (select coalesce(sum(r.sold_amount), 0) as sold, coalesce(sum(r.returned_amount), 0) as returned
                               from public.platform_fee_month_orders r where r.organization_id = m.organization_id and r.month = m.month) r on true
            left join public.platform_fee_months before on before.organization_id = m.organization_id and before.month = m.month - interval '1 month'
            where m.organization_id = @id
              and (m.sold_amount <> r.sold or m.returned_amount <> r.returned or m.carried_in <> coalesce(before.carried_out, 0))
            """, brand.OrganizationId));
        Assert.Equal(0, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from (
                select r.sales_order_id from public.platform_fee_month_orders r where r.organization_id = @id
                group by r.sales_order_id having sum(r.sold_amount) < 0 or sum(r.sold_amount - r.returned_amount) < 0) wrong
            """, brand.OrganizationId));
    }

    /// <summary>What a month that's over kept for each order.</summary>
    private static async Task<List<(Guid Id, decimal Adds)>> KeptAsync(TestFarm brand, DateOnly month)
    {
        await using var conn = await IntegrationDatabase.OpenAsync();
        await using var load = new NpgsqlCommand(
            "select sales_order_id, sold_amount - returned_amount from public.platform_fee_month_orders where organization_id = @id and month = @month and sold_amount <> returned_amount", conn);
        load.Parameters.AddWithValue("id", brand.OrganizationId);
        load.Parameters.AddWithValue("month", month);
        var kept = new List<(Guid Id, decimal Adds)>();
        await using var reader = await load.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            kept.Add((reader.GetGuid(0), reader.GetDecimal(1)));
        }

        return [.. kept.OrderBy(k => k.Id)];
    }

    private static async Task<decimal> AllRowsAsync(TestFarm brand)
    {
        var sum = 0m;
        for (var offset = 0; ; offset += 100)
        {
            var page = await OrdersAsync(brand.Client, $"limit=100&offset={offset}");
            sum += Items(page).Sum(i => Money(i, "amount"));
            if (offset + 100 >= page.GetProperty("counted").GetInt32())
            {
                return sum;
            }
        }
    }

    private async Task<HttpClient> TeamAsync() => (await TeamLoginAsync()).Client;

    private async Task<(HttpClient Client, string Email, Guid UserId)> TeamLoginAsync()
    {
        var email = $"team-{Guid.NewGuid():N}@example.com";
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        await IntegrationDatabase.ExecuteAsync("insert into public.platform_admins (user_id) values (@id)", ("id", userId));
        return (factory.CreateClient(TestTokens.Issue(userId, email)), email, userId);
    }

    private static async Task<Dictionary<Guid, JsonElement>> ListedAsync(HttpClient team) =>
        Items(await team.GetExpectingOkAsync(Brands)).ToDictionary(b => b.Id());

    private static Task<JsonElement> PlanAsync(TestFarm brand) => brand.Client.GetExpectingOkAsync(Plan);

    private static Task<JsonElement> OrdersAsync(HttpClient client, string query = "") => client.GetExpectingOkAsync($"{Plan}/orders?{query}");

    private static JsonElement ThisMonth(JsonElement plan) => plan.GetProperty("thisMonth");

    private static List<JsonElement> Months(JsonElement plan) => [.. plan.GetProperty("months").EnumerateArray()];

    private static List<JsonElement> Items(JsonElement of) => [.. of.GetProperty("items").EnumerateArray()];

    private static (decimal Sales, decimal Percent) Sales(JsonElement plan) => (Money(ThisMonth(plan), "sales"), Money(ThisMonth(plan), "percentAmount"));

    private static decimal Money(JsonElement of, string field) => of.GetProperty(field).GetDecimal();

    private static (decimal Rate, decimal Minimum, decimal Maximum) PriceOf(JsonElement price) =>
        (Money(price, "ratePercent"), Money(price, "minimumAmount"), Money(price, "maximumAmount"));

    private static (string From, decimal Rate, decimal Minimum, decimal Maximum) NextOf(JsonElement of)
    {
        var next = of.GetProperty("nextPrice");
        return (next.Text("startsOn"), Money(next, "ratePercent"), Money(next, "minimumAmount"), Money(next, "maximumAmount"));
    }

    private static decimal MinimumFrom(DateOnly day)
    {
        var days = DateTime.DaysInMonth(day.Year, day.Month);
        return Math.Floor(4_000m * (days - day.Day + 1) / days);
    }

    private static string Written(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
