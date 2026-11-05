using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class BuyerOrderIntegrationTests(ApiFactory factory)
{
    private const string Orders = "/api/v1/buyer/orders";

    [IntegrationFact]
    public async Task OrdersArePricedForTheOutletCheckedAgainstItsAreaAndConfirmedByTheFarm()
    {
        var shop = await ShopAsync("order-place");
        using var buyer = shop.Buyer;

        var catalog = await buyer.GetExpectingOkAsync($"/api/v1/buyer/farms/{shop.Farm.OrganizationId}/catalog?locationId={shop.LocationId}");
        var product = Assert.Single(catalog.GetProperty("products").EnumerateArray());
        Assert.Equal(150m, product.GetProperty("price").GetDecimal());
        Assert.Equal("100 g", product.Text("unit"));
        Assert.Equal("West Hyderabad", catalog.GetProperty("terms").Text("areaName"));
        Assert.Equal("on_delivery", catalog.GetProperty("payment").Text("mode"));
        Assert.False(catalog.GetProperty("payment").GetProperty("onlinePayment").GetBoolean());
        Assert.NotEmpty(catalog.GetProperty("deliveryDates").EnumerateArray());

        var other = await factory.CreateFarmAsync("order-other");
        await buyer.SendExpectingAsync(HttpMethod.Get, $"/api/v1/buyer/farms/{other.OrganizationId}/catalog?locationId={shop.LocationId}", null, HttpStatusCode.NotFound);

        var body = OrderBody(shop, quantity: 4);
        await buyer.PostExpectingAsync(Orders, body, HttpStatusCode.BadRequest);
        await PlaceAsync(buyer, OrderBody(shop, quantity: 2), Guid.NewGuid(), HttpStatusCode.Conflict);
        await PlaceAsync(buyer, OrderBody(shop, quantity: 4, deliveryDate: DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1)), Guid.NewGuid(), HttpStatusCode.Conflict);

        var key = Guid.NewGuid();
        var placed = await PlaceAsync(buyer, body, key, HttpStatusCode.Created);
        Assert.Matches("^T[0-9]{6}-[A-Z0-9]{3}$", placed.Text("number"));
        Assert.Equal("draft", placed.Text("status"));
        Assert.Equal(600m, placed.GetProperty("subtotal").GetDecimal());
        Assert.Equal(50m, placed.GetProperty("deliveryFee").GetDecimal());
        Assert.Equal(650m, placed.GetProperty("total").GetDecimal());
        Assert.True(placed.GetProperty("canCancel").GetBoolean());
        Assert.False(placed.GetProperty("payOnline").GetBoolean());

        var replayed = await PlaceAsync(buyer, body, key, HttpStatusCode.OK);
        Assert.Equal(placed.Id(), replayed.Id());
        await PlaceAsync(buyer, OrderBody(shop, quantity: 5), key, HttpStatusCode.UnprocessableEntity);
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.sales_orders where organization_id = @id", shop.Farm.OrganizationId));

        var free = await PlaceAsync(buyer, OrderBody(shop, quantity: 7), Guid.NewGuid(), HttpStatusCode.Created);
        Assert.Equal(0m, free.GetProperty("deliveryFee").GetDecimal());

        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.system_alerts
            where alert_type = 'buyer_order' and entity_id = @id and not is_dismissed
            """, placed.Id()));
        var farmView = await shop.Farm.Client.GetExpectingOkAsync($"/api/v1/orders/{placed.Id()}");
        Assert.Equal("draft", farmView.Text("status"));
        Assert.Equal(650m, farmView.GetProperty("totalAmount").GetDecimal());

        await shop.Farm.Client.PostExpectingAsync($"/api/v1/orders/{placed.Id()}/status", new { status = "confirmed" }, HttpStatusCode.OK);
        var confirmed = await buyer.GetExpectingOkAsync($"{Orders}/{placed.Id()}");
        Assert.Equal("confirmed", confirmed.Text("status"));
        Assert.False(confirmed.GetProperty("canCancel").GetBoolean());
        await buyer.PostExpectingAsync($"{Orders}/{placed.Id()}/cancel", new { }, HttpStatusCode.Conflict);

        Assert.Equal(2, (await buyer.GetExpectingOkAsync(Orders)).GetArrayLength());
        Assert.Equal(2, (await buyer.GetExpectingOkAsync($"{Orders}?status=open")).GetArrayLength());
        Assert.Equal(0, (await buyer.GetExpectingOkAsync($"{Orders}?status=past")).GetArrayLength());
    }

    [IntegrationFact]
    public async Task TheDeliveryFeeIsAnOrderLineTheFarmBillsButNeverPacks()
    {
        var shop = await ShopAsync("order-fee-line");
        using var buyer = shop.Buyer;

        var placed = await PlaceAsync(buyer, OrderBody(shop, quantity: 4), Guid.NewGuid(), HttpStatusCode.Created);
        var bought = Assert.Single(placed.GetProperty("lines").EnumerateArray());
        Assert.Equal(shop.ProductId, bought.GetProperty("productId").GetGuid());
        Assert.Equal(600m, placed.GetProperty("subtotal").GetDecimal());
        Assert.Equal(50m, placed.GetProperty("deliveryFee").GetDecimal());
        Assert.Equal(650m, placed.GetProperty("total").GetDecimal());

        Assert.Equal("no product|Delivery fee|2|1|1|50", await IntegrationDatabase.ScalarAsync<string>(
            """
            select concat_ws('|', case when product_id is null then 'no product' end, product_name, line_number,
                             quantity_ordered, quantity_allocated, trim_scale(line_total))
            from public.sales_order_lines where sales_order_id = @id and line_kind = 'delivery_fee'
            """, placed.Id()));
        var feeLineId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.sales_order_lines where sales_order_id = @id and line_kind = 'delivery_fee'", placed.Id());

        async Task<JsonElement> FarmViewAsync()
        {
            var view = await shop.Farm.Client.GetExpectingOkAsync($"/api/v1/orders/{placed.Id()}");
            var product = Assert.Single(view.GetProperty("lines").EnumerateArray());
            Assert.Equal(shop.ProductId, product.GetProperty("productId").GetGuid());
            Assert.Equal(600m, product.GetProperty("lineTotal").GetDecimal());
            Assert.Equal(50m, view.GetProperty("deliveryFee").GetDecimal());
            Assert.Equal(650m, view.GetProperty("subtotalAmount").GetDecimal());
            Assert.Equal(650m, view.GetProperty("totalAmount").GetDecimal());
            return product;
        }

        var productLine = await FarmViewAsync();
        var listed = (await shop.Farm.Client.GetExpectingOkAsync("/api/v1/orders")).EnumerateArray().Single(o => o.Id() == placed.Id());
        Assert.Equal(1, listed.GetProperty("lineCount").GetInt32());
        Assert.Equal(50m, listed.GetProperty("deliveryFee").GetDecimal());

        var free = await PlaceAsync(buyer, OrderBody(shop, quantity: 7), Guid.NewGuid(), HttpStatusCode.Created);
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.sales_order_lines where sales_order_id = @id and line_kind = 'delivery_fee'", free.Id()));
        var freeView = await shop.Farm.Client.GetExpectingOkAsync($"/api/v1/orders/{free.Id()}");
        Assert.Equal(0m, freeView.GetProperty("deliveryFee").GetDecimal());
        Assert.Single(freeView.GetProperty("lines").EnumerateArray());

        var edited = await shop.Farm.Client.SendExpectingAsync(
            HttpMethod.Patch, $"/api/v1/orders/{placed.Id()}", new { internalNotes = "Leave at the back door" }, HttpStatusCode.OK);
        Assert.Equal(50m, edited.GetProperty("deliveryFee").GetDecimal());
        Assert.Equal(feeLineId, await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.sales_order_lines where sales_order_id = @id and line_kind = 'delivery_fee'", placed.Id()));
        await FarmViewAsync();

        var confirmed = await shop.Farm.Client.PostExpectingAsync($"/api/v1/orders/{placed.Id()}/status", new { status = "confirmed" }, HttpStatusCode.OK);
        Assert.Equal(50m, confirmed.GetProperty("deliveryFee").GetDecimal());
        await shop.Farm.Client.PostExpectingAsync($"/api/v1/orders/{placed.Id()}/status", new { status = "in_preparation" }, HttpStatusCode.OK);
        var lot = await CreateLotAsync(shop.Farm, shop.ProductId, units: 10);
        await shop.Farm.Client.PostExpectingAsync(
            "/api/v1/harvest/allocate", new { salesOrderLineId = feeLineId, quantity = 1, packagedStockId = lot }, HttpStatusCode.BadRequest);
        await shop.Farm.Client.PostExpectingAsync(
            "/api/v1/harvest/allocate", new { salesOrderLineId = productLine.Id(), quantity = 4, packagedStockId = lot }, HttpStatusCode.Created);
        Assert.Equal("allocated", (await shop.Farm.Client.GetExpectingOkAsync($"/api/v1/orders/{placed.Id()}")).Text("fulfillmentStatus"));

        await shop.Farm.Client.PostExpectingAsync($"/api/v1/orders/{placed.Id()}/status", new { status = "packed" }, HttpStatusCode.OK);
        await shop.Farm.Client.PostExpectingAsync($"/api/v1/orders/{placed.Id()}/status", new { status = "delivered" }, HttpStatusCode.OK);
        var delivered = await buyer.GetExpectingOkAsync($"{Orders}/{placed.Id()}");
        Assert.Equal(4, Assert.Single(delivered.GetProperty("lines").EnumerateArray()).GetProperty("delivered").GetInt32());

        var economics = await shop.Farm.Client.GetExpectingOkAsync("/api/v1/reports/economics");
        Assert.Equal(650m, economics.GetProperty("kpis").GetProperty("revenueByCurrency").GetProperty("INR").GetDecimal());
    }

    [IntegrationFact]
    public async Task BuyersSeeWhenTheFarmMovedTheOrderToEachStage()
    {
        var shop = await ShopAsync("order-progress");
        using var buyer = shop.Buyer;

        var placed = await PlaceAsync(buyer, OrderBody(shop, quantity: 4), Guid.NewGuid(), HttpStatusCode.Created);
        Assert.Equal(0, placed.GetProperty("progress").GetArrayLength());

        foreach (var status in new[] { "confirmed", "in_preparation" })
        {
            await shop.Farm.Client.PostExpectingAsync($"/api/v1/orders/{placed.Id()}/status", new { status }, HttpStatusCode.OK);
        }

        await IntegrationDatabase.ExecuteAsync("update public.sales_orders set status = 'packed' where id = @id", ("id", placed.Id()));

        var packed = await buyer.GetExpectingOkAsync($"{Orders}/{placed.Id()}");
        var stages = packed.GetProperty("progress").EnumerateArray().ToList();
        Assert.Equal(["confirmed", "in_preparation", "packed"], stages.Select(s => s.Text("status")));
        var times = stages.Select(s => s.GetProperty("at").GetDateTimeOffset()).ToList();
        Assert.Equal(times.Order(), times);
        Assert.All(times, t => Assert.True(t >= placed.GetProperty("placedAt").GetDateTimeOffset()));

        await IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set status = 'in_preparation' where id = @id", ("id", placed.Id()));
        var back = await buyer.GetExpectingOkAsync($"{Orders}/{placed.Id()}");
        Assert.Equal(["confirmed", "in_preparation"], back.GetProperty("progress").EnumerateArray().Select(s => s.Text("status")));
    }

    [IntegrationFact]
    public async Task BuyersCancelUntilTheFarmConfirmsAndSeeWhenTheFarmDeclines()
    {
        var shop = await ShopAsync("order-cancel");
        using var buyer = shop.Buyer;

        var first = await PlaceAsync(buyer, OrderBody(shop, quantity: 4), Guid.NewGuid(), HttpStatusCode.Created);
        var cancelled = await buyer.PostExpectingAsync($"{Orders}/{first.Id()}/cancel", new { }, HttpStatusCode.OK);
        Assert.Equal("cancelled", cancelled.Text("status"));
        Assert.Equal("buyer", cancelled.Text("cancelledBy"));
        await buyer.PostExpectingAsync($"{Orders}/{first.Id()}/cancel", new { }, HttpStatusCode.Conflict);
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.system_alerts
            where alert_type = 'buyer_order' and entity_id = @id and not is_dismissed
            """, first.Id()));

        var second = await PlaceAsync(buyer, OrderBody(shop, quantity: 4), Guid.NewGuid(), HttpStatusCode.Created);
        await shop.Farm.Client.PostExpectingAsync($"/api/v1/orders/{second.Id()}/cancel", new { reason = "Out of sunflower this week." }, HttpStatusCode.OK);
        var declined = await buyer.GetExpectingOkAsync($"{Orders}/{second.Id()}");
        Assert.Equal("cancelled", declined.Text("status"));
        Assert.Equal("farm", declined.Text("cancelledBy"));

        var (stranger, _) = await CreateBuyerAsync("order-stranger");
        using var _stranger = stranger;
        await stranger.SendExpectingAsync(HttpMethod.Get, $"{Orders}/{second.Id()}", null, HttpStatusCode.NotFound);
        await stranger.PostExpectingAsync($"{Orders}/{second.Id()}/cancel", new { }, HttpStatusCode.NotFound);
    }

    [IntegrationFact]
    public async Task PrepayOutletsPayInTheAppAndTheSignedPaymentMarksTheOrderPaid()
    {
        var shop = await ShopAsync("order-pay");
        using var buyer = shop.Buyer;
        var unpaid = await PlaceAsync(buyer, OrderBody(shop, quantity: 4), Guid.NewGuid(), HttpStatusCode.Created);
        await buyer.PostExpectingAsync($"{Orders}/{unpaid.Id()}/payment", new { }, HttpStatusCode.Conflict);

        await shop.Farm.Client.SendExpectingAsync(
            HttpMethod.Patch, $"/api/v1/customers/{shop.CustomerId}/locations/{shop.CustomerLocationId}", new { paymentTerms = "prepaid" }, HttpStatusCode.OK);
        var connected = await shop.Farm.Client.SendExpectingAsync(
            HttpMethod.Put, "/api/v1/integrations/razorpay", new { keyId = FakeRazorpayClient.NewKeyId(), keySecret = FakeRazorpayClient.ValidSecret }, HttpStatusCode.OK);
        var waiting = (await buyer.GetExpectingOkAsync($"/api/v1/buyer/farms/{shop.Farm.OrganizationId}/catalog?locationId={shop.LocationId}")).GetProperty("payment");
        Assert.False(waiting.GetProperty("onlinePayment").GetBoolean());
        var held = await PlaceAsync(buyer, OrderBody(shop, quantity: 4), Guid.NewGuid(), HttpStatusCode.Created);
        await buyer.PostExpectingAsync($"{Orders}/{held.Id()}/payment", new { provider = "razorpay" }, HttpStatusCode.Conflict);

        await RazorpayWebhook.ProveAsync(factory, shop.Farm.OrganizationId, connected);
        var payment = (await buyer.GetExpectingOkAsync($"/api/v1/buyer/farms/{shop.Farm.OrganizationId}/catalog?locationId={shop.LocationId}")).GetProperty("payment");
        Assert.Equal("prepay", payment.Text("mode"));
        Assert.True(payment.GetProperty("onlinePayment").GetBoolean());

        var order = await PlaceAsync(buyer, OrderBody(shop, quantity: 4), Guid.NewGuid(), HttpStatusCode.Created);
        Assert.Equal("prepay", order.Text("paymentMode"));
        Assert.True(order.GetProperty("payOnline").GetBoolean());

        var checkout = await buyer.PostExpectingAsync($"{Orders}/{order.Id()}/payment", new { }, HttpStatusCode.OK);
        var razorpayOrderId = checkout.Text("razorpayOrderId");
        Assert.Equal(65000L, checkout.GetProperty("amountMinor").GetInt64());
        Assert.Equal("INR", checkout.Text("currency"));
        Assert.StartsWith("rzp_test_", checkout.Text("keyId"), StringComparison.Ordinal);
        var again = await buyer.PostExpectingAsync($"{Orders}/{order.Id()}/payment", new { }, HttpStatusCode.OK);
        Assert.Equal(razorpayOrderId, again.Text("razorpayOrderId"));

        var paid = factory.Razorpay.PayOrder(razorpayOrderId, method: "upi");
        await buyer.PostExpectingAsync($"{Orders}/{order.Id()}/payment/verify", new
        {
            razorpayOrderId,
            razorpayPaymentId = paid.Id,
            razorpaySignature = Sign(razorpayOrderId, paid.Id, "not-the-secret"),
        }, HttpStatusCode.BadRequest);
        var verify = new
        {
            razorpayOrderId,
            razorpayPaymentId = paid.Id,
            razorpaySignature = Sign(razorpayOrderId, paid.Id, FakeRazorpayClient.ValidSecret),
        };
        var settled = await buyer.PostExpectingAsync($"{Orders}/{order.Id()}/payment/verify", verify, HttpStatusCode.OK);
        Assert.Equal("paid", settled.Text("paymentStatus"));
        Assert.Equal(650m, settled.GetProperty("amountPaid").GetDecimal());
        Assert.False(settled.GetProperty("payOnline").GetBoolean());
        await buyer.PostExpectingAsync($"{Orders}/{order.Id()}/payment/verify", verify, HttpStatusCode.OK);
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.payments
            where organization_id = @id and gateway_provider = 'razorpay' and amount = 650 and status = 'succeeded'
            """, shop.Farm.OrganizationId));

        await buyer.PostExpectingAsync($"{Orders}/{order.Id()}/payment", new { }, HttpStatusCode.Conflict);
        await buyer.PostExpectingAsync($"{Orders}/{order.Id()}/cancel", new { }, HttpStatusCode.Conflict);
    }

    [IntegrationFact]
    public async Task TwoPayTapsAtOnceShareOneRazorpayOrder()
    {
        var shop = await ShopAsync("order-pay-race");
        using var buyer = shop.Buyer;
        await shop.Farm.Client.SendExpectingAsync(
            HttpMethod.Patch, $"/api/v1/customers/{shop.CustomerId}/locations/{shop.CustomerLocationId}", new { paymentTerms = "prepaid" }, HttpStatusCode.OK);
        var keyId = FakeRazorpayClient.NewKeyId();
        var connected = await shop.Farm.Client.SendExpectingAsync(
            HttpMethod.Put, "/api/v1/integrations/razorpay", new { keyId, keySecret = FakeRazorpayClient.ValidSecret }, HttpStatusCode.OK);
        await RazorpayWebhook.ProveAsync(factory, shop.Farm.OrganizationId, connected);
        factory.Razorpay.SlowOrders(keyId, TimeSpan.FromMilliseconds(500));
        var order = await PlaceAsync(buyer, OrderBody(shop, quantity: 4), Guid.NewGuid(), HttpStatusCode.Created);

        var taps = await Task.WhenAll(
            buyer.PostExpectingAsync($"{Orders}/{order.Id()}/payment", new { }, HttpStatusCode.OK),
            buyer.PostExpectingAsync($"{Orders}/{order.Id()}/payment", new { }, HttpStatusCode.OK));

        Assert.Equal(taps[0].Text("razorpayOrderId"), taps[1].Text("razorpayOrderId"));
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.payment_links where sales_order_id = @id", order.Id()));
    }

    [IntegrationFact]
    public async Task BuyersPickStripeWhenTheFarmTakesBothAndTheSessionMarksTheOrderPaid()
    {
        var shop = await ShopAsync("order-stripe");
        using var buyer = shop.Buyer;
        var connected = await shop.Farm.Client.SendExpectingAsync(
            HttpMethod.Put, "/api/v1/integrations/razorpay", new { keyId = FakeRazorpayClient.NewKeyId(), keySecret = FakeRazorpayClient.ValidSecret }, HttpStatusCode.OK);
        await RazorpayWebhook.ProveAsync(factory, shop.Farm.OrganizationId, connected);
        await shop.Farm.Client.SendExpectingAsync(
            HttpMethod.Put, "/api/v1/integrations/stripe", new { secretKey = FakeStripeClient.NewSecretKey() }, HttpStatusCode.OK);
        var payment = (await buyer.GetExpectingOkAsync($"/api/v1/buyer/farms/{shop.Farm.OrganizationId}/catalog?locationId={shop.LocationId}")).GetProperty("payment");
        Assert.Equal(new[] { "razorpay", "stripe" }, payment.GetProperty("paymentProviders").EnumerateArray().Select(p => p.GetString()!).ToArray());

        var order = await PlaceAsync(buyer, OrderBody(shop, quantity: 4), Guid.NewGuid(), HttpStatusCode.Created);
        Assert.Equal(2, order.GetProperty("paymentProviders").GetArrayLength());

        await buyer.PostExpectingAsync($"{Orders}/{order.Id()}/payment", new { provider = "paypal" }, HttpStatusCode.BadRequest);
        var checkout = await buyer.PostExpectingAsync($"{Orders}/{order.Id()}/payment", new { provider = "stripe" }, HttpStatusCode.OK);
        Assert.Equal("stripe", checkout.Text("provider"));
        var sessionId = checkout.Text("sessionId");
        Assert.Equal($"https://checkout.stripe.com/c/pay/{sessionId}", checkout.Text("checkoutUrl"));
        Assert.Equal(65000L, checkout.GetProperty("amountMinor").GetInt64());
        var request = factory.Stripe.Request(sessionId);
        Assert.Equal("https://api.integration.test/api/v1/integrations/stripe/return?result=paid&app=tatsoi", request.SuccessUrl);
        var again = await buyer.PostExpectingAsync($"{Orders}/{order.Id()}/payment", new { provider = "stripe" }, HttpStatusCode.OK);
        Assert.Equal(sessionId, again.Text("sessionId"));

        var open = await buyer.PostExpectingAsync($"{Orders}/{order.Id()}/payment/verify", new { provider = "stripe", sessionId }, HttpStatusCode.OK);
        Assert.Equal("pending", open.Text("paymentStatus"));

        factory.Stripe.Pay(sessionId);
        var settled = await buyer.PostExpectingAsync($"{Orders}/{order.Id()}/payment/verify", new { provider = "stripe", sessionId }, HttpStatusCode.OK);
        Assert.Equal("paid", settled.Text("paymentStatus"));
        Assert.Equal(650m, settled.GetProperty("amountPaid").GetDecimal());
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.payments
            where organization_id = @id and gateway_provider = 'stripe' and payment_method = 'credit_card'
              and amount = 650 and payment_number like 'stripe-pi_%'
            """, shop.Farm.OrganizationId));

        using var anonymous = factory.CreateClient();
        using var page = await anonymous.GetAsync("/api/v1/integrations/stripe/return?result=paid&app=tatsoi");
        Assert.Contains("tatsoi://payment?result=paid", await page.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [IntegrationFact]
    public async Task CreditOutletsStopAtTheirLimitCountingOrdersTheFarmHasNotConfirmed()
    {
        var shop = await ShopAsync("order-credit");
        using var buyer = shop.Buyer;
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>("""
            with updated as (
                update public.customers set payment_terms = 'net', payment_terms_days = 15, credit_limit = 1000 where id = @id
                returning 1)
            select count(*) from updated
            """, shop.CustomerId));

        var catalog = await buyer.GetExpectingOkAsync($"/api/v1/buyer/farms/{shop.Farm.OrganizationId}/catalog?locationId={shop.LocationId}");
        var payment = catalog.GetProperty("payment");
        Assert.Equal("credit", payment.Text("mode"));
        Assert.Equal(15, payment.GetProperty("netDays").GetInt32());
        Assert.Equal(1000m, payment.GetProperty("available").GetDecimal());

        var first = await PlaceAsync(buyer, OrderBody(shop, quantity: 4), Guid.NewGuid(), HttpStatusCode.Created);
        Assert.Equal(15, first.GetProperty("netDays").GetInt32());
        await PlaceAsync(buyer, OrderBody(shop, quantity: 4), Guid.NewGuid(), HttpStatusCode.Conflict);

        await buyer.PostExpectingAsync($"{Orders}/{first.Id()}/cancel", new { }, HttpStatusCode.OK);
        await PlaceAsync(buyer, OrderBody(shop, quantity: 4), Guid.NewGuid(), HttpStatusCode.Created);
    }

    [IntegrationFact]
    public async Task ConcurrentOrdersCannotTogetherExceedTheCreditLimit()
    {
        var shop = await ShopAsync("order-credit-race");
        using var buyer = shop.Buyer;
        await IntegrationDatabase.ExecuteAsync(
            "update public.customers set payment_terms = 'net', payment_terms_days = 15, credit_limit = 1000 where id = @id",
            ("id", shop.CustomerId));

        async Task<HttpStatusCode> PlaceRaw()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Orders) { Content = JsonContent.Create(OrderBody(shop, quantity: 4)) };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            using var response = await buyer.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(
                response.StatusCode == HttpStatusCode.Created || text.Contains("Over the credit limit", StringComparison.Ordinal),
                $"Unexpected {response.StatusCode}: {text}");
            return response.StatusCode;
        }

        var results = await Task.WhenAll(PlaceRaw(), PlaceRaw());

        Assert.Equal(1, results.Count(s => s == HttpStatusCode.Created));
        Assert.Equal(1, results.Count(s => s == HttpStatusCode.Conflict));
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.sales_orders where customer_id = @id and status <> 'cancelled'", shop.CustomerId));
    }

    [IntegrationFact]
    public async Task SameKeyRetryNearTheCreditLimitIsReplayedNotRejected()
    {
        var shop = await ShopAsync("order-credit-retry");
        using var buyer = shop.Buyer;
        await IntegrationDatabase.ExecuteAsync(
            "update public.customers set payment_terms = 'net', payment_terms_days = 15, credit_limit = 1000 where id = @id",
            ("id", shop.CustomerId));
        var body = OrderBody(shop, quantity: 4);

        async Task<(HttpStatusCode Status, Guid? Id, string Text)> PlaceRaw(Guid key)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Orders) { Content = JsonContent.Create(body) };
            request.Headers.Add("Idempotency-Key", key.ToString());
            using var response = await buyer.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Guid? id = response.IsSuccessStatusCode ? JsonDocument.Parse(text).RootElement.GetProperty("id").GetGuid() : null;
            return (response.StatusCode, id, text);
        }

        for (var round = 0; round < 3; round++)
        {
            var key = Guid.NewGuid();
            var results = await Task.WhenAll(PlaceRaw(key), PlaceRaw(key));

            Assert.True(
                results.Count(r => r.Status == HttpStatusCode.Created) == 1 && results.Count(r => r.Status == HttpStatusCode.OK) == 1,
                $"Round {round}: {string.Join(" | ", results.Select(r => $"{r.Status}: {r.Text}"))}");
            Assert.Equal(results[0].Id, results[1].Id);
            Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
                "select count(*) from public.sales_orders where customer_id = @id and status <> 'cancelled'", shop.CustomerId));

            await buyer.PostExpectingAsync($"{Orders}/{results[0].Id}/cancel", new { }, HttpStatusCode.OK);
        }
    }

    private sealed record Shop(TestFarm Farm, HttpClient Buyer, Guid LocationId, Guid ProductId, Guid CustomerId, Guid CustomerLocationId);

    /// <summary>
    /// A farm delivering every day to West Hyderabad (minimum ₹500, ₹50 delivery under ₹1,000)
    /// and a buyer whose Banjara Hills outlet it has approved.
    /// </summary>
    private async Task<Shop> ShopAsync(string label)
    {
        var farm = await factory.CreateFarmAsync(label);
        await farm.Client.PostExpectingAsync("/api/v1/delivery-zones", new
        {
            name = "West Hyderabad",
            deliveryDays = new[] { 0, 1, 2, 3, 4, 5, 6 },
            cutoffDaysBefore = 1,
            cutoffTime = "23:59",
            minimumOrderAmount = 500m,
            deliveryFee = 50m,
            freeDeliveryAbove = 1000m,
            postalCodes = new[] { "500034" },
        }, HttpStatusCode.Created);
        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()), unitPrice: 150m);

        var code = (await farm.Client.GetExpectingOkAsync("/api/v1/buyer-connect")).Text("code");
        var (buyer, _) = await CreateBuyerAsync(label);
        var business = await buyer.PostExpectingAsync("/api/v1/buyer/business", new
        {
            name = $"Third Wave {label}",
            businessType = "Café",
            yourName = "Asha Rao",
            locations = new[]
            {
                new { name = "Banjara Hills", address = "Road No. 12", city = "Hyderabad", postalCode = "500034", contactName = "Asha Rao", phone = "+91 98480 11223" },
            },
        }, HttpStatusCode.Created);
        var locationId = Assert.Single(business.GetProperty("locations").EnumerateArray()).Id();
        var sent = await buyer.PostExpectingAsync("/api/v1/buyer/connections", new { code }, HttpStatusCode.Created);
        var approved = await farm.Client.PostExpectingAsync($"/api/v1/buyer-connect/requests/{sent.Id()}/approve", new { }, HttpStatusCode.OK);
        var customerId = approved.GetProperty("customerId").GetGuid();
        var customerLocationId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.customer_locations where buyer_location_id = @id", locationId);
        return new Shop(farm, buyer, locationId, productId, customerId, customerLocationId);
    }

    private static object OrderBody(Shop shop, int quantity, DateOnly? deliveryDate = null) => new
    {
        farmId = shop.Farm.OrganizationId,
        locationId = shop.LocationId,
        deliveryDate = deliveryDate ?? DateOnly.FromDateTime(DateTime.UtcNow).AddDays(3),
        lines = new[] { new { productId = shop.ProductId, quantity } },
        poNumber = "PO-77",
    };

    private static async Task<JsonElement> PlaceAsync(HttpClient buyer, object body, Guid key, HttpStatusCode expected)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Orders) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", key.ToString());
        using var response = await buyer.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"Expected {expected}, got {response.StatusCode}: {text}");
        return string.IsNullOrEmpty(text) ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<Guid> CreateLotAsync(TestFarm farm, Guid productId, int units)
    {
        var product = await farm.Client.GetExpectingOkAsync($"/api/v1/products/{productId}");
        var lot = await farm.Client.PostExpectingAsync("/api/v1/packaged-stock", new
        {
            facilityId = farm.RequireFacility(),
            productId,
            primaryHarvestLogId = await farm.CreateHarvestLogAsync(product.GetProperty("cropId").GetGuid(), Math.Max(1000m, units * 200m)),
            unitsPackaged = units,
        }, HttpStatusCode.Created);
        return lot.Id();
    }

    private static string Sign(string orderId, string paymentId, string secret) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{orderId}|{paymentId}"))).ToLowerInvariant();

    private async Task<(HttpClient Client, Guid UserId)> CreateBuyerAsync(string label)
    {
        var email = $"buyer-{label}-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        return (factory.CreateClient(TestTokens.Issue(userId, email)), userId);
    }
}
