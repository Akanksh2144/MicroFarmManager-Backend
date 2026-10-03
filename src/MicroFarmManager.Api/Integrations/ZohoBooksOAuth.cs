namespace MicroFarmManager.Api.Integrations;

/// <summary>
/// MicroFarm Manager's Zoho API client (a "Server-based Application" in Zoho's API
/// console, with multi-DC on): the "Connect to Zoho Books" link, the signed <c>state</c>,
/// and the Zoho data centres the API is willing to send tokens to. Configured with
/// ZohoBooks:ClientId, ClientSecret and RedirectUrl.
/// </summary>
public sealed class ZohoBooksOAuth
{
    /// <summary>
    /// Contacts, items and taxes (settings), invoices and customer payments; nothing else in
    /// the account. invoices.UPDATE sets a rounding adjustment on our own drafts, and
    /// customerpayments.READ finds a payment a timed-out run already recorded.
    /// </summary>
    public const string Scope =
        "ZohoBooks.contacts.CREATE,ZohoBooks.contacts.READ,ZohoBooks.settings.CREATE,ZohoBooks.settings.READ,"
        + "ZohoBooks.invoices.CREATE,ZohoBooks.invoices.READ,ZohoBooks.invoices.UPDATE,"
        + "ZohoBooks.customerpayments.CREATE,ZohoBooks.customerpayments.READ";

    /// <summary>Sign-in starts at the US accounts server; with multi-DC on, Zoho sends the user on to their own.</summary>
    public const string DefaultAccountsServer = "https://accounts.zoho.com";

    private static readonly HashSet<string> AccountsServers = new(StringComparer.Ordinal)
    {
        "https://accounts.zoho.com", "https://accounts.zoho.eu", "https://accounts.zoho.in", "https://accounts.zoho.com.au",
        "https://accounts.zoho.jp", "https://accounts.zoho.ca", "https://accounts.zoho.com.cn", "https://accounts.zoho.sa",
        "https://accounts.zoho.uk", "https://accounts.zohocloud.ca",
    };

    private static readonly HashSet<string> ApiDomains = new(StringComparer.Ordinal)
    {
        "https://www.zohoapis.com", "https://www.zohoapis.eu", "https://www.zohoapis.in", "https://www.zohoapis.com.au",
        "https://www.zohoapis.jp", "https://www.zohoapis.ca", "https://www.zohoapis.com.cn", "https://www.zohoapis.sa",
        "https://www.zohoapis.uk",
    };

    private readonly OAuthStateSigner _state;

    public ZohoBooksOAuth(IConfiguration configuration)
    {
        ClientId = Trim(configuration["ZohoBooks:ClientId"]);
        ClientSecret = Trim(configuration["ZohoBooks:ClientSecret"]);
        RedirectUrl = Trim(configuration["ZohoBooks:RedirectUrl"]);
        _state = new OAuthStateSigner(ClientSecret, "mfm:zoho-books:oauth-state");
    }

    public string? ClientId { get; }

    public string? ClientSecret { get; }

    public string? RedirectUrl { get; }

    public bool IsConfigured => ClientId is not null && ClientSecret is not null && RedirectUrl is not null;

    /// <summary>
    /// access_type=offline and prompt=consent make Zoho return a refresh token every time,
    /// including when the farm connects again.
    /// </summary>
    public string AuthorizeUrl(string state) =>
        DefaultAccountsServer + "/oauth/v2/auth"
        + $"?scope={Uri.EscapeDataString(Scope)}"
        + $"&client_id={Uri.EscapeDataString(ClientId!)}"
        + "&response_type=code&access_type=offline&prompt=consent"
        + $"&redirect_uri={Uri.EscapeDataString(RedirectUrl!)}"
        + $"&state={Uri.EscapeDataString(state)}";

    public string SignState(Guid organizationId, Guid userId, DateTimeOffset now) => _state.Sign(organizationId, userId, now);

    /// <summary>Null when the state was tampered with, signed by another app secret, or has expired.</summary>
    public OAuthStateSigner.State? ReadState(string? state, DateTimeOffset now) => _state.Read(state, now);

    /// <summary>The accounts server Zoho named in its redirect, or null when it isn't one of Zoho's.</summary>
    public static string? AccountsServer(string? value) => Known(value, AccountsServers);

    /// <summary>The API domain Zoho returned with the tokens, or null when it isn't one of Zoho's.</summary>
    public static string? ApiDomain(string? value) => Known(value, ApiDomains);

    private static string? Known(string? value, HashSet<string> allowed)
    {
        var trimmed = Trim(value)?.TrimEnd('/').ToLowerInvariant();
        return trimmed is not null && allowed.Contains(trimmed) ? trimmed : null;
    }

    private static string? Trim(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
