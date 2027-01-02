using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;

namespace MicroFarmManager.IntegrationTests;

/// <summary>Filling packs from a loose item: both counts move together, and undo puts both back.</summary>
[Collection(ApiCollection.Name)]
public sealed class FillPacksTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task BothCountsMoveTogetherAndUndoPutsThemBack()
    {
        var brand = await factory.CreateBrandAsync("fill-both");
        var dal = await LooseAsync(brand, "Toor dal, loose", 25_000, 120m);
        var half = await PackAsync(brand, "Toor dal", "500 g", 500, "g");
        await ReceiveAsync(brand, half, 4);

        var filled = await FillAsync(brand.Client, dal, half, 10, HttpStatusCode.OK, Today.AddDays(90));
        await AssertNumbersAsync(brand, dal, 20_000, 0, 20_000);
        await AssertNumbersAsync(brand, half, 14, 0, 14);
        var delivery = (await brand.Client.GetExpectingOkAsync($"/api/v1/stock/sizes/{half}")).GetProperty("deliveries").EnumerateArray().First();
        Assert.Equal(
            ("packed", 10, 60m, Today.ToString("yyyy-MM-dd"), Today.AddDays(90).ToString("yyyy-MM-dd"), true),
            (delivery.Text("kind"), delivery.GetProperty("units").GetInt32(), delivery.GetProperty("unitCost").GetDecimal(),
             delivery.Text("receivedOn"), delivery.Text("bestBy"), delivery.GetProperty("canUndo").GetBoolean()));

        // Each one's history says what happened on the other side.
        Assert.Equal(("packed", "", -5_000, "Toor dal, 500 g", 10), await LineAsync(brand, dal));
        Assert.Equal(("packed", "", 10, "Toor dal, loose", 5_000), await LineAsync(brand, half));
        Assert.Equal("", (await HistoryAsync(brand, half))[1].Text("otherSize"));

        await brand.Client.PostExpectingAsync($"/api/v1/stock/changes/{filled.Text("changeId")}/undo", new { }, HttpStatusCode.NoContent);
        await AssertNumbersAsync(brand, dal, 25_000, 0, 25_000);
        await AssertNumbersAsync(brand, half, 4, 0, 4);
        Assert.Equal(("undone", "packed", 5_000, "Toor dal, 500 g", 10), await LineAsync(brand, dal));
        Assert.Equal(("undone", "packed", -10, "Toor dal, loose", 5_000), await LineAsync(brand, half));
    }

    [IntegrationFact]
    public async Task ThePackFilledLastComesFirst()
    {
        var brand = await factory.CreateBrandAsync("fill-list");
        var dal = await LooseAsync(brand, "Toor dal, loose", 25_000);
        var oil = await LooseAsync(brand, "Groundnut oil, loose", 9_000, unit: "ml");
        var chana = await PackAsync(brand, "Chana dal", "1 kg", 1, "kg");
        var almonds = await PackAsync(brand, "Almonds", "250 g", 250, "g");
        var kilo = await PackAsync(brand, "Toor dal", "1 kg", 1, "kg");
        var twin = await PackAsync(brand, "Toor urad dal", "2 x 250 g", 250, "g", 2);
        var bottle = await PackAsync(brand, "Groundnut oil", "1 litre", 1, "l");
        await PackAsync(brand, "Gift box", "1 box", 1, "piece");
        await SizeAsync(brand, "Nobody typed a weight", null);
        var (off, removed) = (await PackAsync(brand, "Toor dal old", "1 kg", 1, "kg"), await PackAsync(brand, "Toor dal gone", "1 kg", 1, "kg"));
        await IntegrationDatabase.ExecuteAsync("""
            update public.products set is_active = false where id = @off;
            update public.product_groups set removed_at = now() where id = (select group_id from public.products where id = @removed)
            """, ("off", off), ("removed", removed));
        await ReceiveAsync(brand, kilo, 7);

        // Two words the same, then one, then none.
        var packs = await PacksAsync(brand, dal);
        Assert.Equal([kilo, twin, chana, almonds], Ids(packs));
        Assert.Equal(("Toor dal, 1 kg", true, 7, 1000m, ""), Said(packs[0]));
        Assert.Equal(("Toor urad dal, 2 x 250 g", false, 0, 500m, ""), Said(packs[1]));
        Assert.Equal([bottle], Ids(await PacksAsync(brand, oil)));
        Assert.Empty(await PacksAsync(brand, kilo));

        await FillAsync(brand.Client, dal, chana, 1, HttpStatusCode.OK);
        var last = await FillAsync(brand.Client, dal, almonds, 1, HttpStatusCode.OK);
        Assert.Equal([almonds, chana, kilo, twin], Ids(await PacksAsync(brand, dal)));
        Assert.All(await PacksAsync(brand, oil), p => Assert.Equal("", p.Text("lastFilledAt")));
        // A mistake that was undone isn't remembered.
        await brand.Client.PostExpectingAsync($"/api/v1/stock/changes/{last.Text("changeId")}/undo", new { }, HttpStatusCode.NoContent);
        Assert.Equal([chana, kilo, twin, almonds], Ids(await PacksAsync(brand, dal)));
    }

    [IntegrationFact]
    public async Task WhatCantBeFilledIsRefused()
    {
        var brand = await factory.CreateBrandAsync("fill-refused");
        var dal = await LooseAsync(brand, "Toor dal, loose", 5_000);
        var half = await PackAsync(brand, "Toor dal", "500 g", 500, "g");
        var litre = await PackAsync(brand, "Oil", "1 litre", 1, "l");

        var short_ = await FillAsync(brand.Client, dal, half, 11, HttpStatusCode.Conflict);
        Assert.Equal(("not_that_many", "There isn't enough for that many."), (short_.Text("code"), short_.Text("detail")));
        Assert.Equal("Type how many packs, from 1 to 1,000,000.", Error(await FillAsync(brand.Client, dal, half, 0, HttpStatusCode.BadRequest), "packs"));
        Assert.Equal("This date has passed, so it couldn't be sold.",
            Error(await FillAsync(brand.Client, dal, half, 1, HttpStatusCode.BadRequest, Today.AddDays(-1)), "bestBy"));
        Assert.Equal("Pick the pack.", Error(await FillAsync(brand.Client, dal, Guid.Empty, 1, HttpStatusCode.BadRequest), "packId"));
        Assert.Equal("That pack can't be filled from this.", (await FillAsync(brand.Client, dal, litre, 1, HttpStatusCode.BadRequest)).Text("detail"));
        await FillAsync(brand.Client, half, litre, 1, HttpStatusCode.BadRequest);

        // Another brand's items, both ways round.
        var other = await factory.CreateBrandAsync("fill-other");
        var theirs = await PackAsync(other, "Toor dal", "500 g", 500, "g");
        await FillAsync(brand.Client, dal, theirs, 1, HttpStatusCode.BadRequest);
        await FillAsync(other.Client, dal, theirs, 1, HttpStatusCode.NotFound);
        await other.Client.SendExpectingAsync(HttpMethod.Get, $"/api/v1/stock/sizes/{dal}/packs", null, HttpStatusCode.NotFound);

        // Someone who takes deliveries in can't.
        using var receives = await factory.MemberAsync(brand, "inventory", "view");
        await FillAsync(receives, dal, half, 1, HttpStatusCode.Forbidden);
        await receives.SendExpectingAsync(HttpMethod.Get, $"/api/v1/stock/sizes/{dal}/packs", null, HttpStatusCode.Forbidden);
        await AssertNumbersAsync(brand, dal, 5_000, 0, 5_000);
    }

    [IntegrationFact]
    public async Task TwoPeopleCantFillTheSameLastKilo()
    {
        var brand = await factory.CreateBrandAsync("fill-race");
        var dal = await LooseAsync(brand, "Toor dal, loose", 1_000);
        var (half, kilo) = (await PackAsync(brand, "Toor dal", "500 g", 500, "g"), await PackAsync(brand, "Toor dal big", "1 kg", 1, "kg"));
        var answers = await Task.WhenAll(
            brand.Client.PostAsync($"/api/v1/stock/sizes/{dal}/fill", Body(half, 2)),
            brand.Client.PostAsync($"/api/v1/stock/sizes/{dal}/fill", Body(kilo, 1)));
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], answers.Select(a => a.StatusCode).Order());
        await AssertNumbersAsync(brand, dal, 0, 0, 0);
        var toSell = new List<int>();
        foreach (var pack in new[] { half, kilo })
        {
            toSell.Add((await brand.Client.GetExpectingOkAsync($"/api/v1/stock/sizes/{pack}")).GetProperty("size").GetProperty("toSell").GetInt32());
        }

        Assert.Equal(answers[0].IsSuccessStatusCode ? [2, 0] : [0, 1], toSell);

        // Pressing twice sends the same key, so it's filled once.
        await ReceiveAsync(brand, dal, 2_000);
        var key = Guid.NewGuid().ToString();
        for (var i = 0; i < 2; i++)
        {
            using var again = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/stock/sizes/{dal}/fill") { Content = Body(kilo, 1) };
            again.Headers.Add("Idempotency-Key", key);
            (await brand.Client.SendAsync(again)).EnsureSuccessStatusCode();
        }

        await AssertNumbersAsync(brand, dal, 1_000, 0, 1_000);
    }

    [IntegrationFact]
    public async Task AWaitingOrderGetsThePacksAndRestockSeesHowFastItGoes()
    {
        var brand = await factory.CreateBrandAsync("fill-order");
        var dal = await LooseAsync(brand, "Toor dal, loose", 20_000);
        var kilo = await PackAsync(brand, "Toor dal", "1 kg", 1, "kg");
        await ReceiveAsync(brand, kilo, 1);
        var order = await OrderAsync(brand, await brand.CreateCustomerAsync(), (kilo, 3));
        await FillAsync(brand.Client, dal, kilo, 15, HttpStatusCode.OK);
        await AssertNumbersAsync(brand, kilo, 16, 3, 13);
        Assert.Equal("allocated", (await brand.Client.GetExpectingOkAsync($"/api/v1/orders/{order.Id()}")).Text("fulfillmentStatus"));

        // 15 kg in 20 days, and 5 kg left: 6 days.
        await IntegrationDatabase.ExecuteAsync(
            "update public.stock_changes set received_on = received_on - 19 where organization_id = @id and kind = 'packed'", ("id", brand.OrganizationId));
        var size = (await brand.Client.GetExpectingOkAsync($"/api/v1/stock/sizes/{dal}")).GetProperty("size");
        Assert.Equal((true, 6), (size.GetProperty("isLow").GetBoolean(), size.GetProperty("daysLeft").GetInt32()));
        Assert.Contains((await brand.Client.GetExpectingOkAsync("/api/v1/stock/restock")).EnumerateArray(), i => i.GetProperty("productId").GetGuid() == dal);
    }

    private static async Task<Guid> LooseAsync(TestFarm brand, string name, int stock, decimal? cost = null, string unit = "g") =>
        (await brand.Client.PostExpectingAsync("/api/v1/product-groups", new
        {
            name,
            looseUnit = unit,
            sizes = new[] { new { unitPrice = 128m, unitCost = cost, openingStock = stock } },
        }, HttpStatusCode.Created)).GetProperty("sizes")[0].Id();

    private static async Task<Guid> PackAsync(TestFarm brand, string name, string size, decimal netAmount, string netUnit, int packCount = 1)
    {
        var id = await SizeAsync(brand, name, size);
        await IntegrationDatabase.ExecuteAsync(
            "update public.products set net_amount = @amount, net_unit = @unit, pack_count = @count where id = @id",
            ("amount", netAmount), ("unit", netUnit), ("count", (short)packCount), ("id", id));
        return id;
    }

    private static System.Net.Http.Json.JsonContent Body(Guid packId, int packs) => System.Net.Http.Json.JsonContent.Create(new { packId, packs });

    private static Task<JsonElement> FillAsync(HttpClient client, Guid loose, Guid packId, int packs, HttpStatusCode expected, DateOnly? bestBy = null) =>
        client.PostExpectingAsync($"/api/v1/stock/sizes/{loose}/fill", new { packId, packs, bestBy }, expected);

    private static async Task<List<JsonElement>> PacksAsync(TestFarm brand, Guid loose) =>
        [.. (await brand.Client.GetExpectingOkAsync($"/api/v1/stock/sizes/{loose}/packs")).GetProperty("items").EnumerateArray()];

    private static IEnumerable<Guid> Ids(List<JsonElement> packs) => packs.Select(p => p.GetProperty("productId").GetGuid());

    private static (string, bool, int, decimal, string) Said(JsonElement pack) =>
        (pack.Text("name"), pack.GetProperty("countsStock").GetBoolean(), pack.GetProperty("inHand").GetInt32(), pack.GetProperty("holds").GetDecimal(), pack.Text("lastFilledAt"));

    private static async Task<List<JsonElement>> HistoryAsync(TestFarm brand, Guid size) =>
        [.. (await brand.Client.GetExpectingOkAsync($"/api/v1/stock/sizes/{size}/history")).GetProperty("items").EnumerateArray()];

    private static async Task<(string, string, int, string, int)> LineAsync(TestFarm brand, Guid size)
    {
        var line = (await HistoryAsync(brand, size))[0];
        return (line.Text("kind"), line.Text("undoneKind"), line.GetProperty("units").GetInt32(), line.Text("otherSize"), line.GetProperty("otherUnits").GetInt32());
    }

    private static string? Error(JsonElement answer, string field) => answer.GetProperty("errors").GetProperty(field)[0].GetString();
}
