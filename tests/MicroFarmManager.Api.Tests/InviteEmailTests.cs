using System.Net;
using System.Text;
using MicroFarmManager.Api.Integrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class InviteEmailTests
{
    private static readonly Dictionary<string, string?> Configured = new()
    {
        ["Supabase:Url"] = "https://project.supabase.co/",
        [SupabaseInviteEmailSender.ServiceRoleKeySetting] = "sb_secret_test",
        ["Cors:AllowedOrigins:0"] = "http://localhost:3000",
        ["Cors:AllowedOrigins:1"] = "https://www.microfarmmanager.com",
    };

    [Fact]
    public async Task NewAddressGetsTheInviteEmailLandingOnInvitations()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var result = await Sender(handler, Configured).SendAsync("ravi@farm.test", "Green Acres", CancellationToken.None);

        Assert.Equal(InviteEmailResult.Sent, result);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(
            "https://project.supabase.co/auth/v1/invite?redirect_to=" +
            Uri.EscapeDataString("https://www.microfarmmanager.com/auth/callback?next=/invitations"),
            request.Url);
        Assert.Equal("sb_secret_test", request.ApiKey);
        Assert.Null(request.Bearer);
        Assert.Contains("\"invited_to\":\"Green Acres\"", request.Body);
    }

    [Fact]
    public async Task ExistingAccountGetsASignInLinkInstead()
    {
        var handler = new StubHandler(url => url.Contains("/invite")
            ? Json(HttpStatusCode.UnprocessableEntity, """{"code":422,"error_code":"email_exists","msg":"A user with this email address has already been registered"}""")
            : new HttpResponseMessage(HttpStatusCode.OK));
        var result = await Sender(handler, Configured).SendAsync("ravi@farm.test", "Green Acres", CancellationToken.None);

        Assert.Equal(InviteEmailResult.Sent, result);
        Assert.Equal(2, handler.Requests.Count);
        Assert.StartsWith("https://project.supabase.co/auth/v1/otp?redirect_to=", handler.Requests[1].Url);
        Assert.Contains("\"create_user\":false", handler.Requests[1].Body);
    }

    [Fact]
    public async Task MissingServiceKeyIsReportedWithoutCallingSupabase()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var settings = new Dictionary<string, string?>(Configured) { [SupabaseInviteEmailSender.ServiceRoleKeySetting] = null };
        var result = await Sender(handler, settings).SendAsync("ravi@farm.test", "Green Acres", CancellationToken.None);

        Assert.Equal(InviteEmailResult.NotConfigured, result);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task RefusedEmailIsAFailure()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.TooManyRequests, """{"error_code":"over_email_send_rate_limit"}"""));
        var result = await Sender(handler, Configured).SendAsync("ravi@farm.test", "Green Acres", CancellationToken.None);

        Assert.Equal(InviteEmailResult.Failed, result);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public void ExplicitWebUrlWinsOverCorsOrigins()
    {
        var settings = new Dictionary<string, string?>(Configured) { [SupabaseInviteEmailSender.WebUrlSetting] = "https://app.example.com/" };
        Assert.Equal("https://app.example.com", SupabaseInviteEmailSender.WebUrl(Build(settings)));
        Assert.Equal("https://www.microfarmmanager.com", SupabaseInviteEmailSender.WebUrl(Build(Configured)));
    }

    private static SupabaseInviteEmailSender Sender(StubHandler handler, Dictionary<string, string?> settings) =>
        new(new HttpClient(handler), Build(settings), NullLogger<SupabaseInviteEmailSender>.Instance);

    private static IConfiguration Build(Dictionary<string, string?> settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task LegacyJwtKeyIsAlsoSentAsBearer()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var settings = new Dictionary<string, string?>(Configured) { [SupabaseInviteEmailSender.ServiceRoleKeySetting] = "eyJhbGciOi.legacy" };
        await Sender(handler, settings).SendAsync("ravi@farm.test", "Green Acres", CancellationToken.None);

        Assert.Equal("eyJhbGciOi.legacy", Assert.Single(handler.Requests).Bearer);
    }

    private sealed record SentRequest(string Url, string? ApiKey, string? Bearer, string Body);

    private sealed class StubHandler(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<SentRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new(
                url,
                request.Headers.TryGetValues("apikey", out var keys) ? keys.Single() : null,
                request.Headers.Authorization?.Parameter,
                body));
            return respond(url);
        }
    }
}
