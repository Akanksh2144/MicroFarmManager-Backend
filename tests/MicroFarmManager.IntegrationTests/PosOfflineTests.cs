using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;
using static MicroFarmManager.IntegrationTests.Infrastructure.PosDesks;

namespace MicroFarmManager.IntegrationTests;

/// <summary>Sales a counter makes without internet and sends later. The customer has paid and left, so none may be lost, doubled or changed.</summary>
[Collection(ApiCollection.Name)]
public sealed class PosOfflineTests(ApiFactory factory)
{
    private const string Code = "AbCdEfGhIjKlMnOpQrStU1";

    [IntegrationFact]
    public async Task ItsSavedAsItWasSoldAndTheOwnerHearsWhatChanged()
    {
        var desk = await factory.DeskAsync("off-price");
        var honey = await desk.Brand.ItemAsync("Forest honey", 450.40m, 5m);
        var ghee = await desk.Brand.ItemAsync("Ghee", 700m, 12m);
        await ReceiveAsync(desk.Brand, honey, 10);
        var soldAt = DateTimeOffset.UtcNow.AddDays(-2);
        var sale = Offline(desk, desk.NextBill, soldAt, 1150m, [Kept(honey, "Forest honey", 450.40m), Kept(ghee, "Ghee", 700m)], ("billCode", Code));
        sale["payments"] = new object[] { new { method = "cash", amount = 1000, cashGiven = 1000 }, new { method = "upi", amount = 150 } };
        await IntegrationDatabase.ExecuteAsync("update public.products set unit_price = 480 where id = @id", ("id", honey));

        var sold = await desk.SellAsync(sale);
        Assert.Equal((desk.NextBill, Code, 1150m, "Asha"), (sold.Text("billNumber"), sold.Text("billCode"), Money(sold, "total"), sold.Text("soldBy")));
        Assert.EndsWith("-00002", sold.Text("nextBillNumber"), StringComparison.Ordinal);
        Assert.InRange((sold.GetProperty("soldAt").GetDateTimeOffset() - soldAt).Duration(), TimeSpan.Zero, TimeSpan.FromMilliseconds(1));
        await AssertNumbersAsync(desk.Brand, honey, 9, 0, 9);

        // The order, the bill and the money all have the day it was sold.
        var day = await IntegrationDatabase.ScalarAsync<DateOnly>("select (@at::timestamptz at time zone 'Asia/Kolkata')::date", ("at", soldAt));
        Assert.Equal($"{day:yyyy-MM-dd}", await IntegrationDatabase.ScalarAsync<string>("""
            select string_agg(distinct d::text, ' ') from (
                select order_date as d from public.sales_orders where id = @id
                union all select (delivered_at at time zone 'Asia/Kolkata')::date from public.sales_orders where id = @id
                union all select (confirmed_at at time zone 'Asia/Kolkata')::date from public.sales_orders where id = @id
                union all select invoice_date from public.invoices where sales_order_id = @id
                union all select payment_date from public.payments where sales_order_id = @id
                union all select (created_at at time zone 'Asia/Kolkata')::date from public.payments where sales_order_id = @id) x
            """, ("id", sold.Id())));
        Assert.Equal(["cash", "upi"], sold.GetProperty("payments").EnumerateArray().Select(p => p.Text("method")));

        // Its QR was shown before anyone had heard of it, and opens the right bill.
        using var anyone = factory.CreateClient();
        var bill = await anyone.GetExpectingOkAsync($"/api/v1/bills/{Code}");
        Assert.Equal((desk.NextBill, 1150m, $"{day:yyyy-MM-dd}", 450.40m),
            (bill.Text("billNumber"), Money(bill, "total"), bill.Text("date"), Money(bill.GetProperty("lines")[0], "price")));

        // The owner sees what changed, on the order and for a week in the list.
        var order = (await desk.Brand.Client.GetExpectingOkAsync($"/api/v1/orders/{sold.Id()}")).GetProperty("pos").GetProperty("offline");
        var note = Assert.Single(order.GetProperty("notes").EnumerateArray());
        Assert.Equal(("price", "Forest honey", 450.40m, 480m), (note.Text("kind"), note.Text("item"), Money(note, "paid"), Money(note, "now")));
        Assert.True(order.GetProperty("savedAt").GetDateTimeOffset() > soldAt.AddDays(1));
        Assert.True(await HasNotesAsync(desk, sold.Id()));
        await IntegrationDatabase.ExecuteAsync("update public.pos_offline_sales set saved_at = now() - interval '8 days', sold_at = now() - interval '9 days' where sales_order_id = @id", ("id", sold.Id()));
        Assert.False(await HasNotesAsync(desk, sold.Id()));
    }

