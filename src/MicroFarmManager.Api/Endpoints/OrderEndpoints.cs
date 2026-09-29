using System.Security.Claims;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using MicroFarmManager.Api.Security;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Sales Orders and Order Lines management.
/// Supports order creation, lifecycle transitions, and demand input for planning.
/// </summary>
public static class OrderEndpoints
{
    public static IEndpointRouteBuilder MapOrderEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/orders").RequireAuthorization();

        group.MapGet("/", async (
            [FromServices] MicroFarmDbContext db,
            string? status,
            string? fulfillmentStatus,
            string? paymentStatus,
            Guid? customerId,
            Guid? facilityId,
            DateOnly? deliveryDateFrom,
            DateOnly? deliveryDateTo,
            CancellationToken cancellationToken) =>
        {
            var query = db.SalesOrders.AsNoTracking();

            if (!string.IsNullOrWhiteSpace(status))
            {
                if (!PgEnum.TryParse<SalesOrderStatus>(status, out var parsedStatus))
                {
                    return EndpointHelpers.Invalid(
                        nameof(status),
                        $"Unknown status. Expected one of: {string.Join(", ", PgEnum.Labels<SalesOrderStatus>())}.");
                }
                query = query.Where(o => o.Status == parsedStatus);
            }

            if (!string.IsNullOrWhiteSpace(fulfillmentStatus))
            {
                if (!PgEnum.TryParse<OrderFulfillmentStatus>(fulfillmentStatus, out var parsedFulfillment))
                {
                    return EndpointHelpers.Invalid(
                        nameof(fulfillmentStatus),
                        $"Unknown fulfillment status. Expected one of: {string.Join(", ", PgEnum.Labels<OrderFulfillmentStatus>())}.");
                }
                query = query.Where(o => o.FulfillmentStatus == parsedFulfillment);
            }

            if (!string.IsNullOrWhiteSpace(paymentStatus))
            {
                if (!PgEnum.TryParse<OrderPaymentStatus>(paymentStatus, out var parsedPayment))
                {
                    return EndpointHelpers.Invalid(
                        nameof(paymentStatus),
                        $"Unknown payment status. Expected one of: {string.Join(", ", PgEnum.Labels<OrderPaymentStatus>())}.");
                }
                query = query.Where(o => o.PaymentStatus == parsedPayment);
            }

            if (customerId is { } cust)
            {
                query = query.Where(o => o.CustomerId == cust);
            }

            if (facilityId is { } fac)
            {
                query = query.Where(o => o.FacilityId == fac);
            }

            if (deliveryDateFrom.HasValue)
            {
                query = query.Where(o => o.TargetDeliveryDate >= deliveryDateFrom.Value);
            }

            if (deliveryDateTo.HasValue)
            {
                query = query.Where(o => o.TargetDeliveryDate <= deliveryDateTo.Value);
            }

            var orders = await query
                .OrderBy(o => o.TargetDeliveryDate)
                .ThenByDescending(o => o.CreatedAt)
                .Take(200)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            // Fetch customer names in one pass
            var customerIds = orders.Select(o => o.CustomerId).Distinct().ToList();
            var customerNames = await db.Customers
                .AsNoTracking()
                .Where(c => customerIds.Contains(c.Id))
                .ToDictionaryAsync(c => c.Id, c => c.Name, cancellationToken)
                .ConfigureAwait(false);

            var responses = orders.Select(order => OrderSummaryResponse.From(
                order,
                customerNames.GetValueOrDefault(order.CustomerId, "Unknown Customer"))).ToList();

            return Results.Ok(responses);
        })
        .WithName("ListOrders");

        group.MapGet("/{id:guid}", async (
            Guid id,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var order = await db.SalesOrders
                .AsNoTracking()
                .FirstOrDefaultAsync(o => o.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (order is null)
            {
                return Results.NotFound();
            }

            var customer = await db.Customers
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == order.CustomerId, cancellationToken)
                .ConfigureAwait(false);

            var lines = await db.SalesOrderLines
                .AsNoTracking()
                .Where(l => l.SalesOrderId == id)
                .OrderBy(l => l.LineNumber)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            return Results.Ok(OrderDetailResponse.From(order, customer?.Name ?? "Unknown Customer", lines));
        })
        .WithName("GetOrder");

