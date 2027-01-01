using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;

namespace MicroFarmManager.IntegrationTests;

/// <summary>
/// The bill of an online order: when it's made, what it says, who sees it, and that a number is never lost or used twice.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed partial class OrderBillTests(ApiFactory factory)
{
    private const string Orders = "/api/v1/orders";
    private const string Telangana = "36ABCDE1234F1Z1";
    private const string Business = "29AAGCB7383J1Z4";

    [IntegrationFact]
    public async Task PackingMakesTheBillAndItStaysTheSame()
    {
        var (brand, honey) = await RegisteredAsync("bill-packed");
        var asha = await brand.CreateCustomerAsync("Asha");
        var order = await PlaceAsync(brand, asha, [(honey, 2)], fee: 40m);
        var before = (await GetAsync(brand, order)).GetProperty("bill");
        Assert.Equal(("at_packing", "Telangana", JsonValueKind.Null, 0, false),
            (before.Text("when"), before.Text("goingTo"), before.GetProperty("bill").ValueKind, before.GetProperty("problems").GetArrayLength(), before.GetProperty("canMake").GetBoolean()));

        var packed = await StatusAsync(brand, order, "packed");
        var number = packed.GetProperty("bill").Text("number");
        Assert.EndsWith("-00001", number, StringComparison.Ordinal);
        Assert.Equal(number.ToUpperInvariant(), number);
        Assert.False(packed.GetProperty("bill").GetProperty("isWaiting").GetBoolean());

        var page = await GetAsync(brand, order);
        var state = page.GetProperty("bill");
        var bill = state.GetProperty("bill");
        Assert.Equal(("made", number, "tax_invoice", 250m, 0m, false, true),
            (state.Text("when"), bill.Text("number"), bill.Text("billType"), Money(bill, "total"), Money(bill, "lessSince"), bill.GetProperty("isOutdated").GetBoolean(), state.GetProperty("canReplace").GetBoolean()));
        Assert.Equal(Today, DateOnly.Parse(bill.Text("date"), System.Globalization.CultureInfo.InvariantCulture));
        var told = page.GetProperty("history").EnumerateArray().Single(e => e.Text("kind") == "billed").GetProperty("detail");
        Assert.Equal((number, 250m, "INR"), (told.Text("number"), Money(told, "amount"), told.Text("currency")));

        // The customer's page. It doesn't say who they are, because the link can be passed on.
        var shown = await OpenAsync(bill.Text("code"));
        Assert.Equal((number, 250m, 250m, 0m, true, "36", "Telangana", JsonValueKind.Null, JsonValueKind.Null),
            (shown.Text("billNumber"), Money(shown, "total"), Money(shown, "due"), Money(shown, "givenBack"), shown.GetProperty("isOnline").GetBoolean(),
             shown.GetProperty("goingTo").Text("code"), shown.GetProperty("goingTo").Text("state"), shown.GetProperty("buyer").ValueKind, shown.GetProperty("cancelled").ValueKind));
        Assert.Equal(page.Text("orderNumber"), shown.Text("orderNumber"));
        Assert.DoesNotContain("Asha", shown.ToString(), StringComparison.Ordinal);
        var seller = shown.GetProperty("seller");
        Assert.Equal(("4 Market Road", "Hyderabad", "Telangana", "36", Telangana, "registered", "Deccan Foods Private Limited", "", ""),
            (seller.Text("line1"), seller.Text("city"), seller.Text("state"), seller.Text("stateCode"), seller.Text("gstin"), seller.Text("gstType"), seller.Text("legalName"), seller.Text("shop"), seller.Text("counter")));
        Assert.Equal(["Forest honey 0409 2 105 210 product", "Delivery fee  1 40 40 delivery_fee"], shown.GetProperty("lines").EnumerateArray().Select(l =>
            $"{l.Text("name")} {l.GetProperty("hsn").GetString()} {Money(l, "quantity"):0} {Money(l, "price"):0.##} {Money(l, "total"):0.##} {l.Text("kind")}"));
        Assert.Equal((5m, 238.10m, 5.95m, 5.95m, 0m), Tax(Assert.Single(shown.GetProperty("taxes").EnumerateArray())));

        // The one that goes in the parcel does.
        var print = Assert.Single((await PrintAsync(brand.Client, order)).EnumerateArray());
        Assert.Equal((order, bill.Text("code"), number, "Asha", "7 Lake View", "Hyderabad", "36"),
            (print.GetProperty("orderId").GetGuid(), print.Text("code"), print.GetProperty("bill").Text("billNumber"), print.GetProperty("bill").GetProperty("buyer").Text("name"),
             print.GetProperty("bill").GetProperty("buyer").Text("line1"), print.GetProperty("bill").GetProperty("buyer").Text("city"), print.GetProperty("bill").GetProperty("buyer").Text("stateCode")));

        // Back a step and packed again is still the same bill, and so is every step after.
        await BackAsync(brand, order, "packed");
        Assert.Equal(number, (await GetAsync(brand, order)).GetProperty("bill").GetProperty("bill").Text("number"));
        foreach (var step in new[] { "packed", "out_for_delivery", "delivered" })
        {
            Assert.Equal(number, (await StatusAsync(brand, order, step)).GetProperty("bill").Text("number"));
        }

        // What they pay is on the order, and the bill only shows it.
        Assert.Equal(250m, Money((await brand.Client.GetExpectingOkAsync($"/api/v1/customers/{asha}/statement")).GetProperty("total"), "outstanding"));
        await brand.Client.PostExpectingAsync($"{Orders}/{order}/payments", new { amount = 250m, method = "upi" }, HttpStatusCode.OK);
        page = await GetAsync(brand, order);
        Assert.Equal(("paid", "made"), (page.Text("paymentStatus"), page.GetProperty("bill").Text("when")));
        shown = await OpenAsync(bill.Text("code"));
        var paid = Assert.Single(shown.GetProperty("payments").EnumerateArray());
        Assert.Equal(("upi", 250m, Today.ToString("yyyy-MM-dd"), 0m), (paid.Text("method"), Money(paid, "amount"), paid.Text("paidOn"), Money(shown, "due")));
        Assert.Equal(0m, Money((await brand.Client.GetExpectingOkAsync($"/api/v1/customers/{asha}/statement")).GetProperty("total"), "outstanding"));
        await AssertBillsAddUpAsync(brand);
    }

    [IntegrationFact]
    public async Task ABusinessInAnotherStateGetsItsGstNumberOnTheBill()
    {
        var (brand, honey) = await RegisteredAsync("bill-business");
        await IntegrationDatabase.ExecuteAsync("update public.product_groups set hsn_sac_code = null where id = (select group_id from public.products where id = @id)", ("id", honey));
        var cafe = await brand.CreateCustomerAsync("Green Bowl");

        foreach (var (field, name, number) in new[]
        {
            ("BusinessName", "", Business), ("BusinessGstNumber", "Green Bowl LLP", ""), ("BusinessGstNumber", "Green Bowl LLP", "29AAGCB7383J1Z"),
            ("BusinessGstNumber", "Green Bowl LLP", "29AAGCB7383J1Z5"), ("BusinessName", new string('a', 151), Business),
        })
        {
            var wrong = await brand.Client.PostExpectingAsync(Orders, Order(cafe, [(honey, 1)], state: "Karnataka", pin: "560001", business: name, gstNumber: number), HttpStatusCode.BadRequest);
            Assert.Equal([field], wrong.GetProperty("errors").EnumerateObject().Select(e => e.Name));
        }

        var order = (await brand.Client.PostExpectingAsync(Orders, Order(
            cafe, [(honey, 1)], state: "Karnataka", pin: "560001", business: " Green Bowl LLP ", gstNumber: " 29aagcb7383j1z4 "), HttpStatusCode.Created)).Id();
        // It's remembered for the next order, and a business needs the HSN code.
        var choice = (await brand.Client.GetExpectingOkAsync($"{Orders}/customers?q=Green")).EnumerateArray().Single();
        Assert.Equal(("Green Bowl LLP", Business), (choice.GetProperty("business").Text("name"), choice.GetProperty("business").Text("gstNumber")));
        var state = (await GetAsync(brand, order)).GetProperty("bill");
        Assert.Equal(("at_packing", "Green Bowl LLP", Business, "hsn", "Forest honey"),
            (state.Text("when"), state.GetProperty("business").Text("name"), state.GetProperty("business").Text("gstNumber"), Problems(state), state.GetProperty("problems")[0].GetProperty("items")[0].Text("name")));
        Assert.True((await StatusAsync(brand, order, "packed")).GetProperty("bill").GetProperty("isWaiting").GetBoolean());
        var waiting = await brand.Client.PostExpectingAsync($"{Orders}/{order}/bill", new { }, HttpStatusCode.Conflict);
        Assert.Equal(("bill_waiting", "hsn"), (waiting.Text("code"), Problems(waiting)));

        await IntegrationDatabase.ExecuteAsync("update public.product_groups set hsn_sac_code = '0409' where id = (select group_id from public.products where id = @id)", ("id", honey));
        Assert.Equal("ready", (await GetAsync(brand, order)).GetProperty("bill").Text("when"));
        await brand.Client.PostExpectingAsync($"{Orders}/{order}/bill", new { }, HttpStatusCode.OK);
        var bill = (await GetAsync(brand, order)).GetProperty("bill").GetProperty("bill");
        var shown = await OpenAsync(bill.Text("code"));
        Assert.Equal(("Green Bowl LLP", Business, "29", "560001"),
            (shown.GetProperty("buyer").Text("name"), shown.GetProperty("buyer").Text("gstin"), shown.GetProperty("buyer").Text("stateCode"), shown.GetProperty("buyer").Text("postalCode")));
        Assert.Equal((5m, 100m, 0m, 0m, 5m), Tax(shown.GetProperty("taxes")[0]));
        Assert.EndsWith("-00001", bill.Text("number"), StringComparison.Ordinal);

        // Nobody is a business any more: the bill is made again, without it.
        await PatchAsync(brand, order, new { businessName = "", businessGstNumber = "" });
        state = (await GetAsync(brand, order)).GetProperty("bill");
        Assert.Equal((JsonValueKind.Null, 1), (state.GetProperty("business").ValueKind, state.GetProperty("cancelled").GetArrayLength()));
        Assert.Equal(("Customer details changed", bill.Text("number")), (state.GetProperty("cancelled")[0].Text("reason"), state.GetProperty("cancelled")[0].Text("number")));
        Assert.EndsWith("-00002", state.GetProperty("bill").Text("number"), StringComparison.Ordinal);
        Assert.Equal(Business, state.GetProperty("knownBusiness").Text("gstNumber"));
        await AssertBillsAddUpAsync(brand);
    }

    [IntegrationFact]
    public async Task AnOrderIsPackedEvenWhenItsBillHasToWait()
    {
        var brand = await factory.CreateBrandAsync("bill-waits");
        var honey = await ItemAsync(brand, "Forest honey", 105m, null);
        var asha = await brand.CreateCustomerAsync("Asha");
        // Two states share this PIN code.
        var order = await PlaceAsync(brand, asha, [(honey, 1)], state: null, pin: "160055", city: "Mohali");
        Assert.Equal((null, true), Note(await StatusAsync(brand, order, "packed")));
        Assert.Equal(("waiting", "gst_type"), Waiting(await GetAsync(brand, order)));

        await brand.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/gst-settings", new { gstType = "registered", gstNumber = Telangana }, HttpStatusCode.OK);
        await IntegrationDatabase.ExecuteAsync(
            "update public.facilities set address_line1 = null, city = null, postal_code = null where organization_id = @id", ("id", brand.OrganizationId));
        Assert.Equal(("waiting", "seller_address state tax_rate"), Waiting(await GetAsync(brand, order)));
        Assert.Equal((null, true), Note(await StatusAsync(brand, order, "out_for_delivery")));

        await RegisterAsync(brand, usualRate: 5m);
        var wrongState = await brand.Client.PostExpectingAsync($"{Orders}/{order}/bill", new { state = "Atlantis" }, HttpStatusCode.BadRequest);
        Assert.Equal(["State"], wrongState.GetProperty("errors").EnumerateObject().Select(e => e.Name));
        var still = await brand.Client.PostExpectingAsync($"{Orders}/{order}/bill", new { }, HttpStatusCode.Conflict);
        Assert.Equal("state", Problems(still));
        var made = await brand.Client.PostExpectingAsync($"{Orders}/{order}/bill", new { state = "Punjab" }, HttpStatusCode.OK);
        // Nothing was used up while it waited.
        Assert.EndsWith("-00001", made.Text("number"), StringComparison.Ordinal);
        var page = await GetAsync(brand, order);
        Assert.Equal(("Punjab", 105m, 5m), (page.Text("deliveryStateProvince"), Money(page, "totalAmount"), Money(page, "taxAmount")));
        Assert.Equal((5m, 100m, 0m, 0m, 5m), Tax((await OpenAsync(made.Text("code"))).GetProperty("taxes")[0]));
        // Pressing it again is fine.
        await brand.Client.PostExpectingAsync($"{Orders}/{order}/bill", new { }, HttpStatusCode.OK);
        Assert.Equal(1, await CountAsync(brand));

        // Another country needs another kind of bill, and an address that's put right makes it by itself.
        var abroad = await PlaceAsync(brand, asha, [(honey, 1)], country: "AE");
        Assert.True((await StatusAsync(brand, abroad, "packed")).GetProperty("bill").GetProperty("isWaiting").GetBoolean());
        Assert.Equal(("waiting", "abroad"), Waiting(await GetAsync(brand, abroad)));
        var moved = await PatchAsync(brand, abroad, new { deliveryCountry = "IN" });
        Assert.EndsWith("-00002", moved.GetProperty("bill").Text("number"), StringComparison.Ordinal);
        await AssertBillsAddUpAsync(brand);
    }

    [IntegrationFact]
    public async Task ChangedItemsGetANewBill()
    {
        var (brand, honey) = await RegisteredAsync("bill-items");
        var asha = await brand.CreateCustomerAsync("Asha");
        var order = await PlaceAsync(brand, asha, [(honey, 2)]);
        var first = (await StatusAsync(brand, order, "packed")).GetProperty("bill").Text("number");
        await BackAsync(brand, order, "packed");
        var page = await GetAsync(brand, order);
        Assert.Equal(JsonValueKind.Null, page.GetProperty("itemsChange").GetProperty("locked").ValueKind);
        await ChangeAsync(brand, page, 3);
        var state = (await GetAsync(brand, order)).GetProperty("bill");
        Assert.Equal(("at_packing", "Items changed", first), (state.Text("when"), state.GetProperty("cancelled")[0].Text("reason"), state.GetProperty("cancelled")[0].Text("number")));
        var second = (await StatusAsync(brand, order, "packed")).GetProperty("bill").Text("number");
        Assert.EndsWith("-00002", second, StringComparison.Ordinal);
        Assert.Equal(315m, Money((await GetAsync(brand, order)).GetProperty("bill").GetProperty("bill"), "total"));

        // Once the month is over the brand may have reported it, so it stays. A credit note takes all of it off instead.
        await BackAsync(brand, order, "packed");
        await LastMonthAsync(order);
        page = await GetAsync(brand, order);
        Assert.Equal((JsonValueKind.Null, false, true), (page.GetProperty("itemsChange").GetProperty("locked").ValueKind,
            page.GetProperty("bill").GetProperty("bill").GetProperty("canCancel").GetBoolean(), page.GetProperty("bill").GetProperty("canReplace").GetBoolean()));
        await ChangeAsync(brand, page, 1);
        state = (await GetAsync(brand, order)).GetProperty("bill");
        Assert.Equal(("at_packing", JsonValueKind.Null, second, 1), (state.Text("when"), state.GetProperty("bill").ValueKind,
            Assert.Single(state.GetProperty("credited").EnumerateArray()).Text("number"), state.GetProperty("cancelled").GetArrayLength()));
        var note = Assert.Single(state.GetProperty("notes").EnumerateArray());
        Assert.Equal((315m, 15m, "Items changed", second), (Money(note, "total"), Money(note, "gst"), note.Text("reason"), note.Text("billNumber")));
        Assert.EndsWith("-00003", (await StatusAsync(brand, order, "packed")).GetProperty("bill").Text("number"), StringComparison.Ordinal);
        Assert.Equal(105m, Money((await GetAsync(brand, order)).GetProperty("bill").GetProperty("bill"), "total"));
        await AssertBillsAddUpAsync(brand);
    }

    [IntegrationFact]
    public async Task RefundsAndCancellingBeforeItIsSentFixTheBillAndAfterwardsACreditNoteDoes()
    {
        var (brand, honey) = await RegisteredAsync("bill-refund");
        var asha = await brand.CreateCustomerAsync("Asha");
        var order = await PlaceAsync(brand, asha, [(honey, 3)], fee: 40m, paid: true);
        await StatusAsync(brand, order, "packed");

        await RefundAsync(brand, order, 1);
        var state = (await GetAsync(brand, order)).GetProperty("bill");
        Assert.Equal(("made", "Items refunded", 250m, 355m),
            (state.Text("when"), state.GetProperty("cancelled")[0].Text("reason"), Money(state.GetProperty("bill"), "total"), Money(state.GetProperty("cancelled")[0], "total")));
        // The brand keeps 15 of the next one.
        await RefundAsync(brand, order, 1, amount: 90m);
        var bill = (await GetAsync(brand, order)).GetProperty("bill").GetProperty("bill");
        var shown = await OpenAsync(bill.Text("code"));
        Assert.Equal((160m, 195m, 0m), (Money(shown, "total"), Money(shown, "givenBack"), Money(shown, "due")));
        Assert.Equal(["product 105", "delivery_fee 40", "kept 15"], shown.GetProperty("lines").EnumerateArray().Select(l => $"{l.Text("kind")} {Money(l, "total"):0.##}"));
        Assert.EndsWith("-00003", bill.Text("number"), StringComparison.Ordinal);

        // Once it's sent the bill stays as it was, and credit notes take off what goes back.
        await StatusAsync(brand, order, "out_for_delivery");
        await RefundAsync(brand, order, 1);
        state = (await GetAsync(brand, order)).GetProperty("bill");
        Assert.Equal((bill.Text("number"), 160m, 55m, 0m, 2, true),
            (state.GetProperty("bill").Text("number"), Money(state.GetProperty("bill"), "total"), Money(state.GetProperty("bill"), "left"),
             Money(state.GetProperty("bill"), "lessSince"), state.GetProperty("cancelled").GetArrayLength(), state.GetProperty("canReplace").GetBoolean()));
        await brand.Client.PostExpectingAsync($"{Orders}/{order}/cancel", new { reason = "Lost on the way" }, HttpStatusCode.OK);
        state = (await GetAsync(brand, order)).GetProperty("bill");
        Assert.Equal(("made", false, 0m, 0m), (state.Text("when"), state.GetProperty("canReplace").GetBoolean(), Money(state.GetProperty("bill"), "left"), Money(state.GetProperty("bill"), "lessSince")));
        Assert.Equal(["105 Items refunded", "55 Order cancelled"], state.GetProperty("notes").EnumerateArray().Select(n => $"{Money(n, "total"):0.##} {n.Text("reason")}"));

        // Cancelled before it's sent, its bill is cancelled with it.
        var second = await PlaceAsync(brand, asha, [(honey, 1)]);
        var number = (await StatusAsync(brand, second, "packed")).GetProperty("bill").Text("number");
        await brand.Client.PostExpectingAsync($"{Orders}/{second}/cancel", new { reason = "Changed their mind" }, HttpStatusCode.OK);
        state = (await GetAsync(brand, second)).GetProperty("bill");
        Assert.Equal(("none", number, "Order cancelled"), (state.Text("when"), state.GetProperty("cancelled")[0].Text("number"), state.GetProperty("cancelled")[0].Text("reason")));
        shown = await OpenAsync(state.GetProperty("cancelled")[0].Text("code"));
        Assert.Equal((JsonValueKind.Object, JsonValueKind.Null, 0m), (shown.GetProperty("cancelled").ValueKind, shown.GetProperty("cancelled").GetProperty("newCode").ValueKind, Money(shown, "due")));
        await AssertBillsAddUpAsync(brand);
    }

    [IntegrationFact]
    public async Task AWrongBillIsCancelledAndANewOneTakesItsPlace()
    {
        var (brand, honey) = await RegisteredAsync("bill-replace");
        var asha = await brand.CreateCustomerAsync("Asha");
        var order = await PlaceAsync(brand, asha, [(honey, 1)]);
        await StatusAsync(brand, order, "packed");
        await StatusAsync(brand, order, "out_for_delivery");
        await StatusAsync(brand, order, "delivered");
        var old = (await GetAsync(brand, order)).GetProperty("bill").GetProperty("bill");
        await IntegrationDatabase.ExecuteAsync(
            "update public.product_groups set tax_rate_percent = 12 where id = (select group_id from public.products where id = @id)", ("id", honey));

        using var packer = await factory.MemberAsync(brand, "orders", "edit");
        await packer.SendExpectingAsync(HttpMethod.Post, $"{Orders}/{order}/bill/replace", new { reason = "Wrong rate", number = old.Text("number") }, HttpStatusCode.Forbidden);
        using var allowed = await factory.MemberAsync(brand, new Dictionary<string, string> { ["orders"] = "view", ["bills"] = "edit" }, "Meena");
        Assert.True((await allowed.GetExpectingOkAsync($"{Orders}/{order}")).GetProperty("bill").GetProperty("canReplace").GetBoolean());
        foreach (var (field, body) in new (string, object)[]
        {
            ("Reason", new { number = old.Text("number") }), ("Reason", new { reason = new string('a', 301), number = old.Text("number") }),
            ("BusinessGstNumber", new { reason = "Wrong", number = old.Text("number"), businessName = "Green Bowl" }),
        })
        {
            var wrong = await allowed.PostExpectingAsync($"{Orders}/{order}/bill/replace", body, HttpStatusCode.BadRequest);
            Assert.Equal([field], wrong.GetProperty("errors").EnumerateObject().Select(e => e.Name));
        }

        // Two people press at once, and only one number is used.
        var presses = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => allowed.PostAsJsonAsync(
            $"{Orders}/{order}/bill/replace", new { reason = "Needs their GST number", number = old.Text("number"), businessName = "Green Bowl LLP", businessGstNumber = Business })));
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], presses.Select(p => p.StatusCode).Order());
        var state = (await GetAsync(brand, order)).GetProperty("bill");
        var gone = Assert.Single(state.GetProperty("cancelled").EnumerateArray());
        Assert.Equal((old.Text("number"), "Needs their GST number", "Meena"), (gone.Text("number"), gone.Text("reason"), gone.Text("by")));
        var now = state.GetProperty("bill");
        Assert.EndsWith("-00002", now.Text("number"), StringComparison.Ordinal);

        // The old link still opens, says it's cancelled, and leads to the new one.
        var before = await OpenAsync(old.Text("code"));
        Assert.Equal((old.Text("number"), now.Text("code")), (before.Text("billNumber"), before.GetProperty("cancelled").Text("newCode")));
        Assert.Equal((5m, 100m, 2.5m, 2.5m, 0m), Tax(before.GetProperty("taxes")[0]));
        var after = await OpenAsync(now.Text("code"));
        Assert.Equal((Business, 105m), (after.GetProperty("buyer").Text("gstin"), Money(after, "total")));
        Assert.Equal((12m, 93.74m, 5.63m, 5.63m, 0m), Tax(after.GetProperty("taxes")[0]));
        Assert.Equal(11.25m, Money(await GetAsync(brand, order), "taxAmount"));
        Assert.Equal(["billed", "bill_cancelled", "billed"], (await GetAsync(brand, order)).GetProperty("history").EnumerateArray()
            .Select(e => e.Text("kind")).Where(k => k.StartsWith("bill", StringComparison.Ordinal)));

        // When the new one can't be made, the old one isn't cancelled either.
        await IntegrationDatabase.ExecuteAsync("update public.product_groups set hsn_sac_code = null where id = (select group_id from public.products where id = @id)", ("id", honey));
        var waits = await brand.Client.PostExpectingAsync($"{Orders}/{order}/bill/replace", new { reason = "Try", number = now.Text("number") }, HttpStatusCode.Conflict);
        Assert.Equal(("bill_waiting", "hsn"), (waits.Text("code"), Problems(waits)));
        Assert.Equal(now.Text("number"), (await GetAsync(brand, order)).GetProperty("bill").GetProperty("bill").Text("number"));
        await AssertBillsAddUpAsync(brand);
    }

    [IntegrationFact]
    public async Task ABrandThatCantChargeGstShowsNone()
    {
        var (brand, honey) = await RegisteredAsync("bill-kinds");
        var ghee = await ItemAsync(brand, "Ghee", 100m, 12m, inside: false);
        var asha = await brand.CreateCustomerAsync("Asha");
        // They're ordered while it still charges GST.
        var inside = await PlaceAsync(brand, asha, [(honey, 1)], fee: 40m);
        var onTop = await PlaceAsync(brand, asha, [(ghee, 1)]);
        await brand.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/gst-settings", new { gstType = "composition", gstNumber = Telangana }, HttpStatusCode.OK);

        var code = (await StatusAsync(brand, inside, "packed")).GetProperty("bill").Text("code");
        var bill = await OpenAsync(code);
        Assert.Equal(("bill_of_supply", 145m, 0, "composition", Telangana),
            (bill.Text("billType"), Money(bill, "total"), bill.GetProperty("taxes").GetArrayLength(), bill.GetProperty("seller").Text("gstType"), bill.GetProperty("seller").Text("gstin")));
        Assert.Equal((145m, 0m, 0m), (Money(await GetAsync(brand, inside), "totalAmount"), Money(await GetAsync(brand, inside), "taxAmount"), Money(await GetAsync(brand, inside), "deliveryTax")));
        // GST was added to this price, and nobody may charge it now.
        Assert.Equal((null, true), Note(await StatusAsync(brand, onTop, "packed")));
        Assert.Equal(("waiting", "charged_gst"), Waiting(await GetAsync(brand, onTop)));

        await brand.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/gst-settings", new { gstType = "unregistered" }, HttpStatusCode.OK);
        var later = await PlaceAsync(brand, asha, [(honey, 1), (ghee, 2)]);
        bill = await OpenAsync((await StatusAsync(brand, later, "packed")).GetProperty("bill").Text("code"));
        Assert.Equal(("receipt", 305m, 0, JsonValueKind.Null, "unregistered"),
            (bill.Text("billType"), Money(bill, "total"), bill.GetProperty("taxes").GetArrayLength(), bill.GetProperty("seller").GetProperty("gstin").ValueKind, bill.GetProperty("seller").Text("gstType")));
        await AssertBillsAddUpAsync(brand);
    }

    [IntegrationFact]
    public async Task ManyPackedAtOnceGetEveryNumberOnce()
    {
        var (brand, honey) = await RegisteredAsync("bill-many");
        var asha = await brand.CreateCustomerAsync("Asha");
        var orders = new List<Guid>();
        for (var i = 0; i < 12; i++)
        {
            orders.Add(await PlaceAsync(brand, asha, [(honey, i + 1)], fee: i));
        }

        // Each is pressed twice at the same moment, by two people.
        var presses = await Task.WhenAll(orders.Concat(orders).Select(id => brand.Client.PostAsJsonAsync($"{Orders}/{id}/status", new { status = "packed" })));
        Assert.Equal(12, presses.Count(p => p.StatusCode == HttpStatusCode.OK));
        Assert.Equal(Enumerable.Range(1, 12), await NumbersAsync(brand));
        Assert.Equal(12, await IntegrationDatabase.ScalarAsync<int>(
            "select count(distinct sales_order_id)::int from public.invoices where organization_id = @id and status = 'issued'", brand.OrganizationId));

        var printed = await PrintAsync(brand.Client, [.. orders]);
        Assert.Equal(orders, printed.EnumerateArray().Select(p => p.GetProperty("orderId").GetGuid()));
        await AssertBillsAddUpAsync(brand);
    }

    [IntegrationFact]
    public async Task ShopsSubscriptionsAndCountersKeepTheirOwn()
    {
        var (brand, honey) = await RegisteredAsync("bill-others");
        var asha = await brand.CreateCustomerAsync("Asha");
        var order = await PlaceAsync(brand, asha, [(honey, 1)]);
        await ChannelAsync(order, "shopify");
        Assert.Equal(JsonValueKind.Null, (await StatusAsync(brand, order, "packed")).GetProperty("bill").ValueKind);
        var state = (await GetAsync(brand, order)).GetProperty("bill");
        Assert.Equal(("shop", false), (state.Text("when"), state.GetProperty("canMake").GetBoolean()));
        var refused = await brand.Client.PostExpectingAsync($"{Orders}/{order}/bill", new { }, HttpStatusCode.Conflict);
        Assert.Equal("no_bill", refused.Text("code"));
        await brand.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/gst-settings", new { gstType = "registered", gstNumber = Telangana, billShopOrders = true }, HttpStatusCode.OK);
        Assert.Equal("ready", (await GetAsync(brand, order)).GetProperty("bill").Text("when"));
        await brand.Client.PostExpectingAsync($"{Orders}/{order}/bill", new { }, HttpStatusCode.OK);

        var box = await PlaceAsync(brand, asha, [(honey, 1)]);
        await ChannelAsync(box, "subscription");
        await StatusAsync(brand, box, "packed");
        Assert.Equal("subscription", (await GetAsync(brand, box)).GetProperty("bill").Text("when"));

        var sale = await PlaceAsync(brand, asha, [(honey, 1)]);
        await ChannelAsync(sale, "pos");
        await StatusAsync(brand, sale, "packed");
        Assert.Equal("none", (await GetAsync(brand, sale)).GetProperty("bill").Text("when"));
        Assert.Equal(1, await CountAsync(brand));
    }

    [IntegrationFact]
    public async Task OnlyTheBrandsOwnPeopleSeeItsBills()
    {
        var (brand, honey) = await RegisteredAsync("bill-who");
        var (other, _) = await RegisteredAsync("bill-other");
        var asha = await brand.CreateCustomerAsync("Asha");
        var order = await PlaceAsync(brand, asha, [(honey, 1)]);

        await other.Client.PostExpectingAsync($"{Orders}/{order}/bill", new { }, HttpStatusCode.NotFound);
        Assert.Empty((await PrintAsync(other.Client, order)).EnumerateArray());
        await brand.Client.PostExpectingAsync($"{Orders}/{order}/bill", new { }, HttpStatusCode.Conflict);
        var number = (await StatusAsync(brand, order, "packed")).GetProperty("bill").Text("number");
        Assert.Empty((await PrintAsync(other.Client, order)).EnumerateArray());
        await other.Client.PostExpectingAsync($"{Orders}/{order}/bill/replace", new { reason = "Mine now", number }, HttpStatusCode.NotFound);

        using var looks = await factory.MemberAsync(brand, "orders", "view");
        Assert.Equal(number, (await PrintAsync(looks, order))[0].GetProperty("bill").Text("billNumber"));
        var state = (await looks.GetExpectingOkAsync($"{Orders}/{order}")).GetProperty("bill");
        Assert.Equal((false, false), (state.GetProperty("canMake").GetBoolean(), state.GetProperty("canReplace").GetBoolean()));
        await looks.SendExpectingAsync(HttpMethod.Post, $"{Orders}/{order}/bill", new { }, HttpStatusCode.Forbidden);
        using var drives = await factory.MemberAsync(brand, "deliveries", "edit");
        await drives.SendExpectingAsync(HttpMethod.Get, $"{Orders}/bills?ids={order}", null, HttpStatusCode.Forbidden);
        using var nobody = factory.CreateClient();
        await nobody.SendExpectingAsync(HttpMethod.Get, $"{Orders}/bills?ids={order}", null, HttpStatusCode.Unauthorized);

        foreach (var ids in new[] { "", "abc", string.Join(',', Enumerable.Range(0, 201).Select(_ => Guid.NewGuid())) })
        {
            await brand.Client.SendExpectingAsync(HttpMethod.Get, $"{Orders}/bills?ids={ids}", null, HttpStatusCode.BadRequest);
        }

        var unbilled = await PlaceAsync(brand, asha, [(honey, 1)]);
        Assert.Equal(JsonValueKind.Null, (await PrintAsync(brand.Client, unbilled))[0].GetProperty("bill").ValueKind);
        // An order that was delivered without one can only get it from whoever may change bills.
        await StatusAsync(brand, unbilled, "packed");
        await IntegrationDatabase.ExecuteAsync("select private.cancel_order_bill(@org, @id, 'Test')", ("org", brand.OrganizationId), ("id", unbilled));
        await IntegrationDatabase.ExecuteAsync("update public.sales_orders set status = 'delivered' where id = @id", ("id", unbilled));
        using var packer = await factory.MemberAsync(brand, "orders", "edit");
        await packer.SendExpectingAsync(HttpMethod.Post, $"{Orders}/{unbilled}/bill", new { }, HttpStatusCode.Forbidden);
        Assert.False((await packer.GetExpectingOkAsync($"{Orders}/{unbilled}")).GetProperty("bill").GetProperty("canMake").GetBoolean());
        await brand.Client.PostExpectingAsync($"{Orders}/{unbilled}/bill", new { }, HttpStatusCode.OK);
    }

    [IntegrationFact]
    public async Task ABigBillSaysWhoItIsFor()
    {
        var (brand, honey) = await RegisteredAsync("bill-big");
        var asha = await brand.CreateCustomerAsync("Asha");
        var order = await PlaceAsync(brand, asha, [(honey, 477)]);
        var bill = await OpenAsync((await StatusAsync(brand, order, "packed")).GetProperty("bill").Text("code"));
        Assert.Equal((50_085m, "Asha", "7 Lake View", JsonValueKind.Null),
            (Money(bill, "total"), bill.GetProperty("buyer").Text("name"), bill.GetProperty("buyer").Text("line1"), bill.GetProperty("buyer").GetProperty("gstin").ValueKind));
    }

    [IntegrationFact]
    public async Task ADriverWhoSetsOffMakesTheMissingBill()
    {
        var (brand, honey) = await RegisteredAsync("bill-driver");
        var asha = await brand.CreateCustomerAsync("Asha");
        var order = await PlaceAsync(brand, asha, [(honey, 1)]);
        await StatusAsync(brand, order, "packed");
        await IntegrationDatabase.ExecuteAsync("select private.cancel_order_bill(@org, @id, 'Test')", ("org", brand.OrganizationId), ("id", order));
        await brand.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{order}/start", new { }, HttpStatusCode.NoContent);
        Assert.EndsWith("-00002", (await GetAsync(brand, order)).GetProperty("bill").GetProperty("bill").Text("number"), StringComparison.Ordinal);
    }

    // The brand -------------------------------------------------------------------------------

    private async Task<(TestFarm Brand, Guid Honey)> RegisteredAsync(string label)
    {
        var brand = await factory.CreateBrandAsync(label);
        await RegisterAsync(brand, usualRate: null);
        return (brand, await ItemAsync(brand, "Forest honey", 105m, 5m));
    }

    private static Task<JsonElement> RegisterAsync(TestFarm brand, decimal? usualRate) => brand.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/gst-settings", new
    {
        gstType = "registered",
        gstNumber = Telangana,
        legalName = "Deccan Foods Private Limited",
        usualTaxRatePercent = usualRate,
        address = new { line1 = "4 Market Road", line2 = "", city = "Hyderabad", state = "Telangana", postalCode = "500089" },
    }, HttpStatusCode.OK);

    /// <param name="rate">Null when nobody has given it one.</param>
    private static async Task<Guid> ItemAsync(TestFarm brand, string name, decimal price, decimal? rate, bool inside = true)
    {
        var id = await SizeAsync(brand, name, null);
        await IntegrationDatabase.ExecuteAsync("""
            update public.product_groups set tax_rate_percent = @rate::numeric, hsn_sac_code = '0409' where id = (select group_id from public.products where id = @id);
            update public.products set unit_price = @price, price_includes_tax = @inside, counts_stock = false where id = @id;
            """, ("id", id), ("price", price), ("rate", rate), ("inside", inside));
        return id;
    }

    // Its orders ------------------------------------------------------------------------------

    private static object Order(
        Guid customerId, (Guid Product, int Quantity)[] lines, decimal fee = 0m, bool paid = false, string? state = "Telangana", string pin = "500089",
        string city = "Hyderabad", string country = "IN", string? business = null, string? gstNumber = null) => new
    {
        customerId,
        status = "confirmed",
        targetDeliveryDate = Today.AddDays(1),
        deliveryRecipientName = "Asha",
        deliveryAddressLine1 = "7 Lake View",
        deliveryCity = city,
        deliveryStateProvince = state,
        deliveryPostalCode = pin,
        deliveryCountry = country,
        deliveryFee = fee,
        paymentMethod = paid ? "by_hand" : "later",
        paidBy = paid ? "cash" : null,
        businessName = business,
        businessGstNumber = gstNumber,
        lines = lines.Select(l => new { productId = l.Product, quantityOrdered = l.Quantity }),
    };

    private static async Task<Guid> PlaceAsync(
        TestFarm brand, Guid customerId, (Guid Product, int Quantity)[] lines, decimal fee = 0m, bool paid = false, string? state = "Telangana",
        string pin = "500089", string city = "Hyderabad", string country = "IN") =>
        (await brand.Client.PostExpectingAsync(Orders, Order(customerId, lines, fee, paid, state, pin, city, country), HttpStatusCode.Created)).Id();

    private static Task<JsonElement> GetAsync(TestFarm brand, Guid id) => brand.Client.GetExpectingOkAsync($"{Orders}/{id}");

    private static Task<JsonElement> PatchAsync(TestFarm brand, Guid id, object body) =>
        brand.Client.SendExpectingAsync(HttpMethod.Patch, $"{Orders}/{id}", body, HttpStatusCode.OK);

    private static Task<JsonElement> BackAsync(TestFarm brand, Guid id, string status) =>
        brand.Client.PostExpectingAsync($"{Orders}/{id}/back", new { status }, HttpStatusCode.OK);

    private static Task<JsonElement> ChangeAsync(TestFarm brand, JsonElement order, int quantity, HttpStatusCode expected = HttpStatusCode.OK) =>
        brand.Client.SendExpectingAsync(HttpMethod.Patch, $"{Orders}/{order.Id()}/items", new
        {
            lines = new[] { new { lineId = order.GetProperty("lines")[0].Id(), quantity } },
            version = order.GetProperty("itemsChange").Text("version"),
        }, expected);

    private static async Task RefundAsync(TestFarm brand, Guid id, int quantity, decimal? amount = null)
    {
        var lines = new[] { new { lineId = (await GetAsync(brand, id)).GetProperty("lines")[0].Id(), quantity } };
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

    private static Task ChannelAsync(Guid orderId, string channel) =>
        IntegrationDatabase.ExecuteAsync("update public.sales_orders set channel = @channel where id = @id", ("channel", channel), ("id", orderId));

    /// <summary>As if its bill was made last month. Nobody can change a bill, so this goes around what stops them.</summary>
    private static Task LastMonthAsync(Guid orderId) => IntegrationDatabase.ExecuteAsync("""
        set session_replication_role = replica;
        update public.invoices set invoice_date = date_trunc('month', invoice_date)::date - 1, due_date = invoice_date where sales_order_id = @id;
        set session_replication_role = origin;
        """, ("id", orderId));

    // Their bills -----------------------------------------------------------------------------

    private async Task<JsonElement> OpenAsync(string code)
    {
        using var anyone = factory.CreateClient();
        return await anyone.GetExpectingOkAsync($"/api/v1/bills/{code}");
    }

    private static Task<JsonElement> PrintAsync(HttpClient client, params Guid[] orders) => client.GetExpectingOkAsync($"{Orders}/bills?ids={string.Join(',', orders)}");

    private static string Problems(JsonElement of) => string.Join(' ', of.GetProperty("problems").EnumerateArray().Select(p => p.Text("code")));

    private static (string When, string Problems) Waiting(JsonElement order) => (order.GetProperty("bill").Text("when"), Problems(order.GetProperty("bill")));

    private static (string? Number, bool IsWaiting) Note(JsonElement moved) =>
        (moved.GetProperty("bill").GetProperty("number").GetString(), moved.GetProperty("bill").GetProperty("isWaiting").GetBoolean());

    private static (decimal Rate, decimal Taxable, decimal Cgst, decimal Sgst, decimal Igst) Tax(JsonElement tax) =>
        (Money(tax, "taxRatePercent"), Money(tax, "taxable"), Money(tax, "cgst"), Money(tax, "sgst"), Money(tax, "igst"));

    private static Task<int> CountAsync(TestFarm brand) =>
        IntegrationDatabase.ScalarAsync<int>("select count(*)::int from public.invoices where organization_id = @id", brand.OrganizationId);

    private static async Task<IEnumerable<int>> NumbersAsync(TestFarm brand) => (await IntegrationDatabase.ScalarAsync<int[]>("""
        select array_agg(right(invoice_number, 5)::int order by invoice_number) from public.invoices where organization_id = @id
        """, brand.OrganizationId)).AsEnumerable();

    /// <summary>
    /// Every bill's lines, GST and total agree, and so do its number and the run it's from. So do its credit notes, and what
    /// they leave is what the order is worth, GST too. The list and the month's file say the same.
    /// </summary>
    private static async Task AssertBillsAddUpAsync(TestFarm brand)
    {
        Assert.Equal("", await IntegrationDatabase.ScalarAsync<string>("""
            select coalesce(string_agg(i.invoice_number || ': ' || w.wrong, '; '), '')
            from public.invoices i
            left join lateral (select coalesce(sum(line_total), 0) as lines, coalesce(sum(discount_amount), 0) as off,
                                      count(*) filter (where line_kind = 'product' and sales_order_line_id is null) as loose
                               from public.invoice_lines where invoice_id = i.id) l on true
            left join lateral (select count(*) as rates, coalesce(sum(taxable_amount + cgst_amount + sgst_amount + igst_amount), 0) as all_of_it,
                                      coalesce(sum(cgst_amount + sgst_amount + igst_amount), 0) as tax
                               from public.invoice_taxes where invoice_id = i.id) t on true
            cross join lateral (select concat_ws(', ',
                case when l.lines <> i.total_amount then format('lines %s, total %s', l.lines, i.total_amount) end,
                case when l.off <> i.discount_amount then format('off %s, lines %s', i.discount_amount, l.off) end,
                case when t.tax <> i.tax_amount then format('tax %s, rates %s', i.tax_amount, t.tax) end,
                case when t.rates > 0 and t.all_of_it <> i.total_amount then format('rates %s, total %s', t.all_of_it, i.total_amount) end,
                case when i.subtotal_amount - i.discount_amount + i.tax_amount <> i.total_amount then 'sums' end,
                case when i.amount_paid <> 0 then 'paid on the bill' end) as wrong) w
            where i.organization_id = @id and w.wrong <> ''
            """, brand.OrganizationId));
        Assert.Equal("", await IntegrationDatabase.ScalarAsync<string>("""
            select coalesce(string_agg(n.credit_note_number || ': ' || w.wrong, '; '), '')
            from public.credit_notes n
            left join lateral (select coalesce(sum(line_total), 0) as lines from public.credit_note_lines where credit_note_id = n.id) l on true
            left join lateral (select count(*) as rates, coalesce(sum(taxable_amount + cgst_amount + sgst_amount + igst_amount), 0) as all_of_it,
                                      coalesce(sum(cgst_amount + sgst_amount + igst_amount), 0) as tax
                               from public.credit_note_taxes where credit_note_id = n.id) t on true
            cross join lateral (select concat_ws(', ',
                case when l.lines - n.rounded_off <> n.total_amount then format('lines %s, total %s', l.lines, n.total_amount) end,
                case when t.tax <> n.tax_amount then format('tax %s, rates %s', n.tax_amount, t.tax) end,
                case when t.rates > 0 and t.all_of_it - n.rounded_off <> n.total_amount then format('rates %s, total %s', t.all_of_it, n.total_amount) end,
                case when n.subtotal_amount + n.tax_amount - n.rounded_off <> n.total_amount then 'sums' end,
                case when n.status = 'draft' then 'never given' end) as wrong) w
            where n.organization_id = @id and w.wrong <> ''
            """, brand.OrganizationId));
        Assert.Equal("", await IntegrationDatabase.ScalarAsync<string>("""
            select coalesce(string_agg(o.order_number || ': ' || w.wrong, '; '), '')
            from public.sales_orders o
            join public.invoices i on i.sales_order_id = o.id and i.status <> 'void'
            left join lateral (select coalesce(sum(n.total_amount), 0) as off, coalesce(sum(n.tax_amount), 0) as tax, bool_and(n.lowers_gst) as lowers
                               from public.credit_notes n where n.invoice_id = i.id and n.status = 'issued') c on true
            cross join lateral (select concat_ws(', ',
                case when c.off <> i.amount_credited then format('notes %s, bill says %s', c.off, i.amount_credited) end,
                case when c.off > i.total_amount then 'took off too much' end,
                case when c.tax > i.tax_amount then 'took off too much GST' end,
                case when i.is_credited and c.lowers and c.tax <> i.tax_amount then format('GST %s of %s', c.tax, i.tax_amount) end,
                case when not i.is_credited and i.total_amount - c.off
                          <> case when o.status = 'cancelled' then 0 else o.total_amount - o.reduced_amount end
                     then format('bill less notes %s, order %s', i.total_amount - c.off, o.total_amount - o.reduced_amount) end) as wrong) w
            where o.organization_id = @id and w.wrong <> ''
            """, brand.OrganizationId));
        Assert.Equal(Enumerable.Range(1, await CountAsync(brand)), await NumbersAsync(brand));
        var notes = await IntegrationDatabase.ScalarAsync<int[]>("""
            select coalesce(array_agg(right(credit_note_number, 5)::int order by credit_note_number), '{}') from public.credit_notes where organization_id = @id
            """, brand.OrganizationId);
        Assert.Equal(Enumerable.Range(1, notes.Length), notes);
        await AssertWaitingIsRightAsync(brand);
        await AssertMonthAddsUpAsync(brand, ThisMonth);
    }

    private static decimal Money(JsonElement element, string property) => element.GetProperty(property).GetDecimal();
}
