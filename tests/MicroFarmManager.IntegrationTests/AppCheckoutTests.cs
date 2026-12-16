using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MicroFarmManager.Api.Integrations;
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
        Assert.Equal(0m, quote.GetProperty("discount").GetDecimal());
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
        // Keys alone are enough to start checkout; the webhook confirms recording later.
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

        Assert.Equal("draft", placed.Text("status"));
        var hidden = await shop.Farm.Client.GetExpectingOkAsync("/api/v1/orders?view=open");
        Assert.DoesNotContain(hidden.EnumerateArray(), row => row.GetProperty("id").GetGuid() == orderId);

        var farmView = await shop.Farm.Client.GetExpectingOkAsync($"/api/v1/orders/{orderId}");
        Assert.Equal("app", farmView.Text("channel"));
        Assert.Equal("pending", farmView.Text("paymentStatus"));
        Assert.Equal("draft", farmView.Text("status"));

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
        Assert.Equal("confirmed", settled.Text("status"));
        var open = await shop.Farm.Client.GetExpectingOkAsync("/api/v1/orders?view=open");
        Assert.Contains(open.EnumerateArray(), row => row.GetProperty("id").GetGuid() == orderId);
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
        Assert.Empty(placed.GetProperty("subscriptionConfirmations").EnumerateArray());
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
        var confirmation = Assert.Single(settled.GetProperty("subscriptionConfirmations").EnumerateArray());
        Assert.Equal("awaiting_confirmation", confirmation.Text("status"));
        Assert.Equal(JsonValueKind.Null, confirmation.GetProperty("firstDeliveryDate").ValueKind);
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

    [IntegrationFact]
    public async Task PrepaidStopsShowOnAllFourScheduledDatesAfterConfirmation()
    {
        var shop = await ShopAsync("app-board", "shiso");
        using var client = shop.Client;
        var variantId = await IntegrationDatabase.ScalarAsync<Guid>("""
            with plan as (
                insert into public.customer_subscription_plans (organization_id, name)
                values (@id, 'Board weekly')
                returning id
            )
            insert into public.customer_subscription_variants (
                organization_id, plan_id, name, box_size_grams, deliveries_total, price_total)
            select @id, plan.id, 'Board box', 250, 4, 800 from plan
            returning id
            """, shop.Farm.OrganizationId);
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.customer_subscription_settings (
                organization_id, approval_required, delivery_days_mode, delivery_weekdays, delivery_fee_mode, delivery_fee_custom_amount)
            values (@id, true, 'customer_picks', array[1]::smallint[], 'custom', 0)
            """, ("id", shop.Farm.OrganizationId));

        var connected = await shop.Farm.Client.SendExpectingAsync(
            HttpMethod.Put,
            "/api/v1/integrations/razorpay",
            new { keyId = FakeRazorpayClient.NewKeyId(), keySecret = FakeRazorpayClient.ValidSecret },
            HttpStatusCode.OK);
        await RazorpayWebhook.ProveAsync(factory, shop.Farm.OrganizationId, connected);

        var placed = await client.PostExpectingAsync(
            "/api/v1/app/prepaid-checkout", Prepaid(shop, variantId, 1, Guid.NewGuid()), HttpStatusCode.Created);
        var orderId = placed.GetProperty("orderId").GetGuid();
        var razorpayOrderId = placed.GetProperty("payment").Text("razorpayOrderId");
        var paid = factory.Razorpay.PayOrder(razorpayOrderId);
        await client.PostExpectingAsync($"/api/v1/app/orders/{orderId}/payment/verify", new
        {
            razorpayOrderId,
            razorpayPaymentId = paid.Id,
            razorpaySignature = Sign(razorpayOrderId, paid.Id, FakeRazorpayClient.ValidSecret),
        }, HttpStatusCode.OK);

        Assert.Equal("awaiting_confirmation", await IntegrationDatabase.ScalarAsync<string>(
            "select status from public.customer_subscription_purchases where sales_order_id = @id", orderId));
        Assert.Equal("confirmed", await IntegrationDatabase.ScalarAsync<string>(
            "select status::text from public.sales_orders where id = @id", orderId));
        var placeholderDay = await IntegrationDatabase.ScalarAsync<DateOnly>(
            "select target_delivery_date from public.sales_orders where id = @id", orderId);

        var awaitingBoard = await shop.Farm.Client.GetExpectingOkAsync(
            $"/api/v1/deliveries?date={placeholderDay:yyyy-MM-dd}");
        Assert.DoesNotContain(
            awaitingBoard.EnumerateArray(),
            row => row.GetProperty("id").GetGuid() == orderId);

        var monday = placeholderDay;
        while (monday.DayOfWeek != DayOfWeek.Monday)
        {
            monday = monday.AddDays(1);
        }

        var purchaseId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.customer_subscription_purchases where sales_order_id = @id", orderId);
        await shop.Farm.Client.PostExpectingAsync(
            $"/api/v1/storefront/subscription-purchases/{purchaseId}/confirm",
            new { firstDeliveryDate = monday },
            HttpStatusCode.OK);

        Assert.Equal(monday, await IntegrationDatabase.ScalarAsync<DateOnly>(
            "select target_delivery_date from public.sales_orders where id = @id", orderId));

        var stillOffToday = await shop.Farm.Client.GetExpectingOkAsync(
            $"/api/v1/deliveries?date={placeholderDay:yyyy-MM-dd}");
        if (placeholderDay != monday)
        {
            Assert.DoesNotContain(
                stillOffToday.EnumerateArray(),
                row => row.GetProperty("id").GetGuid() == orderId);
        }

        var stopIds = new List<Guid>();
        for (var number = 1; number <= 4; number++)
        {
            var day = monday.AddDays((number - 1) * 7);
            var deliveryId = await IntegrationDatabase.ScalarAsync<Guid>("""
                select id from public.sales_orders
                where subscription_delivery_purchase_id = @id and subscription_delivery_number = @number
                """, ("id", purchaseId), ("number", number));
            stopIds.Add(deliveryId);
            var board = await shop.Farm.Client.GetExpectingOkAsync($"/api/v1/deliveries?date={day:yyyy-MM-dd}");
            Assert.Contains(board.EnumerateArray(), row => row.Id() == deliveryId);
            Assert.DoesNotContain(board.EnumerateArray(), row => row.Id() == orderId);
        }

        var openOrders = await shop.Farm.Client.GetExpectingOkAsync("/api/v1/orders?view=open");
        Assert.DoesNotContain(openOrders.EnumerateArray(), row => stopIds.Contains(row.Id()));
        var allOrders = await shop.Farm.Client.GetExpectingOkAsync("/api/v1/orders");
        Assert.DoesNotContain(allOrders.EnumerateArray(), row => stopIds.Contains(row.Id()));

        var scheduled = monday.AddDays(21);
        await IntegrationDatabase.ExecuteAsync("""
            update public.customer_subscription_purchases set next_delivery_date = @next where id = @id
            """, ("next", scheduled), ("id", purchaseId));

        async Task ChangeScheduleAsync(string action)
        {
            await client.PostExpectingAsync($"/api/v1/app/subscriptions/{purchaseId}",
                new { scope = "shiso", action }, HttpStatusCode.OK);
        }

        var shisoPlans = await client.GetExpectingOkAsync("/api/v1/app/subscriptions?scope=shiso");
        var shisoPlan = shisoPlans.GetProperty("farms").EnumerateArray()
            .Single(f => f.GetProperty("organizationId").GetGuid() == shop.Farm.OrganizationId)
            .GetProperty("subscriptions")[0];
        Assert.Equal("12 Lake Road", shisoPlan.GetProperty("deliveryAddress").Text("line1"));

        await ChangeScheduleAsync("skip");
        var skippedBoard = await shop.Farm.Client.GetExpectingOkAsync($"/api/v1/deliveries?date={scheduled:yyyy-MM-dd}");
        Assert.DoesNotContain(skippedBoard.EnumerateArray(), row => stopIds.Contains(row.Id()));
        var replacement = scheduled.AddDays(28);
        var replacementBoard = await shop.Farm.Client.GetExpectingOkAsync($"/api/v1/deliveries?date={replacement:yyyy-MM-dd}");
        Assert.Contains(replacementBoard.EnumerateArray(), row => row.Id() == stopIds[3]);

        await ChangeScheduleAsync("pause");
        var pausedBoard = await shop.Farm.Client.GetExpectingOkAsync($"/api/v1/deliveries?date={replacement:yyyy-MM-dd}");
        Assert.DoesNotContain(pausedBoard.EnumerateArray(), row => stopIds.Contains(row.Id()));
        await ChangeScheduleAsync("resume");
        var resumedBoard = await shop.Farm.Client.GetExpectingOkAsync($"/api/v1/deliveries?date={replacement:yyyy-MM-dd}");
        Assert.Contains(resumedBoard.EnumerateArray(), row => row.Id() == stopIds[3]);

        foreach (var stopId in stopIds)
        {
            await shop.Farm.Client.PostExpectingAsync($"/api/v1/orders/{stopId}/status",
                new { status = "in_preparation" }, HttpStatusCode.OK);
            await shop.Farm.Client.PostExpectingAsync($"/api/v1/orders/{stopId}/status",
                new { status = "packed" }, HttpStatusCode.OK);
            await shop.Farm.Client.PostExpectingAsync($"/api/v1/deliveries/{stopId}/deliver",
                new { }, HttpStatusCode.NoContent);
        }
        await shop.Farm.Client.PostExpectingAsync($"/api/v1/deliveries/{stopIds[0]}/deliver",
            new { }, HttpStatusCode.NoContent);
        Assert.True(await IntegrationDatabase.ScalarAsync<bool>("""
            select status = 'completed' and boxes_done = 4 and next_delivery_date is null
            from public.customer_subscription_purchases where id = @id
            """, purchaseId));
    }

    [IntegrationFact]
    public async Task MultiPlanStopShowsOnceAnyPlanIsConfirmed()
    {
        var shop = await ShopAsync("app-board-multi", "branded");
        using var client = shop.Client;
        var firstId = await IntegrationDatabase.ScalarAsync<Guid>("""
            insert into public.branded_subscription_plans
                (organization_id, name, box_size_grams, delivery_count, price, is_visible)
            values (@id, 'Single month', 100, 4, 999, true)
            returning id
            """, shop.Farm.OrganizationId);
        var secondId = await IntegrationDatabase.ScalarAsync<Guid>("""
            insert into public.branded_subscription_plans
                (organization_id, name, box_size_grams, delivery_count, price, is_visible)
            values (@id, 'Couple month', 200, 4, 1500, true)
            returning id
            """, shop.Farm.OrganizationId);
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.customer_subscription_settings (
                organization_id, approval_required, delivery_days_mode, delivery_weekdays)
            values (@id, true, 'farm_assigns', array[1]::smallint[])
            """, ("id", shop.Farm.OrganizationId));

        var connected = await shop.Farm.Client.SendExpectingAsync(
            HttpMethod.Put,
            "/api/v1/integrations/razorpay",
            new { keyId = FakeRazorpayClient.NewKeyId(), keySecret = FakeRazorpayClient.ValidSecret },
            HttpStatusCode.OK);
        await RazorpayWebhook.ProveAsync(factory, shop.Farm.OrganizationId, connected);

        var placed = await client.PostExpectingAsync(
            "/api/v1/app/prepaid-checkout",
            PrepaidPlans(shop, [(firstId, 1), (secondId, 1)], Guid.NewGuid()),
            HttpStatusCode.Created);
        var orderId = placed.GetProperty("orderId").GetGuid();
        var razorpayOrderId = placed.GetProperty("payment").Text("razorpayOrderId");
        var paid = factory.Razorpay.PayOrder(razorpayOrderId);
        await client.PostExpectingAsync($"/api/v1/app/orders/{orderId}/payment/verify", new
        {
            razorpayOrderId,
            razorpayPaymentId = paid.Id,
            razorpaySignature = Sign(razorpayOrderId, paid.Id, FakeRazorpayClient.ValidSecret),
        }, HttpStatusCode.OK);

        Assert.Equal(2L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.branded_subscription_purchases
            where sales_order_id = @id and status = 'awaiting_confirmation'
            """, orderId));
        var placeholderDay = await IntegrationDatabase.ScalarAsync<DateOnly>(
            "select target_delivery_date from public.sales_orders where id = @id", orderId);
        var awaitingBoard = await shop.Farm.Client.GetExpectingOkAsync(
            $"/api/v1/deliveries?date={placeholderDay:yyyy-MM-dd}");
        Assert.DoesNotContain(
            awaitingBoard.EnumerateArray(),
            row => row.GetProperty("id").GetGuid() == orderId);

        var monday = placeholderDay;
        while (monday.DayOfWeek != DayOfWeek.Monday)
        {
            monday = monday.AddDays(1);
        }

        var firstPurchaseId = await IntegrationDatabase.ScalarAsync<Guid>("""
            select id from public.branded_subscription_purchases
            where sales_order_id = @id and plan_id = @plan
            """, ("id", orderId), ("plan", firstId));
        await shop.Farm.Client.PostExpectingAsync(
            $"/api/v1/storefront/subscription-purchases/{firstPurchaseId}/confirm",
            new { firstDeliveryDate = monday },
            HttpStatusCode.OK);

        Assert.Equal("awaiting_confirmation", await IntegrationDatabase.ScalarAsync<string>("""
            select status from public.branded_subscription_purchases
            where sales_order_id = @id and plan_id = @plan
            """, ("id", orderId), ("plan", secondId)));
        Assert.Equal(monday, await IntegrationDatabase.ScalarAsync<DateOnly>(
            "select target_delivery_date from public.sales_orders where id = @id", orderId));

        var onDeliveryDay = await shop.Farm.Client.GetExpectingOkAsync(
            $"/api/v1/deliveries?date={monday:yyyy-MM-dd}");
        var firstDeliveryId = await IntegrationDatabase.ScalarAsync<Guid>("""
            select id from public.sales_orders
            where subscription_delivery_purchase_id = @id and subscription_delivery_number = 1
            """, firstPurchaseId);
        Assert.Contains(
            onDeliveryDay.EnumerateArray(),
            row => row.GetProperty("id").GetGuid() == firstDeliveryId);
    }

    [IntegrationFact]
    public async Task ASecondPayReusesTheUnpaidOrderAndANewPriceCancelsIt()
    {
        var shop = await ShopAsync("app-retry", "branded");
        using var client = shop.Client;
        var planId = await IntegrationDatabase.ScalarAsync<Guid>("""
            insert into public.branded_subscription_plans
                (organization_id, name, box_size_grams, delivery_count, price, is_visible)
            values (@id, 'Single month', 100, 4, 999, true)
            returning id
            """, shop.Farm.OrganizationId);
        var connected = await shop.Farm.Client.SendExpectingAsync(
            HttpMethod.Put,
            "/api/v1/integrations/razorpay",
            new { keyId = FakeRazorpayClient.NewKeyId(), keySecret = FakeRazorpayClient.ValidSecret },
            HttpStatusCode.OK);
        await RazorpayWebhook.ProveAsync(factory, shop.Farm.OrganizationId, connected);

        var first = await client.PostExpectingAsync("/api/v1/app/prepaid-checkout", Prepaid(shop, planId, null, Guid.NewGuid()), HttpStatusCode.Created);
        var orderId = first.GetProperty("orderId").GetGuid();
        Assert.Equal("draft", first.Text("status"));
        Assert.Equal(99900L, first.GetProperty("payment").GetProperty("amountMinor").GetInt64());
        var again = await client.PostExpectingAsync("/api/v1/app/prepaid-checkout", Prepaid(shop, planId, null, Guid.NewGuid()), HttpStatusCode.OK);
        Assert.Equal(orderId, again.GetProperty("orderId").GetGuid());
        Assert.Equal(first.GetProperty("payment").Text("razorpayOrderId"), again.GetProperty("payment").Text("razorpayOrderId"));

        await IntegrationDatabase.ExecuteAsync(
            "update public.branded_subscription_plans set price = 1099 where id = @id", ("id", planId));
        var repriced = await client.PostExpectingAsync("/api/v1/app/prepaid-checkout", Prepaid(shop, planId, null, Guid.NewGuid()), HttpStatusCode.Created);
        Assert.NotEqual(orderId, repriced.GetProperty("orderId").GetGuid());
        Assert.Equal(109900L, repriced.GetProperty("payment").GetProperty("amountMinor").GetInt64());
        Assert.Equal("cancelled", await IntegrationDatabase.ScalarAsync<string>(
            "select status::text from public.sales_orders where id = @id", orderId));
    }

    [IntegrationFact]
    public async Task TwoPlansPayOnceAndEachGetsAPurchase()
    {
        var shop = await ShopAsync("app-multi", "branded");
        using var client = shop.Client;
        var firstId = await IntegrationDatabase.ScalarAsync<Guid>("""
            insert into public.branded_subscription_plans
                (organization_id, name, box_size_grams, delivery_count, price, is_visible)
            values (@id, 'Single month', 100, 4, 999, true)
            returning id
            """, shop.Farm.OrganizationId);
        var secondId = await IntegrationDatabase.ScalarAsync<Guid>("""
            insert into public.branded_subscription_plans
                (organization_id, name, box_size_grams, delivery_count, price, is_visible)
            values (@id, 'Couple month', 200, 4, 1500, true)
            returning id
            """, shop.Farm.OrganizationId);
        var connected = await shop.Farm.Client.SendExpectingAsync(
            HttpMethod.Put,
            "/api/v1/integrations/razorpay",
            new { keyId = FakeRazorpayClient.NewKeyId(), keySecret = FakeRazorpayClient.ValidSecret },
            HttpStatusCode.OK);
        await RazorpayWebhook.ProveAsync(factory, shop.Farm.OrganizationId, connected);

        var quote = await client.PostExpectingAsync(
            "/api/v1/app/prepaid-quote",
            PrepaidPlans(shop, [(firstId, 1), (secondId, 1)]),
            HttpStatusCode.OK);
        Assert.Equal(2499m, quote.GetProperty("subtotal").GetDecimal());
        Assert.Equal(2499m, quote.GetProperty("total").GetDecimal());

        var key = Guid.NewGuid();
        var first = await client.PostExpectingAsync(
            "/api/v1/app/prepaid-checkout",
            PrepaidPlans(shop, [(firstId, 1), (secondId, 1)], key),
            HttpStatusCode.Created);
        var orderId = first.GetProperty("orderId").GetGuid();
        Assert.Equal(249900L, first.GetProperty("payment").GetProperty("amountMinor").GetInt64());

        var again = await client.PostExpectingAsync(
            "/api/v1/app/prepaid-checkout",
            PrepaidPlans(shop, [(firstId, 1), (secondId, 1)], Guid.NewGuid()),
            HttpStatusCode.OK);
        Assert.Equal(orderId, again.GetProperty("orderId").GetGuid());

        var razorpayOrderId = first.GetProperty("payment").Text("razorpayOrderId");
        var paid = factory.Razorpay.PayOrder(razorpayOrderId);
        await client.PostExpectingAsync($"/api/v1/app/orders/{orderId}/payment/verify", new
        {
            razorpayOrderId,
            razorpayPaymentId = paid.Id,
            razorpaySignature = Sign(razorpayOrderId, paid.Id, FakeRazorpayClient.ValidSecret),
        }, HttpStatusCode.OK);

        Assert.Equal(2L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.branded_subscription_purchases where sales_order_id = @id
            """, orderId));
        Assert.Equal(999m, await IntegrationDatabase.ScalarAsync<decimal>("""
            select paid_amount from public.branded_subscription_purchases
            where sales_order_id = @id and plan_id = @plan
            """, ("id", orderId), ("plan", firstId)));
        Assert.Equal(1500m, await IntegrationDatabase.ScalarAsync<decimal>("""
            select paid_amount from public.branded_subscription_purchases
            where sales_order_id = @id and plan_id = @plan
            """, ("id", orderId), ("plan", secondId)));
        Assert.Equal(2L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.branded_subscription_purchases
            where sales_order_id = @id and sales_order_line_id is not null
            """, orderId));

        var single = await client.PostExpectingAsync(
            "/api/v1/app/prepaid-checkout",
            Prepaid(shop, firstId, null, Guid.NewGuid()),
            HttpStatusCode.Created);
        Assert.Equal(99900L, single.GetProperty("payment").GetProperty("amountMinor").GetInt64());
    }

    [IntegrationFact]
    public async Task AnAuthorizedPaymentWaitsAndAShortCaptureDoesNotStartThePlan()
    {
        var shop = await ShopAsync("app-edge", "branded");
        using var client = shop.Client;
        var planId = await IntegrationDatabase.ScalarAsync<Guid>("""
            insert into public.branded_subscription_plans
                (organization_id, name, box_size_grams, delivery_count, price, is_visible)
            values (@id, 'Couple month', 200, 4, 1500, true)
            returning id
            """, shop.Farm.OrganizationId);
        var connected = await shop.Farm.Client.SendExpectingAsync(
            HttpMethod.Put,
            "/api/v1/integrations/razorpay",
            new { keyId = FakeRazorpayClient.NewKeyId(), keySecret = FakeRazorpayClient.ValidSecret },
            HttpStatusCode.OK);
        await RazorpayWebhook.ProveAsync(factory, shop.Farm.OrganizationId, connected);
        var placed = await client.PostExpectingAsync("/api/v1/app/prepaid-checkout", Prepaid(shop, planId, null, Guid.NewGuid()), HttpStatusCode.Created);
        var orderId = placed.GetProperty("orderId").GetGuid();
        var razorpayOrderId = placed.GetProperty("payment").Text("razorpayOrderId");

        factory.Razorpay.AuthorizeOrder(razorpayOrderId);
        await client.PostExpectingAsync($"/api/v1/app/orders/{orderId}/payment/verify", new
        {
            razorpayOrderId,
            razorpayPaymentId = "pay_authorized",
            razorpaySignature = Sign(razorpayOrderId, "pay_authorized", FakeRazorpayClient.ValidSecret),
        }, HttpStatusCode.Accepted);
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.branded_subscription_purchases where sales_order_id = @id", orderId));

        var shortPay = factory.Razorpay.PayOrderShort(razorpayOrderId);
        await client.PostExpectingAsync($"/api/v1/app/orders/{orderId}/payment/verify", new
        {
            razorpayOrderId,
            razorpayPaymentId = shortPay.Id,
            razorpaySignature = Sign(razorpayOrderId, shortPay.Id, FakeRazorpayClient.ValidSecret),
        }, HttpStatusCode.Conflict);
        Assert.Equal("draft", await IntegrationDatabase.ScalarAsync<string>(
            "select status::text from public.sales_orders where id = @id", orderId));
    }

    [IntegrationFact]
    public async Task PrepaidActivatesOnPaymentWhenApprovalIsOff()
    {
        var shop = await ShopAsync("app-auto", "branded");
        using var client = shop.Client;
        var planId = await IntegrationDatabase.ScalarAsync<Guid>("""
            insert into public.branded_subscription_plans
                (organization_id, name, box_size_grams, delivery_count, price, is_visible)
            values (@id, 'Auto month', 100, 4, 999, true)
            returning id
            """, shop.Farm.OrganizationId);
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.customer_subscription_settings (
                organization_id, approval_required, delivery_days_mode, delivery_weekdays)
            values (@id, false, 'farm_assigns', array[1]::smallint[])
            """, ("id", shop.Farm.OrganizationId));
        var connected = await shop.Farm.Client.SendExpectingAsync(
            HttpMethod.Put,
            "/api/v1/integrations/razorpay",
            new { keyId = FakeRazorpayClient.NewKeyId(), keySecret = FakeRazorpayClient.ValidSecret },
            HttpStatusCode.OK);
        await RazorpayWebhook.ProveAsync(factory, shop.Farm.OrganizationId, connected);

        var placed = await client.PostExpectingAsync(
            "/api/v1/app/prepaid-checkout", Prepaid(shop, planId, null, Guid.NewGuid()), HttpStatusCode.Created);
        var orderId = placed.GetProperty("orderId").GetGuid();
        var razorpayOrderId = placed.GetProperty("payment").Text("razorpayOrderId");
        var paid = factory.Razorpay.PayOrder(razorpayOrderId);
        var settled = await client.PostExpectingAsync($"/api/v1/app/orders/{orderId}/payment/verify", new
        {
            razorpayOrderId,
            razorpayPaymentId = paid.Id,
            razorpaySignature = Sign(razorpayOrderId, paid.Id, FakeRazorpayClient.ValidSecret),
        }, HttpStatusCode.OK);

        Assert.Equal("active", await IntegrationDatabase.ScalarAsync<string>(
            "select status from public.branded_subscription_purchases where sales_order_id = @id", orderId));
        var firstDate = await IntegrationDatabase.ScalarAsync<DateOnly>(
            "select first_delivery_date from public.branded_subscription_purchases where sales_order_id = @id", orderId);
        var confirmation = Assert.Single(settled.GetProperty("subscriptionConfirmations").EnumerateArray());
        Assert.Equal(planId, confirmation.GetProperty("planId").GetGuid());
        Assert.Equal("active", confirmation.Text("status"));
        Assert.Equal(firstDate, confirmation.GetProperty("firstDeliveryDate").Deserialize<DateOnly>());
        Assert.Equal(DayOfWeek.Monday, firstDate.DayOfWeek);
        Assert.False(await IntegrationDatabase.ScalarAsync<bool>(
            "select confirmed_at is null from public.branded_subscription_purchases where sales_order_id = @id", orderId));
        Assert.Equal(firstDate, await IntegrationDatabase.ScalarAsync<DateOnly>(
            "select target_delivery_date from public.sales_orders where id = @id", orderId));

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        if (firstDate != today)
        {
            var boardToday = await shop.Farm.Client.GetExpectingOkAsync(
                $"/api/v1/deliveries?date={today:yyyy-MM-dd}");
            Assert.DoesNotContain(
                boardToday.EnumerateArray(),
                row => row.GetProperty("id").GetGuid() == orderId);
        }

        var purchaseId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.branded_subscription_purchases where sales_order_id = @id", orderId);
        Assert.Equal(4L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.sales_orders where subscription_delivery_purchase_id = @id", purchaseId));

        var boardFirst = await shop.Farm.Client.GetExpectingOkAsync(
            $"/api/v1/deliveries?date={firstDate:yyyy-MM-dd}");
        var firstDeliveryId = await IntegrationDatabase.ScalarAsync<Guid>("""
            select id from public.sales_orders
            where subscription_delivery_purchase_id = @id and subscription_delivery_number = 1
            """, purchaseId);
        Assert.Contains(
            boardFirst.EnumerateArray(),
            row => row.GetProperty("id").GetGuid() == firstDeliveryId);

        var openOrders = await shop.Farm.Client.GetExpectingOkAsync("/api/v1/orders?view=open");
        Assert.DoesNotContain(openOrders.EnumerateArray(), row => row.GetProperty("id").GetGuid() == firstDeliveryId);
        var allOrders = await shop.Farm.Client.GetExpectingOkAsync("/api/v1/orders");
        Assert.DoesNotContain(allOrders.EnumerateArray(), row => row.GetProperty("id").GetGuid() == firstDeliveryId);

        var schedule = await shop.Farm.Client.GetExpectingOkAsync(
            $"/api/v1/storefront/subscription-purchases/{purchaseId}/deliveries");
        var deliveries = schedule.GetProperty("deliveries").EnumerateArray().ToList();
        Assert.Equal(4, deliveries.Count);
        Assert.All(deliveries, d => Assert.Equal("scheduled", d.GetProperty("status").GetString()));

        var secondDate = firstDate.AddDays(7).ToString("yyyy-MM-dd");
        var afterSkip = await shop.Farm.Client.PostExpectingAsync(
            $"/api/v1/storefront/subscription-purchases/{purchaseId}/actions",
            new { action = "skip", deliveryDate = secondDate },
            HttpStatusCode.OK);
        Assert.Contains(
            afterSkip.GetProperty("deliveries").EnumerateArray(),
            d => d.GetProperty("date").GetString() == secondDate && d.GetProperty("status").GetString() == "skipped");

        var afterPause = await shop.Farm.Client.PostExpectingAsync(
            $"/api/v1/storefront/subscription-purchases/{purchaseId}/actions",
            new { action = "pause" },
            HttpStatusCode.OK);
        Assert.Equal("paused", afterPause.GetProperty("status").GetString());
        Assert.Contains(
            afterPause.GetProperty("deliveries").EnumerateArray(),
            d => d.GetProperty("status").GetString() == "paused");

        var afterResume = await shop.Farm.Client.PostExpectingAsync(
            $"/api/v1/storefront/subscription-purchases/{purchaseId}/actions",
            new { action = "resume" },
            HttpStatusCode.OK);
        Assert.Equal("active", afterResume.GetProperty("status").GetString());
        Assert.DoesNotContain(
            afterResume.GetProperty("deliveries").EnumerateArray(),
            d => d.GetProperty("status").GetString() == "paused");
    }

    [IntegrationFact]
    public async Task PlanCardKeepsTheOrderAddressAfterSavedAddressesAreDeleted()
    {
        var shop = await ShopAsync("app-plan-address", "branded");
        using var client = shop.Client;
        var planId = await IntegrationDatabase.ScalarAsync<Guid>("""
            insert into public.branded_subscription_plans
                (organization_id, name, box_size_grams, delivery_count, price, is_visible)
            values (@id, 'Address month', 100, 4, 999, true)
            returning id
            """, shop.Farm.OrganizationId);
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.customer_subscription_settings (
                organization_id, approval_required, delivery_days_mode, delivery_weekdays)
            values (@id, false, 'farm_assigns', array[1]::smallint[])
            """, ("id", shop.Farm.OrganizationId));
        var connected = await shop.Farm.Client.SendExpectingAsync(
            HttpMethod.Put,
            "/api/v1/integrations/razorpay",
            new { keyId = FakeRazorpayClient.NewKeyId(), keySecret = FakeRazorpayClient.ValidSecret },
            HttpStatusCode.OK);
        await RazorpayWebhook.ProveAsync(factory, shop.Farm.OrganizationId, connected);

        var placed = await client.PostExpectingAsync(
            "/api/v1/app/prepaid-checkout", Prepaid(shop, planId, null, Guid.NewGuid()), HttpStatusCode.Created);
        var orderId = placed.GetProperty("orderId").GetGuid();
        var razorpayOrderId = placed.GetProperty("payment").Text("razorpayOrderId");
        var paid = factory.Razorpay.PayOrder(razorpayOrderId);
        await client.PostExpectingAsync($"/api/v1/app/orders/{orderId}/payment/verify", new
        {
            razorpayOrderId,
            razorpayPaymentId = paid.Id,
            razorpaySignature = Sign(razorpayOrderId, paid.Id, FakeRazorpayClient.ValidSecret),
        }, HttpStatusCode.OK);
        var purchaseId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.branded_subscription_purchases where sales_order_id = @id", orderId);

        var listUrl = $"/api/v1/app/subscriptions?scope=branded&organizationId={shop.Farm.OrganizationId:D}";
        var before = await client.GetExpectingOkAsync(listUrl);
        var ordered = Assert.Single(before.GetProperty("subscriptions").EnumerateArray()).GetProperty("deliveryAddress");
        Assert.Equal("12 Lake Road", ordered.Text("line1"));
        Assert.Equal("Bengaluru", ordered.Text("city"));
        Assert.Equal("560001", ordered.Text("postalCode"));

        // The household deletes every saved address and the farm's customer record moves elsewhere.
        await IntegrationDatabase.ExecuteAsync("""
            delete from public.app_customer_address_defaults where address_id = @address;
            delete from public.app_customer_addresses where id = @address;
            update public.customers
               set delivery_address_line1 = '99 Other Street', delivery_postal_code = '560099'
             where id = (select customer_id from public.branded_subscription_purchases where id = @purchase);
            """, ("address", shop.AddressId), ("purchase", purchaseId));

        var after = await client.GetExpectingOkAsync(listUrl);
        var kept = Assert.Single(after.GetProperty("subscriptions").EnumerateArray()).GetProperty("deliveryAddress");
        Assert.Equal("12 Lake Road", kept.Text("line1"));
        Assert.Equal("560001", kept.Text("postalCode"));

        await IntegrationDatabase.ExecuteAsync("""
            update public.branded_subscription_purchases
               set next_delivery_date = (current_date + 21)
             where id = @id
            """, ("id", purchaseId));
        var paused = await client.PostExpectingAsync(
            $"/api/v1/app/subscriptions/{purchaseId}",
            new { scope = "branded", organizationId = shop.Farm.OrganizationId, action = "pause" },
            HttpStatusCode.OK);
        Assert.Equal("12 Lake Road", paused.GetProperty("deliveryAddress").Text("line1"));
    }

    [IntegrationFact]
    public async Task TheWebhookStartsThePlanAndACancelledOrderDoesNot()
    {
        var shop = await ShopAsync("app-webhook", "branded");
        using var client = shop.Client;
        var planId = await IntegrationDatabase.ScalarAsync<Guid>("""
            insert into public.branded_subscription_plans
                (organization_id, name, box_size_grams, delivery_count, price, is_visible)
            values (@id, 'Family month', 300, 4, 2000, true)
            returning id
            """, shop.Farm.OrganizationId);
        var connected = await shop.Farm.Client.SendExpectingAsync(
            HttpMethod.Put,
            "/api/v1/integrations/razorpay",
            new { keyId = FakeRazorpayClient.NewKeyId(), keySecret = FakeRazorpayClient.ValidSecret },
            HttpStatusCode.OK);
        await RazorpayWebhook.ProveAsync(factory, shop.Farm.OrganizationId, connected);
        var placed = await client.PostExpectingAsync("/api/v1/app/prepaid-checkout", Prepaid(shop, planId, null, Guid.NewGuid()), HttpStatusCode.Created);
        var orderId = placed.GetProperty("orderId").GetGuid();
        var razorpayOrderId = placed.GetProperty("payment").Text("razorpayOrderId");
        var paid = factory.Razorpay.PayOrder(razorpayOrderId, "upi");
        await PostCapturedAsync(shop.Farm.OrganizationId, connected, razorpayOrderId, paid);
        Assert.Equal("awaiting_confirmation", await IntegrationDatabase.ScalarAsync<string>(
            "select status from public.branded_subscription_purchases where sales_order_id = @id", orderId));
        Assert.Equal("confirmed", await IntegrationDatabase.ScalarAsync<string>(
            "select status::text from public.sales_orders where id = @id", orderId));

        var second = await client.PostExpectingAsync("/api/v1/app/prepaid-checkout", Prepaid(shop, planId, null, Guid.NewGuid()), HttpStatusCode.Created);
        var cancelledId = second.GetProperty("orderId").GetGuid();
        var cancelledRazorpay = second.GetProperty("payment").Text("razorpayOrderId");
        await IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set status = 'cancelled' where id = @id", ("id", cancelledId));
        var late = factory.Razorpay.PayOrder(cancelledRazorpay, "upi");
        await PostCapturedAsync(shop.Farm.OrganizationId, connected, cancelledRazorpay, late);
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.branded_subscription_purchases where sales_order_id = @id", cancelledId));
        Assert.Equal("cancelled", await IntegrationDatabase.ScalarAsync<string>(
            "select status::text from public.sales_orders where id = @id", cancelledId));
    }

    [IntegrationFact]
    public async Task QuoteAndCheckoutRefuseAnAddressTheFarmDoesNotDeliverTo()
    {
        var shop = await ShopAsync("app-cover", "shiso");
        using var client = shop.Client;
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        await client.PostExpectingAsync("/api/v1/app/quote", Basket(shop, day, 4), HttpStatusCode.OK);

        await IntegrationDatabase.ExecuteAsync(
            "update public.app_customer_addresses set pincode = '560099' where id = @id", ("id", shop.AddressId));
        var quote = await client.PostExpectingAsync("/api/v1/app/quote", Basket(shop, day, 4), HttpStatusCode.Conflict);
        Assert.Equal("Not delivered here", quote.Text("title"));
        Assert.Equal("pincode_not_covered", quote.Text("code"));
        Assert.Contains("does not deliver to 560099", quote.Text("detail"), StringComparison.Ordinal);

        var checkout = await client.PostExpectingAsync(
            "/api/v1/app/checkout", Checkout(shop, day, 4, "cod", Guid.NewGuid()), HttpStatusCode.Conflict);
        Assert.Equal("pincode_not_covered", checkout.Text("code"));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.sales_orders where organization_id = @id", shop.Farm.OrganizationId));

        await IntegrationDatabase.ExecuteAsync(
            "update public.app_customer_addresses set pincode = '560001' where id = @id", ("id", shop.AddressId));
        await IntegrationDatabase.ExecuteAsync(
            "update public.delivery_zones set is_active = false where organization_id = @id", ("id", shop.Farm.OrganizationId));
        var inactive = await client.PostExpectingAsync("/api/v1/app/quote", Basket(shop, day, 4), HttpStatusCode.Conflict);
        Assert.Equal("no_delivery_areas", inactive.Text("code"));
    }

    [IntegrationFact]
    public async Task QuoteAndCheckoutRefuseADayTheAreaDoesNotDeliverOnOrAfterItsCutoff()
    {
        var shop = await ShopAsync("app-days", "shiso");
        using var client = shop.Client;
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);

        var otherDay = (short)(((int)day.DayOfWeek + 1) % 7);
        await IntegrationDatabase.ExecuteAsync(
            "update public.delivery_zones set delivery_days = array[@d]::smallint[] where organization_id = @id",
            ("d", otherDay), ("id", shop.Farm.OrganizationId));
        var wrongDay = await client.PostExpectingAsync("/api/v1/app/quote", Basket(shop, day, 4), HttpStatusCode.Conflict);
        Assert.Equal("delivery_day_not_available", wrongDay.Text("code"));
        var checkout = await client.PostExpectingAsync(
            "/api/v1/app/checkout", Checkout(shop, day, 4, "cod", Guid.NewGuid()), HttpStatusCode.Conflict);
        Assert.Equal("delivery_day_not_available", checkout.Text("code"));

        await IntegrationDatabase.ExecuteAsync(
            "update public.delivery_zones set delivery_days = '{}', cutoff_days_before = 7 where organization_id = @id",
            ("id", shop.Farm.OrganizationId));
        var closed = await client.PostExpectingAsync("/api/v1/app/quote", Basket(shop, day, 4), HttpStatusCode.Conflict);
        Assert.Equal("delivery_day_not_available", closed.Text("code"));

        await IntegrationDatabase.ExecuteAsync(
            "update public.delivery_zones set delivery_days = array[@d]::smallint[], cutoff_days_before = 0 where organization_id = @id",
            ("d", (short)day.DayOfWeek), ("id", shop.Farm.OrganizationId));
        await client.PostExpectingAsync("/api/v1/app/quote", Basket(shop, day, 4), HttpStatusCode.OK);
    }

    [IntegrationFact]
    public async Task PrepaidCardRefusesAnAddressTheFarmDoesNotDeliverTo()
    {
        var shop = await ShopAsync("app-card-cover", "branded");
        using var client = shop.Client;
        var planId = await IntegrationDatabase.ScalarAsync<Guid>("""
            insert into public.branded_subscription_plans
                (organization_id, name, box_size_grams, delivery_count, price, is_visible)
            values (@id, 'Single month', 100, 4, 999, true)
            returning id
            """, shop.Farm.OrganizationId);
        await client.PostExpectingAsync(
            "/api/v1/app/prepaid-quote", PrepaidPlans(shop, [(planId, 1)]), HttpStatusCode.OK);

        await IntegrationDatabase.ExecuteAsync(
            "update public.app_customer_addresses set pincode = '560099' where id = @id", ("id", shop.AddressId));
        var quote = await client.PostExpectingAsync(
            "/api/v1/app/prepaid-quote", PrepaidPlans(shop, [(planId, 1)]), HttpStatusCode.Conflict);
        Assert.Equal("Not delivered here", quote.Text("title"));
        Assert.Equal("pincode_not_covered", quote.Text("code"));
        var checkout = await client.PostExpectingAsync(
            "/api/v1/app/prepaid-checkout", Prepaid(shop, planId, null, Guid.NewGuid()), HttpStatusCode.Conflict);
        Assert.Equal("pincode_not_covered", checkout.Text("code"));
    }

    [IntegrationFact]
    public async Task PayOnDeliveryIsCollectedOnceOnTheFirstStop()
    {
        var shop = await ShopAsync("app-cod-first", "shiso");
        using var client = shop.Client;
        var (planId, variantId) = await CodCardAsync(shop);
        await shop.Farm.Client.SendExpectingAsync(
            HttpMethod.Put,
            $"/api/v1/customer-subscriptions/plans/{planId}/payment-methods",
            new { methods = new[] { "cod" } },
            HttpStatusCode.NoContent);

        var catalog = await shop.Farm.Client.GetExpectingOkAsync("/api/v1/customer-subscriptions/plans");
        var listedPlan = Assert.Single(catalog.GetProperty("plans").EnumerateArray());
        Assert.Equal("cod", Assert.Single(listedPlan.GetProperty("paymentMethods").EnumerateArray()).GetString());

        var quote = await client.PostExpectingAsync("/api/v1/app/prepaid-quote", new
        {
            scope = "shiso",
            organizationId = shop.Farm.OrganizationId,
            variantId,
            addressId = shop.AddressId,
        }, HttpStatusCode.OK);
        Assert.True(quote.GetProperty("cod").GetBoolean());
        Assert.False(quote.GetProperty("online").GetBoolean());

        await client.PostExpectingAsync(
            "/api/v1/app/prepaid-checkout", Prepaid(shop, variantId, null, Guid.NewGuid()), HttpStatusCode.Conflict);

        var placed = await client.PostExpectingAsync(
            "/api/v1/app/prepaid-checkout", PrepaidCod(shop, variantId), HttpStatusCode.Created);
        var orderId = placed.GetProperty("orderId").GetGuid();
        Assert.Equal("cod", placed.Text("method"));
        Assert.Equal("confirmed", placed.Text("status"));
        Assert.Equal("pending", placed.Text("paymentStatus"));
        Assert.Equal(JsonValueKind.Null, placed.GetProperty("payment").ValueKind);
        var total = placed.GetProperty("total").GetDecimal();
        var purchaseId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.customer_subscription_purchases where sales_order_id = @id", orderId);

        var first = await StopAsync(purchaseId, 1);
        var second = await StopAsync(purchaseId, 2);
        var due = await BoardRowAsync(shop, first);
        Assert.Equal(total, due.GetProperty("totalAmount").GetDecimal());
        Assert.Equal("pending", due.Text("paymentStatus"));
        Assert.True(due.GetProperty("planPayment").GetBoolean());
        var later = await BoardRowAsync(shop, second);
        Assert.Equal(0m, later.GetProperty("totalAmount").GetDecimal());
        Assert.False(later.GetProperty("planPayment").GetBoolean());

        // Skipping the first box moves the money to the next one.
        var firstDate = due.GetProperty("targetDeliveryDate").GetString()!;
        await shop.Farm.Client.PostExpectingAsync(
            $"/api/v1/storefront/subscription-purchases/{purchaseId}/actions",
            new { action = "skip", deliveryDate = firstDate },
            HttpStatusCode.OK);
        var moved = await BoardRowAsync(shop, first);
        Assert.NotEqual(firstDate, moved.GetProperty("targetDeliveryDate").GetString());
        Assert.Equal(total, moved.GetProperty("totalAmount").GetDecimal());

        await IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set status = 'packed' where id = @id", ("id", first));
        await shop.Farm.Client.PostExpectingAsync(
            $"/api/v1/deliveries/{first}/payments", new { amount = total, method = "cash" }, HttpStatusCode.OK);

        var paid = await BoardRowAsync(shop, first);
        Assert.Equal("paid", paid.Text("paymentStatus"));
        Assert.Equal(total, paid.GetProperty("amountPaid").GetDecimal());
        Assert.Equal("paid", await IntegrationDatabase.ScalarAsync<string>(
            "select payment_status::text from public.sales_orders where id = @id", orderId));
        Assert.Equal("paid", await IntegrationDatabase.ScalarAsync<string>(
            "select payment_status from public.customer_subscription_purchases where id = @id", purchaseId));
    }

    [IntegrationFact]
    public async Task UnpaidFirstBoxHoldsLaterDeliveriesUntilMarkedPaid()
    {
        var shop = await ShopAsync("app-cod-hold", "shiso");
        using var client = shop.Client;
        var (_, variantId) = await CodCardAsync(shop);
        await shop.Farm.Client.SendExpectingAsync(
            HttpMethod.Put,
            "/api/v1/customer-subscriptions/payment-methods",
            new { methods = new[] { "online", "cod" } },
            HttpStatusCode.NoContent);

        var placed = await client.PostExpectingAsync(
            "/api/v1/app/prepaid-checkout", PrepaidCod(shop, variantId), HttpStatusCode.Created);
        var orderId = placed.GetProperty("orderId").GetGuid();
        var total = placed.GetProperty("total").GetDecimal();
        var purchaseId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.customer_subscription_purchases where sales_order_id = @id", orderId);
        var first = await StopAsync(purchaseId, 1);
        await IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set status = 'packed' where id = @id", ("id", first));
        await shop.Farm.Client.SendExpectingAsync(
            HttpMethod.Post, $"/api/v1/deliveries/{first}/deliver", new { }, HttpStatusCode.NoContent);

        const string hiddenStops = """
            select count(*) from public.sales_orders
            where subscription_delivery_purchase_id = @id and subscription_delivery_hidden
            """;
        Assert.Equal(3L, await IntegrationDatabase.ScalarAsync<long>(hiddenStops, purchaseId));

        var mine = await client.GetExpectingOkAsync("/api/v1/app/subscriptions?scope=shiso");
        var card = Assert.Single(Assert.Single(mine.GetProperty("farms").EnumerateArray())
            .GetProperty("subscriptions").EnumerateArray());
        Assert.Equal("cod", card.Text("paymentMethod"));
        Assert.Equal("due", card.Text("paymentStatus"));
        Assert.Equal(total, card.GetProperty("amountDue").GetDecimal());
        Assert.True(card.GetProperty("deliveriesOnHold").GetBoolean());

        // The delivered stop still carries the balance, so it can be collected there.
        var owed = await BoardRowAsync(shop, first);
        Assert.Equal(total, owed.GetProperty("totalAmount").GetDecimal());

        var listed = await shop.Farm.Client.GetExpectingOkAsync("/api/v1/storefront/subscription-purchases");
        var row = Assert.Single(listed.EnumerateArray(), item => item.Id() == purchaseId);
        Assert.Equal("due", row.Text("paymentStatus"));
        Assert.Equal(total, row.GetProperty("amountDue").GetDecimal());
        Assert.True(row.GetProperty("deliveriesOnHold").GetBoolean());

        var markPaid = $"/api/v1/storefront/subscription-purchases/{purchaseId}/mark-paid";
        await shop.Farm.Client.PostExpectingAsync(markPaid, new { method = "upi" }, HttpStatusCode.OK);
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(hiddenStops, purchaseId));
        await shop.Farm.Client.PostExpectingAsync(markPaid, new { method = "upi" }, HttpStatusCode.Conflict);
    }

    private static async Task<(Guid PlanId, Guid VariantId)> CodCardAsync(Shop shop)
    {
        var planId = await IntegrationDatabase.ScalarAsync<Guid>("""
            insert into public.customer_subscription_plans (organization_id, name)
            values (@id, 'Weekly')
            returning id
            """, shop.Farm.OrganizationId);
        var variantId = await IntegrationDatabase.ScalarAsync<Guid>("""
            insert into public.customer_subscription_variants (
                organization_id, plan_id, name, box_size_grams, deliveries_total, price_total)
            values (@org, @plan, 'Weekly box', 250, 4, 800)
            returning id
            """, ("org", shop.Farm.OrganizationId), ("plan", planId));
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.customer_subscription_settings (
                organization_id, approval_required, delivery_days_mode, delivery_weekdays)
            values (@id, false, 'farm_assigns', array[1]::smallint[])
            """, ("id", shop.Farm.OrganizationId));
        return (planId, variantId);
    }

    private static object PrepaidCod(Shop shop, Guid variantId) => new
    {
        scope = shop.Scope,
        organizationId = shop.Farm.OrganizationId,
        variantId,
        addressId = shop.AddressId,
        clientRequestId = Guid.NewGuid(),
        method = "cod",
    };

    private static Task<Guid> StopAsync(Guid purchaseId, int number) =>
        IntegrationDatabase.ScalarAsync<Guid>("""
            select id from public.sales_orders
            where subscription_delivery_purchase_id = @id and subscription_delivery_number = @number
            """, ("id", purchaseId), ("number", number));

    private static async Task<JsonElement> BoardRowAsync(Shop shop, Guid stopId)
    {
        var day = await IntegrationDatabase.ScalarAsync<DateOnly>(
            "select target_delivery_date from public.sales_orders where id = @id", stopId);
        var board = await shop.Farm.Client.GetExpectingOkAsync($"/api/v1/deliveries?date={day:yyyy-MM-dd}");
        return Assert.Single(board.EnumerateArray(), row => row.Id() == stopId);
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

        // Checkout only delivers to a pincode the farm has a delivery area for.
        await farm.AddDeliveryAreaAsync("560001");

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

    private static object Prepaid(Shop shop, Guid variantId, int? weekday, Guid key) => new
    {
        scope = shop.Scope,
        organizationId = shop.Farm.OrganizationId,
        variantId,
        addressId = shop.AddressId,
        deliveryWeekday = weekday,
        varieties = shop.Scope == "shiso" ? new[] { "Basil", "Mint" } : Array.Empty<string>(),
        clientRequestId = key,
    };

    private static object PrepaidPlans(
        Shop shop,
        (Guid VariantId, int Quantity)[] plans,
        Guid? key = null) => new
    {
        scope = shop.Scope,
        organizationId = shop.Farm.OrganizationId,
        addressId = shop.AddressId,
        plans = plans.Select(plan => new { variantId = plan.VariantId, quantity = plan.Quantity }).ToArray(),
        clientRequestId = key,
        method = key is null ? null : "online",
    };

    private async Task PostCapturedAsync(Guid organizationId, JsonElement connected, string razorpayOrderId, RazorpayPayment payment)
    {
        var connectionId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.integration_connections where organization_id = @id and provider = 'razorpay'",
            organizationId);
        var paise = (long)Math.Round(payment.Amount * 100m, MidpointRounding.AwayFromZero);
        var body = Encoding.UTF8.GetBytes(
            "{\"entity\":\"event\",\"event\":\"payment.captured\",\"payload\":{\"payment\":{\"entity\":{"
            + $"\"id\":\"{payment.Id}\",\"amount\":{paise},\"currency\":\"INR\",\"status\":\"captured\",\"method\":\"upi\",\"fee\":0,\"order_id\":\"{razorpayOrderId}\""
            + "}}}}");
        var secret = connected.Text("webhookSecret");
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/integrations/razorpay/webhooks/{connectionId}")
        {
            Content = new ByteArrayContent(body),
        };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Add("X-Razorpay-Event-Id", $"evt_{Guid.NewGuid():N}");
        request.Headers.Add(
            "X-Razorpay-Signature",
            Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body)).ToLowerInvariant());
        using var response = await client.SendAsync(request);
        await response.AssertStatusAsync(HttpStatusCode.OK);
    }

    private static string Sign(string orderId, string paymentId, string secret) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{orderId}|{paymentId}"))).ToLowerInvariant();

    private sealed record Shop(TestFarm Farm, HttpClient Client, Guid ProductId, Guid AddressId, string Scope);
}
