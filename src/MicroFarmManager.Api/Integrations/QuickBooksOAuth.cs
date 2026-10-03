using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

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
    private static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(10);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly byte[]? _stateKey;

    public QuickBooksOAuth(IConfiguration configuration)
    {
        ClientId = Trim(configuration["QuickBooks:ClientId"]);
        ClientSecret = Trim(configuration["QuickBooks:ClientSecret"]);
        RedirectUrl = Trim(configuration["QuickBooks:RedirectUrl"]);
        Environment = string.Equals(Trim(configuration["QuickBooks:Environment"]), "production", StringComparison.OrdinalIgnoreCase)
            ? "production"
            : "sandbox";
        if (ClientSecret is not null)
        {
            _stateKey = HMACSHA256.HashData(Encoding.UTF8.GetBytes(ClientSecret), "mfm:quickbooks:oauth-state"u8.ToArray());
        }
    }

    public string? ClientId { get; }

    public string? ClientSecret { get; }

    public string? RedirectUrl { get; }

    public string Environment { get; }

    public bool IsConfigured => ClientId is not null && ClientSecret is not null && RedirectUrl is not null;

    public sealed record State(Guid OrganizationId, Guid UserId, DateTimeOffset ExpiresAt);

    public string AuthorizeUrl(string state) =>
        AuthorizeEndpoint
        + $"?client_id={Uri.EscapeDataString(ClientId!)}"
        + "&response_type=code"
        + $"&scope={Uri.EscapeDataString(Scope)}"
        + $"&redirect_uri={Uri.EscapeDataString(RedirectUrl!)}"
        + $"&state={Uri.EscapeDataString(state)}";

    public string SignState(Guid organizationId, Guid userId, DateTimeOffset now)
    {
        var payload = new StatePayload(
            organizationId, userId, now.Add(StateLifetime).ToUnixTimeSeconds(), Convert.ToHexString(RandomNumberGenerator.GetBytes(8)));
        var body = Base64Url(JsonSerializer.SerializeToUtf8Bytes(payload, Json));
        return $"{body}.{Base64Url(HMACSHA256.HashData(_stateKey!, Encoding.ASCII.GetBytes(body)))}";
    }

    /// <summary>Null when the state was tampered with, signed by another app secret, or has expired.</summary>
    public State? ReadState(string? state, DateTimeOffset now)
    {
        if (_stateKey is null || string.IsNullOrEmpty(state) || state.Split('.') is not [var body, var signature])
        {
            return null;
        }

        StatePayload? payload;
        try
        {
            var expected = HMACSHA256.HashData(_stateKey, Encoding.ASCII.GetBytes(body));
            if (!CryptographicOperations.FixedTimeEquals(expected, FromBase64Url(signature)))
            {
                return null;
            }

            payload = JsonSerializer.Deserialize<StatePayload>(FromBase64Url(body), Json);
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            return null;
        }

        if (payload is null)
        {
            return null;
        }

        var expiresAt = DateTimeOffset.FromUnixTimeSeconds(payload.Exp);
        return expiresAt <= now ? null : new State(payload.Org, payload.Usr, expiresAt);
    }

    private sealed record StatePayload(Guid Org, Guid Usr, long Exp, string Nonce);

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded += (padded.Length % 4) switch { 2 => "==", 3 => "=", 0 => "", _ => throw new FormatException() };
        return Convert.FromBase64String(padded);
    }

    private static string? Trim(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
