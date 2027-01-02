using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using MicroFarmManager.Api.Integrations;

namespace MicroFarmManager.IntegrationTests.Infrastructure;

/// <summary>Stands in for the WhatsApp Cloud API; each test uses its own phone number id and customer numbers.</summary>
public sealed class FakeWhatsAppClient : IWhatsAppClient
{
    public const string ValidToken = "EAAG_integration_whatsapp_token";

    private readonly ConcurrentQueue<SentText> _sent = new();

    /// <summary>Customer numbers whose last message is older than 24 hours.</summary>
    public ConcurrentDictionary<string, bool> OutsideWindow { get; } = new();

    public IReadOnlyList<SentText> SentTo(string waId) => [.. _sent.Where(s => s.To == waId)];

    public Task<WhatsAppPhoneNumber> GetPhoneNumberAsync(string phoneNumberId, string accessToken, CancellationToken cancellationToken) =>
        accessToken == ValidToken
            ? Task.FromResult(new WhatsAppPhoneNumber("+91 98000 00000", "Green Leaf Farm"))
            : throw new WhatsAppApiException("WhatsApp rejected the access token.", 190);

    public Task<string> SendTextAsync(string phoneNumberId, string accessToken, string to, string body, CancellationToken cancellationToken)
    {
        if (OutsideWindow.ContainsKey(to))
        {
            throw new WhatsAppApiException(
                "The customer last messaged more than 24 hours ago, so WhatsApp only allows approved template messages.",
                WhatsAppApiException.OutsideCustomerServiceWindow);
        }

        _sent.Enqueue(new SentText(phoneNumberId, to, body));
        return Task.FromResult($"wamid.out.{Guid.NewGuid():N}");
    }

    public Task<string> SendTemplateAsync(
        string phoneNumberId,
        string accessToken,
        string to,
        string templateName,
        string languageCode,
        IReadOnlyList<object> bodyParameters,
        CancellationToken cancellationToken)
    {
        _sent.Enqueue(new SentText(phoneNumberId, to, $"template:{templateName}:{languageCode}"));
        return Task.FromResult($"wamid.tpl.{Guid.NewGuid():N}");
    }

    public Task<IReadOnlyList<WhatsAppTemplateInfo>> ListTemplatesAsync(
        string wabaId,
        string accessToken,
        CancellationToken cancellationToken) =>
        Refused.TryGetValue(wabaId, out var refusal)
            ? throw refusal
            : Task.FromResult<IReadOnlyList<WhatsAppTemplateInfo>>([
                new("1", "weekly_restock", "en", "MARKETING", "approved", "{\"name\":\"weekly_restock\"}"),
                .. Templates.Where(t => t.Key.Account == wabaId).Select(t => t.Value),
            ]);

    private readonly ConcurrentQueue<SentOffer> _offers = new();

    /// <summary>The messages Meta has, by business account and id. Tests approve or reject them here.</summary>
    public ConcurrentDictionary<(string Account, string Id), WhatsAppTemplateInfo> Templates { get; } = new();

    /// <summary>What sending an offer to this number answers, instead of taking it.</summary>
    public ConcurrentDictionary<string, Exception> Failures { get; } = new();

    /// <summary>How long it takes before an offer is answered.</summary>
    public TimeSpan Takes { get; init; }

    /// <summary>Business accounts and numbers that Meta doesn't answer for.</summary>
    public ConcurrentDictionary<string, WhatsAppApiException> Refused { get; } = new();

    /// <summary>How many people a number may reach in 24 hours. TIER_250 when it isn't here.</summary>
    public ConcurrentDictionary<string, string> Limits { get; } = new();

    public IReadOnlyList<SentOffer> OffersFrom(string phoneNumberId) => [.. _offers.Where(o => o.PhoneNumberId == phoneNumberId)];

    public async Task<string> SendMarketingTemplateAsync(
        string phoneNumberId,
        string accessToken,
        string to,
        string templateName,
        string languageCode,
        IReadOnlyList<object> bodyParameters,
        CancellationToken cancellationToken)
    {
        if (Refused.TryGetValue(phoneNumberId, out var refusal))
        {
            throw refusal;
        }

        if (Failures.TryGetValue(to, out var failure))
        {
            throw failure;
        }

        await Task.Delay(Takes, cancellationToken);
        var wamid = $"wamid.offer.{Guid.NewGuid():N}";
        _offers.Enqueue(new SentOffer(
            phoneNumberId, to, templateName, languageCode,
            bodyParameters.Count == 0 ? null : JsonSerializer.SerializeToElement(bodyParameters[0]).GetProperty("text").GetString(), wamid));
        return wamid;
    }

    public Task<WhatsAppTemplateInfo> CreateMarketingTemplateAsync(
        string wabaId,
        string accessToken,
        string name,
        string languageCode,
        IReadOnlyList<object> components,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(new { name, language = languageCode, components });
        if (json.Contains("free money", StringComparison.OrdinalIgnoreCase))
        {
            throw new WhatsAppApiException(
                "WhatsApp answered 400: Meta doesn't allow this.", 100, HttpStatusCode.BadRequest, "Meta doesn't allow this.");
        }

        var made = new WhatsAppTemplateInfo(
            Random.Shared.NextInt64(1_000_000_000, 9_999_999_999_999).ToString(System.Globalization.CultureInfo.InvariantCulture),
            name, languageCode, "MARKETING", "pending", json);
        Templates[(wabaId, made.MetaTemplateId)] = made;
        return Task.FromResult(made);
    }

    public Task<WhatsAppReach> GetReachAsync(string phoneNumberId, string accessToken, CancellationToken cancellationToken) =>
        Task.FromResult(new WhatsAppReach(Limits.GetValueOrDefault(phoneNumberId, "TIER_250"), "GREEN"));

    public sealed record SentText(string PhoneNumberId, string To, string Body);

    /// <param name="Name">What stands in the gap for the first name, or null when there's no gap.</param>
    public sealed record SentOffer(string PhoneNumberId, string To, string Template, string Language, string? Name, string Wamid);
}
