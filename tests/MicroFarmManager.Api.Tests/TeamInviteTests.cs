using MicroFarmManager.Api.Security;
using Xunit;

namespace MicroFarmManager.Api.Tests;

/// <summary>A private team link: its code, when it ends, and the words for what a change gave or took.</summary>
public sealed class TeamInviteTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 1, 12, 17, 41, TimeSpan.Zero);

    [Fact]
    public void Codes_are_long_different_and_checked()
    {
        var codes = Enumerable.Range(0, 200).Select(_ => TeamInvites.NewCode()).ToArray();

        Assert.Equal(200, codes.Distinct(StringComparer.Ordinal).Count());
        Assert.All(codes, code => Assert.True(TeamInvites.IsWellFormed(code)));
        Assert.DoesNotContain(codes, code => code.IndexOfAny(['0', 'O', '1', 'l', 'I']) >= 0);
        foreach (var wrong in new[] { null, "", codes[0][1..], codes[0] + "A", codes[0][1..] + "0", codes[0][1..] + " ", codes[0][1..] + "é" })
        {
            Assert.False(TeamInvites.IsWellFormed(wrong));
        }
    }

    [Fact]
    public void Only_the_exact_code_matches_what_is_stored()
    {
        var code = new string('A', 24);

        Assert.Equal(TeamInvites.Hash(code), TeamInvites.Hash(new string('A', 24)));
        Assert.Equal(32, TeamInvites.Hash(code).Length);
        Assert.NotEqual(TeamInvites.Hash(code), TeamInvites.Hash(new string('a', 24)));
    }

    [Theory]
    [InlineData("2027-01-01T12:17:41Z", "2027-01-08T12:30:00Z")]
    [InlineData("2027-01-01T12:30:00Z", "2027-01-08T12:30:00Z")]
    [InlineData("2027-01-01T23:45:00+05:30", "2027-01-08T18:30:00Z")]
    public void A_link_ends_in_seven_days_on_a_half_hour(string made, string ends)
    {
        var end = TeamInvites.EndsAt(DateTimeOffset.Parse(made, System.Globalization.CultureInfo.InvariantCulture));

        Assert.Equal(DateTimeOffset.Parse(ends, System.Globalization.CultureInfo.InvariantCulture), end);
        Assert.Equal(TimeSpan.Zero, end.Offset);
    }

    [Fact]
    public void A_link_says_why_it_does_not_work()
    {
        var later = Now.AddHours(1);

        Assert.Equal("open", TeamInviteStates.Of(later, null, null, true, Now));
        Assert.Equal("ended", TeamInviteStates.Of(Now, null, null, true, Now));
        Assert.Equal("cancelled", TeamInviteStates.Of(later, null, Now, true, Now));
        Assert.Equal("cancelled", TeamInviteStates.Of(later, null, null, false, Now));

        // Someone who used it hears that, even after it ended or the person left.
        Assert.Equal("used", TeamInviteStates.Of(Now.AddDays(-1), Now.AddDays(-2), null, false, Now));
    }

    [Theory]
    [InlineData("orders:view", "orders:view")]
    [InlineData("orders:view,orders:edit", "orders:edit")]
    [InlineData("orders:fulfill,orders:view", "pack:edit,orders:view")]
    [InlineData("orders:view,orders:refund", "orders:view,refunds:edit")]
    [InlineData("staff:view", "team:edit")]
    [InlineData("something:new", "")]
    [InlineData("", "")]
    public void A_change_is_told_by_area_and_looking_never_counts_as_changing(string codes, string expected)
    {
        var areas = MemberAccess.Describe(codes.Split(',', StringSplitOptions.RemoveEmptyEntries));

        Assert.Equal(expected, string.Join(',', areas.Select(area => $"{area.Area}:{area.Level}")));
    }
}
