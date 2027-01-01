using System.Security.Cryptography;
using System.Text;
using MicroFarmManager.Api.Integrations;

namespace MicroFarmManager.Api.Orders;

/// <summary>
/// The four-digit PINs of people who sell at a counter. There are only ten thousand, so a plain hash could be worked
/// back in a moment. These are hashed with a key only the server has, so the stored value is no use without it.
/// If that key ever changes, everyone needs a new PIN.
/// </summary>
internal sealed class PosPins(SecretBox secrets)
{
    public const int WrongTriesAllowed = 5;

    public static readonly TimeSpan LockedFor = TimeSpan.FromMinutes(5);

    private const int SaltSize = 16;
    private const string Version = "v1";

    private byte[]? _key;

    /// <summary>False when the server has no key to hash them with.</summary>
    public bool IsConfigured => secrets.IsConfigured;

    public static bool IsPin(string? pin) => pin is { Length: 4 } && pin.All(char.IsAsciiDigit);

    /// <summary>The ones someone would try first: 1111, 1234, 9876 and so on.</summary>
    public static bool IsEasyToGuess(string pin)
    {
        var step = pin[1] - pin[0];
        return step is >= -1 and <= 1 && pin[2] - pin[1] == step && pin[3] - pin[2] == step;
    }

    public string Hash(string pin)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        return $"{Version}.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(Compute(salt, pin))}";
    }

    public bool Matches(string pin, string stored)
    {
        var parts = stored.Split('.');
        if (parts.Length != 3 || parts[0] != Version)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Convert.FromBase64String(parts[2]), Compute(Convert.FromBase64String(parts[1]), pin));
    }

    /// <summary>Tells a new PIN from the old one. It's made from the stored value, which is no use without the server's key.</summary>
    public static string Mark(string stored) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(stored)))[..12];

    private byte[] Compute(byte[] salt, string pin)
    {
        byte[] salted = [.. salt, .. Encoding.ASCII.GetBytes(pin)];
        return HMACSHA256.HashData(_key ??= secrets.DeriveKey("pos:pin"), salted);
    }
}
