using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.Api.Security;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

/// <summary>A brand's team: adding people, joining by a private link, pausing, leaving and coming back.</summary>
[Collection(ApiCollection.Name)]
public sealed class TeamPageTests(ApiFactory factory)
{
    private const string Team = "/api/v1/organization/team";
    private const string Open = "/api/v1/team-invites/open";
    private const string Join = "/api/v1/team-invites/join";

    [IntegrationFact]
    public async Task SomeoneJoinsWithTheirLinkOnce()
    {
        var brand = await factory.CreateBrandAsync("team-join");
        var packer = await brand.RoleIdAsync("Packer");
        foreach (var refused in new object[]
        {
            new { name = " ", roleIds = new[] { packer } },
            new { name = "Ravi" },
            new { name = "Ravi", roleIds = Array.Empty<Guid>() },
            new { name = "Ravi", roleIds = new[] { Guid.NewGuid() } },
            new { name = "Ravi", phone = "call me", roleIds = new[] { packer } },
            new { name = "Ravi", roleIds = new[] { await brand.RoleIdAsync("Owner") } },
        })
        {
            await brand.Client.PostExpectingAsync(Team, refused, HttpStatusCode.BadRequest);
        }

        var added = await brand.Client.PostExpectingAsync(Team, new { name = " Ravi ", phone = "+91 98765 43210", roleIds = new[] { packer } }, HttpStatusCode.Created);
        var (person, code) = (added.GetProperty("person"), added.GetProperty("link").Text("code"));
        Assert.Equal(("Ravi", "invited", ""), (person.Text("name"), person.Text("status"), person.Text("email")));
        var daysLeft = added.GetProperty("link").GetProperty("endsAt").GetDateTimeOffset() - DateTimeOffset.UtcNow;
        Assert.InRange(daysLeft, TimeSpan.FromDays(7) - TimeSpan.FromMinutes(1), TimeSpan.FromDays(7) + TimeSpan.FromMinutes(30));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.team_invites where organization_id = @id and position(convert_to('" + code + "', 'UTF8') in code_hash) > 0", brand.OrganizationId));

        // Opening it, signed out, says what it's for and uses nothing up.
        using var anyone = factory.CreateClient();
        for (var i = 0; i < 2; i++)
        {
            var opened = await anyone.PostExpectingAsync(Open, new { code }, HttpStatusCode.OK);
            Assert.Equal(("open", "Ravi", "out", "Packer"),
                (opened.Text("state"), opened.Text("personName"), opened.Text("you"), opened.GetProperty("roles")[0].GetString()));
            Assert.False(string.IsNullOrEmpty(opened.Text("invitedBy")));
        }

        await anyone.PostExpectingAsync(Join, new { code }, HttpStatusCode.Unauthorized);
        foreach (var wrong in new[] { null, "", "short", new string('A', 24) })
        {
            Assert.Equal("unknown", (await anyone.PostExpectingAsync(Open, new { code = wrong }, HttpStatusCode.NotFound)).Text("code"));
        }

        using var ravi = await factory.JoinByLinkAsync(brand, code);
        var me = await ravi.GetExpectingOkAsync("/api/v1/me");
        Assert.Equal(brand.OrganizationId, me.GetProperty("activeOrganizationId").GetGuid());
        await ravi.GetExpectingOkAsync("/api/v1/orders");
        await ravi.SendExpectingAsync(HttpMethod.Get, Team, null, HttpStatusCode.Forbidden);
        await ravi.SendExpectingAsync(HttpMethod.Get, $"{Team}/history", null, HttpStatusCode.Forbidden);

        var joined = await PersonAsync(brand, person.Id());
        Assert.Equal(("active", me.Text("email"), false, ""), (joined.Text("status"), joined.Text("email"), joined.GetProperty("isYou").GetBoolean(), joined.Text("linkEndsAt")));
        Assert.NotEqual("", joined.Text("lastSeenAt"));

        Assert.Equal("used", (await anyone.PostExpectingAsync(Open, new { code }, HttpStatusCode.OK)).Text("state"));
        Assert.Equal("used", await RefusedJoinAsync(code));
        // The person who used it is told they're in, not that it's used.
        Assert.Equal("already_in", (await ravi.PostExpectingAsync(Join, new { code }, HttpStatusCode.Conflict)).Text("code"));
        Assert.Equal("in", (await ravi.PostExpectingAsync(Open, new { code }, HttpStatusCode.OK)).Text("you"));
        await brand.Client.PostExpectingAsync($"{Team}/{person.Id()}/link", new { }, HttpStatusCode.Conflict);
    }

