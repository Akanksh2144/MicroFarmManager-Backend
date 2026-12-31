using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using MicroFarmManager.Api.Mcp;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Domain.Common;
using MicroFarmManager.Infrastructure.Tenancy;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Npgsql;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class McpIntegrationTests(ApiFactory factory)
{
    private const string TokensPath = "/api/v1/mcp-tokens";

    private static readonly string[] AllTools =
    [
        "get_customer", "get_order", "harvest_schedule", "list_batches", "list_customers", "list_inventory", "list_orders",
        "list_tasks", "open_payment_links", "packaged_stock", "sales_summary", "sowing_plan", "unpaid_orders",
    ];

    [IntegrationFact]
    public async Task OwnersCreateAndRevokeTokensThatOnlyWorkOnMcp()
    {
        var farm = await factory.CreateFarmAsync("mcp-tokens");

        await farm.Client.PostExpectingAsync(TokensPath, new { name = " ", expiresInDays = 90 }, HttpStatusCode.BadRequest);
        await farm.Client.PostExpectingAsync(TokensPath, new { name = "Cursor", expiresInDays = 7 }, HttpStatusCode.BadRequest);

        var created = await farm.Client.PostExpectingAsync(TokensPath, new { name = "Claude on my laptop", expiresInDays = 90 }, HttpStatusCode.Created);
        var secret = created.Text("secret");
        Assert.True(McpTokens.IsWellFormed(secret));
        var token = created.GetProperty("token");
        Assert.Equal("Claude on my laptop", token.Text("name"));
        Assert.Equal("active", token.Text("status"));
        Assert.Equal(secret[..11], token.Text("prefix"));
        Assert.InRange(token.GetProperty("expiresAt").GetDateTimeOffset(), DateTimeOffset.UtcNow.AddDays(89), DateTimeOffset.UtcNow.AddDays(91));

        var forever = await farm.Client.PostExpectingAsync(TokensPath, new { name = "Server", expiresInDays = (int?)null }, HttpStatusCode.Created);
        Assert.Equal(JsonValueKind.Null, forever.GetProperty("token").GetProperty("expiresAt").ValueKind);

        var list = await farm.Client.GetExpectingOkAsync(TokensPath);
        Assert.Equal(2, list.GetArrayLength());
        Assert.DoesNotContain(secret, list.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.mcp_tokens where organization_id = @id and position(convert_to('mfm_ro_', 'UTF8') in token_hash) > 0",
            farm.OrganizationId));

        // The token reads through /mcp only, and a Supabase session can't use /mcp.
        using (var rest = factory.CreateClient(secret))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await rest.GetAsync("/api/v1/orders")).StatusCode);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await farm.Client.PostAsync("/mcp", JsonContent("{}"))).StatusCode);
        await using (var client = await ConnectAsync(secret))
        {
            var tools = await client.ListToolsAsync();
            Assert.Equal(AllTools, tools.Select(t => t.Name).Order(StringComparer.Ordinal).ToArray());
            Assert.All(tools, t => Assert.True(t.ProtocolTool.Annotations?.ReadOnlyHint));
            var prompts = await client.ListPromptsAsync();
            Assert.Contains(prompts, p => p.Name == "plan_tomorrows_harvest");
        }

        Assert.NotNull(await IntegrationDatabase.ScalarAsync<DateTime?>(
            "select max(last_used_at) from public.mcp_tokens where organization_id = @id", farm.OrganizationId));

        await farm.Client.SendExpectingAsync(HttpMethod.Delete, $"{TokensPath}/{token.Id()}", null, HttpStatusCode.NoContent);
        await Assert.ThrowsAnyAsync<Exception>(async () => await ConnectAsync(secret));
        var after = await farm.Client.GetExpectingOkAsync(TokensPath);
        Assert.Contains(after.EnumerateArray(), t => t.Id() == token.Id() && t.Text("status") == "revoked");

        // Only owners and managers manage tokens.
        var (viewer, _) = await InviteAsync(farm, new Dictionary<string, string> { ["orders"] = "view" });
        using (viewer)
        {
            await viewer.PostExpectingAsync(TokensPath, new { name = "Mine", expiresInDays = 30 }, HttpStatusCode.Forbidden);
            Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync(TokensPath)).StatusCode);
        }
    }

    [IntegrationFact]
    public async Task ToolsReadTheTokenOwnersFarmAndNothingElse()
    {
        var farm = await factory.CreateFarmAsync("mcp-tools");
        var customerId = await farm.CreateCustomerAsync();
        var varietyId = await farm.CreateVarietyAsync(await farm.CreateCropAsync());
        await farm.CreateRecipeAsync(varietyId);
        var productId = await farm.CreateProductAsync(varietyId, unitPrice: 150m);
        var delivery = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(3));
        var order = await farm.Client.PostExpectingAsync("/api/v1/orders", new
        {
            customerId,
            facilityId = farm.RequireFacility(),
            targetDeliveryDate = delivery,
            lines = new[] { new { productId, productName = "Sunflower 100g", quantityOrdered = 3, unitPrice = 150m } },
        }, HttpStatusCode.Created);
        var number = order.Text("orderNumber");
        await farm.Client.PostExpectingAsync($"/api/v1/orders/{order.Id()}/status", new { status = "confirmed" }, HttpStatusCode.OK);

        await using var client = await ConnectAsync(await CreateTokenAsync(farm));

        var orders = await CallAsync(client, "list_orders", new() { ["to"] = delivery.AddDays(1).ToString("yyyy-MM-dd") });
        var listed = Assert.Single(orders.GetProperty("orders").EnumerateArray());
        Assert.Equal(number, listed.Text("number"));
        Assert.Equal("Green Bowl Cafe", listed.Text("customer"));
        Assert.Matches(@"^Sunflower 100g\b.* x3$", listed.Text("items"));

        var detail = await CallAsync(client, "get_order", new() { ["order"] = number.ToUpperInvariant() });
        Assert.Equal(3, Assert.Single(detail.GetProperty("lines").EnumerateArray()).GetProperty("ordered").GetInt32());
        Assert.Equal("orders@greenbowl.example", detail.Text("customerEmail"));

        var customers = await CallAsync(client, "list_customers", new() { ["search"] = "green bowl" });
        var listedCustomer = Assert.Single(customers.GetProperty("customers").EnumerateArray());
        Assert.Equal(1, listedCustomer.GetProperty("openOrders").GetInt32());
        var customer = await CallAsync(client, "get_customer", new() { ["customer"] = "Green Bowl" });
        Assert.Equal(number, Assert.Single(customer.GetProperty("recentOrders").EnumerateArray()).Text("number"));

        var demand = await CallAsync(client, "harvest_schedule", new() { ["to"] = delivery.ToString("yyyy-MM-dd") });
        Assert.Equal(3, Assert.Single(demand.GetProperty("orderDemand").EnumerateArray()).GetProperty("unitsToFill").GetInt32());

        var unpaid = await CallAsync(client, "unpaid_orders", new());
        Assert.Equal(1, unpaid.GetProperty("count").GetInt32());

        var sales = await CallAsync(client, "sales_summary", new());
        Assert.Equal(1, Assert.Single(sales.GetProperty("totals").EnumerateArray()).GetProperty("orders").GetInt32());
        Assert.StartsWith("Sunflower 100g", Assert.Single(sales.GetProperty("topProducts").EnumerateArray()).Text("name"), StringComparison.Ordinal);

        // Delivery in 3 days can't be grown from today: the group is late, with the date it would be ready if started now.
        var plan = await CallAsync(client, "sowing_plan", new());
        var group = Assert.Single(plan.GetProperty("groups").EnumerateArray());
        Assert.True(group.GetProperty("late").GetBoolean());
        var harvest = DateOnly.Parse(group.Text("harvestDate"));
        var startBy = DateOnly.Parse(group.Text("startBy"));
        var today = DateOnly.Parse(plan.Text("planningDate"));
        Assert.Equal(harvest.AddDays(today.DayNumber - startBy.DayNumber), DateOnly.Parse(group.Text("readyIfStartedToday")));
        var late = plan.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()!).Single(w => w.StartsWith("Work for", StringComparison.Ordinal));
        Assert.StartsWith($"Work for {group.Text("crop")} needed to start on", late, StringComparison.Ordinal);
        Assert.DoesNotContain(varietyId.ToString(), plan.GetRawText(), StringComparison.OrdinalIgnoreCase);

        foreach (var (tool, list) in new[] { ("packaged_stock", "products"), ("open_payment_links", "links") })
        {
            var result = await CallAsync(client, tool, new());
            Assert.Equal(0, result.GetProperty("count").GetInt32());
            Assert.False(result.GetProperty("truncated").GetBoolean());
            Assert.Empty(result.GetProperty(list).EnumerateArray());
        }

        foreach (var tool in new[] { "list_tasks", "list_batches", "list_inventory" })
        {
            await CallAsync(client, tool, new());
        }

        var bad = await client.CallToolAsync("list_orders", new Dictionary<string, object?> { ["from"] = "next week" });
        Assert.True(bad.IsError);
        Assert.Contains("from must be a date", Text(bad), StringComparison.Ordinal);

        var other = await factory.CreateFarmAsync("mcp-other");
        await using var otherClient = await ConnectAsync(await CreateTokenAsync(other));
        var none = await CallAsync(otherClient, "list_orders", new() { ["to"] = delivery.AddDays(1).ToString("yyyy-MM-dd") });
        Assert.Equal(0, none.GetProperty("count").GetInt32());
        var missing = await otherClient.CallToolAsync("get_order", new Dictionary<string, object?> { ["order"] = number });
        Assert.True(missing.IsError);
        Assert.Contains("No order", Text(missing), StringComparison.Ordinal);
    }

    [IntegrationFact]
    public async Task RefundsAreTakenOffWhatWasSold()
    {
        var shop = await factory.ShopAsync("mcp-refunds");
        var brand = shop.Brand;
        await BrandShop.ReceiveAsync(brand, shop.ProductId, 20);
        async Task<Guid> SentAsync(string customer, int quantity)
        {
            var id = (await BrandShop.OrderAsync(brand, await brand.CreateCustomerAsync(customer), (shop.ProductId, quantity))).Id();
            await BrandShop.StatusAsync(brand, id, "packed");
            await BrandShop.StatusAsync(brand, id, "delivered");
            return id;
        }

        async Task RefundAsync(Guid id, int quantity, decimal? amount = null)
        {
            var line = (await brand.Client.GetExpectingOkAsync($"/api/v1/orders/{id}")).GetProperty("lines")[0].Id();
            var body = new Dictionary<string, object?>
            {
                ["lines"] = quantity == 0 ? Array.Empty<object>() : new object[] { new { lineId = line, quantity, cameBack = true } },
                ["amount"] = amount, ["reason"] = "quality", ["handMethod"] = "cash",
            };
            var quote = await brand.Client.PostExpectingAsync($"/api/v1/orders/{id}/refunds/quote", body, HttpStatusCode.OK);
            body["version"] = quote.Text("version");
            body["expectedAmount"] = quote.GetProperty("back").GetDecimal();
            body["cancelsOrder"] = false;
            await brand.Client.PostExpectingAsync($"/api/v1/orders/{id}/refunds", body, HttpStatusCode.OK);
        }

        // Asha paid 500, sent back two and got 20 more for the trouble. Ravi owes 300 and sent one back.
        var asha = await SentAsync("Asha", 5);
        await brand.Client.PostExpectingAsync($"/api/v1/orders/{asha}/payments", new { amount = 500, method = "cash" }, HttpStatusCode.OK);
        await RefundAsync(asha, 2);
        await RefundAsync(asha, 0, 20);
        var ravi = await SentAsync("Ravi", 3);
        await RefundAsync(ravi, 1);

        await using var client = await ConnectAsync(await CreateTokenAsync(brand));
        var sales = await CallAsync(client, "sales_summary", new());
        var totals = Assert.Single(sales.GetProperty("totals").EnumerateArray());
        Assert.Equal(
            (2, 480m, 240m, 280m, 200m, 220m),
            (totals.GetProperty("orders").GetInt32(), Money(totals, "revenue"), Money(totals, "averageOrder"), Money(totals, "paid"),
                Money(totals, "unpaid"), Money(totals, "refunded")));
        var honey = Assert.Single(sales.GetProperty("topProducts").EnumerateArray());
        Assert.Equal((5m, 500m), (Money(honey, "quantity"), Money(honey, "revenue")));
        Assert.Equal([("Asha", 280m), ("Ravi", 200m)],
            sales.GetProperty("topCustomers").EnumerateArray().Select(c => (c.Text("name"), Money(c, "revenue"))));

        var unpaid = await CallAsync(client, "unpaid_orders", new());
        Assert.Equal(200m, Money(Assert.Single(unpaid.GetProperty("outstanding").EnumerateArray()), "total"));
        var owes = Assert.Single(unpaid.GetProperty("orders").EnumerateArray());
        Assert.Equal((200m, 0m, 200m), (Money(owes, "total"), Money(owes, "paid"), Money(owes, "due")));

        var order = await CallAsync(client, "get_order", new() { ["order"] = asha.ToString() });
        Assert.Equal((500m, 280m, 220m), (Money(order, "total"), Money(order, "totalAfterRefunds"), Money(order, "refunded")));
        Assert.Equal(2, order.GetProperty("lines")[0].GetProperty("returned").GetInt32());
    }

    private static decimal Money(JsonElement of, string name) => of.GetProperty(name).GetDecimal();

    [IntegrationFact]
    public async Task PackagedStockListsWholeProductsWhenThereAreTooManyLots()
    {
        var farm = await factory.CreateFarmAsync("mcp-lots");
        var varietyId = await farm.CreateVarietyAsync(await farm.CreateCropAsync());
        var arugula = await farm.CreateProductAsync(varietyId, "Arugula 50g");
        var basil = await farm.CreateProductAsync(varietyId, "Basil 50g");
        await AddLotsAsync(farm, arugula, "A", 1, 2);
        await AddLotsAsync(farm, basil, "B", 1, 499);
        await using var client = await ConnectAsync(await CreateTokenAsync(farm));

        // 501 lots: Basil's last lot doesn't fit, so Basil is left out rather than shown with wrong totals.
        var all = await CallAsync(client, "packaged_stock", new());
        Assert.True(all.GetProperty("truncated").GetBoolean());
        var product = Assert.Single(all.GetProperty("products").EnumerateArray());
        Assert.StartsWith("Arugula", product.Text("product"), StringComparison.Ordinal);
        Assert.Equal(20, product.GetProperty("available").GetInt32());
        Assert.Equal(2, product.GetProperty("lots").GetArrayLength());

        var basilOnly = await CallAsync(client, "packaged_stock", new() { ["product"] = "basil" });
        Assert.False(basilOnly.GetProperty("truncated").GetBoolean());
        product = Assert.Single(basilOnly.GetProperty("products").EnumerateArray());
        Assert.Equal(4990, product.GetProperty("available").GetInt32());
        Assert.Equal(499, product.GetProperty("lots").GetArrayLength());

        // A single product with more lots than the cap keeps its true totals.
        await AddLotsAsync(farm, basil, "B", 500, 502);
        var tooMany = await CallAsync(client, "packaged_stock", new() { ["product"] = "basil" });
        Assert.True(tooMany.GetProperty("truncated").GetBoolean());
        product = Assert.Single(tooMany.GetProperty("products").EnumerateArray());
        Assert.Equal(5020, product.GetProperty("available").GetInt32());
        Assert.Equal(5020, product.GetProperty("onHand").GetInt32());
        Assert.Equal(500, product.GetProperty("lots").GetArrayLength());
    }

    private static Task AddLotsAsync(TestFarm farm, Guid productId, string prefix, int from, int to) =>
        IntegrationDatabase.ExecuteAsync(
            """
            insert into public.packaged_stock
                (organization_id, facility_id, product_id, package_lot_number, units_packaged, units_on_hand, pack_date, best_by_date)
            select @org, @facility, @product, @prefix || '-' || lpad(n::text, 4, '0'), 10, 10, current_date, current_date + 5
            from generate_series(@from, @to) n
            """,
            ("org", farm.OrganizationId), ("facility", farm.RequireFacility()), ("product", productId),
            ("prefix", prefix), ("from", from), ("to", to));

    [IntegrationFact]
    public async Task ATokenSeesOnlyWhatItsMembersRoleCan()
    {
        var farm = await factory.CreateFarmAsync("mcp-role");
        var (member, membershipId) = await InviteAsync(farm, new Dictionary<string, string> { ["orders"] = "view" });
        member.Dispose();
        var secret = McpTokens.Generate();
        await IntegrationDatabase.ExecuteAsync(
            """
            insert into public.mcp_tokens (organization_id, membership_id, name, token_hash, prefix)
            values (@org, @membership, 'Orders only', @hash, @prefix)
            """,
            ("org", farm.OrganizationId), ("membership", membershipId), ("hash", McpTokens.Hash(secret)), ("prefix", McpTokens.DisplayPrefix(secret)));

        await using var client = await ConnectAsync(secret);
        await CallAsync(client, "list_orders", new());
        var sales = await client.CallToolAsync("sales_summary", new Dictionary<string, object?>());
        Assert.True(sales.IsError);
        Assert.Contains("can't see sales reports", Text(sales), StringComparison.Ordinal);

        await IntegrationDatabase.ExecuteAsync(
            "update public.organization_memberships set status = 'suspended' where id = @membership",
            ("membership", membershipId));
        await Assert.ThrowsAnyAsync<Exception>(async () => await ConnectAsync(secret));
    }

    [IntegrationFact]
    public async Task ToolQueriesCannotWrite()
    {
        var farm = await factory.CreateFarmAsync("mcp-readonly");
        await using var scope = factory.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<AmbientTenantContext>().SetFarm(FarmId.From(farm.OrganizationId));
        scope.ServiceProvider.GetRequiredService<AmbientCallerContext>().Set(farm.UserId, farm.MembershipId);
        var mcp = scope.ServiceProvider.GetRequiredService<McpFarm>();

        var error = await Assert.ThrowsAsync<PostgresException>(() => mcp.QueryAsync(
            "update public.organizations set name = name || '!' where id = @org returning id",
            _ => { },
            r => r.GetGuid(0),
            CancellationToken.None));
        Assert.Equal(PostgresErrorCodes.ReadOnlySqlTransaction, error.SqlState);
    }

    private async Task<string> CreateTokenAsync(TestFarm farm)
    {
        var created = await farm.Client.PostExpectingAsync(TokensPath, new { name = "Test", expiresInDays = 30 }, HttpStatusCode.Created);
        return created.Text("secret");
    }

    private async Task<McpClient> ConnectAsync(string token)
    {
        var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/mcp"), TransportMode = HttpTransportMode.StreamableHttp },
            http,
            NullLoggerFactory.Instance,
            ownsHttpClient: true);
        return await McpClient.CreateAsync(transport);
    }

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        var result = await client.CallToolAsync(tool, arguments);
        Assert.False(result.IsError == true, $"{tool} failed: {Text(result)}");
        return JsonDocument.Parse(Text(result)).RootElement.Clone();
    }

    private static string Text(CallToolResult result) =>
        string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    private static StringContent JsonContent(string json) => new(json, System.Text.Encoding.UTF8, "application/json");

    private async Task<(HttpClient Client, Guid MembershipId)> InviteAsync(TestFarm farm, Dictionary<string, string> areas)
    {
        var email = $"member-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
        var invite = await farm.Client.PostExpectingAsync("/api/v1/organization/members", new
        {
            email,
            displayName = "Ravi",
            areas,
            owner = false,
            allFacilities = true,
        }, HttpStatusCode.Created);
        var membershipId = invite.Id();

        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        using (var preTenant = factory.CreateClient(TestTokens.Issue(userId, email)))
        {
            await preTenant.PostExpectingAsync($"/api/v1/me/invitations/{membershipId}/accept", new { }, HttpStatusCode.OK);
        }

        return (factory.CreateClient(TestTokens.Issue(userId, email, farm.OrganizationId, membershipId)), membershipId);
    }
}
