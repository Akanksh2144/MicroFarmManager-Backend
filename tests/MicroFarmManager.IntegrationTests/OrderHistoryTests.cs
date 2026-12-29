using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class OrderHistoryTests(ApiFactory factory)
{
    private const string History = "/api/v1/orders/history";

    [IntegrationFact]
    public async Task HistoryPagesDeliveredAndCancelledOrdersAndOpenListsWhatStillNeedsAction()
    {
        var farm = await factory.CreateFarmAsync("orderhist");
        var cafe = await farm.CreateCustomerAsync("Green Bowl Cafe");
        var bakery = await farm.CreateCustomerAsync("Sunrise Bakery");
        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));

        async Task<JsonElement> PlaceAsync(Guid customerId) =>
            await farm.Client.PostExpectingAsync("/api/v1/orders", new
            {
                customerId,
                facilityId = farm.RequireFacility(),
                lines = new[] { new { productId, quantityOrdered = 1 } },
            }, HttpStatusCode.Created);

        var cafeDelivered = await PlaceAsync(cafe);
        var bakeryDelivered = await PlaceAsync(bakery);
        var bakeryCancelled = await PlaceAsync(bakery);
        var stillOpen = await PlaceAsync(cafe);

        foreach (var order in new[] { cafeDelivered, bakeryDelivered })
        {
            await IntegrationDatabase.ExecuteAsync(
                "update public.sales_orders set status = 'delivered', actual_delivery_date = order_date where id = @id", ("id", order.Id()));
        }
        await farm.Client.PostExpectingAsync($"/api/v1/orders/{bakeryCancelled.Id()}/cancel", new { reason = "Closed" }, HttpStatusCode.OK);

        var all = await farm.Client.GetExpectingOkAsync(History);
        Assert.Equal(3, all.GetProperty("total").GetInt32());
        var ids = all.GetProperty("items").EnumerateArray().Select(i => i.Id()).ToList();
        Assert.Equal(3, ids.Count);
        Assert.DoesNotContain(stillOpen.Id(), ids);
        Assert.All(all.GetProperty("items").EnumerateArray(), i => Assert.Equal("farm", i.Text("channel")));

        var page = await farm.Client.GetExpectingOkAsync($"{History}?limit=1&offset=1");
        Assert.Equal(3, page.GetProperty("total").GetInt32());
        Assert.Equal(ids[1], Assert.Single(page.GetProperty("items").EnumerateArray()).Id());

        var beyond = await farm.Client.GetExpectingOkAsync($"{History}?offset=10");
        Assert.Equal(3, beyond.GetProperty("total").GetInt32());
        Assert.Empty(beyond.GetProperty("items").EnumerateArray());

        var cancelled = await farm.Client.GetExpectingOkAsync($"{History}?status=cancelled");
        Assert.Equal(bakeryCancelled.Id(), Assert.Single(cancelled.GetProperty("items").EnumerateArray()).Id());

        var byCustomer = await farm.Client.GetExpectingOkAsync($"{History}?q=sunrise");
        Assert.Equal(2, byCustomer.GetProperty("total").GetInt32());

        var shortNumber = "#" + cafeDelivered.Text("orderNumber").ToUpperInvariant().Replace("-", string.Empty);
        var byNumber = await farm.Client.GetExpectingOkAsync($"{History}?q={Uri.EscapeDataString(shortNumber)}");
        Assert.Equal(cafeDelivered.Id(), Assert.Single(byNumber.GetProperty("items").EnumerateArray()).Id());

        var shiso = await farm.Client.GetExpectingOkAsync($"{History}?channel=shiso");
        Assert.Equal(0, shiso.GetProperty("total").GetInt32());
        await farm.Client.SendExpectingAsync(HttpMethod.Get, $"{History}?channel=tatsoi", null, HttpStatusCode.BadRequest);
        await farm.Client.SendExpectingAsync(HttpMethod.Get, $"{History}?channel=fax", null, HttpStatusCode.BadRequest);
        await farm.Client.SendExpectingAsync(HttpMethod.Get, $"{History}?status=draft", null, HttpStatusCode.BadRequest);
        await farm.Client.SendExpectingAsync(HttpMethod.Get, $"{History}?limit=101", null, HttpStatusCode.BadRequest);

        var open = await farm.Client.GetExpectingOkAsync("/api/v1/orders?view=open");
        var openIds = open.EnumerateArray().Select(o => o.Id()).ToHashSet();
        Assert.Equal(3, openIds.Count);
        Assert.Contains(stillOpen.Id(), openIds);
        Assert.Contains(cafeDelivered.Id(), openIds);
        Assert.DoesNotContain(bakeryCancelled.Id(), openIds);

        await IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set payment_status = 'paid' where id = @id", ("id", cafeDelivered.Id()));
        var openAfterPaying = await farm.Client.GetExpectingOkAsync("/api/v1/orders?view=open");
        Assert.DoesNotContain(cafeDelivered.Id(), openAfterPaying.EnumerateArray().Select(o => o.Id()));
        await farm.Client.SendExpectingAsync(HttpMethod.Get, "/api/v1/orders?view=closed", null, HttpStatusCode.BadRequest);
    }
}
