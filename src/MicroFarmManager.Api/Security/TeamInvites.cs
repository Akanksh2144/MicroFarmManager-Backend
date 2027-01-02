using System.Security.Cryptography;
using System.Text;

namespace MicroFarmManager.Api.Security;

/// <summary>What a private team link can be when someone opens it.</summary>
public static class TeamInviteStates
{
    public const string Open = "open";
    public const string Used = "used";
    public const string Ended = "ended";
    public const string Cancelled = "cancelled";

    /// <summary>A link for someone whose invite is gone counts as cancelled.</summary>
    public static string Of(DateTimeOffset endsAt, DateTimeOffset? usedAt, DateTimeOffset? cancelledAt, bool hasPerson, DateTimeOffset now) =>
        usedAt is not null ? Used
        : cancelledAt is not null || !hasPerson ? Cancelled
        : endsAt <= now ? Ended
        : Open;
}

/// <summary>
/// The code in a private link that lets someone join a brand's team. It's shown once, when it's
/// made. Only a scrambled copy is stored, so nobody can read a working link out of the database.
/// </summary>
public static class TeamInvites
{
    public const int Days = 7;
    private const int CodeLength = 24;
    private static readonly TimeSpan HalfHour = TimeSpan.FromMinutes(30);

    /// <summary>Without 0, O, 1, l and I, in case someone has to type it.</summary>
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";

    public static string NewCode() => RandomNumberGenerator.GetString(Alphabet, CodeLength);

    public static bool IsWellFormed(string? code) => code is { Length: CodeLength } && code.AsSpan().IndexOfAnyExcept(Alphabet) < 0;

    public static byte[] Hash(string code) => SHA256.HashData(Encoding.UTF8.GetBytes(code));

    /// <summary>Seven days on, at the next half hour, because "until 8 Jan, 6 pm" is easier to say than 5:47.</summary>
    public static DateTimeOffset EndsAt(DateTimeOffset now)
    {
        var end = now.ToUniversalTime().AddDays(Days);
        var over = end.Ticks % HalfHour.Ticks;
        return over == 0 ? end : end.AddTicks(HalfHour.Ticks - over);
    }
}
