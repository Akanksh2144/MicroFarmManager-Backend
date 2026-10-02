using System.Collections.Concurrent;
using MicroFarmManager.Api.Integrations;

namespace MicroFarmManager.IntegrationTests.Infrastructure;

/// <summary>Stands in for Stripe; each test connects with its own secret key, which maps to its own account.</summary>
public sealed class FakeStripeClient : IStripeClient
{
    private readonly ConcurrentDictionary<string, StripeCheckoutSession> _sessions = new();
    private readonly ConcurrentDictionary<string, StripeCheckoutRequest> _requests = new();
    private readonly ConcurrentDictionary<string, string> _endpointSecrets = new();
    private readonly ConcurrentDictionary<string, string> _endpointUrls = new();

    private static string NewId() => Guid.NewGuid().ToString("N")[..16];

    /// <summary>A valid key; the account id is derived from it, so the same key always means the same account.</summary>
    public static string NewSecretKey() => "sk_test_" + NewId();

    public static string AccountFor(string secretKey) => "acct_" + secretKey[^16..];

    public ConcurrentDictionary<string, string> DeletedEndpoints { get; } = new();

    public StripeCheckoutRequest Request(string sessionId) => _requests[sessionId];

    public StripeCheckoutSession Session(string sessionId) => _sessions[sessionId];

    public string EndpointSecret(string endpointId) => _endpointSecrets[endpointId];

    public string EndpointUrl(string endpointId) => _endpointUrls[endpointId];

    /// <summary>The customer pays the whole session by card.</summary>
    public StripeCheckoutSession Pay(string sessionId) =>
        _sessions[sessionId] = _sessions[sessionId] with { Status = "complete", PaymentStatus = "paid", PaymentIntentId = $"pi_{NewId()}" };

    public Task<StripeAccount> GetAccountAsync(string secretKey, CancellationToken cancellationToken)
    {
        Verify(secretKey);
        return Task.FromResult(new StripeAccount(AccountFor(secretKey), "Green Leaf Farm"));
    }

    public Task<StripeWebhookEndpoint> CreateWebhookEndpointAsync(
        string secretKey,
        string url,
        IReadOnlyList<string> events,
        IReadOnlyDictionary<string, string> metadata,
        CancellationToken cancellationToken)
    {
        Verify(secretKey);
        var endpoint = new StripeWebhookEndpoint($"we_{NewId()}", $"whsec_{NewId()}");
        _endpointSecrets[endpoint.Id] = endpoint.Secret;
        _endpointUrls[endpoint.Id] = url;
        return Task.FromResult(endpoint);
    }

    public Task DeleteWebhookEndpointAsync(string secretKey, string endpointId, CancellationToken cancellationToken)
    {
        Verify(secretKey);
        DeletedEndpoints[endpointId] = secretKey;
        return Task.CompletedTask;
    }

    public Task<StripeCheckoutSession> CreateCheckoutSessionAsync(
        StripeCredentials credentials,
        StripeCheckoutRequest request,
        CancellationToken cancellationToken)
    {
        Verify(credentials.SecretKey);
        var id = $"cs_test_{NewId()}";
        var session = new StripeCheckoutSession(
            id,
            $"https://checkout.stripe.com/c/pay/{id}",
            "open",
            "unpaid",
            request.Amount,
            request.Currency.ToUpperInvariant(),
            null,
            ["card"],
            request.ExpiresAt);
        _sessions[id] = session;
        _requests[id] = request;
        return Task.FromResult(session);
    }

    public Task<StripeCheckoutSession> GetCheckoutSessionAsync(StripeCredentials credentials, string sessionId, CancellationToken cancellationToken)
    {
        Verify(credentials.SecretKey);
        return Task.FromResult(_sessions[sessionId]);
    }

    public Task<StripeCheckoutSession> ExpireCheckoutSessionAsync(StripeCredentials credentials, string sessionId, CancellationToken cancellationToken)
    {
        Verify(credentials.SecretKey);
        var session = _sessions[sessionId];
        if (session.Status != "open")
        {
            throw new StripeApiException("Stripe: Only Checkout Sessions with a status of open can be expired.");
        }

        return Task.FromResult(_sessions[sessionId] = session with { Status = "expired" });
    }

    private static void Verify(string secretKey)
    {
        if (!secretKey.StartsWith("sk_test_", StringComparison.Ordinal) || secretKey.Length != 24)
        {
            throw new StripeApiException("Stripe did not accept the secret key.");
        }
    }
}
