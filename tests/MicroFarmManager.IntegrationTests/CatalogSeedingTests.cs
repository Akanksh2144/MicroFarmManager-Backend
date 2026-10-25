using System.Net;
using System.Net.Http.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class CatalogSeedingTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task StarterTemplatesImportOnceAndAreReadyToPlantAndSell()
    {
        var farm = await factory.CreateFarmAsync("starters");
        var templates = await farm.Client.GetExpectingOkAsync("/api/v1/catalog/templates");
        var ids = templates.EnumerateArray().Select(template => template.Text("id")).ToArray();
        Assert.NotEmpty(ids);

        var first = await farm.Client.PostExpectingAsync("/api/v1/catalog/fork-starter", new { templateIds = ids }, HttpStatusCode.OK);
        Assert.Equal(ids.Length, first.GetProperty("cropsCreated").GetInt32());
        Assert.Equal(ids.Length, first.GetProperty("productsCreated").GetInt32());

        var again = await farm.Client.PostExpectingAsync("/api/v1/catalog/fork-starter", new { templateIds = ids }, HttpStatusCode.OK);
        Assert.Equal(0, again.GetProperty("cropsCreated").GetInt32());
        Assert.Equal(0, again.GetProperty("productsCreated").GetInt32());

        var crops = await farm.Client.GetExpectingOkAsync("/api/v1/crops");
        Assert.Equal(ids.Length, crops.GetArrayLength());
        Assert.All(crops.EnumerateArray(), crop => Assert.True(crop.GetProperty("seedDensityGrams").GetDecimal() > 0));

        var products = await farm.Client.GetExpectingOkAsync("/api/v1/products");
        Assert.Contains(products.EnumerateArray(), product => product.Text("sku") == "mg-sunflower");
    }

    [IntegrationFact]
    public async Task UnknownStarterTemplateIsRejected()
    {
        var farm = await factory.CreateFarmAsync("badtpl");

        using var response = await farm.Client.PostAsJsonAsync(
            "/api/v1/catalog/fork-starter", new { templateIds = new[] { "tpl-sunflower", "tpl-dragonfruit" } });

        await response.AssertStatusAsync(HttpStatusCode.BadRequest);
    }

    [IntegrationFact]
    public async Task CustomEntryCreatesTheWholeChainAndReusesAnExistingCrop()
    {
        var farm = await factory.CreateFarmAsync("custom");
        await farm.Client.PostExpectingAsync(
            "/api/v1/catalog/fork-starter", new { templateIds = new[] { "tpl-mg-sunflower" } }, HttpStatusCode.OK);

        var created = await farm.Client.PostExpectingAsync("/api/v1/catalog/custom-entry", new
        {
            cropName = "sunflower shoots",
            seedDensityGrams = 110m,
            germinationDays = 3m,
            lightDays = 7m,
            expectedYieldGrams = 450m,
            productName = "Sunflower Shoots (100g)",
            productSku = "SKU-SUN-100G",
            targetNetWeightGrams = 100m,
            unitPrice = 4.5m,
        }, HttpStatusCode.Created);

        var crops = await farm.Client.GetExpectingOkAsync("/api/v1/crops");
        Assert.Equal(1, crops.GetArrayLength());
        Assert.Equal(crops[0].Id(), created.GetProperty("cropId").GetGuid());

        var product = await farm.Client.GetExpectingOkAsync($"/api/v1/products/{created.GetProperty("productId").GetGuid()}");
        Assert.Equal("sku-sun-100g", product.Text("sku"));
        Assert.Equal(created.GetProperty("cropId").GetGuid(), product.GetProperty("cropId").GetGuid());

        var crop = await farm.Client.GetExpectingOkAsync($"/api/v1/crops/{created.GetProperty("cropId").GetGuid()}");
        Assert.Equal("single", crop.Text("cropKind"));
    }
}
