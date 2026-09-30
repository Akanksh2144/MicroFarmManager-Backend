using MicroFarmManager.Api.Endpoints;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class B2OnboardingTests
{
    private static SaveOnboardingRequest Request(string? path = null, string? currency = null, string? jobTitle = null, string fullName = "Ada Grower") =>
        new(
            new OnboardingProfileDto(fullName, "ada@example.com", true, "", "owner", jobTitle),
            null!,
            null!,
            null!,
            path,
            currency);

    [Theory]
    [InlineData("join", true)]
    [InlineData(" JOIN ", true)]
    [InlineData("create", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public void Join_path_is_detected_so_completion_refuses_to_create_an_organization(string? path, bool isJoin)
    {
        Assert.Equal(isJoin, OnboardingCompletionRules.IsJoinPath(path));
    }

    [Fact]
    public void Valid_request_has_no_errors()
    {
        Assert.Empty(OnboardingCompletionRules.Validate(Request("create", "eur", "Head grower")));
        Assert.Empty(OnboardingCompletionRules.Validate(Request()));
    }

    [Theory]
    [InlineData("EURO")]
    [InlineData("E1R")]
    public void Currency_must_be_a_three_letter_code(string currency)
    {
        Assert.Contains("Currency", OnboardingCompletionRules.Validate(Request(currency: currency)).Keys);
    }

    [Fact]
    public void Currency_is_upper_cased_and_blank_means_default()
    {
        Assert.Equal("EUR", OnboardingCompletionRules.NormalizeCurrency(" eur "));
        Assert.Null(OnboardingCompletionRules.NormalizeCurrency(" "));
        Assert.Equal("USD", OnboardingCompletionRules.DefaultCurrency);
    }

    [Fact]
    public void Unknown_path_is_rejected()
    {
        Assert.Contains("Path", OnboardingCompletionRules.Validate(Request(path: "invite")).Keys);
    }

    [Fact]
    public void Profile_text_is_limited_to_one_hundred_characters()
    {
        var tooLong = new string('x', 101);

        Assert.Contains("Profile.JobTitle", OnboardingCompletionRules.Validate(Request(jobTitle: tooLong)).Keys);
        Assert.Contains("Profile.FullName", OnboardingCompletionRules.Validate(Request(fullName: tooLong)).Keys);
        Assert.Empty(OnboardingCompletionRules.Validate(Request(jobTitle: new string('x', 100))));
    }

    [Theory]
    [InlineData("Asia/Kolkata", true)]
    [InlineData("", true)]
    [InlineData("Mars/Olympus_Mons", false)]
    public void Farm_timezone_must_be_iana_when_given(string timezone, bool valid)
    {
        var request = Request() with { Farm = new OnboardingFarmDto("Farm", "farm", timezone, "IN", "metric", "") };

        Assert.Equal(!valid, OnboardingCompletionRules.Validate(request).ContainsKey("Farm.Timezone"));
    }
}
