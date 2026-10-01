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
