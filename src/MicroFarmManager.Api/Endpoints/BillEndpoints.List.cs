using System.Data;
using System.Globalization;
using System.Security.Claims;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// The brand's own page of bills: every bill and credit note of a month, the orders that should have one and don't, and
/// one file for its accountant.
/// </summary>
public static partial class BillEndpoints
{
    private const int DefaultPage = 50;
    private const int MaxPage = 100;
    private const int MaxSearch = 100;

    /// <summary>How many waiting orders are shown, and put right, at once. The next ones follow when these are done.</summary>
    private const int MaxWaiting = 200;

    private static void MapListRoutes(RouteGroupBuilder group)
    {
        group.MapGet("/list", ListAsync).WithName("ListBills").RequirePermission("orders:view").Produces<BillListResponse>().ProducesValidationProblem();
        group.MapGet("/waiting", ListWaitingAsync).WithName("ListOrdersWithoutBill").RequirePermission("orders:view").Produces<WaitingBillsResponse>();
        group.MapPost("/waiting", MakeWaitingAsync).WithName("MakeWaitingBills").RequirePermission("orders:fulfill", "orders:refund", "bills:manage")
            .Produces<WaitingBillsMade>().ProducesValidationProblem();
        group.MapGet("/month/{month}", GetMonthAsync).WithName("GetBillMonth").RequirePermission("bills:manage").Produces<BillMonthResponse>().ProducesValidationProblem();
        group.MapGet("/month/{month}/file", GetMonthFileAsync).WithName("DownloadBillMonth").RequirePermission("bills:manage")
            .Produces(StatusCodes.Status200OK, contentType: ExcelFile.ContentType).ProducesValidationProblem();
    }

    /// <summary>
    /// A page of bills and credit notes, newest first. A search looks at both kinds in every month, because someone who
    /// has a bill's number seldom knows its month.
    /// </summary>
    /// <param name="month">Such as 2027-01. This month when it's left out.</param>
    /// <param name="kind">bills, credit_notes or cancelled.</param>
    private static async Task<IResult> ListAsync(
        string? month,
        string? kind,
        string? q,
        Guid? facilityId,
        int? offset,
        int? limit,
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IPermissionChecker permissions,
        CancellationToken cancellationToken)
    {
        if (!TryMonth(month, out var first) && month is not null)
        {
            return WrongMonth();
        }

        kind = EndpointHelpers.TrimOrNull(kind)?.ToLowerInvariant() ?? BillKinds.Bills;
        if (!BillKinds.All.Contains(kind))
        {
            return EndpointHelpers.Invalid(nameof(kind), $"Choose one of: {string.Join(", ", BillKinds.All)}.");
        }

        if (q is { Length: > MaxSearch })
        {
            return EndpointHelpers.Invalid(nameof(q), $"Keep the search to {MaxSearch} characters.");
        }

        if (limit is <= 0 or > MaxPage)
        {
            return EndpointHelpers.Invalid(nameof(limit), $"Limit must be between 1 and {MaxPage}.");
        }

        if (offset is < 0)
        {
            return EndpointHelpers.Invalid(nameof(offset), "Offset can't be negative.");
        }

        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken);
        if (facilityId is { } requested && !scope.Allows(requested))
        {
            return FacilityAccess.Denied();
        }

