using MicroFarmManager.Api.Endpoints;
using Xunit;

namespace MicroFarmManager.Api.Tests;

/// <summary>What a row of a customer file turns into.</summary>
public sealed class CustomerFileRulesTests
{
    [Theory]
    [InlineData("9848012345", "+919848012345")]
    [InlineData("98480 12345", "+919848012345")]
    [InlineData("09848012345", "+919848012345")]
    [InlineData("+91 98480-12345", "+919848012345")]
    [InlineData("919848012345", "+919848012345")]
    [InlineData("0091 9848012345", "+919848012345")]
    [InlineData("+91 098480 12345", "+919848012345")]
    [InlineData("'+919848012345", "+919848012345")]
    [InlineData("9848012345.0", "+919848012345")]
    [InlineData("9.848012345E+09", "+919848012345")]
    [InlineData("9.19848012345E+11", "+919848012345")]
    [InlineData("040-2345 6789", "+914023456789")]
    [InlineData("+971 50 123 4567", "+971501234567")]
    // A spreadsheet that shortened the number has lost it.
    [InlineData("9.84801E+09", null)]
    [InlineData("9.1984801235E+11", null)]
    [InlineData("984801234", null)]
    [InlineData("98480123456", null)]
    [InlineData("1234567890", null)]
    [InlineData("9999999999", null)]
    [InlineData("0000000000", null)]
    [InlineData("+91 12345", null)]
    [InlineData("call later", null)]
    [InlineData("9848012345 ext 2", null)]
    [InlineData("", null)]
    public void AnIndianNumberIsReadHoweverItIsTyped(string typed, string? saved) =>
        Assert.Equal(saved, CustomerFileRules.Phone(typed, "IN"));

    [Fact]
    public void AnotherCountrysNumberStaysAsItIsTyped() =>
        Assert.Equal(("020 7946 0958", null), (CustomerFileRules.Phone("020 7946 0958", "GB"), CustomerFileRules.Phone("12345", "GB")));

    [Fact]
    public void ARowOfShopifysFileIsTidiedUp()
    {
        var person = Read(new CustomerFileLine(
            2, FirstName: " Asha ", LastName: "Rao", Phone: "'+919848012345", OtherPhone: "98480 99999", Email: "Asha@Example.COM",
            Company: "Asha's Kitchen", Line1: "12 Lake Road", City: "Hyderabad", State: "TG", Postal: "'500081", Country: "IN",
            Note: "Likes it cold", Offers: "no", PastOrders: "6", PastSpent: "4820.50"), fromShopify: true);

        Assert.Empty(person.Problems);
        Assert.Equal(
            ("Asha Rao", "+919848012345", "asha@example.com", "Asha's Kitchen", "12 Lake Road", "Hyderabad", "Telangana", "500081", "IN"),
            (Get(person, "name"), Get(person, "phone"), Get(person, "email"), Get(person, "company"), Get(person, "line1"), Get(person, "city"),
                Get(person, "state"), Get(person, "postal"), Get(person, "country")));
        // A second number isn't lost, and Shopify's no only means that nobody asked.
        Assert.Equal("Likes it cold\nOther phone: +919848099999", Get(person, "note"));
        Assert.Equal((null, "6", "4820.50"), (Get(person, "offers"), Get(person, "past_orders"), Get(person, "past_spent")));
    }

    [Theory]
    [InlineData("Yes", "true")]
    [InlineData(" agreed ", "true")]
    [InlineData("No", "false")]
    [InlineData("Not asked", null)]
    [InlineData("maybe", null)]
    [InlineData(null, null)]
    public void OnlyAClearAnswerAboutOffersCounts(string? typed, string? saved) =>
        Assert.Equal(saved, Get(Read(new CustomerFileLine(2, Name: "Asha", Offers: typed)), "offers"));

    [Fact]
    public void SomeoneWithoutANameIsNamedByWhatTheyHave()
    {
        Assert.Equal("Ela's Kitchen", Get(Read(new CustomerFileLine(2, Company: "Ela's Kitchen", Phone: "9848012345")), "name"));
        Assert.Equal("ela@example.com", Get(Read(new CustomerFileLine(2, Name: "-", Email: "Ela@example.com", Phone: "9848012345")), "name"));
        Assert.Equal("+919848012345", Get(Read(new CustomerFileLine(2, Name: "N/A", Phone: "9848012345")), "name"));
    }

    [Fact]
    public void WhatCantBeUsedIsLeftOutAndNamed()
    {
        var person = Read(new CustomerFileLine(
            2, Name: "Asha", Phone: "98480", Email: "asha@", Gst: "36ABC", Country: "Atlantis", PastOrders: "0", PastSpent: "Rs. 1,20,000"));
        Assert.Equal(["bad_phone", "bad_country", "bad_email", "bad_gst"], person.Problems);
        Assert.Equal(("Asha", null, null, null, "IN", null, null),
            (Get(person, "name"), Get(person, "phone"), Get(person, "email"), Get(person, "gst"), Get(person, "country"),
                Get(person, "past_orders"), Get(person, "past_spent")));

        Assert.Equal(["nobody"], Read(new CustomerFileLine(3, City: "Hyderabad")).Problems);
        var nobody = Read(new CustomerFileLine(4, Phone: "12"));
        Assert.Null(nobody.Details);
        Assert.Equal(["nobody", "bad_phone"], nobody.Problems);

        // One good number out of two is enough.
        var two = Read(new CustomerFileLine(5, Name: "Bala", Phone: "12 / 98480 12345", Gst: "36abcde1234f1z5", PastOrders: "3", PastSpent: "Rs. 1,20,000"));
        Assert.Empty(two.Problems);
        Assert.Equal(("+919848012345", "36ABCDE1234F1Z5", "120000"), (Get(two, "phone"), Get(two, "gst"), Get(two, "past_spent")));
    }

    [Fact]
    public void LongTextIsCutWithoutBreakingALetter()
    {
        var name = Get(Read(new CustomerFileLine(2, Name: new string('a', 149) + "😀 more")), "name")!;
        Assert.Equal(new string('a', 149), name);
        Assert.Equal("శ్రీ లక్ష్మి", Get(Read(new CustomerFileLine(2, Name: "శ్రీ లక్ష్మి")), "name"));
    }

    private static CustomerFilePerson Read(CustomerFileLine line, bool fromShopify = false) => CustomerFileRules.Read(line, fromShopify, "IN");

    private static string? Get(CustomerFilePerson person, string field) => person.Details?[field]?.ToString();
}
