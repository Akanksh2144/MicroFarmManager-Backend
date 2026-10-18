using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace MicroFarmManager.Api.Integrations;

/// <summary>Transactional email for Tatsoi buyers, such as monthly statements.</summary>
/// <summary>A file already encoded for Resend. <see cref="ContentBase64"/> is the raw base64, not a data URL.</summary>
public sealed record EmailAttachment(string FileName, string ContentBase64);

public interface IEmailSender
{
    /// <summary>False until an API key and sender are set; nothing is sent then.</summary>
    bool Configured { get; }

    Task SendAsync(
        string to,
        string subject,
        string html,
        string text,
        CancellationToken cancellationToken,
        IReadOnlyList<EmailAttachment>? attachments = null,
        IReadOnlyList<string>? bcc = null);
}

public sealed class EmailSendException(string message) : Exception(message);

/// <summary>Sends through Resend, from <c>Email:From</c> with the key in <c>Resend:ApiKey</c>.</summary>
public sealed class ResendEmailSender(HttpClient http, IConfiguration configuration) : IEmailSender
{
    private readonly string? _apiKey = configuration["Resend:ApiKey"] is { } key && !string.IsNullOrWhiteSpace(key) ? key.Trim() : null;
    private readonly string? _from = configuration["Email:From"] is { } from && !string.IsNullOrWhiteSpace(from) ? from.Trim() : null;

    public bool Configured => _apiKey is not null && _from is not null;

    public async Task SendAsync(
        string to,
        string subject,
        string html,
        string text,
        CancellationToken cancellationToken,
        IReadOnlyList<EmailAttachment>? attachments = null,
        IReadOnlyList<string>? bcc = null)
    {
        if (!Configured)
        {
            throw new EmailSendException("Email is not set up.");
        }

        var files = attachments is { Count: > 0 }
            ? attachments.Select(file => new { filename = file.FileName, content = file.ContentBase64 }).ToArray()
            : null;
        var hidden = bcc is { Count: > 0 } ? bcc : null;
        object payload = (files, hidden) switch
        {
            (null, null) => new { from = _from, to = new[] { to }, subject, html, text },
            (null, not null) => new { from = _from, to = new[] { to }, bcc = hidden, subject, html, text },
            (not null, null) => new { from = _from, to = new[] { to }, subject, html, text, attachments = files },
            _ => new { from = _from, to = new[] { to }, bcc = hidden, subject, html, text, attachments = files },
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.resend.com/emails")
        {
            Content = JsonContent.Create(payload),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new EmailSendException($"Resend refused the email ({(int)response.StatusCode}).");
        }
    }
}
