using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Security;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class ReferralCodeTests
{
    [Theory]
    [InlineData("7kq2-mxrt", "7KQ2MXRT")]
    [InlineData("  7KQ2 MXRT ", "7KQ2MXRT")]
    [InlineData("abcd", "ABCD")]
    public void NormalizeStripsSeparatorsAndUppercases(string input, string expected) =>
        Assert.Equal(expected, ReferralCodes.Normalize(input));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" - - ")]
    [InlineData("ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789")]
    public void NormalizeRejectsBlankOrOverlongCodes(string? input) =>
        Assert.Null(ReferralCodes.Normalize(input));

    [Theory]
    [InlineData("link", "link")]
    [InlineData(" CODE ", "code")]
    [InlineData("email_invite", null)]
    [InlineData(null, null)]
    public void NormalizeSourceAcceptsOnlyLinkOrCode(string? input, string? expected) =>
        Assert.Equal(expected, ReferralCodes.NormalizeSource(input));

    [Fact]
    public void ParseInviteEmailsLowercasesAndDeduplicates()
    {
        var (emails, errors) = ReferralCodes.ParseInviteEmails([" Grower@Farm.com ", "grower@farm.com", "", "two@farm.co"]);

        Assert.Empty(errors);
        Assert.Equal(["grower@farm.com", "two@farm.co"], emails);
    }

    [Fact]
    public void ParseInviteEmailsRequiresAtLeastOne()
    {
        var (_, errors) = ReferralCodes.ParseInviteEmails(["  "]);
        Assert.Contains("Emails", errors.Keys);
    }

    [Fact]
    public void ParseInviteEmailsRejectsInvalidAddresses()
    {
        var (_, errors) = ReferralCodes.ParseInviteEmails(["ok@farm.com", "not-an-email"]);
        Assert.Contains("not-an-email", errors["Emails"][0]);
    }

    [Fact]
    public void ParseInviteEmailsCapsTheBatchSize()
    {
        var many = Enumerable.Range(0, ReferralEndpoints.MaxInvitesPerRequest + 1).Select(i => $"g{i}@farm.com");
        var (_, errors) = ReferralCodes.ParseInviteEmails(many);
        Assert.Contains("Emails", errors.Keys);
    }
}

public sealed class ReferralSummaryBuilderTests
{
    private const string MilestonesJson = """
        [
          {"key": "ten_referrals", "threshold": 10, "days": 90, "lifetime_discount_percent": 20, "label": "10 farms referred"},
          {"key": "three_referrals", "threshold": 3, "days": 30, "label": "3 farms referred"},
          {"key": "grower_ambassador", "threshold": 5, "days": 0, "badge": "Grower Ambassador", "label": "Grower Ambassador"},
          {"key": "", "threshold": 1},
          {"threshold": 2},
          "not an object"
        ]
        """;

