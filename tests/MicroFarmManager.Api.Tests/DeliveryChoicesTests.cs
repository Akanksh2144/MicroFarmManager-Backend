using MicroFarmManager.Api.Endpoints;
using Xunit;

namespace MicroFarmManager.Api.Tests;

/// <summary>What a pincode can have: every row of the plan's checkout table, and closing times where the brand is.</summary>
public sealed class DeliveryChoicesTests
{
    // Monday 11 January 2027, 2 pm in India.
    private static readonly DateOnly Monday = new(2027, 1, 11);
    private static readonly DateTimeOffset Now = At("14:00");

    private static readonly DeliverySlot Morning = new(Guid.NewGuid(), [], new(7, 0), new(10, 0), 1, new(20, 0), 2);
    private static readonly DeliverySlot Evening = new(Guid.NewGuid(), [], new(17, 0), new(20, 0), 0, new(15, 0), null);

    private static DateTimeOffset At(string time, int days = 0) =>
        new(Monday.AddDays(days).ToDateTime(TimeOnly.Parse(time)), TimeSpan.FromHours(5.5));

    private static DeliveryChoice Choice(string kind, string by = "own", decimal charge = 30m, decimal? free = null, DeliveryExpress? express = null) =>
        new(kind, by, charge, free, kind == "express" ? express ?? new DeliveryExpress(45, new(9, 0), new(21, 0), null) : null);

    private static DeliverySetup Setup(
        IReadOnlyList<DeliveryChoice>? choices = null, IReadOnlyList<DeliverySlot>? slots = null, bool inArea = true, bool riders = true,
        bool couriers = false, short[]? days = null, short before = 1, string cutoff = "18:00", int openExpress = 0) => new(
        inArea ? new CoveringZone(Guid.NewGuid(), "Kondapur", days ?? [], before, TimeOnly.Parse(cutoff)) : null,
        inArea ? null : AppDeliveryCoverage.PincodeNotCovered,
        200m,
        slots ?? [],
        choices ?? [],
        new Dictionary<(Guid, DateOnly), int>(),
        openExpress,
        riders,
        couriers,
        "Asia/Kolkata");

    private static string Kinds(DeliveryOffers offers) => string.Join(" ", offers.Choices.Select(c => $"{c.Kind}:{c.CarriedBy}"));

    private static string Times(DeliveryOffer offer, int day = 0) =>
        string.Join(" ", offer.Days[day].Times.Select(t => t.From + (t.IsFull ? "!" : string.Empty)));

    [Theory]
    // Riders only
    [InlineData(true, false, true, "choose", "today:own")]
    [InlineData(true, false, false, "outside", "")]
    // Couriers only
    [InlineData(false, true, true, "choose", "pick_day:courier")]
    [InlineData(false, true, false, "outside", "standard:courier")]
    // Both
    [InlineData(true, true, true, "choose", "today:own pick_day:courier")]
    [InlineData(true, true, false, "outside", "standard:courier")]
    // Neither: a date and the old charges, as before
    [InlineData(false, false, true, "date_only", "")]
    [InlineData(false, false, false, "date_only", "")]
    public void WhoDeliversDecidesWhatIsOffered(bool riders, bool couriers, bool inArea, string state, string kinds)
    {
        DeliveryChoice[] choices = inArea
            ? [Choice("today"), Choice("tomorrow", "off"), Choice("pick_day", "courier")]
            : [Choice("standard", "courier")];
        var offers = DeliveryChoices.Offers(Setup(choices, [Evening], inArea, riders, couriers), Now);
        Assert.Equal((state, kinds), (offers.State, Kinds(offers)));
    }

    [Fact]
    public void AnAreaNobodySetUpKeepsItsDate()
    {
        var offers = DeliveryChoices.Offers(Setup(), Now);
        Assert.Equal(("date_only", "Kondapur", 200m), (offers.State, offers.Area!.Name, offers.Area.MinimumOrder));
        Assert.Equal((null, null), DeliveryChoices.ForDay(Setup(), Now, Monday));
    }

