using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using MicroFarmManager.Infrastructure.Push;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class FcmSenderTests
{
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
