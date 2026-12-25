using System.Security.Claims;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Extra trays or cut weight held aside from a real batch. A status change
/// records where the lot went. It does not create a sales order.
/// </summary>
public static class SurplusEndpoints
{
    private static readonly HashSet<string> Kinds = new(StringComparer.Ordinal) { "live_tray", "cut_weight" };

    private static readonly HashSet<string> Statuses = new(StringComparer.Ordinal)
    {
        "available", "spot_order", "farmers_market", "chef_sample",
    };

    private static readonly HashSet<BatchStatus> EligibleBatches = new()
    {
        BatchStatus.Soaking,
        BatchStatus.Germinating,
        BatchStatus.Growing,
        BatchStatus.Harvesting,
        BatchStatus.Completed,
    };

    public static IEndpointRouteBuilder MapSurplusEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/surplus-lots").RequireAuthorization().RequireActiveMember().RequireModule(Modules.Farm);

        group.MapGet("/", async (
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
            var lots = await db.SurplusLots
                .AsNoTracking()
                .OrderByDescending(lot => lot.CreatedAt)
                .ThenBy(lot => lot.Id)
                .Take(500)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            if (!scope.AllFacilities)
            {
                lots = lots.Where(lot => scope.Allows(lot.FacilityId)).ToList();
            }

            var batchIds = lots.Select(lot => lot.BatchId).Distinct().ToArray();
            var batches = await db.Batches
                .AsNoTracking()
                .Where(batch => batchIds.Contains(batch.Id))
                .ToDictionaryAsync(batch => batch.Id, cancellationToken)
                .ConfigureAwait(false);

            return Results.Ok(lots.Select(lot => SurplusLotResponse.From(lot, batches.GetValueOrDefault(lot.BatchId))).ToList());
        })
        .WithName("ListSurplusLots")
        .RequirePermission("inventory:view");

        group.MapPost("/", async (
            CreateSurplusLotRequest request,
            ClaimsPrincipal user,
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            if (!Kinds.Contains(request.Kind))
            {
                return EndpointHelpers.Invalid(nameof(request.Kind), "Kind must be live_tray or cut_weight.");
            }

            if (request.Quantity <= 0)
            {
                return EndpointHelpers.Invalid(nameof(request.Quantity), "Quantity must be greater than zero.");
            }

            var batch = await db.Batches
                .AsNoTracking()
                .FirstOrDefaultAsync(record => record.Id == request.BatchId, cancellationToken)
                .ConfigureAwait(false);
            if (batch is null)
            {
                return EndpointHelpers.Invalid(nameof(request.BatchId), "Pick a batch that exists.");
            }

            var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
            if (!scope.Allows(batch.FacilityId))
            {
                return Results.NotFound();
            }

            if (!EligibleBatches.Contains(batch.Status))
            {
                return EndpointHelpers.Invalid(nameof(request.BatchId), "Pick a batch that is growing or already harvested.");
            }

            var lot = new SurplusLotRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = tenant.FarmId.Value,
                FacilityId = batch.FacilityId,
                BatchId = batch.Id,
                Kind = request.Kind,
                Quantity = Math.Round(request.Quantity, 2),
                Unit = request.Kind == "live_tray" ? "trays" : "kg",
                Location = string.IsNullOrWhiteSpace(request.Location) ? null : request.Location.Trim(),
                Status = "available",
                Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim(),
                CreatedByUserId = OrganizationAuthorization.CallerId(user),
            };
            db.SurplusLots.Add(lot);

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Created($"/api/v1/surplus-lots/{lot.Id}", SurplusLotResponse.From(lot, batch)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("CreateSurplusLot")
        .RequirePermission("inventory:adjust")
        .WithIdempotency();

        group.MapPatch("/{id:guid}", async (
            Guid id,
            UpdateSurplusLotRequest request,
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            if (!Statuses.Contains(request.Status))
            {
                return EndpointHelpers.Invalid(nameof(request.Status), "Unknown surplus status.");
            }

            var lot = await db.SurplusLots
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);
            if (lot is null)
            {
                return Results.NotFound();
            }

            var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
            if (!scope.Allows(lot.FacilityId))
            {
                return Results.NotFound();
            }

            lot.Status = request.Status;
            if (request.Note is not null)
            {
                lot.Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
            }

            var batch = await db.Batches
                .AsNoTracking()
                .FirstOrDefaultAsync(record => record.Id == lot.BatchId, cancellationToken)
                .ConfigureAwait(false);

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Ok(SurplusLotResponse.From(lot, batch)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("UpdateSurplusLot")
        .RequirePermission("inventory:adjust");

        return app;
    }
}

public sealed record CreateSurplusLotRequest
{
    public Guid BatchId { get; init; }

    public string Kind { get; init; } = string.Empty;

    public decimal Quantity { get; init; }

    public string? Location { get; init; }

    public string? Note { get; init; }
}

public sealed record UpdateSurplusLotRequest
{
    public string Status { get; init; } = string.Empty;

    public string? Note { get; init; }
}

public sealed record SurplusLotResponse(
    Guid Id,
    Guid BatchId,
    string? BatchNumber,
    string? CropName,
    string Kind,
    decimal Quantity,
    string Unit,
    string? Location,
    string Status,
    string? Note,
    DateTimeOffset CreatedAt)
{
    public static SurplusLotResponse From(SurplusLotRecord lot, BatchRecord? batch) => new(
        lot.Id,
        lot.BatchId,
        batch?.BatchNumber,
        batch?.CropName,
        lot.Kind,
        lot.Quantity,
        lot.Unit,
        lot.Location,
        lot.Status,
        lot.Note,
        lot.CreatedAt == default ? DateTimeOffset.UtcNow : lot.CreatedAt);
}
