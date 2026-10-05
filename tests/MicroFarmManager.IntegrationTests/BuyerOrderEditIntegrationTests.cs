using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class BuyerOrderEditIntegrationTests(ApiFactory factory)
{
    private const string Orders = "/api/v1/buyer/orders";

    [IntegrationFact]
    public async Task ABuyerChangesADraftOrderBeforeTheCutoffAndItIsRepricedForTheFarm()
    {
        var shop = await ShopAsync("reprice");
        using var buyer = shop.Buyer;
        var order = await PlaceAsync(buyer, shop, quantity: 4);
        Assert.True(order.GetProperty("canEdit").GetBoolean());
        Assert.Equal(650m, order.GetProperty("total").GetDecimal());

        var later = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(4);
        var bigger = await buyer.SendExpectingAsync(HttpMethod.Patch, $"{Orders}/{order.Id()}", new
        {
            deliveryDate = later,
            lines = new[] { new { productId = shop.ProductId, quantity = 8 } },
            note = "Back door",
            poNumber = "PO-77",
            allowSubstitutes = false,
        }, HttpStatusCode.OK);
        Assert.Equal((1200m, 0m, later.ToString("yyyy-MM-dd")), (bigger.GetProperty("total").GetDecimal(), bigger.GetProperty("deliveryFee").GetDecimal(), bigger.Text("deliveryDate")));
        Assert.Equal(("Back door", "PO-77", false), (bigger.Text("note"), bigger.Text("poNumber"), bigger.GetProperty("allowSubstitutes").GetBoolean()));
        Assert.Equal(8, Assert.Single(bigger.GetProperty("lines").EnumerateArray()).GetProperty("quantity").GetInt32());
        Assert.Equal(1L, await LinesAsync(order.Id()));
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.system_alerts where alert_type = 'buyer_order' and entity_id = @id and title like '%changed a Tatsoi order' and not is_dismissed",
            order.Id()));

        var smaller = await buyer.SendExpectingAsync(HttpMethod.Patch, $"{Orders}/{order.Id()}", new
        {
            lines = new[] { new { productId = shop.ProductId, quantity = 2 } },
            note = "",
        }, HttpStatusCode.OK);
        Assert.Equal((350m, 50m), (smaller.GetProperty("total").GetDecimal(), smaller.GetProperty("deliveryFee").GetDecimal()));
        Assert.Equal((JsonValueKind.Null, "PO-77"), (smaller.GetProperty("note").ValueKind, smaller.Text("poNumber")));
        Assert.Equal(2L, await LinesAsync(order.Id()));
        Assert.Equal(350m, await IntegrationDatabase.ScalarAsync<decimal>("select total_amount from public.sales_orders where id = @id", order.Id()));

        var path = $"{Orders}/{order.Id()}";
        await buyer.SendExpectingAsync(HttpMethod.Patch, path, new { lines = new[] { new { productId = shop.ProductId, quantity = 0 } } }, HttpStatusCode.BadRequest);
        await buyer.SendExpectingAsync(HttpMethod.Patch, path, new { lines = new[] { new { productId = Guid.NewGuid(), quantity = 1 } } }, HttpStatusCode.BadRequest);
        await buyer.SendExpectingAsync(HttpMethod.Patch, path, new { deliveryDate = DateOnly.FromDateTime(DateTime.UtcNow) }, HttpStatusCode.Conflict);

        await shop.Farm.Client.PostExpectingAsync($"/api/v1/orders/{order.Id()}/status", new { status = "confirmed" }, HttpStatusCode.OK);
        Assert.False((await buyer.GetExpectingOkAsync(path)).GetProperty("canEdit").GetBoolean());
        await buyer.SendExpectingAsync(HttpMethod.Patch, path, new { note = "Too late" }, HttpStatusCode.Conflict);
    }

    [IntegrationFact]
    public async Task StaffCannotEditOverTheApprovalLimitAndNobodyCanEditPastTheCutoff()
    {
        var shop = await ShopAsync("limits");
        using var buyer = shop.Buyer;
        var order = await PlaceAsync(buyer, shop, quantity: 2);
        var path = $"{Orders}/{order.Id()}";

        await IntegrationDatabase.ExecuteAsync("update public.buyer_locations set approval_threshold = 500 where id = @id", ("id", shop.LocationId));
        using var staff = await MemberAsync(shop, "staff");
        var refused = await staff.SendExpectingAsync(HttpMethod.Patch, path, new { lines = new[] { new { productId = shop.ProductId, quantity = 8 } } }, HttpStatusCode.Conflict);
        Assert.Contains("Ask an admin to place this", refused.Text("detail"));
        var within = await staff.SendExpectingAsync(HttpMethod.Patch, path, new { lines = new[] { new { productId = shop.ProductId, quantity = 3 } } }, HttpStatusCode.OK);
        Assert.Equal(500m, within.GetProperty("total").GetDecimal());

        using var accounts = await MemberAsync(shop, "accounts");
        Assert.False((await accounts.GetExpectingOkAsync(path)).GetProperty("canEdit").GetBoolean());
        await accounts.SendExpectingAsync(HttpMethod.Patch, path, new { note = "Hi" }, HttpStatusCode.Forbidden);

        await IntegrationDatabase.ExecuteAsync(
            """
            update public.sales_orders so set target_delivery_date = (now() at time zone coalesce(nullif(o.timezone, ''), 'UTC'))::date
            from public.organizations o where o.id = so.organization_id and so.id = @id
            """,
            ("id", order.Id()));
        var late = await buyer.SendExpectingAsync(HttpMethod.Patch, path, new { note = "Ring twice" }, HttpStatusCode.Conflict);
        Assert.Equal("Past the cutoff", late.Text("title"));
    }

    private sealed record Shop(TestFarm Farm, HttpClient Buyer, Guid BusinessId, Guid LocationId, Guid ProductId);

    private async Task<Shop> ShopAsync(string label)
    {
        var farm = await factory.CreateFarmAsync($"edit-{label}");
        await farm.Client.PostExpectingAsync("/api/v1/delivery-zones", new
        {
            name = "West Hyderabad",
            deliveryDays = new[] { 0, 1, 2, 3, 4, 5, 6 },
            cutoffDaysBefore = 1,
            cutoffTime = "23:59",
            minimumOrderAmount = 0m,
            deliveryFee = 50m,
            freeDeliveryAbove = 1000m,
            postalCodes = new[] { "500034" },
        }, HttpStatusCode.Created);
        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()), unitPrice: 150m);

        var code = (await farm.Client.GetExpectingOkAsync("/api/v1/buyer-connect")).Text("code");
        var email = $"buyer-edit-{label}-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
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
        return new Shop(farm, buyer, business.Id(), locationId, productId);
    }

    private async Task<HttpClient> MemberAsync(Shop shop, string role)
    {
        var email = $"buyer-edit-{role}-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        await IntegrationDatabase.ExecuteAsync(
            "insert into public.buyer_business_members (business_id, user_id, name, role, location_ids, status) values (@business, @user, @name, @role, @locations, 'active')",
            ("business", shop.BusinessId),
            ("user", userId),
            ("name", role),
            ("role", role),
            ("locations", new[] { shop.LocationId }));
        return factory.CreateClient(TestTokens.Issue(userId, email));
    }

    private static async Task<JsonElement> PlaceAsync(HttpClient buyer, Shop shop, int quantity)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Orders)
        {
            Content = JsonContent.Create(new
            {
                farmId = shop.Farm.OrganizationId,
                locationId = shop.LocationId,
                deliveryDate = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(3),
                lines = new[] { new { productId = shop.ProductId, quantity } },
            }),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var response = await buyer.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Created, $"Expected Created, got {response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static Task<long> LinesAsync(Guid orderId) =>
        IntegrationDatabase.ScalarAsync<long>("select count(*) from public.sales_order_lines where sales_order_id = @id", orderId);
}
