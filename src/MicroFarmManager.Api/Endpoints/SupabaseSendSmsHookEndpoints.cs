using System.Text.Json;
using MicroFarmManager.Api.Integrations;
using Microsoft.AspNetCore.Mvc;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Supabase Auth Send SMS hook: verify Standard Webhooks, deliver the OTP as a WhatsApp authentication template through Interakt (no SMS fallback).
/// </summary>
public static class SupabaseSendSmsHookEndpoints
{
    private const int MaxWebhookBytes = 65_536;

    public static IEndpointRouteBuilder MapSupabaseSendSmsHookEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v1/auth/hooks/send-sms", SendSmsAsync)
            .AllowAnonymous()
            .DisableAntiforgery()
            .WithName("SupabaseSendSmsHook");

        return app;
    }

    private static async Task<IResult> SendSmsAsync(
        HttpContext http,
        [FromServices] IConfiguration configuration,
        [FromServices] IInteraktOtpClient interaktOtp,
        [FromServices] OtpSendLimiter limiter,
        [FromServices] ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger(typeof(SupabaseSendSmsHookEndpoints));

        var rawSecret = configuration["Supabase:SendSmsHookSecret"];
        if (string.IsNullOrWhiteSpace(rawSecret))
        {
            logger.LogWarning("Send SMS hook rejected: Supabase:SendSmsHookSecret is not set.");
            return HookError(StatusCodes.Status503ServiceUnavailable, "Send SMS hook is not configured.");
        }

        if (!interaktOtp.Configured)
        {
            logger.LogWarning("Send SMS hook rejected: Interakt:ApiKey or Interakt:OtpTemplateName is not set.");
            return HookError(StatusCodes.Status503ServiceUnavailable, "WhatsApp OTP is not configured.");
        }

        if (http.Request.ContentLength is > MaxWebhookBytes)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        var body = await StorefrontImportEndpoints.ReadBodyAsync(http.Request, MaxWebhookBytes, cancellationToken);
        if (body is null)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        var secret = HanuOtpClient.NormalizeHookSecret(rawSecret);
        if (!DodoWebhook.IsValidSignature(
                body,
                http.Request.Headers["webhook-id"].ToString(),
                http.Request.Headers["webhook-timestamp"].ToString(),
                http.Request.Headers["webhook-signature"].ToString(),
                secret))
        {
            return Results.Unauthorized();
        }

        string phone;
        string otp;
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (!root.TryGetProperty("user", out var user)
                || !user.TryGetProperty("phone", out var phoneEl)
                || phoneEl.ValueKind != JsonValueKind.String)
            {
                return HookError(StatusCodes.Status400BadRequest, "Missing user.phone.");
            }

            if (!root.TryGetProperty("sms", out var sms)
                || !sms.TryGetProperty("otp", out var otpEl)
                || otpEl.ValueKind != JsonValueKind.String)
            {
                return HookError(StatusCodes.Status400BadRequest, "Missing sms.otp.");
            }

            phone = phoneEl.GetString() ?? "";
            otp = otpEl.GetString() ?? "";
        }
        catch (JsonException)
        {
            return Results.BadRequest();
        }

        var masked = MaskPhone(phone);
        if (!limiter.TryAcquire(HanuOtpClient.NormalizeIndianMobile(phone) ?? phone))
        {
            logger.LogWarning("Send SMS hook rate limited for {Phone}.", masked);
            return HookError(StatusCodes.Status429TooManyRequests, "Too many codes requested. Try again later.");
        }

        try
        {
            await interaktOtp.SendOtpAsync(phone, otp, cancellationToken);
            logger.LogInformation("Send SMS hook delivered OTP via WhatsApp to {Phone}.", masked);
            return Results.Json(new { });
        }
        catch (InteraktOtpException ex)
        {
            logger.LogWarning("Send SMS hook failed for {Phone}: {Reason}", masked, ex.Message);
            return HookError(ex.HttpStatus ?? StatusCodes.Status502BadGateway, ex.Message);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning("Send SMS hook could not reach Interakt for {Phone}: {Reason}", masked, ex.GetType().Name);
            return HookError(StatusCodes.Status502BadGateway, "WhatsApp provider unreachable.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Send SMS hook failed unexpectedly for {Phone}.", masked);
            return HookError(StatusCodes.Status500InternalServerError, "Failed to send SMS.");
        }
    }

    private static IResult HookError(int status, string message) =>
        Results.Json(
            new { error = new { http_code = status, message } },
            statusCode: status);

    internal static string MaskPhone(string? phone)
    {
        if (string.IsNullOrEmpty(phone))
        {
            return "(none)";
        }

        var digits = new string(phone.Where(char.IsDigit).ToArray());
        if (digits.Length <= 4)
        {
            return "****";
        }

        return $"***{digits[^4..]}";
    }
}
