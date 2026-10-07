using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class BuyerRequestIntegrationTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task ApprovingCreatesTheCustomerAndLinksTheBuyer()
    {
        var farm = await factory.CreateFarmAsync("buyer-approve");
        var code = (await farm.Client.GetExpectingOkAsync("/api/v1/buyer-connect")).Text("code");
        using var buyer = await CreateBuyerAsync("approve");

        await buyer.PostExpectingAsync("/api/v1/buyer/connections", new { code = "ZZZZZZZZ", businessName = "Leaf & Ladle" }, HttpStatusCode.NotFound);
        var sent = await buyer.PostExpectingAsync("/api/v1/buyer/connections", new
        {
            code = $"{code[..4]}-{code[4..].ToLowerInvariant()}",
            businessName = "Leaf & Ladle",
            businessType = "Café",
            contactName = "Asha Rao",
            phone = "+91 98480 11223",
            gstin = "36aabcl1234m1z5",
            locationName = "Banjara Hills",
            deliveryAddress = "Road No. 12, Banjara Hills",
            deliveryCity = "Hyderabad",
            deliveryPostalCode = "500034",
            note = "Microgreens for our salads",
        }, HttpStatusCode.Created);
        Assert.Equal("pending", sent.Text("status"));
        await buyer.PostExpectingAsync("/api/v1/buyer/connections", new { code, businessName = "Leaf & Ladle" }, HttpStatusCode.Conflict);
        await IntegrationDatabase.ExecuteAsync(
            "update public.organizations set contact_phone = '+91 98765 43210', tagline = 'Hyderabad microgreens' where id = @id",
            ("id", farm.OrganizationId));
        var waiting = Assert.Single((await buyer.GetExpectingOkAsync("/api/v1/buyer/connections")).EnumerateArray());
        Assert.Equal(JsonValueKind.Null, waiting.GetProperty("farmPhone").ValueKind);
        Assert.Equal("Hyderabad microgreens", waiting.Text("farmTagline"));

        var request = Assert.Single((await farm.Client.GetExpectingOkAsync("/api/v1/buyer-connect/requests")).EnumerateArray());
        Assert.Equal("Leaf & Ladle", request.Text("businessName"));
        Assert.Equal("36AABCL1234M1Z5", request.Text("gstin"));
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.system_alerts
            where entity_type = 'buyer_connection_request' and entity_id = @id and not is_dismissed
            """, request.Id()));

        var approved = await farm.Client.PostExpectingAsync($"/api/v1/buyer-connect/requests/{request.Id()}/approve", new { }, HttpStatusCode.OK);
        var customerId = approved.GetProperty("customerId").GetGuid();
        var customer = await farm.Client.GetExpectingOkAsync($"/api/v1/customers/{customerId}");
        Assert.Equal("Leaf & Ladle", customer.Text("name"));
        Assert.Equal("restaurant", customer.Text("customerType"));
        Assert.Equal("500034", customer.Text("deliveryPostalCode"));
        Assert.Equal("IN", customer.Text("deliveryCountry"));
        Assert.Equal("INR", customer.Text("currency"));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.system_alerts
            where entity_type = 'buyer_connection_request' and entity_id = @id and not is_dismissed
            """, request.Id()));

        await farm.Client.PostExpectingAsync($"/api/v1/buyer-connect/requests/{request.Id()}/decline", new { }, HttpStatusCode.Conflict);
        var mine = Assert.Single((await buyer.GetExpectingOkAsync("/api/v1/buyer/connections")).EnumerateArray());
        Assert.Equal("approved", mine.Text("status"));
        Assert.Equal(farm.OrganizationId, mine.GetProperty("farmId").GetGuid());
        Assert.Equal("+91 98765 43210", mine.Text("farmPhone"));
        await buyer.PostExpectingAsync("/api/v1/buyer/connections", new { code, businessName = "Leaf & Ladle" }, HttpStatusCode.Conflict);
    }

    [IntegrationFact]
    public async Task ApprovingCanLinkAnExistingCustomer()
    {
        var farm = await factory.CreateFarmAsync("buyer-link");
        var existing = await farm.CreateCustomerAsync("Green Bowl Cafe");
        var code = (await farm.Client.GetExpectingOkAsync("/api/v1/buyer-connect")).Text("code");
        using var buyer = await CreateBuyerAsync("link");
        var sent = await buyer.PostExpectingAsync("/api/v1/buyer/connections", new { code, businessName = "Green Bowl" }, HttpStatusCode.Created);

        await farm.Client.PostExpectingAsync(
            $"/api/v1/buyer-connect/requests/{sent.Id()}/approve", new { customerId = Guid.NewGuid() }, HttpStatusCode.BadRequest);
        var approved = await farm.Client.PostExpectingAsync(
            $"/api/v1/buyer-connect/requests/{sent.Id()}/approve", new { customerId = existing }, HttpStatusCode.OK);

        Assert.Equal(existing, approved.GetProperty("customerId").GetGuid());
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.customers where organization_id = @id", farm.OrganizationId));
    }

    [IntegrationFact]
    public async Task DeclinedAndCancelledBuyersCanAskAgain()
    {
        var farm = await factory.CreateFarmAsync("buyer-decline");
        var code = (await farm.Client.GetExpectingOkAsync("/api/v1/buyer-connect")).Text("code");
        using var buyer = await CreateBuyerAsync("decline");

        var first = await buyer.PostExpectingAsync("/api/v1/buyer/connections", new { code, businessName = "Spice Route" }, HttpStatusCode.Created);
        await farm.Client.PostExpectingAsync(
            $"/api/v1/buyer-connect/requests/{first.Id()}/decline", new { reason = "We do not deliver to your area yet." }, HttpStatusCode.OK);
        var declined = Assert.Single((await buyer.GetExpectingOkAsync("/api/v1/buyer/connections")).EnumerateArray());
        Assert.Equal("declined", declined.Text("status"));
        Assert.Equal("We do not deliver to your area yet.", declined.Text("declineReason"));

        var second = await buyer.PostExpectingAsync("/api/v1/buyer/connections", new { code, businessName = "Spice Route" }, HttpStatusCode.Created);
        await buyer.SendExpectingAsync(HttpMethod.Delete, $"/api/v1/buyer/connections/{second.Id()}", null, HttpStatusCode.NoContent);
        await buyer.SendExpectingAsync(HttpMethod.Delete, $"/api/v1/buyer/connections/{second.Id()}", null, HttpStatusCode.NotFound);
        await farm.Client.PostExpectingAsync($"/api/v1/buyer-connect/requests/{second.Id()}/approve", new { }, HttpStatusCode.Conflict);

        Assert.Empty((await farm.Client.GetExpectingOkAsync("/api/v1/buyer-connect/requests")).EnumerateArray());
        Assert.Equal(2, (await farm.Client.GetExpectingOkAsync("/api/v1/buyer-connect/requests?status=all")).GetArrayLength());
        await buyer.PostExpectingAsync("/api/v1/buyer/connections", new { code, businessName = "Spice Route" }, HttpStatusCode.Created);
    }

    [IntegrationFact]
    public async Task BuyersCannotReachTheFarmSide()
    {
        using var buyer = await CreateBuyerAsync("outsider");
        using var response = await buyer.GetAsync("/api/v1/buyer-connect/requests");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private async Task<HttpClient> CreateBuyerAsync(string label)
    {
        var email = $"buyer-{label}-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        return factory.CreateClient(TestTokens.Issue(userId, email));
    }
}
