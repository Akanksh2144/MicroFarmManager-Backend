using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using MicroFarmManager.Api.Integrations;

namespace MicroFarmManager.IntegrationTests.Infrastructure;

/// <summary>
/// Stands in for Zoho. Each test registers a Zoho account with its organizations; the
/// sign-in code "good-{account}-…" signs in as that account. Whatever the sync creates is
/// kept per organization so tests can assert on the bodies.
/// </summary>
public sealed class FakeZohoBooksClient : IZohoBooksClient
{
    public const string ApiDomain = "https://www.zohoapis.in";

    public static readonly ZohoTax Gst0 = new("9000", "GST0", 0m, "tax_group", null);
    public static readonly ZohoTax Gst5 = new("9005", "GST5", 5m, "tax_group", null);
    public static readonly ZohoTax Igst0 = new("9100", "IGST0", 0m, "tax", "igst");
    public static readonly ZohoTax Igst5 = new("9105", "IGST5", 5m, "tax", "igst");
    public static readonly ZohoTax Cgst25 = new("9202", "CGST2.5", 2.5m, "tax", "cgst");
    public static readonly ZohoTax Vat5 = new("8005", "VAT 5%", 5m, "tax", null);

    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly ConcurrentDictionary<string, ConcurrentQueue<string>> _accounts = new();
    private readonly ConcurrentDictionary<string, (ZohoOrganization Organization, bool Gst)> _organizations = new();
    private readonly ConcurrentDictionary<string, ConcurrentQueue<Created>> _created = new();
    private readonly ConcurrentDictionary<string, byte> _sent = new();
    private readonly ConcurrentDictionary<string, string> _accessTokens = new();
    private readonly ConcurrentDictionary<string, string> _refreshTokens = new();
    private int _nextId = 5000;

    public sealed record Created(string Entity, string Id, JsonElement Body);

    public ConcurrentDictionary<string, byte> Revoked { get; } = new();

    public int Refreshes;

    /// <summary>The accounts server of the last token exchange or refresh.</summary>
    public string? LastAccountsServer { get; private set; }

    public string AddAccount()
    {
        var account = "a" + Random.Shared.NextInt64(1_000_000_000, 9_999_999_999).ToString(CultureInfo.InvariantCulture);
        _accounts[account] = new();
        return account;
    }

    /// <summary>A new organization in the account; returns its id.</summary>
    public string AddOrganization(string account, string name, string currency, bool gst, bool isDefault = false)
    {
        var id = Random.Shared.NextInt64(10_000_000_000, 99_999_999_999).ToString(CultureInfo.InvariantCulture);
        _organizations[id] = (new ZohoOrganization(id, name, currency, isDefault), gst);
        _created[id] = new();
        _accounts[account].Enqueue(id);
        return id;
    }

    public IReadOnlyList<Created> CreatedIn(string organizationId, string entity) =>
        _created[organizationId].Where(c => c.Entity == entity).ToList();

    public bool IsSent(string invoiceId) => _sent.ContainsKey(invoiceId);

    /// <summary>Simulates the farm revoking access from their Zoho account.</summary>
    public void RevokeAll()
    {
        _accessTokens.Clear();
        _refreshTokens.Clear();
    }

    public Task<ZohoTokens> ExchangeCodeAsync(string accountsServer, string code, CancellationToken cancellationToken)
    {
        LastAccountsServer = accountsServer;
        if (code.Split('-') is not ["good", var account, ..] || !_accounts.ContainsKey(account))
        {
            throw new ZohoApiException("Zoho rejected the sign-in or access was revoked.", HttpStatusCode.OK, "invalid_code");
        }

        var refresh = $"zoho-refresh-{Guid.NewGuid():N}";
        _refreshTokens[refresh] = account;
        return Task.FromResult(Issue(account) with { RefreshToken = refresh });
    }

    public Task<ZohoTokens> RefreshAsync(string accountsServer, string refreshToken, CancellationToken cancellationToken)
    {
        LastAccountsServer = accountsServer;
        if (!_refreshTokens.TryGetValue(refreshToken, out var account))
        {
            throw new ZohoApiException("Zoho rejected the sign-in or access was revoked.", HttpStatusCode.OK, "invalid_code");
        }

        Interlocked.Increment(ref Refreshes);
        return Task.FromResult(Issue(account));
    }

    public Task RevokeAsync(string accountsServer, string refreshToken, CancellationToken cancellationToken)
    {
        Revoked[refreshToken] = 0;
        _refreshTokens.TryRemove(refreshToken, out _);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ZohoOrganization>> ListOrganizationsAsync(ZohoSession session, CancellationToken cancellationToken)
    {
        var account = Verify(session);
        return Task.FromResult<IReadOnlyList<ZohoOrganization>>(_accounts[account].Select(id => _organizations[id].Organization).ToList());
    }

    public Task<IReadOnlyList<ZohoTax>> ListTaxesAsync(ZohoSession session, CancellationToken cancellationToken)
    {
        Verify(session);
        return Task.FromResult<IReadOnlyList<ZohoTax>>(_organizations[session.OrganizationId!].Gst ? [Gst0, Igst0, Cgst25, Gst5, Igst5] : [Vat5]);
    }

    public Task<ZohoFound?> FindAsync(ZohoSession session, string entity, string field, string value, CancellationToken cancellationToken)
    {
        Verify(session);
        var match = _created[session.OrganizationId!].FirstOrDefault(c =>
            c.Entity == entity && c.Body.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String
            && string.Equals(v.GetString(), value, StringComparison.OrdinalIgnoreCase));
        return Task.FromResult(match is null ? null : new ZohoFound(match.Id, entity == "invoices" ? (IsSent(match.Id) ? "sent" : "draft") : null));
    }

    public Task<string> CreateAsync(ZohoSession session, string entity, object body, CancellationToken cancellationToken)
    {
        Verify(session);
        var id = Interlocked.Increment(ref _nextId).ToString(CultureInfo.InvariantCulture);
        _created[session.OrganizationId!].Enqueue(new Created(entity, id, JsonSerializer.SerializeToElement(body, Json)));
        return Task.FromResult(id);
    }

    public Task MarkInvoiceSentAsync(ZohoSession session, string invoiceId, CancellationToken cancellationToken)
    {
        Verify(session);
        _sent[invoiceId] = 0;
        return Task.CompletedTask;
    }

    private ZohoTokens Issue(string account)
    {
        var access = $"zoho-access-{Guid.NewGuid():N}";
        _accessTokens[access] = account;
        return new ZohoTokens(access, DateTimeOffset.UtcNow.AddHours(1), null, ApiDomain);
    }

    private string Verify(ZohoSession session)
    {
        if (session.ApiDomain != ApiDomain || !_accessTokens.TryGetValue(session.AccessToken, out var account))
        {
            throw new ZohoApiException("Zoho Books access has expired or was revoked.", HttpStatusCode.Unauthorized, "57");
        }

        if (session.OrganizationId is { } org && !_accounts[account].Contains(org))
        {
            throw new ZohoApiException("You are not authorized to access this organization.", HttpStatusCode.Forbidden, "6041");
        }

        return account;
    }
}
