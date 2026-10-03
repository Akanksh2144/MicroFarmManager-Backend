using System.Text;
using MicroFarmManager.Api.Calendar;
using MicroFarmManager.Api.Security;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class CalendarFeedTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 3, 6, 30, 0, TimeSpan.Zero);

    [Fact]
    public void GeneratedLinksAreWellFormedAndHashed()
    {
        var first = CalendarFeeds.Generate();
        Assert.StartsWith("mfm_cal_", first, StringComparison.Ordinal);
        Assert.Equal(40, first.Length);
        Assert.True(CalendarFeeds.IsWellFormed(first));
        Assert.NotEqual(first, CalendarFeeds.Generate());
        Assert.Equal(32, CalendarFeeds.Hash(first).Length);
        Assert.Equal(first[..12], CalendarFeeds.DisplayPrefix(first));
        Assert.False(CalendarFeeds.IsWellFormed("mfm_ro_" + first[8..]));
    }

    [Theory]
    [InlineData("/calendar/mfm_cal_abc.ics", "mfm_cal_abc")]
    [InlineData("/calendar/mfm_cal_abc.ICS", "mfm_cal_abc")]
    [InlineData("/calendar/mfm_cal_abc", "mfm_cal_abc")]
    [InlineData("/calendar/a/b.ics", null)]
    [InlineData("/calendar/", null)]
    [InlineData("/calendar", null)]
    [InlineData("/api/v1/orders", null)]
    public void TheTokenIsTheLastPathSegment(string path, string? expected)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        Assert.Equal(expected, CalendarFeeds.FromPath(context.Request));
    }

    [Fact]
    public void WritesAllDayAndTimedEventsWithCrlfLines()
    {
        var ics = IcsCalendar.Write(
            "Leafy Farm (MicroFarm Manager)",
            "Farm calendar",
            [
                new CalendarEvent("harvest-1", "Harvest: Pea, Sunflower", "B-1 Pea\nB-2 Sunflower", Day: new DateOnly(2026, 10, 5), Location: "Main room", Category: "Harvest"),
                new CalendarEvent("task-1", "Water trays", Start: new DateTimeOffset(2026, 10, 4, 9, 0, 0, TimeSpan.FromHours(5.5))),
                new CalendarEvent("suggest-1", "Suggested sowing: Radish (2 trays)", Day: new DateOnly(2026, 10, 6), Tentative: true),
            ],
            Now);

        Assert.StartsWith("BEGIN:VCALENDAR\r\nVERSION:2.0\r\n", ics, StringComparison.Ordinal);
        Assert.EndsWith("END:VCALENDAR\r\n", ics, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", ics.Replace("\r\n", "", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("UID:harvest-1@microfarmmanager\r\n", ics, StringComparison.Ordinal);
        Assert.Contains("DTSTAMP:20261003T063000Z\r\n", ics, StringComparison.Ordinal);
        Assert.Contains("DTSTART;VALUE=DATE:20261005\r\nDTEND;VALUE=DATE:20261006\r\n", ics, StringComparison.Ordinal);
        Assert.Contains(@"SUMMARY:Harvest: Pea\, Sunflower", ics, StringComparison.Ordinal);
        Assert.Contains(@"DESCRIPTION:B-1 Pea\nB-2 Sunflower", ics, StringComparison.Ordinal);
        Assert.Contains("DTSTART:20261004T033000Z\r\nDTEND:20261004T043000Z\r\n", ics, StringComparison.Ordinal);
        Assert.Contains("STATUS:TENTATIVE", ics, StringComparison.Ordinal);
        Assert.Equal(3, CountOf(ics, "BEGIN:VEVENT"));
    }

    [Fact]
    public void EscapesTextValues() =>
        Assert.Equal(@"a\\b\; c\, d\ne", IcsCalendar.Escape("a\\b; c, d\r\ne"));

    [Fact]
    public void FoldsLongLinesAtSeventyFiveOctetsWithoutSplittingCharacters()
    {
        var summary = string.Concat(Enumerable.Repeat("Microgreens ₹ 🌱 ", 20));
        var ics = IcsCalendar.Write("Farm", "Feed", [new CalendarEvent("x", summary, Day: new DateOnly(2026, 10, 3))], Now);

        var physical = ics.Split("\r\n");
        Assert.All(physical, line => Assert.True(Encoding.UTF8.GetByteCount(line) <= 75, $"{Encoding.UTF8.GetByteCount(line)} octets: {line}"));
        Assert.DoesNotContain('\uFFFD', ics);

        var unfolded = ics.Replace("\r\n ", "", StringComparison.Ordinal);
        Assert.Contains("SUMMARY:" + IcsCalendar.Escape(summary) + "\r\n", unfolded, StringComparison.Ordinal);
    }

    private static int CountOf(string text, string value)
    {
        var count = 0;
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }
}
