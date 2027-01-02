using System.Net;
using System.Text;
using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting.Internal;
using Xunit;

namespace MicroFarmManager.Api.Tests;

/// <summary>Offers on WhatsApp: what may be in a message, what we ask Meta, and what its answers mean.</summary>
public sealed class WhatsAppOfferTests
{
    [Theory]
    [InlineData("Hi {first name}, 20% off", null, null, null)]
    [InlineData("20% off this week", "Shop now", "https://vaaradhi.in/a?b=c", null)]
    [InlineData("", null, null, "text")]
    [InlineData("{first name}, 20% off", null, null, "text")]
    [InlineData("20% off, {first name}!", null, null, "text")]
    [InlineData("Hi {first name} and {first name} too", null, null, "text")]
    [InlineData("Use {{1}} now", null, null, "text")]
    [InlineData("20% off", null, "https://vaaradhi.in", "buttonText")]
    [InlineData("20% off", "Shop now", null, "buttonUrl")]
    [InlineData("20% off", "Shop now", "vaaradhi.in", "buttonUrl")]
    [InlineData("20% off", "Shop now", "javascript:alert(1)", "buttonUrl")]
    [InlineData("20% off", "Shop now", "https://localhost", "buttonUrl")]
    [InlineData("20% off", "Shop now", "https://vaaradhi.in/my shop", "buttonUrl")]
    [InlineData("20% off", "Shop now", "https://api.whatsapp.com/send", "buttonUrl")]
    [InlineData("20% off", "Shop all our honey now please", "https://vaaradhi.in", "buttonText")]
    public void AMessageIsCheckedBeforeMetaSeesIt(string text, string? buttonText, string? buttonUrl, string? wrong) =>
        Assert.Equal(wrong, WhatsAppOffers.Check(text, buttonText, buttonUrl)?.Field);

