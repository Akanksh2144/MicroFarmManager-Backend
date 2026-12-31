using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace MicroFarmManager.Api.Integrations;

public sealed record RazorpayCredentials(string KeyId, string KeySecret);

/// <param name="Amount">Major units (rupees), as stored on orders.</param>
public sealed record RazorpayPayment(
    string Id,
    decimal Amount,
    string Currency,
    string Status,
    string? Method,
    decimal Fee,
    string? OrderId,
    DateTimeOffset? CreatedAt = null);

public sealed record RazorpayPaymentLink(
    string Id,
    string? ShortUrl,
    string Status,
    decimal Amount,
    decimal AmountPaid,
    string Currency,
    DateTimeOffset? ExpiresAt,
    IReadOnlyList<RazorpayPayment> Payments);

/// <param name="Receipt">What whoever made the order wrote on it. Ours is our order's id, without hyphens.</param>
/// <param name="OurOrderId">The <c>order_id</c> in its notes, when that is one of ours.</param>
public sealed record RazorpayOrder(
    string Id,
    decimal Amount,
    decimal AmountPaid,
    string Currency,
    string Status,
    string? Receipt = null,
    Guid? OurOrderId = null)
{
    /// <summary>Checkout made it for one of our orders. A payment link's own order copies our note, but not our receipt.</summary>
    public bool IsOurCheckout => OurOrderId is { } id && Receipt == id.ToString("N");
}

/// <param name="Receipt">What we wrote on it: the id of our own record, without hyphens. Null when it was made in Razorpay itself.</param>
/// <param name="Status">pending, processed or failed.</param>
public sealed record RazorpayRefund(string Id, string PaymentId, decimal Amount, string Status, string? Receipt)
{
    /// <summary>Our own record of it, when we made it.</summary>
    public Guid? OurId => Guid.TryParseExact(Receipt, "N", out var id) ? id : null;
}

public sealed record RazorpayLinkRequest(
    decimal Amount,
    string Currency,
    string ReferenceId,
    string Description,
    string? CustomerName,
    string? CustomerEmail,
    string? CustomerPhone,
    DateTimeOffset ExpiresAt,
    IReadOnlyDictionary<string, string> Notes);

/// <summary>A Razorpay API call failed; <see cref="Exception.Message"/> is safe to show the farm.</summary>
public sealed class RazorpayApiException(string message, HttpStatusCode? status = null) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;
}

/// <summary>The Razorpay REST API (v1) calls payments need, made with the farm's own keys.</summary>
public interface IRazorpayClient
{
    Task VerifyKeysAsync(RazorpayCredentials credentials, CancellationToken cancellationToken);

    Task<RazorpayPaymentLink> CreatePaymentLinkAsync(RazorpayCredentials credentials, RazorpayLinkRequest request, CancellationToken cancellationToken);

    Task<RazorpayPaymentLink> GetPaymentLinkAsync(RazorpayCredentials credentials, string linkId, CancellationToken cancellationToken);

    Task<RazorpayPaymentLink> CancelPaymentLinkAsync(RazorpayCredentials credentials, string linkId, CancellationToken cancellationToken);

    /// <summary>A Razorpay order for in-app Checkout; the shopper's app pays it with the farm's Key ID.</summary>
    Task<RazorpayOrder> CreateOrderAsync(
        RazorpayCredentials credentials,
        decimal amount,
        string currency,
        string receipt,
        IReadOnlyDictionary<string, string> notes,
        CancellationToken cancellationToken,
        string? capture = null);

    Task<RazorpayOrder> GetOrderAsync(RazorpayCredentials credentials, string orderId, CancellationToken cancellationToken);

    Task<IReadOnlyList<RazorpayPayment>> GetOrderPaymentsAsync(RazorpayCredentials credentials, string orderId, CancellationToken cancellationToken);

