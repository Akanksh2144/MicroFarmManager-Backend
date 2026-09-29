using System.Security.Claims;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using MicroFarmManager.Api.Security;

namespace MicroFarmManager.Api.Endpoints;

public static class PackagedStockEndpoints
{
    public static IEndpointRouteBuilder MapPackagedStockEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/packaged-stock").RequireAuthorization();

        // 1. List packaged stock items with joined product metadata
        group.MapGet("/", async (
            [FromServices] MicroFarmDbContext db,
            string? search,
            string? status,
            Guid? productId,
            Guid? facilityId,
            int? expiringWithinDays,
            CancellationToken cancellationToken) =>
        {
            var query = db.PackagedStock.AsNoTracking();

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

            var today = DateOnly.FromDateTime(DateTime.UtcNow);

            if (expiringWithinDays.HasValue && expiringWithinDays.Value > 0)
            {
                var threshold = today.AddDays(expiringWithinDays.Value);
                query = query.Where(p => p.BestByDate <= threshold && p.UnitsOnHand > 0);
            }

            var items = await query
                .OrderBy(p => p.BestByDate)
                .ThenByDescending(p => p.CreatedAt)
                .Take(250)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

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

            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim().ToLowerInvariant();
                result = result.Where(r =>
                    r.ProductName.ToLowerInvariant().Contains(term) ||
                    r.ProductSku.ToLowerInvariant().Contains(term) ||
                    r.PackageLotNumber.ToLowerInvariant().Contains(term) ||
                    (r.CropName != null && r.CropName.ToLowerInvariant().Contains(term)));
            }

            return Results.Ok(result.ToList());
        })
        .WithName("ListPackagedStock");

        // 2. Aggregated SKUs inventory view
        group.MapGet("/skus", async (
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var products = await db.Products
                .AsNoTracking()
                .Where(p => p.IsActive)
                .OrderBy(p => p.Name)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var stocks = await db.PackagedStock
                .AsNoTracking()
                .Where(s => s.Status == PackagedStockStatus.Available || s.Status == PackagedStockStatus.Allocated)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var stockByProduct = stocks
                .GroupBy(s => s.ProductId)
                .ToDictionary(
                    g => g.Key,
                    g => new
                    {
                        OnHand = g.Sum(x => x.UnitsOnHand),
                        Reserved = g.Sum(x => x.UnitsReserved),
                    });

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
                stockByProduct.TryGetValue(p.Id, out var counts);
                var currentStock = counts?.OnHand ?? 0;
                var committed = counts?.Reserved ?? 0;
                var available = Math.Max(0, currentStock - committed);

                CropVarietyRecord? variety = null;
                CropRecord? crop = null;
                if (p.CropVarietyId.HasValue && varieties.TryGetValue(p.CropVarietyId.Value, out variety))
                {
                    crops.TryGetValue(variety.CropId, out crop);
                }

                string status = available switch
                {
                    > 10 => "In Stock",
                    > 0 => "Low Stock",
                    _ => "Out of Stock",
                };

                return new FinishedGoodSkuResponse(
                    p.Id,
                    p.Sku,
                    p.Name,
                    crop?.Name ?? "Microgreen",
                    variety?.Name ?? string.Empty,
                    p.UnitPrice,
                    p.Currency.Trim(),
                    p.TargetNetWeightGrams ?? 0m,
                    p.ExpectedShelfLifeDays,
                    currentStock,
                    committed,
                    available,
                    status);
            });

            return Results.Ok(response);
        })
        .WithName("ListPackagedStockSkus");

        // 3. Create fresh packaged stock run
        group.MapPost("/", async (
            CreatePackagedStockRequest request,
            ClaimsPrincipal user,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            if (request.ProductId == Guid.Empty)
            {
                return EndpointHelpers.Invalid(nameof(request.ProductId), "Product is required.");
            }

            if (request.FacilityId == Guid.Empty)
            {
                return EndpointHelpers.Invalid(nameof(request.FacilityId), "Facility is required.");
            }

            if (request.UnitsPackaged <= 0)
            {
                return EndpointHelpers.Invalid(nameof(request.UnitsPackaged), "Units packaged must be greater than zero.");
            }

            var product = await db.Products
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == request.ProductId, cancellationToken)
                .ConfigureAwait(false);

            if (product is null)
            {
                return Results.NotFound(new { error = "Product not found." });
            }

            if (request.PrimaryHarvestLogId is { } harvestLogId)
            {
                var harvest = await db.HarvestLogs
                    .AsNoTracking()
                    .Where(log => log.Id == harvestLogId)
                    .Select(log => new { log.FacilityId, log.BatchId })
                    .FirstOrDefaultAsync(cancellationToken)
                    .ConfigureAwait(false);

                if (harvest is null)
                {
                    return EndpointHelpers.Invalid(nameof(request.PrimaryHarvestLogId), "Harvest not found.");
                }

                if (harvest.FacilityId != request.FacilityId)
                {
                    return EndpointHelpers.Invalid(
                        nameof(request.PrimaryHarvestLogId),
                        "The harvest was recorded at a different facility.");
                }

                if (product.ProductType == ProductType.SingleVarietyCut)
                {
                    var harvestVarietyId = await db.Batches
                        .AsNoTracking()
                        .Where(batch => batch.Id == harvest.BatchId)
                        .Select(batch => batch.CropVarietyId)
                        .FirstOrDefaultAsync(cancellationToken)
                        .ConfigureAwait(false);

                    if (harvestVarietyId != product.CropVarietyId)
                    {
                        return EndpointHelpers.Invalid(
                            nameof(request.PrimaryHarvestLogId),
                            "The harvest is a different variety from this product.");
                    }
                }
            }

            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var packDate = request.PackDate ?? today;
            var bestByDate = request.BestByDate ?? packDate.AddDays(product.ExpectedShelfLifeDays > 0 ? product.ExpectedShelfLifeDays : 7);

            var lotNumber = string.IsNullOrWhiteSpace(request.PackageLotNumber)
                ? $"PKG-{DateTime.UtcNow:yyyyMMdd}-{Random.Shared.Next(1000, 9999)}"
                : request.PackageLotNumber.Trim().ToUpperInvariant();

            Guid.TryParse(user.FindFirstValue("sub"), out var userId);

            var stock = new PackagedStockRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = tenant.FarmId.Value,
                FacilityId = request.FacilityId,
                ProductId = request.ProductId,
                LocationId = request.LocationId,
                PackageLotNumber = lotNumber,
                PrimaryHarvestLogId = request.PrimaryHarvestLogId,
                Status = PackagedStockStatus.Available,
                UnitsPackaged = request.UnitsPackaged,
                UnitsOnHand = request.UnitsPackaged,
                UnitsReserved = 0,
                ActualNetWeightGrams = request.ActualNetWeightGrams ?? product.TargetNetWeightGrams,
                UnitCost = request.UnitCost ?? 0m,
                PackDate = packDate,
                BestByDate = bestByDate,
                Notes = request.Notes?.Trim(),
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                UpdatedByUserId = userId == Guid.Empty ? null : userId,
            };

            db.PackagedStock.Add(stock);

            return await EndpointHelpers.SaveAsync(
                db,
                () =>
                {
                    realtime.Publish(tenant.FarmId.Value, "stock.packaged", new
                    {
                        stockId = stock.Id,
                        lotNumber = stock.PackageLotNumber,
                        productId = stock.ProductId,
                        units = stock.UnitsPackaged,
                    });

                    return Results.Created($"/api/v1/packaged-stock/{stock.Id}", new
                    {
                        id = stock.Id,
                        packageLotNumber = stock.PackageLotNumber,
                        unitsPackaged = stock.UnitsPackaged,
                        packDate = stock.PackDate,
                        bestByDate = stock.BestByDate,
                    });
                },
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("CreatePackagedStock")
        .RequirePermission("inventory:consume", "production:batch_edit");

        // 4. Adjust stock / write-off / recount / change status
        group.MapPatch("/{id:guid}/adjust", async (
            Guid id,
            AdjustPackagedStockRequest request,
            ClaimsPrincipal user,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            var stock = await db.PackagedStock
                .FirstOrDefaultAsync(s => s.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (stock is null)
            {
                return Results.NotFound(new { error = "Packaged stock lot not found." });
            }

            if (request.UnitsDelta.HasValue)
            {
                stock.UnitsOnHand = Math.Max(0, stock.UnitsOnHand + request.UnitsDelta.Value);
            }
            else if (request.NewUnitsOnHand.HasValue)
            {
                stock.UnitsOnHand = Math.Max(0, request.NewUnitsOnHand.Value);
            }

            if (stock.UnitsOnHand <= 0)
            {
                stock.Status = PackagedStockStatus.Depleted;
            }
            else if (!string.IsNullOrWhiteSpace(request.Status) && PgEnum.TryParse<PackagedStockStatus>(request.Status, out var newStatus))
            {
                stock.Status = newStatus;
            }

            if (!string.IsNullOrWhiteSpace(request.Notes))
            {
                stock.Notes = string.IsNullOrWhiteSpace(stock.Notes)
                    ? request.Notes.Trim()
                    : $"{stock.Notes} | {request.Notes.Trim()}";
            }

            stock.UpdatedAt = DateTimeOffset.UtcNow;
            if (Guid.TryParse(user.FindFirstValue("sub"), out var userId))
            {
                stock.UpdatedByUserId = userId;
            }

            return await EndpointHelpers.SaveAsync(
                db,
                () =>
                {
                    realtime.Publish(tenant.FarmId.Value, "stock.adjusted", new
                    {
                        stockId = stock.Id,
                        lotNumber = stock.PackageLotNumber,
                        unitsOnHand = stock.UnitsOnHand,
                        status = PgEnum.Label(stock.Status),
                    });

                    return Results.Ok(new
                    {
                        id = stock.Id,
                        packageLotNumber = stock.PackageLotNumber,
                        unitsOnHand = stock.UnitsOnHand,
                        status = PgEnum.Label(stock.Status),
                    });
                },
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("AdjustPackagedStock")
        .RequirePermission("inventory:adjust");

        // 5. Dispatch / Fulfill stock
        group.MapPost("/{id:guid}/dispatch", async (
            Guid id,
            DispatchPackagedStockRequest request,
            ClaimsPrincipal user,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            if (request.UnitsDispatched <= 0)
            {
                return EndpointHelpers.Invalid(nameof(request.UnitsDispatched), "Units dispatched must be greater than zero.");
            }

            var stock = await db.PackagedStock
                .FirstOrDefaultAsync(s => s.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (stock is null)
            {
                return Results.NotFound(new { error = "Packaged stock lot not found." });
            }

            if (stock.UnitsOnHand < request.UnitsDispatched)
            {
                return EndpointHelpers.Invalid(nameof(request.UnitsDispatched), $"Insufficient stock on hand ({stock.UnitsOnHand} available).");
            }

            stock.UnitsOnHand -= request.UnitsDispatched;
            if (stock.UnitsReserved > 0)
            {
                stock.UnitsReserved = Math.Max(0, stock.UnitsReserved - request.UnitsDispatched);
            }

            if (stock.UnitsOnHand == 0)
            {
                stock.Status = PackagedStockStatus.Depleted;
            }

            stock.UpdatedAt = DateTimeOffset.UtcNow;
            if (Guid.TryParse(user.FindFirstValue("sub"), out var userId))
            {
                stock.UpdatedByUserId = userId;
            }

            return await EndpointHelpers.SaveAsync(
                db,
                () =>
                {
                    realtime.Publish(tenant.FarmId.Value, "stock.dispatched", new
                    {
                        stockId = stock.Id,
                        lotNumber = stock.PackageLotNumber,
                        dispatchedUnits = request.UnitsDispatched,
                        unitsOnHand = stock.UnitsOnHand,
                    });

                    return Results.Ok(new
                    {
                        id = stock.Id,
                        packageLotNumber = stock.PackageLotNumber,
                        unitsDispatched = request.UnitsDispatched,
                        unitsOnHand = stock.UnitsOnHand,
                        status = PgEnum.Label(stock.Status),
                    });
                },
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("DispatchPackagedStock")
        .RequirePermission("orders:fulfill");

        return app;
    }
}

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
    string? Notes);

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
    string CropName,
    string VarietyName,
    decimal WholesalePrice,
    string Currency,
    decimal NetWeightGrams,
    short ShelfLifeDays,
    int CurrentStockPacks,
    int CommittedPacks,
    int AvailablePacks,
    string Status);
