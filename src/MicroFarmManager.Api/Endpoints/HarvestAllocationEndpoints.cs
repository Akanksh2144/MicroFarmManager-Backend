using System.Security.Claims;
using MicroFarmManager.Api.Errors;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Harvest logging, batch yield tracking, and order fulfillment allocation.
/// Directly maps to Supabase tables: harvest_logs, packaged_stock, and sales_order_allocations.
/// </summary>
public static class HarvestAllocationEndpoints
{
    public static IEndpointRouteBuilder MapHarvestAllocationEndpoints(this IEndpointRouteBuilder app)
    {
        // Setting packs aside for an order lives here too, and every brand does that. So the
        // farming module is asked for on the harvest routes, not on the whole group.
        var group = app.MapGroup("/api/v1/harvest").RequireAuthorization().RequireActiveMember();

        group.MapPost("/log", async (
            LogHarvestRequest request,
            ClaimsPrincipal user,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            [FromServices] ITenantContext tenant,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            var errors = ValidateHarvest(request);
            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            var orgId = tenant.FarmId.Value;
            var userId = OrganizationAuthorization.CallerId(user);
            var scope = await FacilityAccess.GetScopeAsync(permissions, cancellationToken).ConfigureAwait(false);

            HarvestLogResponse? created = null;
            Guid? facilityId = null;
            var result = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (connection, transaction) =>
            {
                var outcome = await RecordHarvestAsync(connection, transaction, orgId, userId, scope, request, cancellationToken).ConfigureAwait(false);
                created = outcome.Response;
                facilityId = outcome.FacilityId;
                return outcome.Result;
            }, cancellationToken).ConfigureAwait(false);

            if (created is not null && EndpointHelpers.IsSuccess(result))
            {
                realtime.Publish(orgId, "harvest.logged", new
                {
                    harvestLogId = created.Id,
                    batchId = created.BatchId,
                    facilityId,
                    lotNumber = created.HarvestLotNumber,
                    traysHarvested = created.TraysHarvested,
                    grossYieldGrams = created.GrossYieldGrams,
                    netYieldGrams = created.NetYieldGrams,
                    batchStatus = created.BatchStatus,
                });
            }

            return result;
        })
        .WithName("LogHarvest")
        .RequireModule(Modules.Farm)
        .RequirePermission("production:yield_record", "production:batch_edit")
        .WithIdempotency();

