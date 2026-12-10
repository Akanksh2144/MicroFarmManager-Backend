using MicroFarmManager.Api.Endpoints;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class AppDeliveryCoverageTests
{
    // 2026-12-14 is a Monday, 2026-12-15 a Tuesday, 2026-12-17 a Thursday.
    private static readonly DateOnly Monday = new(2026, 12, 14);
    private static readonly DateOnly Tuesday = new(2026, 12, 15);
    private static readonly DateOnly Thursday = new(2026, 12, 17);

    private static CoveringZone Zone(short[] days, short cutoffDaysBefore = 1, string cutoff = "18:00") =>
        new(Guid.NewGuid(), "North", days, cutoffDaysBefore, TimeOnly.Parse(cutoff));

    [Fact]
    public void DeliveryProblem_DayAndCutoffOpen_ReturnsNull()
    {
        var zone = Zone([1, 4]);
        // Monday delivery closes Sunday 18:00.
        Assert.Null(AppDeliveryCoverage.DeliveryProblem(zone, Monday, new DateTime(2026, 12, 13, 17, 59, 0)));
    }

    [Fact]
    public void DeliveryProblem_DayNotOneOfTheAreasDays_IsRefused()
    {
        var zone = Zone([1, 4]);
        var problem = AppDeliveryCoverage.DeliveryProblem(zone, Tuesday, new DateTime(2026, 12, 10, 9, 0, 0));
        Assert.Equal("This farm does not deliver to your area on that day.", problem);
    }

    [Fact]
    public void DeliveryProblem_AfterTheCutoff_IsRefused()
    {
        var zone = Zone([1, 4]);
        var problem = AppDeliveryCoverage.DeliveryProblem(zone, Monday, new DateTime(2026, 12, 13, 18, 0, 0));
        Assert.Equal("Orders for that delivery day have closed.", problem);
    }

    [Fact]
    public void DeliveryProblem_SameDayCutoffZero_ClosesAtCutoffTime()
    {
        var zone = Zone([4], cutoffDaysBefore: 0, cutoff: "10:00");
        Assert.Null(AppDeliveryCoverage.DeliveryProblem(zone, Thursday, new DateTime(2026, 12, 17, 9, 59, 0)));
        Assert.NotNull(AppDeliveryCoverage.DeliveryProblem(zone, Thursday, new DateTime(2026, 12, 17, 10, 0, 0)));
    }

    [Fact]
    public void DeliveryProblem_NoDeliveryDaysMeansAnyDay()
    {
        var zone = Zone([]);
        Assert.Null(AppDeliveryCoverage.DeliveryProblem(zone, Tuesday, new DateTime(2026, 12, 10, 9, 0, 0)));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(4, true)]
    [InlineData(2, false)]
    public void DeliversOnWeekday_ChecksTheAreasDays(int weekday, bool expected) =>
        Assert.Equal(expected, AppDeliveryCoverage.DeliversOnWeekday(Zone([1, 4]), weekday));

    [Fact]
    public void NextDeliveryDate_SkipsAClosedDay()
    {
        var zone = Zone([1, 4]);
        // Sunday 19:00: Monday closed at 18:00 that evening, so Thursday is next.
        Assert.Equal(Thursday, AppCheckoutEndpoints.NextDeliveryDate(zone, new DateTime(2026, 12, 13, 19, 0, 0)));
        // Sunday 17:00: Monday still open.
        Assert.Equal(Monday, AppCheckoutEndpoints.NextDeliveryDate(zone, new DateTime(2026, 12, 13, 17, 0, 0)));
    }

    [Fact]
    public void NextDeliveryDate_FindsTheNextOpenDeliveryDay()
    {
        // Sundays only, closing 7 days ahead at midnight: the first open Sunday is a week or more out.
        var zone = Zone([0], cutoffDaysBefore: 7, cutoff: "00:00");
        var next = AppCheckoutEndpoints.NextDeliveryDate(zone, new DateTime(2026, 12, 10, 12, 0, 0));
        Assert.Equal(new DateOnly(2026, 12, 20), next);
    }
}
