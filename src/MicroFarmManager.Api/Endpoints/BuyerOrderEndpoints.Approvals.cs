using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Staff orders over the outlet's approval threshold. They are held in buyer_order_approvals,
/// out of the farm's sight, until an admin or the outlet's manager approves them from any phone
/// (which places the farm order with the hold's id) or declines them, or whoever placed them
/// withdraws them. Approval checks the order again as of then, so a passed cutoff, a closed date
/// or a credit limit it would now break stops it.
/// </summary>
public static partial class BuyerOrderEndpoints
{
    public sealed record DeclineRequest(string? Reason);

    public static class ApprovalStatuses
    {
        public const string Pending = "pending";
        public const string Approved = "approved";
        public const string Declined = "declined";
        public const string Withdrawn = "withdrawn";
        public const string Expired = "expired";
    }

    public const string AwaitingApproval = "awaiting_approval";

    private sealed record HeldOrder(
        FarmOutlet Outlet,
        Dictionary<Guid, BuyerProductResponse> Products,
        List<OrderLineAmounts> Amounts,
        decimal ProductSubtotal,
        OrderHeaderAmounts Header,
        decimal DeliveryFee,
        decimal Threshold,
        bool PayOnDelivery);

    private sealed record Hold(
        Guid Id,
        Guid FarmId,
        string FarmName,
        Guid LocationId,
        string Number,
        // Empty once the placer deleted their account; their pending holds were withdrawn then.
        Guid PlacedBy,
        string? PlacedByName,
        Guid Key,
        string Hash,
        DateOnly DeliveryDate,
        string Lines,
        string? Note,
        string? PoNumber,
        bool AllowSubstitutes,
        string Status,
        bool Expired);

    private static bool CanDecide(BuyerMembership member, Guid locationId) =>
        member.IsAdmin || (member.Role == BuyerAccess.Roles.OutletManager && BuyerAccess.Covers(member.LocationIds, locationId));