    [Fact]
    public void TheLengthIsCountedTheWayMetaDoes()
    {
        // Meta counts the name that's filled in, so "{first name}" takes as much as the longest one we send.
        foreach (var (start, counts) in new[] { ("Hi {first name}, ", 5 + WhatsAppOffers.MaxFirstName), ("Hi, ", 4) })
        {
            var fits = start + new string('a', WhatsAppOffers.MaxText - counts);
            Assert.Null(WhatsAppOffers.Check(fits, null, null));
            Assert.Contains("It has 1,025", WhatsAppOffers.Check(fits + "a", null, null)?.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(" Hi  \r\n\r\n\r\n\r\nthere\t\n ", "Hi\n\nthere")]
    [InlineData(null, "")]
    public void TextIsTidied(string? typed, string expected) => Assert.Equal(expected, WhatsAppOffers.Tidy(typed));

    [Theory]
    [InlineData("Hi {first name}, 20% off", "en")]
    [InlineData("నమస్తే {first name}, తేనె 20% off", "te")]
    [InlineData("नमस्ते, इस हफ्ते 20% छूट", "hi")]
    [InlineData("வணக்கம்", "ta")]
    [InlineData("20% 🍯", "en")]
    public void TheLanguageIsTheOneOfMostLetters(string text, string expected) => Assert.Equal(expected, WhatsAppOffers.LanguageOf(text));

    [Fact]
    public void WhatWeSendIsWhatWeReadBack()
    {
        var json = JsonSerializer.Serialize(new { components = WhatsAppOffers.Components("Hi {first name}, 20% off", "Shop now", "https://vaaradhi.in") });
        Assert.Contains("\"example\":{\"body_text\":[[\"Asha\"]]}", json, StringComparison.Ordinal);
        Assert.Equal(
            new OfferMessageParts("Hi {first name}, 20% off", WhatsAppOffers.Footer, "Shop now", "https://vaaradhi.in", true),
            WhatsAppOffers.Read(json, writtenHere: true));
        // In one made in Meta's tool we can't know what the gap is for.
        Assert.False(WhatsAppOffers.Read(json, writtenHere: false)!.CanSend);
        Assert.Equal("Hi {{1}}, 20% off", WhatsAppOffers.Read(json, writtenHere: false)!.Text);
    }

    [Theory]
    [InlineData("""{"components":[{"type":"BODY","text":"Hello"}]}""", true)]
    [InlineData("""{"components":[{"type":"HEADER","format":"TEXT","text":"Sale"},{"type":"BODY","text":"Hello"}]}""", true)]
    [InlineData("""{"components":[{"type":"HEADER","format":"IMAGE"},{"type":"BODY","text":"Hello"}]}""", false)]
    [InlineData("""{"components":[{"type":"BODY","text":"Hello {{2}}"}]}""", false)]
    [InlineData("""{"components":[{"type":"BODY","text":"Hello"},{"type":"BUTTONS","buttons":[{"type":"URL","text":"Go","url":"https://a.in/{{1}}"}]}]}""", false)]
    [InlineData("""{"components":[{"type":"BODY","text":"Hello"},{"type":"BUTTONS","buttons":[{"type":"COPY_CODE","text":"Copy"}]}]}""", false)]
    [InlineData("""{"components":[{"type":"BODY","text":"Hello"},{"type":"CAROUSEL","cards":[]}]}""", false)]
    [InlineData("""{"components":[{"type":"HEADER","format":"IMAGE"}]}""", null)]
    [InlineData("""{"name":"old"}""", null)]
    [InlineData("[]", null)]
    public void OnlyAMessageWithoutGapsWeCantFillCanBeSent(string json, bool? canSend) => Assert.Equal(canSend, WhatsAppOffers.Read(json, writtenHere: true)?.CanSend);

    [Theory]
    [InlineData("Asha Rao", "Asha")]
    [InlineData("  K. Bala\nRao", "Bala")]
    [InlineData("ఆశా రావు", "ఆశా")]
    [InlineData("9845012345", "there")]
    [InlineData("Venkatanarasimharajuvaripetappa Rao", "there")]
    [InlineData("Venkatanarasimharajuvaripetapp Rao", "Venkatanarasimharajuvaripetapp")]
    [InlineData(null, "there")]
    public void TheFirstNameIsNeverEmpty(string? name, string expected) => Assert.Equal(expected, WhatsAppOffers.FirstName(name));

    [Theory]
    [InlineData(0, 250, 0, 1)]
    [InlineData(250, 250, 0, 1)]
    [InlineData(251, 250, 0, 2)]
    [InlineData(1, 250, 250, 2)]
    [InlineData(50_000, 250, 249, 201)]
    [InlineData(50_000, int.MaxValue, 9_000, 1)]
    public void MorePeopleThanMetaAllowsTakesMoreDays(int people, int aDay, int before, int expected) =>
        Assert.Equal(expected, WhatsAppOffers.Days(people, aDay, before));

    [Theory]
    [InlineData("131026", "not_on_whatsapp", false, false)]
    [InlineData("131050", "said_no", false, false)]
    [InlineData("131049", "held_back", false, false)]
    [InlineData("131042", "payment", true, true)]
    [InlineData("190", "connection", true, true)]
    [InlineData("131031", "account", true, true)]
    [InlineData("132015", "message", true, true)]
    [InlineData("132005", "other", true, false)]
    [InlineData("no_answer", "unsure", false, false)]
    [InlineData("unknown_outcome", "unsure", false, false)]
    [InlineData("already_sent", "other_number", false, false)]
    [InlineData("exception", "other", true, false)]
    [InlineData("stopped", "stopped", false, false)]
    [InlineData("999", "other", true, false)]
    [InlineData(null, "other", true, false)]
    public void MetasAnswersHaveAReason(string? code, string reason, bool again, bool everyone)
    {
        Assert.Equal(reason, WhatsAppOffers.ReasonOf(code));
        Assert.Equal(again, WhatsAppOffers.CanTryAgain(reason));
        Assert.Equal(everyone, WhatsAppOffers.StopsEveryone(code));
    }

    [Fact]
    public void ThePriceCanBeSetWithoutAnUpdate()
    {
        static decimal Price(string? set) => WhatsAppOffers.PriceEach(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["WhatsApp:OfferPriceRupees"] = set }).Build());

        Assert.Equal(WhatsAppOffers.IndiaPrice, Price(null));
        Assert.Equal(0.95m, Price("0.95"));
        Assert.Equal(WhatsAppOffers.IndiaPrice, Price("free"));
    }

