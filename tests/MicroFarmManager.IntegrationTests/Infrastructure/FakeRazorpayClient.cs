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
    private readonly ConcurrentDictionary<string, string> _receipts = new();
    private readonly ConcurrentDictionary<string, bool> _unreachable = new();
    private readonly ConcurrentDictionary<string, Func<Task>> _duringLinks = new();
    private int _failCreates;

    private static string NewId() => Guid.NewGuid().ToString("N")[..14];

    public static string NewKeyId() => "rzp_test_" + NewId();

    /// <summary>Razorpay takes this long to create orders for the key, so overlapping requests reach it together.</summary>
    public void SlowOrders(string keyId, TimeSpan delay) => _orderDelays[keyId] = delay;

    /// <summary>Something else happens while Razorpay is making this key's next link.</summary>
    public void DuringNextLink(string keyId, Func<Task> happens) => _duringLinks[keyId] = happens;

    /// <summary>Every link made for one of our orders, whatever became of it.</summary>
    public IEnumerable<RazorpayPaymentLink> LinksFor(Guid orderId) =>
        _linkRequests.Where(r => r.Value.Notes["order_id"] == orderId.ToString()).Select(r => _links[r.Key]);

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

    /// <summary>The customer authenticated, and the payment is not captured yet.</summary>
    public void AuthorizeOrder(string orderId)
    {
        var order = _orders[orderId];
        _orders[orderId] = order with { Status = "attempted" };
        _orderPayments.GetOrAdd(orderId, _ => []).Add(
            new RazorpayPayment($"pay_{NewId()}", order.Amount, order.Currency, "authorized", "upi", 0m, orderId));
    }

    /// <summary>A capture for less than the order. The plan must not start.</summary>
    public RazorpayPayment PayOrderShort(string orderId)
    {
        var order = _orders[orderId];
        var paid = Math.Max(1m, order.Amount - 1m);
        var payment = new RazorpayPayment($"pay_{NewId()}", paid, order.Currency, "captured", "upi", 0m, orderId);
        _orders[orderId] = order with { Status = "paid", AmountPaid = paid };
        _orderPayments.GetOrAdd(orderId, _ => []).Add(payment);
        return payment;
    }

    public void FailNextOrder() => _failCreates++;

    /// <summary>Razorpay stops answering questions about orders for this key.</summary>
    public void GoAway(string keyId) => _unreachable[keyId] = true;

    /// <summary>An order in the same Razorpay account that this app didn't save: another shop's, or one still on its way.</summary>
    public string AddOrder(decimal amount, string? receipt = null, Guid? ourOrderId = null)
    {
        var order = new RazorpayOrder($"order_{NewId()}", amount, amount, "INR", "paid", receipt, ourOrderId);
        _orders[order.Id] = order;
        return order.Id;
    }

    public Task VerifyKeysAsync(RazorpayCredentials credentials, CancellationToken cancellationToken) =>
        credentials.KeySecret == ValidSecret
            ? Task.CompletedTask
            : throw new RazorpayApiException("Razorpay did not accept the Key ID and Key Secret.");

    public async Task<RazorpayPaymentLink> CreatePaymentLinkAsync(RazorpayCredentials credentials, RazorpayLinkRequest request, CancellationToken cancellationToken)
    {
        Verify(credentials);
        if (_duringLinks.TryRemove(credentials.KeyId, out var happens))
        {
            await happens();
        }

        var id = $"plink_{NewId()}";
        var link = new RazorpayPaymentLink(id, $"https://rzp.io/i/{id}", "created", request.Amount, 0, request.Currency, request.ExpiresAt, []);
        _links[id] = link;
        _linkRequests[id] = request;
        return link;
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
        CancellationToken cancellationToken,
        string? capture = null)
    {
        Verify(credentials);
        if (_failCreates > 0)
        {
            _failCreates--;
            throw new RazorpayApiException("Razorpay could not create the order.");
        }

        if (_orderDelays.TryGetValue(credentials.KeyId, out var delay))
        {
            await Task.Delay(delay, cancellationToken);
        }

        var receiptKey = credentials.KeyId + ":" + receipt;
        if (_receipts.TryGetValue(receiptKey, out var existing) && _orders.TryGetValue(existing, out var prior))
        {
            return prior;
        }

        var order = new RazorpayOrder(
            $"order_{NewId()}", amount, 0, currency, "created", receipt, Guid.TryParse(notes.GetValueOrDefault("order_id"), out var ours) ? ours : null);
        _orders[order.Id] = order;
        _receipts[receiptKey] = order.Id;
        return order;
    }

    public Task<RazorpayOrder> GetOrderAsync(RazorpayCredentials credentials, string orderId, CancellationToken cancellationToken)
    {
        Verify(credentials);
        return _unreachable.ContainsKey(credentials.KeyId)
            ? throw new RazorpayApiException("Razorpay could not be reached. Try again in a moment.")
            : _orders.TryGetValue(orderId, out var order)
                ? Task.FromResult(order)
                : throw new RazorpayApiException("Razorpay: The id provided does not exist", System.Net.HttpStatusCode.BadRequest);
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
