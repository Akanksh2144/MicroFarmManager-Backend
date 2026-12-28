using MicroFarmManager.Api.Endpoints;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class B2OnboardingTests
{
    private static SaveOnboardingRequest Request(string? path = null, string? currency = null, string? jobTitle = null, string fullName = "Ada Grower") =>
        new(
            new OnboardingProfileDto(fullName, "ada@example.com", true, "", "owner", jobTitle),
            Farm: null,
            Path: path,
            Currency: currency);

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

    [Fact]
    public void Answers_must_come_from_the_fixed_lists()
    {
        Assert.Empty(OnboardingCompletionRules.Validate(Request() with
        {
            Sells = [.. OnboardingCompletionRules.SellsCodes],
            SellsOn = [.. OnboardingCompletionRules.SellsOnCodes],
        }));

        Assert.Contains("Sells", OnboardingCompletionRules.Validate(Request() with { Sells = ["food", "weapons"] }).Keys);
        Assert.Contains("Sells", OnboardingCompletionRules.Validate(Request() with { Sells = [] }).Keys);
        Assert.Contains("Sells", OnboardingCompletionRules.Validate(Request() with { Sells = [null!] }).Keys);
        Assert.Contains("SellsOn", OnboardingCompletionRules.Validate(Request() with { SellsOn = ["amazon"] }).Keys);
        // Skipped.
        Assert.Empty(OnboardingCompletionRules.Validate(Request() with { Sells = ["food"], SellsOn = [] }));
    }

    [Fact]
    public void Only_a_grower_gets_farming()
    {
        Assert.True(OnboardingCompletionRules.Grows(Request() with { Sells = ["food", "growing"] }));
        Assert.False(OnboardingCompletionRules.Grows(Request() with { Sells = ["food"] }));
        Assert.False(OnboardingCompletionRules.Grows(Request()));
    }

    [Theory]
    [InlineData("98765 43210", "+919876543210")]
    [InlineData("098765 43210", "+919876543210")]
    [InlineData("+91 98765-43210", "+919876543210")]
    [InlineData("91 98765 43210", "+919876543210")]
    [InlineData("+44 7700 900461", "+447700900461")]
    [InlineData("+91 98765 4321", null)]
    [InlineData("98765 4321", null)]
    [InlineData("44 7700 900461", null)]
    [InlineData("+91 12345 67890", null)]
    [InlineData("call me", null)]
    [InlineData(" ", null)]
    public void A_whatsapp_number_can_be_typed_any_usual_way(string typed, string? saved)
    {
        Assert.Equal(saved, OnboardingCompletionRules.NormalizeWhatsappNumber(typed));
        // Blank is fine, because the number is optional.
        Assert.Equal(
            saved is null && !string.IsNullOrWhiteSpace(typed),
            OnboardingCompletionRules.Validate(Request() with { WhatsappNumber = typed }).ContainsKey("WhatsappNumber"));
    }

    [Fact]
    public void A_brand_name_is_limited_to_one_hundred_characters()
    {
        var farm = new OnboardingFarmDto(new string('x', 101), "brand", "Asia/Kolkata", "IN", "metric", "");

        Assert.Contains("Farm.Name", OnboardingCompletionRules.Validate(Request() with { Farm = farm }).Keys);
        Assert.Empty(OnboardingCompletionRules.Validate(Request() with { Farm = farm with { Name = new string('x', 100) } }));
    }

    [Theory]
    [InlineData("anvi", "anvi-shop")]
    [InlineData("a-very-long-brand-name-that-uses-all-now", "a-very-long-brand-name-that-uses-al-shop")]
    [InlineData("a-very-long-brand-name-that-uses-it-dash", "a-very-long-brand-name-that-uses-it-shop")]
    public void Suggested_addresses_are_ones_a_brand_can_use(string taken, string first)
    {
        var ideas = OnboardingEndpoints.HandlesLike(taken);

        Assert.Equal(first, ideas[0]);
        Assert.All(ideas, idea => Assert.True(OnboardingEndpoints.IsValidHandle(idea), idea));
        Assert.Equal(ideas.Length, ideas.Distinct().Count());
    }
}
