using System.Security.Claims;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Orders;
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
    private const int MaxOpenListLimit = 2000;

    private static readonly string[] OrderListSorts = ["-targetDeliveryDate", "targetDeliveryDate", "-createdAt", "createdAt"];
    private static readonly string[] OrderListViews = ["all", "open"];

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
            string? view,
            CancellationToken cancellationToken) =>
        {
            var query = db.SalesOrders.AsNoTracking()
                .Where(o => o.SubscriptionDeliveryPurchaseId == null
                    && (o.InternalNotes == null || !o.InternalNotes.StartsWith(DeliveryImport.NotesPrefix)));

            var sortKey = string.IsNullOrWhiteSpace(sort) ? "-targetDeliveryDate" : sort.Trim();
            if (!OrderListSorts.Contains(sortKey))
            {
                return EndpointHelpers.Invalid(nameof(sort), $"Unknown sort. Expected one of: {string.Join(", ", OrderListSorts)}.");
            }

            var viewKey = string.IsNullOrWhiteSpace(view) ? "all" : view.Trim();
            if (!OrderListViews.Contains(viewKey))
            {
                return EndpointHelpers.Invalid(nameof(view), $"Unknown view. Expected one of: {string.Join(", ", OrderListViews)}.");
            }

            // Open: still to deliver, or delivered and still to be paid.
            if (viewKey == "open")
            {
                query = query.Where(o =>
                    !((o.AppScope == "branded" || o.AppScope == "shiso") && o.Status == SalesOrderStatus.Draft)
                    && ((o.Status != SalesOrderStatus.Delivered && o.Status != SalesOrderStatus.Cancelled)
                        || (o.Status == SalesOrderStatus.Delivered
                            && (o.PaymentStatus == OrderPaymentStatus.Pending || o.PaymentStatus == OrderPaymentStatus.PartiallyPaid))));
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

            var maxLimit = viewKey == "open" ? MaxOpenListLimit : MaxListLimit;
            if (limit is <= 0)
            {
                return EndpointHelpers.Invalid(nameof(limit), $"Limit must be between 1 and {maxLimit}.");
            }

            var take = Math.Min(limit ?? DefaultListLimit, maxLimit);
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

            var rows = await sorted
                .Take(take + 1)
                .Select(o => new
                {
                    Order = o,
                    CustomerName = db.Customers.Where(c => c.Id == o.CustomerId).Select(c => c.Name).FirstOrDefault(),
                    LineCount = db.SalesOrderLines.Count(l => l.SalesOrderId == o.Id && l.LineKind == SalesOrderLineKinds.Product),
                    SetAside = db.SalesOrderLines.Count(l => l.SalesOrderId == o.Id
                        && l.LineKind == SalesOrderLineKinds.Product
                        && l.QuantityAllocated >= l.QuantityOrdered),
                    DeliveryFee = db.SalesOrderLines
                        .Where(l => l.SalesOrderId == o.Id && l.LineKind == SalesOrderLineKinds.DeliveryFee)
                        .Sum(l => l.LineTotal ?? 0m),
                    Short = db.SalesOrderLines
                        .Where(l => l.SalesOrderId == o.Id
                            && l.QuantityAllocated < l.QuantityOrdered
                            && db.Products.Any(p => p.Id == l.ProductId && p.CountsStock))
                        .Sum(l => l.QuantityOrdered - l.QuantityAllocated),
                })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            rows = EndpointPaging.Truncate(http, rows, take);

            var channels = await OrderChannels.LoadAsync(db, rows.Select(row => row.Order.Id).ToList(), cancellationToken)
                .ConfigureAwait(false);
            var responses = rows.Select(row => OrderSummaryResponse.From(
                row.Order,
                row.CustomerName ?? "Unknown Customer",
                row.LineCount,
                row.DeliveryFee,
                row.SetAside) with
            {
                Channel = channels.GetValueOrDefault(row.Order.Id)?.Channel ?? OrderChannels.Farm,
                ExternalOrderName = channels.GetValueOrDefault(row.Order.Id)?.ExternalOrderName,
                UnitsShort = WaitsForStock(row.Order.Status) ? row.Short : 0,
            }).ToList();

            return Results.Ok(responses);
        })
        .WithName("ListOrders")
        .RequirePermission("orders:view");

        group.MapGet("/{id:guid}", async (
            Guid id,
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] IPermissionChecker permissions,
            CancellationToken cancellationToken) =>
        {
            var found = await db.SalesOrders
                .AsNoTracking()
                .Where(o => o.Id == id)
                .Select(o => new
                {
                    Order = o,
                    CustomerName = db.Customers.Where(c => c.Id == o.CustomerId).Select(c => c.Name).FirstOrDefault(),
                    Lines = db.SalesOrderLines.Where(l => l.SalesOrderId == o.Id).OrderBy(l => l.LineNumber).ToList(),
                    Counted = db.Products
                        .Where(p => p.CountsStock && db.SalesOrderLines.Any(l => l.SalesOrderId == o.Id && l.ProductId == p.Id))
                        .Select(p => p.Id)
                        .ToList(),
                })
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);

            if (found is null || !(await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false)).Allows(found.Order.FacilityId))
            {
                return Results.NotFound();
            }

            var extras = await LoadExtrasAsync(dataSource, found.Order.OrganizationId, id, cancellationToken).ConfigureAwait(false);
            var isBrand = !await permissions.IsModuleEnabledAsync(Modules.Farm, cancellationToken).ConfigureAwait(false);
            var canEdit = await permissions.HasPermissionAsync("orders:edit", cancellationToken).ConfigureAwait(false);
            var canFulfill = await permissions.HasPermissionAsync("orders:fulfill", cancellationToken).ConfigureAwait(false);
            var canRefund = await permissions.HasPermissionAsync("orders:refund", cancellationToken).ConfigureAwait(false);
            var canManageBills = await permissions.HasPermissionAsync("bills:manage", cancellationToken).ConfigureAwait(false);
            var bill = isBrand
                ? await LoadBillAsync(dataSource, found.Order.OrganizationId, id, canFulfill, canManageBills, cancellationToken).ConfigureAwait(false)
                : null;
            var shop = isBrand && found.Order.Channel == StorefrontProviders.Shopify
                ? await LoadShopAsync(dataSource, found.Order.OrganizationId, id, cancellationToken).ConfigureAwait(false)
                : null;
            var response = OrderDetailResponse.From(found.Order, found.CustomerName ?? "Unknown Customer", found.Lines, found.Counted);
            return Results.Ok(response with
            {
                Shop = shop,
                Channel = extras.Channel,
                ExternalOrderName = extras.ExternalOrderName,
                Proofs = extras.Proofs,
                Lines = response.Lines
                    .Select(line => line with { ImageUrl = line.ProductId is { } product ? extras.Photos.GetValueOrDefault(product) : null })
                    .ToList(),
                Step = extras.Step,
                PayBy = extras.PayBy,
                NeverPaid = extras.NeverPaid,
                DriverName = extras.DriverName,
                DriverId = extras.DriverId,
                CarriedBy = extras.CarriedBy,
                Delivery = extras.Delivery,
                Pos = extras.Pos,
                OtherState = isBrand ? extras.OtherState : null,
                History = extras.History,
                Actions = isBrand
                    ? ActionsFor(found.Order, extras, canEdit, canFulfill, found.Lines.Any(l => l.RefundedQuantity > 0))
                    : null,
                ItemsChange = isBrand ? extras.ItemsChange with { CanChange = canEdit && extras.ItemsChange.Locked is null } : null,
                Refund = isBrand ? extras.Refund with { CanRefund = canRefund && extras.Refund.Locked is null } : null,
                Bill = bill,
            });
        })
        .WithName("GetOrder")
        .RequirePermission("orders:view");

        group.MapGet("/customers", CustomerChoicesAsync).WithName("ListOrderCustomers").RequirePermission("orders:create");
        group.MapGet("/products", ProductChoicesAsync).WithName("ListOrderProducts").RequirePermission("orders:create");

        group.MapPost("/", async (
            CreateOrderRequest request,
            ClaimsPrincipal user,
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ShopifyStock shopStock,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            if (request.CustomerId == Guid.Empty)
            {
                return EndpointHelpers.Invalid(nameof(request.CustomerId), "Customer is required.");
            }

            if (BuyerBusiness.Check(request.BusinessName, request.BusinessGstNumber) is { } wrongBusiness)
            {
                return wrongBusiness;
            }

            var outlet = await OrderOutlets
                .LoadAsync(dataSource, tenant.FarmId.Value, request.CustomerId, request.CustomerLocationId, cancellationToken)
                .ConfigureAwait(false);
            if (request.CustomerLocationId is not null && outlet is not { Status: "active" or "pending" })
            {
                return EndpointHelpers.Invalid(nameof(request.CustomerLocationId), "Pick one of this customer's open outlets.");
            }

            var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
            var requestedFacility = request.FacilityId
                ?? (outlet?.ZoneFacilityId is { } zoneFacility && scope.Allows(zoneFacility) ? zoneFacility : null);
            var (facilityId, facilityError) = await DefaultFacility
                .ResolveAsync(db, scope, requestedFacility, nameof(request.FacilityId), cancellationToken)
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

            if (!customer.IsActive)
            {
                return EndpointHelpers.Invalid(nameof(request.CustomerId), $"Customer '{customer.Name}' is archived. Reactivate it before creating orders.");
            }

            if (request.Lines.Count == 0)
            {
                return EndpointHelpers.Invalid(nameof(request.Lines), "An order needs at least one line.");
            }

            if (request.Lines.Count > MaxOrderLines)
            {
                return EndpointHelpers.Invalid(nameof(request.Lines), $"An order can have at most {MaxOrderLines} lines.");
            }

            var today = await FarmCalendar.TodayAsync(db, facilityId, cancellationToken).ConfigureAwait(false);
            var targetDeliveryDate = request.TargetDeliveryDate == default
                ? today.AddDays(7)
                : request.TargetDeliveryDate;

            var currency = string.IsNullOrWhiteSpace(request.Currency) ? customer.Currency.Trim() : request.Currency.Trim().ToUpperInvariant();
            if (!CurrencyPattern().IsMatch(currency))
            {
                return EndpointHelpers.Invalid(nameof(request.Currency), "Currency must be a 3-letter ISO code.");
            }

            var site = outlet is { IsPrimary: false } ? outlet : null;
            var recipientName = string.IsNullOrWhiteSpace(request.DeliveryRecipientName)
                ? (site?.ContactName ?? customer.ContactName ?? customer.Name)
                : request.DeliveryRecipientName.Trim();

            var address1 = string.IsNullOrWhiteSpace(request.DeliveryAddressLine1)
                ? site?.AddressLine1 ?? customer.DeliveryAddressLine1
                : request.DeliveryAddressLine1.Trim();
            var address2 = request.DeliveryAddressLine2 ?? (site is null ? customer.DeliveryAddressLine2 : site.AddressLine2);
            var city = string.IsNullOrWhiteSpace(request.DeliveryCity)
                ? site?.City ?? customer.DeliveryCity
                : request.DeliveryCity.Trim();
            var state = request.DeliveryStateProvince ?? (site is null ? customer.DeliveryStateProvince : site.StateProvince);
            var postal = string.IsNullOrWhiteSpace(request.DeliveryPostalCode)
                ? site?.PostalCode ?? customer.DeliveryPostalCode
                : request.DeliveryPostalCode.Trim();
            var country = string.IsNullOrWhiteSpace(request.DeliveryCountry)
                ? site?.Country ?? customer.DeliveryCountry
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
            var canOverridePrice = await permissions.HasAnyPermissionAsync(["orders:edit"], cancellationToken);
            if (ValidateOrderMoney(request, canOverridePrice) is { } wrongMoney)
            {
                return wrongMoney;
            }

            var outstanding = outlet?.CreditLimit is null
                ? 0m
                : await OrderOutlets.OutstandingAsync(dataSource, orgId, request.CustomerId, outlet, cancellationToken).ConfigureAwait(false);
            var usualDiscount = request.DiscountPercent ?? outlet?.DefaultDiscount ?? customer.StandardDiscountPercent;
            var orderId = Guid.NewGuid();
            PricedOrder? placed = null;

            // A draft takes nothing yet.
            ShopTakeLine[] takes = initialStatus == SalesOrderStatus.Confirmed
                ? [.. request.Lines.Select(l => new ShopTakeLine(l.ProductId, l.QuantityOrdered, l.AcceptsShort))]
                : [];
            using var take = await shopStock.TakeAsync(orgId, orderId, takes, null, cancellationToken).ConfigureAwait(false);
            if (take.NotEnough is { } notEnough)
            {
                return NotEnoughLeft(notEnough);
            }

            var saved = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (connection, transaction) =>
            {
                var products = await OrderPlacement.ProductsAsync(
                    connection, transaction, orgId, request.Lines.Select(l => l.ProductId), today, cancellationToken).ConfigureAwait(false);
                var (error, items) = PriceLines(request.Lines, products, currency, usualDiscount, canOverridePrice);
                if (error is not null)
                {
                    return error;
                }

                DeliveryPromise? promise = null;
                if (request.Delivery is { } pick)
                {
                    var (refused, picked) = await DeliveryChoices.PickAsync(connection, transaction, orgId, postal, pick, cancellationToken).ConfigureAwait(false);
                    if (refused is not null)
                    {
                        return refused;
                    }

                    promise = picked;
                }

                var deliveryFee = request.DeliveryFee ?? promise?.Price(items!.Sum(i => i.Amounts.Shown)) ?? 0m;
                var gstType = deliveryFee > 0m ? await GstTypes.OfAsync(connection, transaction, orgId, cancellationToken).ConfigureAwait(false) : null;
                var priced = OrderPlacement.Total(items!, deliveryFee, gstType: gstType);
                if (request.ExpectedTotal is { } expected && expected != priced.Total)
                {
                    return TotalChanged(priced.Total);
                }

                placed = priced;
                // A free order, such as a sample, has nothing left to pay.
                var isFree = request.PaymentMethod is not null && priced.Total == 0m;
                return await OrderPlacement.SaveAsync(connection, transaction, new NewOrder
                {
                    Id = orderId,
                    OrganizationId = orgId,
                    FacilityId = facilityId,
                    CustomerId = request.CustomerId,
                    CustomerLocationId = outlet?.Id,
                    NumberPrefix = OrderNumbers.Farm,
                    Number = EndpointHelpers.TrimOrNull(request.OrderNumber)?.ToLowerInvariant(),
                    Channel = OrderSources.Staff,
                    Status = initialStatus,
                    PaymentStatus = isFree ? OrderPaymentStatus.Paid : OrderPaymentStatus.Pending,
                    PaymentMethod = request.PaymentMethod,
                    OrderDate = today,
                    DeliveryDate = promise?.Day ?? targetDeliveryDate,
                    Promise = promise,
                    RouteCode = request.DeliveryRouteCode ?? customer.DeliveryRouteCode,
                    Currency = currency,
                    Address = new OrderAddress(
                        recipientName,
                        request.DeliveryPhone ?? customer.Phone,
                        request.DeliveryEmail ?? customer.Email,
                        address1,
                        address2,
                        city,
                        state,
                        postal,
                        country.Length == 2 ? country : "US",
                        request.DeliveryInstructions ?? (site is null ? customer.DeliveryInstructions : site.Instructions)),
                    CustomerNotes = request.CustomerNotes?.Trim(),
                    InternalNotes = request.InternalNotes?.Trim(),
                    UserId = userId != Guid.Empty ? userId : null,
                    Business = BuyerBusiness.Tidy(request.BusinessGstNumber) is { } gstNumber
                        ? new BillBuyerBusiness(request.BusinessName!.Trim(), gstNumber)
                        : null,
                    ShopTake = take.RequestId,
                    Priced = priced,
                }, cancellationToken).ConfigureAwait(false) ?? Results.Ok();
            }, cancellationToken).ConfigureAwait(false);
            if (placed is null || !EndpointHelpers.IsSuccess(saved))
            {
                return saved;
            }

            take.IsSaved = true;
            PublishOrder(realtime, orgId, OrderCreated, orderId, facilityId);

            // The money is already in hand. If saving that fails, the order still stands and says it's due.
            var paymentFailed = false;
            if (request.PaymentMethod == "by_hand" && placed.Total > 0m)
            {
                var payment = new RecordPaymentRequest(placed.Total, request.PaidBy, request.PaymentReference, null);
                paymentFailed = await OrderPayments
                    .RecordAsync(dataSource, realtime, orgId, orderId, userId, payment, [PgEnum.Label(SalesOrderStatus.Confirmed)], cancellationToken)
                    .ConfigureAwait(false) is not Ok<OrderPaymentsResponse>;
            }

            // The order kept its stock as it was saved, so it is read back to say what it got.
            var order = await db.SalesOrders.AsNoTracking().FirstAsync(o => o.Id == orderId, cancellationToken).ConfigureAwait(false);
            var lines = await db.SalesOrderLines.AsNoTracking()
                .Where(l => l.SalesOrderId == orderId)
                .OrderBy(l => l.LineNumber)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            var counted = await CountedProductsAsync(db, orderId, cancellationToken).ConfigureAwait(false);
            var warnings = outlet is null ? [] : OrderOutlets.Warnings(outlet, targetDeliveryDate, placed.Total, outstanding, currency);
            return Results.Created(
                $"/api/v1/orders/{orderId}",
                OrderDetailResponse.From(order, customer.Name, lines, counted) with
                {
                    Warnings = warnings.Count > 0 ? warnings : null,
                    PaymentFailed = paymentFailed,
                });
        })
        .WithName("CreateOrder")
        .RequirePermission("orders:create")
        .WithIdempotency();

        group.MapPatch("/{id:guid}", async (
            Guid id,
            UpdateOrderRequest request,
            ClaimsPrincipal user,
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ILoggerFactory logs,
            [FromServices] IRealtimeEventService realtime,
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

            if ((ValidateOrderUpdate(request, order.OrderDate) ?? BuyerBusiness.Check(request.BusinessName, request.BusinessGstNumber)
                ?? await InvalidCarrierAsync(dataSource, order.OrganizationId, request.CarriedBy, request.RiderId, cancellationToken).ConfigureAwait(false)) is { } invalid)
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
            if (request.CourierName is not null) order.CourierName = EndpointHelpers.TrimOrNull(request.CourierName);
            if (request.TrackingNumber is not null) order.TrackingNumber = EndpointHelpers.TrimOrNull(request.TrackingNumber);
            if (request.TrackingUrl is not null) order.TrackingUrl = EndpointHelpers.TrimOrNull(request.TrackingUrl);
            if (request.CarriedBy is not null) order.CarriedBy = request.CarriedBy;
            if (request.RiderId is { } rider) order.AssignedDriverUserId = rider == Guid.Empty ? null : rider;
            if (request.BusinessName is not null || request.BusinessGstNumber is not null)
            {
                order.BillingName = EndpointHelpers.TrimOrNull(request.BusinessName);
                order.BillingTaxIdentifier = BuyerBusiness.Tidy(request.BusinessGstNumber);
            }

            if (Guid.TryParse(user.FindFirstValue("sub"), out var userId) && userId != Guid.Empty)
            {
                order.UpdatedByUserId = userId;
            }

            var saved = await EndpointHelpers.SaveAsync(db, () => Results.Ok(), cancellationToken).ConfigureAwait(false);
            if (saved is not Ok)
            {
                return saved;
            }

            // Who it's for or where it goes may be what its bill was waiting for, or what's wrong on it.
            var bill = await OrderBills.FollowAsync(
                dataSource, logs.CreateLogger("OrderBills"), order.OrganizationId, id, order.UpdatedByUserId).ConfigureAwait(false);
            PublishOrder(realtime, order.OrganizationId, OrderUpdated, id, order.FacilityId);
            return await OrderSummaryAsync(db, id, cancellationToken, bill).ConfigureAwait(false);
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

            realtime.Publish(orgId, "order.deleted", new { orderId = id, orderNumber = order.OrderNumber, facilityId = order.FacilityId });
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
            [FromServices] IInteraktWhatsApp whatsApp,
            [FromServices] IEmailSender email,
            [FromServices] ILoggerFactory logs,
            [FromServices] IRealtimeEventService realtime,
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

            // A brand that packs what it buys or makes has nothing to prepare first, so ready is one tap.
            var grows = await permissions.IsModuleEnabledAsync(Modules.Farm, cancellationToken).ConfigureAwait(false);
            var straightToPacked = !grows && (order.Status, targetStatus) is (SalesOrderStatus.Confirmed, SalesOrderStatus.Packed);
            if (!straightToPacked && !IsAllowedOrderTransition(order.Status, targetStatus))
            {
                return Results.Problem(
                    title: "Invalid order status transition",
                    detail: $"Cannot move order from '{PgEnum.Label(order.Status)}' to '{PgEnum.Label(targetStatus)}'.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            if (targetStatus == SalesOrderStatus.Cancelled)
            {
                return await CancelViaDatabaseAsync(
                    db, dataSource, realtime, logs, tenant.FarmId.Value, order.FacilityId, userId, id, request.Reason, itemsCameBack: false,
                    cancellationToken)
                    .ConfigureAwait(false);
            }

            // The customer may be paying right now. If they do, it confirms itself; if not, it lets its items go.
            if (!grows && order is { Status: SalesOrderStatus.Draft, AppScope: not null })
            {
                return Results.Problem(
                    title: "Waiting for payment",
                    detail: "The customer hasn't paid for this order yet. It moves on by itself when they do.",
                    statusCode: StatusCodes.Status409Conflict,
                    extensions: new Dictionary<string, object?> { ["code"] = "waiting_for_payment" });
            }

            var sending = targetStatus == SalesOrderStatus.OutForDelivery;
            if (sending && (InvalidCourier(request.CourierName, request.TrackingNumber, request.TrackingUrl)
                ?? await InvalidCarrierAsync(dataSource, tenant.FarmId.Value, request.CarriedBy, request.RiderId, cancellationToken).ConfigureAwait(false)) is { } invalidCourier)
            {
                return invalidCourier;
            }

            if (targetStatus == SalesOrderStatus.Delivered)
            {
                var orgId = tenant.FarmId.Value;
                var delivered = await DeliverViaDatabaseAsync(
                    dataSource, orgId, userId, id, PgEnum.Label(order.Status), request.Reason, cancellationToken).ConfigureAwait(false);
                if (delivered is not Ok)
                {
                    return delivered;
                }

                var deliveredBill = grows
                    ? null
                    : await OrderBills.FollowAsync(dataSource, logs.CreateLogger("OrderBills"), orgId, id, userId).ConfigureAwait(false);
                await MgmDeliveredWhatsApp.TryNotifyAsync(
                    whatsApp, email, dataSource, orgId, id, logs.CreateLogger("MgmDeliveredWhatsApp"), cancellationToken)
                    .ConfigureAwait(false);
                PublishOrder(realtime, orgId, OrderUpdated, id, order.FacilityId);
                return await OrderSummaryAsync(db, id, cancellationToken, deliveredBill).ConfigureAwait(false);
            }

            if (targetStatus == SalesOrderStatus.Packed && !grows)
            {
                if (request.PackAnyway)
                {
                    var found = await PackAnywayAsync(dataSource, tenant.FarmId.Value, userId, id, cancellationToken).ConfigureAwait(false);
                    if (found is not Ok)
                    {
                        return found;
                    }
                }
                else if (await ShortItemsAsync(dataSource, tenant.FarmId.Value, id, cancellationToken).ConfigureAwait(false) is { Count: > 0 } missing)
                {
                    return NotEnoughStock(missing);
                }
            }
            else if (targetStatus == SalesOrderStatus.Packed
                && !await HasStockForEveryItemAsync(dataSource, tenant.FarmId.Value, id, cancellationToken).ConfigureAwait(false))
            {
                return Results.Problem(
                    title: "Packs not set aside",
                    detail: "Set aside packs for every item before marking this order ready.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            var currentStatus = order.Status;
            var now = DateTimeOffset.UtcNow;
            var carriedBy = request.CarriedBy;
            var saysWho = request.RiderId is not null;
            var riderId = request.RiderId == Guid.Empty ? null : request.RiderId;
            var (courier, trackingNumber, trackingUrl) = (
                EndpointHelpers.TrimOrNull(request.CourierName),
                EndpointHelpers.TrimOrNull(request.TrackingNumber),
                EndpointHelpers.TrimOrNull(request.TrackingUrl));
            var updated = await db.SalesOrders
                .Where(o => o.Id == id && o.Status == currentStatus)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(o => o.Status, targetStatus)
                    .SetProperty(o => o.CourierName, o => sending ? courier : o.CourierName)
                    .SetProperty(o => o.TrackingNumber, o => sending ? trackingNumber : o.TrackingNumber)
                    .SetProperty(o => o.TrackingUrl, o => sending ? trackingUrl : o.TrackingUrl)
                    .SetProperty(o => o.CarriedBy, o => sending && carriedBy != null ? carriedBy : o.CarriedBy)
                    .SetProperty(o => o.AssignedDriverUserId, o => sending && saysWho ? riderId : o.AssignedDriverUserId)
                    .SetProperty(o => o.DeliveryStartedAt, o => sending && riderId != null ? now : o.DeliveryStartedAt)
                    .SetProperty(o => o.UpdatedByUserId, (Guid?)userId)
                    .SetProperty(o => o.UpdatedAt, now), cancellationToken)
                .ConfigureAwait(false);

            if (updated == 0)
            {
                return OrderChanged();
            }

            if (sending && !request.TellCustomer)
            {
                await DontTellCustomerAsync(dataSource, order.OrganizationId, id).ConfigureAwait(false);
            }

            // The step is saved, so the bill can't stop it. One that couldn't be made when it was packed is tried again.
            var bill = grows || targetStatus is not (SalesOrderStatus.Packed or SalesOrderStatus.OutForDelivery)
                ? null
                : await OrderBills.FollowAsync(dataSource, logs.CreateLogger("OrderBills"), order.OrganizationId, id, userId).ConfigureAwait(false);
            PublishOrder(realtime, order.OrganizationId, OrderUpdated, id, order.FacilityId);
            return await OrderSummaryAsync(db, id, cancellationToken, bill).ConfigureAwait(false);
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
            [FromServices] IPermissionChecker permissions,
            [FromServices] IRealtimeEventService realtime,
            [FromServices] GatewayRefunds gateway,
            [FromServices] ILoggerFactory logs,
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

            if (request is { Refund: not null } or { KeepOutOfStock: true })
            {
                return await CancelWithRefundAsync(
                    db, dataSource, permissions, realtime, gateway, logs, tenant.FarmId.Value, facilityId.Value, userId, id, request, cancellationToken)
                    .ConfigureAwait(false);
            }

            return await CancelViaDatabaseAsync(
                db, dataSource, realtime, logs, tenant.FarmId.Value, facilityId.Value, userId, id, request?.Reason, request?.ItemsCameBack is true,
                cancellationToken)
                .ConfigureAwait(false);
        })
        .WithName("CancelOrder")
        .RequirePermission("orders:edit")
        .WithIdempotency();

        MapHistoryRoutes(group);

        group.MapGet("/list", ListForBrandAsync).WithName("ListOrdersForBrand").RequirePermission("orders:view");
        group.MapPost("/{id:guid}/back", BackAsync).WithName("MoveOrderBack").RequirePermission("orders:fulfill").WithIdempotency();
        group.MapPatch("/{id:guid}/items", ChangeItemsAsync).WithName("ChangeOrderItems").RequirePermission("orders:edit").WithIdempotency();
        MapRefundRoutes(group);
        MapBillRoutes(group);
        MapShopRoutes(group);

        return app;
    }

    /// <summary>
    /// cancel_sales_order releases every open reservation, deletes the
    /// allocations and cancels the order in one locked transaction. An order that was
    /// sent and came back puts its counted items on the shelf first.
    /// </summary>
    private static async Task<IResult> CancelViaDatabaseAsync(
        MicroFarmDbContext db,
        NpgsqlDataSource dataSource,
        IRealtimeEventService realtime,
        ILoggerFactory logs,
        Guid orgId,
        Guid facilityId,
        Guid userId,
        Guid orderId,
        string? reason,
        bool itemsCameBack,
        CancellationToken cancellationToken)
    {
        if (InvalidCancelReason(reason) is { } invalid)
        {
            return invalid;
        }

        var result = await EndpointHelpers.CallFunctionAsync(
            dataSource,
            userId,
            itemsCameBack
                ? "select private.cancel_returned_order(@org_id, @order_id, @reason)"
                : "select public.cancel_sales_order(@org_id, @order_id, @reason)",
            p =>
            {
                p.AddWithValue("org_id", orgId);
                p.AddWithValue("order_id", orderId);
                p.AddWithValue("reason", string.IsNullOrWhiteSpace(reason) ? DBNull.Value : reason.Trim());
            },
            _ => Results.Ok(),
            cancellationToken).ConfigureAwait(false);

        if (result is not Ok)
        {
            return result;
        }

        // A bill that couldn't be cancelled with the order gets a credit note.
        await OrderBills.FollowAsync(dataSource, logs.CreateLogger("OrderBills"), orgId, orderId, userId).ConfigureAwait(false);
        PublishOrder(realtime, orgId, OrderUpdated, orderId, facilityId);
        return await OrderSummaryAsync(db, orderId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// True when every product on the order is covered by reserved packs or
    /// packs already dispatched to it. fulfill_sales_order writes its own
    /// order_fulfillment rows for reserved packs, so those are counted once.
    /// Delivery-fee lines have no product and need no packs.
    /// </summary>
    private static async Task<bool> HasStockForEveryItemAsync(
        NpgsqlDataSource dataSource, Guid orgId, Guid orderId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            with items as (
                select l.product_id,
                       sum(l.quantity_ordered) as ordered,
                       sum(l.quantity_allocated) as allocated,
                       sum(l.quantity_fulfilled) as fulfilled
                from public.sales_order_lines l
                where l.sales_order_id = @id and l.organization_id = @org_id and l.product_id is not null
                group by l.product_id
            ),
            shipped as (
                select s.product_id, -sum(t.units_delta) as units
                from public.packaged_stock_transactions t
                join public.packaged_stock s on s.id = t.packaged_stock_id and s.organization_id = t.organization_id
                where t.sales_order_id = @id and t.organization_id = @org_id and t.transaction_type = 'order_fulfillment'
                group by s.product_id
            )
            select exists (
                select 1 from public.sales_orders
                where id = @id and organization_id = @org_id
                  and subscription_delivery_purchase_id is not null and not subscription_delivery_hidden)
               or (exists (select 1 from items) and not exists (
                   select 1 from items i
                   left join shipped d on d.product_id = i.product_id
                   where i.allocated + greatest(coalesce(d.units, 0) - i.fulfilled, 0) < i.ordered))
            """);
        command.Parameters.AddWithValue("id", orderId);
        command.Parameters.AddWithValue("org_id", orgId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    /// <summary>
    /// Delivers under the order row lock that allocate_sales_order_line also
    /// takes: reserved stock is consumed by fulfill_sales_order, stock shipped
    /// through packaged-stock dispatch counts as fulfilled, spreadsheet imports
    /// (no inventory) and brands that don't grow mark delivered without set-aside, and any other
    /// order that no stock has left for cannot be delivered.
    /// </summary>

    internal static Task<IResult> DeliverViaDatabaseAsync(
        NpgsqlDataSource dataSource,
        Guid orgId,
        Guid userId,
        Guid orderId,
        string expectedStatus,
        string? notes,
        CancellationToken cancellationToken) =>
        EndpointHelpers.ExecuteAsCallerAsync(
            dataSource,
            userId,
            (connection, transaction) => DeliverAsync(connection, transaction, orgId, userId, orderId, expectedStatus, notes, cancellationToken),
            cancellationToken);

    /// <summary>The same in a transaction of the caller, who commits. Money taken at the door is saved with it.</summary>
    internal static async Task<IResult> DeliverAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid userId,
        Guid orderId,
        string expectedStatus,
        string? notes,
        CancellationToken cancellationToken)
    {
        string? lockedStatus;
        string? internalNotes;
        bool subscriptionDelivery;
        await using (var lockOrder = new NpgsqlCommand(
            "select status::text, internal_notes, subscription_delivery_purchase_id is not null, subscription_delivery_hidden from public.sales_orders where id = @id and organization_id = @org_id for update",
            connection, transaction))
        {
            lockOrder.Parameters.AddWithValue("id", orderId);
            lockOrder.Parameters.AddWithValue("org_id", orgId);
            await using var locked = await lockOrder.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await locked.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return Results.NotFound();
            }

            lockedStatus = locked.GetString(0);
            internalNotes = locked.IsDBNull(1) ? null : locked.GetString(1);
            subscriptionDelivery = locked.GetBoolean(2);
            if (locked.GetBoolean(3))
            {
                return Results.Problem(
                    "This subscription delivery is paused.",
                    statusCode: StatusCodes.Status409Conflict);
            }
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
        bool grows;
        bool hasHarvestedPacks;
        await using (var check = new NpgsqlCommand(
            """
            select
                exists (select 1 from public.sales_order_allocations where sales_order_id = @id and organization_id = @org_id),
                exists (select 1 from public.packaged_stock_transactions
                        where sales_order_id = @id and organization_id = @org_id and transaction_type = 'order_fulfillment'),
                'farm' in (select private.organization_module_codes(@org_id)),
                exists (select 1 from public.sales_order_allocations a
                        join public.packaged_stock s on s.id = a.packaged_stock_id
                        where a.sales_order_id = @id and a.organization_id = @org_id and s.primary_harvest_log_id is not null)
            """, connection, transaction))
        {
            check.Parameters.AddWithValue("id", orderId);
            check.Parameters.AddWithValue("org_id", orgId);
            await using var reader = await check.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            hasAllocations = reader.GetBoolean(0);
            hasDispatches = reader.GetBoolean(1);
            grows = reader.GetBoolean(2);
            hasHarvestedPacks = reader.GetBoolean(3);
        }

        // Spreadsheet stops skip inventory on purpose; they only need a status change.
        var spreadsheetImport = DeliveryImport.IsSpreadsheetNotes(internalNotes);
        const string StatusOnlyDeliver = """
            update public.sales_orders so
            set status = 'delivered', fulfillment_status = 'fulfilled',
                actual_delivery_date = greatest((now() at time zone coalesce((
                    select z.name from pg_catalog.pg_timezone_names z
                    where z.name = (
                        select coalesce(nullif(btrim(f.timezone), ''), nullif(btrim(o.timezone), ''))
                        from public.organizations o
                        left join public.facilities f on f.id = so.facility_id and f.organization_id = o.id
                        where o.id = so.organization_id)
                    limit 1), 'UTC'))::date, so.order_date),
                updated_by_user_id = @user_id, updated_at = now()
            where so.id = @id and so.organization_id = @org_id
            """;

        // What a brand counts leaves with the status change, in the database, and what it doesn't
        // count needs nothing. Only packs it harvested while it still grew go the older way.
        var sql = !grows && !hasHarvestedPacks
            ? StatusOnlyDeliver
            : hasAllocations
            ? "select public.fulfill_sales_order(@org_id, @id, @notes)"
            : hasDispatches || spreadsheetImport || subscriptionDelivery
                ? StatusOnlyDeliver
                : null;

        if (sql is null)
        {
            return Results.Problem(
                title: "Nothing to deliver",
                detail: "Set aside packs for this order before marking it delivered.",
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

        return Results.Ok();
    }

    private static async Task<IResult> OrderSummaryAsync(
        MicroFarmDbContext db, Guid orderId, CancellationToken cancellationToken, OrderBillNote? bill = null)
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
            .CountAsync(l => l.SalesOrderId == orderId && l.LineKind == SalesOrderLineKinds.Product, cancellationToken)
            .ConfigureAwait(false);
        var linesSetAside = await db.SalesOrderLines
            .CountAsync(
                l => l.SalesOrderId == orderId && l.LineKind == SalesOrderLineKinds.Product && l.QuantityAllocated >= l.QuantityOrdered,
                cancellationToken)
            .ConfigureAwait(false);
        var deliveryFee = await db.SalesOrderLines
            .Where(l => l.SalesOrderId == orderId && l.LineKind == SalesOrderLineKinds.DeliveryFee)
            .SumAsync(l => l.LineTotal ?? 0m, cancellationToken)
            .ConfigureAwait(false);

        var channel = (await OrderChannels.LoadAsync(db, [orderId], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(orderId);
        var unitsShort = !WaitsForStock(order.Status)
            ? 0
            : await db.SalesOrderLines
                .Where(l => l.SalesOrderId == orderId
                    && l.QuantityAllocated < l.QuantityOrdered
                    && db.Products.Any(p => p.Id == l.ProductId && p.CountsStock))
                .SumAsync(l => l.QuantityOrdered - l.QuantityAllocated, cancellationToken)
                .ConfigureAwait(false);

        return Results.Ok(OrderSummaryResponse.From(order, customerName ?? string.Empty, lineCount, deliveryFee, linesSetAside) with
        {
            Channel = channel?.Channel ?? OrderChannels.Farm,
            ExternalOrderName = channel?.ExternalOrderName,
            UnitsShort = unitsShort,
            Bill = bill,
        });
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

        return InvalidCourier(request.CourierName, request.TrackingNumber, request.TrackingUrl);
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
    /// <summary>Null uses the outlet's discount, else the customer's, else the customer group's.</summary>
    public decimal? DiscountPercent { get; init; }
    public string? Notes { get; init; }
    /// <summary>They saw that there isn't enough, and add it anyway. It only matters for a size that shares its count with Shopify.</summary>
    public bool AcceptsShort { get; init; }
}

/// <param name="PriceToday">The offer while one runs, otherwise <paramref name="UnitPrice"/>. Null means no offer.</param>
/// <param name="SoldOut">Someone switched it to sold out by hand. Only apps refuse it.</param>
/// <param name="LooseUnit">g or ml when it's sold loose. Its prices are then for a kg or a litre.</param>
public sealed record ProductPricing(
    Guid Id,
    string Name,
    string Sku,
    decimal UnitPrice,
    decimal TaxRatePercent,
    string Currency,
    bool IsActive,
    bool PriceIncludesTax = false,
    decimal? PriceToday = null,
    bool SoldOut = false,
    bool OnShiso = false,
    bool OnBranded = false,
    string? Hsn = null,
    string? LooseUnit = null);

public sealed record PricedOrderLine(string ProductName, string ProductSku, decimal UnitPrice, decimal TaxRatePercent, bool PriceIncludesTax = false);

public sealed record OrderLinePricingResult(PricedOrderLine? Line, string? Error, bool Forbidden = false);

/// <summary>
/// Name, SKU, today's price and tax rate come from the product. A unit price that is
/// neither its price nor its offer, or another tax rate, is an override and needs orders:edit;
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

        var priceToday = product.PriceToday ?? product.UnitPrice;
        var unitPrice = line.UnitPrice ?? priceToday;
        var taxRate = line.TaxRatePercent ?? product.TaxRatePercent;
        var overridden = !sameCurrency
            || (unitPrice != product.UnitPrice && unitPrice != priceToday)
            || taxRate != product.TaxRatePercent;
        if (overridden && !canOverride)
        {
            return new(null, "Overriding the product price or tax rate requires the orders:edit permission.", Forbidden: true);
        }

        return new(new PricedOrderLine(product.Name.Trim(), product.Sku.Trim(), unitPrice, taxRate, product.PriceIncludesTax), null);
    }
}

/// <param name="Gross">Quantity times price, before the discount.</param>
/// <param name="Subtotal">After the discount, without tax.</param>
/// <param name="Unit">g or ml when it was weighed. The quantity is in that unit, and the price is for one of it.</param>
public sealed record OrderLineAmounts(
    decimal UnitPrice,
    decimal TaxRatePercent,
    decimal DiscountPercent,
    decimal Gross,
    decimal Subtotal,
    decimal Tax,
    decimal Total,
    bool PriceIncludesTax = false,
    string? Unit = null)
{
    /// <summary>After the discount, the way the price was written: with GST when it is inside the price.</summary>
    public decimal Shown => PriceIncludesTax ? Total : Subtotal;

    /// <summary>What the discount took off the price as written.</summary>
    public decimal Discount => Gross - Shown;
}

/// <param name="Subtotal">Without tax, before the discount.</param>
/// <param name="Tax">All the tax, whether it was added or already inside a price.</param>
/// <param name="Shown">What the prices add up to before the discount, as written.</param>
/// <param name="TaxIncluded">The part of <paramref name="Tax"/> that was already inside <paramref name="Shown"/>.</param>
public sealed record OrderHeaderAmounts(decimal Subtotal, decimal Discount, decimal Tax, decimal Total, decimal Shown, decimal TaxIncluded)
{
    /// <summary>Tax to add to the prices as written: <c>Shown - Discount + TaxOnTop = Total</c>.</summary>
    public decimal TaxOnTop => Tax - TaxIncluded;
}

/// <summary>
/// Mirrors the generated columns on sales_order_lines (numeric inputs rounded
/// to their column scale, each amount rounded once from the exact product) so
/// the order header always equals the sum of its stored lines:
/// total = SUM(line_total), tax = SUM(line_tax), subtotal - discount = SUM(line_subtotal).
/// When GST is inside the price, the total is the price and the tax is taken out of it,
/// so three at 499 less 10% are 1,347.30, with 64.16 of GST at 5% inside.
/// </summary>
public static class OrderAmounts
{
    public static decimal Money(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    /// <summary>Taking <paramref name="part"/> off <paramref name="whole"/>, as the percent a line keeps. Exact to the paisa.</summary>
    public static decimal PercentOff(decimal part, decimal whole) =>
        whole <= 0m ? 0m : Math.Clamp(Percent(part / whole * 100m), 0m, 100m);

    /// <summary>The decimals of <c>sales_order_lines.discount_percent</c>.</summary>
    private static decimal Percent(decimal value) => Math.Round(value, 8, MidpointRounding.AwayFromZero);

    /// <summary>What one gram costs at a price for a kg, or one millilitre at a price for a litre.</summary>
    public static decimal PerUnit(decimal price, string? unit) => unit is null ? price : price / 1000m;

    /// <summary>The price of a kg or litre again. Packs keep the price of one.</summary>
    public static decimal PerKgOrLitre(decimal price, string? unit) => unit is null ? price : Money(price * 1000m);

    /// <param name="unit">g or ml for something weighed: <paramref name="unitPrice"/> is then for one gram, in parts of a paisa.</param>
    public static OrderLineAmounts Line(
        int quantity, decimal unitPrice, decimal taxRatePercent, decimal discountPercent, bool priceIncludesTax = false, string? unit = null)
    {
        var price = unit is null ? Money(unitPrice) : Math.Round(unitPrice, 5, MidpointRounding.AwayFromZero);
        var rate = Money(taxRatePercent);
        var discount = Percent(discountPercent);
        var discounted = quantity * price * (1 - discount / 100m);
        if (priceIncludesTax)
        {
            var total = Money(discounted);
            var inside = Money(total * rate / (100m + rate));
            return new(price, rate, discount, Money(quantity * price), total - inside, inside, total, PriceIncludesTax: true, unit);
        }

        return new(
            price,
            rate,
            discount,
            Money(quantity * price),
            Money(discounted),
            Money(discounted * (rate / 100m)),
            Money(discounted * (1 + rate / 100m)),
            Unit: unit);
    }

    /// <summary>A delivery fee line: one, undiscounted, with any tax already inside the fee.</summary>
    public static OrderLineAmounts DeliveryFee(decimal fee, decimal taxInsidePercent = 0m) =>
        Line(1, fee, taxInsidePercent, 0m, priceIncludesTax: taxInsidePercent > 0m);

    public static OrderHeaderAmounts Header(IEnumerable<OrderLineAmounts> lines)
    {
        decimal subtotal = 0m, discount = 0m, tax = 0m, total = 0m, shown = 0m, included = 0m;
        foreach (var line in lines)
        {
            subtotal += line.Subtotal + line.Discount;
            discount += line.Discount;
            tax += line.Tax;
            total += line.Total;
            shown += line.Gross;
            included += line.PriceIncludesTax ? line.Tax : 0m;
        }

        return new(subtotal, discount, tax, total, shown, included);
    }
}

public sealed record CreateOrderRequest
{
    public Guid CustomerId { get; init; }
    /// <summary>The outlet to deliver to; null is the customer's main address.</summary>
    public Guid? CustomerLocationId { get; init; }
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

    /// <summary>
    /// The delivery that was picked, from <c>/delivery-areas/choices</c>. It sets the day, so <see cref="TargetDeliveryDate"/>
    /// isn't used. Refused when it's full or closed by now. Null for an order with only a date.
    /// </summary>
    public DeliveryPick? Delivery { get; init; }

    /// <summary>What the customer pays for delivery, untaxed. Null is what the picked delivery costs, or none without one.</summary>
    public decimal? DeliveryFee { get; init; }

    /// <summary>Taken off every line that doesn't name its own. Null gives the customer's usual discount.</summary>
    public decimal? DiscountPercent { get; init; }

    /// <summary>later, cod, link or by_hand. by_hand is money the brand already has, so it needs <see cref="PaidBy"/> and the whole total is recorded.</summary>
    public string? PaymentMethod { get; init; }

    /// <summary>cash, upi, card, bank_transfer, cheque or other.</summary>
    public string? PaidBy { get; init; }

    /// <summary>A UPI or bank reference.</summary>
    public string? PaymentReference { get; init; }

    /// <summary>The business the bill is for, with its GST number. Leave both out for an ordinary customer.</summary>
    public string? BusinessName { get; init; }
    public string? BusinessGstNumber { get; init; }

    /// <summary>The total the person saw. Another total is refused with <c>total_changed</c>, so nobody is charged a price they weren't told.</summary>
    public decimal? ExpectedTotal { get; init; }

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
    /// <summary>Who carries it. Blank empties it, null leaves it, as with the other fields.</summary>
    public string? CourierName { get; init; }
    public string? TrackingNumber { get; init; }
    public string? TrackingUrl { get; init; }

    /// <summary>own or courier. Null leaves it.</summary>
    public string? CarriedBy { get; init; }

    /// <summary>Which of the brand's riders has it. An empty id takes it from them, null leaves it.</summary>
    public Guid? RiderId { get; init; }

    /// <summary>The business the bill is for, with its GST number. Both blank makes it an ordinary customer's again.</summary>
    public string? BusinessName { get; init; }
    public string? BusinessGstNumber { get; init; }
}

public sealed record UpdateOrderStatusRequest
{
    public string Status { get; init; } = string.Empty;
    public string? Reason { get; init; }

    /// <summary>For "out_for_delivery": the courier taking it. Leave all three out when it's the brand's own person.</summary>
    public string? CourierName { get; init; }
    public string? TrackingNumber { get; init; }
    public string? TrackingUrl { get; init; }

    /// <summary>For "out_for_delivery": own or courier. Null when nobody was asked.</summary>
    public string? CarriedBy { get; init; }

    /// <summary>For "out_for_delivery" with the brand's own people: which rider. An empty id means someone who isn't a rider.</summary>
    public Guid? RiderId { get; init; }

    /// <summary>
    /// For "packed" when the order is short: staff have the items in their hand, so they are added to the
    /// count and packed. Without it a short order is refused with code "short_of_stock".
    /// </summary>
    public bool PackAnyway { get; init; }

    /// <summary>For "out_for_delivery" on an order from Shopify: whether Shopify writes to the customer that it's on its way.</summary>
    public bool TellCustomer { get; init; } = true;
}

public sealed record CancelOrderRequest
{
    public string? Reason { get; init; }

    /// <summary>For an order that was sent: its items are back, so they go into stock again.</summary>
    public bool ItemsCameBack { get; init; }

    /// <summary>For an order that isn't sent yet: its items can't be sold, so they leave the count.</summary>
    public bool KeepOutOfStock { get; init; }

    /// <summary>
    /// What to do with money the customer has paid: <c>now</c> gives all of it back, <c>later</c> keeps it until someone
    /// refunds it. Null when they haven't paid.
    /// </summary>
    public string? Refund { get; init; }

    /// <summary>One of <see cref="RefundReasons"/>. Needed with <see cref="Refund"/>.</summary>
    public string? ReasonCode { get; init; }

    /// <summary>The money the button named, for <c>now</c>. When it's no longer that, nothing happens.</summary>
    public decimal? ExpectedRefund { get; init; }

    /// <summary>Staff give all of it back themselves, even what Razorpay could.</summary>
    public bool ByHand { get; init; }

    /// <summary>How staff gave back the part Razorpay doesn't: cash, upi, card, bank_transfer, cheque or other.</summary>
    public string? HandMethod { get; init; }
}

/// <param name="LineCount">Product lines; a delivery fee line is not counted.</param>
/// <param name="DeliveryFee">The delivery fee line's total, already in <c>TotalAmount</c>; 0 when none.</param>
/// <param name="LinesSetAside">Product lines whose packs are all set aside.</param>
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
    int LineCount,
    decimal DeliveryFee,
    int LinesSetAside)
{
    /// <summary>farm, shopify or woocommerce.</summary>
    public string Channel { get; init; } = "farm";

    /// <summary>A storefront's own order name, e.g. <c>#1001</c> in Shopify; null for other channels.</summary>
    public string? ExternalOrderName { get; init; }

    /// <summary>Items an open order still waits for, of the sizes the brand counts. 0 when it has everything.</summary>
    public int UnitsShort { get; init; }

    /// <summary>Money given back, with what is on its way.</summary>
    public decimal RefundedAmount { get; init; }

    /// <summary>How much less it's worth than <c>TotalAmount</c>.</summary>
    public decimal ReducedAmount { get; init; }

    /// <summary>Its bill, right after a step or an edit. Null everywhere else.</summary>
    public OrderBillNote? Bill { get; init; }

    public static OrderSummaryResponse From(
        SalesOrderRecord record, string customerName, int lineCount = 0, decimal deliveryFee = 0m, int linesSetAside = 0) => new(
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
        lineCount,
        deliveryFee,
        linesSetAside)
    {
        RefundedAmount = record.RefundedAmount,
        ReducedAmount = record.ReducedAmount,
    };
}

/// <summary>
/// A product line. The delivery fee line is never sent as a line; it is the order's <c>DeliveryFee</c>.
/// <see cref="ProductId"/> is null when the line is a note, such as a spreadsheet stop's pack text.
/// </summary>
public sealed record OrderLineResponse(
    Guid Id,
    short LineNumber,
    Guid? ProductId,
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
    string? Notes,
    bool PriceIncludesTax = false)
{
    /// <summary>A free gift from the order's coupon or offer. It never counts towards what they had to spend.</summary>
    public bool IsGift { get; init; }

    /// <summary>g or ml when it was weighed at the counter. Its counts are then in that, and <c>UnitPrice</c> is for one of it. Null for packs.</summary>
    public string? Unit { get; init; }

    /// <summary>The brand counts this size. An uncounted one never holds up an order.</summary>
    public bool CountsStock { get; init; }

    /// <summary>How many the order still waits for. Always 0 for an uncounted size and a closed or draft order.</summary>
    public int UnitsShort { get; init; }

    /// <summary>The size's photo; null when it has none, and in the answer to a new order.</summary>
    public string? ImageUrl { get; init; }

    /// <summary>How many of <c>QuantityOrdered</c> were refunded after the order was sent.</summary>
    public int RefundedQuantity { get; init; }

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
        record.Notes,
        record.PriceIncludesTax)
    {
        IsGift = record.IsGift,
        Unit = record.Unit,
        RefundedQuantity = record.RefundedQuantity,
    };
}

/// <param name="DeliveryFee">The delivery fee line's total, already in <c>SubtotalAmount</c> and <c>TotalAmount</c>; 0 when none.</param>
/// <param name="Lines">Product lines only.</param>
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
    decimal DeliveryFee,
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
    DateTimeOffset UpdatedAt,
    Guid? CustomerLocationId)
{
    /// <summary>Set when an order is created: delivery day, minimum or credit concerns. None of them blocked the order.</summary>
    public IReadOnlyList<string>? Warnings { get; init; }

    /// <summary>Set when an order is created with money already taken that couldn't be saved. The order is there, still due.</summary>
    public bool PaymentFailed { get; init; }

    /// <summary>farm, shiso, shopify or woocommerce.</summary>
    public string Channel { get; init; } = "farm";

    /// <summary>A storefront's own order name, e.g. <c>#1001</c> in Shopify; null for other channels.</summary>
    public string? ExternalOrderName { get; init; }

    /// <summary>Photos and signatures captured at the door. Empty until a driver records one.</summary>
    public IReadOnlyList<DeliveryProofResponse> Proofs { get; init; } = [];

    /// <summary>Where it came from: app, shiso, shopify, woocommerce, whatsapp, spreadsheet, subscription, staff, pos, web_store or instagram.</summary>
    public string? Source { get; init; }

    /// <summary>How the customer chose to pay: online, cod, link, by_hand or later. Null when nobody said.</summary>
    public string? PaymentMethod { get; init; }

    /// <summary>What was promised for delivery. Null when the order has only a date.</summary>
    public OrderDelivery? Delivery { get; init; }

    public string? CourierName { get; init; }

    public string? TrackingNumber { get; init; }

    public string? TrackingUrl { get; init; }

    public string? CancelReason { get; init; }

    /// <summary>waiting_for_payment, to_confirm, to_pack, packed, sent, delivered, cancelled or plan. Only on the order's own page.</summary>
    public string? Step { get; init; }

    /// <summary>When an unpaid app order cancels itself.</summary>
    public DateTimeOffset? PayBy { get; init; }

    /// <summary>The part of <see cref="DeliveryFee"/> that is tax. It's inside the charge, never on top.</summary>
    public decimal DeliveryTax { get; init; }

    /// <summary>It was cancelled because nobody paid for it in time.</summary>
    public bool NeverPaid { get; init; }

    /// <summary>The brand's own person who takes it.</summary>
    public string? DriverName { get; init; }

    public Guid? DriverId { get; init; }

    /// <summary>own or courier. Null only in lists, which don't need it.</summary>
    public string? CarriedBy { get; init; }

    /// <summary>The counter, who sold it and the bill. Null unless it was sold at a counter.</summary>
    public OrderPosSale? Pos { get; init; }

    /// <summary>Set while it's open and the brand may not sell to the state it goes to. A warning: nothing stops.</summary>
    public OrderOtherState? OtherState { get; init; }

    /// <summary>What happened to it, newest first.</summary>
    public IReadOnlyList<OrderEventResponse> History { get; init; } = [];

    /// <summary>What this person may do with it now. Null for farms, which keep their own steps.</summary>
    public OrderActions? Actions { get; init; }

    /// <summary>Whether what's on it can still change, and what the page needs to work out the new total. Null for farms.</summary>
    public OrderItemsChange? ItemsChange { get; init; }

    /// <summary>Its bill, or what it waits for. Null for farms and for sales at a counter.</summary>
    public OrderBillResponse? Bill { get; init; }

    /// <summary>Money given back, with what is on its way. For a shop's order, what the shop had refunded when it came in.</summary>
    public decimal RefundedAmount { get; init; }

    /// <summary>How much less it's worth than <c>TotalAmount</c>, after refunds or because it was cancelled.</summary>
    public decimal ReducedAmount { get; init; }

    /// <summary>Whether this person can give money back on it. Null for farms.</summary>
    public OrderRefundAccess? Refund { get; init; }

    /// <summary>Its Shopify order, and what waits for a person. Null for farms and for orders from anywhere else.</summary>
    public OrderShop? Shop { get; init; }

    public static OrderDetailResponse From(
        SalesOrderRecord record,
        string customerName,
        IReadOnlyCollection<SalesOrderLineRecord> lines,
        IReadOnlyCollection<Guid>? countedProducts = null) => new(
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
        lines.Where(l => l.LineKind == SalesOrderLineKinds.DeliveryFee).Sum(l => l.LineTotal ?? 0m),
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
        lines.Where(l => l.LineKind == SalesOrderLineKinds.Product).Select(l =>
        {
            var counted = l.ProductId is { } productId && countedProducts?.Contains(productId) is true;
            return OrderLineResponse.From(l) with
            {
                CountsStock = counted,
                UnitsShort = counted && OrderEndpoints.WaitsForStock(record.Status) ? Math.Max(0, l.QuantityOrdered - l.QuantityAllocated) : 0,
            };
        }).ToList(),
        record.CreatedAt,
        record.UpdatedAt,
        record.CustomerLocationId)
    {
        Source = record.Channel,
        DeliveryTax = lines.Where(l => l.LineKind == SalesOrderLineKinds.DeliveryFee).Sum(l => l.LineTax ?? 0m),
        PaymentMethod = record.PaymentMethod,
        CourierName = record.CourierName,
        TrackingNumber = record.TrackingNumber,
        TrackingUrl = record.TrackingUrl,
        CancelReason = record.CancelReason,
        RefundedAmount = record.RefundedAmount,
        ReducedAmount = record.ReducedAmount,
    };
}

public sealed record DeliveryProofResponse(
    string ProofType,
    string StoragePath,
    string? RecipientName,
    string? Notes,
    DateTimeOffset CapturedAt);
