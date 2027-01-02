using System.Globalization;
using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;
using static MicroFarmManager.IntegrationTests.Infrastructure.PosDesks;

namespace MicroFarmManager.IntegrationTests;

/// <summary>Dal from a sack at the counter: weighed in grams, priced per kg, and the same weight on the bill, in stock and in the GST file.</summary>
[Collection(ApiCollection.Name)]
public sealed class PosLooseTests(ApiFactory factory)
{
    private const string Returns = $"{Pos}/returns";

    [IntegrationFact]
    public async Task ItIsWeighedPricedAndTakenOutOfStockInGrams()
    {
        var desk = await factory.DeskAsync("weigh-sell");
        var honey = await desk.Brand.ItemAsync("Forest honey", 450m, taxRate: 5m, hsn: "0409");
        var dal = await LooseAsync(desk.Brand, "Toor dal, loose", 128m, 0m, "0713", 25_000);
        // Its GST comes on top, so a litre is 252 at the counter.
        var oil = await LooseAsync(desk.Brand, "Groundnut oil, loose", 240m, 5m, "1508", 10_000, "ml", inside: false);

        // A POS from before this asks for its list as it always did, and isn't told of what it can't weigh.
        Assert.DoesNotContain(dal.ToString(), (await desk.Device.GetExpectingOkAsync($"{Pos}/products")).GetRawText(), StringComparison.Ordinal);
        var sizes = (await desk.Device.GetExpectingOkAsync($"{Pos}/products?loose=true")).GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("sizes")[0]).ToDictionary(s => s.Id());
        Assert.Equal(("g", 128m, 25_000), (sizes[dal].Text("looseUnit"), Money(sizes[dal], "price"), sizes[dal].GetProperty("left").GetInt32()));
        Assert.Equal(("ml", 252m), (sizes[oil].Text("looseUnit"), Money(sizes[oil], "price")));
        Assert.False(sizes[honey].TryGetProperty("looseUnit", out _));

        // 49.28 + 160 + 189 + 450 = 848.28. Each bag is a line of its own.
        var sold = await desk.SellAsync(desk.Sale(desk.NextBill, 848m, [Weigh(dal, 385), Weigh(dal, 1_250), Weigh(oil, 750, "ml"), Line(honey)]));
        Assert.Equal((848m, 0.28m), (Money(sold, "total"), Money(sold, "roundedOff")));
        await AssertNumbersAsync(desk.Brand, dal, 23_365, 0, 23_365);
        await AssertNumbersAsync(desk.Brand, oil, 9_250, 0, 9_250);

        var order = await desk.Brand.Client.GetExpectingOkAsync($"/api/v1/orders/{sold.Id()}");
        Assert.Equal(
            ["Toor dal, loose 385 g 0.128 49.28", "Toor dal, loose 1250 g 0.128 160", "Groundnut oil, loose 750 ml 0.252 189", "Forest honey 1  450 450"],
            order.GetProperty("lines").EnumerateArray().Select(l =>
                $"{l.Text("productName")} {l.GetProperty("quantityOrdered")} {Unit(l)} {Plain(l, "unitPrice")} {Plain(l, "lineTotal")}"));
        // Three bags and a jar are four items, not 2,386.
        Assert.Equal(4, (await desk.Brand.Client.GetExpectingOkAsync("/api/v1/orders/list")).GetProperty("items")[0].GetProperty("units").GetInt32());

