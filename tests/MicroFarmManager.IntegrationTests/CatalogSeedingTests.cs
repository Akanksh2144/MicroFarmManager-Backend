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
        Assert.Equal(ids.Length, first.GetProperty("recipesCreated").GetInt32());
        Assert.Equal(ids.Length, first.GetProperty("productsCreated").GetInt32());

        var again = await farm.Client.PostExpectingAsync("/api/v1/catalog/fork-starter", new { templateIds = ids }, HttpStatusCode.OK);
        Assert.Equal(0, again.GetProperty("cropsCreated").GetInt32());
        Assert.Equal(0, again.GetProperty("recipesCreated").GetInt32());
        Assert.Equal(0, again.GetProperty("productsCreated").GetInt32());

        var recipes = await farm.Client.GetExpectingOkAsync("/api/v1/recipes");
        Assert.Equal(ids.Length, recipes.GetArrayLength());
        Assert.All(recipes.EnumerateArray(), recipe => Assert.True(recipe.GetProperty("isDefault").GetBoolean()));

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
            varietyName = "Russian Mammoth",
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
        Assert.Equal(created.GetProperty("varietyId").GetGuid(), product.GetProperty("cropVarietyId").GetGuid());

        var recipe = await farm.Client.GetExpectingOkAsync($"/api/v1/recipes/{created.GetProperty("recipeId").GetGuid()}");
        Assert.Equal("single_variety", recipe.Text("recipeType"));
    }
}
