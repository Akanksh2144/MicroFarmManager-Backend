using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;
using static MicroFarmManager.IntegrationTests.Infrastructure.PosDesks;

namespace MicroFarmManager.IntegrationTests;

/// <summary>Something comes back to the counter: money goes back once, with a manager's yes, and the drawer, the shelf and the bill agree.</summary>
[Collection(ApiCollection.Name)]
public sealed class PosReturnTests(ApiFactory factory)
{
    private const string Returns = $"{Pos}/returns";
    private const string Days = "/api/v1/pos-days";

    [IntegrationFact]
    public async Task ASellerGivesMoneyBackOnceAManagerSaysYes()
    {
        var desk = await factory.DeskAsync("back-full");
        var honey = await desk.Brand.ItemAsync("Forest honey", 450m, taxRate: 5m, hsn: "0409");
        await ReceiveAsync(desk.Brand, honey, 10);
        var sold = await desk.SellAsync(desk.Sale(desk.NextBill, 960m, [Line(honey, 2), new { name = "Gift box", unitPrice = 60, quantity = 1 }],
            ("customer", new { phone = "98480 12345", name = "Meera Nair" }),
            ("payments", new[] { new { method = "cash", amount = 460 }, new { method = "upi", amount = 500 } })));
        var number = sold.Text("billNumber");

        // The last digits are enough, however much of it they type. Who bought it isn't told.
        foreach (var typed in new[] { "1", "00001", number.ToLowerInvariant(), $" {number} ", number[^10..] })
        {
            var found = Assert.Single((await FindAsync(desk, typed)).EnumerateArray());
            Assert.Equal((number, 960m, 2, "none", "Counter 1"), (found.Text("billNumber"), Money(found, "total"), found.GetProperty("itemCount").GetInt32(),
                found.Text("returned"), found.Text("counter")));
        }

        Assert.DoesNotContain("Meera", (await FindAsync(desk, null)).ToString(), StringComparison.Ordinal);
        foreach (var typed in new[] { "2", "99999", "123456", "honey", "0" })
        {
            Assert.Equal(0, (await FindAsync(desk, typed)).GetArrayLength());
        }

        var bill = await BillAsync(desk, sold.Id());
        Assert.DoesNotContain("Meera", bill.ToString(), StringComparison.Ordinal);
        Assert.Equal((960m, 0m, "Asha", true), (Money(bill, "most"), Money(bill, "givenBack"), bill.Text("soldBy"), IsNull(bill, "locked")));
        Assert.Equal(["upi 500.00", "cash 460.00"], bill.GetProperty("paid").EnumerateArray().Select(p => $"{p.Text("method")} {p.Text("amount")}"));
        var (jar, box) = (bill.GetProperty("lines")[0], bill.GetProperty("lines")[1]);
        Assert.Equal([450m, 900m], jar.GetProperty("amounts").EnumerateArray().Select(a => a.GetDecimal()));
        Assert.Equal((true, false, false), (jar.GetProperty("isCounted").GetBoolean(), box.GetProperty("isCounted").GetBoolean(), jar.GetProperty("isPastBestBefore").GetBoolean()));

        var back = Return(desk, bill, 450m, [new { lineId = jar.Id(), quantity = 1, canSellAgain = true }]);
        var problem = await RefusedAsync(desk, back, HttpStatusCode.Forbidden, "approval_needed");
        Assert.Equal(450m, Money(problem, "amount"));
        // A yes to less, to a discount, or from a seller isn't a yes to this.
        await ApproveAsync(desk, back["id"]!, 449.99m);
        await desk.Device.PostExpectingAsync($"{Pos}/approvals",
            new { saleId = back["id"], staffId = desk.ManagerId, pin = PosDesk.ManagerPin, discount = 900 }, HttpStatusCode.OK);
        var seller = await desk.Device.PostExpectingAsync($"{Pos}/approvals",
            new { saleId = back["id"], staffId = desk.SellerId, pin = PosDesk.SellerPin, @return = 450 }, HttpStatusCode.Forbidden);
        Assert.Equal("not_manager", seller.Text("code"));
        await RefusedAsync(desk, back, HttpStatusCode.Forbidden, "approval_needed");
        Assert.Equal(("Ravi", 450m), await ApproveAsync(desk, back["id"]!, 450m));
        await AssertNumbersAsync(desk.Brand, honey, 8, 0, 8);

        var made = await ReturnAsync(desk, back);
        Assert.Equal((number, 450m, "cash", "Asha", "Ravi"),
            (made.Text("billNumber"), Money(made, "amount"), made.Text("method"), made.Text("by"), made.Text("approvedBy")));
        Assert.Equal(("Meera Nair", 450m), (made.GetProperty("customer").Text("name"), Money(made.GetProperty("creditNote"), "total")));
        await AssertNumbersAsync(desk.Brand, honey, 9, 0, 9);

        // The answer was lost, so the device sends it again.
        Assert.Equal(made.ToString(), (await ReturnAsync(desk, back)).ToString());
        Assert.Equal((1L, 1L), (await CountAsync(desk, "order_refunds"), await CountAsync(desk, "credit_notes")));

        // The owner sees who did it.
        var order = await desk.Brand.Client.GetExpectingOkAsync($"/api/v1/orders/{sold.Id()}");
        var refund = Assert.Single((await desk.Brand.Client.GetExpectingOkAsync($"/api/v1/orders/{sold.Id()}/payments")).GetProperty("refunds").EnumerateArray());
        Assert.Equal(("Asha", "Counter 1", "Ravi", made.GetProperty("creditNote").Text("number")),
            (refund.Text("by"), refund.Text("counter"), refund.Text("approvedBy"), refund.Text("creditNote")));
        Assert.Equal(["Asha", "Asha"], order.GetProperty("history").EnumerateArray().Where(e => e.Text("kind") is "refunded" or "returned").Select(e => e.Text("by")));

        // What the seller had on the screen is old by now.
        await RefusedAsync(desk, Return(desk, bill, 450m, [new { lineId = jar.Id(), quantity = 1 }]), HttpStatusCode.Conflict, "return_changed");
        Assert.Equal("some", (await FindAsync(desk, null))[0].Text("returned"));

        // A manager needs nobody else. A one-off item is never on a shelf, whatever the device says.
        bill = await BillAsync(desk, sold.Id());
        Assert.Equal((510m, 450m, 1), (Money(bill, "most"), Money(bill, "givenBack"), bill.GetProperty("lines")[0].GetProperty("left").GetInt32()));
        await RefusedAsync(desk, Return(desk, bill, 509m, All(bill)), HttpStatusCode.Conflict, "return_changed");
        var ravi = await ManagerAsync(desk);
        made = await ReturnAsync(ravi, Return(ravi, bill, 510m, All(bill, canSellAgain: true), "upi"));
        Assert.Equal(("Ravi", true, 510m), (made.Text("by"), IsNull(made, "approvedBy"), Money(made.GetProperty("creditNote"), "total")));
        await AssertNumbersAsync(desk.Brand, honey, 10, 0, 10);
        bill = await BillAsync(ravi, sold.Id());
        Assert.Equal((0m, 0), (Money(bill, "most"), bill.GetProperty("lines")[0].GetProperty("amounts").GetArrayLength()));
        Assert.Equal("all", (await FindAsync(ravi, null))[0].Text("returned"));
    }

