using System.Collections.Concurrent;
using MicroFarmManager.Api.Integrations;

namespace MicroFarmManager.IntegrationTests.Infrastructure;

/// <summary>Deletes the auth.users row as Supabase would, so foreign keys cascade or set null for real.</summary>
public sealed class FakeAuthUserAdmin : IAuthUserAdmin
{
    private readonly ConcurrentDictionary<Guid, AuthUserDeleteResult> _failing = new();

    public bool IsConfigured { get; set; } = true;

    /// <summary>The next deletion for <paramref name="userId"/> fails without touching the row.</summary>
    public void FailNext(Guid userId) => _failing[userId] = AuthUserDeleteResult.Failed;

    public async Task<AuthUserDeleteResult> DeleteAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (_failing.TryRemove(userId, out var failure))
        {
            return failure;
        }

        await IntegrationDatabase.ExecuteAsync("delete from auth.users where id = @id", ("id", userId));
        return AuthUserDeleteResult.Deleted;
    }
}
