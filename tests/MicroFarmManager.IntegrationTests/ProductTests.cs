using System.Net;
using System.Net.Http.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class ProductTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task ProductCanBeCreatedEditedAndDeactivated()
    {
        var farm = await factory.CreateFarmAsync("product");
        var varietyId = await farm.CreateVarietyAsync(await farm.CreateCropAsync());

        var created = await farm.Client.PostExpectingAsync("/api/v1/products", new
        {
            name = "Sunflower Shoots 100g",
            cropVarietyId = varietyId,
            targetNetWeightGrams = 100m,
            unitPrice = 120m,
        }, HttpStatusCode.Created);
        var productId = created.Id();

        Assert.Equal("sunflower-shoots-100g", created.Text("sku"));
        Assert.Equal("single_variety_cut", created.Text("productType"));
        Assert.Matches("^[A-Z]{3}$", created.Text("currency"));

        var updated = await farm.Client.SendExpectingAsync(
            HttpMethod.Patch, $"/api/v1/products/{productId}", new { unitPrice = 135m, sku = "SUN 100G" }, HttpStatusCode.OK);
        Assert.Equal(135m, updated.GetProperty("unitPrice").GetDecimal());
        Assert.Equal("sun-100g", updated.Text("sku"));

        using var delete = await farm.Client.DeleteAsync($"/api/v1/products/{productId}");
        await delete.AssertStatusAsync(HttpStatusCode.NoContent);

        var active = await farm.Client.GetExpectingOkAsync("/api/v1/products");
        Assert.DoesNotContain(active.EnumerateArray(), product => product.Id() == productId);

        var all = await farm.Client.GetExpectingOkAsync("/api/v1/products?includeInactive=true");
        Assert.Contains(all.EnumerateArray(), product => product.Id() == productId);
    }

    [IntegrationFact]
    public async Task ProductShapeIsValidated()
    {
        var farm = await factory.CreateFarmAsync("prodshape");

        using var singleWithoutVariety = await farm.Client.PostAsJsonAsync(
            "/api/v1/products", new { name = "Mystery 100g", productType = "single_variety_cut", unitPrice = 100m });
        await singleWithoutVariety.AssertStatusAsync(HttpStatusCode.BadRequest);

        using var badSku = await farm.Client.PostAsJsonAsync(
            "/api/v1/products", new { name = "Tray", productType = "live_tray", sku = "x", unitPrice = 100m });
        await badSku.AssertStatusAsync(HttpStatusCode.BadRequest);

        using var negativePrice = await farm.Client.PostAsJsonAsync(
            "/api/v1/products", new { name = "Tray", productType = "live_tray", unitPrice = -1m });
        await negativePrice.AssertStatusAsync(HttpStatusCode.BadRequest);

        var first = await farm.Client.PostExpectingAsync(
            "/api/v1/products", new { name = "Pea Tray", productType = "live_tray", unitPrice = 300m }, HttpStatusCode.Created);
        Assert.Equal("pea-tray", first.Text("sku"));

        using var duplicate = await farm.Client.PostAsJsonAsync(
            "/api/v1/products", new { name = "Pea Tray", productType = "live_tray", unitPrice = 300m });
        await duplicate.AssertStatusAsync(HttpStatusCode.Conflict);
    }

    [IntegrationFact]
    public async Task BlendNeedsItsVarietiesToAddUpTo100()
    {
        var farm = await factory.CreateFarmAsync("blend");
        var sunflower = await farm.CreateVarietyAsync(await farm.CreateCropAsync());
        var radish = await farm.CreateVarietyAsync(await farm.CreateCropAsync("Radish"));

        using var short90 = await farm.Client.PostAsJsonAsync("/api/v1/products", new
        {
            name = "Salad Mix",
            productType = "blend_mix_cut",
            unitPrice = 200m,
            blendItems = new[]
            {
                new { cropVarietyId = sunflower, percentage = 50m },
                new { cropVarietyId = radish, percentage = 40m },
            },
        });
        await short90.AssertStatusAsync(HttpStatusCode.BadRequest);

        var blend = await farm.Client.PostExpectingAsync("/api/v1/products", new
        {
            name = "Salad Mix & Friends",
            productType = "blend_mix_cut",
            unitPrice = 200m,
            blendItems = new[]
            {
                new { cropVarietyId = sunflower, percentage = 60m },
                new { cropVarietyId = radish, percentage = 40m },
            },
        }, HttpStatusCode.Created);
        Assert.Equal("salad-mix-friends", blend.Text("sku"));
        Assert.Equal(2, blend.GetProperty("blendItems").GetArrayLength());

        var reweighted = await farm.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/products/{blend.Id()}", new
        {
            blendItems = new[]
            {
                new { cropVarietyId = sunflower, percentage = 30m },
                new { cropVarietyId = radish, percentage = 70m },
            },
        }, HttpStatusCode.OK);
        var sunflowerShare = reweighted.GetProperty("blendItems").EnumerateArray()
            .Single(item => item.GetProperty("cropVarietyId").GetGuid() == sunflower);
        Assert.Equal(30m, sunflowerShare.GetProperty("percentage").GetDecimal());
    }

    [IntegrationFact]
    public async Task ProductsAreIsolatedBetweenFarms()
    {
        var owner = await factory.CreateFarmAsync("prodown");
        var intruder = await factory.CreateFarmAsync("prodintr");
        var productId = await owner.CreateProductAsync(await owner.CreateVarietyAsync(await owner.CreateCropAsync()));

        using var read = await intruder.Client.GetAsync($"/api/v1/products/{productId}");
        await read.AssertStatusAsync(HttpStatusCode.NotFound);

        using var edit = await intruder.Client.PatchAsJsonAsync($"/api/v1/products/{productId}", new { unitPrice = 1m });
        await edit.AssertStatusAsync(HttpStatusCode.NotFound);
    }
}
