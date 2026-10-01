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

public static class PackagedStockEndpoints
{
    private const int MaxListRows = 250;

    private static readonly string[] ViewPermissions = ["inventory:view", "orders:view", "orders:fulfill", "production:batch_view"];

    public static IEndpointRouteBuilder MapPackagedStockEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/packaged-stock").RequireAuthorization().RequireActiveMember();

        // 1. List packaged stock items with joined product metadata
        group.MapGet("/", async (
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            string? search,
            string? status,
            Guid? productId,
            Guid? facilityId,
            int? expiringWithinDays,
            CancellationToken cancellationToken) =>
        {
            var scope = await FacilityAccess.GetScopeAsync(permissions, cancellationToken).ConfigureAwait(false);
            var allFacilities = scope.AllFacilities;
            var allowed = scope.FacilityIds;
            var query = db.PackagedStock.AsNoTracking().Where(p => allFacilities || allowed.Contains(p.FacilityId));

            if (productId.HasValue && productId.Value != Guid.Empty)
            {
                query = query.Where(p => p.ProductId == productId.Value);
            }

            if (facilityId.HasValue && facilityId.Value != Guid.Empty)
            {
                query = query.Where(p => p.FacilityId == facilityId.Value);
            }

            if (!string.IsNullOrWhiteSpace(status) && PgEnum.TryParse<PackagedStockStatus>(status, out var parsedStatus))
            {
                query = query.Where(p => p.Status == parsedStatus);
            }

            var today = await FarmCalendar.TodayAsync(db, facilityId, cancellationToken).ConfigureAwait(false);

            if (expiringWithinDays.HasValue && expiringWithinDays.Value > 0)
            {
                var threshold = today.AddDays(expiringWithinDays.Value);
                query = query.Where(p => p.BestByDate <= threshold && p.UnitsOnHand > 0);
            }

            if (EndpointHelpers.ContainsPattern(search) is { } pattern)
            {
                query = query.Where(p =>
                    EF.Functions.ILike(p.PackageLotNumber, pattern)
                    || db.Products.Any(product => product.Id == p.ProductId
                        && (EF.Functions.ILike(product.Name, pattern)
                            || EF.Functions.ILike(product.Sku, pattern)
                            || db.CropVarieties.Any(v => v.Id == product.CropVarietyId
                                && db.Crops.Any(c => c.Id == v.CropId && EF.Functions.ILike(c.Name, pattern))))));
            }

            var items = await query
                .OrderBy(p => p.BestByDate)
                .ThenByDescending(p => p.CreatedAt)
                .Take(MaxListRows + 1)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            items = EndpointPaging.Truncate(http, items, MaxListRows);

            if (items.Count == 0)
            {
                return Results.Ok(Array.Empty<PackagedStockResponse>());
            }

            var productIds = items.Select(i => i.ProductId).Distinct().ToList();
            var harvestLogIds = items.Where(i => i.PrimaryHarvestLogId.HasValue).Select(i => i.PrimaryHarvestLogId!.Value).Distinct().ToList();

            var products = await db.Products
                .AsNoTracking()
                .Where(p => productIds.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, cancellationToken)
                .ConfigureAwait(false);

            var harvestLogs = await db.HarvestLogs
                .AsNoTracking()
                .Where(h => harvestLogIds.Contains(h.Id))
                .ToDictionaryAsync(h => h.Id, cancellationToken)
                .ConfigureAwait(false);

            var varietyIds = products.Values.Where(p => p.CropVarietyId.HasValue).Select(p => p.CropVarietyId!.Value).Distinct().ToList();
            var varieties = await db.CropVarieties
                .AsNoTracking()
                .Where(v => varietyIds.Contains(v.Id))
                .ToDictionaryAsync(v => v.Id, cancellationToken)
                .ConfigureAwait(false);

            var cropIds = varieties.Values.Select(v => v.CropId).Distinct().ToList();
            var crops = await db.Crops
                .AsNoTracking()
                .Where(c => cropIds.Contains(c.Id))
                .ToDictionaryAsync(c => c.Id, cancellationToken)
                .ConfigureAwait(false);

            var result = items.Select(item =>
            {
                products.TryGetValue(item.ProductId, out var product);
                harvestLogs.TryGetValue(item.PrimaryHarvestLogId ?? Guid.Empty, out var harvest);

                CropVarietyRecord? variety = null;
                CropRecord? crop = null;

                if (product?.CropVarietyId.HasValue == true)
                {
                    varieties.TryGetValue(product.CropVarietyId.Value, out variety);
                    if (variety is not null)
                    {
                        crops.TryGetValue(variety.CropId, out crop);
                    }
                }

                var daysUntilExpiry = item.BestByDate.DayNumber - today.DayNumber;
                var isExpired = daysUntilExpiry < 0;

                return new PackagedStockResponse(
                    item.Id,
                    item.FacilityId,
                    item.ProductId,
                    product?.Name ?? "Unknown Product",
                    product?.Sku ?? string.Empty,
                    crop?.Name,
                    variety?.Name,
                    item.LocationId,
                    item.PackageLotNumber,
                    item.PrimaryHarvestLogId,
                    harvest?.HarvestLotNumber,
                    PgEnum.Label(item.Status),
                    item.UnitsPackaged,
                    item.UnitsOnHand,
                    item.UnitsReserved,
                    item.UnitsAvailable ?? (item.UnitsOnHand - item.UnitsReserved),
                    item.ActualNetWeightGrams ?? product?.TargetNetWeightGrams,
                    item.UnitCost,
                    item.PackDate,
                    item.BestByDate,
                    daysUntilExpiry,
                    isExpired,
                    item.Notes,
                    item.CreatedAt,
                    item.UpdatedAt);
            });

            return Results.Ok(result.ToList());
        })
        .WithName("ListPackagedStock")
        .RequirePermission(ViewPermissions);

