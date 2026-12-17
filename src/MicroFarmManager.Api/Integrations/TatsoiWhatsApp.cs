using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.RegularExpressions;

namespace MicroFarmManager.Api.Integrations;

/// <summary>
/// The buyer app's own WhatsApp number, which copies buyer alerts to the members who asked for them.
/// Business-initiated WhatsApp messages must use an approved template, so every alert goes out
/// as <c>TatsoiWhatsApp:AlertTemplate</c> with two body parameters: the title and the text.
/// </summary>
public interface ITatsoiWhatsApp
{
    /// <summary>False until the phone number id and access token are set; nothing is sent then.</summary>
    bool Configured { get; }

    Task SendAlertAsync(string to, string title, string body, CancellationToken cancellationToken);
}

public sealed partial class TatsoiWhatsApp(HttpClient http, IConfiguration configuration) : ITatsoiWhatsApp
{
    public const string DefaultAlertTemplate = "tatsoi_alert";

    private readonly string? _phoneNumberId = Setting(configuration, "TatsoiWhatsApp:PhoneNumberId");
    private readonly string? _accessToken = Setting(configuration, "TatsoiWhatsApp:AccessToken");
    private readonly string _template = Setting(configuration, "TatsoiWhatsApp:AlertTemplate") ?? DefaultAlertTemplate;
    private readonly string _language = Setting(configuration, "TatsoiWhatsApp:TemplateLanguage") ?? "en";
    private readonly string _version = Setting(configuration, "WhatsApp:GraphApiVersion") ?? WhatsAppClient.DefaultGraphVersion;

    public bool Configured => _phoneNumberId is not null && _accessToken is not null;

    public async Task SendAlertAsync(string to, string title, string body, CancellationToken cancellationToken)
    {
        if (!Configured)
        {
            throw new WhatsAppApiException("The buyer WhatsApp number is not set up.");
        }

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"https://graph.facebook.com/{_version}/{Uri.EscapeDataString(_phoneNumberId!)}/messages")
        {
            Content = JsonContent.Create(new
            {
                messaging_product = "whatsapp",
                recipient_type = "individual",
                to = to.TrimStart('+'),
                type = "template",
                template = new
                {
                    name = _template,
                    language = new { code = _language },
                    components = new[]
                    {
                        new
                        {
                            type = "body",
                            parameters = new[]
                            {
                                new { type = "text", text = Parameter(title, 200) },
                                new { type = "text", text = Parameter(body, 900) },
                            },
                        },
                    },
                },
            }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new WhatsAppApiException($"WhatsApp refused the alert ({(int)response.StatusCode}).");
        }
    }

    /// <summary>Template parameters may not hold newlines, tabs or runs of spaces.</summary>
    public static string Parameter(string text, int max)
    {
        var flat = Spaces().Replace(text, " ").Trim();
        return flat.Length <= max ? flat : flat[..(max - 1)] + "…";
    }

    /// <summary>A WhatsApp number in E.164 form, assuming India for ten-digit mobiles.</summary>
    public static string? NormalizePhone(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var digits = new string(raw.Where(char.IsAsciiDigit).ToArray());
        if (digits.Length == 10 && digits[0] is >= '6' and <= '9')
        {
            digits = "91" + digits;
        }
        else if (digits.Length == 11 && digits[0] == '0')
        {
            digits = "91" + digits[1..];
        }

        return digits.Length is >= 8 and <= 15 ? "+" + digits : null;
    }

    private static string? Setting(IConfiguration configuration, string key) =>
        configuration[key] is { } value && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
