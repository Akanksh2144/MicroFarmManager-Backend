using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;
using static MicroFarmManager.IntegrationTests.Infrastructure.PosDesks;

namespace MicroFarmManager.IntegrationTests;

/// <summary>Credit notes: one for everything that comes off a bill, and none for anything else.</summary>
public sealed partial class OrderBillTests
{
    [IntegrationFact]
    public async Task ARefundMakesItsCreditNoteAndSaysSoBefore()
    {
        var (brand, honey) = await RegisteredAsync("note-refund");
        var asha = await brand.CreateCustomerAsync("Asha");
        var tea = await ItemAsync(brand, "Green tea", 120m, 5m);
        var order = await SentAsync(brand, await PlaceAsync(brand, asha, [(honey, 2), (tea, 1)], fee: 40m, paid: true));
        var bill = (await GetAsync(brand, order)).GetProperty("bill").GetProperty("bill");

        var quote = await QuoteAsync(brand, order, tea, 1);
        var ahead = quote.GetProperty("creditNote");
        Assert.Equal((bill.Text("number"), 120m, 5.72m, true, true, LastDay(Today)),
            (ahead.Text("billNumber"), Money(ahead, "total"), Money(ahead, "gst"), ahead.GetProperty("lowersGst").GetBoolean(), ahead.GetProperty("hasGst").GetBoolean(),
             ahead.Text("lowersGstUntil")));
        var made = Assert.Single((await RefundAsync(brand, order, quote, tea, 1)).GetProperty("creditNotes").EnumerateArray());
        Assert.Equal(120m, Money(made, "total"));
        Assert.Matches("^[A-Z][A-Z0-9]{1,3}-C[0-9]{4}-00001$", made.Text("number"));
        Assert.True(made.Text("number").Length <= 16);

        var page = await GetAsync(brand, order);
        var state = page.GetProperty("bill");
        Assert.Equal((370m, 250m, 11.90m, 0m, false),
            (Money(state.GetProperty("bill"), "total"), Money(state.GetProperty("bill"), "left"), Money(state.GetProperty("bill"), "gstLeft"),
             Money(state.GetProperty("bill"), "lessSince"), state.GetProperty("needsNote").GetBoolean()));
        var note = Assert.Single(state.GetProperty("notes").EnumerateArray());
        Assert.Equal((made.Text("number"), made.Text("code"), 120m, 5.72m, true, "Items refunded", bill.Text("number"), JsonValueKind.Null, Today.ToString("yyyy-MM-dd")),
            (note.Text("number"), note.Text("code"), Money(note, "total"), Money(note, "gst"), note.GetProperty("lowersGst").GetBoolean(), note.Text("reason"),
             note.Text("billNumber"), note.GetProperty("cancelledAt").ValueKind, note.Text("date")));
        var told = page.GetProperty("history").EnumerateArray().Single(e => e.Text("kind") == "credit_note_made").GetProperty("detail");
        Assert.Equal((made.Text("number"), bill.Text("number"), 120m, "INR"), (told.Text("number"), told.Text("bill"), Money(told, "amount"), told.Text("currency")));
        Assert.Equal(made.Text("number"), (await RefundOfAsync(brand, order)).Text("creditNote"));

        // The customer's page: what came off, its GST, and where the money is. Not who they are.
        var shown = await OpenNoteAsync(made.Text("code"));
        Assert.Equal((made.Text("number"), "refund", 120m, "INR", bill.Text("number"), bill.Text("code"), bill.Text("date"), "tax_invoice", page.Text("orderNumber"), "36"),
            (shown.Text("number"), shown.Text("why"), Money(shown, "total"), shown.Text("currency"), shown.GetProperty("bill").Text("number"),
             shown.GetProperty("bill").Text("code"), shown.GetProperty("bill").Text("date"), shown.GetProperty("bill").Text("billType"), shown.Text("orderNumber"),
             shown.GetProperty("goingTo").Text("code")));
        Assert.Equal(["Green tea 0409 product 1 5 120 False"], Lines(shown));
        Assert.Equal((5m, 114.28m, 2.86m, 2.86m, 0m), Tax(Assert.Single(shown.GetProperty("taxes").EnumerateArray())));
        Assert.Equal((Telangana, "SGST", false, JsonValueKind.Null, JsonValueKind.Null),
            (shown.GetProperty("seller").Text("gstin"), shown.Text("stateTaxName"), shown.GetProperty("gstStays").GetBoolean(), shown.GetProperty("buyer").ValueKind,
             shown.GetProperty("cancelledAt").ValueKind));
        var money = Assert.Single(shown.GetProperty("money").EnumerateArray());
        Assert.Equal(("by_hand", "upi", 120m, "refunded"), (money.Text("method"), money.Text("way"), Money(money, "amount"), money.Text("status")));
        Assert.DoesNotContain("Asha", shown.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("quality", shown.ToString(), StringComparison.OrdinalIgnoreCase);

        // The bill says what came off it, and the one staff print says who it's for.
        var opened = await OpenAsync(bill.Text("code"));
        var listed = Assert.Single(opened.GetProperty("creditNotes").EnumerateArray());
        Assert.Equal((370m, made.Text("number"), 120m, made.Text("code"), 0m, 120m),
            (Money(opened, "total"), listed.Text("number"), Money(listed, "total"), listed.Text("code"), Money(opened, "due"), Money(opened, "givenBack")));
        var print = Assert.Single((await PrintAsync(brand.Client, order)).EnumerateArray());
        var onPaper = Assert.Single(print.GetProperty("creditNotes").EnumerateArray());
        Assert.Equal((bill.Text("number"), made.Text("code"), made.Text("number"), "Asha"),
            (print.GetProperty("bill").Text("billNumber"), onPaper.Text("code"), onPaper.GetProperty("note").Text("number"), onPaper.GetProperty("note").GetProperty("buyer").Text("name")));
        await AssertBillsAddUpAsync(brand);
    }

    [IntegrationFact]
    public async Task ABillThatIsRefundedBitByBitComesToExactlyNothing()
    {
        var (brand, honey) = await RegisteredAsync("note-bits");
        var jam = await ItemAsync(brand, "Mango jam", 33.33m, 12m);
        var asha = await brand.CreateCustomerAsync("Asha");
        var order = await SentAsync(brand, await PlaceAsync(brand, asha, [(honey, 1), (jam, 3)], fee: 35m, paid: true));

        // Less than the item cost, money for nothing in particular, and an item for which nothing goes back.
        await RefundAsync(brand, order, await QuoteAsync(brand, order, jam, 1, amount: 10m), jam, 1, amount: 10m);
        await RefundAsync(brand, order, await QuoteAsync(brand, order, null, 0, amount: 7.77m), null, 0, amount: 7.77m);
        Assert.Equal(JsonValueKind.Null, (await QuoteAsync(brand, order, jam, 1, amount: 0m)).GetProperty("creditNote").ValueKind);
        var nothing = await RefundAsync(brand, order, await QuoteAsync(brand, order, jam, 1, amount: 0m), jam, 1, amount: 0m);
        Assert.Equal(0, nothing.GetProperty("creditNotes").GetArrayLength());
        var state = (await GetAsync(brand, order)).GetProperty("bill");
        Assert.Equal((239.99m, 222.22m), (Money(state.GetProperty("bill"), "total"), Money(state.GetProperty("bill"), "left")));
        Assert.Equal(["10 Items refunded", "7.77 Price lowered"], state.GetProperty("notes").EnumerateArray().Select(n => $"{Money(n, "total"):0.##} {n.Text("reason")}"));
        var lowered = await OpenNoteAsync(state.GetProperty("notes")[1].Text("code"));
        Assert.All(lowered.GetProperty("lines").EnumerateArray(), l => Assert.True(l.GetProperty("isLowered").GetBoolean()));
        Assert.Equal(7.77m, lowered.GetProperty("lines").EnumerateArray().Sum(l => Money(l, "total")));
        Assert.Contains(lowered.GetProperty("lines").EnumerateArray(), l => l.Text("kind") == "delivery_fee");
        await AssertBillsAddUpAsync(brand);

        await RefundAsync(brand, order, await QuoteAsync(brand, order, null, 0, amount: 222.22m), null, 0, amount: 222.22m);
        state = (await GetAsync(brand, order)).GetProperty("bill");
        Assert.Equal(("made", 0m, 0m, false, 3), (state.Text("when"), Money(state.GetProperty("bill"), "left"), Money(state.GetProperty("bill"), "gstLeft"),
            state.GetProperty("canReplace").GetBoolean(), state.GetProperty("notes").GetArrayLength()));
        await AssertBillsAddUpAsync(brand);
    }

    [IntegrationFact]
    public async Task OnlyALowerPriceMakesACreditNote()
    {
        var (brand, honey) = await RegisteredAsync("note-extra");
        var asha = await brand.CreateCustomerAsync("Asha");
        var order = await SentAsync(brand, await PlaceAsync(brand, asha, [(honey, 2)], paid: true));
        await RefundAsync(brand, order, await QuoteAsync(brand, order, honey, 1), honey, 1);
        var refund = await RefundOfAsync(brand, order);
        await brand.Client.PostExpectingAsync($"{Orders}/{order}/refunds/{refund.Id()}/take-back", new { partId = refund.GetProperty("parts")[0].Id() }, HttpStatusCode.OK);

        // The brand still holds that money, and the note for it is there already.
        var quote = await QuoteAsync(brand, order, null, 0, amount: 105m);
        Assert.Equal((105m, JsonValueKind.Null), (Money(quote, "back"), quote.GetProperty("creditNote").ValueKind));
        Assert.Equal(0, (await RefundAsync(brand, order, quote, null, 0, amount: 105m)).GetProperty("creditNotes").GetArrayLength());
        Assert.Equal(1, (await GetAsync(brand, order)).GetProperty("bill").GetProperty("notes").GetArrayLength());

        // An item that wasn't paid for yet: they owe less, and get nothing back.
        var unpaid = await SentAsync(brand, await PlaceAsync(brand, asha, [(honey, 2)]));
        quote = await QuoteAsync(brand, unpaid, honey, 1);
        Assert.Equal((0m, 105m), (Money(quote, "back"), Money(quote.GetProperty("creditNote"), "total")));
        var made = Assert.Single((await RefundAsync(brand, unpaid, quote, honey, 1)).GetProperty("creditNotes").EnumerateArray());
        Assert.Equal(0, (await OpenNoteAsync(made.Text("code"))).GetProperty("money").GetArrayLength());
        await AssertBillsAddUpAsync(brand);
    }

    [IntegrationFact]
    public async Task ACancelledOrderGetsACreditNoteForTheRest()
    {
        var (brand, honey) = await RegisteredAsync("note-cancel");
        var asha = await brand.CreateCustomerAsync("Asha");
        var order = await SentAsync(brand, await PlaceAsync(brand, asha, [(honey, 3)], fee: 40m, paid: true));
        await RefundAsync(brand, order, await QuoteAsync(brand, order, honey, 1), honey, 1);
        await brand.Client.PostExpectingAsync($"{Orders}/{order}/cancel", new
        {
            reason = "Not at home", reasonCode = "other", refund = "now", expectedRefund = 250m, handMethod = "cash", itemsCameBack = true,
        }, HttpStatusCode.OK);
        var state = (await GetAsync(brand, order)).GetProperty("bill");
        Assert.Equal((0m, 2), (Money(state.GetProperty("bill"), "left"), state.GetProperty("notes").GetArrayLength()));
        var shown = await OpenNoteAsync(state.GetProperty("notes")[1].Text("code"));
        Assert.Equal(("cancelled", 250m), (shown.Text("why"), Money(shown, "total")));
        Assert.Equal(["Forest honey 0409 product 2 5 210 False", "Delivery fee  delivery_fee 1 5 40 False"], Lines(shown));
        Assert.Equal(250m, Money(Assert.Single(shown.GetProperty("money").EnumerateArray()), "amount"));

        // Nobody had paid, and it's cancelled from the list.
        var second = await SentAsync(brand, await PlaceAsync(brand, asha, [(honey, 1)]));
        await StatusAsync(brand, second, "cancelled");
        state = (await GetAsync(brand, second)).GetProperty("bill");
        Assert.Equal(0, (await OpenNoteAsync(Assert.Single(state.GetProperty("notes").EnumerateArray()).Text("code"))).GetProperty("money").GetArrayLength());

        // Not sent yet, but its bill is from last month.
        var third = await PlaceAsync(brand, asha, [(honey, 1)]);
        await StatusAsync(brand, third, "packed");
        await LastMonthAsync(third);
        await brand.Client.PostExpectingAsync($"{Orders}/{third}/cancel", new { reason = "Changed their mind" }, HttpStatusCode.OK);
        state = (await GetAsync(brand, third)).GetProperty("bill");
        Assert.Equal((0m, 0, "Order cancelled"), (Money(state.GetProperty("bill"), "left"), state.GetProperty("cancelled").GetArrayLength(), state.GetProperty("notes")[0].Text("reason")));
        await AssertBillsAddUpAsync(brand);
    }

    [IntegrationFact]
    public async Task AnOlderBillGetsACreditNoteWhenItCantBeCancelled()
    {
        var (brand, honey) = await RegisteredAsync("note-older");
        var asha = await brand.CreateCustomerAsync("Asha");

        // Packed last month and not sent yet: a refund takes its part off, and the bill stays.
        var order = await PlaceAsync(brand, asha, [(honey, 3)], paid: true);
        var first = (await StatusAsync(brand, order, "packed")).GetProperty("bill").Text("number");
        await LastMonthAsync(order);
        var quote = await QuoteAsync(brand, order, honey, 1);
        Assert.Equal(105m, Money(quote.GetProperty("creditNote"), "total"));
        await RefundAsync(brand, order, quote, honey, 1);
        var state = (await GetAsync(brand, order)).GetProperty("bill");
        Assert.Equal((first, 210m, 1), (state.GetProperty("bill").Text("number"), Money(state.GetProperty("bill"), "left"), state.GetProperty("notes").GetArrayLength()));

        // Another name on it needs another bill, so a note takes off the rest of this one.
        await PatchAsync(brand, order, new { deliveryRecipientName = "Meera" });
        state = (await GetAsync(brand, order)).GetProperty("bill");
        Assert.Equal(("made", 210m, 210m, first, 0), (state.Text("when"), Money(state.GetProperty("bill"), "total"), Money(state.GetProperty("bill"), "left"),
            Assert.Single(state.GetProperty("credited").EnumerateArray()).Text("number"), state.GetProperty("cancelled").GetArrayLength()));
        Assert.Equal(["105 Items refunded", "210 Customer details changed"], state.GetProperty("notes").EnumerateArray().Select(n => $"{Money(n, "total"):0.##} {n.Text("reason")}"));
        var old = await OpenAsync(state.GetProperty("credited")[0].Text("code"));
        Assert.Equal((state.GetProperty("bill").Text("code"), JsonValueKind.Null, 2), (old.Text("newCode"), old.GetProperty("cancelled").ValueKind, old.GetProperty("creditNotes").GetArrayLength()));
        Assert.Equal("new_bill", (await OpenNoteAsync(state.GetProperty("notes")[1].Text("code"))).Text("why"));
        var print = Assert.Single((await PrintAsync(brand.Client, order)).EnumerateArray());
        Assert.Equal((state.GetProperty("bill").Text("number"), 2), (print.GetProperty("bill").Text("billNumber"), print.GetProperty("creditNotes").GetArrayLength()));

        // Replaced by hand after it was sent and partly refunded.
        var sent = await SentAsync(brand, await PlaceAsync(brand, asha, [(honey, 2)], paid: true));
        await RefundAsync(brand, sent, await QuoteAsync(brand, sent, honey, 1), honey, 1);
        await LastMonthAsync(sent);
        var wrong = (await GetAsync(brand, sent)).GetProperty("bill").GetProperty("bill");
        Assert.False(wrong.GetProperty("canCancel").GetBoolean());
        var made = await brand.Client.PostExpectingAsync(
            $"{Orders}/{sent}/bill/replace", new { reason = "Needs their GST number", number = wrong.Text("number"), businessName = "Green Bowl LLP", businessGstNumber = Business }, HttpStatusCode.OK);
        Assert.Equal(105m, Money(Assert.Single(made.GetProperty("creditNotes").EnumerateArray()), "total"));
        state = (await GetAsync(brand, sent)).GetProperty("bill");
        Assert.Equal((105m, 2), (Money(state.GetProperty("bill"), "total"), state.GetProperty("notes").GetArrayLength()));
        Assert.Equal(Business, (await OpenAsync(state.GetProperty("bill").Text("code"))).GetProperty("buyer").Text("gstin"));

        // And what comes off next comes off the new one.
        await RefundAsync(brand, sent, await QuoteAsync(brand, sent, honey, 1), honey, 1);
        state = (await GetAsync(brand, sent)).GetProperty("bill");
        Assert.Equal((0m, state.GetProperty("bill").Text("number")), (Money(state.GetProperty("bill"), "left"), state.GetProperty("notes")[2].Text("billNumber")));
        await AssertBillsAddUpAsync(brand);
    }

    [IntegrationFact]
    public async Task AfterTheLastDateNoGstComesOff()
    {
        var (brand, honey) = await RegisteredAsync("note-late");
        var asha = await brand.CreateCustomerAsync("Asha");
        var order = await SentAsync(brand, await PlaceAsync(brand, asha, [(honey, 2)], paid: true));
        await MovedAsync(order, "3 years");
        var state = (await GetAsync(brand, order)).GetProperty("bill");
        Assert.Equal(("too_late", false, false), (state.Text("locked"), state.GetProperty("canReplace").GetBoolean(), state.GetProperty("bill").GetProperty("lowersGst").GetBoolean()));
        var refused = await brand.Client.PostExpectingAsync(
            $"{Orders}/{order}/bill/replace", new { reason = "Wrong name", number = state.GetProperty("bill").Text("number") }, HttpStatusCode.Conflict);
        Assert.Equal("too_late", refused.Text("code"));

        var quote = await QuoteAsync(brand, order, honey, 1);
        var ahead = quote.GetProperty("creditNote");
        Assert.Equal((105m, 0m, false, true), (Money(ahead, "total"), Money(ahead, "gst"), ahead.GetProperty("lowersGst").GetBoolean(), ahead.GetProperty("hasGst").GetBoolean()));
        var made = Assert.Single((await RefundAsync(brand, order, quote, honey, 1)).GetProperty("creditNotes").EnumerateArray());
        var shown = await OpenNoteAsync(made.Text("code"));
        Assert.Equal((105m, 0, true), (Money(shown, "total"), shown.GetProperty("taxes").GetArrayLength(), shown.GetProperty("gstStays").GetBoolean()));
        state = (await GetAsync(brand, order)).GetProperty("bill");
        Assert.Equal((105m, 10m, false), (Money(state.GetProperty("bill"), "left"), Money(state.GetProperty("bill"), "gstLeft"), state.GetProperty("notes")[0].GetProperty("lowersGst").GetBoolean()));
        await AssertBillsAddUpAsync(brand);
    }

    [IntegrationFact]
    public async Task ARefundThatNeverWasTakesItsCreditNoteBackThisMonthOnly()
    {
        var (brand, honey) = await RegisteredAsync("note-undo");
        var asha = await brand.CreateCustomerAsync("Asha");
        var order = await SentAsync(brand, await PlaceAsync(brand, asha, [(honey, 2)], paid: true));
        await RefundAsync(brand, order, await QuoteAsync(brand, order, honey, 1), honey, 1);
        var page = await GetAsync(brand, order);
        var refund = await RefundOfAsync(brand, order);
        Assert.True(refund.GetProperty("canUndo").GetBoolean());
        var code = page.GetProperty("bill").GetProperty("notes")[0].Text("code");

        // They haven't got the money yet: the item is still refunded, so the note stays.
        var url = $"{Orders}/{order}/refunds/{refund.Id()}/take-back";
        await brand.Client.PostExpectingAsync(url, new { partId = refund.GetProperty("parts")[0].Id() }, HttpStatusCode.OK);
        page = await GetAsync(brand, order);
        Assert.Equal((105m, 105m, 1), (Money(await brand.Client.GetExpectingOkAsync($"{Orders}/{order}/payments"), "toRefund"), Money(page.GetProperty("bill").GetProperty("bill"), "left"), page.GetProperty("bill").GetProperty("notes").GetArrayLength()));

        // There was no refund at all.
        await brand.Client.PostExpectingAsync(url, new { whole = true }, HttpStatusCode.OK);
        page = await GetAsync(brand, order);
        var payments = await brand.Client.GetExpectingOkAsync($"{Orders}/{order}/payments");
        Assert.Equal((0m, 0m, 210m, 0, 0), (Money(payments, "toRefund"), Money(page, "reducedAmount"), Money(page.GetProperty("bill").GetProperty("bill"), "left"),
            payments.GetProperty("refunds").GetArrayLength(), page.GetProperty("lines")[0].GetProperty("refundedQuantity").GetInt32()));
        var note = Assert.Single(page.GetProperty("bill").GetProperty("notes").EnumerateArray());
        Assert.Equal(("Refund taken back", JsonValueKind.String), (note.Text("cancelReason"), note.GetProperty("cancelledAt").ValueKind));
        Assert.Equal("credit_note_cancelled", page.GetProperty("history").EnumerateArray().First(e => e.Text("kind").StartsWith("credit", StringComparison.Ordinal)).Text("kind"));
        Assert.Equal(JsonValueKind.String, (await OpenNoteAsync(code)).GetProperty("cancelledAt").ValueKind);
        Assert.Equal(0, (await OpenAsync(page.GetProperty("bill").GetProperty("bill").Text("code"))).GetProperty("creditNotes").GetArrayLength());
        Assert.Equal("refund_stays", (await brand.Client.PostExpectingAsync(url, new { whole = true }, HttpStatusCode.Conflict)).Text("code"));
        await AssertBillsAddUpAsync(brand);

        // The item can be refunded again, and next month that one stays.
        await RefundAsync(brand, order, await QuoteAsync(brand, order, honey, 1), honey, 1);
        await IntegrationDatabase.ExecuteAsync("""
            set session_replication_role = replica;
            update public.credit_notes n set credit_note_date = date_trunc('month', n.credit_note_date)::date - 1
            from public.invoices i where i.id = n.invoice_id and i.sales_order_id = @id;
            set session_replication_role = origin;
            """, ("id", order));
        refund = await RefundOfAsync(brand, order);
        Assert.False(refund.GetProperty("canUndo").GetBoolean());
        await brand.Client.PostExpectingAsync($"{Orders}/{order}/refunds/{refund.Id()}/take-back", new { whole = true }, HttpStatusCode.Conflict);
        await brand.Client.PostExpectingAsync($"{Orders}/{order}/refunds/{Guid.NewGuid()}/take-back", new { whole = true }, HttpStatusCode.NotFound);
        await AssertBillsAddUpAsync(brand);
    }

    [IntegrationFact]
    public async Task AMissingCreditNoteIsMadeOnceHoweverManyPress()
    {
        var (brand, honey) = await RegisteredAsync("note-missing");
        var (other, _) = await RegisteredAsync("note-missing-other");
        var asha = await brand.CreateCustomerAsync("Asha");
        var order = await SentAsync(brand, await PlaceAsync(brand, asha, [(honey, 2)]));
        // As if the refund was saved and the note wasn't.
        await IntegrationDatabase.ExecuteAsync("update public.sales_orders set reduced_amount = 30 where id = @id", ("id", order));
        var state = (await GetAsync(brand, order)).GetProperty("bill");
        Assert.Equal((true, 30m, 0), (state.GetProperty("needsNote").GetBoolean(), Money(state.GetProperty("bill"), "lessSince"), state.GetProperty("notes").GetArrayLength()));

        var url = $"{Orders}/{order}/bill/credit-note";
        await other.Client.PostExpectingAsync(url, new { }, HttpStatusCode.NotFound);
        using var packer = await factory.MemberAsync(brand, "orders", "edit");
        await packer.SendExpectingAsync(HttpMethod.Post, url, new { }, HttpStatusCode.Forbidden);
        using var allowed = await factory.MemberAsync(brand, new Dictionary<string, string> { ["orders"] = "view", ["bills"] = "edit" }, "Meena");
        var presses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => allowed.PostAsJsonAsync(url, new { })));
        Assert.All(presses, p => Assert.Equal(HttpStatusCode.OK, p.StatusCode));
        state = (await GetAsync(brand, order)).GetProperty("bill");
        Assert.Equal((false, 180m, 30m, "Price lowered"), (state.GetProperty("needsNote").GetBoolean(), Money(state.GetProperty("bill"), "left"),
            Money(Assert.Single(state.GetProperty("notes").EnumerateArray()), "total"), state.GetProperty("notes")[0].Text("reason")));
        await AssertBillsAddUpAsync(brand);
    }

    [IntegrationFact]
    public async Task ABusinessIsNamedAndABrandWithoutGstTakesNoneOff()
    {
        var (brand, honey) = await RegisteredAsync("note-business");
        var cafe = await brand.CreateCustomerAsync("Green Bowl");
        var order = await SentAsync(brand, (await brand.Client.PostExpectingAsync(Orders, Order(
            cafe, [(honey, 2)], paid: true, state: "Karnataka", pin: "560001", business: "Green Bowl LLP", gstNumber: Business), HttpStatusCode.Created)).Id());
        var made = Assert.Single((await RefundAsync(brand, order, await QuoteAsync(brand, order, honey, 1), honey, 1)).GetProperty("creditNotes").EnumerateArray());
        var shown = await OpenNoteAsync(made.Text("code"));
        Assert.Equal(("Green Bowl LLP", Business, "29"), (shown.GetProperty("buyer").Text("name"), shown.GetProperty("buyer").Text("gstin"), shown.GetProperty("buyer").Text("stateCode")));
        Assert.Equal((5m, 100m, 0m, 0m, 5m), Tax(Assert.Single(shown.GetProperty("taxes").EnumerateArray())));
        await AssertBillsAddUpAsync(brand);

        var small = await factory.CreateBrandAsync("note-small");
        var pickle = await ItemAsync(small, "Mango pickle", 80m, null);
        await small.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/gst-settings", new
        {
            gstType = "unregistered", address = new { line1 = "4 Market Road", line2 = "", city = "Hyderabad", state = "Telangana", postalCode = "500089" },
        }, HttpStatusCode.OK);
        var sold = await SentAsync(small, await PlaceAsync(small, await small.CreateCustomerAsync("Asha"), [(pickle, 2)], paid: true));
        var quote = await QuoteAsync(small, sold, pickle, 1);
        Assert.Equal((80m, 0m, false), (Money(quote.GetProperty("creditNote"), "total"), Money(quote.GetProperty("creditNote"), "gst"), quote.GetProperty("creditNote").GetProperty("hasGst").GetBoolean()));
        made = Assert.Single((await RefundAsync(small, sold, quote, pickle, 1)).GetProperty("creditNotes").EnumerateArray());
        shown = await OpenNoteAsync(made.Text("code"));
        Assert.Equal((0, false, "receipt"), (shown.GetProperty("taxes").GetArrayLength(), shown.GetProperty("gstStays").GetBoolean(), shown.GetProperty("bill").Text("billType")));
        await AssertBillsAddUpAsync(small);
    }

    [IntegrationFact]
    public async Task ACounterSaleCanBeRefundedWithACreditNote()
    {
        var desk = await factory.DeskAsync("note-counter");
        var honey = await desk.Brand.ItemAsync("Forest honey", 99.45m, taxRate: 5m, hsn: "0409");
        await ReceiveAsync(desk.Brand, honey, 10);
        // The counter leaves the paise off.
        var sold = await desk.SellAsync(desk.Sale(desk.NextBill, 198m, [Line(honey, 2)], ("customer", new { phone = "98480 12345", name = "Meera Nair" })));
        var order = sold.Id();
        var meera = (await GetAsync(desk.Brand, order)).GetProperty("customerId").GetGuid();
        var state = (await GetAsync(desk.Brand, order)).GetProperty("bill");
        Assert.Equal(("made", "counter", false, 198m, false), (state.Text("when"), state.Text("locked"), state.GetProperty("canReplace").GetBoolean(),
            Money(state.GetProperty("bill"), "left"), state.GetProperty("bill").GetProperty("isOutdated").GetBoolean()));

        // The jar comes back and can be sold again.
        await AssertNumbersAsync(desk.Brand, honey, 8, 0, 8);
        var lines = new[] { new { lineId = (await GetAsync(desk.Brand, order)).GetProperty("lines")[0].Id(), quantity = 1, cameBack = true, putInStock = true } };
        var quote = await desk.Brand.Client.PostExpectingAsync($"{Orders}/{order}/refunds/quote", new { lines }, HttpStatusCode.OK);
        Assert.Equal(Money(quote, "amount"), Money(quote.GetProperty("creditNote"), "total"));
        await desk.Brand.Client.PostExpectingAsync($"{Orders}/{order}/refunds", new
        {
            lines, reason = "quality", handMethod = "cash", version = quote.Text("version"), expectedAmount = Money(quote, "back"),
        }, HttpStatusCode.OK);
        await AssertNumbersAsync(desk.Brand, honey, 9, 0, 9);
        Assert.Equal(0m, Money((await desk.Brand.Client.GetExpectingOkAsync($"/api/v1/customers/{meera}/statement")).GetProperty("total"), "outstanding"));
        Assert.False((await RefundOfAsync(desk.Brand, order)).GetProperty("canUndo").GetBoolean());
        state = (await GetAsync(desk.Brand, order)).GetProperty("bill");
        Assert.Equal((sold.Text("billNumber"), 198m - Money(quote, "amount"), 1), (state.GetProperty("bill").Text("number"), Money(state.GetProperty("bill"), "left"), state.GetProperty("notes").GetArrayLength()));

        var rest = Money(state.GetProperty("bill"), "left");
        await RefundAsync(desk.Brand, order, await QuoteAsync(desk.Brand, order, null, 0, amount: rest), null, 0, amount: rest);
        state = (await GetAsync(desk.Brand, order)).GetProperty("bill");
        Assert.Equal((0m, 0m), (Money(state.GetProperty("bill"), "left"), Money(state.GetProperty("bill"), "gstLeft")));
        var shown = await OpenNoteAsync(state.GetProperty("notes")[1].Text("code"));
        Assert.Equal((0.90m, rest, JsonValueKind.Null), (Money(shown, "roundedOff"), Money(shown, "total"), shown.GetProperty("buyer").ValueKind));
        Assert.Equal(2, (await OpenAsync(state.GetProperty("bill").Text("code"))).GetProperty("creditNotes").GetArrayLength());
    }

    [IntegrationFact]
    public async Task AFreeItemIsOnTheBillAtNothingAndGivesNothingBack()
    {
        var shop = await factory.ShopAsync("note-offer");
        var brand = shop.Brand;
        await RegisterAsync(brand, usualRate: 5m);
        var honey = await ItemAsync(brand, "Wild honey", 315m, 5m);
        var ghee = await ItemAsync(brand, "Ghee", 700m, 5m);
        foreach (var (size, free) in new[] { (honey, honey), (honey, ghee) })
        {
            await IntegrationDatabase.ExecuteAsync("""
                with offer as (
                    insert into public.storefront_coupons
                        (organization_id, percent, publish_shiso, publish_branded, applies_to, buy_quantity, get_quantity, get_from, max_sets)
                    values (@id, 100, true, true, 'only', 2, 1, case when @size = @free then 'same' else 'other' end, 1)
                    returning id),
                bought as (
                    insert into public.storefront_coupon_products (coupon_id, organization_id, group_id)
                    select offer.id, @id, p.group_id from offer, public.products p where p.id = @size)
                insert into public.storefront_coupon_get_products (coupon_id, organization_id, group_id)
                select offer.id, @id, p.group_id from offer, public.products p where p.id = @free and @size <> @free
                """, ("id", brand.OrganizationId), ("size", size), ("free", free));
        }

        var who = await factory.ShopperAsync();
        async Task<Guid> PaidAsync(params (Guid Product, int Quantity)[] lines)
        {
            var placed = await who.Client.PostExpectingAsync("/api/v1/app/checkout", new
            {
                scope = "shiso",
                organizationId = brand.OrganizationId,
                addressId = who.AddressId,
                deliveryDate = Today.AddDays(1),
                lines = lines.Select(l => new { productId = l.Product, quantity = l.Quantity }),
                method = "cod",
                clientRequestId = Guid.NewGuid(),
            }, HttpStatusCode.Created);
            var id = placed.GetProperty("orderId").GetGuid();
            await SentAsync(brand, id);
            await brand.Client.PostExpectingAsync($"{Orders}/{id}/payments", new { amount = placed.GetProperty("total").GetDecimal(), method = "cash" }, HttpStatusCode.OK);
            return id;
        }

        // Three honeys for the price of two are 210 each, so one that comes back gives 210.
        var three = await PaidAsync((honey, 3));
        var bill = (await GetAsync(brand, three)).GetProperty("bill").GetProperty("bill");
        Assert.Equal(630m, Money(bill, "total"));
        var quote = await QuoteAsync(brand, three, honey, 1);
        Assert.Equal((210m, 10m), (Money(quote, "back"), Money(quote.GetProperty("creditNote"), "gst")));
        var made = Assert.Single((await RefundAsync(brand, three, quote, honey, 1)).GetProperty("creditNotes").EnumerateArray());
        Assert.Equal(210m, Money(made, "total"));

        // The ghee was free: it's on the bill with no GST, and there's nothing to give back for it.
        var withGhee = await PaidAsync((honey, 2), (ghee, 1));
        bill = (await GetAsync(brand, withGhee)).GetProperty("bill").GetProperty("bill");
        Assert.Equal(630m, Money(bill, "total"));
        var opened = await OpenAsync(bill.Text("code"));
        Assert.Contains("Ghee", opened.ToString(), StringComparison.Ordinal);
        // They live in another state, so it's all IGST, and it's GST on what they paid.
        Assert.Equal((5m, 600m, 0m, 0m, 30m), Tax(Assert.Single(opened.GetProperty("taxes").EnumerateArray())));
        Assert.Equal(0m, Money(await QuoteAsync(brand, withGhee, ghee, 1), "back"));
        Assert.Equal(315m, Money(await QuoteAsync(brand, withGhee, honey, 1), "back"));
        await AssertBillsAddUpAsync(brand);
    }

    [IntegrationFact]
    public async Task ARefundMadeOnRazorpaysOwnPageGetsItsCreditNoteToo()
    {
        var shop = await factory.ShopAsync("note-razorpay");
        await RegisterAsync(shop.Brand, usualRate: 5m);
        var who = await factory.ShopperAsync();
        var placed = await who.Client.PostExpectingAsync("/api/v1/app/checkout", Checkout(shop, who, 2, "online", Guid.NewGuid()), HttpStatusCode.Created);
        var order = placed.GetProperty("orderId").GetGuid();
        await factory.PayAsync(who, order, placed.GetProperty("payment").Text("razorpayOrderId"));
        await PatchAsync(shop.Brand, order, new { deliveryStateProvince = "Telangana" });
        await SentAsync(shop.Brand, order);
        Assert.Equal("made", (await GetAsync(shop.Brand, order)).GetProperty("bill").Text("when"));

        var payment = await IntegrationDatabase.ScalarAsync<string>("select gateway_transaction_id::text from public.payments where sales_order_id = @id", order);
        var theirs = factory.Razorpay.RefundOnTheirSite(payment, 60m);
        await Task.WhenAll(RefundedAsync(shop, theirs), RefundedAsync(shop, theirs));
        var state = (await GetAsync(shop.Brand, order)).GetProperty("bill");
        var note = Assert.Single(state.GetProperty("notes").EnumerateArray());
        Assert.Equal((60m, "Price lowered"), (Money(note, "total"), note.Text("reason")));
        var money = Assert.Single((await OpenNoteAsync(note.Text("code"))).GetProperty("money").EnumerateArray());
        Assert.Equal(("razorpay", 60m, "refunded"), (money.Text("method"), Money(money, "amount"), money.Text("status")));
        Assert.False((await RefundOfAsync(shop.Brand, order)).GetProperty("canUndo").GetBoolean());
        await AssertBillsAddUpAsync(shop.Brand);
    }

    [IntegrationFact]
    public async Task ACreditNotesAddressCantBeGuessed()
    {
        using var anyone = factory.CreateClient();
        foreach (var code in new[] { "nosuchcode123", new string('a', 22), "a-b", "%20" })
        {
            await anyone.SendExpectingAsync(HttpMethod.Get, $"/api/v1/credit-notes/{code}", null, HttpStatusCode.NotFound);
        }

        using var response = await anyone.GetAsync($"/api/v1/credit-notes/{new string('b', 22)}");
        Assert.Equal(("no-store, private", "noindex, nofollow"), (response.Headers.CacheControl!.ToString(), response.Headers.GetValues("X-Robots-Tag").Single()));
    }

    private static async Task<Guid> SentAsync(TestFarm brand, Guid order)
    {
        await StatusAsync(brand, order, "packed");
        await StatusAsync(brand, order, "out_for_delivery");
        return order;
    }

    /// <param name="product">Null for money only.</param>
    private static async Task<object> RefundLinesAsync(TestFarm brand, Guid order, Guid? product, int quantity)
    {
        if (product is null)
        {
            return Array.Empty<object>();
        }

        var line = (await GetAsync(brand, order)).GetProperty("lines").EnumerateArray()
            .Single(l => l.GetProperty("productId").ValueKind == JsonValueKind.String && l.GetProperty("productId").GetGuid() == product);
        return new[] { new { lineId = line.Id(), quantity } };
    }

    private static async Task<JsonElement> QuoteAsync(TestFarm brand, Guid order, Guid? product, int quantity, decimal? amount = null) =>
        await brand.Client.PostExpectingAsync(
            $"{Orders}/{order}/refunds/quote", new { lines = await RefundLinesAsync(brand, order, product, quantity), amount }, HttpStatusCode.OK);

    private static async Task<JsonElement> RefundAsync(TestFarm brand, Guid order, JsonElement quote, Guid? product, int quantity, decimal? amount = null) =>
        await brand.Client.PostExpectingAsync($"{Orders}/{order}/refunds", new
        {
            lines = await RefundLinesAsync(brand, order, product, quantity),
            amount,
            reason = "quality",
            handMethod = "upi",
            version = quote.Text("version"),
            expectedAmount = Money(quote, "back"),
            cancelsOrder = quote.GetProperty("cancelsOrder").GetBoolean(),
        }, HttpStatusCode.OK);

    private async Task<JsonElement> OpenNoteAsync(string code)
    {
        using var anyone = factory.CreateClient();
        return await anyone.GetExpectingOkAsync($"/api/v1/credit-notes/{code}");
    }

    private async Task RefundedAsync(Shop shop, RazorpayRefund refund)
    {
        var connection = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.integration_connections where organization_id = @id and provider = 'razorpay'", shop.Brand.OrganizationId);
        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            entity = "event",
            @event = "refund.processed",
            payload = new
            {
                refund = new
                {
                    entity = new { id = refund.Id, entity = "refund", amount = (long)(refund.Amount * 100), currency = "INR", payment_id = refund.PaymentId, notes = Array.Empty<string>(), status = refund.Status },
                },
            },
        });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/integrations/razorpay/webhooks/{connection}") { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Add("X-Razorpay-Event-Id", $"evt_{Guid.NewGuid():N}");
        request.Headers.Add("X-Razorpay-Signature", Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(shop.WebhookSecret), body)).ToLowerInvariant());
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>As if its bill was made that long ago.</summary>
    private static Task MovedAsync(Guid orderId, string ago) => IntegrationDatabase.ExecuteAsync($"""
        set session_replication_role = replica;
        update public.invoices set invoice_date = invoice_date - interval '{ago}', due_date = invoice_date - interval '{ago}' where sales_order_id = @id;
        set session_replication_role = origin;
        """, ("id", orderId));

    /// <summary>The newest one.</summary>
    private static async Task<JsonElement> RefundOfAsync(TestFarm brand, Guid order) =>
        (await brand.Client.GetExpectingOkAsync($"{Orders}/{order}/payments")).GetProperty("refunds")[0];

    private static IEnumerable<string> Lines(JsonElement note) => note.GetProperty("lines").EnumerateArray().Select(l =>
        $"{l.Text("name")} {l.GetProperty("hsn").GetString()} {l.Text("kind")} {Money(l, "quantity"):0} {Money(l, "taxRatePercent"):0} {Money(l, "total"):0.##} {l.GetProperty("isLowered").GetBoolean()}");

    private static string LastDay(DateOnly billed) => $"{(billed.Month >= 4 ? billed.Year + 1 : billed.Year)}-11-30";
}
