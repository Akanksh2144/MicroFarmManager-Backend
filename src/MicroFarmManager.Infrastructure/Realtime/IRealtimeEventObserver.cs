using MicroFarmManager.Application.Abstractions;

namespace MicroFarmManager.Infrastructure.Realtime;

/// <summary>
/// Sees every realtime event this process receives, from any instance. Runs on
/// the delivery path, so implementations must only enqueue work and return.
/// Register observers in one process only (the worker), or each instance acts.
/// </summary>
public interface IRealtimeEventObserver
{
    void OnEvent(RealtimeEvent @event);
}
