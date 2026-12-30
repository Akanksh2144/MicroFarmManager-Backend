using MicroFarmManager.Api.Endpoints;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class HouseholdDeliveryTests
{
    [Fact]
    public void BlankSettingsAreValid()
    {
        var errors = HouseholdDeliveryEndpoints.Validate(
            new HouseholdDeliveryEndpoints.HouseholdDeliveryRequest(true, null, null, []),
            HouseholdDeliveryPricing.ChannelOneTime);

        Assert.Empty(errors);
    }

    [Fact]
    public void AFlatRateFormIsValid()
    {
        var errors = HouseholdDeliveryEndpoints.Validate(
            new HouseholdDeliveryEndpoints.HouseholdDeliveryRequest(
                true,
                500,
                200,
                [
                    new HouseholdDeliveryEndpoints.RateDto(
                        null, "Local delivery", "flat", 40, true, 0, null),
                ]),
            HouseholdDeliveryPricing.ChannelOneTime);

        Assert.Empty(errors);
    }

    [Fact]
    public void ContiguousDistanceBandsAreValid()
    {
        var errors = HouseholdDeliveryEndpoints.Validate(
            new HouseholdDeliveryEndpoints.HouseholdDeliveryRequest(
                false,
                null,
                null,
                [
                    new HouseholdDeliveryEndpoints.RateDto(
                        null,
                        "By distance",
                        "distance_bands",
                        null,
                        true,
                        0,
                        [
                            new HouseholdDeliveryEndpoints.BandDto(0, 5, 40),
                            new HouseholdDeliveryEndpoints.BandDto(5, 10, 70),
                            new HouseholdDeliveryEndpoints.BandDto(10, null, 100),
                        ]),
                ]),
            HouseholdDeliveryPricing.ChannelSubscription);

        Assert.Empty(errors);
    }

    [Fact]
    public void GapsInBandsAreRejected()
    {
        var errors = HouseholdDeliveryEndpoints.Validate(
            new HouseholdDeliveryEndpoints.HouseholdDeliveryRequest(
                false,
                null,
                null,
                [
                    new HouseholdDeliveryEndpoints.RateDto(
                        null,
                        "By distance",
                        "distance_bands",
                        null,
                        true,
                        0,
                        [
                            new HouseholdDeliveryEndpoints.BandDto(0, 5, 40),
                            new HouseholdDeliveryEndpoints.BandDto(6, 10, 70),
                        ]),
                ]),
            HouseholdDeliveryPricing.ChannelOneTime);

        Assert.Contains(errors.Keys, k => k.Contains("fromKm"));
    }

    [Fact]
    public void InvalidAmountsAreReportedTogether()
    {
        var errors = HouseholdDeliveryEndpoints.Validate(
            new HouseholdDeliveryEndpoints.HouseholdDeliveryRequest(
                true,
                1.234m,
                -10,
                [
                    new HouseholdDeliveryEndpoints.RateDto(
                        null, "Bad", "flat", -1, true, 0, null),
                ]),
            HouseholdDeliveryPricing.ChannelOneTime);

        Assert.Contains("freeDeliveryLimit", errors.Keys);
        Assert.Contains("minimumOrderAmount", errors.Keys);
        Assert.Contains("rates[0].flatFee", errors.Keys);
    }

    [Fact]
    public void ResolvePicksCheapestEligibleFlatRate()
    {
        var profile = new HouseholdDeliveryPricing.Profile(
            FreeDeliveryLimit: 500,
            MinimumOrderAmount: null,
            Rates:
            [
                new HouseholdDeliveryPricing.Rate("Near", "flat", 60, []),
                new HouseholdDeliveryPricing.Rate("Promo", "flat", 40, []),
            ]);

        var under = HouseholdDeliveryPricing.Resolve(profile, null, null, null, productSubtotal: 100);
        Assert.Equal(40, under.AppliedFee);
        Assert.Equal("Promo", under.RateName);

        var free = HouseholdDeliveryPricing.Resolve(profile, null, null, null, productSubtotal: 500);
        Assert.Equal(0, free.AppliedFee);
        Assert.Equal("Promo", free.RateName);
    }

    [Fact]
    public void FurtherThanTheLastDistanceCostsWhatTheLastOneDoes()
    {
        var origin = new HouseholdDeliveryPricing.Origin(12.97, 77.59);
        var profile = new HouseholdDeliveryPricing.Profile(
            null,
            null,
            [
                new HouseholdDeliveryPricing.Rate(
                    "Bands", "distance_bands", null, [new HouseholdDeliveryPricing.Band(0, 5, 40), new HouseholdDeliveryPricing.Band(5, 10, 70)]),
            ]);

        var far = HouseholdDeliveryPricing.Resolve(profile, origin, 13.33, 77.59, 0);
        Assert.InRange(far.DistanceKm!.Value, 39, 41);
        Assert.Equal(70, far.AppliedFee);
        Assert.Equal(70, HouseholdDeliveryPricing.Resolve(profile, origin, 13.03, 77.59, 0).AppliedFee);
        Assert.Equal(40, HouseholdDeliveryPricing.Resolve(profile, origin, 12.98, 77.59, 0).AppliedFee);
    }

    [Fact]
    public void ResolveMatchesDistanceBand()
    {
        var origin = new HouseholdDeliveryPricing.Origin(12.97, 77.59);
        var profile = new HouseholdDeliveryPricing.Profile(
            null,
            null,
            [
                new HouseholdDeliveryPricing.Rate(
                    "Bands",
                    "distance_bands",
                    null,
                    [
                        new HouseholdDeliveryPricing.Band(0, 5, 40),
                        new HouseholdDeliveryPricing.Band(5, 10, 70),
                        new HouseholdDeliveryPricing.Band(10, null, 100),
                    ]),
            ]);

        // ~0 km — same point
        var near = HouseholdDeliveryPricing.Resolve(profile, origin, 12.97, 77.59, 0);
        Assert.Equal(40, near.AppliedFee);
        Assert.Equal(0, near.DistanceKm);

        // No coords → open-ended band
        var offline = HouseholdDeliveryPricing.Resolve(profile, origin, null, null, 0);
        Assert.Equal(100, offline.AppliedFee);
    }

    [Fact]
    public void ZeroFlatFeeIsAllowed()
    {
        var errors = HouseholdDeliveryEndpoints.Validate(
            new HouseholdDeliveryEndpoints.HouseholdDeliveryRequest(
                true,
                null,
                0,
                [
                    new HouseholdDeliveryEndpoints.RateDto(
                        null, "Free", "flat", 0, true, 0, null),
                ]),
            HouseholdDeliveryPricing.ChannelOneTime);

        Assert.Empty(errors);
    }
}
