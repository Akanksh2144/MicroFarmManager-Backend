using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;
using static MicroFarmManager.IntegrationTests.Infrastructure.PosDesks;

namespace MicroFarmManager.IntegrationTests;

/// <summary>The page of bills: a month of them, the orders that wait for one, and the file for the accountant.</summary>
public sealed partial class OrderBillTests
{
    private const string Bills = "/api/v1/bills";
    private static string ThisMonth => Written(Today);

    [IntegrationFact]
    public async Task AMonthsBillsAndCreditNotesAreListedAndFound()
    {
        var (brand, honey) = await RegisteredAsync("bills-list");
        var empty = await ListAsync(brand.Client);
        Assert.Equal((0, 0, 0, 0, 0, ThisMonth, ThisMonth, ThisMonth, "registered", true),
            (empty.GetProperty("total").GetInt32(), Counts(empty).Bills, Counts(empty).CreditNotes, Counts(empty).Cancelled, Counts(empty).Waiting,
             empty.Text("month"), empty.Text("thisMonth"), empty.Text("firstMonth"), empty.Text("gstType"), empty.GetProperty("canDownload").GetBoolean()));

        var asha = await brand.CreateCustomerAsync("Asha Rao");
        var ravi = await brand.CreateCustomerAsync("Ravi Kumar");
        await IntegrationDatabase.ExecuteAsync("update public.customers set phone = '+919848012345' where id = @id", ("id", ravi));
        var old = await SentAsync(brand, await PlaceAsync(brand, asha, [(honey, 1)]));
        await LastMonthAsync(old);
        var refunded = await SentAsync(brand, await PlaceAsync(brand, asha, [(honey, 2)], paid: true));
        await RefundAsync(brand, refunded, 1);
        var business = (await brand.Client.PostExpectingAsync(
            Orders, Order(ravi, [(honey, 10)], state: "Karnataka", pin: "560038", city: "Bengaluru", business: "Green Bowl LLP", gstNumber: Business), HttpStatusCode.Created)).Id();
        await StatusAsync(brand, business, "packed");
        var gone = await PlaceAsync(brand, ravi, [(honey, 3)]);
        await StatusAsync(brand, gone, "packed");
        await StatusAsync(brand, gone, "cancelled");

        // Newest first. The cancelled one is there with its number, and isn't in what they come to.
        var bills = await ListAsync(brand.Client);
        var rows = Items(bills);
        Assert.Equal(3, bills.GetProperty("total").GetInt32());
        Assert.Equal((3, 1, 1, 0), Counts(bills));
        Assert.Equal((1_260m, 60m, Written(Today.AddMonths(-1))), (Money(bills, "amount"), Money(bills, "gst"), bills.Text("firstMonth")));
        Assert.Equal(["bill 00004", "bill 00003", "bill 00002"], rows.Select(Short));
        Assert.Equal((gone, "Asha", 315m, true), (rows[0].GetProperty("orderId").GetGuid(), rows[0].Text("customerName"), Money(rows[0], "total"), IsCancelled(rows[0])));
        Assert.Equal(("Green Bowl LLP", Business, "Karnataka", 1_050m, 50m, false, JsonValueKind.Null),
            (rows[1].Text("customerName"), rows[1].Text("gstNumber"), rows[1].Text("goingTo"), Money(rows[1], "total"), Money(rows[1], "gst"), IsCancelled(rows[1]), rows[1].GetProperty("counter").ValueKind));
        Assert.Equal((105m, (await GetAsync(brand, refunded)).Text("orderNumber"), JsonValueKind.Null),
            (Money(rows[2], "credited"), rows[2].Text("orderNumber"), rows[2].GetProperty("billNumber").ValueKind));
        Assert.Equal(22, rows[2].Text("code").Length);

        var notes = await ListAsync(brand.Client, "kind=credit_notes");
        var note = Assert.Single(Items(notes));
        Assert.Equal(("credit_note", rows[2].Text("number"), 105m, 5m, 105m, true, 0m),
            (note.Text("kind"), note.Text("billNumber"), Money(note, "total"), Money(note, "gst"), Money(notes, "amount"), note.GetProperty("lowersGst").GetBoolean(), Money(note, "credited")));
        Assert.Equal(["bill 00004"], Items(await ListAsync(brand.Client, "kind=cancelled")).Select(Short));
        var before = await ListAsync(brand.Client, $"month={Written(Today.AddMonths(-1))}");
        Assert.Equal((105m, 1, 0), (Money(before, "amount"), Counts(before).Bills, Counts(before).CreditNotes));
        Assert.Equal(old, Assert.Single(Items(before)).GetProperty("orderId").GetGuid());

        // A search looks in every month, at bills and credit notes.
        async Task<string[]> FindAsync(string q) => [.. Items(await ListAsync(brand.Client, $"q={Uri.EscapeDataString(q)}")).Select(Short)];
        Assert.Equal(["credit_note 00001", "bill 00002", "bill 00001"], await FindAsync("asha rao"));
        Assert.Equal(["credit_note 00001", "bill 00002"], await FindAsync(rows[2].Text("number").ToLowerInvariant()));
        Assert.Equal(["credit_note 00001"], await FindAsync(note.Text("number")));
        Assert.Equal(["bill 00001"], await FindAsync((await GetAsync(brand, old)).Text("orderNumber")));
        Assert.Equal(["bill 00004", "bill 00003"], await FindAsync("ravi"));
        // Ravi is known by that business now, so all of Ravi's are found.
        Assert.Equal(["bill 00004", "bill 00003"], await FindAsync("green bowl"));
        Assert.Equal(["bill 00003"], await FindAsync(Business));
        Assert.Equal(["bill 00004", "bill 00003"], await FindAsync("98480 12345"));
        Assert.Empty(await FindAsync("nobody"));
        Assert.Empty(await FindAsync("100%"));
        Assert.Equal((3, 1, 1, 0), Counts(await ListAsync(brand.Client, "q=nobody")));

        var second = await ListAsync(brand.Client, "limit=1&offset=1");
        Assert.Equal((3, "bill 00003"), (second.GetProperty("total").GetInt32(), Short(Assert.Single(Items(second)))));
        Assert.Equal((3, 0), ((await ListAsync(brand.Client, "offset=90")).GetProperty("total").GetInt32(), Items(await ListAsync(brand.Client, "offset=90")).Count));
        foreach (var wrong in new[] { "month=2027-13", "month=january", "month=", "kind=drafts", "limit=101", "limit=0", "offset=-1", $"q={new string('a', 101)}" })
        {
            await brand.Client.SendExpectingAsync(HttpMethod.Get, $"{Bills}/list?{wrong}", null, HttpStatusCode.BadRequest);
        }

        await AssertBillsAddUpAsync(brand);
    }

