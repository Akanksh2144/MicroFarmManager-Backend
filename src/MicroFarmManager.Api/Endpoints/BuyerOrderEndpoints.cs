using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Json;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Orders a buyer places with a farm, one farm and one outlet per order. Each is a
/// sales order (numbered like t1007-k4m, draft until the farm confirms it) priced at the outlet's
/// prices, checked against its delivery area's days, cutoff and minimum, and its credit limit.
/// The buyer can cancel until the farm confirms, and pay in the app when the farm has
/// Razorpay or Stripe connected. A staff order over the outlet's approval threshold waits
/// for an admin first (see BuyerOrderEndpoints.Approvals.cs).
/// </summary>
public static partial class BuyerOrderEndpoints
{
    public const string AlertType = "buyer_order";
    public const string OrderEvent = "order.buyer_updated";
    private const string IdempotencyHeader = "Idempotency-Key";
    private const int MaxLines = 100;
    private const int MaxQuantity = 10_000;
    private const int DefaultListed = 50;
    private const int MaxListed = 200;
    private const int MaxOrderNumberAttempts = 5;

    public sealed record LineRequest(Guid ProductId, int Quantity);

    public sealed record CreateRequest(
        Guid FarmId,
        Guid LocationId,
        DateOnly DeliveryDate,
        List<LineRequest>? Lines,
        string? Note,
        string? PoNumber,
        bool? AllowSubstitutes);

    /// <param name="Provider">razorpay or stripe; by default Razorpay when the farm has it, else Stripe.</param>
    public sealed record StartPaymentRequest(string? Provider);

    /// <param name="Provider">razorpay (the default) or stripe.</param>
    /// <param name="SessionId">The Stripe Checkout Session id, for stripe.</param>
    public sealed record VerifyPaymentRequest(
        string? Provider,
        string? SessionId,
        string? RazorpayOrderId,
        string? RazorpayPaymentId,
        string? RazorpaySignature);

    /// <summary>Buyer checkouts are short: Stripe allows 30 minutes to 24 hours.</summary>
    private static readonly TimeSpan StripeCheckoutLifetime = TimeSpan.FromHours(2);

