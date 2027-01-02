using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;

namespace MicroFarmManager.IntegrationTests;

/// <summary>A brand's own riders: the cash they hold, handing it over, and the days they worked.</summary>
public sealed partial class DeliveryDayTests
{
    [IntegrationFact]
    public async Task CashTakenAtTheDoorIsWithTheRiderUntilTheyHandItOver()
    {
        var shop = await OpenAsync("rider-cash");
        Assert.Equal((0m, 0, 0), Row(await shop.RidersAsync(), shop.Ravi));
        var first = await shop.DeliverAsync(shop.Morning, "cash");
        var second = await shop.DeliverAsync(shop.Evening, "cash");
        await shop.DeliverAsync(shop.Evening, "upi");

        // Only the cash, whoever pressed the button.
        var riders = await shop.RidersAsync();
        Assert.Equal((200m, 2, 1), Row(riders, shop.Ravi));
        Assert.Equal(200m, riders.GetProperty("holds").GetDecimal());
        var ravi = await shop.RiderAsync(shop.Ravi);
        Assert.Equal([second, first], ravi.GetProperty("cash").EnumerateArray().Select(c => c.GetProperty("orderId").GetGuid()));
        Assert.Equal(("Asha", 100m), (ravi.GetProperty("cash")[0].Text("customer"), ravi.GetProperty("cash")[0].GetProperty("stillHas").GetDecimal()));
        Assert.Equal("Ravi", (await shop.Brand.Client.GetExpectingOkAsync($"/api/v1/orders/{first}/payments")).GetProperty("payments")[0].Text("takenBy"));
        Assert.Equal(200m, Assert.Single((await shop.DayAsync(Today)).GetProperty("riders").EnumerateArray(), r => r.Id() == shop.Ravi).GetProperty("holds").GetDecimal());

        foreach (var (body, field) in new (object, string)[]
        {
            (new { counted = 160 }, "held"),
            (new { held = 200 }, "counted"),
            (new { held = 200, counted = 160 }, "note"),
            (new { held = 200, counted = 220 }, "note"),
            (new { held = 200, counted = 160, keeps = 50 }, "keeps"),
            (new { held = 200, counted = 0, keeps = 200 }, "counted"),
            (new { held = 200, counted = 160.005, note = "x" }, "counted"),
        })
        {
            Assert.True((await shop.PostAsync($"riders/{shop.Ravi}/cash", body, HttpStatusCode.BadRequest)).GetProperty("errors").TryGetProperty(field, out _), field);
        }

        var stale = await shop.PostAsync($"riders/{shop.Ravi}/cash", new { held = 300, counted = 300 }, HttpStatusCode.Conflict);
        Assert.Equal(("cash_changed", 200m), (stale.Text("code"), stale.GetProperty("holds").GetDecimal()));

        // 40 short, and then they hold nothing.
        var taken = await shop.PostAsync($"riders/{shop.Ravi}/cash", new { held = 200, counted = 160, note = "Gave too much change" }, HttpStatusCode.OK);
        Assert.Equal(0m, taken.GetProperty("holds").GetDecimal());
        ravi = await shop.RiderAsync(shop.Ravi);
        Assert.Equal(0m, ravi.GetProperty("rider").GetProperty("holds").GetDecimal());
        Assert.Empty(ravi.GetProperty("cash").EnumerateArray());
        var handover = Assert.Single(ravi.GetProperty("handovers").EnumerateArray());
        Assert.Equal((200m, 160m, 40m, 0m, "Gave too much change", false),
            (handover.GetProperty("held").GetDecimal(), handover.GetProperty("counted").GetDecimal(), handover.GetProperty("short").GetDecimal(),
                handover.GetProperty("kept").GetDecimal(), handover.Text("note"), handover.GetProperty("receivedBy").ValueKind == JsonValueKind.Null));
        Assert.Equal("nothing_held", (await shop.PostAsync($"riders/{shop.Ravi}/cash", new { held = 200, counted = 200 }, HttpStatusCode.Conflict)).Text("code"));
        Assert.Equal(JsonValueKind.String, Of(await shop.RidersAsync(), shop.Ravi, "lastHandover").ValueKind);
    }

