using System.Text;

namespace MicroFarmManager.Api.Security;

/// <summary>
/// Guards the legacy HS256 path. Production validates Supabase tokens against
/// the project's JWKS; a shared secret is only acceptable for local runs and
/// tests, and never a weak or placeholder one outside Development.
/// </summary>
public static class JwtSecretPolicy
{
    public const int MinimumSecretBytes = 32;

    private static readonly string[] Placeholders =
    [
        "YOUR_SUPABASE_JWT_SECRET",
        "your-super-secret-jwt-token-with-at-least-32-characters-long",
        "changeme",
        "secret",
    ];

    /// <summary>Returns the secret to use for HS256, or null to use JWKS. Throws when the secret is unsafe.</summary>
    public static string? Resolve(string? secret, bool isDevelopment)
    {
        if (string.IsNullOrWhiteSpace(secret))
        {
            return null;
        }

        if (isDevelopment)
        {
            return secret;
        }

        if (Placeholders.Any(p => string.Equals(p, secret.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                "Supabase:JwtSecret is set to a placeholder. Remove Supabase__JwtSecret so tokens are validated against the Supabase JWKS.");
        }

        if (Encoding.UTF8.GetByteCount(secret) < MinimumSecretBytes)
        {
            throw new InvalidOperationException(
                $"Supabase:JwtSecret must be at least {MinimumSecretBytes} bytes. Remove Supabase__JwtSecret so tokens are validated against the Supabase JWKS.");
        }

        return secret;
    }
}
