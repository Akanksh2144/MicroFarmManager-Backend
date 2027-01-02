using System.Net;
using System.Text.Json;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Infrastructure.Operations;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;

namespace MicroFarmManager.IntegrationTests;

/// <summary>
/// Our monthly bills: one for each month, that it never changes, telling us it's paid and our team looking, extra lines, and a
/// brand that leaves.
/// </summary>
public sealed partial class BrandFeeTests
{
    private const string Details = "/api/v1/admin/our-details";

    // Making a bill ------------------------------------------------------------------------------

    [IntegrationFact]
    public async Task ABillIsMadeOnceWhenTheMonthIsOverAndOurDetailsAreThere()
    {
        await IntegrationDatabase.ExecuteAsync("delete from public.platform_details");
        var team = await TeamAsync();
        var brand = await AgreedAsync("bill-once", Month);
        await SoldAsync(brand, "web_store", [new(200_000m)]);
        await AMonthPassesAsync(brand);

        // The month is worked out, and there's no bill before we say who we are and where to pay.
        var plan = await PlanAsync(brand);
        Assert.Equal(6_000m, Money(Assert.Single(Months(plan)), "amount"));
        Assert.Empty(Bills(plan));
        Assert.False((await team.GetExpectingOkAsync(Brands)).GetProperty("hasDetails").GetBoolean());
        Assert.Equal(JsonValueKind.Null, (await team.GetExpectingOkAsync(Details)).GetProperty("details").ValueKind);

        await SaveDetailsAsync(team);
        Assert.True((await team.GetExpectingOkAsync(Brands)).GetProperty("hasDetails").GetBoolean());

        // Everybody looking at once is one bill.
        var looks = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => i % 2 == 0 ? PlanAsync(brand) : team.GetExpectingOkAsync($"{Brands}/{brand.OrganizationId}")));
        var ids = looks.Select(l => Assert.Single(Bills(l)).Id()).Distinct();
        var bill = Assert.Single(Bills(await PlanAsync(brand)));
        Assert.Equal(bill.Id(), Assert.Single(ids));
        Assert.Equal((Month.AddMonths(-1).ToString("yyyy-MM"), Written(Today), Written(Today.AddDays(9)), 6_000m, 6_000m, "to_pay"),
            (bill.Text("month"), bill.Text("billedOn"), bill.Text("dueOn"), Money(bill, "total"), Money(bill, "left"), bill.Text("step")));
        Assert.Matches("^MFM-[0-9]{4}-[0-9]{4}$", bill.Text("number"));

        // Two months without anybody looking are two bills, and their numbers follow each other.
        await AMonthPassesAsync(brand, opens: false);
        await AMonthPassesAsync(brand, opens: false);
        var three = Bills(await PlanAsync(brand));
        Assert.Equal([1, 1, 1], three.Select(b => b.Text("month")).GroupBy(m => m).Select(g => g.Count()));
        Assert.Equal(3, three.Count);
        Assert.Equal(1, NumberOf(three[0]) - NumberOf(three[1]));
        Assert.Equal([4_000m, 4_000m, 6_000m], three.Select(b => Money(b, "total")));
        Assert.Equal(["to_pay", "to_pay", "late"], three.Select(b => b.Text("step")));
    }

    [IntegrationFact]
    public async Task ABillStaysWhatItWasAndOnlyWhereToPayIsTodays()
    {
        var team = await TeamAsync();
        await SaveDetailsAsync(team, gstNumber: "36AAPFU0939F1ZW", upiId: "old@okaxis");
        var brand = await AgreedAsync("bill-frozen", Month);
        await IntegrationDatabase.ExecuteAsync("""
            update public.organizations set legal_name = 'Frozen Foods Private Limited' where id = @id;
            update public.facilities set address_line1 = '7 Lake Road', city = 'Hyderabad', state_province = 'TS', postal_code = '500081' where organization_id = @id;
            """, ("id", brand.OrganizationId));
        await AMonthPassesAsync(brand);

        var id = Assert.Single(Bills(await PlanAsync(brand))).Id();
        var bill = await BillAsync(brand, id);
        // The same state: half and half.
        Assert.Equal((4_000m, 360m, 360m, 0m, 4_720m), (Money(bill, "subtotal"), Money(bill, "cgst"), Money(bill, "sgst"), Money(bill, "igst"), Money(bill.GetProperty("bill"), "total")));
        Assert.Equal(("Frozen Foods Private Limited", "Telangana", "7 Lake Road"),
            (bill.GetProperty("buyer").Text("name"), bill.GetProperty("buyer").Text("state"), bill.GetProperty("buyer").Text("line1")));
        Assert.Equal(("Test Maker", "36AAPFU0939F1ZW", "AAPFU0939F", "998315"),
            (bill.GetProperty("seller").Text("name"), bill.GetProperty("seller").Text("gstNumber"), bill.GetProperty("seller").Text("pan"), bill.GetProperty("seller").Text("serviceCode")));
        Assert.Equal(("fee", $"Online selling, {Month.AddMonths(-1):MMMM yyyy}", 4_000m), LineOf(Assert.Single(Lines(bill))));
        Assert.Equal(4_000m, Money(bill.GetProperty("sales"), "amount"));
        Assert.Equal("old@okaxis", bill.GetProperty("payTo").Text("upiId"));

        await SaveDetailsAsync(team, name: "Another Maker", upiId: "new@okaxis");
        await IntegrationDatabase.ExecuteAsync("""
            update public.organizations set legal_name = 'Something Else' where id = @id;
            update public.facilities set state_province = 'Kerala', postal_code = '682001' where organization_id = @id;
            """, ("id", brand.OrganizationId));
        var after = await BillAsync(brand, id);
        Assert.Equal(bill.GetProperty("seller").GetRawText(), after.GetProperty("seller").GetRawText());
        Assert.Equal(bill.GetProperty("buyer").GetRawText(), after.GetProperty("buyer").GetRawText());
        Assert.Equal(bill.GetProperty("bill").GetRawText(), after.GetProperty("bill").GetRawText());
        Assert.Equal(("new@okaxis", "Another Maker"), (after.GetProperty("payTo").Text("upiId"), after.GetProperty("payTo").Text("name")));

        // Without our GST number there's no GST, and with one a brand in another state has all of it as IGST.
        await AMonthPassesAsync(brand);
        var plain = await BillAsync(brand, Bills(await PlanAsync(brand))[0].Id());
        Assert.Equal((JsonValueKind.Null, 0m, 4_000m), (plain.GetProperty("gstRatePercent").ValueKind, Money(plain, "cgst") + Money(plain, "igst"), Money(plain.GetProperty("bill"), "total")));
        await SaveDetailsAsync(team, gstNumber: "36AAPFU0939F1ZW");
        await AMonthPassesAsync(brand);
        var away = await BillAsync(brand, Bills(await PlanAsync(brand))[0].Id());
        Assert.Equal((0m, 0m, 720m, 4_720m), (Money(away, "cgst"), Money(away, "sgst"), Money(away, "igst"), Money(away.GetProperty("bill"), "total")));
    }

    // Paying -------------------------------------------------------------------------------------

    [IntegrationFact]
    public async Task ABrandSaysItPaidAndOurTeamLooks()
    {
        var team = await TeamAsync();
        await SaveDetailsAsync(team);
        var (brand, id) = await BilledAsync("bill-pay");
        var pay = $"{Plan}/bills/{id}/payments";
        var ours = $"{Brands}/{brand.OrganizationId}/bills/{id}/payments";

        foreach (var (wrong, field) in new (object, string)[]
                 {
                     (new { amount = 4_000m, method = "upi" }, "Reference"), (new { amount = 4_000.01m, method = "upi", reference = "612345678901" }, "Amount"),
                     (new { amount = 0m, method = "upi", reference = "612345678901" }, "Amount"), (new { amount = 3_990m, taxKeptBack = 11m, method = "upi", reference = "612345678901" }, "Amount"),
                     (new { amount = 4_000m, method = "barter", reference = "612345678901" }, "Method"), (new { amount = 4_000m, taxKeptBack = -5m, method = "upi", reference = "612345678901" }, "TaxKeptBack"),
                 })
        {
            Assert.True((await brand.Client.PostExpectingAsync(pay, wrong, HttpStatusCode.BadRequest)).GetProperty("errors").TryGetProperty(field, out _), field);
        }

        // Somebody who may only look can't say it.
        var manager = await factory.MemberAsync(brand, "settings", "view");
        await manager.SendExpectingAsync(HttpMethod.Post, pay, Told(4_000m), HttpStatusCode.Forbidden);

        // Two presses are one payment, and it isn't paid until somebody looked.
        var both = await Task.WhenAll(brand.Client.PostExpectingAsync(pay, Told(4_000m), HttpStatusCode.OK), brand.Client.PostExpectingAsync(pay, Told(4_000m), HttpStatusCode.OK));
        Assert.All(both, b => Assert.Equal(("checking", 4_000m), (b.GetProperty("bill").Text("step"), Money(b.GetProperty("bill"), "left"))));
        var told = Assert.Single(Payments(await BillAsync(brand, id)));
        Assert.Equal(("checking", "612345678901", Written(Today), JsonValueKind.Null), (told.Text("status"), told.Text("reference"), told.Text("paidOn"), told.GetProperty("toldBy").ValueKind));
        var row = (await ListedAsync(team))[brand.OrganizationId];
        Assert.Equal((1, 4_000m, 0m), (row.GetProperty("toCheck").GetInt32(), Money(row, "toCollect"), Money(row, "late")));
        Assert.Equal("checking", row.GetProperty("lastBill").Text("step"));

        // Said by mistake.
        Assert.Equal("to_pay", (await brand.Client.SendExpectingAsync(HttpMethod.Delete, pay, null, HttpStatusCode.OK)).GetProperty("bill").Text("step"));
        Assert.Empty(Payments(await BillAsync(brand, id)));

        // Our team can't find it, and the brand is told and can say it again.
        await brand.Client.PostExpectingAsync(pay, Told(4_000m), HttpStatusCode.OK);
        var waiting = Payments(await team.GetExpectingOkAsync($"{Brands}/{brand.OrganizationId}/bills/{id}"))[0];
        Assert.False(string.IsNullOrEmpty(waiting.Text("toldBy")));
        // Our team can't write another down while one waits.
        Assert.Equal("checking", (await team.PostExpectingAsync(ours, Seen(4_000m), HttpStatusCode.Conflict)).Text("code"));
        await team.PostExpectingAsync($"{ours}/{waiting.Id()}/not-found", null, HttpStatusCode.OK);
        var missing = (await BillAsync(brand, id)).GetProperty("bill");
        Assert.Equal(("to_pay", true), (missing.Text("step"), missing.GetProperty("notFound").GetBoolean()));
        Assert.Equal("changed", (await team.PostExpectingAsync($"{ours}/{waiting.Id()}/not-found", null, HttpStatusCode.Conflict)).Text("code"));
        var again = await brand.Client.PostExpectingAsync(pay, Told(4_000m, "712345678901"), HttpStatusCode.OK);
        Assert.False(again.GetProperty("bill").GetProperty("notFound").GetBoolean());

        // What came in was less, because the brand kept tax back. Together it's the whole bill.
        var second = Payments(again)[0].Id();
        foreach (var (wrong, field) in new (object, string)[]
                 {
                     (new { paymentId = second, amount = 4_000m, method = "upi", paidOn = Written(Today.AddDays(1)) }, "PaidOn"),
                     (new { paymentId = second, amount = 4_000m, method = "upi" }, "PaidOn"),
                     (new { paymentId = second, amount = 4_000m, taxKeptBack = 80m, method = "upi", paidOn = Written(Today) }, "Amount"),
                 })
        {
            Assert.True((await team.PostExpectingAsync(ours, wrong, HttpStatusCode.BadRequest)).GetProperty("errors").TryGetProperty(field, out _), field);
        }

        var paid = await team.PostExpectingAsync(ours, Seen(3_920m, 80m, second), HttpStatusCode.OK);
        Assert.Equal(("paid", 0m), (paid.GetProperty("bill").Text("step"), Money(paid.GetProperty("bill"), "left")));
        Assert.Equal(JsonValueKind.Null, paid.GetProperty("payTo").ValueKind);
        Assert.Equal((3_920m, 80m, "confirmed"), (Money(Payments(paid)[0], "amount"), Money(Payments(paid)[0], "taxKeptBack"), Payments(paid)[0].Text("status")));
        Assert.Equal("paid", (await team.PostExpectingAsync(ours, Seen(1m), HttpStatusCode.Conflict)).Text("code"));
        // Saying it again on a paid bill changes nothing.
        Assert.Equal(2, Payments(await brand.Client.PostExpectingAsync(pay, Told(1m), HttpStatusCode.OK)).Count);

        // A slip of the hand: it waits again, as the brand said it.
        Assert.Equal("checking", (await team.PostExpectingAsync($"{ours}/{second}/undo", null, HttpStatusCode.OK)).GetProperty("bill").Text("step"));
        await team.PostExpectingAsync(ours, Seen(3_920m, 80m, second), HttpStatusCode.OK);
        row = (await ListedAsync(team))[brand.OrganizationId];
        Assert.Equal((0, 0m, "paid"), (row.GetProperty("toCheck").GetInt32(), Money(row, "toCollect"), row.GetProperty("lastBill").Text("step")));
    }

    [IntegrationFact]
    public async Task OurTeamWritesDownWhatCameInAndCanTakeItBack()
    {
        var team = await TeamAsync();
        await SaveDetailsAsync(team);
        var (brand, id) = await BilledAsync("bill-mark");
        var ours = $"{Brands}/{brand.OrganizationId}/bills/{id}/payments";

        // A part of it leaves the rest to pay.
        var part = await team.PostExpectingAsync(ours, Seen(1_500m), HttpStatusCode.OK);
        Assert.Equal((2_500m, "to_pay"), (Money(part.GetProperty("bill"), "left"), part.GetProperty("bill").Text("step")));
        Assert.True((await team.PostExpectingAsync(ours, Seen(2_500.01m), HttpStatusCode.BadRequest)).GetProperty("errors").TryGetProperty("Amount", out _));
        var all = await team.PostExpectingAsync(ours, Seen(2_500m), HttpStatusCode.OK);
        Assert.Equal("paid", all.GetProperty("bill").Text("step"));

        var last = Payments(all)[0].Id();
        var back = await team.PostExpectingAsync($"{ours}/{last}/undo", null, HttpStatusCode.OK);
        Assert.Equal((2_500m, 1), (Money(back.GetProperty("bill"), "left"), Payments(back).Count));
        Assert.Equal("changed", (await team.PostExpectingAsync($"{ours}/{last}/undo", null, HttpStatusCode.Conflict)).Text("code"));

        // A month later it's late, beside a new one that isn't.
        await AMonthPassesAsync(brand);
        var late = (await ListedAsync(team))[brand.OrganizationId];
        Assert.Equal(("to_pay", Today.DayNumber - Today.AddDays(9).AddMonths(-1).DayNumber, 2_500m, 6_500m),
            (late.GetProperty("lastBill").Text("step"), late.GetProperty("daysLate").GetInt32(), Money(late, "late"), Money(late, "toCollect")));
    }

    [IntegrationFact]
    public async Task OnlyTheBrandAndOurTeamSeeABill()
    {
        var team = await TeamAsync();
        await SaveDetailsAsync(team);
        var (brand, id) = await BilledAsync("bill-mine");
        var (other, otherId) = await BilledAsync("bill-theirs");

        await other.Client.SendExpectingAsync(HttpMethod.Get, $"{Plan}/bills/{id}", null, HttpStatusCode.NotFound);
        await other.Client.SendExpectingAsync(HttpMethod.Post, $"{Plan}/bills/{id}/payments", Told(4_000m), HttpStatusCode.NotFound);
        await other.Client.SendExpectingAsync(HttpMethod.Delete, $"{Plan}/bills/{id}/payments", null, HttpStatusCode.NotFound);
        // Our team names the brand, and another brand's bill isn't there.
        await team.SendExpectingAsync(HttpMethod.Get, $"{Brands}/{other.OrganizationId}/bills/{id}", null, HttpStatusCode.NotFound);
        await team.SendExpectingAsync(HttpMethod.Post, $"{Brands}/{other.OrganizationId}/bills/{id}/payments", Seen(4_000m), HttpStatusCode.NotFound);
        var told = Payments(await brand.Client.PostExpectingAsync($"{Plan}/bills/{id}/payments", Told(4_000m), HttpStatusCode.OK))[0].Id();
        await team.SendExpectingAsync(HttpMethod.Post, $"{Brands}/{other.OrganizationId}/bills/{otherId}/payments/{told}/not-found", null, HttpStatusCode.Conflict);

        // An owner isn't on our team.
        foreach (var (method, path) in new[]
                 {
                     (HttpMethod.Get, $"bills/{id}"), (HttpMethod.Post, $"bills/{id}/payments"), (HttpMethod.Post, $"bills/{id}/payments/{told}/not-found"),
                     (HttpMethod.Post, $"bills/{id}/payments/{told}/undo"), (HttpMethod.Post, "extras"), (HttpMethod.Delete, $"extras/{id}"), (HttpMethod.Post, "stop"), (HttpMethod.Post, "resume"),
                 })
        {
            await brand.Client.SendExpectingAsync(method, $"{Brands}/{brand.OrganizationId}/{path}", method == HttpMethod.Post ? new { } : null, HttpStatusCode.Forbidden);
        }

        await brand.Client.SendExpectingAsync(HttpMethod.Get, Details, null, HttpStatusCode.Forbidden);
        await brand.Client.SendExpectingAsync(HttpMethod.Put, Details, DetailsBody(), HttpStatusCode.Forbidden);

        // And staff without the money settings see nothing.
        var packer = await factory.MemberAsync(brand, "orders", "view");
        await packer.SendExpectingAsync(HttpMethod.Get, $"{Plan}/bills/{id}", null, HttpStatusCode.Forbidden);
    }

    // Extra lines ----------------------------------------------------------------------------------

    [IntegrationFact]
    public async Task AnExtraLineGoesOnTheNextBillAndSomethingOffIsSpreadOverBills()
    {
        var team = await TeamAsync();
        await SaveDetailsAsync(team);
        var brand = await factory.CreateBrandAsync("bill-extra");
        var extras = $"{Brands}/{brand.OrganizationId}/extras";
        var setup = new { kind = "setup", label = "App setup, one time", amount = 25_000m };
        Assert.Equal("not_agreed", (await team.PostExpectingAsync(extras, setup, HttpStatusCode.Conflict)).Text("code"));
        await brand.Client.PostExpectingAsync($"{Plan}/agree", UsualPrice, HttpStatusCode.OK);
        foreach (var (wrong, field) in new (object, string)[]
                 {
                     (new { kind = "gift", label = "A gift", amount = 1m }, "Kind"), (new { kind = "off", label = " ", amount = 1m }, "Label"),
                     (new { kind = "off", label = "Sorry", amount = 0m }, "Amount"), (new { kind = "off", label = "Sorry", amount = -1m }, "Amount"), (new { kind = "off", label = "Sorry", amount = 1.001m }, "Amount"),
                 })
        {
            Assert.True((await team.PostExpectingAsync(extras, wrong, HttpStatusCode.BadRequest)).GetProperty("errors").TryGetProperty(field, out _), field);
        }

        // The app is set up before the brand sells anything: a bill with only that.
        var added = await team.PostExpectingAsync(extras, setup, HttpStatusCode.OK);
        Assert.Equal(("setup", 25_000m), (added.GetProperty("extras")[0].Text("kind"), Money(added.GetProperty("extras")[0], "left")));
        var slip = (await team.PostExpectingAsync(extras, new { kind = "extra", label = "A slip", amount = 10m }, HttpStatusCode.OK)).GetProperty("extras")[1].Id();
        Assert.Equal(1, (await team.SendExpectingAsync(HttpMethod.Delete, $"{extras}/{slip}", null, HttpStatusCode.OK)).GetProperty("extras").GetArrayLength());
        Assert.Empty(Bills(await PlanAsync(brand)));
        await AMonthPassesAsync(brand);
        var first = await BillAsync(brand, Assert.Single(Bills(await PlanAsync(brand))).Id());
        Assert.Equal([("setup", "App setup, one time", 25_000m)], Lines(first).Select(LineOf));
        Assert.Equal(JsonValueKind.Null, first.GetProperty("sales").ValueKind);
        Assert.Empty(Months(await PlanAsync(brand)));
        Assert.Equal("billed", (await team.SendExpectingAsync(HttpMethod.Delete, $"{extras}/{added.GetProperty("extras")[0].Id()}", null, HttpStatusCode.Conflict)).Text("code"));

        // ₹6,000 off on bills of ₹4,000: one comes to nothing, and the next has the rest.
        await IntegrationDatabase.ExecuteAsync("update public.platform_fee_accounts set starts_on = @day where organization_id = @id", ("id", brand.OrganizationId), ("day", Month));
        await team.PostExpectingAsync(extras, new { kind = "off", label = "A mistake on your last bill", amount = 6_000m }, HttpStatusCode.OK);
        await AMonthPassesAsync(brand);
        var nothing = Bills(await PlanAsync(brand))[0];
        Assert.Equal((0m, "paid"), (Money(nothing, "total"), nothing.Text("step")));
        var kept = await team.GetExpectingOkAsync($"{Brands}/{brand.OrganizationId}");
        Assert.Equal(2_000m, Money(kept.GetProperty("extras")[0], "left"));
        await AMonthPassesAsync(brand);
        var rest = await BillAsync(brand, Bills(await PlanAsync(brand))[0].Id());
        Assert.Equal([4_000m, -2_000m], Lines(rest).Select(l => Money(l, "amount")));
        Assert.Equal(0, (await team.GetExpectingOkAsync($"{Brands}/{brand.OrganizationId}")).GetProperty("extras").GetArrayLength());
        await AMonthPassesAsync(brand);
        Assert.Equal(4_000m, Money(Bills(await PlanAsync(brand))[0], "total"));
    }

    // A brand that leaves ----------------------------------------------------------------------------

    [IntegrationFact]
    public async Task NothingCountsAfterABrandLeavesUntilItComesBack()
    {
        var team = await TeamAsync();
        await SaveDetailsAsync(team);
        var brand = await AgreedAsync("bill-leaves", Month.AddMonths(-1));
        var (stop, resume) = ($"{Brands}/{brand.OrganizationId}/stop", $"{Brands}/{brand.OrganizationId}/resume");
        await PlanAsync(brand);
        Assert.Equal("not_stopped", (await team.PostExpectingAsync(resume, new { firstDay = Written(Today) }, HttpStatusCode.Conflict)).Text("code"));
        // A month that's over stays as it was.
        await team.PostExpectingAsync(stop, new { lastDay = Written(Month.AddDays(-2)) }, HttpStatusCode.BadRequest);

        // By mistake, and back as if nothing happened.
        var stopped = await team.PostExpectingAsync(stop, new { lastDay = Written(Today) }, HttpStatusCode.OK);
        Assert.Equal((Written(Today), "counting"), (stopped.Text("lastDay"), stopped.GetProperty("brand").Text("step")));
        Assert.Equal("stopped", (await team.PostExpectingAsync(stop, new { lastDay = Written(Today) }, HttpStatusCode.Conflict)).Text("code"));
        var on = await team.PostExpectingAsync(resume, new { firstDay = Written(Today.AddDays(1)) }, HttpStatusCode.OK);
        Assert.Equal((JsonValueKind.Null, 4_000m), (on.GetProperty("lastDay").ValueKind, Money(on.GetProperty("thisMonth"), "minimumAmount")));

        // Its last day was the last of the month before. What's delivered after it doesn't count, and there's no minimum.
        var sale = await SoldAsync(brand, "web_store", [new(1_000_000m)]);
        await team.PostExpectingAsync(stop, new { lastDay = Written(Month.AddDays(-1)) }, HttpStatusCode.OK);
        var plan = await PlanAsync(brand);
        Assert.Equal((0m, 0m, 0, Written(Month.AddDays(-1))),
            (Money(ThisMonth(plan), "sales"), Money(ThisMonth(plan), "amount"), ThisMonth(plan).GetProperty("days").GetInt32(), plan.Text("lastDay")));
        Assert.Equal("stopped", (await ListedAsync(team))[brand.OrganizationId].Text("step"));
        var left = await OrdersAsync(brand.Client, "show=not_counted");
        Assert.Equal((sale, "stopped"), (Items(left)[0].GetProperty("orderId").GetGuid(), Items(left)[0].Text("reason")));

        // A month it was away comes to nothing and has no bill. A refund on what it paid for before still waits for it.
        var bills = Bills(plan).Count;
        await AMonthPassesAsync(brand);
        plan = await PlanAsync(brand);
        Assert.Equal((0m, bills), (Money(Months(plan)[0], "amount"), Bills(plan).Count));

        // It comes back: that day's orders count again, and the minimum is for its days.
        await team.PostExpectingAsync(resume, new { firstDay = Written(Month.AddDays(-1)) }, HttpStatusCode.BadRequest);
        var back = await team.PostExpectingAsync(resume, new { firstDay = Written(Today) }, HttpStatusCode.OK);
        Assert.Equal((MinimumFrom(Today), "counting"), (Money(back.GetProperty("thisMonth"), "minimumAmount"), back.GetProperty("brand").Text("step")));
        await SoldAsync(brand, "web_store", [new(300_000m)]);
        Assert.Equal(9_000m, Money(ThisMonth(await PlanAsync(brand)), "amount"));
        // What it sold while it was away never comes back, whatever changes about it.
        await IntegrationDatabase.ExecuteAsync("update public.sales_orders set updated_at = now() where id = @id", ("id", sale));
        Assert.Equal(9_000m, Money(ThisMonth(await PlanAsync(brand)), "amount"));
        await team.PostExpectingAsync(stop, new { lastDay = Written(Today.AddDays(-2)) }, HttpStatusCode.BadRequest);
    }

    [IntegrationFact]
    public async Task AnOrderThatCountedStaysCountedWhenItsBrandLeaves()
    {
        var team = await TeamAsync();
        await SaveDetailsAsync(team);
        var brand = await AgreedAsync("bill-stays", Month);
        var order = await SoldAsync(brand, "web_store", [new(200_000m)]);
        await AMonthPassesAsync(brand);
        Assert.Equal(6_000m, Money(Months(await PlanAsync(brand))[0], "amount"));
        await team.PostExpectingAsync($"{Brands}/{brand.OrganizationId}/stop", new { lastDay = Written(Month.AddDays(-1)) }, HttpStatusCode.OK);

        // Marked delivered again on a day that doesn't count: it was paid for already, and nothing changes.
        await IntegrationDatabase.ExecuteAsync("update public.sales_orders set delivered_at = now(), updated_at = now() where id = @id", ("id", order));
        var plan = await PlanAsync(brand);
        Assert.Equal((0m, 0m), (Money(ThisMonth(plan), "sold"), Money(ThisMonth(plan), "returned")));
        // It counted, so it isn't one of those that don't.
        Assert.Empty(Items(await OrdersAsync(brand.Client, "show=not_counted")));

        // A refund after it left waits for the day it comes back.
        await RefundAsync(brand, order, 0, 50_000m);
        Assert.Equal((50_000m, 0m), (Money(ThisMonth(await PlanAsync(brand)), "returned"), Money(ThisMonth(await PlanAsync(brand)), "amount")));
    }

    [IntegrationFact]
    public async Task ABrandThatLeavesBeforeItsFirstSaleNeverStarts()
    {
        var team = await TeamAsync();
        var brand = await AgreedAsync("bill-never", startsOn: null);
        await team.PostExpectingAsync($"{Brands}/{brand.OrganizationId}/stop", new { lastDay = Written(Today.AddDays(-1)) }, HttpStatusCode.OK);
        await SoldAsync(brand, "web_store", [new(1_000m)]);
        Assert.Equal(JsonValueKind.Null, (await PlanAsync(brand)).GetProperty("startsOn").ValueKind);
        await team.PostExpectingAsync($"{Brands}/{brand.OrganizationId}/resume", new { firstDay = Written(Today) }, HttpStatusCode.OK);
        Assert.Equal(Written(Today), (await PlanAsync(brand)).Text("startsOn"));
    }

    // Our details and the email ------------------------------------------------------------------------

    [IntegrationFact]
    public async Task OurDetailsAreCheckedAndEverySaveIsKept()
    {
        await IntegrationDatabase.ExecuteAsync("delete from public.platform_details");
        var (team, email, _) = await TeamLoginAsync();
        foreach (var (wrong, field) in new (object, string)[]
                 {
                     (DetailsBody(upiId: null), "UpiId"), (DetailsBody(upiId: "maker"), "UpiId"), (DetailsBody(name: " "), "LegalName"), (DetailsBody(pin: "5000"), "PostalCode"),
                     (DetailsBody(gstNumber: "36AAPFU0939F1Z"), "GstNumber"), (DetailsBody(gstNumber: "36AAPFU0939F1ZX"), "GstNumber"), (DetailsBody(gstNumber: "36AAPFU0939F1ZW", pan: "ABCDE1234F"), "Pan"),
                     (DetailsBody(pan: "ABC"), "Pan"), (DetailsBody(prefix: "1A"), "BillPrefix"), (DetailsBody(account: "123456789"), "BankIfsc"), (DetailsBody(account: "123456789"), "BankAccountName"),
                     (DetailsBody(holder: "Test Maker", account: "12AB", ifsc: "SBIN0001234"), "BankAccountNumber"), (DetailsBody(holder: "Test Maker", account: "123456789", ifsc: "SBIN1001234"), "BankIfsc"),
                 })
        {
            Assert.True((await team.SendExpectingAsync(HttpMethod.Put, Details, wrong, HttpStatusCode.BadRequest)).GetProperty("errors").TryGetProperty(field, out _), field);
        }

        // Written the usual way, however it was typed.
        var saved = (await team.SendExpectingAsync(HttpMethod.Put, Details, DetailsBody(
            gstNumber: "36 aapfu0939f1zw", prefix: "abc", holder: "Test Maker", account: "0001 2345 6789", ifsc: "sbin0001234", state: "TS"), HttpStatusCode.OK)).GetProperty("details");
        Assert.Equal(("36AAPFU0939F1ZW", "AAPFU0939F", "ABC", "000123456789", "SBIN0001234", "Telangana", "998315", 18m),
            (saved.Text("gstNumber"), saved.Text("pan"), saved.Text("billPrefix"), saved.Text("bankAccountNumber"), saved.Text("bankIfsc"), saved.Text("state"),
                saved.Text("serviceCode"), Money(saved, "gstRatePercent")));

        await SaveDetailsAsync(team, name: "Another Name");
        await SaveDetailsAsync(team, name: "Another Name", upiId: "another@okaxis");
        var saves = (await team.GetExpectingOkAsync(Details)).GetProperty("saves").EnumerateArray().ToList();
        // The middle one took the bank account away, so the money moved then too.
        Assert.Equal([true, true, false], saves.Select(s => s.GetProperty("movedMoney").GetBoolean()));
        Assert.All(saves, s => Assert.Equal(email, s.Text("by")));
    }

    [IntegrationFact]
    public async Task TheOwnerIsEmailedOnceAboutEachBill()
    {
        var team = await TeamAsync();
        await SaveDetailsAsync(team);
        var (brand, id) = await BilledAsync("bill-email");
        var owner = await IntegrationDatabase.ScalarAsync<string>("""
            select u.email from auth.users u join public.organization_memberships m on m.user_id = u.id where m.organization_id = @id order by m.created_at limit 1
            """, ("id", brand.OrganizationId));
        Assert.Empty(factory.Emails.SentTo(owner!));
        await RunWorkerAsync(() => factory.Emails.SentTo(owner!).Count > 0);
        await RunWorkerAsync(() => false, wait: 1);
        var (subject, text) = Assert.Single(factory.Emails.SentTo(owner!));
        Assert.Equal($"Your bill for {Month.AddMonths(-1):MMMM yyyy} is ₹4,000", subject);
        Assert.Contains($"https://panel.example.com/settings?tab=plan&bill={id}", text, StringComparison.Ordinal);
        Assert.DoesNotContain("maker@okaxis", text, StringComparison.Ordinal);
    }

    private async Task RunWorkerAsync(Func<bool> isDone, int wait = 20)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["App:WebUrl"] = "https://panel.example.com" }).Build();
        using var worker = new PlatformFeeWorker(
            NullLogger<PlatformFeeWorker>.Instance, factory.Services.GetRequiredService<NpgsqlDataSource>(), factory.Services.GetRequiredService<IServiceScopeFactory>(),
            configuration, factory.Services.GetRequiredService<WorkerHeartbeats>());
        await worker.StartAsync(CancellationToken.None);
        for (var i = 0; i < wait * 10 && !isDone(); i++)
        {
            await Task.Delay(100);
        }

        await worker.StopAsync(CancellationToken.None);
    }

    /// <summary>A brand with one bill of ₹4,000.</summary>
    private async Task<(TestFarm Brand, Guid BillId)> BilledAsync(string label)
    {
        var brand = await AgreedAsync(label, Month);
        await AMonthPassesAsync(brand);
        return (brand, Assert.Single(Bills(await PlanAsync(brand))).Id());
    }

    private static object DetailsBody(
        string name = "Test Maker", string? upiId = "maker@okaxis", string? gstNumber = null, string? pan = null, string prefix = "MFM", string pin = "500081",
        string state = "Telangana", string? holder = null, string? account = null, string? ifsc = null) => new
    {
        legalName = name,
        line1 = "1 Test Road",
        city = "Hyderabad",
        state,
        postalCode = pin,
        email = "hello@example.com",
        gstNumber,
        pan,
        billPrefix = prefix,
        upiId,
        bankAccountName = holder,
        bankAccountNumber = account,
        bankIfsc = ifsc,
    };

    private static Task<JsonElement> SaveDetailsAsync(HttpClient team, string name = "Test Maker", string? gstNumber = null, string upiId = "maker@okaxis") =>
        team.SendExpectingAsync(HttpMethod.Put, Details, DetailsBody(name, upiId, gstNumber), HttpStatusCode.OK);

    private static object Told(decimal amount, string reference = "612345678901") => new { amount, method = "upi", reference };

    private static object Seen(decimal amount, decimal taxKeptBack = 0m, Guid? paymentId = null) =>
        new { paymentId, amount, taxKeptBack, method = "bank", reference = "UTIB0001234", paidOn = Written(Today) };

    private static Task<JsonElement> BillAsync(TestFarm brand, Guid id) => brand.Client.GetExpectingOkAsync($"{Plan}/bills/{id}");

    private static List<JsonElement> Bills(JsonElement plan) => [.. plan.GetProperty("bills").EnumerateArray()];

    private static List<JsonElement> Lines(JsonElement bill) => [.. bill.GetProperty("lines").EnumerateArray()];

    private static List<JsonElement> Payments(JsonElement bill) => [.. bill.GetProperty("payments").EnumerateArray()];

    private static (string Kind, string Label, decimal Amount) LineOf(JsonElement line) => (line.Text("kind"), line.Text("label"), Money(line, "amount"));

    private static int NumberOf(JsonElement bill) => int.Parse(bill.Text("number")[^4..], System.Globalization.CultureInfo.InvariantCulture);
}
