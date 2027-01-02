using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;

namespace MicroFarmManager.IntegrationTests;

/// <summary>A brand's delivery day: who has which order, setting off, and what happened at the door.</summary>
[Collection(ApiCollection.Name)]
public sealed partial class DeliveryDayTests(ApiFactory factory)
{
    private const string Deliveries = "/api/v1/deliveries";
    private static readonly DateOnly Tomorrow = Today.AddDays(1);

    [IntegrationFact]
    public async Task AnOrderGoesToItsAreasUsualRiderAndTheDayShowsThemInTimeOrder()
    {
        var shop = await OpenAsync("day-usual");
        var evening = await shop.PlaceAsync(shop.Evening);
        var morning = await shop.PlaceAsync(shop.Morning);
        var outside = await shop.PlaceAsync(null, pincode: "110001");

        var day = await shop.DayAsync(Tomorrow);
        Assert.Equal(($"{Tomorrow:yyyy-MM-dd}", $"{Today:yyyy-MM-dd}", true), (day.Text("date"), day.Text("today"), day.GetProperty("canFindPlaces").GetBoolean()));
        Assert.Equal([(morning, 1), (evening, 2)], Of(day, shop.Ravi).Select(s => (s.Id(), s.GetProperty("number").GetInt32())));
        var stop = Of(day, shop.Ravi)[0];
        Assert.Equal(("confirmed", "Asha", "Kondapur", "tomorrow", 1, 200m),
            (stop.Text("status"), stop.Text("customer"), stop.Text("area"), stop.Text("choice"), stop.GetProperty("items").GetInt32(), stop.GetProperty("toTake").GetDecimal() * 2));
        Assert.Equal(new DateTimeOffset(Tomorrow, new(7, 0), TimeSpan.FromHours(5.5)), stop.GetProperty("from").GetDateTimeOffset());
        var left = Assert.Single(Of(day, null));
        Assert.Equal((outside, ""), (left.Id(), left.Text("area")));

        // The owner can deliver too, but isn't somebody whose job it is.
        var riders = day.GetProperty("riders").EnumerateArray().ToDictionary(r => r.Text("name"), r => (r.GetProperty("canDeliver").GetBoolean(), r.GetProperty("deliversOnly").GetBoolean()));
        Assert.Equal((true, true), riders["Ravi"]);
        Assert.Equal((true, true), riders["Suresh"]);
        Assert.Contains((true, false), riders.Values);
        Assert.Empty((await shop.DayAsync(Tomorrow.AddDays(1))).GetProperty("stops").EnumerateArray());
    }

    [IntegrationFact]
    public async Task StopsMoveBetweenRidersAndUndoPutsThemBack()
    {
        var shop = await OpenAsync("day-give");
        var (first, second) = (await shop.PlaceAsync(shop.Morning), await shop.PlaceAsync(shop.Evening));
        await shop.PostAsync("order", new { stopIds = new[] { second, first } }, HttpStatusCode.NoContent);

        var given = await shop.GiveAsync(shop.Suresh, first, second);
        Assert.Equal([shop.Suresh, shop.Suresh], (await shop.DayAsync(Tomorrow)).GetProperty("stops").EnumerateArray().Select(s => s.GetProperty("riderId").GetGuid()));
        await shop.PostAsync("day/give", new { stops = given.GetProperty("before") }, HttpStatusCode.OK);
        Assert.Equal([(shop.Ravi, 2), (shop.Ravi, 1)], [await shop.LineAsync(first), await shop.LineAsync(second)]);

        await shop.GiveAsync(null, first);
        Assert.Equal(first, Assert.Single(Of(await shop.DayAsync(Tomorrow), null)).Id());

        await shop.PostAsync("day/give", Give(Guid.NewGuid(), first), HttpStatusCode.BadRequest);
        await shop.PostAsync("day/give", new { stops = Array.Empty<object>() }, HttpStatusCode.BadRequest);
        using var rider = await factory.MemberAsync(shop.Brand, "deliveries", "edit", "Anil");
        await rider.PostExpectingAsync($"{Deliveries}/day/give", Give(shop.Ravi, first), HttpStatusCode.Forbidden);
        // Somebody whose only extra job is giving out stops can, without being the owner.
        using var desk = await factory.MemberAsync(shop.Brand, new Dictionary<string, string> { ["dispatch"] = "edit" }, "Meena");
        await desk.PostExpectingAsync($"{Deliveries}/day/give", Give(shop.Ravi, first), HttpStatusCode.OK);
        var other = await OpenAsync("day-give-b");
        await other.PostAsync("day/give", Give(other.Ravi, first), HttpStatusCode.NotFound);
    }

