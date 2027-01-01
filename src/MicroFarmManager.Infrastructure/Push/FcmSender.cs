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
public sealed class FcmSender : IPushSender, IDisposable
{
    private const string Scope = "https://www.googleapis.com/auth/firebase.messaging";

    private const long ForeignTokenWarningIntervalMs = 10 * 60_000;

    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(15);

    private readonly FirebaseServiceAccount _account;
    private readonly ILogger<FcmSender> _logger;
    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private readonly ForeignTokenGuard _foreignTokens;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _accessTokenExpiresAt;
    private long _lastForeignTokenWarningAt = long.MinValue;

    public FcmSender(FirebaseServiceAccount account, ILogger<FcmSender> logger)
        : this(account, logger, new HttpClient { Timeout = SendTimeout }, TimeProvider.System)
    {
    }

    internal FcmSender(FirebaseServiceAccount account, ILogger<FcmSender> logger, HttpMessageHandler handler, TimeProvider time)
        : this(account, logger, new HttpClient(handler) { Timeout = SendTimeout }, time)
    {
    }

    private FcmSender(FirebaseServiceAccount account, ILogger<FcmSender> logger, HttpClient http, TimeProvider time)
    {
        _account = account;
        _logger = logger;
        _http = http;
        _time = time;
        _foreignTokens = new ForeignTokenGuard(time);
    }

    public Task<PushResult> SendAsync(
        string deviceToken,
        string title,
        string body,
        IReadOnlyDictionary<string, string> data,
        CancellationToken cancellationToken) =>
        SendAsync(deviceToken, title, body, data, collapseKey: null, imageUrl: null, cancellationToken);

    public Task<PushResult> SendAsync(
        string deviceToken,
        string title,
        string body,
        IReadOnlyDictionary<string, string> data,
        string? collapseKey,
        CancellationToken cancellationToken) =>
        SendAsync(deviceToken, title, body, data, collapseKey, imageUrl: null, cancellationToken);

    public Task<PushResult> SendAsync(
        string deviceToken,
        string title,
        string body,
        IReadOnlyDictionary<string, string> data,
        string? collapseKey,
        string? imageUrl,
        CancellationToken cancellationToken) =>
        SendAsync(deviceToken, title, body, data, collapseKey, imageUrl, timeToLive: null, cancellationToken);

    /// <summary>Sends a push that FCM drops if the phone stays unreachable past <paramref name="timeToLive"/>.</summary>
    public async Task<PushResult> SendAsync(
        string deviceToken,
        string title,
        string body,
        IReadOnlyDictionary<string, string> data,
        string? collapseKey,
        string? imageUrl,
        TimeSpan? timeToLive,
        CancellationToken cancellationToken)
    {
        try
        {
            return await SendCoreAsync(deviceToken, title, body, data, collapseKey, imageUrl, timeToLive, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "FCM send could not reach Google.");
            return PushResult.Failed;
        }
    }

