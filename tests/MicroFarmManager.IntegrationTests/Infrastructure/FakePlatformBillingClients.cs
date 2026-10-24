using MicroFarmManager.Api.Integrations;

namespace MicroFarmManager.IntegrationTests.Infrastructure;

public sealed class FakePlatformRazorpayClient : IPlatformRazorpayClient
{
    public string? LastOfferId { get; private set; }

    public Task<PlatformRazorpayCustomer> CreateCustomerAsync(
        string name, string? email, IReadOnlyDictionary<string, string> notes, CancellationToken cancellationToken) =>
        Task.FromResult(new PlatformRazorpayCustomer("cust_test"));

    public Task<PlatformRazorpaySubscription> CreateSubscriptionAsync(
        string planId,
        string? notifyEmail,
        int totalCount,
        IReadOnlyDictionary<string, string> notes,
        CancellationToken cancellationToken,
        string? offerId = null)
    {
        LastOfferId = offerId;
        return Task.FromResult(new PlatformRazorpaySubscription("sub_test", "created", "https://rzp.io/i/sub_test"));
    }

    public Task CancelSubscriptionAsync(string subscriptionId, bool atCycleEnd, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    public Task<string?> FindOfferIdByCouponAsync(string code, CancellationToken cancellationToken)
    {
        if (code.Contains("INVALID", StringComparison.OrdinalIgnoreCase)
            || code.Contains("NOPE", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult<string?>(null);
        }

        return Task.FromResult<string?>("offer_test");
    }

    public Task ApplyOfferAsync(string subscriptionId, string offerId, CancellationToken cancellationToken)
    {
        LastOfferId = offerId;
        return Task.CompletedTask;
    }
}

public sealed class FakeDodoPaymentsClient : IDodoPaymentsClient
{
    public DodoCheckoutRequest? LastCheckout { get; private set; }
    public string? LastDiscountCode { get; private set; }

    public Task<string> CreateCheckoutSessionAsync(DodoCheckoutRequest request, CancellationToken cancellationToken)
    {
        LastCheckout = request;
        return Task.FromResult("https://test.dodopayments.com/checkout/sess_test");
    }

    public Task CancelSubscriptionAsync(string subscriptionId, bool atPeriodEnd, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    public Task<string> CreateCustomerPortalAsync(string customerId, string? returnUrl, CancellationToken cancellationToken) =>
        Task.FromResult("https://test.dodopayments.com/portal/sess_test");

    public Task<DodoDiscount?> RetrieveDiscountByCodeAsync(string code, CancellationToken cancellationToken)
    {
        if (code.Contains("INVALID", StringComparison.OrdinalIgnoreCase)
            || code.Contains("NOPE", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult<DodoDiscount?>(null);
        }

        IReadOnlyList<string> restricted = code.Contains("SCALE", StringComparison.OrdinalIgnoreCase)
            ? ["pdt_scale"]
            : [];
        return Task.FromResult<DodoDiscount?>(new DodoDiscount(code, "dsc_test", restricted, 12));
    }

    public Task<string?> GetSubscriptionProductIdAsync(string subscriptionId, CancellationToken cancellationToken) =>
        Task.FromResult<string?>("pdt_commercial");

    public Task ApplyDiscountAsync(string subscriptionId, string productId, string code, CancellationToken cancellationToken)
    {
        LastDiscountCode = code;
        return Task.CompletedTask;
    }
}