    [IntegrationFact]
    public async Task ALinkThatEndedWasCancelledOrReplacedLetsNobodyIn()
    {
        var brand = await factory.CreateBrandAsync("team-links");
        var packer = await brand.RoleIdAsync("Packer");
        using var anyone = factory.CreateClient();

        // A new link stops the old one.
        var (ravi, first) = await brand.InviteAsync("Ravi", packer);
        var second = (await brand.Client.PostExpectingAsync($"{Team}/{ravi}/link", new { }, HttpStatusCode.OK)).GetProperty("link").Text("code");
        Assert.Equal("cancelled", await RefusedJoinAsync(first));

        // Too old.
        await IntegrationDatabase.ExecuteAsync(
            "update public.team_invites set created_at = now() - interval '8 days', ends_at = now() - interval '1 second' where membership_id = @id and cancelled_at is null", ("id", ravi));
        Assert.Equal("ended", await RefusedJoinAsync(second));
        Assert.Equal("ended", (await anyone.PostExpectingAsync(Open, new { code = second }, HttpStatusCode.OK)).Text("state"));

        // Cancelling the invite takes them off the list, and the link still says what happened.
        var (meena, third) = await brand.InviteAsync("Meena", packer);
        await brand.Client.PostExpectingAsync($"{Team}/{meena}/remove", new { }, HttpStatusCode.NoContent);
        Assert.DoesNotContain(await PeopleAsync(brand), p => p.Id() == meena);
        var cancelled = await anyone.PostExpectingAsync(Open, new { code = third }, HttpStatusCode.OK);
        Assert.Equal(("cancelled", ""), (cancelled.Text("state"), cancelled.Text("personName")));
        Assert.Equal("cancelled", await RefusedJoinAsync(third));

        // Whoever can make links loses the open ones they made when they stop, or they could come back with one.
        var (manager, managerId) = await factory.PersonAsync(brand, "Manager");
        var fourth = (await manager.PostExpectingAsync(Team, new { name = "Kiran", roleIds = new[] { packer } }, HttpStatusCode.Created)).GetProperty("link").Text("code");
        await brand.Client.PostExpectingAsync($"{Team}/{managerId}/pause", new { }, HttpStatusCode.OK);
        Assert.Equal("cancelled", await RefusedJoinAsync(fourth));
    }

