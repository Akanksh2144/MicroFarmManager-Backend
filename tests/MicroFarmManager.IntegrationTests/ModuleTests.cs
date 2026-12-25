using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class ModuleTests(ApiFactory factory)
{
    /// <summary>One route from every farm-only group, and every farm-only route in a shared group.</summary>
    private static readonly string[] FarmRoutes =
    [
        "/api/v1/crops",
        "/api/v1/batches",
        "/api/v1/harvest/logs",
        "/api/v1/planning/live-preview",
        "/api/v1/catalog/templates",
        "/api/v1/surplus-lots",
        "/api/v1/inventory/seed-lots",
        "/api/v1/tasks/seed-prep",
        "/api/v1/analytics/production",
        "/api/v1/reports/yield",
        "/api/v1/reports/loss",
        "/api/v1/reports/economics",
        "/api/v1/reports/capacity",
        "/api/v1/reports/traceability",
    ];

    /// <summary>What a brand that doesn't grow anything still needs.</summary>
    private static readonly string[] SharedRoutes =
    [
        "/api/v1/products",
        "/api/v1/orders",
        "/api/v1/customers",
        "/api/v1/deliveries",
        "/api/v1/packaged-stock",
        "/api/v1/harvest/allocations",
        "/api/v1/inventory/consumables",
        "/api/v1/tasks",
        "/api/v1/analytics/financial",
        "/api/v1/reports/product-sales",
        "/api/v1/facilities",
    ];

    [IntegrationFact]
    public async Task ANewBrandHasNoFarmRoutesAndKeepsTheRest()
    {
        var brand = await factory.CreateBrandAsync("module-off");

        var session = await GetAsync(brand.Client, "/api/v1/me");
        Assert.Empty(session.GetProperty("modules").EnumerateArray());

        foreach (var route in FarmRoutes)
        {
            using var response = await brand.Client.GetAsync(route);
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{route} returned {(int)response.StatusCode}");
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("module_off", problem.GetProperty("code").GetString());
        }

        foreach (var route in SharedRoutes)
        {
            using var response = await brand.Client.GetAsync(route);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{route} returned {(int)response.StatusCode}");
        }

        // Every brand sets packs aside for its orders: this one is refused for the made-up line, not the module.
        using var setAside = await brand.Client.PostAsJsonAsync(
            "/api/v1/harvest/allocate", new { salesOrderLineId = Guid.NewGuid(), packagedStockId = Guid.NewGuid(), quantity = 1 });
        await setAside.AssertStatusAsync(HttpStatusCode.NotFound);
    }

    [IntegrationFact]
    public async Task SwitchingFarmingOffAndOnKeepsTheCrops()
    {
        var farm = await factory.CreateFarmAsync("module-switch");
        var cropId = await farm.CreateCropAsync();
        var session = await GetAsync(farm.Client, "/api/v1/me");
        Assert.Equal(["farm"], session.GetProperty("modules").EnumerateArray().Select(m => m.GetString()!));

        await SetFarmAsync(farm.Client, false);
        using (var refused = await farm.Client.GetAsync($"/api/v1/crops/{cropId}"))
        {
            await refused.AssertStatusAsync(HttpStatusCode.Forbidden);
        }

        await SetFarmAsync(farm.Client, true);
        using var found = await farm.Client.GetAsync($"/api/v1/crops/{cropId}");
        await found.AssertStatusAsync(HttpStatusCode.OK);
    }

    [IntegrationFact]
    public async Task OneBrandsChoiceDoesNotChangeAnother()
    {
        var farm = await factory.CreateFarmAsync("module-a");
        var brand = await factory.CreateBrandAsync("module-b");

        Assert.True(await FarmIsOnAsync(farm.Client));
        Assert.False(await FarmIsOnAsync(brand.Client));

        await SetFarmAsync(brand.Client, false);
        Assert.True(await FarmIsOnAsync(farm.Client));
    }

    [IntegrationFact]
    public async Task UnknownModulesAndEmptyBodiesAreRefused()
    {
        var brand = await factory.CreateBrandAsync("module-bad");

        using var unknown = await brand.Client.PutAsJsonAsync("/api/v1/organization/modules/nope", new { enabled = true });
        await unknown.AssertStatusAsync(HttpStatusCode.NotFound);

        using var empty = await brand.Client.PutAsJsonAsync("/api/v1/organization/modules/farm", new { });
        await empty.AssertStatusAsync(HttpStatusCode.BadRequest);
    }

    private static async Task SetFarmAsync(HttpClient client, bool enabled)
    {
        using var response = await client.PutAsJsonAsync("/api/v1/organization/modules/farm", new { enabled });
        await response.AssertStatusAsync(HttpStatusCode.OK);
    }

    private static async Task<bool> FarmIsOnAsync(HttpClient client)
    {
        var modules = await GetAsync(client, "/api/v1/organization/modules");
        return modules.EnumerateArray().Single(m => m.GetProperty("code").GetString() == "farm").GetProperty("enabled").GetBoolean();
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url);
        await response.AssertStatusAsync(HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }
}
