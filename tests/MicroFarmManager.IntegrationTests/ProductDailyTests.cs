using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;

namespace MicroFarmManager.IntegrationTests;

/// <summary>Everyday work on many products: sorting, what's missing, many prices at once, and who changed what.</summary>
[Collection(ApiCollection.Name)]
public sealed class ProductDailyTests(ApiFactory factory)
{
    private const string Path = "/api/v1/product-groups";

    private static object Size(
        string option, decimal unitPrice, decimal? mrp = null, Guid? id = null, decimal? unitCost = null, int? openingStock = null,
        decimal? salePrice = null, string? saleEndsOn = null, string? saleStartsOn = null) =>
        new { id, options = new[] { option }, unitPrice, mrp, unitCost, openingStock, salePrice, saleStartsOn, saleEndsOn };

    private static Task<JsonElement> AddAsync(TestFarm brand, string name, params object[] sizes) =>
        brand.Client.PostExpectingAsync(Path, new { name, optionNames = new[] { "Pack size" }, sizes }, HttpStatusCode.Created);

    private static async Task<string[]> NamesAsync(HttpClient client, string query) =>
        [.. (await client.GetExpectingOkAsync($"{Path}?{query}")).GetProperty("items").EnumerateArray().Select(p => p.Text("name"))];

    private static JsonElement[] Sizes(JsonElement product) => [.. product.GetProperty("sizes").EnumerateArray()];

    private static object Price(JsonElement size, decimal price, decimal? mrp = null, decimal? seen = null) => new
    {
        id = size.Id(),
        price,
        mrp,
        priceSeen = seen ?? size.GetProperty("unitPrice").GetDecimal(),
        mrpSeen = size.GetProperty("mrp") is { ValueKind: JsonValueKind.Number } was ? was.GetDecimal() : (decimal?)null,
    };

    private static Task<JsonElement> PricesAsync(HttpClient client, params object[] prices) =>
        client.PostExpectingAsync($"{Path}/changes", new { changes = new[] { new { prices } } }, HttpStatusCode.OK);

    private static Task<string> PricesNowAsync(TestFarm brand) => IntegrationDatabase.ScalarAsync<string>("""
        select string_agg(concat_ws(' ', name, unit_price, coalesce(mrp::text, '-'), coalesce(sale_price::text, '-')), E'\n' order by name, id)
        from public.products where organization_id = @id
        """, brand.OrganizationId);

    private static async Task<List<JsonElement>> HistoryAsync(HttpClient client, Guid id) =>
        [.. (await client.GetExpectingOkAsync($"{Path}/{id}/changes")).EnumerateArray()];

