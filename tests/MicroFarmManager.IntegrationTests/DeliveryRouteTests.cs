using System.Net;
using System.Net.Http.Json;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Security;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class DeliveryRouteTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task OptimizeUsesRouteOptimizationForMultiPinDays()
    {
        var farm = await factory.CreateFarmAsync("route-ro-multi");
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(2);
        var (driver, driverId) = await InviteAsync(farm);
        var facilityId = farm.RequireFacility();
        await IntegrationDatabase.ExecuteAsync(
            "update public.facilities set pickup_latitude = 0, pickup_longitude = 77.5 where id = @id",
            ("id", facilityId));
        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));
        var customerId = await farm.CreateCustomerAsync();
        var ids = new List<Guid>();
        for (var i = 1; i <= 24; i++)
        {
            var id = await CreateConfirmedOrderAsync(farm, day, productId, customerId);
            await farm.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{id}/assign", new { driverUserId = driverId }, HttpStatusCode.NoContent);
            await IntegrationDatabase.ExecuteAsync(
                "update public.sales_orders set delivery_address_line1 = @line where id = @id",
                ("line", FormattableString.Invariant($"pin:{i},77.5")),
                ("id", id));
            ids.Add(id);
        }

        var before = factory.GoogleRoutes.GeocodeCalls;
        var drivesBefore = factory.GoogleRoutes.Drives.Count;
        var toursBefore = factory.GoogleRoutes.Tours.Count;
        var ordered = await driver.PostExpectingAsync("/api/v1/deliveries/optimize", new { date = day }, HttpStatusCode.OK);
        Assert.Equal(24, ordered.GetProperty("ordered").GetInt32());
        Assert.Equal(0, ordered.GetProperty("leftAfter").GetInt32());
        Assert.True(ordered.GetProperty("fromGoogle").GetBoolean());
        Assert.Equal(24, factory.GoogleRoutes.GeocodeCalls - before);
        Assert.Equal(drivesBefore, factory.GoogleRoutes.Drives.Count);
        Assert.Equal(toursBefore + 1, factory.GoogleRoutes.Tours.Count);

        var tour = factory.GoogleRoutes.Tours.Last();
        Assert.Equal(24, tour.Deliveries.Count);
        // Open tour: start at farm pickup; solver ends at the last delivery (no endLocation).
        Assert.Equal(0, tour.Start.Latitude, 3);
        Assert.Equal(77.5, tour.Start.Longitude, 3);

        var sequences = ordered.GetProperty("stops").EnumerateArray().ToDictionary(s => s.GetProperty("id").GetGuid(), s => s.GetProperty("sequence").GetInt32());
        Assert.Equal(ids.Count, sequences.Count);
        Assert.Equal(Enumerable.Range(1, 24).ToHashSet(), sequences.Values.ToHashSet());
        Assert.Equal(480, ordered.GetProperty("stops").EnumerateArray().First().GetProperty("legSeconds").GetInt32());

        var again = factory.GoogleRoutes.GeocodeCalls;
        await driver.PostExpectingAsync("/api/v1/deliveries/optimize", new { date = day }, HttpStatusCode.OK);
        Assert.Equal(again, factory.GoogleRoutes.GeocodeCalls);

        var (_, otherId) = await InviteAsync(farm);
        using var colleague = await driver.PostAsJsonAsync("/api/v1/deliveries/optimize", new { date = day, driverUserId = otherId });
        await colleague.AssertStatusAsync(HttpStatusCode.Forbidden);
    }

    [IntegrationFact]
    public async Task OptimizeUsesComputeRoutesForASinglePin()
    {
        var farm = await factory.CreateFarmAsync("route-cr-one");
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(10);
        var (driver, driverId) = await InviteAsync(farm);
        var facilityId = farm.RequireFacility();
        await IntegrationDatabase.ExecuteAsync(
            "update public.facilities set pickup_latitude = 0, pickup_longitude = 77.5 where id = @id",
            ("id", facilityId));
        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));
        var customerId = await farm.CreateCustomerAsync();
        var id = await CreateConfirmedOrderAsync(farm, day, productId, customerId);
        await farm.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{id}/assign", new { driverUserId = driverId }, HttpStatusCode.NoContent);
        await IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set delivery_address_line1 = @line where id = @id",
            ("line", "pin:1,77.5"),
            ("id", id));

        var toursBefore = factory.GoogleRoutes.Tours.Count;
        var drivesBefore = factory.GoogleRoutes.Drives.Count;
        var ordered = await driver.PostExpectingAsync("/api/v1/deliveries/optimize", new { date = day }, HttpStatusCode.OK);
        Assert.Equal(1, ordered.GetProperty("ordered").GetInt32());
        Assert.True(ordered.GetProperty("fromGoogle").GetBoolean());
        Assert.Equal(toursBefore, factory.GoogleRoutes.Tours.Count);
        Assert.Equal(drivesBefore + 1, factory.GoogleRoutes.Drives.Count);
        var drive = factory.GoogleRoutes.Drives.Last();
        Assert.Empty(drive.Waypoints);
        Assert.Equal(0, drive.Origin.Latitude, 3);
        Assert.Equal(77.5, drive.Origin.Longitude, 3);
        Assert.Equal(1, drive.Destination.Latitude, 3);
        Assert.Equal(77.5, drive.Destination.Longitude, 3);
    }

    [IntegrationFact]
    public async Task OptimizeUsesRouteOptimizationFromTwentyFivePins()
    {
        var farm = await factory.CreateFarmAsync("route-ro");
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(11);
        var (driver, driverId) = await InviteAsync(farm);
        var facilityId = farm.RequireFacility();
        await IntegrationDatabase.ExecuteAsync(
            "update public.facilities set pickup_latitude = 0, pickup_longitude = 77.5 where id = @id",
            ("id", facilityId));
        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));
        var customerId = await farm.CreateCustomerAsync();
        for (var i = 1; i <= 25; i++)
        {
            var id = await CreateConfirmedOrderAsync(farm, day, productId, customerId);
            await farm.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{id}/assign", new { driverUserId = driverId }, HttpStatusCode.NoContent);
            await IntegrationDatabase.ExecuteAsync(
                "update public.sales_orders set delivery_address_line1 = @line where id = @id",
                ("line", FormattableString.Invariant($"pin:{i},77.5")),
                ("id", id));
        }

        var drivesBefore = factory.GoogleRoutes.Drives.Count;
        var toursBefore = factory.GoogleRoutes.Tours.Count;
        var ordered = await driver.PostExpectingAsync("/api/v1/deliveries/optimize", new { date = day }, HttpStatusCode.OK);
        Assert.Equal(25, ordered.GetProperty("ordered").GetInt32());
        Assert.True(ordered.GetProperty("fromGoogle").GetBoolean());
        Assert.Equal(drivesBefore, factory.GoogleRoutes.Drives.Count);
        Assert.Equal(toursBefore + 1, factory.GoogleRoutes.Tours.Count);
        var tour = factory.GoogleRoutes.Tours.Last();
        Assert.Equal(25, tour.Deliveries.Count);
        Assert.Equal(0, tour.Start.Latitude, 3);
        Assert.Equal(77.5, tour.Start.Longitude, 3);
    }

    [IntegrationFact]
    public async Task PartialMatchIsFlaggedAndAMissingPinIsNamed()
    {
        var farm = await factory.CreateFarmAsync("partial");
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(3);
        var (driver, driverId) = await InviteAsync(farm);
        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));
        var customerId = await farm.CreateCustomerAsync();
        var placed = await CreateConfirmedOrderAsync(farm, day, productId, customerId);
        var fuzzy = await CreateConfirmedOrderAsync(farm, day, productId, customerId);
        var missing = await CreateConfirmedOrderAsync(farm, day, productId, customerId);
        foreach (var (id, line) in new[] { (placed, "pin:12.1,77.1"), (fuzzy, "pin:12.2,77.2 partial"), (missing, "somewhere unknown") })
        {
            await farm.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{id}/assign", new { driverUserId = driverId }, HttpStatusCode.NoContent);
            await IntegrationDatabase.ExecuteAsync(
                "update public.sales_orders set delivery_address_line1 = @line where id = @id",
                ("line", line),
                ("id", id));
        }

        var ordered = await driver.PostExpectingAsync(
            "/api/v1/deliveries/optimize",
            new { date = day, origin = new { latitude = 12d, longitude = 77d } },
            HttpStatusCode.OK);
        var stops = ordered.GetProperty("stops").EnumerateArray().ToDictionary(s => s.GetProperty("id").GetGuid());
        Assert.False(stops[placed].GetProperty("checkAddress").GetBoolean());
        Assert.True(stops[fuzzy].GetProperty("checkAddress").GetBoolean());
        Assert.StartsWith("Understood", stops[fuzzy].GetProperty("geocodedPlace").GetString());
        var missingNumber = await IntegrationDatabase.ScalarAsync<string>("select order_number from public.sales_orders where id = @id", missing);
        Assert.Contains(missingNumber, ordered.GetProperty("unplaced").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(0, stops[missing].GetProperty("sequence").GetInt32());
        Assert.True(await IntegrationDatabase.ScalarAsync<bool>("select delivery_stop_sequence is null from public.sales_orders where id = @id", missing));
        Assert.True(await IntegrationDatabase.ScalarAsync<bool>("select delivery_geocode_partial from public.sales_orders where id = @id", fuzzy));
    }

    [IntegrationFact]
    public async Task DragSavesTheOrderTheDriverChose()
    {
        var farm = await factory.CreateFarmAsync("drag");
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(4);
        var (driver, driverId) = await InviteAsync(farm);
        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));
        var customerId = await farm.CreateCustomerAsync();
        var first = await CreateConfirmedOrderAsync(farm, day, productId, customerId);
        var second = await CreateConfirmedOrderAsync(farm, day, productId, customerId);
        await farm.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{first}/assign", new { driverUserId = driverId, stopSequence = 1 }, HttpStatusCode.NoContent);
        await farm.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{second}/assign", new { driverUserId = driverId, stopSequence = 2 }, HttpStatusCode.NoContent);

        await driver.SendExpectingAsync(HttpMethod.Post, "/api/v1/deliveries/order", new { stopIds = new[] { second, first } }, HttpStatusCode.NoContent);
        Assert.Equal((short)1, await IntegrationDatabase.ScalarAsync<short>("select delivery_stop_sequence from public.sales_orders where id = @id", second));
        Assert.Equal((short)2, await IntegrationDatabase.ScalarAsync<short>("select delivery_stop_sequence from public.sales_orders where id = @id", first));
        Assert.True(await IntegrationDatabase.ScalarAsync<bool>("select delivery_leg_meters is null from public.sales_orders where id = @id", second));
    }

    [IntegrationFact]
    public async Task TwoStopsOnOnePinStayConsecutive()
    {
        var farm = await factory.CreateFarmAsync("same-pin");
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(8);
        var (driver, driverId) = await InviteAsync(farm);
        var facilityId = farm.RequireFacility();
        await IntegrationDatabase.ExecuteAsync(
            "update public.facilities set pickup_latitude = 17, pickup_longitude = 78 where id = @id",
            ("id", facilityId));
        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));
        var customerId = await farm.CreateCustomerAsync();
        var gateA = await CreateConfirmedOrderAsync(farm, day, productId, customerId);
        var gateB = await CreateConfirmedOrderAsync(farm, day, productId, customerId);
        var other = await CreateConfirmedOrderAsync(farm, day, productId, customerId);
        await IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set delivery_address_line1 = @line, delivery_latitude = @lat, delivery_longitude = @lng, delivery_geocoded_address = delivery_address_line1 where id = @id",
            ("line", "pin:17.1,78.1"),
            ("lat", 17.1d),
            ("lng", 78.1d),
            ("id", gateA));
        await IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set delivery_address_line1 = @line, delivery_latitude = @lat, delivery_longitude = @lng, delivery_geocoded_address = delivery_address_line1 where id = @id",
            ("line", "pin:17.1,78.1"),
            ("lat", 17.1d),
            ("lng", 78.1d),
            ("id", gateB));
        await IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set delivery_address_line1 = @line, delivery_latitude = @lat, delivery_longitude = @lng, delivery_geocoded_address = delivery_address_line1 where id = @id",
            ("line", "pin:17.4,78.4"),
            ("lat", 17.4d),
            ("lng", 78.4d),
            ("id", other));

        await farm.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{gateA}/assign", new { driverUserId = driverId }, HttpStatusCode.NoContent);
        await farm.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{gateB}/assign", new { driverUserId = driverId }, HttpStatusCode.NoContent);
        await farm.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{other}/assign", new { driverUserId = driverId }, HttpStatusCode.NoContent);
        await farm.Client.PostExpectingAsync("/api/v1/deliveries/optimize", new { date = day, driverUserId = driverId }, HttpStatusCode.OK);

        var seqA = await IntegrationDatabase.ScalarAsync<short>("select delivery_stop_sequence from public.sales_orders where id = @id", gateA);
        var seqB = await IntegrationDatabase.ScalarAsync<short>("select delivery_stop_sequence from public.sales_orders where id = @id", gateB);
        Assert.Equal(1, Math.Abs(seqA - seqB));
    }

    [IntegrationFact]
    public async Task AFailedOptimizeKeepsTheSavedOrderAndMarksIt()
    {
        var farm = await factory.CreateFarmAsync("route-fail");
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(9);
        var (_, driverId) = await InviteAsync(farm);
        var facilityId = farm.RequireFacility();
        await IntegrationDatabase.ExecuteAsync(
            "update public.facilities set pickup_latitude = 17, pickup_longitude = 78 where id = @id",
            ("id", facilityId));
        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));
        var customerId = await farm.CreateCustomerAsync();
        var first = await CreateConfirmedOrderAsync(farm, day, productId, customerId);
        var second = await CreateConfirmedOrderAsync(farm, day, productId, customerId);
        var added = await CreateConfirmedOrderAsync(farm, day, productId, customerId);
        await IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set delivery_address_line1 = 'pin:17.2,78.2', delivery_latitude = 17.2, delivery_longitude = 78.2, delivery_geocoded_address = delivery_address_line1 where id = @id",
            ("id", first));
        await IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set delivery_address_line1 = 'pin:17.3,78.3', delivery_latitude = 17.3, delivery_longitude = 78.3, delivery_geocoded_address = delivery_address_line1 where id = @id",
            ("id", second));
        await farm.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{first}/assign", new { driverUserId = driverId }, HttpStatusCode.NoContent);
        await farm.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{second}/assign", new { driverUserId = driverId }, HttpStatusCode.NoContent);
        await farm.Client.PostExpectingAsync("/api/v1/deliveries/optimize", new { date = day, driverUserId = driverId }, HttpStatusCode.OK);
        var firstSequence = await IntegrationDatabase.ScalarAsync<short>("select delivery_stop_sequence from public.sales_orders where id = @id", first);
        var secondSequence = await IntegrationDatabase.ScalarAsync<short>("select delivery_stop_sequence from public.sales_orders where id = @id", second);

        await IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set delivery_address_line1 = 'pin:64.04,78.9', delivery_latitude = 64.04, delivery_longitude = 78.9, delivery_geocoded_address = delivery_address_line1 where id = @id",
            ("id", added));
        await farm.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{added}/assign", new { driverUserId = driverId }, HttpStatusCode.NoContent);
        var failed = await farm.Client.PostExpectingAsync("/api/v1/deliveries/optimize", new { date = day, driverUserId = driverId }, HttpStatusCode.OK);
        Assert.False(failed.GetProperty("fromGoogle").GetBoolean());

        Assert.Equal(firstSequence, await IntegrationDatabase.ScalarAsync<short>("select delivery_stop_sequence from public.sales_orders where id = @id", first));
        Assert.Equal(secondSequence, await IntegrationDatabase.ScalarAsync<short>("select delivery_stop_sequence from public.sales_orders where id = @id", second));
        Assert.True(await IntegrationDatabase.ScalarAsync<short>("select delivery_stop_sequence from public.sales_orders where id = @id", added) > Math.Max(firstSequence, secondSequence));
        Assert.True(await IntegrationDatabase.ScalarAsync<bool>(
            "select delivery_leg_seconds is null and delivery_leg_meters = 0 from public.sales_orders where id = @id",
            first));
    }

    [IntegrationFact]
    public async Task SkipKeepsTheStopAndBringBackReturnsItPacked()
    {
        var farm = await factory.CreateFarmAsync("attempt");
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(5);
        var (driver, driverId) = await InviteAsync(farm);
        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));
        var customerId = await farm.CreateCustomerAsync();
        var skipped = await CreateConfirmedOrderAsync(farm, day, productId, customerId);
        var broughtBack = await CreateConfirmedOrderAsync(farm, day, productId, customerId);
        foreach (var id in new[] { skipped, broughtBack })
        {
            await farm.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{id}/assign", new { driverUserId = driverId, stopSequence = 1 }, HttpStatusCode.NoContent);
            await IntegrationDatabase.ExecuteAsync("update public.sales_orders set status = 'packed' where id = @id", ("id", id));
            await IntegrationDatabase.ExecuteAsync("update public.sales_order_lines set quantity_allocated = 2 where sales_order_id = @id", ("id", id));
            await driver.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{id}/start", new { }, HttpStatusCode.NoContent);
        }

        await driver.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{skipped}/attempt", new { outcome = "skip", reason = "not_home" }, HttpStatusCode.NoContent);
        Assert.Equal("out_for_delivery", await IntegrationDatabase.ScalarAsync<string>("select status::text from public.sales_orders where id = @id", skipped));
        Assert.Equal(driverId, await IntegrationDatabase.ScalarAsync<Guid>("select assigned_driver_user_id from public.sales_orders where id = @id", skipped));
        Assert.Equal("skip", await IntegrationDatabase.ScalarAsync<string>("select outcome from public.delivery_attempts where sales_order_id = @id", skipped));

        var listed = (await driver.GetExpectingOkAsync($"/api/v1/deliveries?date={day:yyyy-MM-dd}")).EnumerateArray().Single(s => s.GetProperty("id").GetGuid() == skipped);
        Assert.Equal("skip", listed.GetProperty("attemptOutcome").GetString());

        await driver.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{broughtBack}/attempt", new { outcome = "failed", reason = "refused" }, HttpStatusCode.NoContent);
        Assert.Equal("packed", await IntegrationDatabase.ScalarAsync<string>("select status::text from public.sales_orders where id = @id", broughtBack));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>("select count(*) from public.sales_orders where id = @id and assigned_driver_user_id is not null", broughtBack));
        Assert.Equal(2, await IntegrationDatabase.ScalarAsync<int>("select quantity_allocated from public.sales_order_lines where sales_order_id = @id", broughtBack));
        Assert.Equal("failed", await IntegrationDatabase.ScalarAsync<string>("select outcome from public.delivery_attempts where sales_order_id = @id", broughtBack));
    }

    [IntegrationFact]
    public async Task PickupPointOrdersTheDayAndRemembersItWasCollected()
    {
        var farm = await factory.CreateFarmAsync("pickup");
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(6);
        var (driver, driverId) = await InviteAsync(farm);
        var facilityId = farm.RequireFacility();
        await IntegrationDatabase.ExecuteAsync(
            "update public.facilities set address_line1 = @line where id = @id",
            ("line", "pin:17.44,78.35"),
            ("id", facilityId));

        var before = factory.GoogleRoutes.GeocodeCalls;
        var pickup = await driver.GetExpectingOkAsync($"/api/v1/deliveries/pickup?date={day:yyyy-MM-dd}");
        Assert.Equal(facilityId, pickup.GetProperty("facilityId").GetGuid());
        Assert.Equal(17.44, pickup.GetProperty("latitude").GetDouble(), 3);
        Assert.Equal(78.35, pickup.GetProperty("longitude").GetDouble(), 3);
        Assert.False(pickup.GetProperty("isOverride").GetBoolean());
        Assert.False(pickup.GetProperty("pickedUp").GetBoolean());
        Assert.Equal(before + 1, factory.GoogleRoutes.GeocodeCalls);

        await driver.GetExpectingOkAsync($"/api/v1/deliveries/pickup?date={day:yyyy-MM-dd}");
        Assert.Equal(before + 1, factory.GoogleRoutes.GeocodeCalls);

        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));
        var customerId = await farm.CreateCustomerAsync();
        var firstId = await CreateConfirmedOrderAsync(farm, day, productId, customerId);
        var secondId = await CreateConfirmedOrderAsync(farm, day, productId, customerId);
        await farm.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{firstId}/assign", new { driverUserId = driverId }, HttpStatusCode.NoContent);
        await farm.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{secondId}/assign", new { driverUserId = driverId }, HttpStatusCode.NoContent);
        await IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set delivery_address_line1 = @line where id = @id",
            ("line", "pin:17.50,78.40"),
            ("id", firstId));
        await IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set delivery_address_line1 = @line where id = @id",
            ("line", "pin:17.55,78.45"),
            ("id", secondId));

        var toursBefore = factory.GoogleRoutes.Tours.Count;
        await driver.PostExpectingAsync(
            "/api/v1/deliveries/optimize",
            new { date = day, origin = new { latitude = 0d, longitude = 0d } },
            HttpStatusCode.OK);
        Assert.Equal(toursBefore + 1, factory.GoogleRoutes.Tours.Count);
        var tour = factory.GoogleRoutes.Tours.Last();
        Assert.Equal(17.44, tour.Start.Latitude, 3);
        Assert.Equal(78.35, tour.Start.Longitude, 3);
        Assert.Equal(2, tour.Deliveries.Count);

        var marked = await driver.PostExpectingAsync("/api/v1/deliveries/pickup", new { date = day }, HttpStatusCode.OK);
        Assert.True(marked.GetProperty("pickedUp").GetBoolean());
        var again = await driver.PostExpectingAsync("/api/v1/deliveries/pickup", new { date = day }, HttpStatusCode.OK);
        Assert.True(again.GetProperty("pickedUp").GetBoolean());
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.delivery_pickups where driver_user_id = @id",
            driverId));

        var moved = await farm.Client.SendExpectingAsync(
            HttpMethod.Put,
            "/api/v1/deliveries/pickup-point",
            new { address = "pin:12.90,77.60" },
            HttpStatusCode.OK);
        Assert.True(moved.GetProperty("isOverride").GetBoolean());
        Assert.Equal(12.90, moved.GetProperty("latitude").GetDouble(), 3);

        var cleared = await farm.Client.SendExpectingAsync(
            HttpMethod.Put,
            "/api/v1/deliveries/pickup-point",
            new { clear = true },
            HttpStatusCode.OK);
        Assert.False(cleared.GetProperty("isOverride").GetBoolean());
        Assert.Equal(17.44, cleared.GetProperty("latitude").GetDouble(), 3);
    }

    [IntegrationFact]
    public async Task APlacedPinIsKeptUntilItIsForgotten()
    {
        var farm = await factory.CreateFarmAsync("placed-pin");
        var before = factory.GoogleRoutes.GeocodeCalls;
        var placed = await farm.Client.SendExpectingAsync(
            HttpMethod.Put,
            "/api/v1/deliveries/pickup-point",
            new { latitude = 17.41, longitude = 78.36 },
            HttpStatusCode.OK);
        Assert.False(placed.GetProperty("isOverride").GetBoolean());
        Assert.Equal(17.41, placed.GetProperty("latitude").GetDouble(), 3);
        Assert.Equal(78.36, placed.GetProperty("longitude").GetDouble(), 3);
        Assert.Equal(before, factory.GoogleRoutes.GeocodeCalls);

        var looked = await farm.Client.GetExpectingOkAsync("/api/v1/deliveries/place?address=pin:17.50,78.40");
        Assert.Equal(17.50, looked.GetProperty("latitude").GetDouble(), 3);
        var reversed = await farm.Client.GetExpectingOkAsync("/api/v1/deliveries/place?latitude=17.41&longitude=78.36");
        Assert.Equal("Gate", reversed.GetProperty("place").GetString());

        var forgotten = await farm.Client.SendExpectingAsync(
            HttpMethod.Put,
            "/api/v1/deliveries/pickup-point",
            new { forget = true },
            HttpStatusCode.OK);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, forgotten.GetProperty("latitude").ValueKind);
        Assert.False(forgotten.GetProperty("isOverride").GetBoolean());
    }

    [IntegrationFact]
    public async Task PathFollowsThePlacesInTheOrderTheyWereGiven()
    {
        var farm = await factory.CreateFarmAsync("path");
        var (driver, _) = await InviteAsync(farm);
        var traced = await driver.PostExpectingAsync(
            "/api/v1/deliveries/path",
            new
            {
                points = new[]
                {
                    new { latitude = 17.44, longitude = 78.35 },
                    new { latitude = 17.45, longitude = 78.40 },
                    new { latitude = 17.50, longitude = 78.42 },
                },
            },
            HttpStatusCode.OK);
        Assert.False(string.IsNullOrWhiteSpace(traced.GetProperty("overview").GetString()));
    }

    [IntegrationFact]
    public async Task PathDrawsARoadThroughMoreThanTwentySevenPlaces()
    {
        var farm = await factory.CreateFarmAsync("path-long");
        var (driver, _) = await InviteAsync(farm);
        var points = Enumerable.Range(0, 35)
            .Select(i => new { latitude = 17.40 + (i * 0.01), longitude = 78.35 + (i * 0.005) })
            .ToArray();
        var traced = await driver.PostExpectingAsync(
            "/api/v1/deliveries/path",
            new { points },
            HttpStatusCode.OK);
        Assert.False(string.IsNullOrWhiteSpace(traced.GetProperty("overview").GetString()));
    }

    [IntegrationFact]
    public async Task PathAcceptsATokenIssuedAtTheCustomAuthHost()
    {
        var email = $"path-iss-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        using var client = factory.CreateClient(TestTokens.Issue(
            userId,
            email,
            issuer: $"{SupabaseAuthentication.DefaultAuthUrl}/auth/v1"));
        var traced = await client.PostExpectingAsync(
            "/api/v1/deliveries/path",
            new
            {
                points = new[]
                {
                    new { latitude = 17.44, longitude = 78.35 },
                    new { latitude = 17.45, longitude = 78.40 },
                },
            },
            HttpStatusCode.OK);
        Assert.False(string.IsNullOrWhiteSpace(traced.GetProperty("overview").GetString()));
    }

    [IntegrationFact]
    public async Task CompletedSummaryRecoversSharedStopsAndCanEstimateMissingDistance()
    {
        var farm = await factory.CreateFarmAsync("completed-route-distance");
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(8);
        var (_, driverId) = await InviteAsync(farm);
        await IntegrationDatabase.ExecuteAsync(
            "update public.facilities set pickup_latitude = 17.44, pickup_longitude = 78.35 where id = @id",
            ("id", farm.RequireFacility()));
        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));
        var customerId = await farm.CreateCustomerAsync();
        var ids = new[]
        {
            await CreateConfirmedOrderAsync(farm, day, productId, customerId),
            await CreateConfirmedOrderAsync(farm, day, productId, customerId),
        };

        foreach (var id in ids)
        {
            await farm.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{id}/assign",
                new { driverUserId = driverId }, HttpStatusCode.NoContent);
            await IntegrationDatabase.ExecuteAsync(
                "update public.sales_orders set delivery_address_line1 = 'pin:17.50,78.40' where id = @id",
                ("id", id));
        }

        await farm.Client.PostExpectingAsync("/api/v1/deliveries/optimize", new { date = day, driverUserId = driverId }, HttpStatusCode.OK);
        var sharedMeters = await IntegrationDatabase.ScalarAsync<int>(
            "select min(delivery_leg_meters) from public.sales_orders where id = any(@ids)",
            ("ids", ids));
        Assert.Equal(0, sharedMeters);
        await IntegrationDatabase.ExecuteAsync("""
            update public.sales_orders
            set status = 'delivered', delivered_at = now(),
                delivery_leg_meters = nullif(delivery_leg_meters, 0),
                delivery_leg_seconds = nullif(delivery_leg_seconds, 0)
            where id = any(@ids)
            """, ("ids", ids));

        var path = $"/api/v1/deliveries/day-summary?date={day:yyyy-MM-dd}&driverUserId={driverId}";
        var legacy = await farm.Client.GetExpectingOkAsync(path);
        Assert.Equal(1200, legacy.GetProperty("plannedMeters").GetInt32());
        Assert.False(legacy.GetProperty("distanceReconstructed").GetBoolean());
        var board = await farm.Client.GetExpectingOkAsync($"/api/v1/deliveries?date={day:yyyy-MM-dd}");
        Assert.Equal(new[] { 1200, 0 }, board.EnumerateArray().Select(stop => stop.GetProperty("legMeters").GetInt32()));

        await IntegrationDatabase.ExecuteAsync("""
            update public.sales_orders set delivery_leg_meters = null, delivery_leg_seconds = null
            where id = any(@ids)
            """, ("ids", ids));
        var missing = await farm.Client.GetExpectingOkAsync(path);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, missing.GetProperty("plannedMeters").ValueKind);
        var estimated = await farm.Client.GetExpectingOkAsync(path + "&estimateDistance=true");
        Assert.Equal(1200, estimated.GetProperty("plannedMeters").GetInt32());
        Assert.True(estimated.GetProperty("distanceReconstructed").GetBoolean());
        var unchanged = await farm.Client.GetExpectingOkAsync(path);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, unchanged.GetProperty("plannedMeters").ValueKind);
    }

    [IntegrationFact]
    public async Task DaySummaryUsesPlannedLegsAndStopOutcomes()
    {
        var farm = await factory.CreateFarmAsync("day-summary");
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(8);
        var (driver, driverId) = await InviteAsync(farm);
        var facilityId = farm.RequireFacility();
        await IntegrationDatabase.ExecuteAsync(
            "update public.facilities set pickup_latitude = 17.44, pickup_longitude = 78.35 where id = @id",
            ("id", facilityId));
        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));
        var customerId = await farm.CreateCustomerAsync();
        var first = await CreateConfirmedOrderAsync(farm, day, productId, customerId);
        var second = await CreateConfirmedOrderAsync(farm, day, productId, customerId);
        var third = await CreateConfirmedOrderAsync(farm, day, productId, customerId);
        foreach (var (id, pin) in new[] { (first, "pin:17.50,78.40"), (second, "pin:17.55,78.45"), (third, "pin:17.60,78.50") })
        {
            await farm.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{id}/assign", new { driverUserId = driverId }, HttpStatusCode.NoContent);
            await IntegrationDatabase.ExecuteAsync(
                "update public.sales_orders set delivery_address_line1 = @line where id = @id",
                ("line", pin),
                ("id", id));
        }

        await driver.PostExpectingAsync("/api/v1/deliveries/optimize", new { date = day }, HttpStatusCode.OK);
        await driver.PostExpectingAsync("/api/v1/deliveries/pickup", new { date = day }, HttpStatusCode.OK);

        foreach (var id in new[] { first, second, third })
        {
            await IntegrationDatabase.ExecuteAsync(
                "update public.sales_orders set status = 'packed', internal_notes = @notes where id = @id",
                ("notes", $"{DeliveryImport.NotesPrefix}{day:yyyy-MM-dd}:test"),
                ("id", id));
            await driver.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{id}/start", new { }, HttpStatusCode.NoContent);
        }

        await driver.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{first}/deliver", new { }, HttpStatusCode.NoContent);
        await IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set delivered_at = @at where id = @id",
            ("at", DateTimeOffset.UtcNow.AddMinutes(-20)),
            ("id", first));
        var live = await farm.Client.GetExpectingOkAsync($"/api/v1/deliveries/day-summary?date={day:yyyy-MM-dd}&driverUserId={driverId}");
        Assert.Equal(3, live.GetProperty("totalOrders").GetInt32());
        Assert.Equal(2, live.GetProperty("pendingOrders").GetInt32());
        Assert.False(live.GetProperty("complete").GetBoolean());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, live.GetProperty("earnings").ValueKind);

        await driver.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{second}/deliver", new { }, HttpStatusCode.NoContent);
        await IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set delivered_at = @at where id = @id",
            ("at", DateTimeOffset.UtcNow.AddMinutes(-5)),
            ("id", second));
        await driver.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{third}/attempt", new { outcome = "failed", reason = "refused" }, HttpStatusCode.NoContent);

        // A re-uploaded spreadsheet cancels the old rows but leaves their driver and legs behind.
        var replaced = await CreateConfirmedOrderAsync(farm, day, productId, customerId);
        await farm.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{replaced}/assign", new { driverUserId = driverId }, HttpStatusCode.NoContent);
        await IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set status = 'cancelled', delivery_leg_meters = 50000, delivery_stop_sequence = 1 where id = @id",
            ("id", replaced));
        var liveMeters = await IntegrationDatabase.ScalarAsync<int>(
            "select coalesce(sum(delivery_leg_meters), 0)::int from public.sales_orders where id = any(@ids)",
            ("ids", new[] { first, second, third }));

        var summary = await driver.GetExpectingOkAsync($"/api/v1/deliveries/day-summary?date={day:yyyy-MM-dd}");
        Assert.Equal(driverId, summary.GetProperty("driverUserId").GetGuid());
        Assert.Equal(2, summary.GetProperty("successful").GetInt32());
        Assert.Equal(1, summary.GetProperty("failed").GetInt32());
        Assert.Equal(0, summary.GetProperty("skipped").GetInt32());
        Assert.True(summary.GetProperty("complete").GetBoolean());
        Assert.True(summary.GetProperty("plannedMeters").GetInt32() >= 2400);
        Assert.Equal(liveMeters, summary.GetProperty("plannedMeters").GetInt32());
        Assert.True(summary.GetProperty("avgSecondsBetweenStops").GetInt32() >= 60);
        Assert.NotEqual(System.Text.Json.JsonValueKind.Null, summary.GetProperty("startedAt").ValueKind);
        Assert.NotEqual(System.Text.Json.JsonValueKind.Null, summary.GetProperty("endedAt").ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, summary.GetProperty("earnings").ValueKind);

        var members = await farm.Client.GetExpectingOkAsync("/api/v1/organization/members");
        Guid? membershipId = null;
        foreach (var member in members.EnumerateArray())
        {
            if (member.TryGetProperty("userId", out var userId) && userId.ValueKind != System.Text.Json.JsonValueKind.Null && userId.GetGuid() == driverId)
            {
                membershipId = member.GetProperty("id").GetGuid();
                break;
            }
        }

        Assert.NotNull(membershipId);
        await farm.Client.SendExpectingAsync(
            HttpMethod.Patch,
            $"/api/v1/organization/members/{membershipId}",
            new { deliveryPay = new { perKmMinor = 1000, perStopMinor = 2000, combine = "sum" } },
            HttpStatusCode.OK);

        var paid = await driver.GetExpectingOkAsync($"/api/v1/deliveries/day-summary?date={day:yyyy-MM-dd}");
        var earnings = paid.GetProperty("earnings");
        Assert.Equal("INR", earnings.GetProperty("currency").GetString());
        Assert.Equal("sum", earnings.GetProperty("combine").GetString());
        Assert.Equal(1000, earnings.GetProperty("perKmMinor").GetInt32());
        Assert.Equal(2000, earnings.GetProperty("perStopMinor").GetInt32());
        Assert.Equal(2, earnings.GetProperty("successfulStops").GetInt32());
        Assert.True(earnings.GetProperty("distanceCounted").GetBoolean());
        Assert.True(earnings.GetProperty("stopsCounted").GetBoolean());
        Assert.Equal(4000, earnings.GetProperty("stopsMinor").GetInt32());
        Assert.True(earnings.GetProperty("totalMinor").GetInt32() >= 4000);
    }

    private static async Task<Guid> CreateConfirmedOrderAsync(TestFarm farm, DateOnly day, Guid productId, Guid customerId)
    {
        var order = await farm.Client.PostExpectingAsync("/api/v1/orders", new
        {
            customerId,
            facilityId = farm.RequireFacility(),
            status = "confirmed",
            targetDeliveryDate = day,
            lines = new[] { new { productId, quantityOrdered = 4 } },
        }, HttpStatusCode.Created);
        return order.Id();
    }

    private async Task<(HttpClient Client, Guid UserId)> InviteAsync(TestFarm farm)
    {
        var email = $"driver-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
        var invite = await farm.Client.PostExpectingAsync("/api/v1/organization/members", new { email, displayName = "Ravi", areas = new Dictionary<string, string> { ["deliveries"] = "edit" } }, HttpStatusCode.Created);
        var membershipId = invite.Id();
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        using (var preTenant = factory.CreateClient(TestTokens.Issue(userId, email)))
        {
            await preTenant.PostExpectingAsync($"/api/v1/me/invitations/{membershipId}/accept", new { }, HttpStatusCode.OK);
        }

        return (factory.CreateClient(TestTokens.Issue(userId, email, farm.OrganizationId, membershipId)), userId);
    }
}