        group.MapGet("/logs", async (
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            Guid? batchId,
            CancellationToken cancellationToken) =>
        {
            var scope = await FacilityAccess.GetScopeAsync(permissions, cancellationToken).ConfigureAwait(false);
            var allFacilities = scope.AllFacilities;
            var allowed = scope.FacilityIds;
            var query = db.HarvestLogs.AsNoTracking().Where(l => allFacilities || allowed.Contains(l.FacilityId));

            if (batchId.HasValue)
            {
                query = query.Where(l => l.BatchId == batchId.Value);
            }

            var logs = await query
                .OrderByDescending(l => l.HarvestedAt)
                .Take(MaxListRows + 1)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            logs = EndpointPaging.Truncate(http, logs, MaxListRows);

            var batchIds = logs.Select(l => l.BatchId).Distinct().ToList();
            var batches = await db.Batches
                .AsNoTracking()
                .Where(b => batchIds.Contains(b.Id))
                .ToDictionaryAsync(b => b.Id, b => new { b.BatchNumber, b.CropId }, cancellationToken)
                .ConfigureAwait(false);

            var logIds = logs.Select(l => l.Id).ToArray();
            var corrections = await LoadCorrectionsAsync(dataSource, logIds, cancellationToken).ConfigureAwait(false);
            var gramsPacked = await LoadGramsPackedAsync(dataSource, logIds, cancellationToken).ConfigureAwait(false);

            var responses = logs.Select(l =>
            {
                var batch = batches.GetValueOrDefault(l.BatchId);
                var batchNum = batch?.BatchNumber ?? "Unknown Batch";
                var netYield = l.NetYieldGrams ?? (l.GrossYieldGrams - l.CullWasteGrams);
                var correction = corrections.GetValueOrDefault(l.Id);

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
                    l.Notes,
                    CorrectedAt: correction?.CorrectedAt,
                    OriginalGrossYieldGrams: correction?.OriginalGrossYieldGrams,
                    CorrectionReason: correction?.Reason,
                    FacilityId: l.FacilityId,
                    CropId: batch?.CropId,
                    GramsPacked: gramsPacked.GetValueOrDefault(l.Id));
            }).ToList();

            return Results.Ok(responses);
        })
        .WithName("ListHarvestLogs")
        .RequireModule(Modules.Farm)
        .RequirePermission("production:batch_view", "production:yield_record", "inventory:view");

        group.MapPost("/logs/{id:guid}/correct", async (
            Guid id,
            CorrectHarvestRequest request,
            ClaimsPrincipal user,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] IPermissionChecker permissions,
            [FromServices] ITenantContext tenant,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            var errors = ValidateCorrection(request);
            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            var orgId = tenant.FarmId.Value;
            var userId = OrganizationAuthorization.CallerId(user);
            var scope = await FacilityAccess.GetScopeAsync(permissions, cancellationToken).ConfigureAwait(false);

            HarvestLogResponse? corrected = null;
            Guid facilityId = Guid.Empty;
            var result = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (connection, transaction) =>
            {
                await using (var find = EndpointHelpers.Sql(connection, transaction,
                    "select facility_id from public.harvest_logs where id = @id and organization_id = @org_id"))
                {
                    find.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                    if (await find.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not Guid found)
                    {
                        return EndpointHelpers.NotFound("Harvest log not found.");
                    }

                    facilityId = found;
                }

                if (!scope.Allows(facilityId))
                {
                    return EndpointHelpers.FacilityForbidden();
                }

                await using (var correct = EndpointHelpers.Sql(connection, transaction,
                    "select public.correct_harvest_log(@org_id, @id, @gross, @cull, @reason)"))
                {
                    correct.Parameters
                        .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                        .AddTyped("id", NpgsqlDbType.Uuid, id)
                        .AddTyped("gross", NpgsqlDbType.Numeric, request.GrossYieldGrams)
                        .AddTyped("cull", NpgsqlDbType.Numeric, request.CullWasteGrams)
                        .AddTyped("reason", NpgsqlDbType.Text, request.Reason!.Trim());
                    try
                    {
                        await correct.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (PostgresException postgres) when (CorrectionProblem(postgres) is { } problem)
                    {
                        return problem;
                    }
                }

                corrected = await ReadHarvestLogAsync(connection, transaction, orgId, id, cancellationToken).ConfigureAwait(false);
                return Results.Ok(corrected);
            }, cancellationToken).ConfigureAwait(false);

            if (corrected is not null && EndpointHelpers.IsSuccess(result))
            {
                realtime.Publish(orgId, "harvest.corrected", new
                {
                    harvestLogId = corrected.Id,
                    batchId = corrected.BatchId,
                    facilityId,
                    grossYieldGrams = corrected.GrossYieldGrams,
                    netYieldGrams = corrected.NetYieldGrams,
                });
            }

            return result;
        })
        .WithName("CorrectHarvestLog")
        .RequireModule(Modules.Farm)
        .WithDescription("Corrects a mistyped harvest weight. The log keeps its new weights; the old ones are kept in an append-only correction record with the reason. The batch's yield and waste totals move by the difference.")
        .RequirePermission("production:yield_record", "production:batch_edit");

        group.MapPost("/allocate", async (
            AllocateHarvestRequest request,
            ClaimsPrincipal user,
            [FromServices] MicroFarmDbContext db,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            [FromServices] IPermissionChecker permissions,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            if (OrganizationAuthorization.CallerId(user) is not { } userId)
            {
                return Results.Unauthorized();
            }

            if (request.SalesOrderLineId == Guid.Empty)
            {
                return EndpointHelpers.Invalid(nameof(request.SalesOrderLineId), "Sales order line ID is required.");
            }

            if (request.PackagedStockId is not { } packagedStockId || packagedStockId == Guid.Empty)
            {
                return EndpointHelpers.Invalid(nameof(request.PackagedStockId), "Packaged stock ID is required.");
            }

            if (request.Quantity <= 0)
            {
                return EndpointHelpers.Invalid(nameof(request.Quantity), "Allocated quantity must be greater than zero.");
            }

            var line = await db.SalesOrderLines
                .AsNoTracking()
                .FirstOrDefaultAsync(l => l.Id == request.SalesOrderLineId, cancellationToken)
                .ConfigureAwait(false);

            if (line is null)
            {
                return EndpointHelpers.NotFound("Sales order line not found.");
            }

            if (line.ProductId is null)
            {
                return EndpointHelpers.Invalid(nameof(request.SalesOrderLineId), "The delivery fee line needs no stock.");
            }

            var order = await db.SalesOrders
                .AsNoTracking()
                .Where(o => o.Id == line.SalesOrderId)
                .Select(o => new { o.Status, o.FacilityId })
                .FirstAsync(cancellationToken)
                .ConfigureAwait(false);

            var scope = await FacilityAccess.GetScopeAsync(permissions, cancellationToken).ConfigureAwait(false);
            if (!scope.Allows(order.FacilityId))
            {
                return EndpointHelpers.FacilityForbidden();
            }

            if (order.Status is not (SalesOrderStatus.Confirmed or SalesOrderStatus.InPreparation or SalesOrderStatus.Packed))
            {
                return Results.Problem(
                    title: order.Status is SalesOrderStatus.Draft ? "Order not confirmed" : "Order closed",
                    detail: order.Status is SalesOrderStatus.Draft
                        ? "Confirm the order before allocating stock to it."
                        : $"Cannot allocate to an order that is '{PgEnum.Label(order.Status)}'.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            var stock = await db.PackagedStock
                .AsNoTracking()
                .Where(p => p.Id == packagedStockId)
                .Select(p => new { p.ProductId, p.FacilityId })
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);

            if (stock is null)
            {
                return EndpointHelpers.NotFound("Packaged stock not found.");
            }

            if (!scope.Allows(stock.FacilityId))
            {
                return EndpointHelpers.FacilityForbidden();
            }

            if (stock.ProductId != line.ProductId)
            {
                return EndpointHelpers.Invalid(nameof(request.PackagedStockId), "This lot is a different product from the order line.");
            }

            if (stock.FacilityId != order.FacilityId)
            {
                return EndpointHelpers.Invalid(nameof(request.PackagedStockId), "This lot is at a different facility from the order.");
            }

            // allocate_sales_order_line locks the line and the stock, rejects
            // overallocation and records the reservation in one transaction.
            var result = await EndpointHelpers.CallFunctionAsync(
                dataSource,
                userId,
                "select public.allocate_sales_order_line(@org_id, @line_id, @stock_id, @quantity)",
                p =>
                {
                    p.AddWithValue("org_id", tenant.FarmId.Value);
                    p.AddWithValue("line_id", line.Id);
                    p.AddWithValue("stock_id", packagedStockId);
                    p.AddWithValue("quantity", request.Quantity);
                },
                value => Results.Ok(value),
                cancellationToken).ConfigureAwait(false);

            if (result is not Ok<object?> { Value: Guid allocationId })
            {
                return result;
            }

            var allocation = await db.SalesOrderAllocations
                .AsNoTracking()
                .FirstAsync(a => a.Id == allocationId, cancellationToken)
                .ConfigureAwait(false);
            var orderNumber = await db.SalesOrders
                .Where(o => o.Id == line.SalesOrderId)
                .Select(o => o.OrderNumber)
                .FirstAsync(cancellationToken)
                .ConfigureAwait(false);
            var lotNumber = await db.PackagedStock
                .Where(p => p.Id == packagedStockId)
                .Select(p => p.PackageLotNumber)
                .FirstAsync(cancellationToken)
                .ConfigureAwait(false);

            realtime.Publish(tenant.FarmId.Value, "harvest.allocated", new
            {
                allocationId = allocation.Id,
                facilityId = order.FacilityId,
                orderId = line.SalesOrderId,
                orderNumber,
                lineId = line.Id,
                stockId = packagedStockId,
                quantityAllocated = allocation.QuantityAllocated,
            });

            return Results.Created(
                $"/api/v1/harvest/allocations/{allocation.Id}",
                new SalesOrderAllocationResponse(
                    allocation.Id,
                    line.SalesOrderId,
                    orderNumber,
                    line.Id,
                    line.ProductName,
                    packagedStockId,
                    lotNumber,
                    allocation.QuantityAllocated,
                    allocation.QuantityFulfilled,
                    allocation.AllocatedAt));
        })
        .WithName("AllocateHarvest")
        .RequirePermission("orders:fulfill", "orders:edit")
        .WithIdempotency();

        group.MapGet("/allocations", async (
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] IPermissionChecker permissions,
            Guid? salesOrderId,
            Guid? salesOrderLineId,
            Guid? packagedStockId,
            CancellationToken cancellationToken) =>
        {
            var scope = await FacilityAccess.GetScopeAsync(permissions, cancellationToken).ConfigureAwait(false);
            var allFacilities = scope.AllFacilities;
            var allowed = scope.FacilityIds;
            var query = db.SalesOrderAllocations.AsNoTracking().Where(a => allFacilities || allowed.Contains(a.FacilityId));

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
                .Take(MaxListRows + 1)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            allocations = EndpointPaging.Truncate(http, allocations, MaxListRows);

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

            var stockIds = allocations.Select(a => a.PackagedStockId).Distinct().ToList();
            var stocks = await db.PackagedStock
                .AsNoTracking()
                .Where(s => stockIds.Contains(s.Id))
                .ToDictionaryAsync(s => s.Id, s => s.PackageLotNumber, cancellationToken)
                .ConfigureAwait(false);

            var responses = allocations.Select(a =>
            {
                var orderNum = orders.GetValueOrDefault(a.SalesOrderId, "Unknown Order");
                var prodName = lines.GetValueOrDefault(a.SalesOrderLineId, "Unknown Product");
                var lotNum = stocks.GetValueOrDefault(a.PackagedStockId, "Unknown Lot");

                return new SalesOrderAllocationResponse(
                    a.Id,
                    a.SalesOrderId,
                    orderNum,
                    a.SalesOrderLineId,
                    prodName,
                    a.PackagedStockId,
                    lotNum,
                    a.QuantityAllocated,
                    a.QuantityFulfilled,
                    a.AllocatedAt);
            }).ToList();

            return Results.Ok(responses);
        })
        .WithName("ListHarvestAllocations")
        .RequirePermission("orders:view", "orders:fulfill");

        return app;
    }

    private const int MaxListRows = 500;

    private const int MaxCorrectionReasonLength = 500;

    public static Dictionary<string, string[]> ValidateCorrection(CorrectHarvestRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        if (request.GrossYieldGrams <= 0)
        {
            errors[nameof(request.GrossYieldGrams)] = ["Harvested weight must be greater than zero."];
        }

        if (request.CullWasteGrams < 0)
        {
            errors[nameof(request.CullWasteGrams)] = ["Thrown away cannot be negative."];
        }
        else if (request.CullWasteGrams > request.GrossYieldGrams)
        {
            errors[nameof(request.CullWasteGrams)] = ["Thrown away cannot be more than the harvested weight."];
        }

        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            errors[nameof(request.Reason)] = ["Say why the weight is being corrected."];
        }
        else if (request.Reason.Trim().Length > MaxCorrectionReasonLength)
        {
            errors[nameof(request.Reason)] = [$"Keep the reason under {MaxCorrectionReasonLength} characters."];
        }

        return errors;
    }

    /// <summary>correct_harvest_log raises its own codes: 22023 for a rule the weights break, 42501 for access, P0002 for a missing log.</summary>
    private static IResult? CorrectionProblem(PostgresException postgres) => postgres.SqlState switch
    {
        "22023" => Results.Problem(
            title: "Correction not allowed",
            detail: PostgresProblems.AuthoredMessage(postgres.MessageText),
            statusCode: StatusCodes.Status409Conflict),
        PostgresErrorCodes.InsufficientPrivilege => Results.Problem(
            title: "Permission denied",
            detail: "You do not have permission to perform this action.",
            statusCode: StatusCodes.Status403Forbidden),
        "P0002" => EndpointHelpers.NotFound("Harvest log not found."),
        _ => null,
    };

    private sealed record CorrectionSummary(DateTimeOffset CorrectedAt, decimal OriginalGrossYieldGrams, string Reason);

    /// <summary>The latest correction of each log, with the weight first logged.</summary>
    private static async Task<Dictionary<Guid, CorrectionSummary>> LoadCorrectionsAsync(
        NpgsqlDataSource dataSource, Guid[] logIds, CancellationToken cancellationToken)
    {
        var corrections = new Dictionary<Guid, CorrectionSummary>();
        if (logIds.Length == 0)
        {
            return corrections;
        }

        await using var command = dataSource.CreateCommand("""
            select harvest_log_id,
                   max(corrected_at),
                   (array_agg(previous_gross_yield_grams order by corrected_at))[1],
                   (array_agg(reason order by corrected_at desc))[1]
            from public.harvest_log_corrections
            where harvest_log_id = any(@ids)
            group by harvest_log_id
            """);
        command.Parameters.AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, logIds);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            corrections[reader.GetGuid(0)] = new CorrectionSummary(
                reader.GetFieldValue<DateTimeOffset>(1), reader.GetDecimal(2), reader.GetString(3));
        }

        return corrections;
    }

    private static async Task<Dictionary<Guid, decimal>> LoadGramsPackedAsync(
        NpgsqlDataSource dataSource, Guid[] logIds, CancellationToken cancellationToken)
    {
        var packed = new Dictionary<Guid, decimal>();
        if (logIds.Length == 0)
        {
            return packed;
        }

        await using var command = dataSource.CreateCommand("""
            select harvest_log_id, sum(grams_used)
            from public.packaged_stock_harvests
            where harvest_log_id = any(@ids)
            group by harvest_log_id
            """);
        command.Parameters.AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, logIds);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            packed[reader.GetGuid(0)] = reader.GetDecimal(1);
        }

        return packed;
    }

    private static async Task<HarvestLogResponse> ReadHarvestLogAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid id, CancellationToken cancellationToken)
    {
        await using var read = EndpointHelpers.Sql(connection, transaction, """
            select h.batch_id, b.batch_number, h.harvest_lot_number, h.trays_harvested, h.gross_yield_grams,
                   h.cull_waste_grams, h.net_yield_grams, h.quality_grade::text, h.is_washed, h.harvested_at, h.notes,
                   c.corrected_at, first_c.previous_gross_yield_grams, c.reason
            from public.harvest_logs h
            join public.batches b on b.id = h.batch_id and b.organization_id = h.organization_id
            left join lateral (
                select corrected_at, reason from public.harvest_log_corrections
                where harvest_log_id = h.id order by corrected_at desc limit 1) c on true
            left join lateral (
                select previous_gross_yield_grams from public.harvest_log_corrections
                where harvest_log_id = h.id order by corrected_at limit 1) first_c on true
            where h.id = @id and h.organization_id = @org_id
            """);
        read.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return new HarvestLogResponse(
            id,
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt32(3),
            reader.GetDecimal(4),
            reader.GetDecimal(5),
            reader.GetDecimal(6),
            reader.GetString(7),
            reader.GetBoolean(8),
            reader.GetFieldValue<DateTimeOffset>(9),
            reader.IsDBNull(10) ? null : reader.GetString(10),
            CorrectedAt: reader.IsDBNull(11) ? null : reader.GetFieldValue<DateTimeOffset>(11),
            OriginalGrossYieldGrams: reader.IsDBNull(12) ? null : reader.GetDecimal(12),
            CorrectionReason: reader.IsDBNull(13) ? null : reader.GetString(13));
    }

    public static Dictionary<string, string[]> ValidateHarvest(LogHarvestRequest request)
    {
        var errors = new Dictionary<string, string[]>();

        if (request.BatchId == Guid.Empty)
        {
            errors[nameof(request.BatchId)] = ["Batch ID is required."];
        }

        var trayCount = request.TrayIds is { Count: > 0 } trayIds ? trayIds.Count : request.TraysHarvested;
        if (trayCount <= 0)
        {
            errors[nameof(request.TraysHarvested)] = ["Trays harvested must be greater than zero."];
        }
        else if (request.TrayIds is { Count: > 0 } ids)
        {
            if (request.TraysHarvested > 0 && request.TraysHarvested != ids.Count)
            {
                errors[nameof(request.TraysHarvested)] = ["Trays harvested must match the number of trayIds."];
            }

            if (ids.Distinct().Count() != ids.Count || ids.Contains(Guid.Empty))
            {
                errors[nameof(request.TrayIds)] = ["Tray ids must be distinct and non-empty."];
            }
        }

        if (request.TrayYieldsGrams is { } yields)
        {
            if (request.TrayIds is not { Count: > 0 } || yields.Count != request.TrayIds.Count)
            {
                errors[nameof(request.TrayYieldsGrams)] = ["Per-tray yields need one value for each of the trayIds."];
            }
            else if (yields.Any(y => y <= 0))
            {
                errors[nameof(request.TrayYieldsGrams)] = ["Each tray yield must be greater than zero."];
            }
            else if (Math.Abs(yields.Sum() - request.GrossYieldGrams) > 0.01m)
            {
                errors[nameof(request.TrayYieldsGrams)] = ["Per-tray yields must add up to the gross yield."];
            }
        }

        if (request.GrossYieldGrams <= 0)
        {
            errors[nameof(request.GrossYieldGrams)] = ["Gross yield must be greater than zero."];
        }

        if (request.CullWasteGrams < 0)
        {
            errors[nameof(request.CullWasteGrams)] = ["Cull waste cannot be negative."];
        }
        else if (request.CullWasteGrams > request.GrossYieldGrams)
        {
            errors[nameof(request.CullWasteGrams)] = ["Cull waste cannot exceed the gross yield."];
        }

        if (!string.IsNullOrWhiteSpace(request.QualityGrade)
            && !PgEnum.TryParse<HarvestQualityGrade>(request.QualityGrade, out _))
        {
            errors[nameof(request.QualityGrade)] =
                [$"Unknown quality grade. Expected one of: {string.Join(", ", PgEnum.Labels<HarvestQualityGrade>())}."];
        }

        if (!request.IsWashed && request.WashWaterSanitizerPpm is not null)
        {
            errors[nameof(request.WashWaterSanitizerPpm)] = ["Sanitizer concentration applies only to washed harvests."];
        }
        else if (request.WashWaterSanitizerPpm is < 0)
        {
            errors[nameof(request.WashWaterSanitizerPpm)] = ["Sanitizer concentration cannot be negative."];
        }

        return errors;
    }

    /// <summary>
    /// With <paramref name="allRemainingTrays"/> the log covers every tray not yet
    /// harvested and <see cref="LogHarvestRequest.TraysHarvested"/> is ignored,
    /// so the batch always closes.
    /// </summary>
    internal static async Task<(IResult Result, HarvestLogResponse? Response, Guid? FacilityId)> RecordHarvestAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid? userId,
        FacilityAccessScope scope,
        LogHarvestRequest request,
        CancellationToken cancellationToken,
        bool allRemainingTrays = false)
    {
        Guid facilityId;
        Guid? cropId;
        string batchNumber;
        string status;
        int traysInBatch;
        // Serializes concurrent harvest logs for one batch so tray selection,
        // yield totals and the completion check see every earlier log.
        await using (var lockBatch = EndpointHelpers.Sql(connection, transaction, """
            select facility_id, batch_number, status::text, coalesce(tray_count_started, tray_count_planned), crop_id
            from public.batches where id = @id and organization_id = @org_id
            for update
            """))
        {
            lockBatch.Parameters.AddTyped("id", NpgsqlDbType.Uuid, request.BatchId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await using var reader = await lockBatch.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return (EndpointHelpers.NotFound("Batch not found."), null, null);
            }

            (facilityId, batchNumber, status, traysInBatch) = (reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3));
            cropId = reader.IsDBNull(4) ? null : reader.GetGuid(4);
        }

        if (!scope.Allows(facilityId))
        {
            return (EndpointHelpers.FacilityForbidden(), null, null);
        }

        if (status is not ("growing" or "harvesting"))
        {
            return (Results.Problem(
                title: "Batch not ready for harvest",
                detail: $"Only growing or harvesting batches can be harvested; this batch is '{status}'.",
                statusCode: StatusCodes.Status409Conflict), null, null);
        }

        await EnsureTraysAsync(connection, transaction, orgId, request.BatchId, batchNumber, traysInBatch, cancellationToken).ConfigureAwait(false);

        Guid[] trayIds;
        if (request.TrayIds is { Count: > 0 } requested)
        {
            trayIds = [.. requested];
        }
        else
        {
            await using var pick = EndpointHelpers.Sql(connection, transaction, """
                select id from public.batch_trays
                where batch_id = @batch_id and organization_id = @org_id and status not in ('harvested', 'culled')
                order by tray_number
                limit @count
                """);
            pick.Parameters
                .AddTyped("batch_id", NpgsqlDbType.Uuid, request.BatchId)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("count", NpgsqlDbType.Integer, allRemainingTrays ? null : request.TraysHarvested);
            var picked = new List<Guid>();
            await using (var reader = await pick.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    picked.Add(reader.GetGuid(0));
                }
            }

            if (allRemainingTrays ? picked.Count == 0 : picked.Count < request.TraysHarvested)
            {
                return (EndpointHelpers.Invalid(
                    nameof(request.TraysHarvested),
                    $"Only {picked.Count} of {traysInBatch} trays remain to harvest."), null, null);
            }

            trayIds = [.. picked];
        }

        var qualityGrade = PgEnum.ParseOrDefault(request.QualityGrade, HarvestQualityGrade.GradeA);
        var lotNumber = $"HL-{batchNumber}-{DateTime.UtcNow:yyMMddHHmm}-{Guid.NewGuid().ToString("N")[..4]}".ToUpperInvariant();
        var grossYield = Math.Round(request.GrossYieldGrams, 2);
        var cullWaste = Math.Round(request.CullWasteGrams, 2);

        Guid harvestLogId;
        await using (var harvest = EndpointHelpers.Sql(connection, transaction, """
            select public.record_batch_harvest(
                @org_id, @batch_id, @lot_number, @gross, @cull, @tray_ids, @tray_yields,
                @grade::harvest_quality_grade, @is_washed, @sanitizer_ppm, @temp_celsius, @notes)
            """))
        {
            harvest.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("batch_id", NpgsqlDbType.Uuid, request.BatchId)
                .AddTyped("lot_number", NpgsqlDbType.Varchar, lotNumber)
                .AddTyped("gross", NpgsqlDbType.Numeric, grossYield)
                .AddTyped("cull", NpgsqlDbType.Numeric, cullWaste)
                .AddTyped("tray_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, trayIds)
                .AddTyped("tray_yields", NpgsqlDbType.Array | NpgsqlDbType.Numeric, request.TrayYieldsGrams?.ToArray())
                .AddTyped("grade", NpgsqlDbType.Text, PgEnum.Label(qualityGrade))
                .AddTyped("is_washed", NpgsqlDbType.Boolean, request.IsWashed)
                .AddTyped("sanitizer_ppm", NpgsqlDbType.Numeric, request.WashWaterSanitizerPpm)
                .AddTyped("temp_celsius", NpgsqlDbType.Numeric, request.PostHarvestTempCelsius)
                .AddTyped("notes", NpgsqlDbType.Text, EndpointHelpers.TrimOrNull(request.Notes));
            harvestLogId = (Guid)(await harvest.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }

        if (request.CloseBatch)
        {
            await RemainingTrays.CullAsync(connection, transaction, orgId, request.BatchId, cancellationToken).ConfigureAwait(false);
        }

        var netYield = Math.Max(0, grossYield - cullWaste);
        string batchStatus;
        int traysRemaining;
        await using (var update = EndpointHelpers.Sql(connection, transaction, """
            with remaining as (
                select count(*)::int as trays from public.batch_trays
                where batch_id = @batch_id and organization_id = @org_id and status not in ('harvested', 'culled')
            )
            update public.batches b
            set status = case when r.trays = 0 then 'completed'::batch_status else 'harvesting'::batch_status end,
                completed_at = case when r.trays = 0 then now() else b.completed_at end,
                actual_harvest_at = now(),
                actual_yield_total_grams = coalesce(b.actual_yield_total_grams, 0) + @net,
                waste_grams = coalesce(b.waste_grams, 0) + @cull
            from remaining r
            where b.id = @batch_id and b.organization_id = @org_id
            returning b.status::text, r.trays
            """))
        {
            update.Parameters
                .AddTyped("batch_id", NpgsqlDbType.Uuid, request.BatchId)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("net", NpgsqlDbType.Numeric, netYield)
                .AddTyped("cull", NpgsqlDbType.Numeric, cullWaste);
            await using var reader = await update.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            (batchStatus, traysRemaining) = (reader.GetString(0), reader.GetInt32(1));
        }

        if (batchStatus == "completed")
        {
            await using var tasks = EndpointHelpers.Sql(connection, transaction, """
                update public.tasks
                set status = 'completed', completed_at = now(), completed_by_user_id = coalesce(@user_id, completed_by_user_id)
                where batch_id = @batch_id and organization_id = @org_id
                  and category = 'harvest' and status not in ('completed', 'cancelled')
                """);
            tasks.Parameters
                .AddTyped("user_id", NpgsqlDbType.Uuid, userId)
                .AddTyped("batch_id", NpgsqlDbType.Uuid, request.BatchId)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await tasks.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        DateTimeOffset harvestedAt;
        await using (var read = EndpointHelpers.Sql(connection, transaction, "select harvested_at from public.harvest_logs where id = @id"))
        {
            read.Parameters.AddTyped("id", NpgsqlDbType.Uuid, harvestLogId);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            harvestedAt = reader.GetFieldValue<DateTimeOffset>(0);
        }

        var response = new HarvestLogResponse(
            harvestLogId,
            request.BatchId,
            batchNumber,
            lotNumber,
            trayIds.Length,
            grossYield,
            cullWaste,
            netYield,
            PgEnum.Label(qualityGrade),
            request.IsWashed,
            harvestedAt,
            EndpointHelpers.TrimOrNull(request.Notes),
            batchStatus,
            traysRemaining,
            FacilityId: facilityId,
            CropId: cropId,
            GramsPacked: 0m);

        return (Results.Created($"/api/v1/harvest/logs/{harvestLogId}", response), response, facilityId);
    }

    /// <summary>
    /// record_batch_harvest works on batch_trays rows, which batches created
    /// through the API do not have yet. Missing trays are created here; trays
    /// already covered by earlier tray-less harvest logs are created as harvested.
    /// </summary>
    private static async Task EnsureTraysAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid batchId,
        string batchNumber,
        int traysInBatch,
        CancellationToken cancellationToken)
    {
        await using var ensure = EndpointHelpers.Sql(connection, transaction, """
            with existing as (
                select count(*)::int as trays,
                       count(*) filter (where status = 'harvested')::int as harvested
                from public.batch_trays where batch_id = @batch_id and organization_id = @org_id
            ),
            logged as (
                select coalesce(sum(trays_harvested), 0)::int as trays
                from public.harvest_logs where batch_id = @batch_id and organization_id = @org_id
            ),
            numbers as (
                select n from generate_series(1, @tray_count) as n
                where not exists (
                    select 1 from public.batch_trays t
                    where t.batch_id = @batch_id and t.organization_id = @org_id and t.tray_number = n)
                order by n
                limit greatest(@tray_count - (select trays from existing), 0)
            ),
            numbered as (
                select n, row_number() over (order by n) as position from numbers
            )
            insert into public.batch_trays (organization_id, batch_id, tray_number, barcode, status, harvested_at)
            select @org_id, @batch_id, n, @batch_number || '-T' || lpad(n::text, 3, '0'),
                   case when position <= greatest((select trays from logged) - (select harvested from existing), 0)
                        then 'harvested'::tray_status else 'growing'::tray_status end,
                   case when position <= greatest((select trays from logged) - (select harvested from existing), 0)
                        then now() end
            from numbered
            """);
        ensure.Parameters
            .AddTyped("batch_id", NpgsqlDbType.Uuid, batchId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("tray_count", NpgsqlDbType.Integer, traysInBatch)
            .AddTyped("batch_number", NpgsqlDbType.Varchar, batchNumber);
        await ensure.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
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
    public IReadOnlyList<Guid>? TrayIds { get; init; }
    public IReadOnlyList<decimal>? TrayYieldsGrams { get; init; }

    /// <summary>
    /// Culls the trays this harvest leaves growing and closes the batch. Without
    /// it a partial harvest leaves the batch harvesting.
    /// </summary>
    public bool CloseBatch { get; init; }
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
    string? Notes,
    string? BatchStatus = null,
    int? TraysRemaining = null,
    DateTimeOffset? CorrectedAt = null,
    decimal? OriginalGrossYieldGrams = null,
    string? CorrectionReason = null,
    Guid? FacilityId = null,
    Guid? CropId = null,
    decimal? GramsPacked = null);

public sealed record CorrectHarvestRequest
{
    public decimal GrossYieldGrams { get; init; }
    public decimal CullWasteGrams { get; init; }
    public string? Reason { get; init; }
}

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
