using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Infrastructure.Persistence;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class B2HelperTests
{
    [Theory]
    [InlineData("net30", null, 30)]
    [InlineData("NET_45", null, 45)]
    [InlineData("net-15", null, 15)]
    [InlineData("net", (short)10, 10)]
    public void Net_terms_keep_their_day_count(string terms, short? days, int expected)
    {
        var result = CustomerPaymentTerms.Resolve(terms, days);

        Assert.Null(result.Error);
        Assert.Equal(PaymentTermsType.Net, result.Terms);
        Assert.Equal((short)expected, result.Days);
    }

    [Fact]
    public void Net_without_days_is_invalid()
    {
        Assert.Equal("PaymentTermsDays", CustomerPaymentTerms.Resolve("net", null).Field);
    }

    [Fact]
    public void Prepaid_drops_the_day_count()
    {
        var result = CustomerPaymentTerms.Resolve("prepaid", 30);

        Assert.Null(result.Error);
        Assert.Null(result.Days);
    }

    [Theory]
    [InlineData("net", (short)0)]
    [InlineData("custom", (short)366)]
    public void Day_count_must_be_between_1_and_365(string terms, short days)
    {
        Assert.Equal("PaymentTermsDays", CustomerPaymentTerms.Resolve(terms, days).Field);
    }

    [Fact]
    public void Unknown_terms_are_invalid()
    {
        Assert.Equal("PaymentTerms", CustomerPaymentTerms.Resolve("whenever", null).Field);
    }

    [Fact]
    public void Delivery_days_are_sorted_distinct_weekdays()
    {
        Assert.Null(CustomerDeliveryDays.Normalize([5, 1, 1, 0], out var days));
        Assert.Equal(new short[] { 0, 1, 5 }, days);
        Assert.NotNull(CustomerDeliveryDays.Normalize([7], out _));
    }

    private static readonly DateTimeOffset Sow = DateTimeOffset.Parse("2026-10-01T08:00:00Z");

    private static readonly PlannedTimeline Current = new(Sow.AddHours(-8), Sow, Sow.AddDays(3), Sow.AddDays(10));

    [Fact]
    public void Moving_sow_rederives_soak_and_light()
    {
        var moved = Sow.AddDays(2);

        var timeline = BatchTimeline.Recompute(Current, moved, null, null, null, soakHours: 8, germinationDays: 3);

        Assert.Equal(moved.AddHours(-8), timeline.SoakAt);
        Assert.Equal(moved.AddDays(3), timeline.LightAt);
        Assert.Equal(Current.HarvestAt, timeline.HarvestAt);
        Assert.Null(BatchTimeline.Validate(timeline));
    }

    [Fact]
    public void Light_never_passes_harvest()
    {
        var timeline = BatchTimeline.Recompute(Current, null, Sow.AddDays(2), null, null, soakHours: 0, germinationDays: 3);

        Assert.Equal(timeline.HarvestAt, timeline.LightAt);
        Assert.Null(BatchTimeline.Validate(timeline));
    }

    [Fact]
    public void Harvest_before_sow_is_invalid()
    {
        var timeline = BatchTimeline.Recompute(Current, null, Sow.AddDays(-1), null, Sow.AddDays(-1), 0, 0);

        Assert.Equal(nameof(UpdateBatchRequest.PlannedHarvestAt), BatchTimeline.Validate(timeline)?.Field);
    }

    [Fact]
    public void Report_range_covers_whole_farm_local_days()
    {
        var range = ReportWindow.ToUtcRange(new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 30), "America/New_York");

        Assert.Equal(DateTimeOffset.Parse("2026-09-01T04:00:00Z"), range.Start);
        Assert.Equal(DateTimeOffset.Parse("2026-10-01T04:00:00Z"), range.EndExclusive);
    }

    [Fact]
    public void Report_local_date_uses_farm_timezone()
    {
        var lateEvening = DateTimeOffset.Parse("2026-09-30T02:30:00Z");

        Assert.Equal(new DateOnly(2026, 9, 29), ReportWindow.LocalDate(lateEvening, "America/New_York"));
        Assert.Equal(new DateOnly(2026, 9, 30), ReportWindow.LocalDate(lateEvening, null));
    }
}
