using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace MicroFarmManager.Api.Integrations;

public sealed record WhatsAppPhoneNumber(string? DisplayPhone, string? VerifiedName);

/// <summary>A WhatsApp Cloud API call failed; <see cref="Exception.Message"/> is safe to show the farm.</summary>
public sealed class WhatsAppApiException(string message, int? errorCode = null, HttpStatusCode? status = null, string? detail = null) : Exception(message)
{
    /// <summary>Free-form replies are only allowed within 24 hours of the customer's last message.</summary>
    public const int OutsideCustomerServiceWindow = 131047;

    public int? ErrorCode { get; } = errorCode;

    public HttpStatusCode? Status { get; } = status;

    /// <summary>Meta's own words, when it gave any.</summary>
    public string? Detail { get; } = detail;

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

    /// <summary>
    /// Sends an approved marketing template the way Meta wants offers sent: accounts made from 13 April 2027, and everyone
    /// from 13 October 2027, can't send them as ordinary messages.
    /// </summary>
    /// <returns>The WhatsApp message id (wamid) of the sent message.</returns>
    Task<string> SendMarketingTemplateAsync(
        string phoneNumberId,
        string accessToken,
        string to,
        string templateName,
        string languageCode,
        IReadOnlyList<object> bodyParameters,
        CancellationToken cancellationToken);

    /// <summary>All of them, however many there are.</summary>
    Task<IReadOnlyList<WhatsAppTemplateInfo>> ListTemplatesAsync(
        string wabaId,
        string accessToken,
        CancellationToken cancellationToken);

    /// <summary>Asks Meta to approve a marketing message. It can be sent once its status is approved.</summary>
    Task<WhatsAppTemplateInfo> CreateMarketingTemplateAsync(
        string wabaId,
        string accessToken,
        string name,
        string languageCode,
        IReadOnlyList<object> components,
        CancellationToken cancellationToken);

    /// <summary>How many people the business may reach in 24 hours, and how good Meta thinks its messages are.</summary>
    Task<WhatsAppReach> GetReachAsync(string phoneNumberId, string accessToken, CancellationToken cancellationToken);
}

/// <param name="Status">Meta's word in small letters, such as approved, pending or rejected.</param>
/// <param name="RejectedReason">Meta's short code for why it said no.</param>
public sealed record WhatsAppTemplateInfo(
    string MetaTemplateId,
    string Name,
    string Language,
    string? Category,
    string Status,
    string ComponentsJson,
    string? RejectedReason = null);

/// <param name="Limit">Such as TIER_250 or TIER_UNLIMITED.</param>
public sealed record WhatsAppReach(string? Limit, string? Quality);

public sealed class WhatsAppClient(HttpClient http, IConfiguration configuration, IHostEnvironment? environment = null) : IWhatsAppClient
{
    public const string DefaultGraphVersion = "v23.0";
    private const string Meta = "https://graph.facebook.com";

