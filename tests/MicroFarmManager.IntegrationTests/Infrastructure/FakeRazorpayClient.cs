using System.Collections.Concurrent;
using MicroFarmManager.Api.Integrations;

namespace MicroFarmManager.IntegrationTests.Infrastructure;

/// <summary>Stands in for Razorpay; each test connects with its own Key ID.</summary>
public sealed class FakeRazorpayClient : IRazorpayClient
{
    public const string ValidSecret = "rzp_integration_secret";

    private readonly ConcurrentDictionary<string, RazorpayPaymentLink> _links = new();
    private readonly ConcurrentDictionary<string, RazorpayLinkRequest> _linkRequests = new();
    private readonly ConcurrentDictionary<string, RazorpayOrder> _orders = new();
    private readonly ConcurrentDictionary<string, List<RazorpayPayment>> _orderPayments = new();
    private readonly ConcurrentDictionary<string, TimeSpan> _orderDelays = new();

    private static string NewId() => Guid.NewGuid().ToString("N")[..14];

    public static string NewKeyId() => "rzp_test_" + NewId();

    /// <summary>Razorpay takes this long to create orders for the key, so overlapping requests reach it together.</summary>
    public void SlowOrders(string keyId, TimeSpan delay) => _orderDelays[keyId] = delay;

    public RazorpayLinkRequest LinkRequest(string linkId) => _linkRequests[linkId];

    public RazorpayOrder Order(string orderId) => _orders[orderId];

    /// <summary>The customer pays the whole link.</summary>
    public RazorpayPayment PayLink(string linkId, string method = "upi")
    {
        var link = _links[linkId];
        var payment = new RazorpayPayment($"pay_{NewId()}", link.Amount, link.Currency, "captured", method, 2.36m, null);
        _links[linkId] = link with { Status = "paid", AmountPaid = link.Amount, Payments = [.. link.Payments, payment] };
        return payment;
    }

    public RazorpayPayment PayOrder(string orderId, string method = "card")
    {
        var order = _orders[orderId];
        var payment = new RazorpayPayment($"pay_{NewId()}", order.Amount, order.Currency, "captured", method, 4.72m, orderId);
        _orders[orderId] = order with { Status = "paid", AmountPaid = order.Amount };
        _orderPayments.GetOrAdd(orderId, _ => []).Add(payment);
        return payment;
    }

    public Task VerifyKeysAsync(RazorpayCredentials credentials, CancellationToken cancellationToken) =>
        credentials.KeySecret == ValidSecret
            ? Task.CompletedTask
            : throw new RazorpayApiException("Razorpay did not accept the Key ID and Key Secret.");

    public Task<RazorpayPaymentLink> CreatePaymentLinkAsync(RazorpayCredentials credentials, RazorpayLinkRequest request, CancellationToken cancellationToken)
    {
        Verify(credentials);
        var id = $"plink_{NewId()}";
        var link = new RazorpayPaymentLink(id, $"https://rzp.io/i/{id}", "created", request.Amount, 0, request.Currency, request.ExpiresAt, []);
        _links[id] = link;
        _linkRequests[id] = request;
        return Task.FromResult(link);
    }

    public Task<RazorpayPaymentLink> GetPaymentLinkAsync(RazorpayCredentials credentials, string linkId, CancellationToken cancellationToken)
    {
        Verify(credentials);
        return Task.FromResult(_links[linkId]);
    }

    public Task<RazorpayPaymentLink> CancelPaymentLinkAsync(RazorpayCredentials credentials, string linkId, CancellationToken cancellationToken)
    {
        Verify(credentials);
        var link = _links[linkId];
        if (link.Status != "created")
        {
            throw new RazorpayApiException("Razorpay: Payment link cannot be cancelled.");
        }

        return Task.FromResult(_links[linkId] = link with { Status = "cancelled" });
    }

    public async Task<RazorpayOrder> CreateOrderAsync(
        RazorpayCredentials credentials,
        decimal amount,
        string currency,
        string receipt,
        IReadOnlyDictionary<string, string> notes,
        CancellationToken cancellationToken)
    {
        Verify(credentials);
        if (_orderDelays.TryGetValue(credentials.KeyId, out var delay))
        {
            await Task.Delay(delay, cancellationToken);
        }

        var order = new RazorpayOrder($"order_{NewId()}", amount, 0, currency, "created");
        _orders[order.Id] = order;
        return order;
    }

    public Task<RazorpayOrder> GetOrderAsync(RazorpayCredentials credentials, string orderId, CancellationToken cancellationToken)
    {
        Verify(credentials);
        return Task.FromResult(_orders[orderId]);
    }

    public Task<IReadOnlyList<RazorpayPayment>> GetOrderPaymentsAsync(RazorpayCredentials credentials, string orderId, CancellationToken cancellationToken)
    {
        Verify(credentials);
        return Task.FromResult<IReadOnlyList<RazorpayPayment>>(_orderPayments.TryGetValue(orderId, out var list) ? [.. list] : []);
    }

    private static void Verify(RazorpayCredentials credentials)
    {
        if (credentials.KeySecret != ValidSecret)
        {
            throw new RazorpayApiException("Razorpay did not accept the Key ID and Key Secret.");
        }
    }
}
