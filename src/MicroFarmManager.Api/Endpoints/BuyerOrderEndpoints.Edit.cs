using System.Security.Claims;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Changing an order before the farm has it: while it is a draft, unpaid and before the cutoff
/// for its delivery date, the buyer can change the date, products, note, PO number and whether
/// substitutes are fine. It is re-priced and re-checked like a new order; a staff change that
/// takes it over the outlet's approval threshold is refused. After the cutoff, or once the farm
/// has confirmed it, the buyer asks for a change instead (see BuyerOrderEndpoints.Issues.cs).
/// </summary>
public static partial class BuyerOrderEndpoints
{
    /// <summary>What to change; anything left out stays as it is. An empty note or PO number clears it.</summary>
    public sealed record EditRequest(
        DateOnly? DeliveryDate,
        List<LineRequest>? Lines,
        string? Note,
        string? PoNumber,
        bool? AllowSubstitutes);

    private static async Task<IResult> EditAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromBody] EditRequest request,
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

        Guid orgId;
        Guid locationId;
        string number;
        string status;
        decimal paid;
        bool started;
        DateOnly currentDate;
        string? currentNote;
        string? currentPo;
        bool currentSubstitutes;
        await using (var load = EndpointHelpers.Sql(conn, tx, """
            select so.organization_id, bo.buyer_location_id, so.order_number, so.status::text,
                   coalesce((select sum(pl.amount_paid) from public.payment_links pl
                             where pl.sales_order_id = so.id and pl.organization_id = so.organization_id), 0),
                   exists (select 1 from public.sales_order_allocations a where a.sales_order_id = so.id),
                   so.target_delivery_date, so.customer_notes, bo.po_number, bo.allow_substitutes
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
            number = reader.GetString(2).ToUpperInvariant();
            status = reader.GetString(3);
            paid = reader.GetDecimal(4);
            started = reader.GetBoolean(5);
            currentDate = reader.GetFieldValue<DateOnly>(6);
            currentNote = reader.IsDBNull(7) ? null : reader.GetString(7);
            currentPo = reader.IsDBNull(8) ? null : reader.GetString(8);
            currentSubstitutes = reader.GetBoolean(9);
        }

        if (!BuyerAccess.Covers(member.LocationIds, locationId) || member.Role == BuyerAccess.Roles.Accounts)
        {
            return BuyerAccess.NotAllowed("You can only change orders for your own outlets.");
        }

        if (status == "cancelled")
        {
            return EditConflict("This order is cancelled.", "Already cancelled");
        }

        if (status != "draft" || started)
        {
            return EditConflict("The farm has started on this order, so it can no longer be changed here. Ask the farm for a change instead.", "Already confirmed");
        }

        if (paid > 0)
        {
            return EditConflict("This order is paid. Ask the farm for a change so they can adjust the payment.", "Already paid");
        }

        var currentLines = new List<LineRequest>();
        await using (var cmd = EndpointHelpers.Sql(conn, tx, """
            select product_id, quantity_ordered from public.sales_order_lines
            where sales_order_id = @id and organization_id = @org_id and line_kind = 'product' and product_id is not null
            order by line_number
            """))
        {
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("org_id", orgId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                currentLines.Add(new LineRequest(reader.GetGuid(0), reader.GetInt32(1)));
            }
        }

        var merged = new CreateRequest(
            orgId,
            locationId,
            request.DeliveryDate ?? currentDate,
            request.Lines ?? currentLines,
            request.Note ?? currentNote,
            request.PoNumber ?? currentPo,
            request.AllowSubstitutes ?? currentSubstitutes);
        if (ValidateCreate(merged) is { } invalid)
        {
            return invalid;
        }

        var lines = merged.Lines!;
        var note = EndpointHelpers.TrimOrNull(merged.Note);
        var poNumber = EndpointHelpers.TrimOrNull(merged.PoNumber);
        var substitutes = merged.AllowSubstitutes ?? true;
        var dateChanged = merged.DeliveryDate != currentDate;
        var linesChanged = !lines.SequenceEqual(currentLines);
        if (!dateChanged && !linesChanged && note == EndpointHelpers.TrimOrNull(currentNote) && poNumber == currentPo && substitutes == currentSubstitutes)
        {
            return Results.Ok(await LoadOneAsync(conn, tx, member, id, cancellationToken));
        }

        if (await BuyerCatalogEndpoints.LoadOutletAsync(conn, tx, orgId, member.BusinessId, locationId, cancellationToken) is not { } outlet)
        {
            return BuyerCatalogEndpoints.NotServed();
        }

        if (outlet.CutoffFor(currentDate) <= outlet.LocalNow)
        {
            return EditConflict(
                $"The cutoff for {currentDate:ddd d MMM} has passed, so this order can no longer be changed here. Ask the farm for a change instead.",
                "Past the cutoff");
        }

        if (dateChanged && !outlet.Delivers(merged.DeliveryDate))
        {
            return DateClosed(outlet, merged.DeliveryDate);
        }

        var (priceProblem, priced) = await PriceAsync(conn, tx, outlet, lines, cancellationToken);
        if (priceProblem is not null)
        {
            return priceProblem;
        }

        var header = priced!.Header;
        var total = header.Total;
        var (creditProblem, payOnDelivery) = await CheckCreditAsync(conn, tx, outlet, total, null, cancellationToken);
        if (creditProblem is not null)
        {
            return creditProblem;
        }

        if (member.Role == BuyerAccess.Roles.Staff
            && await ApprovalThresholdAsync(conn, tx, locationId, cancellationToken) is { } threshold
            && total - header.Tax > threshold)
        {
            return Results.Problem(
                $"This change takes the order over {Money(threshold, outlet.Currency)} before tax, {outlet.OutletName}'s approval limit. Ask an admin to place this.",
                statusCode: StatusCodes.Status409Conflict,
                title: "Needs an admin");
        }

        await using (var delete = EndpointHelpers.Sql(conn, tx, """
            delete from public.sales_order_lines where sales_order_id = @id and organization_id = @org_id
            """))
        {
            delete.Parameters.AddWithValue("id", id);
            delete.Parameters.AddWithValue("org_id", orgId);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        await InsertLinesAsync(conn, tx, outlet, id, lines, priced, userId, cancellationToken);

        var changedBy = await MemberNameAsync(conn, tx, member.MemberId, cancellationToken);
        var changes = new List<string>();
        if (dateChanged)
        {
            changes.Add($"delivery moved from {currentDate:ddd d MMM} to {merged.DeliveryDate:ddd d MMM}");
        }

        if (linesChanged)
        {
            changes.Add($"now {lines.Count} {(lines.Count == 1 ? "product" : "products")}, {Money(total, outlet.Currency)}");
        }

        if (note != EndpointHelpers.TrimOrNull(currentNote))
        {
            changes.Add(note is null ? "note removed" : "new note");
        }

        if (poNumber != currentPo)
        {
            changes.Add(poNumber is null ? "PO number removed" : $"PO {poNumber}");
        }

        if (substitutes != currentSubstitutes)
        {
            changes.Add(substitutes ? "substitutes are fine" : "no substitutes");
        }

        var summary = string.Join("; ", changes);
        await using (var update = EndpointHelpers.Sql(conn, tx, """
            update public.sales_orders
            set target_delivery_date = @delivery_date, subtotal_amount = @subtotal, discount_amount = @discount,
                tax_amount = @tax, total_amount = @total, customer_notes = @note,
                internal_notes = concat_ws(E'\n', nullif(internal_notes, ''), @change),
                updated_by_user_id = @user_id, updated_at = now()
            where id = @id and organization_id = @org_id
            """))
        {
            update.Parameters.AddWithValue("id", id);
            update.Parameters.AddWithValue("org_id", orgId);
            update.Parameters.AddWithValue("delivery_date", merged.DeliveryDate);
            update.Parameters.AddWithValue("subtotal", header.Subtotal);
            update.Parameters.AddWithValue("discount", header.Discount);
            update.Parameters.AddWithValue("tax", header.Tax);
            update.Parameters.AddWithValue("total", total);
            update.Parameters.AddTyped("note", NpgsqlDbType.Text, note);
            update.Parameters.AddWithValue("change", $"Changed in the buyer app{(changedBy is null ? string.Empty : $" by {changedBy}")}: {summary}.");
            update.Parameters.AddWithValue("user_id", userId);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var link = EndpointHelpers.Sql(conn, tx, """
            update public.buyer_orders
            set po_number = @po_number, allow_substitutes = @allow_substitutes, delivery_fee = @delivery_fee, pay_on_delivery = @pay_on_delivery
            where sales_order_id = @id
            """))
        {
            link.Parameters.AddWithValue("id", id);
            link.Parameters.AddTyped("po_number", NpgsqlDbType.Varchar, poNumber);
            link.Parameters.AddWithValue("allow_substitutes", substitutes);
            link.Parameters.AddWithValue("delivery_fee", priced.DeliveryFee);
            link.Parameters.AddWithValue("pay_on_delivery", payOnDelivery);
            await link.ExecuteNonQueryAsync(cancellationToken);
        }

        var title = BuyerOutlets.Clip($"{member.BusinessName} changed an order", 255);
        var message = $"{outlet.OutletName} changed order {number} for {merged.DeliveryDate:ddd d MMM}: {summary}. Confirm or decline it in Orders.";
        var (alertId, alertAt) = await RaiseAlertAsync(conn, tx, orgId, id, title, message, cancellationToken);
        var order = await LoadOneAsync(conn, tx, member, id, cancellationToken);
        await tx.CommitAsync(cancellationToken);

        realtime.Publish(orgId, AlertCreatedEvent.EventType, AlertCreatedEvent.Create(
            alertId, outlet.FacilityId, AlertType, "info", title, message, AlertType, id, alertAt));
        realtime.Publish(orgId, OrderEvent, new { orderId = id, status = "draft" });
        return Results.Ok(order);
    }

    private static IResult EditConflict(string detail, string title) =>
        Results.Problem(detail, statusCode: StatusCodes.Status409Conflict, title: title);
}