        // 2. Aggregated SKUs inventory view
        group.MapGet("/skus", async (
            [FromServices] MicroFarmDbContext db,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            CancellationToken cancellationToken) =>
        {
            var scope = await FacilityAccess.GetScopeAsync(permissions, cancellationToken).ConfigureAwait(false);
            var allFacilities = scope.AllFacilities;
            var allowed = scope.FacilityIds;

            var products = await db.Products
                .AsNoTracking()
                .Where(p => p.IsActive)
                .OrderBy(p => p.Name)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var stocks = await db.PackagedStock
                .AsNoTracking()
                .Where(s => allFacilities || allowed.Contains(s.FacilityId))
                .Where(s => s.Status == PackagedStockStatus.Available || s.Status == PackagedStockStatus.Allocated)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var today = await FarmCalendar.TodayAsync(db, null, cancellationToken).ConfigureAwait(false);
            var stockByProduct = stocks
                .GroupBy(s => s.ProductId)
                .ToDictionary(g => g.Key, g => SkuCounts.From(g, today));

            var varietyIds = products.Where(p => p.CropVarietyId.HasValue).Select(p => p.CropVarietyId!.Value).Distinct().ToList();
            var varieties = await db.CropVarieties
                .AsNoTracking()
                .Where(v => varietyIds.Contains(v.Id))
                .ToDictionaryAsync(v => v.Id, cancellationToken)
                .ConfigureAwait(false);

            var cropIds = varieties.Values.Select(v => v.CropId).Distinct().ToList();
            var crops = await db.Crops
                .AsNoTracking()
                .Where(c => cropIds.Contains(c.Id))
                .ToDictionaryAsync(c => c.Id, cancellationToken)
                .ConfigureAwait(false);

            var response = products.Select(p =>
            {
                var counts = stockByProduct.GetValueOrDefault(p.Id, SkuCounts.Empty);

                CropVarietyRecord? variety = null;
                CropRecord? crop = null;
                if (p.CropVarietyId.HasValue && varieties.TryGetValue(p.CropVarietyId.Value, out variety))
                {
                    crops.TryGetValue(variety.CropId, out crop);
                }

                return new FinishedGoodSkuResponse(
                    p.Id,
                    p.Sku,
                    p.Name,
                    crop?.Name,
                    variety?.Name,
                    p.UnitPrice,
                    p.Currency.Trim(),
                    p.TargetNetWeightGrams,
                    p.ExpectedShelfLifeDays,
                    counts.OnHand,
                    counts.Reserved,
                    counts.Available,
                    SkuStatus(counts.Available, lowStockThreshold: null),
                    counts.Expired,
                    null);
            });

            return Results.Ok(response);
        })
        .WithName("ListPackagedStockSkus")
        .RequirePermission(ViewPermissions);