    [IntegrationFact]
    public async Task AHandoverCanLeaveChangeWithTheRiderAndTheNewestCanBeUndone()
    {
        var shop = await OpenAsync("rider-undo");
        await shop.DeliverAsync(shop.Morning, "cash");
        var newer = await shop.DeliverAsync(shop.Morning, "cash");
        var first = await shop.PostAsync($"riders/{shop.Ravi}/cash", new { held = 200, counted = 150, keeps = 50 }, HttpStatusCode.OK);
        Assert.Equal(50m, first.GetProperty("holds").GetDecimal());
        var left = Assert.Single((await shop.RiderAsync(shop.Ravi)).GetProperty("cash").EnumerateArray());
        Assert.Equal((newer, 100m, 50m), (left.GetProperty("orderId").GetGuid(), left.GetProperty("amount").GetDecimal(), left.GetProperty("stillHas").GetDecimal()));

        var second = await shop.PostAsync($"riders/{shop.Ravi}/cash", new { held = 50, counted = 60, note = "A customer gave more" }, HttpStatusCode.OK);
        Assert.Equal("not_newest", (await shop.PostAsync($"riders/{shop.Ravi}/cash/{first.Id()}/undo", new { }, HttpStatusCode.Conflict)).Text("code"));
        await shop.PostAsync($"riders/{shop.Ravi}/cash/{second.Id()}/undo", new { }, HttpStatusCode.NoContent);
        await shop.PostAsync($"riders/{shop.Ravi}/cash/{second.Id()}/undo", new { }, HttpStatusCode.NoContent);
        await shop.PostAsync($"riders/{shop.Ravi}/cash/{first.Id()}/undo", new { }, HttpStatusCode.NoContent);
        var ravi = await shop.RiderAsync(shop.Ravi);
        Assert.Equal(200m, ravi.GetProperty("rider").GetProperty("holds").GetDecimal());
        Assert.Equal(JsonValueKind.Null, ravi.GetProperty("rider").GetProperty("lastHandover").ValueKind);
        // What was undone stays to be seen.
        Assert.All(ravi.GetProperty("handovers").EnumerateArray(), h => Assert.Equal(JsonValueKind.String, h.GetProperty("undoneAt").ValueKind));
        await shop.PostAsync($"riders/{shop.Suresh}/cash/{first.Id()}/undo", new { }, HttpStatusCode.NotFound);

        // Staff counted against 100. What came in meanwhile stays with him, and isn't called missing. Paise need no word.
        var third = await shop.PostAsync($"riders/{shop.Ravi}/cash", new { held = 100.5, counted = 100 }, HttpStatusCode.OK);
        Assert.Equal(99.5m, third.GetProperty("holds").GetDecimal());
        var handover = (await shop.RiderAsync(shop.Ravi)).GetProperty("handovers")[0];
        Assert.Equal((0.5m, 0m), (handover.GetProperty("short").GetDecimal(), handover.GetProperty("kept").GetDecimal()));
    }

    [IntegrationFact]
    public async Task CashOnTheWrongPersonMovesUntilItIsHandedOver()
    {
        var shop = await OpenAsync("rider-move");
        var order = await shop.DeliverAsync(shop.Morning, "cash");
        var payment = (await shop.RiderAsync(shop.Ravi)).GetProperty("cash")[0].GetProperty("paymentId").GetGuid();
        Task<JsonElement> MoveAsync(Guid? from, Guid? to, HttpStatusCode expected) =>
            shop.Brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Deliveries}/riders/cash/{payment}", new { from, to }, expected);

        await MoveAsync(shop.Ravi, shop.Ravi, HttpStatusCode.BadRequest);
        await MoveAsync(shop.Ravi, Guid.NewGuid(), HttpStatusCode.BadRequest);
        Assert.Equal("cash_changed", (await MoveAsync(shop.Suresh, null, HttpStatusCode.Conflict)).Text("code"));
        await MoveAsync(shop.Ravi, shop.Suresh, HttpStatusCode.NoContent);
        await MoveAsync(shop.Suresh, null, HttpStatusCode.NoContent);
        Assert.Equal(0m, (await shop.RidersAsync()).GetProperty("holds").GetDecimal());
        await MoveAsync(null, shop.Ravi, HttpStatusCode.NoContent);
        var moves = (await shop.Brand.Client.GetExpectingOkAsync($"/api/v1/orders/{order}")).GetProperty("history").EnumerateArray().Where(e => e.Text("kind") == "cash_moved").ToList();
        Assert.Equal(3, moves.Count);
        Assert.Contains(moves, e => e.GetProperty("detail") is var d && d.TryGetProperty("from", out var from) && from.GetString() == "Ravi"
            && d.TryGetProperty("to", out var to) && to.GetString() == "Suresh");

