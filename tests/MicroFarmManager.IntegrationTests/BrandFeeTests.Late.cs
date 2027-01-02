using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;

namespace MicroFarmManager.IntegrationTests;

/// <summary>
/// A bill that isn't paid: what its owner is told and when, and our team pausing the brand's online orders. Nothing pauses by
/// itself, the brand's own work never stops, and paying ends it.
/// </summary>
public sealed partial class BrandFeeTests
{
    private const string OnlineOrders = $"{Plan}/online-orders";

    [IntegrationFact]
    public async Task ALateBillGoesThroughEveryStepAndPayingItEndsThePause()
    {
        var team = await TeamAsync();
        await SaveDetailsAsync(team);
        var shop = await factory.ShopAsync("late-steps");
        var who = await factory.ShopperAsync();
        var (brand, place) = (shop.Brand, $"{Brands}/{shop.Brand.OrganizationId}");
        var id = await LateAsync(brand, dueIn: 3);
        var owner = await OwnerEmailAsync(brand);
        List<string> Heard() => [.. factory.Emails.SentTo(owner).Select(s => s.Subject)];
        async Task RoundAsync(string subject)
        {
            await RunWorkerAsync(() => Heard().Contains(subject));
            // Every round after it finds nothing to say.
            await RunWorkerAsync(() => false, wait: 1);
            Assert.Single(Heard(), subject);
        }

        // Three days before it's due there's nothing but the bill itself.
        var month = $"{Month.AddMonths(-3):MMMM yyyy}";
        await RoundAsync($"Your bill for {month} is ₹4,000");
        Assert.Empty(Notices(await team.GetExpectingOkAsync(place)));
        Assert.Single(Heard());

        await DaysPassAsync(brand, 1);
        await RoundAsync($"Your bill for {month} is due on {Long(Today.AddDays(2))}");
        await DaysPassAsync(brand, 2);
        await RunWorkerAsync(() => false, wait: 1);
        Assert.Equal(2, Heard().Count);

        await DaysPassAsync(brand, 1);
        await RoundAsync($"Your bill for {month} is late");
        Assert.Equal(JsonValueKind.Null, Assert.Single(Bills(await PlanAsync(brand))).GetProperty("pauseFrom").ValueKind);

        // A week late, with 8 days to go. The brand's own page names the same day.
        await DaysPassAsync(brand, 6);
        await RoundAsync($"Please pay by {Long(Today.AddDays(7))} to keep your online orders on");
        var letter = factory.Emails.SentTo(owner)[^1].Text;
        Assert.Contains($"we may pause your online orders from {Long(Today.AddDays(8))}", letter, StringComparison.Ordinal);
        Assert.Contains($"https://panel.example.com/settings?tab=plan&bill={id}", letter, StringComparison.Ordinal);
        Assert.DoesNotContain("maker@okaxis", letter, StringComparison.Ordinal);
        Assert.Equal(Written(Today.AddDays(8)), Assert.Single(Bills(await PlanAsync(brand))).Text("pauseFrom"));

        // The day before it, our team can't.
        await DaysPassAsync(brand, 7);
        Assert.Equal("not_yet", (await team.PostExpectingAsync($"{place}/pause", new { }, HttpStatusCode.Conflict)).Text("code"));
        Assert.Equal((false, false), StateOf((await ListedAsync(team))[brand.OrganizationId]));

        // An order from before the pause, which isn't paid yet.
        await ReceiveAsync(brand, shop.ProductId, 20);
        var before = Guid.NewGuid();
        var placed = await who.Client.PostExpectingAsync("/api/v1/app/checkout", Checkout(shop, who, 1, "online", before), HttpStatusCode.Created);

        // On the day they can, and it only happens when somebody presses it. Two at once are one.
        await DaysPassAsync(brand, 1);
        await RunWorkerAsync(() => false, wait: 1);
        Assert.Equal((false, true), StateOf((await ListedAsync(team))[brand.OrganizationId]));
        Assert.Equal(JsonValueKind.Null, (await brand.Client.GetExpectingOkAsync(OnlineOrders)).GetProperty("pausedAt").ValueKind);
        var presses = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => team.PostExpectingAsync($"{place}/pause", new { }, HttpStatusCode.OK)));
        Assert.Equal(presses[0].GetProperty("pause").Text("pausedAt"), presses[1].GetProperty("pause").Text("pausedAt"));
        Assert.Equal((true, false), StateOf(presses[0].GetProperty("brand")));
        var page = await team.GetExpectingOkAsync(place);
        Assert.Equal(["paused", "may_pause", "late", "due_soon"], Notices(page).Select(n => n.Text("kind")));
        Assert.All(Notices(page), n => Assert.NotEqual(JsonValueKind.Null, n.GetProperty("emailedAt").ValueKind));
        Assert.Single(Heard(), "Your online orders are paused");

        // Customers can look around and can't order, whichever way they try.
        Assert.NotEqual(JsonValueKind.Null, (await brand.Client.GetExpectingOkAsync(OnlineOrders)).GetProperty("pausedAt").ValueKind);
        var store = await who.Client.GetExpectingOkAsync($"/api/v1/app/{brand.OrganizationId}/shop?scope=shiso");
        Assert.False(store.GetProperty("takesOrders").GetBoolean());
        Assert.Single(store.GetProperty("products").EnumerateArray());
        var name = await IntegrationDatabase.ScalarAsync<string>("select name from public.organizations where id = @id", brand.OrganizationId);
        foreach (var refused in new[]
        {
            await who.Client.PostExpectingAsync("/api/v1/app/quote", Checkout(shop, who, 1, "cod", Guid.NewGuid()), HttpStatusCode.Conflict),
            await who.Client.PostExpectingAsync("/api/v1/app/checkout", Checkout(shop, who, 1, "cod", Guid.NewGuid()), HttpStatusCode.Conflict),
        })
        {
            Assert.Equal(("orders_paused", $"{name} isn't taking orders right now."), (refused.Text("code"), refused.Text("detail")));
        }

        // What they had already goes on: paying for it, and the brand's own work with it.
        var again = await who.Client.PostExpectingAsync("/api/v1/app/checkout", Checkout(shop, who, 1, "online", before), HttpStatusCode.OK);
        Assert.Equal(placed.Text("orderId"), again.Text("orderId"));
        var order = placed.GetProperty("orderId").GetGuid();
        await factory.PayAsync(who, order, placed.GetProperty("payment").Text("razorpayOrderId"));
        await StatusAsync(brand, order, "packed");
        var buyer = await IntegrationDatabase.ScalarAsync<Guid>("select customer_id from public.sales_orders where id = @id", order);
        await OrderAsync(brand, buyer, (shop.ProductId, 1));

        // Saying it's paid isn't paying, and our team looks first.
        var told = await brand.Client.PostExpectingAsync($"{Plan}/bills/{id}/payments", Told(4_000m), HttpStatusCode.OK);
        Assert.NotEqual(JsonValueKind.Null, (await PlanAsync(brand)).GetProperty("pausedAt").ValueKind);
        Assert.Equal((true, false), StateOf((await ListedAsync(team))[brand.OrganizationId]));
        await team.PostExpectingAsync($"{place}/bills/{id}/payments", Seen(4_000m, paymentId: Assert.Single(Payments(told)).Id()), HttpStatusCode.OK);
        Assert.Equal(JsonValueKind.Null, (await PlanAsync(brand)).GetProperty("pausedAt").ValueKind);
        Assert.Equal((false, false), StateOf((await ListedAsync(team))[brand.OrganizationId]));
        Assert.Equal("Your online orders are on again", Heard()[^1]);
        await who.Client.PostExpectingAsync("/api/v1/app/checkout", Checkout(shop, who, 1, "cod", Guid.NewGuid()), HttpStatusCode.Created);

        // Nothing more is said about it, and everything that was said went out once.
        await RunWorkerAsync(() => false, wait: 1);
        Assert.Equal(6, Heard().Count);
        Assert.Equal("paid", await IntegrationDatabase.ScalarAsync<string>("select ended_why from public.platform_pauses where organization_id = @id", brand.OrganizationId));
    }

    [IntegrationFact]
    public async Task NobodyIsRemindedWhileAPaymentIsCheckedAndTheWarningAlwaysComesAWeekBefore()
    {
        var team = await TeamAsync();
        await SaveDetailsAsync(team);
        var brand = await factory.CreateBrandAsync("late-checking");
        var place = $"{Brands}/{brand.OrganizationId}";
        var id = await LateAsync(brand, dueIn: 1);
        Assert.Equal(["due_soon"], Notices(await team.GetExpectingOkAsync(place)).Select(n => n.Text("kind")));
        var told = await brand.Client.PostExpectingAsync($"{Plan}/bills/{id}/payments", Told(4_000m), HttpStatusCode.OK);

        // Three weeks go by with the payment on our own desk. That's nobody's fault but ours.
        await DaysPassAsync(brand, 22);
        await PlanAsync(brand);
        Assert.Single(Notices(await team.GetExpectingOkAsync(place)));
        Assert.Equal("not_yet", (await team.PostExpectingAsync($"{place}/pause", new { }, HttpStatusCode.Conflict)).Text("code"));

        // It isn't there. The days that were missed aren't made up for, and the owner still gets 8 days.
        await team.PostExpectingAsync($"{place}/bills/{id}/payments/{Assert.Single(Payments(told)).Id()}/not-found", new { }, HttpStatusCode.OK);
        var looks = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => i % 2 == 0 ? PlanAsync(brand) : team.GetExpectingOkAsync(place)));
        Assert.All(looks.Where((_, i) => i % 2 == 1), l => Assert.Equal(2, Notices(l).Count));
        var page = await team.GetExpectingOkAsync(place);
        Assert.Equal(["may_pause", "due_soon"], Notices(page).Select(n => n.Text("kind")));
        Assert.Equal(Written(Today.AddDays(8)), Notices(page)[0].Text("pauseFrom"));
        Assert.Equal(Written(Today.AddDays(8)), Assert.Single(Bills(page)).Text("pauseFrom"));
        Assert.Equal("not_yet", (await team.PostExpectingAsync($"{place}/pause", new { }, HttpStatusCode.Conflict)).Text("code"));

        // The day came, and the brand says it paid again: look first.
        await DaysPassAsync(brand, 8);
        await brand.Client.PostExpectingAsync($"{Plan}/bills/{id}/payments", Told(4_000m, "712345678901"), HttpStatusCode.OK);
        Assert.Equal("checking", (await team.PostExpectingAsync($"{place}/pause", new { }, HttpStatusCode.Conflict)).Text("code"));
    }

    [IntegrationFact]
    public async Task APauseEndsOnceNoBillIsLeftThatItWasFor()
    {
        var team = await TeamAsync();
        await SaveDetailsAsync(team);
        var brand = await factory.CreateBrandAsync("late-two");
        var place = $"{Brands}/{brand.OrganizationId}";
        var first = await LateAsync(brand, dueIn: -8);
        await PlanAsync(brand);
        // A second bill, for the month after it.
        var second = await IntegrationDatabase.ScalarAsync<Guid>("""
            with made as (
                insert into public.platform_bills (organization_id, month, bill_number, billed_on, due_on, seller, buyer, subtotal)
                select organization_id, month + interval '1 month', 'TST-2627-' || lpad((random() * 9999)::int::text, 4, '0'), billed_on + 31, @due, seller, buyer, 1000
                from public.platform_bills where id = @id returning id, organization_id)
            insert into public.platform_bill_lines (bill_id, organization_id, position, kind, label, amount)
            select id, organization_id, 1, 'fee', 'Online selling', 1000 from made returning bill_id
            """, ("id", first), ("due", Today.AddDays(-7)));
        await DaysPassAsync(brand, 8);
        Assert.Equal(2, Bills(await PlanAsync(brand)).Count(b => b.Text("pauseFrom") is not null));
        // The second one's warning only went out now, so it isn't one to pause for yet.
        var paused = await team.PostExpectingAsync($"{place}/pause", new { }, HttpStatusCode.OK);
        Assert.Equal((true, false), StateOf(paused.GetProperty("brand")));

        await DaysPassAsync(brand, 8);
        await team.PostExpectingAsync($"{place}/bills/{first}/payments", Seen(4_000m), HttpStatusCode.OK);
        Assert.NotEqual(JsonValueKind.Null, (await PlanAsync(brand)).GetProperty("pausedAt").ValueKind);
        // Part of it isn't all of it.
        await team.PostExpectingAsync($"{place}/bills/{second}/payments", Seen(400m), HttpStatusCode.OK);
        Assert.NotEqual(JsonValueKind.Null, (await PlanAsync(brand)).GetProperty("pausedAt").ValueKind);
        var bill = await team.PostExpectingAsync($"{place}/bills/{second}/payments", Seen(600m), HttpStatusCode.OK);
        Assert.Equal(JsonValueKind.Null, (await PlanAsync(brand)).GetProperty("pausedAt").ValueKind);

        // Our team wrote the wrong one down. Taking it back pauses nothing by itself.
        await team.PostExpectingAsync($"{place}/bills/{second}/payments/{Payments(bill)[0].Id()}/undo", new { }, HttpStatusCode.OK);
        Assert.Equal(JsonValueKind.Null, (await PlanAsync(brand)).GetProperty("pausedAt").ValueKind);
        Assert.Equal((false, true), StateOf((await ListedAsync(team))[brand.OrganizationId]));
    }

    [IntegrationFact]
    public async Task OurTeamCanStartTheOrdersAgainAndOnlyOurTeamCanStopThem()
    {
        var team = await TeamAsync();
        await SaveDetailsAsync(team);
        var brand = await factory.CreateBrandAsync("late-team");
        var other = await factory.CreateBrandAsync("late-other");
        var place = $"{Brands}/{brand.OrganizationId}";
        await LateAsync(brand, dueIn: -8);
        await PlanAsync(brand);
        await DaysPassAsync(brand, 8);

        foreach (var method in new[] { HttpMethod.Post, HttpMethod.Delete })
        {
            await brand.Client.SendExpectingAsync(method, $"{place}/pause", null, HttpStatusCode.Forbidden);
            await factory.CreateClient().SendExpectingAsync(method, $"{place}/pause", null, HttpStatusCode.Unauthorized);
        }

        // Starting what isn't stopped changes nothing and tells nobody.
        var owner = await OwnerEmailAsync(brand);
        await team.SendExpectingAsync(HttpMethod.Delete, $"{place}/pause", null, HttpStatusCode.OK);
        await team.PostExpectingAsync($"{Brands}/{Guid.NewGuid()}/pause", new { }, HttpStatusCode.NotFound);
        Assert.DoesNotContain(factory.Emails.SentTo(owner), s => s.Subject.Contains("again", StringComparison.Ordinal));

        await team.PostExpectingAsync($"{place}/pause", new { }, HttpStatusCode.OK);
        // Everybody in the brand can see why no orders come, and only who sees its bills sees the money.
        var packer = await factory.MemberAsync(brand, "orders", "view");
        Assert.NotEqual(JsonValueKind.Null, (await packer.GetExpectingOkAsync(OnlineOrders)).GetProperty("pausedAt").ValueKind);
        await packer.SendExpectingAsync(HttpMethod.Get, Plan, null, HttpStatusCode.Forbidden);
        Assert.Equal(JsonValueKind.Null, (await other.Client.GetExpectingOkAsync(OnlineOrders)).GetProperty("pausedAt").ValueKind);

        var started = await team.SendExpectingAsync(HttpMethod.Delete, $"{place}/pause", null, HttpStatusCode.OK);
        Assert.Equal((false, true), StateOf(started.GetProperty("brand")));
        Assert.Equal(["started", "paused"], Notices(started).Take(2).Select(n => n.Text("kind")));
        Assert.Equal(["Your online orders are paused", "Your online orders are on again"], factory.Emails.SentTo(owner).Select(s => s.Subject).TakeLast(2));
        await team.PostExpectingAsync($"{place}/pause", new { }, HttpStatusCode.OK);
        Assert.Equal(2, factory.Emails.SentTo(owner).Count(s => s.Subject == "Your online orders are paused"));
    }

    [IntegrationFact]
    public async Task APauseIsSavedWhenTheEmailCantGoOutAndTheOwnerIsToldLater()
    {
        var team = await TeamAsync();
        await SaveDetailsAsync(team);
        var brand = await factory.CreateBrandAsync("late-email");
        var place = $"{Brands}/{brand.OrganizationId}";
        await LateAsync(brand, dueIn: -8);
        await PlanAsync(brand);
        await DaysPassAsync(brand, 8);
        var owner = await OwnerEmailAsync(brand);
        await IntegrationDatabase.ExecuteAsync("""
            update auth.users set phone = '919876500011' where email = @email;
            update public.organization_memberships set display_name = 'Meera' where organization_id = @id
            """, ("email", owner), ("id", brand.OrganizationId));
        factory.Emails.Configured = false;
        JsonElement paused;
        try
        {
            paused = await team.PostExpectingAsync($"{place}/pause", new { }, HttpStatusCode.OK);
        }
        finally
        {
            factory.Emails.Configured = true;
        }

        Assert.Equal(("paused", JsonValueKind.Null), (Notices(paused)[0].Text("kind"), Notices(paused)[0].GetProperty("emailedAt").ValueKind));
        Assert.Equal(("Meera", "+919876500011"), (paused.GetProperty("owner").Text("name"), paused.GetProperty("owner").Text("phone")));
        await RunWorkerAsync(() => factory.Emails.SentTo(owner).Any(s => s.Subject == "Your online orders are paused"));
        Assert.NotEqual(JsonValueKind.Null, Notices(await team.GetExpectingOkAsync(place))[0].GetProperty("emailedAt").ValueKind);
    }

    /// <summary>One unpaid bill of ₹4,000, and nothing after it: the brand left that month.</summary>
    private static async Task<Guid> LateAsync(TestFarm brand, int dueIn)
    {
        await AgreeAsync(brand, Month);
        await AMonthPassesAsync(brand);
        var id = Assert.Single(Bills(await PlanAsync(brand))).Id();
        await IntegrationDatabase.ExecuteAsync(
            "insert into public.platform_fee_breaks (organization_id, stops_on) values (@id, @day)", ("id", brand.OrganizationId), ("day", Month));
        await AMonthPassesAsync(brand, opens: false);
        await AMonthPassesAsync(brand, opens: false);
        await IntegrationDatabase.ExecuteAsync("update public.platform_bills set due_on = @day where id = @id", ("id", id), ("day", Today.AddDays(dueIn)));
        return id;
    }

    /// <summary>Everything about its bills is that many days earlier.</summary>
    private static Task DaysPassAsync(TestFarm brand, int days) => IntegrationDatabase.ExecuteAsync("""
        update public.platform_bills set due_on = due_on - @days where organization_id = @id;
        update public.platform_bill_notices set made_at = made_at - make_interval(days => @days), pause_from = pause_from - @days where organization_id = @id
        """, ("id", brand.OrganizationId), ("days", days));

    private static async Task<string> OwnerEmailAsync(TestFarm brand) => (await IntegrationDatabase.ScalarAsync<string>("""
        select u.email from auth.users u join public.organization_memberships m on m.user_id = u.id where m.organization_id = @id order by m.created_at limit 1
        """, ("id", brand.OrganizationId)))!;

    private static List<JsonElement> Notices(JsonElement page) => [.. page.GetProperty("notices").EnumerateArray()];

    private static (bool IsPaused, bool CanPause) StateOf(JsonElement row) => (row.GetProperty("isPaused").GetBoolean(), row.GetProperty("canPause").GetBoolean());

    private static string Long(DateOnly day) => $"{day:d MMMM yyyy}";
}