    [IntegrationFact]
    public async Task EveryOrderWithoutItsBillSaysWhyAndIsPutRightTogether()
    {
        var brand = await factory.CreateBrandAsync("bills-waiting");
        var honey = await ItemAsync(brand, "Forest honey", 105m, 5m);
        var ghee = await ItemAsync(brand, "Cow ghee", 500m, null);
        var asha = await brand.CreateCustomerAsync("Asha");
        var fine = await PlaceAsync(brand, asha, [(honey, 1)]);
        var unrated = await PlaceAsync(brand, asha, [(ghee, 1), (honey, 1)]);
        var nowhere = await PlaceAsync(brand, asha, [(honey, 1)], state: null, pin: "160055", city: "Mohali");
        var unpacked = await PlaceAsync(brand, asha, [(honey, 1)]);
        foreach (var order in new[] { fine, unrated, nowhere })
        {
            await StatusAsync(brand, order, "packed");
        }

        // What the brand has to fill in is said once, and not on every order.
        var waiting = await WaitingAsync(brand.Client);
        Assert.Equal((3, "gst_type", 3), (waiting.GetProperty("total").GetInt32(), string.Join(' ', Codes(waiting)), Counts(await ListAsync(brand.Client)).Waiting));
        Assert.All(Items(waiting), i => Assert.Equal(("", false, true), (Problems(i), i.GetProperty("isReady").GetBoolean(), i.GetProperty("canMake").GetBoolean())));
        Assert.Equal((0, 0), await MakeAsync(brand.Client, fine, unrated, nowhere));

        // Oldest first, each with what keeps it.
        await RegisterAsync(brand, usualRate: null);
        waiting = await WaitingAsync(brand.Client);
        Assert.Empty(Codes(waiting));
        Assert.Equal([(fine, "", true), (unrated, "tax_rate", false), (nowhere, "state", false)],
            Items(waiting).Select(i => (i.GetProperty("orderId").GetGuid(), Problems(i), i.GetProperty("isReady").GetBoolean())));
        var item = Assert.Single(Items(waiting)[1].GetProperty("problems")[0].GetProperty("items").EnumerateArray());
        Assert.Equal(("Cow ghee", await IntegrationDatabase.ScalarAsync<Guid>("select group_id from public.products where id = @id", ("id", ghee))),
            (item.Text("name"), item.GetProperty("productGroupId").GetGuid()));
        await AssertWaitingIsRightAsync(brand);

        // One that still waits keeps none of the others, and doing it twice changes nothing.
        Assert.Equal((1, 0), await MakeAsync(brand.Client, nowhere, unrated, fine, unpacked, Guid.NewGuid()));
        Assert.Equal((0, 0), await MakeAsync(brand.Client, fine, nowhere, unrated));
        Assert.Equal((2, 1), (Counts(await ListAsync(brand.Client)).Waiting, await CountAsync(brand)));

        // Giving the product its GST is all its orders waited for.
        await IntegrationDatabase.ExecuteAsync(
            "update public.product_groups set tax_rate_percent = 12 where id = (select group_id from public.products where id = @id)", ("id", ghee));
        Assert.Equal((1, 0), await MakeAsync(brand.Client, unrated));
        await brand.Client.PostExpectingAsync($"{Orders}/{nowhere}/bill", new { state = "Punjab" }, HttpStatusCode.OK);
        waiting = await WaitingAsync(brand.Client);
        Assert.Equal((0, 0), (waiting.GetProperty("total").GetInt32(), Items(waiting).Count));

        // Money that came off without a credit note shows up too, with how much.
        await StatusAsync(brand, fine, "out_for_delivery");
        await StatusAsync(brand, unrated, "out_for_delivery");
        await IntegrationDatabase.ExecuteAsync("update public.sales_orders set reduced_amount = 5 where id = @id", ("id", fine));
        await IntegrationDatabase.ExecuteAsync("update public.sales_orders set status = 'cancelled' where id = @id", ("id", unrated));
        waiting = await WaitingAsync(brand.Client);
        Assert.Equal([(5m, true), (605m, true)], Items(waiting).Select(i => (Money(i.GetProperty("tooHigh"), "by"), i.GetProperty("isReady").GetBoolean())));
        Assert.Equal((0, 2), await MakeAsync(brand.Client, fine, unrated));
        Assert.Equal((0, 2), (Counts(await ListAsync(brand.Client)).Waiting, Counts(await ListAsync(brand.Client)).CreditNotes));
        Assert.Equal(3, await CountAsync(brand));

        await brand.Client.SendExpectingAsync(HttpMethod.Post, $"{Bills}/waiting", new { orderIds = Array.Empty<Guid>() }, HttpStatusCode.BadRequest);
        await brand.Client.SendExpectingAsync(
            HttpMethod.Post, $"{Bills}/waiting", new { orderIds = Enumerable.Range(0, 201).Select(_ => Guid.NewGuid()) }, HttpStatusCode.BadRequest);
        await AssertBillsAddUpAsync(brand);
    }

