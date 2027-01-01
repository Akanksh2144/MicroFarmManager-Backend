using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MicroFarmManager.IntegrationTests.Infrastructure;

/// <summary>A brand that sells one product on Shiso, with online and cash payments on.</summary>
public sealed record Shop(TestFarm Brand, Guid ProductId, string KeyId, string WebhookSecret);

/// <summary>Someone who shops on Shiso, with an address the brand delivers to.</summary>
public sealed record Shopper(HttpClient Client, Guid AddressId);

/// <summary>Brands that don't grow what they sell, the people who buy from them, and their orders.</summary>
public static class BrandShop
{
    public static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5.5));

    public static async Task<Guid> SizeAsync(TestFarm brand, string name, string? size) =>
        await IntegrationDatabase.ScalarAsync<Guid>("""
            with made as (
                insert into public.product_groups (organization_id, name, option_names, publish_shiso)
                values (@id, @name, case when @size::text is null then '{}'::text[] else array['Size'] end, true) returning id)
            insert into public.products (organization_id, group_id, name, sku, product_type, option1, unit_price, currency, tax_rate_percent, publish_shiso)
            select @id, made.id, @name || coalesce(', ' || @size::text, ''), 's' || substr(md5(random()::text), 1, 12), 'other', @size::text, 100, 'INR', 0, true
            from made returning id
            """, ("id", brand.OrganizationId), ("name", name), ("size", size));

    public static async Task<Guid> ReceiveAsync(TestFarm brand, Guid productId, int units, DateOnly? bestBy = null) =>
        (await brand.Client.PostExpectingAsync(
            "/api/v1/stock/received", new { lines = new[] { new { productId, units, bestBy } } }, HttpStatusCode.OK)).GetProperty("changeId").GetGuid();

    public static Task<JsonElement> OrderAsync(TestFarm brand, Guid customerId, params (Guid ProductId, int Quantity)[] lines) =>
        brand.Client.PostExpectingAsync("/api/v1/orders", new
        {
            customerId,
            status = "confirmed",
            targetDeliveryDate = Today.AddDays(1),
            lines = lines.Select(l => new { productId = l.ProductId, quantityOrdered = l.Quantity }),
        }, HttpStatusCode.Created);

    public static Task<JsonElement> StatusAsync(TestFarm brand, Guid orderId, string status) =>
        brand.Client.PostExpectingAsync($"/api/v1/orders/{orderId}/status", new { status }, HttpStatusCode.OK);

    public static async Task AssertNumbersAsync(TestFarm brand, Guid productId, int inHand, int forOrders, int toSell) =>
        AssertNumbers((await brand.Client.GetExpectingOkAsync($"/api/v1/stock/sizes/{productId}")).GetProperty("size"), inHand, forOrders, toSell);

    public static void AssertNumbers(JsonElement size, int inHand, int forOrders, int toSell) =>
        Xunit.Assert.Equal(
            (inHand, forOrders, toSell),
            (size.GetProperty("inHand").GetInt32(), size.GetProperty("forOrders").GetInt32(), size.GetProperty("toSell").GetInt32()));

    public static async Task<Shop> ShopAsync(this ApiFactory factory, string label)
    {
        var brand = await factory.CreateBrandAsync(label);
        await ApiFactory.EnablePaymentsSandboxAsync(brand.OrganizationId);
        var productId = await SizeAsync(brand, "Forest honey", "500 g");
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.branded_app_settings (organization_id, delivery_charge, online_payments_enabled, cod_enabled)
            values (@id, 0, true, true)
            """, ("id", brand.OrganizationId));
        await brand.AddDeliveryAreaAsync("560001");
        var keyId = FakeRazorpayClient.NewKeyId();
        var connected = await brand.Client.SendExpectingAsync(
            HttpMethod.Put, "/api/v1/integrations/razorpay", new { keyId, keySecret = FakeRazorpayClient.ValidSecret }, HttpStatusCode.OK);
        await RazorpayWebhook.ProveAsync(factory, brand.OrganizationId, connected);
        return new Shop(brand, productId, keyId, connected.Text("webhookSecret"));
    }

    public static async Task<Shopper> ShopperAsync(this ApiFactory factory, string phone = "")
    {
        var email = $"house-{Guid.NewGuid():N}@example.com";
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.shiso_customers (user_id, name, phone, email) values (@id, 'Asha Rao', @phone, @email);
            insert into public.app_accounts (user_id, app_id) values (@id, 'shiso');
            insert into public.app_customer_addresses (user_id, label, line1, city, pincode)
            values (@id, 'Home', '12 Lake Road', 'Bengaluru', '560001');
            """,
            ("id", userId),
            ("phone", phone.Length > 0 ? phone : $"+919{Random.Shared.NextInt64(0, 1_000_000_000):000000000}"),
            ("email", email));
        return new Shopper(
            factory.CreateClient(TestTokens.Issue(userId, email)),
            await IntegrationDatabase.ScalarAsync<Guid>("select id from public.app_customer_addresses where user_id = @id", userId));
    }

    public static object Checkout(Shop shop, Shopper who, int quantity, string method, Guid key, string? couponCode = null, decimal? expectedTotal = null) => new
    {
        scope = "shiso",
        organizationId = shop.Brand.OrganizationId,
        addressId = who.AddressId,
        deliveryDate = Today.AddDays(1),
        lines = new[] { new { productId = shop.ProductId, quantity } },
        method,
        clientRequestId = key,
        couponCode,
        expectedTotal,
    };

    public static async Task PayAsync(this ApiFactory factory, Shopper who, Guid orderId, string razorpayOrderId)
    {
        var paid = factory.Razorpay.PayOrder(razorpayOrderId);
        var signature = Convert.ToHexString(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(FakeRazorpayClient.ValidSecret), Encoding.UTF8.GetBytes($"{razorpayOrderId}|{paid.Id}"))).ToLowerInvariant();
        await who.Client.PostExpectingAsync(
            $"/api/v1/app/orders/{orderId}/payment/verify",
            new { razorpayOrderId, razorpayPaymentId = paid.Id, razorpaySignature = signature },
            HttpStatusCode.OK);
    }

    private const string Team = "/api/v1/organization/team";

    public static async Task<Guid> RoleIdAsync(this TestFarm brand, string name) =>
        (await brand.Client.GetExpectingOkAsync("/api/v1/organization/roles")).EnumerateArray().Single(r => r.Text("name") == name).Id();

    /// <summary>Someone the brand added, and the code in their link.</summary>
    public static async Task<(Guid Id, string Code)> InviteAsync(this TestFarm brand, string name, params Guid[] roleIds)
    {
        var added = await brand.Client.PostExpectingAsync(Team, new { name, roleIds }, HttpStatusCode.Created);
        return (added.GetProperty("person").Id(), added.GetProperty("link").Text("code")!);
    }

    /// <summary>Someone new opens the link, makes a login and joins.</summary>
    public static async Task<HttpClient> JoinByLinkAsync(this ApiFactory factory, TestFarm brand, string code)
    {
        var email = $"member-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        using var preTenant = factory.CreateClient(TestTokens.Issue(userId, email));
        var joined = await preTenant.PostExpectingAsync("/api/v1/team-invites/join", new { code }, HttpStatusCode.OK);
        return factory.CreateClient(TestTokens.Issue(userId, email, brand.OrganizationId, joined.GetProperty("membershipId").GetGuid()));
    }

    /// <summary>Someone who joined the brand and has this role.</summary>
    public static async Task<(HttpClient Client, Guid MembershipId)> PersonAsync(this ApiFactory factory, TestFarm brand, string role, string name = "Ravi")
    {
        var (id, code) = await brand.InviteAsync(name, await brand.RoleIdAsync(role));
        return (await factory.JoinByLinkAsync(brand, code), id);
    }

    /// <summary>Someone in the team who may do only this.</summary>
    public static Task<HttpClient> MemberAsync(this ApiFactory factory, TestFarm brand, string area, string level, string name = "Ravi") =>
        factory.MemberAsync(brand, new Dictionary<string, string> { [area] = level }, name);

    public static async Task<HttpClient> MemberAsync(
        this ApiFactory factory, TestFarm brand, Dictionary<string, string> areas, string name = "Ravi", Guid[]? facilityIds = null)
    {
        var email = $"member-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
        if (!await IntegrationDatabase.ScalarAsync<bool>(
            "select 'farm' in (select private.organization_module_codes(@id))", brand.OrganizationId))
        {
            var (id, code) = await brand.InviteAsync(name, await OwnRoleAsync(brand, areas));
            foreach (var place in facilityIds ?? [])
            {
                await IntegrationDatabase.ExecuteAsync("""
                    with person as (update public.organization_memberships set all_facilities_access = false where id = @id returning id, organization_id)
                    insert into public.facility_access (organization_id, membership_id, facility_id) select organization_id, id, @place from person
                    """, ("id", id), ("place", place));
            }

            return await factory.JoinByLinkAsync(brand, code);
        }

        var invite = await brand.Client.PostExpectingAsync("/api/v1/organization/members", new
        {
            email,
            displayName = name,
            areas,
            owner = false,
            allFacilities = facilityIds is null,
            facilityIds,
        }, HttpStatusCode.Created);
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        using (var preTenant = factory.CreateClient(TestTokens.Issue(userId, email)))
        {
            await preTenant.PostExpectingAsync($"/api/v1/me/invitations/{invite.Id()}/accept", new { }, HttpStatusCode.OK);
        }

        return factory.CreateClient(TestTokens.Issue(userId, email, brand.OrganizationId, invite.Id()));
    }

    /// <summary>A role of the brand's own with just these areas.</summary>
    private static async Task<Guid> OwnRoleAsync(TestFarm brand, Dictionary<string, string> areas) =>
        (await brand.Client.PostExpectingAsync(
            "/api/v1/organization/roles", new { name = $"Only {Guid.NewGuid().ToString("N")[..8]}", areas }, HttpStatusCode.Created)).Id();

    public static Task<string> OrderStatusAsync(Guid orderId) =>
        IntegrationDatabase.ScalarAsync<string>("select status::text from public.sales_orders where id = @id", orderId);

    /// <summary>What the every-minute job does, without waiting for it.</summary>
    public static async Task TimeRunsOutAsync(Guid orderId)
    {
        await IntegrationDatabase.ExecuteAsync("update public.sales_orders set pay_by = now() - interval '1 second' where id = @id", ("id", orderId));
        await IntegrationDatabase.ExecuteAsync("select private.cancel_unpaid_orders()");
    }
}