    /// <summary>
    /// Sends money back at Razorpay's normal speed, which is free. Asking again with the same <paramref name="ourId"/>,
    /// payment and amount gives the same refund, never a second one.
    /// </summary>
    Task<RazorpayRefund> CreateRefundAsync(
        RazorpayCredentials credentials, string paymentId, decimal amount, Guid ourId, Guid orderId, CancellationToken cancellationToken);

    Task<RazorpayRefund> GetRefundAsync(RazorpayCredentials credentials, string refundId, CancellationToken cancellationToken);

    /// <summary>The newest refunds of a payment, at most 100.</summary>
    Task<IReadOnlyList<RazorpayRefund>> GetPaymentRefundsAsync(RazorpayCredentials credentials, string paymentId, CancellationToken cancellationToken);
}

public sealed class RazorpayClient(HttpClient http) : IRazorpayClient
{
    private static readonly Uri BaseUri = new("https://api.razorpay.com/v1/");

    public async Task VerifyKeysAsync(RazorpayCredentials credentials, CancellationToken cancellationToken)
    {
        using var _ = await SendAsync(credentials, HttpMethod.Get, "payment_links?count=1", null, cancellationToken);
    }

    public async Task<RazorpayPaymentLink> CreatePaymentLinkAsync(
        RazorpayCredentials credentials,
        RazorpayLinkRequest request,
        CancellationToken cancellationToken)
    {
        var customer = new Dictionary<string, string>();
        if (request.CustomerName is { } name) customer["name"] = name;
        if (request.CustomerEmail is { } email) customer["email"] = email;
        if (request.CustomerPhone is { } phone) customer["contact"] = phone;

        var body = new Dictionary<string, object?>
        {
            ["amount"] = RazorpayAmounts.ToMinor(request.Amount),
            ["currency"] = request.Currency,
            ["accept_partial"] = false,
            ["reference_id"] = request.ReferenceId,
            ["description"] = request.Description,
            ["expire_by"] = request.ExpiresAt.ToUnixTimeSeconds(),
            ["reminder_enable"] = true,
            ["notify"] = new { sms = request.CustomerPhone is not null, email = request.CustomerEmail is not null },
            ["notes"] = request.Notes,
        };
        if (customer.Count > 0)
        {
            body["customer"] = customer;
        }

        using var document = await SendAsync(credentials, HttpMethod.Post, "payment_links", body, cancellationToken);
        return RazorpayJson.ParseLink(document.RootElement);
    }

    public async Task<RazorpayPaymentLink> GetPaymentLinkAsync(RazorpayCredentials credentials, string linkId, CancellationToken cancellationToken)
    {
        using var document = await SendAsync(credentials, HttpMethod.Get, $"payment_links/{Uri.EscapeDataString(linkId)}", null, cancellationToken);
        return RazorpayJson.ParseLink(document.RootElement);
    }

    public async Task<RazorpayPaymentLink> CancelPaymentLinkAsync(RazorpayCredentials credentials, string linkId, CancellationToken cancellationToken)
    {
        using var document = await SendAsync(
            credentials, HttpMethod.Post, $"payment_links/{Uri.EscapeDataString(linkId)}/cancel", new { }, cancellationToken);
        return RazorpayJson.ParseLink(document.RootElement);
    }

    public async Task<RazorpayOrder> CreateOrderAsync(
        RazorpayCredentials credentials,
        decimal amount,
        string currency,
        string receipt,
        IReadOnlyDictionary<string, string> notes,
        CancellationToken cancellationToken,
        string? capture = null)
    {
        var body = new Dictionary<string, object?>
        {
            ["amount"] = RazorpayAmounts.ToMinor(amount),
            ["currency"] = currency,
            ["receipt"] = receipt,
            ["notes"] = notes,
        };
        // Razorpay Orders use payment_capture (0|1), not a "capture" string.
        if (capture is not null)
        {
            body["payment_capture"] = capture is "automatic" or "1" or "true" ? 1 : 0;
        }

        using var document = await SendAsync(credentials, HttpMethod.Post, "orders", body, cancellationToken);
        return RazorpayJson.ParseOrder(document.RootElement);
    }

