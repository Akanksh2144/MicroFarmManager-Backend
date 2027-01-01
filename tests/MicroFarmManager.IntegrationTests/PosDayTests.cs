using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.PosDesks;

namespace MicroFarmManager.IntegrationTests;

/// <summary>A counter's day: that the cash in the drawer always adds up, whoever counts it and whenever it reaches us.</summary>
[Collection(ApiCollection.Name)]
public sealed class PosDayTests(ApiFactory factory)
{
    private const string Days = "/api/v1/pos-days";

    [IntegrationFact]
    public async Task ADayAddsUpFromStartToClose()
    {
        var desk = await factory.DeskAsync("day-full");
        var start = await desk.Device.GetExpectingOkAsync($"{Pos}/start");
        Assert.Equal(desk.CounterId, start.GetProperty("counterId").GetGuid());
        Assert.True(IsNull(start, "day") && IsNull(start, "lastClose"));
        Assert.Equal(0, (await desk.Brand.Client.GetExpectingOkAsync(Days)).GetProperty("items").GetArrayLength());

        // Sold before anyone started the day, so it's in none.
        var next = await SellAsync(desk, desk.NextBill, 70m, Cash(70m));
        var opened = await PostAsync(desk, "", new { id = Guid.NewGuid(), openingCash = 1500 });
        var day = opened.GetProperty("day");
        Assert.Equal(("Asha", 1500m, 0), (day.Text("openedBy"), Money(day, "openingCash"), day.GetProperty("cash").GetArrayLength()));

        next = await SellAsync(desk, next, 450m, [new { method = "cash", amount = 450, cashGiven = 500 }]);
        next = await SellAsync(desk, next, 300m, [new { method = "cash", amount = 100 }, new { method = "upi", amount = 200 }]);
        next = await SellAsync(desk, next, 90m, [new { method = "card", amount = 90 }], ("discount", new { amount = 10 }));
        var id = day.Id();
        await PostAsync(desk, $"/{id}/cash", new { id = Guid.NewGuid(), kind = "out", amount = 40.50m, reason = " Milk for tea " });
        var mistake = Guid.NewGuid();
        await PostAsync(desk, $"/{id}/cash", new { id = mistake, kind = "out", amount = 4000, reason = "Typed wrong" });
        var now = await PostAsync(desk, $"/{id}/cash", new { id = Guid.NewGuid(), kind = "in", amount = 100, reason = "Change" });
        Assert.Equal(["out 40.50 Milk for tea Asha", "out 4000.00 Typed wrong Asha", "in 100.00 Change Asha"],
            now.GetProperty("day").GetProperty("cash").EnumerateArray().Select(c => $"{c.Text("kind")} {c.Text("amount")} {c.Text("reason")} {c.Text("by")}"));
        now = await PostAsync(desk, $"/{id}/cash/{mistake}/remove", new { });
        Assert.Equal(2, now.GetProperty("day").GetProperty("cash").GetArrayLength());
        // The device isn't told what should be there until somebody has counted.
        Assert.DoesNotContain("expected", (await desk.Device.GetExpectingOkAsync($"{Pos}/start")).ToString(), StringComparison.OrdinalIgnoreCase);

        // 1500 + 450 + 100 + 100 - 40.50
        var first = await PostAsync(desk, $"/{id}/count", new { id = Guid.NewGuid(), counted = 2100 });
        Assert.Equal((2109.50m, 2100m, -9.50m), (Money(first, "expected"), Money(first, "counted"), Money(first, "difference")));
        Assert.Equal((3, 840m, 550m, 200m, 90m, 0m, 10m), Sales(first.GetProperty("sales")));
        Assert.Equal((1500m, 100m, 40.50m), (Money(first, "openingCash"), Money(first, "cashIn"), Money(first, "cashOut")));
        Assert.True(IsNull(first, "closedAt"));

        var count = Guid.NewGuid();
        var second = await PostAsync(desk, $"/{id}/count", new { id = count, counted = 2109.50m });
        Assert.Equal(0m, Money(second, "difference"));
        var closed = await PostAsync(desk, $"/{id}/close", new { countId = count, left = 1500, note = " A coin was under the tray " });
        Assert.Equal(("Asha", 1500m, "A coin was under the tray", 2109.50m),
            (closed.Text("closedBy"), Money(closed, "left"), closed.Text("note"), Money(closed, "counted")));

        start = await desk.Device.GetExpectingOkAsync($"{Pos}/start");
        Assert.True(IsNull(start, "day"));
        Assert.Equal(1500m, Money(start.GetProperty("lastClose"), "left"));

        // What's sold after it isn't in it, and the next day starts from there.
        next = await SellAsync(desk, next, 25m, Cash(25m));
        await PostAsync(desk, "", new { id = Guid.NewGuid(), openingCash = 1525 });
        await SellAsync(desk, next, 30m, Cash(30m));

        var list = await desk.Brand.Client.GetExpectingOkAsync(Days);
        Assert.Equal([(1, 30m, 1555m), (3, 840m, 2109.50m)],
            list.GetProperty("items").EnumerateArray().Select(d => (d.GetProperty("sales").GetInt32(), Money(d, "taken"), Money(d, "expected"))));
        Assert.Equal((true, 0m, "Counter 1"),
            (IsNull(list.GetProperty("items")[0], "difference"), Money(list.GetProperty("items")[1], "difference"), list.GetProperty("counters")[0].Text("name")));
        Assert.False(list.GetProperty("hasMore").GetBoolean());

        // The owner sees every count and what was taken off.
        var details = await desk.Brand.Client.GetExpectingOkAsync($"{Days}/{id}");
        Assert.Equal((1, 70m), (details.GetProperty("before").GetProperty("count").GetInt32(), Money(details.GetProperty("before"), "cash")));
        Assert.True(IsNull(details, "leftBefore"));
        Assert.Equal(["2100.00 of 2109.50", "2109.50 of 2109.50"],
            details.GetProperty("counts").EnumerateArray().Select(c => $"{c.Text("counted")} of {c.Text("expected")}"));
        var removed = details.GetProperty("cash").EnumerateArray().Single(c => c.Id() == mistake);
        Assert.Equal("Asha", removed.Text("removedBy"));
        var seller = Assert.Single(details.GetProperty("day").GetProperty("sellers").EnumerateArray());
        Assert.Equal(("Asha", 3, 840m, 10m), (seller.Text("name"), seller.GetProperty("count").GetInt32(), Money(seller, "taken"), Money(seller, "discount")));
        var today = await desk.Brand.Client.GetExpectingOkAsync($"{Days}/{list.GetProperty("items")[0].Id()}");
        Assert.Equal((1500m, 1, 25m), (Money(today, "leftBefore"), today.GetProperty("before").GetProperty("count").GetInt32(), Money(today.GetProperty("before"), "taken")));
    }

