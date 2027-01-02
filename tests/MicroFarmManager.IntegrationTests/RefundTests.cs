using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;
using static MicroFarmManager.IntegrationTests.Infrastructure.FakeRazorpayClient;

namespace MicroFarmManager.IntegrationTests;

/// <summary>
/// Giving money back: what it does to the order, its stock and the customer's money, and that it's given back only
/// once when people press twice, Razorpay goes quiet, or it says no.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class RefundTests(ApiFactory factory)
{
    private const string Orders = "/api/v1/orders";

    [IntegrationFact]
    public async Task ItemsComeOffAnOrderThatIsntSentAndTheMoneyGoesBackThroughRazorpay()
    {
        var shop = await factory.ShopAsync("refund-unsent");
        await ReceiveAsync(shop.Brand, shop.ProductId, 10);
        var (id, payment) = await PaidOrderAsync(shop, 3);
        await AssertNumbersAsync(shop.Brand, shop.ProductId, 10, 3, 7);

        var order = await GetAsync(shop.Brand, id);
        Assert.Equal((true, JsonValueKind.Null), (order.GetProperty("refund").GetProperty("canRefund").GetBoolean(), order.GetProperty("refund").GetProperty("locked").ValueKind));
        var line = order.GetProperty("lines")[0].Id();
        var quote = await QuoteAsync(shop.Brand, id, new { lines = new[] { new { lineId = line, quantity = 1 } } });
        Assert.Equal((100m, 100m, 300m, 100m), (Money(quote, "itemsAmount"), Money(quote, "suggested"), Money(quote, "most"), Money(quote, "back")));
        Assert.Equal((false, false, 3), (quote.GetProperty("sent").GetBoolean(), quote.GetProperty("cancelsOrder").GetBoolean(), quote.GetProperty("lines")[0].GetProperty("left").GetInt32()));
        var part = Assert.Single(quote.GetProperty("parts").EnumerateArray());
        Assert.Equal(("razorpay", 100m, "card", true), (part.Text("method"), Money(part, "amount"), part.Text("paidWith"), part.GetProperty("test").GetBoolean()));

        var made = await RefundAsync(shop.Brand, id, quote, new() { ["lines"] = new[] { new { lineId = line, quantity = 1 } }, ["reason"] = "ran_out", ["note"] = " Told them " });
        Assert.False(made.GetProperty("orderCancelled").GetBoolean());
        var money = made.GetProperty("payments");
        Assert.Equal((200m, 300m, 100m, 0m, 0m, "paid"),
            (Money(money, "totalAmount"), Money(money, "amountPaid"), Money(money, "refundedAmount"), Money(money, "balanceDue"), Money(money, "toRefund"), money.Text("paymentStatus")));
        var refund = Assert.Single(money.GetProperty("refunds").EnumerateArray());
        Assert.Equal((100m, 100m, "staff", "ran_out", "Told them"), (Money(refund, "amount"), Money(refund, "reducedBy"), refund.Text("source"), refund.Text("reason"), refund.Text("note")));
        Assert.Equal(("Forest honey, 500 g", 1, 100m), (refund.GetProperty("items")[0].Text("name"), refund.GetProperty("items")[0].GetProperty("quantity").GetInt32(), Money(refund.GetProperty("items")[0], "amount")));
        var there = Assert.Single(factory.Razorpay.RefundsOf(payment));
        Assert.Equal((100m, "refunded", there.Id), (there.Amount, refund.GetProperty("parts")[0].Text("status"), refund.GetProperty("parts")[0].Text("gatewayRefundId")));

        // It's off the packing slip, back on the shelf, and on the customer's account.
        order = await GetAsync(shop.Brand, id);
        Assert.Equal((2, "to_pack", 100m, 0m), (order.GetProperty("lines")[0].GetProperty("quantityOrdered").GetInt32(), order.Text("step"), Money(order, "refundedAmount"), Money(order, "reducedAmount")));
        await AssertNumbersAsync(shop.Brand, shop.ProductId, 10, 2, 8);
        var told = order.GetProperty("history")[0];
        Assert.Equal(("refunded", 100m, "ran_out", true), (told.Text("kind"), Money(told.GetProperty("detail"), "amount"), told.GetProperty("detail").Text("reason"), told.GetProperty("detail").GetProperty("test").GetBoolean()));
        Assert.Equal(100m, await IntegrationDatabase.ScalarAsync<decimal>(
            "select sum(debit_amount) from public.customer_account_ledger where organization_id = @id and entry_type = 'refund_disbursed'", shop.Brand.OrganizationId));

        var listed = (await shop.Brand.Client.GetExpectingOkAsync($"{Orders}/list")).GetProperty("items")[0];
        Assert.Equal((100m, 200m, 2, "paid"), (Money(listed, "refundedAmount"), Money(listed, "totalAmount"), listed.GetProperty("units").GetInt32(), listed.Text("paymentStatus")));

        // It still goes out with its two jars.
        await StatusAsync(shop.Brand, id, "packed");
        await StatusAsync(shop.Brand, id, "out_for_delivery");
        await AssertNumbersAsync(shop.Brand, shop.ProductId, 8, 0, 8);
        await AssertMoneyAddsUpAsync(id);
    }

    [IntegrationFact]
    public async Task PressingTwiceOrTogetherGivesTheMoneyBackOnce()
    {
        var shop = await factory.ShopAsync("refund-twice");
        await ReceiveAsync(shop.Brand, shop.ProductId, 10);
        var (id, payment) = await PaidOrderAsync(shop, 5);
        var line = (await GetAsync(shop.Brand, id)).GetProperty("lines")[0].Id();
        var body = new Dictionary<string, object?> { ["lines"] = new[] { new { lineId = line, quantity = 2 } }, ["reason"] = "damaged" };
        var quote = await QuoteAsync(shop.Brand, id, body);

        // The same press, sent twice.
        var key = Guid.NewGuid().ToString();
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await PressAsync(shop.Brand.Client, id, Complete(quote, body), key)).Status);
        }

        Assert.Equal(200m, Assert.Single(factory.Razorpay.RefundsOf(payment)).Amount);

        // Six presses at once, each its own.
        quote = await QuoteAsync(shop.Brand, id, body);
        var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => PressAsync(shop.Brand.Client, id, Complete(quote, body), Guid.NewGuid().ToString())));
        Assert.Single(answers, a => a.Status == HttpStatusCode.OK);
        Assert.All(answers.Where(a => a.Status != HttpStatusCode.OK), a => Assert.Equal((HttpStatusCode.Conflict, "refund_changed"), (a.Status, a.Body.Text("code"))));
        Assert.Equal(400m, factory.Razorpay.RefundsOf(payment).Sum(r => r.Amount));
        Assert.Equal(1, (await GetAsync(shop.Brand, id)).GetProperty("lines")[0].GetProperty("quantityOrdered").GetInt32());
        await AssertMoneyAddsUpAsync(id);
    }

    [IntegrationFact]
    public async Task ALostAnswerIsLookedUpBeforeItsAskedForAgain()
    {
        var shop = await factory.ShopAsync("refund-lost");
        foreach (var (answer, before) in new[] { (RefundAnswer.AnswerLost, 1), (RefundAnswer.NeverArrives, 0), (RefundAnswer.Busy, 0), (RefundAnswer.AlreadyThere, 1) })
        {
            var (id, payment) = await PaidOrderAsync(shop, 2);
            NextRefunds(shop, answer);
            var made = await RefundItemsAsync(shop.Brand, id, 1);
            var part = OnlyPart(made.GetProperty("payments"));
            // It's kept as "checking", and the money counts as gone so nobody can give it back a second time.
            Assert.Equal(("waiting", 100m), (part.Text("status"), Money(made.GetProperty("payments"), "refundedAmount")));
            Assert.Equal(before, factory.Razorpay.RefundsOf(payment).Count);
            await RetryAsync(shop.Brand, id, made.GetProperty("refundId").GetGuid(), null, HttpStatusCode.Conflict);

            // Not yet: it was asked a moment ago.
            await CheckRefundsAsync(id, minutesLater: 0);
            Assert.Equal("waiting", OnlyPart(await PaymentsAsync(shop.Brand, id)).Text("status"));
            await CheckRefundsAsync(id, minutesLater: 2);
            Assert.Equal("refunded", OnlyPart(await PaymentsAsync(shop.Brand, id)).Text("status"));
            Assert.Equal(100m, Assert.Single(factory.Razorpay.RefundsOf(payment)).Amount);
            await AssertMoneyAddsUpAsync(id);
        }
    }

    [IntegrationFact]
    public async Task ARefusedRefundSaysWhyAndCanBeTriedAgainOrGivenByHand()
    {
        var shop = await factory.ShopAsync("refund-refused");
        var (id, payment) = await PaidOrderAsync(shop, 4);
        NextRefunds(shop, RefundAnswer.Refuse, RefundAnswer.Refuse);
        var made = await RefundItemsAsync(shop.Brand, id, 1);
        var refundId = made.GetProperty("refundId").GetGuid();
        var money = made.GetProperty("payments");
        Assert.Equal(("failed", 0m, "paid", 100m), (OnlyPart(money).Text("status"), Money(money, "refundedAmount"), money.Text("paymentStatus"), Money(money, "toRefund")));
        Assert.Contains("enough balance", OnlyPart(money).Text("error"), StringComparison.Ordinal);
        Assert.Equal("refund_failed", (await GetAsync(shop.Brand, id)).GetProperty("history")[0].Text("kind"));

        // The second try is refused too, and the third goes through. Pressing it again finds nothing to do.
        money = (await RetryAsync(shop.Brand, id, refundId, null, HttpStatusCode.OK)).GetProperty("payments");
        Assert.Equal(["failed", "failed"], Parts(money).Select(p => p.Text("status")));
        Assert.Equal([true, false], Parts(money).Select(p => p.GetProperty("triedAgain").GetBoolean()));
        money = (await RetryAsync(shop.Brand, id, refundId, null, HttpStatusCode.OK)).GetProperty("payments");
        Assert.Equal(["failed", "failed", "refunded"], Parts(money).Select(p => p.Text("status")));
        Assert.Equal(100m, Money(money, "refundedAmount"));
        Assert.Equal("nothing_failed", (await RetryAsync(shop.Brand, id, refundId, null, HttpStatusCode.Conflict)).Text("code"));
        Assert.Equal(100m, Assert.Single(factory.Razorpay.RefundsOf(payment)).Amount);

        // Another one is given back in cash instead. Then it turns out that nobody did.
        NextRefunds(shop, RefundAnswer.Refuse);
        made = await RefundItemsAsync(shop.Brand, id, 1);
        refundId = made.GetProperty("refundId").GetGuid();
        await RetryAsync(shop.Brand, id, refundId, "gold", HttpStatusCode.BadRequest);
        var tries = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            using var response = await shop.Brand.Client.PostAsJsonAsync($"{Orders}/{id}/refunds/{refundId}/retry", new { handMethod = "cash" });
            return response.StatusCode;
        }));
        Assert.Single(tries, HttpStatusCode.OK);
        money = await PaymentsAsync(shop.Brand, id);
        var byHand = Parts(money).Single(p => p.Text("method") == "by_hand");
        Assert.Equal(("refunded", "cash", 200m), (byHand.Text("status"), byHand.Text("handMethod"), Money(money, "refundedAmount")));
        var takeBack = $"{Orders}/{id}/refunds/{refundId}/take-back";
        money = (await shop.Brand.Client.PostExpectingAsync(takeBack, new { partId = byHand.Id() }, HttpStatusCode.OK)).GetProperty("payments");
        Assert.Equal((100m, 100m), (Money(money, "refundedAmount"), Money(money, "toRefund")));
        Assert.Equal("refund_not_possible", (await shop.Brand.Client.PostExpectingAsync(takeBack, new { partId = byHand.Id() }, HttpStatusCode.Conflict)).Text("code"));
        await shop.Brand.Client.PostExpectingAsync(takeBack, new { partId = Guid.NewGuid() }, HttpStatusCode.NotFound);

        // What's still held can go back on its own, with no item to choose.
        var quote = await QuoteAsync(shop.Brand, id, new { });
        Assert.Equal((100m, 100m), (Money(quote, "extra"), Money(quote, "back")));
        money = (await RefundAsync(shop.Brand, id, quote, new() { ["reason"] = "other" })).GetProperty("payments");
        Assert.Equal((200m, 0m), (Money(money, "refundedAmount"), Money(money, "toRefund")));
        Assert.Equal(["refunded", "refund_taken_back", "refunded", "refund_failed", "refunded"],
            (await GetAsync(shop.Brand, id)).GetProperty("history").EnumerateArray().Take(5).Select(e => e.Text("kind")));
        await AssertMoneyAddsUpAsync(id);
    }

    [IntegrationFact]
    public async Task ARefusedRefundThatWentThroughAfterAllIsntMadeAgain()
    {
        var shop = await factory.ShopAsync("refund-after-all");
        var (id, payment) = await PaidOrderAsync(shop, 2);
        NextRefunds(shop, RefundAnswer.Refuse);
        var made = await RefundItemsAsync(shop.Brand, id, 1);
        var part = OnlyPart(made.GetProperty("payments")).Id();
        // Razorpay has it under our number, whatever it said.
        await factory.Razorpay.CreateRefundAsync(new RazorpayCredentials(shop.KeyId, ValidSecret), payment, 100m, part, id, CancellationToken.None);
        var money = (await RetryAsync(shop.Brand, id, made.GetProperty("refundId").GetGuid(), null, HttpStatusCode.OK)).GetProperty("payments");
        Assert.Equal(("refunded", 100m), (OnlyPart(money).Text("status"), Money(money, "refundedAmount")));
        Assert.Single(factory.Razorpay.RefundsOf(payment));
        await AssertMoneyAddsUpAsync(id);
    }

    [IntegrationFact]
    public async Task RazorpaysMessagesFinishARefundOnceAndAddOnesMadeOnItsOwnSite()
    {
        var shop = await factory.ShopAsync("refund-hook");
        var (id, payment) = await PaidOrderAsync(shop, 4);
        NextRefunds(shop, RefundAnswer.OnItsWay, RefundAnswer.OnItsWay);
        var first = OnlyPart((await RefundItemsAsync(shop.Brand, id, 1)).GetProperty("payments"));
        Assert.Equal("on_its_way", first.Text("status"));
        var there = factory.Razorpay.RefundsOf(payment)[0];

        // Twice at once, and once more later: it's one refund, and one line on the customer's account.
        var body = RefundEvent("refund.processed", factory.Razorpay.FinishRefund(there.Id, "processed"));
        await Task.WhenAll(WebhookAsync(shop, body), WebhookAsync(shop, body));
        await WebhookAsync(shop, body);
        var money = await PaymentsAsync(shop.Brand, id);
        Assert.Equal(("refunded", 100m), (OnlyPart(money).Text("status"), Money(money, "refundedAmount")));

        // The next one fails days later.
        await RefundItemsAsync(shop.Brand, id, 1);
        there = factory.Razorpay.RefundsOf(payment)[1];
        await WebhookAsync(shop, RefundEvent("refund.failed", factory.Razorpay.FinishRefund(there.Id, "failed")));
        money = await PaymentsAsync(shop.Brand, id);
        Assert.Equal((100m, 100m, "failed"), (Money(money, "refundedAmount"), Money(money, "toRefund"), Parts(money)[0].Text("status")));

        // Someone at the brand uses Razorpay's own page: the money still held goes first, then the order is worth less.
        var theirs = factory.Razorpay.RefundOnTheirSite(payment, 150m);
        await Task.WhenAll(WebhookAsync(shop, RefundEvent("refund.processed", theirs)), WebhookAsync(shop, RefundEvent("refund.processed", theirs)));
        money = await PaymentsAsync(shop.Brand, id);
        Assert.Equal((250m, 0m, 50m, 3), (Money(money, "refundedAmount"), Money(money, "toRefund"), Money(money, "reducedAmount"), money.GetProperty("refunds").GetArrayLength()));
        var newest = money.GetProperty("refunds")[0];
        Assert.Equal(("razorpay", 150m, 50m, JsonValueKind.Null), (newest.Text("source"), Money(newest, "amount"), Money(newest, "reducedBy"), newest.GetProperty("reason").ValueKind));

        // One from the brand's other shop, and one we can't read, are answered so Razorpay stops asking.
        await WebhookAsync(shop, RefundEvent("refund.processed", new RazorpayRefund("rfnd_other", "pay_other", 70m, "processed", null)));
        await WebhookAsync(shop, """{"entity":"event","event":"refund.processed","payload":{"refund":{"entity":{"id":"rfnd_x"}}}}""");
        Assert.Equal(250m, Money(await PaymentsAsync(shop.Brand, id), "refundedAmount"));
        await AssertMoneyAddsUpAsync(id);
    }

    [IntegrationFact]
    public async Task AWaitingRefundIsFinishedByRazorpaysMessageToo()
    {
        var shop = await factory.ShopAsync("refund-hook-first");
        var (id, payment) = await PaidOrderAsync(shop, 2);
        NextRefunds(shop, RefundAnswer.AnswerLost);
        await RefundItemsAsync(shop.Brand, id, 1);
        await WebhookAsync(shop, RefundEvent("refund.processed", Assert.Single(factory.Razorpay.RefundsOf(payment))));
        var money = await PaymentsAsync(shop.Brand, id);
        Assert.Equal((1, "refunded"), (money.GetProperty("refunds").GetArrayLength(), OnlyPart(money).Text("status")));
        await CheckRefundsAsync(id, minutesLater: 60);
        Assert.Single(factory.Razorpay.RefundsOf(payment));
        await AssertMoneyAddsUpAsync(id);
    }

    [IntegrationFact]
    public async Task AfterItsSentItemsStayOnTheOrderAndGoInStockOnlyWhenTheyCanBeSold()
    {
        var shop = await factory.ShopAsync("refund-sent");
        var brand = shop.Brand;
        await ReceiveAsync(brand, shop.ProductId, 3, Today.AddDays(30));
        await ReceiveAsync(brand, shop.ProductId, 7, Today.AddDays(90));
        var (id, payment) = await PaidOrderAsync(shop, 5);
        await StatusAsync(brand, id, "packed");
        await StatusAsync(brand, id, "out_for_delivery");
        await StatusAsync(brand, id, "delivered");
        await AssertNumbersAsync(brand, shop.ProductId, 5, 0, 5);

        var line = (await GetAsync(brand, id)).GetProperty("lines")[0].Id();
        var body = new Dictionary<string, object?> { ["lines"] = new[] { new { lineId = line, quantity = 1 } }, ["reason"] = "damaged" };
        var quote = await QuoteAsync(brand, id, body);
        Assert.True(quote.GetProperty("sent").GetBoolean());
        await RefundAsync(brand, id, quote, body);
        await AssertNumbersAsync(brand, shop.ProductId, 5, 0, 5);
        var order = await GetAsync(brand, id);
        var one = order.GetProperty("lines")[0];
        Assert.Equal((5, 1, 500m, 100m, 100m, "delivered", "paid"),
            (one.GetProperty("quantityOrdered").GetInt32(), one.GetProperty("refundedQuantity").GetInt32(), Money(order, "totalAmount"),
                Money(order, "reducedAmount"), Money(order, "refundedAmount"), order.Text("status"), order.Text("paymentStatus")));

        // Two came back: one can be sold again, and one can't.
        await RefundItemsAsync(brand, id, 1, new { cameBack = true });
        await AssertNumbersAsync(brand, shop.ProductId, 5, 0, 5);
        await RefundItemsAsync(brand, id, 1, new { cameBack = true, putInStock = true });
        await AssertNumbersAsync(brand, shop.ProductId, 6, 0, 6);
        await QuoteAsync(brand, id, new { lines = new[] { new { lineId = line, quantity = 1, putInStock = true } } }, HttpStatusCode.BadRequest);
        Assert.Equal(["returned", "refunded", "returned"], (await GetAsync(brand, id)).GetProperty("history").EnumerateArray().Take(3).Select(e => e.Text("kind")));

        // It can go back to Sent, and never to Packed, because it isn't the same box any more.
        order = await GetAsync(brand, id);
        Assert.Equal("out_for_delivery", order.GetProperty("actions").Text("backStatus"));
        await brand.Client.PostExpectingAsync($"{Orders}/{id}/back", new { status = "delivered" }, HttpStatusCode.OK);
        Assert.Equal(JsonValueKind.Null, (await GetAsync(brand, id)).GetProperty("actions").GetProperty("backStatus").ValueKind);
        await brand.Client.PostExpectingAsync($"{Orders}/{id}/back", new { status = "out_for_delivery" }, HttpStatusCode.Conflict);

        // The rest, past its best before: the money goes back, and it can't be sold again.
        await IntegrationDatabase.ExecuteAsync("update public.packaged_stock set best_by_date = @day, pack_date = @day where product_id = @id",
            ("day", Today.AddDays(-1)), ("id", shop.ProductId));
        quote = await QuoteAsync(brand, id, new { });
        Assert.False(quote.GetProperty("lines")[0].GetProperty("canGoInStock").GetBoolean());
        await QuoteAsync(brand, id, new { lines = new[] { new { lineId = line, quantity = 2, cameBack = true, putInStock = true } } }, HttpStatusCode.BadRequest);
        var made = await RefundItemsAsync(brand, id, 2);
        Assert.Equal((500m, "refunded"), (Money(made.GetProperty("payments"), "refundedAmount"), made.GetProperty("payments").Text("paymentStatus")));
        Assert.Equal(500m, factory.Razorpay.RefundsOf(payment).Sum(r => r.Amount));
        await QuoteAsync(brand, id, new { lines = new[] { new { lineId = line, quantity = 1 } } }, HttpStatusCode.BadRequest);
        await AssertMoneyAddsUpAsync(id);
    }

    [IntegrationFact]
    public async Task ASentOrderThatIsCancelledPutsBackOnlyWhatWasntRefunded()
    {
        var shop = await factory.ShopAsync("refund-then-cancel");
        await ReceiveAsync(shop.Brand, shop.ProductId, 3, Today.AddDays(30));
        await ReceiveAsync(shop.Brand, shop.ProductId, 7, Today.AddDays(90));
        var (id, _) = await PaidOrderAsync(shop, 6);
        await StatusAsync(shop.Brand, id, "packed");
        await StatusAsync(shop.Brand, id, "out_for_delivery");
        await RefundItemsAsync(shop.Brand, id, 1);
        await RefundItemsAsync(shop.Brand, id, 1, new { cameBack = true, putInStock = true });
        await AssertNumbersAsync(shop.Brand, shop.ProductId, 5, 0, 5);
        await shop.Brand.Client.PostExpectingAsync($"{Orders}/{id}/cancel", new
        {
            itemsCameBack = true, refund = "now", reasonCode = "changed_mind", expectedRefund = 400,
        }, HttpStatusCode.OK);
        await AssertNumbersAsync(shop.Brand, shop.ProductId, 9, 0, 9);
        var money = await PaymentsAsync(shop.Brand, id);
        Assert.Equal((600m, "refunded", 0m), (Money(money, "refundedAmount"), money.Text("paymentStatus"), Money(money, "toRefund")));
        await AssertMoneyAddsUpAsync(id);
    }

    [IntegrationFact]
    public async Task RefundingEverythingBeforeItsSentCancelsTheOrder()
    {
        var shop = await factory.ShopAsync("refund-all");
        await ReceiveAsync(shop.Brand, shop.ProductId, 10);
        var (id, payment) = await PaidOrderAsync(shop, 3);
        var line = (await GetAsync(shop.Brand, id)).GetProperty("lines")[0].Id();
        var body = new Dictionary<string, object?> { ["lines"] = new[] { new { lineId = line, quantity = 3, putInStock = false } }, ["reason"] = "damaged" };
        var quote = await QuoteAsync(shop.Brand, id, body);
        Assert.True(quote.GetProperty("cancelsOrder").GetBoolean());
        // Nobody told them yet that it cancels the order.
        var refused = await PressAsync(shop.Brand.Client, id, Complete(quote, body, cancels: false), Guid.NewGuid().ToString());
        Assert.Equal((HttpStatusCode.Conflict, "cancels_order"), (refused.Status, refused.Body.Text("code")));
        using var refunder = await factory.MemberAsync(shop.Brand, "refunds", "edit");
        Assert.Equal(HttpStatusCode.Forbidden, (await PressAsync(refunder, id, Complete(quote, body), Guid.NewGuid().ToString())).Status);
        Assert.Empty(factory.Razorpay.RefundsOf(payment));

        var made = await RefundAsync(shop.Brand, id, quote, body);
        Assert.True(made.GetProperty("orderCancelled").GetBoolean());
        var order = await GetAsync(shop.Brand, id);
        Assert.Equal(("cancelled", "refunded", 300m, "Damaged"), (order.Text("status"), order.Text("paymentStatus"), Money(order, "refundedAmount"), order.Text("cancelReason")));
        // Three broken jars left the count.
        await AssertNumbersAsync(shop.Brand, shop.ProductId, 7, 0, 7);
        Assert.Equal(300m, Assert.Single(factory.Razorpay.RefundsOf(payment)).Amount);
        await AssertMoneyAddsUpAsync(id);
    }

    [IntegrationFact]
    public async Task CancellingAPaidOrderGivesTheMoneyBackNowOrLater()
    {
        var shop = await factory.ShopAsync("refund-cancel");
        await ReceiveAsync(shop.Brand, shop.ProductId, 10);
        using var editor = await factory.MemberAsync(shop.Brand, "orders", "edit");

        var (id, payment) = await PaidOrderAsync(shop, 2);
        object Cancel(string refund, decimal? expected = 200) => new { reason = "They called", reasonCode = "changed_mind", refund, expectedRefund = expected };
        await editor.PostExpectingAsync($"{Orders}/{id}/cancel", Cancel("now"), HttpStatusCode.Forbidden);
        var changed = await shop.Brand.Client.PostExpectingAsync($"{Orders}/{id}/cancel", Cancel("now", 150), HttpStatusCode.Conflict);
        Assert.Equal(("refund_amount_changed", 200m), (changed.Text("code"), Money(changed, "amount")));
        await shop.Brand.Client.PostExpectingAsync($"{Orders}/{id}/cancel", new { refund = "now", expectedRefund = 200 }, HttpStatusCode.BadRequest);
        await shop.Brand.Client.PostExpectingAsync($"{Orders}/{id}/cancel", Cancel("soon"), HttpStatusCode.BadRequest);
        Assert.Equal("confirmed", await OrderStatusAsync(id));
        var cancelled = await shop.Brand.Client.PostExpectingAsync($"{Orders}/{id}/cancel", Cancel("now"), HttpStatusCode.OK);
        Assert.Equal(("cancelled", "refunded", 200m), (cancelled.Text("status"), cancelled.Text("paymentStatus"), Money(cancelled, "refundedAmount")));
        Assert.Equal(200m, Assert.Single(factory.Razorpay.RefundsOf(payment)).Amount);
        await AssertNumbersAsync(shop.Brand, shop.ProductId, 10, 0, 10);
        await AssertMoneyAddsUpAsync(id);

        // Someone who can't refund cancels it, and an owner gives the money back later.
        (id, payment) = await PaidOrderAsync(shop, 3);
        await editor.PostExpectingAsync($"{Orders}/{id}/cancel", new { refund = "later", reasonCode = "ran_out", keepOutOfStock = true }, HttpStatusCode.OK);
        await AssertNumbersAsync(shop.Brand, shop.ProductId, 7, 0, 7);
        var money = await PaymentsAsync(shop.Brand, id);
        Assert.Equal((300m, 0m, "paid", 0), (Money(money, "toRefund"), Money(money, "balanceDue"), money.Text("paymentStatus"), money.GetProperty("refunds").GetArrayLength()));
        var quote = await QuoteAsync(shop.Brand, id, new { });
        Assert.Equal((300m, 0m), (Money(quote, "suggested"), Money(quote, "dueAfter")));
        await QuoteAsync(shop.Brand, id, new { lines = new[] { new { lineId = quote.GetProperty("lines")[0].GetProperty("lineId").GetGuid(), quantity = 1 } } }, HttpStatusCode.BadRequest);
        // Part of it now, and the rest after.
        await RefundAsync(shop.Brand, id, await QuoteAsync(shop.Brand, id, new { amount = 120 }), new() { ["amount"] = 120, ["reason"] = "ran_out" });
        money = await PaymentsAsync(shop.Brand, id);
        Assert.Equal((120m, 0m, "paid"), (Money(money, "refundedAmount"), Money(money, "balanceDue"), money.Text("paymentStatus")));
        await AssertMoneyAddsUpAsync(id);

        // Not paid: cancelling with a refund only cancels.
        var unpaid = (await OrderAsync(shop.Brand, await shop.Brand.CreateCustomerAsync("Asha"), (shop.ProductId, 1))).Id();
        await shop.Brand.Client.PostExpectingAsync($"{Orders}/{unpaid}/cancel", Cancel("now", 0), HttpStatusCode.OK);
        money = await PaymentsAsync(shop.Brand, unpaid);
        Assert.Equal((0m, 0), (Money(money, "balanceDue"), money.GetProperty("refunds").GetArrayLength()));
    }

    [IntegrationFact]
    public async Task WhatTheyOweGoesDownFirstAndMoneyGoesBackTheWayItWasPaid()
    {
        var shop = await factory.ShopAsync("refund-mixed");
        var brand = shop.Brand;
        var asha = await brand.CreateCustomerAsync("Asha");
        var dal = await SizeAsync(brand, "Black dal", null);
        async Task<Guid> PlacedAsync() => (await brand.Client.PostExpectingAsync(Orders, new
        {
            customerId = asha, status = "confirmed", targetDeliveryDate = Today.AddDays(1), deliveryFee = 40,
            lines = new[] { new { productId = shop.ProductId, quantityOrdered = 3 }, new { productId = dal, quantityOrdered = 1 } },
        }, HttpStatusCode.Created)).Id();

        // Nobody paid: no money moves, and they owe less. The rest can still be paid.
        var id = await PlacedAsync();
        var made = await RefundItemsAsync(brand, id, 1);
        var money = made.GetProperty("payments");
        Assert.Equal((0m, 340m, 340m, "pending"), (Money(money, "refundedAmount"), Money(money, "balanceDue"), Money(money, "totalAmount"), money.Text("paymentStatus")));
        Assert.Empty(money.GetProperty("refunds")[0].GetProperty("parts").EnumerateArray());
        await brand.Client.PostExpectingAsync($"{Orders}/{id}/payments", new { amount = 341, method = "cash" }, HttpStatusCode.BadRequest);
        // 200 in cash and the rest by a link, so a refund touches both.
        await brand.Client.PostExpectingAsync($"{Orders}/{id}/payments", new { amount = 200, method = "cash" }, HttpStatusCode.OK);
        // 100 off an item while 140 is owed: they owe 40.
        money = (await RefundItemsAsync(brand, id, 1)).GetProperty("payments");
        Assert.Equal((0m, 40m, "partially_paid"), (Money(money, "refundedAmount"), Money(money, "balanceDue"), money.Text("paymentStatus")));
        var link = await brand.Client.PostExpectingAsync($"{Orders}/{id}/payment-links", new { }, HttpStatusCode.Created);
        Assert.Equal(40m, Money(link, "amount"));
        Assert.Equal("link", (await QuoteAsync(brand, id, new { amount = 10 }, HttpStatusCode.Conflict)).Text("reason"));
        factory.Razorpay.PayLink(link.Text("externalId"));
        await brand.Client.PostExpectingAsync($"{Orders}/{id}/payment-links/{link.Id()}/refresh", new { }, HttpStatusCode.OK);

        // 100 for the dal: 40 can go through Razorpay, and 60 has to be given by hand.
        var line = (await GetAsync(brand, id)).GetProperty("lines").EnumerateArray().Single(l => l.Text("productName") == "Black dal").Id();
        var body = new Dictionary<string, object?> { ["lines"] = new[] { new { lineId = line, quantity = 1 } }, ["reason"] = "missing_item" };
        var quote = await QuoteAsync(brand, id, body);
        Assert.Equal([("razorpay", 40m, "upi"), ("by_hand", 60m, "cash")],
            quote.GetProperty("parts").EnumerateArray().Select(p => (p.Text("method"), Money(p, "amount"), p.Text("paidWith"))));
        await RefundAsync(brand, id, quote, body, HttpStatusCode.BadRequest);
        body["handMethod"] = "upi";
        money = (await RefundAsync(brand, id, quote, body)).GetProperty("payments");
        Assert.Equal((100m, 140m, "paid", 0m), (Money(money, "refundedAmount"), Money(money, "totalAmount"), money.Text("paymentStatus"), Money(money, "balanceDue")));
        Assert.Equal(["razorpay refunded", "by_hand refunded"], Parts(money).OrderByDescending(p => p.Text("method")).Select(p => $"{p.Text("method")} {p.Text("status")}"));
        await AssertMoneyAddsUpAsync(id);

        // Keeping the delivery charge when everything else goes back.
        body = new() { ["lines"] = new[] { new { lineId = (await GetAsync(brand, id)).GetProperty("lines")[0].Id(), quantity = 1 } }, ["reason"] = "other", ["handMethod"] = "cash" };
        money = (await RefundAsync(brand, id, await QuoteAsync(brand, id, body), body)).GetProperty("payments");
        Assert.Equal((200m, 0m, 0m, "paid"), (Money(money, "refundedAmount"), Money(money, "toRefund"), Money(money, "balanceDue"), money.Text("paymentStatus")));
        Assert.Equal("cancelled", await OrderStatusAsync(id));
        await AssertMoneyAddsUpAsync(id);
    }

    [IntegrationFact]
    public async Task TheAmountCanBeChangedAndTheOrderAlwaysAddsUp()
    {
        var shop = await factory.ShopAsync("refund-amount");
        var brand = shop.Brand;
        await IntegrationDatabase.ExecuteAsync("update public.products set unit_price = 133.33, tax_rate_percent = 5 where id = @id", ("id", shop.ProductId));
        var id = (await brand.Client.PostExpectingAsync(Orders, new
        {
            customerId = await brand.CreateCustomerAsync("Asha"), status = "confirmed", targetDeliveryDate = Today.AddDays(1), deliveryFee = 40, discountPercent = 7.5,
            lines = new[] { new { productId = shop.ProductId, quantityOrdered = 7 } },
        }, HttpStatusCode.Created)).Id();
        var total = Money(await GetAsync(brand, id), "totalAmount");
        await brand.Client.PostExpectingAsync($"{Orders}/{id}/payments", new { amount = total, method = "upi" }, HttpStatusCode.OK);

        // 50 back for a dented jar. Then two jars come off, and the brand keeps 30 of their price.
        var goodwill = new Dictionary<string, object?> { ["amount"] = 50, ["reason"] = "damaged", ["handMethod"] = "upi" };
        await RefundAsync(brand, id, await QuoteAsync(brand, id, goodwill), goodwill);
        var order = await GetAsync(brand, id);
        Assert.Equal((total, 50m, 50m), (Money(order, "totalAmount"), Money(order, "reducedAmount"), Money(order, "refundedAmount")));
        Assert.Equal("refunded", order.GetProperty("itemsChange").Text("locked"));
        var line = order.GetProperty("lines")[0].Id();
        var body = new Dictionary<string, object?> { ["lines"] = new[] { new { lineId = line, quantity = 2 } }, ["reason"] = "other", ["handMethod"] = "cash" };
        var items = Money(await QuoteAsync(brand, id, body), "itemsAmount");
        body["amount"] = items - 30;
        await RefundAsync(brand, id, await QuoteAsync(brand, id, body), body);
        order = await GetAsync(brand, id);
        Assert.Equal((total - items, 20m), (Money(order, "totalAmount"), Money(order, "reducedAmount")));
        Assert.Equal(Money(order, "totalAmount"), await IntegrationDatabase.ScalarAsync<decimal>("select sum(line_total) from public.sales_order_lines where sales_order_id = @id", id));
        await AssertMoneyAddsUpAsync(id);

        // The rest one at a time, with the delivery charge last, comes to exactly what they paid.
        await StatusAsync(brand, id, "packed");
        await StatusAsync(brand, id, "out_for_delivery");
        for (var i = 0; i < 5; i++)
        {
            await RefundItemsAsync(brand, id, 1, hand: "cash");
        }

        var quote = await QuoteAsync(brand, id, new { });
        var fee = quote.GetProperty("lines").EnumerateArray().Single(l => l.Text("kind") == "delivery_fee");
        body = new() { ["lines"] = new[] { new { lineId = fee.GetProperty("lineId").GetGuid(), quantity = 1 } }, ["reason"] = "other", ["handMethod"] = "cash" };
        var made = await RefundAsync(brand, id, await QuoteAsync(brand, id, body), body);
        var left = Money(await QuoteAsync(brand, id, new { }), "most");
        // 50 went back for no item, and 30 was kept, so the last item had 20 less to give back.
        Assert.Equal(0m, left);
        Assert.Equal((total, "refunded"), (Money(made.GetProperty("payments"), "refundedAmount"), made.GetProperty("payments").Text("paymentStatus")));
        await AssertMoneyAddsUpAsync(id);

        // Never more than there is, and never a strange amount.
        foreach (var amount in new[] { 1m, -5m, 0.001m })
        {
            await QuoteAsync(brand, id, new { amount }, HttpStatusCode.BadRequest);
        }
    }

    [IntegrationFact]
    public async Task WhatRazorpayCantSendBackIsGivenByHandAndSaysWhy()
    {
        var shop = await factory.ShopAsync("refund-by-hand");
        var (id, _) = await PaidOrderAsync(shop, 5);
        async Task<string> WhyAsync()
        {
            var part = Assert.Single((await QuoteAsync(shop.Brand, id, new { amount = 100 })).GetProperty("parts").EnumerateArray());
            return part.Text("method") + " " + part.Text("whyByHand");
        }

        Assert.Equal("razorpay ", await WhyAsync());
        Assert.Contains("less than", (await QuoteAsync(shop.Brand, id, new { amount = 0.50 }, HttpStatusCode.BadRequest)).GetRawText(), StringComparison.Ordinal);
        Assert.Equal("by_hand ", await ByHandAsync());
        async Task<string> ByHandAsync()
        {
            var part = Assert.Single((await QuoteAsync(shop.Brand, id, new { amount = 0.50, byHand = true })).GetProperty("parts").EnumerateArray());
            return part.Text("method") + " " + part.Text("whyByHand");
        }

        await IntegrationDatabase.ExecuteAsync("update public.payments set created_at = now() - interval '7 months' where sales_order_id = @id", ("id", id));
        Assert.Equal("by_hand too_old", await WhyAsync());
        await IntegrationDatabase.ExecuteAsync("update public.payments set created_at = now() where sales_order_id = @id", ("id", id));
        await shop.Brand.Client.SendExpectingAsync(HttpMethod.Delete, "/api/v1/integrations/razorpay", null, HttpStatusCode.NoContent);
        Assert.Equal("by_hand not_connected", await WhyAsync());
        var body = new Dictionary<string, object?> { ["amount"] = 100, ["reason"] = "quality", ["handMethod"] = "upi" };
        var money = (await RefundAsync(shop.Brand, id, await QuoteAsync(shop.Brand, id, body), body)).GetProperty("payments");
        Assert.Equal(("by_hand", "upi", "refunded", 100m), (OnlyPart(money).Text("method"), OnlyPart(money).Text("handMethod"), OnlyPart(money).Text("status"), Money(money, "refundedAmount")));
        await AssertMoneyAddsUpAsync(id);
    }

    [IntegrationFact]
    public async Task ItSaysWhyAnOrderCantBeRefundedAndWhoMay()
    {
        var shop = await factory.ShopAsync("refund-who");
        var brand = shop.Brand;
        var asha = await brand.CreateCustomerAsync("Asha");
        foreach (var (channel, reason) in new[] { ("shopify", "shop"), ("woocommerce", "shop"), ("spreadsheet", "spreadsheet"), ("subscription", "subscription") })
        {
            var locked = (await OrderAsync(brand, asha, (shop.ProductId, 2))).Id();
            await IntegrationDatabase.ExecuteAsync("update public.sales_orders set channel = @channel where id = @id", ("channel", channel), ("id", locked));
            var access = (await GetAsync(brand, locked)).GetProperty("refund");
            Assert.Equal((false, reason), (access.GetProperty("canRefund").GetBoolean(), access.Text("locked")));
            Assert.Equal(reason, (await QuoteAsync(brand, locked, new { }, HttpStatusCode.Conflict)).Text("reason"));
        }

        var (id, payment) = await PaidOrderAsync(shop, 2);
        var quote = await QuoteAsync(brand, id, new { amount = 100 });
        var press = Complete(quote, new() { ["amount"] = 100, ["reason"] = "other" });

        // Someone who edits orders can't, until an owner turns it on.
        using var editor = await factory.MemberAsync(brand, "orders", "edit");
        Assert.False((await editor.GetExpectingOkAsync($"{Orders}/{id}")).GetProperty("refund").GetProperty("canRefund").GetBoolean());
        await editor.PostExpectingAsync($"{Orders}/{id}/refunds/quote", new { }, HttpStatusCode.Forbidden);
        Assert.Equal(HttpStatusCode.Forbidden, (await PressAsync(editor, id, press, Guid.NewGuid().ToString())).Status);
        await editor.PostExpectingAsync($"{Orders}/{id}/refunds/{Guid.NewGuid()}/retry", new { }, HttpStatusCode.Forbidden);
        await editor.PostExpectingAsync($"{Orders}/{id}/refunds/{Guid.NewGuid()}/take-back", new { partId = Guid.NewGuid() }, HttpStatusCode.Forbidden);

        // Another brand can't see it, and a farm keeps its own ways.
        var other = await factory.CreateBrandAsync("refund-other");
        await other.Client.PostExpectingAsync($"{Orders}/{id}/refunds/quote", new { }, HttpStatusCode.NotFound);
        Assert.Equal(HttpStatusCode.NotFound, (await PressAsync(other.Client, id, press, Guid.NewGuid().ToString())).Status);
        var farm = await factory.CreateFarmAsync("refund-farm");
        await farm.Client.PostExpectingAsync($"{Orders}/{id}/refunds/quote", new { }, HttpStatusCode.Conflict);
        Assert.Empty(factory.Razorpay.RefundsOf(payment));

        // What's missing or strange.
        foreach (var (field, value) in new (string, object?)[] { ("reason", null), ("reason", "because"), ("note", new string('x', 501)), ("handMethod", "gold") })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await PressAsync(brand.Client, id, new(press) { [field] = value }, Guid.NewGuid().ToString())).Status);
        }

        var line = (await GetAsync(brand, id)).GetProperty("lines")[0].Id();
        foreach (var lines in new object[]
        {
            new[] { new { lineId = line, quantity = 0 } }, new[] { new { lineId = line, quantity = 3 } }, new[] { new { lineId = Guid.NewGuid(), quantity = 1 } },
            new[] { new { lineId = line, quantity = 1 }, new { lineId = line, quantity = 1 } },
        })
        {
            await QuoteAsync(brand, id, new { lines }, HttpStatusCode.BadRequest);
        }

        var different = await PressAsync(brand.Client, id, new(press) { ["expectedAmount"] = 90 }, Guid.NewGuid().ToString());
        Assert.Equal((HttpStatusCode.Conflict, "refund_amount_changed", 100m), (different.Status, different.Body.Text("code"), Money(different.Body, "amount")));

        // Turned on, they can.
        using var refunder = await factory.MemberAsync(brand, "refunds", "edit");
        Assert.True((await refunder.GetExpectingOkAsync($"{Orders}/{id}")).GetProperty("refund").GetProperty("canRefund").GetBoolean());
        var made = await PressAsync(refunder, id, press, Guid.NewGuid().ToString());
        Assert.Equal((HttpStatusCode.OK, "Ravi"), (made.Status, made.Body.GetProperty("payments").GetProperty("refunds")[0].Text("by")));
        await AssertMoneyAddsUpAsync(id);

        // The database holds the line too, whatever the server asks for.
        await Assert.ThrowsAsync<PostgresException>(() => IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set refunded_amount = -1 where id = @id", ("id", id)));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from information_schema.role_table_grants
            where table_name in ('order_refunds', 'order_refund_items', 'order_refund_payments')
              and grantee in ('anon', 'authenticated', 'mfm_api') and not (grantee = 'mfm_api' and privilege_type = 'SELECT')
            """));
    }

    [IntegrationFact]
    public async Task TheDriverCollectsOnlyWhatIsStillOwed()
    {
        var shop = await factory.ShopAsync("refund-driver");
        var id = (await OrderAsync(shop.Brand, await shop.Brand.CreateCustomerAsync("Asha"), (shop.ProductId, 3))).Id();
        await StatusAsync(shop.Brand, id, "packed");
        await StatusAsync(shop.Brand, id, "out_for_delivery");
        await RefundItemsAsync(shop.Brand, id, 1);
        var stop = (await shop.Brand.Client.GetExpectingOkAsync($"/api/v1/deliveries?date={Today.AddDays(1):yyyy-MM-dd}")).EnumerateArray().Single(s => s.Id() == id);
        Assert.Equal((200m, 0m, 2), (Money(stop, "totalAmount"), Money(stop, "amountPaid"), stop.GetProperty("units").GetInt32()));
        await StatusAsync(shop.Brand, id, "delivered");
        await shop.Brand.Client.PostExpectingAsync($"{Orders}/{id}/payments", new { amount = 200, method = "cash" }, HttpStatusCode.OK);
        Assert.Equal("paid", (await PaymentsAsync(shop.Brand, id)).Text("paymentStatus"));

        // Refunding an order nobody will pay for leaves nothing to collect.
        var free = (await OrderAsync(shop.Brand, await shop.Brand.CreateCustomerAsync("Ravi"), (shop.ProductId, 1))).Id();
        await StatusAsync(shop.Brand, free, "packed");
        await StatusAsync(shop.Brand, free, "out_for_delivery");
        await StatusAsync(shop.Brand, free, "delivered");
        Assert.Equal(1, (await shop.Brand.Client.GetExpectingOkAsync($"{Orders}/list")).GetProperty("counts").GetProperty("notPaid").GetInt32());
        await RefundItemsAsync(shop.Brand, free, 1);
        Assert.Equal("voided", (await PaymentsAsync(shop.Brand, free)).Text("paymentStatus"));
        Assert.Equal(0, (await shop.Brand.Client.GetExpectingOkAsync($"{Orders}/list")).GetProperty("counts").GetProperty("notPaid").GetInt32());
    }

    [IntegrationFact]
    public async Task AFailedRefundCantGoAgainOnceItsMoneyWentBackAnotherWay()
    {
        var shop = await factory.ShopAsync("refund-once");
        var (id, payment) = await PaidOrderAsync(shop, 4);
        NextRefunds(shop, RefundAnswer.Refuse);
        var made = await RefundItemsAsync(shop.Brand, id, 1);
        var refundId = made.GetProperty("refundId").GetGuid();
        Assert.True(OnlyPart(made.GetProperty("payments")).GetProperty("canTryAgain").GetBoolean());

        // Someone gives the extra back as a new refund instead of trying the old one again.
        await RefundAsync(shop.Brand, id, await QuoteAsync(shop.Brand, id, new { }), new() { ["reason"] = "other" });
        foreach (var hand in new[] { null, "cash" })
        {
            Assert.Equal("already_gone_back", (await RetryAsync(shop.Brand, id, refundId, hand, HttpStatusCode.Conflict)).Text("code"));
        }

        var money = await PaymentsAsync(shop.Brand, id);
        Assert.Equal((100m, 0m, "paid"), (Money(money, "refundedAmount"), Money(money, "toRefund"), money.Text("paymentStatus")));
        Assert.False(OnlyPart(money, refundId).GetProperty("canTryAgain").GetBoolean());
        Assert.Equal(100m, Assert.Single(factory.Razorpay.RefundsOf(payment)).Amount);
        await AssertMoneyAddsUpAsync(id);
    }

    [IntegrationFact]
    public async Task ARefundRazorpayCantBeAskedAboutIsSettledByStaff()
    {
        var shop = await factory.ShopAsync("refund-settle");
        var (id, payment) = await PaidOrderAsync(shop, 4);
        async Task<(Guid Refund, Guid Part)> WaitingAsync()
        {
            NextRefunds(shop, RefundAnswer.NeverArrives);
            var made = await RefundItemsAsync(shop.Brand, id, 1);
            var part = OnlyPart(made.GetProperty("payments"));
            Assert.Equal("waiting", part.Text("status"));
            return (made.GetProperty("refundId").GetGuid(), part.Id());
        }

        Task<JsonElement> SettleAsync((Guid Refund, Guid Part) which, HttpStatusCode expected, bool? wentThrough = null) =>
            shop.Brand.Client.PostExpectingAsync($"{Orders}/{id}/refunds/{which.Refund}/settle", new { partId = which.Part, wentThrough }, expected);

        // Razorpay is quiet, so nobody can say yet, whatever staff think.
        var asked = await WaitingAsync();
        factory.Razorpay.GoAway(shop.KeyId);
        Assert.Equal("razorpay_not_answering", (await SettleAsync(asked, HttpStatusCode.Conflict, wentThrough: true)).Text("code"));
        Assert.Equal("waiting", OnlyPart(await PaymentsAsync(shop.Brand, id)).Text("status"));

        // It answers again: it never got this one, so it makes it now. Asking once more changes nothing.
        factory.Razorpay.ComeBack(shop.KeyId);
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal("refunded", OnlyPart((await SettleAsync(asked, HttpStatusCode.OK)).GetProperty("payments")).Text("status"));
            Assert.Single(factory.Razorpay.RefundsOf(payment));
        }

        // The brand moved to another account. Checking never calls it failed, so its money still counts as gone.
        var there = await WaitingAsync();
        var notThere = await WaitingAsync();
        factory.Razorpay.LeaveBehind(payment);
        await CheckRefundsAsync(id, minutesLater: 60);
        Assert.Equal(300m, Money(await PaymentsAsync(shop.Brand, id), "refundedAmount"));
        Assert.Equal("look_in_razorpay", (await SettleAsync(there, HttpStatusCode.Conflict)).Text("code"));
        using var editor = await factory.MemberAsync(shop.Brand, "orders", "edit");
        await editor.PostExpectingAsync($"{Orders}/{id}/refunds/{there.Refund}/settle", new { partId = there.Part, wentThrough = true }, HttpStatusCode.Forbidden);

        // Staff look there. One is there, and one isn't, so that money can go back by hand. It's the same when Razorpay is taken off.
        Assert.Equal("refunded", OnlyPart((await SettleAsync(there, HttpStatusCode.OK, wentThrough: true)).GetProperty("payments"), there.Refund).Text("status"));
        await shop.Brand.Client.SendExpectingAsync(HttpMethod.Delete, "/api/v1/integrations/razorpay", null, HttpStatusCode.NoContent);
        Assert.Equal("look_in_razorpay", (await SettleAsync(notThere, HttpStatusCode.Conflict)).Text("code"));
        var money = (await SettleAsync(notThere, HttpStatusCode.OK, wentThrough: false)).GetProperty("payments");
        Assert.Equal(("failed", 200m, 100m), (OnlyPart(money, notThere.Refund).Text("status"), Money(money, "refundedAmount"), Money(money, "toRefund")));
        money = (await RetryAsync(shop.Brand, id, notThere.Refund, "cash", HttpStatusCode.OK)).GetProperty("payments");
        Assert.Equal((300m, 0m, "paid"), (Money(money, "refundedAmount"), Money(money, "toRefund"), money.Text("paymentStatus")));
        Assert.Single(factory.Razorpay.RefundsOf(payment));
        await AssertMoneyAddsUpAsync(id);
    }

    [IntegrationFact]
    public async Task ItemsThatComeBackOneByOneGoBackToTheirOwnPacks()
    {
        var shop = await factory.ShopAsync("refund-packs");
        var (soon, later) = (Today.AddDays(30), Today.AddDays(90));
        await ReceiveAsync(shop.Brand, shop.ProductId, 3, soon);
        await ReceiveAsync(shop.Brand, shop.ProductId, 7, later);
        var (id, _) = await PaidOrderAsync(shop, 5);
        await StatusAsync(shop.Brand, id, "packed");
        await StatusAsync(shop.Brand, id, "out_for_delivery");
        async Task AssertPacksAsync(int soonest, int latest)
        {
            foreach (var (day, units) in new[] { (soon, soonest), (later, latest) })
            {
                Assert.Equal(units, await IntegrationDatabase.ScalarAsync<int>(
                    "select units_on_hand from public.packaged_stock where product_id = @id and best_by_date = @day", ("id", shop.ProductId), ("day", day)));
            }
        }

        // All 3 that expire first went out, and 2 of the others. The ones that last longest are taken to be the first back.
        await AssertPacksAsync(0, 5);
        var back = new { cameBack = true, putInStock = true };
        await RefundItemsAsync(shop.Brand, id, 1, back);
        await AssertPacksAsync(0, 6);
        await RefundItemsAsync(shop.Brand, id, 1, back);
        await AssertPacksAsync(0, 7);
        await RefundItemsAsync(shop.Brand, id, 1, back);
        await AssertPacksAsync(1, 7);

        // The next one is from the pack that has expired by now. The other pack's date doesn't make it fit to sell.
        await IntegrationDatabase.ExecuteAsync("update public.packaged_stock set best_by_date = @past, pack_date = @past where product_id = @id and best_by_date = @soon",
            ("past", Today.AddDays(-1)), ("id", shop.ProductId), ("soon", soon));
        soon = Today.AddDays(-1);
        var line = (await QuoteAsync(shop.Brand, id, new { })).GetProperty("lines")[0];
        Assert.False(line.GetProperty("canGoInStock").GetBoolean());
        await QuoteAsync(shop.Brand, id, new
        {
            lines = new[] { new { lineId = line.GetProperty("lineId").GetGuid(), quantity = 1, cameBack = true, putInStock = true } },
        }, HttpStatusCode.BadRequest);
        await RefundItemsAsync(shop.Brand, id, 1, new { cameBack = true });
        await AssertPacksAsync(1, 7);
        await AssertMoneyAddsUpAsync(id);
    }

    [IntegrationFact]
    public async Task ThePaymentWordFollowsTheMoneyWhateverOrderThingsHappenIn()
    {
        // Partly paid, and the brand gives all of that back on Razorpay's own site. The rest is still owed, so they can pay it.
        var shop = await factory.ShopAsync("refund-word");
        var (id, payment) = await PaidOrderAsync(shop, 3);
        await IntegrationDatabase.ExecuteAsync("update public.sales_order_lines set quantity_ordered = 5 where sales_order_id = @id", ("id", id));
        await IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set subtotal_amount = 500, total_amount = 500, payment_status = 'partially_paid' where id = @id", ("id", id));
        await WebhookAsync(shop, RefundEvent("refund.processed", factory.Razorpay.RefundOnTheirSite(payment, 300m)));
        var money = await PaymentsAsync(shop.Brand, id);
        Assert.Equal(("pending", 200m, 300m), (money.Text("paymentStatus"), Money(money, "balanceDue"), Money(money, "refundedAmount")));
        await shop.Brand.Client.PostExpectingAsync($"{Orders}/{id}/payments", new { amount = 200, method = "cash" }, HttpStatusCode.OK);
        money = await PaymentsAsync(shop.Brand, id);
        Assert.Equal(("paid", 0m), (money.Text("paymentStatus"), Money(money, "balanceDue")));
        await AssertMoneyAddsUpAsync(id);

        // Paid in part, cancelled and given back. Then the customer pays the old link, and the brand sees that it holds money again.
        id = (await OrderAsync(shop.Brand, await shop.Brand.CreateCustomerAsync("Asha"), (shop.ProductId, 3))).Id();
        await shop.Brand.Client.PostExpectingAsync($"{Orders}/{id}/payments", new { amount = 100, method = "cash" }, HttpStatusCode.OK);
        var link = await shop.Brand.Client.PostExpectingAsync($"{Orders}/{id}/payment-links", new { }, HttpStatusCode.Created);
        await shop.Brand.Client.PostExpectingAsync($"{Orders}/{id}/cancel", new { refund = "later", reasonCode = "changed_mind" }, HttpStatusCode.OK);
        var body = new Dictionary<string, object?> { ["reason"] = "changed_mind", ["handMethod"] = "cash" };
        money = (await RefundAsync(shop.Brand, id, await QuoteAsync(shop.Brand, id, body), body)).GetProperty("payments");
        Assert.Equal(("refunded", 100m, 0m), (money.Text("paymentStatus"), Money(money, "refundedAmount"), Money(money, "toRefund")));
        factory.Razorpay.PayLink(link.Text("externalId"));
        await shop.Brand.Client.PostExpectingAsync($"{Orders}/{id}/payment-links/{link.Id()}/refresh", new { }, HttpStatusCode.OK);
        money = await PaymentsAsync(shop.Brand, id);
        Assert.Equal(("paid", 200m), (money.Text("paymentStatus"), Money(money, "toRefund")));
        await AssertMoneyAddsUpAsync(id);
    }

    [IntegrationFact]
    public async Task ToRefundHoldsWhatTheBrandStillHasToGiveBack()
    {
        var shop = await factory.ShopAsync("refund-waiting");
        var brand = shop.Brand;
        await ReceiveAsync(brand, shop.ProductId, 20);
        async Task AssertWaitingAsync(params (Guid Id, decimal Amount)[] expected)
        {
            var list = await brand.Client.GetExpectingOkAsync($"{Orders}/list?step=to_refund");
            Assert.Equal(expected, list.GetProperty("items").EnumerateArray().Select(o => (o.Id(), Money(o, "toRefund"))));
            Assert.Equal((expected.Length, expected.Length), (list.GetProperty("total").GetInt32(), list.GetProperty("counts").GetProperty("toRefund").GetInt32()));
        }

        // Paid and fine, cancelled with nothing paid, and unpaid ones aren't in it.
        var (fine, _) = await PaidOrderAsync(shop, 1);
        var unpaid = (await OrderAsync(brand, await brand.CreateCustomerAsync("Asha"), (shop.ProductId, 1))).Id();
        await brand.Client.PostExpectingAsync($"{Orders}/{unpaid}/cancel", new { reasonCode = "ran_out" }, HttpStatusCode.OK);
        await AssertWaitingAsync();

        // Cancelled, with the money left for later. Someone who gives back 120 of it keeps the rest on purpose, so it leaves.
        var (cancelled, _) = await PaidOrderAsync(shop, 3);
        await brand.Client.PostExpectingAsync($"{Orders}/{cancelled}/cancel", new { refund = "later", reasonCode = "ran_out" }, HttpStatusCode.OK);
        await AssertWaitingAsync((cancelled, 300m));
        await RefundAsync(brand, cancelled, await QuoteAsync(brand, cancelled, new { amount = 120 }), new() { ["amount"] = 120, ["reason"] = "ran_out" });
        await AssertWaitingAsync();

        // A refund that failed, until it's tried again.
        var (failed, _) = await PaidOrderAsync(shop, 4);
        NextRefunds(shop, RefundAnswer.Refuse);
        var refund = (await RefundItemsAsync(brand, failed, 1)).GetProperty("refundId").GetGuid();
        await AssertWaitingAsync((failed, 100m));
        await RetryAsync(brand, failed, refund, null, HttpStatusCode.OK);
        await AssertWaitingAsync();

        // Shopify gives back its own money, so its orders never wait here.
        await IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set channel = 'shopify', reduced_amount = 50 where id = @id", ("id", fine));
        await AssertWaitingAsync();
        await IntegrationDatabase.ExecuteAsync("update public.sales_orders set channel = 'app' where id = @id", ("id", fine));
        await AssertWaitingAsync((fine, 50m));
    }

    [IntegrationFact]
    public async Task AnUnpaidOrderIsWorthLessOnceAnItemComesBack()
    {
        var shop = await factory.ShopAsync("refund-unpaid");
        var brand = shop.Brand;
        await ReceiveAsync(brand, shop.ProductId, 5);
        var id = (await OrderAsync(brand, await brand.CreateCustomerAsync("Asha"), (shop.ProductId, 3))).Id();
        foreach (var step in new[] { "packed", "out_for_delivery", "delivered" })
        {
            await StatusAsync(brand, id, step);
        }

        var line = (await GetAsync(brand, id)).GetProperty("lines")[0].Id();
        var body = new Dictionary<string, object?>
        {
            ["lines"] = new[] { new { lineId = line, quantity = 1, cameBack = true, putInStock = true } }, ["reason"] = "quality",
        };
        var quote = await QuoteAsync(brand, id, body);
        Assert.Equal((0m, 200m), (Money(quote, "back"), Money(quote, "dueAfter")));
        var money = (await RefundAsync(brand, id, quote, body)).GetProperty("payments");
        Assert.Equal((0m, 100m, 200m, "pending"),
            (Money(money, "refundedAmount"), Money(money, "reducedAmount"), Money(money, "balanceDue"), money.Text("paymentStatus")));
        await AssertNumbersAsync(brand, shop.ProductId, 3, 0, 3);
        await AssertMoneyAddsUpAsync(id);

        // The rest comes back too: nothing is owed, and it leaves Not paid.
        await RefundItemsAsync(brand, id, 2, new { cameBack = true });
        money = await PaymentsAsync(brand, id);
        Assert.Equal((0m, "voided"), (Money(money, "balanceDue"), money.Text("paymentStatus")));
        await AssertNumbersAsync(brand, shop.ProductId, 3, 0, 3);
        Assert.Equal(0, (await brand.Client.GetExpectingOkAsync($"{Orders}/list")).GetProperty("counts").GetProperty("notPaid").GetInt32());
    }

    [IntegrationFact]
    public async Task ItemsCanComeBackWithNoMoneyAndAnEmptyRefundIsRefused()
    {
        var shop = await factory.ShopAsync("refund-nothing");
        await ReceiveAsync(shop.Brand, shop.ProductId, 5);
        var (id, payment) = await PaidOrderAsync(shop, 2);
        await StatusAsync(shop.Brand, id, "packed");
        await StatusAsync(shop.Brand, id, "out_for_delivery");
        var nothing = await PressAsync(
            shop.Brand.Client, id, Complete(await QuoteAsync(shop.Brand, id, new { }), new() { ["amount"] = 0, ["reason"] = "other" }), Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.BadRequest, nothing.Status);
        Assert.Contains("Choose an item, or enter an amount.", nothing.Body.GetRawText(), StringComparison.Ordinal);

        // The customer keeps the price of a swap made by hand, and the jar goes back on the shelf.
        var line = (await GetAsync(shop.Brand, id)).GetProperty("lines")[0].Id();
        var body = new Dictionary<string, object?>
        {
            ["lines"] = new[] { new { lineId = line, quantity = 1, cameBack = true, putInStock = true } }, ["amount"] = 0, ["reason"] = "wrong_item",
        };
        var money = (await RefundAsync(shop.Brand, id, await QuoteAsync(shop.Brand, id, body), body)).GetProperty("payments");
        Assert.Equal((0m, 0m, 0m, "paid"), (Money(money, "refundedAmount"), Money(money, "reducedAmount"), Money(money, "toRefund"), money.Text("paymentStatus")));
        Assert.Empty(money.GetProperty("refunds")[0].GetProperty("parts").EnumerateArray());
        await AssertNumbersAsync(shop.Brand, shop.ProductId, 4, 0, 4);
        Assert.Empty(factory.Razorpay.RefundsOf(payment));
        await AssertMoneyAddsUpAsync(id);
    }

    [IntegrationFact]
    public async Task ABillComesBeforeAnOpenLinkWhenItSaysWhyItCantBeRefunded()
    {
        var shop = await factory.ShopAsync("refund-bill");
        var asha = await shop.Brand.CreateCustomerAsync("Asha");
        var id = (await OrderAsync(shop.Brand, asha, (shop.ProductId, 2))).Id();
        await shop.Brand.Client.PostExpectingAsync($"{Orders}/{id}/payment-links", new { }, HttpStatusCode.Created);
        Assert.Equal("link", (await QuoteAsync(shop.Brand, id, new { amount = 10 }, HttpStatusCode.Conflict)).Text("reason"));
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.invoices (
                organization_id, facility_id, customer_id, sales_order_id, invoice_number, status, invoice_date, due_date, currency,
                subtotal_amount, total_amount, billing_name, billing_address_line1, billing_city, billing_postal_code, billing_country)
            select o.organization_id, o.facility_id, o.customer_id, o.id, 'bill-1', 'issued', current_date, current_date, 'INR',
                   200, 200, 'Asha', '12 MG Road', 'Bengaluru', '560001', 'IN'
            from public.sales_orders o where o.id = @id
            """, ("id", id));
        // Cancelling the link wouldn't help, so the page mustn't send them to do that.
        Assert.Equal("invoice", (await QuoteAsync(shop.Brand, id, new { amount = 10 }, HttpStatusCode.Conflict)).Text("reason"));
    }

    [IntegrationFact]
    public async Task ADriverWhoBringsBackAPartRefundedOrderLeavesItSent()
    {
        var shop = await factory.ShopAsync("refund-brought-back");
        var asha = await shop.Brand.CreateCustomerAsync("Asha");
        foreach (var (refund, status) in new[] { (true, "out_for_delivery"), (false, "packed") })
        {
            var id = (await OrderAsync(shop.Brand, asha, (shop.ProductId, 3))).Id();
            await StatusAsync(shop.Brand, id, "packed");
            await StatusAsync(shop.Brand, id, "out_for_delivery");
            if (refund)
            {
                await RefundItemsAsync(shop.Brand, id, 1);
            }

            // The box isn't what the packing slip says any more, so it can't be packed again.
            await shop.Brand.Client.PostExpectingAsync($"/api/v1/deliveries/{id}/attempt", new { outcome = "failed", reason = "not_home" }, HttpStatusCode.NoContent);
            Assert.Equal(status, await OrderStatusAsync(id));
        }
    }

    [IntegrationFact]
    public async Task AFreeGiftGivesNothingBack()
    {
        var shop = await factory.ShopAsync("refund-gift");
        var ghee = await SizeAsync(shop.Brand, "Ghee", "100 g");
        await shop.Brand.Client.PostExpectingAsync(
            "/api/v1/storefront/coupons", new { kind = "gift", minAmount = 300, gift = new { sizeIds = new[] { ghee } }, publishShiso = true }, HttpStatusCode.NoContent);
        var (id, _) = await PaidOrderAsync(shop, 3);
        var lines = (await GetAsync(shop.Brand, id)).GetProperty("lines");
        Assert.True(lines[1].GetProperty("isGift").GetBoolean());

        object Back(params int[] which) => new { lines = which.Select(i => new { lineId = lines[i].Id(), quantity = lines[i].GetProperty("quantityOrdered").GetInt32() }), reason = "quality" };
        Assert.Equal(300m, Money(await QuoteAsync(shop.Brand, id, Back(0, 1)), "back"));
        Assert.Equal(300m, Money(await QuoteAsync(shop.Brand, id, Back(0)), "back"));
    }

    private async Task<(Guid Id, string Payment)> PaidOrderAsync(Shop shop, int quantity)
    {
        var who = await factory.ShopperAsync();
        var placed = await who.Client.PostExpectingAsync("/api/v1/app/checkout", Checkout(shop, who, quantity, "online", Guid.NewGuid()), HttpStatusCode.Created);
        var id = placed.GetProperty("orderId").GetGuid();
        await factory.PayAsync(who, id, placed.GetProperty("payment").Text("razorpayOrderId"));
        return (id, await IntegrationDatabase.ScalarAsync<string>("select gateway_transaction_id::text from public.payments where sales_order_id = @id", id));
    }

    private void NextRefunds(Shop shop, params RefundAnswer[] answers) => factory.Razorpay.NextRefunds(shop.KeyId, answers);

    private static Task<JsonElement> GetAsync(TestFarm brand, Guid id) => brand.Client.GetExpectingOkAsync($"{Orders}/{id}");

    private static Task<JsonElement> PaymentsAsync(TestFarm brand, Guid id) => brand.Client.GetExpectingOkAsync($"{Orders}/{id}/payments");

    private static Task<JsonElement> QuoteAsync(TestFarm brand, Guid id, object body, HttpStatusCode expected = HttpStatusCode.OK) =>
        brand.Client.PostExpectingAsync($"{Orders}/{id}/refunds/quote", body, expected);

    /// <summary>What the page sends when someone presses the button that names the amount.</summary>
    private static Dictionary<string, object?> Complete(JsonElement quote, Dictionary<string, object?> body, bool? cancels = null) => new(body)
    {
        ["version"] = quote.Text("version"),
        ["expectedAmount"] = Money(quote, "back"),
        ["cancelsOrder"] = cancels ?? quote.GetProperty("cancelsOrder").GetBoolean(),
    };

    private static Task<JsonElement> RefundAsync(
        TestFarm brand, Guid id, JsonElement quote, Dictionary<string, object?> body, HttpStatusCode expected = HttpStatusCode.OK) =>
        brand.Client.PostExpectingAsync($"{Orders}/{id}/refunds", Complete(quote, body), expected);

    /// <summary>Some of the first item on the order.</summary>
    private static async Task<JsonElement> RefundItemsAsync(TestFarm brand, Guid id, int quantity, object? stock = null, string? hand = null)
    {
        var line = new Dictionary<string, object?> { ["lineId"] = (await GetAsync(brand, id)).GetProperty("lines")[0].Id(), ["quantity"] = quantity };
        foreach (var said in stock is null ? [] : JsonSerializer.SerializeToElement(stock).EnumerateObject().ToArray())
        {
            line[said.Name] = said.Value.GetBoolean();
        }

        var body = new Dictionary<string, object?> { ["lines"] = new[] { line }, ["reason"] = "quality", ["handMethod"] = hand };
        return await RefundAsync(brand, id, await QuoteAsync(brand, id, body), body);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> PressAsync(HttpClient client, Guid id, Dictionary<string, object?> body, string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Orders}/{id}/refunds") { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", key);
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private static Task<JsonElement> RetryAsync(TestFarm brand, Guid id, Guid refundId, string? handMethod, HttpStatusCode expected) =>
        brand.Client.PostExpectingAsync($"{Orders}/{id}/refunds/{refundId}/retry", new { handMethod }, expected);

    /// <summary>What the every-minute check does, some time later.</summary>
    private async Task CheckRefundsAsync(Guid orderId, int minutesLater)
    {
        await IntegrationDatabase.ExecuteAsync("""
            update public.order_refund_payments m
            set checked_at = m.checked_at - make_interval(mins => @minutes), created_at = m.created_at - make_interval(mins => @minutes)
            from public.order_refunds r where r.id = m.refund_id and r.sales_order_id = @id
            """, ("minutes", minutesLater), ("id", orderId));
        using var scope = factory.Services.CreateScope();
        await RefundCheckWorker.CheckDueAsync(
            scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>(), scope.ServiceProvider.GetRequiredService<GatewayRefunds>(), CancellationToken.None);
    }

    private async Task WebhookAsync(Shop shop, string json)
    {
        var connection = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.integration_connections where organization_id = @id and provider = 'razorpay'", shop.Brand.OrganizationId);
        var body = Encoding.UTF8.GetBytes(json);
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/integrations/razorpay/webhooks/{connection}") { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Add("X-Razorpay-Event-Id", $"evt_{Guid.NewGuid():N}");
        request.Headers.Add("X-Razorpay-Signature", Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(shop.WebhookSecret), body)).ToLowerInvariant());
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static string RefundEvent(string type, RazorpayRefund refund) => JsonSerializer.Serialize(new
    {
        entity = "event",
        @event = type,
        contains = new[] { "refund", "payment" },
        payload = new
        {
            refund = new
            {
                entity = new
                {
                    id = refund.Id, entity = "refund", amount = (long)(refund.Amount * 100), currency = "INR", payment_id = refund.PaymentId,
                    notes = Array.Empty<string>(), receipt = refund.Receipt, status = refund.Status, speed_processed = "normal",
                },
            },
        },
    });

    /// <summary>What the order says, what was given back, and the customer's account agree, and nobody got more than they paid.</summary>
    private static async Task AssertMoneyAddsUpAsync(Guid orderId) => Assert.Equal("", await IntegrationDatabase.ScalarAsync<string>("""
        select concat_ws('; ',
            case when o.refunded_amount <> s.gone then format('order says %s, refunds say %s', o.refunded_amount, s.gone) end,
            case when s.gone > private.order_paid(o.id) then format('%s went back of %s', s.gone, private.order_paid(o.id)) end,
            case when s.settled <> l.gone then format('%s was refunded, the account says %s', s.settled, l.gone) end,
            case when o.total_amount <> t.lines then format('total %s, lines %s', o.total_amount, t.lines) end,
            case when o.reduced_amount > o.total_amount then 'worth less than nothing' end)
        from public.sales_orders o
        cross join lateral (
            select coalesce(sum(m.amount) filter (where m.status in ('waiting', 'on_its_way', 'refunded')), 0) as gone,
                coalesce(sum(m.amount) filter (where m.status = 'refunded'), 0) as settled
            from public.order_refunds r join public.order_refund_payments m on m.refund_id = r.id
            where r.sales_order_id = o.id) s
        cross join lateral (
            select coalesce(sum(debit_amount) filter (where entry_type = 'refund_disbursed'), 0)
                - coalesce(sum(credit_amount) filter (where description like '%wasn''t made'), 0) as gone
            from public.customer_account_ledger e join public.payments p on p.id = e.payment_id where p.sales_order_id = o.id) l
        cross join lateral (select coalesce(sum(line_total), 0) as lines from public.sales_order_lines where sales_order_id = o.id) t
        where o.id = @id
        """, orderId));

    private static decimal Money(JsonElement element, string property) => element.GetProperty(property).GetDecimal();

    /// <summary>The parts of the newest refund, oldest first.</summary>
    private static List<JsonElement> Parts(JsonElement payments) => payments.GetProperty("refunds")[0].GetProperty("parts").EnumerateArray().ToList();

    private static JsonElement OnlyPart(JsonElement payments) => Assert.Single(Parts(payments));

    private static JsonElement OnlyPart(JsonElement payments, Guid refundId) => Assert.Single(
        payments.GetProperty("refunds").EnumerateArray().Single(r => r.Id() == refundId).GetProperty("parts").EnumerateArray());
}
