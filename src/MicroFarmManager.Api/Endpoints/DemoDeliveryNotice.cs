using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text;
using MicroFarmManager.Api.Integrations;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// A Monday demo stop was marked delivered on the phone. Mail the configured owner, and
/// send the customer an Interakt template. The phone never chooses who receives the email.
/// Only logins listed in <c>DeliveryTest:AllowedEmails</c> may send it, because it messages
/// any number it is given. The app's own delivery_test flag can't decide this: people can
/// edit their own profile data. An empty list means nobody.
/// </summary>
public static class DemoDeliveryNotice
{
    public const string Path = "/api/v1/deliveries/test-notice";

    private const int MaxText = 500;
    private const int MaxBase64Chars = 2_000_000;
    private const int MaxImageBytes = 1_500_000;

    public static async Task<IResult> SendAsync(
        DemoDeliveryNoticeRequest request,
        ClaimsPrincipal user,
        IEmailSender email,
        IInteraktWhatsApp whatsApp,
        IConfiguration configuration,
        ILoggerFactory logs,
        CancellationToken cancellationToken)
    {
        if (!IsAllowed(configuration["DeliveryTest:AllowedEmails"], user.FindFirstValue("email")))
        {
            return Results.Problem(
                title: "Permission denied",
                detail: "This login can't send test delivery messages.",
                statusCode: StatusCodes.Status403Forbidden);
        }

        var logger = logs.CreateLogger("DemoDeliveryNotice");
        var name = Clip(request.CustomerName);
        if (name.Length == 0)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["customerName"] = ["Enter the customer name."],
            });
        }

        var orderId = Clip(request.OrderId);
        var address = Clip(request.Address);
        var packs = Clip(request.Packs);
        var receivedBy = Clip(request.ReceivedBy);
        var note = Clip(request.Note);
        var orderLabel = orderId.Length > 0 ? orderId : name;
        var when = request.DeliveredAt is { } deliveredAt
            ? deliveredAt.ToOffset(TimeSpan.FromHours(5.5)).ToString("dd MMM yyyy, HH:mm", CultureInfo.InvariantCulture)
            : "";

        var emailStatus = await MailOwnerAsync(
            email, configuration, logger, name, orderLabel, address, packs, receivedBy, note, when,
            request.PhotoBase64, request.SignatureBase64, cancellationToken);
        var whatsAppStatus = await MessageCustomerAsync(whatsApp, logger, request.Phone, name, cancellationToken);

        return Results.Ok(new { email = emailStatus, whatsapp = whatsAppStatus });
    }

    /// <summary>True when the login's email is on the comma-separated list. An empty list allows nobody.</summary>
    public static bool IsAllowed(string? allowed, string? email) =>
        !string.IsNullOrWhiteSpace(email)
        && (allowed ?? "")
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains(email.Trim(), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Hidden copies from <c>DeliveryTest:OwnerBcc</c>, split on commas. The recipient is left out.
    /// </summary>
    public static IReadOnlyList<string> OwnerCopies(string? raw, string to)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        return raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(address => address.Contains('@', StringComparison.Ordinal) && !address.Contains(' ', StringComparison.Ordinal))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(address => !address.Equals(to, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    /// <summary>A 10-digit Indian mobile, with an optional 91 prefix stripped.</summary>
    public static (string CountryCode, string Number)? IndianMobile(string? raw)
    {
        var digits = new string((raw ?? "").Where(char.IsDigit).ToArray());
        if (digits.StartsWith("91", StringComparison.Ordinal) && digits.Length == 12)
        {
            digits = digits[2..];
        }

        if (digits.Length == 11 && digits[0] == '0')
        {
            digits = digits[1..];
        }

        if (digits.Length != 10 || digits[0] is < '6' or > '9')
        {
            return null;
        }

        return ("+91", digits);
    }

    private static async Task<string> MailOwnerAsync(
        IEmailSender email,
        IConfiguration configuration,
        ILogger logger,
        string name,
        string orderLabel,
        string address,
        string packs,
        string receivedBy,
        string note,
        string when,
        string? photoBase64,
        string? signatureBase64,
        CancellationToken cancellationToken)
    {
        var owner = configuration["DeliveryTest:OwnerEmail"]?.Trim();
        if (string.IsNullOrWhiteSpace(owner) || !email.Configured)
        {
            return "skipped";
        }

        var lines = new (string Label, string Value)[]
        {
            ("Customer", name),
            ("Order", orderLabel),
            ("Address", address),
            ("Packs", packs),
            ("Received by", receivedBy),
            ("Note", note),
            ("Delivered", when),
        };
        var text = "A stop was marked delivered.\n" + string.Join("\n", lines.Where(line => line.Value.Length > 0).Select(line => $"{line.Label}: {line.Value}"));
        var html = new StringBuilder();
        html.Append("<p>A stop was marked delivered.</p>");
        foreach (var line in lines.Where(line => line.Value.Length > 0))
        {
            html.Append("<p><strong>").Append(WebUtility.HtmlEncode(line.Label)).Append(":</strong> ")
                .Append(WebUtility.HtmlEncode(line.Value)).Append("</p>");
        }

        var files = new List<EmailAttachment>();
        if (ImageFile(photoBase64, "delivery-photo") is { } photo)
        {
            files.Add(photo);
        }

        if (ImageFile(signatureBase64, "delivery-signature") is { } signature)
        {
            files.Add(signature);
        }

        try
        {
            await email.SendAsync(
                owner, $"Delivered: {name}", html.ToString(), text, cancellationToken, files,
                OwnerCopies(configuration["DeliveryTest:OwnerBcc"], owner));
            return "sent";
        }
        catch (Exception ex) when (ex is EmailSendException or HttpRequestException)
        {
            logger.LogWarning("Demo delivery email failed: {Reason}", ex.Message);
            return "failed";
        }
    }

    private static async Task<string> MessageCustomerAsync(
        IInteraktWhatsApp whatsApp,
        ILogger logger,
        string? phone,
        string customerName,
        CancellationToken cancellationToken)
    {
        var mobile = IndianMobile(phone);
        if (mobile is null || !whatsApp.Configured)
        {
            return "skipped";
        }

        try
        {
            await whatsApp.SendDeliveredAsync(mobile.Value.CountryCode, mobile.Value.Number, customerName, cancellationToken);
            logger.LogInformation("Demo delivery WhatsApp sent to {Phone}.", mobile.Value.Number);
            return "sent";
        }
        catch (Exception ex) when (ex is InteraktSendException or HttpRequestException)
        {
            logger.LogWarning("Demo delivery WhatsApp failed: {Reason}", ex.Message);
            return "failed";
        }
    }

    private static EmailAttachment? ImageFile(string? base64, string stem)
    {
        if (string.IsNullOrWhiteSpace(base64) || base64.Length > MaxBase64Chars)
        {
            return null;
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            return null;
        }

        if (bytes.Length == 0 || bytes.Length > MaxImageBytes)
        {
            return null;
        }

        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            return new EmailAttachment($"{stem}.jpg", base64);
        }

        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
        {
            return new EmailAttachment($"{stem}.png", base64);
        }

        return null;
    }

    private static string Clip(string? value)
    {
        var text = value?.Trim() ?? "";
        return text.Length <= MaxText ? text : text[..MaxText];
    }
}

public sealed record DemoDeliveryNoticeRequest(
    string? CustomerName,
    string? Phone,
    string? OrderId,
    string? Address,
    string? Packs,
    string? ReceivedBy,
    string? Note,
    DateTimeOffset? DeliveredAt,
    string? PhotoBase64,
    string? SignatureBase64);
