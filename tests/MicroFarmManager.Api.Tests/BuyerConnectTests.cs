using System.Net;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class BuyerConnectTests
{
    [Theory]
    [InlineData("PA2ZSTM3", "PA2Z-STM3")]
    [InlineData("ABC", "ABC")]
    public void DisplaySplitsEightCharacterCodes(string code, string expected) =>
        Assert.Equal(expected, BuyerConnectEndpoints.Display(code));

    [Fact]
    public void ShareUrlUsesTheFarmPathOnThePublicUrl()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["App:PublicUrl"] = "https://www.microfarmmanager.com/" })
            .Build();

        Assert.Equal("https://www.microfarmmanager.com/f/PA2ZSTM3", BuyerConnectEndpoints.ShareUrl(configuration, "PA2ZSTM3"));
    }

    [Fact]
    public void ShareUrlFallsBackToTheAppUrl() =>
        Assert.Equal(
            $"{ReferralEndpoints.DefaultAppUrl}/f/PA2ZSTM3",
            BuyerConnectEndpoints.ShareUrl(new ConfigurationBuilder().Build(), "PA2ZSTM3"));

    [Theory]
    [InlineData("GET", "/api/v1/buyer-connect/lookup/PA2ZSTM3", true)]
    [InlineData("GET", "/api/v1/buyer-connect", false)]
    [InlineData("POST", "/api/v1/buyer-connect/rotate", false)]
    [InlineData("POST", "/api/v1/buyer-connect/lookup/PA2ZSTM3", false)]
    [InlineData("GET", "/api/v1/buyer-connect/requests", false)]
    [InlineData("GET", "/api/v1/buyer/connections", true)]
    [InlineData("POST", "/api/v1/buyer/connections", true)]
    [InlineData("DELETE", "/api/v1/buyer/connections/5f0c2a59-7d7a-4d43-a5a4-0f8f1b4a9e10", true)]
    [InlineData("GET", "/api/v1/buyers", false)]
    public void OnlyBuyerRoutesAndTheLookupRunWithoutAFarm(string method, string path, bool expected)
    {
        var request = new DefaultHttpContext { Request = { Method = method, Path = path } }.Request;

        Assert.Equal(expected, TenantResolutionMiddleware.IsPreTenantRequest(request));
    }

    [Fact]
    public void TheDemoNoticeRunsWithoutAFarm()
    {
        var request = new DefaultHttpContext { Request = { Method = "POST", Path = "/api/v1/deliveries/test-notice" } }.Request;

        Assert.True(TenantResolutionMiddleware.IsPreTenantRequest(request));
        Assert.False(TenantResolutionMiddleware.IsPreTenantRequest(
            new DefaultHttpContext { Request = { Method = "GET", Path = "/api/v1/deliveries/test-notice" } }.Request));
    }

    [Theory]
    [InlineData("9848011223", "9848011223")]
    [InlineData("919848011223", "9848011223")]
    [InlineData("+91 98480 11223", "9848011223")]
    [InlineData("09848011223", "9848011223")]
    public void AnIndianMobileBecomesATenDigitNumber(string raw, string number)
    {
        var mobile = DemoDeliveryNotice.IndianMobile(raw);

        Assert.NotNull(mobile);
        Assert.Equal("+91", mobile!.Value.CountryCode);
        Assert.Equal(number, mobile.Value.Number);
    }

    [Theory]
    [InlineData("")]
    [InlineData("NA")]
    [InlineData("12345")]
    [InlineData("5848011223")]
    public void AMissingOrShortNumberIsNotMessaged(string raw) =>
        Assert.Null(DemoDeliveryNotice.IndianMobile(raw));

    [Fact]
    public void TheHiddenCopyIsNotAlsoTheRecipient()
    {
        var copies = DemoDeliveryNotice.OwnerCopies(
            "akanksh2144@gmail.com, mgmhyderabad@gmail.com",
            "mgmhyderabad@gmail.com");

        Assert.Equal(["akanksh2144@gmail.com"], copies);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-an-email")]
    public void ABlankCopyListSendsToTheOwnerOnly(string? raw) =>
        Assert.Empty(DemoDeliveryNotice.OwnerCopies(raw, "mgmhyderabad@gmail.com"));

    [Fact]
    public async Task ADeliveredStopMailsTheOwnerAndHidesTheCopy()
    {
        var email = new RecordingEmail();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DeliveryTest:AllowedEmails"] = "driver@example.com",
                ["DeliveryTest:OwnerEmail"] = "mgmhyderabad@gmail.com",
                ["DeliveryTest:OwnerBcc"] = "akanksh2144@gmail.com",
            })
            .Build();

        await DemoDeliveryNotice.SendAsync(
            new DemoDeliveryNoticeRequest("Green Bowl", null, null, null, null, null, null, null, null, null),
            SignedInAs("driver@example.com"),
            email,
            new SilentWhatsApp(),
            configuration,
            NullLoggerFactory.Instance,
            CancellationToken.None);

        Assert.Equal("mgmhyderabad@gmail.com", email.To);
        Assert.Equal(["akanksh2144@gmail.com"], email.Bcc);
    }

    [Fact]
    public async Task ALoginThatIsNotListedSendsNothing()
    {
        var email = new RecordingEmail();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DeliveryTest:AllowedEmails"] = "driver@example.com",
                ["DeliveryTest:OwnerEmail"] = "owner@example.com",
            })
            .Build();

        var result = await DemoDeliveryNotice.SendAsync(
            new DemoDeliveryNoticeRequest("Green Bowl", "9876543210", null, null, null, null, null, null, null, null),
            SignedInAs("someone-else@example.com"),
            email,
            new SilentWhatsApp(),
            configuration,
            NullLoggerFactory.Instance,
            CancellationToken.None);

        Assert.Equal(403, Assert.IsAssignableFrom<Microsoft.AspNetCore.Http.IStatusCodeHttpResult>(result).StatusCode);
        Assert.Null(email.To);
    }

    [Theory]
    [InlineData("driver@example.com", "Driver@Example.com", true)]
    [InlineData("a@example.com, driver@example.com", "driver@example.com", true)]
    [InlineData("driver@example.com", "river@example.com", false)]
    [InlineData("driver@example.com", null, false)]
    [InlineData("", "driver@example.com", false)]
    [InlineData(null, "driver@example.com", false)]
    [InlineData("", "", false)]
    public void OnlyListedLoginsMaySendTestMessages(string? allowed, string? email, bool expected) =>
        Assert.Equal(expected, DemoDeliveryNotice.IsAllowed(allowed, email));

    private static System.Security.Claims.ClaimsPrincipal SignedInAs(string email) =>
        new(new System.Security.Claims.ClaimsIdentity([new System.Security.Claims.Claim("email", email)], "test"));

    private sealed class RecordingEmail : IEmailSender
    {
        public bool Configured => true;

        public string? To { get; private set; }

        public IReadOnlyList<string>? Bcc { get; private set; }

        public Task SendAsync(
            string to,
            string subject,
            string html,
            string text,
            CancellationToken cancellationToken,
            IReadOnlyList<EmailAttachment>? attachments = null,
            IReadOnlyList<string>? bcc = null)
        {
            To = to;
            Bcc = bcc;
            return Task.CompletedTask;
        }
    }

    private sealed class SilentWhatsApp : IInteraktWhatsApp
    {
        public bool Configured => false;

        public Task SendDeliveredAsync(string countryCode, string phoneNumber, string customerName, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    [Fact]
    public async Task InteraktWhatsAppSendsBufferedJsonWithContentLength()
    {
        HttpRequestMessage? captured = null;
        long? contentLength = null;
        var handler = new RecordingHttpHandler((req, _) =>
        {
            captured = req;
            contentLength = req.Content?.Headers.ContentLength;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created));
        });
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Interakt:ApiKey"] = "dGVzdC1rZXk=",
                ["Interakt:TemplateName"] = "deliveryupdated",
                ["Interakt:LanguageCode"] = "en",
            })
            .Build();
        var whatsApp = new InteraktWhatsApp(new HttpClient(handler), configuration);

        await whatsApp.SendDeliveredAsync("+91", "7680979214", "Chithra", CancellationToken.None);

        Assert.NotNull(captured);
        Assert.NotEqual(true, captured!.Headers.TransferEncodingChunked);
        Assert.NotNull(contentLength);
        Assert.True(contentLength > 0);
    }

    private sealed class RecordingHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    [Fact]
    public void TheRoadPathRunsWithoutAFarm()
    {
        var path = new DefaultHttpContext { Request = { Method = "POST", Path = "/api/v1/deliveries/path" } }.Request;
        var stopOrder = new DefaultHttpContext { Request = { Method = "POST", Path = "/api/v1/deliveries/stop-order" } }.Request;

        Assert.True(TenantResolutionMiddleware.IsPreTenantRequest(path));
        Assert.True(TenantResolutionMiddleware.IsDeliveryStopOrderRequest(stopOrder));
        Assert.True(TenantResolutionMiddleware.IsPreTenantRequest(stopOrder));
        Assert.False(TenantResolutionMiddleware.IsPreTenantRequest(
            new DefaultHttpContext { Request = { Method = "GET", Path = "/api/v1/deliveries/path" } }.Request));
    }

    [Theory]
    [InlineData("POST", "/api/v1/me/devices")]
    [InlineData("DELETE", "/api/v1/me/devices/some-token")]
    [InlineData("PATCH", "/api/v1/me/devices/some-token")]
    public void DeviceRegisterRunsWithoutAFarm(string method, string path)
    {
        var request = new DefaultHttpContext { Request = { Method = method, Path = path } }.Request;

        Assert.True(TenantResolutionMiddleware.IsSelfContextRequest(request));
        Assert.True(TenantResolutionMiddleware.IsPreTenantRequest(request));
    }

    [Theory]
    [InlineData("Restaurant", "restaurant")]
    [InlineData("Café", "restaurant")]
    [InlineData("Cloud kitchen", "restaurant")]
    [InlineData("Retail or grocery", "grocery_retail")]
    [InlineData("Hotel", "caterer_institutional")]
    [InlineData(null, "restaurant")]
    public void TatsoiBusinessTypesMapToCustomerTypes(string? businessType, string expected) =>
        Assert.Equal(expected, BuyerRequestEndpoints.CustomerTypeFor(businessType));
}
