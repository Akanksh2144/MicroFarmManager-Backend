using System.Net;
using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class BuyerStandingOrderIntegrationTests(ApiFactory factory)
{
    private const string Standing = "/api/v1/buyer/standing-orders";

    [IntegrationFact]
    public async Task AStandingOrderPlacesEachDeliveryTwoDaysBeforeItsCutoffOnceAndSkipsWhatTheBuyerSkips()
    {
        var shop = await ShopAsync("place");
        using var buyer = shop.Buyer;
        await buyer.PostExpectingAsync(Standing, NewStanding(shop, weekdays: [8]), HttpStatusCode.BadRequest);
        var created = await buyer.PostExpectingAsync(Standing, NewStanding(shop), HttpStatusCode.Created);
        var id = created.Id();
        Assert.True(created.GetProperty("canEdit").GetBoolean());
        Assert.Equal(("Daily greens", "Asha Rao"), (created.Text("name"), created.Text("owner")));
        var upcoming = created.GetProperty("upcoming").EnumerateArray().ToList();
        Assert.Equal(8, upcoming.Count);
        Assert.All(upcoming, d => Assert.Equal("open", d.Text("status")));
        var (first, second) = (Date(upcoming[0]), Date(upcoming[1]));

        await buyer.PostExpectingAsync($"{Standing}/{id}/skips", new { dates = new[] { second } }, HttpStatusCode.OK);
        await PlaceDueAsync();

        var placed = await buyer.GetExpectingOkAsync($"{Standing}/{id}");
        var dates = placed.GetProperty("upcoming").EnumerateArray().ToList();
        Assert.Equal(("placed", "skipped", "open"), (dates[0].Text("status"), dates[1].Text("status"), dates[2].Text("status")));
        Assert.Matches("^T[0-9]{6}-[A-Z0-9]{3}$", dates[0].Text("orderNumber"));
        var orderId = dates[0].GetProperty("orderId").GetGuid();

        var order = await buyer.GetExpectingOkAsync($"/api/v1/buyer/orders/{orderId}");
        Assert.Equal((id, "draft", first), (order.GetProperty("standingOrderId").GetGuid(), order.Text("status"), Date(order.GetProperty("deliveryDate"))));
        Assert.Equal(4, Assert.Single(order.GetProperty("lines").EnumerateArray()).GetProperty("quantity").GetInt32());
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.buyer_push_outbox where data->>'targetId' = @id::text and title like '% is placed'", orderId));

        await PlaceDueAsync();
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>("select count(*) from public.buyer_orders where standing_order_id = @id", id));
        await buyer.PostExpectingAsync($"{Standing}/{id}/skips", new { dates = new[] { first } }, HttpStatusCode.Conflict);

        await buyer.PostExpectingAsync($"{Standing}/{id}/skips", new { dates = new[] { second }, skip = false }, HttpStatusCode.OK);
        await PlaceDueAsync();
        Assert.Equal(2L, await IntegrationDatabase.ScalarAsync<long>("select count(*) from public.buyer_orders where standing_order_id = @id", id));

        var paused = await buyer.SendExpectingAsync(HttpMethod.Patch, $"{Standing}/{id}", new { paused = true }, HttpStatusCode.OK);
        Assert.True(paused.GetProperty("paused").GetBoolean());
        await buyer.SendExpectingAsync(HttpMethod.Delete, $"{Standing}/{id}", null, HttpStatusCode.NoContent);
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>("select count(*) from public.buyer_orders where standing_order_id = @id", id));
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>("select count(*) from public.sales_orders where id = @id", orderId));
    }

    [IntegrationFact]
    public async Task ADeliveryThatCannotBePlacedSaysWhyAndIsTriedAgainOnceSomeoneTakesItOver()
    {
        var shop = await ShopAsync("refused");
        using var buyer = shop.Buyer;
        var id = (await buyer.PostExpectingAsync(Standing, NewStanding(shop), HttpStatusCode.Created)).Id();
        await IntegrationDatabase.ExecuteAsync("update public.buyer_standing_orders set owner_id = null where id = @id", ("id", id));

        await PlaceDueAsync();
        var refused = (await buyer.GetExpectingOkAsync($"{Standing}/{id}")).GetProperty("upcoming")[0];
        Assert.Equal("failed", refused.Text("status"));
        Assert.Contains("can no longer order", refused.Text("detail"));
        Assert.True(await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.buyer_push_outbox where data->>'targetId' = @id::text and title like 'Couldn’t place %'", id) >= 1);
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>("select count(*) from public.buyer_orders where standing_order_id = @id", id));

        var taken = await buyer.SendExpectingAsync(HttpMethod.Patch, $"{Standing}/{id}", new { name = "Weekday greens" }, HttpStatusCode.OK);
        Assert.Equal(("open", "Asha Rao"), (taken.GetProperty("upcoming")[0].Text("status"), taken.Text("owner")));
        await PlaceDueAsync();
        Assert.Equal("placed", (await buyer.GetExpectingOkAsync($"{Standing}/{id}")).GetProperty("upcoming")[0].Text("status"));
    }

    private async Task PlaceDueAsync() => await BuyerStandingOrderEndpoints.PlaceDueAsync(
        factory.Services.GetRequiredService<NpgsqlDataSource>(), factory.Services.GetRequiredService<IRealtimeEventService>(), CancellationToken.None);

    private static DateOnly Date(JsonElement element) => DateOnly.Parse((element.ValueKind == JsonValueKind.Object ? element.GetProperty("date") : element).GetString()!);

    private static object NewStanding(Shop shop, int[]? weekdays = null) => new
    {
        farmId = shop.Farm.OrganizationId,
        locationId = shop.LocationId,
        name = "Daily greens",
        weekdays = weekdays ?? [1, 2, 3, 4, 5, 6, 7],
        lines = new[] { new { productId = shop.ProductId, quantity = 4 } },
    };

    private sealed record Shop(TestFarm Farm, HttpClient Buyer, Guid LocationId, Guid ProductId);

    private async Task<Shop> ShopAsync(string label)
    {
        var farm = await factory.CreateFarmAsync($"standing-{label}");
        await farm.Client.PostExpectingAsync("/api/v1/delivery-zones", new
        {
            name = "West Hyderabad",
            deliveryDays = new[] { 0, 1, 2, 3, 4, 5, 6 },
            cutoffDaysBefore = 1,
            cutoffTime = "23:59",
            minimumOrderAmount = 0m,
            deliveryFee = 0m,
            postalCodes = new[] { "500034" },
        }, HttpStatusCode.Created);
        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()), unitPrice: 150m);

        var code = (await farm.Client.GetExpectingOkAsync("/api/v1/buyer-connect")).Text("code");
        var email = $"buyer-standing-{label}-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        var buyer = factory.CreateClient(TestTokens.Issue(userId, email));
        var business = await buyer.PostExpectingAsync("/api/v1/buyer/business", new
        {
            name = $"Third Wave {label}",
            yourName = "Asha Rao",
            locations = new[]
            {
                new { name = "Banjara Hills", address = "Road No. 12", city = "Hyderabad", postalCode = "500034", contactName = "Asha Rao", phone = "+91 98480 11223" },
            },
        }, HttpStatusCode.Created);
        var locationId = Assert.Single(business.GetProperty("locations").EnumerateArray()).Id();
        var sent = await buyer.PostExpectingAsync("/api/v1/buyer/connections", new { code }, HttpStatusCode.Created);
        await farm.Client.PostExpectingAsync($"/api/v1/buyer-connect/requests/{sent.Id()}/approve", new { }, HttpStatusCode.OK);
        return new Shop(farm, buyer, locationId, productId);
    }
}
