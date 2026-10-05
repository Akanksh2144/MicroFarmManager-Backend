using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace MicroFarmManager.Api.Integrations;

/// <summary>Transactional email for Tatsoi buyers, such as monthly statements.</summary>
public interface IEmailSender
{
    /// <summary>False until an API key and sender are set; nothing is sent then.</summary>
    bool Configured { get; }

    Task SendAsync(string to, string subject, string html, string text, CancellationToken cancellationToken);
}

public sealed class EmailSendException(string message) : Exception(message);

/// <summary>Sends through Resend, from <c>Email:From</c> with the key in <c>Resend:ApiKey</c>.</summary>
public sealed class ResendEmailSender(HttpClient http, IConfiguration configuration) : IEmailSender
{
    private readonly string? _apiKey = configuration["Resend:ApiKey"] is { } key && !string.IsNullOrWhiteSpace(key) ? key.Trim() : null;
    private readonly string? _from = configuration["Email:From"] is { } from && !string.IsNullOrWhiteSpace(from) ? from.Trim() : null;

    public bool Configured => _apiKey is not null && _from is not null;

    public async Task SendAsync(string to, string subject, string html, string text, CancellationToken cancellationToken)
    {
        if (!Configured)
        {
            throw new EmailSendException("Email is not set up.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.resend.com/emails")
        {
            Content = JsonContent.Create(new { from = _from, to = new[] { to }, subject, html, text }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new EmailSendException($"Resend refused the email ({(int)response.StatusCode}).");
        }
    }
}