    private static readonly DateTimeOffset Now = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);

    private static ReferralSettings Settings() =>
        new(true, 30, 14, 7, 12, ReferralSummaryBuilder.ParseMilestones(MilestonesJson));

    private static ReferralItem Referral(string status) =>
        new(Guid.NewGuid(), "Leafy Co", status, "link", Now.AddDays(-10), null, null, null);

    [Fact]
    public void ParseMilestonesSkipsInvalidEntriesAndSortsByThreshold()
    {
        var rules = ReferralSummaryBuilder.ParseMilestones(MilestonesJson);

        Assert.Equal(["three_referrals", "grower_ambassador", "ten_referrals"], rules.Select(r => r.Key));
        Assert.Equal("Grower Ambassador", rules[1].Badge);
        Assert.Equal(20, rules[2].LifetimeDiscountPercent);
    }

    [Fact]
    public void ParseMilestonesReturnsEmptyForNonArrays() =>
        Assert.Empty(ReferralSummaryBuilder.ParseMilestones("{}"));

    [Fact]
    public void BuildCountsStatusesAndQualifiedReferrals()
    {
        var summary = ReferralSummaryBuilder.Build(
            "7KQ2MXRT",
            "https://app.example/r/7KQ2MXRT",
            Settings(),
            [Referral("pending"), Referral("qualified"), Referral("rewarded"), Referral("rewarded"), Referral("rejected")],
            [],
            []);

        Assert.Equal(new ReferralCountsResponse(1, 1, 2, 1, 5), summary.Counts);
        Assert.Equal(3, summary.QualifiedCount);
        Assert.Equal("three_referrals", summary.NextMilestone?.Key);
        Assert.Equal(14, summary.Rules.RefereeBonusDays);
    }

    [Fact]
    public void BuildSumsDaysAndUnspentCreditAndMarksReachedMilestones()
    {
        var ledger = new List<RewardLedgerItem>
        {
            new(Guid.NewGuid(), "subscription_days", 30, null, null, null, Now.AddDays(-3), null),
            new(Guid.NewGuid(), "credit", 1900, "USD", null, null, Now.AddDays(-3), null),
            new(Guid.NewGuid(), "credit", 1900, "USD", null, null, Now.AddDays(-2), null),
            new(Guid.NewGuid(), "credit", 50000, "INR", null, null, Now.AddDays(-2), null),
            new(Guid.NewGuid(), "credit", 1900, "USD", null, null, Now.AddDays(-40), Now.AddDays(-30)),
            new(Guid.NewGuid(), "milestone", 30, null, "three_referrals", "3 farms referred", Now.AddDays(-1), null),
            new(Guid.NewGuid(), "milestone", 0, null, "grower_ambassador", "Grower Ambassador", Now, null),
        };

        var summary = ReferralSummaryBuilder.Build("CODE", "url", Settings(), [Referral("rewarded")], ledger, []);

        Assert.Equal(60, summary.DaysEarned);
        Assert.Equal([new ReferralCreditBalance("INR", 50000), new ReferralCreditBalance("USD", 3800)], summary.Credit);
        Assert.Equal(["Grower Ambassador"], summary.Badges);
        Assert.Null(summary.LifetimeDiscountPercent);
        Assert.Equal("ten_referrals", summary.NextMilestone?.Key);
        Assert.True(summary.Milestones.Single(m => m.Key == "three_referrals").Reached);
        Assert.Equal(Now.AddDays(-1), summary.Milestones.Single(m => m.Key == "three_referrals").ReachedAt);
        Assert.Equal(7, summary.Rewards.Count);
    }

    [Fact]
    public void BuildReportsTheLifetimeDiscountOnceTheMilestoneIsReached()
    {
        var ledger = new List<RewardLedgerItem>
        {
            new(Guid.NewGuid(), "milestone", 90, null, "ten_referrals", null, Now, null),
        };

        var summary = ReferralSummaryBuilder.Build("CODE", "url", Settings(), [], ledger, []);

        Assert.Equal(20, summary.LifetimeDiscountPercent);
        Assert.Equal("10 farms referred", summary.Milestones.Single(m => m.Key == "ten_referrals").Label);
    }

    [Fact]
    public void BuildWithDisabledSettingsHasNoMilestones()
    {
        var summary = ReferralSummaryBuilder.Build("CODE", "url", ReferralSettings.Disabled, [], [], []);

        Assert.False(summary.Enabled);
        Assert.Empty(summary.Milestones);
        Assert.Null(summary.NextMilestone);
        Assert.Empty(summary.Credit);
    }
}

public sealed class ReferralPreTenantRouteTests
{
    [Theory]
    [InlineData("GET", "/api/v1/referrals/validate/7KQ2MXRT", true)]
    [InlineData("POST", "/api/v1/referrals/validate/7KQ2MXRT", false)]
    [InlineData("GET", "/api/v1/admin/referrals", true)]
    [InlineData("POST", "/api/v1/admin/referrals/00000000-0000-0000-0000-000000000001/reject", true)]
    [InlineData("GET", "/api/v1/referrals", false)]
    [InlineData("POST", "/api/v1/referrals/invites", false)]
    public void OnlyCodeLookupAndAdminReviewRunWithoutAFarm(string method, string path, bool expected)
    {
        var context = new DefaultHttpContext { Request = { Method = method, Path = path } };
        Assert.Equal(expected, TenantResolutionMiddleware.IsPreTenantRequest(context.Request));
    }
}