        var search = OrderEndpoints.OrderSearch.From(q);
        await using var command = dataSource.CreateCommand($"""
            with day as materialized (
                select private.brand_today(@org_id) as today,
                       coalesce(@month::date, date_trunc('month', private.brand_today(@org_id))::date) as first
            ),
            papers as materialized (
                select 'bill' as kind, i.id as bill_id, null::uuid as note_id, i.invoice_date as date, i.created_at, i.invoice_number as number,
                       i.status = 'void' as cancelled, i.total_amount as total, i.tax_amount as gst,
                       i.invoice_date >= day.first and i.invoice_date < day.first + interval '1 month' as in_month
                from public.invoices i cross join day
                where i.organization_id = @org_id and i.bill_type is not null and i.seller is not null and i.status <> 'draft'
                  and (@facility_ids::uuid[] is null or i.facility_id = any(@facility_ids))
                union all
                select 'credit_note', i.id, n.id, n.credit_note_date, n.created_at, n.credit_note_number, n.status = 'void', n.total_amount, n.tax_amount,
                       n.credit_note_date >= day.first and n.credit_note_date < day.first + interval '1 month'
                from public.credit_notes n
                join public.invoices i on i.id = n.invoice_id and i.organization_id = n.organization_id
                cross join day
                where n.organization_id = @org_id and n.public_code is not null and n.status <> 'draft'
                  and (@facility_ids::uuid[] is null or i.facility_id = any(@facility_ids))
            ),
            matched as (
                select p.*, row_number() over (order by p.date desc, p.created_at desc, p.number desc) as place
                from papers p
                where case when @search::text is null
                      then p.in_month and case @kind when '{BillKinds.Bills}' then p.kind = 'bill'
                                                     when '{BillKinds.CreditNotes}' then p.kind = 'credit_note' else p.cancelled end
                      else p.number ilike @search or exists (
                          select 1 from public.invoices i
                          left join public.sales_orders so on so.id = i.sales_order_id and so.organization_id = i.organization_id
                          left join public.customers c on c.id = i.customer_id and c.organization_id = i.organization_id
                          {OrderChannels.ImportJoin}
                          where i.id = p.bill_id
                            and (so.order_number ilike @search or imp.external_order_name ilike @search or i.invoice_number ilike @search
                                 or (@compact::text is not null and replace(so.order_number, '-', '') ilike @compact)
                                 or i.billing_name ilike @search or i.billing_tax_identifier ilike @search
                                 or c.name ilike @search or c.company_name ilike @search
                                 or (@phone::text is not null and (regexp_replace(c.phone, '[^0-9]', '', 'g') like @phone
                                                                   or regexp_replace(so.delivery_phone, '[^0-9]', '', 'g') like @phone)))) end
            )
            select day.today, day.first, n.*, m.*, o.gst_type, btrim(o.currency),
                   (select min(i.invoice_date) from public.invoices i
                    where i.organization_id = o.id and i.bill_type is not null and i.seller is not null and i.status <> 'draft'),
                   case when {BillMonths.IsBrandSql} then (
                       select count(*) from public.sales_orders so
                       where so.organization_id = o.id and (@facility_ids::uuid[] is null or so.facility_id = any(@facility_ids)) and {BillMonths.NeedsBillSql}) else 0 end::int,
                   r.*
            from day
            join public.organizations o on o.id = @org_id
            cross join (
                select count(*) filter (where kind = 'bill')::int, count(*) filter (where kind = 'credit_note')::int, count(*) filter (where cancelled)::int
                from papers where in_month
            ) n
            cross join (
                select count(*)::int, coalesce(sum(total) filter (where not cancelled), 0), coalesce(sum(gst) filter (where not cancelled), 0) from matched
            ) m
            left join lateral (
                select p.kind, p.number, p.date, p.total, p.gst, i.sales_order_id, so.order_number, imp.external_order_name, coalesce(so.channel, '') = '{OrderSources.Pos}',
                       i.seller ->> 'counter', i.billing_name, i.billing_tax_identifier, i.place_of_supply, coalesce(c.public_code, i.public_code),
                       case when p.kind = 'bill' then i.cancelled_at else c.cancelled_at end, case when p.kind = 'bill' then i.cancel_reason else c.cancel_reason end,
                       case when p.kind = 'credit_note' then i.invoice_number end, case when p.kind = 'bill' then i.amount_credited else 0 end,
                       coalesce(c.lowers_gst, true)
                from matched p
                join public.invoices i on i.id = p.bill_id
                left join public.credit_notes c on c.id = p.note_id
                left join public.sales_orders so on so.id = i.sales_order_id and so.organization_id = i.organization_id
                {OrderChannels.ImportJoin}
                where p.place > @offset and p.place <= @offset::bigint + @limit
                order by p.place
            ) r on true
            """);
        command.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value)
            .AddTyped("month", NpgsqlDbType.Date, month is null ? null : first)
            .AddTyped("facility_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, facilityId is { } one ? [one] : scope.AllFacilities ? null : scope.FacilityIds)
            .AddTyped("kind", NpgsqlDbType.Text, kind)
            .AddTyped("search", NpgsqlDbType.Text, search.Term)
            .AddTyped("compact", NpgsqlDbType.Text, search.Compact)
            .AddTyped("phone", NpgsqlDbType.Text, search.Phone)
            .AddTyped("offset", NpgsqlDbType.Integer, offset ?? 0)
            .AddTyped("limit", NpgsqlDbType.Integer, limit ?? DefaultPage);

        BillListResponse? list = null;
        var items = new List<BillListItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        string? Text(int i) => reader.IsDBNull(i) ? null : EndpointHelpers.TrimOrNull(reader.GetString(i));
        while (await reader.ReadAsync(cancellationToken))
        {
            list ??= new BillListResponse(
                items,
                reader.GetInt32(5),
                new BillListCounts(reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(11)),
                reader.GetDecimal(6),
                reader.GetDecimal(7),
                reader.GetString(9),
                Text(8),
                Written(reader.GetFieldValue<DateOnly>(1)),
                Written(reader.GetFieldValue<DateOnly>(0)),
                Written(reader.IsDBNull(10) ? reader.GetFieldValue<DateOnly>(0) : reader.GetFieldValue<DateOnly>(10)),
                CanDownload: false);
            if (reader.IsDBNull(12))
            {
                break;
            }

            var place = Text(24);
            items.Add(new BillListItem(
                reader.GetString(12),
                reader.GetString(13).ToUpperInvariant(),
                reader.GetFieldValue<DateOnly>(14),
                reader.GetDecimal(15),
                reader.GetDecimal(16),
                reader.IsDBNull(17) ? null : reader.GetGuid(17),
                Text(18),
                Text(19),
                reader.GetBoolean(20) ? Text(21) ?? string.Empty : null,
                Text(22) ?? string.Empty,
                Text(23),
                place is null ? null : IndianStates.OfCode(place) ?? place,
                reader.GetString(25),
                reader.IsDBNull(26) ? null : reader.GetFieldValue<DateTimeOffset>(26),
                Text(27),
                Text(28)?.ToUpperInvariant(),
                reader.GetDecimal(29),
                reader.GetBoolean(30)));
        }

        return Results.Ok(list! with { CanDownload = scope.AllFacilities && await permissions.HasPermissionAsync("bills:manage", cancellationToken) });
    }

    /// <summary>
    /// The orders that should have a bill or a credit note and don't, oldest first. Every one says what it waits for, or
    /// that nothing keeps it any more.
    /// </summary>
    private static async Task<IResult> ListWaitingAsync(
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IPermissionChecker permissions,
        CancellationToken cancellationToken)
    {
        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken);
        var allowed = await AllowedAsync(permissions, cancellationToken);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var found = new List<(Guid Id, string Number, string? ExternalName, string Customer, DateTimeOffset Since)>();
        var total = 0;
        await using (var find = new NpgsqlCommand($"""
            select so.id, so.order_number, imp.external_order_name, coalesce(nullif(btrim(so.billing_name), ''), nullif(btrim(so.delivery_recipient_name), ''), c.name),
                   coalesce(so.packed_at, so.created_at), count(*) over ()::int
            from public.sales_orders so
            join public.organizations o on o.id = so.organization_id
            join public.customers c on c.id = so.customer_id and c.organization_id = so.organization_id
            {OrderChannels.ImportJoin}
            where so.organization_id = @org_id and {BillMonths.IsBrandSql} and (@facility_ids::uuid[] is null or so.facility_id = any(@facility_ids))
              and {BillMonths.NeedsBillSql}
            order by coalesce(so.packed_at, so.created_at), so.id
            limit {MaxWaiting}
            """, connection))
        {
            find.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value)
                .AddTyped("facility_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, scope.AllFacilities ? null : scope.FacilityIds);
            await using var reader = await find.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                found.Add((
                    reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3).Trim(),
                    reader.GetFieldValue<DateTimeOffset>(4)));
                total = reader.GetInt32(5);
            }
        }

        var orders = (await OrderBills.LoadManyAsync(connection, null, tenant.FarmId.Value, [.. found.Select(f => f.Id)], cancellationToken)).ToDictionary(o => o.Id);
        var ofBrand = new HashSet<string>();
        var items = new List<WaitingBill>();
        foreach (var (id, number, externalName, customer, since) in found.Where(f => orders.ContainsKey(f.Id)))
        {
            var order = orders[id];
            var problems = order.Live is null ? OrderBills.ProblemsOf(order) : [];
            ofBrand.UnionWith(problems.Select(p => p.Code).Where(BillProblems.IsOfBrand));
            items.Add(new WaitingBill(
                id, number, externalName, customer, since, order.Currency, order.Price,
                [.. problems.Where(p => !BillProblems.IsOfBrand(p.Code))],
                order.Live is { } live ? new BillTooHigh(live.Number, live.Left - order.Price) : null,
                IsReady: problems.Count == 0,
                CanMake: allowed.Covers(order)));
        }

        return Results.Ok(new WaitingBillsResponse(items, total, [.. BillProblems.OfBrand.Where(ofBrand.Contains)]));
    }

    /// <summary>
    /// Makes the missing bills and credit notes of these orders. Each is saved by itself, so one that still waits for
    /// something keeps none of the others. Doing it twice changes nothing.
    /// </summary>
    private static async Task<IResult> MakeWaitingAsync(
        MakeWaitingBillsRequest request,
        ClaimsPrincipal user,
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IPermissionChecker permissions,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        var ids = (request.OrderIds ?? []).Distinct().ToList();
        if (ids.Count is 0 or > MaxWaiting)
        {
            return EndpointHelpers.Invalid(nameof(request.OrderIds), $"Choose from 1 to {MaxWaiting} orders.");
        }

        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken);
        var allowed = await AllowedAsync(permissions, cancellationToken);
        var (bills, notes) = (0, 0);
        foreach (var id in ids)
        {
            var (hadBill, facility, note) = (false, Guid.Empty, (OrderBillNote?)null);
            var saved = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (connection, transaction) =>
            {
                if (await OrderBills.LoadAsync(connection, transaction, tenant.FarmId.Value, id, cancellationToken) is not { } order
                    || !scope.Allows(order.FacilityId) || !allowed.Covers(order))
                {
                    return Results.NotFound();
                }

                (hadBill, facility) = (order.Live is not null, order.FacilityId);
                note = await OrderBills.FollowAsync(connection, transaction, order, CreditNotes.PriceLowered, itemsChanged: false, cancellationToken);
                return Results.Ok();
            }, cancellationToken);
            if (EndpointHelpers.IsSuccess(saved) && note is not null)
            {
                bills += !hadBill && note.Number is not null ? 1 : 0;
                notes += note.CreditNotes.Count;
                OrderEndpoints.PublishOrder(realtime, tenant.FarmId.Value, OrderEndpoints.OrderUpdated, id, facility);
            }
        }

        return Results.Ok(new WaitingBillsMade(bills, notes));
    }

    private static Task<IResult> GetMonthAsync(
        string month, HttpContext http, [FromServices] NpgsqlDataSource dataSource, [FromServices] ITenantContext tenant, CancellationToken cancellationToken) =>
        WithMonthAsync(month, http, dataSource, tenant, found => Results.Ok(new BillMonthResponse(
            Written(found.First),
            found.IsOver,
            found.Today,
            found.Currency,
            found.GstType,
            Part(found.Sums.Bills),
            Part(found.Sums.Notes),
            found.Sums.Bills.Total - found.Sums.Notes.Total,
            found.Sums.HasGst ? Gst(GstMonth.Less(found.Sums.Bills.Gst, found.Sums.Notes.Gst)) : null,
            found.StateTaxName,
            found.Waiting,
            found.Sums.WithoutHsn,
            found.ShopOrders,
            found.Subscriptions,
            found.Gstins,
            BillMonthFile.NameOf(found))), cancellationToken);

    private static Task<IResult> GetMonthFileAsync(
        string month, HttpContext http, [FromServices] NpgsqlDataSource dataSource, [FromServices] ITenantContext tenant, CancellationToken cancellationToken) =>
        WithMonthAsync(month, http, dataSource, tenant, found => found.IsEmpty
            ? EndpointHelpers.NotFound("This month has no bills, so there's nothing to download.")
            : Results.File(BillMonthFile.Write(found), ExcelFile.ContentType, BillMonthFile.NameOf(found)), cancellationToken);

    private static async Task<IResult> WithMonthAsync(
        string month, HttpContext http, NpgsqlDataSource dataSource, ITenantContext tenant, Func<BillMonth, IResult> answer, CancellationToken cancellationToken)
    {
        if (!TryMonth(month, out var first))
        {
            return WrongMonth();
        }

        // It has every location's bills, so it isn't for someone who only sees some of them.
        if (!(await FacilityAccess.GetScopeAsync(http, cancellationToken)).AllFacilities)
        {
            return FacilityAccess.Denied();
        }

        http.Response.Headers.CacheControl = "private, no-store";
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var found = await BillMonths.LoadAsync(connection, transaction, tenant.FarmId.Value, first, cancellationToken);
        return found is null ? Results.NotFound() : found.First > found.Today ? WrongMonth() : answer(found);
    }

    private static BillMonthPart Part(MonthSum sum) => new(sum.Count, sum.Cancelled, sum.Total);

    private static BillMonthGst Gst(GstPart part) => new(part.Taxable, part.Cgst, part.Sgst, part.Igst, part.Tax);

    /// <summary>Who may make what: the customer has a delivered order already, so its bill is a correction.</summary>
    private sealed record MayMake(bool Manage, bool Fulfill, bool Refund)
    {
        public bool Covers(OrderForBill order) =>
            Manage || (order.Live is not null ? Refund : Fulfill && order.Status != SalesOrderStatus.Delivered);
    }

    private static async Task<MayMake> AllowedAsync(IPermissionChecker permissions, CancellationToken cancellationToken) => new(
        await permissions.HasPermissionAsync("bills:manage", cancellationToken),
        await permissions.HasPermissionAsync("orders:fulfill", cancellationToken),
        await permissions.HasPermissionAsync("orders:refund", cancellationToken));

    private static string Written(DateOnly day) => day.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    private static bool TryMonth(string? written, out DateOnly first)
    {
        first = default;
        return written is not null && MonthPattern().IsMatch(written) && DateOnly.TryParseExact($"{written}-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out first);
    }

    private static IResult WrongMonth() => EndpointHelpers.Invalid("month", "Pick a month up to this one, such as 2027-01.");

    [GeneratedRegex("^20[0-9]{2}-(0[1-9]|1[0-2])$")]
    private static partial Regex MonthPattern();
}

