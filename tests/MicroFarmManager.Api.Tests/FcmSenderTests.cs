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

    private static int UnusedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