    [IntegrationFact]
    public async Task OnlyOrdersThatShouldHaveABillWait()
    {
        var (brand, honey) = await RegisteredAsync("bills-which");
        var asha = await brand.CreateCustomerAsync("Asha");
        async Task<Guid> PackedAsync(string? channel = null, bool paid = false)
        {
            var order = await PlaceAsync(brand, asha, [(honey, 1)], paid: paid);
            await StatusAsync(brand, order, "packed");
            await IntegrationDatabase.ExecuteAsync("select private.cancel_order_bill(@org, @id, 'Test')", ("org", brand.OrganizationId), ("id", order));
            if (channel is not null)
            {
                await ChannelAsync(order, channel);
            }

            return order;
        }

        foreach (var channel in new[] { "pos", "shopify", "woocommerce", "subscription" })
        {
            await PackedAsync(channel);
        }

        var cancelled = await PackedAsync();
        await StatusAsync(brand, cancelled, "cancelled");
        var back = await PackedAsync();
        await BackAsync(brand, back, "packed");
        var refunded = await PackedAsync(paid: true);
        await StatusAsync(brand, refunded, "out_for_delivery");
        await RefundAsync(brand, refunded, 1);
        var free = await PackedAsync();
        await IntegrationDatabase.ExecuteAsync("update public.sales_orders set total_amount = 0, subtotal_amount = 0, tax_amount = 0 where id = @id", ("id", free));
        var order = await PackedAsync("app");

        Assert.Equal([free, order], Items(await WaitingAsync(brand.Client)).Select(i => i.GetProperty("orderId").GetGuid()));
        await AssertWaitingIsRightAsync(brand);

        // When the brand makes the shop's bills too, those wait as well.
        await brand.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/gst-settings", new { gstType = "registered", gstNumber = Telangana, billShopOrders = true }, HttpStatusCode.OK);
        Assert.Equal(4, (await WaitingAsync(brand.Client)).GetProperty("total").GetInt32());
        await AssertWaitingIsRightAsync(brand);
    }