        group.MapPost("/", async (
            CreateOrderRequest request,
            ClaimsPrincipal user,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            if (request.CustomerId == Guid.Empty)
            {
                return EndpointHelpers.Invalid(nameof(request.CustomerId), "Customer is required.");
            }

            var customer = await db.Customers
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == request.CustomerId, cancellationToken)
                .ConfigureAwait(false);

            if (customer is null)
            {
                return EndpointHelpers.Invalid(nameof(request.CustomerId), "Customer not found.");
            }

            var facilityId = request.FacilityId;
            if (facilityId == Guid.Empty)
            {
                var defaultFacility = await db.Facilities
                    .AsNoTracking()
                    .Where(f => f.OrganizationId == tenant.FarmId.Value)
                    .Select(f => (Guid?)f.Id)
                    .FirstOrDefaultAsync(cancellationToken)
                    .ConfigureAwait(false);

                if (defaultFacility.HasValue && defaultFacility.Value != Guid.Empty)
                {
                    facilityId = defaultFacility.Value;
                }
                else
                {
                    return EndpointHelpers.Invalid(nameof(request.FacilityId), "Facility is required.");
                }
            }
            else
            {
                var facilityExists = await db.Facilities
                    .AsNoTracking()
                    .AnyAsync(f => f.Id == facilityId, cancellationToken)
                    .ConfigureAwait(false);

                if (!facilityExists)
                {
                    return EndpointHelpers.Invalid(nameof(request.FacilityId), "Facility not found.");
                }
            }

            var targetDeliveryDate = request.TargetDeliveryDate == default
                ? DateOnly.FromDateTime(DateTime.UtcNow.AddDays(7))
                : request.TargetDeliveryDate;

            var orderNumber = string.IsNullOrWhiteSpace(request.OrderNumber)
                ? $"so-{targetDeliveryDate:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..4]}"
                : request.OrderNumber.Trim().ToLowerInvariant();

            var currency = string.IsNullOrWhiteSpace(request.Currency) ? customer.Currency : request.Currency.Trim().ToUpperInvariant();
            var recipientName = string.IsNullOrWhiteSpace(request.DeliveryRecipientName)
                ? (customer.ContactName ?? customer.Name)
                : request.DeliveryRecipientName.Trim();

            var address1 = string.IsNullOrWhiteSpace(request.DeliveryAddressLine1)
                ? customer.DeliveryAddressLine1
                : request.DeliveryAddressLine1.Trim();
            var address2 = request.DeliveryAddressLine2 ?? customer.DeliveryAddressLine2;
            var city = string.IsNullOrWhiteSpace(request.DeliveryCity)
                ? customer.DeliveryCity
                : request.DeliveryCity.Trim();
            var state = request.DeliveryStateProvince ?? customer.DeliveryStateProvince;
            var postal = string.IsNullOrWhiteSpace(request.DeliveryPostalCode)
                ? customer.DeliveryPostalCode
                : request.DeliveryPostalCode.Trim();
            var country = string.IsNullOrWhiteSpace(request.DeliveryCountry)
                ? customer.DeliveryCountry
                : request.DeliveryCountry.Trim().ToUpperInvariant();

            Guid.TryParse(user.FindFirstValue("sub"), out var userId);

            var initialStatus = SalesOrderStatus.Draft;
            if (!string.IsNullOrWhiteSpace(request.Status))
            {
                if (PgEnum.TryParse<SalesOrderStatus>(request.Status, out var requestedStatus))
                {
                    initialStatus = requestedStatus;
                }
            }

            var orderId = Guid.NewGuid();
            var lineRecords = new List<SalesOrderLineRecord>();
            decimal subtotalSum = 0m;
            decimal discountSum = 0m;
            decimal taxSum = 0m;

            for (short i = 0; i < request.Lines.Count; i++)
            {
                var lineReq = request.Lines[i];
                if (lineReq.QuantityOrdered <= 0)
                {
                    return EndpointHelpers.Invalid($"Lines[{i}].QuantityOrdered", "Quantity must be greater than zero.");
                }

                if (string.IsNullOrWhiteSpace(lineReq.ProductName))
                {
                    return EndpointHelpers.Invalid($"Lines[{i}].ProductName", "Product name is required.");
                }

                var lineBase = Math.Round(lineReq.QuantityOrdered * lineReq.UnitPrice, 2, MidpointRounding.AwayFromZero);
                var lineDiscount = lineReq.DiscountPercent > 0
                    ? Math.Round(lineBase * (lineReq.DiscountPercent / 100m), 2, MidpointRounding.AwayFromZero)
                    : 0m;
                var lineSubtotal = lineBase - lineDiscount;
                var lineTax = lineReq.TaxRatePercent > 0
                    ? Math.Round(lineSubtotal * (lineReq.TaxRatePercent / 100m), 2, MidpointRounding.AwayFromZero)
                    : 0m;
                var lineTotal = lineSubtotal + lineTax;

                subtotalSum += lineBase;
                discountSum += lineDiscount;
                taxSum += lineTax;

                lineRecords.Add(new SalesOrderLineRecord
                {
                    Id = Guid.NewGuid(),
                    OrganizationId = tenant.FarmId.Value,
                    SalesOrderId = orderId,
                    ProductId = lineReq.ProductId,
                    LineNumber = (short)(i + 1),
                    ProductName = lineReq.ProductName.Trim(),
                    ProductSku = lineReq.ProductSku?.Trim() ?? string.Empty,
                    QuantityOrdered = lineReq.QuantityOrdered,
                    QuantityAllocated = 0,
                    QuantityFulfilled = 0,
                    UnitPrice = lineReq.UnitPrice,
                    TaxRatePercent = lineReq.TaxRatePercent,
                    DiscountPercent = lineReq.DiscountPercent,
                    LineSubtotal = lineSubtotal,
                    LineTax = lineTax,
                    LineTotal = lineTotal,
                    Notes = lineReq.Notes?.Trim(),
                    UpdatedByUserId = userId != Guid.Empty ? userId : null,
                });
            }

            var order = new SalesOrderRecord
            {
                Id = orderId,
                OrganizationId = tenant.FarmId.Value,
                FacilityId = facilityId,
                CustomerId = request.CustomerId,
                OrderNumber = orderNumber,
                Status = initialStatus,
                FulfillmentStatus = OrderFulfillmentStatus.Unfulfilled,
                PaymentStatus = OrderPaymentStatus.Pending,
                OrderDate = DateOnly.FromDateTime(DateTime.UtcNow),
                TargetDeliveryDate = targetDeliveryDate,
                DeliveryRouteCode = request.DeliveryRouteCode ?? customer.DeliveryRouteCode,
                Currency = currency,
                SubtotalAmount = subtotalSum,
                DiscountAmount = discountSum,
                TaxAmount = taxSum,
                TotalAmount = subtotalSum - discountSum + taxSum,
                DeliveryRecipientName = recipientName,
                DeliveryPhone = request.DeliveryPhone ?? customer.Phone,
                DeliveryEmail = request.DeliveryEmail ?? customer.Email,
                DeliveryAddressLine1 = address1,
                DeliveryAddressLine2 = address2,
                DeliveryCity = city,
                DeliveryStateProvince = state,
                DeliveryPostalCode = postal,
                DeliveryCountry = country.Length == 2 ? country : "US",
                DeliveryInstructions = request.DeliveryInstructions ?? customer.DeliveryInstructions,
                CustomerNotes = request.CustomerNotes?.Trim(),
                InternalNotes = request.InternalNotes?.Trim(),
                UpdatedByUserId = userId != Guid.Empty ? userId : null,
            };

            db.SalesOrders.Add(order);
            db.SalesOrderLines.AddRange(lineRecords);

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Created($"/api/v1/orders/{order.Id}", OrderDetailResponse.From(order, customer.Name, lineRecords)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("CreateOrder")
        .RequirePermission("orders:create");

        group.MapPatch("/{id:guid}", async (
            Guid id,
            UpdateOrderRequest request,
            ClaimsPrincipal user,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var order = await db.SalesOrders
                .FirstOrDefaultAsync(o => o.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (order is null)
            {
                return Results.NotFound();
            }

            if (order.Status is SalesOrderStatus.Delivered or SalesOrderStatus.Cancelled)
            {
                return Results.Problem(
                    title: "Order cannot be modified",
                    detail: $"An order in '{PgEnum.Label(order.Status)}' status cannot be edited.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            if (request.TargetDeliveryDate.HasValue) order.TargetDeliveryDate = request.TargetDeliveryDate.Value;
            if (request.DeliveryRouteCode is not null) order.DeliveryRouteCode = request.DeliveryRouteCode.Trim();
            if (request.DeliveryRecipientName is not null) order.DeliveryRecipientName = request.DeliveryRecipientName.Trim();
            if (request.DeliveryPhone is not null) order.DeliveryPhone = request.DeliveryPhone.Trim();
            if (request.DeliveryEmail is not null) order.DeliveryEmail = request.DeliveryEmail.Trim();
            if (request.DeliveryAddressLine1 is not null) order.DeliveryAddressLine1 = request.DeliveryAddressLine1.Trim();
            if (request.DeliveryAddressLine2 is not null) order.DeliveryAddressLine2 = request.DeliveryAddressLine2.Trim();
            if (request.DeliveryCity is not null) order.DeliveryCity = request.DeliveryCity.Trim();
            if (request.DeliveryStateProvince is not null) order.DeliveryStateProvince = request.DeliveryStateProvince.Trim();
            if (request.DeliveryPostalCode is not null) order.DeliveryPostalCode = request.DeliveryPostalCode.Trim();
            if (request.DeliveryInstructions is not null) order.DeliveryInstructions = request.DeliveryInstructions.Trim();
            if (request.CustomerNotes is not null) order.CustomerNotes = request.CustomerNotes.Trim();
            if (request.InternalNotes is not null) order.InternalNotes = request.InternalNotes.Trim();

            if (Guid.TryParse(user.FindFirstValue("sub"), out var userId) && userId != Guid.Empty)
            {
                order.UpdatedByUserId = userId;
            }

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Ok(OrderSummaryResponse.From(order, string.Empty)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("UpdateOrder")
        .RequirePermission("orders:edit");

        group.MapPost("/{id:guid}/status", async (
            Guid id,
            UpdateOrderStatusRequest request,
            ClaimsPrincipal user,
            [FromServices] MicroFarmDbContext db,
            [FromServices] IPermissionChecker permissionChecker,
            CancellationToken cancellationToken) =>
        {
            var order = await db.SalesOrders
                .FirstOrDefaultAsync(o => o.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (order is null)
            {
                return Results.NotFound();
            }

            if (!PgEnum.TryParse<SalesOrderStatus>(request.Status, out var targetStatus))
            {
                return EndpointHelpers.Invalid(
                    nameof(request.Status),
                    $"Unknown status. Expected one of: {string.Join(", ", PgEnum.Labels<SalesOrderStatus>())}.");
            }

            var requiredPermission = RequiredPermissionForStatus(targetStatus);
            if (!await permissionChecker.HasPermissionAsync(requiredPermission, cancellationToken).ConfigureAwait(false))
            {
                return PermissionAuthorizationExtensions.PermissionDenied(requiredPermission);
            }

            if (!IsAllowedOrderTransition(order.Status, targetStatus))
            {
                return Results.Problem(
                    title: "Invalid order status transition",
                    detail: $"Cannot move order from '{PgEnum.Label(order.Status)}' to '{PgEnum.Label(targetStatus)}'.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            order.Status = targetStatus;

            if (targetStatus == SalesOrderStatus.Delivered)
            {
                order.ActualDeliveryDate = DateOnly.FromDateTime(DateTime.UtcNow);
                order.FulfillmentStatus = OrderFulfillmentStatus.Fulfilled;
            }
            else if (targetStatus == SalesOrderStatus.Cancelled)
            {
                order.FulfillmentStatus = OrderFulfillmentStatus.Cancelled;
            }

            if (Guid.TryParse(user.FindFirstValue("sub"), out var userId) && userId != Guid.Empty)
            {
                order.UpdatedByUserId = userId;
            }

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Ok(OrderSummaryResponse.From(order, string.Empty)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("UpdateOrderStatus")
        .RequirePermission("orders:edit", "orders:fulfill");

        group.MapPost("/{id:guid}/cancel", async (
            Guid id,
            ClaimsPrincipal user,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var order = await db.SalesOrders
                .FirstOrDefaultAsync(o => o.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (order is null)
            {
                return Results.NotFound();
            }

            if (order.Status == SalesOrderStatus.Delivered)
            {
                return Results.Problem(
                    title: "Cannot cancel delivered order",
                    detail: "Delivered orders cannot be cancelled.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            order.Status = SalesOrderStatus.Cancelled;
            order.FulfillmentStatus = OrderFulfillmentStatus.Cancelled;

            if (Guid.TryParse(user.FindFirstValue("sub"), out var userId) && userId != Guid.Empty)
            {
                order.UpdatedByUserId = userId;
            }

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Ok(OrderSummaryResponse.From(order, string.Empty)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("CancelOrder")
        .RequirePermission("orders:edit");

        return app;
    }

    /// <summary>
    /// Floor staff move orders through packing and delivery; commercial changes
    /// (confirming or cancelling) stay with whoever edits orders.
    /// </summary>
    public static string RequiredPermissionForStatus(SalesOrderStatus target) => target switch
    {
        SalesOrderStatus.InPreparation
            or SalesOrderStatus.Packed
            or SalesOrderStatus.OutForDelivery
            or SalesOrderStatus.Delivered => "orders:fulfill",
        _ => "orders:edit",
    };

    private static bool IsAllowedOrderTransition(SalesOrderStatus current, SalesOrderStatus target) => (current, target) switch
    {
        (SalesOrderStatus.Draft, SalesOrderStatus.Confirmed) => true,
        (SalesOrderStatus.Draft, SalesOrderStatus.Cancelled) => true,
        (SalesOrderStatus.Confirmed, SalesOrderStatus.InPreparation) => true,
        (SalesOrderStatus.Confirmed, SalesOrderStatus.Cancelled) => true,
        (SalesOrderStatus.InPreparation, SalesOrderStatus.Packed) => true,
        (SalesOrderStatus.InPreparation, SalesOrderStatus.Cancelled) => true,
        (SalesOrderStatus.Packed, SalesOrderStatus.OutForDelivery) => true,
        (SalesOrderStatus.Packed, SalesOrderStatus.Delivered) => true,
        (SalesOrderStatus.Packed, SalesOrderStatus.Cancelled) => true,
        (SalesOrderStatus.OutForDelivery, SalesOrderStatus.Delivered) => true,
        (SalesOrderStatus.OutForDelivery, SalesOrderStatus.Cancelled) => true,
        _ => false,
    };
}

public sealed record CreateOrderLineItem
{
    public Guid ProductId { get; init; }
    public string ProductName { get; init; } = string.Empty;
    public string? ProductSku { get; init; }
    public int QuantityOrdered { get; init; }
    public decimal UnitPrice { get; init; }
    public decimal TaxRatePercent { get; init; }
    public decimal DiscountPercent { get; init; }
    public string? Notes { get; init; }
}

public sealed record CreateOrderRequest
{
    public Guid CustomerId { get; init; }
    public Guid FacilityId { get; init; }
    public string? OrderNumber { get; init; }
    public string? Status { get; init; }
    public DateOnly TargetDeliveryDate { get; init; }
    public string? Currency { get; init; }
    public string? DeliveryRouteCode { get; init; }
    public string? DeliveryRecipientName { get; init; }
    public string? DeliveryPhone { get; init; }
    public string? DeliveryEmail { get; init; }
    public string? DeliveryAddressLine1 { get; init; }
    public string? DeliveryAddressLine2 { get; init; }
    public string? DeliveryCity { get; init; }
    public string? DeliveryStateProvince { get; init; }
    public string? DeliveryPostalCode { get; init; }
    public string? DeliveryCountry { get; init; }
    public string? DeliveryInstructions { get; init; }
    public string? CustomerNotes { get; init; }
    public string? InternalNotes { get; init; }
    public List<CreateOrderLineItem> Lines { get; init; } = [];
}

public sealed record UpdateOrderRequest
{
    public DateOnly? TargetDeliveryDate { get; init; }
    public string? DeliveryRouteCode { get; init; }
    public string? DeliveryRecipientName { get; init; }
    public string? DeliveryPhone { get; init; }
    public string? DeliveryEmail { get; init; }
    public string? DeliveryAddressLine1 { get; init; }
    public string? DeliveryAddressLine2 { get; init; }
    public string? DeliveryCity { get; init; }
    public string? DeliveryStateProvince { get; init; }
    public string? DeliveryPostalCode { get; init; }
    public string? DeliveryInstructions { get; init; }
    public string? CustomerNotes { get; init; }
    public string? InternalNotes { get; init; }
}

public sealed record UpdateOrderStatusRequest
{
    public string Status { get; init; } = string.Empty;
}

public sealed record OrderSummaryResponse(
    Guid Id,
    string OrderNumber,
    Guid CustomerId,
    string CustomerName,
    Guid FacilityId,
    string Status,
    string FulfillmentStatus,
    string PaymentStatus,
    DateOnly OrderDate,
    DateOnly TargetDeliveryDate,
    DateOnly? ActualDeliveryDate,
    string Currency,
    decimal SubtotalAmount,
    decimal DiscountAmount,
    decimal TaxAmount,
    decimal TotalAmount,
    string? DeliveryRouteCode,
    string DeliveryRecipientName,
    string DeliveryCity,
    DateTimeOffset CreatedAt)
{
    public static OrderSummaryResponse From(SalesOrderRecord record, string customerName) => new(
        record.Id,
        record.OrderNumber,
        record.CustomerId,
        customerName,
        record.FacilityId,
        PgEnum.Label(record.Status),
        PgEnum.Label(record.FulfillmentStatus),
        PgEnum.Label(record.PaymentStatus),
        record.OrderDate,
        record.TargetDeliveryDate,
        record.ActualDeliveryDate,
        record.Currency.Trim(),
        record.SubtotalAmount,
        record.DiscountAmount,
        record.TaxAmount,
        record.TotalAmount,
        record.DeliveryRouteCode,
        record.DeliveryRecipientName,
        record.DeliveryCity,
        record.CreatedAt);
}

public sealed record OrderLineResponse(
    Guid Id,
    short LineNumber,
    Guid ProductId,
    string ProductName,
    string ProductSku,
    int QuantityOrdered,
    int QuantityAllocated,
    int QuantityFulfilled,
    decimal UnitPrice,
    decimal TaxRatePercent,
    decimal DiscountPercent,
    decimal? LineSubtotal,
    decimal? LineTax,
    decimal? LineTotal,
    string? Notes)
{
    public static OrderLineResponse From(SalesOrderLineRecord record) => new(
        record.Id,
        record.LineNumber,
        record.ProductId,
        record.ProductName,
        record.ProductSku,
        record.QuantityOrdered,
        record.QuantityAllocated,
        record.QuantityFulfilled,
        record.UnitPrice,
        record.TaxRatePercent,
        record.DiscountPercent,
        record.LineSubtotal,
        record.LineTax,
        record.LineTotal,
        record.Notes);
}

public sealed record OrderDetailResponse(
    Guid Id,
    string OrderNumber,
    Guid CustomerId,
    string CustomerName,
    Guid FacilityId,
    string Status,
    string FulfillmentStatus,
    string PaymentStatus,
    DateOnly OrderDate,
    DateOnly TargetDeliveryDate,
    DateOnly? ActualDeliveryDate,
    string Currency,
    decimal SubtotalAmount,
    decimal DiscountAmount,
    decimal TaxAmount,
    decimal TotalAmount,
    string? DeliveryRouteCode,
    string DeliveryRecipientName,
    string? DeliveryPhone,
    string? DeliveryEmail,
    string DeliveryAddressLine1,
    string? DeliveryAddressLine2,
    string DeliveryCity,
    string? DeliveryStateProvince,
    string DeliveryPostalCode,
    string DeliveryCountry,
    string? DeliveryInstructions,
    string? CustomerNotes,
    string? InternalNotes,
    IReadOnlyList<OrderLineResponse> Lines,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static OrderDetailResponse From(
        SalesOrderRecord record,
        string customerName,
        IEnumerable<SalesOrderLineRecord> lines) => new(
        record.Id,
        record.OrderNumber,
        record.CustomerId,
        customerName,
        record.FacilityId,
        PgEnum.Label(record.Status),
        PgEnum.Label(record.FulfillmentStatus),
        PgEnum.Label(record.PaymentStatus),
        record.OrderDate,
        record.TargetDeliveryDate,
        record.ActualDeliveryDate,
        record.Currency.Trim(),
        record.SubtotalAmount,
        record.DiscountAmount,
        record.TaxAmount,
        record.TotalAmount,
        record.DeliveryRouteCode,
        record.DeliveryRecipientName,
        record.DeliveryPhone,
        record.DeliveryEmail,
        record.DeliveryAddressLine1,
        record.DeliveryAddressLine2,
        record.DeliveryCity,
        record.DeliveryStateProvince,
        record.DeliveryPostalCode,
        record.DeliveryCountry,
        record.DeliveryInstructions,
        record.CustomerNotes,
        record.InternalNotes,
        lines.Select(OrderLineResponse.From).ToList(),
        record.CreatedAt,
        record.UpdatedAt);
}
