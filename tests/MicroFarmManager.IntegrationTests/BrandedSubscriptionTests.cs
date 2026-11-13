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
            varieties = Array.Empty<string>(),
        }, HttpStatusCode.OK);

        var visible = await farm.Client.PostExpectingAsync("/api/v1/storefront/subscription-plans", new
        {
            name = "Single · 1 month",
            boxSizeGrams = 100,
            deliveryCount = 4,
            price = 999,
            isVisible = true,
            bullets = new[] { "Fresh every week", "Pause any box", "Farm picks the mix" },
        }, HttpStatusCode.OK);
        await farm.Client.PostExpectingAsync("/api/v1/storefront/subscription-plans", new
        {
            name = "Hidden plan",
            boxSizeGrams = 100,
            deliveryCount = 4,
            price = 999,
            isVisible = false,
            bullets = Array.Empty<string>(),
        }, HttpStatusCode.OK);

        using var anonymous = factory.CreateClient();
        var catalog = await anonymous.GetExpectingOkAsync($"/api/v1/branded/{farm.OrganizationId}/subscription-plans");

        Assert.Equal("farm_mix", catalog.GetProperty("settings").Text("boxMode"));
        Assert.Equal("farm_fixed", catalog.GetProperty("settings").Text("daysMode"));
        Assert.Equal(1, catalog.GetProperty("settings").GetProperty("deliveryWeekdays")[0].GetInt32());
        Assert.False(catalog.GetProperty("settings").TryGetProperty("nextHarvestDate", out _));

        var plans = catalog.GetProperty("plans");
        Assert.Equal(1, plans.GetArrayLength());
        Assert.Equal(visible.GetProperty("id").GetGuid(), plans[0].GetProperty("id").GetGuid());
        Assert.Equal("Single · 1 month", plans[0].Text("name"));
        Assert.Equal(100, plans[0].GetProperty("boxSizeGrams").GetInt32());
        Assert.Equal(4, plans[0].GetProperty("deliveryCount").GetInt32());
        Assert.Equal(999, plans[0].GetProperty("price").GetDecimal());
        Assert.True(plans[0].GetProperty("isVisible").GetBoolean());
        Assert.Equal(3, plans[0].GetProperty("bullets").GetArrayLength());
        Assert.Equal("Fresh every week", plans[0].GetProperty("bullets")[0].GetString());
        Assert.Equal("Pause any box", plans[0].GetProperty("bullets")[1].GetString());
        Assert.Equal("Farm picks the mix", plans[0].GetProperty("bullets")[2].GetString());
    }

    [IntegrationFact]
    public async Task PlanRejectsMoreThanFourBullets()
    {
        var farm = await factory.CreateFarmAsync("branded-plans-bullets");
        await IntegrationDatabase.ExecuteAsync(
            "update public.organizations set branded_app_status = 'active' where id = @id",
            ("id", farm.OrganizationId));

        await farm.Client.PostExpectingAsync("/api/v1/storefront/subscription-plans", new
        {
            name = "Too many lines",
            boxSizeGrams = 100,
            deliveryCount = 4,
            price = 999,
            isVisible = true,
            bullets = new[] { "One", "Two", "Three", "Four", "Five" },
        }, HttpStatusCode.BadRequest);
    }

    [IntegrationFact]
    public async Task BrandedCatalogRequiresAnActiveAppAndHidesInactiveCards()
    {
        var farm = await factory.CreateFarmAsync("branded-catalog");
        var planId = Guid.NewGuid();
        var hiddenPlanId = Guid.NewGuid();
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.customer_subscription_plans
                (id, organization_id, name, group_by, is_active, sort_order)
            values
                (@plan, @id, 'Prepaid box', 'size', true, 0),
                (@hidden, @id, 'Hidden box', 'size', false, 1)
            """,
            ("plan", planId),
            ("hidden", hiddenPlanId),
            ("id", farm.OrganizationId));

        using var anonymous = factory.CreateClient();
        using (var missing = await anonymous.GetAsync($"/api/v1/branded/{farm.OrganizationId}/subscription-catalog"))
        {
            await missing.AssertStatusAsync(HttpStatusCode.NotFound);
        }

        await IntegrationDatabase.ExecuteAsync(
            "update public.organizations set branded_app_status = 'active' where id = @id",
            ("id", farm.OrganizationId));

        var size = await farm.Client.PostExpectingAsync(
            $"/api/v1/customer-subscriptions/plans/{planId}/sizes",
            new { name = "Single", boxSizeGrams = 100 },
            HttpStatusCode.OK);
        var card = await farm.Client.PostExpectingAsync(
            $"/api/v1/customer-subscriptions/plans/{planId}/cards",
            new
            {
                name = "Single, 1 month",
                sizeId = size.Id(),
                deliveriesTotal = 4,
                priceTotal = 999,
                isActive = true,
            },
            HttpStatusCode.OK);
        await farm.Client.PostExpectingAsync(
            $"/api/v1/customer-subscriptions/plans/{planId}/cards",
            new
            {
                name = "Paused",
                sizeId = size.Id(),
                deliveriesTotal = 4,
                priceTotal = 499,
                isActive = false,
            },
            HttpStatusCode.OK);

        var catalog = await anonymous.GetExpectingOkAsync($"/api/v1/branded/{farm.OrganizationId}/subscription-catalog");
        var plans = catalog.GetProperty("plans");
        Assert.Equal(1, plans.GetArrayLength());
        Assert.Equal(planId, plans[0].GetProperty("id").GetGuid());
        Assert.Equal("Prepaid box", plans[0].Text("name"));
        Assert.Equal("size", plans[0].Text("groupBy"));
        Assert.False(plans[0].TryGetProperty("boxSizeGrams", out _));
        Assert.False(plans[0].TryGetProperty("price", out _));

        var sizes = plans[0].GetProperty("sizes");
        Assert.Equal(1, sizes.GetArrayLength());
        Assert.Equal("Single", sizes[0].Text("name"));
        Assert.Equal(100, sizes[0].GetProperty("boxSizeGrams").GetInt32());

        var cards = plans[0].GetProperty("cards");
        Assert.Equal(1, cards.GetArrayLength());
        Assert.Equal(card.Id(), cards[0].GetProperty("id").GetGuid());
        Assert.Equal(size.Id(), cards[0].GetProperty("sizeId").GetGuid());
        Assert.Equal(999, cards[0].GetProperty("priceTotal").GetDecimal());
        Assert.Equal(4, cards[0].GetProperty("deliveriesTotal").GetInt32());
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
            bullets = new[] { "Shared box", "Twelve deliveries" },
        }, HttpStatusCode.OK);
        var id = created.GetProperty("id").GetGuid();

        var hidden = await farm.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/storefront/subscription-plans/{id}", new
        {
            name = "Couple · 3 months",
            boxSizeGrams = 200,
            deliveryCount = 12,
            price = 5299,
            isVisible = false,
            bullets = new[] { "Shared box", "Twelve deliveries" },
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
    public async Task PurchaseAwaitsConfirmationThenBecomesActive()
    {
        var farm = await factory.CreateFarmAsync("branded-plans-confirm");
        await IntegrationDatabase.ExecuteAsync(
            "update public.organizations set branded_app_status = 'active' where id = @id",
            ("id", farm.OrganizationId));

        await farm.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/storefront/subscription-settings", new
        {
            boxMode = "farm_mix",
            daysMode = "farm_fixed",
            deliveryWeekdays = new[] { 1 },
            varieties = Array.Empty<string>(),
        }, HttpStatusCode.OK);

        var plan = await farm.Client.PostExpectingAsync("/api/v1/storefront/subscription-plans", new
        {
            name = "Single · 1 month",
            boxSizeGrams = 100,
            deliveryCount = 4,
            price = 999,
            isVisible = true,
            bullets = Array.Empty<string>(),
        }, HttpStatusCode.OK);

        var customerId = await farm.CreateCustomerAsync("Plan Buyer");

        var purchase = await farm.Client.PostExpectingAsync("/api/v1/storefront/subscription-purchases", new
        {
            customerId,
            planId = plan.GetProperty("id").GetGuid(),
        }, HttpStatusCode.OK);

        Assert.Equal("awaiting_confirmation", purchase.Text("status"));
        Assert.Equal(JsonValueKind.Null, purchase.GetProperty("firstDeliveryDate").ValueKind);
        Assert.Equal(customerId, purchase.GetProperty("customerId").GetGuid());

        var listed = await farm.Client.GetExpectingOkAsync("/api/v1/storefront/subscription-purchases");
        Assert.Equal(1, listed.GetArrayLength());
        Assert.Equal("awaiting_confirmation", listed[0].Text("status"));

        // 2026-06-01 is a Monday (weekday 1).
        var confirmed = await farm.Client.PostExpectingAsync(
            $"/api/v1/storefront/subscription-purchases/{purchase.GetProperty("id").GetGuid()}/confirm",
            new { firstDeliveryDate = "2026-06-01" },
            HttpStatusCode.OK);

        Assert.Equal("active", confirmed.Text("status"));
        Assert.Equal("2026-06-01", confirmed.Text("firstDeliveryDate"));
        Assert.Equal("2026-06-01", confirmed.Text("nextDeliveryDate"));

        var after = await farm.Client.GetExpectingOkAsync("/api/v1/storefront/subscription-purchases");
        Assert.Equal("active", after[0].Text("status"));
    }
}
