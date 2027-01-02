using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class AppFarmDirectoryTests(ApiFactory factory)
{
    private static readonly string[] PublicFields =
    [
        "categories", "city", "cod", "currency", "cutoffTime", "deliveryDays", "deliveryFee", "deliveryFeeFrom",
        "freeDeliveryAbove", "heroUrl", "logoUrl", "minimumOrder", "name", "nextDeliveryDate", "online",
        "organizationId", "productCount", "takesOrders",
    ];

    [IntegrationFact]
    public async Task ListsOnlyFarmsThatDeliverThereAndSellOnShisoAndShowsPublicFieldsOnly()
    {
        var pincode = NewPincode();
        var served = await FarmAsync("dir-served", pincode);
        var noProduct = await FarmAsync("dir-noproduct", pincode, publish: false);
        var inactive = await FarmAsync("dir-inactive", pincode);
        await IntegrationDatabase.ExecuteAsync(
            "update public.delivery_zones set is_active = false where organization_id = @id", ("id", inactive.OrganizationId));
        await FarmAsync("dir-elsewhere", NewPincode());
        var cannotTakeOrders = await FarmAsync("dir-nopay", pincode);
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.branded_app_settings (organization_id, online_payments_enabled, cod_enabled)
            values (@id, false, false)
            """, ("id", cannotTakeOrders.OrganizationId));
        await IntegrationDatabase.ExecuteAsync("""
            update public.organizations set contact_phone = '+91 98765 43210', contact_email = 'private@example.test',
                tax_id = 'GSTIN12345', upi_id = 'farm@upi'
            where id = @id
            """, ("id", served.OrganizationId));
        using var customer = await CustomerAsync();

        using var response = await customer.GetAsync($"/api/v1/app/farms?scope=shiso&pincode={pincode}");
        await response.AssertStatusAsync(HttpStatusCode.OK);
        Assert.True(response.Headers.CacheControl?.Private);
        Assert.Equal(TimeSpan.FromSeconds(60), response.Headers.CacheControl?.MaxAge);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(pincode, body.GetProperty("pincode").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("nextCursor").ValueKind);
        Assert.Equal(["farms", "nextCursor", "pincode"], body.EnumerateObject().Select(p => p.Name).Order().ToArray());

        var farms = body.GetProperty("farms").EnumerateArray().ToArray();
        var farm = Assert.Single(farms);
        Assert.Equal(served.OrganizationId, farm.GetProperty("organizationId").GetGuid());
        Assert.Equal(PublicFields, farm.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("INR", farm.GetProperty("currency").GetString());
        Assert.Equal(1, farm.GetProperty("productCount").GetInt32());
        Assert.True(farm.GetProperty("cod").GetBoolean());
        Assert.False(farm.GetProperty("online").GetBoolean());
        Assert.Equal("23:59", farm.GetProperty("cutoffTime").GetString());
        Assert.Empty(farm.GetProperty("deliveryDays").EnumerateArray());
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}$", farm.GetProperty("nextDeliveryDate").GetString()!);

        var raw = farm.GetRawText();
        Assert.DoesNotContain("98765", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("private@example.test", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("GSTIN12345", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("farm@upi", raw, StringComparison.Ordinal);
        _ = noProduct;
    }

    [IntegrationFact]
    public async Task SortsByNextDeliveryDateThenNameAndPagesWithACursor()
    {
        var pincode = NewPincode();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var later = await FarmAsync("dir-later", pincode, days: [(short)today.AddDays(3).DayOfWeek]);
        var sooner = await FarmAsync("dir-sooner", pincode, days: [(short)today.AddDays(1).DayOfWeek]);
        var anyDay1 = await FarmAsync("dir-any1", pincode);
        var anyDay2 = await FarmAsync("dir-any2", pincode);
        using var customer = await CustomerAsync();

        var all = await GetFarmsAsync(customer, pincode, "&limit=50");
        var ids = all.Farms.Select(f => f.GetProperty("organizationId").GetGuid()).ToArray();
        Assert.Equal(4, ids.Length);
        var dates = all.Farms.Select(f => f.GetProperty("nextDeliveryDate").GetString()!).ToArray();
        Assert.Equal(dates.Order(StringComparer.Ordinal).ToArray(), dates);
        Assert.True(Array.IndexOf(ids, sooner.OrganizationId) < Array.IndexOf(ids, later.OrganizationId));
        var sameDay = all.Farms.Where(f => f.GetProperty("nextDeliveryDate").GetString() == today.ToString("yyyy-MM-dd")).ToArray();
        var names = sameDay.Select(f => f.GetProperty("name").GetString()!).ToArray();
        Assert.Equal(names.Order(StringComparer.OrdinalIgnoreCase).ToArray(), names);
        _ = (anyDay1, anyDay2);

        var first = await GetFarmsAsync(customer, pincode, "&limit=3");
        Assert.Equal(3, first.Farms.Length);
        Assert.Equal("3", first.NextCursor);
        var second = await GetFarmsAsync(customer, pincode, $"&limit=3&cursor={first.NextCursor}");
        Assert.Single(second.Farms);
        Assert.Null(second.NextCursor);
        Assert.Equal(ids, first.Farms.Concat(second.Farms).Select(f => f.GetProperty("organizationId").GetGuid()).ToArray());
    }

    [IntegrationFact]
    public async Task RequiresSignInAndAShisoAccountAndValidInput()
    {
        var pincode = NewPincode();
        var farm = await FarmAsync("dir-access", pincode);
        var url = $"/api/v1/app/farms?scope=shiso&pincode={pincode}";
        using var anonymous = factory.CreateClient();
        await AssertStatusAsync(anonymous, url, HttpStatusCode.Unauthorized);

        using var noProfile = await CustomerAsync(hasProfile: false);
        await AssertStatusAsync(noProfile, url, HttpStatusCode.Conflict);

        using var notJoined = await CustomerAsync(joinShiso: false);
        await AssertStatusAsync(notJoined, url, HttpStatusCode.Forbidden);

        using var customer = await CustomerAsync();
        await AssertStatusAsync(customer, url, HttpStatusCode.OK);
        foreach (var bad in new[]
                 {
                     "scope=branded&pincode=560001",
                     "pincode=560001",
                     "scope=shiso",
                     "scope=shiso&pincode=5600",
                     "scope=shiso&pincode=56000A",
                     "scope=shiso&pincode=560001&limit=0",
                     "scope=shiso&pincode=560001&limit=51",
                     "scope=shiso&pincode=560001&cursor=abc",
                     "scope=shiso&pincode=560001&cursor=-1",
                 })
        {
            await AssertStatusAsync(customer, $"/api/v1/app/farms?{bad}", HttpStatusCode.BadRequest);
        }

        _ = farm;
    }

    [IntegrationFact]
    public async Task RecordsOneSearchPerUserPincodeAndDayWithTheFarmsFound()
    {
        var uncovered = NewPincode();
        var covered = NewPincode();
        await FarmAsync("dir-demand", covered);
        var (first, firstUser) = await CustomerWithIdAsync();
        var (second, secondUser) = await CustomerWithIdAsync();
        using var _1 = first;
        using var _2 = second;

        var empty = await GetFarmsAsync(first, uncovered, string.Empty);
        Assert.Empty(empty.Farms);
        Assert.Null(empty.NextCursor);
        await GetFarmsAsync(first, uncovered, string.Empty);
        await GetFarmsAsync(second, uncovered, string.Empty);
        await GetFarmsAsync(first, covered, string.Empty);

        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.shiso_pincode_searches where user_id = @u and pincode = @p",
            ("u", firstUser), ("p", uncovered)));
        Assert.Equal(2L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(distinct user_id) from public.shiso_pincode_searches where pincode = @p and farm_count = 0",
            ("p", uncovered)));
        Assert.Equal(1, await IntegrationDatabase.ScalarAsync<int>(
            "select farm_count from public.shiso_pincode_searches where user_id = @u and pincode = @p",
            ("u", firstUser), ("p", covered)));
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.shiso_pincode_searches where user_id = @u", ("u", secondUser)));
    }

    private static string NewPincode() => Random.Shared.Next(100_000, 999_999).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private async Task<TestFarm> FarmAsync(string label, string pincode, bool publish = true, short[]? days = null)
    {
        var farm = await factory.CreateFarmAsync(label);
        var cropId = await farm.CreateCropAsync();
        var productId = await farm.CreateProductAsync(cropId, "Amaranth", 100m);
        if (publish)
        {
            await IntegrationDatabase.ExecuteAsync(
                "update public.products set publish_shiso = true where id = @id", ("id", productId));
        }

        await farm.AddDeliveryAreaAsync(pincode, deliveryDays: days);
        return farm;
    }

    private async Task<HttpClient> CustomerAsync(bool hasProfile = true, bool joinShiso = true) =>
        (await CustomerWithIdAsync(hasProfile, joinShiso)).Client;

    private async Task<(HttpClient Client, Guid UserId)> CustomerWithIdAsync(bool hasProfile = true, bool joinShiso = true)
    {
        var email = $"dir-{Guid.NewGuid():N}@example.test";
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        if (hasProfile)
        {
            var phone = $"+919{Random.Shared.NextInt64(0, 1_000_000_000):000000000}";
            await IntegrationDatabase.ExecuteAsync("""
                insert into public.shiso_customers (user_id, name, phone, email)
                values (@id, 'Asha Rao', @phone, @email)
                """, ("id", userId), ("phone", phone), ("email", email));
            if (joinShiso)
            {
                await IntegrationDatabase.ExecuteAsync(
                    "insert into public.app_accounts (user_id, app_id) values (@id, 'shiso')", ("id", userId));
            }
        }

        return (factory.CreateClient(TestTokens.Issue(userId, email)), userId);
    }

    private static async Task<(JsonElement[] Farms, string? NextCursor)> GetFarmsAsync(
        HttpClient customer, string pincode, string extraQuery)
    {
        using var response = await customer.GetAsync($"/api/v1/app/farms?scope=shiso&pincode={pincode}{extraQuery}");
        await response.AssertStatusAsync(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var cursor = body.GetProperty("nextCursor");
        return (
            body.GetProperty("farms").EnumerateArray().ToArray(),
            cursor.ValueKind == JsonValueKind.Null ? null : cursor.GetString());
    }

    private static async Task AssertStatusAsync(HttpClient client, string url, HttpStatusCode status)
    {
        using var response = await client.GetAsync(url);
        await response.AssertStatusAsync(status);
    }
}
