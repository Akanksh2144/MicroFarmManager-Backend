using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace MicroFarmManager.Api.Integrations;

public sealed record StripeCredentials(string AccountId, string SecretKey);

public sealed record StripeAccount(string Id, string? Name);

public sealed record StripeWebhookEndpoint(string Id, string Secret);

/// <param name="Amount">Major units, as stored on orders.</param>
public sealed record StripeCheckoutRequest(
    decimal Amount,
    string Currency,
    string Name,
    string ClientReferenceId,
    string? CustomerEmail,
    string SuccessUrl,
    string CancelUrl,
    DateTimeOffset ExpiresAt,
    IReadOnlyDictionary<string, string> Metadata);

/// <param name="Status">open, complete or expired.</param>
/// <param name="PaymentStatus">paid, unpaid or no_payment_required.</param>
/// <param name="AmountTotal">Major units.</param>
public sealed record StripeCheckoutSession(
    string Id,
    string? Url,
    string Status,
    string PaymentStatus,
    decimal AmountTotal,
    string Currency,
    string? PaymentIntentId,
    IReadOnlyList<string> PaymentMethodTypes,
    DateTimeOffset? ExpiresAt)
{
    public bool Paid => PaymentStatus == "paid";

    /// <summary>The payment_links status this session maps to.</summary>
    public string LinkStatus => Paid ? "paid" : Status == "expired" ? "expired" : "created";

    public decimal AmountPaid => Paid ? AmountTotal : 0m;

    /// <summary>
    /// The session's payment, once paid. Checkout Sessions do not carry the fee or the
    /// method used, so the fee is left at zero and the method is known only when the
    /// session offered a single one.
    /// </summary>
    public IReadOnlyList<GatewayPayments.CapturedPayment> Payments => Paid
        ? [new(PaymentIntentId ?? Id, AmountTotal, Currency, PaymentMethodTypes.Count == 1 ? PaymentMethodTypes[0] : null, 0m)]
        : [];
}

/// <summary>A Stripe API call failed; <see cref="Exception.Message"/> is safe to show the farm.</summary>
public sealed class StripeApiException(string message, HttpStatusCode? status = null) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;
}

/// <summary>The Stripe REST API calls payments need, made with the farm's own secret key.</summary>
public interface IStripeClient
{
    Task<StripeAccount> GetAccountAsync(string secretKey, CancellationToken cancellationToken);

    Task<StripeWebhookEndpoint> CreateWebhookEndpointAsync(
        string secretKey,
        string url,
        IReadOnlyList<string> events,
        IReadOnlyDictionary<string, string> metadata,
        CancellationToken cancellationToken);

    Task DeleteWebhookEndpointAsync(string secretKey, string endpointId, CancellationToken cancellationToken);

    Task<StripeCheckoutSession> CreateCheckoutSessionAsync(StripeCredentials credentials, StripeCheckoutRequest request, CancellationToken cancellationToken);

    Task<StripeCheckoutSession> GetCheckoutSessionAsync(StripeCredentials credentials, string sessionId, CancellationToken cancellationToken);

    Task<StripeCheckoutSession> ExpireCheckoutSessionAsync(StripeCredentials credentials, string sessionId, CancellationToken cancellationToken);
}

public sealed class StripeClient(HttpClient http) : IStripeClient
{
    /// <summary>Requests and the webhook endpoint use this version, so event payloads have the shape this code reads.</summary>
    public const string ApiVersion = "2024-06-20";

    private static readonly Uri BaseUri = new("https://api.stripe.com/v1/");

    public async Task<StripeAccount> GetAccountAsync(string secretKey, CancellationToken cancellationToken)
    {
        using var document = await SendAsync(secretKey, HttpMethod.Get, "account", null, cancellationToken);
        var root = document.RootElement;
        var name = root.TryGetProperty("settings", out var settings) && settings.ValueKind == JsonValueKind.Object
            && settings.TryGetProperty("dashboard", out var dashboard) && dashboard.ValueKind == JsonValueKind.Object
                ? StripeJson.Text(dashboard, "display_name")
                : null;
        name ??= root.TryGetProperty("business_profile", out var profile) && profile.ValueKind == JsonValueKind.Object
            ? StripeJson.Text(profile, "name")
            : null;
        return new StripeAccount(StripeJson.Text(root, "id") ?? throw new StripeApiException("Stripe did not return the account id."), name);
    }

    public async Task<StripeWebhookEndpoint> CreateWebhookEndpointAsync(
        string secretKey,
        string url,
        IReadOnlyList<string> events,
        IReadOnlyDictionary<string, string> metadata,
        CancellationToken cancellationToken)
    {
        var form = new List<KeyValuePair<string, string>>
        {
            new("url", url),
            new("api_version", ApiVersion),
            new("description", "MicroFarm Manager payments"),
        };
        form.AddRange(events.Select(e => new KeyValuePair<string, string>("enabled_events[]", e)));
        form.AddRange(metadata.Select(m => new KeyValuePair<string, string>($"metadata[{m.Key}]", m.Value)));

        using var document = await SendAsync(secretKey, HttpMethod.Post, "webhook_endpoints", form, cancellationToken);
        var root = document.RootElement;
        return new StripeWebhookEndpoint(
            StripeJson.Text(root, "id") ?? throw new StripeApiException("Stripe did not return the webhook endpoint id."),
            StripeJson.Text(root, "secret") ?? throw new StripeApiException("Stripe did not return the webhook signing secret."));
    }

    public async Task DeleteWebhookEndpointAsync(string secretKey, string endpointId, CancellationToken cancellationToken)
    {
        using var _ = await SendAsync(secretKey, HttpMethod.Delete, $"webhook_endpoints/{Uri.EscapeDataString(endpointId)}", null, cancellationToken);
    }

