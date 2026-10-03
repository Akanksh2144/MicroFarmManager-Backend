using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace MicroFarmManager.Api.Integrations;

/// <summary>
/// Zoho's tokens. A refresh returns no new refresh token (Zoho's don't rotate or expire),
/// so <see cref="RefreshToken"/> is only set by the first exchange.
/// </summary>
public sealed record ZohoTokens(string AccessToken, DateTimeOffset AccessTokenExpiresAt, string? RefreshToken, string? ApiDomain);

/// <summary>Where to call and with what token; OrganizationId is null only for listing organizations.</summary>
public sealed record ZohoSession(string ApiDomain, string AccessToken, string? OrganizationId);

public sealed record ZohoOrganization(string Id, string Name, string? CurrencyCode, bool IsDefault);

/// <summary>
/// A Zoho Books tax or tax group. In Indian (GST) organizations, CGST+SGST pairs are tax
/// groups and IGST taxes carry tax_specific_type "igst".
/// </summary>
public sealed record ZohoTax(string Id, string Name, decimal Percentage, string? Type, string? SpecificType)
{
    public bool IsGroup => string.Equals(Type, "tax_group", StringComparison.OrdinalIgnoreCase);

    public bool IsIgst => string.Equals(SpecificType, "igst", StringComparison.OrdinalIgnoreCase);

    public bool IsGst => SpecificType?.ToLowerInvariant() is "igst" or "cgst" or "sgst" or "utgst";
}

/// <summary>A record found by name or number: its id and, for invoices, its status (draft, sent, paid…).</summary>
public sealed record ZohoFound(string Id, string? Status);

/// <summary>An invoice as Zoho Books worked it out: its total and what is still to be paid.</summary>
public sealed record ZohoInvoice(string Id, string? Status, decimal Total, decimal Balance);

/// <summary>A Zoho call failed; <see cref="Exception.Message"/> is safe to show the farm.</summary>
public sealed class ZohoApiException(
    string message, HttpStatusCode? status = null, string? code = null, bool transient = false, bool token = false) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;

    /// <summary>Zoho's error code: an OAuth error such as invalid_code, or a Books API code.</summary>
    public string? Code { get; } = code;

    public bool IsTransient { get; } = transient;

    /// <summary>Zoho's accounts server wouldn't issue an access token, so nothing can be sent until that is fixed.</summary>
    public bool IsTokenError { get; } = token;

    /// <summary>The refresh token was rejected or revoked: the farm has to connect again.</summary>
    public bool NeedsReconnect => Code == "invalid_code";

    /// <summary>
    /// Zoho Books refused the access token. Zoho answers 401 (code 57) both for a token it
    /// invalidated early and for a user whose role lacks the permission, so this alone
    /// doesn't mean the farm has to connect again.
    /// </summary>
    public bool IsUnauthorized => Status == HttpStatusCode.Unauthorized;

    public bool IsRateLimited => Status == HttpStatusCode.TooManyRequests;

    /// <summary>Not about this record: the run stops and everything waits for the next one.</summary>
    public bool StopsRun => IsTokenError || NeedsReconnect || IsUnauthorized || IsRateLimited || IsTransient || (int?)Status >= 500;

    public bool IsDuplicate =>
        Code is "1001" or "3062" || Message.Contains("already exist", StringComparison.OrdinalIgnoreCase);
}

/// <summary>The Zoho OAuth and Zoho Books calls the sync needs.</summary>
public interface IZohoBooksClient
{
    Task<ZohoTokens> ExchangeCodeAsync(string accountsServer, string code, CancellationToken cancellationToken);

    Task<ZohoTokens> RefreshAsync(string accountsServer, string refreshToken, CancellationToken cancellationToken);

    Task RevokeAsync(string accountsServer, string refreshToken, CancellationToken cancellationToken);

    Task<IReadOnlyList<ZohoOrganization>> ListOrganizationsAsync(ZohoSession session, CancellationToken cancellationToken);

    Task<IReadOnlyList<ZohoTax>> ListTaxesAsync(ZohoSession session, CancellationToken cancellationToken);

