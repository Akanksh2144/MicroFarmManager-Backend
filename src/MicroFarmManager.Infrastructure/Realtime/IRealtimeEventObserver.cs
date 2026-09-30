using MicroFarmManager.Application.Abstractions;

namespace MicroFarmManager.Infrastructure.Realtime;

/// <summary>
/// Sees every realtime event this process receives, from any instance. Runs on
/// the delivery path, so implementations must only enqueue work and return.
/// Every instance that registers an observer acts on each event, so run a single API replica.
/// </summary>
public interface IRealtimeEventObserver
{
    void OnEvent(RealtimeEvent @event);
}
