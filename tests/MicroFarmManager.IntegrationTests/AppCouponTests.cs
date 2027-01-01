using System.Net;
using System.Text.Json;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed partial class AppCouponTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task GstInsideThePriceNeverRaisesWhatTheShopperPays()
    {
        if (!await RedemptionsReadyAsync())
        {
            return;
        }

        var shop = await ShopAsync("coupon-gst", "shiso");
        await IntegrationDatabase.ExecuteAsync(
            "update public.products set price_includes_tax = true, unit_price = 499 where id = @id", ("id", shop.ProductId));
        await InsertCouponAsync(shop, "GREENS10", percent: 10, amount: null, publishShiso: true, publishBranded: false);
        using var client = shop.Client;
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);

        // Three at 499 are 1,497, so delivery is free. 10% off leaves 1,347.30, with 64.16 of GST inside.
        var quote = await client.PostExpectingAsync("/api/v1/app/quote", Basket(shop, day, 3, "GREENS10"), HttpStatusCode.OK);
        Assert.Equal(1497m, quote.GetProperty("subtotal").GetDecimal());
        Assert.Equal(149.70m, quote.GetProperty("discount").GetDecimal());
        Assert.Equal(0m, quote.GetProperty("tax").GetDecimal());
        Assert.Equal(64.16m, quote.GetProperty("taxIncluded").GetDecimal());
        Assert.Equal(1347.30m, quote.GetProperty("total").GetDecimal());

        var placed = await client.PostExpectingAsync(
            "/api/v1/app/checkout", Checkout(shop, day, 3, "cod", Guid.NewGuid(), "GREENS10"), HttpStatusCode.Created);
        Assert.Equal(1347.30m, placed.GetProperty("total").GetDecimal());
        Assert.Equal(64.16m, placed.GetProperty("taxIncluded").GetDecimal());
        var orderId = placed.GetProperty("orderId").GetGuid();
        Assert.Equal(1347.30m, await IntegrationDatabase.ScalarAsync<decimal>("select total_amount from public.sales_orders where id = @id", orderId));
        Assert.Equal(64.16m, await IntegrationDatabase.ScalarAsync<decimal>("select tax_amount from public.sales_orders where id = @id", orderId));
        Assert.Equal(1347.30m, await IntegrationDatabase.ScalarAsync<decimal>("""
            select line_total from public.sales_order_lines where sales_order_id = @id and line_kind = 'product' and price_includes_tax
            """, orderId));
    }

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

        await AssertCouponError(client, "/api/v1/app/quote", Basket(shop, day, 4, "NOPE"), "not_found");
        await AssertCouponError(client, "/api/v1/app/quote", Basket(shop, day, 4, "OLD10"), "expired");
        await AssertCouponError(client, "/api/v1/app/quote", Basket(shop, day, 4, "MIN500"), "min_amount");
        await AssertCouponError(client, "/api/v1/app/quote", Basket(shop, day, 4, "SHISOONLY"), "not_found");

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

        await AssertCouponError(client, "/api/v1/app/quote", Basket(shop, day, 4, "EXISTING"), "eligibility");

        await client.PostExpectingAsync(
            "/api/v1/app/checkout", Checkout(shop, day, 4, "cod", Guid.NewGuid(), "ONCE"), HttpStatusCode.Created);
        await AssertCouponError(client, "/api/v1/app/quote", Basket(shop, day, 4, "ONCE"), "max_uses");
    }

    [IntegrationFact]
    public async Task MaxUsesPerUserIsEnforced()
    {
        if (!await RedemptionsReadyAsync() || !await MaxUsesPerUserReadyAsync())
        {
            return;
        }

        var shop = await ShopAsync("coupon-per-user", "shiso");
        await InsertCouponAsync(
            shop, "ONCEEACH", percent: 10, amount: null, publishShiso: true, publishBranded: false, maxUsesPerUser: 1);
        using var client = shop.Client;
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);

        await client.PostExpectingAsync(
            "/api/v1/app/checkout", Checkout(shop, day, 4, "cod", Guid.NewGuid(), "ONCEEACH"), HttpStatusCode.Created);
        await AssertCouponError(client, "/api/v1/app/quote", Basket(shop, day, 4, "ONCEEACH"), "max_uses_per_user");

        var other = await SecondCustomerAsync(shop);
        using var otherClient = other.Client;
        var otherQuote = await otherClient.PostExpectingAsync(
            "/api/v1/app/quote", Basket(other, day, 4, "ONCEEACH"), HttpStatusCode.OK);
        Assert.Equal("ONCEEACH", otherQuote.Text("appliedCouponCode"));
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
        await AssertCouponError(client, "/api/v1/app/quote", Basket(shop, day, 4, "OTHER10"), "not_found");
    }

    [IntegrationFact]
    public async Task PrepaidQuoteAndCheckoutApplyACouponAndReplayKeepsOneRedemption()
    {
        if (!await RedemptionsReadyAsync())
        {
            return;
        }

        var shop = await ShopAsync("coupon-prepaid", "shiso");
        var variantId = await CreatePrepaidCardAsync(shop, price: 800m, deliveryFee: 25m);
        await InsertCouponAsync(shop, "CARD10", percent: 10, amount: null, publishShiso: true, publishBranded: false);
        await ConnectRazorpayAsync(shop);
        using var client = shop.Client;

        var quote = await client.PostExpectingAsync(
            "/api/v1/app/prepaid-quote", PrepaidQuote(shop, variantId, 1, "CARD10"), HttpStatusCode.OK);
        Assert.Equal(800m, quote.GetProperty("subtotal").GetDecimal());
        Assert.Equal(80m, quote.GetProperty("discount").GetDecimal());
        Assert.Equal("CARD10", quote.Text("appliedCouponCode"));
        Assert.Equal(25m, quote.GetProperty("deliveryFee").GetDecimal());
        Assert.Equal(745m, quote.GetProperty("total").GetDecimal());

        var cleared = await client.PostExpectingAsync(
            "/api/v1/app/prepaid-quote", PrepaidQuote(shop, variantId, 1), HttpStatusCode.OK);
        Assert.Equal(0m, cleared.GetProperty("discount").GetDecimal());
        Assert.Equal(825m, cleared.GetProperty("total").GetDecimal());

        var key = Guid.NewGuid();
        var placed = await client.PostExpectingAsync(
            "/api/v1/app/prepaid-checkout", PrepaidCheckout(shop, variantId, 1, key, "CARD10"), HttpStatusCode.Created);
        Assert.Equal(80m, placed.GetProperty("discount").GetDecimal());
        Assert.Equal("CARD10", placed.Text("appliedCouponCode"));
        Assert.Equal(745m, placed.GetProperty("total").GetDecimal());
        Assert.Equal(74500L, placed.GetProperty("payment").GetProperty("amountMinor").GetInt64());
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.storefront_coupon_redemptions
            where sales_order_id = @id
            """, placed.GetProperty("orderId").GetGuid()));

        var again = await client.PostExpectingAsync(
            "/api/v1/app/prepaid-checkout", PrepaidCheckout(shop, variantId, 1, key, "CARD10"), HttpStatusCode.OK);
        Assert.Equal(placed.GetProperty("orderId").GetGuid(), again.GetProperty("orderId").GetGuid());
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.storefront_coupon_redemptions
            where sales_order_id = @id
            """, placed.GetProperty("orderId").GetGuid()));
    }

    [IntegrationFact]
    public async Task PrepaidCouponRulesAndOnlineOnlyCodes()
    {
        if (!await RedemptionsReadyAsync())
        {
            return;
        }

        var shop = await ShopAsync("coupon-prepaid-rules", "shiso");
        var variantId = await CreatePrepaidCardAsync(shop, price: 800m, deliveryFee: 25m);
        await InsertCouponAsync(shop, "NOPE", percent: 10, amount: null, publishShiso: false, publishBranded: true);
        await InsertCouponAsync(
            shop, "ONLINE10", percent: 10, amount: null, publishShiso: true, publishBranded: false, paymentMethod: "online");
        await InsertCouponAsync(
            shop, "ONCECARD", percent: 10, amount: null, publishShiso: true, publishBranded: false, maxUses: 1);
        await ConnectRazorpayAsync(shop);
        using var client = shop.Client;
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);

        await AssertCouponError(
            client, "/api/v1/app/prepaid-quote", PrepaidQuote(shop, variantId, 1, "NOPE"), "not_found");

        var onlineQuote = await client.PostExpectingAsync(
            "/api/v1/app/prepaid-quote", PrepaidQuote(shop, variantId, 1, "ONLINE10"), HttpStatusCode.OK);
        Assert.Equal(80m, onlineQuote.GetProperty("discount").GetDecimal());

        await AssertCouponError(
            client, "/api/v1/app/checkout", Checkout(shop, day, 4, "cod", Guid.NewGuid(), "ONLINE10"), "payment_method");

        await client.PostExpectingAsync(
            "/api/v1/app/prepaid-checkout",
            PrepaidCheckout(shop, variantId, 1, Guid.NewGuid(), "ONCECARD"),
            HttpStatusCode.Created);
        await AssertCouponError(
            client, "/api/v1/app/prepaid-quote", PrepaidQuote(shop, variantId, 1, "ONCECARD"), "max_uses");
    }

    [IntegrationFact]
    public async Task HundredPercentProduceCouponPlacesPaidWithNoPayment()
    {
        if (!await RedemptionsReadyAsync())
        {
            return;
        }

        // Qty 5 hits free-delivery (≥500 pre-coupon); 100% off merchandise → ₹0 total.
        var shop = await ShopAsync("coupon-free-produce", "shiso");
        await InsertCouponAsync(shop, "FREE100", percent: 100, amount: null, publishShiso: true, publishBranded: false);
        using var client = shop.Client;
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);

        var quote = await client.PostExpectingAsync("/api/v1/app/quote", Basket(shop, day, 5, "FREE100"), HttpStatusCode.OK);
        Assert.Equal(500m, quote.GetProperty("subtotal").GetDecimal());
        Assert.Equal(500m, quote.GetProperty("discount").GetDecimal());
        Assert.Equal(0m, quote.GetProperty("deliveryFee").GetDecimal());
        Assert.Equal(0m, quote.GetProperty("total").GetDecimal());
        Assert.Equal("FREE100", quote.Text("appliedCouponCode"));

        var key = Guid.NewGuid();
        var placed = await client.PostExpectingAsync(
            "/api/v1/app/checkout", Checkout(shop, day, 5, "online", key, "FREE100"), HttpStatusCode.Created);
        Assert.Equal(0m, placed.GetProperty("total").GetDecimal());
        Assert.Equal(500m, placed.GetProperty("discount").GetDecimal());
        Assert.Equal("FREE100", placed.Text("appliedCouponCode"));
        Assert.Equal("confirmed", placed.Text("status"));
        Assert.Equal("paid", placed.Text("paymentStatus"));
        Assert.Equal(JsonValueKind.Null, placed.GetProperty("payment").ValueKind);
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.storefront_coupon_redemptions
            where sales_order_id = @id
            """, placed.GetProperty("orderId").GetGuid()));

        var again = await client.PostExpectingAsync(
            "/api/v1/app/checkout", Checkout(shop, day, 5, "online", key, "FREE100"), HttpStatusCode.OK);
        Assert.Equal(placed.GetProperty("orderId").GetGuid(), again.GetProperty("orderId").GetGuid());
        Assert.Equal("paid", again.Text("paymentStatus"));
        Assert.Equal(JsonValueKind.Null, again.GetProperty("payment").ValueKind);
    }

    [IntegrationFact]
    public async Task HundredPercentPrepaidCouponPlacesPaidAndAdvancesPurchase()
    {
        if (!await RedemptionsReadyAsync())
        {
            return;
        }

        var shop = await ShopAsync("coupon-free-prepaid", "shiso");
        var variantId = await CreatePrepaidCardAsync(shop, price: 800m, deliveryFee: 0m);
        await InsertCouponAsync(shop, "CARDFREE", percent: 100, amount: null, publishShiso: true, publishBranded: false);
        using var client = shop.Client;

        var quote = await client.PostExpectingAsync(
            "/api/v1/app/prepaid-quote", PrepaidQuote(shop, variantId, 1, "CARDFREE"), HttpStatusCode.OK);
        Assert.Equal(800m, quote.GetProperty("subtotal").GetDecimal());
        Assert.Equal(800m, quote.GetProperty("discount").GetDecimal());
        Assert.Equal(0m, quote.GetProperty("deliveryFee").GetDecimal());
        Assert.Equal(0m, quote.GetProperty("total").GetDecimal());

        var key = Guid.NewGuid();
        var placed = await client.PostExpectingAsync(
            "/api/v1/app/prepaid-checkout", PrepaidCheckout(shop, variantId, 1, key, "CARDFREE"), HttpStatusCode.Created);
        Assert.Equal(0m, placed.GetProperty("total").GetDecimal());
        Assert.Equal("confirmed", placed.Text("status"));
        Assert.Equal("paid", placed.Text("paymentStatus"));
        Assert.Equal(JsonValueKind.Null, placed.GetProperty("payment").ValueKind);
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.storefront_coupon_redemptions
            where sales_order_id = @id
            """, placed.GetProperty("orderId").GetGuid()));

        var purchaseStatus = await IntegrationDatabase.ScalarAsync<string>("""
            select status from public.customer_subscription_purchases
            where sales_order_id = @id
            """, placed.GetProperty("orderId").GetGuid());
        Assert.NotEqual("awaiting_payment", purchaseStatus);
        Assert.True(
            purchaseStatus is "awaiting_confirmation" or "active",
            $"Expected awaiting_confirmation or active, got {purchaseStatus}");
    }

    [IntegrationFact]
    public async Task SameCodeIsBlockedWhileActiveAndAllowedOnceInactive()
    {
        if (!await RedemptionsReadyAsync() || !await ReuseInactiveCodeReadyAsync())
        {
            return;
        }

        var shop = await ShopAsync("coupon-reuse", "shiso");
        using var client = shop.Client;
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        var yesterday = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1);

        await shop.Farm.Client.PostExpectingAsync("/api/v1/storefront/coupons", new
        {
            code = "REUSE10",
            percent = 10,
            publishShiso = true,
            publishBranded = false,
        }, HttpStatusCode.NoContent);

        await shop.Farm.Client.PostExpectingAsync("/api/v1/storefront/coupons", new
        {
            code = "reuse10",
            percent = 20,
            publishShiso = true,
            publishBranded = false,
        }, HttpStatusCode.Conflict);

        var firstId = await IntegrationDatabase.ScalarAsync<Guid>("""
            select id from public.storefront_coupons
            where organization_id = @id and lower(code) = 'reuse10'
            order by created_at desc limit 1
            """, shop.Farm.OrganizationId);

        await shop.Farm.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/storefront/coupons/{firstId}", new
        {
            code = "REUSE10",
            percent = 10,
            publishShiso = true,
            publishBranded = false,
            endsOn = yesterday,
        }, HttpStatusCode.NoContent);

        await shop.Farm.Client.PostExpectingAsync("/api/v1/storefront/coupons", new
        {
            code = "REUSE10",
            percent = 20,
            publishShiso = true,
            publishBranded = false,
        }, HttpStatusCode.NoContent);

        var quote = await client.PostExpectingAsync("/api/v1/app/quote", Basket(shop, day, 4, "REUSE10"), HttpStatusCode.OK);
        Assert.Equal(80m, quote.GetProperty("discount").GetDecimal());
        Assert.Equal("REUSE10", quote.Text("appliedCouponCode"));

        await shop.Farm.Client.PostExpectingAsync("/api/v1/storefront/coupons", new
        {
            code = "ONCEAGAIN",
            percent = 10,
            publishShiso = true,
            publishBranded = false,
            maxUses = 1,
        }, HttpStatusCode.NoContent);

        await client.PostExpectingAsync(
            "/api/v1/app/checkout", Checkout(shop, day, 4, "cod", Guid.NewGuid(), "ONCEAGAIN"), HttpStatusCode.Created);

        await shop.Farm.Client.PostExpectingAsync("/api/v1/storefront/coupons", new
        {
            code = "ONCEAGAIN",
            percent = 25,
            publishShiso = true,
            publishBranded = false,
        }, HttpStatusCode.NoContent);

        var secondQuote = await client.PostExpectingAsync("/api/v1/app/quote", Basket(shop, day, 4, "ONCEAGAIN"), HttpStatusCode.OK);
        Assert.Equal(100m, secondQuote.GetProperty("discount").GetDecimal());
        Assert.Equal("ONCEAGAIN", secondQuote.Text("appliedCouponCode"));
    }

    [IntegrationFact]
    public async Task ACodeCantBeUsedOrSeenBeforeItsFirstDay()
    {
        var shop = await ShopAsync("coupon-start", "shiso");
        var variantId = await CreatePrepaidCardAsync(shop, price: 800m, deliveryFee: 25m);
        await ConnectRazorpayAsync(shop);
        await InsertCouponAsync(shop, "SOON10", percent: 10, amount: null, publishShiso: true, publishBranded: false, startsOn: Today.AddDays(1));
        using var client = shop.Client;
        var day = Today.AddDays(1);
        var list = $"/api/v1/app/{shop.Farm.OrganizationId}/coupons?scope=shiso";

        // The same answer as a code nobody made, so the launch stays secret.
        await AssertCouponError(client, "/api/v1/app/quote", Basket(shop, day, 4, "SOON10"), "not_found");
        await AssertCouponError(client, "/api/v1/app/checkout", Checkout(shop, day, 4, "cod", Guid.NewGuid(), "SOON10"), "not_found");
        await AssertCouponError(client, "/api/v1/app/prepaid-quote", PrepaidQuote(shop, variantId, 1, "SOON10"), "not_found");
        await AssertCouponError(client, "/api/v1/app/prepaid-checkout", PrepaidCheckout(shop, variantId, 1, Guid.NewGuid(), "SOON10"), "not_found");
        Assert.Empty(Codes(await client.GetExpectingOkAsync(list)));

        await IntegrationDatabase.ExecuteAsync(
            "update public.storefront_coupons set starts_on = @today where organization_id = @org",
            ("today", Today), ("org", shop.Farm.OrganizationId));

        var quote = await client.PostExpectingAsync("/api/v1/app/quote", Basket(shop, day, 4, "SOON10"), HttpStatusCode.OK);
        Assert.Equal(40m, quote.GetProperty("discount").GetDecimal());
        var card = await client.PostExpectingAsync("/api/v1/app/prepaid-quote", PrepaidQuote(shop, variantId, 1, "SOON10"), HttpStatusCode.OK);
        Assert.Equal(80m, card.GetProperty("discount").GetDecimal());
        Assert.Equal(["SOON10"], Codes(await client.GetExpectingOkAsync(list)));
        await client.PostExpectingAsync("/api/v1/app/checkout", Checkout(shop, day, 4, "cod", Guid.NewGuid(), "SOON10"), HttpStatusCode.Created);
    }

    [IntegrationFact]
    public async Task TheSameCodeCanBeScheduledForDaysThatDontOverlap()
    {
        var shop = await ShopAsync("coupon-days", "shiso");
        using var client = shop.Client;
        var panel = shop.Farm.Client;
        const string url = "/api/v1/storefront/coupons";
        object Code(int percent, DateOnly? startsOn, DateOnly? endsOn) =>
            new { code = "DIWALI", percent, publishShiso = true, publishBranded = false, startsOn, endsOn };

        await panel.PostExpectingAsync(url, Code(10, null, Today.AddDays(5)), HttpStatusCode.NoContent);
        await panel.PostExpectingAsync(url, Code(20, Today.AddDays(5), null), HttpStatusCode.Conflict);
        await panel.PostExpectingAsync(url, Code(20, null, Today), HttpStatusCode.Conflict);
        await panel.PostExpectingAsync(url, Code(20, Today.AddDays(6), Today.AddDays(9)), HttpStatusCode.NoContent);
        // Between the two, touching both, and after both.
        await panel.PostExpectingAsync(url, Code(30, Today.AddDays(5), Today.AddDays(6)), HttpStatusCode.Conflict);
        await panel.PostExpectingAsync(url, Code(30, Today.AddDays(9), Today.AddDays(12)), HttpStatusCode.Conflict);
        await panel.PostExpectingAsync(url, Code(30, Today.AddDays(10), null), HttpStatusCode.NoContent);

        // Only the one that is on counts today.
        var quote = await client.PostExpectingAsync("/api/v1/app/quote", Basket(shop, Today.AddDays(1), 4, "DIWALI"), HttpStatusCode.OK);
        Assert.Equal(40m, quote.GetProperty("discount").GetDecimal());

        var saved = (await panel.GetExpectingOkAsync(url)).EnumerateArray().ToList();
        Assert.Equal(3, saved.Count);
        var second = saved.Single(c => c.GetProperty("percent").GetInt32() == 20);
        Assert.Equal(Today.AddDays(6).ToString("yyyy-MM-dd"), second.Text("startsOn"));
        Assert.Equal(Today.AddDays(9).ToString("yyyy-MM-dd"), second.Text("endsOn"));

        // Starting the second one now would put two on at once.
        await panel.SendExpectingAsync(HttpMethod.Patch, $"{url}/{second.GetProperty("id").GetGuid()}", Code(20, Today, Today.AddDays(9)), HttpStatusCode.Conflict);
        await panel.SendExpectingAsync(HttpMethod.Patch, $"{url}/{second.GetProperty("id").GetGuid()}", Code(25, Today.AddDays(7), Today.AddDays(9)), HttpStatusCode.NoContent);
        Assert.Equal(Today.AddDays(7), await IntegrationDatabase.ScalarAsync<DateOnly>(
            "select starts_on from public.storefront_coupons where id = @id", second.GetProperty("id").GetGuid()));

        var backwards = await panel.PostExpectingAsync(url, Code(5, Today.AddDays(30), Today.AddDays(29)), HttpStatusCode.BadRequest);
        Assert.Contains("before the first day", backwards.GetRawText());
    }

    [IntegrationFact]
    public async Task EndedCodesDontCountTowardsTheHundred()
    {
        var shop = await ShopAsync("coupon-limit", "shiso");
        var panel = shop.Farm.Client;
        const string url = "/api/v1/storefront/coupons";
        object Code(string code, DateOnly? startsOn, DateOnly? endsOn) =>
            new { code, percent = 10, publishShiso = true, publishBranded = false, startsOn, endsOn };
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.storefront_coupons (organization_id, code, percent, publish_shiso, starts_on, ends_on)
            select @org, 'ENDED' || n, 10, true, null::date, @today - 1 from generate_series(1, 120) n
            union all
            select @org, 'ON' || n, 10, true, null, null from generate_series(1, 50) n
            union all
            select @org, 'LATER' || n, 10, true, @today + 5, null from generate_series(1, 49) n
            """, ("org", shop.Farm.OrganizationId), ("today", Today));

        await panel.PostExpectingAsync(url, Code("HUNDRED", null, null), HttpStatusCode.NoContent);
        var full = await panel.PostExpectingAsync(url, Code("ONEMORE", Today.AddDays(3), null), HttpStatusCode.BadRequest);
        Assert.Contains("100 codes and offers on or scheduled", full.GetRawText());

        var ids = (await panel.GetExpectingOkAsync(url)).EnumerateArray().ToDictionary(c => c.Text("code"), c => c.GetProperty("id").GetGuid());
        Assert.Equal(220, ids.Count);

        // Turning an ended one back on counts, changing one that is on doesn't.
        await panel.SendExpectingAsync(HttpMethod.Patch, $"{url}/{ids["ENDED1"]}", Code("ENDED1", null, null), HttpStatusCode.BadRequest);
        await panel.SendExpectingAsync(HttpMethod.Patch, $"{url}/{ids["ON1"]}", Code("ON1", null, Today.AddDays(-1)), HttpStatusCode.NoContent);
        await panel.SendExpectingAsync(HttpMethod.Patch, $"{url}/{ids["ENDED1"]}", Code("ENDED1", null, null), HttpStatusCode.NoContent);
        await panel.SendExpectingAsync(HttpMethod.Patch, $"{url}/{ids["ON2"]}", Code("ON2", null, Today.AddDays(2)), HttpStatusCode.NoContent);
    }

    [IntegrationFact]
    public async Task ACodeForChosenProductsTakesMoneyOffThoseOnly()
    {
        var shop = await ShopAsync("coupon-products", "shiso");
        var (pickle, ghee) = await PickleAndGheeAsync(shop);
        using var client = shop.Client;
        var day = Today.AddDays(1);

        async Task Saves(string code, string appliesTo, Guid product, int? percent, decimal? amount = null, decimal? minAmount = null, decimal? maxDiscount = null) =>
            await shop.Farm.Client.PostExpectingAsync(
                Coupons, Code(code, percent, amount, minAmount, maxDiscount, appliesTo, [product]), HttpStatusCode.NoContent);

        async Task Takes(string code, decimal off, params (Guid, int)[] lines)
        {
            var quote = await client.PostExpectingAsync("/api/v1/app/quote", Basket(shop, day, code, lines), HttpStatusCode.OK);
            Assert.Equal((code, off), (quote.Text("appliedCouponCode"), quote.GetProperty("discount").GetDecimal()));
            Assert.Equal(lines.Sum(l => l.Item2 * (l.Item1 == pickle.Size ? 300m : 700m)) - off + quote.GetProperty("deliveryFee").GetDecimal(), quote.GetProperty("total").GetDecimal());
        }

        // Pickle is 300 and ghee is 700, and the code works only on pickle.
        await Saves("PICKLE10", "only", pickle.Group, 10);
        await Saves("PICKLE50", "only", pickle.Group, null, amount: 50m);
        await Saves("PICKLE400", "only", pickle.Group, null, amount: 400m);
        await Saves("PICKLEMIN", "only", pickle.Group, 10, minAmount: 500m);
        await Saves("PICKLEMAX", "only", pickle.Group, 50, maxDiscount: 100m);
        await Takes("PICKLE10", 30m, (pickle.Size, 1), (ghee.Size, 1));
        await Takes("PICKLE50", 50m, (ghee.Size, 1), (pickle.Size, 2));
        await Takes("PICKLE400", 300m, (pickle.Size, 1), (ghee.Size, 1));
        await Takes("PICKLEMIN", 30m, (pickle.Size, 1), (ghee.Size, 1));
        await Takes("PICKLEMAX", 100m, (pickle.Size, 1), (ghee.Size, 1));
        await AssertCouponError(client, "/api/v1/app/quote", Basket(shop, day, "PICKLEMIN", (pickle.Size, 1)), "min_amount");
        await AssertCouponError(client, "/api/v1/app/quote", Basket(shop, day, "PICKLE10", (ghee.Size, 1)), "products");
        // Spending more on ghee can't help, so it doesn't say the order is too small.
        await AssertCouponError(client, "/api/v1/app/quote", Basket(shop, day, "PICKLEMIN", (ghee.Size, 1)), "products");

        // The other way round: everything but ghee.
        await Saves("NOGHEE10", "except", ghee.Group, 10);
        await Saves("NOGHEE400", "except", ghee.Group, null, amount: 400m);
        await Saves("NOGHEEMIN", "except", ghee.Group, 10, minAmount: 500m);
        await Takes("NOGHEE10", 30m, (pickle.Size, 1), (ghee.Size, 1));
        await Takes("NOGHEE400", 300m, (pickle.Size, 1), (ghee.Size, 1));
        await Takes("NOGHEEMIN", 30m, (pickle.Size, 1), (ghee.Size, 1));
        await AssertCouponError(client, "/api/v1/app/quote", Basket(shop, day, "NOGHEE10", (ghee.Size, 1)), "products");

        // The order keeps the discount on the pickle's line, and ghee at its full price.
        var placed = await client.PostExpectingAsync(
            "/api/v1/app/checkout", Checkout(shop, day, "PICKLE10", (ghee.Size, 1), (pickle.Size, 1)), HttpStatusCode.Created);
        var orderId = placed.GetProperty("orderId").GetGuid();
        Assert.Equal(30m, placed.GetProperty("discount").GetDecimal());
        Assert.Equal("10.00 270.00,0.00 700.00", await IntegrationDatabase.ScalarAsync<string>("""
            select string_agg(round(discount_percent, 2) || ' ' || round(line_total, 2), ',' order by unit_price)
            from public.sales_order_lines where sales_order_id = @id and line_kind = 'product'
            """, orderId));
        Assert.Equal(30m, await IntegrationDatabase.ScalarAsync<decimal>(
            "select discount_amount from public.storefront_coupon_redemptions where sales_order_id = @id", orderId));
    }

    [IntegrationFact]
    public async Task ACodeForChosenProductsIsSavedListedAndNeverWidens()
    {
        var shop = await ShopAsync("coupon-products-save", "shiso");
        var (pickle, ghee) = await PickleAndGheeAsync(shop);
        var other = await factory.CreateFarmAsync("coupon-products-other");
        var theirs = await GroupOfAsync(await other.CreateProductAsync(await other.CreateCropAsync()));
        using var client = shop.Client;
        var panel = shop.Farm.Client;
        var day = Today.AddDays(1);
        var list = $"/api/v1/app/{shop.Farm.OrganizationId}/coupons?scope=shiso";

        async Task<JsonElement> Saved() => Assert.Single((await panel.GetExpectingOkAsync(Coupons)).EnumerateArray());
        async Task<JsonElement> Seen() => Assert.Single((await client.GetExpectingOkAsync(list)).GetProperty("coupons").EnumerateArray());

        async Task Patch(HttpStatusCode expected, string? appliesTo, params Guid[] products) => await panel.SendExpectingAsync(
            HttpMethod.Patch, $"{Coupons}/{(await Saved()).Id()}", Code("CHOSEN10", 10, appliesTo: appliesTo, products: products), expected);

        // A brand's own products, and at least one.
        await panel.PostExpectingAsync(Coupons, Code("CHOSEN10", 10, appliesTo: "some", products: [pickle.Group]), HttpStatusCode.BadRequest);
        await panel.PostExpectingAsync(Coupons, Code("CHOSEN10", 10, appliesTo: "only"), HttpStatusCode.BadRequest);
        await panel.PostExpectingAsync(Coupons, Code("CHOSEN10", 10, appliesTo: "only", products: [pickle.Group, theirs]), HttpStatusCode.BadRequest);
        Assert.Empty((await panel.GetExpectingOkAsync(Coupons)).EnumerateArray());

        // Without a choice it works on everything.
        await panel.PostExpectingAsync(Coupons, Code("CHOSEN10", 10), HttpStatusCode.NoContent);
        Assert.Equal(("all", 0), ((await Saved()).Text("appliesTo"), (await Saved()).GetProperty("products").GetArrayLength()));
        Assert.Equal(("all", 0), ((await Seen()).Text("appliesTo"), (await Seen()).GetProperty("productIds").GetArrayLength()));

        await Patch(HttpStatusCode.NoContent, "only", pickle.Group, ghee.Group, pickle.Group);
        Assert.Equal(["Ghee", "Pickle"], (await Saved()).GetProperty("products").EnumerateArray().Select(p => p.Text("name")));
        // The apps get the ids their baskets send.
        Assert.Equal(new[] { pickle.Size, ghee.Size }.Order(), (await Seen()).GetProperty("productIds").EnumerateArray().Select(p => p.GetGuid()).Order());

        // Nothing changes when a save is refused, or when an older page saves without the choice.
        await Patch(HttpStatusCode.BadRequest, "except", theirs);
        await Patch(HttpStatusCode.BadRequest, "only");
        await Patch(HttpStatusCode.NoContent, null);
        Assert.Equal(("only", 2), ((await Saved()).Text("appliesTo"), (await Saved()).GetProperty("products").GetArrayLength()));

        // Deleting its products leaves a code that works on nothing, and it can still be ended.
        await Patch(HttpStatusCode.NoContent, "only", pickle.Group);
        await IntegrationDatabase.ExecuteAsync("delete from public.products where id = @id", ("id", pickle.Size));
        await IntegrationDatabase.ExecuteAsync("delete from public.product_groups where id = @id", ("id", pickle.Group));
        Assert.Equal(("only", 0), ((await Saved()).Text("appliesTo"), (await Saved()).GetProperty("products").GetArrayLength()));
        await AssertCouponError(client, "/api/v1/app/quote", Basket(shop, day, "CHOSEN10", (ghee.Size, 1)), "products");
        await Patch(HttpStatusCode.NoContent, null);
        Assert.Equal("only", (await Saved()).Text("appliesTo"));

        await Patch(HttpStatusCode.NoContent, "all");
        var quote = await client.PostExpectingAsync("/api/v1/app/quote", Basket(shop, day, "CHOSEN10", (ghee.Size, 1)), HttpStatusCode.OK);
        Assert.Equal(70m, quote.GetProperty("discount").GetDecimal());

        await Patch(HttpStatusCode.NoContent, "except", ghee.Group);
        await panel.SendExpectingAsync(HttpMethod.Delete, $"{Coupons}/{(await Saved()).Id()}", null, HttpStatusCode.NoContent);
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.storefront_coupon_products where organization_id = @id", shop.Farm.OrganizationId));
    }

    [IntegrationFact]
    public async Task APrepaidPlanIsNotAChosenProduct()
    {
        var shop = await ShopAsync("coupon-products-plan", "shiso");
        var (pickle, _) = await PickleAndGheeAsync(shop);
        var variantId = await CreatePrepaidCardAsync(shop, price: 800m, deliveryFee: 25m);
        await ConnectRazorpayAsync(shop);
        await shop.Farm.Client.PostExpectingAsync(Coupons, Code("ONLYPICKLE", 10, appliesTo: "only", products: [pickle.Group]), HttpStatusCode.NoContent);
        await shop.Farm.Client.PostExpectingAsync(Coupons, Code("NOPICKLE", 10, appliesTo: "except", products: [pickle.Group]), HttpStatusCode.NoContent);
        using var client = shop.Client;

        await AssertCouponError(client, "/api/v1/app/prepaid-quote", PrepaidQuote(shop, variantId, 1, "ONLYPICKLE"), "products");
        var quote = await client.PostExpectingAsync("/api/v1/app/prepaid-quote", PrepaidQuote(shop, variantId, 1, "NOPICKLE"), HttpStatusCode.OK);
        Assert.Equal(80m, quote.GetProperty("discount").GetDecimal());
    }

    [IntegrationFact]
    public async Task ListReturnsOnlyActiveCouponsForThisFarmAndAppWithTheirRules()
    {
        if (!await RedemptionsReadyAsync() || !await MaxUsesPerUserReadyAsync())
        {
            return;
        }

        var shop = await ShopAsync("coupon-list", "shiso");
        var yesterday = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1);
        var nextWeek = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(7);
        await InsertCouponAsync(
            shop, "LISTED10", percent: 10, amount: null, publishShiso: true, publishBranded: false,
            minAmount: 200m, paymentMethod: "online", endsOn: nextWeek);
        await InsertCouponAsync(shop, "FLAT50", percent: null, amount: 50m, publishShiso: true, publishBranded: false);
        await InsertCouponAsync(shop, "OLD10", percent: 10, amount: null, publishShiso: true, publishBranded: false, endsOn: yesterday);
        await InsertCouponAsync(shop, "BRANDEDONLY", percent: 10, amount: null, publishShiso: false, publishBranded: true);
        await InsertCouponAsync(shop, "NEWONLY", percent: 10, amount: null, publishShiso: true, publishBranded: false, eligibility: "new");
        await InsertCouponAsync(shop, "EXISTING", percent: 10, amount: null, publishShiso: true, publishBranded: false, eligibility: "existing");
        await InsertCouponAsync(shop, "ONCE", percent: 10, amount: null, publishShiso: true, publishBranded: false, maxUses: 1);
        await InsertCouponAsync(shop, "ONCEEACH", percent: 10, amount: null, publishShiso: true, publishBranded: false, maxUsesPerUser: 1);
        var other = await factory.CreateFarmAsync("coupon-list-other");
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.storefront_coupons (
                organization_id, code, percent, amount, publish_shiso, publish_branded)
            values (@id, 'OTHERFARM', 10, null, true, false)
            """, ("id", other.OrganizationId));
        using var client = shop.Client;
        var url = $"/api/v1/app/{shop.Farm.OrganizationId}/coupons?scope=shiso";

        var before = await client.GetExpectingOkAsync(url);
        var codes = Codes(before);
        Assert.Equal(new[] { "FLAT50", "LISTED10", "NEWONLY", "ONCE", "ONCEEACH" }, codes);
        var listed = before.GetProperty("coupons").EnumerateArray().Single(c => c.Text("code") == "LISTED10");
        Assert.Equal(10, listed.GetProperty("percent").GetInt32());
        Assert.Equal(JsonValueKind.Null, listed.GetProperty("amount").ValueKind);
        Assert.Equal(200m, listed.GetProperty("minAmount").GetDecimal());
        Assert.Equal("online", listed.Text("paymentMethod"));
        Assert.Equal("all", listed.Text("customerEligibility"));
        Assert.Equal(nextWeek.ToString("yyyy-MM-dd"), listed.Text("endsOn"));

        // After placing orders, the farm-wide ONCE cap is used up and the once-per-customer
        // code drops for this customer (cash orders are unpaid, so new/existing rules stay).
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        await client.PostExpectingAsync(
            "/api/v1/app/checkout", Checkout(shop, day, 4, "cod", Guid.NewGuid(), "ONCE"), HttpStatusCode.Created);
        await client.PostExpectingAsync(
            "/api/v1/app/checkout", Checkout(shop, day, 4, "cod", Guid.NewGuid(), "ONCEEACH"), HttpStatusCode.Created);
        var after = Codes(await client.GetExpectingOkAsync(url));
        Assert.DoesNotContain("ONCE", after);
        Assert.DoesNotContain("ONCEEACH", after);
        Assert.Contains("FLAT50", after);
        Assert.DoesNotContain("OTHERFARM", after);

        // A second customer still sees the per-customer code but not the exhausted one.
        var second = await SecondCustomerAsync(shop);
        using var secondClient = second.Client;
        var secondCodes = Codes(await secondClient.GetExpectingOkAsync(url));
        Assert.Contains("ONCEEACH", secondCodes);
        Assert.DoesNotContain("ONCE", secondCodes);
    }

    [IntegrationFact]
    public async Task ListRequiresAScopeAndAnAppCustomer()
    {
        var shop = await ShopAsync("coupon-list-auth", "shiso");
        using var client = shop.Client;
        var org = shop.Farm.OrganizationId;

        using var noScope = await client.GetAsync($"/api/v1/app/{org}/coupons");
        await noScope.AssertStatusAsync(HttpStatusCode.BadRequest);

        using var anonymous = factory.CreateClient();
        using var unauthorized = await anonymous.GetAsync($"/api/v1/app/{org}/coupons?scope=shiso");
        await unauthorized.AssertStatusAsync(HttpStatusCode.Unauthorized);
    }

    /// <summary>Today where the test farm is.</summary>
    private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(330));

    private static IReadOnlyList<string> Codes(JsonElement body) =>
        body.GetProperty("coupons").EnumerateArray().Select(c => c.Text("code")).Order().ToList();

    private static async Task<bool> ReuseInactiveCodeReadyAsync()
    {
        await using var conn = await IntegrationDatabase.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select not exists (
                select 1
                from pg_indexes
                where schemaname = 'public'
                  and tablename = 'storefront_coupons'
                  and indexname = 'uq_storefront_coupons_code'
            )
            """;
        return await cmd.ExecuteScalarAsync() is true;
    }

    private static async Task AssertCouponError(HttpClient client, string path, object body, string code)
    {
        var problem = await client.PostExpectingAsync(path, body, HttpStatusCode.BadRequest);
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
        int? maxUsesPerUser = null,
        DateOnly? endsOn = null,
        DateOnly? startsOn = null)
    {
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.storefront_coupons (
                organization_id, code, percent, amount, publish_shiso, publish_branded,
                customer_eligibility, min_amount, payment_method, max_uses, max_uses_per_user, ends_on, starts_on)
            values (
                @org, @code, @percent, @amount, @shiso, @branded,
                @eligibility, @min_amount, @payment, @max_uses, @max_uses_per_user, @ends_on, @starts_on)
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
            ("max_uses_per_user", maxUsesPerUser),
            ("ends_on", endsOn),
            ("starts_on", startsOn));
    }

    private static async Task<bool> MaxUsesPerUserReadyAsync()
    {
        await using var conn = await IntegrationDatabase.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select exists (
                select 1 from information_schema.columns
                where table_schema = 'public'
                  and table_name = 'storefront_coupons'
                  and column_name = 'max_uses_per_user')
            """;
        return await cmd.ExecuteScalarAsync() is true;
    }

    private async Task<Shop> SecondCustomerAsync(Shop shop)
    {
        var email = $"coupon-b-{Guid.NewGuid():N}@example.com";
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        var phone = $"+919{Random.Shared.NextInt64(0, 1_000_000_000):000000000}";
        var appId = shop.Scope == "shiso" ? "shiso" : $"branded:{shop.Farm.OrganizationId:D}";
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.shiso_customers (user_id, name, phone, email)
            values (@id, 'Ravi Kumar', @phone, @email);
            insert into public.app_accounts (user_id, app_id)
            values (@id, @app);
            insert into public.app_customer_addresses (user_id, label, line1, city, pincode)
            values (@id, 'Home', '34 Lake Road', 'Bengaluru', '560001');
            """,
            ("id", userId),
            ("phone", phone),
            ("email", email),
            ("app", appId));
        var addressId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.app_customer_addresses where user_id = @id", userId);
        return new Shop(
            shop.Farm,
            factory.CreateClient(TestTokens.Issue(userId, email)),
            shop.ProductId,
            addressId,
            shop.Scope);
    }

    private async Task<Shop> ShopAsync(string label, string scope)
    {
        var farm = await factory.CreateFarmAsync(label);
        await ApiFactory.EnablePaymentsSandboxAsync(farm.OrganizationId);
        var cropId = await farm.CreateCropAsync();
        var productId = await farm.CreateProductAsync(cropId, "Amaranth", 100m);
        await IntegrationDatabase.ExecuteAsync("""
            update public.products
            set publish_shiso = true, publish_branded = true, tax_rate_percent = 5, price_includes_tax = false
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

        // Checkout only delivers to a pincode the farm has a delivery area for.
        await farm.AddDeliveryAreaAsync("560001");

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

    private const string Coupons = "/api/v1/storefront/coupons";

    private static object Code(
        string code, int? percent, decimal? amount = null, decimal? minAmount = null, decimal? maxDiscount = null,
        string? appliesTo = null, Guid[]? products = null) => new
    {
        code, percent, amount, minAmount, maxDiscount, appliesTo, productIds = products, publishShiso = true, publishBranded = false,
    };

    /// <summary>Pickle at 300 and ghee at 700, without tax.</summary>
    private static async Task<((Guid Size, Guid Group) Pickle, (Guid Size, Guid Group) Ghee)> PickleAndGheeAsync(Shop shop)
    {
        var ghee = await shop.Farm.CreateProductAsync(await shop.Farm.CreateCropAsync(), "Ghee", 700m);
        var (pickleGroup, gheeGroup) = (await GroupOfAsync(shop.ProductId), await GroupOfAsync(ghee));
        // The group first, because its sizes follow it.
        await IntegrationDatabase.ExecuteAsync("""
            update public.product_groups
            set name = case when id = @ghee then 'Ghee' else 'Pickle' end, publish_shiso = true
            where id in (@ghee, @pickle)
            """, ("ghee", gheeGroup), ("pickle", pickleGroup));
        await IntegrationDatabase.ExecuteAsync("""
            update public.products
            set publish_shiso = true, tax_rate_percent = 0, unit_price = case when id = @ghee then 700 else 300 end
            where id in (@ghee, @pickle)
            """, ("ghee", ghee), ("pickle", shop.ProductId));
        return ((shop.ProductId, pickleGroup), (ghee, gheeGroup));
    }

    private static Task<Guid> GroupOfAsync(Guid size) =>
        IntegrationDatabase.ScalarAsync<Guid>("select group_id from public.products where id = @id", size);

    private static object Basket(Shop shop, DateOnly day, string couponCode, params (Guid Size, int Quantity)[] lines) => new
    {
        scope = shop.Scope,
        organizationId = shop.Farm.OrganizationId,
        addressId = shop.AddressId,
        deliveryDate = day,
        couponCode,
        lines = lines.Select(l => new { productId = l.Size, quantity = l.Quantity }),
    };

    private static object Checkout(Shop shop, DateOnly day, string couponCode, params (Guid Size, int Quantity)[] lines) => new
    {
        scope = shop.Scope,
        organizationId = shop.Farm.OrganizationId,
        addressId = shop.AddressId,
        deliveryDate = day,
        couponCode,
        lines = lines.Select(l => new { productId = l.Size, quantity = l.Quantity }),
        method = "cod",
        clientRequestId = Guid.NewGuid(),
    };

    private static object PrepaidQuote(Shop shop, Guid variantId, int weekday, string? couponCode = null) => new
    {
        scope = shop.Scope,
        organizationId = shop.Farm.OrganizationId,
        variantId,
        addressId = shop.AddressId,
        deliveryWeekday = weekday,
        varieties = new[] { "Basil" },
        couponCode,
    };

    private static object PrepaidCheckout(
        Shop shop, Guid variantId, int weekday, Guid key, string? couponCode = null) => new
    {
        scope = shop.Scope,
        organizationId = shop.Farm.OrganizationId,
        variantId,
        addressId = shop.AddressId,
        deliveryWeekday = weekday,
        varieties = new[] { "Basil" },
        clientRequestId = key,
        method = "online",
        couponCode,
    };

    private static async Task<Guid> CreatePrepaidCardAsync(Shop shop, decimal price, decimal deliveryFee)
    {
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
        if (price != 800m)
        {
            await IntegrationDatabase.ExecuteAsync("""
                update public.customer_subscription_variants
                set price_total = @price
                where id = @id
                """, ("id", variantId), ("price", price));
        }

        await IntegrationDatabase.ExecuteAsync("""
            insert into public.customer_subscription_settings (
                organization_id, delivery_days_mode, delivery_weekdays, delivery_fee_mode, delivery_fee_custom_amount)
            values (@id, 'customer_picks', array[1, 3, 5]::smallint[], 'custom', @fee)
            """, ("id", shop.Farm.OrganizationId), ("fee", deliveryFee));
        return variantId;
    }

    private async Task ConnectRazorpayAsync(Shop shop)
    {
        var connected = await shop.Farm.Client.SendExpectingAsync(
            HttpMethod.Put,
            "/api/v1/integrations/razorpay",
            new { keyId = FakeRazorpayClient.NewKeyId(), keySecret = FakeRazorpayClient.ValidSecret },
            HttpStatusCode.OK);
        await RazorpayWebhook.ProveAsync(factory, shop.Farm.OrganizationId, connected);
    }

    private sealed record Shop(TestFarm Farm, HttpClient Client, Guid ProductId, Guid AddressId, string Scope);
}
