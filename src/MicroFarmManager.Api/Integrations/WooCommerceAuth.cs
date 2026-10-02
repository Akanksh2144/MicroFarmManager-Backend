using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MicroFarmManager.Api.Integrations;

/// <summary>
/// WooCommerce's app authorization (<c>/wc-auth/v1/authorize</c>): the store
/// owner approves MicroFarm Manager on their own WordPress admin, and
/// WooCommerce posts REST API keys to our callback with the <c>user_id</c> we
/// passed. That <c>user_id</c> is a signed state naming the farm, the member
/// who started, the store and their chosen settings.
/// </summary>
public sealed class WooCommerceAuth(SecretBox secrets)
{
    public const string AppName = "MicroFarm Manager";

    /// <summary>Orders are read and webhooks created, which needs write access.</summary>
    public const string Scope = "read_write";

    private static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(30);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private byte[]? _stateKey;

    public bool IsConfigured => secrets.IsConfigured;

    /// <param name="Nonce">Unique per approval; the pending keys are stored under it.</param>
    public sealed record State(Guid OrganizationId, Guid UserId, string StoreAddress, Guid? FacilityId, bool AutoConfirm, string Nonce, DateTimeOffset ExpiresAt);

    public static string AuthorizeUrl(string storeAddress, string state, string returnUrl, string callbackUrl) =>
        $"https://{storeAddress}/wc-auth/v1/authorize"
        + $"?app_name={Uri.EscapeDataString(AppName)}"
        + $"&scope={Scope}"
        + $"&user_id={Uri.EscapeDataString(state)}"
        + $"&return_url={Uri.EscapeDataString(returnUrl)}"
        + $"&callback_url={Uri.EscapeDataString(callbackUrl)}";

    public string SignState(Guid organizationId, Guid userId, string storeAddress, Guid? facilityId, bool autoConfirm, DateTimeOffset now)
    {
        var payload = new StatePayload(
            organizationId,
            userId,
            storeAddress,
            facilityId,
            autoConfirm,
            now.Add(StateLifetime).ToUnixTimeSeconds(),
            Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant());
        var body = Base64Url(JsonSerializer.SerializeToUtf8Bytes(payload, Json));
        return $"{body}.{Base64Url(HMACSHA256.HashData(StateKey, Encoding.ASCII.GetBytes(body)))}";
    }

    /// <summary>Null when the state was tampered with, signed with another key, or has expired.</summary>
    public State? ReadState(string? state, DateTimeOffset now)
    {
        if (!IsConfigured || string.IsNullOrEmpty(state) || state.Length > 2048 || state.Split('.') is not [var body, var signature])
        {
            return null;
        }

        StatePayload? payload;
        try
        {
            var expected = HMACSHA256.HashData(StateKey, Encoding.ASCII.GetBytes(body));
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

        if (payload is null || string.IsNullOrEmpty(payload.Nonce) || string.IsNullOrEmpty(payload.Store))
        {
            return null;
        }

        var expiresAt = DateTimeOffset.FromUnixTimeSeconds(payload.Exp);
        return expiresAt <= now
            ? null
            : new State(payload.Org, payload.Usr, payload.Store, payload.Fac, payload.Auto, payload.Nonce, expiresAt);
    }

    private byte[] StateKey => _stateKey ??= secrets.DeriveKey("woocommerce:auth-state");

    private sealed record StatePayload(Guid Org, Guid Usr, string Store, Guid? Fac, bool Auto, long Exp, string Nonce);

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded += (padded.Length % 4) switch { 2 => "==", 3 => "=", 0 => "", _ => throw new FormatException() };
        return Convert.FromBase64String(padded);
    }
}
