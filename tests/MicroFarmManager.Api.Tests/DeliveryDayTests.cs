using MicroFarmManager.Api.Endpoints;
using Xunit;

namespace MicroFarmManager.Api.Tests;

/// <summary>The order a rider does a day in, when an order without a rider turns urgent, and the times staff can agree.</summary>
public sealed class DeliveryDayTests
{
    // Monday 11 January 2027.
    private static readonly DateOnly Monday = new(2027, 1, 11);
    private static readonly Guid Ravi = Guid.NewGuid();

    private static DateTimeOffset At(string time) => new(Monday.ToDateTime(TimeOnly.Parse(time)), TimeSpan.FromHours(5.5));

    private static (DeliveryDayStop, short?) Stop(
        string number, string? from = null, string? until = null, string? choice = "today", short? saved = null,
        string? delivered = null, int daysLate = 0, bool hasRider = true) => (
        new DeliveryDayStop(
            Guid.NewGuid(), number, delivered is null ? "packed" : "delivered", Monday.AddDays(-daysLate), "Asha", null, "1 Test Lane", null,
            "Hyderabad", "500084", null, null, null, choice, from is null ? null : At(from), until is null ? null : At(until),
            hasRider ? Ravi : null, null, null, 0m, "INR", 1, null, null, false, null, null,
            delivered is null ? null : At(delivered), null, false, null),
        saved);

    private static string Order(params (DeliveryDayStop, short?)[] stops) =>
        string.Join(" ", DeliveryDay.InOrder(Monday, stops).Select(s => $"{s.Number?.ToString() ?? "-"}{s.OrderNumber}"));

    [Fact]
    public void ADayGoesByItsTimesAndOnlyInsideOneByTheSavedOrder() =>
        Assert.Equal("1late 2express 3a 4b 5c 6evening 7anytime", Order(
            Stop("anytime", choice: null, saved: 1),
            Stop("evening", "17:00", "20:00", saved: 1),
            Stop("c", "07:00", "10:00"),
            Stop("b", "07:00", "10:00", saved: 2),
            Stop("a", "07:00", "10:00", saved: 1),
            Stop("express", "09:15", "10:00", "express", saved: 9),
            Stop("late", "17:00", "20:00", saved: 5, daysLate: 1)));

    [Fact]
    public void WhatIsDoneKeepsTheOrderItWasDoneIn() =>
        Assert.Equal("1second 2first 3third", Order(
            Stop("first", "07:00", "10:00", saved: 1, delivered: "08:30"),
            Stop("second", "07:00", "10:00", saved: 2, delivered: "08:10"),
            Stop("third", "07:00", "10:00", saved: 3)));

    [Fact]
    public void NobodysStopsHaveNoNumber() => Assert.Equal("1mine -nobodys", Order(Stop("nobodys", "09:00", "11:00", hasRider: false), Stop("mine", "07:00", "10:00")));

    [Fact]
    public void AnOrderWithoutARiderTurnsUrgentInTime()
    {
        Assert.Equal(At("11:10"), DeliveryDay.RiderNeededBy(true, null, "express", At("11:00")));
        Assert.Equal(At("06:00"), DeliveryDay.RiderNeededBy(true, null, "tomorrow", At("07:00")));
        Assert.Null(DeliveryDay.RiderNeededBy(true, null, "today", null));
        Assert.Null(DeliveryDay.RiderNeededBy(true, Ravi, "today", At("07:00")));
        Assert.Null(DeliveryDay.RiderNeededBy(false, null, "today", At("07:00")));
    }

    [Fact]
    public void StaffCanAgreeAClosedOrFullTimeButNotOneThatIsOver()
    {
        var morning = new DeliverySlot(Guid.NewGuid(), [], new(7, 0), new(10, 0), 1, new(20, 0), 2);
        var evening = new DeliverySlot(Guid.NewGuid(), [1, 3], new(17, 0), new(20, 0), 0, new(12, 0), null);
        var days = DeliveryDay.NewTimes(
            [1, 2, 3], [morning, evening], new Dictionary<(Guid, DateOnly), int> { [(morning.Id, Monday.AddDays(1))] = 2 }, Monday.ToDateTime(new(14, 0)));
        Assert.Equal([1, 2, 3, 1, 2, 3, 1], days.Select(d => (int)d.Date.DayOfWeek));
        // At 2 pm the morning is over, and the evening stopped taking orders at 12.
        Assert.Equal(("17:00", false, true), Assert.Single(days[0].Times.Select(t => (t.From, t.IsFull, t.IsClosed))));
        Assert.Equal(("07:00", true, false), Assert.Single(days[1].Times.Select(t => (t.From, t.IsFull, t.IsClosed))));
        Assert.Equal(["07:00", "17:00"], days[2].Times.Select(t => t.From));
    }

    [Fact]
    public void TodayIsAlwaysThereForLaterToday()
    {
        var late = Monday.ToDateTime(new(21, 0));
        var closed = DeliveryDay.NewTimes([3], [new(Guid.NewGuid(), [], new(7, 0), new(10, 0), 0, new(6, 0), null)], new Dictionary<(Guid, DateOnly), int>(), late);
        Assert.Equal((Monday, 0), (closed[0].Date, closed[0].Times.Count));
        Assert.Equal(DeliveryDay.NewTimeDaysAhead + 1, DeliveryDay.NewTimes([], [], new Dictionary<(Guid, DateOnly), int>(), late).Count);
    }
}