    public static IEndpointRouteBuilder MapBuyerOrderEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/buyer/orders").RequireAuthorization();
        group.MapGet("/", ListAsync).WithName("ListBuyerOrders");
        group.MapPost("/", CreateAsync).WithName("PlaceBuyerOrder");
        group.MapGet("/{id:guid}", GetAsync).WithName("GetBuyerOrder");
        group.MapPatch("/{id:guid}", EditAsync).WithName("EditBuyerOrder");
        group.MapPost("/{id:guid}/cancel", CancelAsync).WithName("CancelBuyerOrder");
        group.MapPost("/{id:guid}/approve", ApproveAsync).WithName("ApproveBuyerOrder");
        group.MapPost("/{id:guid}/decline", DeclineAsync).WithName("DeclineBuyerOrder");
        group.MapPost("/{id:guid}/payment", StartPaymentAsync).WithName("StartBuyerOrderPayment");
        group.MapPost("/{id:guid}/payment/verify", VerifyPaymentAsync).WithName("VerifyBuyerOrderPayment");
        MapIssueRoutes(group);
        return app;
    }

    // ------------------------------------------------------------------------------ orders

    private static async Task<IResult> ListAsync(
        ClaimsPrincipal user,
        Guid? farmId,
        Guid? locationId,
        string? status,
        int? limit,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var filter = string.IsNullOrWhiteSpace(status) ? "all" : status.Trim();
        if (filter is not ("all" or "open" or "past"))
        {
            return EndpointHelpers.Invalid(nameof(status), "Status must be open, past or all.");
        }

        if (limit is <= 0 or > MaxListed)
        {
            return EndpointHelpers.Invalid(nameof(limit), $"Limit must be between 1 and {MaxListed}.");
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, null, user, cancellationToken) is not { } member)
        {
            return OrganizationAuthorization.CallerId(user) is null ? Results.Unauthorized() : Results.Ok(Array.Empty<BuyerOrderResponse>());
        }

        var orders = await LoadOrdersAsync(conn, null, member, null, farmId, locationId, filter, limit ?? DefaultListed, cancellationToken);
        return Results.Ok(orders);
    }

    private static async Task<IResult> GetAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, null, user, cancellationToken) is not { } member)
        {
            return OrganizationAuthorization.CallerId(user) is null ? Results.Unauthorized() : NotFound();
        }

        return await LoadOneAsync(conn, null, member, id, cancellationToken) is { } order ? Results.Ok(order) : NotFound();
    }

    private static async Task<IResult> CreateAsync(
        HttpContext http,
        ClaimsPrincipal user,
        [FromBody] CreateRequest request,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        if (!Guid.TryParse(http.Request.Headers[IdempotencyHeader].ToString(), out var idempotencyKey))
        {
            return EndpointHelpers.Invalid(IdempotencyHeader, "Send an Idempotency-Key header (a UUID) so a retried order is not placed twice.");
        }

        if (ValidateCreate(request) is { } invalid)
        {
            return invalid;
        }

        var requestHash = Hash(request);

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, tx, user, cancellationToken) is not { } member)
        {
            return BuyerAccess.NoBusiness();
        }

        if (await ReplayAsync(conn, tx, member, idempotencyKey, requestHash, includeHolds: true, cancellationToken) is { } replay)
        {
            return replay;
        }

        if (member.Role == BuyerAccess.Roles.Accounts)
        {
            return BuyerAccess.NotAllowed("Accounts can pay for orders but not place them. Ask an admin, outlet manager or staff member.");
        }

        if (!BuyerAccess.Covers(member.LocationIds, request.LocationId))
        {
            return BuyerAccess.NotAllowed("You can only order for your own outlets.");
        }

        var placedBy = await MemberNameAsync(conn, tx, member.MemberId, cancellationToken);
        var placement = new Placement(
            member, userId, placedBy, request, idempotencyKey, requestHash, Guid.NewGuid(), null, MayHold: member.Role == BuyerAccess.Roles.Staff);
        return await PlaceAsync(conn, tx, placement, realtime, null, cancellationToken);
    }

    /// <param name="Member">Whose business it is: the member placing it, or the one approving a held order.</param>
    /// <param name="PlacerId">The user the order is placed for.</param>
    /// <param name="OrderNumber">The number a held order was shown with; a new one otherwise.</param>
    /// <param name="MayHold">A staff order over the outlet's approval threshold waits for an admin instead.</param>
    private sealed record Placement(
        BuyerMembership Member,
        Guid PlacerId,
        string? PlacerName,
        CreateRequest Request,
        Guid Key,
        string Hash,
        Guid OrderId,
        string? OrderNumber,
        bool MayHold);

    /// <summary>
    /// Prices the order at the outlet's prices and checks its delivery date, minimum and credit, then places it
    /// with the farm, or holds it for an admin. <paramref name="beforeCommit"/> runs in the transaction once a
    /// farm order is placed.
    /// </summary>
    private static async Task<IResult> PlaceAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Placement placement,
        IRealtimeEventService realtime,
        Func<BuyerOrderResponse, Task>? beforeCommit,
        CancellationToken cancellationToken)
    {
        var (member, request) = (placement.Member, placement.Request);
        var (userId, idempotencyKey, requestHash) = (placement.PlacerId, placement.Key, placement.Hash);
        var note = EndpointHelpers.TrimOrNull(request.Note);
        var poNumber = EndpointHelpers.TrimOrNull(request.PoNumber);
        var lines = request.Lines!;

        if (await BuyerCatalogEndpoints.LoadOutletAsync(conn, tx, request.FarmId, member.BusinessId, request.LocationId, cancellationToken) is not { } outlet)
        {
            return BuyerCatalogEndpoints.NotServed();
        }

        if (!outlet.Delivers(request.DeliveryDate))
        {
            return DateClosed(outlet, request.DeliveryDate);
        }

        var (priceProblem, priced) = await PriceAsync(conn, tx, outlet, lines, cancellationToken);
        if (priceProblem is not null)
        {
            return priceProblem;
        }

        var (products, amounts, productSubtotal, header, deliveryFee, _) = priced!;
        var total = header.Total;

        // A same-key retry that waited on the credit lock must see the order it is retrying, not count it against the limit.
        var (creditProblem, payOnDelivery) = await CheckCreditAsync(
            conn, tx, outlet, total, () => ReplayAsync(conn, tx, member, idempotencyKey, requestHash, placement.MayHold, cancellationToken), cancellationToken);
        if (creditProblem is not null)
        {
            return creditProblem;
        }

        if (placement.MayHold
            && await ApprovalThresholdAsync(conn, tx, request.LocationId, cancellationToken) is { } threshold
            && total - header.Tax > threshold)
        {
            var hold = new HeldOrder(outlet, products, amounts, productSubtotal, header, deliveryFee, threshold, payOnDelivery);
            return await HoldAsync(conn, tx, placement, hold, cancellationToken);
        }

        var placedBy = placement.PlacerName;
        var orderId = placement.OrderId;
        await tx.SaveAsync("buyer_order", cancellationToken);
        try
        {
            await InsertSalesOrderAsync(
                conn, tx, outlet, orderId, placement.OrderNumber, request, note, poNumber, placedBy, header, deliveryFee, total, userId, cancellationToken);
            await InsertLinesAsync(conn, tx, outlet, orderId, lines, priced!, userId, cancellationToken);

            await using var link = EndpointHelpers.Sql(conn, tx, """
                insert into public.buyer_orders (
                    sales_order_id, organization_id, buyer_business_id, buyer_location_id, placed_by, placed_by_name,
                    idempotency_key, request_hash, po_number, allow_substitutes, delivery_fee, pay_on_delivery)
                values (@order_id, @org_id, @business_id, @location_id, @user_id, @placed_by_name,
                        @key, @hash, @po_number, @allow_substitutes, @delivery_fee, @pay_on_delivery)
                """);
            link.Parameters.AddWithValue("pay_on_delivery", payOnDelivery);
            link.Parameters.AddWithValue("order_id", orderId);
            link.Parameters.AddWithValue("org_id", outlet.OrganizationId);
            link.Parameters.AddWithValue("business_id", member.BusinessId);
            link.Parameters.AddWithValue("location_id", request.LocationId);
            link.Parameters.AddWithValue("user_id", userId);
            link.Parameters.AddTyped("placed_by_name", NpgsqlDbType.Varchar, placedBy);
            link.Parameters.AddWithValue("key", idempotencyKey);
            link.Parameters.AddWithValue("hash", requestHash);
            link.Parameters.AddTyped("po_number", NpgsqlDbType.Varchar, poNumber);
            link.Parameters.AddWithValue("allow_substitutes", request.AllowSubstitutes ?? true);
            link.Parameters.AddWithValue("delivery_fee", deliveryFee);
            await link.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception is { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "uq_buyer_orders_idempotency" })
        {
            await tx.RollbackAsync("buyer_order", cancellationToken);
            return await ReplayAsync(conn, tx, member, idempotencyKey, requestHash, includeHolds: false, cancellationToken) ?? Results.Conflict();
        }

        var title = BuyerOutlets.Clip($"New order from {member.BusinessName}", 255);
        var message = $"{outlet.OutletName} wants delivery on {request.DeliveryDate:ddd d MMM}: {lines.Count} {(lines.Count == 1 ? "product" : "products")}, {Money(total, outlet.Currency)}. Confirm or decline it in Orders.";
        var (alertId, alertAt) = await RaiseAlertAsync(conn, tx, outlet.OrganizationId, orderId, title, message, cancellationToken);
        var order = await LoadOneAsync(conn, tx, member, orderId, cancellationToken);
        if (beforeCommit is not null)
        {
            await beforeCommit(order!);
            order = await LoadOneAsync(conn, tx, member, orderId, cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);

        realtime.Publish(outlet.OrganizationId, AlertCreatedEvent.EventType, AlertCreatedEvent.Create(
            alertId, outlet.FacilityId, AlertType, "info", title, message, AlertType, orderId, alertAt));
        realtime.Publish(outlet.OrganizationId, OrderEvent, new { orderId, status = "draft" });
        return Results.Created($"/api/v1/buyer/orders/{orderId}", order);
    }

    private static async Task<IResult> CancelAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, tx, user, cancellationToken) is not { } member)
        {
            return OrganizationAuthorization.CallerId(user) is null ? Results.Unauthorized() : NotFound();
        }

        if (await WithdrawHoldAsync(conn, tx, member, OrganizationAuthorization.CallerId(user)!.Value, id, cancellationToken) is { } withdrawn)
        {
            return withdrawn;
        }

        Guid orgId;
        Guid locationId;
        string status;
        decimal paid;
        await using (var load = EndpointHelpers.Sql(conn, tx, $"""
            select so.organization_id, bo.buyer_location_id, so.status::text, {OrderPayments.PaidSql("so")}
            from public.buyer_orders bo
            join public.sales_orders so on so.id = bo.sales_order_id and so.organization_id = bo.organization_id
            where bo.sales_order_id = @id and bo.buyer_business_id = @business_id
            for update of so
            """))
        {
            load.Parameters.AddWithValue("id", id);
            load.Parameters.AddWithValue("business_id", member.BusinessId);
            await using var reader = await load.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return NotFound();
            }

            orgId = reader.GetGuid(0);
            locationId = reader.GetGuid(1);
            status = reader.GetString(2);
            paid = reader.GetDecimal(3);
        }

        if (!BuyerAccess.Covers(member.LocationIds, locationId) || member.Role == BuyerAccess.Roles.Accounts)
        {
            return BuyerAccess.NotAllowed("You can only cancel orders for your own outlets.");
        }

        if (status == "cancelled")
        {
            return Results.Problem("This order is already cancelled.", statusCode: StatusCodes.Status409Conflict, title: "Already cancelled");
        }

        if (status != "draft")
        {
            return Results.Problem(
                "The farm has confirmed this order, so it can no longer be cancelled here. Message the farm to change it.",
                statusCode: StatusCodes.Status409Conflict,
                title: "Already confirmed");
        }

        if (paid > 0)
        {
            return Results.Problem(
                "This order is paid. Ask the farm to cancel it so they can refund you.",
                statusCode: StatusCodes.Status409Conflict,
                title: "Already paid");
        }

        await using (var cancel = EndpointHelpers.Sql(conn, tx, """
            with cancelled as (
                update public.sales_orders
                set status = 'cancelled', fulfillment_status = 'cancelled',
                    internal_notes = concat_ws(E'\n', nullif(internal_notes, ''), 'Cancelled by the buyer in the buyer app.'),
                    updated_at = now()
                where id = @id and organization_id = @org_id and status = 'draft'
                  and not exists (select 1 from public.sales_order_allocations a where a.sales_order_id = @id)
                returning id
            )
            update public.buyer_orders set cancelled_by_buyer_at = now()
            where sales_order_id in (select id from cancelled)
            """))
        {
            cancel.Parameters.AddWithValue("id", id);
            cancel.Parameters.AddWithValue("org_id", orgId);
            if (await cancel.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                return Results.Problem(
                    "The farm has started on this order. Message the farm to change it.",
                    statusCode: StatusCodes.Status409Conflict,
                    title: "Already started");
            }
        }

        await using (var dismiss = EndpointHelpers.Sql(conn, tx, """
            update public.system_alerts set is_dismissed = true, updated_at = now()
            where organization_id = @org_id and alert_type = @type and entity_id = @id and not is_dismissed
            """))
        {
            dismiss.Parameters.AddWithValue("org_id", orgId);
            dismiss.Parameters.AddWithValue("type", AlertType);
            dismiss.Parameters.AddWithValue("id", id);
            await dismiss.ExecuteNonQueryAsync(cancellationToken);
        }

        var order = await LoadOneAsync(conn, tx, member, id, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        realtime.Publish(orgId, OrderEvent, new { orderId = id, status = "cancelled" });
        return Results.Ok(order);
    }

    // ----------------------------------------------------------------------------- payment

    /// <summary>
    /// Starts paying what is left on the order with one of the farm's gateways: a Razorpay
    /// order for the app to open Razorpay Checkout with, or a Stripe Checkout Session for the
    /// app to open in the browser. An unpaid one for the same amount is reused.
    /// </summary>
    private static async Task<IResult> StartPaymentAsync(
        Guid id,
        HttpContext http,
        ClaimsPrincipal user,
        [FromBody] StartPaymentRequest? request,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] SecretBox secrets,
        [FromServices] IRazorpayClient razorpay,
        [FromServices] IStripeClient stripe,
        [FromServices] IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        var requested = EndpointHelpers.TrimOrNull(request?.Provider)?.ToLowerInvariant();
        if (requested is not null && !GatewayPayments.Providers.Contains(requested))
        {
            return EndpointHelpers.Invalid("provider", "Provider must be razorpay or stripe.");
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, null, user, cancellationToken) is not { } member)
        {
            return OrganizationAuthorization.CallerId(user) is null ? Results.Unauthorized() : NotFound();
        }

        if (await LoadOneAsync(conn, null, member, id, cancellationToken) is not { } order)
        {
            return NotFound();
        }

        if (!BuyerAccess.Covers(member.LocationIds, order.LocationId))
        {
            return BuyerAccess.NotAllowed("You can only pay for your own outlets' orders.");
        }

        if (order.Status == "cancelled")
        {
            return PaymentConflict("This order is cancelled, so there is nothing to pay.");
        }

        var due = order.AmountDue;
        if (order.PaymentStatus is "paid" or "refunded" or "voided" || due < 1m)
        {
            return PaymentConflict("This order is already paid.");
        }

        var razorpayKeys = requested is null or GatewayPayments.Razorpay
            ? await RazorpayEndpoints.CredentialsAsync(dataSource, secrets, order.FarmId, cancellationToken)
            : null;
        var stripeKeys = razorpayKeys is null && requested is null or GatewayPayments.Stripe
            ? await StripeEndpoints.CredentialsAsync(dataSource, secrets, order.FarmId, cancellationToken)
            : null;
        if (razorpayKeys is null && stripeKeys is null)
        {
            return PaymentConflict(requested is null
                ? $"{order.FarmName} does not take payments in the app yet. Pay them on delivery or as they invoice you."
                : $"{order.FarmName} does not take {GatewayPayments.DisplayName(requested)} payments. Pick another way to pay.");
        }

        var provider = razorpayKeys is not null ? GatewayPayments.Razorpay : GatewayPayments.Stripe;
        var receipt = $"{Clip(order.Number, 33)}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant()}";
        var metadata = new Dictionary<string, string>
        {
            ["order_id"] = order.Id.ToString(),
            ["order_number"] = order.Number,
            ["source"] = "tatsoi",
        };
        var contact = await CheckoutContactAsync(conn, member, user, cancellationToken);

        // Held to commit, so a second Pay tap waits and then reuses the checkout this one creates.
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        await using (var lockCmd = EndpointHelpers.Sql(conn, tx, "select pg_advisory_xact_lock(hashtextextended(@key, 0))"))
        {
            lockCmd.Parameters.AddWithValue("key", $"buyer_checkout:{id}");
            await lockCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        var link = await OpenCheckoutAsync(conn, tx, order.FarmId, id, provider, due, cancellationToken);

        if (razorpayKeys is { } keys)
        {
            if (link is null)
            {
                RazorpayOrder created;
                try
                {
                    created = await razorpay.CreateOrderAsync(keys.Credentials, due, order.Currency, receipt, metadata, cancellationToken);
                }
                catch (RazorpayApiException exception)
                {
                    return PaymentLinkEndpoints.GatewayError(GatewayPayments.Razorpay, exception.Message);
                }

                link = await GatewayPayments.InsertAsync(
                    conn, tx, order.FarmId, id, keys.Connection.Id, GatewayPayments.Razorpay, GatewayPayments.CheckoutKind, created.Id, null,
                    due, order.Currency, null, OrganizationAuthorization.CallerId(user),
                    GatewayMode.IsLiveKeyId(keys.Connection.KeyId), cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);
            return Results.Ok(new BuyerCheckoutResponse(
                GatewayPayments.Razorpay,
                link.Amount,
                RazorpayAmounts.ToMinor(link.Amount),
                link.Currency,
                order.FarmName,
                $"Order {order.Number.ToUpperInvariant()}",
                contact.Name,
                contact.Email,
                contact.Phone,
                KeyId: keys.Connection.KeyId,
                RazorpayOrderId: link.ExternalId));
        }

        var stripeAccount = stripeKeys!.Value;
        if (link is null)
        {
            var (success, cancel) = StripeEndpoints.ReturnUrls(http, configuration, tatsoi: true);
            StripeCheckoutSession created;
            try
            {
                created = await stripe.CreateCheckoutSessionAsync(stripeAccount.Credentials, new StripeCheckoutRequest(
                    due,
                    order.Currency,
                    $"{order.FarmName}: order {order.Number.ToUpperInvariant()}",
                    receipt,
                    contact.Email,
                    success,
                    cancel,
                    DateTimeOffset.UtcNow.Add(StripeCheckoutLifetime),
                    metadata), cancellationToken);
            }
            catch (StripeApiException exception)
            {
                return PaymentLinkEndpoints.GatewayError(GatewayPayments.Stripe, exception.Message);
            }

            link = await GatewayPayments.InsertAsync(
                conn, tx, order.FarmId, id, stripeAccount.Connection.Id, GatewayPayments.Stripe, GatewayPayments.CheckoutKind, created.Id, created.Url,
                due, order.Currency, created.ExpiresAt, OrganizationAuthorization.CallerId(user),
                GatewayMode.IsLiveStripeSecret(stripeAccount.Credentials.SecretKey), cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        return Results.Ok(new BuyerCheckoutResponse(
            GatewayPayments.Stripe,
            link.Amount,
            StripeAmounts.ToMinor(link.Amount, link.Currency),
            link.Currency,
            order.FarmName,
            $"Order {order.Number.ToUpperInvariant()}",
            contact.Name,
            contact.Email,
            contact.Phone,
            SessionId: link.ExternalId,
            CheckoutUrl: link.ShortUrl));
    }

    /// <summary>
    /// Records a payment the app reports as finished. A Razorpay payment counts once its
    /// Checkout signature checks out with the farm's key secret; a Stripe payment is read back
    /// from the Checkout Session with the farm's key. The webhook records the same payment
    /// once; whichever comes first wins.
    /// </summary>
    private static async Task<IResult> VerifyPaymentAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromBody] VerifyPaymentRequest request,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] SecretBox secrets,
        [FromServices] IRazorpayClient razorpay,
        [FromServices] IStripeClient stripe,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        var provider = EndpointHelpers.TrimOrNull(request.Provider)?.ToLowerInvariant() ?? GatewayPayments.Razorpay;
        if (!GatewayPayments.Providers.Contains(provider))
        {
            return EndpointHelpers.Invalid("provider", "Provider must be razorpay or stripe.");
        }

        var externalId = provider == GatewayPayments.Stripe
            ? EndpointHelpers.TrimOrNull(request.SessionId)
            : EndpointHelpers.TrimOrNull(request.RazorpayOrderId);
        var paymentId = EndpointHelpers.TrimOrNull(request.RazorpayPaymentId);
        if (provider == GatewayPayments.Stripe && externalId is null)
        {
            return EndpointHelpers.Invalid("sessionId", "Send the Stripe Checkout Session id.");
        }

        if (provider == GatewayPayments.Razorpay && (externalId is null || paymentId is null || EndpointHelpers.TrimOrNull(request.RazorpaySignature) is null))
        {
            return EndpointHelpers.Invalid("razorpaySignature", "Send the order id, payment id and signature Razorpay Checkout returned.");
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, null, user, cancellationToken) is not { } member)
        {
            return OrganizationAuthorization.CallerId(user) is null ? Results.Unauthorized() : NotFound();
        }

        if (await LoadOneAsync(conn, null, member, id, cancellationToken) is not { } order)
        {
            return NotFound();
        }

        var link = await GatewayPayments.FindByExternalIdAsync(conn, null, order.FarmId, provider, externalId!, cancellationToken);
        if (link is null || link.SalesOrderId != id || link.Kind != GatewayPayments.CheckoutKind)
        {
            return EndpointHelpers.NotFound($"No {GatewayPayments.DisplayName(provider)} payment for this order with that id.");
        }

        string status;
        decimal amountPaid;
        IReadOnlyList<GatewayPayments.CapturedPayment> payments;
        if (provider == GatewayPayments.Stripe)
        {
            if (await StripeEndpoints.CredentialsAsync(dataSource, secrets, order.FarmId, cancellationToken) is not { } keys)
            {
                return StripeEndpoints.NotConnected();
            }

            try
            {
                var session = await stripe.GetCheckoutSessionAsync(keys.Credentials, link.ExternalId, cancellationToken);
                (status, amountPaid, payments) = (session.LinkStatus, session.AmountPaid, session.Payments);
            }
            catch (StripeApiException)
            {
                return Results.Accepted($"/api/v1/buyer/orders/{id}", order);
            }
        }
        else
        {
            if (await RazorpayEndpoints.CredentialsAsync(dataSource, secrets, order.FarmId, cancellationToken) is not { } keys)
            {
                return RazorpayEndpoints.NotConnected();
            }

            if (!RazorpayEndpoints.IsValidCheckoutSignature(link.ExternalId, paymentId!, request.RazorpaySignature, keys.Credentials.KeySecret))
            {
                return Results.Problem(
                    "Razorpay's signature for this payment does not match. If money left your account, the farm will see it once Razorpay confirms it.",
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Payment not verified");
            }

            try
            {
                var remote = await razorpay.GetOrderAsync(keys.Credentials, link.ExternalId, cancellationToken);
                var captured = await razorpay.GetOrderPaymentsAsync(keys.Credentials, link.ExternalId, cancellationToken);
                (status, amountPaid, payments) = (remote.Status == "paid" ? "paid" : link.Status, remote.AmountPaid, GatewayPayments.Captured(captured).ToList());
            }
            catch (RazorpayApiException)
            {
                return Results.Accepted($"/api/v1/buyer/orders/{id}", order);
            }
        }

        await GatewayPayments.ApplyAndPublishAsync(conn, link, status, amountPaid, payments, realtime, cancellationToken);
        return Results.Ok(await LoadOneAsync(conn, null, member, id, cancellationToken));
    }

    // ----------------------------------------------------------------------------- helpers

    private static IResult? ValidateCreate(CreateRequest request)
    {
        if (request.FarmId == Guid.Empty)
        {
            return EndpointHelpers.Invalid("farmId", "Pick the farm to order from.");
        }

        if (request.LocationId == Guid.Empty)
        {
            return EndpointHelpers.Invalid("locationId", "Pick the outlet you are ordering for.");
        }

        if (request.DeliveryDate == default)
        {
            return EndpointHelpers.Invalid("deliveryDate", "Pick a delivery date.");
        }

        if (request.Lines is not { Count: > 0 } lines)
        {
            return EndpointHelpers.Invalid("lines", "Add at least one product.");
        }

        if (lines.Count > MaxLines)
        {
            return EndpointHelpers.Invalid("lines", $"An order can have at most {MaxLines} products.");
        }

        if (lines.Any(l => l.ProductId == Guid.Empty || l.Quantity is < 1 or > MaxQuantity))
        {
            return EndpointHelpers.Invalid("lines", $"Each product needs a quantity from 1 to {MaxQuantity}.");
        }

        if (lines.Select(l => l.ProductId).Distinct().Count() != lines.Count)
        {
            return EndpointHelpers.Invalid("lines", "List each product once.");
        }

        if (EndpointHelpers.TrimOrNull(request.Note) is { Length: > 1000 })
        {
            return EndpointHelpers.Invalid("note", "Keep the note under 1000 characters.");
        }

        if (EndpointHelpers.TrimOrNull(request.PoNumber) is { Length: > 60 })
        {
            return EndpointHelpers.Invalid("poNumber", "Keep the PO number under 60 characters.");
        }

        return null;
    }

    private static string Hash(CreateRequest request)
    {
        var canonical = JsonSerializer.Serialize(new
        {
            request.FarmId,
            request.LocationId,
            request.DeliveryDate,
            Lines = request.Lines!.Select(l => new { l.ProductId, l.Quantity }),
            Note = EndpointHelpers.TrimOrNull(request.Note),
            PoNumber = EndpointHelpers.TrimOrNull(request.PoNumber),
            AllowSubstitutes = request.AllowSubstitutes ?? true,
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    /// <summary>
    /// The order an earlier request with the same key placed (or held, with <paramref name="includeHolds"/>), or a
    /// conflict when the key came with a different order.
    /// </summary>
    private static async Task<IResult?> ReplayAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, BuyerMembership member, Guid key, string requestHash, bool includeHolds, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            select id, request_hash
            from (
                select sales_order_id as id, request_hash, 0 as rank from public.buyer_orders
                where buyer_business_id = @business_id and idempotency_key = @key
                union all
                select id, request_hash, 1 from public.buyer_order_approvals
                where @include_holds and buyer_business_id = @business_id and idempotency_key = @key
            ) placed
            order by rank
            limit 1
            """);
        cmd.Parameters.AddWithValue("include_holds", includeHolds);
        cmd.Parameters.AddWithValue("business_id", member.BusinessId);
        cmd.Parameters.AddWithValue("key", key);
        Guid orderId;
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            if (reader.GetString(1) != requestHash)
            {
                return Results.Problem(
                    "This Idempotency-Key was already used for a different order.",
                    statusCode: StatusCodes.Status422UnprocessableEntity,
                    title: "Idempotency key reused");
            }

            orderId = reader.GetGuid(0);
        }

        return Results.Ok(await LoadOneAsync(conn, tx, member, orderId, cancellationToken));
    }

    /// <param name="ProductSubtotal">The products before discount, at the prices the buyer sees, without the delivery fee.</param>
    private sealed record PricedOrder(
        Dictionary<Guid, BuyerProductResponse> Products,
        List<OrderLineAmounts> Amounts,
        decimal ProductSubtotal,
        OrderHeaderAmounts Header,
        decimal DeliveryFee,
        OrderLineAmounts? FeeLine);

    private static IResult DateClosed(FarmOutlet outlet, DateOnly deliveryDate)
    {
        var next = outlet.OpenDates(1);
        var detail = next.Count > 0
            ? $"{outlet.FarmName} cannot deliver to {outlet.OutletName} on {deliveryDate:ddd d MMM}. The next open date is {next[0]:ddd d MMM}."
            : $"{outlet.FarmName} has no open delivery dates for {outlet.OutletName} right now.";
        return Results.Problem(detail, statusCode: StatusCodes.Status409Conflict, title: "Delivery date closed");
    }

    /// <summary>Prices the lines at the outlet's prices, with its delivery fee, and checks its delivery area's minimum.</summary>
    private static async Task<(IResult? Problem, PricedOrder? Priced)> PriceAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, FarmOutlet outlet, IReadOnlyList<LineRequest> lines, CancellationToken cancellationToken)
    {
        var productIds = lines.Select(l => l.ProductId).ToArray();
        var products = await BuyerCatalogEndpoints.LoadProductsAsync(conn, tx, outlet, productIds, cancellationToken);
        if (lines.FirstOrDefault(l => !products.ContainsKey(l.ProductId)) is { } missing)
        {
            return (EndpointHelpers.Invalid("lines", $"{outlet.FarmName} no longer sells one of these products ({missing.ProductId}). Refresh the catalog and try again."), null);
        }

        var amounts = lines
            .Select(l => OrderAmounts.Line(
                l.Quantity,
                products[l.ProductId].SellingPrice,
                products[l.ProductId].TaxRatePercent,
                outlet.Discount,
                products[l.ProductId].PriceIncludesTax))
            .ToList();
        var productTotals = OrderAmounts.Header(amounts);
        var netSubtotal = productTotals.Shown - productTotals.Discount;
        if (outlet.Zone is { MinimumOrder: > 0 } zone && netSubtotal < zone.MinimumOrder)
        {
            return (Results.Problem(
                $"{outlet.FarmName} needs at least {Money(zone.MinimumOrder, outlet.Currency)} per order to {zone.Name}; this order is {Money(netSubtotal, outlet.Currency)}.",
                statusCode: StatusCodes.Status409Conflict,
                title: "Below the minimum order"), null);
        }

        var deliveryFee = outlet.DeliveryFeeFor(netSubtotal);
        var feeLine = deliveryFee > 0 ? OrderAmounts.DeliveryFee(deliveryFee) : null;
        var header = OrderAmounts.Header(feeLine is null ? amounts : [.. amounts, feeLine]);
        return (null, new PricedOrder(products, amounts, productTotals.Shown, header, deliveryFee, feeLine));
    }

    /// <summary>
    /// Checks an order of <paramref name="total"/> against the outlet's credit limit (drafts are not counted in what it
    /// owes). With overdue invoices it is not refused but paid on delivery. <paramref name="afterLock"/> runs once the
    /// customer's credit lock is held and can answer instead.
    /// </summary>
    private static async Task<(IResult? Problem, bool PayOnDelivery)> CheckCreditAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, FarmOutlet outlet, decimal total, Func<Task<IResult?>>? afterLock, CancellationToken cancellationToken)
    {
        if (outlet.PaymentMode != BuyerCatalogEndpoints.PaymentModes.Credit)
        {
            return (null, false);
        }

        if (outlet.CreditLimit is not null)
        {
            // Held to commit, so a concurrent order for the same customer sees this one before checking its own limit.
            await using (var lockCmd = EndpointHelpers.Sql(conn, tx, "select pg_advisory_xact_lock(hashtextextended(@key, 0))"))
            {
                lockCmd.Parameters.AddWithValue("key", $"buyer_credit:{outlet.CustomerId}");
                await lockCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            if (afterLock is not null && await afterLock() is { } answer)
            {
                return (answer, false);
            }
        }

        var (outstanding, overdue) = await BuyerCatalogEndpoints.BalanceAsync(conn, tx, outlet, cancellationToken);
        if (overdue > 0)
        {
            return (null, true);
        }

        if (outlet.CreditLimit is { } limit && outstanding + total > limit)
        {
            return (Results.Problem(
                $"This order would take what you owe {outlet.FarmName} to {Money(outstanding + total, outlet.Currency)}, over your {Money(limit, outlet.Currency)} credit limit. Pay an invoice first, or order less.",
                statusCode: StatusCodes.Status409Conflict,
                title: "Over the credit limit"), false);
        }

        return (null, false);
    }

    /// <summary>The order's product lines, numbered from 1, then its delivery fee line when it has one.</summary>
    private static async Task InsertLinesAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        FarmOutlet outlet,
        Guid orderId,
        IReadOnlyList<LineRequest> lines,
        PricedOrder priced,
        Guid userId,
        CancellationToken cancellationToken)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            await using var insertLine = EndpointHelpers.Sql(conn, tx, """
                insert into public.sales_order_lines (
                    organization_id, sales_order_id, product_id, line_number, product_name, product_sku,
                    quantity_ordered, unit_price, tax_rate_percent, price_includes_tax, discount_percent, updated_by_user_id)
                values (@org_id, @order_id, @product_id, @line_number, @name, @sku, @quantity, @price, @tax, @tax_inside, @discount, @user_id)
                """);
            var product = priced.Products[lines[i].ProductId];
            var amount = priced.Amounts[i];
            insertLine.Parameters.AddWithValue("org_id", outlet.OrganizationId);
            insertLine.Parameters.AddWithValue("order_id", orderId);
            insertLine.Parameters.AddWithValue("product_id", product.Id);
            insertLine.Parameters.AddWithValue("line_number", (short)(i + 1));
            insertLine.Parameters.AddWithValue("name", product.Name);
            insertLine.Parameters.AddWithValue("sku", product.Sku);
            insertLine.Parameters.AddWithValue("quantity", lines[i].Quantity);
            insertLine.Parameters.AddWithValue("price", amount.UnitPrice);
            insertLine.Parameters.AddWithValue("tax", amount.TaxRatePercent);
            insertLine.Parameters.AddWithValue("tax_inside", amount.PriceIncludesTax);
            insertLine.Parameters.AddWithValue("discount", amount.DiscountPercent);
            insertLine.Parameters.AddWithValue("user_id", userId);
            await insertLine.ExecuteNonQueryAsync(cancellationToken);
        }

        if (priced.FeeLine is { } feeLine)
        {
            await using var insertFee = EndpointHelpers.Sql(conn, tx, """
                insert into public.sales_order_lines (
                    organization_id, sales_order_id, line_kind, product_id, line_number, product_name, product_sku,
                    quantity_ordered, quantity_allocated, unit_price, tax_rate_percent, discount_percent, updated_by_user_id)
                values (@org_id, @order_id, @kind, null, @line_number, @name, '', 1, 1, @price, 0, 0, @user_id)
                """);
            insertFee.Parameters.AddWithValue("org_id", outlet.OrganizationId);
            insertFee.Parameters.AddWithValue("order_id", orderId);
            insertFee.Parameters.AddWithValue("kind", SalesOrderLineKinds.DeliveryFee);
            insertFee.Parameters.AddWithValue("line_number", (short)(lines.Count + 1));
            insertFee.Parameters.AddWithValue("name", SalesOrderLineKinds.DeliveryFeeName);
            insertFee.Parameters.AddWithValue("price", feeLine.UnitPrice);
            insertFee.Parameters.AddWithValue("user_id", userId);
            await insertFee.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task InsertSalesOrderAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        FarmOutlet outlet,
        Guid orderId,
        string? orderNumber,
        CreateRequest request,
        string? note,
        string? poNumber,
        string? placedBy,
        OrderHeaderAmounts header,
        decimal deliveryFee,
        decimal total,
        Guid userId,
        CancellationToken cancellationToken)
    {
        var internalNote = string.Join(' ', new[]
        {
            $"Placed in the buyer app{(placedBy is null ? string.Empty : $" by {placedBy}")} for {outlet.OutletName}.",
            poNumber is null ? null : $"PO {poNumber}.",
            deliveryFee > 0 ? $"Includes a {Money(deliveryFee, outlet.Currency)} delivery fee." : null,
            request.AllowSubstitutes == false ? "No substitutes." : null,
        }.Where(s => s is not null));

        for (var attempt = 1; ; attempt++)
        {
            await tx.SaveAsync("order_number", cancellationToken);
            try
            {
                await using var insert = EndpointHelpers.Sql(conn, tx, """
                    insert into public.sales_orders (
                        id, organization_id, facility_id, customer_id, customer_location_id, order_number, status, payment_status,
                        order_date, target_delivery_date, currency, subtotal_amount, discount_amount, tax_amount, total_amount,
                        delivery_recipient_name, delivery_phone, delivery_email, delivery_address_line1, delivery_address_line2,
                        delivery_city, delivery_state_province, delivery_postal_code, delivery_country, delivery_instructions,
                        customer_notes, internal_notes, updated_by_user_id)
                    values (
                        @id, @org_id, @facility_id, @customer_id, @customer_location_id, @order_number, 'draft', 'pending',
                        @today, @delivery_date, @currency, @subtotal, @discount, @tax, @total,
                        @recipient, @phone, @email, @line1, @line2, @city, @province, @postal, @country, @instructions,
                        @note, @internal_note, @user_id)
                    """);
                insert.Parameters.AddWithValue("id", orderId);
                insert.Parameters.AddWithValue("org_id", outlet.OrganizationId);
                insert.Parameters.AddWithValue("facility_id", outlet.FacilityId);
                insert.Parameters.AddWithValue("customer_id", outlet.CustomerId);
                insert.Parameters.AddWithValue("customer_location_id", outlet.CustomerLocationId);
                insert.Parameters.AddWithValue(
                    "order_number",
                    attempt == 1 && orderNumber is not null
                        ? orderNumber
                        : await OrderNumbers.NextAsync(conn, tx, outlet.OrganizationId, OrderNumbers.Tatsoi, cancellationToken));
                insert.Parameters.AddWithValue("today", outlet.Today);
                insert.Parameters.AddWithValue("delivery_date", request.DeliveryDate);
                insert.Parameters.AddWithValue("currency", outlet.Currency);
                insert.Parameters.AddWithValue("subtotal", header.Subtotal);
                insert.Parameters.AddWithValue("discount", header.Discount);
                insert.Parameters.AddWithValue("tax", header.Tax);
                insert.Parameters.AddWithValue("total", total);
                insert.Parameters.AddWithValue("recipient", BuyerOutlets.Clip(outlet.ContactName ?? outlet.OutletName, 150));
                insert.Parameters.AddTyped("phone", NpgsqlDbType.Varchar, outlet.Phone);
                insert.Parameters.AddTyped("email", NpgsqlDbType.Varchar, outlet.CustomerEmail);
                insert.Parameters.AddWithValue("line1", outlet.AddressLine1);
                insert.Parameters.AddTyped("line2", NpgsqlDbType.Varchar, outlet.AddressLine2);
                insert.Parameters.AddWithValue("city", outlet.City);
                insert.Parameters.AddTyped("province", NpgsqlDbType.Varchar, outlet.StateProvince);
                insert.Parameters.AddWithValue("postal", outlet.PostalCode);
                insert.Parameters.AddWithValue("country", outlet.Country);
                insert.Parameters.AddTyped("instructions", NpgsqlDbType.Text, outlet.Instructions);
                insert.Parameters.AddTyped("note", NpgsqlDbType.Text, note);
                insert.Parameters.AddWithValue("internal_note", internalNote);
                insert.Parameters.AddWithValue("user_id", userId);
                await insert.ExecuteNonQueryAsync(cancellationToken);
                return;
            }
            catch (PostgresException exception) when (
                exception is { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "uq_sales_orders_org_number" }
                && attempt < MaxOrderNumberAttempts)
            {
                await tx.RollbackAsync("order_number", cancellationToken);
            }
        }
    }

    internal static async Task<string?> MemberNameAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid memberId, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            select coalesce(nullif(btrim(name), ''), invited_email) from public.buyer_business_members where id = @id
            """);
        cmd.Parameters.AddWithValue("id", memberId);
        return await cmd.ExecuteScalarAsync(cancellationToken) is string name ? BuyerOutlets.Clip(name, 150) : null;
    }

    private static async Task<(Guid Id, DateTimeOffset At)> RaiseAlertAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid orderId, string title, string message, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            insert into public.system_alerts (organization_id, alert_type, severity, title, message, entity_type, entity_id)
            values (@org_id, @type, 'info', @title, @message, @type, @id)
            on conflict (organization_id, entity_id, alert_type) do update
            set title = excluded.title, message = excluded.message, is_dismissed = false, is_read = false, created_at = now()
            returning id, created_at
            """);
        cmd.Parameters.AddWithValue("org_id", orgId);
        cmd.Parameters.AddWithValue("type", AlertType);
        cmd.Parameters.AddWithValue("title", title);
        cmd.Parameters.AddWithValue("message", message);
        cmd.Parameters.AddWithValue("id", orderId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return (reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1));
    }

    private static readonly string[] Stages = ["confirmed", "in_preparation", "packed", "out_for_delivery", "delivered"];

    /// <summary>When the order reached each stage up to its current one; a stage it went back from is left out.</summary>
    private static List<BuyerOrderStage> Progress(NpgsqlDataReader reader, string status)
    {
        var reached = Array.IndexOf(Stages, status);
        var progress = new List<BuyerOrderStage>();
        for (var i = 0; i <= reached; i++)
        {
            if (!reader.IsDBNull(25 + i))
            {
                progress.Add(new BuyerOrderStage(Stages[i], reader.GetFieldValue<DateTimeOffset>(25 + i)));
            }
        }

        return progress;
    }

    private static async Task<BuyerOrderResponse?> LoadOneAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, BuyerMembership member, Guid orderId, CancellationToken cancellationToken) =>
        (await LoadOrdersAsync(conn, tx, member, orderId, null, null, "all", 1, cancellationToken)).FirstOrDefault();

    /// <summary>The business's orders at the outlets the caller covers, newest delivery first.</summary>
    private static async Task<List<BuyerOrderResponse>> LoadOrdersAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        BuyerMembership member,
        Guid? orderId,
        Guid? farmId,
        Guid? locationId,
        string filter,
        int limit,
        CancellationToken cancellationToken)
    {
        var orders = new List<BuyerOrderResponse>();
        await using (var cmd = new NpgsqlCommand($"""
            select so.id, so.order_number, so.organization_id, o.name, bo.buyer_location_id, coalesce(bl.name, cl.name),
                   so.status::text, bo.cancelled_by_buyer_at is not null, so.payment_status::text,
                   {OrderPayments.PaidSql("so")},
                   coalesce(cl.payment_terms, c.payment_terms)::text, coalesce(cl.payment_terms_days, c.payment_terms_days)::int,
                   {BuyerCatalogEndpoints.PaymentProvidersSql("so.organization_id")},
                   so.target_delivery_date, bo.created_at, bo.placed_by_name, so.currency,
                   so.subtotal_amount - tax.fee + tax.inside,
                   so.discount_amount,
                   so.tax_amount - tax.inside, bo.delivery_fee, so.total_amount, so.customer_notes, bo.po_number, bo.allow_substitutes,
                   so.confirmed_at, so.in_preparation_at, so.packed_at, so.delivery_started_at, so.delivered_at,
                   bo.pay_on_delivery, inv.id, inv.balance_due,
                   boa.decided_by_name, boa.decided_at, boa.threshold, boa.expires_at,
                   coalesce(so.delivered_at, so.updated_at), bo.standing_order_id,
                   coalesce(tm.dropped, 0), coalesce(tm.collected, 0), tax.inside
            from public.buyer_orders bo
            join public.sales_orders so on so.id = bo.sales_order_id and so.organization_id = bo.organization_id
            left join public.customer_tray_movements tm on tm.sales_order_id = so.id
            join public.organizations o on o.id = so.organization_id
            left join public.buyer_order_approvals boa on boa.id = so.id and boa.status = 'approved'
            join public.customers c on c.id = so.customer_id
            left join public.customer_locations cl on cl.id = so.customer_location_id
            left join public.buyer_locations bl on bl.id = bo.buyer_location_id
            cross join lateral (
                select coalesce(sum(l.line_subtotal) filter (where l.line_kind = 'delivery_fee'), 0) as fee,
                       coalesce(sum(l.line_tax) filter (where l.price_includes_tax), 0) as inside
                from public.sales_order_lines l
                where l.sales_order_id = so.id and l.organization_id = so.organization_id
            ) tax
            left join lateral (
                select i.id, i.balance_due from public.invoices i
                where i.sales_order_id = so.id and i.organization_id = so.organization_id
                  and i.status in ('issued', 'partially_paid', 'overdue', 'paid')
                order by i.created_at desc
                limit 1
            ) inv on true
            where bo.buyer_business_id = @business_id
              and (cardinality(@locations) = 0 or bo.buyer_location_id = any(@locations))
              and (@order_id::uuid is null or so.id = @order_id)
              and (@farm_id::uuid is null or so.organization_id = @farm_id)
              and (@location_id::uuid is null or bo.buyer_location_id = @location_id)
              and (@filter = 'all'
                   or (@filter = 'open' and so.status not in ('delivered', 'cancelled'))
                   or (@filter = 'past' and so.status in ('delivered', 'cancelled')))
            order by so.target_delivery_date desc, bo.created_at desc
            limit {limit}
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("business_id", member.BusinessId);
            cmd.Parameters.AddWithValue("locations", member.LocationIds);
            cmd.Parameters.AddTyped("order_id", NpgsqlDbType.Uuid, orderId);
            cmd.Parameters.AddTyped("farm_id", NpgsqlDbType.Uuid, farmId);
            cmd.Parameters.AddTyped("location_id", NpgsqlDbType.Uuid, locationId);
            cmd.Parameters.AddWithValue("filter", filter);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var status = reader.GetString(6);
                var cancelledByBuyer = reader.GetBoolean(7);
                var paymentStatus = reader.GetString(8);
                var paid = reader.GetDecimal(9);
                var total = reader.GetDecimal(21);
                var mode = reader.GetBoolean(30) ? BuyerCatalogEndpoints.PaymentModes.OnDelivery : BuyerCatalogEndpoints.PaymentModeFor(reader.GetString(10));
                var providers = reader.GetFieldValue<string[]>(12);
                Guid? invoiceId = reader.IsDBNull(31) ? null : reader.GetGuid(31);
                var due = invoiceId is null ? total - paid : reader.GetDecimal(32);
                orders.Add(new BuyerOrderResponse(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetGuid(2),
                    reader.GetString(3),
                    reader.GetGuid(4),
                    reader.IsDBNull(5) ? string.Empty : reader.GetString(5),
                    status,
                    status == "cancelled" ? (cancelledByBuyer ? "buyer" : "farm") : null,
                    paymentStatus,
                    paid,
                    mode,
                    mode == BuyerCatalogEndpoints.PaymentModes.Credit ? (reader.IsDBNull(11) ? 0 : reader.GetInt32(11)) : null,
                    providers.Length > 0 && status != "cancelled" && paymentStatus is "pending" or "partially_paid" && due >= 1m,
                    providers,
                    reader.GetFieldValue<DateOnly>(13),
                    reader.GetFieldValue<DateTimeOffset>(14),
                    reader.IsDBNull(15) ? null : reader.GetString(15),
                    reader.GetString(16).Trim(),
                    reader.GetDecimal(17),
                    reader.GetDecimal(18),
                    reader.GetDecimal(19),
                    reader.GetDecimal(20),
                    total,
                    reader.IsDBNull(22) ? null : reader.GetString(22),
                    reader.IsDBNull(23) ? null : reader.GetString(23),
                    reader.GetBoolean(24),
                    status == "draft" && paid == 0 && member.Role != BuyerAccess.Roles.Accounts,
                    [],
                    Progress(reader, status),
                    invoiceId,
                    due,
                    reader.IsDBNull(34)
                        ? null
                        : new BuyerOrderApproval(
                            ApprovalStatuses.Approved,
                            reader.GetDecimal(35),
                            reader.GetFieldValue<DateTimeOffset>(36),
                            false,
                            reader.IsDBNull(33) ? null : reader.GetString(33),
                            reader.GetFieldValue<DateTimeOffset>(34),
                            null),
                    ReportUntil: status == "delivered" ? reader.GetFieldValue<DateTimeOffset>(37) + ProblemWindow : null,
                    StandingOrderId: reader.IsDBNull(38) ? null : reader.GetGuid(38),
                    CanEdit: status == "draft" && paid == 0 && member.Role != BuyerAccess.Roles.Accounts,
                    TraysDropped: reader.GetInt32(39),
                    TraysCollected: reader.GetInt32(40),
                    TaxIncluded: reader.GetDecimal(41)));
            }
        }

        var holds = await LoadHoldsAsync(conn, tx, member, orderId, farmId, locationId, filter, limit, cancellationToken);
        if (orders.Count == 0)
        {
            return holds;
        }

        var lines = orders.ToDictionary(o => o.Id, _ => new List<BuyerOrderLineResponse>());
        await using (var cmd = new NpgsqlCommand("""
            select sales_order_id, product_id, product_name, product_sku, quantity_ordered, quantity_fulfilled,
                   unit_price, discount_percent, line_total
            from public.sales_order_lines
            where sales_order_id = any(@ids) and line_kind = 'product'
            order by sales_order_id, line_number
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("ids", lines.Keys.ToArray());
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                lines[reader.GetGuid(0)].Add(new BuyerOrderLineResponse(
                    reader.GetGuid(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.GetInt32(4),
                    reader.GetInt32(5),
                    OrderAmounts.Money(reader.GetDecimal(6) * (1 - reader.GetDecimal(7) / 100m)),
                    reader.GetDecimal(8)));
            }
        }

        var (changes, problems) = await LoadIssuesAsync(conn, tx, lines.Keys.ToArray(), cancellationToken);
        var placed = orders.Select(o => o with
        {
            Lines = lines[o.Id],
            ChangeRequest = changes.GetValueOrDefault(o.Id),
            Problems = problems.GetValueOrDefault(o.Id) ?? [],
            CanRequestChange = ChangeableStatuses.Contains(o.Status) && member.Role != BuyerAccess.Roles.Accounts
                && changes.GetValueOrDefault(o.Id)?.Status != "pending",
            CanReport = o.ReportUntil > DateTimeOffset.UtcNow,
        });
        return holds.Count == 0
            ? placed.ToList()
            : placed.Concat(holds).OrderByDescending(o => o.DeliveryDate).ThenByDescending(o => o.PlacedAt).Take(limit).ToList();
    }

    /// <summary>An unpaid checkout for the same amount the buyer can still finish (a Stripe one with time to spare).</summary>
    private static async Task<GatewayPayments.LinkRow?> OpenCheckoutAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid orderId, string provider, decimal amount, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, $"""
            select {GatewayPayments.LinkColumns}
            from public.payment_links
            where sales_order_id = @order_id and organization_id = @org_id and kind = 'checkout' and provider = @provider
              and status = 'created' and amount = @amount and created_at > now() - interval '1 day'
              and (expires_at is null or expires_at > now() + interval '15 minutes')
            order by created_at desc
            limit 1
            """);
        cmd.Parameters.AddWithValue("order_id", orderId);
        cmd.Parameters.AddWithValue("org_id", orgId);
        cmd.Parameters.AddWithValue("provider", provider);
        cmd.Parameters.AddWithValue("amount", amount);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? GatewayPayments.ReadLink(reader) : null;
    }

    private static async Task<(string? Name, string? Email, string? Phone)> CheckoutContactAsync(
        NpgsqlConnection conn, BuyerMembership member, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            select nullif(btrim(name), ''), nullif(btrim(invited_email), '') from public.buyer_business_members where id = @id
            """, conn);
        cmd.Parameters.AddWithValue("id", member.MemberId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        string? name = null, email = null;
        if (await reader.ReadAsync(cancellationToken))
        {
            name = reader.IsDBNull(0) ? null : reader.GetString(0);
            email = reader.IsDBNull(1) ? null : reader.GetString(1);
        }

        email ??= EndpointHelpers.TrimOrNull(user.FindFirstValue("email"));
        var phone = EndpointHelpers.TrimOrNull(user.FindFirstValue("phone"));
        return (name, email, phone);
    }

    private static IResult NotFound() => EndpointHelpers.NotFound("No order with that id.");

    private static IResult PaymentConflict(string detail) =>
        Results.Problem(detail, statusCode: StatusCodes.Status409Conflict, title: "Cannot take payment");

    private static string Money(decimal value, string currency) =>
        $"{(currency == "INR" ? "₹" : currency + " ")}{value.ToString("#,0.##", CultureInfo.InvariantCulture)}";

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];
}

