using MicroFarmManager.Application.Abstractions;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class FarmClockTests
{
    [Theory]
    [InlineData("Asia/Kolkata", true)]
    [InlineData("America/New_York", true)]
    [InlineData(" UTC ", true)]
    [InlineData("Mars/Olympus_Mons", false)]
    [InlineData("India Standard Time", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_iana_zones_are_valid(string? timeZoneId, bool valid)
    {
        Assert.Equal(valid, FarmClock.IsValidZone(timeZoneId));
    }

    [Fact]
    public void Kolkata_today_rolls_over_at_local_midnight()
    {
        var instant = DateTimeOffset.Parse("2026-09-30T18:45:00Z");

        Assert.Equal(new DateOnly(2026, 10, 1), FarmClock.TodayInZone("Asia/Kolkata", instant));
        Assert.Equal(new DateTime(2026, 10, 1, 0, 15, 0), FarmClock.LocalTimeInZone(instant, "Asia/Kolkata"));
        Assert.Equal(DateTimeOffset.Parse("2026-09-30T18:45:00Z"), FarmClock.ToUtc(new DateOnly(2026, 10, 1), new TimeOnly(0, 15), "Asia/Kolkata"));
    }

    [Fact]
    public void New_york_spring_forward_gap_moves_to_the_first_valid_instant()
    {
        var utc = FarmClock.ToUtc(new DateOnly(2026, 3, 8), new TimeOnly(2, 30), "America/New_York");

        Assert.Equal(DateTimeOffset.Parse("2026-03-08T07:00:00Z"), utc);
    }

    [Fact]
    public void New_york_fall_back_ambiguity_resolves_to_the_later_occurrence()
    {
        var utc = FarmClock.ToUtc(new DateOnly(2026, 11, 1), new TimeOnly(1, 30), "America/New_York");

        Assert.Equal(DateTimeOffset.Parse("2026-11-01T06:30:00Z"), utc);
    }

    [Fact]
    public void Unknown_stored_zone_reads_as_utc()
    {
        var instant = DateTimeOffset.Parse("2026-09-30T23:30:00Z");

        Assert.Equal(new DateOnly(2026, 9, 30), FarmClock.DateInZone(instant, "Mars/Olympus_Mons"));
        Assert.Equal(DateTimeOffset.Parse("2026-09-30T08:00:00Z"), FarmClock.ToUtc(new DateOnly(2026, 9, 30), new TimeOnly(8, 0), null));
    }
}
