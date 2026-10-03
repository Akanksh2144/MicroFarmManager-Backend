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
/// kept per organization so tests can assert on the bodies. Invoices are totalled the way
/// Zoho does it, rounding each line's CGST and SGST separately.
/// </summary>
public sealed class FakeZohoBooksClient : IZohoBooksClient
{
    public const string ApiDomain = "https://www.zohoapis.in";

    public static readonly ZohoTax Gst0 = new("9000", "GST0", 0m, "tax_group", null);
    public static readonly ZohoTax Gst5 = new("9005", "GST5", 5m, "tax_group", null);
    public static readonly ZohoTax Gst18 = new("9018", "GST18", 18m, "tax_group", null);
    public static readonly ZohoTax Igst0 = new("9100", "IGST0", 0m, "tax", "igst");
    public static readonly ZohoTax Igst5 = new("9105", "IGST5", 5m, "tax", "igst");
    public static readonly ZohoTax Igst18 = new("9118", "IGST18", 18m, "tax", "igst");
    public static readonly ZohoTax Cgst25 = new("9202", "CGST2.5", 2.5m, "tax", "cgst");
    public static readonly ZohoTax Vat5 = new("8005", "VAT 5%", 5m, "tax", null);

    private static readonly ZohoTax[] GstTaxes = [Gst0, Igst0, Cgst25, Gst5, Igst5, Gst18, Igst18];
    private static readonly Dictionary<string, ZohoTax> TaxesById = GstTaxes.Append(Vat5).ToDictionary(t => t.Id);

    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly ConcurrentDictionary<string, ConcurrentQueue<string>> _accounts = new();
    private readonly ConcurrentDictionary<string, (ZohoOrganization Organization, bool Gst)> _organizations = new();
    private readonly ConcurrentDictionary<string, ConcurrentQueue<Created>> _created = new();
    private readonly ConcurrentDictionary<string, byte> _sent = new();
    private readonly ConcurrentDictionary<string, string> _accessTokens = new();
    private readonly ConcurrentDictionary<string, string> _refreshTokens = new();
    private readonly ConcurrentDictionary<(string Organization, string Entity), byte> _denied = new();
    private readonly ConcurrentDictionary<(string Organization, string Entity), byte> _failAfterSaving = new();
    private readonly ConcurrentDictionary<string, string> _refreshErrors = new();
    private int _nextId = 5000;

    public sealed record Created(string Entity, string Id, JsonElement Body)
    {
        /// <summary>The latest body: an invoice's is replaced when the sync updates it.</summary>
        public JsonElement Body { get; set; } = Body;
    }

    public ConcurrentDictionary<string, byte> Revoked { get; } = new();

    public int Refreshes;

    public int InvoiceUpdates;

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

    /// <summary>Simulates Zoho invalidating issued access tokens early; refresh tokens keep working.</summary>
    public void InvalidateAccessTokens() => _accessTokens.Clear();

    /// <summary>The Zoho user's role can't read or create <paramref name="entity"/> in the organization: 401, code 57.</summary>
    public void Deny(string organizationId, string entity) => _denied[(organizationId, entity)] = 0;

    public void Allow(string organizationId, string entity) => _denied.TryRemove((organizationId, entity), out _);

    /// <summary>The next <paramref name="entity"/> created in the organization is saved, but the reply never arrives.</summary>
    public void FailAfterSaving(string organizationId, string entity) => _failAfterSaving[(organizationId, entity)] = 0;

    /// <summary>A payment the farm recorded in Zoho Books itself, against one of the sync's invoices.</summary>
    public void RecordPayment(string organizationId, string invoiceId, decimal amount, string reference)
    {
        var invoice = _created[organizationId].Single(c => c.Entity == "invoices" && c.Id == invoiceId);
        var body = new
        {
            customer_id = invoice.Body.Text("customer_id"),
            amount,
            reference_number = reference,
            invoices = new[] { new { invoice_id = invoiceId, amount_applied = amount } },
        };
        var id = Interlocked.Increment(ref _nextId).ToString(CultureInfo.InvariantCulture);
        _created[organizationId].Enqueue(new Created("customerpayments", id, JsonSerializer.SerializeToElement(body, Json)));
    }