    [IntegrationFact]
    public async Task TheMonthsFileIsWhatTheBillsSay()
    {
        var desk = await factory.DeskAsync("bills-file");
        var brand = desk.Brand;
        await RegisterAsync(brand, usualRate: null);
        var honey = await ItemAsync(brand, "Forest honey", 105m, 5m);
        var pickle = await ItemAsync(brand, "Ginger pickle", 118m, 12m);
        var dal = await ItemAsync(brand, "Toor dal", 90.45m, 0m);
        await IntegrationDatabase.ExecuteAsync("""
            update public.product_groups set hsn_sac_code = null where id = (select group_id from public.products where id = @pickle);
            update public.product_groups set hsn_sac_code = '0713' where id = (select group_id from public.products where id = @dal);
            """, ("pickle", pickle), ("dal", dal));
        var asha = await brand.CreateCustomerAsync("Asha Rao");
        var ravi = await brand.CreateCustomerAsync("Ravi Kumar");

        // One of each: at home, far away, a big parcel, a business, at the counter, cancelled, and money back on most.
        var home = await SentAsync(brand, await PlaceAsync(brand, asha, [(honey, 2), (pickle, 3), (dal, 1)], fee: 49m, paid: true));
        await RefundAsync(brand, home, 1);
        var far = await SentAsync(brand, await PlaceAsync(brand, ravi, [(pickle, 3), (honey, 1)], fee: 65.5m, paid: true, state: "Maharashtra", pin: "400001", city: "Mumbai"));
        await RefundAsync(brand, far, 1, amount: 33.33m);
        var big = await SentAsync(brand, await PlaceAsync(brand, ravi, [(honey, 980)], paid: true, state: "Maharashtra", pin: "400001", city: "Mumbai"));
        await RefundAsync(brand, big, 7);
        var business = await SentAsync(brand, (await brand.Client.PostExpectingAsync(
            Orders, Order(ravi, [(honey, 10), (dal, 2)], fee: 120m, paid: true, state: "Karnataka", pin: "560038", city: "Bengaluru", business: "Green Bowl LLP", gstNumber: Business),
            HttpStatusCode.Created)).Id());
        await RefundAsync(brand, business, 2);
        var gone = await PlaceAsync(brand, asha, [(honey, 3)]);
        await StatusAsync(brand, gone, "packed");
        await StatusAsync(brand, gone, "cancelled");
        var jar = await brand.ItemAsync("Mango pickle", 99.45m, taxRate: 12m, hsn: "2001");
        await ReceiveAsync(brand, jar, 10);
        await desk.SellAsync(desk.Sale(desk.NextBill, 198m, [Line(jar, 2)]));
        // Last month's bill isn't in it, and this month's credit note on it is.
        var old = await SentAsync(brand, await PlaceAsync(brand, asha, [(honey, 4)], paid: true));
        await LastMonthAsync(old);
        await RefundAsync(brand, old, 1);
        var waits = await PlaceAsync(brand, asha, [(honey, 1)], state: null, pin: "160055", city: "Mohali");
        await StatusAsync(brand, waits, "packed");
        await ChannelAsync(await PlaceAsync(brand, asha, [(honey, 1)]), "shopify");

        var month = await brand.Client.GetExpectingOkAsync($"{Bills}/month/{ThisMonth}");
        Assert.Equal((ThisMonth, false, 5, 1, 5, 0, 1, 1, 0, "SGST", "registered"),
            (month.Text("month"), month.GetProperty("isOver").GetBoolean(), month.GetProperty("bills").GetProperty("count").GetInt32(), month.GetProperty("bills").GetProperty("cancelled").GetInt32(),
             month.GetProperty("creditNotes").GetProperty("count").GetInt32(), month.GetProperty("creditNotes").GetProperty("cancelled").GetInt32(), month.GetProperty("waiting").GetInt32(),
             month.GetProperty("shopOrders").GetInt32(), month.GetProperty("subscriptions").GetInt32(), month.Text("stateTaxName"), month.Text("gstType")));
        Assert.Equal(["Ginger pickle"], month.GetProperty("withoutHsn").EnumerateArray().Select(i => i.Text("name")));
        Assert.Equal([Telangana], month.GetProperty("gstNumbers").EnumerateArray().Select(n => n.GetString()!).Distinct());

        var (file, name) = await FileAsync(brand.Client, ThisMonth);
        Assert.Equal((month.Text("fileName"), true), (name, name.EndsWith($" bills {ThisMonth}.xlsx", StringComparison.Ordinal)));
        Assert.Equal(
            ["Summary", "All bills", "All credit notes", "4 Business bills", "5 Big parcels", "7 Everyone else", "8 No GST", "9B Credit notes", "12 HSN business", "12 HSN ordinary", "13 Numbers used"],
            file.Keys);
        var said = file["Summary"].Where(r => r.Length == 1).Select(r => (string)r[0]!).ToList();
        Assert.Contains("1 order has no bill yet, or a credit note is missing. They aren't in this file.", said);
        Assert.Contains("No HSN code of 4 digits or more: Ginger pickle.", said);
        Assert.Contains("1 order from Shopify or WooCommerce isn't in this file, because that shop makes the bills.", said);

        // Who bought it is only there when it's a business.
        Assert.Contains(file["4 Business bills"], r => r.Length > 1 && Equals(r[1], "Green Bowl LLP") && Equals(r[0], Business));
        Assert.DoesNotContain(file.Values.SelectMany(rows => rows).SelectMany(r => r).OfType<string>(), s => s.Contains("Asha", StringComparison.Ordinal) || s.Contains("Ravi", StringComparison.Ordinal));
        Assert.Contains(file["All bills"], r => r.Length > 3 && Equals(r[3], "Counter 1"));
        await AssertWaitingIsRightAsync(brand);
        await AssertMonthAddsUpAsync(brand, ThisMonth);

        // The month before is over, and has the one bill.
        var last = Written(Today.AddMonths(-1));
        var before = await brand.Client.GetExpectingOkAsync($"{Bills}/month/{last}");
        Assert.Equal((true, 1, 420m, 420m, 20m), (before.GetProperty("isOver").GetBoolean(), before.GetProperty("bills").GetProperty("count").GetInt32(),
            Money(before.GetProperty("bills"), "total"), Money(before, "left"), Money(before.GetProperty("gst"), "total")));
        await AssertMonthAddsUpAsync(brand, last);

        // A month without bills has no file, and one that hasn't begun isn't a month yet.
        Assert.Equal(0, (await brand.Client.GetExpectingOkAsync($"{Bills}/month/2025-01")).GetProperty("bills").GetProperty("count").GetInt32());
        await brand.Client.SendExpectingAsync(HttpMethod.Get, $"{Bills}/month/2025-01/file", null, HttpStatusCode.NotFound);
        foreach (var wrong in new[] { Written(Today.AddMonths(1)), "2027-1", "january", "1999-01" })
        {
            await brand.Client.SendExpectingAsync(HttpMethod.Get, $"{Bills}/month/{wrong}", null, HttpStatusCode.BadRequest);
            await brand.Client.SendExpectingAsync(HttpMethod.Get, $"{Bills}/month/{wrong}/file", null, HttpStatusCode.BadRequest);
        }
    }