    [IntegrationFact]
    public async Task TheListSortsEachWayAndTheArrowsAgree()
    {
        var brand = await factory.CreateBrandAsync("daily-sort");
        var honey = await AddAsync(brand, "Honey", Size("250 g", 300, openingStock: 4), Size("1 kg", 900, openingStock: 1));
        var ghee = await AddAsync(brand, "Ghee", Size("500 ml", 400, openingStock: 20));
        var soap = await AddAsync(brand, "apple soap", Size("One", 500, salePrice: 100));
        await AddAsync(brand, "Jaggery", Size("1 kg", 120, openingStock: 0));
        // 9 kg left is 9, not 9,000, and its price is for a kg.
        var dal = await brand.Client.PostExpectingAsync(
            Path, new { name = "Dal, loose", looseUnit = "g", sizes = new[] { new { unitPrice = 150m, openingStock = 9_000 } } }, HttpStatusCode.Created);

        var customer = await brand.CreateCustomerAsync();
        await OrderAsync(brand, customer, (Sizes(ghee)[0].Id(), 3));
        await OrderAsync(brand, customer, (Sizes(soap)[0].Id(), 7));
        var cancelled = await OrderAsync(brand, customer, (Sizes(honey)[0].Id(), 4));
        await brand.Client.PostExpectingAsync($"/api/v1/orders/{cancelled.Id()}/cancel", new { }, HttpStatusCode.OK);

        var expected = new Dictionary<string, string[]>
        {
            ["newest"] = ["Dal, loose", "Jaggery", "apple soap", "Ghee", "Honey"],
            ["name"] = ["apple soap", "Dal, loose", "Ghee", "Honey", "Jaggery"],
            ["name_desc"] = ["Jaggery", "Honey", "Ghee", "Dal, loose", "apple soap"],
            // Today's price, so the soap's offer counts. Up goes by the lowest price, and down by the highest.
            ["price"] = ["apple soap", "Jaggery", "Dal, loose", "Honey", "Ghee"],
            ["price_desc"] = ["Honey", "Ghee", "Dal, loose", "Jaggery", "apple soap"],
            // Not counted comes last both ways.
            ["stock"] = ["Jaggery", "Honey", "Dal, loose", "Ghee", "apple soap"],
            ["stock_desc"] = ["Ghee", "Dal, loose", "Honey", "Jaggery", "apple soap"],
            ["sold_desc"] = ["apple soap", "Ghee", "Dal, loose", "Honey", "Jaggery"],
            ["sold"] = ["Dal, loose", "Honey", "Jaggery", "Ghee", "apple soap"],
        };
        foreach (var (sort, names) in expected)
        {
            Assert.Equal(names, await NamesAsync(brand.Client, $"sort={sort}"));
            // Across pages too, each product once.
            var pages = new List<string>();
            for (var page = 1; page <= 3; page++)
            {
                pages.AddRange(await NamesAsync(brand.Client, $"sort={sort}&pageSize=2&page={page}"));
            }

            Assert.Equal(names, pages);
            var beside = await brand.Client.GetExpectingOkAsync($"{Path}/{dal.Id()}/neighbours?sort={sort}");
            var place = Array.IndexOf(names, "Dal, loose");
            Assert.Equal(place + 1, beside.GetProperty("position").GetInt32());
            Assert.Equal(names.ElementAtOrDefault(place + 1), beside.GetProperty("next") is { ValueKind: JsonValueKind.Object } next ? next.Text("name") : null);
        }

        var items = (await brand.Client.GetExpectingOkAsync($"{Path}?sort=sold_desc")).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal([7, 3, 0, 0, 0], items.Select(i => i.GetProperty("sold30Days").GetInt32()));
        Assert.Equal(17, Sizes(items[1])[0].GetProperty("toSell").GetInt32());
        Assert.Equal(JsonValueKind.Null, Sizes(items[0])[0].GetProperty("toSell").ValueKind);

        // Sales stay with people who can see reports. Everything else works for the others.
        using var editor = await factory.MemberAsync(brand, "catalog", "edit");
        await editor.SendExpectingAsync(HttpMethod.Get, $"{Path}?sort=sold_desc", null, HttpStatusCode.Forbidden);
        await editor.SendExpectingAsync(HttpMethod.Get, $"{Path}/{dal.Id()}/neighbours?sort=sold", null, HttpStatusCode.Forbidden);
        var theirs = (await editor.GetExpectingOkAsync($"{Path}?sort=stock")).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(expected["stock"], theirs.Select(i => i.Text("name")));
        Assert.All(theirs, i => Assert.Equal(JsonValueKind.Null, i.GetProperty("sold30Days").ValueKind));
    }