    [IntegrationFact]
    public async Task TheOwnerCanLetSellersDoItAlone()
    {
        var desk = await factory.DeskAsync("back-alone");
        var honey = await desk.Brand.ItemAsync("Forest honey", 450m, taxRate: 5m, hsn: "0409");
        var sold = await desk.SellAsync(desk.Sale(desk.NextBill, 900m, [Line(honey, 2)], ("payments", new[] { new { method = "cash", amount = 900 } })));
        Assert.True((await desk.Brand.Client.GetExpectingOkAsync(Settings)).GetProperty("returnsNeedManager").GetBoolean());
        var bill = await BillAsync(desk, sold.Id());
        Assert.True(bill.GetProperty("needsManager").GetBoolean());
        var back = Return(desk, bill, 450m, [new { lineId = bill.GetProperty("lines")[0].Id(), quantity = 1 }]);
        await RefusedAsync(desk, back, HttpStatusCode.Forbidden, "approval_needed");

        // Changing something else, as a page from before this does, leaves it as it was.
        async Task<bool> SaveAsync(object rules) =>
            (await desk.Brand.Client.SendExpectingAsync(HttpMethod.Put, Settings, rules, HttpStatusCode.OK)).GetProperty("returnsNeedManager").GetBoolean();
        Assert.False(await SaveAsync(new { sellerDiscountPercent = 10, lockAfterMinutes = 5, returnsNeedManager = false }));
        Assert.False(await SaveAsync(new { sellerDiscountPercent = 12, lockAfterMinutes = 5 }));

        // The same return goes through now, and says who did it and that nobody else agreed.
        Assert.False((await BillAsync(desk, sold.Id())).GetProperty("needsManager").GetBoolean());
        var made = await ReturnAsync(desk, back);
        Assert.Equal(("Asha", true, 450m), (made.Text("by"), IsNull(made, "approvedBy"), Money(made, "amount")));

        // Back on, the next one needs a manager again, whatever the device had been told.
        bill = await BillAsync(desk, sold.Id());
        Assert.True(await SaveAsync(new { sellerDiscountPercent = 12, lockAfterMinutes = 5, returnsNeedManager = true }));
        await RefusedAsync(desk, Return(desk, bill, 450m, All(bill)), HttpStatusCode.Forbidden, "approval_needed");
    }