    [IntegrationFact]
    public async Task WhoSeesTheBillsAndWhoGetsTheFile()
    {
        var (brand, honey) = await RegisteredAsync("bills-who");
        var (other, _) = await RegisteredAsync("bills-who-else");
        var asha = await brand.CreateCustomerAsync("Asha");
        var order = await PlaceAsync(brand, asha, [(honey, 1)]);
        await StatusAsync(brand, order, "packed");
        var waits = await PlaceAsync(brand, asha, [(honey, 2)]);
        await StatusAsync(brand, waits, "packed");
        await IntegrationDatabase.ExecuteAsync("select private.cancel_order_bill(@org, @id, 'Test')", ("org", brand.OrganizationId), ("id", waits));
        await StatusAsync(brand, waits, "out_for_delivery");
        await IntegrationDatabase.ExecuteAsync("""
            select private.cancel_order_bill(@org, @id, 'Test');
            update public.sales_orders set status = 'delivered' where id = @id;
            """, ("org", brand.OrganizationId), ("id", waits));
        var file = $"{Bills}/month/{ThisMonth}/file";

        using var looks = await factory.MemberAsync(brand, "orders", "view");
        var seen = await ListAsync(looks);
        Assert.Equal((false, 1), (seen.GetProperty("canDownload").GetBoolean(), Counts(seen).Waiting));
        Assert.False(Assert.Single(Items(await WaitingAsync(looks))).GetProperty("canMake").GetBoolean());
        await looks.SendExpectingAsync(HttpMethod.Post, $"{Bills}/waiting", new { orderIds = new[] { waits } }, HttpStatusCode.Forbidden);
        await looks.SendExpectingAsync(HttpMethod.Get, $"{Bills}/month/{ThisMonth}", null, HttpStatusCode.Forbidden);
        await looks.SendExpectingAsync(HttpMethod.Get, file, null, HttpStatusCode.Forbidden);

        // The customer has it already, so someone who only packs can't make its bill.
        using var packs = await factory.MemberAsync(brand, "pack", "edit");
        Assert.False(Assert.Single(Items(await WaitingAsync(packs))).GetProperty("canMake").GetBoolean());
        Assert.Equal((0, 0), await MakeAsync(packs, waits));
        await packs.SendExpectingAsync(HttpMethod.Get, file, null, HttpStatusCode.Forbidden);

        // Someone at one location sees its bills, and not a file with everyone's.
        var place = await IntegrationDatabase.ScalarAsync<Guid>("select facility_id from public.sales_orders where id = @id", ("id", order));
        var elsewhere = await IntegrationDatabase.ScalarAsync<Guid>("""
            insert into public.facilities (organization_id, name, code, country, timezone)
            select organization_id, 'Second shop', 'second-shop', country, timezone from public.facilities where id = @id returning id
            """, ("id", place));
        using var here = await factory.MemberAsync(brand, new() { ["orders"] = "edit", ["bills"] = "edit", ["bill_downloads"] = "edit" }, facilityIds: [place]);
        using var there = await factory.MemberAsync(brand, new() { ["orders"] = "edit", ["bills"] = "edit" }, facilityIds: [elsewhere]);
        Assert.Equal((3, 1, false), (Counts(await ListAsync(here)).Bills, Counts(await ListAsync(here)).Waiting, (await ListAsync(here)).GetProperty("canDownload").GetBoolean()));
        Assert.Equal((0, 0), (Counts(await ListAsync(there)).Bills, Counts(await ListAsync(there)).Waiting));
        Assert.Empty(Items(await WaitingAsync(there)));
        Assert.Equal((0, 0), await MakeAsync(there, waits));
        await here.SendExpectingAsync(HttpMethod.Get, file, null, HttpStatusCode.Forbidden);

        // Another brand sees none of it.
        Assert.Equal((0, 0, 0, 0), Counts(await ListAsync(other.Client)));
        Assert.Empty(Items(await ListAsync(other.Client, "q=asha")));
        Assert.Equal((0, 0), await MakeAsync(other.Client, waits));
        await other.Client.SendExpectingAsync(HttpMethod.Get, file, null, HttpStatusCode.NotFound);
        using var nobody = factory.CreateClient();
        foreach (var path in new[] { "list", "waiting", $"month/{ThisMonth}", $"month/{ThisMonth}/file" })
        {
            await nobody.SendExpectingAsync(HttpMethod.Get, $"{Bills}/{path}", null, HttpStatusCode.Unauthorized);
        }

        // Cancelling bills and having the file are two things.
        using var cancels = await factory.MemberAsync(brand, "bills", "edit");
        Assert.False((await ListAsync(cancels)).GetProperty("canDownload").GetBoolean());
        await cancels.SendExpectingAsync(HttpMethod.Get, file, null, HttpStatusCode.Forbidden);
        using var keeps = await factory.MemberAsync(brand, new() { ["bills"] = "edit", ["bill_downloads"] = "edit" });
        Assert.True((await ListAsync(keeps)).GetProperty("canDownload").GetBoolean());
        Assert.Equal((1, 0), await MakeAsync(keeps, waits));
        await FileAsync(keeps, ThisMonth);
    }