    private readonly string _graph = $"{AddressOf(configuration, environment)}/{(
        configuration["WhatsApp:GraphApiVersion"] is { Length: > 0 } version ? version : DefaultGraphVersion)}";

    /// <summary>Brands' keys go to this address, so only a developer's own machine can use another one, for the browser tests.</summary>
    private static string AddressOf(IConfiguration configuration, IHostEnvironment? environment) =>
        environment?.IsDevelopment() == true && configuration["WhatsApp:GraphUrl"] is { Length: > 0 } standIn ? standIn.TrimEnd('/') : Meta;

    public async Task<WhatsAppPhoneNumber> GetPhoneNumberAsync(string phoneNumberId, string accessToken, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"{_graph}/{Uri.EscapeDataString(phoneNumberId)}?fields=display_phone_number,verified_name");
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
            $"{_graph}/{Uri.EscapeDataString(phoneNumberId)}/messages")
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

    public Task<string> SendTemplateAsync(
        string phoneNumberId,
        string accessToken,
        string to,
        string templateName,
        string languageCode,
        IReadOnlyList<object> bodyParameters,
        CancellationToken cancellationToken) =>
        SendTemplateAsync("messages", phoneNumberId, accessToken, to, templateName, languageCode, bodyParameters, cancellationToken);

    public Task<string> SendMarketingTemplateAsync(
        string phoneNumberId,
        string accessToken,
        string to,
        string templateName,
        string languageCode,
        IReadOnlyList<object> bodyParameters,
        CancellationToken cancellationToken) =>
        SendTemplateAsync("marketing_messages", phoneNumberId, accessToken, to, templateName, languageCode, bodyParameters, cancellationToken);

    private async Task<string> SendTemplateAsync(
        string route,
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
            $"{_graph}/{Uri.EscapeDataString(phoneNumberId)}/{route}")
        {
            Content = JsonContent.Create(new
            {
                messaging_product = "whatsapp",
                recipient_type = "individual",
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
        var list = new List<WhatsAppTemplateInfo>();
        string? after = null;
        do
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"{_graph}/{Uri.EscapeDataString(wabaId)}/message_templates"
                + "?fields=id,name,language,category,status,components,rejected_reason&limit=100"
                + (after is null ? string.Empty : $"&after={Uri.EscapeDataString(after)}"));
            using var response = await SendAsync(request, accessToken, cancellationToken).ConfigureAwait(false);
            var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken).ConfigureAwait(false);
            if (!json.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            {
                return list;
            }

            list.AddRange(data.EnumerateArray().Select(ReadTemplate));
            // "next" is only there when there's more. Its address isn't followed, because it could be anything.
            after = json.TryGetProperty("paging", out var paging) && paging.TryGetProperty("next", out _)
                && paging.TryGetProperty("cursors", out var cursors) && cursors.TryGetProperty("after", out var cursor)
                    ? cursor.GetString()
                    : null;
        }
        while (after is { Length: > 0 } && list.Count < MaxTemplates);

        return list;
    }

    public async Task<WhatsAppTemplateInfo> CreateMarketingTemplateAsync(
        string wabaId,
        string accessToken,
        string name,
        string languageCode,
        IReadOnlyList<object> components,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"{_graph}/{Uri.EscapeDataString(wabaId)}/message_templates")
        {
            Content = JsonContent.Create(new { name, language = languageCode, category = "MARKETING", components }),
        };
        using var response = await SendAsync(request, accessToken, cancellationToken).ConfigureAwait(false);
        var made = ReadTemplate(await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken).ConfigureAwait(false));
        return made.MetaTemplateId.Length == 0
            ? throw new WhatsAppApiException("WhatsApp took the message but did not return its id.")
            : made with
            {
                Name = name,
                Language = languageCode,
                Category = made.Category ?? "MARKETING",
                ComponentsJson = JsonSerializer.Serialize(new { name, language = languageCode, components }),
            };
    }

    public async Task<WhatsAppReach> GetReachAsync(string phoneNumberId, string accessToken, CancellationToken cancellationToken)
    {
        const string current = "whatsapp_business_manager_messaging_limit";
        const string older = "messaging_limit_tier";
        try
        {
            return await ReadAsync(current).ConfigureAwait(false);
        }
        catch (WhatsAppApiException exception) when (exception.ErrorCode == UnknownField)
        {
            return await ReadAsync(older).ConfigureAwait(false);
        }

        async Task<WhatsAppReach> ReadAsync(string limit)
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"{_graph}/{Uri.EscapeDataString(phoneNumberId)}?fields={limit},quality_rating");
            using var response = await SendAsync(request, accessToken, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken).ConfigureAwait(false);
            return new(Text(body, limit), Text(body, "quality_rating"));
        }
    }

    /// <summary>More than any business may have at Meta.</summary>
    private const int MaxTemplates = 6_000;

    private const int UnknownField = 100;

    private static WhatsAppTemplateInfo ReadTemplate(JsonElement item) => new(
        Text(item, "id") ?? string.Empty,
        Text(item, "name") ?? string.Empty,
        Text(item, "language") ?? string.Empty,
        Text(item, "category"),
        (Text(item, "status") ?? "pending").ToLowerInvariant(),
        item.GetRawText(),
        Text(item, "rejected_reason") is { } reason && reason != "NONE" ? reason : null);

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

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
        }, code, status, detail);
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
                        : Text(error, "error_user_msg") ?? Text(error, "message");
                return (code, message is { Length: > 300 } ? message[..300] : message);
            }
        }
        catch (JsonException)
        {
        }

        return (null, null);
    }
}
