using System.Security.Claims;
using System.Text.Json;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Operations;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Giving money back on a brand's order. Items come off an order that isn't sent yet, and after that they stay on
/// it and are counted as refunded. The refund is saved first and Razorpay is asked second, so money never moves
/// without a record of it.
/// </summary>
public static partial class OrderEndpoints
{
    private const int MaxRefundNote = 500;

    /// <summary>Razorpay doesn't send back less than this.</summary>
    private const decimal SmallestGatewayRefund = 1m;

    /// <summary>After this Razorpay can't send a payment back.</summary>
    private const int GatewayRefundMonths = 6;

    private static void MapRefundRoutes(RouteGroupBuilder group)
    {
        group.MapPost("/{id:guid}/refunds/quote", QuoteRefundAsync).WithName("QuoteOrderRefund").RequirePermission("orders:refund");
        group.MapPost("/{id:guid}/refunds", MakeRefundAsync).WithName("RefundOrder").RequirePermission("orders:refund").WithIdempotency();
        group.MapPost("/{id:guid}/refunds/{refundId:guid}/retry", RetryRefundAsync)
            .WithName("RetryOrderRefund").RequirePermission("orders:refund").WithIdempotency();
        group.MapPost("/{id:guid}/refunds/{refundId:guid}/take-back", TakeBackRefundAsync)
            .WithName("TakeBackOrderRefund").RequirePermission("orders:refund").WithIdempotency();
        group.MapPost("/{id:guid}/refunds/{refundId:guid}/settle", SettleRefundAsync)
            .WithName("SettleOrderRefund").RequirePermission("orders:refund").WithIdempotency();
    }

    /// <summary>Why an order aliased <c>so</c> can't be refunded here, or null when it can: one of <see cref="RefundLocks"/>.</summary>
    private static readonly string RefundLockedSql = $"""
        (case when so.channel in ('shopify', 'woocommerce') then '{RefundLocks.Shop}'
              when so.channel = 'spreadsheet' then '{RefundLocks.Spreadsheet}'
              when {IsPartOfPlanSql} then '{RefundLocks.Subscription}'
              when so.status = 'draft' then '{RefundLocks.Step}'
              when {HasInvoiceSql} then '{RefundLocks.Invoice}'
              when so.status <> 'cancelled' and {HasOpenLinkSql} then '{RefundLocks.Link}' end)
        """;

    /// <summary>What a refund depends on, as one short text, so two people don't refund the same thing.</summary>
    private static readonly string RefundVersionSql = $"""
        md5(concat_ws('|', so.status, so.total_amount, so.reduced_amount, so.refunded_amount, {OrderPayments.PaidSql("so")},
            (select string_agg(concat_ws(':', item.id, item.quantity_ordered, item.refunded_quantity), ',' order by item.id)
             from public.sales_order_lines item
             where item.sales_order_id = so.id and item.organization_id = so.organization_id)))
        """;

    internal sealed record RefundableLine(RefundLine Line, Guid? ProductId, string Name, string Sku, DateOnly? BestBefore);

    /// <param name="Method">How the customer paid: cash, upi, card, bank_transfer, cheque or other.</param>
    /// <param name="WhyByHand">Why Razorpay can't send back a payment it took. Null for one it can, and for one staff took.</param>
    internal sealed record RefundablePayment(Guid Id, decimal Left, string Method, bool? Live, bool ByRazorpay, string? WhyByHand);

    internal sealed record RefundableOrder(
        Guid FacilityId,
        SalesOrderStatus Status,
        string? Locked,
        string Version,
        string Currency,
        DateOnly Today,
        OrderHeaderAmounts Header,
        OrderMoney Money,
        IReadOnlyList<RefundableLine> Lines,
        IReadOnlyList<RefundablePayment> Payments)
    {
        public bool IsUnsent => Status is SalesOrderStatus.Confirmed or SalesOrderStatus.InPreparation or SalesOrderStatus.Packed;
    }

    internal sealed record ChosenItem(RefundableLine Line, int Quantity, RefundShare Share, bool CameBack, bool PutInStock);

    /// <param name="Suggested">What to offer for the chosen items.</param>
    /// <param name="CancelsOrder">Nothing would be left to send.</param>
    /// <param name="Header">The order's totals afterwards.</param>
    internal sealed record WorkedOutRefund(
        IReadOnlyList<ChosenItem> Items,
        decimal ItemsAmount,
        decimal Suggested,
        decimal Amount,
        RefundSplit Split,
        IReadOnlyList<(RefundablePayment? Payment, bool ByRazorpay, decimal Amount)> Parts,
        bool CancelsOrder,
        OrderHeaderAmounts Header)
    {
        public bool HasByHand => Parts.Any(p => !p.ByRazorpay);
    }

    private static async Task<IResult> QuoteRefundAsync(
        Guid id,
        RefundQuoteRequest request,
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IPermissionChecker permissions,
        CancellationToken cancellationToken)
    {
        if (await permissions.IsModuleEnabledAsync(Modules.Farm, cancellationToken))
        {
            return CantRefund(RefundLocks.Step, FarmsDontRefund);
        }

        var orgId = tenant.FarmId.Value;
        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken);
        var keyId = (await RazorpayEndpoints.LoadByOrganizationAsync(dataSource, orgId, cancellationToken))?.KeyId;
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        if (await LoadRefundableAsync(connection, null, orgId, id, keyId, cancellationToken) is not { } order || !scope.Allows(order.FacilityId))
        {
            return Results.NotFound();
        }

        if (order.Locked is { } reason)
        {
            return CantRefund(reason, RefundLocks.Why(reason));
        }

        var (error, refund) = WorkOut(order, request);
        if (refund is null)
        {
            return error!;
        }