    [IntegrationFact]
    public async Task SentAgainTogetherOrFromAnotherCounterItsOneSale()
    {
        var desk = await factory.DeskAsync("off-twice");
        var honey = await desk.Brand.ItemAsync("Honey", 100m);
        await ReceiveAsync(desk.Brand, honey, 20);

        // The first try, with internet, was saved and its answer was lost.
        var online = desk.Sale(desk.NextBill, 300m, [Line(honey, 3)], ("billCode", Code));
        var first = await desk.SellAsync(online);
        var kept = Offline(desk, desk.NextBill, DateTimeOffset.UtcNow, 300m, [Kept(honey, "Honey", 100m, 3)], ("billCode", Code), ("id", online["id"]));
        Assert.Equal(first.ToString(), (await desk.SellAsync(kept)).ToString());
        Assert.Equal(JsonValueKind.Null, (await desk.Brand.Client.GetExpectingOkAsync($"/api/v1/orders/{first.Id()}")).GetProperty("pos").GetProperty("offline").ValueKind);

        // Six at once.
        var next = Offline(desk, first.Text("nextBillNumber"), DateTimeOffset.UtcNow.AddHours(-1), 100m, [Kept(honey, "Honey", 100m)]);
        var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => desk.SellAsync(next)));
        Assert.All(answers, a => Assert.Equal(answers[0].ToString(), a.ToString()));

        // The device moved to another counter before it heard back.
        var second = await factory.CounterAsync(desk.Brand, "Counter 2");
        Assert.Equal(answers[0].Text("billNumber"), (await second.SellAsync(next)).Text("billNumber"));
        Assert.Equal((2L, 2L, 2L), (await CountAsync(desk, "sales_orders"), await CountAsync(desk, "payments"), await CountAsync(desk, "invoices")));
        await AssertNumbersAsync(desk.Brand, honey, 16, 0, 16);

        // Another brand hears nothing about it.
        var other = await factory.DeskAsync("off-twice-b");
        var theirs = Offline(other, other.NextBill, DateTimeOffset.UtcNow, 100m, [new { name = "Bag", unitPrice = 100, quantity = 1 }], ("id", next["id"]));
        await other.RefusedAsync(theirs, HttpStatusCode.Conflict, "sale_id");
    }

    [IntegrationFact]
    public async Task ALongQueueKeepsItsNumbersWithNoGap()
    {
        var desk = await factory.DeskAsync("off-queue");
        var honey = await desk.Brand.ItemAsync("Honey", 100m);
        var start = DateTimeOffset.UtcNow.AddHours(-1);
        var sales = Enumerable.Range(1, 30)
            .Select(i => Offline(desk, $"{desk.NextBill[..^5]}{i:00000}", start.AddMinutes(i), 100m, [Kept(honey, "Honey", 100m)]))
            .ToList();
        foreach (var (sale, at) in sales.Select((sale, at) => (sale, at)))
        {
            Assert.Equal((string?)sale["billNumber"], (await desk.SellAsync(sale)).Text("billNumber"));
            if (at % 7 == 0)
            {
                await desk.SellAsync(sale);
            }
        }

        Assert.Equal((30L, 30L), (await CountAsync(desk, "sales_orders"), await IntegrationDatabase.ScalarAsync<long>(
            "select count(distinct invoice_number) from public.invoices where organization_id = @id and right(invoice_number, 5)::int between 1 and 30",
            desk.Brand.OrganizationId)));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.pos_offline_sales where organization_id = @id and notes <> '[]'", desk.Brand.OrganizationId));
        // The newest sale is on top, though they were all saved just now.
        var list = (await desk.Brand.Client.GetExpectingOkAsync("/api/v1/orders/list?source=pos")).GetProperty("items");
        Assert.Equal((Guid)sales[^1]["id"]!, list[0].Id());
    }

    [IntegrationFact]
    public async Task NothingThatChangedSinceCanLoseASale()
    {
        var desk = await factory.DeskAsync("off-changed");
        var honey = await desk.Brand.ItemAsync("Honey", 100m);
        var jam = await desk.Brand.ItemAsync("Jam", 200m);
        var oil = await desk.Brand.ItemAsync("Oil", 300m);
        var today = desk.NextBill;
        var at = DateTimeOffset.UtcNow.AddDays(-3);
        var gone = await IntegrationDatabase.ScalarAsync<Guid>("""
            insert into public.customers (organization_id, name, phone, customer_type, currency, delivery_address_line1, delivery_city, delivery_postal_code, delivery_country, is_active)
            values (@id, 'Meera', '9848012345', 'direct_consumer', 'INR', '', '', '', 'IN', false) returning id
            """, ("id", desk.Brand.OrganizationId));

        // Since then an offer ended, a product was taken off sale, another never existed, the seller left, the customer was
        // archived, and a new device at the counter used the bill number.
        await IntegrationDatabase.ExecuteAsync("""
            update public.products set sale_price = 250, sale_starts_on = current_date - 10, sale_ends_on = current_date - 2 where id = @oil;
            update public.products set is_active = false where id = @jam;
            update public.pos_staff set archived_at = now() where id = @asha;
            """, ("oil", oil), ("jam", jam), ("asha", desk.SellerId));
        var ravi = await desk.Device.PostExpectingAsync($"{Pos}/unlock", new { staffId = desk.ManagerId, pin = PosDesk.ManagerPin }, HttpStatusCode.OK);
        await desk.SellAsync(desk.Sale(today, 100m, [Line(honey)], ("unlockId", ravi.GetProperty("unlockId").GetGuid())));

        var sale = Offline(
            desk, today, at, 325m,
            [Kept(honey, "Honey", 100m), Kept(jam, "Jam", 200m), Kept(oil, "Oil", 250m), Kept(Guid.NewGuid(), "Old soap", 100m)],
            ("discount", new { amount = 325 }), ("customer", new { id = gone, phone = "98480 12345", name = "Meera", wantsOffers = true }));
        var sold = await desk.SellAsync(sale);
        Assert.Equal(($"{today[..^5]}00002", "Asha", "+919848012345"), (sold.Text("billNumber"), sold.Text("soldBy"), sold.GetProperty("customer").Text("phone")));
        Assert.NotEqual(gone, sold.GetProperty("customer").Id());

        var order = await desk.Brand.Client.GetExpectingOkAsync($"/api/v1/orders/{sold.Id()}");
        Assert.Equal(["Honey", "Jam", "Oil", "Old soap"], order.GetProperty("lines").EnumerateArray().Select(l => l.Text("productName")));
        var notes = order.GetProperty("pos").GetProperty("offline").GetProperty("notes").EnumerateArray().ToList();
        // The offer was still on that day, so it isn't a difference.
        Assert.Equal(["gone Jam", "gone Old soap", "discount 325", $"bill_number {today}"], notes.Select(n => n.Text("kind") switch
        {
            "gone" => $"gone {n.Text("item")}",
            "discount" => $"discount {Money(n, "amount"):0}",
            _ => $"{n.Text("kind")} {n.Text("was")}",
        }));
        // The list of who sells is empty of sellers, and that stops nobody's old sale.
        await IntegrationDatabase.ExecuteAsync("update public.pos_staff set archived_at = now() where organization_id = @id and archived_at is null", ("id", desk.Brand.OrganizationId));
        await desk.SellAsync(Offline(desk, sold.Text("nextBillNumber"), at, 100m, [Kept(honey, "Honey", 100m)]));
    }

    [IntegrationFact]
    public async Task ADiscountAManagerAgreedToBeforeItDroppedNeedsNoNote()
    {
        var desk = await factory.DeskAsync("off-approved");
        var honey = await desk.Brand.ItemAsync("Honey", 1000m);
        var sale = Offline(desk, desk.NextBill, DateTimeOffset.UtcNow, 700m, [Kept(honey, "Honey", 1000m)], ("discount", new { amount = 300 }));
        await desk.Device.PostExpectingAsync(
            $"{Pos}/approvals", new { saleId = sale["id"], staffId = desk.ManagerId, pin = PosDesk.ManagerPin, discount = 300 }, HttpStatusCode.OK);
        // Sent by the device that took this counter over.
        var second = await factory.CounterAsync(desk.Brand, "Counter 2");
        var sold = await second.SellAsync(sale);
        var offline = (await desk.Brand.Client.GetExpectingOkAsync($"/api/v1/orders/{sold.Id()}")).GetProperty("pos").GetProperty("offline");
        // Its number is from the other counter's series, so it got one from here.
        Assert.Equal(("bill_number", second.NextBill), (Assert.Single(offline.GetProperty("notes").EnumerateArray()).Text("kind"), sold.Text("billNumber")));
    }

    [IntegrationFact]
    public async Task EachTaxYearHasItsOwnNumbers()
    {
        var desk = await factory.DeskAsync("off-year");
        var honey = await desk.Brand.ItemAsync("Honey", 100m);
        // 11:30 pm on 31 March in India, which is still the day before's year, and half past midnight.
        var april = new DateTimeOffset(DateTime.UtcNow.Year - (DateTime.UtcNow.Month >= 4 ? 0 : 1), 3, 31, 18, 0, 0, TimeSpan.Zero);
        string Year(int first) => $"{first % 100:00}{(first + 1) % 100:00}";
        var prefix = desk.NextBill.Split('-')[0];

        var before = await desk.SellAsync(Offline(desk, $"{prefix}-{Year(april.Year - 1)}-00001", april, 100m, [Kept(honey, "Honey", 100m)]));
        Assert.Equal($"{prefix}-{Year(april.Year - 1)}-00001", before.Text("billNumber"));
        // The device had the old year on it, so this one gets the new year's first number.
        var after = await desk.SellAsync(Offline(desk, $"{prefix}-{Year(april.Year - 1)}-00002", april.AddHours(1), 100m, [Kept(honey, "Honey", 100m)]));
        Assert.Equal($"{prefix}-{Year(april.Year)}-00001", after.Text("billNumber"));
        Assert.Equal($"{april.Year}-04-01", await IntegrationDatabase.ScalarAsync<string>("select order_date::text from public.sales_orders where id = @id", ("id", after.Id())));
    }

    [IntegrationFact]
    public async Task AWrongClockCantPutASaleInAnotherAge()
    {
        var desk = await factory.DeskAsync("off-clock");
        var honey = await desk.Brand.ItemAsync("Honey", 100m);
        var next = desk.NextBill;
        foreach (var wrong in new[] { DateTimeOffset.UtcNow.AddDays(40), DateTimeOffset.UnixEpoch })
        {
            var sold = await desk.SellAsync(Offline(desk, next, wrong, 100m, [Kept(honey, "Honey", 100m)]));
            next = sold.Text("nextBillNumber");
            Assert.InRange((DateTimeOffset.UtcNow - sold.GetProperty("soldAt").GetDateTimeOffset()).Duration(), TimeSpan.Zero, TimeSpan.FromMinutes(1));
        }
    }

    [IntegrationFact]
    public async Task WhatCantBeRightIsRefusedAndASaleWaitsForTheShopsDetails()
    {
        var desk = await factory.DeskAsync("off-wrong");
        var other = await factory.DeskAsync("off-wrong-b");
        var honey = await desk.Brand.ItemAsync("Honey", 100m);
        var now = DateTimeOffset.UtcNow;
        Task Bad(Dictionary<string, object?> sale) => desk.SellAsync(sale, HttpStatusCode.BadRequest);

        await Bad(Offline(desk, desk.NextBill, now, 100m, [Line(honey)]));
        await Bad(Offline(desk, desk.NextBill, now, 90m, [Kept(honey, "Honey", 100m)]));
        await Bad(Offline(desk, desk.NextBill, now, 100m, [Kept(honey, "Honey", 100m)], ("payments", new object[] { new { method = "cash", amount = 90 } })));
        await Bad(Offline(desk, desk.NextBill, now, 100m, [Kept(honey, "Honey", 100m)], ("offline", new { staffId = other.SellerId, soldAt = now })));
        await Bad(Offline(desk, desk.NextBill, now, 100m, [Kept(honey, "Honey", 100m)], ("billCode", "too-short")));
        Assert.Equal(0L, await CountAsync(desk, "sales_orders"));

        // A code somebody else's bill has can't take that bill's address over.
        await other.SellAsync(other.Sale(other.NextBill, 5m, [new { name = "Bag", unitPrice = 5, quantity = 1 }], ("billCode", Code + "zz")));
        var sale = Offline(desk, desk.NextBill, now, 100m, [Kept(honey, "Honey", 100m)], ("billCode", Code + "zz"));

        await IntegrationDatabase.ExecuteAsync("update public.facilities set address_line1 = '' where organization_id = @id", ("id", desk.Brand.OrganizationId));
        await desk.RefusedAsync(sale, HttpStatusCode.Conflict, "not_ready");
        await IntegrationDatabase.ExecuteAsync("update public.facilities set address_line1 = '4 Market Road' where organization_id = @id", ("id", desk.Brand.OrganizationId));
        Assert.NotEqual(Code + "zz", (await desk.SellAsync(sale)).Text("billCode"));
    }

    [IntegrationFact]
    public async Task ADeviceLearnsTheTimeAndWhenAPinChanged()
    {
        var desk = await factory.DeskAsync("off-start");
        var start = await desk.Device.GetExpectingOkAsync($"{Pos}/start");
        Assert.Equal(desk.Brand.OrganizationId, start.GetProperty("brandId").GetGuid());
        Assert.InRange((DateTimeOffset.UtcNow - start.GetProperty("now").GetDateTimeOffset()).Duration(), TimeSpan.Zero, TimeSpan.FromMinutes(1));

        var before = Marks(start);
        await IntegrationDatabase.ExecuteAsync("update public.pos_staff set pin_hash = 'v1.AAAA.BBBB' where id = @id", ("id", desk.SellerId));
        var after = Marks(await desk.Device.GetExpectingOkAsync($"{Pos}/start"));
        Assert.Equal((false, true), (before["Asha"] == after["Asha"], before["Ravi"] == after["Ravi"]));

        static Dictionary<string, string> Marks(JsonElement start) =>
            start.GetProperty("staff").EnumerateArray().ToDictionary(s => s.Text("name"), s => s.Text("pinMark"));
    }

    /// <summary>A sale the device kept: no PIN the server knows of, and the name and price of everything on it.</summary>
    private static Dictionary<string, object?> Offline(
        PosDesk desk, string billNumber, DateTimeOffset soldAt, decimal total, object[] lines, params (string Key, object? Value)[] more)
    {
        var sale = desk.Sale(billNumber, total, lines, [("offline", new { staffId = desk.SellerId, soldAt }), .. more]);
        sale.Remove("unlockId");
        return sale;
    }

    private static object Kept(Guid productId, string name, decimal unitPrice, int quantity = 1) => new { productId, name, unitPrice, quantity };

    private static async Task<bool> HasNotesAsync(PosDesk desk, Guid id) =>
        (await desk.Brand.Client.GetExpectingOkAsync("/api/v1/orders/list?source=pos")).GetProperty("items").EnumerateArray()
            .Single(o => o.Id() == id).GetProperty("hasSaleNotes").GetBoolean();

    private static decimal Money(JsonElement element, string property) => element.GetProperty(property).GetDecimal();

    private static Task<long> CountAsync(PosDesk desk, string table) =>
        IntegrationDatabase.ScalarAsync<long>($"select count(*) from public.{table} where organization_id = @id", desk.Brand.OrganizationId);
}
