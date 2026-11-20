using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace MicroFarmManager.Api.Integrations;

public interface IHanuOtpClient
{
    /// <summary>False until <c>HanuOtp:ApiKey</c> is set.</summary>
    bool Configured { get; }

    /// <summary>
    /// Delivers <paramref name="otp"/> to an Indian mobile via HanuOTP.
    /// <paramref name="phone"/> may be E.164 (<c>+91…</c>) or digits; it is normalized to 10 digits.
    /// </summary>
    Task SendOtpAsync(string phone, string otp, CancellationToken cancellationToken);
}

public sealed class HanuOtpException(string message, int? httpStatus = null) : Exception(message)
{
    public int? HttpStatus { get; } = httpStatus;
}

/// <summary>
/// Calls <c>GET https://api.hanuotp.in/sms-otp.php</c> with the OTP Supabase already generated.
/// </summary>
public sealed class HanuOtpClient(HttpClient http, IConfiguration configuration) : IHanuOtpClient
{
    public const string DefaultTemplateId = "default";
    private const string Endpoint = "https://api.hanuotp.in/sms-otp.php";

    private readonly string? _apiKey = Text(configuration["HanuOtp:ApiKey"]);
    private readonly string _templateId = Text(configuration["HanuOtp:TemplateId"]) ?? DefaultTemplateId;

    public bool Configured => _apiKey is not null;

    public async Task SendOtpAsync(string phone, string otp, CancellationToken cancellationToken)
    {
        if (!Configured)
        {
            throw new HanuOtpException("HanuOTP is not configured.", StatusCodes.Status503ServiceUnavailable);
        }

        var number = NormalizeIndianMobile(phone);
        if (number is null)
        {
            throw new HanuOtpException("Phone number is not a valid Indian mobile.", StatusCodes.Status400BadRequest);
        }

        if (string.IsNullOrWhiteSpace(otp))
        {
            throw new HanuOtpException("OTP is missing.", StatusCodes.Status400BadRequest);
        }

        var url = QueryHelpers.AddQueryString(Endpoint, new Dictionary<string, string?>
        {
            ["number"] = number,
            ["OTP"] = otp.Trim(),
            ["apikey"] = _apiKey,
            ["templatesid"] = _templateId,
        });

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new HanuOtpException(
                $"HanuOTP refused the SMS ({(int)response.StatusCode}).",
                (int)response.StatusCode);
        }

        if (!LooksSuccessful(body))
        {
            throw new HanuOtpException("HanuOTP did not accept the SMS.", StatusCodes.Status502BadGateway);
        }
    }

    /// <summary>
    /// Indian E.164 <c>+91XXXXXXXXXX</c> (or <c>91XXXXXXXXXX</c>) → 10-digit mobile.
    /// Already-10-digit numbers pass through. Other digit strings are rejected.
    /// </summary>
    public static string? NormalizeIndianMobile(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone))
        {
            return null;
        }

        var digits = new string(phone.Where(char.IsDigit).ToArray());
        if (digits.Length == 12 && digits.StartsWith("91", StringComparison.Ordinal))
        {
            digits = digits[2..];
        }

        // Indian mobiles are 10 digits starting 6–9.
        return digits.Length == 10 && digits[0] is >= '6' and <= '9' ? digits : null;
    }

    /// <summary>
    /// Supabase dashboard secrets are often <c>v1,whsec_…</c>; Standard Webhooks verify with <c>whsec_…</c>.
    /// </summary>
    public static string NormalizeHookSecret(string secret)
    {
        var trimmed = secret.Trim();
        return trimmed.StartsWith("v1,", StringComparison.OrdinalIgnoreCase)
            ? trimmed[3..].Trim()
            : trimmed;
    }

    internal static bool LooksSuccessful(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return true;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return true;
            }

            if (root.TryGetProperty("success", out var success))
            {
                return success.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.String => !string.Equals(success.GetString(), "false", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(success.GetString(), "0", StringComparison.OrdinalIgnoreCase),
                    JsonValueKind.Number => success.TryGetInt32(out var n) ? n != 0 : true,
                    _ => true,
                };
            }

            if (root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String)
            {
                var value = status.GetString() ?? "";
                if (value.Equals("error", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("failed", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("fail", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            if (root.TryGetProperty("error", out var error)
                && error.ValueKind is not JsonValueKind.Null and not JsonValueKind.False
                && !(error.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(error.GetString())))
            {
                return false;
            }

            return true;
        }
        catch (JsonException)
        {
            // Non-JSON success bodies still count if HTTP was 2xx.
            return true;
        }
    }

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