/// <summary>What the list of bills can show.</summary>
internal static class BillKinds
{
    public const string Bills = "bills";
    public const string CreditNotes = "credit_notes";

    /// <summary>Bills and credit notes that don't count any more.</summary>
    public const string Cancelled = "cancelled";

    public static readonly string[] All = [Bills, CreditNotes, Cancelled];
}

/// <param name="Bills">How many were made that month, cancelled ones too.</param>
/// <param name="Cancelled">Bills and credit notes.</param>
/// <param name="Waiting">Orders that should have a bill or a credit note and don't, whatever the month.</param>
public sealed record BillListCounts(int Bills, int CreditNotes, int Cancelled, int Waiting);

/// <param name="Total">How many there are of this kind in the month, or how many match the search.</param>
/// <param name="Counts">Of the month, whatever the search says.</param>
/// <param name="Amount">What all of them come to, without the cancelled ones, and <paramref name="Gst"/> the GST in that.</param>
/// <param name="GstType">registered, composition or unregistered. Null until the brand says.</param>
/// <param name="Month">The month shown, such as 2027-01, and <paramref name="ThisMonth"/> the one it's now.</param>
/// <param name="FirstMonth">The month of the brand's first bill.</param>
/// <param name="CanDownload">They may have the month's file.</param>
public sealed record BillListResponse(
    IReadOnlyList<BillListItem> Items, int Total, BillListCounts Counts, decimal Amount, decimal Gst, string Currency, string? GstType, string Month, string ThisMonth,
    string FirstMonth, bool CanDownload);

