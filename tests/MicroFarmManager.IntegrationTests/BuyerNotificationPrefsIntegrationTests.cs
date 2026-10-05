using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Infrastructure.Push;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class BuyerNotificationPrefsIntegrationTests(ApiFactory factory)
{
    private const string Prefs = "/api/v1/buyer/notification-prefs";

    [IntegrationFact]
    public async Task ABuyerChoosesWhatTheyAreToldAndWhereAndEachFarmsSubstitutesDefault()
    {
        var shop = await ShopAsync("prefs");
        using var buyer = shop.Buyer;

        var start = await buyer.GetExpectingOkAsync(Prefs);
        Assert.Empty(start.GetProperty("pushOff").EnumerateArray());
        Assert.False(start.GetProperty("whatsapp").GetBoolean());
        Assert.Equal(shop.Email, start.Text("email"));
        Assert.True(start.GetProperty("whatsappAvailable").GetBoolean());
        Assert.True(start.GetProperty("emailAvailable").GetBoolean());

        await buyer.SendExpectingAsync(HttpMethod.Put, Prefs, new { pushOff = new[] { "gossip" } }, HttpStatusCode.BadRequest);
        await buyer.SendExpectingAsync(HttpMethod.Put, Prefs, new { whatsapp = true }, HttpStatusCode.BadRequest);
        await buyer.SendExpectingAsync(HttpMethod.Put, Prefs, new { whatsappPhone = "12" }, HttpStatusCode.BadRequest);

        var saved = await buyer.SendExpectingAsync(HttpMethod.Put, Prefs, new
        {
            pushOff = new[] { "order", "money", "order" },
            whatsapp = true,
            whatsappPhone = "98480 11223",
            emailStatements = true,
        }, HttpStatusCode.OK);
        Assert.Equal(["money", "order"], saved.GetProperty("pushOff").EnumerateArray().Select(k => k.GetString()!).ToArray());
        Assert.Equal("+919848011223", saved.Text("whatsappPhone"));
        Assert.True(saved.GetProperty("emailStatements").GetBoolean());

        var partial = await buyer.SendExpectingAsync(HttpMethod.Put, Prefs, new { emailStatements = false }, HttpStatusCode.OK);
        Assert.Equal((true, 2), (partial.GetProperty("whatsapp").GetBoolean(), partial.GetProperty("pushOff").GetArrayLength()));

        factory.TatsoiWhatsApp.Configured = false;
        try
        {
            Assert.False((await buyer.GetExpectingOkAsync(Prefs)).GetProperty("whatsappAvailable").GetBoolean());
        }
        finally
        {
            factory.TatsoiWhatsApp.Configured = true;
        }

        var connection = Assert.Single((await buyer.GetExpectingOkAsync("/api/v1/buyer/connections")).EnumerateArray());
        Assert.True(connection.GetProperty("allowSubstitutes").GetBoolean());
        var changed = await buyer.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/buyer/connections/{connection.Id()}", new { allowSubstitutes = false }, HttpStatusCode.OK);
        Assert.False(changed.GetProperty("allowSubstitutes").GetBoolean());
        Assert.False(Assert.Single((await buyer.GetExpectingOkAsync("/api/v1/buyer/connections")).EnumerateArray()).GetProperty("allowSubstitutes").GetBoolean());
        await buyer.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/buyer/connections/{Guid.NewGuid()}", new { allowSubstitutes = false }, HttpStatusCode.NotFound);
    }

    [IntegrationFact]
    public async Task WhatsAppAlertsSkipKindsTheBuyerTurnedOff()
    {
        var shop = await ShopAsync("whatsapp");
        using var buyer = shop.Buyer;
        await buyer.SendExpectingAsync(HttpMethod.Put, Prefs, new { pushOff = new[] { "money" }, whatsapp = true, whatsappPhone = "+91 90000 12345" }, HttpStatusCode.OK);

        await IntegrationDatabase.ExecuteAsync(
            """
            insert into public.buyer_push_outbox (buyer_business_id, buyer_location_id, kind, audience, title, body, data)
            values (@business, @location, 'order', 'orders', 'SO-1 is on the way', 'Delivering today.', '{}'),
                   (@business, @location, 'invoice', 'money', 'Invoice INV-1 is due', 'Pay by Friday.', '{}')
            """,
            ("business", shop.BusinessId),
            ("location", shop.LocationId));
        await BuyerWhatsAppWorker.DrainAsync(DataSource, factory.TatsoiWhatsApp, NullLogger.Instance, CancellationToken.None);

        var titles = factory.TatsoiWhatsApp.SentTo("+919000012345").Select(s => s.Title).ToList();
        Assert.Contains("SO-1 is on the way", titles);
        Assert.DoesNotContain("Invoice INV-1 is due", titles);

        await BuyerWhatsAppWorker.DrainAsync(DataSource, factory.TatsoiWhatsApp, NullLogger.Instance, CancellationToken.None);
        Assert.Single(factory.TatsoiWhatsApp.SentTo("+919000012345"), s => s.Title == "SO-1 is on the way");
    }

    [IntegrationFact]
    public async Task PushesSkipKindsTheBuyerTurnedOff()
    {
        var shop = await ShopAsync("push-off");
        using var buyer = shop.Buyer;
        var token = $"fcm-prefs-{Guid.NewGuid():N}";
        await buyer.SendExpectingAsync(HttpMethod.Post, "/api/v1/buyer/devices", new { token, platform = "android" }, HttpStatusCode.NoContent);
        await buyer.SendExpectingAsync(HttpMethod.Put, Prefs, new { pushOff = new[] { "money" } }, HttpStatusCode.OK);

        await IntegrationDatabase.ExecuteAsync(
            """
            insert into public.buyer_push_outbox (buyer_business_id, buyer_location_id, kind, audience, title, body, data)
            values (@business, @location, 'order', 'orders', 'SO-2 confirmed', 'On its way Friday.', '{}'),
                   (@business, @location, 'credit', 'money', 'Credit note CN-1', '₹200 off your next bill.', '{}')
            """,
            ("business", shop.BusinessId),
            ("location", shop.LocationId));
        var sender = new RecordingPushSender();
        await using var dataSource = NpgsqlDataSource.Create(IntegrationDatabase.ApiConnectionString!);
        await new BuyerPushWorker(dataSource, sender, NullLogger<BuyerPushWorker>.Instance).DrainAsync(CancellationToken.None);

        var titles = sender.Sent.Where(s => s.Token == token).Select(s => s.Title).ToList();
        Assert.Contains("SO-2 confirmed", titles);
        Assert.DoesNotContain("Credit note CN-1", titles);
    }

    private sealed class RecordingPushSender : IPushSender
    {
        public ConcurrentBag<(string Token, string Title)> Sent { get; } = [];

        public Task<PushResult> SendAsync(string deviceToken, string title, string body, IReadOnlyDictionary<string, string> data, CancellationToken cancellationToken)
        {
            Sent.Add((deviceToken, title));
            return Task.FromResult(PushResult.Sent);
        }
    }

    private NpgsqlDataSource DataSource => factory.Services.GetRequiredService<NpgsqlDataSource>();

    [IntegrationFact]
    public async Task AMonthlyStatementIsEmailedOnceToBuyersWhoAskedForIt()
    {
        var shop = await ShopAsync("statement");
        using var buyer = shop.Buyer;
        await IntegrationDatabase.ExecuteAsync(
            "update public.customers set payment_terms = 'net', payment_terms_days = 15 where id = @id", ("id", shop.CustomerId));
        var order = await PlaceAsync(buyer, shop, quantity: 4);
        await shop.Farm.Client.PostExpectingAsync($"/api/v1/orders/{order.Id()}/status", new { status = "confirmed" }, HttpStatusCode.OK);
        await IntegrationDatabase.ExecuteAsync("update public.sales_orders set status = 'delivered' where id = @id", ("id", order.Id()));
        var invoiceDate = await IntegrationDatabase.ScalarAsync<DateTime>("select invoice_date::timestamp from public.invoices where sales_order_id = @id", order.Id());
        var nextMonth = new DateOnly(invoiceDate.Year, invoiceDate.Month, 2).AddMonths(1);

        await BuyerStatementWorker.SendDueAsync(DataSource, factory.Emails, NullLogger.Instance, nextMonth, CancellationToken.None);
        Assert.Empty(factory.Emails.SentTo(shop.Email));

        await buyer.SendExpectingAsync(HttpMethod.Put, Prefs, new { emailStatements = true }, HttpStatusCode.OK);
        await BuyerStatementWorker.SendDueAsync(DataSource, factory.Emails, NullLogger.Instance, nextMonth.AddDays(10), CancellationToken.None);
        Assert.Empty(factory.Emails.SentTo(shop.Email));

        await BuyerStatementWorker.SendDueAsync(DataSource, factory.Emails, NullLogger.Instance, nextMonth, CancellationToken.None);
        var email = Assert.Single(factory.Emails.SentTo(shop.Email));
        Assert.Contains(new DateOnly(invoiceDate.Year, invoiceDate.Month, 1).ToString("MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture), email.Subject);
        Assert.Contains("owed ₹650", email.Text);

        await BuyerStatementWorker.SendDueAsync(DataSource, factory.Emails, NullLogger.Instance, nextMonth.AddDays(1), CancellationToken.None);
        Assert.Single(factory.Emails.SentTo(shop.Email));
    }

    private sealed record Shop(TestFarm Farm, HttpClient Buyer, Guid UserId, string Email, Guid BusinessId, Guid LocationId, Guid ProductId, Guid CustomerId);

    private async Task<Shop> ShopAsync(string label)
    {
        var farm = await factory.CreateFarmAsync($"prefs-{label}");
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
        var email = $"buyer-prefs-{label}-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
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
        return new Shop(farm, buyer, userId, email, business.Id(), locationId, productId, approved.GetProperty("customerId").GetGuid());
    }

    private static async Task<JsonElement> PlaceAsync(HttpClient buyer, Shop shop, int quantity)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/buyer/orders")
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
