using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MicroFarmManager.Api.Endpoints;

internal static class InventoryLedger
{
    /// <summary>
    /// The requested facility, or the farm's primary one. Returns a problem result when it is
    /// missing or the caller has no access to it.
    /// </summary>
    public static async Task<(FacilityRecord? Facility, IResult? Problem)> ResolveFacilityAsync(
        MicroFarmDbContext db,
        IPermissionChecker permissionChecker,
        Guid? facilityId,
        CancellationToken cancellationToken)
    {
        var facility = facilityId is { } requested
            ? await db.Facilities.FirstOrDefaultAsync(f => f.Id == requested && f.IsActive, cancellationToken).ConfigureAwait(false)
            : await db.Facilities
                .Where(f => f.IsActive)
                .OrderByDescending(f => f.IsPrimary)
                .ThenBy(f => f.CreatedAt)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);

        if (facility is null)
        {
            return (null, facilityId.HasValue
                ? Results.Problem(title: "Facility not found", statusCode: 404)
                : Results.Problem(title: "No active facility", detail: "An active facility is required to record inventory.", statusCode: 409));
        }

        if (!await permissionChecker.HasFacilityAccessAsync(facility.Id, cancellationToken).ConfigureAwait(false))
        {
            return (null, PermissionAuthorizationExtensions.FacilityAccessDenied());
        }

        return (facility, null);
    }

    /// <summary>
    /// Stages a ledger entry against the facility's default location, creating the location and
    /// balance rows on first use. The inventory_transactions triggers own quantity_on_hand: they
    /// reject overdraws and apply the delta on save, so the balance is never written here.
    /// </summary>
    public static async Task<(InventoryTransactionRecord Transaction, InventoryBalanceRecord Balance)> StageAsync(
        MicroFarmDbContext db,
        Guid organizationId,
        Guid facilityId,
        LedgerEntry entry,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;

        var location = await db.InventoryLocations
            .FirstOrDefaultAsync(l => l.FacilityId == facilityId && l.IsActive, cancellationToken)
            .ConfigureAwait(false);

        if (location is null)
        {
            location = new InventoryLocationRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = organizationId,
                FacilityId = facilityId,
                Name = "Main Storage",
                Code = "main-01",
                LocationType = InventoryLocationType.Shelf,
                IsActive = true,
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.InventoryLocations.Add(location);
        }

        var balance = await db.InventoryBalances
            .FirstOrDefaultAsync(b => b.FacilityId == facilityId
                && b.LocationId == location.Id
                && b.ConsumableItemId == entry.ConsumableItemId
                && b.SeedLotId == entry.SeedLotId, cancellationToken)
            .ConfigureAwait(false);

        if (balance is null)
        {
            balance = new InventoryBalanceRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = organizationId,
                FacilityId = facilityId,
                LocationId = location.Id,
                ConsumableItemId = entry.ConsumableItemId,
                SeedLotId = entry.SeedLotId,
                BaseUnit = entry.BaseUnit,
                QuantityOnHand = 0m,
                QuantityReserved = 0m,
                UnitCost = entry.UnitCost,
                Currency = "USD",
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.InventoryBalances.Add(balance);
        }

        var transaction = new InventoryTransactionRecord
        {
            Id = Guid.NewGuid(),
            OrganizationId = organizationId,
            FacilityId = facilityId,
            LocationId = location.Id,
            BalanceId = balance.Id,
            ConsumableItemId = entry.ConsumableItemId,
            SeedLotId = entry.SeedLotId,
            TransactionType = entry.Type,
            QuantityDelta = entry.QuantityDelta,
            UnitCost = entry.UnitCost,
            Currency = balance.Currency ?? "USD",
            ReferenceCode = entry.ReferenceCode,
            Reason = entry.Reason,
            Notes = entry.Notes,
            TransactedAt = now,
            PerformedByUserId = entry.UserId,
        };

        db.InventoryTransactions.Add(transaction);
        return (transaction, balance);
    }
}

internal sealed record LedgerEntry(
    Guid? ConsumableItemId,
    Guid? SeedLotId,
    string BaseUnit,
    InventoryTransactionType Type,
    decimal QuantityDelta,
    decimal UnitCost,
    string? ReferenceCode,
    string? Reason,
    string? Notes,
    Guid? UserId);
