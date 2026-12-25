using System.Linq.Expressions;
using System.Security.Claims;
using System.Text.Json;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Inventory and consumables tracking: consumables, seed lots, balances, and ledger adjustments.
/// Directly maps to Supabase tables: consumable_items, seed_lots, inventory_balances, inventory_transactions, and inventory_locations.
/// Stock only moves through the ledger functions (receive_*, record_inventory_*, record_batch_material_consumption).
/// </summary>
public static class InventoryEndpoints
{
    public const string NotTracked = "Not tracked";
    private const int ListCap = 200;
    private const int CatalogListCap = 500;

    public static IEndpointRouteBuilder MapInventoryEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/inventory").RequireAuthorization().RequireActiveMember();

        // -------------------------------------------------------------
        // UNIFIED ITEMS (For frontend shelf / master list)
        // -------------------------------------------------------------
        group.MapGet("/items", async (
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            string? search,
            bool? lowStockOnly,
            CancellationToken cancellationToken) =>
        {
            var scope = await FacilityAccess.GetScopeAsync(permissions, cancellationToken).ConfigureAwait(false);
            var allFacilities = scope.AllFacilities;
            var allowed = scope.FacilityIds;

            var consumablesQuery = db.ConsumableItems.AsNoTracking().Where(c => c.IsActive);
            var seedLotsQuery = db.SeedLots.AsNoTracking().Where(s => s.Status == SeedLotStatus.Active);

            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim().ToLower();
                consumablesQuery = consumablesQuery.Where(c => c.Name.ToLower().Contains(term) || c.Sku.ToLower().Contains(term));
                seedLotsQuery = seedLotsQuery.Where(s => s.LotNumber.ToLower().Contains(term));
            }

            Expression<Func<InventoryBalanceRecord, bool>> visible = b => allFacilities || allowed.Contains(b.FacilityId);
            var lowOnly = lowStockOnly == true;

            var consumables = await consumablesQuery
                .Select(c => new
                {
                    Item = c,
                    Quantity = db.InventoryBalances.Where(visible).Where(b => b.ConsumableItemId == c.Id).Sum(b => b.QuantityOnHand),
                    Value = db.InventoryBalances.Where(visible).Where(b => b.ConsumableItemId == c.Id).Sum(b => b.QuantityOnHand * b.UnitCost),
                })
                .Where(x => !lowOnly || (x.Item.ReorderPoint != null && x.Quantity <= x.Item.ReorderPoint))
                .OrderBy(x => x.Item.Name)
                .Take(CatalogListCap + 1)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            // Seed reorder points are per variety, so a lot's status reflects
            // the variety's total stock across all of its lots.
            var seedLots = await seedLotsQuery
                .Select(s => new
                {
                    Lot = s,
                    Quantity = db.InventoryBalances.Where(visible).Where(b => b.SeedLotId == s.Id).Sum(b => b.QuantityOnHand),
                    Value = db.InventoryBalances.Where(visible).Where(b => b.SeedLotId == s.Id).Sum(b => b.QuantityOnHand * b.UnitCost),
                    VarietyName = db.Crops.Where(c => c.Id == s.CropId).Select(c => c.Name).FirstOrDefault(),
                    ReorderPoint = db.Crops.Where(c => c.Id == s.CropId).Select(c => c.ReorderPointGrams).FirstOrDefault(),
                    VarietyOnHand = db.InventoryBalances.Where(visible)
                        .Where(b => db.SeedLots.Any(lot => lot.Id == b.SeedLotId && lot.CropId == s.CropId))
                        .Sum(b => b.QuantityOnHand),
                })
                .Where(x => !lowOnly || (x.ReorderPoint != null && x.VarietyOnHand <= x.ReorderPoint))
                .OrderBy(x => x.Lot.LotNumber)
                .Take(CatalogListCap + 1)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            consumables = EndpointPaging.Truncate(http, consumables, CatalogListCap);
            seedLots = EndpointPaging.Truncate(http, seedLots, CatalogListCap);

            var items = new List<UnifiedInventoryItemResponse>();

            foreach (var row in consumables)
            {
                var c = row.Item;
                var stock = new StockValue(row.Quantity, row.Value);

                items.Add(new UnifiedInventoryItemResponse(
                    c.Id,
                    c.Sku,
                    c.Name,
                    PgEnum.Label(c.Category),
                    "consumable",
                    c.BaseUnit,
                    stock.Quantity,
                    c.ReorderPoint,
                    stock.UnitCost ?? c.DefaultCostPerUnit,
                    stock.Value,
                    StockStatus(stock.Quantity, c.ReorderPoint),
                    c.IsActive,
                    null,
                    null,
                    null));
            }

            foreach (var row in seedLots)
            {
                var s = row.Lot;
                var stock = new StockValue(row.Quantity, row.Value);
                var reorderPoint = row.ReorderPoint;
                var varietyStock = row.VarietyOnHand;
                var varietyName = row.VarietyName ?? "Unknown Variety";
                items.Add(new UnifiedInventoryItemResponse(
                    s.Id,
                    s.LotNumber,
                    $"{varietyName} (Lot {s.LotNumber})",
                    "seeds",
                    "consumable",
                    "gram",
                    stock.Quantity,
                    reorderPoint,
                    stock.UnitCost ?? s.CostPerGram,
                    stock.Value,
                    stock.Quantity <= 0 ? "Out of Stock" : StockStatus(varietyStock, reorderPoint),
                    s.Status == SeedLotStatus.Active,
                    varietyName,
                    s.LotNumber,
                    s.GerminationRatePercent));
            }

            return Results.Ok(items);
        })
        .WithName("ListUnifiedInventoryItems")
        .RequirePermission("inventory:view");

        // -------------------------------------------------------------
        // CONSUMABLES
        // -------------------------------------------------------------
        group.MapGet("/consumables", async (
            HttpContext http,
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

            var items = await query.OrderBy(c => c.Name).Take(CatalogListCap + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
            items = EndpointPaging.Truncate(http, items, CatalogListCap);
            return Results.Ok(items.Select(ConsumableItemResponse.From).ToList());
        })
        .WithName("ListConsumableItems")
        .RequirePermission("inventory:view");

        group.MapGet("/consumables/{id:guid}", async (
            Guid id,
            [FromServices] MicroFarmDbContext db,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            CancellationToken cancellationToken) =>
        {
            var item = await db.ConsumableItems
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (item is null)
            {
                return EndpointHelpers.NotFound("Consumable item not found.");
            }

            var scope = await FacilityAccess.GetScopeAsync(permissions, cancellationToken).ConfigureAwait(false);
            var allFacilities = scope.AllFacilities;
            var allowed = scope.FacilityIds;

            var transactions = await db.InventoryTransactions
                .AsNoTracking()
                .Where(t => t.ConsumableItemId == id && (allFacilities || allowed.Contains(t.FacilityId)))
                .OrderByDescending(t => t.TransactedAt)
                .Take(20)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var totalOnHand = await db.InventoryBalances
                .AsNoTracking()
                .Where(b => b.ConsumableItemId == id && (allFacilities || allowed.Contains(b.FacilityId)))
                .SumAsync(b => (decimal?)b.QuantityOnHand, cancellationToken)
                .ConfigureAwait(false) ?? 0m;

            return Results.Ok(new ConsumableDetailResponse(
                ConsumableItemResponse.From(item),
                totalOnHand,
                transactions.Select(InventoryTransactionResponse.From).ToList()));
        })
        .WithName("GetConsumableItem")
        .RequirePermission("inventory:view");

        group.MapPost("/consumables", async (
            CreateConsumableRequest request,
            ClaimsPrincipal user,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            [FromServices] ITenantContext tenant,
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

            var sku = EndpointHelpers.ToCode(request.Sku);
            if (!EndpointHelpers.IsValidCode(sku))
            {
                return EndpointHelpers.Invalid(nameof(request.Sku), "SKU must have 2-50 letters, numbers, hyphens or underscores.");
            }

            if (!TryResolveUnit(request.BaseUnit, out var dimension, out var baseUnit))
            {
                return EndpointHelpers.Invalid(nameof(request.BaseUnit), UnitError);
            }

            if (request.DefaultCostPerUnit is < 0)
            {
                return EndpointHelpers.Invalid(nameof(request.DefaultCostPerUnit), "Cost cannot be negative.");
            }

            if (request.ReorderPoint is < 0)
            {
                return EndpointHelpers.Invalid(nameof(request.ReorderPoint), "Reorder point cannot be negative.");
            }

            if (request.OpeningQuantity is < 0)
            {
                return EndpointHelpers.Invalid(nameof(request.OpeningQuantity), "Opening quantity cannot be negative.");
            }

            if (request.OpeningUnitCost is < 0)
            {
                return EndpointHelpers.Invalid(nameof(request.OpeningUnitCost), "Opening unit cost cannot be negative.");
            }

            var hasOpeningStock = request.OpeningQuantity is > 0;
            if (hasOpeningStock && !await permissions.HasAnyPermissionAsync(["inventory:receive"], cancellationToken))
            {
                return Results.Problem(
                    title: "Forbidden",
                    detail: "Recording an opening quantity requires the inventory:receive permission.",
                    statusCode: StatusCodes.Status403Forbidden);
            }

            var orgId = tenant.FarmId.Value;
            var category = PgEnum.ParseOrDefault(request.Category, ConsumableCategory.General);
            var scope = hasOpeningStock
                ? await FacilityAccess.GetScopeAsync(permissions, cancellationToken).ConfigureAwait(false)
                : FacilityAccessScope.Nothing;

            return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (connection, transaction) =>
            {
                var item = new ConsumableItemRecord
                {
                    OrganizationId = orgId,
                    Name = request.Name.Trim(),
                    Sku = sku,
                    Category = category,
                    UomDimension = dimension,
                    BaseUnit = baseUnit,
                    DefaultCostPerUnit = request.DefaultCostPerUnit,
                    ReorderPoint = request.ReorderPoint,
                    ReorderQuantity = request.ReorderQuantity is > 0 ? request.ReorderQuantity : null,
                    Description = EndpointHelpers.TrimOrNull(request.Description),
                    IsActive = true,
                };

                await using (var insert = EndpointHelpers.Sql(connection, transaction, """
                    insert into public.consumable_items
                        (organization_id, name, sku, category, uom_dimension, base_unit,
                         default_cost_per_unit, reorder_point, reorder_quantity, description)
                    values (@org_id, @name, @sku, @category::consumable_category, @dimension::uom_dimension, @base_unit,
                            @cost, @reorder_point, @reorder_quantity, @description)
                    returning id
                    """))
                {
                    insert.Parameters
                        .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                        .AddTyped("name", NpgsqlDbType.Varchar, item.Name)
                        .AddTyped("sku", NpgsqlDbType.Varchar, item.Sku)
                        .AddTyped("category", NpgsqlDbType.Text, PgEnum.Label(category))
                        .AddTyped("dimension", NpgsqlDbType.Text, PgEnum.Label(dimension))
                        .AddTyped("base_unit", NpgsqlDbType.Varchar, baseUnit)
                        .AddTyped("cost", NpgsqlDbType.Numeric, item.DefaultCostPerUnit)
                        .AddTyped("reorder_point", NpgsqlDbType.Numeric, item.ReorderPoint)
                        .AddTyped("reorder_quantity", NpgsqlDbType.Numeric, item.ReorderQuantity)
                        .AddTyped("description", NpgsqlDbType.Text, item.Description);
                    item.Id = (Guid)(await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
                }

                Guid? openingTransactionId = null;
                if (hasOpeningStock)
                {
                    var (facilityId, facilityError) = await InventoryLedger.ResolveFacilityAsync(
                        connection, transaction, orgId, scope, request.FacilityId, cancellationToken).ConfigureAwait(false);
                    if (facilityError is not null) return facilityError;

                    var (locationId, locationError) = await InventoryLedger.ResolveLocationAsync(
                        connection, transaction, orgId, facilityId, request.LocationId, cancellationToken).ConfigureAwait(false);
                    if (locationError is not null) return locationError;

                    await using var receive = EndpointHelpers.Sql(connection, transaction,
                        "select public.receive_consumable_inventory(@org_id, @facility_id, @location_id, @item_id, @quantity, @unit_cost, null, @reference, @notes, null)");
                    receive.Parameters
                        .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                        .AddTyped("facility_id", NpgsqlDbType.Uuid, facilityId)
                        .AddTyped("location_id", NpgsqlDbType.Uuid, locationId)
                        .AddTyped("item_id", NpgsqlDbType.Uuid, item.Id)
                        .AddTyped("quantity", NpgsqlDbType.Numeric, request.OpeningQuantity!.Value)
                        .AddTyped("unit_cost", NpgsqlDbType.Numeric, request.OpeningUnitCost ?? request.DefaultCostPerUnit)
                        .AddTyped("reference", NpgsqlDbType.Varchar, "opening-balance")
                        .AddTyped("notes", NpgsqlDbType.Text, "Opening balance");
                    openingTransactionId = await receive.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as Guid?;
                }

                return Results.Created(
                    $"/api/v1/inventory/consumables/{item.Id}",
                    new CreatedConsumableResponse(ConsumableItemResponse.From(item), request.OpeningQuantity ?? 0m, openingTransactionId));
            }, cancellationToken).ConfigureAwait(false);
        })
        .WithName("CreateConsumableItem")
        .RequirePermission("inventory:adjust")
        .WithIdempotency();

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
                return EndpointHelpers.NotFound("Consumable item not found.");
            }

            if (!string.IsNullOrWhiteSpace(request.Name))
            {
                item.Name = request.Name.Trim();
            }

            if (!string.IsNullOrWhiteSpace(request.Sku))
            {
                var sku = EndpointHelpers.ToCode(request.Sku);
                if (!EndpointHelpers.IsValidCode(sku))
                {
                    return EndpointHelpers.Invalid(nameof(request.Sku), "SKU must have 2-50 letters, numbers, hyphens or underscores.");
                }

                item.Sku = sku;
            }

            if (!string.IsNullOrWhiteSpace(request.Category))
            {
                if (!PgEnum.TryParse<ConsumableCategory>(request.Category, out var category))
                {
                    return EndpointHelpers.Invalid(
                        nameof(request.Category),
                        $"Unknown category. Expected one of: {string.Join(", ", PgEnum.Labels<ConsumableCategory>())}.");
                }

                item.Category = category;
            }

            if (!string.IsNullOrWhiteSpace(request.BaseUnit))
            {
                if (!TryResolveUnit(request.BaseUnit, out var dimension, out var baseUnit))
                {
                    return EndpointHelpers.Invalid(nameof(request.BaseUnit), UnitError);
                }

                if (baseUnit != item.BaseUnit)
                {
                    var hasStock = await db.InventoryBalances
                        .AnyAsync(b => b.ConsumableItemId == item.Id, cancellationToken)
                        .ConfigureAwait(false);
                    if (hasStock)
                    {
                        return Results.Problem(
                            title: "Unit cannot change",
                            detail: "This item already has stock recorded in its current unit. Create a new item for the new unit.",
                            statusCode: StatusCodes.Status409Conflict);
                    }

                    item.UomDimension = dimension;
                    item.BaseUnit = baseUnit;
                }
            }

            if (request.DefaultCostPerUnit.HasValue)
            {
                item.DefaultCostPerUnit = request.DefaultCostPerUnit.Value;
            }

            if (request.ReorderPoint.HasValue)
            {
                item.ReorderPoint = request.ReorderPoint.Value;
            }

            if (request.ReorderQuantity.HasValue)
            {
                item.ReorderQuantity = request.ReorderQuantity.Value > 0 ? request.ReorderQuantity.Value : null;
            }

            if (request.Description is not null)
            {
                item.Description = request.Description.Trim();
            }

            if (request.IsActive.HasValue)
            {
                item.IsActive = request.IsActive.Value;
            }

            item.UpdatedAt = DateTimeOffset.UtcNow;
            item.UpdatedByUserId = OrganizationAuthorization.CallerId(user);

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Ok(ConsumableItemResponse.From(item)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("UpdateConsumableItem")
        .RequirePermission("inventory:adjust");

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
                return EndpointHelpers.NotFound("Consumable item not found.");
            }

            var hasTransactions = await db.InventoryTransactions
                .AnyAsync(t => t.ConsumableItemId == id, cancellationToken)
                .ConfigureAwait(false);

            if (hasTransactions)
            {
                item.IsActive = false;
                item.UpdatedAt = DateTimeOffset.UtcNow;
            }
            else
            {
                var balances = await db.InventoryBalances
                    .Where(b => b.ConsumableItemId == id)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

                if (balances.Count > 0)
                {
                    db.InventoryBalances.RemoveRange(balances);
                }

                db.ConsumableItems.Remove(item);
            }

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.NoContent(),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("DeleteConsumableItem")
        .RequirePermission("inventory:adjust");

        // -------------------------------------------------------------
        // SEED LOTS
        // -------------------------------------------------------------
        group.MapGet("/seed-lots", async (
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            Guid? cropId,
            Guid? supplierId,
            string? status,
            string? search,
            CancellationToken cancellationToken) =>
        {
            var query = db.SeedLots.AsNoTracking();

            if (cropId.HasValue)
            {
                query = query.Where(s => s.CropId == cropId.Value);
            }

            if (supplierId.HasValue)
            {
                query = query.Where(s => s.SupplierId == supplierId.Value);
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

            var lots = await query.OrderByDescending(s => s.CreatedAt).Take(ListCap + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
            lots = EndpointPaging.Truncate(http, lots, ListCap);

            var varietyIds = lots.Select(l => l.CropId).Distinct().ToList();
            var varieties = await db.Crops
                .AsNoTracking()
                .Where(v => varietyIds.Contains(v.Id))
                .Select(v => new { v.Id, v.Name })
                .ToDictionaryAsync(v => v.Id, v => v.Name, cancellationToken)
                .ConfigureAwait(false);

            var scope = await FacilityAccess.GetScopeAsync(permissions, cancellationToken).ConfigureAwait(false);
            var allFacilities = scope.AllFacilities;
            var allowed = scope.FacilityIds;
            var lotIds = lots.Select(l => l.Id).ToList();
            var onHand = await db.InventoryBalances
                .AsNoTracking()
                .Where(b => b.SeedLotId != null && lotIds.Contains(b.SeedLotId.Value) && (allFacilities || allowed.Contains(b.FacilityId)))
                .GroupBy(b => b.SeedLotId!.Value)
                .Select(g => new { LotId = g.Key, OnHand = g.Sum(b => b.QuantityOnHand) })
                .ToDictionaryAsync(x => x.LotId, x => x.OnHand, cancellationToken)
                .ConfigureAwait(false);

            var responses = lots.Select(l => new SeedLotResponse(
                l.Id,
                l.CropId,
                varieties.GetValueOrDefault(l.CropId, "Unknown Variety"),
                l.LotNumber,
                PgEnum.Label(l.Status),
                l.GerminationRatePercent,
                l.PurityPercent,
                l.SeedsPerGram,
                l.InitialQuantityGrams,
                l.CostPerGram,
                l.Notes,
                l.CreatedAt,
                l.SupplierId,
                onHand.GetValueOrDefault(l.Id, 0m),
                l.ReceivedDate,
                l.ExpiresAt)).ToList();

            return Results.Ok(responses);
        })
        .WithName("ListSeedLots")
        .RequireModule(Modules.Farm)
        .RequirePermission("inventory:view");

        group.MapPost("/seed-lots", async (
            CreateSeedLotRequest request,
            ClaimsPrincipal user,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            var errors = ValidateSeedLot(request);
            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            var orgId = tenant.FarmId.Value;
            var scope = await FacilityAccess.GetScopeAsync(permissions, cancellationToken).ConfigureAwait(false);

            return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (connection, transaction) =>
            {
                await using (var variety = EndpointHelpers.Sql(connection, transaction,
                    "select 1 from public.crops where id = @id and organization_id = @org_id and is_active and crop_kind = 'single'"))
                {
                    variety.Parameters.AddTyped("id", NpgsqlDbType.Uuid, request.CropId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                    if (await variety.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
                    {
                        return EndpointHelpers.Invalid(nameof(request.CropId), "Crop not found or inactive.");
                    }
                }

                var (supplierId, supplierError) = await ResolveSupplierAsync(connection, transaction, orgId, request, cancellationToken).ConfigureAwait(false);
                if (supplierError is not null) return supplierError;

                var (facilityId, facilityError) = await InventoryLedger.ResolveFacilityAsync(
                    connection, transaction, orgId, scope, request.FacilityId, cancellationToken).ConfigureAwait(false);
                if (facilityError is not null) return facilityError;

                var (locationId, locationError) = await InventoryLedger.ResolveLocationAsync(
                    connection, transaction, orgId, facilityId, request.LocationId, cancellationToken).ConfigureAwait(false);
                if (locationError is not null) return locationError;

                string json;
                await using (var receive = EndpointHelpers.Sql(connection, transaction, """
                    select public.receive_seed_lot(
                        @org_id, @facility_id, @location_id, @variety_id, @supplier_id, @lot_number,
                        @quantity, @cost_per_gram, null, @received_date, @expires_at, @notes, null)::text
                    """))
                {
                    receive.Parameters
                        .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                        .AddTyped("facility_id", NpgsqlDbType.Uuid, facilityId)
                        .AddTyped("location_id", NpgsqlDbType.Uuid, locationId)
                        .AddTyped("variety_id", NpgsqlDbType.Uuid, request.CropId)
                        .AddTyped("supplier_id", NpgsqlDbType.Uuid, supplierId)
                        .AddTyped("lot_number", NpgsqlDbType.Varchar, request.LotNumber.Trim())
                        .AddTyped("quantity", NpgsqlDbType.Numeric, request.QuantityGrams)
                        .AddTyped("cost_per_gram", NpgsqlDbType.Numeric, request.CostPerGram ?? 0m)
                        .AddTyped("received_date", NpgsqlDbType.Date, request.ReceivedDate)
                        .AddTyped("expires_at", NpgsqlDbType.Date, request.ExpiresAt)
                        .AddTyped("notes", NpgsqlDbType.Text, EndpointHelpers.TrimOrNull(request.Notes));
                    json = (string)(await receive.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
                }

                using var document = JsonDocument.Parse(json);
                var root = document.RootElement;
                var seedLotId = root.GetProperty("seed_lot_id").GetGuid();
                Guid? balanceId = root.TryGetProperty("balance_id", out var balance) ? balance.GetGuid() : null;
                var transactionId = root.GetProperty("transaction_id").GetGuid();

                if (request.GerminationRatePercent.HasValue || request.SeedsPerGram.HasValue)
                {
                    await using var details = EndpointHelpers.Sql(connection, transaction, """
                        update public.seed_lots
                        set germination_rate_percent = coalesce(@germination, germination_rate_percent),
                            seeds_per_gram = coalesce(@seeds_per_gram, seeds_per_gram)
                        where id = @id and organization_id = @org_id
                        """);
                    details.Parameters
                        .AddTyped("germination", NpgsqlDbType.Numeric, request.GerminationRatePercent)
                        .AddTyped("seeds_per_gram", NpgsqlDbType.Numeric, request.SeedsPerGram)
                        .AddTyped("id", NpgsqlDbType.Uuid, seedLotId)
                        .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                    await details.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                return Results.Created($"/api/v1/inventory/seed-lots/{seedLotId}", new CreatedSeedLotResponse(
                    seedLotId,
                    request.CropId,
                    supplierId,
                    request.LotNumber.Trim(),
                    request.QuantityGrams,
                    request.CostPerGram ?? 0m,
                    facilityId,
                    locationId,
                    balanceId,
                    transactionId));
            }, cancellationToken).ConfigureAwait(false);
        })
        .WithName("ReceiveSeedLot")
        .RequireModule(Modules.Farm)
        .RequirePermission("inventory:receive")
        .WithIdempotency();

        // -------------------------------------------------------------
        // ADJUSTMENTS & TRANSACTIONS
        // -------------------------------------------------------------
        group.MapPost("/adjust", async (
            AdjustStockRequest request,
            ClaimsPrincipal user,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            var errors = ValidateAdjustment(request, out var type);
            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            var permission = AdjustmentPermission(type);
            if (!await permissions.HasAnyPermissionAsync(permission, cancellationToken))
            {
                return Results.Problem(
                    title: "Forbidden",
                    detail: $"A {PgEnum.Label(type)} requires one of these permissions: {string.Join(", ", permission)}.",
                    statusCode: StatusCodes.Status403Forbidden);
            }

            var orgId = tenant.FarmId.Value;
            var scope = await FacilityAccess.GetScopeAsync(permissions, cancellationToken).ConfigureAwait(false);

            return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), (connection, transaction) =>
                AdjustAsync(connection, transaction, orgId, scope, request, type, cancellationToken), cancellationToken).ConfigureAwait(false);
        })
        .WithName("AdjustStock")
        .RequirePermission("inventory:adjust", "inventory:receive", "inventory:consume")
        .WithIdempotency();

        group.MapGet("/transactions", async (
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            Guid? consumableItemId,
            Guid? seedLotId,
            Guid? supplierId,
            string? transactionType,
            CancellationToken cancellationToken) =>
        {
            var scope = await FacilityAccess.GetScopeAsync(permissions, cancellationToken).ConfigureAwait(false);
            var allFacilities = scope.AllFacilities;
            var allowed = scope.FacilityIds;
            var query = db.InventoryTransactions.AsNoTracking().Where(t => allFacilities || allowed.Contains(t.FacilityId));

            if (consumableItemId.HasValue)
            {
                query = query.Where(t => t.ConsumableItemId == consumableItemId.Value);
            }

            if (seedLotId.HasValue)
            {
                query = query.Where(t => t.SeedLotId == seedLotId.Value);
            }

            if (supplierId.HasValue)
            {
                query = query.Where(t => t.SupplierId == supplierId.Value);
            }

            if (!string.IsNullOrWhiteSpace(transactionType) && PgEnum.TryParse<InventoryTransactionType>(transactionType, out var txType))
            {
                query = query.Where(t => t.TransactionType == txType);
            }

            var transactions = await query
                .OrderByDescending(t => t.TransactedAt)
                .Take(ListCap + 1)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            transactions = EndpointPaging.Truncate(http, transactions, ListCap);

            return Results.Ok(transactions.Select(InventoryTransactionResponse.From).ToList());
        })
        .WithName("ListInventoryTransactions")
        .RequirePermission("inventory:view");

        return app;
    }

    public static string StockStatus(decimal stock, decimal? reorderPoint) =>
        stock <= 0 ? "Out of Stock"
        : reorderPoint is not { } threshold ? NotTracked
        : stock <= threshold ? "Low Stock"
        : "In Stock";

    /// <summary>
    /// Manual stock movements the adjust endpoint accepts. Transfers and
    /// supplier returns have their own ledger semantics (paired rows, supplier
    /// ids) and are not exposed here; seed receipts go through POST /seed-lots.
    /// </summary>
    public static bool TryResolveAdjustmentType(string? input, out InventoryTransactionType type, out string error)
    {
        error = string.Empty;
        switch (input?.Trim().ToLowerInvariant())
        {
            case null or "" or "cycle_count_adjustment" or "cyclecountadjustment" or "cycle_count" or "count" or "adjustment":
                type = InventoryTransactionType.CycleCountAdjustment;
                return true;
            case "spoilage_waste" or "spoilagewaste" or "spoilage" or "waste":
                type = InventoryTransactionType.SpoilageWaste;
                return true;
            case "batch_consumption" or "batchconsumption" or "consumption":
                type = InventoryTransactionType.BatchConsumption;
                return true;
            case "purchase_receipt" or "purchasereceipt" or "receipt" or "receive":
                type = InventoryTransactionType.PurchaseReceipt;
                return true;
            default:
                type = default;
                error = "Transaction type must be one of: cycle_count_adjustment, spoilage_waste, batch_consumption, purchase_receipt.";
                return false;
        }
    }

    public static string[] AdjustmentPermission(InventoryTransactionType type) => type switch
    {
        InventoryTransactionType.PurchaseReceipt => ["inventory:receive"],
        InventoryTransactionType.BatchConsumption => ["inventory:consume", "production:batch_edit"],
        _ => ["inventory:adjust"],
    };

    public static Dictionary<string, string[]> ValidateAdjustment(AdjustStockRequest request, out InventoryTransactionType type)
    {
        var errors = new Dictionary<string, string[]>();

        if (!TryResolveAdjustmentType(request.TransactionType, out type, out var typeError))
        {
            errors[nameof(request.TransactionType)] = [typeError];
            return errors;
        }

        if (request.BalanceId is null && request.ConsumableItemId.HasValue == request.SeedLotId.HasValue)
        {
            errors["ItemId"] = ["Specify exactly one of consumableItemId or seedLotId, or a balanceId."];
        }

        if (type == InventoryTransactionType.CycleCountAdjustment)
        {
            if (request.CountedQuantity is null && request.QuantityDelta == 0)
            {
                errors[nameof(request.QuantityDelta)] = ["Provide countedQuantity or a non-zero quantityDelta."];
            }

            if (request.CountedQuantity is < 0)
            {
                errors[nameof(request.CountedQuantity)] = ["Counted quantity cannot be negative."];
            }
        }
        else if (request.QuantityDelta == 0)
        {
            errors[nameof(request.QuantityDelta)] = ["Quantity delta cannot be zero."];
        }

        if (type == InventoryTransactionType.PurchaseReceipt)
        {
            if (request.QuantityDelta < 0)
            {
                errors[nameof(request.QuantityDelta)] = ["A receipt must add stock."];
            }

            if (request.SeedLotId.HasValue)
            {
                errors[nameof(request.SeedLotId)] = ["Seed stock is received through POST /api/v1/inventory/seed-lots."];
            }

            if (request.UnitCost is < 0)
            {
                errors[nameof(request.UnitCost)] = ["Unit cost cannot be negative."];
            }
        }

        if (type == InventoryTransactionType.BatchConsumption && request.BatchId is null)
        {
            errors[nameof(request.BatchId)] = ["A batch is required for batch consumption."];
        }

        return errors;
    }

    public static Dictionary<string, string[]> ValidateSeedLot(CreateSeedLotRequest request)
    {
        var errors = new Dictionary<string, string[]>();

        if (request.CropId == Guid.Empty)
        {
            errors[nameof(request.CropId)] = ["Crop is required."];
        }

        if (string.IsNullOrWhiteSpace(request.LotNumber))
        {
            errors[nameof(request.LotNumber)] = ["Lot number is required."];
        }
        else if (request.LotNumber.Trim().Length > 100)
        {
            errors[nameof(request.LotNumber)] = ["Lot number must be 100 characters or fewer."];
        }

        if (request.QuantityGrams <= 0)
        {
            errors[nameof(request.QuantityGrams)] = ["Quantity must be greater than zero grams."];
        }

        if (request.CostPerGram is < 0)
        {
            errors[nameof(request.CostPerGram)] = ["Cost per gram cannot be negative."];
        }

        if (request.SupplierName is { Length: > 150 })
        {
            errors[nameof(request.SupplierName)] = ["Supplier name must be 150 characters or fewer."];
        }

        if (request.GerminationRatePercent is < 0 or > 100)
        {
            errors[nameof(request.GerminationRatePercent)] = ["Germination rate must be between 0 and 100."];
        }

        if (request.SeedsPerGram is <= 0)
        {
            errors[nameof(request.SeedsPerGram)] = ["Seeds per gram must be greater than zero."];
        }

        if (request.ExpiresAt is { } expires && request.ReceivedDate is { } received && expires < received)
        {
            errors[nameof(request.ExpiresAt)] = ["Expiry date cannot be before the received date."];
        }

        return errors;
    }

    private static async Task<(Guid SupplierId, IResult? Error)> ResolveActiveSupplierAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid supplierId,
        CancellationToken cancellationToken)
    {
        await using var check = EndpointHelpers.Sql(connection, transaction,
            "select is_active from public.suppliers where id = @id and organization_id = @org_id");
        check.Parameters.AddTyped("id", NpgsqlDbType.Uuid, supplierId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        return await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) switch
        {
            true => (supplierId, null),
            false => (Guid.Empty, EndpointHelpers.Invalid(nameof(AdjustStockRequest.SupplierId), "Supplier is inactive.")),
            _ => (Guid.Empty, EndpointHelpers.Invalid(nameof(AdjustStockRequest.SupplierId), "Supplier not found.")),
        };
    }

    /// <summary>
    /// seed_lots.supplier_id is required, so a lot names its supplier by id,
    /// by name (matched case-insensitively, created as a seed supplier when
    /// new) or falls back to a shared "Unspecified supplier".
    /// </summary>
    private static async Task<(Guid SupplierId, IResult? Error)> ResolveSupplierAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        CreateSeedLotRequest request,
        CancellationToken cancellationToken)
    {
        if (request.SupplierId is { } supplierId && supplierId != Guid.Empty)
        {
            await using var check = EndpointHelpers.Sql(connection, transaction,
                "select is_active from public.suppliers where id = @id and organization_id = @org_id");
            check.Parameters.AddTyped("id", NpgsqlDbType.Uuid, supplierId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            return await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) switch
            {
                true => (supplierId, null),
                false => (Guid.Empty, EndpointHelpers.Invalid(nameof(request.SupplierId), "Supplier is inactive.")),
                _ => (Guid.Empty, EndpointHelpers.Invalid(nameof(request.SupplierId), "Supplier not found.")),
            };
        }

        var name = EndpointHelpers.TrimOrNull(request.SupplierName) ?? "Unspecified supplier";

        await using (var find = EndpointHelpers.Sql(connection, transaction, """
            select id, is_active from public.suppliers
            where organization_id = @org_id and lower(name) = lower(@name)
            order by is_active desc, created_at
            limit 1
            """))
        {
            find.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId).AddTyped("name", NpgsqlDbType.Varchar, name);
            await using var reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var existingId = reader.GetGuid(0);
                return reader.GetBoolean(1)
                    ? (existingId, null)
                    : (Guid.Empty, EndpointHelpers.Invalid(nameof(request.SupplierName), $"Supplier '{name}' is inactive. Reactivate it or choose another supplier."));
            }
        }

        await using var insert = EndpointHelpers.Sql(connection, transaction, """
            insert into public.suppliers (organization_id, name, category)
            values (@org_id, @name, 'seed_supplier')
            returning id
            """);
        insert.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId).AddTyped("name", NpgsqlDbType.Varchar, name);
        return ((Guid)(await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!, null);
    }

    private sealed record BalanceRow(Guid Id, Guid FacilityId, Guid LocationId, Guid? ConsumableItemId, Guid? SeedLotId, decimal QuantityOnHand);

    private static async Task<IResult> AdjustAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        FacilityAccessScope scope,
        AdjustStockRequest request,
        InventoryTransactionType type,
        CancellationToken cancellationToken)
    {
        BalanceRow? balance = null;
        var consumableId = request.ConsumableItemId;
        var seedLotId = request.SeedLotId;

        if (request.BalanceId is { } balanceId)
        {
            balance = (await ReadBalancesAsync(connection, transaction, orgId, "b.id = @balance_id", p => p.AddTyped("balance_id", NpgsqlDbType.Uuid, balanceId), cancellationToken).ConfigureAwait(false))
                .FirstOrDefault();
            if (balance is null)
            {
                return EndpointHelpers.NotFound("Inventory balance not found.");
            }

            if ((consumableId.HasValue && consumableId != balance.ConsumableItemId) || (seedLotId.HasValue && seedLotId != balance.SeedLotId))
            {
                return EndpointHelpers.Invalid(nameof(request.BalanceId), "The balance holds a different item.");
            }

            if (!scope.Allows(balance.FacilityId))
            {
                return EndpointHelpers.FacilityForbidden();
            }

            consumableId = balance.ConsumableItemId;
            seedLotId = balance.SeedLotId;
        }

        string baseUnit;
        decimal unitCost;
        if (consumableId is { } itemId)
        {
            await using var item = EndpointHelpers.Sql(connection, transaction,
                "select base_unit, default_cost_per_unit from public.consumable_items where id = @id and organization_id = @org_id");
            item.Parameters.AddTyped("id", NpgsqlDbType.Uuid, itemId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await using var reader = await item.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return EndpointHelpers.Invalid(nameof(request.ConsumableItemId), "Consumable item not found.");
            }

            baseUnit = reader.GetString(0);
            unitCost = reader.IsDBNull(1) ? 0m : reader.GetDecimal(1);
        }
        else
        {
            await using var lot = EndpointHelpers.Sql(connection, transaction,
                "select cost_per_gram from public.seed_lots where id = @id and organization_id = @org_id");
            lot.Parameters.AddTyped("id", NpgsqlDbType.Uuid, seedLotId!.Value).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            if (await lot.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not decimal costPerGram)
            {
                return EndpointHelpers.Invalid(nameof(request.SeedLotId), "Seed lot not found.");
            }

            baseUnit = "gram";
            unitCost = costPerGram;
        }

        var magnitude = Math.Abs(request.QuantityDelta);
        Guid? transactionId;

        if (type == InventoryTransactionType.PurchaseReceipt)
        {
            Guid facilityId, locationId;
            if (balance is not null)
            {
                (facilityId, locationId) = (balance.FacilityId, balance.LocationId);
            }
            else
            {
                IResult? error;
                (facilityId, error) = await InventoryLedger.ResolveFacilityAsync(connection, transaction, orgId, scope, request.FacilityId, cancellationToken).ConfigureAwait(false);
                if (error is not null) return error;
                (locationId, error) = await InventoryLedger.ResolveLocationAsync(connection, transaction, orgId, facilityId, request.LocationId, cancellationToken).ConfigureAwait(false);
                if (error is not null) return error;
            }

            Guid? receiptSupplierId = null;
            if (request.SupplierId is { } supplierId && supplierId != Guid.Empty)
            {
                var (resolvedSupplierId, supplierError) = await ResolveActiveSupplierAsync(
                    connection, transaction, orgId, supplierId, cancellationToken).ConfigureAwait(false);
                if (supplierError is not null) return supplierError;
                receiptSupplierId = resolvedSupplierId;
            }

            await using var receive = EndpointHelpers.Sql(connection, transaction,
                "select public.receive_consumable_inventory(@org_id, @facility_id, @location_id, @item_id, @quantity, @unit_cost, @supplier_id, @reference, @notes, null)");
            receive.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("facility_id", NpgsqlDbType.Uuid, facilityId)
                .AddTyped("location_id", NpgsqlDbType.Uuid, locationId)
                .AddTyped("item_id", NpgsqlDbType.Uuid, consumableId!.Value)
                .AddTyped("quantity", NpgsqlDbType.Numeric, magnitude)
                .AddTyped("unit_cost", NpgsqlDbType.Numeric, request.UnitCost)
                .AddTyped("supplier_id", NpgsqlDbType.Uuid, receiptSupplierId)
                .AddTyped("reference", NpgsqlDbType.Varchar, EndpointHelpers.TrimOrNull(request.ReferenceCode))
                .AddTyped("notes", NpgsqlDbType.Text, NotesWithReason(request));
            transactionId = await receive.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as Guid?;

            balance = (await ReadBalancesAsync(connection, transaction, orgId,
                    "b.location_id = @location_id and b.consumable_item_id = @item_id",
                    p => p.AddTyped("location_id", NpgsqlDbType.Uuid, locationId).AddTyped("item_id", NpgsqlDbType.Uuid, consumableId.Value),
                    cancellationToken).ConfigureAwait(false))
                .First();
        }
        else
        {
            if (balance is null)
            {
                var (facilityId, facilityError) = await InventoryLedger.ResolveFacilityAsync(
                    connection, transaction, orgId, scope, request.FacilityId, cancellationToken).ConfigureAwait(false);
                if (facilityError is not null) return facilityError;

                Guid? locationId = null;
                if (request.LocationId is not null)
                {
                    var (resolved, locationError) = await InventoryLedger.ResolveLocationAsync(
                        connection, transaction, orgId, facilityId, request.LocationId, cancellationToken).ConfigureAwait(false);
                    if (locationError is not null) return locationError;
                    locationId = resolved;
                }

                var candidates = await ReadBalancesAsync(connection, transaction, orgId,
                    "b.facility_id = @facility_id and (@location_id::uuid is null or b.location_id = @location_id) and "
                    + (consumableId.HasValue ? "b.consumable_item_id = @item_id" : "b.seed_lot_id = @item_id"),
                    p => p
                        .AddTyped("facility_id", NpgsqlDbType.Uuid, facilityId)
                        .AddTyped("location_id", NpgsqlDbType.Uuid, locationId)
                        .AddTyped("item_id", NpgsqlDbType.Uuid, consumableId ?? seedLotId!.Value),
                    cancellationToken).ConfigureAwait(false);

                if (candidates.Count > 1)
                {
                    return EndpointHelpers.Invalid(
                        nameof(request.LocationId),
                        $"This item is stocked at {candidates.Count} locations in the facility. Specify locationId or balanceId.");
                }

                balance = candidates.FirstOrDefault();
                var addsStock = type == InventoryTransactionType.CycleCountAdjustment
                    && (request.CountedQuantity is > 0 || (request.CountedQuantity is null && request.QuantityDelta > 0));
                if (balance is null && !addsStock)
                {
                    return Results.Problem(
                        title: "No stock recorded",
                        detail: "No stock of this item is recorded at this facility.",
                        statusCode: StatusCodes.Status409Conflict);
                }

                if (balance is null)
                {
                    if (locationId is null)
                    {
                        var (resolved, locationError) = await InventoryLedger.ResolveLocationAsync(
                            connection, transaction, orgId, facilityId, null, cancellationToken).ConfigureAwait(false);
                        if (locationError is not null) return locationError;
                        locationId = resolved;
                    }

                    await using var create = EndpointHelpers.Sql(connection, transaction, """
                        insert into public.inventory_balances
                            (organization_id, facility_id, location_id, consumable_item_id, seed_lot_id, base_unit, unit_cost, currency)
                        values (@org_id, @facility_id, @location_id, @consumable_id, @seed_lot_id, @base_unit, @unit_cost,
                                (select currency from public.organizations where id = @org_id))
                        returning id
                        """);
                    create.Parameters
                        .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                        .AddTyped("facility_id", NpgsqlDbType.Uuid, facilityId)
                        .AddTyped("location_id", NpgsqlDbType.Uuid, locationId.Value)
                        .AddTyped("consumable_id", NpgsqlDbType.Uuid, consumableId)
                        .AddTyped("seed_lot_id", NpgsqlDbType.Uuid, seedLotId)
                        .AddTyped("base_unit", NpgsqlDbType.Varchar, baseUnit)
                        .AddTyped("unit_cost", NpgsqlDbType.Numeric, unitCost);
                    var newId = (Guid)(await create.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
                    balance = new BalanceRow(newId, facilityId, locationId.Value, consumableId, seedLotId, 0m);
                }
            }

            switch (type)
            {
                case InventoryTransactionType.CycleCountAdjustment:
                {
                    await using (var lockBalance = EndpointHelpers.Sql(connection, transaction,
                        "select quantity_on_hand from public.inventory_balances where id = @id and organization_id = @org_id for update"))
                    {
                        lockBalance.Parameters.AddTyped("id", NpgsqlDbType.Uuid, balance.Id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                        if (await lockBalance.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is decimal lockedOnHand)
                        {
                            balance = balance with { QuantityOnHand = lockedOnHand };
                        }
                    }

                    var counted = request.CountedQuantity ?? balance.QuantityOnHand + request.QuantityDelta;
                    if (counted < 0)
                    {
                        return EndpointHelpers.Invalid(
                            nameof(request.QuantityDelta),
                            $"The adjustment would make stock negative ({balance.QuantityOnHand} on hand at this location).");
                    }

                    await using var count = EndpointHelpers.Sql(connection, transaction,
                        "select public.record_inventory_cycle_count(@org_id, @balance_id, @counted, @reason, @notes, null)::text");
                    count.Parameters
                        .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                        .AddTyped("balance_id", NpgsqlDbType.Uuid, balance.Id)
                        .AddTyped("counted", NpgsqlDbType.Numeric, counted)
                        .AddTyped("reason", NpgsqlDbType.Text, EndpointHelpers.TrimOrNull(request.Reason))
                        .AddTyped("notes", NpgsqlDbType.Text, EndpointHelpers.TrimOrNull(request.Notes));
                    var json = (string)(await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
                    using var document = JsonDocument.Parse(json);
                    transactionId = document.RootElement.TryGetProperty("transaction_id", out var tx) && tx.ValueKind == JsonValueKind.String
                        ? tx.GetGuid()
                        : null;
                    break;
                }
                case InventoryTransactionType.SpoilageWaste:
                {
                    await using var waste = EndpointHelpers.Sql(connection, transaction,
                        "select public.record_inventory_waste(@org_id, @balance_id, @quantity, @reason, @notes, null)");
                    waste.Parameters
                        .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                        .AddTyped("balance_id", NpgsqlDbType.Uuid, balance.Id)
                        .AddTyped("quantity", NpgsqlDbType.Numeric, magnitude)
                        .AddTyped("reason", NpgsqlDbType.Text, EndpointHelpers.TrimOrNull(request.Reason) ?? "Spoilage")
                        .AddTyped("notes", NpgsqlDbType.Text, EndpointHelpers.TrimOrNull(request.Notes));
                    transactionId = await waste.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as Guid?;
                    break;
                }
                default:
                {
                    await using var consume = EndpointHelpers.Sql(connection, transaction,
                        "select public.record_batch_material_consumption(@org_id, @batch_id, @balance_id, @quantity, @notes, null)");
                    consume.Parameters
                        .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                        .AddTyped("batch_id", NpgsqlDbType.Uuid, request.BatchId!.Value)
                        .AddTyped("balance_id", NpgsqlDbType.Uuid, balance.Id)
                        .AddTyped("quantity", NpgsqlDbType.Numeric, magnitude)
                        .AddTyped("notes", NpgsqlDbType.Text, NotesWithReason(request));
                    var consumptionId = (Guid)(await consume.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;

                    await using var lookup = EndpointHelpers.Sql(connection, transaction,
                        "select inventory_transaction_id from public.batch_material_consumptions where id = @id and organization_id = @org_id");
                    lookup.Parameters.AddTyped("id", NpgsqlDbType.Uuid, consumptionId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                    transactionId = await lookup.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as Guid?;
                    break;
                }
            }
        }

        if (seedLotId is { } lotId)
        {
            await using var status = EndpointHelpers.Sql(connection, transaction, """
                update public.seed_lots s
                set status = case
                    when coalesce((select sum(b.quantity_on_hand) from public.inventory_balances b
                                   where b.seed_lot_id = s.id and b.organization_id = s.organization_id), 0) > 0
                    then 'active'::seed_lot_status else 'depleted'::seed_lot_status end
                where s.id = @id and s.organization_id = @org_id and s.status in ('active', 'depleted')
                """);
            status.Parameters.AddTyped("id", NpgsqlDbType.Uuid, lotId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await status.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var updated = (await ReadBalancesAsync(connection, transaction, orgId, "b.id = @balance_id",
                p => p.AddTyped("balance_id", NpgsqlDbType.Uuid, balance.Id), cancellationToken).ConfigureAwait(false))
            .First();

        return Results.Ok(new AdjustStockResponse(
            updated.Id,
            updated.FacilityId,
            updated.LocationId,
            updated.QuantityOnHand,
            transactionId,
            PgEnum.Label(type)));
    }

    private static string? NotesWithReason(AdjustStockRequest request)
    {
        var reason = EndpointHelpers.TrimOrNull(request.Reason);
        var notes = EndpointHelpers.TrimOrNull(request.Notes);
        return reason is null ? notes : notes is null ? reason : $"{reason}: {notes}";
    }

    private static async Task<List<BalanceRow>> ReadBalancesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        string filter,
        Action<NpgsqlParameterCollection> bind,
        CancellationToken cancellationToken)
    {
        await using var command = EndpointHelpers.Sql(connection, transaction, $"""
            select b.id, b.facility_id, b.location_id, b.consumable_item_id, b.seed_lot_id, b.quantity_on_hand
            from public.inventory_balances b
            where b.organization_id = @org_id and {filter}
            order by b.created_at
            """);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        bind(command.Parameters);

        var rows = new List<BalanceRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new BalanceRow(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetGuid(2),
                reader.IsDBNull(3) ? null : reader.GetGuid(3),
                reader.IsDBNull(4) ? null : reader.GetGuid(4),
                reader.GetDecimal(5)));
        }

        return rows;
    }

    private const string UnitError = "Base unit must be a count (each), mass (gram) or volume (milliliter) unit.";

    /// <summary>
    /// Consumables store one canonical unit per dimension
    /// (chk_consumables_canonical_uom): each, gram or milliliter.
    /// </summary>
    private static bool TryResolveUnit(string? input, out UomDimension dimension, out string baseUnit)
    {
        switch (input?.Trim().ToLowerInvariant())
        {
            case null or "" or "each" or "ea" or "unit" or "units" or "pc" or "pcs" or "piece" or "pieces" or "count":
                (dimension, baseUnit) = (UomDimension.Count, "each");
                return true;
            case "g" or "gram" or "grams":
                (dimension, baseUnit) = (UomDimension.Mass, "gram");
                return true;
            case "ml" or "milliliter" or "milliliters" or "millilitre" or "millilitres":
                (dimension, baseUnit) = (UomDimension.Volume, "milliliter");
                return true;
            default:
                (dimension, baseUnit) = (UomDimension.Count, "each");
                return false;
        }
    }

    /// <summary>On-hand quantity and value of a set of balances, valued at each balance's own unit cost.</summary>
    private sealed record StockValue(decimal Quantity, decimal Value)
    {
        public decimal? UnitCost => Quantity > 0 ? Math.Round(Value / Quantity, 6) : null;
    }
}

public sealed record UnifiedInventoryItemResponse(
    Guid Id,
    string Sku,
    string Name,
    string Category,
    string Classification,
    string BaseUom,
    decimal CurrentStockBase,
    decimal? ReorderPointBase,
    decimal? UnitCostBase,
    decimal TotalValue,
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
    decimal? DefaultCostPerUnit,
    decimal? ReorderPoint,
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

public sealed record CreatedConsumableResponse(
    ConsumableItemResponse Item,
    decimal OpeningQuantity,
    Guid? OpeningTransactionId)
{
    public Guid Id => Item.Id;
    public string BaseUnit => Item.BaseUnit;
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
    public decimal? OpeningUnitCost { get; init; }
    public Guid? FacilityId { get; init; }
    public Guid? LocationId { get; init; }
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
    Guid CropId,
    string VarietyName,
    string LotNumber,
    string Status,
    decimal? GerminationRatePercent,
    decimal? PurityPercent,
    decimal? SeedsPerGram,
    decimal InitialQuantityGrams,
    decimal CostPerGram,
    string? Notes,
    DateTimeOffset CreatedAt,
    Guid SupplierId,
    decimal QuantityOnHandGrams,
    DateOnly ReceivedDate,
    DateOnly? ExpiresAt);

public sealed record CreateSeedLotRequest
{
    public Guid CropId { get; init; }
    public Guid? SupplierId { get; init; }
    public string? SupplierName { get; init; }
    public string LotNumber { get; init; } = string.Empty;
    public decimal QuantityGrams { get; init; }
    public decimal? CostPerGram { get; init; }
    public DateOnly? ReceivedDate { get; init; }
    public DateOnly? ExpiresAt { get; init; }
    public decimal? GerminationRatePercent { get; init; }
    public decimal? SeedsPerGram { get; init; }
    public Guid? FacilityId { get; init; }
    public Guid? LocationId { get; init; }
    public string? Notes { get; init; }
}

public sealed record CreatedSeedLotResponse(
    Guid Id,
    Guid CropId,
    Guid SupplierId,
    string LotNumber,
    decimal QuantityGrams,
    decimal CostPerGram,
    Guid FacilityId,
    Guid LocationId,
    Guid? BalanceId,
    Guid TransactionId);

public sealed record AdjustStockRequest
{
    public Guid? ConsumableItemId { get; init; }
    public Guid? SeedLotId { get; init; }
    public Guid? BalanceId { get; init; }
    public Guid? FacilityId { get; init; }
    public Guid? LocationId { get; init; }
    public Guid? BatchId { get; init; }
    /// <summary>Optional for purchase_receipt. Must be an active supplier on this farm.</summary>
    public Guid? SupplierId { get; init; }
    public decimal QuantityDelta { get; init; }
    public decimal? CountedQuantity { get; init; }
    public decimal? UnitCost { get; init; }
    public string? TransactionType { get; init; }
    public string? ReferenceCode { get; init; }
    public string? Reason { get; init; }
    public string? Notes { get; init; }
}

public sealed record AdjustStockResponse(
    Guid BalanceId,
    Guid FacilityId,
    Guid LocationId,
    decimal QuantityOnHand,
    Guid? TransactionId,
    string TransactionType);

public sealed record InventoryTransactionResponse(
    Guid Id,
    Guid? ConsumableItemId,
    Guid? SeedLotId,
    Guid? SupplierId,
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
        t.SupplierId,
        PgEnum.Label(t.TransactionType),
        t.QuantityDelta,
        t.UnitCost,
        t.ReferenceCode,
        t.Reason,
        t.Notes,
        t.TransactedAt);
}
