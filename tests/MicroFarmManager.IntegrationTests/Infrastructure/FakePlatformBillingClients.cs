using MicroFarmManager.Api.Integrations;

namespace MicroFarmManager.IntegrationTests.Infrastructure;

public sealed class FakePlatformRazorpayClient : IPlatformRazorpayClient
{
    public Task<PlatformRazorpayCustomer> CreateCustomerAsync(
        string name, string? email, IReadOnlyDictionary<string, string> notes, CancellationToken cancellationToken) =>
        Task.FromResult(new PlatformRazorpayCustomer("cust_test"));

    public Task<PlatformRazorpaySubscription> CreateSubscriptionAsync(
        string planId, string? notifyEmail, int totalCount, IReadOnlyDictionary<string, string> notes, CancellationToken cancellationToken) =>
        Task.FromResult(new PlatformRazorpaySubscription("sub_test", "created", "https://rzp.io/i/sub_test"));

    public Task CancelSubscriptionAsync(string subscriptionId, bool atCycleEnd, CancellationToken cancellationToken) =>
        Task.CompletedTask;
}

public sealed class FakeDodoPaymentsClient : IDodoPaymentsClient
{
    public Task<string> CreateCheckoutSessionAsync(DodoCheckoutRequest request, CancellationToken cancellationToken) =>
        Task.FromResult("https://test.dodopayments.com/checkout/sess_test");

    public Task CancelSubscriptionAsync(string subscriptionId, bool atPeriodEnd, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    public Task<string> CreateCustomerPortalAsync(string customerId, string? returnUrl, CancellationToken cancellationToken) =>
        Task.FromResult("https://test.dodopayments.com/portal/sess_test");
}
