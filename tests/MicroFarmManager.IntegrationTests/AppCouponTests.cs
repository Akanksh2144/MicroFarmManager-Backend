using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class AppCouponTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task QuoteAndCheckoutApplyAPercentCouponAndReplayKeepsOneRedemption()
    {
        if (!await RedemptionsReadyAsync())
        {
            return;
        }

        var shop = await ShopAsync("coupon-ok", "shiso");
        await InsertCouponAsync(shop, "GREENS10", percent: 10, amount: null, publishShiso: true, publishBranded: false);
        using var client = shop.Client;
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);

        var quote = await client.PostExpectingAsync("/api/v1/app/quote", Basket(shop, day, 4, "GREENS10"), HttpStatusCode.OK);
        Assert.Equal(400m, quote.GetProperty("subtotal").GetDecimal());
        Assert.Equal(40m, quote.GetProperty("discount").GetDecimal());
        Assert.Equal("GREENS10", quote.Text("appliedCouponCode"));
        Assert.Equal(40m, quote.GetProperty("deliveryFee").GetDecimal());
        // 360 product + 18 tax (5% of 360) + 40 delivery = 418
        Assert.Equal(418m, quote.GetProperty("total").GetDecimal());

        var cleared = await client.PostExpectingAsync("/api/v1/app/quote", Basket(shop, day, 4), HttpStatusCode.OK);
        Assert.Equal(0m, cleared.GetProperty("discount").GetDecimal());
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("appliedCouponCode").ValueKind);

        var key = Guid.NewGuid();
        var placed = await client.PostExpectingAsync(
            "/api/v1/app/checkout", Checkout(shop, day, 4, "cod", key, "GREENS10"), HttpStatusCode.Created);
        Assert.Equal(40m, placed.GetProperty("discount").GetDecimal());
        Assert.Equal("GREENS10", placed.Text("appliedCouponCode"));
        Assert.Equal(418m, placed.GetProperty("total").GetDecimal());
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.storefront_coupon_redemptions
            where sales_order_id = @id
            """, placed.GetProperty("orderId").GetGuid()));

        var again = await client.PostExpectingAsync(
            "/api/v1/app/checkout", Checkout(shop, day, 4, "cod", key, "GREENS10"), HttpStatusCode.OK);
        Assert.Equal(placed.GetProperty("orderId").GetGuid(), again.GetProperty("orderId").GetGuid());
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.storefront_coupon_redemptions
            where sales_order_id = @id
            """, placed.GetProperty("orderId").GetGuid()));
    }

    [IntegrationFact]
    public async Task AmountCouponAndRuleFailuresReturnCouponCodeErrors()
    {
        if (!await RedemptionsReadyAsync())
        {
            return;
        }

        var shop = await ShopAsync("coupon-rules", "branded");
        await InsertCouponAsync(shop, "SAVE50", percent: null, amount: 50m, publishShiso: false, publishBranded: true);
        await InsertCouponAsync(
            shop, "ONLINE10", percent: 10, amount: null, publishShiso: false, publishBranded: true, paymentMethod: "online");
        await InsertCouponAsync(
            shop, "OLD10", percent: 10, amount: null, publishShiso: false, publishBranded: true,
            endsOn: DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1));
        await InsertCouponAsync(
            shop, "MIN500", percent: 10, amount: null, publishShiso: false, publishBranded: true, minAmount: 500m);
        await InsertCouponAsync(
            shop, "SHISOONLY", percent: 10, amount: null, publishShiso: true, publishBranded: false);
        using var client = shop.Client;
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);

        var amountQuote = await client.PostExpectingAsync("/api/v1/app/quote", Basket(shop, day, 4, "SAVE50"), HttpStatusCode.OK);
        Assert.Equal(50m, amountQuote.GetProperty("discount").GetDecimal());
        Assert.Equal("SAVE50", amountQuote.Text("appliedCouponCode"));

        await AssertCouponError(client, Basket(shop, day, 4, "NOPE"), "not_found");
        await AssertCouponError(client, Basket(shop, day, 4, "OLD10"), "expired");
        await AssertCouponError(client, Basket(shop, day, 4, "MIN500"), "min_amount");
        await AssertCouponError(client, Basket(shop, day, 4, "SHISOONLY"), "not_found");

        var paymentProblem = await client.PostExpectingAsync(
            "/api/v1/app/checkout", Checkout(shop, day, 4, "cod", Guid.NewGuid(), "ONLINE10"), HttpStatusCode.BadRequest);
        Assert.Equal("payment_method", paymentProblem.GetProperty("errors").GetProperty("couponCode")[0].GetString());
    }

    [IntegrationFact]
    public async Task MaxUsesAndEligibilityAreEnforced()
    {
        if (!await RedemptionsReadyAsync())
        {
            return;
        }

        var shop = await ShopAsync("coupon-cap", "shiso");
        await InsertCouponAsync(
            shop, "ONCE", percent: 10, amount: null, publishShiso: true, publishBranded: false, maxUses: 1);
        await InsertCouponAsync(
            shop, "EXISTING", percent: 5, amount: null, publishShiso: true, publishBranded: false, eligibility: "existing");
        using var client = shop.Client;
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);

        await AssertCouponError(client, Basket(shop, day, 4, "EXISTING"), "eligibility");

        await client.PostExpectingAsync(
            "/api/v1/app/checkout", Checkout(shop, day, 4, "cod", Guid.NewGuid(), "ONCE"), HttpStatusCode.Created);
        await AssertCouponError(client, Basket(shop, day, 4, "ONCE"), "max_uses");
    }

    [IntegrationFact]
    public async Task WrongFarmCodeDoesNotApply()
    {
        if (!await RedemptionsReadyAsync())
        {
            return;
        }

        var shop = await ShopAsync("coupon-iso", "shiso");
        var other = await factory.CreateFarmAsync("coupon-other");
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.storefront_coupons (
                organization_id, code, percent, amount, publish_shiso, publish_branded)
            values (@id, 'OTHER10', 10, null, true, false)
            """, ("id", other.OrganizationId));
        using var client = shop.Client;
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        await AssertCouponError(client, Basket(shop, day, 4, "OTHER10"), "not_found");
    }

    private static async Task AssertCouponError(HttpClient client, object body, string code)
    {
        var problem = await client.PostExpectingAsync("/api/v1/app/quote", body, HttpStatusCode.BadRequest);
        Assert.Equal(code, problem.GetProperty("errors").GetProperty("couponCode")[0].GetString());
    }

    private static async Task<bool> RedemptionsReadyAsync()
    {
        await using var conn = await IntegrationDatabase.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "select to_regclass('public.storefront_coupon_redemptions') is not null";
        return await cmd.ExecuteScalarAsync() is true;
    }

    private static async Task InsertCouponAsync(
        Shop shop,
        string code,
        int? percent,
        decimal? amount,
        bool publishShiso,
        bool publishBranded,
        string eligibility = "all",
        decimal? minAmount = null,
        string paymentMethod = "any",
        int? maxUses = null,
        DateOnly? endsOn = null)
    {
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.storefront_coupons (
                organization_id, code, percent, amount, publish_shiso, publish_branded,
                customer_eligibility, min_amount, payment_method, max_uses, ends_on)
            values (
                @org, @code, @percent, @amount, @shiso, @branded,
                @eligibility, @min_amount, @payment, @max_uses, @ends_on)
            """,
            ("org", shop.Farm.OrganizationId),
            ("code", code),
            ("percent", percent),
            ("amount", amount),
            ("shiso", publishShiso),
            ("branded", publishBranded),
            ("eligibility", eligibility),
            ("min_amount", minAmount),
            ("payment", paymentMethod),
            ("max_uses", maxUses),
            ("ends_on", endsOn));
    }

    private async Task<Shop> ShopAsync(string label, string scope)
    {
        var farm = await factory.CreateFarmAsync(label);
        await ApiFactory.EnablePaymentsSandboxAsync(farm.OrganizationId);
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

        var email = $"coupon-{Guid.NewGuid():N}@example.com";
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

    private static object Basket(Shop shop, DateOnly day, int quantity, string? couponCode = null) => new
    {
        scope = shop.Scope,
        organizationId = shop.Farm.OrganizationId,
        addressId = shop.AddressId,
        deliveryDate = day,
        couponCode,
        lines = new[] { new { productId = shop.ProductId, quantity } },
    };

    private static object Checkout(
        Shop shop, DateOnly day, int quantity, string method, Guid key, string? couponCode = null) => new
    {
        scope = shop.Scope,
        organizationId = shop.Farm.OrganizationId,
        addressId = shop.AddressId,
        deliveryDate = day,
        lines = new[] { new { productId = shop.ProductId, quantity } },
        method,
        clientRequestId = key,
        couponCode,
    };

    private sealed record Shop(TestFarm Farm, HttpClient Client, Guid ProductId, Guid AddressId, string Scope);
}
