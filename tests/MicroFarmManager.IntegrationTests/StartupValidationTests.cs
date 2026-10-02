using System.Net;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class StartupValidationTests(ApiFactory factory)
{
    [IntegrationFact]
    public void AMalformedEncryptionKeyStopsTheApiStarting()
    {
        foreach (var key in new[] { "abc", "not base64!", Convert.ToBase64String(new byte[16]) })
        {
            using var misconfigured = factory.WithWebHostBuilder(builder => builder.UseSetting(SecretBox.ConfigurationKey, key));

            var ex = Record.Exception(() => misconfigured.CreateClient());

            Assert.NotNull(ex);
            Assert.Contains(SecretBox.ConfigurationKey, Messages(ex), StringComparison.Ordinal);
        }
    }

    [IntegrationFact]
    public void AMalformedFirebasePrivateKeyStopsTheApiStarting()
    {
        using var misconfigured = factory.WithWebHostBuilder(builder => builder.UseSetting(
            "Push:FirebaseServiceAccountJson",
            """{"project_id":"p","client_email":"push@p.iam.gserviceaccount.com","private_key":"-----BEGIN PRIVATE KEY-----\nMIIEvQ"}"""));

        var ex = Record.Exception(() => misconfigured.CreateClient());

        Assert.NotNull(ex);
        Assert.Contains("private_key", Messages(ex), StringComparison.Ordinal);
    }

    [IntegrationFact]
    public void AFirebaseFilePathThatDoesNotExistStopsTheApiStarting()
    {
        var path = Path.Combine(Path.GetTempPath(), $"missing-firebase-{Guid.NewGuid():N}.json");
        using var misconfigured = factory.WithWebHostBuilder(builder => builder
            .UseSetting("Push:FirebaseServiceAccountJson", "")
            .UseSetting("Push:FirebaseServiceAccountPath", path));

        var ex = Record.Exception(() => misconfigured.CreateClient());

        Assert.NotNull(ex);
        Assert.Contains($"Push:FirebaseServiceAccountPath points at '{path}', which does not exist.", Messages(ex), StringComparison.Ordinal);
    }

    [IntegrationFact]
    public async Task WithoutAFirebaseFilePathTheApiStillStarts()
    {
        await using var unconfigured = factory.WithWebHostBuilder(builder => builder
            .UseSetting("Push:FirebaseServiceAccountJson", "")
            .UseSetting("Push:FirebaseServiceAccountPath", ""));
        using var client = unconfigured.CreateClient();

        using var health = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    [IntegrationFact]
    public async Task WithoutAnEncryptionKeyTheApiStillStarts()
    {
        await using var unconfigured = factory.WithWebHostBuilder(builder => builder.UseSetting(SecretBox.ConfigurationKey, ""));
        using var client = unconfigured.CreateClient();

        using var health = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    private static string Messages(Exception ex)
    {
        var messages = new List<string>();
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            messages.Add(current.Message);
        }

        return string.Join(" | ", messages);
    }
}