    [Theory]
    [InlineData("14:59", "17:00")]
    [InlineData("15:00", null)]
    public void TodayEndsWhenItsLastTimeCloses(string time, string? open)
    {
        var offers = DeliveryChoices.Offers(Setup([Choice("today")], [Morning, Evening]), At(time));
        Assert.Equal(open, offers.Choices.Count == 0 ? null : Times(offers.Choices[0]));
    }

    [Theory]
    // 8 pm in India is 2:30 pm in UTC, so a server clock would still have the morning open.
    [InlineData("19:59", "07:00 17:00")]
    [InlineData("20:00", "17:00")]
    public void TomorrowsMorningClosesTheEveningBeforeWhereTheBrandIs(string time, string open) =>
        Assert.Equal(open, Times(DeliveryChoices.Offers(Setup([Choice("tomorrow")], [Morning, Evening]), At(time)).Choices[0]));

    [Fact]
    public void JustAfterMidnightInIndiaItIsAlreadyTheNextDay()
    {
        var offers = DeliveryChoices.Offers(Setup([Choice("today"), Choice("tomorrow")], [Evening]), At("00:05", 1));
        Assert.Equal([Monday.AddDays(1), Monday.AddDays(2)], offers.Choices.Select(c => c.Days[0].Date));
    }

    [Fact]
    public void AFullTimeStaysInTheListAndSaysSo()
    {
        var tomorrow = Monday.AddDays(1);
        var setup = Setup([Choice("tomorrow"), Choice("pick_day")], [Morning, Evening]) with
        {
            Orders = new Dictionary<(Guid, DateOnly), int> { [(Morning.Id, tomorrow)] = 2, [(Evening.Id, tomorrow)] = 500 },
        };
        var offers = DeliveryChoices.Offers(setup, Now);
        Assert.Equal("07:00! 17:00", Times(offers.Choices[0]));
        Assert.Equal("07:00 17:00", Times(offers.Choices[1], 1));

        var (error, _) = DeliveryChoices.Pick(setup, Now, new DeliveryPick("tomorrow", tomorrow, Morning.Id));
        Assert.NotNull(error);
        var (none, promise) = DeliveryChoices.Pick(setup, Now, new DeliveryPick("tomorrow", tomorrow, Evening.Id));
        Assert.Null(none);
        Assert.Equal((tomorrow, At("17:00", 1), At("20:00", 1)), (promise!.Day, promise.From!.Value, promise.Until!.Value));
    }

    [Theory]
    [InlineData("08:59", 0, false)]
    [InlineData("09:00", 2, true)]
    [InlineData("20:59", 0, true)]
    [InlineData("21:00", 0, false)]
    [InlineData("14:00", 3, false)]
    public void ExpressRunsInItsHoursWhileRidersCanKeepUp(string time, int open, bool isOffered)
    {
        var setup = Setup([Choice("express", express: new DeliveryExpress(45, new(9, 0), new(21, 0), 3))], openExpress: open);
        Assert.Equal(isOffered, DeliveryChoices.Offers(setup, At(time)).Choices.Count == 1);
        var (error, promise) = DeliveryChoices.Pick(setup, At(time), new DeliveryPick("express", null, null));
        Assert.Equal(isOffered, error is null);
        Assert.Equal(isOffered ? At(time).AddMinutes(45) : null, promise?.Until);
    }

    [Fact]
    public void ExpressIsOnlyOnDaysTheAreaDelivers() =>
        Assert.Empty(DeliveryChoices.Offers(Setup([Choice("express")], days: [2, 3]), Now).Choices);

    [Theory]
    [InlineData("own", "own", 2)]
    [InlineData("own", "off", 1)]
    [InlineData("off", "own", 0)]
    public void PickADayLeavesTodayAndTomorrowToTheirOwnChoices(string today, string tomorrow, int first)
    {
        var offers = DeliveryChoices.Offers(
            Setup([Choice("today", today), Choice("tomorrow", tomorrow), Choice("pick_day")], [Evening]), Now);
        var days = offers.Choices.Single(c => c.Kind == "pick_day").Days.Select(d => d.Date).ToList();
        Assert.Equal(Monday.AddDays(first), days[0]);
        Assert.Equal(Monday.AddDays(DeliveryChoices.DaysAhead), days[^1]);
        Assert.Equal((today == "off", tomorrow == "off"), (days.Contains(Monday), days.Contains(Monday.AddDays(1))));
    }

