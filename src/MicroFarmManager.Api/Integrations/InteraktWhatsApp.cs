using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace MicroFarmManager.Api.Integrations;

/// <summary>A delivered-order template on MGM's Interakt WhatsApp account. No photo is sent.</summary>
public interface IInteraktWhatsApp
{
    /// <summary>False until the API key and template name are set.</summary>
    bool Configured { get; }

    Task SendDeliveredAsync(string countryCode, string phoneNumber, string customerName, CancellationToken cancellationToken);
}

public sealed class InteraktSendException(string message) : Exception(message);

/// <summary>
/// Posts a template to https://api.interakt.ai/v1/public/message/.
/// The key stays in <c>Interakt:ApiKey</c>. <c>Interakt:TemplateName</c> is the template's name in Interakt.
/// The customer name fills the header. The body has no variables.
/// </summary>
public sealed class InteraktWhatsApp(HttpClient http, IConfiguration configuration) : IInteraktWhatsApp
{
    private readonly string? _apiKey = Text(configuration["Interakt:ApiKey"]);
    private readonly string? _template = Text(configuration["Interakt:TemplateName"]);
    private readonly string _language = Text(configuration["Interakt:LanguageCode"]) ?? "en";

    public bool Configured => _apiKey is not null && _template is not null;

    public async Task SendDeliveredAsync(string countryCode, string phoneNumber, string customerName, CancellationToken cancellationToken)
    {
        if (!Configured)
        {
            throw new InteraktSendException("Interakt is not set up.");
        }

        var header = customerName.Length <= 60 ? customerName : customerName[..60];
        var json = JsonSerializer.Serialize(new
        {
            countryCode,
            phoneNumber,
            type = "Template",
            template = new
            {
                name = _template,
                languageCode = _language,
                headerValues = new[] { header },
            },
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.interakt.ai/v1/public/message/")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", _apiKey);
        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InteraktSendException($"Interakt refused the message ({(int)response.StatusCode}).");
        }
    }

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