    [IntegrationFact]
    public async Task WhatsMissingIsOnlyWhatTheBrandNeeds()
    {
        var brand = await factory.CreateBrandAsync("daily-missing");
        async Task SaysAsync(string sells, string? gst) => await IntegrationDatabase.ExecuteAsync("""
            update public.organizations
            set gst_type = @gst, tax_id = case when @gst = 'registered' then tax_id end,
                onboarding_details = jsonb_set(coalesce(onboarding_details, '{}'), '{sells}', @sells::jsonb)
            where id = @id
            """, ("gst", (object?)gst ?? DBNull.Value), ("sells", sells), ("id", brand.OrganizationId));
        await AddAsync(brand, "Honey", Size("250 g", 300));
        await brand.Client.PostExpectingAsync(Path, new
        {
            name = "Turmeric", optionNames = new[] { "Pack size" }, sizes = new[] { Size("100 g", 80) },
            taxRatePercent = 5m, hsnSacCode = "0910", food = new { vegMark = "veg" },
        }, HttpStatusCode.Created);
        await brand.Client.PostExpectingAsync(Path, new
        {
            name = "Salt", optionNames = new[] { "Pack size" }, sizes = new[] { Size("1 kg", 20) }, hsnSacCode = "2501", food = new { notNeeded = true },
        }, HttpStatusCode.Created);
        await AddAsync(brand, "T-shirt", Size("M", 499));
        await brand.Client.PostExpectingAsync(
            Path, new { name = "Dal, loose", looseUnit = "g", taxRatePercent = 0m, sizes = new[] { new { unitPrice = 150m } } }, HttpStatusCode.Created);

        // Food and clothes: what's weighed is food. Loose food has no label.
        await SaysAsync("""["food", "fashion"]""", "registered");
        var counts = (await brand.Client.GetExpectingOkAsync(Path)).GetProperty("counts");
        Assert.Equal((3, 3, 1), (counts.GetProperty("needsTaxRate").GetInt32(), counts.GetProperty("needsHsn").GetInt32(), counts.GetProperty("needsFood").GetInt32()));
        Assert.Equal(["Honey", "Salt", "T-shirt"], await NamesAsync(brand.Client, "needsTaxRate=true"));
        Assert.Equal(["Dal, loose", "Honey", "T-shirt"], await NamesAsync(brand.Client, "needsHsn=true"));
        Assert.Equal(["Honey"], await NamesAsync(brand.Client, "needsFood=true"));
        Assert.Equal(["Honey", "T-shirt"], await NamesAsync(brand.Client, "needsHsn=true&needsTaxRate=true"));

        // A food brand's every pack is food, and a brand that never said is asked about what's weighed.
        await SaysAsync("""["food"]""", "unregistered");
        counts = (await brand.Client.GetExpectingOkAsync(Path)).GetProperty("counts");
        Assert.Equal(JsonValueKind.Null, counts.GetProperty("needsTaxRate").ValueKind);
        Assert.Equal(JsonValueKind.Null, counts.GetProperty("needsHsn").ValueKind);
        Assert.Equal(["Honey", "T-shirt"], await NamesAsync(brand.Client, "needsFood=true"));
        await SaysAsync("[]", null);
        Assert.Equal(["Honey"], await NamesAsync(brand.Client, "needsFood=true"));
        await SaysAsync("""["beauty"]""", null);
        Assert.Equal(0, (await brand.Client.GetExpectingOkAsync(Path)).GetProperty("counts").GetProperty("needsFood").GetInt32());

        // Once it's filled in, Next goes on from the same place.
        await SaysAsync("""["food"]""", null);
        var honey = (await brand.Client.GetExpectingOkAsync($"{Path}?search=honey")).GetProperty("items")[0].Id();
        var beside = await brand.Client.GetExpectingOkAsync($"{Path}/{honey}/neighbours?needsFood=true");
        Assert.Equal("T-shirt", beside.GetProperty("next").Text("name"));
    }

    [IntegrationFact]
    public async Task ManyPricesChangeTogetherAndUndoPutsThemBackToThePaisa()
    {
        var brand = await factory.CreateBrandAsync("daily-prices");
        var honey = await AddAsync(brand, "Honey", Size("250 g", 299.5m, 325), Size("500 g", 549, 600, salePrice: 499), Size("1 kg", 999));
        var dal = await brand.Client.PostExpectingAsync(
            Path, new { name = "Dal, loose", looseUnit = "g", sizes = new[] { new { unitPrice = 150m } } }, HttpStatusCode.Created);
        var before = await PricesNowAsync(brand);
        var (small, half, kilo) = (Sizes(honey)[0], Sizes(honey)[1], Sizes(honey)[2]);

        // The offer keeps its own price, and nothing loose has an MRP.
        var changed = await PricesAsync(
            brand.Client, Price(small, 314.48m, 341.25m), Price(half, 576, 630), Price(kilo, 999), Price(Sizes(dal)[0], 157.5m, 999));
        Assert.Equal((2, 3), (changed.GetProperty("changed").GetInt32(), changed.GetProperty("prices").GetInt32()));
        Assert.Empty(changed.GetProperty("skipped").EnumerateArray());
        Assert.Equal(
            "Dal, loose 157.50 - -\nHoney, 1 kg 999.00 - -\nHoney, 250 g 314.48 341.25 -\nHoney, 500 g 576.00 630.00 499.00", await PricesNowAsync(brand));

        var undone = await brand.Client.PostExpectingAsync($"{Path}/changes", new { changes = changed.GetProperty("undo") }, HttpStatusCode.OK);
        Assert.Equal(3, undone.GetProperty("prices").GetInt32());
        Assert.Equal(before, await PricesNowAsync(brand));
        Assert.Equal(["undo", "several", "form"], (await HistoryAsync(brand.Client, honey.Id())).Select(h => h.Text("source")));
    }

