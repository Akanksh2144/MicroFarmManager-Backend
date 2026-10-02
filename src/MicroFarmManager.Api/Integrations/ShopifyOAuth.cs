using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MicroFarmManager.Api.Integrations;

/// <summary>
/// MicroFarm Manager's own Shopify app: builds the install link, signs the
/// <c>state</c> that ties Shopify's redirect back to the farm member who
/// started it, and checks Shopify's signatures with the app's client secret.
/// </summary>
public sealed class ShopifyOAuth
{
    public const string DefaultScopes = "read_orders,read_products";
    private static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(10);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly byte[]? _stateKey;

    public ShopifyOAuth(IConfiguration configuration)
    {
        ClientId = Trim(configuration["Shopify:AppClientId"]);
        ClientSecret = Trim(configuration["Shopify:AppClientSecret"]);
        RedirectUrl = Trim(configuration["Shopify:RedirectUrl"]);
        Scopes = Trim(configuration["Shopify:Scopes"]) ?? DefaultScopes;
        if (ClientSecret is not null)
        {
            _stateKey = HMACSHA256.HashData(Encoding.UTF8.GetBytes(ClientSecret), "mfm:shopify:oauth-state"u8.ToArray());
        }
    }

    public string? ClientId { get; }

    public string? ClientSecret { get; }

    public string? RedirectUrl { get; }

    public string Scopes { get; }

    public bool IsConfigured => ClientId is not null && ClientSecret is not null && RedirectUrl is not null;

    /// <summary>Who started connecting, and the settings they chose, carried through Shopify's redirect.</summary>
    public sealed record State(Guid OrganizationId, Guid UserId, string ShopDomain, Guid? FacilityId, bool AutoConfirm, DateTimeOffset ExpiresAt);

    public string AuthorizeUrl(string shopDomain, string state) =>
        $"https://{shopDomain}/admin/oauth/authorize"
        + $"?client_id={Uri.EscapeDataString(ClientId!)}"
        + $"&scope={Uri.EscapeDataString(Scopes)}"
        + $"&redirect_uri={Uri.EscapeDataString(RedirectUrl!)}"
        + $"&state={Uri.EscapeDataString(state)}";

    public string SignState(Guid organizationId, Guid userId, string shopDomain, Guid? facilityId, bool autoConfirm, DateTimeOffset now)
    {
        var payload = new StatePayload(
            organizationId,
            userId,
            shopDomain,
            facilityId,
            autoConfirm,
            now.Add(StateLifetime).ToUnixTimeSeconds(),
            Convert.ToHexString(RandomNumberGenerator.GetBytes(8)));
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

        byte[] provided;
        StatePayload? payload;
        try
        {
            provided = FromBase64Url(signature);
            var expected = HMACSHA256.HashData(_stateKey, Encoding.ASCII.GetBytes(body));
            if (!CryptographicOperations.FixedTimeEquals(expected, provided))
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
        return expiresAt <= now
            ? null
            : new State(payload.Org, payload.Usr, payload.Shop, payload.Fac, payload.Auto, expiresAt);
    }

    /// <summary>
    /// Shopify signs redirect query strings with a hex HMAC of every other
    /// parameter, sorted by name and joined as <c>name=value&amp;...</c>.
    /// </summary>
    public bool IsValidQuerySignature(IReadOnlyDictionary<string, string> query)
    {
        if (ClientSecret is null || !query.TryGetValue("hmac", out var hmac) || string.IsNullOrEmpty(hmac))
        {
            return false;
        }

        var message = string.Join(
            "&",
            query.Where(p => p.Key is not ("hmac" or "signature"))
                .OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => $"{p.Key}={p.Value}"));

        byte[] provided;
        try
        {
            provided = Convert.FromHexString(hmac);
        }
        catch (FormatException)
        {
            return false;
        }

        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(ClientSecret), Encoding.UTF8.GetBytes(message));
        return CryptographicOperations.FixedTimeEquals(expected, provided);
    }

    /// <summary>Required scopes the merchant did not grant; a <c>write_</c> scope covers its <c>read_</c> scope.</summary>
    public IReadOnlyList<string> MissingScopes(string granted)
    {
        var have = granted.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Scopes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(scope => !have.Contains(scope)
                && !(scope.StartsWith("read_", StringComparison.OrdinalIgnoreCase) && have.Contains("write_" + scope[5..])))
            .ToList();
    }

    private sealed record StatePayload(Guid Org, Guid Usr, string Shop, Guid? Fac, bool Auto, long Exp, string Nonce);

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
