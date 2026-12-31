using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class WhatsAppIntegrationTests(ApiFactory factory)
{
    private const string AppSecret = "0123456789abcdef0123456789abcdef";

    [IntegrationFact]
    public async Task ConnectingStoresEncryptedCredentialsAndAnswersMetasVerification()
    {
        var farm = await factory.CreateFarmAsync("wa-connect");

        await farm.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/integrations/whatsapp", new
        {
            phoneNumberId = NewPhoneNumberId(),
            accessToken = "EAAG_wrong_token_but_long_enough",
            appSecret = AppSecret,
        }, HttpStatusCode.BadRequest);

        var status = await ConnectAsync(farm, NewPhoneNumberId());

        Assert.True(status.GetProperty("connected").GetBoolean());
        Assert.Equal("Green Leaf Farm", status.Text("verifiedName"));
        var json = status.GetRawText();
        Assert.DoesNotContain(FakeWhatsAppClient.ValidToken, json, StringComparison.Ordinal);
        Assert.DoesNotContain(AppSecret, json, StringComparison.Ordinal);
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.whatsapp_connections
            where organization_id = @id
              and (position(convert_to('EAAG_', 'UTF8') in access_token_ciphertext) > 0
                or position(convert_to('0123456789abcdef', 'UTF8') in app_secret_ciphertext) > 0)
            """, farm.OrganizationId));

        var connectionId = await ConnectionIdAsync(farm);
        Assert.EndsWith($"/api/v1/integrations/whatsapp/webhooks/{connectionId}", status.Text("webhookUrl"), StringComparison.Ordinal);
        var verifyToken = status.Text("verifyToken");

        using var anonymous = factory.CreateClient();
        using var wrong = await anonymous.GetAsync(
            $"/api/v1/integrations/whatsapp/webhooks/{connectionId}?hub.mode=subscribe&hub.verify_token=nope&hub.challenge=123");
        Assert.Equal(HttpStatusCode.Forbidden, wrong.StatusCode);

        using var right = await anonymous.GetAsync(
            $"/api/v1/integrations/whatsapp/webhooks/{connectionId}?hub.mode=subscribe&hub.verify_token={verifyToken}&hub.challenge=987654");
        Assert.Equal(HttpStatusCode.OK, right.StatusCode);
        Assert.Equal("987654", await right.Content.ReadAsStringAsync());

        var reconnected = await ConnectAsync(farm, NewPhoneNumberId());
        Assert.Equal(verifyToken, reconnected.Text("verifyToken"));

        await farm.Client.SendExpectingAsync(HttpMethod.Patch, "/api/v1/integrations/whatsapp", new { acknowledgeOrders = false }, HttpStatusCode.OK);
        Assert.False(await IntegrationDatabase.ScalarAsync<bool>(
            "select acknowledge_orders from public.whatsapp_connections where organization_id = @id", farm.OrganizationId));

        await farm.Client.SendExpectingAsync(HttpMethod.Delete, "/api/v1/integrations/whatsapp", null, HttpStatusCode.NoContent);
        var after = await farm.Client.GetExpectingOkAsync("/api/v1/integrations/whatsapp");
        Assert.False(after.GetProperty("connected").GetBoolean());
    }

    [IntegrationFact]
    public async Task SignedMessageBecomesOneRequestMatchedToCustomerAndProduct()
    {
        var farm = await factory.CreateFarmAsync("wa-inbound");
        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()), "Sunflower 100g");
        var waId = NewWaId();
        var customerId = await CreateCustomerWithPhoneAsync(farm, $"+{waId[..2]} {waId[2..7]} {waId[7..]}");
        var phoneNumberId = NewPhoneNumberId();
        await ConnectAsync(farm, phoneNumberId);
        var connectionId = await ConnectionIdAsync(farm);

        using var anonymous = factory.CreateClient();
        var payload = Webhook(phoneNumberId, waId, "wamid.in.1", "Hi! 2 sunflower 100g for tomorrow please");
        Assert.Equal(HttpStatusCode.Unauthorized, await PostWebhookAsync(anonymous, connectionId, payload, "wrong-secret"));
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(anonymous, connectionId, payload, AppSecret));
        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(anonymous, connectionId, payload, AppSecret));

        var request = Assert.Single((await farm.Client.GetExpectingOkAsync("/api/v1/integrations/whatsapp/requests")).EnumerateArray());
        Assert.Equal("needs_review", request.Text("status"));
        Assert.Equal(customerId, request.GetProperty("customerId").GetGuid());
        Assert.Equal("Asha", request.Text("profileName"));
        Assert.NotEqual(JsonValueKind.Null, request.GetProperty("requestedDate").ValueKind);
        var line = Assert.Single(request.GetProperty("lines").EnumerateArray());
        Assert.Equal(productId, line.GetProperty("productId").GetGuid());
        Assert.Equal(2m, line.GetProperty("quantity").GetDecimal());

        var acknowledgement = Assert.Single(factory.WhatsApp.SentTo(waId));
        Assert.Equal(phoneNumberId, acknowledgement.PhoneNumberId);

        Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(
            anonymous, connectionId, Webhook(phoneNumberId, waId, "wamid.in.2", "and 1 more sunflower 100g"), AppSecret));
        request = Assert.Single((await farm.Client.GetExpectingOkAsync("/api/v1/integrations/whatsapp/requests")).EnumerateArray());
        Assert.Equal(3m, Assert.Single(request.GetProperty("lines").EnumerateArray()).GetProperty("quantity").GetDecimal());
        Assert.Single(factory.WhatsApp.SentTo(waId));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.sales_orders where organization_id = @id", farm.OrganizationId));
    }

    [IntegrationFact]
    public async Task ConfirmingLinksTheOrderRemembersWordingAndRepliesOnce()
    {
        var farm = await factory.CreateFarmAsync("wa-confirm");
        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()), "Pea 100g");
        var customerId = await farm.CreateCustomerAsync();
        var phoneNumberId = NewPhoneNumberId();
        await ConnectAsync(farm, phoneNumberId);
        var connectionId = await ConnectionIdAsync(farm);
        var waId = NewWaId();

        using var anonymous = factory.CreateClient();
        await PostWebhookAsync(anonymous, connectionId, Webhook(phoneNumberId, waId, "wamid.c.1", "4 green mix"), AppSecret);
        var request = Assert.Single((await farm.Client.GetExpectingOkAsync("/api/v1/integrations/whatsapp/requests")).EnumerateArray());
        var line = Assert.Single(request.GetProperty("lines").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, line.GetProperty("productId").ValueKind);
        Assert.Equal("green mix", line.Text("phrase"));

        var order = await farm.Client.PostExpectingAsync("/api/v1/orders", new
        {
            customerId,
            status = "confirmed",
            lines = new[] { new { productId, quantityOrdered = 4m } },
        }, HttpStatusCode.Created);
        var orderId = order.Id();

        var confirmUrl = $"/api/v1/integrations/whatsapp/requests/{request.Id()}/confirm";
        var confirm = new { salesOrderId = orderId, mappings = new[] { new { phrase = "Green  Mix", productId } } };
        var confirmed = await farm.Client.PostExpectingAsync(confirmUrl, confirm, HttpStatusCode.OK);
        Assert.True(confirmed.GetProperty("replySent").GetBoolean());
        var reply = factory.WhatsApp.SentTo(waId)[^1];
        Assert.Contains(order.Text("orderNumber").ToUpperInvariant(), reply.Body, StringComparison.Ordinal);
        Assert.Contains("4 × ", reply.Body, StringComparison.Ordinal);

        var again = await farm.Client.PostExpectingAsync(confirmUrl, confirm, HttpStatusCode.OK);
        Assert.False(again.GetProperty("replySent").GetBoolean());
        Assert.Equal(2, factory.WhatsApp.SentTo(waId).Count);

        var done = Assert.Single((await farm.Client.GetExpectingOkAsync("/api/v1/integrations/whatsapp/requests?status=confirmed")).EnumerateArray());
        Assert.Equal(orderId, done.GetProperty("salesOrderId").GetGuid());
        Assert.Equal(customerId, done.GetProperty("customerId").GetGuid());

        var otherWaId = NewWaId();
        await PostWebhookAsync(anonymous, connectionId, Webhook(phoneNumberId, otherWaId, "wamid.c.2", "2 green mix"), AppSecret);
        var next = Assert.Single((await farm.Client.GetExpectingOkAsync("/api/v1/integrations/whatsapp/requests")).EnumerateArray());
        Assert.Equal(productId, Assert.Single(next.GetProperty("lines").EnumerateArray()).GetProperty("productId").GetGuid());

        var skipUrl = $"/api/v1/integrations/whatsapp/requests/{next.Id()}/skip";
        await farm.Client.SendExpectingAsync(HttpMethod.Post, skipUrl, null, HttpStatusCode.NoContent);
        await farm.Client.SendExpectingAsync(HttpMethod.Post, skipUrl, null, HttpStatusCode.NotFound);
        await farm.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/integrations/whatsapp/requests/{next.Id()}/confirm",
            new { salesOrderId = orderId }, HttpStatusCode.Conflict);
    }

    [IntegrationFact]
    public async Task ReplyOutsideTheTwentyFourHourWindowIsReportedNotFatal()
    {
        var farm = await factory.CreateFarmAsync("wa-window");
        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()), "Radish 100g");
        var customerId = await farm.CreateCustomerAsync();
        var phoneNumberId = NewPhoneNumberId();
        await ConnectAsync(farm, phoneNumberId, acknowledge: false);
        var connectionId = await ConnectionIdAsync(farm);
        var waId = NewWaId();

        using var anonymous = factory.CreateClient();
        await PostWebhookAsync(anonymous, connectionId, Webhook(phoneNumberId, waId, "wamid.w.1", "1 radish"), AppSecret);
        Assert.Empty(factory.WhatsApp.SentTo(waId));
        var request = Assert.Single((await farm.Client.GetExpectingOkAsync("/api/v1/integrations/whatsapp/requests")).EnumerateArray());

        var order = await farm.Client.PostExpectingAsync("/api/v1/orders", new
        {
            customerId,
            lines = new[] { new { productId, quantityOrdered = 1m } },
        }, HttpStatusCode.Created);

        factory.WhatsApp.OutsideWindow[waId] = true;
        var confirmed = await farm.Client.PostExpectingAsync(
            $"/api/v1/integrations/whatsapp/requests/{request.Id()}/confirm", new { salesOrderId = order.Id() }, HttpStatusCode.OK);

        Assert.Equal("confirmed", confirmed.Text("status"));
        Assert.False(confirmed.GetProperty("replySent").GetBoolean());
        Assert.Contains("24 hours", confirmed.Text("replyError"), StringComparison.Ordinal);

        // Staff typed it in, but it came from WhatsApp. The older pages still call that the farm's own.
        var saved = await farm.Client.GetExpectingOkAsync($"/api/v1/orders/{order.Id()}");
        Assert.Equal(("whatsapp", "farm"), (saved.Text("source"), saved.Text("channel")));
    }

    private static string NewPhoneNumberId() => Random.Shared.NextInt64(100_000_000_000_000, 999_999_999_999_999).ToString();

    [IntegrationFact]
    public async Task StopAndStartTurnOffersOffAndOnForTheirNumber()
    {
        var farm = await factory.CreateFarmAsync("wa-stop");
        var waId = NewWaId();
        var customerId = await CreateCustomerWithPhoneAsync(farm, $"{waId[2..7]} {waId[7..]}");
        var phoneNumberId = NewPhoneNumberId();
        await ConnectAsync(farm, phoneNumberId);
        var connectionId = await ConnectionIdAsync(farm);

        using var anonymous = factory.CreateClient();
        foreach (var (text, how) in new[] { (" stop ", "stop"), ("START", "whatsapp") })
        {
            Assert.Equal(HttpStatusCode.OK, await PostWebhookAsync(
                anonymous, connectionId, Webhook(phoneNumberId, waId, $"wamid.{how}.1", text), AppSecret));
            var offers = (await farm.Client.GetExpectingOkAsync($"/api/v1/customers/{customerId}/page")).GetProperty("offers");
            Assert.Equal((how != "stop", how), (offers.GetProperty("agreed").GetBoolean(), offers.Text("how")));
        }

        // Neither is an order.
        Assert.Empty((await farm.Client.GetExpectingOkAsync("/api/v1/integrations/whatsapp/requests")).EnumerateArray());
    }

    private static string NewWaId() => "91" + Random.Shared.NextInt64(6_000_000_000, 9_999_999_999);

    private static Task<JsonElement> ConnectAsync(TestFarm farm, string phoneNumberId, bool acknowledge = true) =>
        farm.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/integrations/whatsapp", new
        {
            phoneNumberId,
            accessToken = FakeWhatsAppClient.ValidToken,
            appSecret = AppSecret,
            acknowledgeOrders = acknowledge,
        }, HttpStatusCode.OK);

    private static Task<Guid> ConnectionIdAsync(TestFarm farm) =>
        IntegrationDatabase.ScalarAsync<Guid>("select id from public.whatsapp_connections where organization_id = @id", farm.OrganizationId);

    private static async Task<Guid> CreateCustomerWithPhoneAsync(TestFarm farm, string phone)
    {
        var customer = await farm.Client.PostExpectingAsync("/api/v1/customers", new
        {
            name = "Asha Rao",
            customerType = "direct_consumer",
            phone,
            currency = "INR",
            deliveryCountry = "IN",
            deliveryAddressLine1 = "12 MG Road",
            deliveryCity = "Bengaluru",
            deliveryPostalCode = "560001",
        }, HttpStatusCode.Created);
        return customer.Id();
    }

    private static string Webhook(string phoneNumberId, string waId, string wamid, string text) =>
        JsonSerializer.Serialize(new
        {
            @object = "whatsapp_business_account",
            entry = new[]
            {
                new
                {
                    id = "1",
                    changes = new[]
                    {
                        new
                        {
                            field = "messages",
                            value = new
                            {
                                messaging_product = "whatsapp",
                                metadata = new { display_phone_number = "919800000000", phone_number_id = phoneNumberId },
                                contacts = new[] { new { profile = new { name = "Asha" }, wa_id = waId } },
                                messages = new[]
                                {
                                    new { from = waId, id = wamid, timestamp = "1759400000", type = "text", text = new { body = text } },
                                },
                            },
                        },
                    },
                },
            },
        });

    private static async Task<HttpStatusCode> PostWebhookAsync(HttpClient client, Guid connectionId, string payload, string secret)
    {
        var body = Encoding.UTF8.GetBytes(payload);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/integrations/whatsapp/webhooks/{connectionId}")
        {
            Content = new ByteArrayContent(body),
        };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Add(
            "X-Hub-Signature-256",
            "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body)).ToLowerInvariant());
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }
}
