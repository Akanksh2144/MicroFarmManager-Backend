using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class StripeIntegrationTests(ApiFactory factory)
{
    private const string Path = "/api/v1/integrations/stripe";

    [IntegrationFact]
    public async Task ConnectingCreatesTheWebhookAndKeepsTheKeyEncrypted()
    {
        var farm = await factory.CreateFarmAsync("stripe-connect");
        await ApiFactory.EnablePaymentsSandboxAsync(farm.OrganizationId);
        var secretKey = FakeStripeClient.NewSecretKey();

        await farm.Client.SendExpectingAsync(HttpMethod.Put, Path, new { secretKey = "pk_test_123456789012" }, HttpStatusCode.BadRequest);
        await farm.Client.SendExpectingAsync(HttpMethod.Put, Path, new { secretKey = "sk_test_abcdefghijklmnopqrst" }, HttpStatusCode.BadRequest);

        var status = await farm.Client.SendExpectingAsync(HttpMethod.Put, Path, new { secretKey }, HttpStatusCode.OK);
        Assert.True(status.GetProperty("connected").GetBoolean());
        Assert.Equal(FakeStripeClient.AccountFor(secretKey), status.Text("accountId"));
        Assert.Equal("Green Leaf Farm", status.Text("accountName"));
        Assert.Equal("test", status.Text("mode"));
        Assert.DoesNotContain(secretKey, status.GetRawText(), StringComparison.Ordinal);

        var (connectionId, endpointId) = await ConnectionAsync(farm);
        Assert.Equal($"https://api.integration.test{Path}/webhooks/{connectionId}", factory.Stripe.EndpointUrl(endpointId));
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.integration_connections
            where organization_id = @id and provider = 'stripe' and credential_type = 'stripe_keys'
              and position(convert_to('sk_test_', 'UTF8') in api_secret_ciphertext) = 0
            """, farm.OrganizationId));

        // Reconnecting replaces the webhook endpoint and removes the old one from Stripe.
        await farm.Client.SendExpectingAsync(HttpMethod.Put, Path, new { secretKey }, HttpStatusCode.OK);
        var (sameConnection, newEndpoint) = await ConnectionAsync(farm);
        Assert.Equal(connectionId, sameConnection);
        Assert.NotEqual(endpointId, newEndpoint);
        Assert.True(factory.Stripe.DeletedEndpoints.ContainsKey(endpointId));

        var other = await factory.CreateFarmAsync("stripe-other");
        await ApiFactory.EnablePaymentsSandboxAsync(other.OrganizationId);
        await other.Client.SendExpectingAsync(HttpMethod.Put, Path, new { secretKey }, HttpStatusCode.Conflict);

        await farm.Client.SendExpectingAsync(HttpMethod.Delete, Path, null, HttpStatusCode.NoContent);
        Assert.True(factory.Stripe.DeletedEndpoints.ContainsKey(newEndpoint));
        var after = await farm.Client.GetExpectingOkAsync(Path);
        Assert.False(after.GetProperty("connected").GetBoolean());
    }

    [IntegrationFact]
    public async Task CompletedSessionWebhookRecordsThePaymentOnceAndMarksTheOrderPaid()
    {
        var farm = await factory.CreateFarmAsync("stripe-hook");
        var (connectionId, secret) = await ConnectAsync(farm);
        var orderId = await CreateOrderAsync(farm);
        var linksPath = $"/api/v1/orders/{orderId}/payment-links";

        var link = await farm.Client.PostExpectingAsync(linksPath, new { provider = "stripe" }, HttpStatusCode.Created);
        Assert.Equal("stripe", link.Text("provider"));
        Assert.Equal(450m, link.GetProperty("amount").GetDecimal());
        var sessionId = link.Text("externalId");
        Assert.Equal($"https://checkout.stripe.com/c/pay/{sessionId}", link.Text("shortUrl"));
        var request = factory.Stripe.Request(sessionId);
        Assert.Equal("orders@greenbowl.example", request.CustomerEmail);
        Assert.InRange(request.ExpiresAt, DateTimeOffset.UtcNow.AddHours(23), DateTimeOffset.UtcNow.AddHours(24));
        Assert.Equal("https://api.integration.test/api/v1/integrations/stripe/return?result=paid", request.SuccessUrl);

        var reused = await farm.Client.PostExpectingAsync(linksPath, new { }, HttpStatusCode.OK);
        Assert.Equal(link.Id(), reused.Id());

        var session = factory.Stripe.Pay(sessionId);
        var body = SessionEvent($"evt_{Guid.NewGuid():N}", "checkout.session.completed", sessionId, session.PaymentIntentId!);
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, await PostWebhookAsync(anonymous, connectionId, body, "whsec_wrong", DateTimeOffset.UtcNow));
        Assert.Equal(HttpStatusCode.Unauthorized, await PostWebhookAsync(anonymous, connectionId, body, secret, DateTimeOffset.UtcNow.AddMinutes(-10)));
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(anonymous, connectionId, body, secret, DateTimeOffset.UtcNow));
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(anonymous, connectionId, body, secret, DateTimeOffset.UtcNow));
        var retried = SessionEvent($"evt_{Guid.NewGuid():N}", "checkout.session.completed", sessionId, session.PaymentIntentId!);
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(anonymous, connectionId, retried, secret, DateTimeOffset.UtcNow));

        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.payments
            where organization_id = @id and gateway_provider = 'stripe' and payment_method = 'credit_card'
              and amount = 450 and status = 'succeeded'
            """, farm.OrganizationId));
        Assert.Equal("paid", await IntegrationDatabase.ScalarAsync<string>(
            "select payment_status::text from public.sales_orders where organization_id = @id", farm.OrganizationId));
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.integration_connections where organization_id = @id and provider = 'stripe' and webhook_verified_at is not null",
            farm.OrganizationId));

        var status = await farm.Client.GetExpectingOkAsync(Path);
        Assert.Equal(1, status.GetProperty("paidLinkCount").GetInt32());
    }

    [IntegrationFact]
    public async Task FarmPicksTheGatewayPerOrderAndCanCancelOrCheckAStripeLink()
    {
        var farm = await factory.CreateFarmAsync("stripe-both");
        await ApiFactory.EnablePaymentsSandboxAsync(farm.OrganizationId);
        var razorpay = await farm.Client.SendExpectingAsync(
            HttpMethod.Put, "/api/v1/integrations/razorpay", new { keyId = FakeRazorpayClient.NewKeyId(), keySecret = FakeRazorpayClient.ValidSecret }, HttpStatusCode.OK);
        await RazorpayWebhook.ProveAsync(factory, farm.OrganizationId, razorpay);
        await ConnectAsync(farm);
        var orderId = await CreateOrderAsync(farm);
        var linksPath = $"/api/v1/orders/{orderId}/payment-links";

        var razorpayLink = await farm.Client.PostExpectingAsync(linksPath, new { }, HttpStatusCode.Created);
        Assert.Equal("razorpay", razorpayLink.Text("provider"));
        await farm.Client.PostExpectingAsync(linksPath, new { provider = "stripe" }, HttpStatusCode.Conflict);
        await farm.Client.PostExpectingAsync($"{linksPath}/{razorpayLink.Id()}/cancel", new { }, HttpStatusCode.OK);

        var first = await farm.Client.PostExpectingAsync(linksPath, new { provider = "stripe" }, HttpStatusCode.Created);
        var cancelled = await farm.Client.PostExpectingAsync($"{linksPath}/{first.Id()}/cancel", new { }, HttpStatusCode.OK);
        Assert.Equal("cancelled", cancelled.Text("status"));
        Assert.Equal("expired", factory.Stripe.Session(first.Text("externalId")).Status);

        var second = await farm.Client.PostExpectingAsync(linksPath, new { provider = "stripe" }, HttpStatusCode.Created);
        factory.Stripe.Pay(second.Text("externalId"));
        var refreshed = await farm.Client.PostExpectingAsync($"{linksPath}/{second.Id()}/refresh", new { }, HttpStatusCode.OK);
        Assert.Equal("paid", refreshed.Text("status"));
        Assert.Equal("paid", await IntegrationDatabase.ScalarAsync<string>(
            "select payment_status::text from public.sales_orders where organization_id = @id", farm.OrganizationId));
    }

    [IntegrationFact]
    public async Task StripeLinksNeedStripeConnected()
    {
        var farm = await factory.CreateFarmAsync("stripe-none");
        await ApiFactory.EnablePaymentsSandboxAsync(farm.OrganizationId);
        await farm.Client.SendExpectingAsync(
            HttpMethod.Put, "/api/v1/integrations/razorpay", new { keyId = FakeRazorpayClient.NewKeyId(), keySecret = FakeRazorpayClient.ValidSecret }, HttpStatusCode.OK);
        var orderId = await CreateOrderAsync(farm);
        await farm.Client.PostExpectingAsync($"/api/v1/orders/{orderId}/payment-links", new { provider = "stripe" }, HttpStatusCode.NotFound);
        await farm.Client.PostExpectingAsync($"/api/v1/orders/{orderId}/payment-links", new { provider = "paypal" }, HttpStatusCode.BadRequest);
    }

    private async Task<(Guid ConnectionId, string WebhookSecret)> ConnectAsync(TestFarm farm)
    {
        await ApiFactory.EnablePaymentsSandboxAsync(farm.OrganizationId);
        await farm.Client.SendExpectingAsync(HttpMethod.Put, Path, new { secretKey = FakeStripeClient.NewSecretKey() }, HttpStatusCode.OK);
        var (connectionId, endpointId) = await ConnectionAsync(farm);
        return (connectionId, factory.Stripe.EndpointSecret(endpointId));
    }

    private static async Task<(Guid ConnectionId, string EndpointId)> ConnectionAsync(TestFarm farm) => (
        await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.integration_connections where organization_id = @id and provider = 'stripe'", farm.OrganizationId),
        await IntegrationDatabase.ScalarAsync<string>(
            "select webhook_endpoint_id from public.integration_connections where organization_id = @id and provider = 'stripe'", farm.OrganizationId));

    private static async Task<Guid> CreateOrderAsync(TestFarm farm)
    {
        var customerId = await farm.CreateCustomerAsync();
        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()), unitPrice: 150m);
        var order = await farm.Client.PostExpectingAsync("/api/v1/orders", new
        {
            customerId,
            facilityId = farm.RequireFacility(),
            targetDeliveryDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(3)),
            lines = new[] { new { productId, productName = "Sunflower 100g", quantityOrdered = 3, unitPrice = 150m } },
        }, HttpStatusCode.Created);
        return order.Id();
    }

    private static string SessionEvent(string eventId, string type, string sessionId, string paymentIntentId) => JsonSerializer.Serialize(new
    {
        id = eventId,
        @object = "event",
        type,
        data = new
        {
            @object = new
            {
                id = sessionId,
                @object = "checkout.session",
                status = "complete",
                payment_status = "paid",
                amount_total = 45000,
                currency = "inr",
                payment_intent = paymentIntentId,
                payment_method_types = new[] { "card" },
            },
        },
    });

    private static async Task<HttpStatusCode> PostWebhookAsync(HttpClient client, Guid connectionId, string json, string secret, DateTimeOffset at)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var t = at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var v1 = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{t}.{json}"))).ToLowerInvariant();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Path}/webhooks/{connectionId}") { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Add("Stripe-Signature", $"t={t},v1={v1}");
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }
}