    [Fact]
    public void OnlyTheAreasDaysAndEachTimesOwnDaysCount()
    {
        // The area delivers on Tuesday and Friday, and its evening only on Friday.
        var setup = Setup([Choice("pick_day")], [Morning, Evening with { Days = [5] }], days: [2, 5]);
        var offer = DeliveryChoices.Offers(setup, Now).Choices[0];
        Assert.Equal([DayOfWeek.Tuesday, DayOfWeek.Friday], offer.Days.Take(2).Select(d => d.Date.DayOfWeek));
        Assert.Equal(("07:00", "07:00 17:00"), (Times(offer), Times(offer, 1)));
    }

    [Fact]
    public void WithoutTimesOnlyTheDayIsPromised()
    {
        var setup = Setup([Choice("tomorrow", charge: 30m, free: 500m)]);
        var (error, promise) = DeliveryChoices.Pick(setup, Now, new DeliveryPick("tomorrow", Monday.AddDays(1), null));
        Assert.Null(error);
        Assert.Equal((Monday.AddDays(1), null, null, null), (promise!.Day, promise.SlotId, promise.From, promise.Until));
        Assert.Equal([30m, 0m, 0m], new[] { 499.99m, 500m, 900m }.Select(promise.Price));
        Assert.Empty(DeliveryChoices.Offers(setup, At("18:00")).Choices);
    }

    [Fact]
    public void APickThatIsGoneOrHalfMadeIsRefused()
    {
        var setup = Setup([Choice("today"), Choice("tomorrow"), Choice("pick_day", "off")], [Morning, Evening]);
        foreach (var pick in new DeliveryPick[]
        {
            new("pick_day", Monday.AddDays(3), Evening.Id),
            new("express", null, null),
            new("today", Monday, null),
            new("today", Monday, Morning.Id),
            new("today", Monday.AddDays(-1), Evening.Id),
            new("tomorrow", Monday.AddDays(1), Guid.NewGuid()),
        })
        {
            var (error, promise) = DeliveryChoices.Pick(setup, Now, pick);
            Assert.True(error is not null && promise is null, pick.ToString());
        }
    }

    [Theory]
    [InlineData(0, "today", null)]
    [InlineData(1, "tomorrow", null)]
    [InlineData(4, "pick_day", null)]
    [InlineData(5, null, "This farm does not deliver to your area on that day.")]
    [InlineData(35, null, "Pick a day in the next 30 days.")]
    public void AnAppThatOnlyKnowsDatesGetsTheChoiceForThatDay(int ahead, string? kind, string? problem)
    {
        // Every day but Saturday.
        var setup = Setup([Choice("express"), Choice("today"), Choice("tomorrow"), Choice("pick_day")], [Morning, Evening], days: [0, 1, 2, 3, 4, 5]);
        var (why, promise) = DeliveryChoices.ForDay(setup, Now, Monday.AddDays(ahead));
        Assert.Equal((kind, problem), (promise?.Choice, why));
        Assert.Null(promise?.SlotId);
    }

    [Fact]
    public void AnAppThatOnlyKnowsDatesIsRefusedWhenADayIsFullOrClosed()
    {
        var setup = Setup([Choice("today")], [Evening with { MostOrders = 1 }]) with
        {
            Orders = new Dictionary<(Guid, DateOnly), int> { [(Evening.Id, Monday)] = 1 },
        };
        Assert.Equal("That delivery day is full. Pick another.", DeliveryChoices.ForDay(setup, Now, Monday).Problem);
        Assert.Equal("Orders for that delivery day have closed.", DeliveryChoices.ForDay(setup, At("15:00"), Monday).Problem);
    }
}
