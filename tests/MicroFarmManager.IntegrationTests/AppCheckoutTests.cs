using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class AppCheckoutTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task QuoteAndCashOnDeliveryArePricedAndARepeatedTapReturnsTheSameOrder()
    {
        var shop = await ShopAsync("app-cod", "shiso");
        using var client = shop.Client;
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);

        var quote = await client.PostExpectingAsync("/api/v1/app/quote", Basket(shop, day, 4), HttpStatusCode.OK);
        Assert.Equal(400m, quote.GetProperty("subtotal").GetDecimal());
        Assert.Equal(20m, quote.GetProperty("tax").GetDecimal());
        Assert.Equal(40m, quote.GetProperty("deliveryFee").GetDecimal());
        Assert.Equal(460m, quote.GetProperty("total").GetDecimal());
        Assert.True(quote.GetProperty("cod").GetBoolean());

        var freeQuote = await client.PostExpectingAsync("/api/v1/app/quote", Basket(shop, day, 6), HttpStatusCode.OK);
        Assert.Equal(0m, freeQuote.GetProperty("deliveryFee").GetDecimal());
        Assert.Equal(630m, freeQuote.GetProperty("total").GetDecimal());

        await IntegrationDatabase.ExecuteAsync(
            "update public.products set sold_out = true where id = @id", ("id", shop.ProductId));
        await client.PostExpectingAsync("/api/v1/app/quote", Basket(shop, day, 4), HttpStatusCode.Conflict);
        await IntegrationDatabase.ExecuteAsync(
            "update public.products set sold_out = false where id = @id", ("id", shop.ProductId));

        var key = Guid.NewGuid();
        var placed = await client.PostExpectingAsync("/api/v1/app/checkout", Checkout(shop, day, 4, "cod", key), HttpStatusCode.Created);
        Assert.Equal(460m, placed.GetProperty("total").GetDecimal());
        Assert.Equal("confirmed", placed.Text("status"));
        Assert.Equal("pending", placed.Text("paymentStatus"));
        Assert.Equal("cod", placed.Text("method"));
        Assert.Equal(JsonValueKind.Null, placed.GetProperty("payment").ValueKind);
        Assert.StartsWith("H", placed.Text("orderNumber"), StringComparison.Ordinal);

        var again = await client.PostExpectingAsync("/api/v1/app/checkout", Checkout(shop, day, 4, "cod", key), HttpStatusCode.OK);
        Assert.Equal(placed.GetProperty("orderId").GetGuid(), again.GetProperty("orderId").GetGuid());
        await client.PostExpectingAsync("/api/v1/app/checkout", Checkout(shop, day, 5, "cod", key), HttpStatusCode.UnprocessableEntity);
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.sales_orders where organization_id = @id and app_scope = 'shiso'", shop.Farm.OrganizationId));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.payment_links where sales_order_id = @id", placed.GetProperty("orderId").GetGuid()));

        var free = await client.PostExpectingAsync("/api/v1/app/checkout", Checkout(shop, day, 6, "cod", Guid.NewGuid()), HttpStatusCode.Created);
        Assert.Equal(0m, free.GetProperty("deliveryFee").GetDecimal());
        Assert.Equal(630m, free.GetProperty("total").GetDecimal());
    }

    [IntegrationFact]
    public async Task OnlineCheckoutVerifiesAndReadsAsTheFarmApp()
    {
        var shop = await ShopAsync("app-pay", "branded");
        using var client = shop.Client;
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        var connected = await shop.Farm.Client.SendExpectingAsync(
            HttpMethod.Put,
            "/api/v1/integrations/razorpay",
            new { keyId = FakeRazorpayClient.NewKeyId(), keySecret = FakeRazorpayClient.ValidSecret },
            HttpStatusCode.OK);
        await client.PostExpectingAsync("/api/v1/app/checkout", Checkout(shop, day, 4, "online", Guid.NewGuid()), HttpStatusCode.Conflict);
        await RazorpayWebhook.ProveAsync(factory, shop.Farm.OrganizationId, connected);

        var key = Guid.NewGuid();
        var placed = await client.PostExpectingAsync("/api/v1/app/checkout", Checkout(shop, day, 4, "online", key), HttpStatusCode.Created);
        var orderId = placed.GetProperty("orderId").GetGuid();
        var payment = placed.GetProperty("payment");
        var razorpayOrderId = payment.Text("razorpayOrderId");
        Assert.Equal(46000L, payment.GetProperty("amountMinor").GetInt64());
        Assert.StartsWith("rzp_test_", payment.Text("keyId"), StringComparison.Ordinal);
        Assert.StartsWith("B", placed.Text("orderNumber"), StringComparison.Ordinal);

        var replay = await client.PostExpectingAsync("/api/v1/app/checkout", Checkout(shop, day, 4, "online", key), HttpStatusCode.OK);
        Assert.Equal(razorpayOrderId, replay.GetProperty("payment").Text("razorpayOrderId"));

        var farmView = await shop.Farm.Client.GetExpectingOkAsync($"/api/v1/orders/{orderId}");
        Assert.Equal("app", farmView.Text("channel"));
        Assert.Equal("pending", farmView.Text("paymentStatus"));

        var paid = factory.Razorpay.PayOrder(razorpayOrderId, method: "upi");
        var verify = new
        {
            razorpayOrderId,
            razorpayPaymentId = paid.Id,
            razorpaySignature = Sign(razorpayOrderId, paid.Id, FakeRazorpayClient.ValidSecret),
        };
        await client.PostExpectingAsync($"/api/v1/app/orders/{orderId}/payment/verify", new
        {
            razorpayOrderId,
            razorpayPaymentId = paid.Id,
            razorpaySignature = Sign(razorpayOrderId, paid.Id, "not-the-secret"),
        }, HttpStatusCode.BadRequest);
        var settled = await client.PostExpectingAsync($"/api/v1/app/orders/{orderId}/payment/verify", verify, HttpStatusCode.OK);
        Assert.Equal("paid", settled.Text("paymentStatus"));
        await client.PostExpectingAsync($"/api/v1/app/orders/{orderId}/payment/verify", verify, HttpStatusCode.OK);
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.payments where sales_order_id = @id and status = 'succeeded'", orderId));
        Assert.Contains("farm app", await IntegrationDatabase.ScalarAsync<string>(
            "select notes from public.payments where sales_order_id = @id", orderId), StringComparison.Ordinal);
        await client.PostExpectingAsync($"/api/v1/app/orders/{orderId}/payment", new { }, HttpStatusCode.Conflict);
    }

    [IntegrationFact]
    public async Task PrepaidCardStaysUnpaidUntilThePaymentThenWaitsForTheFarm()
    {
        var shop = await ShopAsync("app-card", "shiso");
        using var client = shop.Client;
        var variantId = await IntegrationDatabase.ScalarAsync<Guid>("""
            with plan as (
                insert into public.customer_subscription_plans (organization_id, name)
                values (@id, 'Weekly')
                returning id
            )
            insert into public.customer_subscription_variants (
                organization_id, plan_id, name, box_size_grams, deliveries_total, price_total)
            select @id, plan.id, 'Weekly box', 250, 8, 800 from plan
            returning id
            """, shop.Farm.OrganizationId);
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.customer_subscription_settings (
                organization_id, delivery_days_mode, delivery_weekdays, delivery_fee_mode, delivery_fee_custom_amount)
            values (@id, 'customer_picks', array[1, 3, 5]::smallint[], 'custom', 25)
            """, ("id", shop.Farm.OrganizationId));

        var cod = Prepaid(shop, variantId, 1, Guid.NewGuid());
        await client.PostExpectingAsync("/api/v1/app/prepaid-checkout", new
        {
            scope = "shiso",
            organizationId = shop.Farm.OrganizationId,
            variantId,
            addressId = shop.AddressId,
            deliveryWeekday = 1,
            clientRequestId = Guid.NewGuid(),
            method = "cod",
        }, HttpStatusCode.Conflict);

        var connected = await shop.Farm.Client.SendExpectingAsync(
            HttpMethod.Put,
            "/api/v1/integrations/razorpay",
            new { keyId = FakeRazorpayClient.NewKeyId(), keySecret = FakeRazorpayClient.ValidSecret },
            HttpStatusCode.OK);
        await RazorpayWebhook.ProveAsync(factory, shop.Farm.OrganizationId, connected);

        var placed = await client.PostExpectingAsync("/api/v1/app/prepaid-checkout", cod, HttpStatusCode.Created);
        var orderId = placed.GetProperty("orderId").GetGuid();
        Assert.Equal(800m, placed.GetProperty("subtotal").GetDecimal());
        Assert.Equal(25m, placed.GetProperty("deliveryFee").GetDecimal());
        Assert.Equal(825m, placed.GetProperty("total").GetDecimal());
        Assert.Equal(82500L, placed.GetProperty("payment").GetProperty("amountMinor").GetInt64());
        Assert.Equal("awaiting_payment", await IntegrationDatabase.ScalarAsync<string>(
            "select status from public.customer_subscription_purchases where sales_order_id = @id", orderId));
        var purchaseId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.customer_subscription_purchases where sales_order_id = @id", orderId);
        var hidden = await shop.Farm.Client.GetExpectingOkAsync("/api/v1/storefront/subscription-purchases");
        Assert.DoesNotContain(hidden.EnumerateArray(), row => row.Id() == purchaseId);

        var razorpayOrderId = placed.GetProperty("payment").Text("razorpayOrderId");
        var paid = factory.Razorpay.PayOrder(razorpayOrderId);
        var settled = await client.PostExpectingAsync($"/api/v1/app/orders/{orderId}/payment/verify", new
        {
            razorpayOrderId,
            razorpayPaymentId = paid.Id,
            razorpaySignature = Sign(razorpayOrderId, paid.Id, FakeRazorpayClient.ValidSecret),
        }, HttpStatusCode.OK);
        Assert.Equal("paid", settled.Text("paymentStatus"));
        Assert.Equal("awaiting_confirmation", await IntegrationDatabase.ScalarAsync<string>(
            "select status from public.customer_subscription_purchases where sales_order_id = @id", orderId));
        Assert.Contains("Shiso", await IntegrationDatabase.ScalarAsync<string>(
            "select notes from public.payments where sales_order_id = @id", orderId), StringComparison.Ordinal);

        var listed = await shop.Farm.Client.GetExpectingOkAsync("/api/v1/storefront/subscription-purchases");
        var row = Assert.Single(listed.EnumerateArray(), item => item.Id() == purchaseId);
        Assert.Equal("awaiting_confirmation", row.Text("status"));
        Assert.Equal("Weekly box", row.Text("planName"));
        Assert.Equal(800m, row.GetProperty("paidAmount").GetDecimal());

        var monday = DateOnly.FromDateTime(DateTime.UtcNow);
        while (monday.DayOfWeek != DayOfWeek.Monday)
        {
            monday = monday.AddDays(1);
        }

        var confirmed = await shop.Farm.Client.PostExpectingAsync(
            $"/api/v1/storefront/subscription-purchases/{purchaseId}/confirm",
            new { firstDeliveryDate = monday },
            HttpStatusCode.OK);
        Assert.Equal("active", confirmed.Text("status"));
        Assert.Equal(monday.ToString("yyyy-MM-dd"), confirmed.GetProperty("firstDeliveryDate").GetString());
    }

    private async Task<Shop> ShopAsync(string label, string scope)
    {
        var farm = await factory.CreateFarmAsync(label);
        var cropId = await farm.CreateCropAsync();
        var productId = await farm.CreateProductAsync(cropId, "Amaranth", 100m);
        await IntegrationDatabase.ExecuteAsync("""
            update public.products
            set publish_shiso = true, publish_branded = true, tax_rate_percent = 5
            where id = @id
            """, ("id", productId));
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.branded_app_settings (
                organization_id, delivery_charge, free_delivery_limit, online_payments_enabled, cod_enabled)
            values (@id, 40, 500, true, true)
            """, ("id", farm.OrganizationId));
        if (scope == "branded")
        {
            await IntegrationDatabase.ExecuteAsync(
                "update public.organizations set branded_app_status = 'active' where id = @id",
                ("id", farm.OrganizationId));
        }

        var email = $"house-{Guid.NewGuid():N}@example.com";
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        var phone = $"+919{Random.Shared.NextInt64(0, 1_000_000_000):000000000}";
        var appId = scope == "shiso" ? "shiso" : $"branded:{farm.OrganizationId:D}";
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.shiso_customers (user_id, name, phone, email)
            values (@id, 'Asha Rao', @phone, @email);
            insert into public.app_accounts (user_id, app_id)
            values (@id, @app);
            insert into public.app_customer_addresses (user_id, label, line1, city, pincode)
            values (@id, 'Home', '12 Lake Road', 'Bengaluru', '560001');
            """,
            ("id", userId),
            ("phone", phone),
            ("email", email),
            ("app", appId));
        var addressId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.app_customer_addresses where user_id = @id", userId);
        return new Shop(farm, factory.CreateClient(TestTokens.Issue(userId, email)), productId, addressId, scope);
    }

    private static object Basket(Shop shop, DateOnly day, int quantity) => new
    {
        scope = shop.Scope,
        organizationId = shop.Farm.OrganizationId,
        addressId = shop.AddressId,
        deliveryDate = day,
        lines = new[] { new { productId = shop.ProductId, quantity } },
    };

    private static object Checkout(Shop shop, DateOnly day, int quantity, string method, Guid key) => new
    {
        scope = shop.Scope,
        organizationId = shop.Farm.OrganizationId,
        addressId = shop.AddressId,
        deliveryDate = day,
        lines = new[] { new { productId = shop.ProductId, quantity } },
        method,
        clientRequestId = key,
    };

    private static object Prepaid(Shop shop, Guid variantId, int weekday, Guid key) => new
    {
        scope = "shiso",
        organizationId = shop.Farm.OrganizationId,
        variantId,
        addressId = shop.AddressId,
        deliveryWeekday = weekday,
        varieties = new[] { "Basil", "Mint" },
        clientRequestId = key,
    };

    private static string Sign(string orderId, string paymentId, string secret) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{orderId}|{paymentId}"))).ToLowerInvariant();

    private sealed record Shop(TestFarm Farm, HttpClient Client, Guid ProductId, Guid AddressId, string Scope);
}
