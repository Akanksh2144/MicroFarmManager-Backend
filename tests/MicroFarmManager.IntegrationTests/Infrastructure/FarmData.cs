using System.Net;
using System.Net.Http;

namespace MicroFarmManager.IntegrationTests.Infrastructure;

/// <summary>Builds the catalog records that most write paths depend on.</summary>
public static class FarmData
{
    private static object GrowDefaults => new
    {
        traySize = "1020_shallow",
        medium = "coco_coir",
        seedDensityGrams = 200m,
        soakHours = 8m,
        germinationDays = 3m,
        lightDays = 7m,
        expectedYieldGrams = 450m,
    };

    public static async Task<Guid> CreateCropAsync(this TestFarm farm, string name = "Sunflower")
    {
        var crop = await farm.Client.PostExpectingAsync("/api/v1/crops", new
        {
            name = $"{name} {Guid.NewGuid():N}"[..30],
            category = "microgreens",
            traySize = "1020_shallow",
            medium = "coco_coir",
            seedDensityGrams = 200m,
            soakHours = 8m,
            germinationDays = 3m,
            lightDays = 7m,
            expectedYieldGrams = 450m,
        }, HttpStatusCode.Created);
        return crop.Id();
    }

    /// <summary>Ensures grow parameters exist on an existing crop (legacy test helper).</summary>
    public static async Task<Guid> CreateVarietyAsync(this TestFarm farm, Guid cropId)
    {
        await farm.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/crops/{cropId}", GrowDefaults, HttpStatusCode.OK);
        return cropId;
    }

    /// <summary>Returns the crop id ready for batch creation (legacy test helper).</summary>
    public static Task<Guid> CreateRecipeAsync(this TestFarm farm, Guid cropId) =>
        farm.CreateVarietyAsync(cropId);

    public static async Task<Guid> CreateProductAsync(
        this TestFarm farm,
        Guid cropId,
        string name = "Sunflower 100g",
        decimal unitPrice = 150m)
    {
        var product = await farm.Client.PostExpectingAsync("/api/v1/products", new
        {
            name = $"{name} {Guid.NewGuid():N}"[..(name.Length + 7)],
            cropId,
            targetNetWeightGrams = 100m,
            unitPrice,
        }, HttpStatusCode.Created);
        return product.Id();
    }

    public static async Task<Guid> CreateBatchAsync(this TestFarm farm, Guid cropId, int trayCount)
    {
        var batch = await farm.Client.PostExpectingAsync("/api/v1/batches", new
        {
            facilityId = farm.RequireFacility(),
            cropId,
            trayCount,
            targetHarvestAt = DateTimeOffset.UtcNow.AddDays(10),
        }, HttpStatusCode.Created);
        return batch.Id();
    }

    /// <summary>Harvests are only accepted once a batch is growing.</summary>
    public static async Task AdvanceToGrowingAsync(this TestFarm farm, Guid batchId)
    {
        foreach (var stage in new[] { "soaking", "germinating", "growing" })
        {
            await farm.Client.PostExpectingAsync($"/api/v1/batches/{batchId}/advance", new { status = stage }, HttpStatusCode.OK);
        }
    }

    public static async Task<Guid> CreateGrowingBatchAsync(this TestFarm farm, Guid cropId, int trayCount)
    {
        var batchId = await farm.CreateBatchAsync(cropId, trayCount);
        await farm.AdvanceToGrowingAsync(batchId);
        return batchId;
    }

    /// <summary>Packaged stock must be sourced from a harvest of the product's crop.</summary>
    public static async Task<Guid> CreateHarvestLogAsync(this TestFarm farm, Guid cropId, decimal grossYieldGrams = 5000m)
    {
        var batchId = await farm.CreateGrowingBatchAsync(cropId, trayCount: 10);
        var log = await farm.Client.PostExpectingAsync(
            "/api/v1/harvest/log", new { batchId, traysHarvested = 10, grossYieldGrams }, HttpStatusCode.Created);
        return log.Id();
    }

    public static async Task<Guid> CreateCustomerAsync(this TestFarm farm, string name = "Green Bowl Cafe")
    {
        var customer = await farm.Client.PostExpectingAsync("/api/v1/customers", new
        {
            name,
            customerType = "restaurant",
            email = "orders@greenbowl.example",
            currency = "INR",
            deliveryCountry = "IN",
            deliveryAddressLine1 = "12 MG Road",
            deliveryCity = "Bengaluru",
            deliveryPostalCode = "560001",
        }, HttpStatusCode.Created);
        return customer.Id();
    }

    public static Guid RequireFacility(this TestFarm farm) =>
        farm.FacilityId ?? throw new InvalidOperationException("Onboarding did not create a facility.");
}
