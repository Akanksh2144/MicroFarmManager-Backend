using MicroFarmManager.Api.Integrations;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class ZohoBooksTests
{
    private static ZohoBooksOAuth OAuth(string secret = "client-secret") =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ZohoBooks:ClientId"] = "1000.CLIENT",
            ["ZohoBooks:ClientSecret"] = secret,
            ["ZohoBooks:RedirectUrl"] = "https://app.example/integrations/zoho-books/callback",
        }).Build());

    [Fact]
    public void AuthorizeUrlAsksForOfflineAccessToBooksOnly()
    {
        var oauth = OAuth();
        Assert.True(oauth.IsConfigured);
        Assert.Equal(
            "https://accounts.zoho.com/oauth/v2/auth?scope=ZohoBooks.contacts.CREATE%2CZohoBooks.contacts.READ%2CZohoBooks.settings.CREATE%2C"
            + "ZohoBooks.settings.READ%2CZohoBooks.invoices.CREATE%2CZohoBooks.invoices.READ%2CZohoBooks.customerpayments.CREATE"
            + "&client_id=1000.CLIENT&response_type=code&access_type=offline&prompt=consent"
            + "&redirect_uri=https%3A%2F%2Fapp.example%2Fintegrations%2Fzoho-books%2Fcallback&state=abc.def",
            oauth.AuthorizeUrl("abc.def"));
    }

    [Fact]
    public void StateRoundTripsAndIsNotInterchangeableWithQuickBooks()
    {
        var oauth = OAuth("shared-secret");
        var org = Guid.NewGuid();
        var user = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var state = oauth.SignState(org, user, now);

        var read = oauth.ReadState(state, now.AddMinutes(1));
        Assert.NotNull(read);
        Assert.Equal(org, read.OrganizationId);
        Assert.Equal(user, read.UserId);
        Assert.Null(oauth.ReadState(state, now.AddMinutes(11)));
        Assert.Null(OAuth("another-secret").ReadState(state, now));

        var quickBooks = new QuickBooksOAuth(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["QuickBooks:ClientSecret"] = "shared-secret",
        }).Build());
        Assert.Null(quickBooks.ReadState(state, now));
        Assert.Null(oauth.ReadState(quickBooks.SignState(org, user, now), now));
    }

    [Theory]
    [InlineData("https://accounts.zoho.in", "https://accounts.zoho.in")]
    [InlineData("https://accounts.zoho.com.au/", "https://accounts.zoho.com.au")]
    [InlineData("HTTPS://ACCOUNTS.ZOHO.EU", "https://accounts.zoho.eu")]
    [InlineData("https://accounts.zohocloud.ca", "https://accounts.zohocloud.ca")]
    [InlineData("https://accounts.zoho.in.example.com", null)]
    [InlineData("http://accounts.zoho.in", null)]
    [InlineData("https://evil.example/accounts.zoho.in", null)]
    [InlineData(null, null)]
    public void OnlyZohosAccountsServersAreTrusted(string? value, string? expected) =>
        Assert.Equal(expected, ZohoBooksOAuth.AccountsServer(value));

    [Theory]
    [InlineData("https://www.zohoapis.in", "https://www.zohoapis.in")]
    [InlineData("https://www.zohoapis.com/", "https://www.zohoapis.com")]
    [InlineData("https://www.zohoapis.in.example.com", null)]
    [InlineData("https://zohoapis.in", null)]
    public void OnlyZohosApiDomainsAreTrusted(string value, string? expected) =>
        Assert.Equal(expected, ZohoBooksOAuth.ApiDomain(value));

    [Theory]
    [InlineData("Karnataka", "KA")]
    [InlineData("  karnataka ", "KA")]
    [InlineData("KA", "KA")]
    [InlineData("IN-KA", "KA")]
    [InlineData("Orissa", "OD")]
    [InlineData("Andhra Pradesh", "AD")]
    [InlineData("AP", "AD")]
    [InlineData("TG", "TS")]
    [InlineData("Jammu & Kashmir", "JK")]
    [InlineData("New Delhi", "DL")]
    [InlineData("Tamilnadu", "TN")]
    [InlineData("California", null)]
    [InlineData("CA", null)]
    [InlineData("", null)]
    public void StatesAreReadAsFarmsTypeThem(string value, string? expected) =>
        Assert.Equal(expected, IndianStates.Code(value));

    [Theory]
    [InlineData("29ABCDE1234F1Z5", "KA")]
    [InlineData("27aapfu0939f1zv", "MH")]
    [InlineData("27 AAPFU 0939 F1ZV", "MH")]
    [InlineData("99ABCDE1234F1Z5", null)]
    [InlineData("29ABCDE1234", null)]
    [InlineData(null, null)]
    public void GstinPrefixNamesTheState(string? gstin, string? expected) =>
        Assert.Equal(expected, IndianStates.FromGstin(gstin));

    [Fact]
    public void PlaceOfSupplyIsWhereDeliveryEnds()
    {
        Assert.Equal("MH", ZohoBooksSync.PlaceOfSupply("Maharashtra", "Karnataka", "29ABCDE1234F1Z5", "Karnataka"));
        Assert.Equal("KA", ZohoBooksSync.PlaceOfSupply(null, "Karnataka", "27AAPFU0939F1ZV", null));
        Assert.Equal("MH", ZohoBooksSync.PlaceOfSupply(null, "Somewhere", "27AAPFU0939F1ZV", "Karnataka"));
        Assert.Equal("KA", ZohoBooksSync.PlaceOfSupply(null, null, null, "Karnataka"));
        Assert.Null(ZohoBooksSync.PlaceOfSupply(null, null, null, null));
    }

    [Theory]
    [InlineData("0709", true, "0709")]
    [InlineData("0709.99", true, "070999")]
    [InlineData(" 0709 99 90 ", true, "07099990")]
    [InlineData("", true, null)]
    [InlineData(null, true, null)]
    [InlineData("709", false, null)]
    [InlineData("123456789", false, null)]
    [InlineData("07AB", false, null)]
    public void HsnCodesAreFourToEightDigits(string? input, bool valid, string? expected)
    {
        Assert.Equal(valid, ZohoBooksSync.TryHsn(input, out var code));
        Assert.Equal(expected, code);
    }

    [Fact]
    public void TaxesAreSuggestedByPercentage()
    {
        ZohoTax[] gstTaxes =
        [
            new("1", "GST0", 0m, "tax_group", null), new("2", "IGST0", 0m, "tax", "igst"),
            new("3", "CGST2.5", 2.5m, "tax", "cgst"), new("4", "GST5", 5m, "tax_group", null), new("5", "IGST5", 5m, "tax", "igst"),
        ];
        Assert.True(ZohoBooksSync.IsGstOrganization(gstTaxes));
        var gst = ZohoBooksSync.SuggestTaxes(["0", "5", "12"], gstTaxes, gst: true);
        Assert.Equal(new ZohoBooksSync.TaxPair("1", "2"), gst["0"]);
        Assert.Equal(new ZohoBooksSync.TaxPair("4", "5"), gst["5"]);
        Assert.False(gst.ContainsKey("12"));

        ZohoTax[] vat = [new("8", "VAT 5%", 5m, "tax", null)];
        Assert.False(ZohoBooksSync.IsGstOrganization(vat));
        var plain = ZohoBooksSync.SuggestTaxes(["0", "5"], vat, gst: false);
        Assert.Equal(new ZohoBooksSync.TaxPair("8", null), Assert.Single(plain).Value);
    }

    [Theory]
    [InlineData("cash", "cash")]
    [InlineData("check", "check")]
    [InlineData("credit_card", "creditcard")]
    [InlineData("bank_transfer_ach", "banktransfer")]
    [InlineData("wire_transfer", "bankremittance")]
    [InlineData("digital_wallet", "others")]
    [InlineData(null, "others")]
    public void PaymentMethodsMapToZohoModes(string? method, string expected) =>
        Assert.Equal(expected, ZohoBooksSync.PaymentMode(method));

    [Fact]
    public void DeliveryFeeItemKeyIsStablePerFarmAndSeparateFromQuickBooks()
    {
        var farm = Guid.NewGuid();
        Assert.Equal(ZohoBooksSync.DeliveryFeeItemKey(farm), ZohoBooksSync.DeliveryFeeItemKey(farm));
        Assert.NotEqual(ZohoBooksSync.DeliveryFeeItemKey(farm), ZohoBooksSync.DeliveryFeeItemKey(Guid.NewGuid()));
        Assert.NotEqual(QuickBooksSync.DeliveryFeeItemKey(farm), ZohoBooksSync.DeliveryFeeItemKey(farm));
        Assert.NotEqual(farm, ZohoBooksSync.DeliveryFeeItemKey(farm));
    }
}
