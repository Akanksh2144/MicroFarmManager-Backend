using System.Security.Claims;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using MicroFarmManager.Api.Security;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Harvest logging, batch yield tracking, and order fulfillment allocation.
/// Directly maps to Supabase tables: harvest_logs, packaged_stock, and sales_order_allocations.
/// </summary>
public static class HarvestAllocationEndpoints
{
    public static IEndpointRouteBuilder MapHarvestAllocationEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/harvest").RequireAuthorization();

        group.MapPost("/log", async (
            LogHarvestRequest request,
            ClaimsPrincipal user,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            if (request.BatchId == Guid.Empty)
            {
                return EndpointHelpers.Invalid(nameof(request.BatchId), "Batch ID is required.");
            }

            if (request.TraysHarvested <= 0)
            {
                return EndpointHelpers.Invalid(nameof(request.TraysHarvested), "Trays harvested must be greater than zero.");
            }

            if (request.GrossYieldGrams <= 0)
            {
                return EndpointHelpers.Invalid(nameof(request.GrossYieldGrams), "Gross yield must be greater than zero.");
            }

            if (request.CullWasteGrams < 0)
            {
                return EndpointHelpers.Invalid(nameof(request.CullWasteGrams), "Cull waste cannot be negative.");
            }

            if (!string.IsNullOrWhiteSpace(request.QualityGrade)
                && !PgEnum.TryParse<HarvestQualityGrade>(request.QualityGrade, out _))
            {
                return EndpointHelpers.Invalid(
                    nameof(request.QualityGrade),
                    $"Unknown quality grade. Expected one of: {string.Join(", ", PgEnum.Labels<HarvestQualityGrade>())}.");
            }

            var batch = await db.Batches
                .FirstOrDefaultAsync(b => b.Id == request.BatchId, cancellationToken)
                .ConfigureAwait(false);

            if (batch is null)
            {
                return Results.NotFound(new { error = "Batch not found" });
            }

            if (batch.Status == BatchStatus.Terminated)
            {
                return Results.Problem(
                    title: "Cannot harvest terminated batch",
                    detail: "Terminated batches cannot be harvested.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            Guid.TryParse(user.FindFirstValue("sub"), out var userId);
            var now = DateTimeOffset.UtcNow;
            var qualityGrade = PgEnum.ParseOrDefault(request.QualityGrade, HarvestQualityGrade.GradeA);
            var lotNumber = $"HL-{batch.BatchNumber}-{now:yyMMddHHmm}";

            var log = new HarvestLogRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = tenant.FarmId.Value,
                FacilityId = batch.FacilityId,
                BatchId = batch.Id,
                HarvestLotNumber = lotNumber,
                TraysHarvested = request.TraysHarvested,
                GrossYieldGrams = Math.Round(request.GrossYieldGrams, 1),
                CullWasteGrams = Math.Round(request.CullWasteGrams, 1),
                QualityGrade = qualityGrade,
                IsWashed = request.IsWashed,
                WashWaterSanitizerPpm = request.WashWaterSanitizerPpm,
                PostHarvestTempCelsius = request.PostHarvestTempCelsius,
                HarvestedAt = now,
                HarvestedByUserId = userId != Guid.Empty ? userId : null,
                Notes = request.Notes?.Trim(),
                CreatedAt = now,
            };

            db.HarvestLogs.Add(log);

            var netYield = Math.Max(0, request.GrossYieldGrams - request.CullWasteGrams);
            batch.ActualHarvestAt = now;
            batch.ActualYieldTotalGrams = (batch.ActualYieldTotalGrams ?? 0) + netYield;
            batch.WasteGrams = (batch.WasteGrams ?? 0) + request.CullWasteGrams;

            if (request.TraysHarvested >= batch.TrayCountPlanned)
            {
                batch.Status = BatchStatus.Completed;
                batch.CompletedAt = now;
            }
            else
            {
                batch.Status = BatchStatus.Harvesting;
            }

            // Complete any open harvest tasks for this batch
            var harvestTasks = await db.Tasks
                .Where(t => t.BatchId == batch.Id && t.Category == TaskCategory.Harvest && t.Status != OperationalTaskStatus.Completed)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var task in harvestTasks)
            {
                task.Status = OperationalTaskStatus.Completed;
                task.CompletedAt = now;
                if (userId != Guid.Empty) task.CompletedByUserId = userId;
            }

            return await EndpointHelpers.SaveAsync(
                db,
                () =>
                {
                    realtime.Publish(tenant.FarmId.Value, "harvest.logged", new
                    {
                        harvestLogId = log.Id,
                        batchId = batch.Id,
                        lotNumber = log.HarvestLotNumber,
                        traysHarvested = log.TraysHarvested,
                        grossYieldGrams = log.GrossYieldGrams,
                        netYieldGrams = netYield,
                    });

                    return Results.Created(
                        $"/api/v1/harvest/logs/{log.Id}",
                        new HarvestLogResponse(
                            log.Id,
                            batch.Id,
                            batch.BatchNumber,
                            log.HarvestLotNumber,
                            log.TraysHarvested,
                            log.GrossYieldGrams,
                            log.CullWasteGrams,
                            netYield,
                            PgEnum.Label(log.QualityGrade),
                            log.IsWashed,
                            log.HarvestedAt,
                            log.Notes));
                },
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("LogHarvest")
        .RequirePermission("production:yield_record");

        group.MapGet("/logs", async (
            [FromServices] MicroFarmDbContext db,
            Guid? batchId,
            CancellationToken cancellationToken) =>
        {
            var query = db.HarvestLogs.AsNoTracking();

            if (batchId.HasValue)
            {
                query = query.Where(l => l.BatchId == batchId.Value);
            }

            var logs = await query
                .OrderByDescending(l => l.HarvestedAt)
                .Take(200)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var batchIds = logs.Select(l => l.BatchId).Distinct().ToList();
            var batches = await db.Batches
                .AsNoTracking()
                .Where(b => batchIds.Contains(b.Id))
                .ToDictionaryAsync(b => b.Id, b => b.BatchNumber, cancellationToken)
                .ConfigureAwait(false);

            var responses = logs.Select(l =>
            {
                var batchNum = batches.GetValueOrDefault(l.BatchId, "Unknown Batch");
                var netYield = l.NetYieldGrams ?? (l.GrossYieldGrams - l.CullWasteGrams);

                return new HarvestLogResponse(
                    l.Id,
                    l.BatchId,
                    batchNum,
                    l.HarvestLotNumber,
                    l.TraysHarvested,
                    l.GrossYieldGrams,
                    l.CullWasteGrams,
                    netYield,
                    PgEnum.Label(l.QualityGrade),
                    l.IsWashed,
                    l.HarvestedAt,
                    l.Notes);
            }).ToList();

            return Results.Ok(responses);
        })
        .WithName("ListHarvestLogs");

        group.MapPost("/allocate", async (
            AllocateHarvestRequest request,
            ClaimsPrincipal user,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            if (request.SalesOrderLineId == Guid.Empty)
            {
                return EndpointHelpers.Invalid(nameof(request.SalesOrderLineId), "Sales order line ID is required.");
            }

            if (request.Quantity <= 0)
            {
                return EndpointHelpers.Invalid(nameof(request.Quantity), "Allocated quantity must be greater than zero.");
            }

            var line = await db.SalesOrderLines
                .FirstOrDefaultAsync(l => l.Id == request.SalesOrderLineId, cancellationToken)
                .ConfigureAwait(false);

            if (line is null)
            {
                return Results.NotFound(new { error = "Sales order line not found" });
            }

            var order = await db.SalesOrders
                .FirstOrDefaultAsync(o => o.Id == line.SalesOrderId, cancellationToken)
                .ConfigureAwait(false);

            if (order is null)
            {
                return Results.NotFound(new { error = "Associated sales order not found" });
            }

            if (order.Status is SalesOrderStatus.Delivered or SalesOrderStatus.Cancelled)
            {
                return Results.Problem(
                    title: "Order closed",
                    detail: $"Cannot allocate to an order that is '{PgEnum.Label(order.Status)}'.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            PackagedStockRecord? stock = null;
            if (request.PackagedStockId.HasValue && request.PackagedStockId.Value != Guid.Empty)
            {
                stock = await db.PackagedStock
                    .FirstOrDefaultAsync(p => p.Id == request.PackagedStockId.Value, cancellationToken)
                    .ConfigureAwait(false);

                if (stock is null)
                {
                    return Results.NotFound(new { error = "Packaged stock not found" });
                }

                stock.UnitsReserved += request.Quantity;
            }
            else
            {
                // Auto-create packaged stock bucket for this product fulfillment if not specified
                var nowPack = DateOnly.FromDateTime(DateTime.UtcNow);
                stock = new PackagedStockRecord
                {
                    Id = Guid.NewGuid(),
                    OrganizationId = tenant.FarmId.Value,
                    FacilityId = order.FacilityId,
                    ProductId = line.ProductId,
                    PackageLotNumber = $"PKG-{DateTime.UtcNow:yyMMddHHmm}",
                    Status = PackagedStockStatus.Allocated,
                    UnitsPackaged = request.Quantity,
                    UnitsOnHand = request.Quantity,
                    UnitsReserved = request.Quantity,
                    UnitCost = line.UnitPrice,
                    PackDate = nowPack,
                    BestByDate = nowPack.AddDays(7),
                    Notes = request.Notes?.Trim(),
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                };
                db.PackagedStock.Add(stock);
            }

            var now = DateTimeOffset.UtcNow;

            var allocation = new SalesOrderAllocationRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = tenant.FarmId.Value,
                FacilityId = order.FacilityId,
                SalesOrderId = order.Id,
                SalesOrderLineId = line.Id,
                PackagedStockId = stock.Id,
                QuantityAllocated = request.Quantity,
                QuantityFulfilled = request.Quantity,
                AllocatedAt = now,
                FulfilledAt = now,
            };

            db.SalesOrderAllocations.Add(allocation);

            // Update line fulfillment progress
            line.QuantityAllocated += request.Quantity;
            line.QuantityFulfilled += request.Quantity;

            // Check if all lines for this order are fulfilled
            var siblingLines = await db.SalesOrderLines
                .Where(l => l.SalesOrderId == order.Id)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var allFulfilled = siblingLines.All(l => (l.Id == line.Id ? line.QuantityFulfilled : l.QuantityFulfilled) >= l.QuantityOrdered);

            if (allFulfilled)
            {
                order.FulfillmentStatus = OrderFulfillmentStatus.Fulfilled;
                if (order.Status is SalesOrderStatus.Confirmed or SalesOrderStatus.InPreparation)
                {
                    order.Status = SalesOrderStatus.Packed;
                }
            }
            else
            {
                order.FulfillmentStatus = OrderFulfillmentStatus.PartiallyFulfilled;
            }

            return await EndpointHelpers.SaveAsync(
                db,
                () =>
                {
                    realtime.Publish(tenant.FarmId.Value, "harvest.allocated", new
                    {
                        allocationId = allocation.Id,
                        orderId = order.Id,
                        orderNumber = order.OrderNumber,
                        lineId = line.Id,
                        stockId = stock.Id,
                        quantityAllocated = allocation.QuantityAllocated,
                    });

                    return Results.Created(
                        $"/api/v1/harvest/allocations/{allocation.Id}",
                        new SalesOrderAllocationResponse(
                            allocation.Id,
                            order.Id,
                            order.OrderNumber,
                            line.Id,
                            line.ProductName,
                            stock.Id,
                            stock.PackageLotNumber,
                            allocation.QuantityAllocated,
                            allocation.QuantityFulfilled,
                            allocation.AllocatedAt));
                },
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("AllocateHarvest")
        .RequirePermission("orders:fulfill");

        group.MapGet("/allocations", async (
            [FromServices] MicroFarmDbContext db,
            Guid? salesOrderId,
            Guid? salesOrderLineId,
            Guid? packagedStockId,
            CancellationToken cancellationToken) =>
        {
            var query = db.SalesOrderAllocations.AsNoTracking();

            if (salesOrderId.HasValue)
            {
                query = query.Where(a => a.SalesOrderId == salesOrderId.Value);
            }

            if (salesOrderLineId.HasValue)
            {
                query = query.Where(a => a.SalesOrderLineId == salesOrderLineId.Value);
            }

            if (packagedStockId.HasValue)
            {
                query = query.Where(a => a.PackagedStockId == packagedStockId.Value);
            }

            var allocations = await query
                .OrderByDescending(a => a.AllocatedAt)
                .Take(200)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var orderIds = allocations.Select(a => a.SalesOrderId).Distinct().ToList();
            var orders = await db.SalesOrders
                .AsNoTracking()
                .Where(o => orderIds.Contains(o.Id))
                .ToDictionaryAsync(o => o.Id, o => o.OrderNumber, cancellationToken)
                .ConfigureAwait(false);

            var lineIds = allocations.Select(a => a.SalesOrderLineId).Distinct().ToList();
            var lines = await db.SalesOrderLines
                .AsNoTracking()
                .Where(l => lineIds.Contains(l.Id))
                .ToDictionaryAsync(l => l.Id, l => l.ProductName, cancellationToken)
                .ConfigureAwait(false);

            var stockIds = allocations.Where(a => a.PackagedStockId.HasValue).Select(a => a.PackagedStockId!.Value).Distinct().ToList();
            var stocks = await db.PackagedStock
                .AsNoTracking()
                .Where(s => stockIds.Contains(s.Id))
                .ToDictionaryAsync(s => s.Id, s => s.PackageLotNumber, cancellationToken)
                .ConfigureAwait(false);

            var responses = allocations.Select(a =>
            {
                var orderNum = orders.GetValueOrDefault(a.SalesOrderId, "Unknown Order");
                var prodName = lines.GetValueOrDefault(a.SalesOrderLineId, "Unknown Product");
                var lotNum = a.PackagedStockId.HasValue ? stocks.GetValueOrDefault(a.PackagedStockId.Value, "Unknown Lot") : "N/A";

                return new SalesOrderAllocationResponse(
                    a.Id,
                    a.SalesOrderId,
                    orderNum,
                    a.SalesOrderLineId,
                    prodName,
                    a.PackagedStockId ?? Guid.Empty,
                    lotNum,
                    a.QuantityAllocated,
                    a.QuantityFulfilled,
                    a.AllocatedAt);
            }).ToList();

            return Results.Ok(responses);
        })
        .WithName("ListHarvestAllocations");

        return app;
    }
}

public sealed record LogHarvestRequest
{
    public Guid BatchId { get; init; }
    public int TraysHarvested { get; init; }
    public decimal GrossYieldGrams { get; init; }
    public decimal CullWasteGrams { get; init; }
    public string? QualityGrade { get; init; }
    public bool IsWashed { get; init; }
    public decimal? WashWaterSanitizerPpm { get; init; }
    public decimal? PostHarvestTempCelsius { get; init; }
    public string? Notes { get; init; }
}

public sealed record HarvestLogResponse(
    Guid Id,
    Guid BatchId,
    string BatchNumber,
    string HarvestLotNumber,
    int TraysHarvested,
    decimal GrossYieldGrams,
    decimal CullWasteGrams,
    decimal NetYieldGrams,
    string QualityGrade,
    bool IsWashed,
    DateTimeOffset HarvestedAt,
    string? Notes);

public sealed record AllocateHarvestRequest
{
    public Guid SalesOrderLineId { get; init; }
    public int Quantity { get; init; }
    public Guid? PackagedStockId { get; init; }
    public string? Notes { get; init; }
}

public sealed record SalesOrderAllocationResponse(
    Guid Id,
    Guid SalesOrderId,
    string OrderNumber,
    Guid SalesOrderLineId,
    string ProductName,
    Guid PackagedStockId,
    string PackageLotNumber,
    int QuantityAllocated,
    int QuantityFulfilled,
    DateTimeOffset AllocatedAt);
