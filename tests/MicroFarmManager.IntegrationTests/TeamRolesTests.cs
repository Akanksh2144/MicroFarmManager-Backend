using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.Api.Security;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

/// <summary>Ready-made roles, a brand's own roles, money settings and the team history.</summary>
[Collection(ApiCollection.Name)]
public sealed class TeamRolesTests(ApiFactory factory)
{
    private const string Roles = "/api/v1/organization/roles";

    [IntegrationFact]
    public async Task ABrandGetsShopRolesAndAFarmGetsGrowingOnesToo()
    {
        var brand = await factory.CreateBrandAsync("roles-list");
        var roles = await RolesAsync(brand.Client);
        Assert.Equal(
            ["Owner", "Manager", "Packer", "Customer support", "Products and stock", "Accountant", "Rider", "Viewer"],
            roles.Select(r => r.Text("name")));
        Assert.All(roles, r => Assert.True(r.GetProperty("isReadyMade").GetBoolean()));
        Assert.Equal([1, 0, 0, 0, 0, 0, 0, 0], roles.Select(r => r.GetProperty("people").GetInt32()));

        var manager = Areas(roles, "Manager");
        Assert.Equal(["money"], manager.Where(a => a.Value == "off").Select(a => a.Key));
        Assert.Equal("edit", Areas(roles, "Packer")["pack"]);
        Assert.Equal("view", Areas(roles, "Packer")["orders"]);
        Assert.Equal("off", Areas(roles, "Packer")["customers"]);
        Assert.Equal(("edit", "off"), (Areas(roles, "Accountant")["bill_downloads"], Areas(roles, "Accountant")["bills"]));
        Assert.Equal("off", Areas(roles, "Customer support")["refunds"]);

        // The ticking form offers the same roles to start from, and never Owner.
        var presets = (await brand.Client.GetExpectingOkAsync("/api/v1/organization/access-areas")).GetProperty("presets").EnumerateArray();
        Assert.Equal(["Manager", "Packer", "Customer support", "Products and stock", "Accountant", "Rider", "Viewer"], presets.Select(p => p.Text("name")));

        var farm = await factory.CreateFarmAsync("roles-farm");
        Assert.Contains("Grower", (await RolesAsync(farm.Client)).Select(r => r.Text("name")));
    }

    [IntegrationFact]
    public async Task AManagerRunsTheShopButCannotTouchMoneySettings()
    {
        var brand = await factory.CreateBrandAsync("roles-money");
        await TurnOnAsync(brand, "pos");
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, "/api/v1/organization", new { upiId = "brand@okicici", taxId = "36AABCU9603R1ZM" }, HttpStatusCode.OK);
        var (manager, membershipId) = await PersonAsync(brand, "Manager");

        foreach (var (method, path) in new (HttpMethod, string)[]
        {
            (HttpMethod.Put, "/api/v1/integrations/razorpay"),
            (HttpMethod.Post, "/api/v1/integrations/razorpay/webhook-secret/rotate"),
            (HttpMethod.Delete, "/api/v1/integrations/razorpay"),
            (HttpMethod.Put, "/api/v1/integrations/stripe"),
            (HttpMethod.Delete, "/api/v1/integrations/stripe"),
            (HttpMethod.Put, "/api/v1/integrations/shopify"),
            (HttpMethod.Post, "/api/v1/integrations/shopify/check"),
            (HttpMethod.Get, "/api/v1/integrations/shopify/locations"),
            (HttpMethod.Patch, "/api/v1/integrations/shopify"),
            (HttpMethod.Post, "/api/v1/integrations/shopify/oauth/start"),
            (HttpMethod.Delete, "/api/v1/integrations/shopify"),
            (HttpMethod.Post, "/api/v1/integrations/woocommerce/oauth/start"),
            (HttpMethod.Delete, "/api/v1/integrations/woocommerce"),
            (HttpMethod.Put, "/api/v1/integrations/whatsapp"),
            (HttpMethod.Patch, "/api/v1/integrations/whatsapp"),
            (HttpMethod.Delete, "/api/v1/integrations/whatsapp"),
            (HttpMethod.Post, "/api/v1/integrations/zoho-books/oauth/start"),
            (HttpMethod.Delete, "/api/v1/integrations/zoho-books"),
            (HttpMethod.Post, "/api/v1/integrations/quickbooks/oauth/start"),
            (HttpMethod.Delete, "/api/v1/integrations/quickbooks"),
            (HttpMethod.Post, "/api/v1/mcp-tokens"),
            (HttpMethod.Put, "/api/v1/messaging/apns"),
            (HttpMethod.Put, "/api/v1/messaging/apns/platforms"),
            (HttpMethod.Put, "/api/v1/gst-settings"),
        })
        {
            await AssertMoneyRefusedAsync(manager, method, path, method == HttpMethod.Delete ? null : new { });
        }