    public async Task<RazorpayOrder> GetOrderAsync(RazorpayCredentials credentials, string orderId, CancellationToken cancellationToken)
    {
        using var document = await SendAsync(credentials, HttpMethod.Get, $"orders/{Uri.EscapeDataString(orderId)}", null, cancellationToken);
        return RazorpayJson.ParseOrder(document.RootElement);
    }

    public async Task<IReadOnlyList<RazorpayPayment>> GetOrderPaymentsAsync(
        RazorpayCredentials credentials,
        string orderId,
        CancellationToken cancellationToken)
    {
        using var document = await SendAsync(
            credentials, HttpMethod.Get, $"orders/{Uri.EscapeDataString(orderId)}/payments", null, cancellationToken);
        return document.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array
            ? [.. items.EnumerateArray().Select(RazorpayJson.ParsePayment)]
            : [];
    }

    public async Task<RazorpayRefund> CreateRefundAsync(
        RazorpayCredentials credentials, string paymentId, decimal amount, Guid ourId, Guid orderId, CancellationToken cancellationToken)
    {
        // The same words every time: Razorpay refuses a known key that comes with a different body.
        var body = new Dictionary<string, object?>
        {
            ["amount"] = RazorpayAmounts.ToMinor(amount),
            ["speed"] = "normal",
            ["receipt"] = ourId.ToString("N"),
            ["notes"] = new Dictionary<string, string> { ["order_id"] = orderId.ToString() },
        };
        using var document = await SendAsync(
            credentials, HttpMethod.Post, $"payments/{Uri.EscapeDataString(paymentId)}/refund", body, cancellationToken, refundKey: ourId.ToString("N"));
        return RazorpayJson.ParseRefund(document.RootElement);
    }

    public async Task<RazorpayRefund> GetRefundAsync(RazorpayCredentials credentials, string refundId, CancellationToken cancellationToken)
    {
        using var document = await SendAsync(credentials, HttpMethod.Get, $"refunds/{Uri.EscapeDataString(refundId)}", null, cancellationToken);
        return RazorpayJson.ParseRefund(document.RootElement);
    }

    public async Task<IReadOnlyList<RazorpayRefund>> GetPaymentRefundsAsync(
        RazorpayCredentials credentials, string paymentId, CancellationToken cancellationToken)
    {
        using var document = await SendAsync(
            credentials, HttpMethod.Get, $"payments/{Uri.EscapeDataString(paymentId)}/refunds?count=100", null, cancellationToken);
        return document.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array
            ? [.. items.EnumerateArray().Select(RazorpayJson.ParseRefund)]
            : [];
    }

