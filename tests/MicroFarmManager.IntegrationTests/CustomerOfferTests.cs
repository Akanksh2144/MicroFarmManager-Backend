using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Messaging;
using MicroFarmManager.Infrastructure.Push;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

/// <summary>Offers on WhatsApp: a message Meta approves, who it goes to, and what became of it.</summary>
[Collection(ApiCollection.Name)]
public sealed class CustomerOfferTests(ApiFactory factory)
{
    private const string Customers = "/api/v1/customers";
    private const string Offers = $"{Customers}/offers";
    private const string AppSecret = "0123456789abcdef0123456789abcdef";
    private const string Hello = "Hi {first name}, forest honey is 20% off until Sunday.";

    [IntegrationFact]
    public async Task AMessageIsWrittenHereAndApprovedByMeta()
    {
        var brand = await factory.CreateBrandAsync("offer-message");
        Assert.Equal("none", (await brand.Client.GetExpectingOkAsync(Offers)).Text("whatsApp"));
        Assert.Equal("not_connected", (await WriteAsync(brand, new { text = Hello }, HttpStatusCode.Conflict)).Text("code"));
        var without = await ConnectAsync(brand, withAccount: false);
        Assert.Equal("no_account", (await RefreshAsync(brand)).Text("whatsApp"));
        Assert.Equal("not_connected", (await WriteAsync(brand, new { text = Hello }, HttpStatusCode.Conflict)).Text("code"));

        // The ID can be added on its own, once Meta knows it. What was there before stays when it doesn't.
        var account = NewMetaId();
        factory.WhatsApp.Refused[account] = new WhatsAppApiException("No such account.", 100, HttpStatusCode.BadRequest);
        const string connection = "/api/v1/integrations/whatsapp";
        foreach (var wrong in new[] { "12ab", account })
        {
            await brand.Client.SendExpectingAsync(HttpMethod.Patch, connection, new { businessAccountId = wrong }, HttpStatusCode.BadRequest);
        }

        Assert.Equal("no_account", (await brand.Client.GetExpectingOkAsync(Offers)).Text("whatsApp"));
        factory.WhatsApp.Refused[account] = new WhatsAppApiException("No answer.");
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, connection, new { businessAccountId = account }, HttpStatusCode.BadGateway);
        factory.WhatsApp.Refused.Remove(account, out _);
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, connection, new { businessAccountId = account }, HttpStatusCode.OK);
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, connection, new { acknowledgeOrders = true }, HttpStatusCode.OK);
        Assert.Equal("ready", (await brand.Client.GetExpectingOkAsync(Offers)).Text("whatsApp"));

        var number = await ConnectAsync(brand, without.PhoneNumberId);
        foreach (var bad in new object[]
        {
            new { text = " " }, new { text = new string('a', 1025) }, new { text = "Hi {first name}, {first name}!" }, new { text = "{first name}" },
            new { text = "Hi {{2}} there" }, new { text = Hello, buttonText = "Shop now" }, new { text = Hello, buttonUrl = "https://vaaradhi.in" },
            new { text = Hello, buttonText = "Shop now", buttonUrl = "http://vaaradhi.in" },
            new { text = Hello, buttonText = "Shop now", buttonUrl = "https://wa.me/919800000000" },
            new { text = Hello, buttonText = new string('a', 26), buttonUrl = "https://vaaradhi.in" },
        })
        {
            await WriteAsync(brand, bad, HttpStatusCode.BadRequest);
        }

        // Meta's own words come back, because only they say what to change.
        var refused = await WriteAsync(brand, new { text = "Free money for you" }, HttpStatusCode.Conflict);
        Assert.Equal(("meta_said_no", "Meta doesn't allow this."), (refused.Text("code"), refused.Text("detail")));

        var written = await WriteAsync(brand, new { text = $" {Hello}  \n\n\n\nFrom Vaaradhi ", buttonText = "Shop now", buttonUrl = "https://vaaradhi.in/honey" });
        Assert.Equal($"{Hello}\n\nFrom Vaaradhi", written.Text("text"));
        Assert.Equal(("pending", "Shop now", "https://vaaradhi.in/honey"), (written.Text("state"), written.Text("buttonText"), written.Text("buttonUrl")));
        Assert.Equal("Reply STOP to get no more offers", written.Text("footer"));
        var telugu = await WriteAsync(brand, new { text = "నమస్తే {first name}, ఈ వారం తేనె మీద 20% తగ్గింపు." });
        var asked = factory.WhatsApp.Templates.Where(t => t.Key.Account == number.Account).Select(t => t.Value).ToList();
        Assert.Equal(["en", "te"], asked.Select(t => t.Language).Order());
        Assert.Contains("Hi {{1}}, forest honey", asked.Single(t => t.Language == "en").ComponentsJson, StringComparison.Ordinal);

        Assert.Equal("not_approved", (await SendAsync(brand, written.Id(), new { }, HttpStatusCode.Conflict)).Text("code"));
        Assert.Equal(["pending", "pending"], Messages(await RefreshAsync(brand)).Select(m => m.Text("state")));

        // Meta says yes to one on our asking, and no to the other by itself.
        Approve(number, "en");
        var metaId = asked.Single(t => t.Language == "te").MetaTemplateId;
        await NewsAsync(number, "message_template_status_update", new { @event = "REJECTED", message_template_id = long.Parse(metaId, null), reason = "INVALID_FORMAT" });
        var page = await brand.Client.GetExpectingOkAsync(Offers);
        Assert.Equal(("rejected", "INVALID_FORMAT"), (Message(page, telugu.Id()).Text("state"), Message(page, telugu.Id()).Text("rejectedReason")));
        factory.WhatsApp.Limits[number.PhoneNumberId] = "TIER_2K";
        page = await RefreshAsync(brand);
        Assert.Equal("approved", Message(page, written.Id()).Text("state"));
        Assert.Equal(("ready", "+91 98000 00000"), (page.Text("whatsApp"), page.Text("number")));
        Assert.Equal(2000, Count(await CheckAsync(brand, new { }), "aDay"));

        await ChangeAsync(brand, telugu.Id(), removed: true);
        Assert.Equal([written.Id()], Messages(await RefreshAsync(brand)).Select(m => m.Id()));
        await ChangeAsync(brand, telugu.Id(), removed: false);
        Assert.Equal(2, Messages(await brand.Client.GetExpectingOkAsync(Offers)).Length);

        // When Meta doesn't answer, what we knew still shows, with why.
        factory.WhatsApp.Refused[number.Account!] = new WhatsAppApiException("Expired", 190);
        page = await RefreshAsync(brand);
        Assert.Equal(("connection", 2), (page.Text("problem"), Messages(page).Length));
    }

    [IntegrationFact]
    public async Task AnOfferGoesOnceToEveryNumberThatAgreed()
    {
        var brand = await factory.CreateBrandAsync("offer-send");
        var (number, message) = await ReadyAsync(brand);
        var (home, far) = (NewPhone(), $"+1415{Random.Shared.Next(2_000_000, 9_999_999)}");
        var asha = await AddAsync(brand, "Asha Rao", home, "shop", "Hyderabad");
        await AddAsync(brand, "Zoya Rao", home, "shop", "Hyderabad");
        var bala = await AddAsync(brand, "K. Bala", NewPhone(), "form", "Hyderabad");
        await AddAsync(brand, "Chitra", NewPhone(), null, "Hyderabad");
        var devi = await AddAsync(brand, "Devi", NewPhone(), "shop", "Hyderabad");
        await brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Customers}/{devi}/offers", new { agreed = false }, HttpStatusCode.OK);
        await AddAsync(brand, "Esha", null, null, "Hyderabad");
        await AddAsync(brand, "Farah", far, "shop", "Hyderabad");
        await AddAsync(brand, "Pune shop", NewPhone(), "shop", "Pune");
        var gone = await AddAsync(brand, "Gone", NewPhone(), "shop", "Hyderabad");
        await brand.Client.SendExpectingAsync(HttpMethod.Delete, $"{Customers}/{gone}", null, HttpStatusCode.NoContent);

        var filters = new { place = "hyderabad" };
        var check = await CheckAsync(brand, filters);
        Assert.Equal((3, 1, 1), (Count(check, "gets"), Count(check, "abroad"), Count(check, "days")));
        Assert.Equal((0.8631m, 1.73m), (check.GetProperty("priceEach").GetDecimal(), check.GetProperty("cost").GetDecimal()));
        AssertLeftOut(check, ("not_asked", 1), ("said_no", 1), ("no_number", 1), ("same_number", 1));
        await CheckAsync(brand, new { group = "archived" }, HttpStatusCode.BadRequest);
        await CheckAsync(brand, new { offers = "maybe" }, HttpStatusCode.BadRequest);
        Assert.Equal("nobody", (await SendAsync(brand, message, new { offers = "no" }, HttpStatusCode.Conflict)).Text("code"));

        var sent = await SendAsync(brand, message, filters, name: "Hyderabad");
        Assert.Equal(3, Count(sent, "people"));
        var page = await FinishedAsync(brand, sent.Id());
        AssertLeftOut(page, ("not_asked", 1), ("said_no", 1), ("no_number", 1), ("same_number", 1));
        Assert.Equal(("sent", "Hyderabad", Hello), (page.GetProperty("offer").Text("state"), page.GetProperty("offer").Text("group"), page.GetProperty("offer").Text("text")));
        Assert.Equal("Reply STOP to get no more offers", page.Text("footer"));
        Assert.Equal(0m, page.GetProperty("cost").GetDecimal());

        var offers = factory.WhatsApp.OffersFrom(number.PhoneNumberId);
        Assert.Equal(3, offers.Count);
        // An initial isn't a first name.
        Assert.Equal(["Asha", "Bala", "Farah"], offers.Select(o => o.Name).Order());
        Assert.Contains(offers, o => o.To == home.TrimStart('+'));

        // Meta's news comes twice, late and out of order.
        var toAsha = offers.Single(o => o.Name == "Asha").Wamid;
        foreach (var status in new[] { "sent", "read", "delivered", "read", "failed" })
        {
            await StatusAsync(number, toAsha, status);
        }

        await StatusAsync(number, offers.Single(o => o.Name == "Farah").Wamid, "delivered");
        await StatusAsync(number, offers.Single(o => o.Name == "Bala").Wamid, "failed", 131026);
        page = await brand.Client.GetExpectingOkAsync($"{Offers}/{sent.Id()}");
        AssertNumbers(page, people: 3, sent: 2, delivered: 2, read: 1, notDelivered: 1, waiting: 0);
        // Only what reached an Indian number is counted at the price we know.
        Assert.Equal(0.86m, page.GetProperty("cost").GetDecimal());
        var miss = Assert.Single(page.GetProperty("misses").EnumerateArray());
        Assert.Equal(("not_on_whatsapp", false), (miss.Text("reason"), miss.GetProperty("canTryAgain").GetBoolean()));

        // The totals that were counted up one by one are those of a fresh count.
        Assert.True(await IntegrationDatabase.ScalarAsync<bool>("""
            select (g.sent_count, g.delivered_count, g.read_count, g.failed_count) = (
                select count(*) filter (where r.state in ('sent', 'delivered', 'read')), count(*) filter (where r.state in ('delivered', 'read')),
                       count(*) filter (where r.state = 'read'), count(*) filter (where r.state = 'failed')
                from public.messaging_campaign_recipients r where r.campaign_id = g.id)
            from public.messaging_campaigns g where g.id = @id
            """, ("id", sent.Id())));

        var people = await PeopleAsync(brand, sent.Id(), "all");
        Assert.Equal(["Asha Rao", "Farah", "K. Bala"], people.Select(p => p.Text("name")));
        Assert.Equal(["read", "delivered", "not_delivered"], people.Select(p => p.Text("state")));
        Assert.Equal([asha], (await PeopleAsync(brand, sent.Id(), "read")).Select(p => p.GetProperty("customerId").GetGuid()));
        Assert.Equal(2, (await PeopleAsync(brand, sent.Id(), "delivered")).Length);
        Assert.Equal([bala], (await PeopleAsync(brand, sent.Id(), "not_delivered")).Select(p => p.GetProperty("customerId").GetGuid()));
        Assert.Equal("not_on_whatsapp", (await PeopleAsync(brand, sent.Id(), "not_delivered"))[0].Text("reason"));
        var second = await brand.Client.GetExpectingOkAsync($"{Offers}/{sent.Id()}/people?offset=1&limit=1");
        Assert.Equal((3, "Farah"), (Count(second, "total"), Assert.Single(second.GetProperty("items").EnumerateArray()).Text("name")));
        await brand.Client.SendExpectingAsync(HttpMethod.Get, $"{Offers}/{sent.Id()}/people?show=some", null, HttpStatusCode.BadRequest);
        await brand.Client.SendExpectingAsync(HttpMethod.Get, $"{Offers}/{sent.Id()}/people?limit=101", null, HttpStatusCode.BadRequest);

        Assert.Equal(sent.Id(), Assert.Single((await brand.Client.GetExpectingOkAsync(Offers)).GetProperty("offers").EnumerateArray()).Id());
        // The farm's own campaigns page doesn't know these.
        Assert.DoesNotContain(sent.Id().ToString(), (await brand.Client.GetExpectingOkAsync("/api/v1/messaging/campaigns")).GetRawText(), StringComparison.Ordinal);
        await brand.Client.SendExpectingAsync(HttpMethod.Get, $"/api/v1/messaging/campaigns/{sent.Id()}", null, HttpStatusCode.NotFound);
        await IntegrationDatabase.ExecuteAsync(
            "update public.organizations set branded_app_status = 'active' where id = @id", ("id", brand.OrganizationId));
        await brand.Client.GetExpectingOkAsync("/api/v1/messaging/customers/segments");
    }

    [IntegrationFact]
    public async Task ANoCountsFromThenOn()
    {
        var brand = await factory.CreateBrandAsync("offer-no");
        var (number, message) = await ReadyAsync(brand);
        var (first, second, third) = (NewPhone(), NewPhone(), NewPhone());
        var asha = await AddAsync(brand, "Asha", first, "shop");
        var bala = await AddAsync(brand, "Bala", second, "shop");
        var chitra = await AddAsync(brand, "Chitra", third, "shop");

        // Asha said no inside WhatsApp, which we only hear when something is sent.
        factory.WhatsApp.Failures[first.TrimStart('+')] = new WhatsAppApiException("User has stopped to receive marketing messages", 131050);
        var sent = await SendAsync(brand, message, new { });
        var page = await FinishedAsync(brand, sent.Id());
        Assert.Equal(("said_no", 1), (page.GetProperty("misses")[0].Text("reason"), Count(page.GetProperty("misses")[0], "people")));
        AssertLeftOut(await CheckAsync(brand, new { }), ("said_no", 1));

        // Bala turns offers off in WhatsApp's menu, and on again. Another shop's number isn't ours to change.
        await NewsAsync(number, "user_preferences", Preference(number.PhoneNumberId, second, "stop"));
        Assert.Equal(1, Count(await CheckAsync(brand, new { }), "gets"));
        Assert.Equal("stop", await HowAsync(bala));
        await NewsAsync(number, "user_preferences", Preference(number.PhoneNumberId, second, "resume"));
        await NewsAsync(number, "user_preferences", Preference("99999999", third, "stop"));
        Assert.Equal(2, Count(await CheckAsync(brand, new { }), "gets"));
        Assert.Equal("stop", await HowAsync(asha));

        // Meta delivers Asha's yes of yesterday again, both ways it can come. Her no was later.
        var yesterday = DateTimeOffset.UtcNow.AddDays(-1);
        await NewsAsync(number, "user_preferences", Preference(number.PhoneNumberId, first, "resume", yesterday));
        await ReplyAsync(number, first, "START", yesterday);
        Assert.Equal((2, "stop"), (Count(await CheckAsync(brand, new { }), "gets"), await HowAsync(asha)));

        // Chitra says it while the next offer waits for its turn, and Bala has another number by then.
        var next = await SendAsync(brand, message, new { }, before: "update public.messaging_campaign_recipients set claimed_until = now() + interval '1 hour' where campaign_id = @id");
        await ReplyAsync(number, third, "STOP");
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, $"{Customers}/{bala}", new { phone = NewPhone() }, HttpStatusCode.OK);
        await IntegrationDatabase.ExecuteAsync("update public.messaging_campaign_recipients set claimed_until = null where campaign_id = @id", ("id", next.Id()));
        page = await FinishedAsync(brand, next.Id());
        AssertNumbers(page, people: 2, sent: 0, delivered: 0, read: 0, notDelivered: 2, waiting: 0);
        Assert.Equal(["number_changed", "said_no"], page.GetProperty("misses").EnumerateArray().Select(m => m.Text("reason")).Order());
        Assert.Equal(2, factory.WhatsApp.OffersFrom(number.PhoneNumberId).Count);
        Assert.Equal("stop", await HowAsync(chitra));
        Assert.Equal(0, Count(await AgainAsync(brand, next.Id()), "people"));
    }

    [IntegrationFact]
    public async Task MorePeopleThanMetaAllowsGetItOverDaysAndItCanBeStopped()
    {
        var brand = await factory.CreateBrandAsync("offer-days");
        var (number, message) = await ReadyAsync(brand);
        await IntegrationDatabase.ExecuteAsync("""
            with made as (
                insert into public.customers (organization_id, name, customer_type, phone, currency, delivery_country, delivery_address_line1, delivery_city, delivery_postal_code)
                select @org, 'Customer ' || n, 'direct_consumer', '+919' || lpad((@start + n)::text, 9, '0'), 'INR', 'IN', '', '', ''
                from generate_series(1, 252) n returning id, organization_id, phone)
            insert into public.customer_consents (organization_id, customer_id, agreed, how, phone_key)
            select organization_id, id, true, 'form', right(phone, 10) from made
            """, ("org", brand.OrganizationId), ("start", Random.Shared.Next(0, 999_999_000)));
        var check = await CheckAsync(brand, new { });
        Assert.Equal((252, 250, 2), (Count(check, "gets"), Count(check, "aDay"), Count(check, "days")));

        var sent = await SendAsync(brand, message, new { });
        var page = await WaitAsync(brand, sent.Id(), offer => Count(offer, "waiting") == 2);
        Assert.Equal("sending", page.GetProperty("offer").Text("state"));
        Assert.Equal(250, factory.WhatsApp.OffersFrom(number.PhoneNumberId).Select(o => o.To).Distinct().Count());
        Assert.InRange(page.GetProperty("nextAt").GetDateTimeOffset() - DateTimeOffset.UtcNow, TimeSpan.FromHours(23.9), TimeSpan.FromHours(24.3));
        // The next one waits behind the two who are waiting.
        Assert.Equal(2, Count(await CheckAsync(brand, new { q = "Customer 7" }), "days"));

        var stopped = await brand.Client.PostExpectingAsync($"{Offers}/{sent.Id()}/stop", new { }, HttpStatusCode.OK);
        Assert.Equal((2, true), (Count(stopped, "people"), stopped.GetProperty("stopped").GetBoolean()));
        page = await brand.Client.GetExpectingOkAsync($"{Offers}/{sent.Id()}");
        Assert.Equal("stopped", page.GetProperty("offer").Text("state"));
        AssertNumbers(page, people: 252, sent: 250, delivered: 0, read: 0, notDelivered: 2, waiting: 0);
        var miss = Assert.Single(page.GetProperty("misses").EnumerateArray());
        Assert.Equal(("stopped", false), (miss.Text("reason"), miss.GetProperty("canTryAgain").GetBoolean()));
        Assert.False((await brand.Client.PostExpectingAsync($"{Offers}/{sent.Id()}/stop", new { }, HttpStatusCode.OK)).GetProperty("stopped").GetBoolean());
        // News about those who did get it still counts, and it stays stopped.
        await StatusAsync(number, factory.WhatsApp.OffersFrom(number.PhoneNumberId)[0].Wamid, "delivered");
        page = await brand.Client.GetExpectingOkAsync($"{Offers}/{sent.Id()}");
        Assert.Equal(("stopped", 1), (page.GetProperty("offer").Text("state"), Count(page.GetProperty("offer"), "delivered")));
    }

    [IntegrationFact]
    public async Task APaymentProblemStopsItForEveryoneAndItCanGoAgain()
    {
        var brand = await factory.CreateBrandAsync("offer-again");
        var (number, message) = await ReadyAsync(brand);
        var held = NewPhone();
        await AddAsync(brand, "Held back", held, "shop");
        for (var n = 0; n < 30; n++)
        {
            await AddAsync(brand, $"Customer {n}", NewPhone(), "shop");
        }

        factory.WhatsApp.Refused[number.PhoneNumberId] = new WhatsAppApiException("Payment issue", 131042);
        var sent = await SendAsync(brand, message, new { });
        var page = await FinishedAsync(brand, sent.Id());
        AssertNumbers(page, people: 31, sent: 0, delivered: 0, read: 0, notDelivered: 31, waiting: 0);
        var miss = Assert.Single(page.GetProperty("misses").EnumerateArray());
        Assert.Equal(("payment", 31, true), (miss.Text("reason"), Count(miss, "people"), miss.GetProperty("canTryAgain").GetBoolean()));

        factory.WhatsApp.Refused.Clear();
        factory.WhatsApp.Failures[held.TrimStart('+')] = new WhatsAppApiException("Not now", 131049);
        Assert.Equal(31, Count(await AgainAsync(brand, sent.Id()), "people"));
        page = await FinishedAsync(brand, sent.Id());
        AssertNumbers(page, people: 31, sent: 30, delivered: 0, read: 0, notDelivered: 1, waiting: 0);
        miss = Assert.Single(page.GetProperty("misses").EnumerateArray());
        Assert.Equal(("held_back", false), (miss.Text("reason"), miss.GetProperty("canTryAgain").GetBoolean()));
        // Meta asks not to send again to someone it held back.
        Assert.Equal(0, Count(await AgainAsync(brand, sent.Id()), "people"));
        Assert.Equal(30, factory.WhatsApp.OffersFrom(number.PhoneNumberId).Count);
    }

    [IntegrationFact]
    public async Task WhoeverMayHaveItNeverGetsItTwice()
    {
        var brand = await factory.CreateBrandAsync("offer-twice");
        var (number, message) = await ReadyAsync(brand);
        var phones = Enumerable.Range(0, 5).Select(_ => NewPhone()).ToArray();
        var (asha, bala, chitra, devi) = (phones[0], phones[1], phones[2], phones[3]);
        var ids = new Dictionary<string, Guid>();
        foreach (var (name, phone) in new[] { ("Asha", asha), ("Bala", bala), ("Chitra", chitra), ("Devi", devi), ("Esha", phones[4]) })
        {
            ids[name] = await AddAsync(brand, name, phone, "shop");
        }

        // Asha and Chitra wait. Bala gets it, and for Devi and Esha something goes wrong after Meta was asked.
        factory.WhatsApp.Failures[devi.TrimStart('+')] = new WhatsAppApiException("WhatsApp answered 502", null, HttpStatusCode.BadGateway);
        factory.WhatsApp.Failures[phones[4].TrimStart('+')] = new IOException("The answer stopped half way");
        var sent = await SendAsync(brand, message, new { }, before: $"""
            update public.messaging_campaign_recipients set claimed_until = now() + interval '1 hour'
            where campaign_id = @id and resolved_address in ('{asha}', '{chitra}')
            """);
        await WaitAsync(brand, sent.Id(), offer => Count(offer, "waiting") == 2);

        // Asha turns out to be Bala, and Chitra to be Devi.
        foreach (var (stays, goes) in new[] { ("Asha", "Bala"), ("Chitra", "Devi") })
        {
            await brand.Client.PostExpectingAsync(
                $"{Customers}/{ids[stays]}/join", new { otherId = ids[goes], take = Array.Empty<string>() }, HttpStatusCode.OK);
        }

        await IntegrationDatabase.ExecuteAsync("update public.messaging_campaign_recipients set claimed_until = null where campaign_id = @id", ("id", sent.Id()));
        var page = await FinishedAsync(brand, sent.Id());

        Assert.Equal([bala.TrimStart('+')], factory.WhatsApp.OffersFrom(number.PhoneNumberId).Select(o => o.To));
        AssertNumbers(page, people: 5, sent: 1, delivered: 0, read: 0, notDelivered: 4, waiting: 0);
        Assert.Equal(
            [("other_number", 1, false), ("unsure", 3, false)],
            page.GetProperty("misses").EnumerateArray().Select(m => (m.Text("reason"), Count(m, "people"), m.GetProperty("canTryAgain").GetBoolean())).Order());
        Assert.Equal(0, Count(await AgainAsync(brand, sent.Id()), "people"));
        Assert.Equal(new[] { asha, bala }.Order(), (await PeopleAsync(brand, sent.Id(), "all")).Where(p => p.Text("name") == "Asha").Select(p => p.Text("phone")).Order());
    }

    [IntegrationFact]
    public async Task AnUpdateOfTheServerHalfWayLeavesNobodyOut()
    {
        var brand = await factory.CreateBrandAsync("offer-update");
        var (number, message) = await ReadyAsync(brand);
        for (var n = 0; n < 12; n++)
        {
            await AddAsync(brand, $"Customer {n}", NewPhone(), "shop");
        }

        var sent = await SendAsync(brand, message, new { }, before: "update public.messaging_campaign_recipients set claimed_until = now() + interval '1 hour' where campaign_id = @id");
        var slow = new FakeWhatsAppClient { Takes = TimeSpan.FromSeconds(1) };
        using var old = new CampaignSendWorker(
            factory.Services.GetRequiredService<NpgsqlDataSource>(), factory.Services.GetRequiredService<IPushSender>(), slow,
            factory.Services.GetRequiredService<SecretBox>(), NullLogger<CampaignSendWorker>.Instance);
        await IntegrationDatabase.ExecuteAsync("update public.messaging_campaign_recipients set claimed_until = null where campaign_id = @id", ("id", sent.Id()));
        await old.StartAsync(CancellationToken.None);
        await Task.Delay(500);
        await old.StopAsync(CancellationToken.None);

        // The server that was there finishes what it started, and the next one does the rest. Each of them once.
        var page = await FinishedAsync(brand, sent.Id());
        AssertNumbers(page, people: 12, sent: 12, delivered: 0, read: 0, notDelivered: 0, waiting: 0);
        var offers = slow.OffersFrom(number.PhoneNumberId).Concat(factory.WhatsApp.OffersFrom(number.PhoneNumberId)).Select(o => o.To).ToList();
        Assert.Equal((12, 12), (offers.Count, offers.Distinct().Count()));
    }

    [IntegrationFact]
    public async Task AnOfferWhereNobodyWaitsAnyMoreIsFinished()
    {
        var brand = await factory.CreateBrandAsync("offer-nobody-waits");
        var (_, message) = await ReadyAsync(brand);
        await AddAsync(brand, "Asha", NewPhone(), "shop");
        var sent = await SendAsync(brand, message, new { });
        await FinishedAsync(brand, sent.Id());

        // As when the server stopped right after the last one.
        await IntegrationDatabase.ExecuteAsync("update public.messaging_campaigns set status = 'sending', sent_count = 0, completed_at = null where id = @id", ("id", sent.Id()));

        Assert.Equal(1, Count((await WaitAsync(brand, sent.Id(), offer => offer.Text("state") == "sent")).GetProperty("offer"), "sent"));
    }

    [IntegrationFact]
    public async Task ATestGoesToOneNumberAndSaysWhetherItArrived()
    {
        var brand = await factory.CreateBrandAsync("offer-test");
        var (number, message) = await ReadyAsync(brand);
        var (mine, stopped) = (NewPhone(), NewPhone());

        await TestAsync(brand, message, "98450", HttpStatusCode.BadRequest);
        var test = await TestAsync(brand, message, mine);
        Assert.Equal("sent", test.Text("state"));
        var offer = Assert.Single(factory.WhatsApp.OffersFrom(number.PhoneNumberId));
        Assert.Equal(mine.TrimStart('+'), offer.To);
        await StatusAsync(number, offer.Wamid, "delivered");
        Assert.Equal("delivered", (await brand.Client.GetExpectingOkAsync($"{Offers}/tests/{test.Id()}")).Text("state"));
        // Nobody's number is kept for a test.
        Assert.False(await IntegrationDatabase.ScalarAsync<bool>(
            "select exists (select 1 from public.messaging_send_audit a where a.id = @id and a::text like '%' || @phone || '%')", ("id", test.Id()), ("phone", mine[3..])));

        var failed = await TestAsync(brand, message, mine);
        await StatusAsync(number, factory.WhatsApp.OffersFrom(number.PhoneNumberId)[1].Wamid, "failed", 131042);
        var after = await brand.Client.GetExpectingOkAsync($"{Offers}/tests/{failed.Id()}");
        Assert.Equal(("failed", "payment"), (after.Text("state"), after.Text("reason")));
        factory.WhatsApp.Failures[mine.TrimStart('+')] = new WhatsAppApiException("No", 131030, HttpStatusCode.BadRequest, "Not in the allowed list");
        var refused = await TestAsync(brand, message, mine, HttpStatusCode.Conflict);
        Assert.Equal(("test_number", "Not in the allowed list"), (refused.Text("reason"), refused.Text("detail")));

        await ReplyAsync(number, stopped, "STOP");
        await TestAsync(brand, message, stopped, HttpStatusCode.BadRequest);
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.messaging_send_audit (organization_id, channel, outcome) select @org, 'whatsapp', 'read' from generate_series(1, 18)
            """, ("org", brand.OrganizationId));
        await TestAsync(brand, message, NewPhone(), HttpStatusCode.Conflict);
        Assert.Empty((await brand.Client.GetExpectingOkAsync(Offers)).GetProperty("offers").EnumerateArray());
    }

    [IntegrationFact]
    public async Task OnlyWhoMaySendOffersCanAndOnlyTheirOwn()
    {
        var brand = await factory.CreateBrandAsync("offer-roles");
        var (_, message) = await ReadyAsync(brand);
        await AddAsync(brand, "Asha", NewPhone(), "shop");
        var sent = await SendAsync(brand, message, new { });
        await FinishedAsync(brand, sent.Id());

        using var helper = await factory.MemberAsync(brand, "customers", "edit");
        await helper.GetExpectingOkAsync(Offers);
        await helper.GetExpectingOkAsync($"{Offers}/{sent.Id()}");
        await helper.GetExpectingOkAsync($"{Offers}/{sent.Id()}/people");
        foreach (var (method, url, body) in new (HttpMethod, string, object)[]
        {
            (HttpMethod.Post, $"{Offers}/refresh", new { }),
            (HttpMethod.Post, $"{Offers}/messages", new { text = Hello }),
            (HttpMethod.Patch, $"{Offers}/messages/{message}", new { removed = true }),
            (HttpMethod.Post, $"{Offers}/check", new { filters = new { } }),
            (HttpMethod.Post, $"{Offers}/tests", new { messageId = message, phone = NewPhone() }),
            (HttpMethod.Post, Offers, new { messageId = message, filters = new { }, groupName = "All" }),
            (HttpMethod.Post, $"{Offers}/{sent.Id()}/stop", new { }),
            (HttpMethod.Post, $"{Offers}/{sent.Id()}/again", new { }),
        })
        {
            await helper.SendExpectingAsync(method, url, body, HttpStatusCode.Forbidden);
        }

        using var sender = await factory.MemberAsync(brand, "customer_offers", "edit", "Sita");
        Assert.Equal(1, Count((await sender.PostExpectingAsync($"{Offers}/check", new { filters = new { } }, HttpStatusCode.OK)), "gets"));
        var hers = await sender.PostExpectingAsync(Offers, new { messageId = message, filters = new { }, groupName = "All" }, HttpStatusCode.Created);
        Assert.Equal("Sita", (await brand.Client.GetExpectingOkAsync($"{Offers}/{hers.Id()}")).GetProperty("offer").Text("sentBy"));

        var other = await factory.CreateBrandAsync("offer-other");
        await ReadyAsync(other);
        foreach (var (method, url, body) in new (HttpMethod, string, object?)[]
        {
            (HttpMethod.Get, $"{Offers}/{sent.Id()}", null),
            (HttpMethod.Get, $"{Offers}/{sent.Id()}/people", null),
            (HttpMethod.Post, $"{Offers}/{sent.Id()}/stop", new { }),
            (HttpMethod.Post, $"{Offers}/{sent.Id()}/again", new { }),
            (HttpMethod.Patch, $"{Offers}/messages/{message}", new { removed = true }),
            (HttpMethod.Post, $"{Offers}/tests", new { messageId = message, phone = NewPhone() }),
            (HttpMethod.Post, Offers, new { messageId = message, filters = new { }, groupName = "All" }),
        })
        {
            await other.Client.SendExpectingAsync(method, url, body, HttpStatusCode.NotFound);
        }
    }

    private sealed record Number(string PhoneNumberId, string? Account, Guid ConnectionId);

    /// <param name="withAccount">Whether the brand filled in its business account, which messages and approvals belong to.</param>
    private static async Task<Number> ConnectAsync(TestFarm brand, string? phoneNumberId = null, bool withAccount = true)
    {
        phoneNumberId ??= NewMetaId();
        var account = withAccount ? NewMetaId() : null;
        await brand.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/integrations/whatsapp", new
        {
            phoneNumberId,
            businessAccountId = account,
            accessToken = FakeWhatsAppClient.ValidToken,
            appSecret = AppSecret,
            acknowledgeOrders = false,
        }, HttpStatusCode.OK);
        return new Number(phoneNumberId, account, await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.whatsapp_connections where organization_id = @id", brand.OrganizationId));
    }

    /// <summary>A connected number with one approved message.</summary>
    private async Task<(Number Number, Guid MessageId)> ReadyAsync(TestFarm brand)
    {
        var number = await ConnectAsync(brand);
        var message = await WriteAsync(brand, new { text = Hello });
        Approve(number, "en");
        await RefreshAsync(brand);
        return (number, message.Id());
    }

    private void Approve(Number number, string language)
    {
        foreach (var (key, template) in factory.WhatsApp.Templates.Where(t => t.Key.Account == number.Account && t.Value.Language == language))
        {
            factory.WhatsApp.Templates[key] = template with { Status = "approved" };
        }
    }

    private static Task<JsonElement> WriteAsync(TestFarm brand, object message, HttpStatusCode expected = HttpStatusCode.Created) =>
        brand.Client.PostExpectingAsync($"{Offers}/messages", message, expected);

    private static Task<JsonElement> ChangeAsync(TestFarm brand, Guid messageId, bool removed) =>
        brand.Client.SendExpectingAsync(HttpMethod.Patch, $"{Offers}/messages/{messageId}", new { removed }, HttpStatusCode.NoContent);

    private static Task<JsonElement> RefreshAsync(TestFarm brand) => brand.Client.PostExpectingAsync($"{Offers}/refresh", new { }, HttpStatusCode.OK);

    private static Task<JsonElement> CheckAsync(TestFarm brand, object filters, HttpStatusCode expected = HttpStatusCode.OK) =>
        brand.Client.PostExpectingAsync($"{Offers}/check", new { filters }, expected);

    private static Task<JsonElement> TestAsync(TestFarm brand, Guid messageId, string phone, HttpStatusCode expected = HttpStatusCode.OK) =>
        brand.Client.PostExpectingAsync($"{Offers}/tests", new { messageId, phone }, expected);

    private static Task<JsonElement> AgainAsync(TestFarm brand, Guid offerId) =>
        brand.Client.PostExpectingAsync($"{Offers}/{offerId}/again", new { }, HttpStatusCode.OK);

    private static async Task<JsonElement> SendAsync(
        TestFarm brand, Guid messageId, object filters, HttpStatusCode expected = HttpStatusCode.Created, string name = "All customers", string? before = null)
    {
        var sent = await brand.Client.PostExpectingAsync(Offers, new { messageId, filters, groupName = name }, expected);
        if (before is not null)
        {
            await IntegrationDatabase.ExecuteAsync(before, ("id", sent.Id()));
        }

        return sent;
    }

    private static Task<JsonElement> FinishedAsync(TestFarm brand, Guid offerId) => WaitAsync(brand, offerId, offer => Count(offer, "waiting") == 0);

    /// <summary>The sending runs by itself, as it does for a brand.</summary>
    private static async Task<JsonElement> WaitAsync(TestFarm brand, Guid offerId, Func<JsonElement, bool> until)
    {
        for (var turn = 0; ; turn++)
        {
            var page = await brand.Client.GetExpectingOkAsync($"{Offers}/{offerId}");
            if (until(page.GetProperty("offer")))
            {
                return page;
            }

            Assert.True(turn < 300, $"Still sending: {page.GetRawText()}");
            await Task.Delay(200);
        }
    }

    private static async Task<JsonElement[]> PeopleAsync(TestFarm brand, Guid offerId, string show) =>
        [.. (await brand.Client.GetExpectingOkAsync($"{Offers}/{offerId}/people?show={show}")).GetProperty("items").EnumerateArray()];

    private static async Task<Guid> AddAsync(TestFarm brand, string name, string? phone, string? offers, string city = "") =>
        (await brand.Client.PostExpectingAsync(Customers, new
        {
            name, phone, customerType = "direct_consumer", currency = "INR", deliveryCountry = "IN", deliveryCity = city, offersAgreed = offers,
        }, HttpStatusCode.Created)).Id();

    private static Task<string?> HowAsync(Guid customerId) => IntegrationDatabase.ScalarAsync<string?>(
        "select how from public.customer_consents where customer_id = @id order by id desc limit 1", ("id", customerId));

    private Task StatusAsync(Number number, string wamid, string status, int? code = null) => NewsAsync(number, "messages", new
    {
        metadata = new { phone_number_id = number.PhoneNumberId },
        statuses = new[] { new { id = wamid, status, errors = code is null ? null : new[] { new { code, title = "Why" } } } },
    });

    private Task ReplyAsync(Number number, string phone, string text, DateTimeOffset? at = null) => NewsAsync(number, "messages", new
    {
        metadata = new { phone_number_id = number.PhoneNumberId },
        messages = new[] { new { from = phone.TrimStart('+'), id = $"wamid.in.{Guid.NewGuid():N}", type = "text", timestamp = $"{(at ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds()}", text = new { body = text } } },
    });

    private static object Preference(string phoneNumberId, string phone, string value, DateTimeOffset? at = null) => new
    {
        metadata = new { phone_number_id = phoneNumberId },
        user_preferences = new[] { new { wa_id = phone.TrimStart('+'), category = "marketing_messages", value, timestamp = (at ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds() } },
    };

    private async Task NewsAsync(Number number, string field, object value)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            @object = "whatsapp_business_account",
            entry = new[] { new { id = number.Account, changes = new[] { new { field, value } } } },
        });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/integrations/whatsapp/webhooks/{number.ConnectionId}")
        {
            Content = new ByteArrayContent(body),
        };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Add(
            "X-Hub-Signature-256", "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(AppSecret), body)).ToLowerInvariant());
        using var response = await client.SendAsync(request);
        await response.AssertStatusAsync(HttpStatusCode.OK);
    }

    private static void AssertLeftOut(JsonElement of, params (string Why, int People)[] expected) =>
        Assert.Equal(
            expected.OrderBy(e => e.Why, StringComparer.Ordinal),
            of.GetProperty("leftOut").EnumerateObject().Select(w => (w.Name, w.Value.GetInt32())).OrderBy(w => w.Name, StringComparer.Ordinal));

    private static void AssertNumbers(JsonElement page, int people, int sent, int delivered, int read, int notDelivered, int waiting)
    {
        var offer = page.GetProperty("offer");
        Assert.Equal(
            (people, sent, delivered, read, notDelivered, waiting),
            (Count(offer, "people"), Count(offer, "sent"), Count(offer, "delivered"), Count(offer, "read"), Count(offer, "notDelivered"), Count(offer, "waiting")));
    }

    private static JsonElement[] Messages(JsonElement page) => [.. page.GetProperty("messages").EnumerateArray()];

    private static JsonElement Message(JsonElement page, Guid id) => Messages(page).Single(m => m.Id() == id);

    private static int Count(JsonElement of, string name) => of.GetProperty(name).GetInt32();

    private static string NewPhone() => $"+919{Random.Shared.NextInt64(0, 1_000_000_000):000000000}";

    private static string NewMetaId() => Random.Shared.NextInt64(100_000_000_000, 999_999_999_999).ToString(System.Globalization.CultureInfo.InvariantCulture);
}