    [IntegrationFact]
    public async Task TwoPeopleWithOneLinkCannotBothJoin()
    {
        var brand = await factory.CreateBrandAsync("team-race");
        var (_, code) = await brand.InviteAsync("Ravi", await brand.RoleIdAsync("Viewer"));
        var clients = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => SomeoneAsync()));
        var answers = await Task.WhenAll(clients.Select(client => client.PostAsJsonAsync(Join, new { code })));
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict, HttpStatusCode.Conflict, HttpStatusCode.Conflict], answers.Select(a => a.StatusCode).Order());
        Assert.Equal(2, (await PeopleAsync(brand)).Count);
    }

    [IntegrationFact]
    public async Task NobodyGivesAccessTheyDoNotHaveEvenThroughALink()
    {
        var brand = await factory.CreateBrandAsync("team-give");
        var money = (await brand.Client.PostExpectingAsync("/api/v1/organization/roles",
            new { name = "Money helper", areas = new Dictionary<string, string> { ["money"] = "edit" } }, HttpStatusCode.Created)).Id();
        var packer = await brand.RoleIdAsync("Packer");
        var (manager, _) = await factory.PersonAsync(brand, "Manager");
        await manager.PostExpectingAsync(Team, new { name = "Ravi", roleIds = new[] { money } }, HttpStatusCode.Forbidden);

        // A link for someone else's higher access would let the manager in with it.
        var (helper, _) = await brand.InviteAsync("Helper", money);
        await manager.PostExpectingAsync($"{Team}/{helper}/link", new { }, HttpStatusCode.Forbidden);

        // So would a link they made before an owner gave that person more.
        var added = await manager.PostExpectingAsync(Team, new { name = "Ravi", roleIds = new[] { packer } }, HttpStatusCode.Created);
        var (ravi, code) = (added.GetProperty("person").Id(), added.GetProperty("link").Text("code"));
        var changed = await brand.Client.SendExpectingAsync(HttpMethod.Patch, $"{Team}/{ravi}", new { roleIds = new[] { money } }, HttpStatusCode.OK);
        Assert.Equal("", changed.Text("linkEndsAt"));
        Assert.Equal("cancelled", await RefusedJoinAsync(code));

        // A paused person with more access than the manager stays paused.
        var (_, moneyPerson) = await factory.PersonAsync(brand, "Money helper");
        await brand.Client.PostExpectingAsync($"{Team}/{moneyPerson}/pause", new { }, HttpStatusCode.OK);
        await manager.PostExpectingAsync($"{Team}/{moneyPerson}/bring-back", new { }, HttpStatusCode.Forbidden);

        // Owners are out of a manager's reach, and nobody does this to themselves.
        foreach (var what in new[] { "pause", "remove" })
        {
            await manager.PostExpectingAsync($"{Team}/{brand.MembershipId}/{what}", new { }, HttpStatusCode.Forbidden);
            await brand.Client.PostExpectingAsync($"{Team}/{brand.MembershipId}/{what}", new { }, HttpStatusCode.Forbidden);
        }

        // Your own name is yours to change. Your own role isn't.
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, $"{Team}/{brand.MembershipId}", new { name = "Asha", phone = "" }, HttpStatusCode.OK);
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, $"{Team}/{brand.MembershipId}", new { roleIds = new[] { packer } }, HttpStatusCode.Forbidden);
    }

    [IntegrationFact]
    public async Task ABrandAlwaysKeepsAnOwner()
    {
        var brand = await factory.CreateBrandAsync("team-owner");
        Assert.Equal("last_owner", (await brand.Client.PostExpectingAsync($"{Team}/leave", new { }, HttpStatusCode.Conflict)).Text("code"));

        var (ravi, raviId) = await factory.PersonAsync(brand, "Viewer");
        var owner = await brand.Client.SendExpectingAsync(HttpMethod.Patch, $"{Team}/{raviId}", new { roleIds = new[] { await brand.RoleIdAsync("Owner") } }, HttpStatusCode.OK);
        Assert.True(owner.GetProperty("isOwner").GetBoolean());

        // Two owners leaving together: one of them stays.
        var left = await Task.WhenAll(brand.Client.PostAsJsonAsync($"{Team}/leave", new { }), ravi.PostAsJsonAsync($"{Team}/leave", new { }));
        Assert.Equal([HttpStatusCode.NoContent, HttpStatusCode.Conflict], left.Select(a => a.StatusCode).Order());
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.organization_memberships m
            join public.membership_roles mr on mr.membership_id = m.id join public.roles r on r.id = mr.role_id and r.code = 'owner'
            where m.organization_id = @id and m.status = 'active'
            """, brand.OrganizationId));
    }

    [IntegrationFact]
    public async Task PausingStopsEverythingAndBringingBackGivesTheSameRole()
    {
        var brand = await factory.CreateBrandAsync("team-pause");
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, $"{Team}/{brand.MembershipId}", new { name = "Asha" }, HttpStatusCode.OK);
        var (ravi, id) = await factory.PersonAsync(brand, "Viewer");
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, $"{Team}/{id}", new { roleIds = new[] { await brand.RoleIdAsync("Owner") } }, HttpStatusCode.OK);
        var token = (await ravi.PostExpectingAsync("/api/v1/mcp-tokens", new { name = "Claude", expiresInDays = 90 }, HttpStatusCode.Created)).Text("secret");
        var calendar = new Uri((await ravi.PostExpectingAsync("/api/v1/calendar-feed", new { }, HttpStatusCode.OK)).Text("url")).AbsolutePath;
        Assert.Equal((HttpStatusCode.OK, true), await KeysAsync(calendar, token));

        var paused = await brand.Client.PostExpectingAsync($"{Team}/{id}/pause", new { }, HttpStatusCode.OK);
        Assert.Equal(("paused", "Asha"), (paused.Text("status"), paused.Text("stoppedBy")));
        await ravi.SendExpectingAsync(HttpMethod.Get, "/api/v1/orders", null, HttpStatusCode.Forbidden);
        Assert.Equal((HttpStatusCode.NotFound, false), await KeysAsync(calendar, token));
        var session = await ravi.GetExpectingOkAsync("/api/v1/me");
        Assert.False(session.GetProperty("tokenRefreshRequired").GetBoolean());
        var me = Assert.Single(session.GetProperty("memberships").EnumerateArray());
        Assert.Equal(("suspended", "Asha"), (me.Text("status"), me.Text("askName")));

        // A new link for someone else doesn't get them back in, and isn't used up by trying.
        var (_, code) = await brand.InviteAsync("Meena", await brand.RoleIdAsync("Packer"));
        Assert.Equal("paused", (await ravi.PostExpectingAsync(Join, new { code }, HttpStatusCode.Conflict)).Text("code"));
        Assert.Equal("paused", (await ravi.PostExpectingAsync(Open, new { code }, HttpStatusCode.OK)).Text("you"));
        Assert.Equal("open", (await ravi.PostExpectingAsync(Open, new { code }, HttpStatusCode.OK)).Text("state"));

        var back = await brand.Client.PostExpectingAsync($"{Team}/{id}/bring-back", new { }, HttpStatusCode.OK);
        Assert.Equal(("active", "Owner"), (back.Text("status"), back.GetProperty("roles")[0].Text("name")));
        await ravi.GetExpectingOkAsync("/api/v1/orders");
        // Old keys stay off. They make new ones if they want them.
        Assert.Equal((HttpStatusCode.NotFound, false), await KeysAsync(calendar, token));
    }

    [IntegrationFact]
    public async Task SomeoneRemovedKeepsTheirNameAndCanComeBack()
    {
        var brand = await factory.CreateBrandAsync("team-remove");
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, $"{Team}/{brand.MembershipId}", new { name = "Asha" }, HttpStatusCode.OK);
        var packer = await brand.RoleIdAsync("Packer");
        var (ravi, id) = await factory.PersonAsync(brand, "Viewer");
        var userId = (await ravi.GetExpectingOkAsync("/api/v1/me")).GetProperty("userId").GetGuid();

        await brand.Client.PostExpectingAsync($"{Team}/{id}/remove", new { }, HttpStatusCode.NoContent);
        await brand.Client.PostExpectingAsync($"{Team}/{id}/remove", new { }, HttpStatusCode.NoContent);
        await ravi.SendExpectingAsync(HttpMethod.Get, "/api/v1/orders", null, HttpStatusCode.Forbidden);
        Assert.Empty((await ravi.GetExpectingOkAsync("/api/v1/me")).GetProperty("memberships").EnumerateArray());
        var gone = await PersonAsync(brand, id);
        Assert.Equal(("removed", "Ravi", "Asha", 0), (gone.Text("status"), gone.Text("name"), gone.Text("stoppedBy"), gone.GetProperty("roles").GetArrayLength()));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>("select count(*) from public.user_active_organizations where user_id = @id", userId));

        // Nobody has the role any more, so it can be counted and switched off.
        Assert.Equal(0, (await brand.Client.GetExpectingOkAsync("/api/v1/organization/roles")).EnumerateArray().Single(r => r.Text("name") == "Viewer").GetProperty("people").GetInt32());

        await brand.Client.PostExpectingAsync($"{Team}/{id}/bring-back", new { }, HttpStatusCode.BadRequest);
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, $"{Team}/{id}", new { roleIds = new[] { packer } }, HttpStatusCode.Conflict);
        var back = await brand.Client.PostExpectingAsync($"{Team}/{id}/bring-back", new { roleIds = new[] { packer } }, HttpStatusCode.OK);
        Assert.Equal(("active", "Packer"), (back.Text("status"), back.GetProperty("roles")[0].Text("name")));
        await ravi.GetExpectingOkAsync("/api/v1/orders");

        // They leave by themselves, and come back with a new link to the same record.
        await ravi.PostExpectingAsync($"{Team}/leave", new { }, HttpStatusCode.NoContent);
        Assert.True((await PersonAsync(brand, id)).GetProperty("leftThemselves").GetBoolean());
        var (again, code) = await brand.InviteAsync("Ravi Kumar", await brand.RoleIdAsync("Viewer"));
        using var newLogin = factory.CreateClient(TestTokens.Issue(userId, $"{userId:N}@integration.test"));
        Assert.Equal(id, (await newLogin.PostExpectingAsync(Join, new { code }, HttpStatusCode.OK)).GetProperty("membershipId").GetGuid());
        var people = await PeopleAsync(brand);
        Assert.DoesNotContain(people, p => p.Id() == again);
        var same = people.Single(p => p.Id() == id);
        Assert.Equal(("Ravi Kumar", "active", "Viewer"), (same.Text("name"), same.Text("status"), Assert.Single(same.GetProperty("roles").EnumerateArray()).Text("name")));

        Assert.Equal(
            ["person_joined", "person_added", "person_left", "person_brought_back", "person_removed", "person_joined", "person_added"],
            (await HistoryAsync(brand)).Select(line => line.Text("kind")));
        Assert.Equal(6, (await HistoryAsync(brand, $"?person={id}")).Count);
    }

    [IntegrationFact]
    public async Task OpenWorkGoesToSomeoneWhoCanDoIt()
    {
        var brand = await factory.CreateBrandAsync("team-work");
        var (rider, riderId) = await factory.PersonAsync(brand, "Rider");
        var (_, otherId) = await factory.PersonAsync(brand, "Rider", "Meena");
        var (_, packerId) = await factory.PersonAsync(brand, "Packer", "Kiran");
        var riderUser = (await rider.GetExpectingOkAsync("/api/v1/me")).GetProperty("userId").GetGuid();
        var open = await OrderForAsync(brand, riderUser, "packed");
        var done = await OrderForAsync(brand, riderUser, "delivered");
        var task = await TaskForAsync(brand, riderUser, "assigned");

        var work = await brand.Client.GetExpectingOkAsync($"{Team}/{riderId}/work");
        Assert.Equal((1, 1), (work.GetProperty("tasks").GetInt32(), work.GetProperty("deliveries").GetInt32()));
        Assert.Equal(["Meena"], work.GetProperty("deliveryTakers").EnumerateArray().Select(p => p.Text("name")).Except([(await PersonAsync(brand, brand.MembershipId)).Text("name")]));
        Assert.DoesNotContain("Kiran", work.GetProperty("taskTakers").EnumerateArray().Select(p => p.Text("name")));
        // Your own work, without who could take it. Nobody else's.
        Assert.Equal(1, (await rider.GetExpectingOkAsync($"{Team}/{riderId}/work")).GetProperty("deliveries").GetInt32());
        await rider.SendExpectingAsync(HttpMethod.Get, $"{Team}/{otherId}/work", null, HttpStatusCode.Forbidden);

        // Pausing leaves the work with them.
        await brand.Client.PostExpectingAsync($"{Team}/{riderId}/pause", new { }, HttpStatusCode.OK);
        Assert.Equal(riderUser, await DriverAsync(open));
        await brand.Client.PostExpectingAsync($"{Team}/{riderId}/bring-back", new { }, HttpStatusCode.OK);

        // A packer can't take deliveries, and someone who's gone can't keep them. Nothing changes.
        await brand.Client.PostExpectingAsync($"{Team}/{riderId}/remove", new { deliveriesTo = packerId }, HttpStatusCode.BadRequest);
        await brand.Client.PostExpectingAsync($"{Team}/{riderId}/remove", new { deliveriesTo = "keep" }, HttpStatusCode.BadRequest);
        Assert.Equal("active", (await PersonAsync(brand, riderId)).Text("status"));

        await brand.Client.PostExpectingAsync($"{Team}/{riderId}/remove", new { deliveriesTo = otherId, tasksTo = "nobody" }, HttpStatusCode.NoContent);
        Assert.Equal(await UserOfAsync(otherId), await DriverAsync(open));
        Assert.Equal(riderUser, await DriverAsync(done));
        Assert.Equal("pending", await IntegrationDatabase.ScalarAsync<string>(
            "select status::text from public.tasks where id = @id and assigned_to_user_id is null", task));
        var given = (await HistoryAsync(brand)).Single(line => line.Text("kind") == "work_given");
        Assert.Equal(("Ravi", "Meena", 1, 0), (given.Text("personName"), given.Text("givenToName"), given.GetProperty("givenDeliveries").GetInt32(), given.GetProperty("givenTasks").GetInt32()));
    }

    [IntegrationFact]
    public async Task HistoryReadsInWordsAndInPages()
    {
        var brand = await factory.CreateBrandAsync("team-history");
        var (_, id) = await factory.PersonAsync(brand, "Viewer");
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, $"{Team}/{id}", new { roleIds = new[] { await brand.RoleIdAsync("Packer") } }, HttpStatusCode.OK);
        var change = (await HistoryAsync(brand))[0];
        Assert.Equal(("access_changed", "Viewer", "Packer", true), (change.Text("kind"), change.GetProperty("rolesBefore")[0].GetString(), change.GetProperty("rolesAfter")[0].GetString(), change.GetProperty("byYou").GetBoolean()));
        Assert.Equal("""[{"area":"pack","level":"edit"}]""", change.GetProperty("gained").GetRawText());
        Assert.Equal("""[{"area":"deliveries","level":"view"},{"area":"catalog","level":"view"}]""", change.GetProperty("lost").GetRawText());

        for (var i = 0; i < 30; i++)
        {
            await brand.Client.PostExpectingAsync($"{Team}/{id}/{(i % 2 == 0 ? "pause" : "bring-back")}", new { }, HttpStatusCode.OK);
        }

        var page = await brand.Client.GetExpectingOkAsync($"{Team}/history");
        Assert.Equal((30, true), (page.GetProperty("lines").GetArrayLength(), page.GetProperty("hasOlder").GetBoolean()));
        var older = await brand.Client.GetExpectingOkAsync($"{Team}/history?before={page.GetProperty("lines")[29].GetProperty("id").GetInt64()}");
        Assert.Equal((3, false), (older.GetProperty("lines").GetArrayLength(), older.GetProperty("hasOlder").GetBoolean()));
    }

    [IntegrationFact]
    public async Task BrandsUseLinksAndFarmsUseEmail()
    {
        var brand = await factory.CreateBrandAsync("team-kinds");
        var member = $"/api/v1/organization/members/{brand.MembershipId}";
        foreach (var (method, path) in new[]
        {
            (HttpMethod.Post, "/api/v1/organization/members"), (HttpMethod.Post, $"{member}/invite-email"), (HttpMethod.Patch, member),
            (HttpMethod.Put, $"{member}/access"), (HttpMethod.Delete, member),
        })
        {
            var refused = await brand.Client.SendExpectingAsync(method, path, method == HttpMethod.Delete ? null : new { email = "a@b.co" }, HttpStatusCode.Conflict);
            Assert.Equal("team_on_website", refused.Text("code"));
        }

        // The right email alone lets nobody into a brand.
        var email = $"old-{Guid.NewGuid():N}@integration.test";
        var waiting = await IntegrationDatabase.ScalarAsync<Guid>(
            "insert into public.organization_memberships (organization_id, invited_email, status) values (@org, @email, 'pending_invite') returning id",
            ("org", brand.OrganizationId), ("email", email));
        using var hopeful = factory.CreateClient(TestTokens.Issue(await IntegrationDatabase.CreateAuthUserAsync(email), email));
        Assert.Empty((await hopeful.GetExpectingOkAsync("/api/v1/me/invitations")).EnumerateArray());
        await hopeful.PostExpectingAsync($"/api/v1/me/invitations/{waiting}/accept", new { }, HttpStatusCode.NotFound);

        var farm = await factory.CreateFarmAsync("team-farm");
        await farm.Client.SendExpectingAsync(HttpMethod.Get, Team, null, HttpStatusCode.NotFound);
        await farm.Client.GetExpectingOkAsync("/api/v1/organization/members");

        // Someone who joined by link has no invited email, and the list for tasks still works.
        var (ravi, _) = await factory.PersonAsync(brand, "Viewer");
        var listed = (await brand.Client.GetExpectingOkAsync("/api/v1/organization/members")).EnumerateArray().Single(m => m.Text("displayName") == "Ravi");
        Assert.Equal((await ravi.GetExpectingOkAsync("/api/v1/me")).Text("email"), listed.Text("email"));
    }

    [IntegrationFact]
    public async Task OneBrandCannotTouchAnothersTeam()
    {
        var mine = await factory.CreateBrandAsync("team-mine");
        var other = await factory.CreateBrandAsync("team-other");
        var (_, theirs) = await factory.PersonAsync(other, "Packer");
        var (invited, _) = await other.InviteAsync("Meena", await other.RoleIdAsync("Packer"));
        var packer = await mine.RoleIdAsync("Packer");
        await mine.Client.SendExpectingAsync(HttpMethod.Patch, $"{Team}/{theirs}", new { name = "Mine", roleIds = new[] { packer } }, HttpStatusCode.NotFound);
        await mine.Client.PostExpectingAsync($"{Team}/{invited}/link", new { }, HttpStatusCode.NotFound);
        await mine.Client.SendExpectingAsync(HttpMethod.Get, $"{Team}/{theirs}/work", null, HttpStatusCode.NotFound);
        foreach (var what in new[] { "pause", "bring-back", "remove" })
        {
            await mine.Client.PostExpectingAsync($"{Team}/{theirs}/{what}", new { roleIds = new[] { packer } }, HttpStatusCode.NotFound);
        }

        Assert.Empty(await HistoryAsync(mine, $"?person={theirs}"));
        await mine.Client.PostExpectingAsync(Team, new { name = "Ravi", roleIds = new[] { await other.RoleIdAsync("Packer") } }, HttpStatusCode.BadRequest);

        // My rider's work can't go to another brand's person.
        var (_, rider) = await factory.PersonAsync(mine, "Rider");
        await mine.Client.PostExpectingAsync($"{Team}/{rider}/remove", new { deliveriesTo = theirs }, HttpStatusCode.BadRequest);
    }

    private async Task<HttpClient> SomeoneAsync()
    {
        var email = $"someone-{Guid.NewGuid():N}@integration.test";
        return factory.CreateClient(TestTokens.Issue(await IntegrationDatabase.CreateAuthUserAsync(email), email));
    }

    private async Task<string> RefusedJoinAsync(string code)
    {
        using var someone = await SomeoneAsync();
        return (await someone.PostExpectingAsync(Join, new { code }, HttpStatusCode.Conflict)).Text("code");
    }

    /// <summary>What a calendar link answers, and whether an AI assistant's token still works.</summary>
    private async Task<(HttpStatusCode Calendar, bool Assistant)> KeysAsync(string calendar, string token)
    {
        using var client = factory.CreateClient();
        using var feed = await client.GetAsync(calendar);
        using var request = new HttpRequestMessage(HttpMethod.Post, McpTokens.Path)
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "tools/list", @params = new { } }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        using var answer = await client.SendAsync(request);
        return (feed.StatusCode, answer.StatusCode != HttpStatusCode.Unauthorized);
    }

    private static async Task<List<JsonElement>> PeopleAsync(TestFarm brand) => [.. (await brand.Client.GetExpectingOkAsync(Team)).EnumerateArray()];

    private static async Task<JsonElement> PersonAsync(TestFarm brand, Guid id) => (await PeopleAsync(brand)).Single(p => p.Id() == id);

    private static async Task<List<JsonElement>> HistoryAsync(TestFarm brand, string query = "") =>
        [.. (await brand.Client.GetExpectingOkAsync($"{Team}/history{query}")).GetProperty("lines").EnumerateArray()];

    private static Task<Guid> OrderForAsync(TestFarm brand, Guid rider, string status) => IntegrationDatabase.ScalarAsync<Guid>("""
        with who as (
            insert into public.customers (organization_id, name, currency, delivery_address_line1, delivery_city, delivery_postal_code, delivery_country)
            values (@org, 'Anu', 'INR', '1 Test Road', 'Hyderabad', '500001', 'IN') returning id)
        insert into public.sales_orders (organization_id, facility_id, customer_id, order_number, status, target_delivery_date, currency, channel,
            delivery_recipient_name, delivery_address_line1, delivery_city, delivery_postal_code, delivery_country, assigned_driver_user_id)
        select @org, @place, id, 'o' || substr(md5(random()::text), 1, 8), @status::public.sales_order_status, current_date, 'INR', 'spreadsheet',
            'Anu', '1 Test Road', 'Hyderabad', '500001', 'IN', @rider from who returning id
        """, ("org", brand.OrganizationId), ("place", brand.FacilityId), ("status", status), ("rider", rider));

    private static Task<Guid> TaskForAsync(TestFarm brand, Guid person, string status) => IntegrationDatabase.ScalarAsync<Guid>("""
        insert into public.tasks (organization_id, facility_id, task_number, category, title, status, assigned_to_user_id, assigned_at, due_date)
        values (@org, @place, 't' || substr(md5(random()::text), 1, 8), 'maintenance', 'Clean the shelf', @status::public.task_status, @person, now(), current_date) returning id
        """, ("org", brand.OrganizationId), ("place", brand.FacilityId), ("status", status), ("person", person));

    private static Task<Guid> DriverAsync(Guid order) =>
        IntegrationDatabase.ScalarAsync<Guid>("select assigned_driver_user_id from public.sales_orders where id = @id", order);

    private static Task<Guid> UserOfAsync(Guid membershipId) =>
        IntegrationDatabase.ScalarAsync<Guid>("select user_id from public.organization_memberships where id = @id", membershipId);
}
