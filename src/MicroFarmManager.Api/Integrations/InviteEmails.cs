using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace MicroFarmManager.Api.Integrations;

public enum InviteEmailResult
{
    Sent,
    NotConfigured,
    Failed,
}

/// <summary>Emails someone a link that signs them in and opens their pending invitations.</summary>
public interface IInviteEmailSender
{
    Task<InviteEmailResult> SendAsync(string email, string organizationName, CancellationToken cancellationToken);
}

/// <summary>
/// Sends invites through Supabase Auth: a new address gets the "Invite user"
/// email, an address that already has an account gets a sign-in link. Both
/// land on the web app's invitations page.
/// </summary>
public sealed class SupabaseInviteEmailSender(
    HttpClient http,
    IConfiguration configuration,
    ILogger<SupabaseInviteEmailSender> logger) : IInviteEmailSender
{
    public const string ServiceRoleKeySetting = "Supabase:ServiceRoleKey";
    public const string WebUrlSetting = "App:WebUrl";
    public const string LandingPath = "/auth/callback?next=/invitations";

    public async Task<InviteEmailResult> SendAsync(string email, string organizationName, CancellationToken cancellationToken)
    {
        var supabaseUrl = configuration["Supabase:Url"]?.TrimEnd('/');
        var serviceKey = configuration[ServiceRoleKeySetting];
        var webUrl = WebUrl(configuration);
        if (string.IsNullOrWhiteSpace(supabaseUrl) || string.IsNullOrWhiteSpace(serviceKey) || webUrl is null)
        {
            logger.LogWarning("Invite email skipped: {Setting} or the web app URL is not configured.", ServiceRoleKeySetting);
            return InviteEmailResult.NotConfigured;
        }

        var redirect = Uri.EscapeDataString(webUrl + LandingPath);
        try
        {
            using var invite = await PostAsync(
                $"{supabaseUrl}/auth/v1/invite?redirect_to={redirect}",
                serviceKey,
                new { email, data = new { invited_to = organizationName } },
                cancellationToken);
            if (invite.IsSuccessStatusCode)
            {
                return InviteEmailResult.Sent;
            }

            if (!await IsExistingUserAsync(invite, cancellationToken))
            {
                logger.LogWarning("Supabase refused the invite email with {Status}.", (int)invite.StatusCode);
                return InviteEmailResult.Failed;
            }

            using var signIn = await PostAsync(
                $"{supabaseUrl}/auth/v1/otp?redirect_to={redirect}",
                serviceKey,
                new { email, create_user = false },
                cancellationToken);
            if (signIn.IsSuccessStatusCode)
            {
                return InviteEmailResult.Sent;
            }

            logger.LogWarning("Supabase refused the sign-in email with {Status}.", (int)signIn.StatusCode);
            return InviteEmailResult.Failed;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Supabase could not be reached to send an invite email.");
            return InviteEmailResult.Failed;
        }
    }

    /// <summary>The configured web app URL, else the first https CORS origin.</summary>
    public static string? WebUrl(IConfiguration configuration)
    {
        var url = configuration[WebUrlSetting];
        if (string.IsNullOrWhiteSpace(url))
        {
            url = configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()?
                .FirstOrDefault(o => o.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
        }

        return string.IsNullOrWhiteSpace(url) ? null : url.TrimEnd('/');
    }

    private async Task<HttpResponseMessage> PostAsync(string url, string serviceKey, object body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        request.Headers.Add("apikey", serviceKey);
        // Legacy service_role keys are JWTs; new sb_secret_ keys are opaque and must not be sent as a bearer token.
        if (serviceKey.StartsWith("eyJ", StringComparison.Ordinal))
        {
            request.Headers.Authorization = new("Bearer", serviceKey);
        }
        return await http.SendAsync(request, cancellationToken);
    }

    private static async Task<bool> IsExistingUserAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.StatusCode is not (HttpStatusCode.UnprocessableEntity or HttpStatusCode.BadRequest))
        {
            return false;
        }

        try
        {
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            if (body.TryGetProperty("error_code", out var code) && code.GetString() == "email_exists")
            {
                return true;
            }

            var message = body.TryGetProperty("msg", out var msg) ? msg.GetString() : null;
            return message?.Contains("already been registered", StringComparison.OrdinalIgnoreCase) == true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