        // 3. Record a packaging run: harvested grams become packaged units.
        group.MapPost("/", async (
            CreatePackagedStockRequest request,
            ClaimsPrincipal user,
            [FromServices] MicroFarmDbContext db,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            [FromServices] ITenantContext tenant,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            var today = await FarmCalendar.TodayAsync(db, request.FacilityId, cancellationToken).ConfigureAwait(false);
            var errors = ValidatePackagingRun(request, today);
            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            var scope = await FacilityAccess.GetScopeAsync(permissions, cancellationToken).ConfigureAwait(false);
            if (!scope.Allows(request.FacilityId))
            {
                return EndpointHelpers.FacilityForbidden();
            }

            var orgId = tenant.FarmId.Value;
            var lotNumber = string.IsNullOrWhiteSpace(request.PackageLotNumber)
                ? $"PKG-{today:yyyyMMdd}-{Random.Shared.Next(1000, 9999)}"
                : request.PackageLotNumber.Trim().ToUpperInvariant();

            PackagingRunResponse? created = null;
            var result = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (connection, transaction) =>
            {
                decimal? targetNetWeight;
                Guid? productVarietyId;
                await using (var product = EndpointHelpers.Sql(connection, transaction,
                    "select target_net_weight_grams, crop_variety_id from public.products where id = @id and organization_id = @org_id"))
                {
                    product.Parameters.AddTyped("id", NpgsqlDbType.Uuid, request.ProductId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                    await using var reader = await product.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        return EndpointHelpers.Invalid(nameof(request.ProductId), "Product not found.");
                    }

                    targetNetWeight = reader.IsDBNull(0) ? null : reader.GetDecimal(0);
                    productVarietyId = reader.IsDBNull(1) ? null : reader.GetGuid(1);
                }

                var allocations = request.HarvestAllocations is { Count: > 0 }
                    ? request.HarvestAllocations
                    : null;
                if (allocations is null)
                {
                    var gramsPerUnit = request.ActualNetWeightGrams ?? targetNetWeight;
                    if (gramsPerUnit is not > 0)
                    {
                        return EndpointHelpers.Invalid(
                            nameof(request.HarvestAllocations),
                            "The product has no target net weight, so give harvestAllocations with the grams used from each harvest.");
                    }

                    allocations = [new PackagingHarvestAllocation(request.PrimaryHarvestLogId!.Value, gramsPerUnit.Value * request.UnitsPackaged)];
                }

                if (productVarietyId is { } varietyId)
                {
                    await using var mismatch = EndpointHelpers.Sql(connection, transaction, """
                        select exists (
                            select 1 from public.harvest_logs h
                            join public.batches b on b.id = h.batch_id and b.organization_id = h.organization_id
                            where h.organization_id = @org_id and h.id = any(@ids) and b.crop_variety_id is distinct from @variety_id)
                        """);
                    mismatch.Parameters
                        .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                        .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, allocations.Select(a => a.HarvestLogId).ToArray())
                        .AddTyped("variety_id", NpgsqlDbType.Uuid, varietyId);
                    if ((bool)(await mismatch.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!)
                    {
                        return EndpointHelpers.Invalid(nameof(request.HarvestAllocations), "Every harvest packed must be of the product's variety.");
                    }
                }

                if (request.PackagingBalanceId is { } balanceId)
                {
                    await using var balance = EndpointHelpers.Sql(connection, transaction,
                        "select facility_id from public.inventory_balances where id = @id and organization_id = @org_id");
                    balance.Parameters.AddTyped("id", NpgsqlDbType.Uuid, balanceId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                    if (await balance.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not Guid balanceFacilityId
                        || balanceFacilityId != request.FacilityId)
                    {
                        return EndpointHelpers.Invalid(nameof(request.PackagingBalanceId), "The packaging stock must be at the facility being packed.");
                    }
                }

                var payload = JsonSerializer.Serialize(allocations.Select(a => new Dictionary<string, object>
                {
                    ["harvest_log_id"] = a.HarvestLogId,
                    ["grams_used"] = a.Grams,
                }));

                Guid stockId;
                await using (var run = EndpointHelpers.Sql(connection, transaction, """
                    select public.execute_packaging_run(
                        @org_id, @facility_id, @product_id, @location_id, @lot_number, @units, @allocations,
                        @best_by, @net_weight, @packaging_balance_id, @packaging_quantity, @unit_cost, @notes)
                    """))
                {
                    run.Parameters
                        .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                        .AddTyped("facility_id", NpgsqlDbType.Uuid, request.FacilityId)
                        .AddTyped("product_id", NpgsqlDbType.Uuid, request.ProductId)
                        .AddTyped("location_id", NpgsqlDbType.Uuid, request.LocationId)
                        .AddTyped("lot_number", NpgsqlDbType.Varchar, lotNumber)
                        .AddTyped("units", NpgsqlDbType.Integer, request.UnitsPackaged)
                        .AddTyped("allocations", NpgsqlDbType.Jsonb, payload)
                        .AddTyped("best_by", NpgsqlDbType.Date, request.BestByDate)
                        .AddTyped("net_weight", NpgsqlDbType.Numeric, request.ActualNetWeightGrams ?? targetNetWeight)
                        .AddTyped("packaging_balance_id", NpgsqlDbType.Uuid, request.PackagingBalanceId)
                        .AddTyped("packaging_quantity", NpgsqlDbType.Numeric, request.PackagingQuantity)
                        .AddTyped("unit_cost", NpgsqlDbType.Numeric, request.UnitCost ?? 0m)
                        .AddTyped("notes", NpgsqlDbType.Text, EndpointHelpers.TrimOrNull(request.Notes));
                    stockId = (Guid)(await run.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
                }

                await using (var read = EndpointHelpers.Sql(connection, transaction,
                    "select package_lot_number, units_packaged, units_on_hand, pack_date, best_by_date, primary_harvest_log_id from public.packaged_stock where id = @id"))
                {
                    read.Parameters.AddTyped("id", NpgsqlDbType.Uuid, stockId);
                    await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                    created = new PackagingRunResponse(
                        stockId,
                        reader.GetString(0),
                        reader.GetInt32(1),
                        reader.GetInt32(2),
                        reader.GetFieldValue<DateOnly>(3),
                        reader.GetFieldValue<DateOnly>(4),
                        reader.IsDBNull(5) ? null : reader.GetGuid(5),
                        allocations);
                }

                return Results.Created($"/api/v1/packaged-stock/{stockId}", created);
            }, cancellationToken).ConfigureAwait(false);

            if (created is not null && EndpointHelpers.IsSuccess(result))
            {
                realtime.Publish(orgId, "stock.packaged", new
                {
                    stockId = created.Id,
                    facilityId = request.FacilityId,
                    lotNumber = created.PackageLotNumber,
                    productId = request.ProductId,
                    units = created.UnitsPackaged,
                });
            }

            return result;
        })
        .WithName("CreatePackagedStock")
        .RequirePermission("production:batch_edit", "inventory:adjust")
        .WithIdempotency();

        // 4. Adjust stock / write-off / recount / change status
        group.MapPatch("/{id:guid}/adjust", async (
            Guid id,
            AdjustPackagedStockRequest request,
            ClaimsPrincipal user,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            [FromServices] ITenantContext tenant,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            PackagedStockStatus? newStatus = null;
            if (!string.IsNullOrWhiteSpace(request.Status))
            {
                if (!PgEnum.TryParse<PackagedStockStatus>(request.Status, out var parsed))
                {
                    return EndpointHelpers.Invalid(
                        nameof(request.Status),
                        $"Unknown status. Expected one of: {string.Join(", ", PgEnum.Labels<PackagedStockStatus>())}.");
                }
                newStatus = parsed;
            }

            if (request.NewUnitsOnHand is < 0)
            {
                return EndpointHelpers.Invalid(nameof(request.NewUnitsOnHand), "Units on hand cannot be negative.");
            }

            var orgId = tenant.FarmId.Value;
            var userId = OrganizationAuthorization.CallerId(user);
            var scope = await FacilityAccess.GetScopeAsync(permissions, cancellationToken).ConfigureAwait(false);

            (string LotNumber, int UnitsOnHand, string Status)? stock = null;
            Guid? stockFacilityId = null;
            var result = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (connection, transaction) =>
            {
                var current = await LockStockAsync(connection, transaction, orgId, id, cancellationToken).ConfigureAwait(false);
                if (current is null)
                {
                    return EndpointHelpers.NotFound("Packaged stock lot not found.");
                }

                if (!scope.Allows(current.Value.FacilityId))
                {
                    return EndpointHelpers.FacilityForbidden();
                }

                stockFacilityId = current.Value.FacilityId;

                var delta = request.UnitsDelta ?? (request.NewUnitsOnHand - current.Value.UnitsOnHand) ?? 0;
                if (delta != 0)
                {
                    await InsertStockTransactionAsync(
                        connection, transaction, orgId, id, current.Value.FacilityId,
                        delta < 0 && request.UnitsDelta.HasValue ? "spoilage_waste" : "cycle_count_adjustment",
                        delta, salesOrderId: null, request.Reason, request.Notes, userId, cancellationToken).ConfigureAwait(false);
                }

                await using (var update = EndpointHelpers.Sql(connection, transaction,
                    """
                    update public.packaged_stock
                    set status = case when @status::packaged_stock_status is not null and units_on_hand > 0
                                      then @status::packaged_stock_status else status end,
                        notes = case when @notes is null then notes
                                     when coalesce(notes, '') = '' then @notes
                                     else notes || ' | ' || @notes end,
                        updated_by_user_id = coalesce(@user_id, updated_by_user_id),
                        updated_at = now()
                    where id = @id and organization_id = @org_id
                    """))
                {
                    update.Parameters
                        .AddTyped("status", NpgsqlDbType.Text, newStatus is { } s ? PgEnum.Label(s) : null)
                        .AddTyped("notes", NpgsqlDbType.Text, EndpointHelpers.TrimOrNull(request.Notes))
                        .AddTyped("user_id", NpgsqlDbType.Uuid, userId)
                        .AddTyped("id", NpgsqlDbType.Uuid, id)
                        .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                    await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                var read = await ReadStockAsync(connection, transaction, orgId, id, cancellationToken).ConfigureAwait(false);
                stock = read;
                return Results.Ok(new
                {
                    id,
                    packageLotNumber = read.LotNumber,
                    unitsOnHand = read.UnitsOnHand,
                    status = read.Status,
                });
            }, cancellationToken).ConfigureAwait(false);

            if (stock is { } done && EndpointHelpers.IsSuccess(result))
            {
                realtime.Publish(orgId, "stock.adjusted", new
                {
                    stockId = id,
                    facilityId = stockFacilityId,
                    lotNumber = done.LotNumber,
                    unitsOnHand = done.UnitsOnHand,
                    status = done.Status,
                });
            }

            return result;
        })
        .WithName("AdjustPackagedStock")
        .RequirePermission("inventory:adjust")
        .WithIdempotency();

        // 5. Dispatch / Fulfill stock
        group.MapPost("/{id:guid}/dispatch", async (
            Guid id,
            DispatchPackagedStockRequest request,
            ClaimsPrincipal user,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            [FromServices] ITenantContext tenant,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            if (request.UnitsDispatched <= 0)
            {
                return EndpointHelpers.Invalid(nameof(request.UnitsDispatched), "Units dispatched must be greater than zero.");
            }

            var orgId = tenant.FarmId.Value;
            var userId = OrganizationAuthorization.CallerId(user);
            var scope = await FacilityAccess.GetScopeAsync(permissions, cancellationToken).ConfigureAwait(false);

            (string LotNumber, int UnitsOnHand, string Status)? stock = null;
            Guid? stockFacilityId = null;
            var result = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (connection, transaction) =>
            {
                // Lock the order before the lot, matching fulfill_sales_order's lock order.
                Guid? orderFacilityId = null;
                if (request.SalesOrderId is { } salesOrderId)
                {
                    var order = await LockOrderAsync(connection, transaction, orgId, salesOrderId, cancellationToken).ConfigureAwait(false);
                    if (order is null)
                    {
                        return EndpointHelpers.Invalid(nameof(request.SalesOrderId), "Sales order not found.");
                    }

                    if (order.Value.Status is "draft" or "delivered" or "cancelled")
                    {
                        return Results.Problem(
                            title: "Order cannot receive stock",
                            detail: $"Stock cannot be dispatched against an order in '{order.Value.Status}' status.",
                            statusCode: StatusCodes.Status409Conflict);
                    }

                    orderFacilityId = order.Value.FacilityId;
                }

                var current = await LockStockAsync(connection, transaction, orgId, id, cancellationToken).ConfigureAwait(false);
                if (current is null)
                {
                    return EndpointHelpers.NotFound("Packaged stock lot not found.");
                }

                if (!scope.Allows(current.Value.FacilityId))
                {
                    return EndpointHelpers.FacilityForbidden();
                }

                stockFacilityId = current.Value.FacilityId;

                if (current.Value.Status is not ("available" or "allocated"))
                {
                    return Results.Problem(
                        title: "Lot cannot be dispatched",
                        detail: $"A lot in '{current.Value.Status}' status cannot be dispatched.",
                        statusCode: StatusCodes.Status409Conflict);
                }

                if (orderFacilityId.HasValue && orderFacilityId != current.Value.FacilityId)
                {
                    return EndpointHelpers.Invalid(nameof(request.SalesOrderId), "The order ships from a different facility than this lot.");
                }

                // Only unreserved units can be dispatched here; reserved units
                // leave through fulfill_sales_order so allocations stay consistent.
                var available = current.Value.UnitsOnHand - current.Value.UnitsReserved;
                if (available < request.UnitsDispatched)
                {
                    return EndpointHelpers.Invalid(
                        nameof(request.UnitsDispatched),
                        $"Insufficient unreserved stock ({available} available, {current.Value.UnitsReserved} reserved for orders).");
                }

                if (request.SalesOrderId is { } orderId)
                {
                    var (ordered, shipped) = await LoadOrderedAndShippedAsync(connection, transaction, orgId, orderId, id, cancellationToken).ConfigureAwait(false);
                    if (ordered == 0)
                    {
                        return EndpointHelpers.Invalid(nameof(request.SalesOrderId), "This order has no line for this lot's product.");
                    }

                    if (request.UnitsDispatched > ordered - shipped)
                    {
                        return EndpointHelpers.Invalid(
                            nameof(request.UnitsDispatched),
                            $"The order needs {Math.Max(0, ordered - shipped)} more units of this product ({ordered} ordered, {shipped} already sent).");
                    }
                }

                await InsertStockTransactionAsync(
                    connection, transaction, orgId, id, current.Value.FacilityId, "order_fulfillment",
                    -request.UnitsDispatched, request.SalesOrderId, request.Reason, request.Notes, userId, cancellationToken).ConfigureAwait(false);

                var read = await ReadStockAsync(connection, transaction, orgId, id, cancellationToken).ConfigureAwait(false);
                stock = read;
                return Results.Ok(new
                {
                    id,
                    packageLotNumber = read.LotNumber,
                    unitsDispatched = request.UnitsDispatched,
                    unitsOnHand = read.UnitsOnHand,
                    status = read.Status,
                });
            }, cancellationToken).ConfigureAwait(false);

            if (stock is { } done && EndpointHelpers.IsSuccess(result))
            {
                realtime.Publish(orgId, "stock.dispatched", new
                {
                    stockId = id,
                    facilityId = stockFacilityId,
                    lotNumber = done.LotNumber,
                    dispatchedUnits = request.UnitsDispatched,
                    unitsOnHand = done.UnitsOnHand,
                });
            }

            return result;
        })
        .WithName("DispatchPackagedStock")
        .RequirePermission("orders:fulfill")
        .WithIdempotency();

