using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace MicroFarmManager.Infrastructure.Push;

/// <summary>The fields of a Google service-account key file that FCM needs.</summary>
public sealed record FirebaseServiceAccount(string ProjectId, string ClientEmail, string PrivateKey, string TokenUri)
{
    public static FirebaseServiceAccount Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        string Read(string name) => root.TryGetProperty(name, out var value) && value.GetString() is { Length: > 0 } text
            ? text
            : throw new InvalidOperationException($"Firebase service account is missing '{name}'.");

        var privateKey = Read("private_key");
        try
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(privateKey);
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            throw new InvalidOperationException("Firebase service account 'private_key' is not a valid PEM private key.", ex);
        }

        return new FirebaseServiceAccount(
            Read("project_id"),
            Read("client_email"),
            privateKey,
            root.TryGetProperty("token_uri", out var uri) && uri.GetString() is { Length: > 0 } tokenUri
                ? tokenUri
                : "https://oauth2.googleapis.com/token");
    }
}

public enum PushResult
{
    Sent,
    InvalidToken,
    Failed,
}

public interface IPushSender
{
    Task<PushResult> SendAsync(string deviceToken, string title, string body, IReadOnlyDictionary<string, string> data, CancellationToken cancellationToken);
}

/// <summary>
/// Sends through the FCM HTTP v1 API, authenticating with a service-account
/// JWT exchanged for a short-lived OAuth token.
/// </summary>
public sealed class FcmSender(FirebaseServiceAccount account, ILogger<FcmSender> logger) : IPushSender, IDisposable
{
    private const string Scope = "https://www.googleapis.com/auth/firebase.messaging";

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _accessTokenExpiresAt;
    private int _projectConfirmed;

    public async Task<PushResult> SendAsync(
        string deviceToken,
        string title,
        string body,
        IReadOnlyDictionary<string, string> data,
        CancellationToken cancellationToken)
    {
        try
        {
            return await SendCoreAsync(deviceToken, title, body, data, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "FCM send could not reach Google.");
            return PushResult.Failed;
        }
    }

    private async Task<PushResult> SendCoreAsync(
        string deviceToken,
        string title,
        string body,
        IReadOnlyDictionary<string, string> data,
        CancellationToken cancellationToken)
    {
        var accessToken = await GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://fcm.googleapis.com/v1/projects/{account.ProjectId}/messages:send")
        {
            Content = JsonContent.Create(new
            {
                message = new
                {
                    token = deviceToken,
                    notification = new { title, body },
                    data,
                    android = new { priority = "high" },
                    apns = new { payload = new { aps = new { sound = "default" } } },
                },
            }),
        };
        request.Headers.Authorization = new("Bearer", accessToken);

        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
        {
            Interlocked.Exchange(ref _projectConfirmed, 1);
            return PushResult.Sent;
        }

        var error = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var projectConfirmed = Volatile.Read(ref _projectConfirmed) == 1;
        var result = Classify(response.StatusCode, error, projectConfirmed);
        if (result == PushResult.Failed)
        {
            logger.LogWarning("FCM send failed with {Status}: {Error}", (int)response.StatusCode, error);
        }
        else if (projectConfirmed && Classify(response.StatusCode, error, projectConfirmed: false) == PushResult.Failed)
        {
            logger.LogInformation("FCM token belongs to another Firebase project; removing it.");
        }

        return result;
    }

    internal static PushResult Classify(HttpStatusCode status, string body) => Classify(status, body, projectConfirmed: false);

    /// <summary>
    /// Only FCM's own verdict on the token counts as dead: a wrong project or API path also
    /// answers 404 or SENDER_ID_MISMATCH for every token, and must not unregister every device.
    /// Once a send from this process has succeeded our project is proven, so SENDER_ID_MISMATCH
    /// then means the token was registered with another Firebase project.
    /// </summary>
    internal static PushResult Classify(HttpStatusCode status, string body, bool projectConfirmed)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("error", out var error)
                || error.ValueKind != JsonValueKind.Object)
            {
                return PushResult.Failed;
            }

            var detailCodes = new List<string>();
            if (error.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
            {
                foreach (var detail in details.EnumerateArray())
                {
                    if (detail.ValueKind == JsonValueKind.Object
                        && detail.TryGetProperty("errorCode", out var code)
                        && code.ValueKind == JsonValueKind.String)
                    {
                        detailCodes.Add(code.GetString()!);
                    }
                }
            }

            if (detailCodes.Contains("UNREGISTERED"))
            {
                return PushResult.InvalidToken;
            }

            var errorStatus = error.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            var message = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString()! : "";
            if (status == HttpStatusCode.BadRequest
                && (errorStatus == "INVALID_ARGUMENT" || detailCodes.Contains("INVALID_ARGUMENT"))
                && message.Contains("registration token", StringComparison.OrdinalIgnoreCase))
            {
                return PushResult.InvalidToken;
            }

            if (projectConfirmed && status == HttpStatusCode.Forbidden && detailCodes.Contains("SENDER_ID_MISMATCH"))
            {
                return PushResult.InvalidToken;
            }

            return PushResult.Failed;
        }
        catch (JsonException)
        {
            return PushResult.Failed;
        }
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (_accessToken is not null && DateTimeOffset.UtcNow < _accessTokenExpiresAt)
        {
            return _accessToken;
        }

        await _tokenLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_accessToken is not null && DateTimeOffset.UtcNow < _accessTokenExpiresAt)
            {
                return _accessToken;
            }

            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                ["assertion"] = CreateAssertion(),
            });
            using var response = await _http.PostAsync(account.TokenUri, content, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            _accessToken = json.RootElement.GetProperty("access_token").GetString()
                ?? throw new InvalidOperationException("Google token response had no access_token.");
            var lifetime = json.RootElement.TryGetProperty("expires_in", out var expires) ? expires.GetInt32() : 3600;
            _accessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, lifetime - 120));
            return _accessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private string CreateAssertion()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "JWT" }));
        var claims = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new
        {
            iss = account.ClientEmail,
            scope = Scope,
            aud = account.TokenUri,
            iat = now,
            exp = now + 3600,
        }));
        var signingInput = $"{header}.{claims}";

        using var rsa = RSA.Create();
        rsa.ImportFromPem(account.PrivateKey);
        var signature = rsa.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{signingInput}.{Base64Url(signature)}";
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public void Dispose()
    {
        _http.Dispose();
        _tokenLock.Dispose();
    }
}