/// <param name="Delivered">Cases the farm delivered; 0 until the order is delivered.</param>
/// <param name="UnitPrice">Per unit after the outlet's discount, before tax.</param>
/// <param name="Total">Including tax.</param>
public sealed record BuyerOrderLineResponse(
    Guid ProductId,
    string Name,
    string? Sku,
    int Quantity,
    int Delivered,
    decimal UnitPrice,
    decimal Total);

/// <param name="Status">
/// awaiting_approval (a staff order waiting for an admin; the farm has not seen it), then the farm's order status:
/// draft (waiting for the farm), confirmed, in_preparation, packed, out_for_delivery, delivered or cancelled.
/// </param>
/// <param name="CancelledBy">
/// buyer, farm (the farm declined), approver (an admin declined it) or expired (not approved before the cutoff), when cancelled.
/// </param>
/// <param name="PaymentMode">prepay, on_delivery or credit, as the farm set it for the outlet.</param>
/// <param name="PayOnline">The order can be paid in the app now.</param>
/// <param name="PaymentProviders">The farm's gateways the app can pay with: razorpay and/or stripe.</param>
/// <param name="Subtotal">The products before discount; the delivery fee is not in it.</param>
/// <param name="DeliveryFee">The order's delivery fee line, which <paramref name="Lines"/> leaves out.</param>
/// <param name="Total">Including tax and the delivery fee.</param>
/// <param name="Lines">The products ordered.</param>
/// <param name="Progress">When the farm moved it to each stage it has reached, oldest first.</param>
/// <param name="InvoiceId">The invoice the farm issued once it was delivered.</param>
/// <param name="AmountDue">What is left to pay: the invoice's balance once there is one, else the total less checkout payments.</param>
/// <param name="Approval">For a staff order over the outlet's approval threshold: where its approval stands.</param>
/// <param name="ChangeRequest">The latest change the buyer asked the farm for.</param>
/// <param name="Problems">Problems reported with what was delivered, oldest first.</param>
/// <param name="CanRequestChange">The caller can ask the farm for a change now.</param>
/// <param name="CanReport">The caller can report a problem now (until <paramref name="ReportUntil"/>).</param>
/// <param name="StandingOrderId">The standing order that placed it, if one did.</param>
/// <param name="CanEdit">The caller can change it (PATCH) until the cutoff for its delivery date.</param>
/// <param name="TraysDropped">Live trays left with the outlet when it was delivered.</param>
/// <param name="TraysCollected">Empties the driver took back on that delivery.</param>
public sealed record BuyerOrderResponse(
    Guid Id,
    [property: JsonConverter(typeof(OrderNumberJsonConverter))] string Number,
    Guid FarmId,
    string FarmName,
    Guid LocationId,
    string LocationName,
    string Status,
    string? CancelledBy,
    string PaymentStatus,
    decimal AmountPaid,
    string PaymentMode,
    int? NetDays,
    bool PayOnline,
    IReadOnlyList<string> PaymentProviders,
    DateOnly DeliveryDate,
    DateTimeOffset PlacedAt,
    string? PlacedBy,
    string Currency,
    decimal Subtotal,
    decimal Discount,
    decimal Tax,
    decimal DeliveryFee,
    decimal Total,
    string? Note,
    string? PoNumber,
    bool AllowSubstitutes,
    bool CanCancel,
    IReadOnlyList<BuyerOrderLineResponse> Lines,
    IReadOnlyList<BuyerOrderStage> Progress,
    Guid? InvoiceId = null,
    decimal AmountDue = 0,
    BuyerOrderApproval? Approval = null,
    BuyerChangeRequestResponse? ChangeRequest = null,
    IReadOnlyList<BuyerProblemResponse>? Problems = null,
    bool CanRequestChange = false,
    bool CanReport = false,
    DateTimeOffset? ReportUntil = null,
    Guid? StandingOrderId = null,
    bool CanEdit = false,
    int TraysDropped = 0,
    int TraysCollected = 0,
    decimal TaxIncluded = 0);

