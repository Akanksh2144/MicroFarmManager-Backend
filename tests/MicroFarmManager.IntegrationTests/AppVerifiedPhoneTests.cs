using MicroFarmManager.IntegrationTests.Infrastructure;
using Npgsql;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

/// <summary>
/// A phone typed on a profile is not proof of ownership. Only the number a login
/// verified by SMS is unique, and only that login may claim the farm customer
/// matched by it.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class AppVerifiedPhoneTests(ApiFactory factory)
{
    private static string NewPhone() => $"+919{Random.Shared.NextInt64(0, 1_000_000_000):000000000}";

    private async Task<(TestFarm Farm, string Phone)> FarmWithOfflineCustomerAsync()
    {
        var farm = await factory.CreateFarmAsync("app-verified-phone");
        await IntegrationDatabase.ExecuteAsync(
            "update public.organizations set branded_app_status = 'active', timezone = 'Asia/Kolkata' where id = @id",
            ("id", farm.OrganizationId));
        var phone = NewPhone();
        await farm.Client.PostExpectingAsync("/api/v1/customers", new
        {
            name = "Offline Buyer",
            customerType = "direct_consumer",
            phone,
            currency = "INR",
            deliveryCountry = "IN",
            deliveryAddressLine1 = "44 Farm Lane",
            deliveryCity = "Bengaluru",
            deliveryPostalCode = "560002",
        }, System.Net.HttpStatusCode.Created);
        return (farm, phone);
    }

    private static Task SaveProfileAndJoinAsync(Guid userId, string name, string phone, string? email, Guid organizationId) =>
        IntegrationDatabase.ExecuteAsync("""
            insert into public.shiso_customers (user_id, name, phone, email)
            values (@id, @name, @phone, @email);
            insert into public.app_accounts (user_id, app_id)
            values (@id, @app);
            """,
            ("id", userId),
            ("name", name),
            ("phone", phone),
            ("email", email),
            ("app", $"branded:{organizationId:D}"));

    [IntegrationFact]
    public async Task UnverifiedLoginDoesNotClaimFarmCustomerOfSmsVerifiedNumber()
    {
        var (farm, phone) = await FarmWithOfflineCustomerAsync();

        // The SMS login proves the number first.
        var smsUser = await IntegrationDatabase.CreatePhoneAuthUserAsync(phone);
        await SaveProfileAndJoinAsync(smsUser, "Phone Owner", phone, null, farm.OrganizationId);
        Assert.True(await IntegrationDatabase.ScalarAsync<bool>(
            "select phone_verified from public.shiso_customers where user_id = @id", smsUser));

        // An email login that typed the same number is not verified and cannot save it as its own.
        var email = $"typed-{Guid.NewGuid():N}@example.com";
        var emailUser = await IntegrationDatabase.CreateAuthUserAsync(email);
        var refused = await Assert.ThrowsAsync<PostgresException>(
            () => SaveProfileAndJoinAsync(emailUser, "Typed Number", phone, email, farm.OrganizationId));
        Assert.Equal("PT409", refused.SqlState);
        Assert.Equal("phone_in_use", refused.Hint);

        using var smsClient = factory.CreateClient(TestTokens.Issue(smsUser, "sms-login@example.com"));
        var account = await smsClient.GetExpectingOkAsync(
            $"/api/v1/app/subscriptions?scope=branded&organizationId={farm.OrganizationId:D}");
        Assert.Equal("44 Farm Lane", account.GetProperty("address").GetProperty("line1").GetString());
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.app_customer_farm_links where user_id = @id", smsUser));
    }

    [IntegrationFact]
    public async Task SmsLoginTakesNumberFromEarlierUnverifiedLoginAndFarmLinkMovesWithIt()
    {
        var (farm, phone) = await FarmWithOfflineCustomerAsync();

        // An email login typed the number first and claimed the farm customer.
        var email = $"first-{Guid.NewGuid():N}@example.com";
        var emailUser = await IntegrationDatabase.CreateAuthUserAsync(email);
        await SaveProfileAndJoinAsync(emailUser, "Typed First", phone, email, farm.OrganizationId);
        Assert.False(await IntegrationDatabase.ScalarAsync<bool>(
            "select phone_verified from public.shiso_customers where user_id = @id", emailUser));
        using (var emailClient = factory.CreateClient(TestTokens.Issue(emailUser, email)))
        {
            var claimed = await emailClient.GetExpectingOkAsync(
                $"/api/v1/app/subscriptions?scope=branded&organizationId={farm.OrganizationId:D}");
            Assert.Equal("44 Farm Lane", claimed.GetProperty("address").GetProperty("line1").GetString());
        }

        // The real owner signs in with the SMS code and saves the same number: no duplicate key.
        var smsUser = await IntegrationDatabase.CreatePhoneAuthUserAsync(phone);
        await SaveProfileAndJoinAsync(smsUser, "Phone Owner", phone, null, farm.OrganizationId);

        Assert.True(await IntegrationDatabase.ScalarAsync<bool>(
            "select phone_verified from public.shiso_customers where user_id = @id", smsUser));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.app_customer_farm_links where user_id = @id", emailUser));
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.app_customer_farm_links where user_id = @id", smsUser));
        // The older login is kept, not deleted.
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.shiso_customers where user_id = @id", emailUser));
    }
}