        await AssertMoneyRefusedAsync(manager, HttpMethod.Patch, "/api/v1/organization", new { upiId = "manager@okicici" });
        await AssertMoneyRefusedAsync(manager, HttpMethod.Patch, "/api/v1/organization", new { upiId = "" });
        await AssertMoneyRefusedAsync(manager, HttpMethod.Patch, "/api/v1/organization", new { taxId = "29AABCU9603R1ZM" });
        await AssertMoneyRefusedAsync(manager, HttpMethod.Put, "/api/v1/pos-settings", new { sellerDiscountPercent = 5, lockAfterMinutes = 5, gstType = "registered" });
        Assert.Equal("brand@okicici", await IntegrationDatabase.ScalarAsync<string>("select upi_id from public.organizations where id = @id", brand.OrganizationId));

        // The brand form sends every box, so unchanged money boxes must not stop a new name.
        var renamed = await manager.SendExpectingAsync(HttpMethod.Patch, "/api/v1/organization",
            new { name = "Managed Foods", upiId = "brand@okicici", taxId = "36aabcu9603r1zm" }, HttpStatusCode.OK);
        Assert.Equal("Managed Foods", renamed.Text("name"));
        await manager.SendExpectingAsync(HttpMethod.Put, "/api/v1/pos-settings", new { sellerDiscountPercent = 5, lockAfterMinutes = 5 }, HttpStatusCode.OK);
        foreach (var allowed in new[] { "/api/v1/gst-settings", "/api/v1/integrations/razorpay", "/api/v1/mcp-tokens", "/api/v1/customers", "/api/v1/pos-settings" })
        {
            await manager.GetExpectingOkAsync(allowed);
        }