    /// <summary>
    /// The first <paramref name="entity"/> (contacts, items, invoices) whose <paramref name="field"/>
    /// is exactly <paramref name="value"/>, ignoring case.
    /// </summary>
    Task<ZohoFound?> FindAsync(ZohoSession session, string entity, string field, string value, CancellationToken cancellationToken);

    /// <summary>Creates a contact, item or customer payment and returns its id.</summary>
    Task<string> CreateAsync(ZohoSession session, string entity, object body, CancellationToken cancellationToken);

    /// <summary>
    /// Creates an invoice with our own number, or with <paramref name="invoiceId"/> replaces
    /// that invoice's contents, and returns it as Zoho totalled it.
    /// </summary>
    Task<ZohoInvoice> SaveInvoiceAsync(ZohoSession session, string? invoiceId, object body, CancellationToken cancellationToken);

    Task<ZohoInvoice> GetInvoiceAsync(ZohoSession session, string invoiceId, CancellationToken cancellationToken);

    /// <summary>The id of the customer's payment with exactly this reference number, if one was recorded.</summary>
    Task<string?> FindPaymentAsync(ZohoSession session, string customerId, string referenceNumber, CancellationToken cancellationToken);

    /// <summary>Moves a draft invoice to sent, so payments can be recorded against it.</summary>
    Task MarkInvoiceSentAsync(ZohoSession session, string invoiceId, CancellationToken cancellationToken);
}

