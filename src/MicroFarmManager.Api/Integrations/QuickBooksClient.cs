using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace MicroFarmManager.Api.Integrations;

public sealed record QuickBooksTokens(string AccessToken, DateTimeOffset AccessTokenExpiresAt, string RefreshToken, DateTimeOffset? RefreshTokenExpiresAt);

/// <summary>Which company to call and with what token.</summary>
public sealed record QuickBooksSession(string Environment, string RealmId, string AccessToken);

public sealed record QuickBooksCompany(string Name, string? Country, string? HomeCurrency);

public sealed record QuickBooksRef(string Id, string Name);

/// <summary>A QuickBooks call failed; <see cref="Exception.Message"/> is safe to show the farm.</summary>
public sealed class QuickBooksApiException(string message, HttpStatusCode? status = null, string? code = null) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;

    /// <summary>Intuit's error code, e.g. 6240 for a name already used by another customer, vendor or employee.</summary>
    public string? Code { get; } = code;

    /// <summary>The tokens no longer work: the farm has to connect again.</summary>
    public bool IsAuthError => Status == HttpStatusCode.Unauthorized || Code is "invalid_grant" or "3200";

    public bool IsDuplicateName => Code == "6240";
}

/// <summary>The Intuit OAuth and QuickBooks Online accounting calls the sync needs.</summary>
public interface IQuickBooksClient
{
    Task<QuickBooksTokens> ExchangeCodeAsync(string code, CancellationToken cancellationToken);

    Task<QuickBooksTokens> RefreshAsync(string refreshToken, CancellationToken cancellationToken);

    Task RevokeAsync(string refreshToken, CancellationToken cancellationToken);

    Task<QuickBooksCompany> GetCompanyAsync(QuickBooksSession session, CancellationToken cancellationToken);

    Task<IReadOnlyList<QuickBooksRef>> ListIncomeAccountsAsync(QuickBooksSession session, CancellationToken cancellationToken);

    Task<IReadOnlyList<QuickBooksRef>> ListTaxCodesAsync(QuickBooksSession session, CancellationToken cancellationToken);

    /// <summary>The Id of the first <paramref name="entity"/> whose <paramref name="field"/> equals <paramref name="value"/>.</summary>
    Task<string?> FindIdAsync(QuickBooksSession session, string entity, string field, string value, CancellationToken cancellationToken);

    /// <summary>The Id of the customer's payment with this reference number, if one was recorded.</summary>
    Task<string?> FindPaymentIdAsync(QuickBooksSession session, string customerId, string referenceNumber, CancellationToken cancellationToken);

    /// <summary>Creates a <paramref name="entity"/> (Customer, Item, Invoice, Payment) and returns its Id.</summary>
    Task<string> CreateAsync(QuickBooksSession session, string entity, object body, CancellationToken cancellationToken);
}