        return app;
    }

    /// <summary>products has no reorder column, so without a threshold a SKU is only in or out of stock.</summary>
    public static string SkuStatus(int available, int? lowStockThreshold) =>
        available <= 0 ? "Out of Stock"
        : lowStockThreshold is { } threshold && available <= threshold ? "Low Stock"
        : "In Stock";

    public static Dictionary<string, string[]> ValidatePackagingRun(CreatePackagedStockRequest request, DateOnly today)
    {
        var errors = new Dictionary<string, string[]>();

        if (request.ProductId == Guid.Empty)
        {
            errors[nameof(request.ProductId)] = ["Product is required."];
        }

        if (request.FacilityId == Guid.Empty)
        {
            errors[nameof(request.FacilityId)] = ["Facility is required."];
        }

        if (request.UnitsPackaged <= 0)
        {
            errors[nameof(request.UnitsPackaged)] = ["Units packaged must be greater than zero."];
        }

        if (request.HarvestAllocations is { Count: > 0 } allocations)
        {
            if (allocations.Any(a => a.HarvestLogId == Guid.Empty || a.Grams <= 0))
            {
                errors[nameof(request.HarvestAllocations)] = ["Each harvest allocation needs a harvestLogId and grams greater than zero."];
            }
            else if (allocations.Select(a => a.HarvestLogId).Distinct().Count() != allocations.Count)
            {
                errors[nameof(request.HarvestAllocations)] = ["Each harvest can appear only once in a packaging run."];
            }
        }
        else if (request.PrimaryHarvestLogId is not { } primary || primary == Guid.Empty)
        {
            errors[nameof(request.HarvestAllocations)] = ["Give harvestAllocations (harvestLogId and grams) for the harvests being packed."];
        }

        if (request.PackDate is { } packDate && packDate != today)
        {
            errors[nameof(request.PackDate)] = ["Packaging runs are recorded with today's pack date; backdated runs are not supported."];
        }

        if (request.BestByDate is { } bestBy && bestBy < today)
        {
            errors[nameof(request.BestByDate)] = ["Best-by date cannot be in the past."];
        }

        if (request.ActualNetWeightGrams is <= 0)
        {
            errors[nameof(request.ActualNetWeightGrams)] = ["Net weight must be greater than zero."];
        }

        if (request.UnitCost is < 0)
        {
            errors[nameof(request.UnitCost)] = ["Unit cost cannot be negative."];
        }

        if (request.PackagingQuantity is <= 0 || (request.PackagingQuantity.HasValue != request.PackagingBalanceId.HasValue))
        {
            errors[nameof(request.PackagingQuantity)] = ["Give both packagingBalanceId and a positive packagingQuantity, or neither."];
        }

        return errors;
    }

    private sealed record SkuCounts(int OnHand, int Reserved, int Available, int Expired)
    {
        public static readonly SkuCounts Empty = new(0, 0, 0, 0);

        public static SkuCounts From(IEnumerable<PackagedStockRecord> lots, DateOnly today)
        {
            var list = lots.ToList();
            var sellable = list.Where(s => s.BestByDate >= today).ToList();
            var onHand = sellable.Sum(s => s.UnitsOnHand);
            var reserved = sellable.Sum(s => s.UnitsReserved);
            return new SkuCounts(onHand, reserved, Math.Max(0, onHand - reserved), list.Where(s => s.BestByDate < today).Sum(s => s.UnitsOnHand));
        }
    }

    private static async Task<(Guid FacilityId, int UnitsOnHand, int UnitsReserved, string Status)?> LockStockAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "select facility_id, units_on_hand, units_reserved, status::text from public.packaged_stock where id = @id and organization_id = @org_id for update",
            connection, transaction);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("org_id", orgId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? (reader.GetGuid(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetString(3))
            : null;
    }

    private static async Task<(int Ordered, int Shipped)> LoadOrderedAndShippedAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid orderId, Guid stockId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            select
                (select coalesce(sum(l.quantity_ordered), 0)::int
                 from public.sales_order_lines l
                 where l.organization_id = ps.organization_id and l.sales_order_id = @order_id and l.product_id = ps.product_id),
                (select coalesce(-sum(t.units_delta), 0)::int
                 from public.packaged_stock_transactions t
                 join public.packaged_stock s on s.id = t.packaged_stock_id and s.organization_id = t.organization_id
                 where t.organization_id = ps.organization_id and t.sales_order_id = @order_id
                   and t.transaction_type = 'order_fulfillment' and s.product_id = ps.product_id)
            from public.packaged_stock ps
            where ps.id = @stock_id and ps.organization_id = @org_id
            """,
            connection, transaction);
        command.Parameters.AddWithValue("order_id", orderId);
        command.Parameters.AddWithValue("stock_id", stockId);
        command.Parameters.AddWithValue("org_id", orgId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return (reader.GetInt32(0), reader.GetInt32(1));
    }

    private static async Task<(Guid FacilityId, string Status)?> LockOrderAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid orderId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "select facility_id, status::text from public.sales_orders where id = @id and organization_id = @org_id for update",
            connection, transaction);
        command.Parameters.AddWithValue("id", orderId);
        command.Parameters.AddWithValue("org_id", orgId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? (reader.GetGuid(0), reader.GetString(1))
            : null;
    }

    private static async Task<(string LotNumber, int UnitsOnHand, string Status)> ReadStockAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "select package_lot_number, units_on_hand, status::text from public.packaged_stock where id = @id and organization_id = @org_id",
            connection, transaction);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("org_id", orgId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return (reader.GetString(0), reader.GetInt32(1), reader.GetString(2));
    }

    /// <summary>
    /// The packaged_stock_transactions insert trigger applies the delta to
    /// packaged_stock, rejects negative or over-reserved stock and updates
    /// the depleted/available status.
    /// </summary>
    private static async Task InsertStockTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid stockId,
        Guid facilityId,
        string transactionType,
        int unitsDelta,
        Guid? salesOrderId,
        string? reason,
        string? notes,
        Guid? userId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            insert into public.packaged_stock_transactions
                (organization_id, packaged_stock_id, facility_id, sales_order_id, transaction_type, units_delta, reserved_delta, reason, notes, performed_by_user_id)
            values (@org_id, @stock_id, @facility_id, @sales_order_id, @type::packaged_stock_tx_type, @units_delta, 0, @reason, @notes, @user_id)
            """, connection, transaction);
        command.Parameters.AddWithValue("org_id", orgId);
        command.Parameters.AddWithValue("stock_id", stockId);
        command.Parameters.AddWithValue("facility_id", facilityId);
        command.Parameters.AddWithValue("sales_order_id", NpgsqlDbType.Uuid, (object?)salesOrderId ?? DBNull.Value);
        command.Parameters.AddWithValue("type", transactionType);
        command.Parameters.AddWithValue("units_delta", unitsDelta);
        command.Parameters.AddWithValue("reason", NpgsqlDbType.Text, string.IsNullOrWhiteSpace(reason) ? DBNull.Value : reason.Trim());
        command.Parameters.AddWithValue("notes", NpgsqlDbType.Text, string.IsNullOrWhiteSpace(notes) ? DBNull.Value : notes.Trim());
        command.Parameters.AddWithValue("user_id", NpgsqlDbType.Uuid, (object?)userId ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}

