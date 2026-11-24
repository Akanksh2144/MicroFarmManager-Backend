using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class AppSubscriptionTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task OfflineFarmHistoryShowsOnSubscriptionReadAndPauseResumeSkipWork()
    {
        var farm = await factory.CreateFarmAsync("app-sub-claim");
        await IntegrationDatabase.ExecuteAsync(
            "update public.organizations set branded_app_status = 'active', timezone = 'Asia/Kolkata' where id = @id",
            ("id", farm.OrganizationId));
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.branded_app_settings (
                organization_id, delivery_charge, free_delivery_limit, online_payments_enabled, cod_enabled)
            values (@id, 40, 500, true, true)
            on conflict (organization_id) do nothing
            """, ("id", farm.OrganizationId));
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.customer_subscription_settings (
                organization_id, change_cutoff_value, change_cutoff_unit)
            values (@id, 1, 'days')
            on conflict (organization_id) do update
            set change_cutoff_value = 1, change_cutoff_unit = 'days'
            """, ("id", farm.OrganizationId));

        var phone = $"+919{Random.Shared.NextInt64(0, 1_000_000_000):000000000}";
        var customerId = await farm.Client.PostExpectingAsync("/api/v1/customers", new
        {
            name = "Offline Buyer",
            customerType = "direct_consumer",
            phone,
            currency = "INR",
            deliveryCountry = "IN",
            deliveryAddressLine1 = "44 Farm Lane",
            deliveryAddressLine2 = "Near market",
            deliveryCity = "Bengaluru",
            deliveryPostalCode = "560002",
        }, HttpStatusCode.Created).ContinueWith(t => t.Result.Id());

        await farm.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/storefront/subscription-settings", new
        {
            boxMode = "customer_varieties",
            daysMode = "farm_fixed",
            deliveryWeekdays = new[] { 1 },
            varieties = new[] { "Basil", "Mint", "Amaranth" },
        }, HttpStatusCode.OK);

        var plan = await farm.Client.PostExpectingAsync("/api/v1/storefront/subscription-plans", new
        {
            name = "Single · 1 month",
            boxSizeGrams = 100,
            deliveryCount = 4,
            price = 999,
            isVisible = true,
            bullets = Array.Empty<string>(),
        }, HttpStatusCode.OK);
        var planId = plan.GetProperty("id").GetGuid();

        var purchase = await farm.Client.PostExpectingAsync("/api/v1/storefront/subscription-purchases", new
        {
            customerId,
            planId,
            varieties = new[] { "Basil", "Mint" },
        }, HttpStatusCode.OK);
        var purchaseId = purchase.GetProperty("id").GetGuid();
        await farm.Client.PostExpectingAsync(
            $"/api/v1/storefront/subscription-purchases/{purchaseId}/confirm",
            new { firstDeliveryDate = "2026-06-01" },
            HttpStatusCode.OK);

        // Two boxes already delivered; next is the third Monday.
        await IntegrationDatabase.ExecuteAsync("""
            update public.branded_subscription_purchases
               set boxes_done = 2,
                   next_delivery_date = date '2026-06-15',
                   varieties = array['Basil','Mint']
             where id = @id
            """, ("id", purchaseId));

        var facilityId = farm.RequireFacility();
        await SeedOrderAsync(farm.OrganizationId, facilityId, customerId, "delivered", "2026-05-01");
        await SeedOrderAsync(farm.OrganizationId, facilityId, customerId, "delivered", "2026-05-08");
        await SeedOrderAsync(farm.OrganizationId, facilityId, customerId, "confirmed", "2026-06-20");

        var email = $"sub-{Guid.NewGuid():N}@example.com";
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.shiso_customers (user_id, name, phone, email)
            values (@id, 'Offline Buyer', @phone, @email);
            insert into public.app_accounts (user_id, app_id)
            values (@id, @app);
            """,
            ("id", userId),
            ("phone", phone),
            ("email", email),
            ("app", $"branded:{farm.OrganizationId:D}"));

        using var client = factory.CreateClient(TestTokens.Issue(userId, email));
        var account = await client.GetExpectingOkAsync(
            $"/api/v1/app/subscriptions?scope=branded&organizationId={farm.OrganizationId:D}");

        Assert.Equal(2, account.GetProperty("ordersDelivered").GetInt32());
        Assert.Equal(1, account.GetProperty("ordersPending").GetInt32());
        Assert.Equal(1, account.GetProperty("skipCutoff").GetProperty("value").GetInt32());
        Assert.Equal("days", account.GetProperty("skipCutoff").GetProperty("unit").GetString());
        Assert.Equal("44 Farm Lane", account.GetProperty("address").GetProperty("line1").GetString());
        Assert.Equal("560002", account.GetProperty("address").GetProperty("postalCode").GetString());

        var addressCount = await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.app_customer_addresses where user_id = @id", userId);
        Assert.Equal(1L, addressCount);

        var subs = account.GetProperty("subscriptions");
        Assert.Equal(1, subs.GetArrayLength());
        var sub = subs[0];
        Assert.Equal(purchaseId, sub.GetProperty("id").GetGuid());
        Assert.Equal(2, sub.GetProperty("boxesDone").GetInt32());
        Assert.Equal(4, sub.GetProperty("boxesTotal").GetInt32());
        Assert.Equal(2, sub.GetProperty("nextDeliveryDates").GetArrayLength());
        Assert.Equal("2026-06-15", sub.GetProperty("nextDeliveryDates")[0].GetString());
        Assert.Equal("2026-06-22", sub.GetProperty("nextDeliveryDates")[1].GetString());

        var deliveries = sub.GetProperty("deliveries");
        Assert.Equal(4, deliveries.GetArrayLength());
        Assert.Equal("delivered", deliveries[0].GetProperty("state").GetString());
        Assert.Equal("delivered", deliveries[1].GetProperty("state").GetString());
        Assert.Equal("upcoming", deliveries[2].GetProperty("state").GetString());
        Assert.Equal("upcoming", deliveries[3].GetProperty("state").GetString());
        Assert.Equal("Basil", deliveries[0].GetProperty("contents")[0].GetProperty("name").GetString());
        Assert.Equal("Mint", deliveries[0].GetProperty("contents")[1].GetProperty("name").GetString());

        // Move the next box far ahead so pause / skip stay before the cutoff.
        await IntegrationDatabase.ExecuteAsync("""
            update public.branded_subscription_purchases
               set next_delivery_date = (current_date + 21)
             where id = @id
            """, ("id", purchaseId));

        var paused = await client.PostExpectingAsync(
            $"/api/v1/app/subscriptions/{purchaseId}",
            new { scope = "branded", organizationId = farm.OrganizationId, action = "pause" },
            HttpStatusCode.OK);
        Assert.Equal("paused", paused.Text("status"));

        var activeList = await client.GetExpectingOkAsync(
            $"/api/v1/app/subscriptions?scope=branded&organizationId={farm.OrganizationId:D}");
        Assert.Equal(0, activeList.GetProperty("subscriptions").GetArrayLength());

        var resumed = await client.PostExpectingAsync(
            $"/api/v1/app/subscriptions/{purchaseId}",
            new { scope = "branded", organizationId = farm.OrganizationId, action = "resume" },
            HttpStatusCode.OK);
        Assert.Equal("active", resumed.Text("status"));

        // Far-future next date so the 1-day cutoff has not passed.
        await IntegrationDatabase.ExecuteAsync("""
            update public.branded_subscription_purchases
               set next_delivery_date = (current_date + 14),
                   status = 'active'
             where id = @id
            """, ("id", purchaseId));

        var skipped = await client.PostExpectingAsync(
            $"/api/v1/app/subscriptions/{purchaseId}",
            new { scope = "branded", organizationId = farm.OrganizationId, action = "skip" },
            HttpStatusCode.OK);
        Assert.Equal("active", skipped.Text("status"));
        var nextAfterSkip = await IntegrationDatabase.ScalarAsync<DateOnly>(
            "select next_delivery_date from public.branded_subscription_purchases where id = @id", purchaseId);
        var skippedDay = await IntegrationDatabase.ScalarAsync<DateOnly>(
            "select skipped_dates[1] from public.branded_subscription_purchases where id = @id", purchaseId);
        Assert.Equal(skippedDay.AddDays(7), nextAfterSkip);

        var afterSkip = await client.GetExpectingOkAsync(
            $"/api/v1/app/subscriptions?scope=branded&organizationId={farm.OrganizationId:D}");
        var afterDeliveries = afterSkip.GetProperty("subscriptions")[0].GetProperty("deliveries");
        Assert.Contains(afterDeliveries.EnumerateArray(), d => d.GetProperty("state").GetString() == "skipped");

        // Cutoff already passed: next delivery is today, so the 1-day cutoff ended yesterday.
        await IntegrationDatabase.ExecuteAsync("""
            update public.branded_subscription_purchases
               set next_delivery_date = current_date,
                   skipped_dates = '{}'
             where id = @id
            """, ("id", purchaseId));
        await client.PostExpectingAsync(
            $"/api/v1/app/subscriptions/{purchaseId}",
            new { scope = "branded", organizationId = farm.OrganizationId, action = "skip" },
            HttpStatusCode.Conflict);

        var otherEmail = $"other-{Guid.NewGuid():N}@example.com";
        var otherUser = await IntegrationDatabase.CreateAuthUserAsync(otherEmail);
        var otherPhone = $"+918{Random.Shared.NextInt64(0, 1_000_000_000):000000000}";
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.shiso_customers (user_id, name, phone, email)
            values (@id, 'Someone Else', @phone, @email);
            insert into public.app_accounts (user_id, app_id)
            values (@id, @app);
            """,
            ("id", otherUser),
            ("phone", otherPhone),
            ("email", otherEmail),
            ("app", $"branded:{farm.OrganizationId:D}"));
        using var otherClient = factory.CreateClient(TestTokens.Issue(otherUser, otherEmail));
        var empty = await otherClient.GetExpectingOkAsync(
            $"/api/v1/app/subscriptions?scope=branded&organizationId={farm.OrganizationId:D}");
        Assert.Equal(0, empty.GetProperty("ordersDelivered").GetInt32());
        Assert.Equal(0, empty.GetProperty("subscriptions").GetArrayLength());
    }

    private static async Task SeedOrderAsync(
        Guid organizationId, Guid facilityId, Guid customerId, string status, string day)
    {
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.sales_orders (
                id, organization_id, facility_id, customer_id, order_number, status,
                fulfillment_status, payment_status, order_date, target_delivery_date,
                currency, subtotal_amount, discount_amount, tax_amount, total_amount,
                delivery_recipient_name, delivery_address_line1, delivery_city,
                delivery_postal_code, delivery_country)
            values (
                gen_random_uuid(), @org, @facility, @customer, lower(substr(gen_random_uuid()::text, 1, 12)),
                @status::public.sales_order_status, 'unfulfilled', 'pending',
                @day::date, @day::date, 'INR', 100, 0, 0, 100,
                'Offline Buyer', '44 Farm Lane', 'Bengaluru', '560002', 'IN')
            """,
            ("org", organizationId),
            ("facility", facilityId),
            ("customer", customerId),
            ("status", status),
            ("day", DateOnly.Parse(day)));
    }
}
