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
    private readonly ConcurrentDictionary<string, bool> _inAnotherAccount = new();
    private readonly ConcurrentDictionary<string, Func<Task>> _duringLinks = new();
    private readonly ConcurrentDictionary<string, decimal> _captured = new();
    private readonly ConcurrentDictionary<string, List<RazorpayRefund>> _refunds = new();
    private readonly ConcurrentDictionary<string, ConcurrentQueue<RefundAnswer>> _refundAnswers = new();
    private readonly ConcurrentDictionary<string, RazorpayQr> _qrs = new();
    private readonly ConcurrentDictionary<string, RazorpayQrRequest> _qrRequests = new();
    private readonly ConcurrentDictionary<string, List<RazorpayPayment>> _qrPayments = new();
    private readonly ConcurrentDictionary<string, bool> _noQrs = new();
    private int _failCreates;

    /// <summary>What Razorpay does with a refund it's asked for.</summary>
    public enum RefundAnswer
    {
        /// <summary>The money has gone back. It's what happens when a test says nothing.</summary>
        Done,
        OnItsWay,
        Refuse,

        /// <summary>The connection dropped before Razorpay got it.</summary>
        NeverArrives,

        /// <summary>Razorpay made it, and the connection dropped before it could say so.</summary>
        AnswerLost,

        /// <summary>It's still busy with the same request.</summary>
        Busy,

        /// <summary>It made the refund, and then says it already has one with this number.</summary>
        AlreadyThere,
    }

    private static string NewId() => Guid.NewGuid().ToString("N")[..14];

    public static string NewKeyId() => "rzp_test_" + NewId();

    /// <summary>Razorpay takes this long to create orders for the key, so overlapping requests reach it together.</summary>
    public void SlowOrders(string keyId, TimeSpan delay) => _orderDelays[keyId] = delay;

    /// <summary>Something else happens while Razorpay is making this key's next link.</summary>
    public void DuringNextLink(string keyId, Func<Task> happens) => _duringLinks[keyId] = happens;

    /// <summary>Every link made for one of our orders, whatever became of it.</summary>
    public IEnumerable<RazorpayPaymentLink> LinksFor(Guid orderId) =>
        _linkRequests.Where(r => r.Value.Notes["order_id"] == orderId.ToString()).Select(r => _links[r.Key]);

    /// <summary>What happens to this key's next refunds, one after another.</summary>
    public void NextRefunds(string keyId, params RefundAnswer[] answers) =>
        _refundAnswers[keyId] = new ConcurrentQueue<RefundAnswer>(answers);

    /// <summary>Every refund Razorpay made on a payment.</summary>
    public IReadOnlyList<RazorpayRefund> RefundsOf(string paymentId)
    {
        var refunds = _refunds.GetOrAdd(paymentId, _ => []);
        lock (refunds)
        {
            return [.. refunds];
        }
    }

    /// <summary>Someone makes it on Razorpay's own site.</summary>
    public RazorpayRefund RefundOnTheirSite(string paymentId, decimal amount) => MakeRefund(paymentId, amount, null, "processed");

    /// <summary>Razorpay finishes a refund that was on its way.</summary>
    public RazorpayRefund FinishRefund(string refundId, string status)
    {
        var refunds = _refunds.Values.Single(all => all.Exists(r => r.Id == refundId));
        lock (refunds)
        {
            var at = refunds.FindIndex(r => r.Id == refundId);
            return refunds[at] = refunds[at] with { Status = status };
        }
    }

    public RazorpayLinkRequest LinkRequest(string linkId) => _linkRequests[linkId];

    public RazorpayOrder Order(string orderId) => _orders[orderId];

    /// <summary>The customer pays the whole link.</summary>
    public RazorpayPayment PayLink(string linkId, string method = "upi")
    {
        var link = _links[linkId];
        var payment = new RazorpayPayment($"pay_{NewId()}", link.Amount, link.Currency, "captured", method, 2.36m, null);
        _links[linkId] = link with { Status = "paid", AmountPaid = link.Amount, Payments = [.. link.Payments, payment] };
        _captured[payment.Id] = payment.Amount;
        return payment;
    }

    public RazorpayPayment PayOrder(string orderId, string method = "card")
    {
        var order = _orders[orderId];
        var payment = new RazorpayPayment($"pay_{NewId()}", order.Amount, order.Currency, "captured", method, 4.72m, orderId);
        _orders[orderId] = order with { Status = "paid", AmountPaid = order.Amount };
        _orderPayments.GetOrAdd(orderId, _ => []).Add(payment);
        _captured[payment.Id] = payment.Amount;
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

    public void ComeBack(string keyId) => _unreachable.TryRemove(keyId, out _);

    /// <summary>The brand uses a new account now, and this payment stayed in the old one.</summary>
    public void LeaveBehind(string paymentId) => _inAnotherAccount[paymentId] = true;

    /// <summary>An order in the same Razorpay account that this app didn't save: another shop's, or one still on its way.</summary>
    public string AddOrder(decimal amount, string? receipt = null, Guid? ourOrderId = null)
    {
        var order = new RazorpayOrder($"order_{NewId()}", amount, amount, "INR", "paid", receipt, ourOrderId);
        _orders[order.Id] = order;
        return order.Id;
    }

    /// <summary>Razorpay hasn't switched QR codes on for this account.</summary>
    public void SwitchQrsOff(string keyId) => _noQrs[keyId] = true;

    /// <summary>Razorpay's own numbers for the QRs made for a sale, and what was asked for.</summary>
    public IReadOnlyList<(string Id, RazorpayQrRequest Asked, string Status)> QrsFor(Guid saleId) =>
        [.. _qrRequests.Where(r => r.Value.Notes["pos_sale"] == saleId.ToString()).Select(r => (r.Key, r.Value, _qrs[r.Key].Status))];

    /// <summary>The customer pays a QR. Someone who had it open already can still finish after it's closed.</summary>
    public RazorpayPayment PayQr(string qrId)
    {
        var payment = new RazorpayPayment($"pay_{NewId()}", _qrRequests[qrId].Amount, "INR", "captured", "upi", 1.18m, null);
        _captured[payment.Id] = payment.Amount;
        _qrPayments.GetOrAdd(qrId, _ => []).Add(payment);
        _qrs[qrId] = _qrs[qrId] with { Status = "closed" };
        return payment;
    }

    public Task<RazorpayQr> CreateQrAsync(RazorpayCredentials credentials, RazorpayQrRequest request, CancellationToken cancellationToken)
    {
        Reach(credentials);
        if (_noQrs.ContainsKey(credentials.KeyId))
        {
            throw new RazorpayApiException("Razorpay: The requested URL was not found on the server.", System.Net.HttpStatusCode.BadRequest);
        }

        var id = $"qr_{NewId()}";
        _qrRequests[id] = request;
        return Task.FromResult(_qrs[id] = new RazorpayQr(
            id, $"upi://pay?pa={id}@rzp&am={request.Amount}", $"https://rzp.io/i/{id}", "active", request.ExpiresAt));
    }

    public Task CloseQrAsync(RazorpayCredentials credentials, string qrId, CancellationToken cancellationToken)
    {
        Reach(credentials);
        if (_qrs[qrId].Status == "closed")
        {
            throw new RazorpayApiException("Razorpay: This QR code is already closed.", System.Net.HttpStatusCode.BadRequest);
        }

        _qrs[qrId] = _qrs[qrId] with { Status = "closed" };
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RazorpayPayment>> GetQrPaymentsAsync(RazorpayCredentials credentials, string qrId, CancellationToken cancellationToken)
    {
        Reach(credentials);
        return Task.FromResult<IReadOnlyList<RazorpayPayment>>(_qrPayments.TryGetValue(qrId, out var paid) ? [.. paid] : []);
    }

    private void Reach(RazorpayCredentials credentials)
    {
        Verify(credentials);
        if (_unreachable.ContainsKey(credentials.KeyId))
        {
            throw new RazorpayApiException("Razorpay could not be reached. Try again in a moment.");
        }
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

    public async Task<RazorpayRefund> CreateRefundAsync(
        RazorpayCredentials credentials, string paymentId, decimal amount, Guid ourId, Guid orderId, CancellationToken cancellationToken)
    {
        Verify(credentials);
        await Task.Yield();
        var answer = _refundAnswers.TryGetValue(credentials.KeyId, out var next) && next.TryDequeue(out var said) ? said : RefundAnswer.Done;
        switch (answer)
        {
            case RefundAnswer.NeverArrives:
                throw new RazorpayApiException("Razorpay could not be reached. Try again in a moment.");
            case RefundAnswer.Refuse:
                throw new RazorpayApiException(
                    "Razorpay: Your account does not have enough balance to carry out the refund operation.", System.Net.HttpStatusCode.BadRequest);
            case RefundAnswer.Busy:
                throw new RazorpayApiException(
                    "Razorpay: Request failed because another payment operation is in progress", System.Net.HttpStatusCode.BadRequest);
        }

        var refund = MakeRefund(paymentId, amount, ourId, answer == RefundAnswer.OnItsWay ? "pending" : "processed");
        return answer switch
        {
            RefundAnswer.AnswerLost => throw new RazorpayApiException("Razorpay could not be reached. Try again in a moment."),
            RefundAnswer.AlreadyThere => throw new RazorpayApiException(
                "Razorpay: Duplicate receipt found for this refund request", System.Net.HttpStatusCode.BadRequest),
            _ => refund,
        };
    }

    public Task<RazorpayRefund> GetRefundAsync(RazorpayCredentials credentials, string refundId, CancellationToken cancellationToken)
    {
        Verify(credentials);
        return Task.FromResult(_refunds.Keys.SelectMany(RefundsOf).Single(r => r.Id == refundId));
    }

    public Task<IReadOnlyList<RazorpayRefund>> GetPaymentRefundsAsync(
        RazorpayCredentials credentials, string paymentId, CancellationToken cancellationToken)
    {
        Verify(credentials);
        return _unreachable.ContainsKey(credentials.KeyId)
            ? throw new RazorpayApiException("Razorpay could not be reached. Try again in a moment.")
            : _inAnotherAccount.ContainsKey(paymentId)
                ? throw new RazorpayApiException("Razorpay: The id provided does not exist", System.Net.HttpStatusCode.BadRequest)
                : Task.FromResult(RefundsOf(paymentId));
    }

    /// <summary>The same number asks for the same refund, and nobody gets back more than they paid.</summary>
    private RazorpayRefund MakeRefund(string paymentId, decimal amount, Guid? ourId, string status)
    {
        var refunds = _refunds.GetOrAdd(paymentId, _ => []);
        lock (refunds)
        {
            var receipt = ourId?.ToString("N");
            if (receipt is not null && refunds.Find(r => r.Receipt == receipt) is { } made)
            {
                return made.Amount == amount
                    ? made
                    : throw new RazorpayApiException("Razorpay: Different request body sent for the same key", System.Net.HttpStatusCode.Conflict);
            }

            if (amount < 1m || refunds.Where(r => r.Status != "failed").Sum(r => r.Amount) + amount > _captured[paymentId])
            {
                throw new RazorpayApiException(
                    "Razorpay: The total refund amount is greater than the refund payment amount", System.Net.HttpStatusCode.BadRequest);
            }

            var refund = new RazorpayRefund($"rfnd_{NewId()}", paymentId, amount, status, receipt);
            refunds.Add(refund);
            return refund;
        }
    }

    private static void Verify(RazorpayCredentials credentials)
    {
        if (credentials.KeySecret != ValidSecret)
        {
            throw new RazorpayApiException("Razorpay did not accept the Key ID and Key Secret.");
        }
    }
}
