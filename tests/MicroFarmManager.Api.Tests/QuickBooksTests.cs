using MicroFarmManager.Api.Integrations;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class QuickBooksTests
{
    private static QuickBooksOAuth OAuth(string secret = "client-secret", string? environment = null) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["QuickBooks:ClientId"] = "client-id",
            ["QuickBooks:ClientSecret"] = secret,
            ["QuickBooks:RedirectUrl"] = "https://app.example/integrations/quickbooks/callback",
            ["QuickBooks:Environment"] = environment,
        }).Build());

    [Fact]
    public void StateRoundTripsAndRejectsTamperingExpiryAndOtherSecrets()
    {
        var oauth = OAuth();
        var org = Guid.NewGuid();
        var user = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var state = oauth.SignState(org, user, now);

        var read = oauth.ReadState(state, now.AddMinutes(1));
        Assert.NotNull(read);
        Assert.Equal(org, read.OrganizationId);
        Assert.Equal(user, read.UserId);

        Assert.Null(oauth.ReadState(state, now.AddMinutes(11)));
        Assert.Null(oauth.ReadState(state[..^2] + "AA", now));
        Assert.Null(oauth.ReadState("not-a-state", now));
        Assert.Null(oauth.ReadState(null, now));
        Assert.Null(OAuth("another-secret").ReadState(state, now));
    }

    [Fact]
    public void AuthorizeUrlAsksForAccountingAndDefaultsToSandbox()
    {
        var oauth = OAuth();
        Assert.True(oauth.IsConfigured);
        Assert.Equal("sandbox", oauth.Environment);
        Assert.Equal("production", OAuth(environment: "Production").Environment);

        var url = oauth.AuthorizeUrl("abc.def");
        Assert.Equal(
            "https://appcenter.intuit.com/connect/oauth2?client_id=client-id&response_type=code&scope=com.intuit.quickbooks.accounting"
            + "&redirect_uri=https%3A%2F%2Fapp.example%2Fintegrations%2Fquickbooks%2Fcallback&state=abc.def",
            url);
    }

    [Theory]
    [InlineData("Green Bowl", "Green Bowl")]
    [InlineData("O'Brien's Cafe", @"O\'Brien\'s Cafe")]
    [InlineData(@"back\slash", @"back\\slash")]
    public void QueryLiteralEscapesQuotesAndBackslashes(string value, string expected) =>
        Assert.Equal(expected, QuickBooksSync.QueryLiteral(value));

    [Theory]
    [InlineData("5", "5")]
    [InlineData("5.00", "5")]
    [InlineData("12.5", "12.5")]
    [InlineData("0", "0")]
    [InlineData("7.125", "7.125")]
    public void TaxRatesAreKeyedWithoutTrailingZeros(string rate, string expected) =>
        Assert.Equal(expected, QuickBooksSync.RateKey(decimal.Parse(rate, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public void EachFarmsDeliveryFeeItemHasItsOwnStableKey()
    {
        var farm = Guid.NewGuid();
        var other = Guid.NewGuid();

        Assert.Equal(QuickBooksSync.DeliveryFeeItemKey(farm), QuickBooksSync.DeliveryFeeItemKey(farm));
        Assert.NotEqual(QuickBooksSync.DeliveryFeeItemKey(farm), QuickBooksSync.DeliveryFeeItemKey(other));
        Assert.NotEqual(farm, QuickBooksSync.DeliveryFeeItemKey(farm));
        Assert.NotEqual(Guid.Empty, QuickBooksSync.DeliveryFeeItemKey(farm));
    }

    [Fact]
    public void NamesDropColonsAndLineBreaksAndFitQuickBooksLimits()
    {
        Assert.Equal("Microgreens Pea Shoots", QuickBooksSync.SafeName("  Microgreens\r\n  Pea Shoots ", 100));
        Assert.Equal("Pea- Shoots 100g", QuickBooksSync.SafeName("Pea: Shoots\n100g", 100));
        Assert.Equal(100, QuickBooksSync.SafeName(new string('a', 150), 100).Length);
    }
}