        using var nobody = factory.CreateClient();
        var bill = await nobody.GetExpectingOkAsync($"/api/v1/bills/{sold.Text("billCode")}");
        Assert.Equal(["385 g 0.128 49.28", "1250 g 0.128 160", "750 ml 0.252 189", "1  450 450"],
            bill.GetProperty("lines").EnumerateArray().Select(l => $"{Plain(l, "quantity")} {Unit(l)} {Plain(l, "price")} {Plain(l, "total")}"));
        Assert.Equal(848m, Money(bill, "total"));
    }

    [IntegrationFact]
    public async Task AWeightIsOnlyForWhatIsSoldByWeight()
    {
        var desk = await factory.DeskAsync("weigh-wrong", "unregistered");
        var honey = await desk.Brand.ItemAsync("Forest honey", 450m);
        var dal = await LooseAsync(desk.Brand, "Toor dal, loose", 128m);
        async Task<string> GoneAsync(object line, decimal total) =>
            (await desk.RefusedAsync(desk.Sale(desk.NextBill, total, [line]), HttpStatusCode.Conflict, "product_gone")).Text("detail");

        // Changed in Products while it was on the bill. 2 would be 2 g, or two packs.
        Assert.Equal("Toor dal, loose is sold by weight now. Take it off and add it again.", await GoneAsync(Line(dal, 2), 256m));
        Assert.Equal("Forest honey is sold in packs now. Take it off and add it again.", await GoneAsync(Weigh(honey, 2_000), 900m));
        Assert.Equal("Toor dal, loose is sold by weight now. Take it off and add it again.", await GoneAsync(Weigh(dal, 2_000, "ml"), 256m));
        foreach (var wrong in new[] { Weigh(dal, 500, "kg"), Weigh(dal, 1_000_000), Weigh(dal, 0), new { name = "Ginger", unitPrice = 80, quantity = 250, unit = "g" } })
        {
            await desk.SellAsync(desk.Sale(desk.NextBill, 64m, [wrong]), HttpStatusCode.BadRequest);
        }

        await desk.RefusedAsync(desk.Sale(desk.NextBill, 64m, [Weigh(dal, 501)], ("expectedTotal", 63m)), HttpStatusCode.Conflict, "total_changed");
        // 999.999 kg is the most, and a discount works as on packs: 127,999.87 less 10% is 115,199.88.
        var sold = await desk.SellAsync(desk.Sale(
            desk.NextBill, 115_199m, [new { productId = dal, quantity = 999_999, unit = "g", discount = new { percent = 10 } }]));
        Assert.Equal((115_199m, 0.88m), (Money(sold, "total"), Money(sold, "roundedOff")));
    }

    [IntegrationFact]
    public async Task WithoutInternetItIsSavedAtTheWeightAndPriceTheyPaid()
    {
        var desk = await factory.DeskAsync("weigh-offline", "unregistered");
        var dal = await LooseAsync(desk.Brand, "Toor dal, loose", 128m, stock: 5_000);
        var rice = await LooseAsync(desk.Brand, "Sona rice, loose", 64m);
        await IntegrationDatabase.ExecuteAsync("update public.products set unit_price = 140 where id = @id", ("id", dal));
        // Someone changed rice to packs before the sale got here. It was still weighed.
        await IntegrationDatabase.ExecuteAsync(
            "update public.product_groups set loose_unit = null where id = (select group_id from public.products where id = @id)", ("id", rice));

        // 385 g at 128 is 49.28, and 1.5 kg at 64 is 96.
        var sale = desk.Sale(desk.NextBill, 145m,
            [
                new { productId = dal, name = "Toor dal, loose", unitPrice = 128, quantity = 385, unit = "g" },
                new { productId = rice, name = "Sona rice, loose", unitPrice = 64, quantity = 1_500, unit = "g" },
            ], ("offline", new { staffId = desk.SellerId, soldAt = DateTimeOffset.UtcNow.AddMinutes(-5) }));
        sale.Remove("unlockId");
        var sold = await desk.SellAsync(sale);
        Assert.Equal(145m, Money(sold, "total"));
        await AssertNumbersAsync(desk.Brand, dal, 4_615, 0, 4_615);

        var order = await desk.Brand.Client.GetExpectingOkAsync($"/api/v1/orders/{sold.Id()}");
        Assert.Equal(["385 g True", "1500 g False"], order.GetProperty("lines").EnumerateArray()
            .Select(l => $"{l.GetProperty("quantityOrdered")} {Unit(l)} {l.GetProperty("productId").ValueKind != JsonValueKind.Null}"));
        // The note's prices are for a kg, and it says so.
        Assert.Equal(["price g 128 140", "gone   "], order.GetProperty("pos").GetProperty("offline").GetProperty("notes").EnumerateArray()
            .Select(n => $"{n.Text("kind")} {Unit(n)} {Plain(n, "paid")} {Plain(n, "now")}"));
    }

    [IntegrationFact]
    public async Task GramByGramItComesToExactlyWhatTheyPaid()
    {
        var desk = await ManagerAsync(await factory.DeskAsync("weigh-back"));
        var dal = await LooseAsync(desk.Brand, "Toor dal, loose", 127.55m, 5m, "0713", 5_000);
        var day = new { id = Guid.NewGuid(), openingCash = 1_000, unlockId = desk.UnlockId };
        await desk.Device.PostExpectingAsync($"{Pos}/days", day, HttpStatusCode.OK);
        // 1,385 g is 176.66 (176.65675), less 10 off the bill is 166.66, and they pay 166.
        var sold = await desk.SellAsync(desk.Sale(desk.NextBill, 166m, [Weigh(dal, 1_385)], ("discount", new { amount = 10 })));

        var bill = await BillAsync(desk, sold.Id());
        var line = bill.GetProperty("lines")[0];
        var weighed = line.GetProperty("weighed");
        // An amount for each of 1,385 grams would be too much to send.
        Assert.Equal((0, 1_385, "g", 127.55m), (line.GetProperty("amounts").GetArrayLength(), line.GetProperty("left").GetInt32(), weighed.Text("unit"), Money(weighed, "price")));
        // From the exact 176.65675, so what it comes to is 166.66 and not a paisa beside it.
        Assert.Equal(5.65885538m, Money(weighed, "discountPercent"), 8);

        var given = 0m;
        foreach (var grams in new[] { 1, 250, 385, 749 })
        {
            bill = await BillAsync(desk, sold.Id());
            line = bill.GetProperty("lines")[0];
            var left = line.GetProperty("left").GetInt32();
            // The POS works it out from the price and the discount, the same way.
            decimal Costs(int q) => Math.Round(q * 127.55m / 1000m * (1 - Money(weighed, "discountPercent") / 100m), 2, MidpointRounding.AwayFromZero);
            var amount = left == grams ? Money(bill, "most") : Math.Floor(Costs(left) - Costs(left - grams));
            var made = await ReturnAsync(desk, bill, amount, line.Id(), grams);
            Assert.Equal(amount, Money(made, "amount"));
            given += amount;
        }

        Assert.Equal(166m, given);
        await AssertNumbersAsync(desk.Brand, dal, 5_000, 0, 5_000);
        Assert.Equal("all", (await desk.Device.GetExpectingOkAsync($"{Returns}/bills?unlockId={desk.UnlockId}"))[0].Text("returned"));
        var owed = (await desk.Brand.Client.GetExpectingOkAsync($"/api/v1/orders/{sold.Id()}")).GetProperty("bill").GetProperty("bill");
        Assert.Equal((0m, 0m), (Money(owed, "left"), Money(owed, "gstLeft")));

        // The drawer's list, the refunds on the order and the credit notes all say how much.
        var start = (await desk.Device.GetExpectingOkAsync($"{Pos}/start")).GetProperty("day");
        Assert.Equal(["749 g of Toor dal, loose", "385 g of Toor dal, loose", "250 g of Toor dal, loose", "1 g of Toor dal, loose"],
            start.GetProperty("returns").EnumerateArray().Select(r => r.GetProperty("items")[0].GetString()).Order(StringComparer.Ordinal).Reverse()
                .OrderByDescending(t => int.Parse(t!.Split(' ')[0], CultureInfo.InvariantCulture)));
        var refunds = (await desk.Brand.Client.GetExpectingOkAsync($"/api/v1/orders/{sold.Id()}/payments")).GetProperty("refunds").EnumerateArray().ToList();
        Assert.Equal(["749 g", "385 g", "250 g", "1 g"], refunds.Select(r => r.GetProperty("items")[0]).Select(i => $"{i.GetProperty("quantity")} {Unit(i)}"));
        var notes = await IntegrationDatabase.ScalarAsync<string>("""
            select string_agg(l.quantity::int || ' ' || l.unit || ' ' || l.amount, ', ' order by l.quantity)
            from public.credit_note_lines l where l.organization_id = @id and l.line_kind = 'product'
            """, ("id", desk.Brand.OrganizationId));
        // A gram is less than a rupee, so nothing went back for it and it has no note. The last one takes it off the bill.
        Assert.Equal("250 g 30.00, 385 g 46.00, 750 g 90.66", notes);
        using var nobody = factory.CreateClient();
        var code = await IntegrationDatabase.ScalarAsync<string>("""
            select n.public_code from public.credit_notes n join public.credit_note_lines l on l.credit_note_id = n.id
            where n.organization_id = @id and l.quantity = 385
            """, ("id", desk.Brand.OrganizationId));
        var note = (await nobody.GetExpectingOkAsync($"/api/v1/credit-notes/{code}")).GetProperty("lines")[0];
        Assert.Equal(("385", "g"), (Plain(note, "quantity"), Unit(note)));
    }

    [IntegrationFact]
    public async Task ItCanBeGivenBackOnTheOrdersPageToo()
    {
        var desk = await factory.DeskAsync("weigh-panel", "unregistered");
        var dal = await LooseAsync(desk.Brand, "Toor dal, loose", 128m, stock: 5_000);
        var sold = await desk.SellAsync(desk.Sale(desk.NextBill, 256m, [Weigh(dal, 2_000)]));
        var path = $"/api/v1/orders/{sold.Id()}";
        var order = await desk.Brand.Client.GetExpectingOkAsync(path);
        var line = order.GetProperty("lines")[0].Id();
        Task<JsonElement> QuoteAsync(int grams, HttpStatusCode expected) =>
            desk.Brand.Client.PostExpectingAsync($"{path}/refunds/quote", new { lines = new[] { new { lineId = line, quantity = grams } } }, expected);
        Assert.Contains("Choose at most 2 kg of Toor dal, loose.", (await QuoteAsync(2_001, HttpStatusCode.BadRequest)).GetRawText(), StringComparison.Ordinal);
        var quote = (await QuoteAsync(750, HttpStatusCode.OK)).GetProperty("lines")[0];
        Assert.Equal((2_000, "g", 256m, 96m), (quote.GetProperty("left").GetInt32(), Unit(quote), Money(quote, "leftAmount"), Money(quote, "amount")));
    }

    [IntegrationFact]
    public async Task TheGstFileCountsItInKilogramsAndLitres()
    {
        var desk = await ManagerAsync(await factory.DeskAsync("weigh-file"));
        // The same code and rate in packs, which are counted in pieces.
        var packed = await desk.Brand.ItemAsync("Toor dal", 90m, taxRate: 5m, hsn: "0713");
        var dal = await LooseAsync(desk.Brand, "Toor dal, loose", 128m, 5m, "0713", 50_000);
        var oil = await LooseAsync(desk.Brand, "Groundnut oil, loose", 252m, 5m, "1508", 10_000, "ml");
        var sold = await desk.SellAsync(desk.Sale(desk.NextBill, 599m, [Weigh(dal, 1_385), Line(packed, 2), Weigh(oil, 750, "ml"), Weigh(dal, 415)]));
        var bill = await BillAsync(desk, sold.Id());
        // 53.12 for the last bag, and they get 53.
        await ReturnAsync(desk, bill, 53m, bill.GetProperty("lines")[3].Id(), 415);

        using var response = await desk.Brand.Client.GetAsync($"/api/v1/bills/month/{Today:yyyy-MM}/file");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var sheet = ExcelReader.Read(await response.Content.ReadAsByteArrayAsync())["12 HSN ordinary"];
        var rows = sheet.Skip(4).Select(r => $"{r[0]} {r[2]} {r[3]:0.###}").ToList();
        Assert.Equal(["0713 NOS 2", "0713 KGS 1.385", "1508 LTR 0.75"], rows.Take(3));
        // Pieces and kilograms don't add up to anything.
        Assert.Equal("Total  ", rows[3]);
        Assert.Contains("NOS means pieces, KGS kilograms, LTR litres.", sheet[1][0]?.ToString(), StringComparison.Ordinal);
    }

    [IntegrationFact]
    public async Task TwoCountersCanTakeTheLastKiloAtOnce()
    {
        var desk = await factory.DeskAsync("weigh-race", "unregistered");
        var other = await factory.CounterAsync(desk.Brand, "Counter 2");
        var dal = await LooseAsync(desk.Brand, "Toor dal, loose", 128m, stock: 1_000);
        // Both customers hold their bag already, so both sales are saved, and the count stops at nothing.
        var sales = await Task.WhenAll(new[] { desk, other }.Select(at => at.SellAsync(at.Sale(at.NextBill, 128m, [Weigh(dal, 1_000)]))));
        Assert.All(sales, sale => Assert.Equal(128m, Money(sale, "total")));
        await AssertNumbersAsync(desk.Brand, dal, 0, 0, 0);
    }

    /// <summary>Something sold loose, with its price per kg or litre and what there is of it in grams or millilitres.</summary>
    private static async Task<Guid> LooseAsync(
        TestFarm brand, string name, decimal price, decimal rate = 0m, string? hsn = null, int? stock = null, string unit = "g", bool inside = true)
    {
        var made = await brand.Client.PostExpectingAsync("/api/v1/product-groups", new
        {
            name,
            looseUnit = unit,
            taxRatePercent = rate,
            priceIncludesTax = inside,
            hsnSacCode = hsn,
            sizes = new[] { new { unitPrice = price, openingStock = stock } },
        }, HttpStatusCode.Created);
        return made.GetProperty("sizes")[0].Id();
    }

    private static object Weigh(Guid productId, int quantity, string unit = "g") => new { productId, quantity, unit };

    private static async Task<PosDesk> ManagerAsync(PosDesk desk)
    {
        var unlocked = await desk.Device.PostExpectingAsync($"{Pos}/unlock", new { staffId = desk.ManagerId, pin = PosDesk.ManagerPin }, HttpStatusCode.OK);
        return desk with { UnlockId = unlocked.GetProperty("unlockId").GetGuid() };
    }

    private static Task<JsonElement> BillAsync(PosDesk desk, Guid saleId) =>
        desk.Device.GetExpectingOkAsync($"{Returns}/bills/{saleId}?unlockId={desk.UnlockId}");

    private static Task<JsonElement> ReturnAsync(PosDesk desk, JsonElement bill, decimal amount, Guid lineId, int grams) => desk.Device.PostExpectingAsync(Returns, new
    {
        id = Guid.NewGuid(),
        saleId = bill.GetProperty("saleId").GetGuid(),
        unlockId = desk.UnlockId,
        version = bill.Text("version"),
        lines = new[] { new { lineId, quantity = grams, canSellAgain = true } },
        reason = "changed_mind",
        method = "cash",
        expectedAmount = amount,
    }, HttpStatusCode.OK);

    private static decimal Money(JsonElement element, string property) => element.GetProperty(property).GetDecimal();

    /// <summary>g, ml, or nothing for packs.</summary>
    private static string? Unit(JsonElement element) =>
        element.TryGetProperty("unit", out var unit) && unit.ValueKind == JsonValueKind.String ? unit.GetString() : null;

    private static string? Plain(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetDecimal().ToString("0.#####", CultureInfo.InvariantCulture)
            : null;
}
