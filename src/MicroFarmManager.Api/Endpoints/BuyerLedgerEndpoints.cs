using System.Security.Claims;
using MicroFarmManager.Api.Security;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// What a Tatsoi buyer's farms hold on account for them besides invoices: credit notes the
/// farms issued (for problems, referrals) and the live trays left with their outlets.
/// </summary>
public static class BuyerLedgerEndpoints
{
    private const int MaxListed = 200;

    public static IEndpointRouteBuilder MapBuyerLedgerEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/buyer").RequireAuthorization();
        group.MapGet("/credit-notes", ListCreditNotesAsync).WithName("ListMyCreditNotes");
        group.MapGet("/trays", ListTraysAsync).WithName("ListMyTrays");
        return app;
    }

    /// <summary>
    /// Issued credit notes from the business's farms, newest first. Outlet managers see those on their
    /// outlets' invoices; admins and accounts also see ones not tied to an invoice.
    /// </summary>
    private static async Task<IResult> ListCreditNotesAsync(
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, null, user, cancellationToken) is not { } member)
        {
            return OrganizationAuthorization.CallerId(user) is null ? Results.Unauthorized() : Results.Ok(Array.Empty<BuyerCreditNoteResponse>());
        }

        if (!BuyerInvoiceEndpoints.CanSeeMoney(member))
        {
            return BuyerAccess.NotAllowed("Credit notes are for admins, accounts and outlet managers.");
        }

        var notes = new List<BuyerCreditNoteResponse>();
        await using var cmd = new NpgsqlCommand($"""
            select cn.id, cn.credit_note_number, cn.organization_id, o.name, cn.currency, cn.total_amount,
                   coalesce(cn.remaining_balance, cn.total_amount - cn.amount_applied), cn.reason,
                   coalesce(cn.issued_at, cn.created_at), cn.invoice_id, i.invoice_number
            from public.credit_notes cn
            join public.organizations o on o.id = cn.organization_id
            left join public.invoices i on i.id = cn.invoice_id
            left join public.buyer_orders bo on bo.sales_order_id = i.sales_order_id
            where cn.status in ('issued', 'applied')
              and cn.customer_id in (
                  select r.customer_id from public.buyer_connection_requests r
                  where r.buyer_business_id = @business_id and r.status = 'approved' and r.customer_id is not null)
              and (cardinality(@locations) = 0 or bo.buyer_location_id = any(@locations))
            order by coalesce(cn.issued_at, cn.created_at) desc
            limit {MaxListed}
            """, conn);
        cmd.Parameters.AddWithValue("business_id", member.BusinessId);
        cmd.Parameters.AddWithValue("locations", member.LocationIds);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            notes.Add(new BuyerCreditNoteResponse(
                reader.GetGuid(0),
                reader.GetString(1).ToUpperInvariant(),
                reader.GetGuid(2),
                reader.GetString(3),
                reader.GetString(4).Trim(),
                reader.GetDecimal(5),
                reader.GetDecimal(6),
                reader.GetString(7),
                reader.GetFieldValue<DateTimeOffset>(8),
                reader.IsDBNull(9) ? null : reader.GetGuid(9),
                reader.IsDBNull(10) ? null : reader.GetString(10).ToUpperInvariant()));
        }

        return Results.Ok(notes);
    }

    /// <summary>Live trays dropped and collected on the business's delivered orders, newest first.</summary>
    private static async Task<IResult> ListTraysAsync(
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, null, user, cancellationToken) is not { } member)
        {
            return OrganizationAuthorization.CallerId(user) is null ? Results.Unauthorized() : Results.Ok(Array.Empty<BuyerTrayResponse>());
        }

        var trays = new List<BuyerTrayResponse>();
        await using var cmd = new NpgsqlCommand($"""
            select tm.organization_id, o.name, bo.buyer_location_id, tm.sales_order_id, so.order_number,
                   coalesce(so.delivered_at, tm.created_at), tm.dropped, tm.collected
            from public.customer_tray_movements tm
            join public.buyer_orders bo on bo.sales_order_id = tm.sales_order_id and bo.organization_id = tm.organization_id
            join public.sales_orders so on so.id = tm.sales_order_id and so.organization_id = tm.organization_id
            join public.organizations o on o.id = tm.organization_id
            where bo.buyer_business_id = @business_id
              and (cardinality(@locations) = 0 or bo.buyer_location_id = any(@locations))
            order by coalesce(so.delivered_at, tm.created_at) desc
            limit {MaxListed}
            """, conn);
        cmd.Parameters.AddWithValue("business_id", member.BusinessId);
        cmd.Parameters.AddWithValue("locations", member.LocationIds);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            trays.Add(new BuyerTrayResponse(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetGuid(2),
                reader.GetGuid(3),
                reader.GetString(4).ToUpperInvariant(),
                reader.GetFieldValue<DateTimeOffset>(5),
                reader.GetInt32(6),
                reader.GetInt32(7)));
        }

        return Results.Ok(trays);
    }
}

/// <param name="Total">The credit, with tax.</param>
/// <param name="Remaining">What is not yet set against an invoice.</param>
/// <param name="InvoiceId">The invoice it was issued against, if any.</param>
public sealed record BuyerCreditNoteResponse(
    Guid Id,
    string Number,
    Guid FarmId,
    string FarmName,
    string Currency,
    decimal Total,
    decimal Remaining,
    string Reason,
    DateTimeOffset IssuedAt,
    Guid? InvoiceId,
    string? InvoiceNumber);

/// <param name="Dropped">Live trays left with the outlet on that delivery.</param>
/// <param name="Collected">Empties the driver took back.</param>
public sealed record BuyerTrayResponse(
    Guid FarmId,
    string FarmName,
    Guid LocationId,
    Guid OrderId,
    string OrderNumber,
    DateTimeOffset At,
    int Dropped,
    int Collected);
