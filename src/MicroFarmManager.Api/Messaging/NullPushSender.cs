using MicroFarmManager.Infrastructure.Push;

namespace MicroFarmManager.Api.Messaging;

/// <summary>Used when Firebase is not configured so the campaign worker can still start.</summary>
public sealed class NullPushSender : IPushSender
{
    public Task<PushResult> SendAsync(
        string deviceToken,
        string title,
        string body,
        IReadOnlyDictionary<string, string> data,
        CancellationToken cancellationToken) =>
        Task.FromResult(PushResult.Failed);
}
