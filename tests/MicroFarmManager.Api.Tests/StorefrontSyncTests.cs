using MicroFarmManager.Api.Integrations;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class StorefrontSyncTests
{
    [Theory]
    [InlineData("abc", 20)]
    [InlineData("12.5", 20)]
    [InlineData("", 20)]
    [InlineData(null, 20)]
    [InlineData("0", 1)]
    [InlineData("-5", 1)]
    [InlineData("999", 25)]
    [InlineData("8", 8)]
    public void TheSyncBudgetFallsBackToTwentySecondsAndStaysWithinOneToTwentyFive(string? setting, int expectedSeconds)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Integrations:SyncBudgetSeconds"] = setting })
            .Build();

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), StorefrontProviders.SyncBudget(configuration));
    }

    [Fact]
    public void TheResumePointOnlyMovesForwardNeverPassesTheStartAndStopsAtAMissingTime()
    {
        var startedAt = new DateTimeOffset(2026, 10, 3, 12, 0, 0, TimeSpan.Zero);
        var point = new SyncResumePoint(startedAt);

        point.Finished(startedAt.AddHours(-3));
        point.Finished(startedAt.AddHours(-4));
        Assert.Equal(startedAt.AddHours(-3), point.Value);

        point.Finished(startedAt.AddHours(5));
        Assert.Equal(startedAt, point.Value);

        point.Finished(null);
        point.Finished(startedAt.AddHours(-1));
        Assert.Equal(startedAt, point.Value);
    }
}