public sealed class QuickBooksClient(HttpClient http, QuickBooksOAuth oauth) : IQuickBooksClient
{
    private const string TokenEndpoint = "https://oauth.platform.intuit.com/oauth2/v1/tokens/bearer";
    private const string RevokeEndpoint = "https://developer.api.intuit.com/v2/oauth2/tokens/revoke";
    private const string MinorVersion = "75";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.General) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    public Task<QuickBooksTokens> ExchangeCodeAsync(string code, CancellationToken cancellationToken) =>
        TokenAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = oauth.RedirectUrl!,
        }, cancellationToken);

    public Task<QuickBooksTokens> RefreshAsync(string refreshToken, CancellationToken cancellationToken) =>
        TokenAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
        }, cancellationToken);

    public async Task RevokeAsync(string refreshToken, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, RevokeEndpoint)
        {
            Content = JsonContent.Create(new { token = refreshToken }),
        };
        request.Headers.Authorization = BasicAuth();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await SendAsync(request, cancellationToken);
    }

    public async Task<QuickBooksCompany> GetCompanyAsync(QuickBooksSession session, CancellationToken cancellationToken)
    {
        var info = (await GetAsync(session, $"companyinfo/{session.RealmId}", cancellationToken)).GetProperty("CompanyInfo");
        var preferences = await GetAsync(session, "preferences", cancellationToken);
        string? currency = null;
        if (preferences.TryGetProperty("Preferences", out var prefs)
            && prefs.TryGetProperty("CurrencyPrefs", out var currencyPrefs)
            && currencyPrefs.TryGetProperty("HomeCurrency", out var home)
            && home.TryGetProperty("value", out var code))
        {
            currency = code.GetString();
        }

        return new QuickBooksCompany(
            Text(info, "CompanyName") ?? Text(info, "LegalName") ?? "QuickBooks company",
            Text(info, "Country"),
            currency);
    }

    public async Task<IReadOnlyList<QuickBooksRef>> ListIncomeAccountsAsync(QuickBooksSession session, CancellationToken cancellationToken)
    {
        var rows = await QueryAsync(session, "select Id, Name from Account where AccountType = 'Income' and Active = true maxresults 200", "Account", cancellationToken);
        return rows.Select(r => new QuickBooksRef(Text(r, "Id")!, Text(r, "Name") ?? "")).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<IReadOnlyList<QuickBooksRef>> ListTaxCodesAsync(QuickBooksSession session, CancellationToken cancellationToken)
    {
        var rows = await QueryAsync(session, "select Id, Name from TaxCode where Active = true maxresults 200", "TaxCode", cancellationToken);
        return rows.Select(r => new QuickBooksRef(Text(r, "Id")!, Text(r, "Name") ?? "")).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<string?> FindIdAsync(QuickBooksSession session, string entity, string field, string value, CancellationToken cancellationToken)
    {
        var rows = await QueryAsync(session, $"select Id from {entity} where {field} = '{QuickBooksSync.QueryLiteral(value)}' maxresults 1", entity, cancellationToken);
        return rows.Select(r => Text(r, "Id")).FirstOrDefault();
    }

    public async Task<string?> FindPaymentIdAsync(QuickBooksSession session, string customerId, string referenceNumber, CancellationToken cancellationToken)
    {
        var rows = await QueryAsync(
            session,
            $"select Id from Payment where PaymentRefNum = '{QuickBooksSync.QueryLiteral(referenceNumber)}' and CustomerRef = '{QuickBooksSync.QueryLiteral(customerId)}' maxresults 1",
            "Payment",
            cancellationToken);
        return rows.Select(r => Text(r, "Id")).FirstOrDefault();
    }

    public async Task<string> CreateAsync(QuickBooksSession session, string entity, object body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Url(session, entity.ToLowerInvariant()))
        {
            Content = new StringContent(JsonSerializer.Serialize(body, Json), Encoding.UTF8, "application/json"),
        };
        var created = await SendApiAsync(session, request, cancellationToken);
        return Text(created.GetProperty(entity), "Id") ?? throw new QuickBooksApiException($"QuickBooks did not return an id for the new {entity}.");
    }

    private async Task<List<JsonElement>> QueryAsync(QuickBooksSession session, string query, string entity, CancellationToken cancellationToken)
    {
        var result = await GetAsync(session, $"query?query={Uri.EscapeDataString(query)}", cancellationToken);
        return result.TryGetProperty("QueryResponse", out var response) && response.TryGetProperty(entity, out var rows)
            ? rows.EnumerateArray().Select(r => r.Clone()).ToList()
            : [];
    }

    private async Task<JsonElement> GetAsync(QuickBooksSession session, string path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Url(session, path));
        return await SendApiAsync(session, request, cancellationToken);
    }

    private static string Url(QuickBooksSession session, string path)
    {
        var host = session.Environment == "production" ? "https://quickbooks.api.intuit.com" : "https://sandbox-quickbooks.api.intuit.com";
        var separator = path.Contains('?') ? '&' : '?';
        return $"{host}/v3/company/{session.RealmId}/{path}{separator}minorversion={MinorVersion}";
    }

    private async Task<JsonElement> SendApiAsync(QuickBooksSession session, HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await SendAsync(request, cancellationToken);
        return await ReadAsync(response, cancellationToken);
    }

    private async Task<QuickBooksTokens> TokenAsync(Dictionary<string, string> form, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Authorization = BasicAuth();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await SendAsync(request, cancellationToken);
        var body = await ReadAsync(response, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var access = Text(body, "access_token");
        var refresh = Text(body, "refresh_token");
        if (access is null || refresh is null)
        {
            throw new QuickBooksApiException("Intuit did not return QuickBooks tokens. Connect again.");
        }

        return new QuickBooksTokens(
            access,
            now.AddSeconds(Seconds(body, "expires_in") ?? 3600),
            refresh,
            Seconds(body, "x_refresh_token_expires_in") is { } refreshSeconds ? now.AddSeconds(refreshSeconds) : null);
    }

    private AuthenticationHeaderValue BasicAuth() =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{oauth.ClientId}:{oauth.ClientSecret}")));

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new QuickBooksApiException("QuickBooks could not be reached. It will be tried again shortly.");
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
            throw new QuickBooksApiException("QuickBooks sent a reply that could not be read.", response.StatusCode);
        }
    }

    private static async Task<QuickBooksApiException> ErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        string? message = null;
        string? code = null;
        try
        {
            var body = JsonDocument.Parse(text).RootElement;
            if (body.TryGetProperty("Fault", out var fault) && fault.TryGetProperty("Error", out var errors) && errors.GetArrayLength() > 0)
            {
                var error = errors[0];
                code = Text(error, "code");
                message = Text(error, "Detail") ?? Text(error, "Message");
            }
            else if (body.TryGetProperty("fault", out var lower) && lower.TryGetProperty("error", out var lowerErrors) && lowerErrors.GetArrayLength() > 0)
            {
                code = Text(lowerErrors[0], "code");
                message = Text(lowerErrors[0], "detail") ?? Text(lowerErrors[0], "message");
            }
            else if (Text(body, "error") is { } oauthError)
            {
                code = oauthError;
                message = oauthError == "invalid_grant"
                    ? "QuickBooks access has expired or was revoked. Connect QuickBooks again."
                    : Text(body, "error_description") ?? oauthError;
            }
        }
        catch (JsonException)
        {
        }

        message ??= response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "QuickBooks access has expired or was revoked. Connect QuickBooks again.",
            HttpStatusCode.Forbidden => "This QuickBooks user can't do that. Connect with a QuickBooks admin.",
            HttpStatusCode.TooManyRequests => "QuickBooks is rate limiting requests. It will be tried again shortly.",
            _ => $"QuickBooks returned an error ({(int)response.StatusCode}).",
        };
        return new QuickBooksApiException(message.Length > 500 ? message[..500] : message, response.StatusCode, code);
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null,
            }
            : null;

    private static double? Seconds(JsonElement element, string name) =>
        Text(element, name) is { } text && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ? seconds : null;
}
