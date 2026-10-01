using System.Collections.Concurrent;
using MicroFarmManager.Api.Integrations;

namespace MicroFarmManager.IntegrationTests.Infrastructure;

/// <summary>Records invite emails instead of calling Supabase Auth.</summary>
public sealed class FakeInviteEmailSender : IInviteEmailSender
{
    private readonly ConcurrentQueue<(string Email, string Organization)> _sent = new();

    public InviteEmailResult NextResult { get; set; } = InviteEmailResult.Sent;

    public IReadOnlyList<string> SentTo(string email) =>
        _sent.Where(s => s.Email == email).Select(s => s.Organization).ToList();

    public Task<InviteEmailResult> SendAsync(string email, string organizationName, CancellationToken cancellationToken)
    {
        _sent.Enqueue((email, organizationName));
        return Task.FromResult(NextResult);
    }
}
