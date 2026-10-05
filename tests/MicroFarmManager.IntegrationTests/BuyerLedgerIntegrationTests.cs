using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class BuyerLedgerIntegrationTests(ApiFactory factory)
{
    private const string Orders = "/api/v1/buyer/orders";

    [IntegrationFact]
    public async Task TheDriverCountsLiveTraysAtDeliveryAndTheBuyerSeesWhatTheyHold()
    {
        var shop = await ShopAsync("trays");
        using var buyer = shop.Buyer;
        await IntegrationDatabase.ExecuteAsync("update public.products set product_type = 'live_tray' where id = @id", ("id", shop.ProductId));
        var order = await PlaceAsync(buyer, shop, quantity: 4);
        var path = $"/api/v1/deliveries/{order.Id()}";
        await shop.Farm.Client.SendExpectingAsync(HttpMethod.Put, $"{path}/trays", new { dropped = 4, collected = 0 }, HttpStatusCode.Conflict);

        await IntegrationDatabase.ExecuteAsync("update public.sales_orders set status = 'packed' where id = @id", ("id", order.Id()));
        await IntegrationDatabase.ExecuteAsync(
            """
            begin;
            set local session_replication_role = replica;
            insert into public.packaged_stock_transactions (organization_id, packaged_stock_id, facility_id, transaction_type, units_delta, sales_order_id)
            select organization_id, gen_random_uuid(), facility_id, 'order_fulfillment', -4, id from public.sales_orders where id = @id;
            commit;
            """,
            ("id", order.Id()));
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(3);
        var before = (await shop.Farm.Client.GetExpectingOkAsync($"/api/v1/deliveries?date={day:yyyy-MM-dd}")).EnumerateArray().Single(s => s.Id() == order.Id());
        Assert.Equal((4, JsonValueKind.Null), (before.GetProperty("liveTrays").GetInt32(), before.GetProperty("traysDropped").ValueKind));

        await shop.Farm.Client.PostExpectingAsync($"{path}/deliver", new { traysCollected = -1 }, HttpStatusCode.BadRequest);
        await shop.Farm.Client.SendExpectingAsync(HttpMethod.Post, $"{path}/deliver", new { recipientName = "Asha", traysCollected = 2 }, HttpStatusCode.NoContent);
        var delivered = await buyer.GetExpectingOkAsync($"{Orders}/{order.Id()}");
        Assert.Equal((4, 2), (delivered.GetProperty("traysDropped").GetInt32(), delivered.GetProperty("traysCollected").GetInt32()));
        var tray = Assert.Single((await buyer.GetExpectingOkAsync("/api/v1/buyer/trays")).EnumerateArray());
        Assert.Equal((shop.Farm.OrganizationId, order.Id(), 4, 2), (tray.GetProperty("farmId").GetGuid(), tray.GetProperty("orderId").GetGuid(), tray.GetProperty("dropped").GetInt32(), tray.GetProperty("collected").GetInt32()));

        var corrected = await shop.Farm.Client.SendExpectingAsync(HttpMethod.Put, $"{path}/trays", new { dropped = 4, collected = 3 }, HttpStatusCode.OK);
        Assert.Equal(3, corrected.GetProperty("collected").GetInt32());
        await shop.Farm.Client.SendExpectingAsync(HttpMethod.Put, $"{path}/trays", new { dropped = -1, collected = 3 }, HttpStatusCode.BadRequest);
        var after = (await shop.Farm.Client.GetExpectingOkAsync($"/api/v1/deliveries?date={day:yyyy-MM-dd}")).EnumerateArray().Single(s => s.Id() == order.Id());
        Assert.Equal((4, 3), (after.GetProperty("traysDropped").GetInt32(), after.GetProperty("traysCollected").GetInt32()));
    }

    [IntegrationFact]
    public async Task TheBuyerSeesCreditNotesTheirFarmsIssued()
    {
        var shop = await ShopAsync("credit");
        using var buyer = shop.Buyer;
        Assert.Empty((await buyer.GetExpectingOkAsync("/api/v1/buyer/credit-notes")).EnumerateArray());

        await IntegrationDatabase.ExecuteAsync(
            """
            insert into public.credit_notes (organization_id, customer_id, credit_note_number, status, currency, subtotal_amount, tax_amount,
                                             total_amount, amount_applied, reason, issued_at)
            values (@org, @customer, 'cn-ledger-1', 'issued', 'INR', 200, 0, 200, 50, 'Thanks for the referral', now()),
                   (@org, @customer, 'cn-ledger-2', 'draft', 'INR', 100, 0, 100, 0, 'Not issued yet', null)
            """,
            ("org", shop.Farm.OrganizationId),
            ("customer", shop.CustomerId));
        var note = Assert.Single((await buyer.GetExpectingOkAsync("/api/v1/buyer/credit-notes")).EnumerateArray());
        Assert.Equal(("CN-LEDGER-1", 200m, 150m, "Thanks for the referral"), (note.Text("number"), note.GetProperty("total").GetDecimal(), note.GetProperty("remaining").GetDecimal(), note.Text("reason")));
        Assert.Equal(shop.Farm.OrganizationId, note.GetProperty("farmId").GetGuid());
    }

    private sealed record Shop(TestFarm Farm, HttpClient Buyer, Guid LocationId, Guid ProductId, Guid CustomerId);

    private async Task<Shop> ShopAsync(string label)
    {
        var farm = await factory.CreateFarmAsync($"ledger-{label}");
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
        var email = $"buyer-ledger-{label}-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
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
        var approved = await farm.Client.PostExpectingAsync($"/api/v1/buyer-connect/requests/{sent.Id()}/approve", new { }, HttpStatusCode.OK);
        return new Shop(farm, buyer, locationId, productId, approved.GetProperty("customerId").GetGuid());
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
}
