using System.Net;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class AppSubscriptionTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task ShisoVacationSkipsOpenBoxesAndRemovingItRestoresThem()
    {
        var farm = await factory.CreateFarmAsync("app-sub-vacation");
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
            name = "Single 1 month",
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

        var email = $"vac-{Guid.NewGuid():N}@example.com";
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.shiso_customers (user_id, name, phone, email)
            values (@id, 'Offline Buyer', @phone, @email);
            insert into public.app_accounts (user_id, app_id)
            values (@id, 'shiso');
            """,
            ("id", userId),
            ("phone", phone),
            ("email", email));
        using var client = factory.CreateClient(TestTokens.Issue(userId, email));

        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5.5));
        var first = today.AddDays(14);
        await IntegrationDatabase.ExecuteAsync(
            "update public.branded_subscription_purchases set next_delivery_date = @day where id = @id",
            ("day", first), ("id", purchaseId));
        Task<DateOnly> Next() => IntegrationDatabase.ScalarAsync<DateOnly>(
            "select next_delivery_date from public.branded_subscription_purchases where id = @id", purchaseId);
        Task<int> Skips() => IntegrationDatabase.ScalarAsync<int>(
            "select cardinality(skipped_dates) from public.branded_subscription_purchases where id = @id", purchaseId);
        object Range(DateOnly from, DateOnly to) => new { startsOn = from.ToString("yyyy-MM-dd"), endsOn = to.ToString("yyyy-MM-dd") };

        await client.PostExpectingAsync("/api/v1/app/vacations", Range(today.AddDays(-1), first), HttpStatusCode.BadRequest);

        // Two boxes are left, a week apart, and the range covers both.
        var wide = await client.PostExpectingAsync("/api/v1/app/vacations", Range(first, first.AddDays(7)), HttpStatusCode.OK);
        Assert.Equal(first.AddDays(14), await Next());
        Assert.Equal(2, await Skips());

        // A second vacation over the first box keeps it skipped when the wide one goes.
        var narrow = await client.PostExpectingAsync("/api/v1/app/vacations", Range(first, first), HttpStatusCode.OK);
        var listed = await client.GetExpectingOkAsync("/api/v1/app/vacations");
        Assert.Equal(2, listed.GetProperty("vacations").GetArrayLength());

        var strangerEmail = $"vac-{Guid.NewGuid():N}@example.com";
        var strangerId = await IntegrationDatabase.CreateAuthUserAsync(strangerEmail);
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.shiso_customers (user_id, name, phone, email)
            values (@id, 'Stranger', @phone, @email);
            insert into public.app_accounts (user_id, app_id)
            values (@id, 'shiso');
            """,
            ("id", strangerId),
            ("phone", $"+918{Random.Shared.NextInt64(0, 1_000_000_000):000000000}"),
            ("email", strangerEmail));
        using var stranger = factory.CreateClient(TestTokens.Issue(strangerId, strangerEmail));
        await stranger.SendExpectingAsync(HttpMethod.Delete, $"/api/v1/app/vacations/{wide.Id()}", null, HttpStatusCode.NotFound);

        await client.SendExpectingAsync(HttpMethod.Delete, $"/api/v1/app/vacations/{wide.Id()}", null, HttpStatusCode.NoContent);
        Assert.Equal(first.AddDays(7), await Next());
        Assert.Equal(1, await Skips());

        await client.SendExpectingAsync(HttpMethod.Delete, $"/api/v1/app/vacations/{narrow.Id()}", null, HttpStatusCode.NoContent);
        Assert.Equal(first, await Next());
        Assert.Equal(0, await Skips());
        await client.SendExpectingAsync(HttpMethod.Delete, $"/api/v1/app/vacations/{narrow.Id()}", null, HttpStatusCode.NotFound);

        // Booked while paused, applied on resume.
        object Change(string action) => new { scope = "shiso", action };
        await client.PostExpectingAsync($"/api/v1/app/subscriptions/{purchaseId}", Change("pause"), HttpStatusCode.OK);
        await client.PostExpectingAsync("/api/v1/app/vacations", Range(first, first), HttpStatusCode.OK);
        Assert.Equal(0, await Skips());
        var resumed = await client.PostExpectingAsync($"/api/v1/app/subscriptions/{purchaseId}", Change("resume"), HttpStatusCode.OK);
        Assert.Equal(first.AddDays(7).ToString("yyyy-MM-dd"), resumed.GetProperty("nextDeliveryDate").GetString());
        Assert.Equal(1, await Skips());
    }

    [IntegrationFact]
    public async Task OfflineFarmPurchaseShowsOnSubscriptionCardAndPauseResumeSkipWork()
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
            name = "Single 1 month",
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

        Assert.Equal("44 Farm Lane", account.GetProperty("address").GetProperty("line1").GetString());
        Assert.Equal("560002", account.GetProperty("address").GetProperty("postalCode").GetString());

        var addressCount = await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.app_customer_addresses where user_id = @id", userId);
        Assert.Equal(1L, addressCount);

        var subs = account.GetProperty("subscriptions");
        Assert.Equal(1, subs.GetArrayLength());
        var sub = subs[0];
        Assert.Equal(purchaseId, sub.GetProperty("id").GetGuid());
        Assert.Equal("active", sub.GetProperty("status").GetString());
        Assert.Equal(100, sub.GetProperty("boxSizeGrams").GetInt32());
        Assert.Equal(2, sub.GetProperty("ordersDelivered").GetInt32());
        Assert.Equal(2, sub.GetProperty("ordersPending").GetInt32());
        Assert.Equal("2026-06-15", sub.GetProperty("nextDeliveryDate").GetString());
        Assert.True(sub.TryGetProperty("skipCutoffAt", out _));
        Assert.Equal("44 Farm Lane", sub.GetProperty("deliveryAddress").GetProperty("line1").GetString());
        Assert.Equal("Near market", sub.GetProperty("deliveryAddress").GetProperty("line2").GetString());
        Assert.Equal("Bengaluru", sub.GetProperty("deliveryAddress").GetProperty("city").GetString());
        Assert.Equal("560002", sub.GetProperty("deliveryAddress").GetProperty("postalCode").GetString());

        var deliveries = sub.GetProperty("deliveries");
        Assert.Equal(4, deliveries.GetArrayLength());
        Assert.Equal("delivered", deliveries[0].GetProperty("state").GetString());
        Assert.Equal("delivered", deliveries[1].GetProperty("state").GetString());
        Assert.Equal("upcoming", deliveries[2].GetProperty("state").GetString());
        Assert.Equal("upcoming", deliveries[3].GetProperty("state").GetString());
        Assert.Equal("Basil", deliveries[0].GetProperty("contents")[0].GetProperty("name").GetString());
        Assert.Equal("Mint", deliveries[0].GetProperty("contents")[1].GetProperty("name").GetString());
        Assert.False(deliveries[0].TryGetProperty("deliveredOn", out _));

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
        Assert.Equal(2, paused.GetProperty("ordersDelivered").GetInt32());
        Assert.Equal("44 Farm Lane", paused.GetProperty("deliveryAddress").GetProperty("line1").GetString());

        var pausedList = await client.GetExpectingOkAsync(
            $"/api/v1/app/subscriptions?scope=branded&organizationId={farm.OrganizationId:D}");
        Assert.Equal(1, pausedList.GetProperty("subscriptions").GetArrayLength());
        Assert.Equal("paused", pausedList.GetProperty("subscriptions")[0].GetProperty("status").GetString());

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
        Assert.Equal(2, skipped.GetProperty("ordersPending").GetInt32());
        var nextAfterSkip = await IntegrationDatabase.ScalarAsync<DateOnly>(
            "select next_delivery_date from public.branded_subscription_purchases where id = @id", purchaseId);
        var skippedDay = await IntegrationDatabase.ScalarAsync<DateOnly>(
            "select skipped_dates[1] from public.branded_subscription_purchases where id = @id", purchaseId);
        Assert.Equal(skippedDay.AddDays(7), nextAfterSkip);
        Assert.Equal(nextAfterSkip.ToString("yyyy-MM-dd"), skipped.GetProperty("nextDeliveryDate").GetString());

        var afterSkip = await client.GetExpectingOkAsync(
            $"/api/v1/app/subscriptions?scope=branded&organizationId={farm.OrganizationId:D}");
        var afterDeliveries = afterSkip.GetProperty("subscriptions")[0].GetProperty("deliveries");
        Assert.Contains(afterDeliveries.EnumerateArray(), d => d.GetProperty("state").GetString() == "skipped");

        // The same button now restores the box; a second skip is refused until then.
        Assert.Equal(skippedDay.ToString("yyyy-MM-dd"), skipped.GetProperty("unskipDate").GetString());
        object Change(string action) => new { scope = "branded", organizationId = farm.OrganizationId, action };
        await client.PostExpectingAsync($"/api/v1/app/subscriptions/{purchaseId}", Change("skip"), HttpStatusCode.Conflict);
        var restored = await client.PostExpectingAsync(
            $"/api/v1/app/subscriptions/{purchaseId}", Change("unskip"), HttpStatusCode.OK);
        Assert.Equal(skippedDay.ToString("yyyy-MM-dd"), restored.GetProperty("nextDeliveryDate").GetString());
        Assert.True(restored.GetProperty("unskipDate").ValueKind is System.Text.Json.JsonValueKind.Null);
        await client.PostExpectingAsync($"/api/v1/app/subscriptions/{purchaseId}", Change("unskip"), HttpStatusCode.Conflict);
        await client.PostExpectingAsync($"/api/v1/app/subscriptions/{purchaseId}", Change("skip"), HttpStatusCode.OK);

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

        // Pausing past the deadline keeps the locked box and starts after it.
        var latePause = await client.PostExpectingAsync(
            $"/api/v1/app/subscriptions/{purchaseId}",
            new { scope = "branded", organizationId = farm.OrganizationId, action = "pause" },
            HttpStatusCode.OK);
        Assert.Equal("paused", latePause.Text("status"));
        Assert.Equal(latePause.GetProperty("nextDeliveryDate").GetString(), latePause.GetProperty("pausedAfter").GetString());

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
        Assert.True(empty.GetProperty("address").ValueKind is System.Text.Json.JsonValueKind.Null);
        Assert.Equal(0, empty.GetProperty("subscriptions").GetArrayLength());
    }
}