    [IntegrationFact]
    public async Task BitByBitItComesToExactlyWhatTheyPaid()
    {
        foreach (var (label, gst) in new[] { ("back-gst", "registered"), ("back-none", "unregistered") })
        {
            var desk = await ManagerAsync(await factory.DeskAsync(label, gst));
            // 313.80 for the jars and 33.33 for the rest, less 10: 337.13, and they pay 337.
            var sold = await desk.SellAsync(desk.Sale(desk.NextBill, 337m,
                [new { name = "Jar", unitPrice = 104.60m, quantity = 3 }, new { name = "Soap", unitPrice = 33.33m, quantity = 1 }], ("discount", new { amount = 10 })));
            var given = new List<decimal>();
            while (true)
            {
                var bill = await BillAsync(desk, sold.Id());
                if (bill.GetProperty("lines").EnumerateArray().FirstOrDefault(l => l.GetProperty("left").GetInt32() > 0) is not { ValueKind: JsonValueKind.Object } line)
                {
                    break;
                }

                var isLast = bill.GetProperty("lines").EnumerateArray().Sum(l => l.GetProperty("left").GetInt32()) == 1;
                var amount = isLast ? Money(bill, "most") : Math.Floor(line.GetProperty("amounts")[0].GetDecimal());
                var made = await ReturnAsync(desk, Return(desk, bill, amount, [new { lineId = line.Id(), quantity = 1 }]));
                Assert.Equal(amount, Money(made.GetProperty("creditNote"), "total"));
                given.Add(amount);
            }

            Assert.Equal(4, given.Count);
            Assert.All(given, g => Assert.Equal(Math.Floor(g), g));
            Assert.Equal(337m, given.Sum());
            var left = (await desk.Brand.Client.GetExpectingOkAsync($"/api/v1/orders/{sold.Id()}")).GetProperty("bill").GetProperty("bill");
            Assert.Equal((0m, 0m), (Money(left, "left"), Money(left, "gstLeft")));
        }
    }

