using System.Collections.Concurrent;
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
        Task.FromResult<IReadOnlyList<WhatsAppTemplateInfo>>([
            new("1", "weekly_restock", "en", "MARKETING", "approved", "{\"name\":\"weekly_restock\"}"),
        ]);

    public sealed record SentText(string PhoneNumberId, string To, string Body);
}
