using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using MicroFarmManager.Api.Integrations;

namespace MicroFarmManager.IntegrationTests.Infrastructure;

/// <summary>
/// Stands in for Intuit. Each test registers its own company under a random realm id;
/// whatever the sync creates is kept per realm so tests can assert on the bodies.
/// </summary>
public sealed class FakeQuickBooksClient : IQuickBooksClient
{
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly ConcurrentDictionary<string, QuickBooksCompany> _companies = new();
    private readonly ConcurrentDictionary<string, ConcurrentQueue<Created>> _created = new();
    private readonly ConcurrentDictionary<string, byte> _accessTokens = new();
    private readonly ConcurrentDictionary<string, byte> _refreshTokens = new();
    private readonly ConcurrentDictionary<(string Realm, string Entity), byte> _failAfterSaving = new();
    private int _nextId = 100;

    public sealed record Created(string Entity, string Id, JsonElement Body);

    public static readonly QuickBooksRef SalesAccount = new("79", "Sales of Product Income");
    public static readonly QuickBooksRef ServicesAccount = new("80", "Services");
    public static readonly QuickBooksRef ZeroRated = new("7", "0% ZR");
    public static readonly QuickBooksRef StandardRated = new("8", "20.0% S");

    public ConcurrentDictionary<string, byte> Revoked { get; } = new();

    public int Refreshes;

    /// <summary>A new company with its own realm id; returns the realm id to send back from Intuit's redirect.</summary>
    public string AddCompany(string country, string currency, string name = "Green Leaf Farm LLC")
    {
        var realm = Random.Shared.NextInt64(1_000_000_000, 9_999_999_999).ToString(System.Globalization.CultureInfo.InvariantCulture);
        _companies[realm] = new QuickBooksCompany(name, country, currency);
        _created[realm] = new();
        return realm;
    }

    public IReadOnlyList<Created> CreatedIn(string realm, string entity) =>
        _created[realm].Where(c => c.Entity == entity).ToList();

    /// <summary>Simulates the farm revoking access from their Intuit account.</summary>
    public void RevokeAll()
    {
        _accessTokens.Clear();
        _refreshTokens.Clear();
    }

    public Task<QuickBooksTokens> ExchangeCodeAsync(string code, CancellationToken cancellationToken) =>
        code.StartsWith("good-", StringComparison.Ordinal)
            ? Task.FromResult(Issue())
            : throw new QuickBooksApiException("QuickBooks: invalid_grant", HttpStatusCode.BadRequest, "invalid_grant");

    public Task<QuickBooksTokens> RefreshAsync(string refreshToken, CancellationToken cancellationToken)
    {
        if (!_refreshTokens.TryRemove(refreshToken, out _))
        {
            throw new QuickBooksApiException("QuickBooks access has expired or was revoked.", HttpStatusCode.BadRequest, "invalid_grant");
        }

        Interlocked.Increment(ref Refreshes);
        return Task.FromResult(Issue());
    }

    public Task RevokeAsync(string refreshToken, CancellationToken cancellationToken)
    {
        Revoked[refreshToken] = 0;
        _refreshTokens.TryRemove(refreshToken, out _);
        return Task.CompletedTask;
    }

    public Task<QuickBooksCompany> GetCompanyAsync(QuickBooksSession session, CancellationToken cancellationToken)
    {
        Verify(session);
        return Task.FromResult(_companies[session.RealmId]);
    }

    public Task<IReadOnlyList<QuickBooksRef>> ListIncomeAccountsAsync(QuickBooksSession session, CancellationToken cancellationToken)
    {
        Verify(session);
        return Task.FromResult<IReadOnlyList<QuickBooksRef>>([ServicesAccount, SalesAccount]);
    }

    public Task<IReadOnlyList<QuickBooksRef>> ListTaxCodesAsync(QuickBooksSession session, CancellationToken cancellationToken)
    {
        Verify(session);
        return Task.FromResult<IReadOnlyList<QuickBooksRef>>([ZeroRated, StandardRated]);
    }

    public Task<string?> FindIdAsync(QuickBooksSession session, string entity, string field, string value, CancellationToken cancellationToken)
    {
        Verify(session);
        var match = _created[session.RealmId].FirstOrDefault(c =>
            c.Entity == entity && c.Body.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() == value);
        return Task.FromResult(match?.Id);
    }

    public Task<string?> FindPaymentIdAsync(QuickBooksSession session, string customerId, string referenceNumber, CancellationToken cancellationToken)
    {
        Verify(session);
        var match = _created[session.RealmId].FirstOrDefault(c =>
            c.Entity == "Payment"
            && c.Body.GetProperty("PaymentRefNum").GetString() == referenceNumber
            && c.Body.GetProperty("CustomerRef").GetProperty("value").GetString() == customerId);
        return Task.FromResult(match?.Id);
    }

    public Task<string> CreateAsync(QuickBooksSession session, string entity, object body, CancellationToken cancellationToken)
    {
        Verify(session);
        var id = Interlocked.Increment(ref _nextId).ToString(System.Globalization.CultureInfo.InvariantCulture);
        _created[session.RealmId].Enqueue(new Created(entity, id, JsonSerializer.SerializeToElement(body, Json)));
        if (_failAfterSaving.TryRemove((session.RealmId, entity), out _))
        {
            throw new QuickBooksApiException("QuickBooks could not be reached. It will be tried again shortly.");
        }

        return Task.FromResult(id);
    }

    /// <summary>The next <paramref name="entity"/> created in the company is saved, but the reply never arrives.</summary>
    public void FailAfterSaving(string realm, string entity) => _failAfterSaving[(realm, entity)] = 0;

    private QuickBooksTokens Issue()
    {
        var tokens = new QuickBooksTokens(
            $"qb-access-{Guid.NewGuid():N}", DateTimeOffset.UtcNow.AddHours(1), $"qb-refresh-{Guid.NewGuid():N}", DateTimeOffset.UtcNow.AddDays(100));
        _accessTokens[tokens.AccessToken] = 0;
        _refreshTokens[tokens.RefreshToken] = 0;
        return tokens;
    }

    private void Verify(QuickBooksSession session)
    {
        if (!_accessTokens.ContainsKey(session.AccessToken))
        {
            throw new QuickBooksApiException("QuickBooks: AuthenticationFailed", HttpStatusCode.Unauthorized, "3200");
        }

        if (!_companies.ContainsKey(session.RealmId))
        {
            throw new QuickBooksApiException("QuickBooks: company not found", HttpStatusCode.Forbidden);
        }
    }
}
