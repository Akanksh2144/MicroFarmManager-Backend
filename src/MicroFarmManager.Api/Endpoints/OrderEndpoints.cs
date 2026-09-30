using System.Security.Claims;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Sales Orders and Order Lines management.
/// Supports order creation, lifecycle transitions, and demand input for planning.
/// </summary>
public static partial class OrderEndpoints
{
    private const int MaxOrderLines = 500;
    private const int DefaultListLimit = 200;
    private const int MaxListLimit = 500;

    private static readonly string[] OrderListSorts = ["-targetDeliveryDate", "targetDeliveryDate", "-createdAt", "createdAt"];

    public static IEndpointRouteBuilder MapOrderEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/orders").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", async (
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            string? status,
            string? fulfillmentStatus,
            string? paymentStatus,
            Guid? customerId,
            Guid? facilityId,
            [FromQuery(Name = "from")] DateOnly? fromDate,
            [FromQuery(Name = "to")] DateOnly? toDate,
            DateOnly? deliveryDateFrom,
            DateOnly? deliveryDateTo,
            int? limit,
            string? sort,
            CancellationToken cancellationToken) =>
        {
            var query = db.SalesOrders.AsNoTracking();

            var sortKey = string.IsNullOrWhiteSpace(sort) ? "-targetDeliveryDate" : sort.Trim();
            if (!OrderListSorts.Contains(sortKey))
            {
                return EndpointHelpers.Invalid(nameof(sort), $"Unknown sort. Expected one of: {string.Join(", ", OrderListSorts)}.");
            }

            var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
            if (facilityId is { } requestedFacility)
            {
                if (!scope.Allows(requestedFacility))
                {
                    return FacilityAccess.Denied();
                }
            }
            else if (!scope.AllFacilities)
            {
                var allowed = scope.FacilityIds;
                query = query.Where(o => allowed.Contains(o.FacilityId));
            }

            if (limit is <= 0)
            {
                return EndpointHelpers.Invalid(nameof(limit), $"Limit must be between 1 and {MaxListLimit}.");
            }

            var take = Math.Min(limit ?? DefaultListLimit, MaxListLimit);
            var deliveryFrom = fromDate ?? deliveryDateFrom;
            var deliveryTo = toDate ?? deliveryDateTo;
            if (deliveryFrom > deliveryTo)
            {
                return EndpointHelpers.Invalid("from", "'from' must be on or before 'to'.");
            }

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

            if (deliveryFrom is { } lower)
            {
                query = query.Where(o => o.TargetDeliveryDate >= lower);
            }

            if (deliveryTo is { } upper)
            {
                query = query.Where(o => o.TargetDeliveryDate <= upper);
            }

            var sorted = sortKey switch
            {
                "targetDeliveryDate" => query.OrderBy(o => o.TargetDeliveryDate).ThenBy(o => o.CreatedAt),
                "createdAt" => query.OrderBy(o => o.CreatedAt),
                "-createdAt" => query.OrderByDescending(o => o.CreatedAt),
                _ => query.OrderByDescending(o => o.TargetDeliveryDate).ThenByDescending(o => o.CreatedAt),
            };

            var orders = await sorted
                .Take(take)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var customerIds = orders.Select(o => o.CustomerId).Distinct().ToList();
            var customerNames = await db.Customers
                .AsNoTracking()
                .Where(c => customerIds.Contains(c.Id))
                .ToDictionaryAsync(c => c.Id, c => c.Name, cancellationToken)
                .ConfigureAwait(false);

            var orderIds = orders.Select(o => o.Id).ToList();
            var lineCounts = await db.SalesOrderLines
                .AsNoTracking()
                .Where(l => orderIds.Contains(l.SalesOrderId))
                .GroupBy(l => l.SalesOrderId)
                .Select(g => new { OrderId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.OrderId, x => x.Count, cancellationToken)
                .ConfigureAwait(false);

            var responses = orders.Select(order => OrderSummaryResponse.From(
                order,
                customerNames.GetValueOrDefault(order.CustomerId, "Unknown Customer"),
                lineCounts.GetValueOrDefault(order.Id))).ToList();

            return Results.Ok(responses);
        })
        .WithName("ListOrders")
        .RequirePermission("orders:view");