    [IntegrationFact]
    public async Task AFarmHasNoBillsHere()
    {
        var farm = await factory.CreateFarmAsync("bills-farm");
        var list = await ListAsync(farm.Client);
        Assert.Equal((0, 0, 0, 0), Counts(list));
        Assert.Empty(Items(await WaitingAsync(farm.Client)));
    }

    // Reading the page ------------------------------------------------------------------------

    private static string Written(DateOnly day) => day.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    private static Task<JsonElement> ListAsync(HttpClient client, string query = "") => client.GetExpectingOkAsync($"{Bills}/list?{query}");

    private static Task<JsonElement> WaitingAsync(HttpClient client) => client.GetExpectingOkAsync($"{Bills}/waiting");

    private static async Task<(int Bills, int Notes)> MakeAsync(HttpClient client, params Guid[] orders)
    {
        var made = await client.PostExpectingAsync($"{Bills}/waiting", new { orderIds = orders }, HttpStatusCode.OK);
        return (made.GetProperty("bills").GetInt32(), made.GetProperty("creditNotes").GetInt32());
    }

    private static List<JsonElement> Items(JsonElement of) => [.. of.GetProperty("items").EnumerateArray()];

    private static IEnumerable<string> Codes(JsonElement waiting) => waiting.GetProperty("brandProblems").EnumerateArray().Select(p => p.GetString()!);