    [IntegrationFact]
    public async Task TheDrawerKnowsWhatWasGivenBack()
    {
        var desk = await ManagerAsync(await factory.DeskAsync("back-day"));
        var other = await ManagerAsync(await factory.CounterAsync(desk.Brand, "Counter 2"));
        var next = desk.NextBill;
        async Task<Guid> SellAsync(decimal price)
        {
            var sold = await desk.SellAsync(desk.Sale(next, price * 2, [new { name = "Jar", unitPrice = price, quantity = 2 }]));
            next = sold.Text("nextBillNumber");
            return sold.Id();
        }

        // Before anyone started the day.
        var sale = await SellAsync(100m);
        await GiveAsync(desk, sale, 100m, "cash");
        var day = (await desk.Device.PostExpectingAsync($"{Pos}/days", new { id = Guid.NewGuid(), openingCash = 1000, unlockId = desk.UnlockId }, HttpStatusCode.OK))
            .GetProperty("day").Id();
        await GiveAsync(desk, sale, 100m, "cash");
        sale = await SellAsync(40m);
        await GiveAsync(desk, sale, 40m, "upi");
        // Sold here, given back at the other counter: that's its drawer's money.
        await GiveAsync(other, sale, 40m, "cash");

        var start = (await desk.Device.GetExpectingOkAsync($"{Pos}/start")).GetProperty("day");
        Assert.Equal(["cash 100.00 1 × Jar", "upi 40.00 1 × Jar"],
            start.GetProperty("returns").EnumerateArray().Select(r => $"{r.Text("method")} {r.Text("amount")} {r.GetProperty("items")[0].GetString()}"));
        // 1000 + 80 sold - 100 given back in cash.
        var count = Guid.NewGuid();
        var counted = await CountAsync(count, 980m);
        Assert.Equal((980m, 0m), (Money(counted, "expected"), Money(counted, "difference")));
        Assert.Equal((2, 140m, 100m, 40m, 0m), GivenBack(counted.GetProperty("givenBack")));

        // Somebody brings one back before they've closed, so they count again.
        sale = await SellAsync(25m);
        count = Guid.NewGuid();
        Assert.Equal(0m, Money(await CountAsync(count, 1030m), "difference"));
        var mistake = await GiveAsync(desk, sale, 25m, "cash");
        await ClosesAsync(count, HttpStatusCode.Conflict);
        count = Guid.NewGuid();
        Assert.Equal(25m, Money(await CountAsync(count, 1030m), "difference"));
        // The owner says that one never was. So what should be there changed, and they count again.
        var refund = (await desk.Brand.Client.GetExpectingOkAsync($"/api/v1/orders/{sale}/payments")).GetProperty("refunds")[0];
        Assert.True(refund.GetProperty("canUndo").GetBoolean());
        await desk.Brand.Client.PostExpectingAsync($"/api/v1/orders/{sale}/refunds/{mistake}/take-back",
            new { partId = refund.GetProperty("parts")[0].Id(), whole = true }, HttpStatusCode.OK);
        await ClosesAsync(count, HttpStatusCode.Conflict);
        count = Guid.NewGuid();
        Assert.Equal(0m, Money(await CountAsync(count, 1030m), "difference"));
        await ClosesAsync(count, HttpStatusCode.OK);

        // After it closed, so it's in no day, and the day that's over stays as it was.
        await GiveAsync(desk, sale, 25m, "cash");
        var details = await desk.Brand.Client.GetExpectingOkAsync($"{Days}/{day}");
        Assert.Equal((1030m, 0m), (Money(details.GetProperty("day"), "expected"), Money(details.GetProperty("day"), "difference")));
        Assert.Equal((1, 100m, 100m, 0m, 0m), GivenBack(details.GetProperty("givenBackBefore")));
        Assert.Equal(["Ravi 100.00", "Ravi 40.00"], details.GetProperty("returns").EnumerateArray().Select(r => $"{r.Text("by")} {r.Text("amount")}"));
        var row = (await desk.Brand.Client.GetExpectingOkAsync(Days)).GetProperty("items")[0];
        Assert.Equal((1030m, 0m), (Money(row, "expected"), Money(row, "difference")));

        Task<JsonElement> CountAsync(Guid id, decimal cash) =>
            desk.Device.PostExpectingAsync($"{Pos}/days/{day}/count", new { id, counted = cash, unlockId = desk.UnlockId }, HttpStatusCode.OK);

        async Task ClosesAsync(Guid countId, HttpStatusCode expected)
        {
            var answer = await desk.Device.PostExpectingAsync($"{Pos}/days/{day}/close", new { countId, left = 1000, unlockId = desk.UnlockId }, expected);
            if (expected == HttpStatusCode.Conflict)
            {
                Assert.Equal("count_again", answer.Text("code"));
            }
        }
    }