/// <param name="Status">pending, approved, declined (by an admin), withdrawn (by whoever placed it) or expired (the cutoff passed first).</param>
/// <param name="Threshold">The outlet's approval threshold the order was over (before tax, with the delivery fee).</param>
/// <param name="ExpiresAt">The farm's cutoff for the delivery date.</param>
/// <param name="CanDecide">The caller can approve or decline it now.</param>
public sealed record BuyerOrderApproval(
    string Status,
    decimal Threshold,
    DateTimeOffset ExpiresAt,
    bool CanDecide,
    string? DecidedBy,
    DateTimeOffset? DecidedAt,
    string? Reason);

/// <param name="Status">confirmed, in_preparation, packed, out_for_delivery or delivered.</param>
public sealed record BuyerOrderStage(string Status, DateTimeOffset At);

/// <summary>
/// What the app needs to take the payment: for razorpay, what it passes to Razorpay Checkout;
/// for stripe, the Checkout page to open and the session id to verify afterwards.
/// </summary>
/// <param name="AmountMinor">In the currency's smallest unit (paise for INR).</param>
public sealed record BuyerCheckoutResponse(
    string Provider,
    decimal Amount,
    long AmountMinor,
    string Currency,
    string FarmName,
    string Description,
    string? Name,
    string? Email,
    string? Phone,
    string? KeyId = null,
    string? RazorpayOrderId = null,
    string? SessionId = null,
    string? CheckoutUrl = null);
