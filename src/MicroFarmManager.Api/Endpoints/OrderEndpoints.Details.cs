using System.Text.Json;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Infrastructure.Persistence;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>What the order page shows besides the order and its lines: photos, who carries it and what happened to it.</summary>
public static partial class OrderEndpoints
{
    private sealed record OrderExtras(
        string Channel,
        string? ExternalOrderName,
        string Step,
        DateTimeOffset? PayBy,
        bool NeverPaid,
        string? DriverName,
        Guid? DriverId,
        string CarriedBy,
        IReadOnlyDictionary<Guid, string> Photos,
        IReadOnlyList<DeliveryProofResponse> Proofs,
        IReadOnlyList<OrderEventResponse> History,
        OrderItemsChange ItemsChange,
        OrderRefundAccess Refund,
        OrderPosSale? Pos,
        OrderOtherState? OtherState,
        OrderDelivery? Delivery);

    private static async Task<OrderExtras> LoadExtrasAsync(
        NpgsqlDataSource dataSource, Guid orgId, Guid orderId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"""
            select {OrderChannels.ChannelSql}, imp.external_order_name, {StepSql}, so.pay_by,
                   so.status = 'cancelled' and so.unpaid_cancelled_at is not null,
                   (select coalesce(nullif(btrim(m.display_name), ''), split_part(u.email, '@', 1))
                    from auth.users u
                    left join public.organization_memberships m on m.user_id = u.id and m.organization_id = so.organization_id
                    where u.id = so.assigned_driver_user_id),
                   {ItemsLockedSql}, {ItemsVersionSql},
                   {RefundLockedSql}, counter.name, seller.name, so.rounded_off, bill.invoice_number, bill.public_code,
                   org.gst_type, org.tax_id, main.state_province, main.postal_code, so.delivery_state_province, so.delivery_postal_code,
                   so.pos_counter_id is null and so.status not in ('delivered', 'cancelled') and upper(so.delivery_country) = 'IN',
                   buyer.account_number is not distinct from '{PosCustomers.WalkInAccount}',
                   offline.sold_at, offline.saved_at, offline.notes::text,
                   so.delivery_choice, so.carried_by, area.name, so.promised_from, so.promised_until, so.assigned_driver_user_id,
                   {OrderCouponSql}
            from public.sales_orders so
            join public.organizations org on org.id = so.organization_id
            left join lateral (
                select f.state_province, f.postal_code
                from public.facilities f
                where f.organization_id = so.organization_id and f.is_active
                order by f.is_primary desc, f.created_at
                limit 1
            ) main on true
            {OrderChannels.ImportJoin}
            {OrderCouponJoin}
            left join public.pos_counters counter on counter.id = so.pos_counter_id and counter.organization_id = so.organization_id
            left join public.pos_staff seller on seller.id = so.pos_staff_id and seller.organization_id = so.organization_id
            left join public.pos_offline_sales offline on offline.sales_order_id = so.id and offline.organization_id = so.organization_id
            left join public.delivery_zones area on area.id = so.delivery_zone_id and area.organization_id = so.organization_id
            left join public.customers buyer on buyer.id = so.customer_id and buyer.organization_id = so.organization_id
            left join public.invoices bill
                on bill.sales_order_id = so.id and bill.organization_id = so.organization_id and bill.public_code is not null
               and bill.status <> 'void' and so.pos_counter_id is not null
            where so.id = @id and so.organization_id = @org_id;

            select distinct on (p.id) p.id, i.public_url
            from public.sales_order_lines l
            join public.products p on p.id = l.product_id and p.organization_id = l.organization_id
            join public.product_group_images i on i.group_id = p.group_id and i.organization_id = p.organization_id
            where l.sales_order_id = @id and l.organization_id = @org_id
            order by p.id, private.size_photo_rank(i.option_position, i.option_values, p.option1, p.option2, p.option3), i.sort_order;

            select proof_type, storage_path, recipient_name, notes, captured_at
            from public.delivery_proofs
            where sales_order_id = @id and organization_id = @org_id
            order by captured_at;

            select e.id, e.kind, e.from_status::text, e.to_status::text, e.detail::text, e.created_at,
                   coalesce(nullif(btrim(m.display_name), ''), split_part(u.email, '@', 1), btrim(e.detail ->> 'staff'))
            from public.sales_order_events e
            left join auth.users u on u.id = e.actor_user_id
            left join public.organization_memberships m on m.user_id = u.id and m.organization_id = e.organization_id
            where e.sales_order_id = @id and e.organization_id = @org_id
            order by e.id desc
            limit {MaxOrderEvents};
            """);
        command.Parameters.AddTyped("id", NpgsqlDbType.Uuid, orderId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        var extras = new OrderExtras(
            reader.GetString(0),
            Text(reader, 1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3),
            reader.GetBoolean(4),
            Text(reader, 5),
            reader.IsDBNull(30) ? null : reader.GetGuid(30),
            Text(reader, 26) ?? DeliveryCarriers.Own,
            new Dictionary<Guid, string>(),
            [],
            [],
            new OrderItemsChange(false, Text(reader, 6), reader.GetString(7), ReadCoupon(reader, 31)?.ToResponse()),
            new OrderRefundAccess(false, Text(reader, 8)),
            Text(reader, 9) is { } counter
                ? new OrderPosSale(
                    counter.Trim(), Text(reader, 10)?.Trim(), reader.GetDecimal(11), Text(reader, 12)?.ToUpperInvariant(), Text(reader, 13), reader.GetBoolean(21),
                    Text(reader, 24) is { } notes
                        ? new OrderOfflineSale(
                            reader.GetFieldValue<DateTimeOffset>(22), reader.GetFieldValue<DateTimeOffset>(23),
                            JsonSerializer.Deserialize<List<PosOfflineNote>>(notes, JsonSerializerOptions.Web)!)
                        : null)
                : null,
            reader.GetBoolean(20)
                ? OrderOtherState.For(
                    Text(reader, 14), Gstin.HomeState(Text(reader, 14), Text(reader, 15), Text(reader, 16), Text(reader, 17)),
                    IndianStates.Of(Text(reader, 18), Text(reader, 19)))
                : null,
            Text(reader, 25) is { } choice
                ? new OrderDelivery(
                    choice, reader.GetString(26), Text(reader, 27),
                    reader.IsDBNull(28) ? null : reader.GetFieldValue<DateTimeOffset>(28),
                    reader.IsDBNull(29) ? null : reader.GetFieldValue<DateTimeOffset>(29))
                : null);

        var photos = new Dictionary<Guid, string>();
        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            photos[reader.GetGuid(0)] = reader.GetString(1);
        }

