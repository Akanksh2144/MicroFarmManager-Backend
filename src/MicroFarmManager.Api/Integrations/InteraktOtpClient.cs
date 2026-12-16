using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace MicroFarmManager.Api.Integrations;

public interface IInteraktOtpClient
{
    /// <summary>False until <c>Interakt:ApiKey</c> and <c>Interakt:OtpTemplateName</c> are set.</summary>
    bool Configured { get; }

    /// <summary>Sends the login code Supabase already generated as a WhatsApp authentication template.</summary>
    Task SendOtpAsync(string phone, string otp, CancellationToken cancellationToken);
}

public sealed class InteraktOtpException(string message, int? httpStatus = null) : Exception(message)
{
    public int? HttpStatus { get; } = httpStatus;
}

/// <summary>
/// Posts an approved Meta authentication template to Interakt. The code goes in both the body
/// and the copy-code button, as Interakt requires. The key is read from configuration only
/// (<c>Interakt:ApiKey</c>) and is never logged.
/// </summary>
public sealed class InteraktOtpClient(HttpClient http, IConfiguration configuration) : IInteraktOtpClient
{
    private const string Endpoint = "https://api.interakt.ai/v1/public/message/";
    public const int MaxCodeLength = 15;

    private readonly string? _apiKey = Text(configuration["Interakt:ApiKey"]);
    private readonly string? _template = Text(configuration["Interakt:OtpTemplateName"]);
    private readonly string _language = Text(configuration["Interakt:OtpLanguageCode"]) ?? "en";

    public bool Configured => _apiKey is not null && _template is not null;

    public async Task SendOtpAsync(string phone, string otp, CancellationToken cancellationToken)
    {
        if (!Configured)
        {
            throw new InteraktOtpException("WhatsApp OTP is not configured.", StatusCodes.Status503ServiceUnavailable);
        }

        var number = HanuOtpClient.NormalizeIndianMobile(phone);
        if (number is null)
        {
            throw new InteraktOtpException("Phone number is not a valid Indian mobile.", StatusCodes.Status400BadRequest);
        }

        var code = otp?.Trim() ?? "";
        if (code.Length == 0 || code.Length > MaxCodeLength)
        {
            throw new InteraktOtpException("OTP is missing or too long.", StatusCodes.Status400BadRequest);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = new StringContent(BuildBody(number, code, _template!, _language), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", _apiKey);

        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            // Never include the response body or request in the message: it can echo the code.
            throw new InteraktOtpException(
                $"Interakt refused the WhatsApp OTP ({(int)response.StatusCode}).",
                StatusCodes.Status502BadGateway);
        }
    }

    internal static string BuildBody(string number, string code, string template, string language) =>
        JsonSerializer.Serialize(new
        {
            countryCode = "+91",
            phoneNumber = number,
            type = "Template",
            template = new
            {
                name = template,
                languageCode = language,
                bodyValues = new[] { code },
                buttonValues = new Dictionary<string, string[]> { ["0"] = [code] },
            },
        });

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>Caps code sends per phone (on top of Supabase Auth's own limits). In memory, per task.</summary>
public sealed class OtpSendLimiter(TimeProvider time)
{
    public const int MaxSends = 5;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _sends = new();

    public bool TryAcquire(string phone)
    {
        var now = time.GetUtcNow();
        var queue = _sends.GetOrAdd(phone, _ => new Queue<DateTimeOffset>());
        lock (queue)
        {
            while (queue.Count > 0 && now - queue.Peek() > Window)
            {
                queue.Dequeue();
            }

            if (queue.Count >= MaxSends)
            {
                return false;
            }

            queue.Enqueue(now);
            return true;
        }
    }
}