public sealed record PackagingHarvestAllocation(Guid HarvestLogId, decimal Grams);

public sealed record CreatePackagedStockRequest(
    Guid FacilityId,
    Guid ProductId,
    Guid? PrimaryHarvestLogId,
    Guid? LocationId,
    string? PackageLotNumber,
    int UnitsPackaged,
    decimal? ActualNetWeightGrams,
    decimal? UnitCost,
    DateOnly? PackDate,
    DateOnly? BestByDate,
    string? Notes,
    IReadOnlyList<PackagingHarvestAllocation>? HarvestAllocations = null,
    Guid? PackagingBalanceId = null,
    decimal? PackagingQuantity = null);

public sealed record PackagingRunResponse(
    Guid Id,
    string PackageLotNumber,
    int UnitsPackaged,
    int UnitsOnHand,
    DateOnly PackDate,
    DateOnly BestByDate,
    Guid? PrimaryHarvestLogId,
    IReadOnlyList<PackagingHarvestAllocation> HarvestAllocations);

public sealed record AdjustPackagedStockRequest(
    int? UnitsDelta,
    int? NewUnitsOnHand,
    string? Status,
    string? Reason,
    string? Notes);

public sealed record DispatchPackagedStockRequest(
    int UnitsDispatched,
    Guid? SalesOrderId,
    string? Reason,
    string? Notes);

public sealed record PackagedStockResponse(
    Guid Id,
    Guid FacilityId,
    Guid ProductId,
    string ProductName,
    string ProductSku,
    string? CropName,
    string? VarietyName,
    Guid? LocationId,
    string PackageLotNumber,
    Guid? PrimaryHarvestLogId,
    string? HarvestLotNumber,
    string Status,
    int UnitsPackaged,
    int UnitsOnHand,
    int UnitsReserved,
    int UnitsAvailable,
    decimal? ActualNetWeightGrams,
    decimal UnitCost,
    DateOnly PackDate,
    DateOnly BestByDate,
    int DaysUntilExpiry,
    bool IsExpired,
    string? Notes,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record FinishedGoodSkuResponse(
    Guid Id,
    string Sku,
    string Name,
    string? CropName,
    string? VarietyName,
    decimal WholesalePrice,
    string Currency,
    decimal? NetWeightGrams,
    short ShelfLifeDays,
    int CurrentStockPacks,
    int CommittedPacks,
    int AvailablePacks,
    string Status,
    int ExpiredPacks,
    int? LowStockThreshold);