    private async Task<PushResult> SendCoreAsync(
        string deviceToken,
        string title,
        string body,
        IReadOnlyDictionary<string, string> data,
        string? collapseKey,
        string? imageUrl,
        TimeSpan? timeToLive,
        CancellationToken cancellationToken)
    {
        var accessToken = await GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        var image = string.IsNullOrWhiteSpace(imageUrl) ? null : imageUrl.Trim();
        var android = new Dictionary<string, object> { ["priority"] = "high" };
        if (!string.IsNullOrWhiteSpace(collapseKey))
        {
            android["collapse_key"] = collapseKey;
            android["ttl"] = "86400s";
        }

        if (image is not null)
        {
            android["notification"] = new { image };
        }

        var apns = new Dictionary<string, object>
        {
            ["payload"] = image is null
                ? new { aps = (object)new { sound = "default", badge = 1 } }
                : new { aps = (object)new { sound = "default", badge = 1, mutable_content = 1 } },
        };
        if (image is not null)
        {
            apns["fcm_options"] = new { image };
        }

        if (timeToLive is { } ttl)
        {
            var seconds = (long)Math.Clamp(ttl.TotalSeconds, 0, 2_419_200); // FCM's limit is 28 days.
            android["ttl"] = $"{seconds}s";
            apns["headers"] = new Dictionary<string, string>
            {
                ["apns-expiration"] = _time.GetUtcNow().AddSeconds(seconds).ToUnixTimeSeconds()
                    .ToString(System.Globalization.CultureInfo.InvariantCulture),
            };
        }
        // FCM allows omitting title; body is required for a visible notification.
        var notification = new Dictionary<string, string> { ["body"] = body };
        if (!string.IsNullOrWhiteSpace(title))
        {
            notification["title"] = title.Trim();
        }

        if (image is not null)
        {
            notification["image"] = image;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://fcm.googleapis.com/v1/projects/{_account.ProjectId}/messages:send")
        {
            Content = JsonContent.Create(new
            {
                message = new
                {
                    token = deviceToken,
                    notification,
                    data,
                    android,
                    apns,
                },
            }),
        };
        request.Headers.Authorization = new("Bearer", accessToken);

        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
        {
            _foreignTokens.RecordSent();
            return PushResult.Sent;
        }

        var error = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (IsSenderIdMismatch(response.StatusCode, error))
        {
            if (_foreignTokens.ApproveDeletion())
            {
                _logger.LogInformation("FCM token belongs to another Firebase project; removing it.");
                return PushResult.InvalidToken;
            }

            WarnForeignTokensKept();
            return PushResult.Failed;
        }

        var result = Classify(response.StatusCode, error);
        if (result == PushResult.Failed)
        {
            _logger.LogWarning("FCM send failed with {Status}: {Error}", (int)response.StatusCode, error);
        }

        return result;
    }

    private void WarnForeignTokensKept()
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastForeignTokenWarningAt);
        if ((last == long.MinValue || now - last >= ForeignTokenWarningIntervalMs)
            && Interlocked.CompareExchange(ref _lastForeignTokenWarningAt, now, last) == last)
        {
            _logger.LogWarning(
                "FCM says {Mismatches} device tokens belong to another Firebase project, but this process has delivered to only {Sent}; keeping them. Check that the Firebase service account is for the same project as the apps.",
                _foreignTokens.Mismatches,
                _foreignTokens.Sent);
        }
    }

    internal static PushResult Classify(HttpStatusCode status, string body) => Classify(status, body, projectConfirmed: false);

    /// <summary>
    /// Only FCM's own verdict on the token counts as dead: a wrong project or API path also
    /// answers 404 or SENDER_ID_MISMATCH for every token, and must not unregister every device.
    /// With <paramref name="projectConfirmed"/>, SENDER_ID_MISMATCH means the token was registered
    /// with another Firebase project; <see cref="ForeignTokenGuard"/> decides when that holds.
    /// </summary>
    internal static PushResult Classify(HttpStatusCode status, string body, bool projectConfirmed) =>
        projectConfirmed && IsSenderIdMismatch(status, body) ? PushResult.InvalidToken : ClassifyTokenVerdict(status, body);

    internal static bool IsSenderIdMismatch(HttpStatusCode status, string body) =>
        status == HttpStatusCode.Forbidden && DetailCodes(body)?.Contains("SENDER_ID_MISMATCH") == true;

    private static List<string>? DetailCodes(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("error", out var error)
                || error.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            return ReadDetailCodes(error);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<string> ReadDetailCodes(JsonElement error)
    {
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

        return detailCodes;
    }

    private static PushResult ClassifyTokenVerdict(HttpStatusCode status, string body)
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

            var detailCodes = ReadDetailCodes(error);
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

            return PushResult.Failed;
        }
        catch (JsonException)
        {
            return PushResult.Failed;
        }
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (_accessToken is not null && _time.GetUtcNow() < _accessTokenExpiresAt)
        {
            return _accessToken;
        }

        await _tokenLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_accessToken is not null && _time.GetUtcNow() < _accessTokenExpiresAt)
            {
                return _accessToken;
            }

            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                ["assertion"] = CreateAssertion(),
            });
            using var response = await _http.PostAsync(_account.TokenUri, content, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            _accessToken = json.RootElement.GetProperty("access_token").GetString()
                ?? throw new InvalidOperationException("Google token response had no access_token.");
            var lifetime = json.RootElement.TryGetProperty("expires_in", out var expires) ? expires.GetInt32() : 3600;
            _accessTokenExpiresAt = _time.GetUtcNow().AddSeconds(Math.Max(60, lifetime - 120));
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
            iss = _account.ClientEmail,
            scope = Scope,
            aud = _account.TokenUri,
            iat = now,
            exp = now + 3600,
        }));
        var signingInput = $"{header}.{claims}";

        using var rsa = RSA.Create();
        rsa.ImportFromPem(_account.PrivateKey);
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