    /// <summary>The accounts server answers refreshes for the account with an OAuth error such as invalid_client.</summary>
    public void FailRefreshes(string account, string? error)
    {
        if (error is null)
        {
            _refreshErrors.TryRemove(account, out _);
        }
        else
        {
            _refreshErrors[account] = error;
        }
    }

    public Task<ZohoTokens> ExchangeCodeAsync(string accountsServer, string code, CancellationToken cancellationToken)
    {
        LastAccountsServer = accountsServer;
        if (code.Split('-') is not ["good", var account, ..] || !_accounts.ContainsKey(account))
        {
            throw new ZohoApiException("Zoho rejected the sign-in or access was revoked.", HttpStatusCode.OK, "invalid_code", token: true);
        }

        var refresh = $"zoho-refresh-{Guid.NewGuid():N}";
        _refreshTokens[refresh] = account;
        return Task.FromResult(Issue(account) with { RefreshToken = refresh });
    }

    public Task<ZohoTokens> RefreshAsync(string accountsServer, string refreshToken, CancellationToken cancellationToken)
    {
        LastAccountsServer = accountsServer;
        Interlocked.Increment(ref Refreshes);
        if (!_refreshTokens.TryGetValue(refreshToken, out var account))
        {
            throw new ZohoApiException("Zoho rejected the sign-in or access was revoked.", HttpStatusCode.OK, "invalid_code", token: true);
        }

        if (_refreshErrors.TryGetValue(account, out var error))
        {
            throw new ZohoApiException($"Zoho rejected the request ({error}).", HttpStatusCode.OK, error, token: true);
        }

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
        return Task.FromResult<IReadOnlyList<ZohoTax>>(_organizations[session.OrganizationId!].Gst ? GstTaxes : [Vat5]);
    }

    public Task<ZohoFound?> FindAsync(ZohoSession session, string entity, string field, string value, CancellationToken cancellationToken)
    {
        Verify(session, entity);
        var match = _created[session.OrganizationId!].FirstOrDefault(c =>
            c.Entity == entity && c.Body.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String
            && string.Equals(v.GetString(), value, StringComparison.OrdinalIgnoreCase));
        return Task.FromResult(match is null ? null : new ZohoFound(match.Id, entity == "invoices" ? (IsSent(match.Id) ? "sent" : "draft") : null));
    }

    public Task<string> CreateAsync(ZohoSession session, string entity, object body, CancellationToken cancellationToken)
    {
        Verify(session, entity);
        var id = Interlocked.Increment(ref _nextId).ToString(CultureInfo.InvariantCulture);
        _created[session.OrganizationId!].Enqueue(new Created(entity, id, JsonSerializer.SerializeToElement(body, Json)));
        if (_failAfterSaving.TryRemove((session.OrganizationId!, entity), out _))
        {
            throw new ZohoApiException("Zoho Books could not be reached. It will be tried again shortly.", transient: true);
        }

        return Task.FromResult(id);
    }

    public Task<ZohoInvoice> SaveInvoiceAsync(ZohoSession session, string? invoiceId, object body, CancellationToken cancellationToken)
    {
        Verify(session, "invoices");
        var json = JsonSerializer.SerializeToElement(body, Json);
        if (invoiceId is null)
        {
            invoiceId = Interlocked.Increment(ref _nextId).ToString(CultureInfo.InvariantCulture);
            _created[session.OrganizationId!].Enqueue(new Created("invoices", invoiceId, json));
        }
        else
        {
            Invoice(session, invoiceId).Body = json;
            Interlocked.Increment(ref InvoiceUpdates);
        }

        return Task.FromResult(Totalled(session, invoiceId));
    }

    public Task<ZohoInvoice> GetInvoiceAsync(ZohoSession session, string invoiceId, CancellationToken cancellationToken)
    {
        Verify(session, "invoices");
        return Task.FromResult(Totalled(session, invoiceId));
    }