    [IntegrationFact]
    public async Task ARiderSetsOffWithWhatIsPackedAndCanUndoIt()
    {
        var shop = await OpenAsync("day-off");
        var (first, second) = (await shop.PlaceAsync(shop.Morning), await shop.PlaceAsync(shop.Morning));
        await StatusAsync(shop.Brand, first, "packed");
        var early = await shop.PostAsync("day/set-off", new { orderIds = new[] { first, second } }, HttpStatusCode.Conflict);
        Assert.Equal("not_packed", early.Text("code"));
        Assert.Equal("packed", await shop.StatusOfAsync(first));

        await StatusAsync(shop.Brand, second, "packed");
        await shop.PostAsync("day/set-off", new { orderIds = new[] { first, second } }, HttpStatusCode.NoContent);
        Assert.Equal(["out_for_delivery", "out_for_delivery"], [await shop.StatusOfAsync(first), await shop.StatusOfAsync(second)]);
        // Somebody has to have what's on the way.
        Assert.Equal("on_the_way", (await shop.PostAsync("day/give", Give(null, first), HttpStatusCode.Conflict)).Text("code"));
        await shop.GiveAsync(shop.Suresh, first);

        await shop.PostAsync("day/set-off/undo", new { orderIds = new[] { first, second } }, HttpStatusCode.NoContent);
        Assert.Equal(["packed", "packed"], [await shop.StatusOfAsync(first), await shop.StatusOfAsync(second)]);
        await shop.GiveAsync(null, first);
        Assert.Equal("no_rider", (await shop.PostAsync("day/set-off", new { orderIds = new[] { first } }, HttpStatusCode.Conflict)).Text("code"));
    }

    [IntegrationFact]
    public async Task DeliveredAndTheMoneyAreSavedTogetherOrNotAtAll()
    {
        var shop = await OpenAsync("day-money");
        var order = await shop.PlaceAsync(shop.Morning);
        Assert.Equal("not_packed", (await shop.PostAsync($"{order}/delivered", new { }, HttpStatusCode.Conflict)).Text("code"));
        await shop.SendAsync(order);

        await shop.PostAsync($"{order}/delivered", new { method = "card", amount = 100 }, HttpStatusCode.BadRequest);
        await shop.PostAsync($"{order}/delivered", new { method = "cash", amount = 500 }, HttpStatusCode.BadRequest);
        Assert.Equal(("out_for_delivery", 0L), (await shop.StatusOfAsync(order), await PaymentsAsync(order)));

        await shop.PostAsync($"{order}/delivered", new { method = "cash", amount = 100 }, HttpStatusCode.NoContent);
        Assert.Equal(("delivered", 1L), (await shop.StatusOfAsync(order), await PaymentsAsync(order)));
        Assert.Equal("paid", (await shop.Brand.Client.GetExpectingOkAsync($"/api/v1/orders/{order}")).Text("paymentStatus"));
        // It went out a day early, so it's on the day it was done.
        var stop = Assert.Single(Of(await shop.DayAsync(Today), shop.Ravi));
        Assert.Equal((order, "delivered", 0m), (stop.Id(), stop.Text("status"), stop.GetProperty("toTake").GetDecimal()));
        Assert.Empty(Of(await shop.DayAsync(Tomorrow), shop.Ravi));
        Assert.Equal("order_closed", (await shop.PostAsync($"{order}/delivered", new { }, HttpStatusCode.Conflict)).Text("code"));

        var unpaid = await shop.PlaceAsync(shop.Evening);
        await shop.SendAsync(unpaid);
        await shop.PostAsync($"{unpaid}/delivered", new { }, HttpStatusCode.NoContent);
        Assert.Equal(("delivered", 0L), (await shop.StatusOfAsync(unpaid), await PaymentsAsync(unpaid)));
    }

