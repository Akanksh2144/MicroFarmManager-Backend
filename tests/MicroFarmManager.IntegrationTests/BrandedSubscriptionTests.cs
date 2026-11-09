using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class BrandedSubscriptionTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task ActiveFarmReturnsVisiblePlansAndSettings()
    {
        var farm = await factory.CreateFarmAsync("branded-plans");
        await IntegrationDatabase.ExecuteAsync(
            "update public.organizations set branded_app_status = 'active' where id = @id",
            ("id", farm.OrganizationId));

        await farm.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/storefront/subscription-settings", new
        {
            boxMode = "farm_mix",
            daysMode = "farm_fixed",
            deliveryWeekdays = new[] { 1 },
            nextHarvestDate = "2026-06-01",
            varieties = Array.Empty<string>(),
        }, HttpStatusCode.OK);

        var visible = await farm.Client.PostExpectingAsync("/api/v1/storefront/subscription-plans", new
        {
            name = "Single · 1 month",
            boxSizeGrams = 100,
            deliveryCount = 4,
            price = 999,
            isVisible = true,
        }, HttpStatusCode.OK);
        await farm.Client.PostExpectingAsync("/api/v1/storefront/subscription-plans", new
        {
            name = "Hidden plan",
            boxSizeGrams = 100,
            deliveryCount = 4,
            price = 999,
            isVisible = false,
        }, HttpStatusCode.OK);

        using var anonymous = factory.CreateClient();
        var catalog = await anonymous.GetExpectingOkAsync($"/api/v1/branded/{farm.OrganizationId}/subscription-plans");

        Assert.Equal("farm_mix", catalog.GetProperty("settings").Text("boxMode"));
        Assert.Equal("farm_fixed", catalog.GetProperty("settings").Text("daysMode"));
        Assert.Equal(1, catalog.GetProperty("settings").GetProperty("deliveryWeekdays")[0].GetInt32());
        Assert.Equal("2026-06-01", catalog.GetProperty("settings").Text("nextHarvestDate"));

        var plans = catalog.GetProperty("plans");
        Assert.Equal(1, plans.GetArrayLength());
        Assert.Equal(visible.GetProperty("id").GetGuid(), plans[0].GetProperty("id").GetGuid());
        Assert.Equal("Single · 1 month", plans[0].Text("name"));
        Assert.Equal(100, plans[0].GetProperty("boxSizeGrams").GetInt32());
        Assert.Equal(4, plans[0].GetProperty("deliveryCount").GetInt32());
        Assert.Equal(999, plans[0].GetProperty("price").GetDecimal());
        Assert.True(plans[0].GetProperty("isVisible").GetBoolean());
    }

    [IntegrationFact]
    public async Task InactiveFarmIsNotFound()
    {
        var farm = await factory.CreateFarmAsync("branded-plans-off");
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.branded_subscription_plans
                (organization_id, name, box_size_grams, delivery_count, price, is_visible, sort_order)
            values (@id, 'Single', 100, 4, 999, true, 1)
            """,
            ("id", farm.OrganizationId));

        using var anonymous = factory.CreateClient();
        using var response = await anonymous.GetAsync($"/api/v1/branded/{farm.OrganizationId}/subscription-plans");
        await response.AssertStatusAsync(HttpStatusCode.NotFound);
    }

    [IntegrationFact]
    public async Task FarmCanHideAndDeleteAPlan()
    {
        var farm = await factory.CreateFarmAsync("branded-plans-hide");
        await IntegrationDatabase.ExecuteAsync(
            "update public.organizations set branded_app_status = 'active' where id = @id",
            ("id", farm.OrganizationId));

        var created = await farm.Client.PostExpectingAsync("/api/v1/storefront/subscription-plans", new
        {
            name = "Couple · 3 months",
            boxSizeGrams = 200,
            deliveryCount = 12,
            price = 5299,
            isVisible = true,
        }, HttpStatusCode.OK);
        var id = created.GetProperty("id").GetGuid();

        var hidden = await farm.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/storefront/subscription-plans/{id}", new
        {
            name = "Couple · 3 months",
            boxSizeGrams = 200,
            deliveryCount = 12,
            price = 5299,
            isVisible = false,
        }, HttpStatusCode.OK);
        Assert.False(hidden.GetProperty("isVisible").GetBoolean());

        using var anonymous = factory.CreateClient();
        var catalog = await anonymous.GetExpectingOkAsync($"/api/v1/branded/{farm.OrganizationId}/subscription-plans");
        Assert.Equal(0, catalog.GetProperty("plans").GetArrayLength());

        await farm.Client.SendExpectingAsync(HttpMethod.Delete, $"/api/v1/storefront/subscription-plans/{id}", null, HttpStatusCode.NoContent);
        var remaining = await farm.Client.GetExpectingOkAsync("/api/v1/storefront/subscription-plans");
        Assert.Equal(0, remaining.GetArrayLength());
    }

    [IntegrationFact]
    public async Task SubscribersStartEmpty()
    {
        var farm = await factory.CreateFarmAsync("branded-plans-subs");
        await IntegrationDatabase.ExecuteAsync(
            "update public.organizations set branded_app_status = 'active' where id = @id",
            ("id", farm.OrganizationId));

        var rows = await farm.Client.GetExpectingOkAsync("/api/v1/storefront/subscription-subscribers");
        Assert.Equal(0, rows.GetArrayLength());
    }
}
