using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MicroFarmManager.IntegrationTests.Infrastructure;

/// <summary>
/// A signed call to the farm's Razorpay webhook. Any event marks the connection live;
/// Razorpay records verification before it looks at the event type.
/// </summary>
internal static class RazorpayWebhook
{
    public static async Task ProveAsync(ApiFactory factory, Guid connectionId, string secret)
    {
        var body = Encoding.UTF8.GetBytes("""{"entity":"event","event":"ping"}""");
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/integrations/razorpay/webhooks/{connectionId}")
        {
            Content = new ByteArrayContent(body),
        };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Add("X-Razorpay-Event-Id", $"evt_{Guid.NewGuid():N}");
        request.Headers.Add(
            "X-Razorpay-Signature",
            Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body)).ToLowerInvariant());
        using var response = await client.SendAsync(request);
        await response.AssertStatusAsync(HttpStatusCode.OK);
    }

    public static async Task ProveAsync(ApiFactory factory, Guid organizationId, JsonElement connectStatus)
    {
        var connectionId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.integration_connections where organization_id = @id and provider = 'razorpay'",
            organizationId);
        await ProveAsync(factory, connectionId, connectStatus.Text("webhookSecret"));
    }
}