    [IntegrationFact]
    public async Task TogetherOrTwiceItIsGivenBackOnce()
    {
        var desk = await ManagerAsync(await factory.DeskAsync("back-race"));
        var sold = await desk.SellAsync(desk.Sale(desk.NextBill, 200m, [new { name = "Jar", unitPrice = 100, quantity = 2 }]));
        var bill = await BillAsync(desk, sold.Id());
        var same = Return(desk, bill, 100m, [new { lineId = bill.GetProperty("lines")[0].Id(), quantity = 1 }]);
        var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => ReturnAsync(desk, same)));
        Assert.All(answers, a => Assert.Equal(answers[0].Id(), a.Id()));
        Assert.Equal((1L, 1L), (await CountAsync(desk, "order_refunds"), await CountAsync(desk, "credit_notes")));

        bill = await BillAsync(desk, sold.Id());
        var others = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            using var response = await desk.Device.PostAsJsonAsync(Returns, Return(desk, bill, 100m, All(bill)));
            return response.StatusCode;
        }));
        Assert.Equal((1, 3), (others.Count(s => s == HttpStatusCode.OK), others.Count(s => s == HttpStatusCode.Conflict)));
        Assert.Equal((2L, 2L), (await CountAsync(desk, "order_refunds"), await CountAsync(desk, "credit_notes")));

        // Its id can't be used for another sale.
        sold = await desk.SellAsync(desk.Sale(sold.Text("nextBillNumber"), 50m, [new { name = "Jar", unitPrice = 50, quantity = 1 }]));
        var again = Return(desk, await BillAsync(desk, sold.Id()), 50m, All(await BillAsync(desk, sold.Id())));
        again["id"] = same["id"];
        await RefusedAsync(desk, again, HttpStatusCode.Conflict, "return_id");
    }

    [IntegrationFact]
    public async Task OnlyWhatMayComeBackDoes()
    {
        var desk = await factory.DeskAsync("back-rules");
        var honey = await desk.Brand.ItemAsync("Forest honey", 450m);
        await ReceiveAsync(desk.Brand, honey, 2, Today.AddDays(1));
        var sold = await desk.SellAsync(desk.Sale(desk.NextBill, 450m, [Line(honey)]));
        var bill = await BillAsync(desk, sold.Id());
        var ravi = await ManagerAsync(desk);

        // Asha's PIN is over now that Ravi entered his.
        await RefusedAsync(desk, Return(desk, bill, 450m, All(bill)), HttpStatusCode.Forbidden, "locked");
        foreach (var path in new[] { "/bills?unlockId=" + desk.UnlockId, $"/bills/{sold.Id()}?unlockId={Guid.NewGuid()}" })
        {
            Assert.Equal("locked", (await ExpectAsync(desk.Device, $"{Returns}{path}", HttpStatusCode.Forbidden)).Text("code"));
        }

        // Another brand doesn't find it, by any name.
        var theirs = await ManagerAsync(await factory.DeskAsync("back-other"));
        Assert.Equal(0, (await FindAsync(theirs, sold.Text("billNumber"))).GetArrayLength() + (await FindAsync(theirs, "1")).GetArrayLength());
        await ExpectAsync(theirs.Device, $"{Returns}/bills/{sold.Id()}?unlockId={theirs.UnlockId}", HttpStatusCode.NotFound);
        var stolen = Return(theirs, bill, 450m, All(bill));
        await theirs.Device.PostExpectingAsync(Returns, stolen, HttpStatusCode.NotFound);

        // Nothing chosen, too many, one twice, no reason, a way that isn't one.
        var line = bill.GetProperty("lines")[0].Id();
        foreach (var (key, value) in new (string, object?)[]
        {
            ("lines", Array.Empty<object>()), ("lines", new[] { new { lineId = line, quantity = 0 } }), ("lines", new[] { new { lineId = line, quantity = 2 } }),
            ("lines", new[] { new { lineId = line, quantity = 1 }, new { lineId = line, quantity = 1 } }), ("lines", new[] { new { lineId = Guid.NewGuid(), quantity = 1 } }),
            ("reason", "bored"), ("reason", null), ("method", "cheque"), ("method", null), ("id", Guid.Empty),
        })
        {
            var wrong = Return(ravi, bill, 450m, All(bill));
            wrong[key] = value;
            await ravi.Device.PostExpectingAsync(Returns, wrong, HttpStatusCode.BadRequest);
        }

        // Past its date it can still come back, but not to the shelf.
        await IntegrationDatabase.ExecuteAsync(
            "update public.packaged_stock set best_by_date = @day, pack_date = @day where product_id = @id", ("id", honey), ("day", Today.AddDays(-1)));
        bill = await BillAsync(ravi, sold.Id());
        Assert.True(bill.GetProperty("lines")[0].GetProperty("isPastBestBefore").GetBoolean());
        await ravi.Device.PostExpectingAsync(Returns, Return(ravi, bill, 450m, All(bill, canSellAgain: true)), HttpStatusCode.BadRequest);
        Assert.Equal(0L, await CountAsync(desk, "order_refunds"));
        await ReturnAsync(ravi, Return(ravi, bill, 450m, All(bill)));
        await AssertNumbersAsync(desk.Brand, honey, 1, 0, 0);

        // An order that wasn't sold at a counter is for the panel.
        var customer = await desk.Brand.CreateCustomerAsync("Anand");
        var online = await OrderAsync(desk.Brand, customer, (await desk.Brand.ItemAsync("Ghee", 600m), 1));
        await ExpectAsync(ravi.Device, $"{Returns}/bills/{online.Id()}?unlockId={ravi.UnlockId}", HttpStatusCode.NotFound);
        Assert.Equal(0, (await FindAsync(ravi, online.Text("orderNumber"))).EnumerateArray().Count(s => s.GetProperty("saleId").GetGuid() == online.Id()));
    }

    [IntegrationFact]
    public async Task AFreeItemComesBackForNothing()
    {
        var desk = await factory.DeskAsync("back-free");
        var sold = await desk.SellAsync(desk.Sale(desk.NextBill, 100m,
            [new { name = "Jar", unitPrice = 100, quantity = 1 }, new { name = "Sample", unitPrice = 5, quantity = 1, discount = new { percent = 100 } }]));
        var bill = await BillAsync(desk, sold.Id());
        var back = Return(desk, bill, 0m, [new { lineId = bill.GetProperty("lines")[1].Id(), quantity = 1 }]);
        await ApproveAsync(desk, back["id"]!, 0m);
        var made = await ReturnAsync(desk, back);
        Assert.Equal((0m, true, true), (Money(made, "amount"), IsNull(made, "method"), IsNull(made, "creditNote")));
        Assert.Equal(100m, Money(await BillAsync(desk, sold.Id()), "most"));
    }

    /// <summary>The same device with Ravi's PIN entered.</summary>
    private static async Task<PosDesk> ManagerAsync(PosDesk desk)
    {
        var unlocked = await desk.Device.PostExpectingAsync($"{Pos}/unlock", new { staffId = desk.ManagerId, pin = PosDesk.ManagerPin }, HttpStatusCode.OK);
        return desk with { UnlockId = unlocked.GetProperty("unlockId").GetGuid() };
    }

    private static Task<JsonElement> FindAsync(PosDesk desk, string? number) => desk.Device.GetExpectingOkAsync(
        $"{Returns}/bills?unlockId={desk.UnlockId}{(number is null ? "" : $"&number={Uri.EscapeDataString(number)}")}");

    private static Task<JsonElement> BillAsync(PosDesk desk, Guid saleId) =>
        desk.Device.GetExpectingOkAsync($"{Returns}/bills/{saleId}?unlockId={desk.UnlockId}");

    private static object[] All(JsonElement bill, bool canSellAgain = false) =>
        [.. bill.GetProperty("lines").EnumerateArray().Where(l => l.GetProperty("left").GetInt32() > 0)
            .Select(l => new { lineId = l.Id(), quantity = l.GetProperty("left").GetInt32(), canSellAgain })];

    private static Dictionary<string, object?> Return(PosDesk desk, JsonElement bill, decimal amount, object[] lines, string method = "cash") => new()
    {
        ["id"] = Guid.NewGuid(),
        ["saleId"] = bill.GetProperty("saleId").GetGuid(),
        ["unlockId"] = desk.UnlockId,
        ["version"] = bill.Text("version"),
        ["lines"] = lines,
        ["reason"] = "changed_mind",
        ["method"] = method,
        ["expectedAmount"] = amount,
    };

    private static Task<JsonElement> ReturnAsync(PosDesk desk, object request) => desk.Device.PostExpectingAsync(Returns, request, HttpStatusCode.OK);

    /// <summary>One of the first thing on a sale comes back.</summary>
    private static async Task<Guid> GiveAsync(PosDesk desk, Guid saleId, decimal amount, string method)
    {
        var bill = await BillAsync(desk, saleId);
        return (await ReturnAsync(desk, Return(desk, bill, amount, [new { lineId = bill.GetProperty("lines")[0].Id(), quantity = 1 }], method))).Id();
    }

    private static async Task<JsonElement> RefusedAsync(PosDesk desk, object request, HttpStatusCode status, string code)
    {
        var problem = await desk.Device.PostExpectingAsync(Returns, request, status);
        Assert.Equal(code, problem.Text("code"));
        return problem;
    }

    private static async Task<(string, decimal)> ApproveAsync(PosDesk desk, object returnId, decimal amount)
    {
        var yes = await desk.Device.PostExpectingAsync($"{Pos}/approvals",
            new { saleId = returnId, staffId = desk.ManagerId, pin = PosDesk.ManagerPin, @return = amount }, HttpStatusCode.OK);
        return (yes.Text("approvedBy"), Money(yes, "return"));
    }

    private static async Task<JsonElement> ExpectAsync(HttpClient client, string path, HttpStatusCode expected)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(expected, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.Clone();
    }

    private static (int, decimal, decimal, decimal, decimal) GivenBack(JsonElement g) =>
        (g.GetProperty("count").GetInt32(), Money(g, "total"), Money(g, "cash"), Money(g, "upi"), Money(g, "card"));

    private static bool IsNull(JsonElement element, string property) => element.GetProperty(property).ValueKind == JsonValueKind.Null;

    private static decimal Money(JsonElement element, string property) => element.GetProperty(property).GetDecimal();

    private static Task<long> CountAsync(PosDesk desk, string table) =>
        IntegrationDatabase.ScalarAsync<long>($"select count(*) from public.{table} where organization_id = @id", ("id", desk.Brand.OrganizationId));
}