    public async Task<StripeCheckoutSession> CreateCheckoutSessionAsync(
        StripeCredentials credentials,
        StripeCheckoutRequest request,
        CancellationToken cancellationToken)
    {
        var currency = request.Currency.ToLowerInvariant();
        var form = new List<KeyValuePair<string, string>>
        {
            new("mode", "payment"),
            new("line_items[0][quantity]", "1"),
            new("line_items[0][price_data][currency]", currency),
            new("line_items[0][price_data][unit_amount]", StripeAmounts.ToMinor(request.Amount, request.Currency).ToString(CultureInfo.InvariantCulture)),
            new("line_items[0][price_data][product_data][name]", request.Name),
            new("client_reference_id", request.ClientReferenceId),
            new("success_url", request.SuccessUrl),
            new("cancel_url", request.CancelUrl),
            new("expires_at", request.ExpiresAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)),
        };
        if (request.CustomerEmail is { } email)
        {
            form.Add(new("customer_email", email));
        }

        foreach (var (key, value) in request.Metadata)
        {
            form.Add(new($"metadata[{key}]", value));
            form.Add(new($"payment_intent_data[metadata][{key}]", value));
        }

        using var document = await SendAsync(credentials.SecretKey, HttpMethod.Post, "checkout/sessions", form, cancellationToken);
        return StripeJson.ParseSession(document.RootElement);
    }

    public async Task<StripeCheckoutSession> GetCheckoutSessionAsync(StripeCredentials credentials, string sessionId, CancellationToken cancellationToken)
    {
        using var document = await SendAsync(
            credentials.SecretKey, HttpMethod.Get, $"checkout/sessions/{Uri.EscapeDataString(sessionId)}", null, cancellationToken);
        return StripeJson.ParseSession(document.RootElement);
    }

    public async Task<StripeCheckoutSession> ExpireCheckoutSessionAsync(StripeCredentials credentials, string sessionId, CancellationToken cancellationToken)
    {
        using var document = await SendAsync(
            credentials.SecretKey, HttpMethod.Post, $"checkout/sessions/{Uri.EscapeDataString(sessionId)}/expire", [], cancellationToken);
        return StripeJson.ParseSession(document.RootElement);
    }

    private async Task<JsonDocument> SendAsync(
        string secretKey,
        HttpMethod method,
        string path,
        IEnumerable<KeyValuePair<string, string>>? form,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(BaseUri, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secretKey);
        request.Headers.Add("Stripe-Version", ApiVersion);
        if (form is not null)
        {
            request.Content = new FormUrlEncodedContent(form);
        }

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new StripeApiException("Stripe could not be reached. Try again in a moment.");
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                try
                {
                    return JsonDocument.Parse(text);
                }
                catch (JsonException)
                {
                    throw new StripeApiException("Stripe sent a response MicroFarm Manager could not read.", response.StatusCode);
                }
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                throw new StripeApiException("Stripe did not accept the secret key.", response.StatusCode);
            }

            throw new StripeApiException(ErrorMessage(text) ?? $"Stripe returned an error ({(int)response.StatusCode}).", response.StatusCode);
        }
    }

    private static string? ErrorMessage(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                && StripeJson.Text(error, "message") is { } message
                    ? $"Stripe: {message}"
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

public static class StripeAmounts
{
    private static readonly HashSet<string> ZeroDecimal =
    [
        "BIF", "CLP", "DJF", "GNF", "JPY", "KMF", "KRW", "MGA", "PYG", "RWF", "UGX", "VND", "VUV", "XAF", "XOF", "XPF",
    ];

    private static readonly HashSet<string> ThreeDecimal = ["BHD", "JOD", "KWD", "OMR", "TND"];

    /// <summary>Stripe amounts are in the currency's smallest unit; three-decimal amounts must end in 0.</summary>
    public static long ToMinor(decimal amount, string currency)
    {
        var code = currency.ToUpperInvariant();
        if (ZeroDecimal.Contains(code))
        {
            return (long)Math.Round(amount, MidpointRounding.AwayFromZero);
        }

        return ThreeDecimal.Contains(code)
            ? (long)Math.Round(amount * 100m, MidpointRounding.AwayFromZero) * 10
            : (long)Math.Round(amount * 100m, MidpointRounding.AwayFromZero);
    }

    public static decimal FromMinor(long minor, string currency)
    {
        var code = currency.ToUpperInvariant();
        return ZeroDecimal.Contains(code) ? minor : ThreeDecimal.Contains(code) ? minor / 1000m : minor / 100m;
    }
}

/// <summary>Reads Stripe objects, as returned by the API or inside webhook events.</summary>
public static class StripeJson
{
    public static StripeCheckoutSession ParseSession(JsonElement session)
    {
        var currency = (Text(session, "currency") ?? "inr").ToUpperInvariant();
        var types = session.TryGetProperty("payment_method_types", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!).ToList()
            : [];
        // payment_intent is an id unless the caller expanded it.
        var paymentIntent = Text(session, "payment_intent")
            ?? (session.TryGetProperty("payment_intent", out var expanded) && expanded.ValueKind == JsonValueKind.Object ? Text(expanded, "id") : null);
        var expiresAt = Long(session, "expires_at");
        return new StripeCheckoutSession(
            Text(session, "id") ?? throw new JsonException("Checkout Session has no id."),
            Text(session, "url"),
            Text(session, "status") ?? "open",
            Text(session, "payment_status") ?? "unpaid",
            StripeAmounts.FromMinor(Long(session, "amount_total"), currency),
            currency,
            paymentIntent,
            types,
            expiresAt > 0 ? DateTimeOffset.FromUnixTimeSeconds(expiresAt) : null);
    }

    public static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text
            : null;

    private static long Long(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number
            : 0;
}