/// <param name="Kind">bill or credit_note.</param>
/// <param name="ExternalOrderName">The shop's own order name, e.g. <c>#1001</c> in Shopify.</param>
/// <param name="Counter">The counter it was sold at. Null for an online order.</param>
/// <param name="GstNumber">Null unless a business bought it.</param>
/// <param name="GoingTo">The state the parcel goes to. Null on a counter bill.</param>
/// <param name="Code">The part of its web address that can't be guessed.</param>
/// <param name="BillNumber">The bill a credit note takes off from.</param>
/// <param name="Credited">What credit notes took off this bill, in any month.</param>
/// <param name="LowersGst">False on a credit note that came after the last date for that.</param>
public sealed record BillListItem(
    string Kind,
    string Number,
    DateOnly Date,
    decimal Total,
    decimal Gst,
    Guid? OrderId,
    string? OrderNumber,
    string? ExternalOrderName,
    string? Counter,
    string CustomerName,
    string? GstNumber,
    string? GoingTo,
    string Code,
    DateTimeOffset? CancelledAt,
    string? CancelReason,
    string? BillNumber,
    decimal Credited,
    bool LowersGst);

/// <param name="Total">How many wait in all. The list has the oldest ones.</param>
/// <param name="BrandProblems">What the brand itself still has to fill in, which keeps all of them: gst_type, gst_number or seller_address.</param>
public sealed record WaitingBillsResponse(IReadOnlyList<WaitingBill> Items, int Total, IReadOnlyList<string> BrandProblems);