    private static (int Bills, int CreditNotes, int Cancelled, int Waiting) Counts(JsonElement list)
    {
        var counts = list.GetProperty("counts");
        return (counts.GetProperty("bills").GetInt32(), counts.GetProperty("creditNotes").GetInt32(), counts.GetProperty("cancelled").GetInt32(), counts.GetProperty("waiting").GetInt32());
    }

    private static string Short(JsonElement item) => $"{item.Text("kind")} {item.Text("number")[^5..]}";

    private static bool IsCancelled(JsonElement item) => item.GetProperty("cancelledAt").ValueKind != JsonValueKind.Null;

    private static async Task<(IReadOnlyDictionary<string, List<object?[]>> Sheets, string Name)> FileAsync(HttpClient client, string month)
    {
        using var response = await client.GetAsync($"{Bills}/month/{month}/file");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", response.Content.Headers.ContentType!.MediaType);
        Assert.True(response.Headers.CacheControl!.NoStore);
        return (ExcelReader.Read(await response.Content.ReadAsByteArrayAsync()), response.Content.Headers.ContentDisposition!.FileNameStar!);
    }

    /// <summary>The list of waiting orders is exactly the orders whose own page says they wait.</summary>
    private static async Task AssertWaitingIsRightAsync(TestFarm brand)
    {
        var all = await IntegrationDatabase.ScalarAsync<Guid[]>(
            "select coalesce(array_agg(id), '{}') from public.sales_orders where organization_id = @id", brand.OrganizationId);
        var expected = new HashSet<Guid>();
        foreach (var id in all)
        {
            var bill = (await GetAsync(brand, id)).GetProperty("bill");
            if (bill.Text("when") is "waiting" or "ready" || bill.GetProperty("needsNote").GetBoolean())
            {
                expected.Add(id);
            }
        }

        var waiting = await WaitingAsync(brand.Client);
        Assert.Equal(expected.Order(), Items(waiting).Select(i => i.GetProperty("orderId").GetGuid()).Order());
        Assert.Equal((expected.Count, expected.Count), (waiting.GetProperty("total").GetInt32(), Counts(await ListAsync(brand.Client)).Waiting));
    }

