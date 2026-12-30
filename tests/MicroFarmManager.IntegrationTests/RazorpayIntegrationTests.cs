using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class RazorpayIntegrationTests(ApiFactory factory)
{
    private const string Path = "/api/v1/integrations/razorpay";

    [IntegrationFact]
    public async Task ConnectingChecksKeysAndKeepsTheSecretEncrypted()
    {
        var farm = await factory.CreateFarmAsync("rzp-connect");
        await ApiFactory.EnablePaymentsSandboxAsync(farm.OrganizationId);
        var keyId = FakeRazorpayClient.NewKeyId();

        await farm.Client.SendExpectingAsync(HttpMethod.Put, Path, new { keyId = "key_123", keySecret = FakeRazorpayClient.ValidSecret }, HttpStatusCode.BadRequest);
        await farm.Client.SendExpectingAsync(HttpMethod.Put, Path, new { keyId, keySecret = "wrong-secret" }, HttpStatusCode.BadRequest);

        var status = await farm.Client.SendExpectingAsync(HttpMethod.Put, Path, new { keyId, keySecret = FakeRazorpayClient.ValidSecret }, HttpStatusCode.OK);
        Assert.True(status.GetProperty("connected").GetBoolean());
        Assert.Equal(keyId, status.Text("keyId"));
        Assert.Equal("test", status.Text("mode"));
        Assert.DoesNotContain(FakeRazorpayClient.ValidSecret, status.GetRawText(), StringComparison.Ordinal);
        var connectionId = await ConnectionIdAsync(farm);
        Assert.Equal($"https://api.integration.test{Path}/webhooks/{connectionId}", status.Text("webhookUrl"));
        var webhookSecret = status.Text("webhookSecret");
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.integration_connections
            where organization_id = @id and provider = 'razorpay' and credential_type = 'razorpay_keys'
              and access_token_ciphertext is null
              and position(convert_to('rzp_integration', 'UTF8') in api_secret_ciphertext) = 0
            """, farm.OrganizationId));

        var again = await farm.Client.SendExpectingAsync(HttpMethod.Put, Path, new { keyId, keySecret = FakeRazorpayClient.ValidSecret }, HttpStatusCode.OK);
        Assert.Equal(webhookSecret, again.Text("webhookSecret"));

        var rotated = await farm.Client.PostExpectingAsync($"{Path}/webhook-secret/rotate", new { }, HttpStatusCode.OK);
        Assert.NotEqual(webhookSecret, rotated.Text("webhookSecret"));

        var other = await factory.CreateFarmAsync("rzp-other");
        await ApiFactory.EnablePaymentsSandboxAsync(other.OrganizationId);
        await other.Client.SendExpectingAsync(HttpMethod.Put, Path, new { keyId, keySecret = FakeRazorpayClient.ValidSecret }, HttpStatusCode.Conflict);

        await farm.Client.SendExpectingAsync(HttpMethod.Delete, Path, null, HttpStatusCode.NoContent);
        var after = await farm.Client.GetExpectingOkAsync(Path);
        Assert.False(after.GetProperty("connected").GetBoolean());
    }

    [IntegrationFact]
    public async Task PaidLinkWebhookRecordsThePaymentOnceAndMarksTheOrderPaid()
    {
        var farm = await factory.CreateFarmAsync("rzp-hook");
        var (secret, connectionId) = await ConnectAsync(farm);
        await RazorpayWebhook.ProveAsync(factory, connectionId, secret);
        var orderId = await CreateOrderAsync(farm);
        var linksPath = $"/api/v1/orders/{orderId}/payment-links";

        var link = await farm.Client.PostExpectingAsync(linksPath, new { }, HttpStatusCode.Created);
        Assert.Equal(450m, link.GetProperty("amount").GetDecimal());
        Assert.Equal("created", link.Text("status"));
        var externalId = link.Text("externalId");
        Assert.Equal($"https://rzp.io/i/{externalId}", link.Text("shortUrl"));
        var request = factory.Razorpay.LinkRequest(externalId);
        Assert.Equal("orders@greenbowl.example", request.CustomerEmail);
        Assert.True(request.ExpiresAt > DateTimeOffset.UtcNow.AddDays(6));

        var reused = await farm.Client.PostExpectingAsync(linksPath, new { }, HttpStatusCode.OK);
        Assert.Equal(link.Id(), reused.Id());

        var payment = factory.Razorpay.PayLink(externalId);
        var body = LinkPaidEvent(externalId, payment);
        var (firstEvent, secondEvent) = ($"evt_{Guid.NewGuid():N}", $"evt_{Guid.NewGuid():N}");
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, await PostWebhookAsync(anonymous, connectionId, body, firstEvent, "wrong-secret"));
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(anonymous, connectionId, body, firstEvent, secret));
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(anonymous, connectionId, body, firstEvent, secret));
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(anonymous, connectionId, body, secondEvent, secret));

        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.payments
            where organization_id = @id and gateway_provider = 'razorpay' and payment_method = 'digital_wallet'
              and amount = 450 and status = 'succeeded' and gateway_live = false
            """, farm.OrganizationId));
        Assert.Equal("paid", await IntegrationDatabase.ScalarAsync<string>(
            "select payment_status::text from public.sales_orders where organization_id = @id", farm.OrganizationId));
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.integration_connections where organization_id = @id and webhook_verified_at is not null", farm.OrganizationId));

        var links = await farm.Client.GetExpectingOkAsync(linksPath);
        var saved = Assert.Single(links.EnumerateArray());
        Assert.Equal("paid", saved.Text("status"));
        Assert.Equal(450m, saved.GetProperty("amountPaid").GetDecimal());

        await farm.Client.PostExpectingAsync(linksPath, new { }, HttpStatusCode.Conflict);
    }

    [IntegrationFact]
    public async Task FarmCanCancelALinkAndCheckStatusWithoutAWebhook()
    {
        var farm = await factory.CreateFarmAsync("rzp-refresh");
        var (secret, connectionId) = await ConnectAsync(farm);
        await RazorpayWebhook.ProveAsync(factory, connectionId, secret);
        var orderId = await CreateOrderAsync(farm);
        var linksPath = $"/api/v1/orders/{orderId}/payment-links";

        var first = await farm.Client.PostExpectingAsync(linksPath, new { }, HttpStatusCode.Created);
        var cancelled = await farm.Client.PostExpectingAsync($"{linksPath}/{first.Id()}/cancel", new { }, HttpStatusCode.OK);
        Assert.Equal("cancelled", cancelled.Text("status"));
        await farm.Client.PostExpectingAsync($"{linksPath}/{first.Id()}/cancel", new { }, HttpStatusCode.Conflict);

        var second = await farm.Client.PostExpectingAsync(linksPath, new { }, HttpStatusCode.Created);
        Assert.NotEqual(first.Id(), second.Id());
        factory.Razorpay.PayLink(second.Text("externalId"), method: "card");

        var refreshed = await farm.Client.PostExpectingAsync($"{linksPath}/{second.Id()}/refresh", new { }, HttpStatusCode.OK);
        Assert.Equal("paid", refreshed.Text("status"));
        Assert.Equal("credit_card", await IntegrationDatabase.ScalarAsync<string>(
            "select payment_method::text from public.payments where organization_id = @id and gateway_provider = 'razorpay'", farm.OrganizationId));
        Assert.Equal("paid", await IntegrationDatabase.ScalarAsync<string>(
            "select payment_status::text from public.sales_orders where organization_id = @id", farm.OrganizationId));

        var other = await factory.CreateFarmAsync("rzp-foreign");
        await other.Client.PostExpectingAsync($"{linksPath}/{second.Id()}/refresh", new { }, HttpStatusCode.NotFound);
    }

    [IntegrationFact]
    public async Task MembersLimitedToAnotherFacilityCannotReachItsOrdersPaymentLinks()
    {
        var farm = await factory.CreateFarmAsync("rzp-facility");
        var (secret, connectionId) = await ConnectAsync(farm);
        await RazorpayWebhook.ProveAsync(factory, connectionId, secret);
        var orderId = await CreateOrderAsync(farm);
        var linksPath = $"/api/v1/orders/{orderId}/payment-links";
        var link = await farm.Client.PostExpectingAsync(linksPath, new { }, HttpStatusCode.Created);
        var south = (await farm.Client.PostExpectingAsync("/api/v1/facilities", new
        {
            name = "South Shed",
            code = $"S{Guid.NewGuid():N}"[..8],
            country = "IN",
        }, HttpStatusCode.Created)).Id();

        using var outsider = await FacilityMemberAsync(farm, south);
        await outsider.SendExpectingAsync(HttpMethod.Get, linksPath, null, HttpStatusCode.NotFound);
        await outsider.PostExpectingAsync(linksPath, new { }, HttpStatusCode.NotFound);
        await outsider.PostExpectingAsync($"{linksPath}/{link.Id()}/refresh", new { }, HttpStatusCode.NotFound);
        await outsider.PostExpectingAsync($"{linksPath}/{link.Id()}/cancel", new { }, HttpStatusCode.NotFound);
        Assert.Equal("created", await IntegrationDatabase.ScalarAsync<string>(
            "select status::text from public.payment_links where id = @id", link.Id()));

        using var insider = await FacilityMemberAsync(farm, farm.RequireFacility());
        Assert.Equal(link.Id(), Assert.Single((await insider.GetExpectingOkAsync(linksPath)).EnumerateArray()).Id());
        Assert.Equal(link.Id(), (await insider.PostExpectingAsync(linksPath, new { }, HttpStatusCode.OK)).Id());
        await insider.PostExpectingAsync($"{linksPath}/{link.Id()}/refresh", new { }, HttpStatusCode.OK);
        var cancelled = await insider.PostExpectingAsync($"{linksPath}/{link.Id()}/cancel", new { }, HttpStatusCode.OK);
        Assert.Equal("cancelled", cancelled.Text("status"));
    }

    [IntegrationFact]
    public async Task PaymentLinksWorkBeforeTheFirstSignedWebhook()
    {
        var farm = await factory.CreateFarmAsync("rzp-webhook");
        await ConnectAsync(farm);
        var orderId = await CreateOrderAsync(farm);
        var linksPath = $"/api/v1/orders/{orderId}/payment-links";

        var link = await farm.Client.PostExpectingAsync(linksPath, new { provider = "razorpay" }, HttpStatusCode.Created);
        Assert.Equal("razorpay", link.Text("provider"));
        Assert.False(link.GetProperty("gatewayLive").GetBoolean());
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.integration_connections
            where organization_id = @id and provider = 'razorpay' and webhook_verified_at is not null
            """, farm.OrganizationId));
    }

    [IntegrationFact]
    public async Task ConnectingTestKeysEnablesPaymentsSandbox()
    {
        var farm = await factory.CreateFarmAsync("rzp-auto-sandbox");
        await IntegrationDatabase.ExecuteAsync(
            "update public.organizations set payments_sandbox = false where id = @id",
            ("id", farm.OrganizationId));
        await farm.Client.SendExpectingAsync(
            HttpMethod.Put, Path,
            new { keyId = FakeRazorpayClient.NewKeyId(), keySecret = FakeRazorpayClient.ValidSecret },
            HttpStatusCode.OK);
        Assert.True(await IntegrationDatabase.ScalarAsync<bool>(
            "select payments_sandbox from public.organizations where id = @id", farm.OrganizationId));
    }

    [IntegrationFact]
    public async Task EarlyWebhookRetriesUntilTheLocalLinkExists()
    {
        var farm = await factory.CreateFarmAsync("rzp-early");
        var (secret, connectionId) = await ConnectAsync(farm);
        var orderId = await CreateOrderAsync(farm);
        var linksPath = $"/api/v1/orders/{orderId}/payment-links";
        var link = await farm.Client.PostExpectingAsync(linksPath, new { }, HttpStatusCode.Created);
        var externalId = link.Text("externalId");

        // Simulate a webhook for a link id that is not local yet.
        var ghostId = "plink_ghost_" + Guid.NewGuid().ToString("N")[..8];
        var ghostPay = new RazorpayPayment("pay_ghost", 450m, "INR", "captured", "upi", 0m, null);
        var body = LinkPaidEvent(ghostId, ghostPay);
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await PostWebhookAsync(anonymous, connectionId, body, $"evt_{Guid.NewGuid():N}", secret));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.payment_webhook_events where organization_id = @id", farm.OrganizationId));

        var paid = factory.Razorpay.PayLink(externalId);
        var realBody = LinkPaidEvent(externalId, paid);
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(anonymous, connectionId, realBody, $"evt_{Guid.NewGuid():N}", secret));
        Assert.Equal("paid", await IntegrationDatabase.ScalarAsync<string>(
            "select payment_status::text from public.sales_orders where id = @id", orderId));
    }

    [IntegrationFact]
    public async Task PaymentsFromTheBrandsOtherShopsGetANormalReply()
    {
        var farm = await factory.CreateFarmAsync("rzp-foreign");
        var (secret, connectionId) = await ConnectAsync(farm);
        using var anonymous = factory.CreateClient();
        Task<HttpStatusCode> SendAsync(string json) => PostWebhookAsync(anonymous, connectionId, json, $"evt_{Guid.NewGuid():N}", secret);

        // Another shop's checkout, a payment page, and the hidden order behind one of our own payment links.
        var ours = Guid.NewGuid();
        var elsewhere = factory.Razorpay.AddOrder(500m, "shop-17");
        var behindALink = factory.Razorpay.AddOrder(500m, "o1-1-abc", ours);
        Assert.Equal(HttpStatusCode.OK, await SendAsync(CapturedEvent(elsewhere)));
        Assert.Equal(HttpStatusCode.OK, await SendAsync(CapturedEvent(behindALink)));
        Assert.Equal(HttpStatusCode.OK, await SendAsync(CapturedEvent("order_nobody_knows")));
        Assert.Equal(HttpStatusCode.OK, await SendAsync(CapturedEvent(null)));
        Assert.Equal(HttpStatusCode.OK, await SendAsync(
            WebhookEvent("order.paid", "order", new { id = elsewhere, amount = 50000, receipt = "shop-17", notes = Array.Empty<string>() })));
        Assert.Equal(HttpStatusCode.OK, await SendAsync(
            WebhookEvent("payment_link.paid", "payment_link", new { id = "plink_theirs", status = "paid", notes = new { table = "4" } })));

        // Ours, and its order isn't saved yet: Razorpay should try again, but not for ever.
        var early = factory.Razorpay.AddOrder(500m, ours.ToString("N"), ours);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await SendAsync(CapturedEvent(early)));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await SendAsync(
            WebhookEvent("order.paid", "order", new { id = early, receipt = ours.ToString("N"), notes = new { order_id = ours } })));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await SendAsync(
            WebhookEvent("payment_link.paid", "payment_link", new { id = "plink_early", status = "paid", notes = new { order_id = ours } })));
        Assert.Equal(HttpStatusCode.OK, await SendAsync(CapturedEvent(early, DateTimeOffset.UtcNow.AddHours(-2))));

        // When Razorpay can't say whose it is, it's asked again later.
        factory.Razorpay.GoAway(await IntegrationDatabase.ScalarAsync<string>(
            "select client_id from public.integration_connections where id = @id", connectionId));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await SendAsync(CapturedEvent(elsewhere)));
    }

    private static string CapturedEvent(string? razorpayOrderId, DateTimeOffset? at = null) => WebhookEvent(
        "payment.captured",
        "payment",
        new { id = "pay_" + Guid.NewGuid().ToString("N")[..14], amount = 50000, currency = "INR", status = "captured", order_id = razorpayOrderId },
        at);

    private static string WebhookEvent(string type, string name, object entity, DateTimeOffset? at = null) => JsonSerializer.Serialize(new
    {
        @event = type,
        created_at = (at ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds(),
        payload = new Dictionary<string, object> { [name] = new { entity } },
    });

    [IntegrationFact]
    public async Task PaymentLinksNeedRazorpayConnected()
    {
        var farm = await factory.CreateFarmAsync("rzp-none");
        var orderId = await CreateOrderAsync(farm);
        await farm.Client.PostExpectingAsync($"/api/v1/orders/{orderId}/payment-links", new { }, HttpStatusCode.NotFound);
    }

    private static async Task<(string Secret, Guid ConnectionId)> ConnectAsync(TestFarm farm)
    {
        await ApiFactory.EnablePaymentsSandboxAsync(farm.OrganizationId);
        var status = await farm.Client.SendExpectingAsync(
            HttpMethod.Put, Path, new { keyId = FakeRazorpayClient.NewKeyId(), keySecret = FakeRazorpayClient.ValidSecret }, HttpStatusCode.OK);
        return (status.Text("webhookSecret"), await ConnectionIdAsync(farm));
    }

    private async Task<HttpClient> FacilityMemberAsync(TestFarm farm, Guid facilityId)
    {
        var email = $"member-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
        var invite = await farm.Client.PostExpectingAsync("/api/v1/organization/members", new
        {
            email,
            areas = new Dictionary<string, string> { ["orders"] = "edit" },
            allFacilities = false,
            facilityIds = new[] { facilityId },
        }, HttpStatusCode.Created);
        var membershipId = invite.Id();

        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        using (var preTenant = factory.CreateClient(TestTokens.Issue(userId, email)))
        {
            await preTenant.PostExpectingAsync($"/api/v1/me/invitations/{membershipId}/accept", new { }, HttpStatusCode.OK);
        }

        return factory.CreateClient(TestTokens.Issue(userId, email, farm.OrganizationId, membershipId));
    }

    private static Task<Guid> ConnectionIdAsync(TestFarm farm) =>
        IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.integration_connections where organization_id = @id and provider = 'razorpay'", farm.OrganizationId);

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

    private static string LinkPaidEvent(string linkId, RazorpayPayment payment) => JsonSerializer.Serialize(new
    {
        entity = "event",
        @event = "payment_link.paid",
        payload = new
        {
            payment_link = new
            {
                entity = new { id = linkId, status = "paid", amount = RazorpayAmounts.ToMinor(payment.Amount), amount_paid = RazorpayAmounts.ToMinor(payment.Amount), currency = "INR" },
            },
            payment = new
            {
                entity = new
                {
                    id = payment.Id,
                    amount = RazorpayAmounts.ToMinor(payment.Amount),
                    currency = "INR",
                    status = "captured",
                    method = payment.Method,
                    fee = RazorpayAmounts.ToMinor(payment.Fee),
                },
            },
        },
    });

    private static async Task<HttpStatusCode> PostWebhookAsync(HttpClient client, Guid connectionId, string json, string eventId, string secret)
    {
        var body = Encoding.UTF8.GetBytes(json);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Path}/webhooks/{connectionId}") { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Add("X-Razorpay-Event-Id", eventId);
        request.Headers.Add("X-Razorpay-Signature",
            Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body)).ToLowerInvariant());
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }
}