        var billed = (await OrderBills.LoadAsync(connection, null, orgId, id, cancellationToken))!;
        return Results.Ok(QuoteOf(order, refund) with
        {
            CreditNote = await CreditNotes.AheadAsync(
                connection,
                billed,
                refund.CancelsOrder ? billed.Price : refund.Split.ReducedBy,
                refund.CancelsOrder ? [] : [.. refund.Items.Select(i => new CreditedItem(
                    i.Line.Line.Id, i.Line.ProductId, i.Line.Line.Kind, i.Quantity, i.Share.Amount))],
                cancellationToken),
        });
    }

    private static async Task<IResult> MakeRefundAsync(
        Guid id,
        RefundOrderRequest request,
        ClaimsPrincipal user,
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IPermissionChecker permissions,
        [FromServices] IRealtimeEventService realtime,
        [FromServices] GatewayRefunds gateway,
        [FromServices] ILoggerFactory logs,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        if (InvalidRefundWords(request.Reason, request.Note, request.HandMethod) is { } invalid)
        {
            return invalid;
        }

        if (await permissions.IsModuleEnabledAsync(Modules.Farm, cancellationToken))
        {
            return CantRefund(RefundLocks.Step, FarmsDontRefund);
        }

        var orgId = tenant.FarmId.Value;
        var canCancel = await permissions.HasPermissionAsync("orders:edit", cancellationToken);
        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken);
        var keyId = (await RazorpayEndpoints.LoadByOrganizationAsync(dataSource, orgId, cancellationToken))?.KeyId;
        Guid facilityId = default;
        Guid? refundId = null;
        var cancelled = false;
        var itemsCameOff = false;
        var saved = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (connection, transaction) =>
        {
            // Two people refunding at once take turns here, and the second one is told that it changed.
            if (await HoldOrderAsync(connection, transaction, orgId, id, cancellationToken) is not { } facility || !scope.Allows(facility))
            {
                return Results.NotFound();
            }

            facilityId = facility;
            var order = (await LoadRefundableAsync(connection, transaction, orgId, id, keyId, cancellationToken))!;
            if (order.Locked is { } reason)
            {
                return CantRefund(reason, RefundLocks.Why(reason));
            }

            if (order.Version != request.Version)
            {
                return RefundChangedMeanwhile();
            }

            var (error, refund) = WorkOut(order, request);
            if (refund is null)
            {
                return error!;
            }

            if (refund.Items.Count == 0 && refund.Amount == 0m)
            {
                return EndpointHelpers.Invalid(nameof(request.Amount), "Choose an item, or enter an amount.");
            }

            if (request.ExpectedAmount != refund.Split.Back)
            {
                return RefundAmountChanged(refund.Split.Back, order.Currency);
            }

            if (refund.CancelsOrder != request.CancelsOrder)
            {
                return refund.CancelsOrder ? NothingLeftToSend() : RefundChangedMeanwhile();
            }

            if (MissingHandMethod(refund.HasByHand, request.HandMethod) is { } missing)
            {
                return missing;
            }

            if (refund.CancelsOrder)
            {
                if (!canCancel)
                {
                    return PermissionAuthorizationExtensions.PermissionDenied("orders:edit");
                }

                cancelled = true;
                await KeepOutOfStockAsync(
                    connection, transaction, orgId, id,
                    refund.Items.Where(i => !i.PutInStock).Select(i => (i.Line, i.Quantity)), request.Reason!, cancellationToken);
                await CancelNowAsync(connection, transaction, orgId, id, RefundReasons.Label(request.Reason!), itemsCameBack: false, cancellationToken);
                if (refund.Split.Back == 0m)
                {
                    return Results.Ok();
                }
            }

            itemsCameOff = refund.Items.Count > 0;
            refundId = await SaveRefundAsync(
                connection, transaction, orgId, id, order, refund, request.Reason!, request.Note, request.HandMethod, cancellationToken);
            return Results.Ok();
        }, cancellationToken);

        if (!EndpointHelpers.IsSuccess(saved))
        {
            return saved;
        }

        await SendRefundAsync(dataSource, gateway, orgId, refundId);
        // Before it's sent, the parcel gets a bill for what's left in it. After that, a credit note takes it off the bill.
        var bill = await OrderBills.FollowAsync(
            dataSource, logs.CreateLogger("OrderBills"), orgId, id, userId, OrderBills.ItemsRefunded, itemsCameOff);
        return await FinishRefundAsync(dataSource, realtime, orgId, facilityId, id, refundId, cancelled, bill);
    }

    /// <summary>
    /// Tries what failed again: through Razorpay, or by hand when <c>HandMethod</c> says how staff gave it back.
    /// </summary>
    private static async Task<IResult> RetryRefundAsync(
        Guid id,
        Guid refundId,
        RetryRefundRequest request,
        ClaimsPrincipal user,
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IRealtimeEventService realtime,
        [FromServices] GatewayRefunds gateway,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        if (InvalidHandMethod(request.HandMethod) is { } invalid)
        {
            return invalid;
        }

        var orgId = tenant.FarmId.Value;
        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken);
        if (await FindRefundAsync(dataSource, orgId, id, refundId, cancellationToken) is not { } facilityId || !scope.Allows(facilityId))
        {
            return EndpointHelpers.NotFound("Refund not found.");
        }

        var failed = await LoadPartsAsync(dataSource, orgId, refundId, "m.status = 'failed' and m.replaced_by is null", cancellationToken);
        if (failed.Count == 0)
        {
            return CantRetry();
        }

        var again = new List<GatewayRefundPart>();
        foreach (var part in failed)
        {
            // It may have gone through after all, and then trying again would give the money back twice.
            if (!await gateway.WentThroughAsync(part, cancellationToken))
            {
                again.Add(part);
            }
        }

        var tries = new HashSet<Guid>();
        var saved = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (connection, transaction) =>
        {
            foreach (var part in again)
            {
                await using var retry = EndpointHelpers.Sql(connection, transaction, "select private.retry_order_refund(@org_id, @id, @hand_method)");
                retry.Parameters
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("id", NpgsqlDbType.Uuid, part.Id)
                    .AddTyped("hand_method", NpgsqlDbType.Text, EndpointHelpers.TrimOrNull(request.HandMethod));
                tries.Add((Guid)(await retry.ExecuteScalarAsync(cancellationToken))!);
            }

            return Results.Ok();
        }, cancellationToken);

        if (!EndpointHelpers.IsSuccess(saved))
        {
            return saved;
        }

        // Only the new tries. One that still waits for an answer is looked for first, by the check.
        await SendRefundAsync(dataSource, gateway, orgId, refundId, tries);
        return await FinishRefundAsync(dataSource, realtime, orgId, facilityId, id, refundId, cancelled: false);
    }

    /// <summary>
    /// Asks Razorpay about one part now. When it can't tell us, because it isn't connected any more or the brand changed
    /// its account, staff look for it there and say what they saw. Otherwise it would wait forever.
    /// </summary>
    private static async Task<IResult> SettleRefundAsync(
        Guid id,
        Guid refundId,
        SettleRefundRequest request,
        ClaimsPrincipal user,
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IRealtimeEventService realtime,
        [FromServices] GatewayRefunds gateway,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        var orgId = tenant.FarmId.Value;
        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken);
        if (await FindRefundAsync(dataSource, orgId, id, refundId, cancellationToken) is not { } facilityId || !scope.Allows(facilityId))
        {
            return EndpointHelpers.NotFound("Refund not found.");
        }

        var open = await LoadPartsAsync(dataSource, orgId, refundId, "m.status in ('waiting', 'on_its_way')", cancellationToken);
        if (open.FirstOrDefault(p => p.Id == request.PartId) is not { } part)
        {
            // It arrived or failed meanwhile, so the page only needs the news.
            return await FinishRefundAsync(dataSource, realtime, orgId, facilityId, id, refundId, cancelled: false);
        }

        var (_, lookup) = await gateway.CheckAsync(part, cancellationToken);
        if (lookup == RefundLookup.NotNow)
        {
            return CantTellYet("razorpay_not_answering", "Razorpay didn't answer. Nothing changed. Try again in a few minutes.");
        }

        if (lookup == RefundLookup.CantKnow)
        {
            if (request.WentThrough is not { } wentThrough)
            {
                return CantTellYet(
                    "look_in_razorpay", "We can't ask Razorpay about this refund. Look for it in the account the customer paid to, then say if it's there.");
            }

            var saved = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (connection, transaction) =>
            {
                await using var save = EndpointHelpers.Sql(connection, transaction, """
                    select changed from private.record_refund_answer(@org_id, @id, @status, null, @error)
                    """);
                save.Parameters
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("id", NpgsqlDbType.Uuid, part.Id)
                    .AddTyped("status", NpgsqlDbType.Text, wentThrough ? RefundStates.Refunded : RefundStates.Failed)
                    .AddTyped("error", NpgsqlDbType.Text, wentThrough ? null : "Someone looked in Razorpay, and it isn't there.");
                await save.ExecuteNonQueryAsync(cancellationToken);
                return Results.Ok();
            }, cancellationToken);
            if (!EndpointHelpers.IsSuccess(saved))
            {
                return saved;
            }
        }

        return await FinishRefundAsync(dataSource, realtime, orgId, facilityId, id, refundId, cancelled: false);
    }

    /// <summary>
    /// A refund by hand that was recorded by mistake. The money counts as still held again. With <c>Whole</c> there never
    /// was a refund, so the order costs what it did before too, and its credit note is cancelled.
    /// </summary>
    private static async Task<IResult> TakeBackRefundAsync(
        Guid id,
        Guid refundId,
        TakeBackRefundRequest request,
        ClaimsPrincipal user,
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IRealtimeEventService realtime,
        [FromServices] ILoggerFactory logs,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        var orgId = tenant.FarmId.Value;
        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken);
        if (await FindRefundAsync(dataSource, orgId, id, refundId, cancellationToken) is not { } facilityId || !scope.Allows(facilityId))
        {
            return EndpointHelpers.NotFound("Refund not found.");
        }

        var saved = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (connection, transaction) =>
        {
            await using var undo = EndpointHelpers.Sql(connection, transaction, request.Whole
                ? "select @refund_id, private.undo_order_refund(@org_id, @refund_id)"
                : """
                  select m.id, private.take_back_refund(m.organization_id, m.id)
                  from public.order_refund_payments m
                  where m.id = @part_id and m.refund_id = @refund_id and m.organization_id = @org_id
                  """);
            undo.Parameters
                .AddTyped("part_id", NpgsqlDbType.Uuid, request.PartId)
                .AddTyped("refund_id", NpgsqlDbType.Uuid, refundId)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            return await undo.ExecuteScalarAsync(cancellationToken) is null ? EndpointHelpers.NotFound("Refund not found.") : Results.Ok();
        }, cancellationToken);

        if (!EndpointHelpers.IsSuccess(saved))
        {
            return saved;
        }

        await OrderBills.FollowAsync(dataSource, logs.CreateLogger("OrderBills"), orgId, id, userId, OrderBills.ItemsRefunded);
        return await FinishRefundAsync(dataSource, realtime, orgId, facilityId, id, refundId, cancelled: false);
    }

    /// <summary>
    /// Cancels an order, and with <c>now</c> gives back everything the brand holds for it in the same step, because it's
    /// worth nothing from then on.
    /// </summary>
    private static async Task<IResult> CancelWithRefundAsync(
        MicroFarmDbContext db,
        NpgsqlDataSource dataSource,
        IPermissionChecker permissions,
        IRealtimeEventService realtime,
        GatewayRefunds gateway,
        ILoggerFactory logs,
        Guid orgId,
        Guid facilityId,
        Guid userId,
        Guid orderId,
        CancelOrderRequest request,
        CancellationToken cancellationToken)
    {
        if ((InvalidCancelReason(request.Reason) ?? InvalidRefundWords(request.ReasonCode, null, request.HandMethod)) is { } invalid)
        {
            return invalid;
        }

        if (request.Refund is not (null or RefundWhen.Now or RefundWhen.Later))
        {
            return EndpointHelpers.Invalid(nameof(request.Refund), $"Choose {RefundWhen.Now} or {RefundWhen.Later}.");
        }

        if (await permissions.IsModuleEnabledAsync(Modules.Farm, cancellationToken))
        {
            return CantRefund(RefundLocks.Step, FarmsDontRefund);
        }

        var refundNow = request.Refund == RefundWhen.Now;
        if (refundNow && !await permissions.HasPermissionAsync("orders:refund", cancellationToken))
        {
            return PermissionAuthorizationExtensions.PermissionDenied("orders:refund");
        }

        var keyId = (await RazorpayEndpoints.LoadByOrganizationAsync(dataSource, orgId, cancellationToken))?.KeyId;
        Guid? refundId = null;
        var saved = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (connection, transaction) =>
        {
            await HoldOrderAsync(connection, transaction, orgId, orderId, cancellationToken);
            var order = (await LoadRefundableAsync(connection, transaction, orgId, orderId, keyId, cancellationToken))!;
            var back = refundNow ? Math.Max(order.Money.Held, 0m) : 0m;
            var parts = PartsFor(order, back, request.ByHand);
            if (refundNow)
            {
                // Nobody has to pay a cancelled order, so an open payment link doesn't matter.
                if (order.Locked is { } reason and not RefundLocks.Link)
                {
                    return CantRefund(reason, RefundLocks.Why(reason));
                }

                if (request.ExpectedRefund != back)
                {
                    return RefundAmountChanged(back, order.Currency);
                }

                if ((TooSmall(parts, order.Currency) ?? MissingHandMethod(parts.Any(p => !p.ByRazorpay), request.HandMethod)) is { } problem)
                {
                    return problem;
                }
            }

            if (request.KeepOutOfStock && order.IsUnsent)
            {
                await KeepOutOfStockAsync(
                    connection, transaction, orgId, orderId, order.Lines.Select(l => (l, l.Line.Left)), request.ReasonCode!, cancellationToken);
            }

            await CancelNowAsync(
                connection, transaction, orgId, orderId,
                EndpointHelpers.TrimOrNull(request.Reason) ?? RefundReasons.Label(request.ReasonCode!), request.ItemsCameBack, cancellationToken);
            if (back > 0m)
            {
                var refund = new WorkedOutRefund([], 0m, back, back, new RefundSplit(back, 0m), parts, CancelsOrder: true, order.Header);
                refundId = await SaveRefundAsync(
                    connection, transaction, orgId, orderId, order, refund, request.ReasonCode!, null, request.HandMethod, cancellationToken);
            }

            return Results.Ok();
        }, cancellationToken);

        if (!EndpointHelpers.IsSuccess(saved))
        {
            return saved;
        }

        await SendRefundAsync(dataSource, gateway, orgId, refundId);
        await OrderBills.FollowAsync(dataSource, logs.CreateLogger("OrderBills"), orgId, orderId, userId);
        PublishOrder(realtime, orgId, OrderUpdated, orderId, facilityId);
        return await OrderSummaryAsync(db, orderId, CancellationToken.None);
    }

    internal static async Task<Guid?> HoldOrderAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid orderId, CancellationToken cancellationToken)
    {
        await using var hold = EndpointHelpers.Sql(connection, transaction, """
            select facility_id from public.sales_orders where id = @id and organization_id = @org_id for update
            """);
        hold.Parameters.AddTyped("id", NpgsqlDbType.Uuid, orderId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        return await hold.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    /// <param name="keyId">The brand's Razorpay key. Null when it isn't connected.</param>
    internal static async Task<RefundableOrder?> LoadRefundableAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid orgId, Guid orderId, string? keyId, CancellationToken cancellationToken)
    {
        await using var load = new NpgsqlCommand($"""
            select so.facility_id, so.status::text, {RefundLockedSql}, {RefundVersionSql}, btrim(so.currency), private.brand_today(so.organization_id),
                   so.subtotal_amount, so.discount_amount, so.tax_amount, so.total_amount, so.reduced_amount, so.refunded_amount,
                   {OrderPayments.PaidSql("so")}
            from public.sales_orders so
            where so.id = @id and so.organization_id = @org_id;

            select l.id, l.line_kind, l.quantity_ordered, l.refunded_quantity, l.unit_price, l.tax_rate_percent, l.discount_percent,
                   l.price_includes_tax, l.product_id, l.product_name, l.product_sku, l.unit,
                   -- Of the next one to come back: save_order_refund goes through the packs in this order too.
                   (select s.best_by_date
                    from (select k.best_by_date, sum(a.quantity_fulfilled) over (
                              order by k.best_by_date desc nulls first, k.created_at desc, a.id) as so_far
                          from public.sales_order_allocations a
                          join public.packaged_stock k on k.id = a.packaged_stock_id
                          where a.sales_order_line_id = l.id and a.quantity_fulfilled > 0) s
                    where s.so_far > l.refunded_quantity
                    order by s.so_far
                    limit 1)
            from public.sales_order_lines l
            where l.sales_order_id = @id and l.organization_id = @org_id
            order by l.line_kind = 'delivery_fee', l.line_number;

            select p.id, p.amount - coalesce((
                       select sum(m.amount) from public.order_refund_payments m
                       where m.payment_id = p.id and m.organization_id = p.organization_id
                         and m.status in ('{RefundStates.Waiting}', '{RefundStates.OnItsWay}', '{RefundStates.Refunded}')), 0),
                   p.payment_method::text, p.gateway_provider, p.gateway_live, p.gateway_transaction_id is not null,
                   p.created_at > now() - interval '{GatewayRefundMonths} months'
            from public.payments p
            join public.organizations org on org.id = p.organization_id
            where p.sales_order_id = @id and p.organization_id = @org_id and p.status = 'succeeded'
              -- The same money that counts as paid: test payments only while the brand uses test keys.
              and (p.gateway_provider is null or p.gateway_live is true or (p.gateway_live is false and org.payments_sandbox))
            order by p.created_at, p.id;
            """, connection, transaction);
        load.Parameters.AddTyped("id", NpgsqlDbType.Uuid, orderId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        await using var reader = await load.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        PgEnum.TryParse(reader.GetString(1), out SalesOrderStatus status);
        var order = new RefundableOrder(
            reader.GetGuid(0), status, Text(reader, 2), reader.GetString(3), reader.GetString(4), reader.GetFieldValue<DateOnly>(5),
            new OrderHeaderAmounts(reader.GetDecimal(6), reader.GetDecimal(7), reader.GetDecimal(8), reader.GetDecimal(9), 0m, 0m),
            new OrderMoney(reader.GetDecimal(9), reader.GetDecimal(10), reader.GetDecimal(12), reader.GetDecimal(11)),
            [], []);

        var lines = new List<RefundableLine>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            lines.Add(new RefundableLine(
                new RefundLine(
                    reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetDecimal(4), reader.GetDecimal(5),
                    reader.GetDecimal(6), reader.GetBoolean(7), Text(reader, 11)),
                reader.IsDBNull(8) ? null : reader.GetGuid(8),
                reader.GetString(9),
                reader.GetString(10),
                reader.IsDBNull(12) ? null : reader.GetFieldValue<DateOnly>(12)));
        }

        var payments = new List<RefundablePayment>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            bool? live = reader.IsDBNull(4) ? null : reader.GetBoolean(4);
            var why = Text(reader, 3) switch
            {
                null => null,
                GatewayPayments.Razorpay when keyId is null => HandReasons.NotConnected,
                GatewayPayments.Razorpay when GatewayMode.IsLiveKeyId(keyId) != live => HandReasons.OtherAccount,
                GatewayPayments.Razorpay when !reader.GetBoolean(6) => HandReasons.TooOld,
                GatewayPayments.Razorpay when reader.GetBoolean(5) => null,
                _ => HandReasons.OtherAccount,
            };
            payments.Add(new RefundablePayment(
                reader.GetGuid(0), reader.GetDecimal(1), OrderPayments.MethodCode(reader.GetString(2)), live,
                ByRazorpay: !reader.IsDBNull(3) && why is null, why));
        }

        return order with { Lines = lines, Payments = payments };
    }

    /// <summary>What was chosen, worked out: its price, the money that goes back, and which payments it goes back to.</summary>
    internal static (IResult? Error, WorkedOutRefund? Refund) WorkOut(RefundableOrder order, RefundQuoteRequest request)
    {
        var chosen = request.Lines ?? [];
        if (chosen.Count > 0 && order.Status == SalesOrderStatus.Cancelled)
        {
            return (EndpointHelpers.Invalid(nameof(request.Lines), "This order is cancelled, so only the money can go back."), null);
        }

        if (chosen.GroupBy(l => l.LineId).Any(g => g.Count() > 1))
        {
            return (EndpointHelpers.Invalid(nameof(request.Lines), "Send each line once."), null);
        }

        var items = new List<ChosenItem>();
        for (var i = 0; i < chosen.Count; i++)
        {
            if (order.Lines.FirstOrDefault(l => l.Line.Id == chosen[i].LineId) is not { } line)
            {
                return (EndpointHelpers.Invalid($"Lines[{i}].LineId", "That line isn't on this order."), null);
            }

            var quantity = chosen[i].Quantity;
            if (quantity < 1 || quantity > line.Line.Left)
            {
                return (EndpointHelpers.Invalid($"Lines[{i}].Quantity", line.Line.Left == 0
                    ? $"{line.Name} was already refunded."
                    : line.Line.Unit is { } unit
                        ? $"Choose at most {LooseText.Of(line.Line.Left, unit)} of {line.Name}."
                        : $"Choose from 1 to {line.Line.Left} of {line.Name}."), null);
            }

            // Nothing has left yet, so it goes back on the shelf unless staff say no. After that, only when they say yes.
            var isProduct = line.Line.Kind == SalesOrderLineKinds.Product;
            var cameBack = isProduct && !order.IsUnsent && chosen[i].CameBack is true;
            var putInStock = isProduct && (chosen[i].PutInStock ?? order.IsUnsent);
            if (putInStock && !order.IsUnsent && !cameBack)
            {
                return (EndpointHelpers.Invalid($"Lines[{i}].PutInStock", $"{line.Name} has to come back before it can go in stock."), null);
            }

            if (putInStock && !order.IsUnsent && line.BestBefore < order.Today)
            {
                return (EndpointHelpers.Invalid($"Lines[{i}].PutInStock", $"{line.Name} is past its best before date, so it can't be sold again."), null);
            }

            items.Add(new ChosenItem(line, quantity, RefundMath.Share(line.Line, quantity), cameBack, putInStock));
        }

        var itemsAmount = items.Sum(i => i.Share.Amount);
        var suggested = RefundMath.Suggested(order.Money, itemsAmount);
        var amount = request.Amount ?? suggested;
        if (amount < 0m || decimal.Round(amount, 2) != amount)
        {
            return (EndpointHelpers.Invalid(nameof(request.Amount), "Enter an amount above zero, with at most two decimals."), null);
        }

        if (amount > order.Money.Most)
        {
            return (EndpointHelpers.Invalid(
                nameof(request.Amount), $"At most {EndpointHelpers.MoneyText(order.Money.Most, order.Currency)} is left to refund on this order."), null);
        }

        var products = order.Lines.Where(l => l.Line.Kind == SalesOrderLineKinds.Product && l.Line.Left > 0).ToList();
        var cancels = order.IsUnsent && products.Count > 0
            && products.All(l => items.Any(i => i.Line == l && i.Quantity == l.Line.Left));
        var split = RefundMath.Split(order.Money, amount, itemsAmount);
        var parts = PartsFor(order, split.Back, request.ByHand);
        if (TooSmall(parts, order.Currency) is { } small)
        {
            return (small, null);
        }

        return (null, new WorkedOutRefund(
            items, itemsAmount, suggested, amount, split, parts, cancels,
            order.IsUnsent && !cancels ? HeaderWithout(order, items) : order.Header));
    }

    /// <summary>The order's totals once these came off it: what they are now, less what the lines lose.</summary>
    private static OrderHeaderAmounts HeaderWithout(RefundableOrder order, IReadOnlyList<ChosenItem> items)
    {
        var before = OrderAmounts.Header(items.Select(i => i.Line.Line.Of(i.Line.Line.Ordered)));
        var after = OrderAmounts.Header(items
            .Where(i => i.Line.Line.Ordered > i.Quantity)
            .Select(i => i.Line.Line.Of(i.Line.Line.Ordered - i.Quantity)));
        var header = order.Header;
        return new(
            Math.Max(header.Subtotal - before.Subtotal + after.Subtotal, 0m),
            Math.Max(header.Discount - before.Discount + after.Discount, 0m),
            Math.Max(header.Tax - before.Tax + after.Tax, 0m),
            Math.Max(header.Total - before.Total + after.Total, 0m),
            0m,
            0m);
    }

    private static List<(RefundablePayment? Payment, bool ByRazorpay, decimal Amount)> PartsFor(RefundableOrder order, decimal back, bool byHand)
    {
        var payments = order.Payments.ToDictionary(p => p.Id);
        return RefundMath.Parts(back, [.. order.Payments.Select(p => new PaidPart(p.Id, p.Left, p.ByRazorpay))])
            .Select(part => (part.Part.Id is { } id ? payments[id] : null, part.Part.ByRazorpay && !byHand, part.Amount))
            .ToList();
    }

    /// <param name="counter">Who makes it at a counter, where nobody is signed in. Null on the order's page.</param>
    internal static async Task<Guid> SaveRefundAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid orderId,
        RefundableOrder order,
        WorkedOutRefund refund,
        string reason,
        string? note,
        string? handMethod,
        CancellationToken cancellationToken,
        RefundAtCounter? counter = null)
    {
        // A cancelled order is worth only what the brand keeps on purpose.
        var isCancelled = refund.CancelsOrder || order.Status == SalesOrderStatus.Cancelled;
        var worth = isCancelled ? order.Money.Held - refund.Split.Back : order.Money.Worth - refund.Split.ReducedBy;
        var body = new Dictionary<string, object?>
        {
            ["amount"] = refund.Split.Back,
            // Cancelling already made it worth nothing.
            ["reduced_by"] = isCancelled ? 0m : refund.Split.ReducedBy,
            ["reduced_amount"] = refund.Header.Total - worth,
            ["reason"] = reason,
            ["note"] = EndpointHelpers.TrimOrNull(note),
            ["items"] = (isCancelled ? [] : refund.Items).Select(i => new Dictionary<string, object?>
            {
                ["line_id"] = i.Line.Line.Id,
                ["quantity"] = i.Quantity,
                ["amount"] = i.Share.Amount,
                ["tax"] = i.Share.Tax,
                ["came_back"] = i.CameBack,
                ["put_in_stock"] = i.PutInStock,
            }).ToArray(),
            ["totals"] = new Dictionary<string, object?>
            {
                ["subtotal"] = refund.Header.Subtotal,
                ["discount"] = refund.Header.Discount,
                ["tax"] = refund.Header.Tax,
                ["total"] = refund.Header.Total,
            },
            ["payments"] = refund.Parts.Select(p => new Dictionary<string, object?>
            {
                ["payment_id"] = p.Payment?.Id,
                ["method"] = p.ByRazorpay ? "razorpay" : "by_hand",
                ["hand_method"] = p.ByRazorpay ? null : EndpointHelpers.TrimOrNull(handMethod),
                ["amount"] = p.Amount,
                ["live"] = p.ByRazorpay ? p.Payment?.Live : null,
            }).ToArray(),
        };
        if (counter is not null)
        {
            body["counter"] = new Dictionary<string, object?>
            {
                ["id"] = counter.Id,
                ["counter_id"] = counter.CounterId,
                ["staff_id"] = counter.StaffId,
                ["approved_by"] = counter.ApprovedBy,
            };
        }

        await using var save = EndpointHelpers.Sql(connection, transaction, "select private.save_order_refund(@org_id, @id, @refund)");
        save.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("id", NpgsqlDbType.Uuid, orderId)
            .AddTyped("refund", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(body));
        return (Guid)(await save.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task KeepOutOfStockAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid orderId,
        IEnumerable<(RefundableLine Line, int Quantity)> items,
        string reason,
        CancellationToken cancellationToken)
    {
        var products = items.Where(i => i.Line.ProductId is not null)
            .Select(i => new Dictionary<string, object?> { ["line_id"] = i.Line.Line.Id, ["quantity"] = i.Quantity })
            .ToArray();
        if (products.Length == 0)
        {
            return;
        }

        await using var keep = EndpointHelpers.Sql(connection, transaction, "select private.keep_out_of_stock(@org_id, @id, @items, @reason)");
        keep.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("id", NpgsqlDbType.Uuid, orderId)
            .AddTyped("items", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(products))
            .AddTyped("reason", NpgsqlDbType.Text, reason);
        await keep.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task CancelNowAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid orderId,
        string? reason,
        bool itemsCameBack,
        CancellationToken cancellationToken)
    {
        await using var cancel = EndpointHelpers.Sql(connection, transaction, itemsCameBack
            ? "select private.cancel_returned_order(@org_id, @id, @reason)"
            : "select public.cancel_sales_order(@org_id, @id, @reason)");
        cancel.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("id", NpgsqlDbType.Uuid, orderId)
            .AddTyped("reason", NpgsqlDbType.Text, EndpointHelpers.TrimOrNull(reason));
        await cancel.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The refund is saved. Razorpay hears about it now, even if the person has closed the page by then.</summary>
    /// <param name="only">The parts that are new. Null for a refund that was just made, where all of them are.</param>
    internal static async Task SendRefundAsync(
        NpgsqlDataSource dataSource, GatewayRefunds gateway, Guid orgId, Guid? refundId, IReadOnlySet<Guid>? only = null)
    {
        if (refundId is not { } saved)
        {
            return;
        }

        var parts = await LoadPartsAsync(dataSource, orgId, saved, "m.status = 'waiting' and m.gateway_refund_id is null", CancellationToken.None);
        await Task.WhenAll(parts.Where(part => only?.Contains(part.Id) != false).Select(part => gateway.SendAsync(part, CancellationToken.None)));
    }

    private static async Task<IResult> FinishRefundAsync(
        NpgsqlDataSource dataSource,
        IRealtimeEventService realtime,
        Guid orgId,
        Guid facilityId,
        Guid orderId,
        Guid? refundId,
        bool cancelled,
        OrderBillNote? bill = null)
    {
        PublishOrder(realtime, orgId, OrderUpdated, orderId, facilityId);
        var payments = (await OrderPayments.LoadSummaryAsync(dataSource, orgId, orderId, CancellationToken.None))!;
        GatewayRefunds.Publish(realtime, orgId, orderId, payments.PaymentStatus);
        return Results.Ok(new RefundMadeResponse(refundId, cancelled, payments) { CreditNotes = bill?.CreditNotes ?? [] });
    }

    /// <summary>The parts of a refund that Razorpay makes.</summary>
    private static async Task<List<GatewayRefundPart>> LoadPartsAsync(
        NpgsqlDataSource dataSource, Guid orgId, Guid refundId, string which, CancellationToken cancellationToken)
    {
        await using var load = dataSource.CreateCommand($"""
            select m.id, r.sales_order_id, m.status, m.amount, p.gateway_transaction_id, m.gateway_refund_id
            from public.order_refund_payments m
            join public.order_refunds r on r.id = m.refund_id and r.organization_id = m.organization_id
            join public.payments p on p.id = m.payment_id and p.organization_id = m.organization_id
            where m.refund_id = @refund_id and m.organization_id = @org_id and m.method = 'razorpay' and {which}
            order by m.created_at, m.id
            """);
        load.Parameters.AddTyped("refund_id", NpgsqlDbType.Uuid, refundId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        var parts = new List<GatewayRefundPart>();
        await using var reader = await load.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            parts.Add(new GatewayRefundPart(
                reader.GetGuid(0), orgId, reader.GetGuid(1), reader.GetString(2), reader.GetDecimal(3), reader.GetString(4), Text(reader, 5)));
        }

        return parts;
    }

    /// <summary>The facility of the order this refund is on, or null when there's no such refund on it.</summary>
    private static async Task<Guid?> FindRefundAsync(
        NpgsqlDataSource dataSource, Guid orgId, Guid orderId, Guid refundId, CancellationToken cancellationToken)
    {
        await using var find = dataSource.CreateCommand("""
            select so.facility_id
            from public.order_refunds r
            join public.sales_orders so on so.id = r.sales_order_id and so.organization_id = r.organization_id
            where r.id = @refund_id and r.sales_order_id = @id and r.organization_id = @org_id
            """);
        find.Parameters
            .AddTyped("refund_id", NpgsqlDbType.Uuid, refundId)
            .AddTyped("id", NpgsqlDbType.Uuid, orderId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        return await find.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    private static RefundQuoteResponse QuoteOf(RefundableOrder order, WorkedOutRefund refund)
    {
        // A cancelled order, or one this cancels, is worth only what the brand keeps.
        var worth = refund.CancelsOrder || order.Status == SalesOrderStatus.Cancelled ? 0m : order.Money.Worth - refund.Split.ReducedBy;
        var held = order.Money.Held - refund.Split.Back;
        return new(
            order.Version,
            order.Currency,
            Sent: !order.IsUnsent && order.Status != SalesOrderStatus.Cancelled,
            order.Lines.Select(l => new RefundQuoteLine(
                l.Line.Id,
                l.Line.Kind,
                l.ProductId,
                l.Name,
                l.Sku,
                order.Status == SalesOrderStatus.Cancelled ? 0 : l.Line.Left,
                RefundMath.Share(l.Line, l.Line.Left).Amount,
                refund.Items.FirstOrDefault(i => i.Line == l)?.Share.Amount ?? 0m,
                CanGoInStock: order.IsUnsent || l.BestBefore is null || l.BestBefore >= order.Today,
                l.Line.Unit)).ToList(),
            refund.ItemsAmount,
            refund.Suggested,
            refund.Amount,
            order.Money.Most,
            refund.Split.Back,
            order.Money.Paid,
            order.Money.Refunded,
            order.Money.Due,
            DueAfter: Math.Max(worth - held, 0m),
            order.Money.Extra,
            refund.Parts.Select(p => new RefundQuotePart(
                p.ByRazorpay ? "razorpay" : "by_hand", p.Amount, p.Payment?.Method, p.ByRazorpay ? null : p.Payment?.WhyByHand,
                p.ByRazorpay && p.Payment?.Live is false)).ToList(),
            refund.CancelsOrder);
    }

    private static IResult? InvalidRefundWords(string? reason, string? note, string? handMethod) =>
        !RefundReasons.All.ContainsKey(reason ?? string.Empty)
            ? EndpointHelpers.Invalid(nameof(RefundOrderRequest.Reason), $"Say why: {string.Join(", ", RefundReasons.All.Keys)}.")
            : note?.Trim().Length > MaxRefundNote
                ? EndpointHelpers.Invalid(nameof(RefundOrderRequest.Note), $"Keep the note to {MaxRefundNote} characters.")
                : InvalidHandMethod(handMethod);

    private static IResult? InvalidHandMethod(string? handMethod) =>
        EndpointHelpers.TrimOrNull(handMethod) is { } method && !OrderPayments.Methods.ContainsKey(method)
            ? EndpointHelpers.Invalid(nameof(RefundOrderRequest.HandMethod), $"Say how you gave it back: {string.Join(", ", OrderPayments.Methods.Keys)}.")
            : null;

    private static IResult? MissingHandMethod(bool hasByHand, string? handMethod) =>
        hasByHand && EndpointHelpers.TrimOrNull(handMethod) is null
            ? EndpointHelpers.Invalid(nameof(RefundOrderRequest.HandMethod), "Razorpay can't send all of this back. Say how you gave it back yourself.")
            : null;

    private static IResult? TooSmall(IEnumerable<(RefundablePayment? Payment, bool ByRazorpay, decimal Amount)> parts, string currency) =>
        parts.Any(p => p.ByRazorpay && p.Amount < SmallestGatewayRefund)
            ? EndpointHelpers.Invalid(
                nameof(RefundQuoteRequest.Amount),
                $"Razorpay can't send back less than {EndpointHelpers.MoneyText(SmallestGatewayRefund, currency)}. Change the amount, or give it back by hand.")
            : null;

    private const string FarmsDontRefund = "Orders at a farm can't be refunded here.";

    private static IResult CantRefund(string reason, string detail) => Results.Problem(
        title: "Can't refund this order",
        detail: detail,
        statusCode: StatusCodes.Status409Conflict,
        extensions: new Dictionary<string, object?> { ["code"] = "refund_locked", ["reason"] = reason });

    private static IResult CantRetry() => Results.Problem(
        title: "Can't try again",
        detail: "Nothing is left to try again. Someone else may have done it already.",
        statusCode: StatusCodes.Status409Conflict,
        extensions: new Dictionary<string, object?> { ["code"] = "nothing_failed" });

    private static IResult CantTellYet(string code, string detail) => Results.Problem(
        title: "Can't tell yet",
        detail: detail,
        statusCode: StatusCodes.Status409Conflict,
        extensions: new Dictionary<string, object?> { ["code"] = code });

    private static IResult RefundChangedMeanwhile() => Results.Problem(
        title: "Order changed",
        detail: "Something on this order changed. Nothing was refunded. Look at it again first.",
        statusCode: StatusCodes.Status409Conflict,
        extensions: new Dictionary<string, object?> { ["code"] = "refund_changed" });

    private static IResult RefundAmountChanged(decimal amount, string currency) => Results.Problem(
        title: "The amount changed",
        detail: $"It now comes to {EndpointHelpers.MoneyText(amount, currency)}. Nothing was refunded.",
        statusCode: StatusCodes.Status409Conflict,
        extensions: new Dictionary<string, object?> { ["code"] = "refund_amount_changed", ["amount"] = amount });

    private static IResult NothingLeftToSend() => Results.Problem(
        title: "This cancels the order",
        detail: "Nothing would be left to send, so this refund cancels the order. Say yes to that first.",
        statusCode: StatusCodes.Status409Conflict,
        extensions: new Dictionary<string, object?> { ["code"] = "cancels_order" });
}

/// <param name="Id">Made by the device, so a return it sends again is the same one.</param>
/// <param name="ApprovedBy">The manager who agreed to it. Null when a manager makes it.</param>
internal sealed record RefundAtCounter(Guid Id, Guid CounterId, Guid StaffId, Guid? ApprovedBy);

/// <summary>Why an order can't be refunded here.</summary>
internal static class RefundLocks
{
    public const string Shop = "shop";
    public const string Spreadsheet = "spreadsheet";
    public const string Subscription = "subscription";
    public const string Step = "step";
    public const string Link = "link";
    public const string Invoice = "invoice";

    public static string Why(string reason) => reason switch
    {
        Shop => "This order came from your shop, so refund it there.",
        Spreadsheet => "This order came from a spreadsheet, so its money isn't kept here.",
        Subscription => "This is part of a subscription, so it can't be refunded here.",
        Link => "The customer has been asked to pay this total. Cancel the payment link first.",
        Invoice => "This order has an invoice, so it can't be refunded here.",
        _ => "This order isn't confirmed yet, so there's nothing to refund.",
    };
}

/// <summary>When a cancelled order's money goes back.</summary>
internal static class RefundWhen
{
    public const string Now = "now";
    public const string Later = "later";
}

/// <summary>Why staff have to give a gateway payment back themselves.</summary>
internal static class HandReasons
{
    public const string NotConnected = "not_connected";
    public const string OtherAccount = "other_account";
    public const string TooOld = "too_old";
}

/// <summary>Why a brand gives money back. Only staff see it.</summary>
public static class RefundReasons
{
    public static readonly IReadOnlyDictionary<string, string> All = new Dictionary<string, string>
    {
        ["ran_out"] = "Item ran out",
        ["damaged"] = "Damaged",
        ["wrong_item"] = "Wrong item",
        ["missing_item"] = "Missing item",
        ["quality"] = "Quality problem",
        ["changed_mind"] = "Customer changed their mind",
        ["other"] = "Other",
    };

    public static string Label(string reason) => All.GetValueOrDefault(reason, "Other");
}

/// <param name="Lines">What the refund is for, the delivery charge's line too. Empty for money only.</param>
/// <param name="Amount">Null for what the items come to, with anything paid too much.</param>
/// <param name="ByHand">Staff give all of it back themselves, even what Razorpay could.</param>
public record RefundQuoteRequest
{
    public IReadOnlyList<RefundLineRequest>? Lines { get; init; }

    public decimal? Amount { get; init; }

    public bool ByHand { get; init; }
}

/// <param name="CameBack">After it was sent: whether the items came back.</param>
/// <param name="PutInStock">Whether they can be sold. Null means yes before it's sent, and no after that.</param>
public sealed record RefundLineRequest(Guid LineId, int Quantity, bool? CameBack = null, bool? PutInStock = null);

public sealed record RefundOrderRequest : RefundQuoteRequest
{
    /// <summary>One of <see cref="RefundReasons"/>.</summary>
    public string? Reason { get; init; }

    public string? Note { get; init; }

    /// <summary>How staff gave back the part Razorpay doesn't: cash, upi, card, bank_transfer, cheque or other.</summary>
    public string? HandMethod { get; init; }

    /// <summary>From the quote, so nothing is refunded twice.</summary>
    public string? Version { get; init; }

    /// <summary>The money the button named. When it's no longer that, nothing is refunded.</summary>
    public decimal? ExpectedAmount { get; init; }

    /// <summary>The person was told that this cancels the order.</summary>
    public bool CancelsOrder { get; init; }
}

/// <param name="HandMethod">How staff gave it back. Null to ask Razorpay again.</param>
public sealed record RetryRefundRequest(string? HandMethod);

/// <param name="PartId">A part that hasn't arrived yet.</param>
/// <param name="WentThrough">What someone saw in Razorpay, for when we can't ask it ourselves. Null to only ask.</param>
public sealed record SettleRefundRequest(Guid PartId, bool? WentThrough = null);

/// <param name="PartId">The part whose money the customer didn't get. Null with <paramref name="Whole"/>.</param>
/// <param name="Whole">There was no refund at all, so nothing of it stays.</param>
public sealed record TakeBackRefundRequest(Guid? PartId = null, bool Whole = false);

/// <param name="Left">How many can still be refunded.</param>
/// <param name="LeftAmount">What all of those are worth.</param>
/// <param name="Amount">What the chosen ones are worth.</param>
/// <param name="CanGoInStock">False when it's past its best before date.</param>
public sealed record RefundQuoteLine(
    Guid LineId, string Kind, Guid? ProductId, string Name, string Sku, int Left, decimal LeftAmount, decimal Amount, bool CanGoInStock, string? Unit);

/// <param name="Method">razorpay or by_hand.</param>
/// <param name="PaidWith">How the customer paid it: cash, upi, card, bank_transfer, cheque or other. Null when nobody knows.</param>
/// <param name="WhyByHand">Why Razorpay can't send back a payment it took: not_connected, other_account or too_old.</param>
public sealed record RefundQuotePart(string Method, decimal Amount, string? PaidWith, string? WhyByHand, bool Test);

/// <param name="Version">Send it back with the refund.</param>
/// <param name="Sent">The items have left, so staff say whether they came back.</param>
/// <param name="Suggested">What to offer for the chosen items.</param>
/// <param name="Amount">What the refund is for: the money that goes back, and what the customer no longer owes.</param>
/// <param name="Most">The most <paramref name="Amount"/> can be.</param>
/// <param name="Back">The money that goes back. This is what the button names.</param>
/// <param name="Extra">Paid too much, or still held for a cancelled order.</param>
/// <param name="CancelsOrder">Nothing would be left to send, so it cancels the order too.</param>
public sealed record RefundQuoteResponse(
    string Version,
    string Currency,
    bool Sent,
    IReadOnlyList<RefundQuoteLine> Lines,
    decimal ItemsAmount,
    decimal Suggested,
    decimal Amount,
    decimal Most,
    decimal Back,
    decimal Paid,
    decimal Refunded,
    decimal Due,
    decimal DueAfter,
    decimal Extra,
    IReadOnlyList<RefundQuotePart> Parts,
    bool CancelsOrder)
{
    /// <summary>Null when it makes none, because the order has no bill or gets a new one.</summary>
    public CreditNoteAhead? CreditNote { get; init; }
}

/// <param name="RefundId">Null when the order was cancelled and nobody had paid.</param>
public sealed record RefundMadeResponse(Guid? RefundId, bool OrderCancelled, OrderPaymentsResponse Payments)
{
    /// <summary>What was made for it. Usually one.</summary>
    public IReadOnlyList<CreditNoteMade> CreditNotes { get; init; } = [];
}