/// <param name="Since">When it was packed.</param>
/// <param name="Problems">What keeps this one.</param>
/// <param name="TooHigh">It has a bill, but money came off the order since, so a credit note is missing.</param>
/// <param name="IsReady">Nothing keeps it any more.</param>
/// <param name="CanMake">This person may make it.</param>
public sealed record WaitingBill(
    Guid OrderId,
    string OrderNumber,
    string? ExternalOrderName,
    string CustomerName,
    DateTimeOffset Since,
    string Currency,
    decimal Total,
    IReadOnlyList<OrderBillProblem> Problems,
    BillTooHigh? TooHigh,
    bool IsReady,
    bool CanMake);

/// <param name="By">How much more the bill says than the order is worth.</param>
public sealed record BillTooHigh(string BillNumber, decimal By);

public sealed record MakeWaitingBillsRequest(IReadOnlyList<Guid>? OrderIds);

public sealed record WaitingBillsMade(int Bills, int CreditNotes);

/// <param name="Cancelled">They aren't in the count or the total.</param>
public sealed record BillMonthPart(int Count, int Cancelled, decimal Total);

/// <param name="Taxable">What the GST is worked out on, and what has none.</param>
public sealed record BillMonthGst(decimal Taxable, decimal Cgst, decimal Sgst, decimal Igst, decimal Total);

/// <param name="UpTo">Today. A month that isn't over only has its bills so far.</param>
/// <param name="Left">The bills less the credit notes.</param>
/// <param name="Gst">The GST in <paramref name="Left"/>. Null when none of the bills has any.</param>
/// <param name="Waiting">Orders packed by the end of the month that still need a bill or a credit note, so they aren't in the file.</param>
/// <param name="WithoutHsn">Items whose HSN code is missing or too short.</param>
/// <param name="ShopOrders">Orders from Shopify or WooCommerce whose bills that shop makes.</param>
/// <param name="Subscriptions">Subscriptions and prepaid cards that were sold. They have no bill.</param>
/// <param name="GstNumbers">Every GST number on the bills.</param>
public sealed record BillMonthResponse(
    string Month,
    bool IsOver,
    DateOnly UpTo,
    string Currency,
    string? GstType,
    BillMonthPart Bills,
    BillMonthPart CreditNotes,
    decimal Left,
    BillMonthGst? Gst,
    string StateTaxName,
    int Waiting,
    IReadOnlyList<MonthItem> WithoutHsn,
    int ShopOrders,
    int Subscriptions,
    IReadOnlyList<string> GstNumbers,
    string FileName);
