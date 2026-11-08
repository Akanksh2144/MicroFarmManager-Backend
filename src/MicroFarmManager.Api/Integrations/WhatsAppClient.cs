using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace MicroFarmManager.Api.Integrations;

public sealed record WhatsAppPhoneNumber(string? DisplayPhone, string? VerifiedName);

/// <summary>A WhatsApp Cloud API call failed; <see cref="Exception.Message"/> is safe to show the farm.</summary>
public sealed class WhatsAppApiException(string message, int? errorCode = null, HttpStatusCode? status = null) : Exception(message)
{
    /// <summary>Free-form replies are only allowed within 24 hours of the customer's last message.</summary>
    public const int OutsideCustomerServiceWindow = 131047;

    public int? ErrorCode { get; } = errorCode;

    public HttpStatusCode? Status { get; } = status;

    public bool IsOutsideWindow => ErrorCode == OutsideCustomerServiceWindow;
}

/// <summary>The WhatsApp Cloud API (Meta Graph API) calls order intake needs.</summary>
public interface IWhatsAppClient
{
    Task<WhatsAppPhoneNumber> GetPhoneNumberAsync(string phoneNumberId, string accessToken, CancellationToken cancellationToken);

    /// <returns>The WhatsApp message id (wamid) of the sent message.</returns>
    Task<string> SendTextAsync(string phoneNumberId, string accessToken, string to, string body, CancellationToken cancellationToken);

    /// <returns>The WhatsApp message id (wamid) of the sent template message.</returns>
    Task<string> SendTemplateAsync(
        string phoneNumberId,
        string accessToken,
        string to,
        string templateName,
        string languageCode,
        IReadOnlyList<object> bodyParameters,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<WhatsAppTemplateInfo>> ListTemplatesAsync(
        string wabaId,
        string accessToken,
        CancellationToken cancellationToken);
}

public sealed record WhatsAppTemplateInfo(
    string MetaTemplateId,
    string Name,
    string Language,
    string? Category,
    string Status,
    string ComponentsJson);

public sealed class WhatsAppClient(HttpClient http, IConfiguration configuration) : IWhatsAppClient
{
    public const string DefaultGraphVersion = "v23.0";

    private readonly string _version = configuration["WhatsApp:GraphApiVersion"] is { Length: > 0 } version ? version : DefaultGraphVersion;

    public async Task<WhatsAppPhoneNumber> GetPhoneNumberAsync(string phoneNumberId, string accessToken, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"https://graph.facebook.com/{_version}/{Uri.EscapeDataString(phoneNumberId)}?fields=display_phone_number,verified_name");
        using var response = await SendAsync(request, accessToken, cancellationToken);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        return new(
            body.TryGetProperty("display_phone_number", out var phone) ? phone.GetString() : null,
            body.TryGetProperty("verified_name", out var name) ? name.GetString() : null);
    }

    public async Task<string> SendTextAsync(string phoneNumberId, string accessToken, string to, string body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"https://graph.facebook.com/{_version}/{Uri.EscapeDataString(phoneNumberId)}/messages")
        {
            Content = JsonContent.Create(new
            {
                messaging_product = "whatsapp",
                recipient_type = "individual",
                to,
                type = "text",
                text = new { preview_url = false, body },
            }),
        };
        return await ReadMessageIdAsync(request, accessToken, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> SendTemplateAsync(
        string phoneNumberId,
        string accessToken,
        string to,
        string templateName,
        string languageCode,
        IReadOnlyList<object> bodyParameters,
        CancellationToken cancellationToken)
    {
        var components = bodyParameters.Count == 0
            ? Array.Empty<object>()
            : new object[] { new { type = "body", parameters = bodyParameters } };
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"https://graph.facebook.com/{_version}/{Uri.EscapeDataString(phoneNumberId)}/messages")
        {
            Content = JsonContent.Create(new
            {
                messaging_product = "whatsapp",
                to,
                type = "template",
                template = new
                {
                    name = templateName,
                    language = new { code = languageCode },
                    components,
                },
            }),
        };
        return await ReadMessageIdAsync(request, accessToken, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<WhatsAppTemplateInfo>> ListTemplatesAsync(
        string wabaId,
        string accessToken,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"https://graph.facebook.com/{_version}/{Uri.EscapeDataString(wabaId)}/message_templates?limit=100");
        using var response = await SendAsync(request, accessToken, cancellationToken).ConfigureAwait(false);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken).ConfigureAwait(false);
        var list = new List<WhatsAppTemplateInfo>();
        if (!json.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var item in data.EnumerateArray())
        {
            var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
            var name = item.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? "" : "";
            var language = item.TryGetProperty("language", out var langEl) ? langEl.GetString() ?? "" : "";
            var category = item.TryGetProperty("category", out var catEl) ? catEl.GetString() : null;
            var status = item.TryGetProperty("status", out var stEl)
                ? (stEl.GetString() ?? "pending").ToLowerInvariant()
                : "pending";
            list.Add(new WhatsAppTemplateInfo(id, name, language, category, status, item.GetRawText()));
        }

        return list;
    }

    private async Task<string> ReadMessageIdAsync(
        HttpRequestMessage request,
        string accessToken,
        CancellationToken cancellationToken)
    {
        using var response = await SendAsync(request, accessToken, cancellationToken).ConfigureAwait(false);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken).ConfigureAwait(false);
        if (json.TryGetProperty("messages", out var messages)
            && messages.ValueKind == JsonValueKind.Array
            && messages.GetArrayLength() > 0
            && messages[0].TryGetProperty("id", out var id)
            && id.GetString() is { Length: > 0 } wamid)
        {
            return wamid;
        }

        throw new WhatsAppApiException("WhatsApp accepted the message but did not return its id.");
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, string accessToken, CancellationToken cancellationToken)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException)
        {
            throw new WhatsAppApiException("Could not reach WhatsApp. Try again.");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new WhatsAppApiException("WhatsApp did not answer in time. Try again.");
        }

        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        var status = response.StatusCode;
        var (code, detail) = await ErrorAsync(response, cancellationToken);
        response.Dispose();
        throw new WhatsAppApiException(code switch
        {
            WhatsAppApiException.OutsideCustomerServiceWindow =>
                "The customer last messaged more than 24 hours ago, so WhatsApp only allows approved template messages. Reply from the WhatsApp app instead.",
            190 => "WhatsApp rejected the access token. It may have expired; paste a permanent System User token.",
            10 or 200 => "The access token is missing the whatsapp_business_messaging permission.",
            131030 => "This number is a test number and the customer is not on its allowed recipient list.",
            _ => status switch
            {
                HttpStatusCode.Unauthorized => "WhatsApp rejected the access token.",
                HttpStatusCode.NotFound => "WhatsApp could not find that phone number ID.",
                HttpStatusCode.TooManyRequests => "WhatsApp is rate limiting messages. Try again in a minute.",
                _ => $"WhatsApp answered {(int)status}{(detail is null ? "" : $": {detail}")}",
            },
        }, code, status);
    }

    private static async Task<(int? Code, string? Detail)> ErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            if (body.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                int? code = error.TryGetProperty("code", out var c) && c.TryGetInt32(out var value) ? value : null;
                var message = error.TryGetProperty("error_data", out var data)
                    && data.ValueKind == JsonValueKind.Object
                    && data.TryGetProperty("details", out var details)
                        ? details.GetString()
                        : error.TryGetProperty("message", out var m) ? m.GetString() : null;
                return (code, message is { Length: > 300 } ? message[..300] : message);
            }
        }
        catch (JsonException)
        {
        }

        return (null, null);
    }
}
