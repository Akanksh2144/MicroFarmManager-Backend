using System.Collections.Concurrent;
using MicroFarmManager.Api.Integrations;

namespace MicroFarmManager.IntegrationTests.Infrastructure;

/// <summary>Records emails instead of calling Resend.</summary>
public sealed class FakeEmailSender : IEmailSender
{
    private readonly ConcurrentQueue<(string To, string Subject, string Html, string Text)> _sent = new();

    public bool Configured { get; set; } = true;

    public IReadOnlyList<(string Subject, string Text)> SentTo(string email) =>
        _sent.Where(s => s.To == email).Select(s => (s.Subject, s.Text)).ToList();

    public Task SendAsync(
        string to,
        string subject,
        string html,
        string text,
        CancellationToken cancellationToken,
        IReadOnlyList<EmailAttachment>? attachments = null,
        IReadOnlyList<string>? bcc = null)
    {
        _sent.Enqueue((to, subject, html, text));
        return Task.CompletedTask;
    }
}
