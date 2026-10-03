using System.Net;
using MicroFarmManager.Api.Security;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class CalendarFeedIntegrationTests(ApiFactory factory)
{
    private const string FeedPath = "/api/v1/calendar-feed";

    [IntegrationFact]
    public async Task OwnersSubscribeToHarvestsTasksAndDeliveriesAndCanResetTheLink()
    {
        var farm = await factory.CreateFarmAsync("calendar-owner");
        var varietyId = await farm.CreateVarietyAsync(await farm.CreateCropAsync());
        await farm.CreateBatchAsync(await farm.CreateRecipeAsync(varietyId), trayCount: 4);
        var customerId = await farm.CreateCustomerAsync();
        var productId = await farm.CreateProductAsync(varietyId, unitPrice: 120m);
        var delivery = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(3));
        var order = await farm.Client.PostExpectingAsync("/api/v1/orders", new
        {
            customerId,
            facilityId = farm.RequireFacility(),
            targetDeliveryDate = delivery,
            lines = new[] { new { productId, productName = "Sunflower 100g", quantityOrdered = 2, unitPrice = 120m } },
        }, HttpStatusCode.Created);
        await farm.Client.PostExpectingAsync($"/api/v1/orders/{order.Id()}/status", new { status = "confirmed" }, HttpStatusCode.OK);
        await farm.Client.PostExpectingAsync("/api/v1/tasks", new
        {
            facilityId = farm.RequireFacility(),
            title = "Clean the seeding table",
            dueDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(1)),
            assignedToUserId = farm.UserId,
        }, HttpStatusCode.Created);

        var before = await farm.Client.GetExpectingOkAsync(FeedPath);
        Assert.False(before.GetProperty("enabled").GetBoolean());
        var includes = before.GetProperty("includes").EnumerateArray().Select(e => e.GetString()!).ToArray();
        Assert.Equal(["harvests", "sowing", "suggestedSowing", "tasks", "myDeliveries", "deliveries"], includes);

        var created = await farm.Client.PostExpectingAsync(FeedPath, new { }, HttpStatusCode.OK);
        var url = new Uri(created.Text("url"));
        Assert.EndsWith(".ics", url.AbsolutePath, StringComparison.Ordinal);
        var token = url.Segments[^1][..^4];
        Assert.True(CalendarFeeds.IsWellFormed(token));
        Assert.Equal(token[..12], created.GetProperty("feed").Text("prefix"));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.calendar_feeds where organization_id = @id and position(convert_to('mfm_cal_', 'UTF8') in token_hash) > 0",
            farm.OrganizationId));

        using var anonymous = factory.CreateClient();
        var response = await anonymous.GetAsync(url.AbsolutePath);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/calendar", response.Content.Headers.ContentType?.MediaType);
        var ics = Unfold(await response.Content.ReadAsStringAsync());
        Assert.StartsWith("BEGIN:VCALENDAR", ics, StringComparison.Ordinal);
        Assert.Matches(@"SUMMARY:Harvest: Sunflower \w+ - Black Oil \w+ \(4 trays\)", ics);
        Assert.Contains("SUMMARY:Clean the seeding table", ics, StringComparison.Ordinal);
        Assert.Contains("SUMMARY:Deliveries: 1 order", ics, StringComparison.Ordinal);
        Assert.Contains($"DTSTART;VALUE=DATE:{delivery:yyyyMMdd}", ics, StringComparison.Ordinal);
        Assert.Contains(@"Green Bowl Cafe", ics, StringComparison.Ordinal);

        var after = await farm.Client.GetExpectingOkAsync(FeedPath);
        Assert.True(after.GetProperty("enabled").GetBoolean());
        Assert.NotEqual(System.Text.Json.JsonValueKind.Null, after.GetProperty("lastFetchedAt").ValueKind);

        // The link works on /calendar only; a Supabase session gets nothing there.
        using (var rest = factory.CreateClient(token))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await rest.GetAsync("/api/v1/orders")).StatusCode);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await farm.Client.GetAsync("/calendar/mfm_cal_notarealtokennotarealtokennotare.ics")).StatusCode);

        var reset = await farm.Client.PostExpectingAsync(FeedPath, new { }, HttpStatusCode.OK);
        var newUrl = new Uri(reset.Text("url"));
        Assert.NotEqual(url, newUrl);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(url.AbsolutePath)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync(newUrl.AbsolutePath)).StatusCode);

        await farm.Client.SendExpectingAsync(HttpMethod.Delete, FeedPath, null, HttpStatusCode.NoContent);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(newUrl.AbsolutePath)).StatusCode);
        Assert.False((await farm.Client.GetExpectingOkAsync(FeedPath)).GetProperty("enabled").GetBoolean());
    }

    [IntegrationFact]
    public async Task DriversSeeOnlyTheirOwnStops()
    {
        var farm = await factory.CreateFarmAsync("calendar-driver");
        var varietyId = await farm.CreateVarietyAsync(await farm.CreateCropAsync());
        await farm.CreateBatchAsync(await farm.CreateRecipeAsync(varietyId), trayCount: 3);
        var customerId = await farm.CreateCustomerAsync();
        var productId = await farm.CreateProductAsync(varietyId, unitPrice: 90m);
        var delivery = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(2));

        async Task<Guid> ConfirmedOrderAsync()
        {
            var created = await farm.Client.PostExpectingAsync("/api/v1/orders", new
            {
                customerId,
                facilityId = farm.RequireFacility(),
                targetDeliveryDate = delivery,
                lines = new[] { new { productId, productName = "Pea shoots", quantityOrdered = 1, unitPrice = 90m } },
            }, HttpStatusCode.Created);
            await farm.Client.PostExpectingAsync($"/api/v1/orders/{created.Id()}/status", new { status = "confirmed" }, HttpStatusCode.OK);
            return created.Id();
        }

        var mine = await ConfirmedOrderAsync();
        await ConfirmedOrderAsync();

        var (driver, driverUserId) = await InviteAsync(farm, new Dictionary<string, string> { ["deliveries"] = "edit", ["orders"] = "view" });
        using (driver)
        {
            await IntegrationDatabase.ExecuteAsync(
                """
                update public.sales_orders
                set assigned_driver_user_id = @driver, delivery_stop_sequence = 1,
                    delivery_address_line1 = '12 Market Road', delivery_city = 'Pune'
                where id = @order
                """,
                ("driver", driverUserId), ("order", mine));

            var status = await driver.GetExpectingOkAsync(FeedPath);
            Assert.Equal(["myDeliveries"], status.GetProperty("includes").EnumerateArray().Select(e => e.GetString()!).ToArray());

            var created = await driver.PostExpectingAsync(FeedPath, new { }, HttpStatusCode.OK);
            using var anonymous = factory.CreateClient();
            var ics = Unfold(await anonymous.GetStringAsync(new Uri(created.Text("url")).AbsolutePath));

            Assert.Contains("SUMMARY:Stop 1: Green Bowl Cafe", ics, StringComparison.Ordinal);
            Assert.Contains(@"LOCATION:12 Market Road\, Pune", ics, StringComparison.Ordinal);
            Assert.Equal(1, ics.Split("BEGIN:VEVENT").Length - 1);
            Assert.DoesNotContain("SUMMARY:Harvest", ics, StringComparison.Ordinal);
            Assert.DoesNotContain("SUMMARY:Deliveries", ics, StringComparison.Ordinal);

            // A suspended member's link stops working.
            await IntegrationDatabase.ExecuteAsync(
                "update public.organization_memberships set status = 'suspended' where organization_id = @org and user_id = @user",
                ("org", farm.OrganizationId), ("user", driverUserId));
            Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(new Uri(created.Text("url")).AbsolutePath)).StatusCode);
        }
    }

    private static string Unfold(string ics) => ics.Replace("\r\n ", "", StringComparison.Ordinal);

    private async Task<(HttpClient Client, Guid UserId)> InviteAsync(TestFarm farm, Dictionary<string, string> areas)
    {
        var email = $"member-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
        var invite = await farm.Client.PostExpectingAsync("/api/v1/organization/members", new
        {
            email,
            displayName = "Asha",
            areas,
            owner = false,
            allFacilities = true,
        }, HttpStatusCode.Created);
        var membershipId = invite.Id();

        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        using (var preTenant = factory.CreateClient(TestTokens.Issue(userId, email)))
        {
            await preTenant.PostExpectingAsync($"/api/v1/me/invitations/{membershipId}/accept", new { }, HttpStatusCode.OK);
        }

        return (factory.CreateClient(TestTokens.Issue(userId, email, farm.OrganizationId, membershipId)), userId);
    }
}
