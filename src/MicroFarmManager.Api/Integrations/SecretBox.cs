using System.Security.Cryptography;
using System.Text;

namespace MicroFarmManager.Api.Integrations;

/// <summary>
/// Encrypts integration credentials with AES-256-GCM before they are stored.
/// The key comes from <c>Integrations:EncryptionKey</c> (32 bytes, base64) and
/// never leaves the API. Each value is bound to a context string (organization
/// and purpose), so a ciphertext copied to another row or field fails to open.
/// Layout: version (1) | nonce (12) | tag (16) | ciphertext.
/// </summary>
public sealed class SecretBox
{
    public const string ConfigurationKey = "Integrations:EncryptionKey";

    private const byte Version = 1;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private readonly byte[]? _key;

    public SecretBox(IConfiguration configuration)
        : this(configuration[ConfigurationKey])
    {
    }

    public SecretBox(string? base64Key)
    {
        if (string.IsNullOrWhiteSpace(base64Key))
        {
            return;
        }

        byte[] key;
        try
        {
            key = Convert.FromBase64String(base64Key.Trim());
        }
        catch (FormatException)
        {
            throw new InvalidOperationException($"{ConfigurationKey} must be base64.");
        }

        if (key.Length != 32)
        {
            throw new InvalidOperationException($"{ConfigurationKey} must decode to 32 bytes.");
        }

        _key = key;
    }

    /// <summary>False when no key is configured; integrations are then unavailable.</summary>
    public bool IsConfigured => _key is not null;

    public byte[] Seal(string plaintext, string context)
    {
        var key = _key ?? throw new InvalidOperationException($"{ConfigurationKey} is not configured.");
        var data = Encoding.UTF8.GetBytes(plaintext);
        var output = new byte[1 + NonceSize + TagSize + data.Length];
        output[0] = Version;
        var nonce = output.AsSpan(1, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, data, output.AsSpan(1 + NonceSize + TagSize), output.AsSpan(1 + NonceSize, TagSize), Encoding.UTF8.GetBytes(context));
        return output;
    }

    /// <summary>A key for <paramref name="purpose"/> alone (for signing), derived so the encryption key itself is never reused.</summary>
    public byte[] DeriveKey(string purpose)
    {
        var key = _key ?? throw new InvalidOperationException($"{ConfigurationKey} is not configured.");
        return HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"mfm:derived:{purpose}"));
    }

    public string Open(byte[] sealedValue, string context)
    {
        var key = _key ?? throw new InvalidOperationException($"{ConfigurationKey} is not configured.");
        if (sealedValue.Length < 1 + NonceSize + TagSize || sealedValue[0] != Version)
        {
            throw new CryptographicException("Unrecognized secret format.");
        }

        var plaintext = new byte[sealedValue.Length - 1 - NonceSize - TagSize];
        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(
            sealedValue.AsSpan(1, NonceSize),
            sealedValue.AsSpan(1 + NonceSize + TagSize),
            sealedValue.AsSpan(1 + NonceSize, TagSize),
            plaintext,
            Encoding.UTF8.GetBytes(context));
        return Encoding.UTF8.GetString(plaintext);
    }
}