        await shop.PostAsync($"riders/{shop.Ravi}/cash", new { held = 100, counted = 100 }, HttpStatusCode.OK);
        Assert.Equal("handed_over", (await MoveAsync(shop.Ravi, null, HttpStatusCode.Conflict)).Text("code"));
    }

    [IntegrationFact]
    public async Task TheSameCashIsTakenOnceWhenTwoPeopleCountIt()
    {
        var shop = await OpenAsync("rider-race");
        await shop.DeliverAsync(shop.Morning, "cash");
        await shop.DeliverAsync(shop.Morning, "cash");
        var payments = (await shop.RiderAsync(shop.Ravi)).GetProperty("cash").EnumerateArray().Select(c => c.GetProperty("paymentId").GetGuid()).ToList();

        // Four people press at once, and a fifth moves one of the payments to the shop meanwhile.
        var takes = Enumerable.Range(0, 4).Select(_ => shop.Brand.Client.PostAsJsonAsync($"{Deliveries}/riders/{shop.Ravi}/cash", new { held = 200, counted = 200 })).ToList();
        var move = shop.Brand.Client.PutAsJsonAsync($"{Deliveries}/riders/cash/{payments[0]}", new { from = (Guid?)shop.Ravi, to = (Guid?)null });
        var taken = (await Task.WhenAll(takes)).Count(answer => answer.StatusCode == HttpStatusCode.OK);
        var hasMoved = (await move).StatusCode == HttpStatusCode.NoContent;

        // Either the whole lot was taken once, or one payment was moved first and nobody could take both.
        Assert.Equal(hasMoved ? 0 : 1, taken);
        Assert.Equal(hasMoved ? 100m : 0m, Of(await shop.RidersAsync(), shop.Ravi, "holds").GetDecimal());
    }

    [IntegrationFact]
    public async Task CashWrittenDownLaterSaysWhoHasIt()
    {
        var shop = await OpenAsync("rider-later");
        var (withRavi, inShop) = (await shop.DeliverAsync(shop.Morning, null), await shop.DeliverAsync(shop.Morning, null));
        await shop.Brand.Client.PostExpectingAsync($"/api/v1/orders/{withRavi}/payments", new { amount = 60, method = "cash", riderHasIt = true }, HttpStatusCode.OK);
        // UPI goes straight to the brand.
        await shop.Brand.Client.PostExpectingAsync($"/api/v1/orders/{withRavi}/payments", new { amount = 40, method = "upi", riderHasIt = true }, HttpStatusCode.OK);
        await shop.Brand.Client.PostExpectingAsync($"/api/v1/orders/{inShop}/payments", new { amount = 100, method = "cash" }, HttpStatusCode.OK);
        Assert.Equal((60m, 1, 1), Row(await shop.RidersAsync(), shop.Ravi));
    }

    [IntegrationFact]
    public async Task DaysCountByThemselvesAndStaffCorrectTheRest()
    {
        var shop = await OpenAsync("rider-days");
        await shop.DeliverAsync(shop.Morning, null);
        var waiting = await shop.PlaceAsync(shop.Evening);
        Assert.Equal(1, Of(await shop.RidersAsync(), shop.Ravi, "daysWorked").GetInt32());
        var month = (await shop.RiderAsync(shop.Ravi)).GetProperty("month");
        Assert.Equal(1, month.GetProperty("worked").GetInt32());

        // Marked off, but he came after all. The day counts, and still says who marked it.
        await shop.DaysAsync(shop.Ravi, HttpStatusCode.OK, (Today, "off"));
        Assert.Equal(0, Of(await shop.RidersAsync(), shop.Ravi, "daysWorked").GetInt32());
        await shop.DeliverAsync(shop.Morning, null);
        Assert.Equal(1, Of(await shop.RidersAsync(), shop.Ravi, "daysWorked").GetInt32());
        month = (await shop.RiderAsync(shop.Ravi)).GetProperty("month");
        var today = Assert.Single(month.GetProperty("days").EnumerateArray(), d => d.Text("day") == $"{Today:yyyy-MM-dd}");
        Assert.Equal((1, "off", 2, true, JsonValueKind.String),
            (month.GetProperty("worked").GetInt32(), today.Text("mark"), today.GetProperty("delivered").GetInt32(), today.GetProperty("hasWorked").GetBoolean(), today.GetProperty("markedAt").ValueKind));

        // Off today all the same, off tomorrow with a stop left, and there the other day without one.
        var off = await shop.DaysAsync(shop.Ravi, HttpStatusCode.OK, (Today, "off"), (Tomorrow, "off"));
        var left = Assert.Single(off.GetProperty("stops").EnumerateArray());
        Assert.Equal(($"{Tomorrow:yyyy-MM-dd}", 1), (left.Text("day"), left.GetProperty("stops").GetInt32()));
        Assert.True(Of(await shop.RidersAsync(), shop.Ravi, "isOffToday").GetBoolean());
        Assert.Equal(0, Of(await shop.RidersAsync(), shop.Ravi, "daysWorked").GetInt32());
        Assert.True(Assert.Single((await shop.DayAsync(Tomorrow)).GetProperty("riders").EnumerateArray(), r => r.Id() == shop.Ravi).GetProperty("isOff").GetBoolean());

        // What he has stays with him. What comes next waits.
        var next = await shop.PlaceAsync(shop.Evening);
        var day = await shop.DayAsync(Tomorrow);
        Assert.Equal((waiting, next), (Assert.Single(Of(day, shop.Ravi)).Id(), Assert.Single(Of(day, null)).Id()));

        await shop.DaysAsync(shop.Ravi, HttpStatusCode.OK, (Today, null), (Tomorrow, null));
        Assert.Equal(1, Of(await shop.RidersAsync(), shop.Ravi, "daysWorked").GetInt32());
        await shop.DaysAsync(shop.Suresh, HttpStatusCode.OK, (Today, "worked"));
        Assert.Equal(1, Of(await shop.RidersAsync(), shop.Suresh, "daysWorked").GetInt32());
        var suresh = Assert.Single((await shop.RiderAsync(shop.Suresh, $"{Today:yyyy-MM}")).GetProperty("month").GetProperty("days").EnumerateArray());
        Assert.Equal(("worked", 0), (suresh.Text("mark"), suresh.GetProperty("delivered").GetInt32()));

        await shop.DaysAsync(shop.Ravi, HttpStatusCode.BadRequest, (Tomorrow, "worked"));
        await shop.DaysAsync(shop.Ravi, HttpStatusCode.BadRequest, (Today, "ill"));
        await shop.DaysAsync(shop.Ravi, HttpStatusCode.BadRequest, (Today, "off"), (Today, null));
        await shop.DaysAsync(shop.Ravi, HttpStatusCode.BadRequest, (Today.AddDays(400), "off"));
        await shop.DaysAsync(shop.Ravi, HttpStatusCode.BadRequest);
        await shop.DaysAsync(Guid.NewGuid(), HttpStatusCode.NotFound, (Today, "off"));
        await shop.Brand.Client.SendExpectingAsync(HttpMethod.Get, $"{Deliveries}/riders/{shop.Ravi}?month=soon", null, HttpStatusCode.BadRequest);
    }

    [IntegrationFact]
    public async Task OnlyPeopleWhoGiveOutStopsSeeRidersAndTheirCash()
    {
        var shop = await OpenAsync("rider-who");
        await shop.DeliverAsync(shop.Morning, "cash");
        foreach (var path in new[] { "riders", $"riders/{shop.Ravi}" })
        {
            await shop.RaviClient.SendExpectingAsync(HttpMethod.Get, $"{Deliveries}/{path}", null, HttpStatusCode.Forbidden);
        }

        await shop.RaviClient.PostExpectingAsync($"{Deliveries}/riders/{shop.Ravi}/cash", new { held = 100, counted = 100 }, HttpStatusCode.Forbidden);
        // A rider sees what they hold themselves. Somebody who only looks sees no cash at all.
        Assert.Equal(100m, Assert.Single((await shop.RaviClient.GetExpectingOkAsync($"{Deliveries}/day")).GetProperty("riders").EnumerateArray()).GetProperty("holds").GetDecimal());
        using var viewer = await factory.MemberAsync(shop.Brand, "deliveries", "view", "Viewer");
        Assert.All((await viewer.GetExpectingOkAsync($"{Deliveries}/day")).GetProperty("riders").EnumerateArray(), r => Assert.Equal(JsonValueKind.Null, r.GetProperty("holds").ValueKind));
        using var desk = await factory.MemberAsync(shop.Brand, new Dictionary<string, string> { ["dispatch"] = "edit" }, "Meena");
        await desk.PostExpectingAsync($"{Deliveries}/riders/{shop.Ravi}/cash", new { held = 100, counted = 90, note = "Short" }, HttpStatusCode.OK);
        Assert.Equal("Meena", (await shop.RiderAsync(shop.Ravi)).GetProperty("handovers")[0].Text("receivedBy"));

        var other = await OpenAsync("rider-who-b");
        await other.Brand.Client.SendExpectingAsync(HttpMethod.Get, $"{Deliveries}/riders/{shop.Ravi}", null, HttpStatusCode.NotFound);
        await other.PostAsync($"riders/{shop.Ravi}/cash", new { held = 10, counted = 10 }, HttpStatusCode.Conflict);
        await other.DaysAsync(shop.Ravi, HttpStatusCode.NotFound, (Today, "off"));
        var theirs = (await shop.RiderAsync(shop.Ravi)).GetProperty("handovers")[0].Id();
        await other.PostAsync($"riders/{shop.Ravi}/cash/{theirs}/undo", new { }, HttpStatusCode.NotFound);
        var payment = await IntegrationDatabase.ScalarAsync<Guid>("select id from public.payments where organization_id = @id", shop.Brand.OrganizationId);
        await other.Brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Deliveries}/riders/cash/{payment}", new { from = (Guid?)null, to = other.Ravi }, HttpStatusCode.NotFound);
    }

    [IntegrationFact]
    public async Task SomebodyWhoLeftStaysWhileTheyHoldCash()
    {
        var shop = await OpenAsync("rider-left");
        await shop.DeliverAsync(shop.Morning, "cash");
        // Whoever removes him hears about the cash first.
        var membership = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.organization_memberships where organization_id = @org and user_id = @id", ("org", shop.Brand.OrganizationId), ("id", shop.Ravi));
        Assert.Equal(100m, (await shop.Brand.Client.GetExpectingOkAsync($"/api/v1/organization/team/{membership}/work")).GetProperty("holds").GetDecimal());
        await IntegrationDatabase.ExecuteAsync(
            "delete from public.organization_memberships where organization_id = @org and user_id = @id", ("org", shop.Brand.OrganizationId), ("id", shop.Ravi));
        var row = Assert.Single((await shop.RidersAsync()).GetProperty("riders").EnumerateArray(), r => r.Id() == shop.Ravi);
        Assert.Equal((100m, false), (row.GetProperty("holds").GetDecimal(), row.GetProperty("canDeliver").GetBoolean()));
        Assert.True(row.GetProperty("hasLeft").GetBoolean());
        Assert.Equal(JsonValueKind.Null, (await shop.RiderAsync(shop.Ravi)).GetProperty("joined").ValueKind);
        await shop.PostAsync($"riders/{shop.Ravi}/cash", new { held = 100, counted = 100 }, HttpStatusCode.OK);
        Assert.DoesNotContain((await shop.RidersAsync()).GetProperty("riders").EnumerateArray(), r => r.Id() == shop.Ravi);
    }

    private static JsonElement Of(JsonElement riders, Guid rider, string field) =>
        Assert.Single(riders.GetProperty("riders").EnumerateArray(), r => r.Id() == rider).GetProperty(field);

    /// <summary>What they hold, from how many payments, and the days they worked.</summary>
    private static (decimal Holds, int Orders, int Days) Row(JsonElement riders, Guid rider) => (
        Of(riders, rider, "holds").GetDecimal(), Of(riders, rider, "heldOrders").GetInt32(), Of(riders, rider, "daysWorked").GetInt32());

    private sealed partial record DayShop
    {
        /// <summary>An order that Ravi delivered now, paid in full this way, or not at all.</summary>
        public async Task<Guid> DeliverAsync(Guid slot, string? method)
        {
            var order = await PlaceAsync(slot);
            await SendAsync(order);
            await PostAsync($"{order}/delivered", method is null ? new { } : new { method, amount = 100 }, HttpStatusCode.NoContent);
            return order;
        }

        public Task<JsonElement> RidersAsync() => Brand.Client.GetExpectingOkAsync($"{Deliveries}/riders");

        public Task<JsonElement> RiderAsync(Guid rider, string? month = null) =>
            Brand.Client.GetExpectingOkAsync($"{Deliveries}/riders/{rider}{(month is null ? "" : $"?month={month}")}");

        public Task<JsonElement> DaysAsync(Guid rider, HttpStatusCode expected, params (DateOnly Day, string? Mark)[] days) =>
            Brand.Client.SendExpectingAsync(
                HttpMethod.Put, $"{Deliveries}/riders/{rider}/days", new { days = days.Select(d => new { day = d.Day, mark = d.Mark }) }, expected);
    }
}
