using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class OrderFulfillmentTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task OrderIsPackedFromStockAndDelivered()
    {
        var farm = await factory.CreateFarmAsync("fulfil");
        var (order, productId) = await CreateOrderAsync(farm, quantity: 10);
        var orderId = order.Id();
        var lineId = order.GetProperty("lines")[0].Id();

        await farm.Client.PostExpectingAsync($"/api/v1/orders/{orderId}/status", new { status = "confirmed" }, HttpStatusCode.OK);
        await farm.Client.PostExpectingAsync($"/api/v1/orders/{orderId}/status", new { status = "in_preparation" }, HttpStatusCode.OK);

        var stock = await farm.Client.PostExpectingAsync("/api/v1/packaged-stock", new
        {
            facilityId = farm.RequireFacility(),
            productId,
            unitsPackaged = 25,
            packDate = DateOnly.FromDateTime(DateTime.UtcNow),
            bestByDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(7)),
        }, HttpStatusCode.Created);

        await farm.Client.PostExpectingAsync("/api/v1/harvest/allocate", new
        {
            salesOrderLineId = lineId,
            quantity = 10,
            packagedStockId = stock.Id(),
        }, HttpStatusCode.Created);

        var packed = await farm.Client.GetExpectingOkAsync($"/api/v1/orders/{orderId}");
        Assert.Equal("packed", packed.Text("status"));
        Assert.Equal("fulfilled", packed.Text("fulfillmentStatus"));

        await farm.Client.PostExpectingAsync($"/api/v1/orders/{orderId}/status", new { status = "out_for_delivery" }, HttpStatusCode.OK);
        await farm.Client.PostExpectingAsync($"/api/v1/orders/{orderId}/status", new { status = "delivered" }, HttpStatusCode.OK);

        var delivered = await farm.Client.GetExpectingOkAsync($"/api/v1/orders/{orderId}");
        Assert.Equal("delivered", delivered.Text("status"));

        using var cancelAfterDelivery = await farm.Client.PostAsJsonAsync($"/api/v1/orders/{orderId}/cancel", new { });
        await cancelAfterDelivery.AssertClientErrorAsync();
    }

    [IntegrationFact]
    public async Task AllocationRequiresARealMatchingLotWithEnoughStock()
    {
        var farm = await factory.CreateFarmAsync("alloc");
        var (order, productId) = await CreateOrderAsync(farm, quantity: 10);
        var lineId = order.GetProperty("lines")[0].Id();
        await farm.Client.PostExpectingAsync($"/api/v1/orders/{order.Id()}/status", new { status = "confirmed" }, HttpStatusCode.OK);

        var smallLot = await CreateLotAsync(farm, productId, units: 4);
        var otherProduct = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync("Radish")), "Radish 50g");
        var otherLot = await CreateLotAsync(farm, otherProduct, units: 50);

        using var withoutLot = await farm.Client.PostAsJsonAsync("/api/v1/harvest/allocate", new { salesOrderLineId = lineId, quantity = 2 });
        await withoutLot.AssertStatusAsync(HttpStatusCode.BadRequest);

        using var wrongProduct = await farm.Client.PostAsJsonAsync(
            "/api/v1/harvest/allocate", new { salesOrderLineId = lineId, quantity = 2, packagedStockId = otherLot });
        await wrongProduct.AssertStatusAsync(HttpStatusCode.BadRequest);

        using var tooMuchFromLot = await farm.Client.PostAsJsonAsync(
            "/api/v1/harvest/allocate", new { salesOrderLineId = lineId, quantity = 5, packagedStockId = smallLot });
        await tooMuchFromLot.AssertStatusAsync(HttpStatusCode.Conflict);

        var bigLot = await CreateLotAsync(farm, productId, units: 50);
        using var moreThanOrdered = await farm.Client.PostAsJsonAsync(
            "/api/v1/harvest/allocate", new { salesOrderLineId = lineId, quantity = 11, packagedStockId = bigLot });
        await moreThanOrdered.AssertStatusAsync(HttpStatusCode.Conflict);

        await farm.Client.PostExpectingAsync(
            "/api/v1/harvest/allocate", new { salesOrderLineId = lineId, quantity = 4, packagedStockId = smallLot }, HttpStatusCode.Created);
        var partial = await farm.Client.GetExpectingOkAsync($"/api/v1/orders/{order.Id()}");
        Assert.Equal("partially_fulfilled", partial.Text("fulfillmentStatus"));

        using var lotNowReserved = await farm.Client.PostAsJsonAsync(
            "/api/v1/harvest/allocate", new { salesOrderLineId = lineId, quantity = 1, packagedStockId = smallLot });
        await lotNowReserved.AssertStatusAsync(HttpStatusCode.Conflict);
    }

    [IntegrationFact]
    public async Task OrderTotalsAreComputedFromLines()
    {
        var farm = await factory.CreateFarmAsync("totals");
        var (order, _) = await CreateOrderAsync(farm, quantity: 4, unitPrice: 250m, discountPercent: 10m, taxRatePercent: 5m);

        // 4 x 250 = 1000, 10% discount = 100, 5% tax on 900 = 45.
        Assert.Equal(1000m, order.GetProperty("subtotalAmount").GetDecimal());
        Assert.Equal(100m, order.GetProperty("discountAmount").GetDecimal());
        Assert.Equal(45m, order.GetProperty("taxAmount").GetDecimal());
        Assert.Equal(945m, order.GetProperty("totalAmount").GetDecimal());
    }

    [IntegrationFact]
    public async Task DraftOrderCanBeEditedAndCancelled()
    {
        var farm = await factory.CreateFarmAsync("cancel");
        var (order, _) = await CreateOrderAsync(farm, quantity: 3);
        var orderId = order.Id();

        using var edit = await farm.Client.PatchAsJsonAsync($"/api/v1/orders/{orderId}", new { internalNotes = "Leave at back door" });
        await edit.AssertStatusAsync(HttpStatusCode.OK);

        await farm.Client.PostExpectingAsync($"/api/v1/orders/{orderId}/cancel", new { }, HttpStatusCode.OK);

        var cancelled = await farm.Client.GetExpectingOkAsync($"/api/v1/orders/{orderId}");
        Assert.Equal("cancelled", cancelled.Text("status"));
    }

    [IntegrationFact]
    public async Task OrderCannotSkipStatuses()
    {
        var farm = await factory.CreateFarmAsync("orderskip");
        var (order, _) = await CreateOrderAsync(farm, quantity: 1);

        using var response = await farm.Client.PostAsJsonAsync($"/api/v1/orders/{order.Id()}/status", new { status = "delivered" });

        await response.AssertStatusAsync(HttpStatusCode.Conflict);
    }

    [IntegrationFact]
    public async Task PackagedStockCanBeAdjustedAndDispatched()
    {
        var farm = await factory.CreateFarmAsync("stock");
        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));

        var stock = await farm.Client.PostExpectingAsync("/api/v1/packaged-stock", new
        {
            facilityId = farm.RequireFacility(),
            productId,
            unitsPackaged = 20,
        }, HttpStatusCode.Created);
        var stockId = stock.Id();

        await farm.Client.SendExpectingAsync(
            HttpMethod.Patch, $"/api/v1/packaged-stock/{stockId}/adjust", new { unitsDelta = -2, reason = "Damaged" }, HttpStatusCode.OK);
        await farm.Client.PostExpectingAsync(
            $"/api/v1/packaged-stock/{stockId}/dispatch", new { unitsDispatched = 5, reason = "Farmers market" }, HttpStatusCode.OK);

        using var overDispatch = await farm.Client.PostAsJsonAsync(
            $"/api/v1/packaged-stock/{stockId}/dispatch", new { unitsDispatched = 500 });
        await overDispatch.AssertStatusAsync(HttpStatusCode.BadRequest);

        var list = await farm.Client.GetExpectingOkAsync("/api/v1/packaged-stock");
        var item = list.EnumerateArray().Single(entry => entry.Id() == stockId);
        Assert.Equal(13, item.GetProperty("unitsOnHand").GetInt32());
    }

    private static async Task<Guid> CreateLotAsync(TestFarm farm, Guid productId, int units)
    {
        var lot = await farm.Client.PostExpectingAsync("/api/v1/packaged-stock", new
        {
            facilityId = farm.RequireFacility(),
            productId,
            unitsPackaged = units,
        }, HttpStatusCode.Created);
        return lot.Id();
    }

    private static async Task<(JsonElement Order, Guid ProductId)> CreateOrderAsync(
        TestFarm farm,
        int quantity,
        decimal unitPrice = 150m,
        decimal discountPercent = 0m,
        decimal taxRatePercent = 0m)
    {
        var customerId = await farm.CreateCustomerAsync();
        var productId = await farm.CreateProductAsync(
            await farm.CreateVarietyAsync(await farm.CreateCropAsync()), unitPrice: unitPrice);

        var order = await farm.Client.PostExpectingAsync("/api/v1/orders", new
        {
            customerId,
            facilityId = farm.RequireFacility(),
            targetDeliveryDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(3)),
            lines = new[]
            {
                new
                {
                    productId,
                    productName = "Sunflower 100g",
                    quantityOrdered = quantity,
                    unitPrice,
                    discountPercent,
                    taxRatePercent,
                },
            },
        }, HttpStatusCode.Created);

        return (order, productId);
    }
}