        group.MapGet("/{id:guid}", async (
            Guid id,
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var order = await db.SalesOrders
                .AsNoTracking()
                .FirstOrDefaultAsync(o => o.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (order is null || !(await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false)).Allows(order.FacilityId))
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
        .WithName("GetOrder")
        .RequirePermission("orders:view");

        group.MapPost("/", async (
            CreateOrderRequest request,
            ClaimsPrincipal user,
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            CancellationToken cancellationToken) =>
        {
            if (request.CustomerId == Guid.Empty)
            {
                return EndpointHelpers.Invalid(nameof(request.CustomerId), "Customer is required.");
            }

            var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
            var (facilityId, facilityError) = await DefaultFacility
                .ResolveAsync(db, scope, request.FacilityId, nameof(request.FacilityId), cancellationToken)
                .ConfigureAwait(false);
            if (facilityError is not null)
            {
                return facilityError;
            }

            var customer = await db.Customers
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == request.CustomerId, cancellationToken)
                .ConfigureAwait(false);

            if (customer is null)
            {
                return EndpointHelpers.Invalid(nameof(request.CustomerId), "Customer not found.");
            }

            if (request.Lines.Count == 0)
            {
                return EndpointHelpers.Invalid(nameof(request.Lines), "An order needs at least one line.");
            }

            if (request.Lines.Count > MaxOrderLines)
            {
                return EndpointHelpers.Invalid(nameof(request.Lines), $"An order can have at most {MaxOrderLines} lines.");
            }

            var targetDeliveryDate = request.TargetDeliveryDate == default
                ? DateOnly.FromDateTime(DateTime.UtcNow.AddDays(7))
                : request.TargetDeliveryDate;

            var orderNumber = string.IsNullOrWhiteSpace(request.OrderNumber)
                ? $"so-{targetDeliveryDate:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..4]}"
                : request.OrderNumber.Trim().ToLowerInvariant();

            var currency = string.IsNullOrWhiteSpace(request.Currency) ? customer.Currency.Trim() : request.Currency.Trim().ToUpperInvariant();
            if (!CurrencyPattern().IsMatch(currency))
            {
                return EndpointHelpers.Invalid(nameof(request.Currency), "Currency must be a 3-letter ISO code.");
            }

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
                if (!PgEnum.TryParse<SalesOrderStatus>(request.Status, out var requestedStatus)
                    || requestedStatus is not (SalesOrderStatus.Draft or SalesOrderStatus.Confirmed))
                {
                    return EndpointHelpers.Invalid(nameof(request.Status), "New orders must start as draft or confirmed.");
                }

                initialStatus = requestedStatus;
            }

            var orgId = tenant.FarmId.Value;
            var productIds = request.Lines.Select(l => l.ProductId).Distinct().ToArray();
            var products = (await db.Database
                    .SqlQuery<ProductPricingRow>($"""
                        select id as "Id", name as "Name", sku as "Sku", unit_price as "UnitPrice",
                               tax_rate_percent as "TaxRatePercent", currency::text as "Currency", is_active as "IsActive"
                        from public.products
                        where organization_id = {orgId} and id = any({productIds})
                        """)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false))
                .ToDictionary(p => p.Id, p => p.ToPricing());
            var canOverridePrice = await permissions.HasAnyPermissionAsync(["orders:edit"], cancellationToken);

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

                if (lineReq.DiscountPercent is < 0 or > 100)
                {
                    return EndpointHelpers.Invalid($"Lines[{i}].DiscountPercent", "Discount must be between 0 and 100.");
                }

                var pricing = OrderLinePricing.Resolve(lineReq, products.GetValueOrDefault(lineReq.ProductId), currency, canOverridePrice);
                if (pricing.Forbidden)
                {
                    return Results.Problem(title: "Forbidden", detail: pricing.Error, statusCode: StatusCodes.Status403Forbidden);
                }

                if (pricing.Line is not { } priced)
                {
                    return EndpointHelpers.Invalid($"Lines[{i}].ProductId", pricing.Error!);
                }

                var lineBase = Math.Round(lineReq.QuantityOrdered * priced.UnitPrice, 2, MidpointRounding.AwayFromZero);
                var lineDiscount = lineReq.DiscountPercent > 0
                    ? Math.Round(lineBase * (lineReq.DiscountPercent / 100m), 2, MidpointRounding.AwayFromZero)
                    : 0m;
                var lineSubtotal = lineBase - lineDiscount;
                var lineTax = priced.TaxRatePercent > 0
                    ? Math.Round(lineSubtotal * (priced.TaxRatePercent / 100m), 2, MidpointRounding.AwayFromZero)
                    : 0m;
                var lineTotal = lineSubtotal + lineTax;

                subtotalSum += lineBase;
                discountSum += lineDiscount;
                taxSum += lineTax;

                lineRecords.Add(new SalesOrderLineRecord
                {
                    Id = Guid.NewGuid(),
                    OrganizationId = orgId,
                    SalesOrderId = orderId,
                    ProductId = lineReq.ProductId,
                    LineNumber = (short)(i + 1),
                    ProductName = priced.ProductName,
                    ProductSku = priced.ProductSku,
                    QuantityOrdered = lineReq.QuantityOrdered,
                    QuantityAllocated = 0,
                    QuantityFulfilled = 0,
                    UnitPrice = priced.UnitPrice,
                    TaxRatePercent = priced.TaxRatePercent,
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
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var order = await db.SalesOrders
                .FirstOrDefaultAsync(o => o.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (order is null || !(await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false)).Allows(order.FacilityId))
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

            if (ValidateOrderUpdate(request, order.OrderDate) is { } invalid)
            {
                return invalid;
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
            if (request.DeliveryCountry is not null) order.DeliveryCountry = request.DeliveryCountry.Trim().ToUpperInvariant();
            if (request.DeliveryInstructions is not null) order.DeliveryInstructions = request.DeliveryInstructions.Trim();
            if (request.CustomerNotes is not null) order.CustomerNotes = request.CustomerNotes.Trim();
            if (request.InternalNotes is not null) order.InternalNotes = request.InternalNotes.Trim();

            if (Guid.TryParse(user.FindFirstValue("sub"), out var userId) && userId != Guid.Empty)
            {
                order.UpdatedByUserId = userId;
            }

            var saved = await EndpointHelpers.SaveAsync(db, () => Results.Ok(), cancellationToken).ConfigureAwait(false);
            return saved is Ok ? await OrderSummaryAsync(db, id, cancellationToken).ConfigureAwait(false) : saved;
        })
        .WithName("UpdateOrder")
        .RequirePermission("orders:edit");

        group.MapDelete("/{id:guid}", async (
            Guid id,
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            var orgId = tenant.FarmId.Value;
            var order = await db.SalesOrders
                .AsNoTracking()
                .FirstOrDefaultAsync(o => o.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (order is null || !(await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false)).Allows(order.FacilityId))
            {
                return Results.NotFound();
            }

            if (order.Status != SalesOrderStatus.Draft)
            {
                return Results.Problem(
                    title: "Order cannot be deleted",
                    detail: $"Only draft orders can be deleted; this order is '{PgEnum.Label(order.Status)}'. Cancel it instead.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            try
            {
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                var lockedStatus = await db.Database
                    .SqlQuery<string>($"select status::text as \"Value\" from public.sales_orders where id = {id} and organization_id = {orgId} for update")
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (lockedStatus is not ["draft"])
                {
                    return Results.Problem(
                        title: "Order changed",
                        detail: "The order is no longer a draft. Reload and try again.",
                        statusCode: StatusCodes.Status409Conflict);
                }

                if (await db.SalesOrderAllocations.AnyAsync(a => a.SalesOrderId == id, cancellationToken).ConfigureAwait(false))
                {
                    return Results.Problem(
                        title: "Order cannot be deleted",
                        detail: "Stock is allocated to this order. Cancel the order to release its allocations.",
                        statusCode: StatusCodes.Status409Conflict);
                }

                await db.SalesOrderLines.Where(l => l.SalesOrderId == id).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
                await db.SalesOrders.Where(o => o.Id == id).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (PostgresException postgres)
            {
                return EndpointHelpers.DatabaseProblem(postgres);
            }

            realtime.Publish(orgId, "order.deleted", new { orderId = id, orderNumber = order.OrderNumber });
            return Results.NoContent();
        })
        .WithName("DeleteOrder")
        .RequirePermission("orders:edit");

        group.MapPost("/{id:guid}/status", async (
            Guid id,
            UpdateOrderStatusRequest request,
            ClaimsPrincipal user,
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            [FromServices] IPermissionChecker permissions,
            CancellationToken cancellationToken) =>
        {
            if (OrganizationAuthorization.CallerId(user) is not { } userId)
            {
                return Results.Unauthorized();
            }

            var order = await db.SalesOrders
                .AsNoTracking()
                .FirstOrDefaultAsync(o => o.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (order is null || !(await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false)).Allows(order.FacilityId))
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
            if (!await permissions.HasPermissionAsync(requiredPermission, cancellationToken).ConfigureAwait(false))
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

            if (targetStatus == SalesOrderStatus.Cancelled)
            {
                return await CancelViaDatabaseAsync(db, dataSource, tenant.FarmId.Value, userId, id, request.Reason, cancellationToken).ConfigureAwait(false);
            }

            if (targetStatus == SalesOrderStatus.Delivered)
            {
                var delivered = await DeliverViaDatabaseAsync(
                    dataSource, tenant.FarmId.Value, userId, id, PgEnum.Label(order.Status), request.Reason, cancellationToken).ConfigureAwait(false);
                return delivered is Ok ? await OrderSummaryAsync(db, id, cancellationToken).ConfigureAwait(false) : delivered;
            }

            var currentStatus = order.Status;
            var now = DateTimeOffset.UtcNow;
            var updated = await db.SalesOrders
                .Where(o => o.Id == id && o.Status == currentStatus)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(o => o.Status, targetStatus)
                    .SetProperty(o => o.UpdatedByUserId, (Guid?)userId)
                    .SetProperty(o => o.UpdatedAt, now), cancellationToken)
                .ConfigureAwait(false);

            if (updated == 0)
            {
                return Results.Problem(
                    title: "Order changed",
                    detail: "The order status changed while this request was in flight. Reload and try again.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            return await OrderSummaryAsync(db, id, cancellationToken).ConfigureAwait(false);
        })
        .WithName("UpdateOrderStatus")
        .RequirePermission("orders:edit", "orders:fulfill")
        .WithIdempotency();

        group.MapPost("/{id:guid}/cancel", async (
            Guid id,
            CancelOrderRequest? request,
            ClaimsPrincipal user,
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            if (OrganizationAuthorization.CallerId(user) is not { } userId)
            {
                return Results.Unauthorized();
            }

            var facilityId = await db.SalesOrders
                .Where(o => o.Id == id)
                .Select(o => (Guid?)o.FacilityId)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            if (facilityId is null || !(await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false)).Allows(facilityId.Value))
            {
                return Results.NotFound();
            }

            return await CancelViaDatabaseAsync(db, dataSource, tenant.FarmId.Value, userId, id, request?.Reason, cancellationToken).ConfigureAwait(false);
        })
        .WithName("CancelOrder")
        .RequirePermission("orders:edit");

        return app;
    }

    /// <summary>
    /// cancel_sales_order releases every open reservation, deletes the
    /// allocations and cancels the order in one locked transaction.
    /// </summary>
    private static async Task<IResult> CancelViaDatabaseAsync(
        MicroFarmDbContext db,
        NpgsqlDataSource dataSource,
        Guid orgId,
        Guid userId,
        Guid orderId,
        string? reason,
        CancellationToken cancellationToken)
    {
        var result = await EndpointHelpers.CallFunctionAsync(
            dataSource,
            userId,
            "select public.cancel_sales_order(@org_id, @order_id, @reason)",
            p =>
            {
                p.AddWithValue("org_id", orgId);
                p.AddWithValue("order_id", orderId);
                p.AddWithValue("reason", string.IsNullOrWhiteSpace(reason) ? DBNull.Value : reason.Trim());
            },
            _ => Results.Ok(),
            cancellationToken).ConfigureAwait(false);

        return result is Ok ? await OrderSummaryAsync(db, orderId, cancellationToken).ConfigureAwait(false) : result;
    }

    /// <summary>
    /// Delivers under the order row lock that allocate_sales_order_line also
    /// takes: reserved stock is consumed by fulfill_sales_order, stock shipped
    /// through packaged-stock dispatch counts as fulfilled, and an order that
    /// no stock has left for cannot be delivered.
    /// </summary>
    internal static async Task<IResult> DeliverViaDatabaseAsync(
        NpgsqlDataSource dataSource,
        Guid orgId,
        Guid userId,
        Guid orderId,
        string expectedStatus,
        string? notes,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using (var identity = new NpgsqlCommand("select set_config('request.jwt.claim.sub', @sub, true)", connection, transaction))
            {
                identity.Parameters.AddWithValue("sub", userId.ToString());
                await identity.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            string? lockedStatus;
            await using (var lockOrder = new NpgsqlCommand(
                "select status::text from public.sales_orders where id = @id and organization_id = @org_id for update",
                connection, transaction))
            {
                lockOrder.Parameters.AddWithValue("id", orderId);
                lockOrder.Parameters.AddWithValue("org_id", orgId);
                lockedStatus = await lockOrder.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
            }

            if (lockedStatus != expectedStatus)
            {
                return Results.Problem(
                    title: "Order changed",
                    detail: "The order status changed while this request was in flight. Reload and try again.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            bool hasAllocations;
            bool hasDispatches;
            await using (var check = new NpgsqlCommand(
                """
                select
                    exists (select 1 from public.sales_order_allocations where sales_order_id = @id and organization_id = @org_id),
                    exists (select 1 from public.packaged_stock_transactions
                            where sales_order_id = @id and organization_id = @org_id and transaction_type = 'order_fulfillment')
                """, connection, transaction))
            {
                check.Parameters.AddWithValue("id", orderId);
                check.Parameters.AddWithValue("org_id", orgId);
                await using var reader = await check.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                hasAllocations = reader.GetBoolean(0);
                hasDispatches = reader.GetBoolean(1);
            }

            var sql = hasAllocations
                ? "select public.fulfill_sales_order(@org_id, @id, @notes)"
                : hasDispatches
                    ? """
                      update public.sales_orders
                      set status = 'delivered', fulfillment_status = 'fulfilled', actual_delivery_date = current_date,
                          updated_by_user_id = @user_id, updated_at = now()
                      where id = @id and organization_id = @org_id
                      """
                    : null;

            if (sql is null)
            {
                return Results.Problem(
                    title: "Nothing to deliver",
                    detail: "Allocate or dispatch stock to this order before marking it delivered.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            await using (var deliver = new NpgsqlCommand(sql, connection, transaction))
            {
                deliver.Parameters.AddWithValue("org_id", orgId);
                deliver.Parameters.AddWithValue("id", orderId);
                deliver.Parameters.AddWithValue("user_id", userId);
                deliver.Parameters.AddWithValue("notes", NpgsqlTypes.NpgsqlDbType.Text, string.IsNullOrWhiteSpace(notes) ? DBNull.Value : notes.Trim());
                await deliver.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var stamp = new NpgsqlCommand(
                "update public.sales_orders set delivered_at = now(), delivered_by_user_id = @user_id where id = @id and organization_id = @org_id",
                connection, transaction))
            {
                stamp.Parameters.AddWithValue("org_id", orgId);
                stamp.Parameters.AddWithValue("id", orderId);
                stamp.Parameters.AddWithValue("user_id", userId);
                await stamp.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return Results.Ok();
        }
        catch (PostgresException postgres)
        {
            return EndpointHelpers.DatabaseProblem(postgres);
        }
    }

    private static async Task<IResult> OrderSummaryAsync(MicroFarmDbContext db, Guid orderId, CancellationToken cancellationToken)
    {
        var order = await db.SalesOrders
            .AsNoTracking()
            .FirstAsync(o => o.Id == orderId, cancellationToken)
            .ConfigureAwait(false);
        var customerName = await db.Customers
            .Where(c => c.Id == order.CustomerId)
            .Select(c => c.Name)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        var lineCount = await db.SalesOrderLines
            .CountAsync(l => l.SalesOrderId == orderId, cancellationToken)
            .ConfigureAwait(false);

        return Results.Ok(OrderSummaryResponse.From(order, customerName ?? string.Empty, lineCount));
    }

    [GeneratedRegex("^[A-Z]{3}$")]
    private static partial Regex CurrencyPattern();

    private static IResult? ValidateOrderUpdate(UpdateOrderRequest request, DateOnly orderDate)
    {
        if (request.TargetDeliveryDate is { } target && target < orderDate)
        {
            return EndpointHelpers.Invalid(nameof(request.TargetDeliveryDate), "Delivery date cannot be before the order date.");
        }

        (string Field, string? Value, int Max, bool Required)[] fields =
        [
            (nameof(request.DeliveryRouteCode), request.DeliveryRouteCode, 50, false),
            (nameof(request.DeliveryRecipientName), request.DeliveryRecipientName, 150, true),
            (nameof(request.DeliveryPhone), request.DeliveryPhone, 50, false),
            (nameof(request.DeliveryEmail), request.DeliveryEmail, 255, false),
            (nameof(request.DeliveryAddressLine1), request.DeliveryAddressLine1, 255, true),
            (nameof(request.DeliveryAddressLine2), request.DeliveryAddressLine2, 255, false),
            (nameof(request.DeliveryCity), request.DeliveryCity, 100, true),
            (nameof(request.DeliveryStateProvince), request.DeliveryStateProvince, 100, false),
            (nameof(request.DeliveryPostalCode), request.DeliveryPostalCode, 20, true),
            (nameof(request.DeliveryCountry), request.DeliveryCountry, 2, true),
        ];

        foreach (var (field, value, max, required) in fields)
        {
            if (value is null)
            {
                continue;
            }

            var trimmed = value.Trim();
            if (required && trimmed.Length == 0)
            {
                return EndpointHelpers.Invalid(field, "This field cannot be blank.");
            }

            if (trimmed.Length > max)
            {
                return EndpointHelpers.Invalid(field, $"Must be at most {max} characters.");
            }
        }

        if (request.DeliveryEmail is { } email
            && email.Trim().Length > 0
            && !System.Net.Mail.MailAddress.TryCreate(email.Trim(), out _))
        {
            return EndpointHelpers.Invalid(nameof(request.DeliveryEmail), "Enter a valid email address.");
        }

        return null;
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
    public int QuantityOrdered { get; init; }
    public decimal? UnitPrice { get; init; }
    public decimal? TaxRatePercent { get; init; }
    public decimal DiscountPercent { get; init; }
    public string? Notes { get; init; }
}

public sealed record ProductPricing(Guid Id, string Name, string Sku, decimal UnitPrice, decimal TaxRatePercent, string Currency, bool IsActive);

public sealed record PricedOrderLine(string ProductName, string ProductSku, decimal UnitPrice, decimal TaxRatePercent);

public sealed record OrderLinePricingResult(PricedOrderLine? Line, string? Error, bool Forbidden = false);

/// <summary>
/// Name, SKU, unit price and tax rate come from the product. A unit price or
/// tax rate that differs from the product is an override and needs orders:edit;
/// a product priced in another currency always needs an explicit price.
/// </summary>
public static class OrderLinePricing
{
    public static OrderLinePricingResult Resolve(CreateOrderLineItem line, ProductPricing? product, string orderCurrency, bool canOverride)
    {
        if (product is null)
        {
            return new(null, "Product not found.");
        }

        if (!product.IsActive)
        {
            return new(null, $"Product '{product.Name}' is inactive.");
        }

        if (line.UnitPrice is < 0)
        {
            return new(null, "Unit price cannot be negative.");
        }

        if (line.TaxRatePercent is < 0 or > 100)
        {
            return new(null, "Tax rate must be between 0 and 100.");
        }

        var sameCurrency = string.Equals(product.Currency.Trim(), orderCurrency.Trim(), StringComparison.OrdinalIgnoreCase);
        if (!sameCurrency && line.UnitPrice is null)
        {
            return new(null, $"Product '{product.Name}' is priced in {product.Currency.Trim()}; send a unitPrice in {orderCurrency}.");
        }

        var unitPrice = line.UnitPrice ?? product.UnitPrice;
        var taxRate = line.TaxRatePercent ?? product.TaxRatePercent;
        var overridden = !sameCurrency || unitPrice != product.UnitPrice || taxRate != product.TaxRatePercent;
        if (overridden && !canOverride)
        {
            return new(null, "Overriding the product price or tax rate requires the orders:edit permission.", Forbidden: true);
        }

        return new(new PricedOrderLine(product.Name.Trim(), product.Sku.Trim(), unitPrice, taxRate), null);
    }
}

internal sealed class ProductPricingRow
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Sku { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public decimal TaxRatePercent { get; set; }
    public string Currency { get; set; } = string.Empty;
    public bool IsActive { get; set; }

    public ProductPricing ToPricing() => new(Id, Name, Sku, UnitPrice, TaxRatePercent, Currency, IsActive);
}

public sealed record CreateOrderRequest
{
    public Guid CustomerId { get; init; }
    public Guid? FacilityId { get; init; }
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
    public string? DeliveryCountry { get; init; }
    public string? DeliveryInstructions { get; init; }
    public string? CustomerNotes { get; init; }
    public string? InternalNotes { get; init; }
}

public sealed record UpdateOrderStatusRequest
{
    public string Status { get; init; } = string.Empty;
    public string? Reason { get; init; }
}

public sealed record CancelOrderRequest
{
    public string? Reason { get; init; }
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
    DateTimeOffset CreatedAt,
    int LineCount)
{
    public static OrderSummaryResponse From(SalesOrderRecord record, string customerName, int lineCount = 0) => new(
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
        record.CreatedAt,
        lineCount);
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