        var proofs = new List<DeliveryProofResponse>();
        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            proofs.Add(new DeliveryProofResponse(
                reader.GetString(0), reader.GetString(1), Text(reader, 2), Text(reader, 3), reader.GetFieldValue<DateTimeOffset>(4)));
        }

        var history = new List<OrderEventResponse>();
        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            using var detail = JsonDocument.Parse(reader.GetString(4));
            history.Add(new OrderEventResponse(
                reader.GetInt64(0),
                reader.GetString(1),
                Text(reader, 2),
                Text(reader, 3),
                detail.RootElement.Clone(),
                reader.GetFieldValue<DateTimeOffset>(5),
                Text(reader, 6)));
        }

        return extras with { Photos = photos, Proofs = proofs, History = history };
    }

    private const int MaxOrderEvents = 200;

    private static string? Text(NpgsqlDataReader reader, int at) => reader.IsDBNull(at) ? null : reader.GetString(at);

    /// <summary>What this person may do with a brand's order now, so the page only shows buttons that work.</summary>
    /// <param name="hasRefundedItems">Refunded after it was sent, so it can't be packed again.</param>
    private static OrderActions ActionsFor(
        SalesOrderRecord order, OrderExtras extras, bool canEdit, bool canFulfill, bool hasRefundedItems)
    {
        var step = extras.Step;
        var open = order.Status is not (SalesOrderStatus.Delivered or SalesOrderStatus.Cancelled);
        var isBox = order.SubscriptionDeliveryPurchaseId is not null;
        SalesOrderStatus? next = step switch
        {
            OrderSteps.ToConfirm when canEdit => SalesOrderStatus.Confirmed,
            OrderSteps.ToPack when canFulfill => SalesOrderStatus.Packed,
            OrderSteps.Packed when canFulfill => SalesOrderStatus.OutForDelivery,
            OrderSteps.Sent when canFulfill => SalesOrderStatus.Delivered,
            _ => null,
        };
        var back = canFulfill && !isBox && step != OrderSteps.Plan && order.Channel != OrderSources.Pos
            ? StepBefore(order.Status, extras.History.FirstOrDefault(e => e is { Kind: "moved", ToStatus: "delivered" })?.FromStatus)
            : null;
        if (hasRefundedItems && back is not SalesOrderStatus.OutForDelivery)
        {
            back = null;
        }

        return new OrderActions(
            NextStatus: next is { } to ? PgEnum.Label(to) : null,
            BackStatus: back is { } earlier ? PgEnum.Label(earlier) : null,
            // An unpaid app order cancels itself, and cancelling it now could cross with the customer's payment.
            CanCancel: canEdit && open && !(step == OrderSteps.WaitingForPayment && order.PaymentStatus == OrderPaymentStatus.Pending && extras.PayBy is not null),
            CanEdit: canEdit && open);
    }
}