    [Fact]
    public void OurNamesAreKnownAgain()
    {
        var name = WhatsAppOffers.NewName(new DateTimeOffset(2027, 1, 2, 10, 0, 0, TimeSpan.Zero));
        Assert.StartsWith("offer_20270102_", name, StringComparison.Ordinal);
        Assert.True(WhatsAppOffers.IsOurName(name));
        Assert.False(WhatsAppOffers.IsOurName("offer_diwali"));
    }

    [Fact]
    public async Task AnOfferGoesToMetasOwnPlaceForMarketing()
    {
        var meta = new Meta("""{"messages":[{"id":"wamid.1"}]}""");

        Assert.Equal("wamid.1", await meta.Client.SendMarketingTemplateAsync(
            "111", "token", "919845012345", "offer_1", "te", [new { type = "text", text = "Asha" }], CancellationToken.None));

        var (url, body) = Assert.Single(meta.Calls);
        Assert.EndsWith("/111/marketing_messages", url, StringComparison.Ordinal);
        Assert.Equal("919845012345", body.GetProperty("to").GetString());
        var template = body.GetProperty("template");
        Assert.Equal(("offer_1", "te"), (template.GetProperty("name").GetString(), template.GetProperty("language").GetProperty("code").GetString()));
        Assert.Equal("Asha", template.GetProperty("components")[0].GetProperty("parameters")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task WritingAMessageKeepsWhatWeAskedFor()
    {
        var meta = new Meta("""{"id":"77","status":"PENDING","category":"MARKETING"}""");

        var made = await meta.Client.CreateMarketingTemplateAsync(
            "222", "token", "offer_1", "en", WhatsAppOffers.Components("Hi {first name}, hello", null, null), CancellationToken.None);

        Assert.Equal(("77", "offer_1", "en", "pending"), (made.MetaTemplateId, made.Name, made.Language, made.Status));
        Assert.Equal("Hi {first name}, hello", WhatsAppOffers.Read(made.ComponentsJson, writtenHere: true)?.Text);
        Assert.Equal("MARKETING", Assert.Single(meta.Calls).Body.GetProperty("category").GetString());
    }

    [Fact]
    public async Task EveryPageOfMessagesIsRead()
    {
        var meta = new Meta(
            """{"data":[{"id":"1","name":"a","language":"en","status":"APPROVED"}],"paging":{"cursors":{"after":"x&y"},"next":"https://evil.example/"}}""",
            """{"data":[{"id":"2","name":"b","language":"en","status":"REJECTED","rejected_reason":"PROMOTIONAL"}],"paging":{"cursors":{"after":"z"}}}""");

        var messages = await meta.Client.ListTemplatesAsync("222", "token", CancellationToken.None);

        Assert.Equal([("1", "approved", null), ("2", "rejected", "PROMOTIONAL")], messages.Select(m => (m.MetaTemplateId, m.Status, m.RejectedReason)));
        Assert.All(meta.Calls, call => Assert.StartsWith("https://graph.facebook.com/", call.Url, StringComparison.Ordinal));
        Assert.EndsWith("&after=x%26y", meta.Calls[1].Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANumberThatOnlyKnowsTheOldLimitStillAnswers()
    {
        var meta = new Meta(
            (HttpStatusCode.BadRequest, """{"error":{"code":100,"message":"Tried accessing nonexisting field"}}"""),
            (HttpStatusCode.OK, """{"messaging_limit_tier":"TIER_2K","quality_rating":"GREEN"}"""));

        var reach = await meta.Client.GetReachAsync("111", "token", CancellationToken.None);

        Assert.Equal(new WhatsAppReach("TIER_2K", "GREEN"), reach);
        Assert.Equal(2_000, BrandedMessaging.ParseTierLimit(reach.Limit));
    }

    [Fact]
    public async Task MetasOwnWordsAreKept()
    {
        var meta = new Meta((HttpStatusCode.BadRequest,
            """{"error":{"code":100,"message":"Invalid parameter","error_user_msg":"The text has too many gaps for its length."}}"""));

        var no = await Assert.ThrowsAsync<WhatsAppApiException>(() =>
            meta.Client.CreateMarketingTemplateAsync("222", "token", "offer_1", "en", [], CancellationToken.None));

        Assert.Equal((100, "The text has too many gaps for its length."), (no.ErrorCode, no.Detail));
    }

    [Fact]
    public void ChoicesAndDecisionsAreReadFromTheWebhook()
    {
        using var document = JsonDocument.Parse("""
            { "entry": [{ "id": "222", "changes": [
              { "field": "user_preferences", "value": { "metadata": { "phone_number_id": "1111" }, "user_preferences": [
                { "wa_id": "919812345678", "category": "marketing_messages", "value": "stop", "timestamp": 1731705721 },
                { "wa_id": "919812345679", "category": "marketing_messages", "value": "resume", "timestamp": "soon" },
                { "wa_id": "919812345670", "category": "something_else", "value": "stop" },
                { "wa_id": "not a number", "category": "marketing_messages", "value": "stop" } ] } },
              { "field": "user_preferences", "value": { "metadata": { "phone_number_id": "2222" }, "user_preferences": [
                { "wa_id": "919812345671", "category": "marketing_messages", "value": "stop" } ] } },
              { "field": "message_template_status_update", "value": { "event": "APPROVED", "message_template_id": 594425479261596, "reason": "NONE" } },
              { "field": "message_template_status_update", "value": { "event": "REJECTED", "message_template_id": "5", "reason": "INVALID_FORMAT" } },
              { "field": "message_template_status_update", "value": { "event": "FLAGGED", "message_template_id": 6 } },
              { "field": "messages", "value": { "metadata": { "phone_number_id": "1111" },
                "statuses": [{ "id": "wamid.1", "status": "failed", "errors": [{ "code": 131050, "title": "No" }] }] } },
              { "field": "account_update", "value": {} } ] }] }
            """);

        var batch = WhatsAppEndpoints.ReadWebhook(document.RootElement, "1111");

        Assert.Equal([new("919812345678", false, DateTimeOffset.FromUnixTimeSeconds(1731705721)), new("919812345679", true)], batch.Choices);
        Assert.Equal([new("594425479261596", "approved", null), new("5", "rejected", "INVALID_FORMAT"), new("6", "approved", null)], batch.Templates);
        Assert.Equal([new("wamid.1", "failed", "No", "131050")], batch.Statuses);
    }

    /// <summary>The browser tests have a made-up Meta. A brand's key must never go to one from a server people use.</summary>
    [Theory]
    [InlineData("Development", "http://127.0.0.1:5999/")]
    [InlineData("Production", "https://graph.facebook.com/")]
    [InlineData("Staging", "https://graph.facebook.com/")]
    public async Task Only_a_developers_machine_can_use_a_made_up_Meta(string environment, string address)
    {
        var meta = new Meta("{}");
        var settings = new ConfigurationBuilder().AddInMemoryCollection([new("WhatsApp:GraphUrl", "http://127.0.0.1:5999/")]).Build();
        var client = new WhatsAppClient(new HttpClient(meta), settings, new HostingEnvironment { EnvironmentName = environment });

        await client.GetPhoneNumberAsync("1", "token", CancellationToken.None);

        Assert.Equal($"{address}{WhatsAppClient.DefaultGraphVersion}/1?fields=display_phone_number,verified_name", Assert.Single(meta.Calls).Url);
    }

    /// <summary>Meta, giving these answers in turn.</summary>
    private sealed class Meta : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Json)> _answers;

        public Meta(params string[] answers) : this([.. answers.Select(json => (HttpStatusCode.OK, json))])
        {
        }

        public Meta(params (HttpStatusCode, string)[] answers)
        {
            _answers = new(answers);
            Client = new WhatsAppClient(new HttpClient(this), new ConfigurationBuilder().Build());
        }

        public WhatsAppClient Client { get; }

        public List<(string Url, JsonElement Body)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? default : JsonDocument.Parse(await request.Content.ReadAsStringAsync(cancellationToken)).RootElement;
            Calls.Add((request.RequestUri!.AbsoluteUri, body));
            var (status, json) = _answers.Dequeue();
            return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}
