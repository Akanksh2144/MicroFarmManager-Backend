using System.Net;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class ProductSalesReportTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task ProductSalesCountsPacksOnDeliveredOrders()
    {
        var farm = await factory.CreateFarmAsync("product-sales");
        var varietyId = await farm.CreateVarietyAsync(await farm.CreateCropAsync());
        var productId = await farm.CreateProductAsync(varietyId);
        var customerId = await farm.CreateCustomerAsync();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        var delivered = await farm.Client.PostExpectingAsync("/api/v1/orders", new
        {
            customerId,
            facilityId = farm.RequireFacility(),
            targetDeliveryDate = today,
            lines = new[] { new { productId, productName = "Sunflower 100g", quantityOrdered = 6, unitPrice = 150m } },
        }, HttpStatusCode.Created);
        await farm.Client.PostExpectingAsync("/api/v1/orders", new
        {
            customerId,
            facilityId = farm.RequireFacility(),
            targetDeliveryDate = today,
            lines = new[] { new { productId, productName = "Sunflower 100g", quantityOrdered = 20, unitPrice = 150m } },
        }, HttpStatusCode.Created);

        await IntegrationDatabase.ExecuteAsync(
            """
            update public.sales_orders
            set status = 'delivered', actual_delivery_date = order_date
            where id = @id
            """,
            ("id", delivered.Id()));

        var report = await farm.Client.GetExpectingOkAsync(
            $"/api/v1/reports/product-sales?from={today.AddDays(-1):yyyy-MM-dd}&to={today.AddDays(1):yyyy-MM-dd}");
        var row = Assert.Single(report.GetProperty("rows").EnumerateArray());
        Assert.Equal(productId, row.GetProperty("productId").GetGuid());
        Assert.Equal(varietyId, row.GetProperty("cropVarietyId").GetGuid());
        Assert.Equal("single_variety_cut", row.Text("productType"));
        Assert.Equal(6, row.GetProperty("packs").GetInt32());

        var empty = await farm.Client.GetExpectingOkAsync("/api/v1/reports/product-sales?from=2000-01-01&to=2000-01-02");
        Assert.Equal(0, empty.GetProperty("rows").GetArrayLength());
    }
}
