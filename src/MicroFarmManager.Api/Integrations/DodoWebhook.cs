using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MicroFarmManager.Api.Integrations;

/// <summary>
/// Standard Webhooks verification used by Dodo Payments. The signed message is
/// <c>webhook-id.webhook-timestamp.raw_body</c>; the secret is <c>whsec_</c>
/// plus base64 of the HMAC key.
/// </summary>
public static class DodoWebhook
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(5);

    public static bool IsValidSignature(
        byte[] body,
        string? webhookId,
        string? timestamp,
        string? signatureHeader,
        string secret,
        DateTimeOffset? now = null)
    {
        if (body.Length == 0
            || string.IsNullOrWhiteSpace(webhookId)
            || string.IsNullOrWhiteSpace(timestamp)
            || string.IsNullOrWhiteSpace(signatureHeader)
            || string.IsNullOrWhiteSpace(secret))
        {
            return false;
        }

        if (!long.TryParse(timestamp, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unix)
            || unix <= 0)
        {
            return false;
        }

        var issued = DateTimeOffset.FromUnixTimeSeconds(unix);
        var clock = now ?? DateTimeOffset.UtcNow;
        if ((clock - issued).Duration() > MaxAge)
        {
            return false;
        }

        byte[] key;
        try
        {
            key = DecodeSecret(secret);
        }
        catch (FormatException)
        {
            return false;
        }

        var prefix = Encoding.UTF8.GetBytes($"{webhookId}.{timestamp}.");
        var message = new byte[prefix.Length + body.Length];
        Buffer.BlockCopy(prefix, 0, message, 0, prefix.Length);
        Buffer.BlockCopy(body, 0, message, prefix.Length, body.Length);
        var expected = HMACSHA256.HashData(key, message);

        foreach (var part in signatureHeader.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var comma = part.IndexOf(',');
            if (comma <= 0 || comma == part.Length - 1)
            {
                continue;
            }

            var version = part[..comma];
            if (!version.Equals("v1", StringComparison.Ordinal))
            {
                continue;
            }

            byte[] provided;
            try
            {
                provided = Convert.FromBase64String(part[(comma + 1)..]);
            }
            catch (FormatException)
            {
                continue;
            }

            if (provided.Length == expected.Length && CryptographicOperations.FixedTimeEquals(expected, provided))
            {
                return true;
            }
        }

        return false;
    }

    public static byte[] DecodeSecret(string secret)
    {
        const string prefix = "whsec_";
        var material = secret.StartsWith(prefix, StringComparison.Ordinal) ? secret[prefix.Length..] : secret;
        return Convert.FromBase64String(material);
    }
}
