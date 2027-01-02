using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;

namespace MicroFarmManager.IntegrationTests;

/// <summary>A brand's areas with their times and choices, and orders that keep what was promised.</summary>
[Collection(ApiCollection.Name)]
public sealed class DeliveryAreaTests(ApiFactory factory)
{
    private const string Areas = "/api/v1/delivery-areas";
    private static readonly DateOnly Tomorrow = Today.AddDays(1);

    [IntegrationFact]
    public async Task AnAreaIsSavedWithItsTimesChoicesAndRiderInOneGo()
    {
        var brand = await RidersAsync("area-save");
        using var rider = await factory.MemberAsync(brand, "deliveries", "edit");
        var empty = await brand.Client.GetExpectingOkAsync(Areas);
        Assert.Equal((0, false), (empty.GetProperty("areas").GetArrayLength(), empty.GetProperty("hasCouriers").GetBoolean()));
        var ravi = empty.GetProperty("riders").EnumerateArray().Single(r => r.Text("name") == "Ravi").Id();

        var area = await AddAsync(brand, Area() with { UsualRiderId = ravi, MinimumOrder = 200 });
        Assert.Equal(("Kondapur", ravi, 200m), (area.Text("name"), area.GetProperty("usualRider").Id(), area.GetProperty("minimumOrder").GetDecimal()));
        // An app that only knows days follows the time that closes last.
        Assert.Equal((0, "18:30"), (area.GetProperty("cutoffDaysBefore").GetInt32(), area.Text("cutoffTime")));
        var times = area.GetProperty("times");
        Assert.Equal(["07:00-10:00 max 1", "17:00-20:00 max "], times.EnumerateArray().Select(t => $"{t.Text("from")}-{t.Text("until")} max {t.GetProperty("mostOrders")}"));
        Assert.Equal(
            ["express own 49", "today own 30", "tomorrow own 30", "pick_day off 0"],
            area.GetProperty("choices").EnumerateArray().Select(c => $"{c.Text("kind")} {c.Text("carriedBy")} {c.GetProperty("charge").GetDecimal():0}"));

        // The morning keeps its id, the evening goes, and the charge changes.
        var morning = times[0].Id();
        var changed = await brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Areas}/{area.Id()}", Area() with
        {
            Times = [new(morning, [1, 2], "06:30", "10:00", 1, "20:00", 5)],
            Choices = [new("tomorrow", "own", 25m, 500m)],
        }, HttpStatusCode.OK);
        var left = Assert.Single(changed.GetProperty("times").EnumerateArray());
        Assert.Equal((morning, "06:30", 5), (left.Id(), left.Text("from"), left.GetProperty("mostOrders").GetInt32()));
        Assert.Equal(JsonValueKind.Null, changed.GetProperty("usualRider").ValueKind);
        Assert.Equal(["off", "off", "own", "off"], changed.GetProperty("choices").EnumerateArray().Select(c => c.Text("carriedBy")));

        await brand.Client.SendExpectingAsync(HttpMethod.Delete, $"{Areas}/{area.Id()}", null, HttpStatusCode.NoContent);
        Assert.Equal(0, (await brand.Client.GetExpectingOkAsync(Areas)).GetProperty("areas").GetArrayLength());
    }

    [IntegrationFact]
    public async Task TimesThatTouchAreFineAndNoChoicesMeansTheOldCharges()
    {
        var brand = await RidersAsync("area-touch");
        var area = await AddAsync(brand, Area() with
        {
            Times = [new(null, [1, 2], "07:00", "10:00", 0, "06:00", null), new(null, [2], "10:00", "12:00", 0, "08:00", null), new(null, [3], "08:00", "11:00", 0, "07:00", null)],
        });
        Assert.Equal((3, 4), (area.GetProperty("times").GetArrayLength(), area.GetProperty("choices").GetArrayLength()));

        var cleared = await brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Areas}/{area.Id()}", Area() with { Choices = [] }, HttpStatusCode.OK);
        Assert.Equal(0, cleared.GetProperty("choices").GetArrayLength());
        Assert.Equal("date_only", (await ChoicesAsync(brand)).Text("state"));
    }

    [IntegrationFact]
    public async Task AWrongAreaSaysWhatIsWrongAndSavesNothing()
    {
        var brand = await RidersAsync("area-wrong");
        foreach (var (area, field) in new (AreaBody, string)[]
        {
            (Area() with { Name = " " }, "name"),
            (Area() with { PostalCodes = [] }, "postalCodes"),
            (Area() with { MinimumOrder = 1.005m }, "minimumOrder"),
            (Area() with { UsualRiderId = Guid.NewGuid() }, "usualRiderId"),
            (Area() with { Times = [new(null, [], "10:00", "07:00", 0, "06:00", null)] }, "times[0].until"),
            (Area() with { Times = [new(null, [], "07:00", "10:00", 0, "10:00", null)] }, "times[0].cutoffTime"),
            (Area() with { Times = [new(null, [], "07:00", "10:00", 0, "06:00", 0)] }, "times[0].mostOrders"),
            (Area() with { Times = [new(null, [1], "07:00", "10:00", 0, "06:00", null), new(null, [], "07:00", "10:00", 0, "06:00", null)] }, "times[1].from"),
            (Area() with { Times = [new(null, [1, 2], "07:00", "10:00", 0, "06:00", null), new(null, [2, 3], "09:00", "12:00", 0, "08:00", null)] }, "times[1].from"),
            (Area() with { Times = [new(Guid.NewGuid(), [], "07:00", "10:00", 0, "06:00", null)] }, "times"),
            (Area() with { Choices = [new("today", "courier", 30m)] }, "choices.today.carriedBy"),
            (Area() with { Choices = [new("today", "own", -1m)] }, "choices.today.charge"),
            (Area() with { Choices = [new("express", "own", 30m, Express: new(5, "09:00", "21:00"))] }, "choices.express.minutes"),
            (Area() with { Choices = [new("standard", "off", 30m)] }, "choices"),
        })
        {
            var problem = await brand.Client.PostExpectingAsync(Areas, area, HttpStatusCode.BadRequest);
            Assert.True(problem.GetProperty("errors").TryGetProperty(field, out _), $"{field}: {problem}");
        }

        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>("select count(*) from public.delivery_zones where organization_id = @id", brand.OrganizationId));
    }

    [IntegrationFact]
    public async Task OnlyOwnersAndManagersSetDeliveriesUpAndOnlyWithRidersOn()
    {
        var brand = await factory.CreateBrandAsync("area-access");
        var off = await brand.Client.PostExpectingAsync(Areas, Area(), HttpStatusCode.Forbidden);
        Assert.Equal("module_off", off.Text("code"));
        await TurnOnAsync(brand);

        using var support = await factory.MemberAsync(brand, "customers", "edit");
        await support.PostExpectingAsync(Areas, Area(), HttpStatusCode.Forbidden);
        await support.PostExpectingAsync("/api/v1/delivery-zones", new { name = "Madhapur" }, HttpStatusCode.Forbidden);
        using var rider = await factory.MemberAsync(brand, "deliveries", "edit", "Suresh");
        await rider.GetExpectingOkAsync(Areas);
        await rider.PostExpectingAsync(Areas, Area(), HttpStatusCode.Forbidden);
        using var manager = await factory.MemberAsync(brand, "delivery_setup", "edit", "Meena");
        var area = await manager.PostExpectingAsync(Areas, Area(), HttpStatusCode.Created);

        var other = await RidersAsync("area-access-b");
        await other.Client.SendExpectingAsync(HttpMethod.Put, $"{Areas}/{area.Id()}", Area(), HttpStatusCode.NotFound);
        await other.Client.SendExpectingAsync(HttpMethod.Delete, $"{Areas}/{area.Id()}", null, HttpStatusCode.NotFound);
        Assert.Equal("no_areas", (await ChoicesAsync(other)).Text("state"));
    }

    [IntegrationFact]
    public async Task AnOrderKeepsTheChoiceTheTimeAndTheChargeItWasPlacedWith()
    {
        var (brand, honey, asha) = await ShopAsync("area-order");
        var area = await AddAsync(brand, Area());
        var choices = await ChoicesAsync(brand);
        Assert.Equal(("choose", "Kondapur"), (choices.Text("state"), choices.GetProperty("area").Text("name")));
        var evening = choices.GetProperty("choices").EnumerateArray().Single(c => c.Text("kind") == "tomorrow")
            .GetProperty("days")[0].GetProperty("times")[1].GetProperty("slotId").GetGuid();

        // Two at ₹100 and ₹30 to deliver.
        var placed = await PlaceAsync(brand, asha, honey, 2, new { choice = "tomorrow", date = Tomorrow, slotId = evening });
        Assert.Equal((230m, 30m, $"{Tomorrow:yyyy-MM-dd}"),
            (placed.GetProperty("totalAmount").GetDecimal(), placed.GetProperty("deliveryFee").GetDecimal(), placed.Text("targetDeliveryDate")));
        // Five come to ₹500, so delivery is free. A charge someone typed wins.
        Assert.Equal(0m, (await PlaceAsync(brand, asha, honey, 5, new { choice = "tomorrow", date = Tomorrow, slotId = evening })).GetProperty("deliveryFee").GetDecimal());
        Assert.Equal(10m, (await PlaceAsync(brand, asha, honey, 5, new { choice = "tomorrow", date = Tomorrow, slotId = evening }, fee: 10)).GetProperty("deliveryFee").GetDecimal());

        await brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Areas}/{area.Id()}", Area() with { Name = "Kondapur East", Times = [], Choices = [] }, HttpStatusCode.OK);
        var delivery = (await brand.Client.GetExpectingOkAsync($"/api/v1/orders/{placed.Id()}")).GetProperty("delivery");
        Assert.Equal(("tomorrow", "own", "Kondapur East"), (delivery.Text("choice"), delivery.Text("carriedBy"), delivery.Text("area")));
        Assert.Equal(
            (new DateTimeOffset(Tomorrow, new(17, 0), TimeSpan.FromHours(5.5)), new DateTimeOffset(Tomorrow, new(20, 0), TimeSpan.FromHours(5.5))),
            (delivery.GetProperty("from").GetDateTimeOffset(), delivery.GetProperty("until").GetDateTimeOffset()));

        // Moved to another day by hand: the old time doesn't count any more.
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/orders/{placed.Id()}", new { targetDeliveryDate = Tomorrow.AddDays(1) }, HttpStatusCode.OK);
        var moved = (await brand.Client.GetExpectingOkAsync($"/api/v1/orders/{placed.Id()}")).GetProperty("delivery");
        Assert.Equal(("pick_day", JsonValueKind.Null), (moved.Text("choice"), moved.GetProperty("from").ValueKind));
    }

    [IntegrationFact]
    public async Task TwoPeopleCannotTakeTheLastPlaceAndACancelledOrderGivesItBack()
    {
        var (brand, honey, asha) = await ShopAsync("area-race");
        var area = await AddAsync(brand, Area());
        var morning = area.GetProperty("times")[0].Id();
        object pick = new { choice = "tomorrow", date = Tomorrow, slotId = morning };
        var tries = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
            brand.Client.PostAsync("/api/v1/orders", System.Net.Http.Json.JsonContent.Create(Order(asha, honey, 1, pick)))));
        Assert.Equal((1, 5), (tries.Count(t => t.StatusCode == HttpStatusCode.Created), tries.Count(t => t.StatusCode == HttpStatusCode.Conflict)));

        var refused = await brand.Client.PostExpectingAsync("/api/v1/orders", Order(asha, honey, 1, pick), HttpStatusCode.Conflict);
        Assert.Equal("delivery_time_full", refused.Text("code"));
        Assert.True((await TomorrowsTimesAsync(brand))[0].GetProperty("isFull").GetBoolean());

        var won = await IntegrationDatabase.ScalarAsync<Guid>("select id from public.sales_orders where delivery_slot_id = @id", morning);
        await StatusAsync(brand, won, "cancelled");
        Assert.False((await TomorrowsTimesAsync(brand))[0].GetProperty("isFull").GetBoolean());
        await brand.Client.PostExpectingAsync("/api/v1/orders", Order(asha, honey, 1, pick), HttpStatusCode.Created);
    }

    [IntegrationFact]
    public async Task AnUnpaidOnlineOrderKeepsItsPlaceOnlyWhileItCanBePaid()
    {
        var (brand, honey, asha) = await ShopAsync("area-unpaid");
        var area = await AddAsync(brand, Area());
        var morning = area.GetProperty("times")[0].Id();
        var order = await PlaceAsync(brand, asha, honey, 1, new { choice = "tomorrow", date = Tomorrow, slotId = morning }, status: "draft");
        Assert.False((await TomorrowsTimesAsync(brand))[0].GetProperty("isFull").GetBoolean());

        await PayByAsync(order.Id(), 15);
        Assert.True((await TomorrowsTimesAsync(brand))[0].GetProperty("isFull").GetBoolean());
        await PayByAsync(order.Id(), -1);
        Assert.False((await TomorrowsTimesAsync(brand))[0].GetProperty("isFull").GetBoolean());

        // The place went to someone else, and then the money came after all. The order stands.
        await PlaceAsync(brand, asha, honey, 1, new { choice = "tomorrow", date = Tomorrow, slotId = morning });
        await StatusAsync(brand, order.Id(), "confirmed");
        Assert.Equal(2L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.sales_orders where delivery_slot_id = @id and status = 'confirmed'", morning));
    }

    [IntegrationFact]
    public async Task AnAppThatOnlySendsADatePaysTheAreasOwnCharge()
    {
        var shop = await factory.ShopAsync("area-app");
        var who = await factory.ShopperAsync();
        await IntegrationDatabase.ExecuteAsync(
            "update public.branded_app_settings set delivery_charge = 20 where organization_id = @id", ("id", shop.Brand.OrganizationId));
        await TurnOnAsync(shop.Brand);
        var old = await who.Client.PostExpectingAsync("/api/v1/app/quote", Basket(shop, who, Tomorrow), HttpStatusCode.OK);
        Assert.Equal(20m, old.GetProperty("deliveryFee").GetDecimal());

        var area = await IntegrationDatabase.ScalarAsync<Guid>("select id from public.delivery_zones where organization_id = @id", shop.Brand.OrganizationId);
        var body = Area() with { PostalCodes = ["560001"], MinimumOrder = 50, Choices = [new("tomorrow", "own", 37m, 100_000m)] };
        await shop.Brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Areas}/{area}", body, HttpStatusCode.OK);
        var quote = await who.Client.PostExpectingAsync("/api/v1/app/quote", Basket(shop, who, Tomorrow), HttpStatusCode.OK);
        Assert.Equal((37m, 37m, 100_000m, 50m), (
            quote.GetProperty("deliveryFee").GetDecimal(), quote.GetProperty("deliveryCharge").GetDecimal(),
            quote.GetProperty("freeDeliveryLimit").GetDecimal(), quote.GetProperty("minimumOrderAmount").GetDecimal()));
        // "Pick a day" is off, so the day after tomorrow can't be had.
        await who.Client.PostExpectingAsync("/api/v1/app/quote", Basket(shop, who, Tomorrow.AddDays(1)), HttpStatusCode.Conflict);

        var placed = await who.Client.PostExpectingAsync("/api/v1/app/checkout", Checkout(shop, who, 1, "cod", Guid.NewGuid()), HttpStatusCode.Created);
        var delivery = (await shop.Brand.Client.GetExpectingOkAsync($"/api/v1/orders/{placed.GetProperty("orderId").GetGuid()}")).GetProperty("delivery");
        Assert.Equal(("tomorrow", "own", JsonValueKind.Null), (delivery.Text("choice"), delivery.Text("carriedBy"), delivery.GetProperty("from").ValueKind));
    }

    private static object Basket(Shop shop, Shopper who, DateOnly day) => new
    {
        scope = "shiso",
        organizationId = shop.Brand.OrganizationId,
        addressId = who.AddressId,
        deliveryDate = day,
        lines = new[] { new { productId = shop.ProductId, quantity = 1 } },
    };

    private static Task PayByAsync(Guid orderId, int minutes) => IntegrationDatabase.ExecuteAsync(
        "update public.sales_orders set pay_by = now() + make_interval(mins => @minutes) where id = @id", ("minutes", minutes), ("id", orderId));

    private async Task<TestFarm> RidersAsync(string label)
    {
        var brand = await factory.CreateBrandAsync(label);
        await TurnOnAsync(brand);
        return brand;
    }

    private static Task TurnOnAsync(TestFarm brand) => IntegrationDatabase.ExecuteAsync(
        "insert into public.organization_modules (organization_id, module_code, is_enabled) values (@id, 'riders', true)", ("id", brand.OrganizationId));

    private async Task<(TestFarm Brand, Guid Honey, Guid Asha)> ShopAsync(string label)
    {
        var brand = await RidersAsync(label);
        var honey = await SizeAsync(brand, "Forest honey", "500 g");
        await ReceiveAsync(brand, honey, 100);
        return (brand, honey, await brand.CreateCustomerAsync());
    }

    private static Task<JsonElement> AddAsync(TestFarm brand, AreaBody area) => brand.Client.PostExpectingAsync(Areas, area, HttpStatusCode.Created);

    private static Task<JsonElement> ChoicesAsync(TestFarm brand) => brand.Client.GetExpectingOkAsync($"{Areas}/choices?postalCode=500084");

    private static async Task<JsonElement> TomorrowsTimesAsync(TestFarm brand) =>
        (await ChoicesAsync(brand)).GetProperty("choices").EnumerateArray().Single(c => c.Text("kind") == "tomorrow").GetProperty("days")[0].GetProperty("times");

    private static Dictionary<string, object?> Order(Guid customerId, Guid productId, int quantity, object delivery, string status = "confirmed", decimal? fee = null) => new()
    {
        ["customerId"] = customerId,
        ["status"] = status,
        ["deliveryRecipientName"] = "Asha",
        ["deliveryAddressLine1"] = "1 Test Lane",
        ["deliveryCity"] = "Hyderabad",
        ["deliveryPostalCode"] = "500 084",
        ["deliveryCountry"] = "IN",
        ["delivery"] = delivery,
        ["deliveryFee"] = fee,
        ["lines"] = new[] { new { productId, quantityOrdered = quantity } },
    };

    private static Task<JsonElement> PlaceAsync(
        TestFarm brand, Guid customerId, Guid productId, int quantity, object delivery, string status = "confirmed", decimal? fee = null) =>
        brand.Client.PostExpectingAsync("/api/v1/orders", Order(customerId, productId, quantity, delivery, status, fee), HttpStatusCode.Created);

    /// <summary>Kondapur, every day: 7 to 10 am for one order, and 5 to 8 pm without a limit. Both are always open for tomorrow.</summary>
    private static AreaBody Area() => new(
        "Kondapur", null, [], ["500084"], 0,
        [new(null, [], "07:00", "10:00", 0, "06:00", 1), new(null, [], "17:00", "20:00", 0, "18:30", null)],
        [new("express", "own", 49m, Express: new(45, "09:00", "21:00")), new("today", "own", 30m), new("tomorrow", "own", 30m, 500m)]);

    private sealed record AreaBody(
        string Name, Guid? UsualRiderId, short[] Days, string[] PostalCodes, decimal MinimumOrder, TimeBody[] Times, ChoiceBody[] Choices);

    private sealed record TimeBody(Guid? Id, short[] Days, string From, string Until, short CutoffDaysBefore, string CutoffTime, int? MostOrders);

    private sealed record ChoiceBody(string Kind, string CarriedBy, decimal Charge, decimal? FreeAbove = null, ExpressBody? Express = null);

    private sealed record ExpressBody(short Minutes, string From, string Until, short? MostOpen = null);
}
