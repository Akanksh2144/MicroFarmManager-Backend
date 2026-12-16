using System.Net;
using System.Text.Json;
using MicroFarmManager.Api.Integrations;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public class InteraktOtpTests
{
    private static IConfiguration Config(bool withTemplate = true) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Interakt:ApiKey"] = "dGVzdC1rZXk=",
                ["Interakt:OtpTemplateName"] = withTemplate ? "mobileappotpauth" : "",
                ["Interakt:OtpLanguageCode"] = "en",
            })
            .Build();

    private sealed class Handler(HttpStatusCode status, Action<HttpRequestMessage, string>? capture = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            capture?.Invoke(request, body);
            return new HttpResponseMessage(status);
        }
    }

    [Fact]
    public async Task SendsAuthTemplateWithCodeInBodyAndButton()
    {
        HttpRequestMessage? sent = null;
        var json = "";
        var client = new InteraktOtpClient(new HttpClient(new Handler(HttpStatusCode.Created, (r, b) => { sent = r; json = b; })), Config());

        await client.SendOtpAsync("+919876543210", "123456", CancellationToken.None);

        Assert.Equal("https://api.interakt.ai/v1/public/message/", sent!.RequestUri!.ToString());
        Assert.Equal("Basic", sent.Headers.Authorization!.Scheme);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("+91", root.GetProperty("countryCode").GetString());
        Assert.Equal("9876543210", root.GetProperty("phoneNumber").GetString());
        var template = root.GetProperty("template");
        Assert.Equal("mobileappotpauth", template.GetProperty("name").GetString());
        Assert.Equal("en", template.GetProperty("languageCode").GetString());
        Assert.Equal("123456", template.GetProperty("bodyValues")[0].GetString());
        Assert.Equal("123456", template.GetProperty("buttonValues").GetProperty("0")[0].GetString());
    }

    [Fact]
    public async Task RefusalThrowsWithoutLeakingCode()
    {
        var client = new InteraktOtpClient(new HttpClient(new Handler(HttpStatusCode.BadRequest)), Config());
        var ex = await Assert.ThrowsAsync<InteraktOtpException>(() => client.SendOtpAsync("9876543210", "654321", CancellationToken.None));
        Assert.DoesNotContain("654321", ex.Message);
    }

    [Theory]
    [InlineData("+14155552671", "123456")]
    [InlineData("9876543210", "")]
    [InlineData("9876543210", "1234567890123456")]
    public async Task RejectsBadPhoneOrCode(string phone, string code)
    {
        var client = new InteraktOtpClient(new HttpClient(new Handler(HttpStatusCode.Created)), Config());
        var ex = await Assert.ThrowsAsync<InteraktOtpException>(() => client.SendOtpAsync(phone, code, CancellationToken.None));
        Assert.Equal(400, ex.HttpStatus);
    }

    [Fact]
    public void NotConfiguredWithoutTemplate() =>
        Assert.False(new InteraktOtpClient(new HttpClient(), Config(withTemplate: false)).Configured);

    [Fact]
    public void LimiterBlocksSixthSendThenReleasesAfterWindow()
    {
        var time = new FakeTime();
        var limiter = new OtpSendLimiter(time);
        for (var i = 0; i < OtpSendLimiter.MaxSends; i++)
        {
            Assert.True(limiter.TryAcquire("9876543210"));
        }

        Assert.False(limiter.TryAcquire("9876543210"));
        Assert.True(limiter.TryAcquire("9123456780"));
        time.Now += OtpSendLimiter.Window + TimeSpan.FromSeconds(1);
        Assert.True(limiter.TryAcquire("9876543210"));
    }

    private sealed class FakeTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
