using System.Security.Claims;
using System.Text.RegularExpressions;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

using MicroFarmManager.Api.Security;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Inventory and consumables tracking: consumables, seed lots, balances, and ledger adjustments.
/// Directly maps to Supabase tables: consumable_items, seed_lots, inventory_balances, inventory_transactions, and inventory_locations.
/// </summary>
public static partial class InventoryEndpoints
{
    private const decimal MaxAdjustmentQuantity = 100_000_000m;

    public static IEndpointRouteBuilder MapInventoryEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/inventory").RequireAuthorization().RequireActiveMember();

        // -------------------------------------------------------------
        // UNIFIED ITEMS (For frontend shelf / master list)
        // -------------------------------------------------------------
        group.MapGet("/items", async (
            [FromServices] MicroFarmDbContext db,
            string? search,
            bool? lowStockOnly,
            CancellationToken cancellationToken) =>
        {
            var consumablesQuery = db.ConsumableItems.AsNoTracking().Where(c => c.IsActive);
            var seedLotsQuery = db.SeedLots.AsNoTracking().Where(s => s.Status == SeedLotStatus.Active);

            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim().ToLower();
                consumablesQuery = consumablesQuery.Where(c => c.Name.ToLower().Contains(term) || c.Sku.ToLower().Contains(term));
                seedLotsQuery = seedLotsQuery.Where(s => s.LotNumber.ToLower().Contains(term));
            }

            var consumables = await consumablesQuery.OrderBy(c => c.Name).Take(200).ToListAsync(cancellationToken).ConfigureAwait(false);
            var seedLots = await seedLotsQuery.OrderBy(s => s.LotNumber).Take(200).ToListAsync(cancellationToken).ConfigureAwait(false);

            var consumableIds = consumables.Select(c => c.Id).ToList();
            var seedLotIds = seedLots.Select(s => s.Id).ToList();

            var balances = await db.InventoryBalances
                .AsNoTracking()
                .Where(b => (b.ConsumableItemId != null && consumableIds.Contains(b.ConsumableItemId.Value))
                         || (b.SeedLotId != null && seedLotIds.Contains(b.SeedLotId.Value)))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var consumableBalances = balances
                .Where(b => b.ConsumableItemId.HasValue)
                .GroupBy(b => b.ConsumableItemId!.Value)
                .ToDictionary(g => g.Key, g => g.Sum(b => b.QuantityOnHand));

            var seedLotBalances = balances
                .Where(b => b.SeedLotId.HasValue)
                .GroupBy(b => b.SeedLotId!.Value)
                .ToDictionary(g => g.Key, g => g.Sum(b => b.QuantityOnHand));

            var varietyIds = seedLots.Select(s => s.CropVarietyId).Distinct().ToList();
            var varieties = await db.CropVarieties
                .AsNoTracking()
                .Where(v => varietyIds.Contains(v.Id))
                .ToDictionaryAsync(v => v.Id, v => v.Name, cancellationToken)
                .ConfigureAwait(false);

            var items = new List<UnifiedInventoryItemResponse>();

            foreach (var c in consumables)
            {
                var stock = consumableBalances.GetValueOrDefault(c.Id, 0m);
                if (lowStockOnly == true && stock > c.ReorderPoint) continue;

                var status = stock <= 0 ? "Out of Stock" : (stock <= c.ReorderPoint ? "Low Stock" : "In Stock");
                items.Add(new UnifiedInventoryItemResponse(
                    c.Id,
                    c.Sku,
                    c.Name,
                    PgEnum.Label(c.Category),
                    "consumable",
                    c.BaseUnit,
                    stock,
                    c.ReorderPoint,
                    c.DefaultCostPerUnit,
                    status,
                    c.IsActive,
                    null,
                    null,
                    null));
            }

            foreach (var s in seedLots)
            {
                var stock = seedLotBalances.GetValueOrDefault(s.Id, s.InitialQuantityGrams);
                var status = stock <= 0 ? "Out of Stock" : (stock <= 500m ? "Low Stock" : "In Stock");
                var varietyName = varieties.GetValueOrDefault(s.CropVarietyId, "Unknown Variety");

                items.Add(new UnifiedInventoryItemResponse(
                    s.Id,
                    s.LotNumber,
                    $"{varietyName} (Lot {s.LotNumber})",
                    "seeds",
                    "consumable",
                    "g",
                    stock,
                    500m,
                    s.CostPerGram,
                    status,
                    s.Status == SeedLotStatus.Active,
                    varietyName,
                    s.LotNumber,
                    s.GerminationRatePercent));
            }

            return Results.Ok(items);
        })
        .WithName("ListUnifiedInventoryItems")
        .RequirePermission(ReadAccess.Inventory);

        // -------------------------------------------------------------
        // CONSUMABLES
        // -------------------------------------------------------------
        group.MapGet("/consumables", async (
            [FromServices] MicroFarmDbContext db,
            string? category,
            string? search,
            bool? includeInactive,
            CancellationToken cancellationToken) =>
        {
            var query = db.ConsumableItems.AsNoTracking();

            if (includeInactive != true)
            {
                query = query.Where(c => c.IsActive);
            }

            if (!string.IsNullOrWhiteSpace(category) && PgEnum.TryParse<ConsumableCategory>(category, out var cat))
            {
                query = query.Where(c => c.Category == cat);
            }

            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim().ToLower();
                query = query.Where(c => c.Name.ToLower().Contains(term) || c.Sku.ToLower().Contains(term));
            }

            var items = await query.OrderBy(c => c.Name).Take(200).ToListAsync(cancellationToken).ConfigureAwait(false);
            return Results.Ok(items.Select(ConsumableItemResponse.From).ToList());
        })
        .WithName("ListConsumableItems")
        .RequirePermission(ReadAccess.Inventory);

        group.MapGet("/consumables/{id:guid}", async (
            Guid id,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var item = await db.ConsumableItems
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (item is null)
            {
                return Results.NotFound();
            }

            var transactions = await db.InventoryTransactions
                .AsNoTracking()
                .Where(t => t.ConsumableItemId == id)
                .OrderByDescending(t => t.TransactedAt)
                .Take(20)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var totalOnHand = await db.InventoryBalances
                .AsNoTracking()
                .Where(b => b.ConsumableItemId == id)
                .SumAsync(b => (decimal?)b.QuantityOnHand, cancellationToken)
                .ConfigureAwait(false) ?? 0m;

            return Results.Ok(new ConsumableDetailResponse(
                ConsumableItemResponse.From(item),
                totalOnHand,
                transactions.Select(InventoryTransactionResponse.From).ToList()));
        })
        .WithName("GetConsumableItem")
        .RequirePermission(ReadAccess.Inventory);

        group.MapPost("/consumables", async (
            CreateConsumableRequest request,
            ClaimsPrincipal user,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            [FromServices] IPermissionChecker permissionChecker,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.Name))
            {
                return EndpointHelpers.Invalid(nameof(request.Name), "Name is required.");
            }

            if (string.IsNullOrWhiteSpace(request.Sku))
            {
                return EndpointHelpers.Invalid(nameof(request.Sku), "SKU is required.");
            }

            if (!string.IsNullOrWhiteSpace(request.Category)
                && !PgEnum.TryParse<ConsumableCategory>(request.Category, out _))
            {
                return EndpointHelpers.Invalid(
                    nameof(request.Category),
                    $"Unknown category. Expected one of: {string.Join(", ", PgEnum.Labels<ConsumableCategory>())}.");
            }

            var sku = request.Sku.Trim().ToLowerInvariant();
            if (!SkuPattern().IsMatch(sku))
            {
                return EndpointHelpers.Invalid(nameof(request.Sku), "SKU must be 2-50 characters: letters, numbers, hyphens or underscores.");
            }

            if (!TryResolveBaseUnit(request.BaseUnit, out var uomDimension, out var baseUnit))
            {
                return EndpointHelpers.Invalid(
                    nameof(request.BaseUnit),
                    "Base unit must be each, gram or milliliter. Record larger quantities in these units (1 kg = 1000 gram).");
            }

            if (request.ReorderQuantity is <= 0)
            {
                return EndpointHelpers.Invalid(nameof(request.ReorderQuantity), "Reorder quantity must be greater than zero when set.");
            }

            if (request.OpeningQuantity is < 0 or > MaxAdjustmentQuantity)
            {
                return EndpointHelpers.Invalid(nameof(request.OpeningQuantity), $"Opening quantity must be between 0 and {MaxAdjustmentQuantity:N0}.");
            }

            FacilityRecord? facility = null;
            if (request.OpeningQuantity > 0)
            {
                (facility, var facilityProblem) = await InventoryLedger
                    .ResolveFacilityAsync(db, permissionChecker, request.FacilityId, cancellationToken)
                    .ConfigureAwait(false);
                if (facility is null)
                {
                    return facilityProblem!;
                }
            }

            Guid.TryParse(user.FindFirstValue("sub"), out var userId);
            var category = PgEnum.ParseOrDefault(request.Category, ConsumableCategory.General);
            var now = DateTimeOffset.UtcNow;

            var item = new ConsumableItemRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = tenant.FarmId.Value,
                Name = request.Name.Trim(),
                Sku = sku,
                Category = category,
                UomDimension = uomDimension,
                BaseUnit = baseUnit,
                DefaultCostPerUnit = request.DefaultCostPerUnit ?? 0m,
                ReorderPoint = request.ReorderPoint ?? 0m,
                ReorderQuantity = request.ReorderQuantity,
                Description = request.Description?.Trim(),
                IsActive = true,
                CreatedAt = now,
                UpdatedAt = now,
                UpdatedByUserId = userId != Guid.Empty ? userId : null,
            };

            db.ConsumableItems.Add(item);

            if (facility is not null)
            {
                await InventoryLedger.StageAsync(
                    db,
                    tenant.FarmId.Value,
                    facility.Id,
                    new LedgerEntry(item.Id, null, baseUnit, InventoryTransactionType.PurchaseReceipt, request.OpeningQuantity!.Value,
                        item.DefaultCostPerUnit, null, "Opening stock", null, CurrentUserId(user)),
                    cancellationToken).ConfigureAwait(false);
            }

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Created($"/api/v1/inventory/consumables/{item.Id}", ConsumableItemResponse.From(item)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("CreateConsumableItem")
        .RequirePermission("inventory:adjust");

        group.MapPatch("/consumables/{id:guid}", async (
            Guid id,
            UpdateConsumableRequest request,
            ClaimsPrincipal user,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var item = await db.ConsumableItems
                .FirstOrDefaultAsync(c => c.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (item is null)
            {
                return Results.NotFound();
            }

            if (request.Name is not null)
            {
                if (string.IsNullOrWhiteSpace(request.Name))
                {
                    return EndpointHelpers.Invalid(nameof(request.Name), "Name cannot be blank.");
                }

                item.Name = request.Name.Trim();
            }

            if (request.Sku is not null)
            {
                var sku = request.Sku.Trim().ToLowerInvariant();
                if (!SkuPattern().IsMatch(sku))
                {
                    return EndpointHelpers.Invalid(nameof(request.Sku), "SKU must be 2-50 characters: letters, numbers, hyphens or underscores.");
                }

                item.Sku = sku;
            }

            if (request.Category is not null)
            {
                if (!PgEnum.TryParse<ConsumableCategory>(request.Category, out var category))
                {
                    return EndpointHelpers.Invalid(
                        nameof(request.Category),
                        $"Unknown category. Expected one of: {string.Join(", ", PgEnum.Labels<ConsumableCategory>())}.");
                }

                item.Category = category;
            }

            if (request.BaseUnit is not null)
            {
                if (!TryResolveBaseUnit(request.BaseUnit, out var uomDimension, out var baseUnit))
                {
                    return EndpointHelpers.Invalid(
                        nameof(request.BaseUnit),
                        "Base unit must be each, gram or milliliter. Record larger quantities in these units (1 kg = 1000 gram).");
                }

                // Every balance and ledger row is counted in the base unit.
                if (baseUnit != item.BaseUnit
                    && await db.InventoryBalances.AnyAsync(b => b.ConsumableItemId == id, cancellationToken).ConfigureAwait(false))
                {
                    return EndpointHelpers.InUse("The unit cannot change once stock has been recorded. Create a new item instead.");
                }

                item.UomDimension = uomDimension;
                item.BaseUnit = baseUnit;
            }

            if (request.DefaultCostPerUnit is < 0)
            {
                return EndpointHelpers.Invalid(nameof(request.DefaultCostPerUnit), "Cost cannot be negative.");
            }

            if (request.ReorderPoint is < 0)
            {
                return EndpointHelpers.Invalid(nameof(request.ReorderPoint), "Reorder point cannot be negative.");
            }

            if (request.ReorderQuantity is <= 0)
            {
                return EndpointHelpers.Invalid(nameof(request.ReorderQuantity), "Reorder quantity must be greater than zero when set.");
            }

            item.DefaultCostPerUnit = request.DefaultCostPerUnit ?? item.DefaultCostPerUnit;
            item.ReorderPoint = request.ReorderPoint ?? item.ReorderPoint;
            item.ReorderQuantity = request.ReorderQuantity ?? item.ReorderQuantity;
            if (request.Description is not null) item.Description = EndpointHelpers.NullIfBlank(request.Description);
            if (request.IsActive is { } isActive) item.IsActive = isActive;

            Guid.TryParse(user.FindFirstValue("sub"), out var userId);
            item.UpdatedAt = DateTimeOffset.UtcNow;
            item.UpdatedByUserId = userId != Guid.Empty ? userId : null;

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Ok(ConsumableItemResponse.From(item)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("UpdateConsumableItem")
        .RequirePermission("inventory:adjust");

        // An item with ledger history is archived; one that never moved is
        // removed together with its empty balance rows.
        group.MapDelete("/consumables/{id:guid}", async (
            Guid id,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var item = await db.ConsumableItems
                .FirstOrDefaultAsync(c => c.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (item is null)
            {
                return Results.NotFound();
            }

            var hasHistory = await db.InventoryTransactions
                .AnyAsync(t => t.ConsumableItemId == id, cancellationToken)
                .ConfigureAwait(false);

            var balances = await db.InventoryBalances
                .Where(b => b.ConsumableItemId == id)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            if (!hasHistory && balances.All(b => b.QuantityOnHand == 0 && b.QuantityReserved == 0))
            {
                db.InventoryBalances.RemoveRange(balances);
                db.ConsumableItems.Remove(item);
                if (await EndpointHelpers.TryDeleteAsync(db, cancellationToken).ConfigureAwait(false))
                {
                    return Results.NoContent();
                }

                item = await db.ConsumableItems.FirstAsync(c => c.Id == id, cancellationToken).ConfigureAwait(false);
            }

            item.IsActive = false;
            item.UpdatedAt = DateTimeOffset.UtcNow;

            return await EndpointHelpers.SaveAsync(db, () => Results.NoContent(), cancellationToken).ConfigureAwait(false);
        })
        .WithName("DeleteConsumableItem")
        .RequirePermission("inventory:adjust");

        // -------------------------------------------------------------
        // SEED LOTS
        // -------------------------------------------------------------
        group.MapGet("/seed-lots", async (
            [FromServices] MicroFarmDbContext db,
            Guid? cropVarietyId,
            string? status,
            string? search,
            CancellationToken cancellationToken) =>
        {
            var query = db.SeedLots.AsNoTracking();

            if (cropVarietyId.HasValue)
            {
                query = query.Where(s => s.CropVarietyId == cropVarietyId.Value);
            }

            if (!string.IsNullOrWhiteSpace(status) && PgEnum.TryParse<SeedLotStatus>(status, out var lotStatus))
            {
                query = query.Where(s => s.Status == lotStatus);
            }

            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim().ToLower();
                query = query.Where(s => s.LotNumber.ToLower().Contains(term));
            }

            var lots = await query.OrderByDescending(s => s.CreatedAt).Take(200).ToListAsync(cancellationToken).ConfigureAwait(false);

            var varietyIds = lots.Select(l => l.CropVarietyId).Distinct().ToList();
            var varieties = await db.CropVarieties
                .AsNoTracking()
                .Where(v => varietyIds.Contains(v.Id))
                .ToDictionaryAsync(v => v.Id, v => v.Name, cancellationToken)
                .ConfigureAwait(false);

            var responses = lots.Select(l => new SeedLotResponse(
                l.Id,
                l.CropVarietyId,
                varieties.GetValueOrDefault(l.CropVarietyId, "Unknown Variety"),
                l.LotNumber,
                PgEnum.Label(l.Status),
                l.GerminationRatePercent,
                l.PurityPercent,
                l.SeedsPerGram,
                l.InitialQuantityGrams,
                l.CostPerGram,
                l.Notes,
                l.CreatedAt)).ToList();

            return Results.Ok(responses);
        })
        .WithName("ListSeedLots")
        .RequirePermission(ReadAccess.Inventory);

        group.MapPost("/seed-lots", async (
            CreateSeedLotRequest request,
            ClaimsPrincipal user,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            [FromServices] IPermissionChecker permissionChecker,
            CancellationToken cancellationToken) =>
        {
            var lotNumber = request.LotNumber?.Trim() ?? string.Empty;
            if (lotNumber.Length is 0 or > 100)
            {
                return EndpointHelpers.Invalid(nameof(request.LotNumber), "Lot number is required and must be at most 100 characters.");
            }

            if (request.QuantityGrams is <= 0 or > MaxAdjustmentQuantity)
            {
                return EndpointHelpers.Invalid(nameof(request.QuantityGrams), $"Quantity must be greater than 0 and at most {MaxAdjustmentQuantity:N0} grams.");
            }

            if (request.CostPerGram is < 0)
            {
                return EndpointHelpers.Invalid(nameof(request.CostPerGram), "Cost per gram cannot be negative.");
            }

            if (request.GerminationRatePercent is < 0 or > 100 || request.PurityPercent is < 0 or > 100)
            {
                return EndpointHelpers.Invalid(nameof(request.GerminationRatePercent), "Germination and purity must be between 0 and 100 percent.");
            }

            if (request.SeedsPerGram is <= 0)
            {
                return EndpointHelpers.Invalid(nameof(request.SeedsPerGram), "Seeds per gram must be greater than zero.");
            }

            var supplierName = EndpointHelpers.NullIfBlank(request.SupplierName) ?? "Unspecified supplier";
            if (supplierName.Length > 150 || request.Notes?.Trim().Length > 2000)
            {
                return EndpointHelpers.Invalid("Text", "Supplier name or notes are too long.");
            }

            var varietyExists = await db.CropVarieties
                .AnyAsync(v => v.Id == request.CropVarietyId, cancellationToken)
                .ConfigureAwait(false);
            if (!varietyExists)
            {
                return EndpointHelpers.Invalid(nameof(request.CropVarietyId), "Choose a crop variety from your catalog.");
            }

            var farmTimeZone = await EndpointHelpers.FarmTimeZoneAsync(db, cancellationToken).ConfigureAwait(false);
            var receivedDate = request.ReceivedDate ?? FarmClock.TodayInZone(farmTimeZone, DateTimeOffset.UtcNow);
            if (request.ExpiresAt < receivedDate)
            {
                return EndpointHelpers.Invalid(nameof(request.ExpiresAt), "Expiry date cannot be before the received date.");
            }

            var (facility, facilityProblem) = await InventoryLedger
                .ResolveFacilityAsync(db, permissionChecker, request.FacilityId, cancellationToken)
                .ConfigureAwait(false);
            if (facility is null)
            {
                return facilityProblem!;
            }

            var userId = CurrentUserId(user);

            SupplierRecord? supplier;
            if (request.SupplierId is { } supplierId)
            {
                supplier = await db.Suppliers
                    .FirstOrDefaultAsync(s => s.Id == supplierId, cancellationToken)
                    .ConfigureAwait(false);
                if (supplier is null)
                {
                    return EndpointHelpers.Invalid(nameof(request.SupplierId), "Supplier not found.");
                }
            }
            else
            {
                // uq_suppliers_org_name is on lower(name) and covers archived suppliers, so the lookup must too.
                var nameKey = supplierName.ToLowerInvariant();
                Task<SupplierRecord?> FindByName() => db.Suppliers
                    .FirstOrDefaultAsync(s => s.Name.ToLower() == nameKey, cancellationToken);

                supplier = await FindByName().ConfigureAwait(false);
                if (supplier is null)
                {
                    supplier = new SupplierRecord
                    {
                        Id = Guid.NewGuid(),
                        OrganizationId = tenant.FarmId.Value,
                        Name = supplierName,
                        IsActive = true,
                        UpdatedByUserId = userId,
                    };
                    db.Suppliers.Add(supplier);
                    try
                    {
                        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (DbUpdateException e) when (e.InnerException is PostgresException
                    {
                        SqlState: PostgresErrorCodes.UniqueViolation,
                        ConstraintName: "uq_suppliers_org_name",
                    })
                    {
                        // A concurrent request created the same supplier first.
                        db.ChangeTracker.Clear();
                        supplier = await FindByName().ConfigureAwait(false)
                            ?? throw new InvalidOperationException("Supplier vanished after a duplicate-name conflict.");
                    }
                }
                else if (!supplier.IsActive)
                {
                    supplier.IsActive = true;
                    supplier.UpdatedByUserId = userId;
                }
            }

            var lotKey = lotNumber.ToLowerInvariant();
            var duplicate = await db.SeedLots
                .AnyAsync(s => s.SupplierId == supplier.Id && s.LotNumber.ToLower() == lotKey, cancellationToken)
                .ConfigureAwait(false);
            if (duplicate)
            {
                return Results.Problem(
                    title: "Seed lot already exists",
                    detail: $"Lot {lotNumber} from {supplier.Name} is already in inventory. Record a stock receipt on it instead.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            var lot = new SeedLotRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = tenant.FarmId.Value,
                CropVarietyId = request.CropVarietyId,
                SupplierId = supplier.Id,
                LotNumber = lotNumber,
                Status = SeedLotStatus.Active,
                GerminationRatePercent = request.GerminationRatePercent,
                PurityPercent = request.PurityPercent,
                SeedsPerGram = request.SeedsPerGram,
                InitialQuantityGrams = request.QuantityGrams,
                CostPerGram = request.CostPerGram ?? 0m,
                ReceivedDate = receivedDate,
                ExpiresAt = request.ExpiresAt,
                Notes = EndpointHelpers.NullIfBlank(request.Notes),
                UpdatedByUserId = userId,
            };
            db.SeedLots.Add(lot);

            await InventoryLedger.StageAsync(
                db,
                tenant.FarmId.Value,
                facility.Id,
                new LedgerEntry(null, lot.Id, "gram", InventoryTransactionType.PurchaseReceipt, lot.InitialQuantityGrams,
                    lot.CostPerGram, lot.LotNumber, "Opening stock", null, userId),
                cancellationToken).ConfigureAwait(false);

            var varietyName = await db.CropVarieties
                .Where(v => v.Id == lot.CropVarietyId)
                .Select(v => v.Name)
                .FirstAsync(cancellationToken)
                .ConfigureAwait(false);

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Created($"/api/v1/inventory/seed-lots/{lot.Id}", new SeedLotResponse(
                    lot.Id,
                    lot.CropVarietyId,
                    varietyName,
                    lot.LotNumber,
                    PgEnum.Label(lot.Status),
                    lot.GerminationRatePercent,
                    lot.PurityPercent,
                    lot.SeedsPerGram,
                    lot.InitialQuantityGrams,
                    lot.CostPerGram,
                    lot.Notes,
                    lot.CreatedAt)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("CreateSeedLot")
        .RequirePermission("inventory:adjust");

        // -------------------------------------------------------------
        // ADJUSTMENTS & TRANSACTIONS
        // -------------------------------------------------------------
        group.MapPost("/adjust", async (
            AdjustStockRequest request,
            ClaimsPrincipal user,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            [FromServices] IPermissionChecker permissionChecker,
            CancellationToken cancellationToken) =>
        {
            if (request.ConsumableItemId.HasValue == request.SeedLotId.HasValue)
            {
                return EndpointHelpers.Invalid("ItemId", "Specify exactly one of ConsumableItemId or SeedLotId.");
            }

            if (request.QuantityDelta == 0)
            {
                return EndpointHelpers.Invalid(nameof(request.QuantityDelta), "Quantity delta cannot be zero.");
            }

            if (Math.Abs(request.QuantityDelta) > MaxAdjustmentQuantity)
            {
                return EndpointHelpers.Invalid(nameof(request.QuantityDelta), $"Quantity delta cannot exceed {MaxAdjustmentQuantity:N0}.");
            }

            var txType = InventoryTransactionType.CycleCountAdjustment;
            if (request.TransactionType is not null && !PgEnum.TryParse(request.TransactionType, out txType))
            {
                return EndpointHelpers.Invalid(nameof(request.TransactionType), "Unknown transaction type.");
            }

            switch (txType)
            {
                case InventoryTransactionType.InternalTransferIn or InventoryTransactionType.InternalTransferOut:
                    return EndpointHelpers.Invalid(nameof(request.TransactionType), "Transfers cannot be recorded as adjustments.");
                case InventoryTransactionType.PurchaseReceipt when request.QuantityDelta < 0:
                    return EndpointHelpers.Invalid(nameof(request.QuantityDelta), "A receipt must add stock.");
                case InventoryTransactionType.SpoilageWaste or InventoryTransactionType.ReturnToSupplier or InventoryTransactionType.BatchConsumption
                    when request.QuantityDelta > 0:
                    return EndpointHelpers.Invalid(nameof(request.QuantityDelta), "This transaction type must remove stock.");
            }

            if (request.ReferenceCode?.Trim().Length > 120 || request.Reason?.Trim().Length > 500 || request.Notes?.Trim().Length > 2000)
            {
                return EndpointHelpers.Invalid("Text", "Reference code, reason or notes are too long.");
            }

            var (facility, facilityProblem) = await InventoryLedger
                .ResolveFacilityAsync(db, permissionChecker, request.FacilityId, cancellationToken)
                .ConfigureAwait(false);
            if (facility is null)
            {
                return facilityProblem!;
            }

            decimal unitCost = 0m;
            string baseUnit = "units";

            if (request.ConsumableItemId.HasValue)
            {
                var consumable = await db.ConsumableItems.FirstOrDefaultAsync(c => c.Id == request.ConsumableItemId.Value, cancellationToken).ConfigureAwait(false);
                if (consumable is null)
                {
                    return Results.Problem(title: "Consumable not found", statusCode: 404);
                }

                unitCost = consumable.DefaultCostPerUnit;
                baseUnit = consumable.BaseUnit;
            }
            else
            {
                var seed = await db.SeedLots.FirstOrDefaultAsync(s => s.Id == request.SeedLotId!.Value, cancellationToken).ConfigureAwait(false);
                if (seed is null)
                {
                    return Results.Problem(title: "Seed lot not found", statusCode: 404);
                }

                unitCost = seed.CostPerGram;
                baseUnit = "g";
            }

            var (transaction, balance) = await InventoryLedger.StageAsync(
                db,
                tenant.FarmId.Value,
                facility.Id,
                new LedgerEntry(
                    request.ConsumableItemId,
                    request.SeedLotId,
                    baseUnit,
                    txType,
                    request.QuantityDelta,
                    unitCost,
                    request.ReferenceCode?.Trim(),
                    request.Reason?.Trim(),
                    request.Notes?.Trim(),
                    CurrentUserId(user)),
                cancellationToken).ConfigureAwait(false);

            var saved = await EndpointHelpers.SaveAsync(db, () => Results.Ok(), cancellationToken).ConfigureAwait(false);
            if (saved is not Ok)
            {
                return saved;
            }

            var quantityOnHand = await db.InventoryBalances
                .AsNoTracking()
                .Where(b => b.Id == balance.Id)
                .Select(b => b.QuantityOnHand)
                .FirstAsync(cancellationToken)
                .ConfigureAwait(false);

            return Results.Ok(new
            {
                balanceId = balance.Id,
                quantityOnHand,
                transaction = InventoryTransactionResponse.From(transaction),
            });
        })
        .WithName("AdjustStock")
        .RequirePermission("inventory:adjust");

        group.MapGet("/transactions", async (
            [FromServices] MicroFarmDbContext db,
            Guid? consumableItemId,
            Guid? seedLotId,
            string? transactionType,
            CancellationToken cancellationToken) =>
        {
            var query = db.InventoryTransactions.AsNoTracking();

            if (consumableItemId.HasValue)
            {
                query = query.Where(t => t.ConsumableItemId == consumableItemId.Value);
            }

            if (seedLotId.HasValue)
            {
                query = query.Where(t => t.SeedLotId == seedLotId.Value);
            }

            if (!string.IsNullOrWhiteSpace(transactionType) && PgEnum.TryParse<InventoryTransactionType>(transactionType, out var txType))
            {
                query = query.Where(t => t.TransactionType == txType);
            }

            var transactions = await query
                .OrderByDescending(t => t.TransactedAt)
                .Take(200)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            return Results.Ok(transactions.Select(InventoryTransactionResponse.From).ToList());
        })
        .WithName("ListInventoryTransactions")
        .RequirePermission(ReadAccess.Inventory);

        return app;
    }

    // chk_consumables_canonical_uom: quantities are stored in one base unit
    // per dimension so balances and costs never mix grams with kilograms.
    private static bool TryResolveBaseUnit(string? input, out UomDimension dimension, out string baseUnit)
    {
        switch (input?.Trim().ToLowerInvariant())
        {
            case null or "" or "each" or "unit" or "units" or "piece" or "pieces" or "pcs":
                (dimension, baseUnit) = (UomDimension.Count, "each");
                return true;
            case "gram" or "grams" or "g":
                (dimension, baseUnit) = (UomDimension.Mass, "gram");
                return true;
            case "milliliter" or "milliliters" or "millilitre" or "millilitres" or "ml":
                (dimension, baseUnit) = (UomDimension.Volume, "milliliter");
                return true;
            default:
                (dimension, baseUnit) = (UomDimension.Count, string.Empty);
                return false;
        }
    }

    private static Guid? CurrentUserId(ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirstValue("sub"), out var id) && id != Guid.Empty ? id : null;

    [GeneratedRegex("^[a-z0-9_-]{2,50}$")]
    private static partial Regex SkuPattern();
}

public sealed record UnifiedInventoryItemResponse(
    Guid Id,
    string Sku,
    string Name,
    string Category,
    string Classification,
    string BaseUom,
    decimal CurrentStockBase,
    decimal ReorderPointBase,
    decimal UnitCostBase,
    string Status,
    bool IsActive,
    string? Cultivar,
    string? SeedLotNumber,
    decimal? GerminationRatePct);

public sealed record ConsumableItemResponse(
    Guid Id,
    string Sku,
    string Name,
    string Category,
    string BaseUnit,
    decimal DefaultCostPerUnit,
    decimal ReorderPoint,
    decimal? ReorderQuantity,
    string? Description,
    bool IsActive)
{
    public static ConsumableItemResponse From(ConsumableItemRecord c) => new(
        c.Id,
        c.Sku,
        c.Name,
        PgEnum.Label(c.Category),
        c.BaseUnit,
        c.DefaultCostPerUnit,
        c.ReorderPoint,
        c.ReorderQuantity,
        c.Description,
        c.IsActive);
}

public sealed record ConsumableDetailResponse(
    ConsumableItemResponse Item,
    decimal QuantityOnHand,
    IReadOnlyList<InventoryTransactionResponse> RecentTransactions);

public sealed record CreateConsumableRequest
{
    public string Name { get; init; } = string.Empty;
    public string Sku { get; init; } = string.Empty;
    public string? Category { get; init; }
    public string? BaseUnit { get; init; }
    public decimal? DefaultCostPerUnit { get; init; }
    public decimal? ReorderPoint { get; init; }
    public decimal? ReorderQuantity { get; init; }
    public string? Description { get; init; }
    public decimal? OpeningQuantity { get; init; }
    public Guid? FacilityId { get; init; }
}

public sealed record UpdateConsumableRequest
{
    public string? Name { get; init; }
    public string? Sku { get; init; }
    public string? Category { get; init; }
    public string? BaseUnit { get; init; }
    public decimal? DefaultCostPerUnit { get; init; }
    public decimal? ReorderPoint { get; init; }
    public decimal? ReorderQuantity { get; init; }
    public string? Description { get; init; }
    public bool? IsActive { get; init; }
}

public sealed record SeedLotResponse(
    Guid Id,
    Guid CropVarietyId,
    string VarietyName,
    string LotNumber,
    string Status,
    decimal? GerminationRatePercent,
    decimal? PurityPercent,
    decimal? SeedsPerGram,
    decimal InitialQuantityGrams,
    decimal CostPerGram,
    string? Notes,
    DateTimeOffset CreatedAt);

public sealed record CreateSeedLotRequest
{
    public Guid CropVarietyId { get; init; }
    public string? LotNumber { get; init; }
    public Guid? SupplierId { get; init; }
    public string? SupplierName { get; init; }
    public decimal QuantityGrams { get; init; }
    public decimal? CostPerGram { get; init; }
    public decimal? GerminationRatePercent { get; init; }
    public decimal? PurityPercent { get; init; }
    public decimal? SeedsPerGram { get; init; }
    public DateOnly? ReceivedDate { get; init; }
    public DateOnly? ExpiresAt { get; init; }
    public string? Notes { get; init; }
    public Guid? FacilityId { get; init; }
}

public sealed record AdjustStockRequest
{
    public Guid? FacilityId { get; init; }
    public Guid? ConsumableItemId { get; init; }
    public Guid? SeedLotId { get; init; }
    public decimal QuantityDelta { get; init; }
    public string? TransactionType { get; init; }
    public string? ReferenceCode { get; init; }
    public string? Reason { get; init; }
    public string? Notes { get; init; }
}

public sealed record InventoryTransactionResponse(
    Guid Id,
    Guid? ConsumableItemId,
    Guid? SeedLotId,
    string TransactionType,
    decimal QuantityDelta,
    decimal UnitCost,
    string? ReferenceCode,
    string? Reason,
    string? Notes,
    DateTimeOffset TransactedAt)
{
    public static InventoryTransactionResponse From(InventoryTransactionRecord t) => new(
        t.Id,
        t.ConsumableItemId,
        t.SeedLotId,
        PgEnum.Label(t.TransactionType),
        t.QuantityDelta,
        t.UnitCost,
        t.ReferenceCode,
        t.Reason,
        t.Notes,
        t.TransactedAt);
}
