using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class BuyerIssueIntegrationTests(ApiFactory factory)
{
    private const string Orders = "/api/v1/buyer/orders";
    private const string Issues = "/api/v1/buyer-issues";

    [IntegrationFact]
    public async Task ABuyerAsksForAChangeOneAtATimeAndHearsTheFarmsAnswer()
    {
        var shop = await ShopAsync("change");
        using var buyer = shop.Buyer;
        var order = await PlaceAsync(buyer, shop, quantity: 4);
        await shop.Farm.Client.PostExpectingAsync($"/api/v1/orders/{order.Id()}/status", new { status = "confirmed" }, HttpStatusCode.OK);
        Assert.True((await buyer.GetExpectingOkAsync($"{Orders}/{order.Id()}")).GetProperty("canRequestChange").GetBoolean());

        await buyer.PostExpectingAsync($"{Orders}/{order.Id()}/change-request", new { message = "  " }, HttpStatusCode.BadRequest);
        var asked = await buyer.PostExpectingAsync($"{Orders}/{order.Id()}/change-request", new { message = "Add 2 more of Sunflower" }, HttpStatusCode.OK);
        var change = asked.GetProperty("changeRequest");
        Assert.Equal(("pending", "Add 2 more of Sunflower", "Asha Rao"), (change.Text("status"), change.Text("message"), change.Text("requestedBy")));
        Assert.False(asked.GetProperty("canRequestChange").GetBoolean());
        await buyer.PostExpectingAsync($"{Orders}/{order.Id()}/change-request", new { message = "And one more" }, HttpStatusCode.Conflict);
        Assert.Equal(1L, await AlertsAsync("buyer_change_request", change.Id()));

        var waiting = Assert.Single((await shop.Farm.Client.GetExpectingOkAsync(Issues)).GetProperty("changeRequests").EnumerateArray());
        Assert.Equal((change.Id(), order.Id(), "confirmed"), (waiting.Id(), waiting.GetProperty("orderId").GetGuid(), waiting.Text("orderStatus")));
        Assert.Equal("Banjara Hills", waiting.Text("outletName"));

        await shop.Farm.Client.PostExpectingAsync($"{Issues}/changes/{change.Id()}/accept", new { reply = "Done, 6 coming." }, HttpStatusCode.OK);
        await shop.Farm.Client.PostExpectingAsync($"{Issues}/changes/{change.Id()}/decline", new { }, HttpStatusCode.Conflict);
        var answered = (await buyer.GetExpectingOkAsync($"{Orders}/{order.Id()}")).GetProperty("changeRequest");
        Assert.Equal(("accepted", "Done, 6 coming."), (answered.Text("status"), answered.Text("reply")));
        Assert.Equal(0L, await AlertsAsync("buyer_change_request", change.Id()));
        Assert.Equal(1L, await PushesAsync(order.Id(), "% accepted your change to %"));
        Assert.Empty((await shop.Farm.Client.GetExpectingOkAsync(Issues)).GetProperty("changeRequests").EnumerateArray());

        var second = (await buyer.PostExpectingAsync($"{Orders}/{order.Id()}/change-request", new { message = "Leave it at the back" }, HttpStatusCode.OK))
            .GetProperty("changeRequest");
        await shop.Farm.Client.PostExpectingAsync($"{Issues}/changes/{second.Id()}/decline", new { }, HttpStatusCode.OK);
        Assert.Equal(1L, await PushesAsync(order.Id(), "% can’t make your change to %"));

        await IntegrationDatabase.ExecuteAsync("update public.sales_orders set status = 'delivered' where id = @id", ("id", order.Id()));
        await buyer.PostExpectingAsync($"{Orders}/{order.Id()}/change-request", new { message = "Too late" }, HttpStatusCode.Conflict);
    }

    [IntegrationFact]
    public async Task AProblemWithADeliveryIsCreditedAgainstItsInvoiceOrRejected()
    {
        var shop = await ShopAsync("problem");
        using var buyer = shop.Buyer;
        var order = await PlaceAsync(buyer, shop, quantity: 4);
        var problem = new { productId = shop.ProductId, kind = "quality", quantity = 2m, note = "Wilted on arrival" };
        await buyer.PostExpectingAsync($"{Orders}/{order.Id()}/problems", problem, HttpStatusCode.Conflict);

        await shop.Farm.Client.PostExpectingAsync($"/api/v1/orders/{order.Id()}/status", new { status = "confirmed" }, HttpStatusCode.OK);
        await IntegrationDatabase.ExecuteAsync("update public.sales_orders set status = 'delivered' where id = @id", ("id", order.Id()));
        var delivered = await buyer.GetExpectingOkAsync($"{Orders}/{order.Id()}");
        Assert.True(delivered.GetProperty("canReport").GetBoolean());
        Assert.True(delivered.GetProperty("reportUntil").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddHours(23));

        await buyer.PostExpectingAsync($"{Orders}/{order.Id()}/problems", problem, HttpStatusCode.OK);
        var reported = await buyer.GetExpectingOkAsync($"{Orders}/{order.Id()}");
        var first = Assert.Single(reported.GetProperty("problems").EnumerateArray());
        Assert.Equal(("open", "quality", 2m), (first.Text("status"), first.Text("kind"), first.GetProperty("quantity").GetDecimal()));
        Assert.Equal(shop.ProductId, first.GetProperty("productId").GetGuid());
        await buyer.PostExpectingAsync($"{Orders}/{order.Id()}/problems", problem, HttpStatusCode.Conflict);
        await buyer.PostExpectingAsync($"{Orders}/{order.Id()}/problems", new { productId = shop.ProductId, kind = "sad", quantity = 1m }, HttpStatusCode.BadRequest);
        await buyer.PostExpectingAsync($"{Orders}/{order.Id()}/problems", new { productId = shop.ProductId, kind = "short", quantity = 9m }, HttpStatusCode.BadRequest);
        Assert.Equal(1L, await AlertsAsync("buyer_problem_report", first.Id()));

        var waiting = Assert.Single((await shop.Farm.Client.GetExpectingOkAsync(Issues)).GetProperty("problems").EnumerateArray());
        Assert.Equal((300m, 650m), (waiting.GetProperty("credit").GetDecimal(), waiting.GetProperty("invoiceBalance").GetDecimal()));
        var accepted = await shop.Farm.Client.PostExpectingAsync($"{Issues}/problems/{first.Id()}/accept", new { credit = true, reply = "Sorry, credited." }, HttpStatusCode.OK);
        Assert.Equal(300m, accepted.GetProperty("credit").GetDecimal());
        await shop.Farm.Client.PostExpectingAsync($"{Issues}/problems/{first.Id()}/reject", new { }, HttpStatusCode.Conflict);

        var credited = Assert.Single((await buyer.GetExpectingOkAsync($"{Orders}/{order.Id()}")).GetProperty("problems").EnumerateArray());
        Assert.Equal(("accepted", 300m, "Sorry, credited."), (credited.Text("status"), credited.GetProperty("credit").GetDecimal(), credited.Text("reply")));
        Assert.StartsWith("CN-", credited.Text("creditNoteNumber"));
        Assert.Equal(350m, await IntegrationDatabase.ScalarAsync<decimal>("select balance_due from public.invoices where sales_order_id = @id", order.Id()));
        Assert.Equal(350m, (await buyer.GetExpectingOkAsync($"{Orders}/{order.Id()}")).GetProperty("amountDue").GetDecimal());
        Assert.Equal(1L, await PushesAsync(order.Id(), "% credited ₹300 for %"));
        Assert.Equal(0L, await AlertsAsync("buyer_problem_report", first.Id()));

        var again = await buyer.PostExpectingAsync($"{Orders}/{order.Id()}/problems", new { productId = shop.ProductId, kind = "damaged", quantity = 1m }, HttpStatusCode.OK);
        var second = again.GetProperty("problems").EnumerateArray().Single(p => p.Text("status") == "open");
        await shop.Farm.Client.PostExpectingAsync($"{Issues}/problems/{second.Id()}/reject", new { reply = "Packed fine at dispatch." }, HttpStatusCode.OK);
        Assert.Equal(1L, await PushesAsync(order.Id(), "% declined your report on %"));

        await IntegrationDatabase.ExecuteAsync("update public.sales_orders set delivered_at = now() - interval '25 hours' where id = @id", ("id", order.Id()));
        Assert.False((await buyer.GetExpectingOkAsync($"{Orders}/{order.Id()}")).GetProperty("canReport").GetBoolean());
        await buyer.PostExpectingAsync($"{Orders}/{order.Id()}/problems", new { productId = shop.ProductId, kind = "short", quantity = 1m }, HttpStatusCode.Conflict);
    }

    private sealed record Shop(TestFarm Farm, HttpClient Buyer, Guid LocationId, Guid ProductId);

    private async Task<Shop> ShopAsync(string label)
    {
        var farm = await factory.CreateFarmAsync($"issue-{label}");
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
        var email = $"buyer-issue-{label}-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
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
        await IntegrationDatabase.ExecuteAsync(
            "update public.customers set payment_terms = 'net', payment_terms_days = 15 where id = @id",
            ("id", approved.GetProperty("customerId").GetGuid()));
        return new Shop(farm, buyer, locationId, productId);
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

    private static Task<long> AlertsAsync(string type, Guid id) => IntegrationDatabase.ScalarAsync<long>(
        $"select count(*) from public.system_alerts where alert_type = '{type}' and entity_id = @id and not is_dismissed", id);

    private static Task<long> PushesAsync(Guid orderId, string title) => IntegrationDatabase.ScalarAsync<long>(
        $"select count(*) from public.buyer_push_outbox where kind = 'order' and data->>'targetId' = @id::text and title like '{title.Replace("'", "''")}'",
        orderId);
}
