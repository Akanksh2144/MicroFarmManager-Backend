using System.Net;
using System.Net.Http.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class DeliveryDispatchTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task AssignSwitchLetsAMemberSeeEveryStopAndHandItToAnyDriver()
    {
        var farm = await factory.CreateFarmAsync("dispatch");
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        var orderId = await CreateConfirmedOrderAsync(farm, day);

        var (driverA, driverAId) = await InviteAndAcceptAsync(farm, new() { ["deliveries"] = "edit" });
        var (driverB, driverBId) = await InviteAndAcceptAsync(farm, new() { ["deliveries"] = "edit" });
        var (dispatcher, _) = await InviteAndAcceptAsync(farm, new() { ["dispatch"] = "edit" });

        await farm.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{orderId}/assign", new { driverUserId = driverAId }, HttpStatusCode.NoContent);

        var allStops = await dispatcher.GetExpectingOkAsync($"/api/v1/deliveries?date={day:yyyy-MM-dd}");
        Assert.Contains(allStops.EnumerateArray(), s => s.Id() == orderId);
        var otherDriversStops = await driverB.GetExpectingOkAsync($"/api/v1/deliveries?date={day:yyyy-MM-dd}");
        Assert.DoesNotContain(otherDriversStops.EnumerateArray(), s => s.Id() == orderId);

        var drivers = await dispatcher.GetExpectingOkAsync("/api/v1/deliveries/drivers");
        var driverIds = drivers.EnumerateArray().Select(d => d.GetProperty("userId").GetGuid()).ToList();
        Assert.Contains(driverAId, driverIds);
        Assert.Contains(driverBId, driverIds);

        await dispatcher.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{orderId}/assign", new { driverUserId = driverBId }, HttpStatusCode.NoContent);
        Assert.Equal(driverBId, await IntegrationDatabase.ScalarAsync<Guid>("select assigned_driver_user_id from public.sales_orders where id = @id", orderId));

        using var takeOver = await driverA.PostAsJsonAsync($"/api/v1/deliveries/{orderId}/assign", new { driverUserId = driverAId });
        await takeOver.AssertStatusAsync(HttpStatusCode.Forbidden);
        using var driverList = await driverA.GetAsync("/api/v1/deliveries/drivers");
        await driverList.AssertStatusAsync(HttpStatusCode.Forbidden);
    }

    [IntegrationFact]
    public async Task DriverAsksToHandBackAStopAndOnlyADispatcherTakesItOff()
    {
        var farm = await factory.CreateFarmAsync("handback");
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        var orderId = await CreateConfirmedOrderAsync(farm, day);
        var (driver, driverId) = await InviteAndAcceptAsync(farm, new() { ["deliveries"] = "edit" });
        var (otherDriver, _) = await InviteAndAcceptAsync(farm, new() { ["deliveries"] = "edit" });
        await farm.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{orderId}/assign", new { driverUserId = driverId }, HttpStatusCode.NoContent);

        using (var unassign = await driver.PostAsJsonAsync($"/api/v1/deliveries/{orderId}/assign", new { driverUserId = (Guid?)null }))
        {
            await unassign.AssertStatusAsync(HttpStatusCode.Forbidden);
        }

        using (var blank = await driver.PostAsJsonAsync($"/api/v1/deliveries/{orderId}/handback", new { reason = " " }))
        {
            await blank.AssertStatusAsync(HttpStatusCode.BadRequest);
        }

        using (var notTheirs = await otherDriver.PostAsJsonAsync($"/api/v1/deliveries/{orderId}/handback", new { reason = "Too far" }))
        {
            await notTheirs.AssertStatusAsync(HttpStatusCode.Forbidden);
        }

        await driver.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{orderId}/handback", new { reason = "Vehicle issue" }, HttpStatusCode.NoContent);

        var stop = (await farm.Client.GetExpectingOkAsync($"/api/v1/deliveries?date={day:yyyy-MM-dd}")).EnumerateArray().Single(s => s.Id() == orderId);
        Assert.Equal("Vehicle issue", stop.GetProperty("handbackReason").GetString());
        Assert.Equal(driverId, stop.GetProperty("assignedDriverUserId").GetGuid());

        await farm.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{orderId}/assign", new { driverUserId = (Guid?)null }, HttpStatusCode.NoContent);
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.sales_orders where id = @id and (assigned_driver_user_id is not null or delivery_handback_reason is not null or delivery_handback_at is not null)", orderId));
    }

    [IntegrationFact]
    public async Task DispatcherOnTheirOwnStopCanHandItToAnotherDriver()
    {
        var farm = await factory.CreateFarmAsync("own-stop");
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        var orderId = await CreateConfirmedOrderAsync(farm, day);
        var (_, driverId) = await InviteAndAcceptAsync(farm, new() { ["deliveries"] = "edit" });
        await farm.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{orderId}/assign", new { driverUserId = farm.UserId }, HttpStatusCode.NoContent);

        await farm.Client.SendExpectingAsync(
            HttpMethod.Post,
            $"/api/v1/deliveries/{orderId}/assign",
            new { driverUserId = driverId },
            HttpStatusCode.NoContent);
        Assert.Equal(driverId, await IntegrationDatabase.ScalarAsync<Guid>("select assigned_driver_user_id from public.sales_orders where id = @id", orderId));
    }

    [IntegrationFact]
    public async Task UnassigningTheFirstStopRenumbersTheRestOfTheRoute()
    {
        var farm = await factory.CreateFarmAsync("unassign-renumber");
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        var (_, driverId) = await InviteAndAcceptAsync(farm, new() { ["deliveries"] = "edit" });
        var first = await CreateConfirmedOrderAsync(farm, day);
        var second = await CreateConfirmedOrderAsync(farm, day);
        var third = await CreateConfirmedOrderAsync(farm, day);

        await farm.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{first}/assign", new { driverUserId = driverId, stopSequence = 1 }, HttpStatusCode.NoContent);
        await farm.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{second}/assign", new { driverUserId = driverId, stopSequence = 2 }, HttpStatusCode.NoContent);
        await farm.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{third}/assign", new { driverUserId = driverId, stopSequence = 3 }, HttpStatusCode.NoContent);

        await farm.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{first}/assign", new { driverUserId = (Guid?)null }, HttpStatusCode.NoContent);

        Assert.True(await IntegrationDatabase.ScalarAsync<bool>(
            "select assigned_driver_user_id is null and delivery_stop_sequence is null from public.sales_orders where id = @id",
            first));
        Assert.Equal((short)1, await IntegrationDatabase.ScalarAsync<short>("select delivery_stop_sequence from public.sales_orders where id = @id", second));
        Assert.Equal((short)2, await IntegrationDatabase.ScalarAsync<short>("select delivery_stop_sequence from public.sales_orders where id = @id", third));
        Assert.Equal(driverId, await IntegrationDatabase.ScalarAsync<Guid>("select assigned_driver_user_id from public.sales_orders where id = @id", second));
        Assert.Equal(driverId, await IntegrationDatabase.ScalarAsync<Guid>("select assigned_driver_user_id from public.sales_orders where id = @id", third));
    }

    [IntegrationFact]
    public async Task AssignWithoutSequenceAppendsAtTheEndOfTheRoute()
    {
        var farm = await factory.CreateFarmAsync("assign-append");
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        var (_, driverId) = await InviteAndAcceptAsync(farm, new() { ["deliveries"] = "edit" });
        var first = await CreateConfirmedOrderAsync(farm, day);
        var second = await CreateConfirmedOrderAsync(farm, day);

        await farm.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{first}/assign", new { driverUserId = driverId, stopSequence = 1 }, HttpStatusCode.NoContent);
        await farm.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{second}/assign", new { driverUserId = driverId }, HttpStatusCode.NoContent);

        Assert.Equal((short)2, await IntegrationDatabase.ScalarAsync<short>("select delivery_stop_sequence from public.sales_orders where id = @id", second));
    }

    private static async Task<Guid> CreateConfirmedOrderAsync(TestFarm farm, DateOnly day)
    {
        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));
        var order = await farm.Client.PostExpectingAsync("/api/v1/orders", new
        {
            customerId = await farm.CreateCustomerAsync(),
            facilityId = farm.RequireFacility(),
            status = "confirmed",
            targetDeliveryDate = day,
            lines = new[] { new { productId, quantityOrdered = 4 } },
        }, HttpStatusCode.Created);
        return order.Id();
    }

    private async Task<(HttpClient Client, Guid UserId)> InviteAndAcceptAsync(TestFarm farm, Dictionary<string, string> areas)
    {
        var email = $"member-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
        var invite = await farm.Client.PostExpectingAsync("/api/v1/organization/members", new { email, displayName = "Ravi", areas }, HttpStatusCode.Created);
        var membershipId = invite.Id();

        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        using (var preTenant = factory.CreateClient(TestTokens.Issue(userId, email)))
        {
            await preTenant.PostExpectingAsync($"/api/v1/me/invitations/{membershipId}/accept", new { }, HttpStatusCode.OK);
        }

        return (factory.CreateClient(TestTokens.Issue(userId, email, farm.OrganizationId, membershipId)), userId);
    }
}
