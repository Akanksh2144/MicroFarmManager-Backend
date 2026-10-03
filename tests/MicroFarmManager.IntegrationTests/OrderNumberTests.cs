using System.Net;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class OrderNumberTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task NewOrdersAreNumberedInSequenceAndSkipNumbersInUse()
    {
        var farm = await factory.CreateFarmAsync("ordnum");
        var customerId = await farm.CreateCustomerAsync();
        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));

        async Task<string> PlaceAsync(string? orderNumber = null)
        {
            var order = await farm.Client.PostExpectingAsync("/api/v1/orders", new
            {
                customerId,
                facilityId = farm.RequireFacility(),
                orderNumber,
                lines = new[] { new { productId, quantityOrdered = 1 } },
            }, HttpStatusCode.Created);
            return order.Text("orderNumber");
        }

        Assert.Equal("so-1001", await PlaceAsync());
        Assert.Equal("so-1002", await PlaceAsync("SO-1002"));
        Assert.Equal("so-1003", await PlaceAsync());
        Assert.Equal("so-1004", await PlaceAsync());
    }

    [IntegrationFact]
    public async Task FarmsCountSeparately()
    {
        var first = await factory.CreateFarmAsync("ordnuma");
        var second = await factory.CreateFarmAsync("ordnumb");

        foreach (var farm in new[] { first, second })
        {
            var number = await IntegrationDatabase.ScalarAsync<string>(
                "select public.next_order_number(@id, 'ts')", farm.OrganizationId);
            Assert.Equal("ts-1001", number);
        }
    }
}