public sealed class ZohoBooksClient(HttpClient http, ZohoBooksOAuth oauth) : IZohoBooksClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.General)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>The list key, id field and single-record key of each entity in Zoho Books' replies.</summary>
    private static readonly Dictionary<string, (string Id, string Single)> Entities = new(StringComparer.Ordinal)
    {
        ["contacts"] = ("contact_id", "contact"),
        ["items"] = ("item_id", "item"),
        ["invoices"] = ("invoice_id", "invoice"),
        ["customerpayments"] = ("payment_id", "payment"),
    };

    public Task<ZohoTokens> ExchangeCodeAsync(string accountsServer, string code, CancellationToken cancellationToken) =>
        TokenAsync(accountsServer, new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["client_id"] = oauth.ClientId!,
            ["client_secret"] = oauth.ClientSecret!,
            ["redirect_uri"] = oauth.RedirectUrl!,
        }, cancellationToken);

    public Task<ZohoTokens> RefreshAsync(string accountsServer, string refreshToken, CancellationToken cancellationToken) =>
        TokenAsync(accountsServer, new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = oauth.ClientId!,
            ["client_secret"] = oauth.ClientSecret!,
        }, cancellationToken);

    public async Task RevokeAsync(string accountsServer, string refreshToken, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{accountsServer}/oauth/v2/token/revoke?token={Uri.EscapeDataString(refreshToken)}");
        using var response = await SendAsync(request, cancellationToken);
    }

    public async Task<IReadOnlyList<ZohoOrganization>> ListOrganizationsAsync(ZohoSession session, CancellationToken cancellationToken)
    {
        var body = await GetAsync(session, "organizations", cancellationToken);
        return Rows(body, "organizations")
            .Where(o => Text(o, "organization_id") is not null)
            .Select(o => new ZohoOrganization(
                Text(o, "organization_id")!,
                Text(o, "name") ?? "Zoho Books organization",
                Text(o, "currency_code"),
                o.TryGetProperty("is_default_org", out var isDefault) && isDefault.ValueKind == JsonValueKind.True))
            .ToList();
    }

    public async Task<IReadOnlyList<ZohoTax>> ListTaxesAsync(ZohoSession session, CancellationToken cancellationToken)
    {
        var body = await GetAsync(session, "settings/taxes", cancellationToken);
        return Rows(body, "taxes")
            .Where(t => Text(t, "tax_id") is not null)
            .Select(t => new ZohoTax(
                Text(t, "tax_id")!,
                Text(t, "tax_name") ?? "",
                decimal.TryParse(Text(t, "tax_percentage"), NumberStyles.Number, CultureInfo.InvariantCulture, out var percentage) ? percentage : 0m,
                Text(t, "tax_type"),
                Text(t, "tax_specific_type")))
            .OrderBy(t => t.Percentage)
            .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<ZohoFound?> FindAsync(ZohoSession session, string entity, string field, string value, CancellationToken cancellationToken)
    {
        var (idField, _) = Entities[entity];
        var body = await GetAsync(session, $"{entity}?{field}={Uri.EscapeDataString(value)}", cancellationToken);
        return Rows(body, entity)
            .Where(r => string.Equals(Text(r, field)?.Trim(), value.Trim(), StringComparison.OrdinalIgnoreCase) && Text(r, idField) is not null)
            .Select(r => new ZohoFound(Text(r, idField)!, Text(r, "status")))
            .FirstOrDefault();
    }

    public async Task<string> CreateAsync(ZohoSession session, string entity, object body, CancellationToken cancellationToken)
    {
        var (idField, single) = Entities[entity];
        using var request = new HttpRequestMessage(HttpMethod.Post, Url(session, entity))
        {
            Content = new StringContent(JsonSerializer.Serialize(body, Json), Encoding.UTF8, "application/json"),
        };
        var created = await SendApiAsync(session, request, cancellationToken);
        return created.TryGetProperty(single, out var record) && Text(record, idField) is { } id
            ? id
            : throw new ZohoApiException($"Zoho Books did not return an id for the new {single}.");
    }

    public async Task<ZohoInvoice> SaveInvoiceAsync(ZohoSession session, string? invoiceId, object body, CancellationToken cancellationToken)
    {
        var path = invoiceId is null ? "invoices" : $"invoices/{Uri.EscapeDataString(invoiceId)}";
        using var request = new HttpRequestMessage(invoiceId is null ? HttpMethod.Post : HttpMethod.Put, Url(session, $"{path}?ignore_auto_number_generation=true"))
        {
            Content = new StringContent(JsonSerializer.Serialize(body, Json), Encoding.UTF8, "application/json"),
        };
        return Invoice(await SendApiAsync(session, request, cancellationToken));
    }

    public async Task<ZohoInvoice> GetInvoiceAsync(ZohoSession session, string invoiceId, CancellationToken cancellationToken) =>
        Invoice(await GetAsync(session, $"invoices/{Uri.EscapeDataString(invoiceId)}", cancellationToken));

    public async Task<string?> FindPaymentAsync(ZohoSession session, string customerId, string referenceNumber, CancellationToken cancellationToken)
    {
        var body = await GetAsync(
            session, $"customerpayments?reference_number={Uri.EscapeDataString(referenceNumber)}&customer_id={Uri.EscapeDataString(customerId)}", cancellationToken);
        return Rows(body, "customerpayments")
            .Where(r => Text(r, "reference_number")?.Trim() == referenceNumber.Trim() && Text(r, "customer_id") == customerId)
            .Select(r => Text(r, "payment_id"))
            .FirstOrDefault(id => id is not null);
    }

    public async Task MarkInvoiceSentAsync(ZohoSession session, string invoiceId, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Url(session, $"invoices/{Uri.EscapeDataString(invoiceId)}/status/sent"));
        await SendApiAsync(session, request, cancellationToken);
    }

    private static IEnumerable<JsonElement> Rows(JsonElement body, string key) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(key, out var rows) && rows.ValueKind == JsonValueKind.Array
            ? rows.EnumerateArray().Select(r => r.Clone()).ToList()
            : [];

    private async Task<JsonElement> GetAsync(ZohoSession session, string path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Url(session, path));
        return await SendApiAsync(session, request, cancellationToken);
    }

    private static string Url(ZohoSession session, string path)
    {
        var url = $"{session.ApiDomain}/books/v3/{path}";
        return session.OrganizationId is null
            ? url
            : $"{url}{(path.Contains('?') ? '&' : '?')}organization_id={Uri.EscapeDataString(session.OrganizationId)}";
    }

    private async Task<JsonElement> SendApiAsync(ZohoSession session, HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Zoho-oauthtoken", session.AccessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await SendAsync(request, cancellationToken);
        var body = await ReadAsync(response, cancellationToken);
        if (body.ValueKind == JsonValueKind.Object && Text(body, "code") is { } code && code != "0")
        {
            throw new ZohoApiException(Clip(Text(body, "message") ?? $"Zoho Books returned error {code}."), response.StatusCode, code);
        }

        return body;
    }

    private async Task<ZohoTokens> TokenAsync(string accountsServer, Dictionary<string, string> form, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{accountsServer}/oauth/v2/token") { Content = new FormUrlEncodedContent(form) };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await SendAsync(request, cancellationToken);
            var body = await ReadAsync(response, cancellationToken);

            // Zoho reports OAuth errors with a 200 and an "error" field.
            if (Text(body, "error") is { } error)
            {
                throw OAuthError(error, response.StatusCode);
            }

            var access = Text(body, "access_token") ?? throw new ZohoApiException("Zoho did not return an access token. Connect Zoho Books again.");
            var seconds = double.TryParse(Text(body, "expires_in"), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? s : 3600;
            return new ZohoTokens(access, DateTimeOffset.UtcNow.AddSeconds(seconds), Text(body, "refresh_token"), Text(body, "api_domain"));
        }
        catch (ZohoApiException ex) when (!ex.IsTokenError)
        {
            throw new ZohoApiException(ex.Message, ex.Status, ex.Code, ex.IsTransient, token: true);
        }
    }

    private static ZohoInvoice Invoice(JsonElement reply) =>
        reply.ValueKind == JsonValueKind.Object && reply.TryGetProperty("invoice", out var invoice) && Text(invoice, "invoice_id") is { } id
            ? new ZohoInvoice(id, Text(invoice, "status"), Amount(invoice, "total"), Amount(invoice, "balance"))
            : throw new ZohoApiException("Zoho Books did not return the invoice.");

    private static decimal Amount(JsonElement element, string name) =>
        decimal.TryParse(Text(element, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var amount)
            ? amount
            : throw new ZohoApiException($"Zoho Books did not return the invoice's {name}.");

    private static ZohoApiException OAuthError(string error, HttpStatusCode status) => error switch
    {
        "invalid_code" => new ZohoApiException(
            "Zoho rejected the sign-in or access was revoked. Connect Zoho Books again.", status, error),
        "invalid_client" or "invalid_client_secret" => new ZohoApiException(
            "Zoho doesn't recognise MicroFarm Manager's app keys for this data centre. Check that multi-DC is on for the app in Zoho's API console.",
            status, error),
        "invalid_redirect_uri" => new ZohoApiException("Zoho rejected the redirect address registered for MicroFarm Manager.", status, error),
        _ => new ZohoApiException(Clip($"Zoho rejected the request ({error})."), status, error, transient: error.Contains("Access Denied", StringComparison.OrdinalIgnoreCase)),
    };

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new ZohoApiException("Zoho Books could not be reached. It will be tried again shortly.", transient: true);
        }

        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        using (response)
        {
            throw await ErrorAsync(response, cancellationToken);
        }
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        try
        {
            return string.IsNullOrWhiteSpace(text) ? default : JsonDocument.Parse(text).RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new ZohoApiException("Zoho Books sent a reply that could not be read.", response.StatusCode, transient: true);
        }
    }

    private static async Task<ZohoApiException> ErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        string? message = null;
        string? code = null;
        try
        {
            var body = JsonDocument.Parse(text).RootElement;
            if (Text(body, "error") is { } oauthError)
            {
                return OAuthError(oauthError, response.StatusCode);
            }

            code = Text(body, "code");
            message = Text(body, "message");
        }
        catch (JsonException)
        {
        }

        message = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => message ?? "Zoho Books refused the access token.",
            HttpStatusCode.TooManyRequests => "Zoho Books is rate limiting requests. The rest will be sent on the next sync.",
            _ => message ?? $"Zoho Books returned an error ({(int)response.StatusCode}).",
        };
        return new ZohoApiException(Clip(message), response.StatusCode, code);
    }

    private static string Clip(string message) => message.Length > 500 ? message[..500] : message;

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null,
            }
            : null;
}