/// <param name="NextStatus">The status to send to <c>/status</c> for the next step; null when there is none or it isn't theirs to do.</param>
/// <param name="BackStatus">Where <c>/back</c> would put the order; null when it can't go back.</param>
/// <param name="CanEdit">May change the address, the date, the notes and the courier.</param>
public sealed record OrderActions(string? NextStatus, string? BackStatus, bool CanCancel, bool CanEdit);

/// <summary>What was promised for delivery when the order was placed. Changing the settings later doesn't change it.</summary>
/// <param name="Choice">express, today, tomorrow, pick_day or standard.</param>
/// <param name="CarriedBy">own or courier.</param>
/// <param name="Area">Null when the area was removed since.</param>
/// <param name="From">When the promised time starts. Null when only the day was promised.</param>
public sealed record OrderDelivery(string Choice, string CarriedBy, string? Area, DateTimeOffset? From, DateTimeOffset? Until);

/// <summary>What only a sale at a counter has.</summary>
/// <param name="RoundedOff">Paise left off the bill. The total is already without them.</param>
/// <param name="BillCode">The part of the bill's web address that can't be guessed.</param>
/// <param name="IsWalkIn">Nobody gave a phone number, so there's no customer to open.</param>
/// <param name="Offline">Null when there was internet.</param>
public sealed record OrderPosSale(
    string Counter, string? SoldBy, decimal RoundedOff, string? BillNumber, string? BillCode, bool IsWalkIn, OrderOfflineSale? Offline = null);

/// <summary>A counter sale made while the shop had no internet.</summary>
/// <param name="SavedAt">When it reached us.</param>
/// <param name="Notes">What had changed by then. Usually nothing.</param>
public sealed record OrderOfflineSale(DateTimeOffset SoldAt, DateTimeOffset SavedAt, IReadOnlyList<PosOfflineNote> Notes);

/// <summary>An order going where the brand may not sell to: only a brand registered for GST in the usual way sells to other states.</summary>
/// <param name="GstType">composition or unregistered.</param>
public sealed record OrderOtherState(string GstType, string From, string To)
{
    internal static OrderOtherState? For(string? gstType, string? from, string? to) =>
        gstType is GstTypes.Composition or GstTypes.Unregistered && from is not null && to is not null && from != to
            ? new OrderOtherState(gstType, from, to)
            : null;
}

/// <param name="CanRefund">This person may give money back on it now.</param>
/// <param name="Locked">
/// Why nobody can refund it here: shop, spreadsheet, subscription, step, link or invoice. Null when it's open.
/// </param>
public sealed record OrderRefundAccess(bool CanRefund, string? Locked);

/// <param name="Kind">
/// placed, moved, cancelled, came_back, paid, changed, refunded, refund_failed, refund_taken_back, returned, billed or bill_cancelled.
/// </param>
/// <param name="Detail">
/// The rest: <c>reason</c> or <c>not_paid_in_time</c> for cancelled, <c>courier</c> and <c>tracking_number</c> when sent,
/// <c>amount</c>, <c>currency</c>, <c>method</c>, <c>gateway</c> and <c>test</c> for paid, <c>fields</c> and dates for changed,
/// with <c>items</c>, <c>from_total</c>, <c>to_total</c> and <c>coupon_off</c> when what's on it changed. For a refund,
/// <c>refund_id</c>, <c>amount</c>, <c>currency</c>, <c>reduced_by</c>, <c>reason</c>, <c>items</c>, <c>by_hand</c>, <c>test</c>,
/// <c>again</c> for another try, <c>source</c> when it was made in Razorpay, and <c>error</c> when it failed. For a bill,
/// its <c>number</c>, <c>amount</c> and <c>currency</c>, and the <c>reason</c> it was cancelled.
/// </param>
/// <param name="By">The staff member who did it; null when the customer, an import or the system did.</param>
public sealed record OrderEventResponse(
    long Id, string Kind, string? FromStatus, string? ToStatus, JsonElement Detail, DateTimeOffset At, string? By);