    public Task<string?> FindPaymentAsync(ZohoSession session, string customerId, string referenceNumber, CancellationToken cancellationToken)
    {
        Verify(session, "customerpayments");
        return Task.FromResult(_created[session.OrganizationId!]
            .FirstOrDefault(c => c.Entity == "customerpayments" && c.Body.Text("reference_number") == referenceNumber && c.Body.Text("customer_id") == customerId)
            ?.Id);
    }

    public Task MarkInvoiceSentAsync(ZohoSession session, string invoiceId, CancellationToken cancellationToken)
    {
        Verify(session, "invoices");
        _sent[invoiceId] = 0;
        return Task.CompletedTask;
    }

    /// <summary>What Zoho would total the invoice at: each line's rate × quantity less its discount, plus its tax, plus any adjustment.</summary>
    public static decimal Total(JsonElement invoice)
    {
        var total = 0m;
        foreach (var line in invoice.GetProperty("line_items").EnumerateArray())
        {
            var amount = Money(line.GetProperty("rate").GetDecimal() * line.GetProperty("quantity").GetDecimal());
            if (line.TryGetProperty("discount", out var discount))
            {
                amount -= discount.ValueKind == JsonValueKind.String && discount.GetString()!.EndsWith('%')
                    ? Money(amount * decimal.Parse(discount.GetString()!.TrimEnd('%'), CultureInfo.InvariantCulture) / 100m)
                    : discount.GetDecimal();
            }

            total += amount;
            if (line.TryGetProperty("tax_id", out var taxId))
            {
                var tax = TaxesById[taxId.GetString()!];
                total += tax.IsGroup
                    ? 2 * Money(amount * tax.Percentage / 200m)
                    : Money(amount * tax.Percentage / 100m);
            }
        }

        return invoice.TryGetProperty("adjustment", out var adjustment) ? total + adjustment.GetDecimal() : total;
    }

    private ZohoInvoice Totalled(ZohoSession session, string invoiceId)
    {
        var invoice = Invoice(session, invoiceId);
        var total = Total(invoice.Body);
        var paid = _created[session.OrganizationId!]
            .Where(c => c.Entity == "customerpayments")
            .SelectMany(c => c.Body.GetProperty("invoices").EnumerateArray())
            .Where(i => i.Text("invoice_id") == invoiceId)
            .Sum(i => i.GetProperty("amount_applied").GetDecimal());
        return new ZohoInvoice(invoiceId, IsSent(invoiceId) ? "sent" : "draft", total, total - paid);
    }

    private Created Invoice(ZohoSession session, string invoiceId) =>
        _created[session.OrganizationId!].SingleOrDefault(c => c.Entity == "invoices" && c.Id == invoiceId)
        ?? throw new ZohoApiException("The invoice does not exist.", HttpStatusCode.NotFound, "1002");

    private static decimal Money(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    private ZohoTokens Issue(string account)
    {
        var access = $"zoho-access-{Guid.NewGuid():N}";
        _accessTokens[access] = account;
        return new ZohoTokens(access, DateTimeOffset.UtcNow.AddHours(1), null, ApiDomain);
    }

    private string Verify(ZohoSession session, string? entity = null)
    {
        if (session.ApiDomain != ApiDomain || !_accessTokens.TryGetValue(session.AccessToken, out var account))
        {
            throw new ZohoApiException("You are not authorized to perform this operation", HttpStatusCode.Unauthorized, "57");
        }

        if (session.OrganizationId is { } org && !_accounts[account].Contains(org))
        {
            throw new ZohoApiException("You are not authorized to access this organization.", HttpStatusCode.Forbidden, "6041");
        }

        if (entity is not null && _denied.ContainsKey((session.OrganizationId!, entity)))
        {
            throw new ZohoApiException("You are not authorized to perform this operation", HttpStatusCode.Unauthorized, "57");
        }

        return account;
    }
}
