namespace MicroFarmManager.Api.Integrations;

/// <summary>
/// MicroFarm Manager's Intuit app: the "Connect to QuickBooks" link and the signed
/// <c>state</c> that ties Intuit's redirect back to the farm member who started it.
/// Configured with QuickBooks:ClientId, ClientSecret, RedirectUrl and Environment
/// (sandbox or production; sandbox keys only reach sandbox companies).
/// </summary>
public sealed class QuickBooksOAuth
{
    public const string Scope = "com.intuit.quickbooks.accounting";
    public const string AuthorizeEndpoint = "https://appcenter.intuit.com/connect/oauth2";

    private readonly OAuthStateSigner _state;

    public QuickBooksOAuth(IConfiguration configuration)
    {
        ClientId = Trim(configuration["QuickBooks:ClientId"]);
        ClientSecret = Trim(configuration["QuickBooks:ClientSecret"]);
        RedirectUrl = Trim(configuration["QuickBooks:RedirectUrl"]);
        Environment = string.Equals(Trim(configuration["QuickBooks:Environment"]), "production", StringComparison.OrdinalIgnoreCase)
            ? "production"
            : "sandbox";
        _state = new OAuthStateSigner(ClientSecret, "mfm:quickbooks:oauth-state");
    }

    public string? ClientId { get; }

    public string? ClientSecret { get; }

    public string? RedirectUrl { get; }

    public string Environment { get; }

    public bool IsConfigured => ClientId is not null && ClientSecret is not null && RedirectUrl is not null;

    public string AuthorizeUrl(string state) =>
        AuthorizeEndpoint
        + $"?client_id={Uri.EscapeDataString(ClientId!)}"
        + "&response_type=code"
        + $"&scope={Uri.EscapeDataString(Scope)}"
        + $"&redirect_uri={Uri.EscapeDataString(RedirectUrl!)}"
        + $"&state={Uri.EscapeDataString(state)}";

    public string SignState(Guid organizationId, Guid userId, DateTimeOffset now) => _state.Sign(organizationId, userId, now);

    /// <summary>Null when the state was tampered with, signed by another app secret, or has expired.</summary>
    public OAuthStateSigner.State? ReadState(string? state, DateTimeOffset now) => _state.Read(state, now);

    private static string? Trim(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
