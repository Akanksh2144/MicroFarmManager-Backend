using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Allocating reserves units on a packaged lot. Those units leave the shelf when the
/// order ships (out for delivery, or delivered straight from packed) and go back to
/// the unreserved pool when an unshipped order is cancelled.
/// </summary>
internal static class OrderStock
{
    public static bool HasShipped(SalesOrderStatus status) =>
        status is SalesOrderStatus.OutForDelivery or SalesOrderStatus.Delivered;

    /// <summary>
    /// Stages the lot changes for a status change; the caller saves them together
    /// with the order so both commit or neither does.
    /// </summary>
    public static async Task ApplyTransitionAsync(
        MicroFarmDbContext db,
        Guid orderId,
        SalesOrderStatus previous,
        SalesOrderStatus target,
        CancellationToken cancellationToken)
    {
        var ships = !HasShipped(previous) && HasShipped(target);
        var releases = target == SalesOrderStatus.Cancelled
            && previous != SalesOrderStatus.Cancelled
            && !HasShipped(previous);

        if (!ships && !releases)
        {
            return;
        }

        var allocations = await db.SalesOrderAllocations
            .AsNoTracking()
            .Where(a => a.SalesOrderId == orderId && a.PackagedStockId != null)
            .Select(a => new { StockId = a.PackagedStockId!.Value, a.QuantityAllocated })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (allocations.Count == 0)
        {
            return;
        }

        var stockIds = allocations.Select(a => a.StockId).Distinct().ToList();
        var lots = await db.PackagedStock
            .Where(p => stockIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, cancellationToken)
            .ConfigureAwait(false);

        var now = DateTimeOffset.UtcNow;
        foreach (var allocation in allocations)
        {
            if (!lots.TryGetValue(allocation.StockId, out var lot))
            {
                continue;
            }

            lot.UnitsReserved = Math.Max(0, lot.UnitsReserved - allocation.QuantityAllocated);
            if (ships)
            {
                lot.UnitsOnHand = Math.Max(0, lot.UnitsOnHand - allocation.QuantityAllocated);
                if (lot.UnitsOnHand == 0)
                {
                    lot.Status = PackagedStockStatus.Depleted;
                }
            }

            lot.UpdatedAt = now;
        }
    }
}