    [IntegrationFact]
    public async Task APriceSomeoneElseChangedOrThatCantBeIsLeftAloneAndNamed()
    {
        var brand = await factory.CreateBrandAsync("daily-skip");
        var honey = await AddAsync(
            brand, "Honey", Size("250 g", 299, 325), Size("500 g", 549, 600, salePrice: 499), Size("1 kg", 999, 1100), Size("5 kg", 4500));
        var (small, half, kilo, big) = (Sizes(honey)[0], Sizes(honey)[1], Sizes(honey)[2], Sizes(honey)[3]);
        // An offer that's long over doesn't stand in the way.
        await IntegrationDatabase.ExecuteAsync(
            "update public.products set sale_price = 4000, sale_starts_on = current_date - 40, sale_ends_on = current_date - 30 where id = @id", ("id", big.Id()));
        await PricesAsync(brand.Client, Price(small, 305, 325));

        var changed = await PricesAsync(
            brand.Client, Price(small, 314, 341), Price(half, 499, 600), Price(kilo, 1200, 1100), Price(big, 3900));
        Assert.Equal((1, 1), (changed.GetProperty("changed").GetInt32(), changed.GetProperty("prices").GetInt32()));
        Assert.Equal(
            [
                ("Honey, 1 kg", "The price can't be above the MRP."),
                ("Honey, 250 g", "Someone else changed its price. Check it and try again."),
                ("Honey, 500 g", "Its offer isn't below this price. End the offer first, or set a higher price."),
            ],
            changed.GetProperty("skipped").EnumerateArray().Select(s => (s.Text("name"), s.Text("reason"))).Order());
        Assert.Equal(
            "Honey, 1 kg 999.00 1100.00 -\nHoney, 250 g 305.00 325.00 -\nHoney, 5 kg 3900.00 - -\nHoney, 500 g 549.00 600.00 499.00", await PricesNowAsync(brand));

        // Undo leaves what someone changed after it, and says so.
        await PricesAsync(brand.Client, new { id = big.Id(), price = 3950m, priceSeen = 3900m });
        var undone = await brand.Client.PostExpectingAsync($"{Path}/changes", new { changes = changed.GetProperty("undo") }, HttpStatusCode.OK);
        Assert.Equal(0, undone.GetProperty("prices").GetInt32());
        Assert.Equal("Honey, 5 kg", undone.GetProperty("skipped")[0].Text("name"));
    }

    [IntegrationFact]
    public async Task PricesThatMakeNoSenseAreRefusedWhole()
    {
        var brand = await factory.CreateBrandAsync("daily-wrong");
        var honey = await AddAsync(brand, "Honey", Size("250 g", 299, 325), Size("500 g", 549));
        var (small, half) = (Sizes(honey)[0], Sizes(honey)[1]);
        var before = await PricesNowAsync(brand);
        foreach (var (prices, field) in new (object[], string)[]
        {
            ([Price(half, 500), Price(small, 0)], "Changes[0].Prices[1].Price"),
            ([Price(half, -1)], "Changes[0].Prices[0].Price"),
            ([Price(half, 500, 0)], "Changes[0].Prices[0].Mrp"),
            ([new { id = half.Id(), price = 500m }], "Changes[0].Prices[0].PriceSeen"),
            ([new { id = half.Id(), priceSeen = 549m }], "Changes[0].Prices[0].Price"),
            ([Price(half, 500), Price(half, 501)], "Changes[0].Prices[1].Id"),
            ([], "Changes[0].Prices"),
        })
        {
            var refused = await brand.Client.PostExpectingAsync($"{Path}/changes", new { changes = new[] { new { prices } } }, HttpStatusCode.BadRequest);
            Assert.True(refused.GetProperty("errors").TryGetProperty(field, out _), $"{field} wasn't named in {refused}");
        }

        await brand.Client.PostExpectingAsync(
            $"{Path}/changes", new { changes = new[] { new { ids = new[] { honey.Id() }, prices = new[] { Price(half, 500) } } } }, HttpStatusCode.BadRequest);

        // Another brand can't change them or learn that they exist, and someone who may only look can't either.
        var other = await factory.CreateBrandAsync("daily-wrong-other");
        var nothing = await PricesAsync(other.Client, Price(half, 1));
        Assert.Equal((0, 0), (nothing.GetProperty("changed").GetInt32(), nothing.GetProperty("skipped").GetArrayLength()));
        using var viewer = await factory.MemberAsync(brand, "catalog", "view");
        await viewer.PostExpectingAsync($"{Path}/changes", new { changes = new[] { new { prices = new[] { Price(half, 1) } } } }, HttpStatusCode.Forbidden);
        Assert.Equal(before, await PricesNowAsync(brand));
    }