    private static async Task<decimal?> ApprovalThresholdAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid locationId, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, "select approval_threshold from public.buyer_locations where id = @id");
        cmd.Parameters.AddWithValue("id", locationId);
        return await cmd.ExecuteScalarAsync(cancellationToken) is decimal threshold ? threshold : null;
    }

    /// <summary>Holds a staff order for an admin and tells the outlet's admins and managers.</summary>
    private static async Task<IResult> HoldAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Placement placement, HeldOrder held, CancellationToken cancellationToken)
    {
        var (outlet, request, header) = (held.Outlet, placement.Request, held.Header);
        var lines = request.Lines!;
        var linesJson = JsonSerializer.Serialize(lines.Select((line, i) => new
        {
            productId = line.ProductId,
            name = held.Products[line.ProductId].Name,
            sku = held.Products[line.ProductId].Sku,
            quantity = line.Quantity,
            unitPrice = OrderAmounts.Money(held.Amounts[i].UnitPrice * (1 - held.Amounts[i].DiscountPercent / 100m)),
            total = held.Amounts[i].Total,
        }));

        // CutoffFor is in farm time; LocalNow - UtcNow is the farm's offset from UTC right now.
        var cutoff = outlet.CutoffFor(request.DeliveryDate);
        var offset = TimeSpan.FromMinutes(Math.Round((outlet.LocalNow - DateTime.UtcNow).TotalMinutes));
        var expiresAt = new DateTimeOffset(DateTime.SpecifyKind(cutoff - offset, DateTimeKind.Utc));
        var mode = held.PayOnDelivery ? BuyerCatalogEndpoints.PaymentModes.OnDelivery : outlet.PaymentMode;
        var number = await OrderNumbers.NextAsync(conn, tx, outlet.OrganizationId, OrderNumbers.Tatsoi, cancellationToken);

        await tx.SaveAsync("buyer_hold", cancellationToken);
        try
        {
            await using var insert = EndpointHelpers.Sql(conn, tx, """
                insert into public.buyer_order_approvals (
                    id, buyer_business_id, buyer_location_id, organization_id, order_number, placed_by, placed_by_name,
                    idempotency_key, request_hash, delivery_date, lines, note, po_number, allow_substitutes, currency,
                    subtotal, discount, tax, delivery_fee, total, payment_mode, net_days, threshold, expires_at)
                values (
                    @id, @business_id, @location_id, @org_id, @number, @placed_by, @placed_by_name,
                    @key, @hash, @delivery_date, @lines::jsonb, @note, @po_number, @allow_substitutes, @currency,
                    @subtotal, @discount, @tax, @delivery_fee, @total, @mode, @net_days, @threshold, @expires_at)
                """);
            insert.Parameters.AddWithValue("id", placement.OrderId);
            insert.Parameters.AddWithValue("business_id", placement.Member.BusinessId);
            insert.Parameters.AddWithValue("location_id", request.LocationId);
            insert.Parameters.AddWithValue("org_id", outlet.OrganizationId);
            insert.Parameters.AddWithValue("number", number);
            insert.Parameters.AddWithValue("placed_by", placement.PlacerId);
            insert.Parameters.AddTyped("placed_by_name", NpgsqlDbType.Varchar, placement.PlacerName);
            insert.Parameters.AddWithValue("key", placement.Key);
            insert.Parameters.AddWithValue("hash", placement.Hash);
            insert.Parameters.AddWithValue("delivery_date", request.DeliveryDate);
            insert.Parameters.AddWithValue("lines", linesJson);
            insert.Parameters.AddTyped("note", NpgsqlDbType.Text, EndpointHelpers.TrimOrNull(request.Note));
            insert.Parameters.AddTyped("po_number", NpgsqlDbType.Varchar, EndpointHelpers.TrimOrNull(request.PoNumber));
            insert.Parameters.AddWithValue("allow_substitutes", request.AllowSubstitutes ?? true);
            insert.Parameters.AddWithValue("currency", outlet.Currency);
            insert.Parameters.AddWithValue("subtotal", held.ProductSubtotal);
            insert.Parameters.AddWithValue("discount", header.Discount);
            insert.Parameters.AddWithValue("tax", header.TaxOnTop);
            insert.Parameters.AddWithValue("delivery_fee", held.DeliveryFee);
            insert.Parameters.AddWithValue("total", header.Total);
            insert.Parameters.AddWithValue("mode", mode);
            insert.Parameters.AddTyped(
                "net_days", NpgsqlDbType.Integer, mode == BuyerCatalogEndpoints.PaymentModes.Credit ? outlet.PaymentTermsDays ?? 30 : null);
            insert.Parameters.AddWithValue("threshold", held.Threshold);
            insert.Parameters.AddWithValue("expires_at", expiresAt);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception is { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "uq_buyer_order_approvals_idempotency" })
        {
            await tx.RollbackAsync("buyer_hold", cancellationToken);
            return await ReplayAsync(conn, tx, placement.Member, placement.Key, placement.Hash, includeHolds: true, cancellationToken) ?? Results.Conflict();
        }

        await QueueApprovalPushAsync(
            conn,
            tx,
            placement.Member.BusinessId,
            request.LocationId,
            "owners",
            null,
            $"{placement.PlacerName ?? "A staff member"} needs approval",
            $"{number.ToUpperInvariant()} to {outlet.FarmName}: {Money(header.Total, outlet.Currency)} for {outlet.OutletName}. Approve before {cutoff.ToString("ddd d MMM, h:mm tt", CultureInfo.InvariantCulture)}.",
            placement.OrderId,
            outlet.OrganizationId,
            cancellationToken);

        var order = await LoadOneAsync(conn, tx, placement.Member, placement.OrderId, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return Results.Created($"/api/v1/buyer/orders/{placement.OrderId}", order);
    }

    private static async Task<IResult> ApproveAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, tx, user, cancellationToken) is not { } member)
        {
            return NotFound();
        }

        if (await LockHoldAsync(conn, tx, member, id, cancellationToken) is not { } hold)
        {
            return NotFound();
        }

        if (!CanDecide(member, hold.LocationId))
        {
            return BuyerAccess.NotAllowed("Only an admin or this outlet's manager can approve it.");
        }

        if (hold.Status == ApprovalStatuses.Approved)
        {
            return await LoadOneAsync(conn, tx, member, id, cancellationToken) is { } placed ? Results.Ok(placed) : NotFound();
        }

        if (Undecidable(hold) is { } closed)
        {
            return closed;
        }

        var lines = new List<LineRequest>();
        using (var document = JsonDocument.Parse(hold.Lines))
        {
            foreach (var line in document.RootElement.EnumerateArray())
            {
                lines.Add(new LineRequest(line.GetProperty("productId").GetGuid(), line.GetProperty("quantity").GetInt32()));
            }
        }

        var request = new CreateRequest(hold.FarmId, hold.LocationId, hold.DeliveryDate, lines, hold.Note, hold.PoNumber, hold.AllowSubstitutes);
        var approver = await MemberNameAsync(conn, tx, member.MemberId, cancellationToken);
        var placement = new Placement(member, hold.PlacedBy, hold.PlacedByName, request, hold.Key, hold.Hash, hold.Id, hold.Number, MayHold: false);
        return await PlaceAsync(conn, tx, placement, realtime, async order =>
        {
            await DecideAsync(conn, tx, hold.Id, ApprovalStatuses.Approved, userId, approver, null, cancellationToken);
            await QueueApprovalPushAsync(
                conn,
                tx,
                member.BusinessId,
                hold.LocationId,
                "orders",
                hold.PlacedBy,
                $"{approver ?? "An admin"} approved {order.Number.ToUpperInvariant()}",
                $"Sent to {hold.FarmName} for {hold.DeliveryDate.ToString("ddd d MMM", CultureInfo.InvariantCulture)}.",
                hold.Id,
                hold.FarmId,
                cancellationToken);
        }, cancellationToken);
    }

    private static async Task<IResult> DeclineAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromBody] DeclineRequest? request,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        var reason = EndpointHelpers.TrimOrNull(request?.Reason);
        if (reason is { Length: > 300 })
        {
            return EndpointHelpers.Invalid("reason", "Keep the reason under 300 characters.");
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, tx, user, cancellationToken) is not { } member)
        {
            return NotFound();
        }

        if (await LockHoldAsync(conn, tx, member, id, cancellationToken) is not { } hold)
        {
            return NotFound();
        }

        if (!CanDecide(member, hold.LocationId))
        {
            return BuyerAccess.NotAllowed("Only an admin or this outlet's manager can decline it.");
        }

        if (hold.Status == ApprovalStatuses.Declined)
        {
            return Results.Ok(await LoadOneAsync(conn, tx, member, id, cancellationToken));
        }

        if (Undecidable(hold, expiredToo: false) is { } closed)
        {
            return closed;
        }

        var approver = await MemberNameAsync(conn, tx, member.MemberId, cancellationToken);
        await DecideAsync(conn, tx, id, ApprovalStatuses.Declined, userId, approver, reason, cancellationToken);
        await QueueApprovalPushAsync(
            conn,
            tx,
            member.BusinessId,
            hold.LocationId,
            "orders",
            hold.PlacedBy,
            $"{approver ?? "An admin"} declined {hold.Number.ToUpperInvariant()}",
            reason ?? $"Nothing was sent to {hold.FarmName}.",
            id,
            hold.FarmId,
            cancellationToken);
        var order = await LoadOneAsync(conn, tx, member, id, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return Results.Ok(order);
    }

    /// <summary>
    /// Withdraws a held order for whoever placed it (an admin or manager cancelling it declines it); null when
    /// <paramref name="id"/> is not a hold, or one already placed with the farm, so the farm order is cancelled instead.
    /// </summary>
    private static async Task<IResult?> WithdrawHoldAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, BuyerMembership member, Guid userId, Guid id, CancellationToken cancellationToken)
    {
        if (await LockHoldAsync(conn, tx, member, id, cancellationToken) is not { } hold || hold.Status == ApprovalStatuses.Approved)
        {
            return null;
        }

        var mine = hold.PlacedBy == userId;
        if (!mine && !CanDecide(member, hold.LocationId))
        {
            return BuyerAccess.NotAllowed("Only whoever placed this order, an admin or the outlet's manager can withdraw it.");
        }

        if (hold.Status is ApprovalStatuses.Withdrawn or ApprovalStatuses.Declined)
        {
            return Results.Problem("This order is already cancelled.", statusCode: StatusCodes.Status409Conflict, title: "Already cancelled");
        }

        var name = await MemberNameAsync(conn, tx, member.MemberId, cancellationToken);
        await DecideAsync(conn, tx, id, mine ? ApprovalStatuses.Withdrawn : ApprovalStatuses.Declined, userId, name, null, cancellationToken);
        var order = await LoadOneAsync(conn, tx, member, id, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return Results.Ok(order);
    }

    private static IResult? Undecidable(Hold hold, bool expiredToo = true) => hold.Status switch
    {
        ApprovalStatuses.Declined => Results.Problem("This order was declined.", statusCode: StatusCodes.Status409Conflict, title: "Already declined"),
        ApprovalStatuses.Withdrawn => Results.Problem(
            $"{hold.PlacedByName ?? "Whoever placed it"} withdrew this order.", statusCode: StatusCodes.Status409Conflict, title: "Withdrawn"),
        _ when expiredToo && hold.Expired => Results.Problem(
            $"The cutoff for this delivery passed before it was approved. Ask {hold.PlacedByName ?? "them"} to order again for another day.",
            statusCode: StatusCodes.Status409Conflict,
            title: "Approval expired"),
        _ => null,
    };

    /// <summary>The hold with this id at an outlet the caller covers, locked for a decision.</summary>
    private static async Task<Hold?> LockHoldAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, BuyerMembership member, Guid id, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            select a.id, a.organization_id, o.name, a.buyer_location_id, a.order_number, a.placed_by, a.placed_by_name,
                   a.idempotency_key, a.request_hash, a.delivery_date, a.lines::text, a.note, a.po_number, a.allow_substitutes,
                   a.status, a.expires_at <= now()
            from public.buyer_order_approvals a
            join public.organizations o on o.id = a.organization_id
            where a.id = @id and a.buyer_business_id = @business_id
              and (cardinality(@locations) = 0 or a.buyer_location_id = any(@locations))
            for update of a
            """);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("business_id", member.BusinessId);
        cmd.Parameters.AddWithValue("locations", member.LocationIds);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new Hold(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetString(2),
            reader.GetGuid(3),
            reader.GetString(4),
            reader.IsDBNull(5) ? Guid.Empty : reader.GetGuid(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.GetGuid(7),
            reader.GetString(8),
            reader.GetFieldValue<DateOnly>(9),
            reader.GetString(10),
            reader.IsDBNull(11) ? null : reader.GetString(11),
            reader.IsDBNull(12) ? null : reader.GetString(12),
            reader.GetBoolean(13),
            reader.GetString(14),
            reader.GetBoolean(15));
    }

    private static async Task DecideAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid id, string status, Guid userId, string? name, string? reason, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            update public.buyer_order_approvals
            set status = @status, decided_by = @user_id, decided_by_name = @name, decided_at = now(), decline_reason = @reason
            where id = @id
            """);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("status", status);
        cmd.Parameters.AddWithValue("user_id", userId);
        cmd.Parameters.AddTyped("name", NpgsqlDbType.Varchar, name);
        cmd.Parameters.AddTyped("reason", NpgsqlDbType.Text, reason);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <param name="userId">Only this member is told; otherwise everyone in <paramref name="audience"/> at the outlet.</param>
    private static async Task QueueApprovalPushAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid businessId,
        Guid locationId,
        string audience,
        Guid? userId,
        string title,
        string body,
        Guid orderId,
        Guid farmId,
        CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            insert into public.buyer_push_outbox (buyer_business_id, buyer_location_id, kind, audience, user_id, title, body, data)
            values (@business_id, @location_id, 'approval', @audience, @user_id, @title, @body,
                    jsonb_build_object('type', 'approval', 'targetId', @order_id, 'farmId', @farm_id))
            """);
        cmd.Parameters.AddWithValue("business_id", businessId);
        cmd.Parameters.AddWithValue("location_id", locationId);
        cmd.Parameters.AddWithValue("audience", audience);
        cmd.Parameters.AddTyped("user_id", NpgsqlDbType.Uuid, userId);
        cmd.Parameters.AddWithValue("title", Clip(title, 200));
        cmd.Parameters.AddWithValue("body", Clip(body, 500));
        cmd.Parameters.AddWithValue("order_id", orderId);
        cmd.Parameters.AddWithValue("farm_id", farmId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Held orders at the outlets the caller covers, as orders with status awaiting_approval (or cancelled once decided).</summary>
    private static async Task<List<BuyerOrderResponse>> LoadHoldsAsync(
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
        var holds = new List<BuyerOrderResponse>();
        await using var cmd = new NpgsqlCommand($"""
            select a.id, a.order_number, a.organization_id, o.name, a.buyer_location_id, bl.name,
                   a.status, a.expires_at <= now(), a.payment_mode, a.net_days, a.delivery_date, a.created_at,
                   a.placed_by_name, a.currency, a.subtotal, a.discount, a.tax, a.delivery_fee, a.total,
                   a.note, a.po_number, a.allow_substitutes, a.lines::text, a.threshold, a.expires_at,
                   a.decided_by_name, a.decided_at, a.decline_reason,
                   a.placed_by = (select m.user_id from public.buyer_business_members m where m.id = @member_id)
            from public.buyer_order_approvals a
            join public.organizations o on o.id = a.organization_id
            join public.buyer_locations bl on bl.id = a.buyer_location_id
            where a.buyer_business_id = @business_id and a.status <> 'approved'
              and (cardinality(@locations) = 0 or a.buyer_location_id = any(@locations))
              and (@order_id::uuid is null or a.id = @order_id)
              and (@farm_id::uuid is null or a.organization_id = @farm_id)
              and (@location_id::uuid is null or a.buyer_location_id = @location_id)
              and (@filter = 'all'
                   or (@filter = 'open' and a.status = 'pending' and a.expires_at > now())
                   or (@filter = 'past' and (a.status <> 'pending' or a.expires_at <= now())))
            order by a.delivery_date desc, a.created_at desc
            limit {limit}
            """, conn, tx);
        cmd.Parameters.AddWithValue("business_id", member.BusinessId);
        cmd.Parameters.AddWithValue("member_id", member.MemberId);
        cmd.Parameters.AddWithValue("locations", member.LocationIds);
        cmd.Parameters.AddTyped("order_id", NpgsqlDbType.Uuid, orderId);
        cmd.Parameters.AddTyped("farm_id", NpgsqlDbType.Uuid, farmId);
        cmd.Parameters.AddTyped("location_id", NpgsqlDbType.Uuid, locationId);
        cmd.Parameters.AddWithValue("filter", filter);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var location = reader.GetGuid(4);
            var stored = reader.GetString(6);
            var expired = reader.GetBoolean(7);
            var approval = stored == ApprovalStatuses.Pending && expired ? ApprovalStatuses.Expired : stored;
            var open = approval == ApprovalStatuses.Pending;
            var mode = reader.GetString(8);
            var total = reader.GetDecimal(18);
            var lines = new List<BuyerOrderLineResponse>();
            using (var document = JsonDocument.Parse(reader.GetString(22)))
            {
                foreach (var line in document.RootElement.EnumerateArray())
                {
                    lines.Add(new BuyerOrderLineResponse(
                        line.GetProperty("productId").GetGuid(),
                        line.GetProperty("name").GetString() ?? string.Empty,
                        line.TryGetProperty("sku", out var sku) && sku.ValueKind == JsonValueKind.String ? sku.GetString() : null,
                        line.GetProperty("quantity").GetInt32(),
                        0,
                        line.GetProperty("unitPrice").GetDecimal(),
                        line.GetProperty("total").GetDecimal()));
                }
            }

            holds.Add(new BuyerOrderResponse(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetGuid(2),
                reader.GetString(3),
                location,
                reader.GetString(5),
                open ? AwaitingApproval : "cancelled",
                approval switch
                {
                    ApprovalStatuses.Withdrawn => "buyer",
                    ApprovalStatuses.Declined => "approver",
                    ApprovalStatuses.Expired => "expired",
                    _ => null,
                },
                "pending",
                0,
                mode,
                mode == BuyerCatalogEndpoints.PaymentModes.Credit && !reader.IsDBNull(9) ? reader.GetInt32(9) : null,
                false,
                [],
                reader.GetFieldValue<DateOnly>(10),
                reader.GetFieldValue<DateTimeOffset>(11),
                reader.IsDBNull(12) ? null : reader.GetString(12),
                reader.GetString(13).Trim(),
                reader.GetDecimal(14),
                reader.GetDecimal(15),
                reader.GetDecimal(16),
                reader.GetDecimal(17),
                total,
                reader.IsDBNull(19) ? null : reader.GetString(19),
                reader.IsDBNull(20) ? null : reader.GetString(20),
                reader.GetBoolean(21),
                open && reader.GetBoolean(28),
                lines,
                [],
                null,
                total,
                new BuyerOrderApproval(
                    approval,
                    reader.GetDecimal(23),
                    reader.GetFieldValue<DateTimeOffset>(24),
                    open && CanDecide(member, location),
                    reader.IsDBNull(25) ? null : reader.GetString(25),
                    reader.IsDBNull(26) ? null : reader.GetFieldValue<DateTimeOffset>(26),
                    reader.IsDBNull(27) ? null : reader.GetString(27))));
        }

        return holds;
    }
}