    private async Task<JsonDocument> SendAsync(
        RazorpayCredentials credentials,
        HttpMethod method,
        string path,
        object? body,
        CancellationToken cancellationToken,
        string? refundKey = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(BaseUri, path));
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{credentials.KeyId}:{credentials.KeySecret}")));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        if (refundKey is not null)
        {
            request.Headers.Add("X-Refund-Idempotency", refundKey);
        }

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new RazorpayApiException("Razorpay could not be reached. Try again in a moment.");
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
                    throw new RazorpayApiException("Razorpay sent a response MicroFarm Manager could not read.", response.StatusCode);
                }
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                throw new RazorpayApiException("Razorpay did not accept the Key ID and Key Secret.", response.StatusCode);
            }

            throw new RazorpayApiException(ErrorDescription(text) ?? $"Razorpay returned an error ({(int)response.StatusCode}).", response.StatusCode);
        }
    }

    private static string? ErrorDescription(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.TryGetProperty("error", out var error)
                && error.TryGetProperty("description", out var description)
                && description.ValueKind == JsonValueKind.String
                    ? $"Razorpay: {description.GetString()}"
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

public static class RazorpayAmounts
{
    /// <summary>Razorpay amounts are in the currency's smallest unit (paise for INR).</summary>
    public static long ToMinor(decimal amount) => (long)Math.Round(amount * 100m, MidpointRounding.AwayFromZero);

    public static decimal FromMinor(long minor) => minor / 100m;
}

/// <summary>Reads Razorpay entities, as returned by the API or nested in webhook payloads.</summary>
public static class RazorpayJson
{
    public static RazorpayPaymentLink ParseLink(JsonElement link)
    {
        var payments = new List<RazorpayPayment>();
        if (link.TryGetProperty("payments", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                // The link's payments list uses payment_id; full payment entities use id.
                var id = Text(item, "payment_id") ?? Text(item, "id");
                if (id is null) continue;
                payments.Add(new RazorpayPayment(
                    id,
                    RazorpayAmounts.FromMinor(Long(item, "amount")),
                    Text(item, "currency") ?? Text(link, "currency") ?? "INR",
                    Text(item, "status") ?? "captured",
                    Text(item, "method"),
                    RazorpayAmounts.FromMinor(Long(item, "fee")),
                    Text(item, "order_id")));
            }
        }

        var expireBy = Long(link, "expire_by");
        return new RazorpayPaymentLink(
            Text(link, "id") ?? throw new JsonException("Payment link has no id."),
            Text(link, "short_url"),
            Text(link, "status") ?? "created",
            RazorpayAmounts.FromMinor(Long(link, "amount")),
            RazorpayAmounts.FromMinor(Long(link, "amount_paid")),
            (Text(link, "currency") ?? "INR").ToUpperInvariant(),
            expireBy > 0 ? DateTimeOffset.FromUnixTimeSeconds(expireBy) : null,
            payments);
    }

    public static RazorpayPayment ParsePayment(JsonElement payment) => new(
        Text(payment, "id") ?? throw new JsonException("Payment has no id."),
        RazorpayAmounts.FromMinor(Long(payment, "amount")),
        (Text(payment, "currency") ?? "INR").ToUpperInvariant(),
        Text(payment, "status") ?? "created",
        Text(payment, "method"),
        RazorpayAmounts.FromMinor(Long(payment, "fee")),
        Text(payment, "order_id"),
        Long(payment, "created_at") is > 0 and var at ? DateTimeOffset.FromUnixTimeSeconds(at) : null);

    public static RazorpayOrder ParseOrder(JsonElement order) => new(
        Text(order, "id") ?? throw new JsonException("Order has no id."),
        RazorpayAmounts.FromMinor(Long(order, "amount")),
        RazorpayAmounts.FromMinor(Long(order, "amount_paid")),
        (Text(order, "currency") ?? "INR").ToUpperInvariant(),
        Text(order, "status") ?? "created",
        Text(order, "receipt"),
        OurOrderId(order));

    public static RazorpayRefund ParseRefund(JsonElement refund) => new(
        Text(refund, "id") ?? throw new JsonException("Refund has no id."),
        Text(refund, "payment_id") ?? throw new JsonException("Refund has no payment."),
        RazorpayAmounts.FromMinor(Long(refund, "amount")),
        Text(refund, "status") ?? "pending",
        Text(refund, "receipt"));

    /// <summary>The <c>order_id</c> we write in an order's or a link's notes. Razorpay sends an empty list when there are none.</summary>
    public static Guid? OurOrderId(JsonElement entity) =>
        entity.TryGetProperty("notes", out var notes)
        && notes.ValueKind == JsonValueKind.Object
        && Guid.TryParse(Text(notes, "order_id"), out var id)
            ? id
            : null;

    private static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text
            : null;

    private static long Long(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number
            : element.TryGetProperty(property, out var stringValue) && stringValue.ValueKind == JsonValueKind.String
                && long.TryParse(stringValue.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : 0;
}
