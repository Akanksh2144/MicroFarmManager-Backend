using MicroFarmManager.Api.Endpoints;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public class DeliveryTripEarningsTests
{
    [Theory]
    [InlineData(850, 0.85)]
    [InlineData(4500, 4.5)]
    [InlineData(22000, 22)]
    [InlineData(12500, 13)]
    public void BillableKilometersMatchesDisplayedDistance(int meters, decimal expected) =>
        Assert.Equal(expected, DeliveryTripEarnings.BillableKilometers(meters));

    [Fact]
    public void SumAddsBothGates()
    {
        var earnings = DeliveryTripEarnings.Compute(
            plannedMeters: 22_000,
            successfulStops: 6,
            perKmMinor: 1_000,
            perStopMinor: 2_000,
            combine: DeliveryTripEarnings.CombineSum,
            currency: "INR");

        Assert.NotNull(earnings);
        Assert.Equal(22_000, earnings!.DistanceMinor);
        Assert.Equal(12_000, earnings.StopsMinor);
        Assert.Equal(34_000, earnings.TotalMinor);
        Assert.True(earnings.DistanceCounted);
        Assert.True(earnings.StopsCounted);
        Assert.Equal(DeliveryTripEarnings.CombineSum, earnings.Combine);
    }

    [Fact]
    public void MaxPaysTheHigherGateOnly()
    {
        var earnings = DeliveryTripEarnings.Compute(
            plannedMeters: 22_000,
            successfulStops: 6,
            perKmMinor: 1_000,
            perStopMinor: 2_000,
            combine: DeliveryTripEarnings.CombineMax,
            currency: "INR");

        Assert.NotNull(earnings);
        Assert.Equal(22_000, earnings!.DistanceMinor);
        Assert.Equal(12_000, earnings.StopsMinor);
        Assert.Equal(22_000, earnings.TotalMinor);
        Assert.True(earnings.DistanceCounted);
        Assert.False(earnings.StopsCounted);
    }

    [Fact]
    public void MaxTieCountsBothRowsOnce()
    {
        var earnings = DeliveryTripEarnings.Compute(
            plannedMeters: 10_000,
            successfulStops: 5,
            perKmMinor: 1_000,
            perStopMinor: 2_000,
            combine: DeliveryTripEarnings.CombineMax,
            currency: "INR");

        Assert.NotNull(earnings);
        Assert.Equal(10_000, earnings!.DistanceMinor);
        Assert.Equal(10_000, earnings.StopsMinor);
        Assert.Equal(10_000, earnings.TotalMinor);
        Assert.True(earnings.DistanceCounted);
        Assert.True(earnings.StopsCounted);
    }

    [Fact]
    public void KilometreGateOnly()
    {
        var earnings = DeliveryTripEarnings.Compute(
            plannedMeters: 22_000,
            successfulStops: 6,
            perKmMinor: 1_000,
            perStopMinor: null,
            combine: DeliveryTripEarnings.CombineSum,
            currency: "INR");

        Assert.NotNull(earnings);
        Assert.Equal(22_000, earnings!.TotalMinor);
        Assert.Null(earnings.StopsMinor);
        Assert.True(earnings.DistanceCounted);
        Assert.False(earnings.StopsCounted);
    }

    [Fact]
    public void StopGateOnly()
    {
        var earnings = DeliveryTripEarnings.Compute(
            plannedMeters: 22_000,
            successfulStops: 6,
            perKmMinor: null,
            perStopMinor: 2_000,
            combine: DeliveryTripEarnings.CombineSum,
            currency: "INR");

        Assert.NotNull(earnings);
        Assert.Equal(12_000, earnings!.TotalMinor);
        Assert.Null(earnings.DistanceMinor);
        Assert.False(earnings.DistanceCounted);
        Assert.True(earnings.StopsCounted);
    }

    [Fact]
    public void BothGatesOffReturnsNull() =>
        Assert.Null(DeliveryTripEarnings.Compute(22_000, 6, null, null, DeliveryTripEarnings.CombineSum, "INR"));

    [Fact]
    public void MissingPlannedDistanceContributesZeroForKilometreGate()
    {
        var earnings = DeliveryTripEarnings.Compute(
            plannedMeters: null,
            successfulStops: 6,
            perKmMinor: 1_000,
            perStopMinor: 2_000,
            combine: DeliveryTripEarnings.CombineSum,
            currency: "INR");

        Assert.NotNull(earnings);
        Assert.Equal(0, earnings!.DistanceMinor);
        Assert.Equal(12_000, earnings.StopsMinor);
        Assert.Equal(12_000, earnings.TotalMinor);
    }
}
