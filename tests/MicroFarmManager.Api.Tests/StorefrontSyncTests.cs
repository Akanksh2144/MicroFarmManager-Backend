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
    public void TheResumePointMovesForwardNeverPassesTheStartAndStopsAtAMissingTime()
    {
        var startedAt = new DateTimeOffset(2026, 10, 3, 12, 0, 0, TimeSpan.Zero);
        var point = new SyncResumePoint(startedAt);

        point.Finished(startedAt.AddHours(-4));
        point.Finished(startedAt.AddHours(-3));
        Assert.Equal(startedAt.AddHours(-3), point.Value);

        point.Finished(null);
        point.Finished(startedAt.AddHours(-1));
        Assert.Equal(startedAt.AddHours(-3), point.Value);

        var clamped = new SyncResumePoint(startedAt);
        clamped.Finished(startedAt.AddHours(-3));
        clamped.Finished(startedAt.AddHours(5));
        Assert.Equal(startedAt, clamped.Value);

        clamped.Finished(null);
        clamped.Finished(startedAt.AddHours(6));
        Assert.Equal(startedAt, clamped.Value);
    }

    [Fact]
    public void AnOlderOrderPullsTheResumePointBackAndItNeverMovesForwardAgain()
    {
        var startedAt = new DateTimeOffset(2026, 10, 3, 12, 0, 0, TimeSpan.Zero);
        var point = new SyncResumePoint(startedAt);

        point.Finished(startedAt.AddHours(-3));
        point.Finished(startedAt.AddHours(-4));
        Assert.Equal(startedAt.AddHours(-4), point.Value);

        point.Finished(startedAt.AddHours(-2));
        Assert.Equal(startedAt.AddHours(-4), point.Value);

        point.Finished(startedAt.AddHours(-5));
        Assert.Equal(startedAt.AddHours(-5), point.Value);
    }

    [Fact]
    public void OrdersLeftOnThePageHoldTheResumePointBelowThem()
    {
        var startedAt = new DateTimeOffset(2026, 10, 3, 12, 0, 0, TimeSpan.Zero);

        var point = new SyncResumePoint(startedAt);
        point.Finished(startedAt.AddHours(-3));
        point.Unfinished([startedAt.AddHours(-2), startedAt.AddHours(-5), startedAt.AddHours(-1)]);
        Assert.Equal(startedAt.AddHours(-5), point.Value);
        point.Finished(startedAt.AddHours(-1));
        Assert.Equal(startedAt.AddHours(-5), point.Value);

        var inOrder = new SyncResumePoint(startedAt);
        inOrder.Finished(startedAt.AddHours(-3));
        inOrder.Unfinished([startedAt.AddHours(-3), startedAt.AddHours(-2)]);
        Assert.Equal(startedAt.AddHours(-3), inOrder.Value);

        var missing = new SyncResumePoint(startedAt);
        missing.Finished(startedAt.AddHours(-3));
        missing.Unfinished([startedAt.AddHours(-2), null]);
        Assert.Null(missing.Value);
        missing.Finished(startedAt.AddHours(-1));
        Assert.Null(missing.Value);

        var nothingFinished = new SyncResumePoint(startedAt);
        nothingFinished.Unfinished([startedAt.AddHours(-5)]);
        Assert.Null(nothingFinished.Value);
    }

    [Fact]
    public void TheResumePointIsSavedInUtcWhateverOffsetTheStoreSends()
    {
        var startedAt = new DateTimeOffset(2026, 10, 3, 12, 0, 0, TimeSpan.Zero);
        var point = new SyncResumePoint(startedAt);

        point.Finished(new DateTimeOffset(2026, 10, 3, 10, 0, 0, TimeSpan.FromMinutes(330)));
        Assert.Equal(new DateTimeOffset(2026, 10, 3, 4, 30, 0, TimeSpan.Zero), point.Value);
        Assert.Equal(TimeSpan.Zero, point.Value!.Value.Offset);

        point.Finished(new DateTimeOffset(2026, 10, 3, 5, 0, 0, TimeSpan.FromHours(-4)));
        Assert.Equal(new DateTimeOffset(2026, 10, 3, 9, 0, 0, TimeSpan.Zero), point.Value);
        Assert.Equal(TimeSpan.Zero, point.Value!.Value.Offset);
    }

    [Fact]
    public void ShopifyCreatedTimesAreReadInUtc()
    {
        using var document = System.Text.Json.JsonDocument.Parse("""{"id":1,"created_at":"2026-10-03T10:00:00+05:30"}""");

        var order = ShopifyOrder.Parse(document.RootElement);

        Assert.Equal(new DateTimeOffset(2026, 10, 3, 4, 30, 0, TimeSpan.Zero), order.CreatedAt);
        Assert.Equal(TimeSpan.Zero, order.CreatedAt.Offset);
    }

    [Theory]
    [InlineData("2026-10-03T04:30:00")]
    [InlineData("2026-10-03T10:00:00+05:30")]
    public void WooCommerceCreatedTimesAreReadInUtc(string dateCreatedGmt)
    {
        using var document = System.Text.Json.JsonDocument.Parse($$"""{"date_created_gmt":"{{dateCreatedGmt}}"}""");

        var createdAt = WooCommerceOrder.ProviderCreatedAt(document.RootElement);

        Assert.Equal(new DateTimeOffset(2026, 10, 3, 4, 30, 0, TimeSpan.Zero), createdAt);
        Assert.Equal(TimeSpan.Zero, createdAt!.Value.Offset);
    }
}
