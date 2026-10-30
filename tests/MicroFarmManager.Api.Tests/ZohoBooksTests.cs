using System.Net;
using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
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
            + "ZohoBooks.settings.READ%2CZohoBooks.invoices.CREATE%2CZohoBooks.invoices.READ%2CZohoBooks.invoices.UPDATE%2C"
            + "ZohoBooks.customerpayments.CREATE%2CZohoBooks.customerpayments.READ"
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

    [Theory]
    [InlineData("9968", true, "9968")]
    [InlineData(" 9968 12 ", true, "996812")]
    [InlineData("", true, null)]
    [InlineData(null, true, null)]
    [InlineData("0709", false, null)]
    [InlineData("99", false, null)]
    [InlineData("996812345", false, null)]
    public void DeliveryFeeSacCodesAreServiceCodes(string? input, bool valid, string? expected)
    {
        Assert.Equal(valid, ZohoBooksSync.TrySac(input, out var code));
        if (valid)
        {
            Assert.Equal(expected, code);
        }
    }

    [Fact]
    public void DeliveryFeeSacCodeTellsAMissingFieldFromNull()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        const string Others = """
            "zohoOrganizationId":null,"farmStateCode":null,"defaultHsnCode":null,"taxMappings":null,"autoSync":null,"syncFrom":null
            """;

        var omitted = JsonSerializer.Deserialize<ZohoBooksEndpoints.UpdateRequest>($"{{{Others}}}", options);
        var cleared = JsonSerializer.Deserialize<ZohoBooksEndpoints.UpdateRequest>($"{{{Others},\"deliveryFeeSacCode\":null}}", options);
        var set = JsonSerializer.Deserialize<ZohoBooksEndpoints.UpdateRequest>($"{{{Others},\"deliveryFeeSacCode\":\"998311\"}}", options);

        Assert.Null(omitted!.DeliveryFeeSacCode);
        Assert.True(cleared!.DeliveryFeeSacCode!.IsSet);
        Assert.Null(cleared.DeliveryFeeSacCode.Value);
        Assert.True(set!.DeliveryFeeSacCode!.IsSet);
        Assert.Equal("998311", set.DeliveryFeeSacCode.Value);
    }

    [Theory]
    [InlineData(99, 7, 606.38, 86.62)]
    [InlineData(149, 3, 402.30, 44.70)]
    [InlineData(33.33, 3, 66.66, 33.33)]
    public void DiscountedLinesComeToTheFarmsSubtotalExactly(decimal unitPrice, int quantity, decimal subtotal, decimal discount)
    {
        Assert.Equal(discount, ZohoBooksSync.LineDiscount(unitPrice, quantity, subtotal));
        Assert.Equal(subtotal, unitPrice * quantity - discount);
        Assert.Null(ZohoBooksSync.LineDiscount(150m, 3, 450m));
    }

    [Fact]
    public void OnlyRoundingDifferencesAreAdjusted()
    {
        Assert.Equal(0m, ZohoBooksSync.RoundingAdjustment(1151.40m, 1151.40m, 3));
        Assert.Equal(-0.02m, ZohoBooksSync.RoundingAdjustment(1151.40m, 1151.42m, 3));
        Assert.Equal(0.02m, ZohoBooksSync.RoundingAdjustment(100m, 99.98m, 1));
        Assert.Null(ZohoBooksSync.RoundingAdjustment(100m, 99.97m, 1));
        Assert.Null(ZohoBooksSync.RoundingAdjustment(1151.40m, 1229.27m, 3));
    }

    /// <summary>
    /// The farm rounds each line's total once from the exact discounted amount; Zoho rounds the
    /// line amount, then (intra-state) CGST and SGST separately or (inter-state) IGST. Across
    /// these prices, discounts and both GST rates the gap stays within the adjustment allowed.
    /// </summary>
    [Theory]
    [InlineData(5, true)]
    [InlineData(5, false)]
    [InlineData(18, true)]
    [InlineData(18, false)]
    public void GstRoundingNeverOutgrowsTheAdjustment(decimal gst, bool intraState)
    {
        decimal[] prices = [1m, 9.99m, 33.33m, 49.5m, 99m, 149m, 249.75m];
        decimal[] discounts = [0m, 5m, 10m, 12.5m, 33.33m];
        var adjusted = 0;
        foreach (var price in prices)
        {
            foreach (var discount in discounts)
            {
                for (var quantity = 1; quantity <= 12; quantity++)
                {
                    var farm = OrderAmounts.Line(quantity, price, gst, discount);
                    var amount = price * quantity - (ZohoBooksSync.LineDiscount(price, quantity, farm.Subtotal) ?? 0m);
                    Assert.Equal(farm.Subtotal, amount);
                    var tax = intraState ? 2 * OrderAmounts.Money(amount * gst / 200m) : OrderAmounts.Money(amount * gst / 100m);
                    var adjustment = ZohoBooksSync.RoundingAdjustment(farm.Total, amount + tax, 1);
                    Assert.NotNull(adjustment);
                    adjusted += adjustment == 0 ? 0 : 1;
                }
            }
        }

        Assert.True(adjusted > 0);
    }

    [Fact]
    public void OnlyARejectedRefreshTokenNeedsReconnecting()
    {
        var revoked = new ZohoApiException("revoked", HttpStatusCode.OK, "invalid_code", token: true);
        Assert.True(revoked.NeedsReconnect);
        Assert.True(revoked.StopsRun);

        var keys = new ZohoApiException("keys", HttpStatusCode.OK, "invalid_client", token: true);
        Assert.False(keys.NeedsReconnect);
        Assert.True(keys.StopsRun);

        var refused = new ZohoApiException("not authorized", HttpStatusCode.Unauthorized, "57");
        Assert.False(refused.NeedsReconnect);
        Assert.True(refused.IsUnauthorized);
        Assert.True(refused.StopsRun);

        Assert.False(new ZohoApiException("duplicate", HttpStatusCode.BadRequest, "1001").StopsRun);
    }

    [Fact]
    public async Task TokenEndpointErrorsAreTokenErrorsEvenWithA200()
    {
        var client = Client(_ => Reply(HttpStatusCode.OK, """{"error":"invalid_client"}"""));
        var ex = await Assert.ThrowsAsync<ZohoApiException>(() => client.RefreshAsync("https://accounts.zoho.in", "refresh", CancellationToken.None));
        Assert.True(ex.IsTokenError);
        Assert.False(ex.NeedsReconnect);
        Assert.True(ex.StopsRun);

        client = Client(_ => Reply(HttpStatusCode.OK, """{"error":"invalid_code"}"""));
        ex = await Assert.ThrowsAsync<ZohoApiException>(() => client.RefreshAsync("https://accounts.zoho.in", "refresh", CancellationToken.None));
        Assert.True(ex.NeedsReconnect);

        client = Client(_ => Reply(HttpStatusCode.BadGateway, ""));
        ex = await Assert.ThrowsAsync<ZohoApiException>(() => client.RefreshAsync("https://accounts.zoho.in", "refresh", CancellationToken.None));
        Assert.True(ex.IsTokenError);
        Assert.False(ex.NeedsReconnect);
    }

    [Fact]
    public async Task BooksApi401KeepsZohosMessageAndDoesNotAskForAReconnect()
    {
        var client = Client(_ => Reply(HttpStatusCode.Unauthorized, """{"code":57,"message":"You are not authorized to perform this operation"}"""));
        var ex = await Assert.ThrowsAsync<ZohoApiException>(() => client.GetInvoiceAsync(Session, "1", CancellationToken.None));
        Assert.True(ex.IsUnauthorized);
        Assert.False(ex.NeedsReconnect);
        Assert.False(ex.IsTokenError);
        Assert.Equal("57", ex.Code);
        Assert.Equal("You are not authorized to perform this operation", ex.Message);
    }

    [Fact]
    public async Task InvoicesAreSavedWithOurNumberAndReturnZohosTotals()
    {
        var requests = new List<HttpRequestMessage>();
        var client = Client(request =>
        {
            requests.Add(request);
            return Reply(HttpStatusCode.OK, """{"code":0,"invoice":{"invoice_id":"77","status":"draft","total":1151.42,"balance":1151.42}}""");
        });

        var created = await client.SaveInvoiceAsync(Session, null, new { invoice_number = "SO-1" }, CancellationToken.None);
        Assert.Equal(new ZohoInvoice("77", "draft", 1151.42m, 1151.42m), created);
        await client.SaveInvoiceAsync(Session, "77", new { adjustment = -0.02m }, CancellationToken.None);

        Assert.Equal(HttpMethod.Post, requests[0].Method);
        Assert.Equal("https://www.zohoapis.in/books/v3/invoices?ignore_auto_number_generation=true&organization_id=600", requests[0].RequestUri!.ToString());
        Assert.Equal(HttpMethod.Put, requests[1].Method);
        Assert.Equal("https://www.zohoapis.in/books/v3/invoices/77?ignore_auto_number_generation=true&organization_id=600", requests[1].RequestUri!.ToString());
    }

    [Fact]
    public async Task PaymentsAreFoundByTheirReferenceForThatCustomerOnly()
    {
        Uri? asked = null;
        var client = Client(request =>
        {
            asked = request.RequestUri;
            return Reply(HttpStatusCode.OK, """
                {"code":0,"customerpayments":[
                    {"payment_id":"1","reference_number":"SO-10","customer_id":"999"},
                    {"payment_id":"2","reference_number":"SO-100","customer_id":"42"},
                    {"payment_id":"3","reference_number":"SO-10","customer_id":"42"}]}
                """);
        });

        Assert.Equal("3", await client.FindPaymentAsync(Session, "42", "SO-10", CancellationToken.None));
        Assert.Contains("reference_number=SO-10&customer_id=42", asked!.Query, StringComparison.Ordinal);
        Assert.Null(await client.FindPaymentAsync(Session, "42", "SO-11", CancellationToken.None));
    }

    private static readonly ZohoSession Session = new("https://www.zohoapis.in", "access", "600");

    private static ZohoBooksClient Client(Func<HttpRequestMessage, HttpResponseMessage> reply) =>
        new(new HttpClient(new StubHandler(reply)), OAuth());

    private static HttpResponseMessage Reply(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(reply(request));
    }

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
