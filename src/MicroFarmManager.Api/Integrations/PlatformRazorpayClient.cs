using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace MicroFarmManager.Api.Integrations;

public sealed record PlatformRazorpayCustomer(string Id);

public sealed record PlatformRazorpaySubscription(string Id, string Status, string? ShortUrl);

public interface IPlatformRazorpayClient
{
    Task<PlatformRazorpayCustomer> CreateCustomerAsync(
        string name,
        string? email,
        IReadOnlyDictionary<string, string> notes,
        CancellationToken cancellationToken);

    Task<PlatformRazorpaySubscription> CreateSubscriptionAsync(
        string planId,
        string? notifyEmail,
        int totalCount,
        IReadOnlyDictionary<string, string> notes,
        CancellationToken cancellationToken,
        string? offerId = null);

    Task CancelSubscriptionAsync(string subscriptionId, bool atCycleEnd, CancellationToken cancellationToken);

    Task<string?> FindOfferIdByCouponAsync(string code, CancellationToken cancellationToken);

    Task ApplyOfferAsync(string subscriptionId, string offerId, CancellationToken cancellationToken);
}

/// <summary>
/// Razorpay REST for platform SaaS billing (the farm pays MicroFarm Manager),
/// using the platform Key ID / Secret, not the farm's integration keys.
/// </summary>
public sealed class PlatformRazorpayClient(HttpClient http, IConfiguration configuration) : IPlatformRazorpayClient
{
    private static readonly Uri ApiBase = new("https://api.razorpay.com/v1/");

    public async Task<PlatformRazorpayCustomer> CreateCustomerAsync(
        string name,
        string? email,
        IReadOnlyDictionary<string, string> notes,
        CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object?>
        {
            ["name"] = name,
            ["fail_existing"] = "0",
            ["notes"] = notes,
        };
        if (email is { Length: > 0 })
        {
            body["email"] = email;
        }

        using var document = await SendAsync(HttpMethod.Post, "customers", body, cancellationToken);
        var id = Text(document.RootElement, "id") ?? throw new RazorpayApiException("Razorpay did not return a customer id.");
        return new PlatformRazorpayCustomer(id);
    }

    public async Task<PlatformRazorpaySubscription> CreateSubscriptionAsync(
        string planId,
        string? notifyEmail,
        int totalCount,
        IReadOnlyDictionary<string, string> notes,
        CancellationToken cancellationToken,
        string? offerId = null)
    {
        // Hosted subscription links fail with "Hosted page is not available" when customer_id is set.
        var body = new Dictionary<string, object?>
        {
            ["plan_id"] = planId,
            ["total_count"] = totalCount,
            ["quantity"] = 1,
            ["customer_notify"] = 1,
            ["expire_by"] = DateTimeOffset.UtcNow.AddHours(48).ToUnixTimeSeconds(),
            ["notes"] = notes,
        };
        if (notifyEmail is { Length: > 0 })
        {
            body["notify_info"] = new Dictionary<string, string> { ["notify_email"] = notifyEmail };
        }

        if (offerId is { Length: > 0 })
        {
            body["offer_id"] = offerId;
        }

        using var document = await SendAsync(HttpMethod.Post, "subscriptions", body, cancellationToken);
        var root = document.RootElement;
        var id = Text(root, "id") ?? throw new RazorpayApiException("Razorpay did not return a subscription id.");
        return new PlatformRazorpaySubscription(id, Text(root, "status") ?? "created", Text(root, "short_url"));
    }

    public async Task CancelSubscriptionAsync(string subscriptionId, bool atCycleEnd, CancellationToken cancellationToken)
    {
        using var _ = await SendAsync(
            HttpMethod.Post,
            $"subscriptions/{Uri.EscapeDataString(subscriptionId)}/cancel",
            new { cancel_at_cycle_end = atCycleEnd ? 1 : 0 },
            cancellationToken);
    }

    public async Task<string?> FindOfferIdByCouponAsync(string code, CancellationToken cancellationToken)
    {
        using var document = await SendAsync(HttpMethod.Get, "offers?count=100", null, cancellationToken);
        var root = document.RootElement;
        if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            return OfferIdMatches(root, code) ? Text(root, "id") ?? Text(root, "offer_id") : null;
        }

        foreach (var item in items.EnumerateArray())
        {
            if (OfferIdMatches(item, code))
            {
                return Text(item, "id") ?? Text(item, "offer_id");
            }
        }

        return null;
    }

    public async Task ApplyOfferAsync(string subscriptionId, string offerId, CancellationToken cancellationToken)
    {
        using var _ = await SendAsync(
            HttpMethod.Patch,
            $"subscriptions/{Uri.EscapeDataString(subscriptionId)}",
            new { offer_id = offerId },
            cancellationToken);
    }

    private async Task<JsonDocument> SendAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        var credentials = Credentials();
        using var request = new HttpRequestMessage(method, new Uri(ApiBase, path));
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{credentials.KeyId}:{credentials.KeySecret}")));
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
            throw new RazorpayApiException("Razorpay could not be reached. Try again in a moment.");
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
                    throw new RazorpayApiException("Razorpay sent a response MicroFarm Manager could not read.", response.StatusCode);
                }
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                throw new RazorpayApiException("Razorpay did not accept the platform Key ID and Key Secret.", response.StatusCode);
            }

            throw new RazorpayApiException(ErrorDescription(text) ?? $"Razorpay returned an error ({(int)response.StatusCode}).", response.StatusCode);
        }
    }

    private RazorpayCredentials Credentials()
    {
        var keyId = configuration["RAZORPAY_PLATFORM_KEY_ID"] ?? configuration["Razorpay:Platform:KeyId"];
        var keySecret = configuration["RAZORPAY_PLATFORM_KEY_SECRET"] ?? configuration["Razorpay:Platform:KeySecret"];
        if (string.IsNullOrWhiteSpace(keyId) || string.IsNullOrWhiteSpace(keySecret))
        {
            throw new RazorpayApiException("Razorpay platform billing is not configured on this server yet.");
        }

        return new RazorpayCredentials(keyId, keySecret);
    }

    private static bool OfferIdMatches(JsonElement item, string code)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (string.Equals(Text(item, "id"), code, StringComparison.OrdinalIgnoreCase)
            || string.Equals(Text(item, "offer_id"), code, StringComparison.OrdinalIgnoreCase)
            || string.Equals(Text(item, "name"), code, StringComparison.OrdinalIgnoreCase)
            || string.Equals(Text(item, "coupon_code"), code, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (item.TryGetProperty("coupon", out var coupon) && coupon.ValueKind == JsonValueKind.Object)
        {
            return string.Equals(Text(coupon, "code"), code, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Text(coupon, "coupon_code"), code, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text
            : null;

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