    [IntegrationFact]
    public async Task SentAgainOrTogetherNothingIsDoubled()
    {
        var desk = await factory.DeskAsync("day-twice");
        var starts = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => PostAsync(desk, "", new { id = Guid.NewGuid(), openingCash = 100 + i })));
        Assert.Single(starts.Select(s => s.GetProperty("day").Id()).Distinct());
        var id = starts[0].GetProperty("day").Id();

        var entry = new { id = Guid.NewGuid(), kind = "in", amount = 50, reason = "Change" };
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => PostAsync(desk, $"/{id}/cash", entry)));
        var count = new { id = Guid.NewGuid(), counted = 80.00m };
        var answers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => PostAsync(desk, $"/{id}/count", count)));
        Assert.All(answers, a => Assert.Equal(answers[0].ToString(), a.ToString()));
        var close = new { countId = count.id, left = 80 };
        var ends = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => PostAsync(desk, $"/{id}/close", close)));
        Assert.All(ends, e => Assert.Equal(ends[0].ToString(), e.ToString()));
        // A start whose answer was lost, sent again after the day is over, doesn't start another.
        var late = await PostAsync(desk, "", new { id, openingCash = 100 });
        Assert.True(IsNull(late, "day"));
        Assert.Equal((1L, 1L, 1L), (await CountAsync(desk, "pos_days"), await CountAsync(desk, "pos_cash_entries"), await CountAsync(desk, "pos_cash_counts")));
    }

    [IntegrationFact]
    public async Task ADayWithoutInternetIsSavedAsItWas()
    {
        var desk = await factory.DeskAsync("day-late");
        var morning = DateTimeOffset.UtcNow.AddHours(-12);
        var (id, count) = (Guid.NewGuid(), Guid.NewGuid());
        object Late(DateTimeOffset at, PosDesk? where = null) => new { staffId = desk.ManagerId, at, counterId = (where ?? desk).CounterId };

        await PostAsync(desk, "", new { id, openingCash = 200, late = Late(morning) });
        await PostAsync(desk, $"/{id}/cash", new { id = Guid.NewGuid(), kind = "out", amount = 20, reason = "Tea", late = Late(morning.AddHours(2)) });
        var counted = await PostAsync(desk, $"/{id}/count", new { id = count, counted = 280, late = Late(morning.AddHours(10)) });
        Assert.Equal((180m, 100m), (Money(counted, "expected"), Money(counted, "difference")));
        var closed = await PostAsync(desk, $"/{id}/close", new { countId = count, left = 200, late = Late(morning.AddHours(10.1)) });
        Assert.Equal(("Ravi", "Ravi"), (closed.Text("openedBy"), closed.Text("closedBy")));
        Assert.InRange((closed.GetProperty("closedAt").GetDateTimeOffset() - morning.AddHours(10)).Duration(), TimeSpan.Zero, TimeSpan.FromMilliseconds(1));

        // Its sale comes in after it was closed, and the cash turns out to be right.
        var sale = desk.Sale(desk.NextBill, 100m, [new { name = "Honey", unitPrice = 100, quantity = 1 }],
            ("offline", new { staffId = desk.SellerId, soldAt = morning.AddHours(5) }));
        sale.Remove("unlockId");
        await desk.SellAsync(sale);
        var details = await desk.Brand.Client.GetExpectingOkAsync($"{Days}/{id}");
        Assert.Equal((280m, 0m), (Money(details.GetProperty("day"), "expected"), Money(details.GetProperty("day"), "difference")));
        Assert.True(IsNull(details.GetProperty("counts")[0], "expected"));

        // Tea money from before it closed still counts. From after, there's no day for it.
        await PostAsync(desk, $"/{id}/cash", new { id = Guid.NewGuid(), kind = "out", amount = 5, reason = "Tea", late = Late(morning.AddHours(9)) });
        await RefusedAsync(desk, $"/{id}/cash", new { id = Guid.NewGuid(), kind = "out", amount = 5, reason = "Tea", late = Late(morning.AddHours(11)) }, "day_closed");
        Assert.Equal(5m, Money((await desk.Brand.Client.GetExpectingOkAsync($"{Days}/{id}")).GetProperty("day"), "difference"));

        // A clock that's ahead can't start a day tomorrow, and one that's behind can't start it before the last one closed.
        var ahead = await PostAsync(desk, "", new { id = Guid.NewGuid(), openingCash = 0, late = Late(DateTimeOffset.UtcNow.AddDays(1)) });
        Assert.True(ahead.GetProperty("day").GetProperty("openedAt").GetDateTimeOffset() <= DateTimeOffset.UtcNow.AddSeconds(5));
        var second = await factory.CounterAsync(desk.Brand, "Counter 2");
        foreach (var at in new[] { morning, morning.AddHours(-3) })
        {
            var (next, its) = (Guid.NewGuid(), Guid.NewGuid());
            var open = await PostAsync(second, "", new { id = next, openingCash = 0, late = Late(at, second) });
            await PostAsync(second, $"/{next}/count", new { id = its, counted = 0, late = Late(at, second) });
            await PostAsync(second, $"/{next}/close", new { countId = its, left = 0, late = Late(at, second) });
            Assert.True(open.GetProperty("day").GetProperty("openedAt").GetDateTimeOffset() >= morning.AddMilliseconds(-1));
        }
    }

    /// <summary>The internet came back after the device had checked their PIN itself, so they have no unlock but do see each answer.</summary>
    [IntegrationFact]
    public async Task SomebodyWhoUnlockedWithoutInternetCountsLikeAnyoneOnceItsBack()
    {
        var desk = await factory.DeskAsync("day-back");
        // The device's clock is an hour behind. What's done now is by ours.
        object Now() => new { staffId = desk.SellerId, at = DateTimeOffset.UtcNow.AddHours(-1), counterId = desk.CounterId, isNow = true };

        var id = (await PostAsync(desk, "", new { id = Guid.NewGuid(), openingCash = 100, late = Now() })).GetProperty("day").Id();
        await PostAsync(desk, $"/{id}/cash", new { id = Guid.NewGuid(), kind = "out", amount = 20, reason = "Tea", late = Now() });
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        Assert.Equal(-5m, Money(await PostAsync(desk, $"/{id}/count", new { id = first, counted = 75, late = Now() }), "difference"));

        // Something was sold since, so they're asked to count again.
        await SellAsync(desk, desk.NextBill, 30m, Cash(30m));
        await RefusedAsync(desk, $"/{id}/close", new { countId = first, left = 75, late = Now() }, "count_again");
        await PostAsync(desk, $"/{id}/count", new { id = second, counted = 110, late = Now() });
        var closed = await PostAsync(desk, $"/{id}/close", new { countId = second, left = 100, late = Now() });
        Assert.Equal((0m, "Asha"), (Money(closed, "difference"), closed.Text("closedBy")));
        Assert.InRange(DateTimeOffset.UtcNow - closed.GetProperty("openedAt").GetDateTimeOffset(), TimeSpan.FromSeconds(-5), TimeSpan.FromMinutes(5));

        var details = await desk.Brand.Client.GetExpectingOkAsync($"{Days}/{id}");
        Assert.Equal(["75.00 of 80.00", "110.00 of 110.00"],
            details.GetProperty("counts").EnumerateArray().Select(c => $"{c.Text("counted")} of {c.Text("expected")}"));
        // It's over now, whatever the device's clock says.
        await RefusedAsync(desk, $"/{id}/cash", new { id = Guid.NewGuid(), kind = "out", amount = 5, reason = "Tea", late = Now() }, "day_closed");
    }

    [IntegrationFact]
    public async Task ADeviceThatMovedStillSendsWhatItDidBefore()
    {
        var desk = await factory.DeskAsync("day-moved");
        var at = DateTimeOffset.UtcNow.AddMinutes(-30);
        var id = (await PostAsync(desk, "", new { id = Guid.NewGuid(), openingCash = 10, late = new { staffId = desk.SellerId, at, counterId = desk.CounterId } }))
            .GetProperty("day").Id();
        var moved = await factory.CounterAsync(desk.Brand, "Counter 2");
        var tea = new { id = Guid.NewGuid(), kind = "out", amount = 5, reason = "Tea", late = new { staffId = desk.SellerId, at = at.AddMinutes(5), counterId = desk.CounterId } };
        await PostAsync(moved, $"/{id}/cash", tea);
        Assert.Equal(5m, Money((await desk.Brand.Client.GetExpectingOkAsync($"{Days}/{id}")).GetProperty("day"), "cashOut"));

        // Once it's at a counter, it has nothing to say about another one.
        await RefusedAsync(moved, $"/{id}/cash",
            new { id = Guid.NewGuid(), kind = "out", amount = 5, reason = "Tea", late = new { staffId = desk.SellerId, at = DateTimeOffset.UtcNow, counterId = desk.CounterId } }, "no_day");
        await RefusedAsync(moved, $"/{id}/cash", new { id = Guid.NewGuid(), kind = "out", amount = 5, reason = "Tea" }, "no_day");
        await PostAsync(moved, "", new { id = Guid.NewGuid(), openingCash = 1, late = new { staffId = desk.SellerId, at = DateTimeOffset.UtcNow, counterId = desk.CounterId } });
        Assert.Equal(["Counter 1", "Counter 2"],
            (await desk.Brand.Client.GetExpectingOkAsync(Days)).GetProperty("items").EnumerateArray().Select(d => d.Text("counter")).Order());
    }

    [IntegrationFact]
    public async Task WhatIsntRightIsRefused()
    {
        var desk = await factory.DeskAsync("day-no");
        var other = await factory.DeskAsync("day-no-b");
        var id = (await PostAsync(desk, "", new { id = Guid.NewGuid(), openingCash = 100 })).GetProperty("day").Id();
        foreach (var opening in new object?[] { null, -1, 0.001m, 20_000_000 })
        {
            await PostAsync(other, "", new { id = Guid.NewGuid(), openingCash = opening }, HttpStatusCode.BadRequest);
        }

        await PostAsync(desk, $"/{id}/cash", new { id = Guid.NewGuid(), kind = "out", amount = 0, reason = "Tea" }, HttpStatusCode.BadRequest);
        await PostAsync(desk, $"/{id}/cash", new { id = Guid.NewGuid(), kind = "out", amount = 5, reason = "  " }, HttpStatusCode.BadRequest);
        await PostAsync(desk, $"/{id}/cash", new { id = Guid.NewGuid(), kind = "gone", amount = 5, reason = "Tea" }, HttpStatusCode.BadRequest);
        await PostAsync(desk, $"/{id}/cash", new { id = Guid.NewGuid(), kind = "out", amount = 5, reason = "Tea", late = new { staffId = other.SellerId, at = DateTimeOffset.UtcNow } },
            HttpStatusCode.BadRequest);
        await RefusedAsync(other, $"/{id}/count", new { id = Guid.NewGuid(), counted = 100 }, "no_day");
        await desk.Brand.Client.SendExpectingAsync(HttpMethod.Get, $"{Days}/{Guid.NewGuid()}", null, HttpStatusCode.NotFound);
        await other.Brand.Client.SendExpectingAsync(HttpMethod.Get, $"{Days}/{id}", null, HttpStatusCode.NotFound);

        // A sale after the count makes that count an old one.
        var count = Guid.NewGuid();
        await RefusedAsync(desk, $"/{id}/close", new { countId = count, left = 0 }, "count_again");
        await PostAsync(desk, $"/{id}/count", new { id = count, counted = 100 });
        await PostAsync(desk, $"/{id}/close", new { countId = count, left = 101 }, HttpStatusCode.BadRequest);
        await SellAsync(desk, desk.NextBill, 50m, Cash(50m));
        await RefusedAsync(desk, $"/{id}/close", new { countId = count, left = 0 }, "count_again");
        count = Guid.NewGuid();
        await PostAsync(desk, $"/{id}/count", new { id = count, counted = 150 });
        await PostAsync(desk, $"/{id}/cash", new { id = Guid.NewGuid(), kind = "out", amount = 5, reason = "Tea" });
        await RefusedAsync(desk, $"/{id}/close", new { countId = count, left = 0 }, "count_again");
        count = Guid.NewGuid();
        await PostAsync(desk, $"/{id}/count", new { id = count, counted = 145 });
        await PostAsync(desk, $"/{id}/close", new { countId = count, left = 0 });
        await RefusedAsync(desk, $"/{id}/count", new { id = Guid.NewGuid(), counted = 1 }, "day_closed");
        await RefusedAsync(desk, $"/{id}/close", new { countId = Guid.NewGuid(), left = 0 }, "day_closed");
        await RefusedAsync(desk, $"/{id}/cash", new { id = Guid.NewGuid(), kind = "out", amount = 5, reason = "Tea" }, "day_closed");

        // Locked, it does nothing. And only the device can start a day, and only the panel can read them all.
        await desk.Device.PostExpectingAsync($"{Pos}/lock", new { }, HttpStatusCode.NoContent);
        var locked = await PostAsync(desk, "", new { id = Guid.NewGuid(), openingCash = 1 }, HttpStatusCode.Forbidden);
        Assert.Equal("locked", locked.Text("code"));
        await desk.Brand.Client.PostExpectingAsync($"{Pos}/days", new { id = Guid.NewGuid(), openingCash = 1 }, HttpStatusCode.Unauthorized);
        await desk.Device.SendExpectingAsync(HttpMethod.Get, Days, null, HttpStatusCode.Unauthorized);
        await desk.Brand.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/organization/modules/pos", new { enabled = false }, HttpStatusCode.OK);
        await desk.Brand.Client.SendExpectingAsync(HttpMethod.Get, Days, null, HttpStatusCode.Forbidden);
    }

    [IntegrationFact]
    public async Task TheOwnerReadsManyDaysAPageAtATime()
    {
        var desk = await factory.DeskAsync("day-many");
        var second = await factory.CounterAsync(desk.Brand, "Counter 2");
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.pos_days (organization_id, counter_id, opened_at, opened_by, opening_cash, closed_at, closed_by, counted_cash, left_in_drawer)
            select @org, case when i % 2 = 0 then @a::uuid else @b::uuid end, now() - make_interval(days => i), @staff, i, now() - make_interval(days => i, hours => -8), @staff, i, 0
            from generate_series(1, 70) i
            """, ("org", desk.Brand.OrganizationId), ("a", desk.CounterId), ("b", second.CounterId), ("staff", desk.SellerId));
        var seen = new List<decimal>();
        string? before = null;
        for (var page = 1; page <= 3; page++)
        {
            var list = await desk.Brand.Client.GetExpectingOkAsync(before is null ? Days : $"{Days}?before={Uri.EscapeDataString(before)}");
            seen.AddRange(list.GetProperty("items").EnumerateArray().Select(d => Money(d, "expected")));
            Assert.Equal(page < 3, list.GetProperty("hasMore").GetBoolean());
            before = list.GetProperty("items").EnumerateArray().Last().Text("openedAt");
        }

        Assert.Equal(Enumerable.Range(1, 70).Select(i => (decimal)i), seen);
        var one = await desk.Brand.Client.GetExpectingOkAsync($"{Days}?counterId={second.CounterId}");
        Assert.All(one.GetProperty("items").EnumerateArray(), d => Assert.Equal("Counter 2", d.Text("counter")));
        Assert.Equal(2, one.GetProperty("counters").GetArrayLength());
    }

    /// <summary>Sells a one-off item and gives back the next bill number.</summary>
    private static async Task<string> SellAsync(PosDesk desk, string number, decimal total, object[] payments, params (string Key, object? Value)[] more)
    {
        var off = more.Any(m => m.Key == "discount") ? 10 : 0;
        return (await desk.SellAsync(desk.Sale(number, total, [new { name = "Jar", unitPrice = total + off, quantity = 1 }], [("payments", payments), .. more])))
            .Text("nextBillNumber");
    }

    private static object[] Cash(decimal amount) => [new { method = "cash", amount }];

    /// <summary>Sends what <paramref name="body"/> says, by whoever unlocked the device unless it was done without internet.</summary>
    private static Task<JsonElement> PostAsync(PosDesk desk, string path, object body, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var sent = JsonSerializer.SerializeToNode(body)!.AsObject();
        if (!sent.ContainsKey("late"))
        {
            sent["unlockId"] = desk.UnlockId;
        }

        return desk.Device.PostExpectingAsync($"{Pos}/days{path}", sent, expected);
    }

    private static async Task RefusedAsync(PosDesk desk, string path, object body, string code) =>
        Assert.Equal(code, (await PostAsync(desk, path, body, HttpStatusCode.Conflict)).Text("code"));

    private static (int, decimal, decimal, decimal, decimal, decimal, decimal) Sales(JsonElement s) =>
        (s.GetProperty("count").GetInt32(), Money(s, "taken"), Money(s, "cash"), Money(s, "upi"), Money(s, "card"), Money(s, "other"), Money(s, "discount"));

    private static bool IsNull(JsonElement element, string property) => element.GetProperty(property).ValueKind == JsonValueKind.Null;

    private static decimal Money(JsonElement element, string property) => element.GetProperty(property).GetDecimal();

    private static Task<long> CountAsync(PosDesk desk, string table) =>
        IntegrationDatabase.ScalarAsync<long>($"select count(*) from public.{table} where organization_id = @id", desk.Brand.OrganizationId);
}