    [IntegrationFact]
    public async Task HistorySaysWhoChangedWhatWhereverItWasChanged()
    {
        var brand = await factory.CreateBrandAsync("daily-history");
        var honey = await AddAsync(brand, "Honey", Size("250 g", 299, 325, unitCost: 180), Size("500 g", 549));
        var (small, half) = (Sizes(honey)[0], Sizes(honey)[1]);
        var start = Assert.Single(await HistoryAsync(brand.Client, honey.Id()));
        Assert.True(start.GetProperty("isNew").GetBoolean());
        Assert.True(start.GetProperty("isYou").GetBoolean());
        Assert.Equal("form", start.Text("source"));
        Assert.Equal(Today.ToString("yyyy-MM-dd"), start.Text("day"));

        // On its page, by someone else. Saving again without a change adds nothing.
        using var ravi = await factory.MemberAsync(brand, "catalog", "edit", "Ravi");
        async Task SaveAsync(HttpClient client, decimal? cost) => await client.SendExpectingAsync(HttpMethod.Put, $"{Path}/{honey.Id()}", new
        {
            name = "Forest honey",
            description = "Raw.",
            optionNames = new[] { "Pack size" },
            sizes = new[] { Size("250 g", 314, 325, small.Id(), cost), Size("500 g", 549, null, half.Id()) },
            version = (await client.GetExpectingOkAsync($"{Path}/{honey.Id()}")).Text("version"),
        }, HttpStatusCode.OK);
        await SaveAsync(ravi, null);
        await SaveAsync(ravi, null);
        var page = (await HistoryAsync(brand.Client, honey.Id()))[0];
        Assert.Equal(("form", "Ravi", false), (page.Text("source"), page.Text("name"), page.GetProperty("isYou").GetBoolean()));
        var changes = page.GetProperty("changes");
        Assert.Equal("""["Honey","Forest honey"]""", Compact(changes.GetProperty("fields").GetProperty("name")));
        Assert.Equal("""["description"]""", Compact(changes.GetProperty("texts")));
        var size = Assert.Single(changes.GetProperty("sizes").EnumerateArray().ToList());
        Assert.Equal(("250 g", "{\"price\":[299,314]}"), (size.Text("name"), Compact(size.GetProperty("fields"))));

        // Only the cost changed: shown to people who see costs, and not even a line for the others.
        await SaveAsync(brand.Client, 190);
        Assert.Equal("{\"cost\":[180,190]}", Compact((await HistoryAsync(brand.Client, honey.Id()))[0].GetProperty("changes").GetProperty("sizes")[0].GetProperty("fields")));
        var seen = await HistoryAsync(ravi, honey.Id());
        Assert.Equal(2, seen.Count);
        Assert.DoesNotContain(seen, h => h.GetRawText().Contains("cost", StringComparison.Ordinal));

        // The switch, several at once, a scan, a category and an import.
        await brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Path}/{honey.Id()}/stock", new { soldOut = true, sizeIds = new[] { half.Id() } }, HttpStatusCode.OK);
        var changed = await brand.Client.PostExpectingAsync($"{Path}/changes", new
        {
            changes = new object[] { new { ids = new[] { honey.Id() }, status = "hidden" }, new { ids = new[] { honey.Id() }, taxRatePercent = 5m } },
        }, HttpStatusCode.OK);
        await brand.Client.PostExpectingAsync($"{Path}/changes", new { changes = changed.GetProperty("undo") }, HttpStatusCode.OK);
        await brand.Client.SendExpectingAsync(HttpMethod.Put, $"/api/v1/stock/sizes/{half.Id()}/barcode", new { barcode = "8901234567894" }, HttpStatusCode.OK);
        var gifts = (await brand.Client.PostExpectingAsync(
            "/api/v1/storefront/categories", new { name = "Gifts", publishShiso = true, publishBranded = false, groupIds = new[] { honey.Id() } }, HttpStatusCode.OK)).Id();
        await brand.Client.SendExpectingAsync(
            HttpMethod.Patch, $"/api/v1/storefront/categories/{gifts}",
            new { name = "Gift ideas", publishShiso = true, publishBranded = false, groupIds = new[] { honey.Id() } }, HttpStatusCode.NoContent);
        await brand.Client.SendExpectingAsync(HttpMethod.Delete, $"/api/v1/storefront/categories/{gifts}", null, HttpStatusCode.NoContent);
        var import = (await brand.Client.PostExpectingAsync(
            "/api/v1/product-imports", new { source = "spreadsheet", fileName = "prices.xlsx" }, HttpStatusCode.Created)).Id();
        await brand.Client.PostExpectingAsync($"/api/v1/product-imports/{import}/products", new
        {
            groupId = honey.Id(),
            product = new
            {
                name = "Forest honey", description = "Raw.", optionNames = new[] { "Pack size" }, status = "on_sale",
                version = (await brand.Client.GetExpectingOkAsync($"{Path}/{honey.Id()}")).Text("version"),
                sizes = new[] { Size("250 g", 320, 325, small.Id()), Size("500 g", 549, null, half.Id()) },
            },
        }, HttpStatusCode.OK);

