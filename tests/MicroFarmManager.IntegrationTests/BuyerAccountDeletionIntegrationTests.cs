using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class BuyerAccountDeletionIntegrationTests(ApiFactory factory)
{
    private const string Account = "/api/v1/buyer/account";
    private const string Orders = "/api/v1/buyer/orders";

    [IntegrationFact]
    public async Task AStaffMemberLeavingDeletesTheirSignInButTheBusinessKeepsItsOrdersAndFarms()
    {
        var shop = await ShopAsync("leave");
        using var admin = shop.Admin;
        var (staff, staffId) = await MemberAsync(shop);
        using var _staff = staff;
        await staff.PostExpectingAsync("/api/v1/buyer/devices", new { token = $"fcm-{Guid.NewGuid():N}", platform = "android" }, HttpStatusCode.NoContent);

        var approved = await PlaceAsync(staff, shop);
        await admin.PostExpectingAsync($"{Orders}/{approved.Id()}/approve", new { }, HttpStatusCode.Created);
        var pending = await PlaceAsync(staff, shop);

        var lastAdmin = await admin.SendExpectingAsync(HttpMethod.Delete, Account, null, HttpStatusCode.Conflict);
        Assert.Equal("Last admin", lastAdmin.Text("title"));

        var left = await staff.SendExpectingAsync(HttpMethod.Delete, Account, null, HttpStatusCode.OK);
        Assert.True(left.GetProperty("signInDeleted").GetBoolean());
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>("select count(*) from auth.users where id = @id", staffId));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.buyer_business_members where business_id = @id and name = 'Ravi'", shop.BusinessId));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>("select count(*) from public.buyer_push_tokens where user_id = @id", staffId));
        Assert.Equal("withdrawn", await IntegrationDatabase.ScalarAsync<string>("select status from public.buyer_order_approvals where id = @id", pending.Id()));
        await admin.PostExpectingAsync($"{Orders}/{pending.Id()}/approve", new { }, HttpStatusCode.Conflict);

        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>("select count(*) from public.sales_orders where id = @id", approved.Id()));
        var kept = await admin.GetExpectingOkAsync($"{Orders}/{approved.Id()}");
        Assert.Equal(("Ravi", "approved"), (kept.Text("placedBy"), kept.GetProperty("approval").Text("status")));
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.buyer_connection_requests where buyer_business_id = @id and status = 'approved'", shop.BusinessId));
    }

    [IntegrationFact]
    public async Task TheLastMemberClosesTheBusinessButItsLinkToTheFarmStays()
    {
        var shop = await ShopAsync("close");
        using var admin = shop.Admin;
        var standing = await admin.PostExpectingAsync("/api/v1/buyer/standing-orders", new
        {
            farmId = shop.Farm.OrganizationId,
            locationId = shop.LocationId,
            name = "Daily greens",
            weekdays = new[] { 1, 2, 3, 4, 5, 6, 7 },
            lines = new[] { new { productId = shop.ProductId, quantity = 4 } },
        }, HttpStatusCode.Created);
        await admin.PostExpectingAsync("/api/v1/buyer/business/members", new
        {
            email = $"invitee-{Guid.NewGuid().ToString("N")[..10]}@integration.test",
            name = "Meera",
            role = "accounts",
        }, HttpStatusCode.OK);

        var closed = await admin.SendExpectingAsync(HttpMethod.Delete, Account, null, HttpStatusCode.OK);
        Assert.True(closed.GetProperty("signInDeleted").GetBoolean());
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>("select count(*) from public.buyer_standing_orders where id = @id", standing.Id()));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.buyer_business_members where business_id = @id and status <> 'removed'", shop.BusinessId));
        Assert.True(await IntegrationDatabase.ScalarAsync<bool>(
            "select buyer_user_id is null and status = 'approved' from public.buyer_connection_requests where buyer_business_id = @id", shop.BusinessId));
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>("select count(*) from public.buyer_businesses where id = @id", shop.BusinessId));
    }

    [IntegrationFact]
    public async Task AFarmSignInIsKeptAndAFailedDeletionCanBeRetried()
    {
        var farm = await factory.CreateFarmAsync("deletion-farm");
        using (var farmer = factory.CreateClient(TestTokens.Issue(farm.UserId, farm.Email)))
        {
            await CreateBusinessAsync(farmer, "Farm cafe");
            var kept = await farmer.SendExpectingAsync(HttpMethod.Delete, Account, null, HttpStatusCode.OK);
            Assert.False(kept.GetProperty("signInDeleted").GetBoolean());
            Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>("select count(*) from auth.users where id = @id", farm.UserId));
            await farmer.SendExpectingAsync(HttpMethod.Get, "/api/v1/buyer/business", null, HttpStatusCode.NotFound);
        }

        var email = $"buyer-retry-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        using var buyer = factory.CreateClient(TestTokens.Issue(userId, email));
        await CreateBusinessAsync(buyer, "Retry cafe");

        factory.AuthUsers.IsConfigured = false;
        try
        {
            await buyer.SendExpectingAsync(HttpMethod.Delete, Account, null, HttpStatusCode.ServiceUnavailable);
        }
        finally
        {
            factory.AuthUsers.IsConfigured = true;
        }

        await buyer.GetExpectingOkAsync("/api/v1/buyer/business");
        factory.AuthUsers.FailNext(userId);
        await buyer.SendExpectingAsync(HttpMethod.Delete, Account, null, HttpStatusCode.BadGateway);
        await buyer.SendExpectingAsync(HttpMethod.Get, "/api/v1/buyer/business", null, HttpStatusCode.NotFound);
        var retried = await buyer.SendExpectingAsync(HttpMethod.Delete, Account, null, HttpStatusCode.OK);
        Assert.True(retried.GetProperty("signInDeleted").GetBoolean());
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>("select count(*) from auth.users where id = @id", userId));
    }

    [IntegrationFact]
    public async Task LeavingTatsoiErasesItsSettingsButTheFarmAccountKeepsWorking()
    {
        var farm = await factory.CreateFarmAsync("deletion-farm-settings");
        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()), unitPrice: 150m);
        using var buyer = factory.CreateClient(TestTokens.Issue(farm.UserId, farm.Email));
        var business = await CreateBusinessAsync(buyer, "Farm canteen");
        var locationId = Assert.Single(business.GetProperty("locations").EnumerateArray()).Id();
        await buyer.SendExpectingAsync(HttpMethod.Put, "/api/v1/buyer/notification-prefs", new { whatsapp = true, whatsappPhone = "98480 11223" }, HttpStatusCode.OK);
        await IntegrationDatabase.ExecuteAsync(
            "insert into public.buyer_stock_watches (user_id, product_id, buyer_location_id) values (@user, @product, @location)",
            ("user", farm.UserId),
            ("product", productId),
            ("location", locationId));
        await IntegrationDatabase.ExecuteAsync(
            "insert into public.buyer_statement_sends (user_id, period) values (@user, date '2026-09-01')", ("user", farm.UserId));

        var left = await buyer.SendExpectingAsync(HttpMethod.Delete, Account, null, HttpStatusCode.OK);
        Assert.False(left.GetProperty("signInDeleted").GetBoolean());
        foreach (var table in new[] { "buyer_notification_prefs", "buyer_stock_watches", "buyer_statement_sends" })
        {
            Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>($"select count(*) from public.{table} where user_id = @id", farm.UserId));
        }

        var me = await farm.Client.GetExpectingOkAsync("/api/v1/me");
        Assert.Contains(me.GetProperty("memberships").EnumerateArray(), m => m.GetProperty("organizationId").GetGuid() == farm.OrganizationId);
        await farm.Client.GetExpectingOkAsync("/api/v1/buyer-connect");
    }

    private sealed record Shop(TestFarm Farm, HttpClient Admin, Guid BusinessId, Guid LocationId, Guid ProductId);

    private static async Task<JsonElement> CreateBusinessAsync(HttpClient buyer, string name) =>
        await buyer.PostExpectingAsync("/api/v1/buyer/business", new
        {
            name,
            yourName = "Asha Rao",
            locations = new[]
            {
                new { name = "Banjara Hills", address = "Road No. 12", city = "Hyderabad", postalCode = "500034", contactName = "Asha Rao", phone = "+91 98480 11223" },
            },
        }, HttpStatusCode.Created);

    private async Task<Shop> ShopAsync(string label)
    {
        var farm = await factory.CreateFarmAsync($"deletion-{label}");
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
        var email = $"buyer-deletion-{label}-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        var admin = factory.CreateClient(TestTokens.Issue(userId, email));
        var business = await CreateBusinessAsync(admin, $"Third Wave {label}");
        var locationId = Assert.Single(business.GetProperty("locations").EnumerateArray()).Id();
        await IntegrationDatabase.ExecuteAsync("update public.buyer_locations set approval_threshold = 500 where id = @id", ("id", locationId));
        var sent = await admin.PostExpectingAsync("/api/v1/buyer/connections", new { code }, HttpStatusCode.Created);
        await farm.Client.PostExpectingAsync($"/api/v1/buyer-connect/requests/{sent.Id()}/approve", new { }, HttpStatusCode.OK);
        return new Shop(farm, admin, business.Id(), locationId, productId);
    }

    private async Task<(HttpClient Client, Guid UserId)> MemberAsync(Shop shop)
    {
        var email = $"buyer-staff-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        await IntegrationDatabase.ExecuteAsync(
            "insert into public.buyer_business_members (business_id, user_id, name, role, location_ids, status) values (@business, @user, 'Ravi', 'staff', @locations, 'active')",
            ("business", shop.BusinessId),
            ("user", userId),
            ("locations", new[] { shop.LocationId }));
        return (factory.CreateClient(TestTokens.Issue(userId, email)), userId);
    }

    private static async Task<JsonElement> PlaceAsync(HttpClient buyer, Shop shop)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Orders)
        {
            Content = JsonContent.Create(new
            {
                farmId = shop.Farm.OrganizationId,
                locationId = shop.LocationId,
                deliveryDate = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(3),
                lines = new[] { new { productId = shop.ProductId, quantity = 4 } },
            }),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var response = await buyer.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Created, $"Expected Created, got {response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }
}
