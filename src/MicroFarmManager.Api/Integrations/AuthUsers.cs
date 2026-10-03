using System.Net;

namespace MicroFarmManager.Api.Integrations;

public enum AuthUserDeleteResult
{
    Deleted,
    NotConfigured,
    Failed,
}

/// <summary>Deletes a sign-in from Supabase Auth.</summary>
public interface IAuthUserAdmin
{
    bool IsConfigured { get; }

    Task<AuthUserDeleteResult> DeleteAsync(Guid userId, CancellationToken cancellationToken);
}

/// <summary>
/// Calls the Supabase Auth admin API with the service role key. A user Supabase no longer
/// has counts as deleted, so a retry after a timeout succeeds.
/// </summary>
public sealed class SupabaseAuthUserAdmin(
    HttpClient http,
    IConfiguration configuration,
    ILogger<SupabaseAuthUserAdmin> logger) : IAuthUserAdmin
{
    private string? SupabaseUrl => configuration["Supabase:Url"]?.TrimEnd('/');

    private string? ServiceKey => configuration[SupabaseInviteEmailSender.ServiceRoleKeySetting];

    public bool IsConfigured => !string.IsNullOrWhiteSpace(SupabaseUrl) && !string.IsNullOrWhiteSpace(ServiceKey);

    public async Task<AuthUserDeleteResult> DeleteAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (!IsConfigured)
        {
            logger.LogWarning("Sign-in deletion skipped: {Setting} is not configured.", SupabaseInviteEmailSender.ServiceRoleKeySetting);
            return AuthUserDeleteResult.NotConfigured;
        }

        var serviceKey = ServiceKey!;
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"{SupabaseUrl}/auth/v1/admin/users/{userId}");
        request.Headers.Add("apikey", serviceKey);
        // Legacy service_role keys are JWTs; new sb_secret_ keys are opaque and must not be sent as a bearer token.
        if (serviceKey.StartsWith("eyJ", StringComparison.Ordinal))
        {
            request.Headers.Authorization = new("Bearer", serviceKey);
        }

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound)
            {
                return AuthUserDeleteResult.Deleted;
            }

            logger.LogWarning("Supabase refused to delete a sign-in with {Status}.", (int)response.StatusCode);
            return AuthUserDeleteResult.Failed;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Supabase could not be reached to delete a sign-in.");
            return AuthUserDeleteResult.Failed;
        }
    }
}