        var all = await HistoryAsync(brand.Client, honey.Id());
        Assert.Equal(
            ["spreadsheet", "several", "several", "scan", "undo", "several", "form"], all.Take(7).Select(h => h.Text("source")));
        string Line(int i) => Compact(all[i].GetProperty("changes"));
        Assert.Contains("\"price\":[314,320]", Line(0), StringComparison.Ordinal);
        Assert.Contains("\"categories\":[[\"Gift ideas\"],[]]", Line(1), StringComparison.Ordinal);
        Assert.Contains("\"categories\":[[],[\"Gifts\"]]", Line(2), StringComparison.Ordinal);
        Assert.Contains("\"barcode\":[null,\"8901234567894\"]", Line(3), StringComparison.Ordinal);
        Assert.Contains("\"status\":[\"on_sale\",\"hidden\"]", Line(5), StringComparison.Ordinal);
        Assert.Contains("\"tax_rate\":[null,5]", Line(5), StringComparison.Ordinal);
        Assert.Contains("\"sold_out\":[false,true]", Line(6), StringComparison.Ordinal);

        var other = await factory.CreateBrandAsync("daily-history-other");
        await other.Client.SendExpectingAsync(HttpMethod.Get, $"{Path}/{honey.Id()}/changes", null, HttpStatusCode.NotFound);

        // A product from before history was kept has none, and that's not an error.
        await IntegrationDatabase.ExecuteAsync("delete from public.product_changes where group_id = @id", ("id", honey.Id()));
        Assert.Empty(await HistoryAsync(brand.Client, honey.Id()));
    }

    private static string Compact(JsonElement json) => JsonSerializer.Serialize(json);

    [IntegrationFact]
    public async Task TwoPeopleChangingTheSamePricesTakeTurns()
    {
        var brand = await factory.CreateBrandAsync("daily-race");
        var products = new List<JsonElement>();
        for (var i = 0; i < 6; i++)
        {
            products.Add(await AddAsync(brand, $"Jar {i}", Size("250 g", 200), Size("500 g", 400)));
        }

        // The same sizes in opposite order, and a switch on the same products at the same time.
        var sizes = products.SelectMany(Sizes).ToArray();
        var answers = await Task.WhenAll(
            PricesAsync(brand.Client, [.. sizes.Select(s => Price(s, 250))]),
            PricesAsync(brand.Client, [.. sizes.Reverse().Select(s => Price(s, 260))]),
            brand.Client.PostExpectingAsync(
                $"{Path}/changes", new { changes = new[] { new { ids = products.Select(p => p.Id()).Reverse(), soldOut = true } } }, HttpStatusCode.OK));
        Assert.Equal([0, 12], answers.Take(2).Select(a => a.GetProperty("prices").GetInt32()).Order());
        Assert.Equal(1, await IntegrationDatabase.ScalarAsync<long>(
            "select count(distinct unit_price) from public.products where organization_id = @id", brand.OrganizationId));
        Assert.Equal(2, (await HistoryAsync(brand.Client, products[0].Id())).Count(h => h.Text("source") == "several"));
    }
}
