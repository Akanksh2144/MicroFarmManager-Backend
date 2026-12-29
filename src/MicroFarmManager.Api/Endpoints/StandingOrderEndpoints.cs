using System.Security.Claims;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// A customer's repeating order. Dispatch of a sales order happens in the web app
/// through the normal order endpoint, then the next date is moved forward here.
/// Sowing batches from auto_generate_batches is intentionally not done.
/// </summary>
public static class StandingOrderEndpoints
{
    private static readonly HashSet<string> Cadences = new(StringComparer.Ordinal) { "weekly", "biweekly", "monthly" };

    private static readonly HashSet<string> Statuses = new(StringComparer.Ordinal) { "active", "paused" };

    private const int MaxLines = 50;

    public static IEndpointRouteBuilder MapStandingOrderEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/standing-orders").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", async (
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var orders = await db.StandingOrders
                .AsNoTracking()
                .OrderBy(order => order.NextDeliveryDate)
                .ThenBy(order => order.Id)
                .Take(200)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            var lines = await LinesForAsync(db, orders.Select(order => order.Id).ToArray(), cancellationToken).ConfigureAwait(false);
            var names = await CustomerNamesAsync(db, orders.Select(order => order.CustomerId).Distinct().ToArray(), cancellationToken).ConfigureAwait(false);
            return Results.Ok(orders.Select(order => StandingOrderResponse.From(order, lines[order.Id], names)).ToList());
        })
        .WithName("ListStandingOrders")
        .RequirePermission("orders:view");

        group.MapPost("/", async (
            UpsertStandingOrderRequest request,
            ClaimsPrincipal user,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            var error = await ValidateAsync(db, request, cancellationToken).ConfigureAwait(false);
            if (error is not null)
            {
                return error;
            }

            var order = new StandingOrderRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = tenant.FarmId.Value,
                CustomerId = request.CustomerId,
                Cadence = request.Cadence,
                DeliveryDays = request.DeliveryDays,
                WindowLabel = BlankToNull(request.WindowLabel),
                Status = string.IsNullOrWhiteSpace(request.Status) ? "active" : request.Status,
                NextDeliveryDate = request.NextDeliveryDate,
                AutoGenerateBatches = request.AutoGenerateBatches,
                CreatedByUserId = OrganizationAuthorization.CallerId(user),
            };
            db.StandingOrders.Add(order);
            var lines = AddLines(db, tenant.FarmId.Value, order.Id, request.Lines);

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Created($"/api/v1/standing-orders/{order.Id}", StandingOrderResponse.From(order, lines)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("CreateStandingOrder")
        .RequirePermission("orders:create")
        .WithIdempotency();

        group.MapPatch("/{id:guid}", async (
            Guid id,
            UpsertStandingOrderRequest request,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            var order = await db.StandingOrders
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);
            if (order is null)
            {
                return Results.NotFound();
            }

            var error = await ValidateAsync(db, request, cancellationToken).ConfigureAwait(false);
            if (error is not null)
            {
                return error;
            }

            order.CustomerId = request.CustomerId;
            order.Cadence = request.Cadence;
            order.DeliveryDays = request.DeliveryDays;
            order.WindowLabel = BlankToNull(request.WindowLabel);
            order.Status = string.IsNullOrWhiteSpace(request.Status) ? order.Status : request.Status;
            order.NextDeliveryDate = request.NextDeliveryDate;
            order.AutoGenerateBatches = request.AutoGenerateBatches;

            var existing = await db.StandingOrderLines
                .Where(line => line.StandingOrderId == order.Id)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            db.StandingOrderLines.RemoveRange(existing);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            var lines = AddLines(db, tenant.FarmId.Value, order.Id, request.Lines);

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Ok(StandingOrderResponse.From(order, lines)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("UpdateStandingOrder")
        .RequirePermission("orders:edit");

        group.MapDelete("/{id:guid}", async (
            Guid id,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var order = await db.StandingOrders
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);
            if (order is null)
            {
                return Results.NotFound();
            }

            db.StandingOrders.Remove(order);
            return await EndpointHelpers.SaveAsync(db, Results.NoContent, cancellationToken).ConfigureAwait(false);
        })
        .WithName("DeleteStandingOrder")
        .RequirePermission("orders:edit");

        return app;
    }

    private static async Task<IResult?> ValidateAsync(
        MicroFarmDbContext db,
        UpsertStandingOrderRequest request,
        CancellationToken cancellationToken)
    {
        if (request.CustomerId == Guid.Empty)
        {
            return EndpointHelpers.Invalid(nameof(request.CustomerId), "Customer is required.");
        }

        if (!Cadences.Contains(request.Cadence))
        {
            return EndpointHelpers.Invalid(nameof(request.Cadence), "Cadence must be weekly, biweekly, or monthly.");
        }

        if (!string.IsNullOrWhiteSpace(request.Status) && !Statuses.Contains(request.Status))
        {
            return EndpointHelpers.Invalid(nameof(request.Status), "Status must be active or paused.");
        }

        if (request.DeliveryDays is not { Length: > 0 and <= 7 })
        {
            return EndpointHelpers.Invalid(nameof(request.DeliveryDays), "Pick at least one delivery day.");
        }

        if (request.NextDeliveryDate == default)
        {
            return EndpointHelpers.Invalid(nameof(request.NextDeliveryDate), "Next delivery date is required.");
        }

        if (request.Lines is not { Count: > 0 })
        {
            return EndpointHelpers.Invalid(nameof(request.Lines), "A standing order needs at least one item.");
        }

        if (request.Lines.Count > MaxLines)
        {
            return EndpointHelpers.Invalid(nameof(request.Lines), $"A standing order can have at most {MaxLines} items.");
        }

        var customerExists = await db.Customers
            .AsNoTracking()
            .AnyAsync(customer => customer.Id == request.CustomerId, cancellationToken)
            .ConfigureAwait(false);
        if (!customerExists)
        {
            return EndpointHelpers.Invalid(nameof(request.CustomerId), "Customer not found.");
        }

        for (var i = 0; i < request.Lines.Count; i++)
        {
            var line = request.Lines[i];
            if (string.IsNullOrWhiteSpace(line.Description))
            {
                return EndpointHelpers.Invalid($"Lines[{i}].Description", "Each item needs a name.");
            }

            if (line.Quantity <= 0)
            {
                return EndpointHelpers.Invalid($"Lines[{i}].Quantity", "Quantity must be greater than zero.");
            }

            if (line.UnitPrice < 0)
            {
                return EndpointHelpers.Invalid($"Lines[{i}].UnitPrice", "Price cannot be negative.");
            }
        }

        return null;
    }

    private static List<StandingOrderLineRecord> AddLines(
        MicroFarmDbContext db,
        Guid organizationId,
        Guid standingOrderId,
        IReadOnlyList<StandingOrderLineRequest> requests)
    {
        var lines = new List<StandingOrderLineRecord>(requests.Count);
        for (short i = 0; i < requests.Count; i++)
        {
            var request = requests[i];
            var line = new StandingOrderLineRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = organizationId,
                StandingOrderId = standingOrderId,
                ProductId = request.ProductId is { } product && product != Guid.Empty ? product : null,
                Description = request.Description.Trim(),
                Quantity = Math.Round(request.Quantity, 2),
                Unit = string.IsNullOrWhiteSpace(request.Unit) ? "each" : request.Unit.Trim(),
                UnitPrice = Math.Round(request.UnitPrice, 2),
                Position = i,
            };
            lines.Add(line);
        }

        db.StandingOrderLines.AddRange(lines);
        return lines;
    }

    private static async Task<ILookup<Guid, StandingOrderLineRecord>> LinesForAsync(
        MicroFarmDbContext db,
        Guid[] orderIds,
        CancellationToken cancellationToken)
    {
        var lines = await db.StandingOrderLines
            .AsNoTracking()
            .Where(line => orderIds.Contains(line.StandingOrderId))
            .OrderBy(line => line.Position)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return lines.ToLookup(line => line.StandingOrderId);
    }

    private static async Task<Dictionary<Guid, string>> CustomerNamesAsync(
        MicroFarmDbContext db,
        Guid[] customerIds,
        CancellationToken cancellationToken) =>
        await db.Customers
            .AsNoTracking()
            .Where(customer => customerIds.Contains(customer.Id))
            .ToDictionaryAsync(customer => customer.Id, customer => customer.Name, cancellationToken)
            .ConfigureAwait(false);

    private static string? BlankToNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed record StandingOrderLineRequest
{
    public Guid? ProductId { get; init; }

    public string Description { get; init; } = string.Empty;

    public decimal Quantity { get; init; }

    public string Unit { get; init; } = string.Empty;

    public decimal UnitPrice { get; init; }
}

public sealed record UpsertStandingOrderRequest
{
    public Guid CustomerId { get; init; }

    public string Cadence { get; init; } = string.Empty;

    public string[] DeliveryDays { get; init; } = [];

    public string? WindowLabel { get; init; }

    public string? Status { get; init; }

    public DateOnly NextDeliveryDate { get; init; }

    public bool AutoGenerateBatches { get; init; }

    public List<StandingOrderLineRequest> Lines { get; init; } = [];
}

public sealed record StandingOrderLineResponse(
    Guid Id,
    Guid? ProductId,
    string Description,
    decimal Quantity,
    string Unit,
    decimal UnitPrice);

public sealed record StandingOrderResponse(
    Guid Id,
    Guid CustomerId,
    string CustomerName,
    string Cadence,
    string[] DeliveryDays,
    string? WindowLabel,
    string Status,
    DateOnly NextDeliveryDate,
    bool AutoGenerateBatches,
    IReadOnlyList<StandingOrderLineResponse> Lines,
    DateTimeOffset CreatedAt)
{
    public static StandingOrderResponse From(
        StandingOrderRecord order,
        IEnumerable<StandingOrderLineRecord> lines,
        IReadOnlyDictionary<Guid, string>? names = null) => new(
        order.Id,
        order.CustomerId,
        names is not null && names.TryGetValue(order.CustomerId, out var name) ? name : string.Empty,
        order.Cadence,
        order.DeliveryDays,
        order.WindowLabel,
        order.Status,
        order.NextDeliveryDate,
        order.AutoGenerateBatches,
        lines.Select(line => new StandingOrderLineResponse(
            line.Id,
            line.ProductId,
            line.Description,
            line.Quantity,
            line.Unit,
            line.UnitPrice)).ToList(),
        order.CreatedAt == default ? DateTimeOffset.UtcNow : order.CreatedAt);
}
