using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using MicroFarmManager.Infrastructure.Push;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class FcmSenderTests
{
    [Fact]
    public async Task TimeToLiveIsSentToAndroidAndApns()
    {
        using var rsa = RSA.Create(2048);
        var account = new FirebaseServiceAccount(
            "test-project",
            "push@test-project.iam.gserviceaccount.com",
            rsa.ExportPkcs8PrivateKeyPem(),
            "https://oauth2.example.test/token");
        var handler = new CapturingFcmHandler();
        using var sender = new FcmSender(account, NullLogger<FcmSender>.Instance, handler, TimeProvider.System);

        Assert.Equal(
            PushResult.Sent,
            await sender.SendAsync(
                "ok-1", "Out for delivery", "Body", new Dictionary<string, string>(),
                collapseKey: null, imageUrl: null, timeToLive: TimeSpan.FromHours(2), CancellationToken.None));

        using var document = System.Text.Json.JsonDocument.Parse(Assert.Single(handler.SendBodies));
        var message = document.RootElement.GetProperty("message");
        Assert.Equal("7200s", message.GetProperty("android").GetProperty("ttl").GetString());
        Assert.True(message.GetProperty("apns").GetProperty("headers").TryGetProperty("apns-expiration", out _));
    }

    [Fact]
    public async Task UnreachableTokenEndpointIsAFailedSendNotAnException()
    {
        using var rsa = RSA.Create(2048);
        var account = new FirebaseServiceAccount(
            "test-project",
            "push@test-project.iam.gserviceaccount.com",
            rsa.ExportPkcs8PrivateKeyPem(),
            $"http://127.0.0.1:{UnusedPort()}/token");
        using var sender = new FcmSender(account, NullLogger<FcmSender>.Instance);

        var result = await sender.SendAsync("device-token-for-test", "Title", "Body", new Dictionary<string, string>(), CancellationToken.None);

        Assert.Equal(PushResult.Failed, result);
    }

    [Fact]
    public async Task ShutdownStillCancelsTheSend()
    {
        using var rsa = RSA.Create(2048);
        var account = new FirebaseServiceAccount(
            "test-project",
            "push@test-project.iam.gserviceaccount.com",
            rsa.ExportPkcs8PrivateKeyPem(),
            $"http://127.0.0.1:{UnusedPort()}/token");
        using var sender = new FcmSender(account, NullLogger<FcmSender>.Instance);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sender.SendAsync("device-token-for-test", "Title", "Body", new Dictionary<string, string>(), cancelled.Token));
    }

    [Theory]
    [InlineData(404, """{"error":{"code":404,"message":"Requested entity was not found.","status":"NOT_FOUND","details":[{"@type":"type.googleapis.com/google.firebase.fcm.v1.FcmError","errorCode":"UNREGISTERED"}]}}""")]
    [InlineData(400, """{"error":{"code":400,"message":"The registration token is not a valid FCM registration token","status":"INVALID_ARGUMENT","details":[{"@type":"type.googleapis.com/google.firebase.fcm.v1.FcmError","errorCode":"INVALID_ARGUMENT"}]}}""")]
    public void FcmsVerdictOnTheTokenMarksItDead(int status, string body) =>
        Assert.Equal(PushResult.InvalidToken, FcmSender.Classify((HttpStatusCode)status, body));

    [Theory]
    [InlineData(400, """{"error":{"code":400,"message":"Invalid JSON payload received. Unknown name \"foo\"","status":"INVALID_ARGUMENT"}}""")]
    [InlineData(404, "<html><body>Not Found</body></html>")]
    [InlineData(404, "")]
    [InlineData(404, """{"error":{"code":404,"message":"Requested entity was not found.","status":"NOT_FOUND"}}""")]
    [InlineData(403, """{"error":{"code":403,"message":"SenderId mismatch","status":"PERMISSION_DENIED","details":[{"@type":"type.googleapis.com/google.firebase.fcm.v1.FcmError","errorCode":"SENDER_ID_MISMATCH"}]}}""")]
    [InlineData(429, """{"error":{"code":429,"status":"RESOURCE_EXHAUSTED","details":[{"errorCode":"QUOTA_EXCEEDED"}]}}""")]
    [InlineData(503, """{"error":{"code":503,"status":"UNAVAILABLE"}}""")]
    [InlineData(404, """[1,2]""")]
    public void AnythingElseIsAFailedSendThatKeepsTheToken(int status, string body) =>
        Assert.Equal(PushResult.Failed, FcmSender.Classify((HttpStatusCode)status, body));

    [Theory]
    [InlineData(403, """{"error":{"code":403,"message":"SenderId mismatch","status":"PERMISSION_DENIED","details":[{"@type":"type.googleapis.com/google.firebase.fcm.v1.FcmError","errorCode":"SENDER_ID_MISMATCH"}]}}""", PushResult.Failed, PushResult.InvalidToken)]
    [InlineData(403, """{"error":{"code":403,"message":"The caller does not have permission","status":"PERMISSION_DENIED"}}""", PushResult.Failed, PushResult.Failed)]
    [InlineData(404, "", PushResult.Failed, PushResult.Failed)]
    [InlineData(404, """{"error":{"code":404,"message":"Requested entity was not found.","status":"NOT_FOUND","details":[{"@type":"type.googleapis.com/google.firebase.fcm.v1.FcmError","errorCode":"UNREGISTERED"}]}}""", PushResult.InvalidToken, PushResult.InvalidToken)]
    public void AnotherProjectsTokenIsDeadOnlyOnceOurProjectIsProven(int status, string body, PushResult unproven, PushResult proven)
    {
        Assert.Equal(unproven, FcmSender.Classify((HttpStatusCode)status, body, projectConfirmed: false));
        Assert.Equal(proven, FcmSender.Classify((HttpStatusCode)status, body, projectConfirmed: true));
    }

    [Fact]
    public async Task AStagingTokenCannotLicenseDeletingRealTokens()
    {
        var logger = new CapturingLogger();
        using var sender = FakeFcm(logger);

        Assert.Equal(PushResult.Sent, await Send(sender, "ok-1"));
        var results = new List<PushResult>();
        for (var i = 1; i <= 50; i++)
        {
            results.Add(await Send(sender, $"foreign-{i}"));
        }

        Assert.All(results, r => Assert.Equal(PushResult.Failed, r));
        var warning = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("another Firebase project", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("foreign-", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("SENDER_ID_MISMATCH", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStrayForeignTokenIsRemovedOnceRealDevicesAreServed()
    {
        using var sender = FakeFcm(new CapturingLogger());
        for (var i = 1; i <= 30; i++)
        {
            Assert.Equal(PushResult.Sent, await Send(sender, $"ok-{i}"));
        }

        Assert.Equal(PushResult.InvalidToken, await Send(sender, "foreign-1"));
    }

    [Fact]
    public async Task ForeignTokenDeletionsAreCappedPerHour()
    {
        using var sender = FakeFcm(new CapturingLogger());
        for (var i = 1; i <= 200; i++)
        {
            await Send(sender, $"ok-{i}");
        }

        var results = new List<PushResult>();
        for (var i = 1; i <= 30; i++)
        {
            results.Add(await Send(sender, $"foreign-{i}"));
        }

        Assert.Equal(ForeignTokenGuard.MaxDeletionsPerHour, results.Count(r => r == PushResult.InvalidToken));
        Assert.Equal(30 - ForeignTokenGuard.MaxDeletionsPerHour, results.Count(r => r == PushResult.Failed));
    }

    [Theory]
    [InlineData(403, SenderIdMismatchBody, true)]
    [InlineData(400, SenderIdMismatchBody, false)]
    [InlineData(403, """{"error":{"code":403,"message":"The caller does not have permission","status":"PERMISSION_DENIED"}}""", false)]
    [InlineData(403, "not json", false)]
    [InlineData(403, """[1,2]""", false)]
    public void OnlyA403WithTheDetailCodeIsASenderIdMismatch(int status, string body, bool expected) =>
        Assert.Equal(expected, FcmSender.IsSenderIdMismatch((HttpStatusCode)status, body));

    private const string SenderIdMismatchBody =
        """{"error":{"code":403,"message":"SenderId mismatch","status":"PERMISSION_DENIED","details":[{"@type":"type.googleapis.com/google.firebase.fcm.v1.FcmError","errorCode":"SENDER_ID_MISMATCH"}]}}""";

    private static FcmSender FakeFcm(CapturingLogger logger)
    {
        using var rsa = RSA.Create(2048);
        var account = new FirebaseServiceAccount(
            "test-project",
            "push@test-project.iam.gserviceaccount.com",
            rsa.ExportPkcs8PrivateKeyPem(),
            "https://oauth2.example.test/token");
        return new FcmSender(account, logger, new FakeFcmHandler(), new ForeignTokenGuardTests.ManualClock());
    }

    private static Task<PushResult> Send(FcmSender sender, string token) =>
        sender.SendAsync(token, "Title", "Body", new Dictionary<string, string>(), CancellationToken.None);

    [Fact]
    public async Task ImageUrlIsIncludedOnNotificationAndroidAndApns()
    {
        using var rsa = RSA.Create(2048);
        var account = new FirebaseServiceAccount(
            "test-project",
            "push@test-project.iam.gserviceaccount.com",
            rsa.ExportPkcs8PrivateKeyPem(),
            "https://oauth2.example.test/token");
        var handler = new CapturingFcmHandler();
        using var sender = new FcmSender(account, NullLogger<FcmSender>.Instance, handler, TimeProvider.System);

        Assert.Equal(
            PushResult.Sent,
            await sender.SendAsync(
                "ok-1",
                "Hi",
                "Hello",
                new Dictionary<string, string>(),
                collapseKey: "campaign_1",
                imageUrl: "https://cdn.example/push.png",
                CancellationToken.None));

        using var document = System.Text.Json.JsonDocument.Parse(Assert.Single(handler.SendBodies));
        var message = document.RootElement.GetProperty("message");
        Assert.Equal("https://cdn.example/push.png", message.GetProperty("notification").GetProperty("image").GetString());
        Assert.Equal(
            "https://cdn.example/push.png",
            message.GetProperty("android").GetProperty("notification").GetProperty("image").GetString());
        Assert.Equal(
            "https://cdn.example/push.png",
            message.GetProperty("apns").GetProperty("fcm_options").GetProperty("image").GetString());
        Assert.Equal(1, message.GetProperty("apns").GetProperty("payload").GetProperty("aps").GetProperty("mutable_content").GetInt32());
    }

    [Fact]
    public async Task BlankTitleIsOmittedFromTheNotificationPayload()
    {
        using var rsa = RSA.Create(2048);
        var account = new FirebaseServiceAccount(
            "test-project",
            "push@test-project.iam.gserviceaccount.com",
            rsa.ExportPkcs8PrivateKeyPem(),
            "https://oauth2.example.test/token");
        var handler = new CapturingFcmHandler();
        using var sender = new FcmSender(account, NullLogger<FcmSender>.Instance, handler, TimeProvider.System);

        Assert.Equal(
            PushResult.Sent,
            await sender.SendAsync(
                "ok-1",
                "  ",
                "Body only",
                new Dictionary<string, string>(),
                CancellationToken.None));

        using var document = System.Text.Json.JsonDocument.Parse(Assert.Single(handler.SendBodies));
        var notification = document.RootElement.GetProperty("message").GetProperty("notification");
        Assert.False(notification.TryGetProperty("title", out _));
        Assert.Equal("Body only", notification.GetProperty("body").GetString());
    }

    private sealed class FakeFcmHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/token")
            {
                return Json(HttpStatusCode.OK, """{"access_token":"t","expires_in":3600}""");
            }

            var payload = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var document = System.Text.Json.JsonDocument.Parse(payload);
            var token = document.RootElement.GetProperty("message").GetProperty("token").GetString()!;
            return token.StartsWith("ok-", StringComparison.Ordinal)
                ? Json(HttpStatusCode.OK, """{"name":"projects/test-project/messages/1"}""")
                : Json(HttpStatusCode.Forbidden, SenderIdMismatchBody);
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
    }

    private sealed class CapturingFcmHandler : HttpMessageHandler
    {
        public List<string> SendBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/token")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"access_token":"t","expires_in":3600}""", System.Text.Encoding.UTF8, "application/json"),
                };
            }

            var payload = await request.Content!.ReadAsStringAsync(cancellationToken);
            SendBodies.Add(payload);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"name":"projects/test-project/messages/1"}""", System.Text.Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class CapturingLogger : ILogger<FcmSender>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    [Fact]
    public void AServiceAccountWithAWorkingPrivateKeyParses()
    {
        using var rsa = RSA.Create(2048);
        var account = FirebaseServiceAccount.Parse(ServiceAccountJson(rsa.ExportPkcs8PrivateKeyPem()));

        Assert.Equal("test-project", account.ProjectId);
        Assert.Equal("https://oauth2.googleapis.com/token", account.TokenUri);
    }

    [Fact]
    public void AServiceAccountWithABrokenPrivateKeyFailsWhenParsed()
    {
        using var rsa = RSA.Create(2048);
        var pem = rsa.ExportPkcs8PrivateKeyPem();

        foreach (var key in new[] { "not a key", pem[..(pem.Length / 2)], pem.Replace("\n", "\\n", StringComparison.Ordinal) })
        {
            var ex = Assert.Throws<InvalidOperationException>(() => FirebaseServiceAccount.Parse(ServiceAccountJson(key)));
            Assert.Contains("private_key", ex.Message, StringComparison.Ordinal);
        }
    }

    private static string ServiceAccountJson(string privateKey) => System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
    {
        ["project_id"] = "test-project",
        ["client_email"] = "push@test-project.iam.gserviceaccount.com",
        ["private_key"] = privateKey,
    });

    private static int UnusedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
