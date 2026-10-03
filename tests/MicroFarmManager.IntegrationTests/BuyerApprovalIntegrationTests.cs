using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class BuyerApprovalIntegrationTests(ApiFactory factory)
{
    private const string Orders = "/api/v1/buyer/orders";

    [IntegrationFact]
    public async Task AStaffOrderOverTheLimitWaitsForAnAdminAndApprovingPlacesItWithTheFarm()
    {
        var shop = await ShopAsync("approve", threshold: 1000m);
        using var admin = shop.Admin;
        var (staff, staffId) = await MemberAsync(shop, "staff");
        using var _staff = staff;

        var small = await PlaceAsync(staff, shop, quantity: 4, Guid.NewGuid(), HttpStatusCode.Created);
        Assert.Equal("draft", small.Text("status"));
        Assert.Equal(JsonValueKind.Null, small.GetProperty("approval").ValueKind);

        await IntegrationDatabase.ExecuteAsync("update public.buyer_locations set approval_threshold = 500 where id = @id", ("id", shop.LocationId));
        var key = Guid.NewGuid();
        var held = await PlaceAsync(staff, shop, quantity: 4, key, HttpStatusCode.Created);
        Assert.Equal("awaiting_approval", held.Text("status"));
        Assert.Equal(650m, held.GetProperty("total").GetDecimal());
        Assert.True(held.GetProperty("canCancel").GetBoolean());
        var approval = held.GetProperty("approval");
        Assert.Equal("pending", approval.Text("status"));
        Assert.Equal(500m, approval.GetProperty("threshold").GetDecimal());
        Assert.False(approval.GetProperty("canDecide").GetBoolean());
        Assert.True(approval.GetProperty("expiresAt").GetDateTimeOffset() > DateTimeOffset.UtcNow);
        Assert.Equal(4, Assert.Single(held.GetProperty("lines").EnumerateArray()).GetProperty("quantity").GetInt32());

        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>("select count(*) from public.sales_orders where id = @id", held.Id()));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>("select count(*) from public.system_alerts where entity_id = @id", held.Id()));
        Assert.Equal(1L, await PushesAsync(held.Id(), "owners", null));

        var again = await PlaceAsync(staff, shop, quantity: 4, key, HttpStatusCode.OK);
        Assert.Equal(held.Id(), again.Id());

        var waiting = (await admin.GetExpectingOkAsync($"{Orders}?status=open")).EnumerateArray().Single(o => o.Id() == held.Id());
        Assert.True(waiting.GetProperty("approval").GetProperty("canDecide").GetBoolean());
        Assert.False(waiting.GetProperty("canCancel").GetBoolean());
        await staff.PostExpectingAsync($"{Orders}/{held.Id()}/approve", new { }, HttpStatusCode.Forbidden);

        var placed = await admin.PostExpectingAsync($"{Orders}/{held.Id()}/approve", new { }, HttpStatusCode.Created);
        Assert.Equal(held.Id(), placed.Id());
        Assert.Equal(held.Text("number"), placed.Text("number"));
        Assert.Equal("draft", placed.Text("status"));
        Assert.Equal("approved", placed.GetProperty("approval").Text("status"));
        Assert.Equal("Asha Rao", placed.GetProperty("approval").Text("decidedBy"));
        Assert.Equal("Ravi", placed.Text("placedBy"));
        Assert.Equal(staffId, await IntegrationDatabase.ScalarAsync<Guid>("select placed_by from public.buyer_orders where sales_order_id = @id", held.Id()));
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.system_alerts where entity_id = @id and alert_type = 'buyer_order'", held.Id()));
        Assert.Equal(1L, await PushesAsync(held.Id(), "orders", staffId));

        var replay = await admin.PostExpectingAsync($"{Orders}/{held.Id()}/approve", new { }, HttpStatusCode.OK);
        Assert.Equal("draft", replay.Text("status"));
        var mine = (await staff.GetExpectingOkAsync(Orders)).EnumerateArray().Where(o => o.Id() == held.Id()).ToList();
        Assert.Equal("draft", Assert.Single(mine).Text("status"));
        Assert.Equal(held.Id(), (await PlaceAsync(staff, shop, quantity: 4, key, HttpStatusCode.OK)).Id());
    }

    [IntegrationFact]
    public async Task ADeclinedWithdrawnOrExpiredHoldNeverReachesTheFarm()
    {
        var shop = await ShopAsync("decline", threshold: 500m);
        using var admin = shop.Admin;
        var (staff, staffId) = await MemberAsync(shop, "staff");
        using var _staff = staff;
        var (manager, _) = await MemberAsync(shop, "outlet_manager");
        using var _manager = manager;

        var declined = await PlaceAsync(staff, shop, quantity: 4, Guid.NewGuid(), HttpStatusCode.Created);
        await admin.PostExpectingAsync($"{Orders}/{declined.Id()}/decline", new { reason = new string('x', 301) }, HttpStatusCode.BadRequest);
        var answer = await manager.PostExpectingAsync($"{Orders}/{declined.Id()}/decline", new { reason = "Order on Monday instead." }, HttpStatusCode.OK);
        Assert.Equal("cancelled", answer.Text("status"));
        Assert.Equal("approver", answer.Text("cancelledBy"));
        Assert.Equal("declined", answer.GetProperty("approval").Text("status"));
        Assert.Equal("Order on Monday instead.", answer.GetProperty("approval").Text("reason"));
        Assert.Equal(1L, await PushesAsync(declined.Id(), "orders", staffId));
        await admin.PostExpectingAsync($"{Orders}/{declined.Id()}/approve", new { }, HttpStatusCode.Conflict);

        var withdrawn = await PlaceAsync(staff, shop, quantity: 4, Guid.NewGuid(), HttpStatusCode.Created);
        var cancelled = await staff.PostExpectingAsync($"{Orders}/{withdrawn.Id()}/cancel", new { }, HttpStatusCode.OK);
        Assert.Equal(("cancelled", "buyer", "withdrawn"), (cancelled.Text("status"), cancelled.Text("cancelledBy"), cancelled.GetProperty("approval").Text("status")));
        await staff.PostExpectingAsync($"{Orders}/{withdrawn.Id()}/cancel", new { }, HttpStatusCode.Conflict);

        var expired = await PlaceAsync(staff, shop, quantity: 4, Guid.NewGuid(), HttpStatusCode.Created);
        await IntegrationDatabase.ExecuteAsync(
            "update public.buyer_order_approvals set expires_at = now() - interval '1 minute' where id = @id", ("id", expired.Id()));
        await admin.PostExpectingAsync($"{Orders}/{expired.Id()}/approve", new { }, HttpStatusCode.Conflict);
        var past = (await staff.GetExpectingOkAsync($"{Orders}?status=past")).EnumerateArray().ToDictionary(o => o.Id());
        Assert.Equal(("cancelled", "expired"), (past[expired.Id()].Text("status"), past[expired.Id()].Text("cancelledBy")));
        Assert.Contains(declined.Id(), past.Keys);
        Assert.Contains(withdrawn.Id(), past.Keys);
        Assert.DoesNotContain((await staff.GetExpectingOkAsync($"{Orders}?status=open")).EnumerateArray(), o => o.Id() == expired.Id());

        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.sales_orders where organization_id = @id", shop.Farm.OrganizationId));
    }

    private sealed record Shop(TestFarm Farm, HttpClient Admin, Guid BusinessId, Guid LocationId, Guid ProductId);

    private async Task<Shop> ShopAsync(string label, decimal threshold)
    {
        var farm = await factory.CreateFarmAsync($"approval-{label}");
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
        var email = $"buyer-approval-{label}-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        var admin = factory.CreateClient(TestTokens.Issue(userId, email));
        var business = await admin.PostExpectingAsync("/api/v1/buyer/business", new
        {
            name = $"Third Wave {label}",
            yourName = "Asha Rao",
            locations = new[]
            {
                new { name = "Banjara Hills", address = "Road No. 12", city = "Hyderabad", postalCode = "500034", contactName = "Asha Rao", phone = "+91 98480 11223" },
            },
        }, HttpStatusCode.Created);
        var locationId = Assert.Single(business.GetProperty("locations").EnumerateArray()).Id();
        await IntegrationDatabase.ExecuteAsync("update public.buyer_locations set approval_threshold = @threshold where id = @id", ("threshold", threshold), ("id", locationId));
        var sent = await admin.PostExpectingAsync("/api/v1/buyer/connections", new { code }, HttpStatusCode.Created);
        await farm.Client.PostExpectingAsync($"/api/v1/buyer-connect/requests/{sent.Id()}/approve", new { }, HttpStatusCode.OK);
        return new Shop(farm, admin, business.Id(), locationId, productId);
    }

    private async Task<(HttpClient Client, Guid UserId)> MemberAsync(Shop shop, string role)
    {
        var email = $"buyer-{role}-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        await IntegrationDatabase.ExecuteAsync(
            "insert into public.buyer_business_members (business_id, user_id, name, role, location_ids, status) values (@business, @user, @name, @role, @locations, 'active')",
            ("business", shop.BusinessId),
            ("user", userId),
            ("name", role == "staff" ? "Ravi" : "Meera"),
            ("role", role),
            ("locations", new[] { shop.LocationId }));
        return (factory.CreateClient(TestTokens.Issue(userId, email)), userId);
    }

    private static async Task<JsonElement> PlaceAsync(HttpClient buyer, Shop shop, int quantity, Guid key, HttpStatusCode expected)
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
        request.Headers.Add("Idempotency-Key", key.ToString());
        using var response = await buyer.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"Expected {expected}, got {response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static Task<long> PushesAsync(Guid orderId, string audience, Guid? userId) => IntegrationDatabase.ScalarAsync<long>(
        $"""
        select count(*) from public.buyer_push_outbox
        where kind = 'approval' and data->>'targetId' = @id::text and audience = '{audience}'
          and user_id {(userId is null ? "is null" : $"= '{userId}'")}
        """,
        orderId);
}