    /// <summary>The month's file, read as an accountant would, comes to exactly what its bills and credit notes do.</summary>
    private static async Task AssertMonthAddsUpAsync(TestFarm brand, string month)
    {
        async Task<decimal[]> SumAsync(string of) => await IntegrationDatabase.ScalarAsync<decimal[]>($"""
            with bills as (
                select i.id, 1 as sign, i.status = 'void' as off, i.total_amount, i.rounded_off from public.invoices i
                where i.organization_id = @org and i.bill_type is not null and i.seller is not null and to_char(i.invoice_date, 'YYYY-MM') = @month),
            notes as (
                select n.id, -1 as sign, n.status = 'void' as off, n.total_amount, n.rounded_off from public.credit_notes n
                where n.organization_id = @org and to_char(n.credit_note_date, 'YYYY-MM') = @month),
            taxes as (
                select b.sign, t.taxable_amount, t.igst_amount, t.cgst_amount, t.sgst_amount from bills b join public.invoice_taxes t on t.invoice_id = b.id where not b.off
                union all
                select n.sign, t.taxable_amount, t.igst_amount, t.cgst_amount, t.sgst_amount from notes n join public.credit_note_taxes t on t.credit_note_id = n.id where not n.off)
            select {of}
            """, ("org", brand.OrganizationId), ("month", month));
        var papers = await SumAsync("""
            array[(select count(*) filter (where not off) from bills), (select count(*) filter (where off) from bills), (select coalesce(sum(total_amount) filter (where not off), 0) from bills),
                  (select count(*) filter (where not off) from notes), (select count(*) filter (where off) from notes), (select coalesce(sum(total_amount) filter (where not off), 0) from notes),
                  (select coalesce(sum(rounded_off) filter (where not off), 0) from bills) - (select coalesce(sum(rounded_off) filter (where not off), 0) from notes)]
            """);
        var gst = await SumAsync("""
            (select array[count(*), coalesce(sum(sign * taxable_amount), 0), coalesce(sum(sign * igst_amount), 0), coalesce(sum(sign * cgst_amount), 0), coalesce(sum(sign * sgst_amount), 0)] from taxes)
            """);

        var said = await brand.Client.GetExpectingOkAsync($"{Bills}/month/{month}");
        var (bills, notes) = (said.GetProperty("bills"), said.GetProperty("creditNotes"));
        Assert.Equal(papers[..6], new[] { bills, notes }.SelectMany(p => new[] { Money(p, "count"), Money(p, "cancelled"), Money(p, "total") }));
        Assert.Equal(papers[2] - papers[5], Money(said, "left"));
        if (papers[0] + papers[1] + papers[3] + papers[4] == 0)
        {
            await brand.Client.SendExpectingAsync(HttpMethod.Get, $"{Bills}/month/{month}/file", null, HttpStatusCode.NotFound);
            return;
        }

        var (file, _) = await FileAsync(brand.Client, month);
        var summary = file["Summary"];
        Assert.Equal((papers[0], papers[2], papers[3], -papers[5], papers[2] - papers[5]),
            (summary.Amount("Bills", "How many"), summary.Amount("Bills", "Amount"), summary.Amount("Credit notes", "How many"), summary.Amount("Credit notes", "Amount"), summary.Amount("What's left", "Amount")));
        Assert.Equal(papers[0] + papers[1] + 5, (decimal)file["All bills"].Count);
        Assert.Equal(papers[3] + papers[4] + 5, (decimal)file["All credit notes"].Count);
        Assert.Equal(gst[0] > 0, file.ContainsKey("7 Everyone else"));
        if (gst[0] == 0)
        {
            Assert.Equal(JsonValueKind.Null, said.GetProperty("gst").ValueKind);
            return;
        }

        var shown = said.GetProperty("gst");
        Assert.Equal(gst[1..], new[] { "taxable", "igst", "cgst", "sgst" }.Select(part => Money(shown, part)));
        Assert.Equal(gst[2] + gst[3] + gst[4], Money(shown, "total"));
        foreach (var (column, sum) in new[] { ("Without GST", gst[1]), ("IGST", gst[2]), ("CGST", gst[3]), (said.Text("stateTaxName"), gst[4]), ("With GST", gst[1..].Sum()) })
        {
            Assert.Equal((column, sum, sum, sum), (column, summary.Amount("What's left", column, which: 1), summary.Amount("These five together", column),
                summary.Amount("12 HSN business", column) + summary.Amount("12 HSN ordinary", column)));
        }

        Assert.Equal(papers[0] + papers[1] + papers[3] + papers[4], file["13 Numbers used"].Amount("Total", "How many"));
    }
}
