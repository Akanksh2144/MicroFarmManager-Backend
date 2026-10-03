namespace MicroFarmManager.Infrastructure.Push;

/// <summary>
/// Decides whether a token FCM reports as registered with another Firebase project may be
/// deleted. A service account for the wrong project makes every real token look foreign, so a
/// deletion needs this process to have delivered to clearly more devices than it has seen
/// mismatches, and deletions are capped per hour in case that ratio is fooled.
/// </summary>
internal sealed class ForeignTokenGuard(TimeProvider time)
{
    internal const int MaxDeletionsPerHour = 20;

    private static readonly TimeSpan Window = TimeSpan.FromHours(1);

    private readonly Lock _lock = new();

    private long _sent;

    private long _mismatches;

    private long _deleted;

    private int _deletedInWindow;

    private DateTimeOffset _windowStart = DateTimeOffset.MinValue;

    internal long Sent => Interlocked.Read(ref _sent);

    internal long Mismatches
    {
        get
        {
            lock (_lock)
            {
                return _mismatches;
            }
        }
    }

    internal long Deleted
    {
        get
        {
            lock (_lock)
            {
                return _deleted;
            }
        }
    }

    public void RecordSent() => Interlocked.Increment(ref _sent);

    /// <summary>Records one mismatch and returns whether its token may be deleted.</summary>
    public bool ApproveDeletion()
    {
        var sent = Interlocked.Read(ref _sent);
        lock (_lock)
        {
            _mismatches++;
            if (sent <= 2 * _mismatches)
            {
                return false;
            }

            var now = time.GetUtcNow();
            if (now - _windowStart >= Window)
            {
                _windowStart = now;
                _deletedInWindow = 0;
            }

            if (_deletedInWindow >= MaxDeletionsPerHour)
            {
                return false;
            }

            _deletedInWindow++;
            _deleted++;
            return true;
        }
    }
}