        // An owner can still allow it.
        await brand.Client.SendExpectingAsync(HttpMethod.Put, $"/api/v1/organization/members/{membershipId}/access",
            new { areas = new Dictionary<string, string> { ["money"] = "edit" } }, HttpStatusCode.OK);
        await manager.SendExpectingAsync(HttpMethod.Patch, "/api/v1/organization", new { upiId = "shop@okicici" }, HttpStatusCode.OK);
    }

    [IntegrationFact]
    public async Task ChangingARoleChangesEveryoneWhoHasItStraightAway()
    {
        var brand = await factory.CreateBrandAsync("roles-own");
        var role = await brand.Client.PostExpectingAsync(Roles, new
        {
            name = " Weekend help ",
            description = "Packs at weekends",
            areas = new Dictionary<string, string> { ["orders"] = "view" },
        }, HttpStatusCode.Created);
        Assert.Equal(("Weekend help", false, true, 0),
            (role.Text("name"), role.GetProperty("isReadyMade").GetBoolean(), role.GetProperty("isActive").GetBoolean(), role.GetProperty("people").GetInt32()));

        var (ravi, membershipId) = await PersonAsync(brand, "Weekend help");
        await ravi.GetExpectingOkAsync("/api/v1/orders");
        await ravi.SendExpectingAsync(HttpMethod.Get, "/api/v1/customers", null, HttpStatusCode.Forbidden);

        var changed = await brand.Client.SendExpectingAsync(HttpMethod.Patch, $"{Roles}/{role.Id()}", new
        {
            areas = new Dictionary<string, string> { ["orders"] = "off", ["customers"] = "view" },
        }, HttpStatusCode.OK);
        Assert.Equal(1, changed.GetProperty("people").GetInt32());
        await ravi.GetExpectingOkAsync("/api/v1/customers");
        await ravi.SendExpectingAsync(HttpMethod.Get, "/api/v1/orders", null, HttpStatusCode.Forbidden);

        // Someone still has it, so it stays on.
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, $"{Roles}/{role.Id()}", new { isActive = false }, HttpStatusCode.Conflict);
        await GiveAsync(brand.Client, membershipId, (await RoleIdAsync(brand, "Packer")), HttpStatusCode.OK);
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, $"{Roles}/{role.Id()}", new { isActive = false }, HttpStatusCode.OK);
        await GiveAsync(brand.Client, membershipId, role.Id(), HttpStatusCode.BadRequest);
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, $"{Roles}/{role.Id()}", new { isActive = true }, HttpStatusCode.OK);

        Assert.Equal(
            [
                "role_made | Weekend help |  |  | orders:view | ",
                "person_added | Ravi |  |  |  | ",
                "person_joined | Ravi |  |  |  | ",
                "access_changed | Ravi |  | Weekend help | orders:view | ",
                "role_changed | Weekend help |  |  | customers:view | orders:view",
                "access_changed | Ravi | Weekend help | Packer | inventory:view,orders:fulfill,orders:view,production:yield_record | customers:view",
                "role_switched_off | Weekend help |  |  |  | ",
                "role_switched_on | Weekend help |  |  |  | ",
            ],
            await HistoryAsync(brand));
    }

    [IntegrationFact]
    public async Task ReadyMadeRolesAreCopiedAndNeverChanged()
    {
        var brand = await factory.CreateBrandAsync("roles-copy");
        var manager = await RoleIdAsync(brand, "Manager");
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, $"{Roles}/{manager}", new { name = "Boss" }, HttpStatusCode.Conflict);

        var copy = await brand.Client.PostExpectingAsync(Roles, new
        {
            name = "Shop lead",
            copyOf = manager,
            areas = new Dictionary<string, string> { ["refunds"] = "off" },
        }, HttpStatusCode.Created);
        var areas = Areas([copy], "Shop lead");
        Assert.Equal(["money", "refunds"], areas.Where(a => a.Value == "off").Select(a => a.Key).Order());
        Assert.Equal("edit", areas["orders"]);

        foreach (var refused in new object[]
        {
            new { name = "Packer", areas = new Dictionary<string, string> { ["orders"] = "view" } },
            new { name = "shop LEAD ", areas = new Dictionary<string, string> { ["orders"] = "view" } },
            new { name = " ", areas = new Dictionary<string, string> { ["orders"] = "view" } },
            new { name = "Nothing", areas = new Dictionary<string, string> { ["orders"] = "off" } },
            new { name = "Nothing" },
            new { name = "Unknown", areas = new Dictionary<string, string> { ["moon"] = "edit" } },
            new { name = "Second owner", copyOf = await RoleIdAsync(brand, "Owner") },
        })
        {
            await brand.Client.PostExpectingAsync(Roles, refused, HttpStatusCode.BadRequest);
        }

        // Another brand's role is out of reach.
        var other = await factory.CreateBrandAsync("roles-other");
        await other.Client.SendExpectingAsync(HttpMethod.Patch, $"{Roles}/{copy.Id()}", new { name = "Mine" }, HttpStatusCode.NotFound);
        await other.Client.PostExpectingAsync(Roles, new { name = "Mine", copyOf = copy.Id() }, HttpStatusCode.BadRequest);
        var (_, theirs) = await PersonAsync(other, "Viewer");
        await GiveAsync(other.Client, theirs, copy.Id(), HttpStatusCode.BadRequest);
    }

    [IntegrationFact]
    public async Task AManagerGivesOnlyRolesWithinTheirOwnAccess()
    {
        var brand = await factory.CreateBrandAsync("roles-give");
        var money = (await brand.Client.PostExpectingAsync(Roles, new
        {
            name = "Money helper",
            areas = new Dictionary<string, string> { ["money"] = "edit" },
        }, HttpStatusCode.Created)).Id();
        var (manager, managerId) = await PersonAsync(brand, "Manager");
        var (_, packerId) = await PersonAsync(brand, "Packer");

        await GiveAsync(manager, packerId, await RoleIdAsync(brand, "Viewer"), HttpStatusCode.OK);
        await GiveAsync(manager, packerId, money, HttpStatusCode.Forbidden);
        await GiveAsync(manager, packerId, await RoleIdAsync(brand, "Owner"), HttpStatusCode.Forbidden);
        await GiveAsync(manager, managerId, await RoleIdAsync(brand, "Viewer"), HttpStatusCode.Forbidden);
        await GiveAsync(manager, brand.MembershipId, await RoleIdAsync(brand, "Viewer"), HttpStatusCode.Forbidden);
        await manager.PostExpectingAsync(Roles, new { name = "Mine", areas = new Dictionary<string, string> { ["orders"] = "view" } }, HttpStatusCode.Forbidden);
        await manager.SendExpectingAsync(HttpMethod.Patch, $"{Roles}/{money}", new { name = "Mine" }, HttpStatusCode.Forbidden);

        // The last owner keeps the brand, and a second one can be made and stepped down.
        await GiveAsync(brand.Client, brand.MembershipId, await RoleIdAsync(brand, "Viewer"), HttpStatusCode.Forbidden);
        await GiveAsync(brand.Client, packerId, await RoleIdAsync(brand, "Owner"), HttpStatusCode.OK);
        await GiveAsync(brand.Client, packerId, await RoleIdAsync(brand, "Viewer"), HttpStatusCode.OK);
    }

    [IntegrationFact]
    public async Task RolesAndTicksReplaceEachOther()
    {
        var brand = await factory.CreateBrandAsync("roles-ticks");
        var (_, membershipId) = await PersonAsync(brand, "Packer");
        var access = $"/api/v1/organization/members/{membershipId}/access";

        var ticked = await brand.Client.SendExpectingAsync(HttpMethod.Put, access, new { areas = new Dictionary<string, string> { ["orders"] = "off", ["pack"] = "off" } }, HttpStatusCode.OK);
        Assert.Empty(ticked.GetProperty("roles").EnumerateArray());
        Assert.Equal(["inventory:view"], Codes(ticked.GetProperty("effectivePermissions")));

        Guid[] two = [await RoleIdAsync(brand, "Packer"), await RoleIdAsync(brand, "Rider")];
        var both = await brand.Client.SendExpectingAsync(HttpMethod.Put, access, new { roleIds = two }, HttpStatusCode.OK);
        Assert.Equal(["driver", "packer"], Codes(both.GetProperty("roles")));
        Assert.Empty(both.GetProperty("grants").EnumerateArray());
        Assert.Contains("deliveries:complete", Codes(both.GetProperty("effectivePermissions")));

        await brand.Client.SendExpectingAsync(HttpMethod.Put, access, new { roleIds = Array.Empty<Guid>() }, HttpStatusCode.BadRequest);
        await brand.Client.SendExpectingAsync(HttpMethod.Put, access, new { roleIds = two, owner = true }, HttpStatusCode.BadRequest);
        await brand.Client.SendExpectingAsync(HttpMethod.Put, access, new { roleIds = new[] { Guid.NewGuid() } }, HttpStatusCode.BadRequest);
    }

    [IntegrationFact]
    public async Task PausingBringingBackAndRemovingAreWrittenDown()
    {
        var brand = await factory.CreateBrandAsync("roles-history");
        var (ravi, membershipId) = await PersonAsync(brand, "Viewer");
        var person = $"/api/v1/organization/members/{membershipId}";
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, person, new { status = "suspended" }, HttpStatusCode.OK);
        await ravi.SendExpectingAsync(HttpMethod.Get, "/api/v1/orders", null, HttpStatusCode.Forbidden);
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, person, new { status = "suspended", jobTitle = "Helper" }, HttpStatusCode.OK);
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, person, new { status = "active" }, HttpStatusCode.OK);
        using (var removed = await brand.Client.DeleteAsync(person))
        {
            await removed.AssertStatusAsync(HttpStatusCode.NoContent);
        }

        Assert.Equal(["person_paused", "person_brought_back", "person_removed"],
            (await HistoryAsync(brand)).Select(line => line.Split(" | ")[0]).Skip(3));
        Assert.Equal(6L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.team_history where organization_id = @id and person_name = 'Ravi' and membership_id is null and actor_name is not null",
            brand.OrganizationId));
    }

    [IntegrationFact]
    public async Task AFarmsCropTeamKeepsItsAppSetupAndABrandsDoesNot()
    {
        var farm = await factory.CreateFarmAsync("roles-app-farm");
        using var grower = await factory.MemberAsync(farm, "catalog", "edit");
        using var kept = await grower.PutAsJsonAsync("/api/v1/messaging/apns/platforms", new { });
        Assert.DoesNotContain(MoneySettings.Denied, await kept.Content.ReadAsStringAsync());

        var brand = await factory.CreateBrandAsync("roles-app-brand");
        using var products = await factory.MemberAsync(brand, "catalog", "edit");
        await AssertMoneyRefusedAsync(products, HttpMethod.Put, "/api/v1/messaging/apns/platforms", new { });
    }

    private static async Task AssertMoneyRefusedAsync(HttpClient client, HttpMethod method, string path, object? body)
    {
        var refused = await client.SendExpectingAsync(method, path, body, HttpStatusCode.Forbidden);
        Assert.True(refused.Text("detail") == MoneySettings.Denied, $"{method} {path} said: {refused}");
    }

    private static Task TurnOnAsync(TestFarm brand, string module) =>
        brand.Client.SendExpectingAsync(HttpMethod.Put, $"/api/v1/organization/modules/{module}", new { enabled = true }, HttpStatusCode.OK);

    /// <summary>Someone who joined the brand and has only this role.</summary>
    private async Task<(HttpClient Client, Guid MembershipId)> PersonAsync(TestFarm brand, string role)
    {
        var client = await factory.MemberAsync(brand, []);
        var me = await client.GetExpectingOkAsync("/api/v1/me");
        var membershipId = (await brand.Client.GetExpectingOkAsync("/api/v1/organization/members")).EnumerateArray()
            .Single(m => m.Text("email") == me.Text("email")).Id();
        await GiveAsync(brand.Client, membershipId, await RoleIdAsync(brand, role), HttpStatusCode.OK);
        return (client, membershipId);
    }

    private static Task<JsonElement> GiveAsync(HttpClient client, Guid membershipId, Guid roleId, HttpStatusCode expected) =>
        client.SendExpectingAsync(HttpMethod.Put, $"/api/v1/organization/members/{membershipId}/access", new { roleIds = new[] { roleId } }, expected);

    private static async Task<List<JsonElement>> RolesAsync(HttpClient client) =>
        [.. (await client.GetExpectingOkAsync(Roles)).EnumerateArray()];

    private static async Task<Guid> RoleIdAsync(TestFarm brand, string name) =>
        (await RolesAsync(brand.Client)).Single(r => r.Text("name") == name).Id();

    private static Dictionary<string, string?> Areas(IEnumerable<JsonElement> roles, string name) =>
        roles.Single(r => r.Text("name") == name).GetProperty("areas").EnumerateObject().ToDictionary(a => a.Name, a => a.Value.GetString());

    private static string[] Codes(JsonElement codes) => [.. codes.EnumerateArray().Select(c => c.GetString()!)];

    /// <summary>Each line as: what happened, to whom, roles before, roles after, gained, lost.</summary>
    private static async Task<List<string>> HistoryAsync(TestFarm brand)
    {
        await using var connection = await IntegrationDatabase.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            select concat_ws(' | ', kind, coalesce(person_name, role_name), array_to_string(roles_before, ','),
                array_to_string(roles_after, ','), array_to_string(gained, ','), array_to_string(lost, ','))
            from public.team_history where organization_id = @org order by id
            """;
        command.Parameters.AddWithValue("org", brand.OrganizationId);
        var lines = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            lines.Add(reader.GetString(0));
        }

        return lines;
    }
}