    [IntegrationFact]
    public async Task ATryThatFailedIsTriedAgainOrComesBack()
    {
        var shop = await OpenAsync("day-door");
        var (again, refused) = (await shop.PlaceAsync(shop.Morning), await shop.PlaceAsync(shop.Morning));
        await shop.SendAsync(again);
        await shop.SendAsync(refused);

        foreach (var (body, field) in new (object, string)[]
        {
            (new { reason = "rain" }, "reason"),
            (new { reason = "other" }, "note"),
            (new { reason = "refused", next = new { date = Tomorrow } }, "next"),
            (new { reason = "shut", next = new { } }, "date"),
        })
        {
            Assert.True((await shop.PostAsync($"{again}/not-delivered", body, HttpStatusCode.BadRequest)).GetProperty("errors").TryGetProperty(field, out _), field);
        }

        var day = Tomorrow.AddDays(1);
        var agreed = await shop.PostAsync($"{again}/not-delivered", new { reason = "not_home", note = "Call first", next = new { date = day, slotId = shop.Evening } }, HttpStatusCode.OK);
        Assert.Equal(($"{day:yyyy-MM-dd}", new DateTimeOffset(day, new(17, 0), TimeSpan.FromHours(5.5))), (agreed.Text("date"), agreed.GetProperty("from").GetDateTimeOffset()));
        var stop = Assert.Single(Of(await shop.DayAsync(day), shop.Ravi));
        Assert.Equal(("packed", "again", "not_home", false), (stop.Text("status"), stop.GetProperty("lastTry").Text("outcome"), stop.GetProperty("lastTry").Text("reason"), stop.GetProperty("cameBack").GetBoolean()));

        await shop.PostAsync($"{refused}/not-delivered", new { reason = "refused" }, HttpStatusCode.NoContent);
        var back = Assert.Single(Of(await shop.DayAsync(Tomorrow), null));
        Assert.Equal((refused, "packed", true), (back.Id(), back.Text("status"), back.GetProperty("cameBack").GetBoolean()));
        // Pay counts the tries of whoever had it, not of whoever typed it in.
        Assert.Equal(2L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.delivery_attempts where organization_id = @id and driver_user_id = @rider", ("id", shop.Brand.OrganizationId), ("rider", shop.Ravi)));
        var history = (await shop.Brand.Client.GetExpectingOkAsync($"/api/v1/orders/{refused}")).GetProperty("history").EnumerateArray();
        Assert.Contains(history, e => e.Text("kind") == "not_delivered" && e.GetProperty("detail").Text("reason") == "refused");

        // Later the same day it never leaves the rider's bag.
        await shop.GiveAsync(shop.Suresh, refused);
        await shop.PostAsync("day/set-off", new { orderIds = new[] { refused } }, HttpStatusCode.NoContent);
        await shop.PostAsync($"{refused}/not-delivered", new { reason = "shut", next = new { date = Today } }, HttpStatusCode.OK);
        Assert.Equal("out_for_delivery", await shop.StatusOfAsync(refused));
        Assert.Equal(refused, Assert.Single(Of(await shop.DayAsync(Today), shop.Suresh)).Id());
    }

    [IntegrationFact]
    public async Task StaffCanAgreeANewTimeEvenOneThatIsFull()
    {
        var shop = await OpenAsync("day-time", morningTakes: 1);
        await shop.PlaceAsync(shop.Morning);
        var order = await shop.PlaceAsync(shop.Evening);
        var days = (await shop.Brand.Client.GetExpectingOkAsync($"{Deliveries}/{order}/times")).GetProperty("days").EnumerateArray().ToList();
        Assert.Equal((15, $"{Today:yyyy-MM-dd}"), (days.Count, days[0].Text("date")));
        Assert.Equal([("07:00", true), ("17:00", false)], days[1].GetProperty("times").EnumerateArray().Select(t => (t.Text("from"), t.GetProperty("isFull").GetBoolean())));

        var agreed = await shop.PostAsync($"{order}/time", new { date = Tomorrow, slotId = shop.Morning }, HttpStatusCode.OK);
        Assert.Equal(new DateTimeOffset(Tomorrow, new(10, 0), TimeSpan.FromHours(5.5)), agreed.GetProperty("until").GetDateTimeOffset());
        Assert.Equal(2L, await IntegrationDatabase.ScalarAsync<long>("select count(*) from public.sales_orders where delivery_slot_id = @id", shop.Morning));
        await shop.PostAsync($"{order}/time", new { date = Tomorrow.AddDays(3) }, HttpStatusCode.OK);
        var stop = Assert.Single((await shop.DayAsync(Tomorrow.AddDays(3))).GetProperty("stops").EnumerateArray());
        Assert.Equal(("pick_day", JsonValueKind.Null), (stop.Text("choice"), stop.GetProperty("from").ValueKind));

        await shop.PostAsync($"{order}/time", new { date = Today.AddDays(40) }, HttpStatusCode.BadRequest);
        await shop.PostAsync($"{order}/time", new { date = Tomorrow, slotId = Guid.NewGuid() }, HttpStatusCode.Conflict);
        await shop.SendAsync(order);
        Assert.Equal("on_the_way", (await shop.PostAsync($"{order}/time", new { date = Tomorrow }, HttpStatusCode.Conflict)).Text("code"));
    }

    [IntegrationFact]
    public async Task AnOrderForACourierLeavesTheDayAndComesBackAsItWas()
    {
        var shop = await OpenAsync("day-courier");
        var order = await shop.PlaceAsync(shop.Morning);
        await shop.PostAsync("order", new { stopIds = new[] { order } }, HttpStatusCode.NoContent);
        var before = await shop.Brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Deliveries}/{order}/carrier", new { carriedBy = "courier" }, HttpStatusCode.OK);
        Assert.Empty((await shop.DayAsync(Tomorrow)).GetProperty("stops").EnumerateArray());
        Assert.Equal("with_courier", (await shop.PostAsync("day/give", Give(shop.Ravi, order), HttpStatusCode.Conflict)).Text("code"));

        await shop.Brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Deliveries}/{order}/carrier", before, HttpStatusCode.OK);
        Assert.Equal((shop.Ravi, 1), await shop.LineAsync(order));
        Assert.Equal(shop.Morning, await IntegrationDatabase.ScalarAsync<Guid>("select delivery_slot_id from public.sales_orders where id = @id", order));
        await shop.Brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Deliveries}/{order}/carrier", new { carriedBy = "off" }, HttpStatusCode.BadRequest);

        // Typing a courier's name when it's sent says the same.
        await StatusAsync(shop.Brand, order, "packed");
        await shop.Brand.Client.PostExpectingAsync($"/api/v1/orders/{order}/status", new { status = "out_for_delivery", courierName = "Delhivery" }, HttpStatusCode.OK);
        Assert.Empty((await shop.DayAsync(Tomorrow)).GetProperty("stops").EnumerateArray());
        // It was our own person after all.
        await shop.Brand.Client.SendExpectingAsync(
            HttpMethod.Patch, $"/api/v1/orders/{order}", new { courierName = "", carriedBy = "own", riderId = shop.Suresh }, HttpStatusCode.OK);
        Assert.Equal(order, Assert.Single(Of(await shop.DayAsync(Tomorrow), shop.Suresh)).Id());
        Assert.Equal(("own", shop.Suresh), await TakerAsync(shop, order));
        // Undoing that leaves it with nobody again.
        await shop.Brand.Client.SendExpectingAsync(
            HttpMethod.Patch, $"/api/v1/orders/{order}", new { carriedBy = "own", riderId = Guid.Empty }, HttpStatusCode.OK);
        Assert.Equal(("own", null), await TakerAsync(shop, order));
    }

    private static async Task<(string?, Guid?)> TakerAsync(DayShop shop, Guid order)
    {
        var page = await shop.Brand.Client.GetExpectingOkAsync($"/api/v1/orders/{order}");
        var rider = page.GetProperty("driverId");
        return (page.Text("carriedBy"), rider.ValueKind == JsonValueKind.Null ? null : rider.GetGuid());
    }

    [IntegrationFact]
    public async Task SomebodyElseCanTakeWhatTheUsualRiderHad()
    {
        var shop = await OpenAsync("day-other");
        var order = await shop.PlaceAsync(shop.Morning);
        Assert.Equal(("own", shop.Ravi), await TakerAsync(shop, order));
        await StatusAsync(shop.Brand, order, "packed");
        await shop.Brand.Client.PostExpectingAsync(
            $"/api/v1/orders/{order}/status", new { status = "out_for_delivery", carriedBy = "own", riderId = Guid.Empty }, HttpStatusCode.OK);
        Assert.Equal(("own", null), await TakerAsync(shop, order));
    }

    [IntegrationFact]
    public async Task MarkingAnOrderSentSaysWhichRiderHasIt()
    {
        var shop = await OpenAsync("day-sent");
        var order = await shop.PlaceAsync(shop.Morning);
        await StatusAsync(shop.Brand, order, "packed");
        object Sent(string by, Guid? rider) => new { status = "out_for_delivery", carriedBy = by, riderId = rider };
        await shop.Brand.Client.PostExpectingAsync($"/api/v1/orders/{order}/status", Sent("own", Guid.NewGuid()), HttpStatusCode.BadRequest);
        await shop.Brand.Client.PostExpectingAsync($"/api/v1/orders/{order}/status", Sent("courier", shop.Suresh), HttpStatusCode.BadRequest);
        await shop.Brand.Client.PostExpectingAsync($"/api/v1/orders/{order}/status", Sent("own", shop.Suresh), HttpStatusCode.OK);
        var stop = Assert.Single(Of(await shop.DayAsync(Tomorrow), shop.Suresh));
        Assert.Equal(("out_for_delivery", JsonValueKind.String), (stop.Text("status"), stop.GetProperty("startedAt").ValueKind));
    }

    [IntegrationFact]
    public async Task ARiderSeesAndMarksOnlyTheirOwnStops()
    {
        var shop = await OpenAsync("day-rider");
        var (mine, theirs) = (await shop.PlaceAsync(shop.Morning), await shop.PlaceAsync(shop.Morning));
        await shop.GiveAsync(shop.Suresh, theirs);
        await shop.SendAsync(theirs);
        await StatusAsync(shop.Brand, mine, "packed");

        var day = await shop.RaviClient.GetExpectingOkAsync($"{Deliveries}/day?date={Tomorrow:yyyy-MM-dd}");
        Assert.Equal(mine, Assert.Single(day.GetProperty("stops").EnumerateArray()).Id());
        Assert.Equal("Ravi", Assert.Single(day.GetProperty("riders").EnumerateArray()).Text("name"));
        await shop.RaviClient.PostExpectingAsync($"{Deliveries}/{theirs}/delivered", new { }, HttpStatusCode.Forbidden);
        await shop.RaviClient.PostExpectingAsync($"{Deliveries}/{theirs}/not-delivered", new { reason = "shut" }, HttpStatusCode.Forbidden);
        await shop.RaviClient.SendExpectingAsync(HttpMethod.Put, $"{Deliveries}/{mine}/carrier", new { carriedBy = "courier" }, HttpStatusCode.Forbidden);
        await shop.RaviClient.PostExpectingAsync($"{Deliveries}/day/set-off", new { orderIds = new[] { mine } }, HttpStatusCode.NoContent);
        await shop.RaviClient.PostExpectingAsync($"{Deliveries}/{mine}/delivered", new { method = "upi", amount = 100 }, HttpStatusCode.NoContent);

        // Somebody who only looks sees everyone's, and changes nothing.
        using var viewer = await factory.MemberAsync(shop.Brand, "deliveries", "view", "Viewer");
        Assert.Equal(theirs, Assert.Single((await viewer.GetExpectingOkAsync($"{Deliveries}/day?date={Tomorrow:yyyy-MM-dd}")).GetProperty("stops").EnumerateArray()).Id());
        await viewer.PostExpectingAsync($"{Deliveries}/{theirs}/delivered", new { }, HttpStatusCode.Forbidden);
    }

    [IntegrationFact]
    public async Task AnOrderFromAnEarlierDayWaitsOnTodayUntilItIsDone()
    {
        var shop = await OpenAsync("day-late");
        var order = await shop.PlaceAsync(shop.Morning);
        await IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set order_date = @day, target_delivery_date = @day where id = @id", ("day", Today.AddDays(-2)), ("id", order));
        Assert.Equal($"{Today.AddDays(-2):yyyy-MM-dd}", Assert.Single(Of(await shop.DayAsync(Today), shop.Ravi)).Text("date"));
        Assert.Empty((await shop.DayAsync(Tomorrow)).GetProperty("stops").EnumerateArray());
        await shop.SendAsync(order);
        await shop.PostAsync($"{order}/delivered", new { }, HttpStatusCode.NoContent);
        Assert.Equal("delivered", Assert.Single(Of(await shop.DayAsync(Today), shop.Ravi)).Text("status"));
        Assert.Empty((await shop.DayAsync(Today.AddDays(-2))).GetProperty("stops").EnumerateArray());
    }

    [IntegrationFact]
    public async Task TheBestOrderStaysInsideEachTime()
    {
        var shop = await OpenAsync("day-best");
        await IntegrationDatabase.ExecuteAsync(
            "update public.facilities set pickup_latitude = 17, pickup_longitude = 78 where organization_id = @id", ("id", shop.Brand.OrganizationId));
        var late = await shop.PlaceAsync(shop.Evening, line: "pin:17.01,78.01");
        var far = await shop.PlaceAsync(shop.Morning, line: "pin:17.09,78.09");
        var near = await shop.PlaceAsync(shop.Morning, line: "pin:17.02,78.02");
        // Google is asked for the morning, and then for the evening from where the morning ended.
        var saved = await shop.PostAsync("optimize", new { driverUserId = shop.Ravi, date = Tomorrow }, HttpStatusCode.OK);
        Assert.True(saved.GetProperty("fromGoogle").GetBoolean());
        Assert.Equal(3, (await shop.LineAsync(late)).Place);
        var tour = factory.GoogleRoutes.Tours.Last(t => t.Start.Latitude == 17);
        Assert.Equal([17.02, 17.09], tour.Deliveries.Select(d => d.Latitude).Order());
        Assert.Contains(factory.GoogleRoutes.Drives, d => d.Destination.Latitude == 17.01 && d.Origin.Latitude is 17.02 or 17.09);
        var day = await shop.DayAsync(Tomorrow);
        Assert.Equal((late, 3, 17d), (Of(day, shop.Ravi)[^1].Id(), Of(day, shop.Ravi)[^1].GetProperty("number").GetInt32(), day.GetProperty("start").GetProperty("latitude").GetDouble()));
        Assert.Contains(near, Of(day, shop.Ravi).Select(s => s.Id()));
        Assert.Contains(far, Of(day, shop.Ravi).Select(s => s.Id()));
    }

    [IntegrationFact]
    public async Task AddressesAreLookedUpOnceAndStaffCanPlaceTheRest()
    {
        var shop = await OpenAsync("day-places");
        var (known, lost) = (await shop.PlaceAsync(shop.Morning, line: "pin:17.5,78.5"), await shop.PlaceAsync(shop.Morning, line: "Near the temple"));
        Assert.Equal(1, (await shop.PostAsync("day/places", new { orderIds = new[] { known, lost } }, HttpStatusCode.OK)).GetProperty("placed").GetInt32());
        var calls = factory.GoogleRoutes.GeocodeCalls;
        await shop.PostAsync("day/places", new { orderIds = new[] { known, lost } }, HttpStatusCode.OK);
        Assert.Equal(calls, factory.GoogleRoutes.GeocodeCalls);

        await shop.Brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Deliveries}/{lost}/place", new { latitude = 97, longitude = 78 }, HttpStatusCode.BadRequest);
        await shop.Brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Deliveries}/{lost}/place", new { latitude = 17.6, longitude = 78.6 }, HttpStatusCode.NoContent);
        var stops = (await shop.DayAsync(Tomorrow)).GetProperty("stops").EnumerateArray().ToDictionary(s => s.Id(), s => s.GetProperty("latitude"));
        Assert.Equal((17.5, 17.6), (stops[known].GetDouble(), stops[lost].GetDouble()));
        // Another address is somewhere else.
        await shop.Brand.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/orders/{lost}", new { deliveryAddressLine1 = "9 New Road" }, HttpStatusCode.OK);
        Assert.Contains((await shop.DayAsync(Tomorrow)).GetProperty("stops").EnumerateArray(), s => s.Id() == lost && s.GetProperty("latitude").ValueKind == JsonValueKind.Null);
    }

    [IntegrationFact]
    public async Task WithoutRidersThereIsNoDay()
    {
        var brand = await factory.CreateBrandAsync("day-none");
        Assert.Equal("module_off", (await brand.Client.SendExpectingAsync(HttpMethod.Get, $"{Deliveries}/day", null, HttpStatusCode.Forbidden)).Text("code"));
    }

    private static List<JsonElement> Of(JsonElement day, Guid? rider) => day.GetProperty("stops").EnumerateArray()
        .Where(s => rider is { } id ? s.GetProperty("riderId").ValueKind == JsonValueKind.String && s.GetProperty("riderId").GetGuid() == id : s.GetProperty("riderId").ValueKind == JsonValueKind.Null)
        .ToList();

    private static object Give(Guid? rider, params Guid[] orders) => new { stops = orders.Select(o => new { orderId = o, riderId = rider }) };

    private static Task<long> PaymentsAsync(Guid order) =>
        IntegrationDatabase.ScalarAsync<long>("select count(*) from public.payments where sales_order_id = @id and status = 'succeeded'", order);

    /// <summary>A brand with two riders, and Kondapur with a morning and an evening that are open for tomorrow. Ravi is the usual one.</summary>
    private async Task<DayShop> OpenAsync(string label, int? morningTakes = null)
    {
        var brand = await factory.CreateBrandAsync(label);
        await IntegrationDatabase.ExecuteAsync(
            "insert into public.organization_modules (organization_id, module_code, is_enabled) values (@id, 'riders', true)", ("id", brand.OrganizationId));
        var honey = await SizeAsync(brand, "Forest honey", "500 g");
        await ReceiveAsync(brand, honey, 100);
        var ravi = await factory.MemberAsync(brand, "deliveries", "edit");
        await factory.MemberAsync(brand, "deliveries", "edit", "Suresh");
        var riders = (await brand.Client.GetExpectingOkAsync("/api/v1/delivery-areas")).GetProperty("riders").EnumerateArray().ToDictionary(r => r.Text("name"), r => r.Id());
        var area = await brand.Client.PostExpectingAsync("/api/v1/delivery-areas", new
        {
            name = "Kondapur",
            usualRiderId = riders["Ravi"],
            postalCodes = new[] { "500084" },
            times = new object[]
            {
                new { from = "07:00", until = "10:00", cutoffDaysBefore = 0, cutoffTime = "06:00", mostOrders = morningTakes },
                new { from = "17:00", until = "20:00", cutoffDaysBefore = 0, cutoffTime = "16:00" },
            },
            choices = new[] { new { kind = "tomorrow", carriedBy = "own", charge = 0 } },
        }, HttpStatusCode.Created);
        var times = area.GetProperty("times");
        return new DayShop(brand, honey, await brand.CreateCustomerAsync(), riders["Ravi"], riders["Suresh"], ravi, times[0].Id(), times[1].Id());
    }

    private sealed partial record DayShop(TestFarm Brand, Guid Honey, Guid Asha, Guid Ravi, Guid Suresh, HttpClient RaviClient, Guid Morning, Guid Evening)
    {
        /// <summary>One jar at ₹100 for tomorrow, in this time. Without one, only the day.</summary>
        public async Task<Guid> PlaceAsync(Guid? slot, string pincode = "500084", string line = "1 Test Lane")
        {
            var body = new Dictionary<string, object?>
            {
                ["customerId"] = Asha,
                ["status"] = "confirmed",
                ["deliveryRecipientName"] = "Asha",
                ["deliveryAddressLine1"] = line,
                ["deliveryCity"] = "Hyderabad",
                ["deliveryPostalCode"] = pincode,
                ["deliveryCountry"] = "IN",
                ["lines"] = new[] { new { productId = Honey, quantityOrdered = 1 } },
            };
            if (slot is null)
            {
                body["targetDeliveryDate"] = Tomorrow;
            }
            else
            {
                body["delivery"] = new { choice = "tomorrow", date = Tomorrow, slotId = slot };
            }

            return (await Brand.Client.PostExpectingAsync("/api/v1/orders", body, HttpStatusCode.Created)).Id();
        }

        public Task<JsonElement> DayAsync(DateOnly day) => Brand.Client.GetExpectingOkAsync($"{Deliveries}/day?date={day:yyyy-MM-dd}");

        public Task<JsonElement> PostAsync(string path, object body, HttpStatusCode expected) =>
            Brand.Client.PostExpectingAsync($"{Deliveries}/{path}", body, expected);

        public Task<JsonElement> GiveAsync(Guid? rider, params Guid[] orders) => PostAsync("day/give", Give(rider, orders), HttpStatusCode.OK);

        public async Task SendAsync(Guid order)
        {
            await StatusAsync(Brand, order, "packed");
            await PostAsync("day/set-off", new { orderIds = new[] { order } }, HttpStatusCode.NoContent);
        }

        public Task<string> StatusOfAsync(Guid order) =>
            IntegrationDatabase.ScalarAsync<string>("select status::text from public.sales_orders where id = @id", order);

        public async Task<(Guid Rider, int Place)> LineAsync(Guid order) => (
            await IntegrationDatabase.ScalarAsync<Guid>("select assigned_driver_user_id from public.sales_orders where id = @id", order),
            await IntegrationDatabase.ScalarAsync<int>("select coalesce(delivery_stop_sequence, 0)::int from public.sales_orders where id = @id", order));
    }
}
