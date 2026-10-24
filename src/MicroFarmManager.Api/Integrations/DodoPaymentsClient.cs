using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace MicroFarmManager.Api.Integrations;

public sealed record DodoCheckoutRequest(
    string ProductId,
    string ReturnUrl,
    string? CustomerEmail,
    string? CustomerName,
    IReadOnlyDictionary<string, string> Metadata,
    IReadOnlyList<string>? DiscountCodes = null,
    bool AllowDiscountCode = true);

public sealed record DodoDiscount(
    string Code,
    string DiscountId,
    IReadOnlyList<string> RestrictedTo,
    int? SubscriptionCycles);

public sealed class DodoPaymentsApiException(string message, HttpStatusCode? status = null) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;
}

public interface IDodoPaymentsClient
{
    Task<string> CreateCheckoutSessionAsync(DodoCheckoutRequest request, CancellationToken cancellationToken);

    Task CancelSubscriptionAsync(string subscriptionId, bool atPeriodEnd, CancellationToken cancellationToken);

    Task<string> CreateCustomerPortalAsync(string customerId, string? returnUrl, CancellationToken cancellationToken);

    Task<DodoDiscount?> RetrieveDiscountByCodeAsync(string code, CancellationToken cancellationToken);

    Task<string?> GetSubscriptionProductIdAsync(string subscriptionId, CancellationToken cancellationToken);

    Task ApplyDiscountAsync(string subscriptionId, string productId, string code, CancellationToken cancellationToken);
}

public sealed class DodoPaymentsClient(HttpClient http, IConfiguration configuration) : IDodoPaymentsClient
{
    public async Task<string> CreateCheckoutSessionAsync(DodoCheckoutRequest request, CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object?>
        {
            ["product_cart"] = new[] { new { product_id = request.ProductId, quantity = 1 } },
            ["return_url"] = request.ReturnUrl,
            ["metadata"] = request.Metadata,
            ["feature_flags"] = new { allow_discount_code = request.AllowDiscountCode },
        };
        if (request.CustomerEmail is { Length: > 0 } email)
        {
            body["customer"] = new { email, name = request.CustomerName };
        }

        if (request.DiscountCodes is { Count: > 0 } codes)
        {
            body["discount_codes"] = codes.ToArray();
        }

        using var document = await SendAsync(HttpMethod.Post, "checkouts", body, cancellationToken);

        var url = Text(document.RootElement, "checkout_url");
        if (url is null)
        {
            throw new DodoPaymentsApiException("Dodo Payments did not return a checkout URL.");
        }

        return url;
    }

    public async Task CancelSubscriptionAsync(string subscriptionId, bool atPeriodEnd, CancellationToken cancellationToken)
    {
        object body = atPeriodEnd
            ? new { cancel_at_next_billing_date = true }
            : new { status = "cancelled" };
        using var _ = await SendAsync(
            HttpMethod.Patch, $"subscriptions/{Uri.EscapeDataString(subscriptionId)}", body, cancellationToken);
    }

    public async Task<string> CreateCustomerPortalAsync(string customerId, string? returnUrl, CancellationToken cancellationToken)
    {
        object body = returnUrl is { Length: > 0 } url ? new { return_url = url } : new { };
        using var document = await SendAsync(
            HttpMethod.Post,
            $"customers/{Uri.EscapeDataString(customerId)}/customer-portal/session",
            body,
            cancellationToken);
        return Text(document.RootElement, "link")
            ?? throw new DodoPaymentsApiException("Dodo Payments did not return a customer portal link.");
    }

    public async Task<DodoDiscount?> RetrieveDiscountByCodeAsync(string code, CancellationToken cancellationToken)
    {
        try
        {
            using var document = await SendAsync(
                HttpMethod.Get, $"discounts/code/{Uri.EscapeDataString(code)}", null, cancellationToken);
            return ReadDiscount(document.RootElement);
        }
        catch (DodoPaymentsApiException exception) when (
            exception.Status is HttpStatusCode.NotFound or HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
        {
            return null;
        }
    }

    public async Task<string?> GetSubscriptionProductIdAsync(string subscriptionId, CancellationToken cancellationToken)
    {
        using var document = await SendAsync(
            HttpMethod.Get, $"subscriptions/{Uri.EscapeDataString(subscriptionId)}", null, cancellationToken);
        return Text(document.RootElement, "product_id");
    }

    public async Task ApplyDiscountAsync(string subscriptionId, string productId, string code, CancellationToken cancellationToken)
    {
        using var _ = await SendAsync(
            HttpMethod.Post,
            $"subscriptions/{Uri.EscapeDataString(subscriptionId)}/change-plan",
            new
            {
                product_id = productId,
                proration_billing_mode = "do_not_bill",
                quantity = 1,
                discount_codes = new[] { code },
                effective_at = "next_billing_date",
            },
            cancellationToken);
    }

    private async Task<JsonDocument> SendAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        var apiKey = configuration["DODO_PAYMENTS_API_KEY"] ?? configuration["DodoPayments:ApiKey"];
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new DodoPaymentsApiException("Dodo Payments is not configured on this server yet.");
        }

        using var request = new HttpRequestMessage(method, new Uri(BaseUri(), path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new DodoPaymentsApiException("Dodo Payments could not be reached. Try again in a moment.");
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                try
                {
                    return JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text);
                }
                catch (JsonException)
                {
                    throw new DodoPaymentsApiException("Dodo Payments sent a response MicroFarm Manager could not read.", response.StatusCode);
                }
            }

            throw new DodoPaymentsApiException(ErrorMessage(text) ?? $"Dodo Payments returned an error ({(int)response.StatusCode}).", response.StatusCode);
        }
    }

    private Uri BaseUri()
    {
        var environment = configuration["DODO_PAYMENTS_ENVIRONMENT"] ?? configuration["DodoPayments:Environment"];
        var live = string.Equals(environment, "live_mode", StringComparison.OrdinalIgnoreCase)
            || string.Equals(environment, "live", StringComparison.OrdinalIgnoreCase);
        return new Uri(live ? "https://live.dodopayments.com/" : "https://test.dodopayments.com/");
    }

    private static DodoDiscount ReadDiscount(JsonElement root)
    {
        var restricted = new List<string>();
        if (root.TryGetProperty("restricted_to", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } id)
                {
                    restricted.Add(id);
                }
            }
        }

        int? cycles = root.TryGetProperty("subscription_cycles", out var cyclesNode)
            && cyclesNode.ValueKind == JsonValueKind.Number
            && cyclesNode.TryGetInt32(out var n)
                ? n
                : null;

        return new DodoDiscount(
            Text(root, "code") ?? "",
            Text(root, "discount_id") ?? "",
            restricted,
            cycles);
    }

    private static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text
            : null;

    private static string? ErrorMessage(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
            {
                return $"Dodo Payments: {message.GetString()}";
            }
        }
        catch (JsonException)
        {
            // Fall through to the status-based message.
        }

        return null;
    }
}
