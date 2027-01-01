namespace MicroFarmManager.Api.Integrations;

/// <summary>
/// Does what's due for each store, a few at a time. A store that answers slowly doesn't hold up the others, and the same
/// store is never done twice at once.
/// </summary>
/// <param name="storeOf">Which store it's for.</param>
/// <param name="join">Two things that are due for one store, as one. The later comes second.</param>
/// <param name="work">Does it. It mustn't throw.</param>
internal sealed class ShopifyStoreQueue<TDue>(Func<TDue, Guid> storeOf, Func<TDue, TDue, TDue> join, Func<TDue, CancellationToken, Task> work)
    where TDue : class
{
    private const int StoresAtOnce = 4;

    private readonly Lock _gate = new();

    /// <summary>What's being done now, by store.</summary>
    private readonly Dictionary<Guid, Task> _busy = [];

    /// <summary>Stores that are still busy or wait for their turn, in the order they were found.</summary>
    private readonly OrderedDictionary<Guid, TDue> _next = [];

    public void Add(IEnumerable<TDue> due, CancellationToken stoppingToken)
    {
        lock (_gate)
        {
            foreach (var store in due)
            {
                _next[storeOf(store)] = _next.TryGetValue(storeOf(store), out var waiting) ? join(waiting, store) : store;
            }

            StartWaiting(stoppingToken);
        }
    }

    /// <summary>They stop by themselves once the server does, and what wasn't done is still due in the database.</summary>
    public Task FinishAsync()
    {
        lock (_gate)
        {
            return Task.WhenAll([.. _busy.Values]);
        }
    }

    /// <summary>Fills the free places. Call it inside the lock.</summary>
    private void StartWaiting(CancellationToken stoppingToken)
    {
        while (_busy.Count < StoresAtOnce && !stoppingToken.IsCancellationRequested
            && _next.Values.FirstOrDefault(store => !_busy.ContainsKey(storeOf(store))) is { } next)
        {
            _next.Remove(storeOf(next));
            _busy.Add(storeOf(next), Task.Run(() => WorkThenNextAsync(next, stoppingToken), CancellationToken.None));
        }
    }

    /// <summary>The next store starts as soon as one is done, not at the next round.</summary>
    private async Task WorkThenNextAsync(TDue store, CancellationToken stoppingToken)
    {
        await work(store, stoppingToken).ConfigureAwait(false);
        lock (_gate)
        {
            _busy.Remove(storeOf(store));
            StartWaiting(stoppingToken);
        }
    }
}
