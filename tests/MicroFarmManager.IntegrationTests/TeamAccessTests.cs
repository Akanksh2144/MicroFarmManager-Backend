using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class TeamAccessTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task InvitedMemberGetsExactlyTheTickedAreas()
    {
        var farm = await factory.CreateFarmAsync("team");
        var (member, membershipId) = await InviteAndAcceptAsync(farm, new Dictionary<string, string>
        {
            ["pack"] = "edit",
            ["inventory"] = "view",
        });

        var me = await member.GetExpectingOkAsync("/api/v1/me");
        var permissions = Codes(me.GetProperty("permissions"));
        Assert.Contains("orders:fulfill", permissions);
        Assert.Contains("inventory:view", permissions);
        Assert.DoesNotContain("inventory:adjust", permissions);
        Assert.DoesNotContain("staff:view", permissions);
        Assert.Empty(me.GetProperty("appRoles").EnumerateArray());

        var members = await farm.Client.GetExpectingOkAsync("/api/v1/organization/members");
        var row = members.EnumerateArray().Single(m => m.Id() == membershipId);
        Assert.False(row.GetProperty("isOwner").GetBoolean());
        Assert.Equal("+91 90000 11111", row.Text("phone"));
        Assert.Equal("edit", row.GetProperty("areas").Text("pack"));
        Assert.Equal("view", row.GetProperty("areas").Text("inventory"));
        Assert.Equal("off", row.GetProperty("areas").Text("team"));

        var owner = members.EnumerateArray().Single(m => m.Id() == farm.MembershipId);
        Assert.True(owner.GetProperty("isOwner").GetBoolean());
        Assert.Equal("edit", owner.GetProperty("areas").Text("team"));
    }

    [IntegrationFact]
    public async Task OwnerChangesAccessAndMemberCannotGiveWhatTheyLack()
    {
        var farm = await factory.CreateFarmAsync("team-edit");
        var (member, membershipId) = await InviteAndAcceptAsync(farm, new Dictionary<string, string>
        {
            ["team"] = "edit",
            ["tasks"] = "view",
        });

        var updated = await farm.Client.SendExpectingAsync(HttpMethod.Put, $"/api/v1/organization/members/{membershipId}/access", new
        {
            areas = new Dictionary<string, string> { ["tasks"] = "edit", ["grow"] = "view" },
        }, HttpStatusCode.OK);
        Assert.Equal("edit", updated.GetProperty("areas").Text("tasks"));
        Assert.Equal("view", updated.GetProperty("areas").Text("grow"));
        Assert.Equal("edit", updated.GetProperty("areas").Text("team"));

        // The member manages the team but holds no inventory access, so cannot hand it out.
        using var escalation = await member.PostAsJsonAsync("/api/v1/organization/members", new
        {
            email = $"helper-{Guid.NewGuid():N}@integration.test",
            areas = new Dictionary<string, string> { ["inventory"] = "edit" },
        });
        await escalation.AssertStatusAsync(HttpStatusCode.Forbidden);

        // Nor change the owner, nor their own access.
        await member.SendExpectingAsync(HttpMethod.Put, $"/api/v1/organization/members/{farm.MembershipId}/access", new
        {
            owner = false,
        }, HttpStatusCode.Forbidden);
        await member.SendExpectingAsync(HttpMethod.Put, $"/api/v1/organization/members/{membershipId}/access", new
        {
            areas = new Dictionary<string, string> { ["grow"] = "edit" },
        }, HttpStatusCode.Forbidden);
    }

    [IntegrationFact]
    public async Task OwnerAccessCannotBeNarrowed()
    {
        var farm = await factory.CreateFarmAsync("team-owner");
        var (_, membershipId) = await InviteAndAcceptAsync(farm, new Dictionary<string, string>(), owner: true);

        using var narrowed = await farm.Client.PutAsJsonAsync($"/api/v1/organization/members/{membershipId}/access", new
        {
            areas = new Dictionary<string, string> { ["grow"] = "off" },
        });
        await narrowed.AssertStatusAsync(HttpStatusCode.BadRequest);

        var demoted = await farm.Client.SendExpectingAsync(HttpMethod.Put, $"/api/v1/organization/members/{membershipId}/access", new
        {
            owner = false,
            areas = new Dictionary<string, string> { ["tasks"] = "view" },
        }, HttpStatusCode.OK);
        Assert.False(demoted.GetProperty("isOwner").GetBoolean());
        Assert.Equal(["tasks:view"], Codes(demoted.GetProperty("effectivePermissions")));
    }

    [IntegrationFact]
    public async Task CatalogListsAreasAndPresetsWithoutOwner()
    {
        var farm = await factory.CreateFarmAsync("team-catalog");
        var catalog = await farm.Client.GetExpectingOkAsync("/api/v1/organization/access-areas");

        var areas = catalog.GetProperty("areas").EnumerateArray().Select(a => a.Text("code")).ToList();
        Assert.Contains("catalog", areas);
        Assert.Contains("team", areas);

        var presets = catalog.GetProperty("presets").EnumerateArray().ToList();
        Assert.DoesNotContain(presets, p => p.Text("code") == "owner");
        var driver = presets.Single(p => p.Text("code") == "driver");
        Assert.Equal("edit", driver.GetProperty("areas").Text("deliveries"));
        Assert.Equal("off", driver.GetProperty("areas").Text("orders"));
    }

    [IntegrationFact]
    public async Task InviteEmailsThePersonAndCanBeResentUntilAccepted()
    {
        var farm = await factory.CreateFarmAsync("team-email");
        var email = $"invitee-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
        var invite = await farm.Client.PostExpectingAsync("/api/v1/organization/members", new
        {
            email,
            areas = new Dictionary<string, string> { ["tasks"] = "view" },
        }, HttpStatusCode.Created);
        var membershipId = invite.Id();
        Assert.Equal("sent", invite.Text("inviteEmail"));
        Assert.StartsWith("Integration team-email", Assert.Single(factory.InviteEmails.SentTo(email)));

        var resent = await farm.Client.PostExpectingAsync($"/api/v1/organization/members/{membershipId}/invite-email", new { }, HttpStatusCode.OK);
        Assert.Equal("sent", resent.Text("inviteEmail"));
        Assert.Equal(2, factory.InviteEmails.SentTo(email).Count);

        factory.InviteEmails.NextResult = Api.Integrations.InviteEmailResult.NotConfigured;
        try
        {
            await farm.Client.PostExpectingAsync($"/api/v1/organization/members/{membershipId}/invite-email", new { }, HttpStatusCode.ServiceUnavailable);
        }
        finally
        {
            factory.InviteEmails.NextResult = Api.Integrations.InviteEmailResult.Sent;
        }

        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        using (var preTenant = factory.CreateClient(TestTokens.Issue(userId, email)))
        {
            await preTenant.PostExpectingAsync($"/api/v1/me/invitations/{membershipId}/accept", new { }, HttpStatusCode.OK);
        }

        await farm.Client.PostExpectingAsync($"/api/v1/organization/members/{membershipId}/invite-email", new { }, HttpStatusCode.Conflict);
        await farm.Client.PostExpectingAsync($"/api/v1/organization/members/{Guid.NewGuid()}/invite-email", new { }, HttpStatusCode.NotFound);

        var (member, _) = await InviteAndAcceptAsync(farm, new Dictionary<string, string> { ["tasks"] = "view" });
        await member.PostExpectingAsync($"/api/v1/organization/members/{membershipId}/invite-email", new { }, HttpStatusCode.Forbidden);
    }

    [IntegrationFact]
    public async Task FacilityLimitedManagerOnlyManagesMembersWithinTheirFacilities()
    {
        var farm = await factory.CreateFarmAsync("team-facility");
        var north = farm.RequireFacility();
        var south = (await farm.Client.PostExpectingAsync("/api/v1/facilities", new
        {
            name = "South Shed",
            code = $"S{Guid.NewGuid():N}"[..8],
            country = "IN",
        }, HttpStatusCode.Created)).Id();

        var (manager, _) = await InviteAndAcceptAsync(farm, new Dictionary<string, string> { ["team"] = "edit", ["tasks"] = "edit" }, facilityIds: [north]);
        var (_, northMember) = await InviteAndAcceptAsync(farm, new Dictionary<string, string> { ["tasks"] = "view" }, facilityIds: [north]);
        var (_, southMember) = await InviteAndAcceptAsync(farm, new Dictionary<string, string> { ["tasks"] = "view" }, facilityIds: [south]);
        var (_, everywhereMember) = await InviteAndAcceptAsync(farm, new Dictionary<string, string> { ["tasks"] = "view" });

        foreach (var outOfReach in new[] { southMember, everywhereMember })
        {
            await manager.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/organization/members/{outOfReach}", new { status = "suspended" }, HttpStatusCode.Forbidden);
            await manager.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/organization/members/{outOfReach}", new { jobTitle = "Lead" }, HttpStatusCode.Forbidden);
            await manager.SendExpectingAsync(HttpMethod.Put, $"/api/v1/organization/members/{outOfReach}/access", new
            {
                areas = new Dictionary<string, string> { ["tasks"] = "edit" },
            }, HttpStatusCode.Forbidden);
            using var removed = await manager.DeleteAsync($"/api/v1/organization/members/{outOfReach}");
            await removed.AssertStatusAsync(HttpStatusCode.Forbidden);
        }

        await manager.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/organization/members/{northMember}", new { jobTitle = "Lead" }, HttpStatusCode.OK);
        await manager.SendExpectingAsync(HttpMethod.Put, $"/api/v1/organization/members/{northMember}/access", new
        {
            areas = new Dictionary<string, string> { ["tasks"] = "edit" },
        }, HttpStatusCode.OK);
        await farm.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/organization/members/{southMember}", new { status = "suspended" }, HttpStatusCode.OK);
    }

    [IntegrationFact]
    public async Task SessionFollowsTheChosenFarmWhenTheCallerBelongsToTwo()
    {
        var home = await factory.CreateFarmAsync("two-farms-home");
        var other = await factory.CreateFarmAsync("two-farms-other");
        var invite = await other.Client.PostExpectingAsync("/api/v1/organization/members", new
        {
            email = home.Email,
            displayName = "Visiting owner",
            areas = new Dictionary<string, string> { ["pack"] = "edit" },
            allFacilities = true,
        }, HttpStatusCode.Created);
        var otherMembershipId = invite.Id();

        using var session = factory.CreateClient(TestTokens.Issue(home.UserId, home.Email));
        await session.PostExpectingAsync($"/api/v1/me/invitations/{otherMembershipId}/accept", new { }, HttpStatusCode.OK);

        await session.PostExpectingAsync("/api/v1/me/active-organization", new { organizationId = other.OrganizationId }, HttpStatusCode.OK);
        var me = await session.GetExpectingOkAsync("/api/v1/me");
        Assert.Equal(2, me.GetProperty("memberships").GetArrayLength());
        Assert.Equal(other.OrganizationId, me.GetProperty("activeOrganizationId").GetGuid());
        Assert.Equal(otherMembershipId, me.GetProperty("activeMembershipId").GetGuid());
        var permissions = Codes(me.GetProperty("permissions"));
        Assert.Contains("orders:fulfill", permissions);
        Assert.DoesNotContain("staff:view", permissions);
        Assert.True(me.GetProperty("tokenRefreshRequired").GetBoolean());

        await session.PostExpectingAsync("/api/v1/me/active-organization", new { organizationId = home.OrganizationId }, HttpStatusCode.OK);
        me = await session.GetExpectingOkAsync("/api/v1/me");
        Assert.Equal(home.OrganizationId, me.GetProperty("activeOrganizationId").GetGuid());
        Assert.Equal(home.MembershipId, me.GetProperty("activeMembershipId").GetGuid());
        Assert.Contains("staff:view", Codes(me.GetProperty("permissions")));
    }

    private async Task<(HttpClient Client, Guid MembershipId)> InviteAndAcceptAsync(
        TestFarm farm,
        Dictionary<string, string> areas,
        bool owner = false,
        Guid[]? facilityIds = null)
    {
        var email = $"member-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
        var invite = await farm.Client.PostExpectingAsync("/api/v1/organization/members", new
        {
            email,
            displayName = "Ravi",
            jobTitle = "Packer",
            phone = "+91 90000 11111",
            notes = "Weekend shifts",
            areas,
            owner,
            allFacilities = facilityIds is null,
            facilityIds,
        }, HttpStatusCode.Created);
        var membershipId = invite.Id();

        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        using (var preTenant = factory.CreateClient(TestTokens.Issue(userId, email)))
        {
            await preTenant.PostExpectingAsync($"/api/v1/me/invitations/{membershipId}/accept", new { }, HttpStatusCode.OK);
        }

        return (factory.CreateClient(TestTokens.Issue(userId, email, farm.OrganizationId, membershipId)), membershipId);
    }

    private static List<string> Codes(JsonElement array) =>
        array.EnumerateArray().Select(e => e.GetString()!).Order(StringComparer.Ordinal).ToList();
}
