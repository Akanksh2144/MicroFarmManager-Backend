using System.Text.Json.Serialization;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Infrastructure.Persistence;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Orders;

/// <summary>
/// A customer brings something back to the shop. Staff find the sale by its bill number, choose what came back and give the
/// money back. It's the same refund the brand's team makes on the order's page, with who made it at the counter. The device
/// names the return, so one it sends again because the internet dropped is the same return.
/// </summary>
internal static class PosReturns
{
    /// <summary>How many of the counter's last sales it lists.</summary>
    public const int Latest = 20;

    /// <summary>The kind of a manager's yes to a return.</summary>
    public const string Approval = "return";

    private const int MaxLines = 200;
    private const int NamesShown = 3;

    /// <summary>Razorpay sends it back to where the customer paid from. The others are by hand.</summary>
    public const string ByRazorpay = "razorpay";

    private static readonly string[] Methods = ["cash", "upi", "card", ByRazorpay];

    /// <summary>
    /// What goes back for these items: what they cost, down to the whole rupee, as on the bill. When nothing is left on the
    /// bill after it, it's all that's left, so bit by bit it comes to exactly what the customer paid.
    /// </summary>
    /// <param name="most">All that's left to give back on the bill.</param>
    public static decimal Amount(decimal most, IReadOnlyList<RefundLine> lines, IReadOnlyDictionary<Guid, int> chosen) =>
        lines.All(l => chosen.GetValueOrDefault(l.Id) == l.Left)
            ? most
            : Math.Min(Math.Floor(lines.Where(l => chosen.ContainsKey(l.Id)).Sum(l => RefundMath.Share(l, chosen[l.Id]).Amount)), most);

    /// <summary>
    /// The sales with this bill number, whichever of the brand's counters made them. Its last digits are enough: they're looked
    /// for in this tax year and the one before. Without a number, the last sales at this counter.
    /// </summary>
    public static async Task<List<PosSoldBill>> FindAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid organizationId, Guid counterId, string? number, CancellationToken cancellationToken)
    {
        var text = EndpointHelpers.TrimOrNull(number);
        var whole = PosBillNumber.Parse(text);
        var digits = text is null || whole is not null ? null : Digits(text);
        if (text is not null && whole is null && digits is null)
        {
            return [];
        }

        await using var find = EndpointHelpers.Sql(conn, tx, $"""
            with wanted as (
                select @whole::text as number where @whole::text is not null
                union all
                select c.bill_prefix || '-' || y.year || '-' || lpad(@digits::text, 5, '0')
                from public.pos_counters c
                cross join unnest(@years::text[]) as y(year)
                where c.organization_id = @org_id and @digits::text is not null
            ), found as (
                select o.id from wanted w
                join public.sales_orders o on o.order_number = w.number and o.organization_id = @org_id and o.pos_counter_id is not null
                union all
                (select o.id from public.sales_orders o
                 where @whole::text is null and @digits::text is null
                   and o.pos_counter_id = @counter_id and o.organization_id = @org_id and o.status <> 'cancelled'
                 order by o.created_at desc
                 limit {Latest})
            )
            select o.id, upper(o.order_number), o.created_at, c.name, o.total_amount, o.status = 'cancelled',
                   array(select l.product_name from public.sales_order_lines l
                         where l.sales_order_id = o.id and l.organization_id = o.organization_id
                         order by l.line_number limit {NamesShown}),
                   t.lines, t.sold, t.returned
            from found f
            join public.sales_orders o on o.id = f.id
            join public.pos_counters c on c.id = o.pos_counter_id and c.organization_id = o.organization_id
            cross join lateral (
                select count(*)::integer as lines, coalesce(sum(l.quantity_ordered), 0)::bigint as sold,
                       coalesce(sum(l.refunded_quantity), 0)::bigint as returned
                from public.sales_order_lines l
                where l.sales_order_id = o.id and l.organization_id = o.organization_id
            ) t
            order by o.created_at desc, o.id
            """);
        find.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
            .AddTyped("counter_id", NpgsqlDbType.Uuid, counterId)
            .AddTyped("whole", NpgsqlDbType.Text, whole?.ToString())
            .AddTyped("digits", NpgsqlDbType.Text, digits)
            .AddTyped("years", NpgsqlDbType.Array | NpgsqlDbType.Text, await YearsAsync(conn, tx, organizationId, cancellationToken));
        var found = new List<PosSoldBill>();
        await using var reader = await find.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var (sold, returned) = (reader.GetInt64(8), reader.GetInt64(9));
            found.Add(new PosSoldBill(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetFieldValue<DateTimeOffset>(2),
                reader.GetString(3).Trim(),
                reader.GetDecimal(4),
                reader.GetFieldValue<string[]>(6),
                reader.GetInt32(7),
                reader.GetBoolean(5) ? PosReturned.Cancelled : returned == 0 ? PosReturned.None : returned < sold ? PosReturned.Some : PosReturned.All));
        }

        return found;
    }

    /// <summary>One sale, with what each item comes to. Null when it isn't a counter sale of this brand.</summary>
    /// <param name="keyId">The brand's Razorpay key. Null when it isn't connected.</param>
    public static async Task<PosReturnBill?> LoadBillAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid organizationId, Guid saleId, string? keyId, CancellationToken cancellationToken)
    {
        await using var load = EndpointHelpers.Sql(conn, tx, """
            select upper(o.order_number), o.created_at, c.name, s.name,
                   array(select l.id from public.sales_order_lines l
                         join public.products p on p.id = l.product_id and p.organization_id = l.organization_id and p.counts_stock
                         where l.sales_order_id = o.id and l.organization_id = o.organization_id),
                   coalesce((select p.returns_need_manager from public.pos_settings p where p.organization_id = o.organization_id), true)
            from public.sales_orders o
            join public.pos_counters c on c.id = o.pos_counter_id and c.organization_id = o.organization_id
            join public.pos_staff s on s.id = o.pos_staff_id and s.organization_id = o.organization_id
            where o.id = @id and o.organization_id = @org_id
            """);
        load.Parameters.AddTyped("id", NpgsqlDbType.Uuid, saleId).AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
        (string Number, DateTimeOffset At, string Counter, string By, Guid[] Counted, bool NeedsManager) sale;
        await using (var reader = await load.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            sale = (reader.GetString(0), reader.GetFieldValue<DateTimeOffset>(1), reader.GetString(2).Trim(), reader.GetString(3).Trim(),
                reader.GetFieldValue<Guid[]>(4), reader.GetBoolean(5));
        }

        var order = (await OrderEndpoints.LoadRefundableAsync(conn, tx, organizationId, saleId, keyId, cancellationToken))!;
        return new PosReturnBill(
            saleId,
            sale.Number,
            sale.At,
            sale.Counter,
            sale.By,
            order.Money.Total,
            order.Version,
            order.Money.Most,
            order.Money.Refunded,
            LockOf(order),
            order.Payments.Where(p => p.Left > 0m)
                .GroupBy(p => p.Method)
                .Select(g => new PosPaidWith(g.Key, g.Sum(p => p.Left)))
                .OrderByDescending(p => p.Amount)
                .ToList(),
            order.Lines.Select(l => new PosReturnLine(
                l.Line.Id,
                l.Name,
                l.Line.Ordered,
                l.Line.Left,
                l.Line.Unit is null ? Enumerable.Range(1, l.Line.Left).Select(quantity => RefundMath.Share(l.Line, quantity).Amount).ToList() : [],
                IsCounted: sale.Counted.Contains(l.Line.Id),
                IsPastBestBefore: l.BestBefore < order.Today,
                l.Line.Unit is { } unit
                    ? new PosWeighed(unit, OrderAmounts.PerKgOrLitre(l.Line.UnitPrice, unit), l.Line.DiscountPercent)
                    : null)).ToList(),
            sale.NeedsManager,
            order.Payments.Where(p => p.ByRazorpay && p.Left > 0m).Sum(p => p.Left));
    }

    /// <summary>What's wrong with the request itself, before anything is looked up.</summary>
    public static IResult? Check(PosReturnRequest request)
    {
        if (request.Id == Guid.Empty)
        {
            return EndpointHelpers.Invalid(nameof(request.Id), "The return needs an id.");
        }

        if (request.Lines is not { Count: > 0 and <= MaxLines })
        {
            return EndpointHelpers.Invalid(nameof(request.Lines), $"Choose from 1 to {MaxLines} items.");
        }

        if (request.Lines.Any(l => l.Quantity is < 1 or > PosSales.MaxWeighed) || request.Lines.DistinctBy(l => l.LineId).Count() < request.Lines.Count)
        {
            return EndpointHelpers.Invalid(nameof(request.Lines), $"Send each item once, with a quantity from 1 to {PosSales.MaxWeighed}.");
        }

        if (!RefundReasons.All.ContainsKey(request.Reason ?? string.Empty))
        {
            return EndpointHelpers.Invalid(nameof(request.Reason), $"Say why: {string.Join(", ", RefundReasons.All.Keys)}.");
        }

        return Methods.Contains(request.Method)
            ? null
            : EndpointHelpers.Invalid(nameof(request.Method), $"Say how you gave it back: {string.Join(", ", Methods)}.");
    }

    /// <summary>Saves a return. When this id is saved already, nothing happens and that one is the answer.</summary>
    /// <returns>Why not, or the sale's shop when it's saved now.</returns>
    public static async Task<(IResult? Problem, Guid? NewAt)> MakeAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid organizationId,
        Guid deviceId,
        Guid counterId,
        int longestUnlockHours,
        string? keyId,
        PosReturnRequest request,
        CancellationToken cancellationToken)
    {
        await using (var wait = EndpointHelpers.Sql(conn, tx, "select pg_advisory_xact_lock(hashtextextended('pos_return:' || @id, 0))"))
        {
            wait.Parameters.AddTyped("id", NpgsqlDbType.Text, request.Id.ToString());
            await wait.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var find = EndpointHelpers.Sql(conn, tx, """
            select organization_id = @org_id and sales_order_id = @sale_id and pos_counter_id is not null from public.order_refunds where id = @id
            """))
        {
            find.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, request.Id)
                .AddTyped("sale_id", NpgsqlDbType.Uuid, request.SaleId)
                .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
            switch (await find.ExecuteScalarAsync(cancellationToken))
            {
                case true: return (null, null);
                case false: return (PosProblems.Conflict("return_id", "Start this return again", "That return id is already used."), null);
            }
        }

        if (await PosSales.SellerAsync(conn, tx, organizationId, deviceId, request.UnlockId, longestUnlockHours, cancellationToken) is not { } person)
        {
            return (PosProblems.Refused("locked", "The POS is locked", "Enter your PIN again."), null);
        }

        // A day that's being counted or closed waits for this, and this waits for it. So the cash is in one day, never in two.
        await using (var hold = EndpointHelpers.Sql(conn, tx, """
            select 1 from public.pos_days where counter_id = @counter_id and organization_id = @org_id and closed_at is null for share
            """))
        {
            hold.Parameters.AddTyped("counter_id", NpgsqlDbType.Uuid, counterId).AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
            await hold.ExecuteNonQueryAsync(cancellationToken);
        }

        if (await OrderEndpoints.HoldOrderAsync(conn, tx, organizationId, request.SaleId, cancellationToken) is not { } facilityId
            || await LoadBillAsync(conn, tx, organizationId, request.SaleId, keyId, cancellationToken) is not { } bill)
        {
            return (EndpointHelpers.NotFound("That sale isn't there."), null);
        }

        if (bill.Locked is { } locked)
        {
            return (PosProblems.Conflict("return_locked", "Can't take this back here", Why(locked), ("reason", locked)), null);
        }

        if (bill.Version != request.Version)
        {
            return (Changed(), null);
        }

        var order = (await OrderEndpoints.LoadRefundableAsync(conn, tx, organizationId, request.SaleId, keyId, cancellationToken))!;
        var chosen = request.Lines!.ToDictionary(l => l.LineId, l => l.Quantity);
        var isCounted = bill.Lines.Where(l => l.IsCounted).Select(l => l.Id).ToHashSet();
        var (problem, refund) = OrderEndpoints.WorkOut(order, new RefundQuoteRequest
        {
            // Nobody counts a one-off item, so it can't go back on the shelf.
            Lines = [.. request.Lines!.Select(l => new RefundLineRequest(
                l.LineId, l.Quantity, CameBack: true, PutInStock: l.CanSellAgain && isCounted.Contains(l.LineId)))],
            Amount = Amount(order.Money.Most, [.. order.Lines.Select(l => l.Line)], chosen),
            ByHand = request.Method != ByRazorpay,
        });
        if (refund is null)
        {
            return (problem, null);
        }

        if (request.Method == ByRazorpay && refund.HasByHand)
        {
            return (PosProblems.Conflict("razorpay_cant", "Razorpay can't send it back", "Razorpay can't send all of this back. Pick another way."), null);
        }

        if (request.ExpectedAmount != refund.Split.Back)
        {
            return (Changed(), null);
        }

        Guid? approvedBy = null;
        if (!person.IsManager && bill.NeedsManager)
        {
            approvedBy = await ApproverAsync(conn, tx, organizationId, deviceId, request.Id, refund.Split.Back, cancellationToken);
            if (approvedBy is null)
            {
                return (PosProblems.Refused(
                    "approval_needed",
                    "A manager is needed",
                    $"A manager has to approve giving back {EndpointHelpers.MoneyText(refund.Split.Back, order.Currency)}.",
                    ("amount", refund.Split.Back)), null);
            }
        }

        await OrderEndpoints.SaveRefundAsync(
            conn, tx, organizationId, request.SaleId, order, refund, request.Reason!, null, request.Method == ByRazorpay ? null : request.Method, cancellationToken,
            new RefundAtCounter(request.Id, counterId, person.Id, approvedBy));
        return (null, facilityId);
    }

    /// <summary>A return that's saved, with its credit note if that was made.</summary>
    public static async Task<PosReturnResponse> LoadAsync(
        NpgsqlConnection conn, Guid organizationId, Guid returnId, CancellationToken cancellationToken)
    {
        await using var load = new NpgsqlCommand("""
            select r.id, r.sales_order_id, upper(o.order_number), r.amount, p.way, r.created_at, s.name, a.name, btrim(o.currency),
                   c.id, c.name, o.delivery_phone, c.account_number is not distinct from @walk_in, upper(n.credit_note_number), n.public_code, n.total_amount,
                   exists (select 1 from public.order_refund_payments f
                           where f.refund_id = r.id and f.organization_id = r.organization_id and f.status = 'failed' and f.replaced_by is null)
            from public.order_refunds r
            join public.sales_orders o on o.id = r.sales_order_id and o.organization_id = r.organization_id
            join public.customers c on c.id = o.customer_id and c.organization_id = o.organization_id
            join public.pos_staff s on s.id = r.pos_staff_id and s.organization_id = r.organization_id
            left join public.pos_staff a on a.id = r.pos_approved_by and a.organization_id = r.organization_id
            left join public.credit_notes n on n.refund_id = r.id and n.organization_id = r.organization_id and n.status = 'issued'
                and n.public_code is not null
            left join lateral (
                select case when m.method = 'razorpay' then m.method else m.hand_method end as way from public.order_refund_payments m
                where m.refund_id = r.id and m.organization_id = r.organization_id limit 1
            ) p on true
            where r.id = @id and r.organization_id = @org_id
            """, conn);
        load.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, returnId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
            .AddTyped("walk_in", NpgsqlDbType.Text, PosCustomers.WalkInAccount);
        await using var reader = await load.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i).Trim();
        return new PosReturnResponse(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetString(2),
            reader.GetDecimal(3),
            Text(4),
            reader.GetFieldValue<DateTimeOffset>(5),
            reader.GetString(6).Trim(),
            Text(7),
            reader.GetString(8),
            reader.GetBoolean(12) ? null : new PosSoldTo(reader.GetGuid(9), reader.GetString(10).Trim(), Text(11)),
            reader.IsDBNull(13) ? null : new CreditNoteMade(reader.GetString(13), reader.GetString(14), reader.GetDecimal(15)),
            reader.GetBoolean(16));
    }

    /// <summary>The five digits at the end, or fewer. Null when what they typed has none there.</summary>
    private static string? Digits(string text)
    {
        var end = text[(Array.FindLastIndex(text.ToCharArray(), c => !char.IsAsciiDigit(c)) + 1)..].TrimStart('0');
        return end.Length is > 0 and <= 5 ? end : null;
    }

    private static async Task<string[]> YearsAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var ask = EndpointHelpers.Sql(conn, tx, "select private.brand_today(@org_id)");
        ask.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
        await using var reader = await ask.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var today = reader.GetFieldValue<DateOnly>(0);
        return [PosBillNumber.YearOf(today), PosBillNumber.YearOf(today.AddYears(-1))];
    }

    /// <summary>
    /// A counter sale is paid and gone. One that somebody changed since in the panel is for the panel, and so is one where
    /// Razorpay couldn't send something back: the brand holds more than it's worth, and that isn't this return's money.
    /// </summary>
    private static string? LockOf(OrderEndpoints.RefundableOrder order) =>
        order.Status == SalesOrderStatus.Cancelled ? PosReturned.Cancelled
        : order.Locked is not null || order.IsUnsent || order.Money.Due > 0m || order.Money.Extra > 0m ? PosReturned.InOrders
        : null;

    private static string Why(string locked) => locked == PosReturned.Cancelled
        ? "This sale was cancelled, so there's nothing to take back."
        : "Something on this sale has to be finished in the panel. The owner can give the money back there, in Orders.";

    private static IResult Changed() => PosProblems.Conflict(
        "return_changed", "This bill changed", "Something on it was just given back or changed, so this return isn't saved. Look at it again.");

    private static async Task<Guid?> ApproverAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid organizationId, Guid deviceId, Guid returnId, decimal amount, CancellationToken cancellationToken)
    {
        await using var find = EndpointHelpers.Sql(conn, tx, """
            select a.approved_by
            from public.pos_approvals a
            join public.pos_staff s on s.id = a.approved_by and s.organization_id = a.organization_id and s.kind = 'manager' and s.archived_at is null
            where a.sale_id = @id and a.device_id = @device_id and a.organization_id = @org_id and a.kind = @kind and a.amount >= @amount
            order by a.created_at desc
            limit 1
            """);
        find.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, returnId)
            .AddTyped("device_id", NpgsqlDbType.Uuid, deviceId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
            .AddTyped("kind", NpgsqlDbType.Text, Approval)
            .AddTyped("amount", NpgsqlDbType.Numeric, amount);
        return await find.ExecuteScalarAsync(cancellationToken) as Guid?;
    }
}

/// <summary>How much of a sale came back, and why it can't come back here.</summary>
internal static class PosReturned
{
    public const string None = "none";
    public const string Some = "some";
    public const string All = "all";
    public const string Cancelled = "cancelled";

    /// <summary>Somebody changed it in the panel, so it's given back there.</summary>
    public const string InOrders = "orders";
}

/// <summary>A sale in the list. It never says who bought it.</summary>
/// <param name="Items">The first few names on it.</param>
/// <param name="ItemCount">How many items are on it, those too.</param>
/// <param name="Returned">none, some, all or cancelled.</param>
public sealed record PosSoldBill(
    Guid SaleId,
    string BillNumber,
    DateTimeOffset SoldAt,
    string Counter,
    decimal Total,
    IReadOnlyList<string> Items,
    int ItemCount,
    string Returned);

/// <param name="Version">Goes back with the return, so nothing is given back twice.</param>
/// <param name="Most">All that's left to give back.</param>
/// <param name="GivenBack">What went back before.</param>
/// <param name="Locked">cancelled, or orders when it has to be done in the panel. Null when it can come back here.</param>
/// <param name="Paid">How they paid what's left, the most first.</param>
/// <param name="NeedsManager">A seller needs a manager's PIN for it. The owner picks that in Settings.</param>
/// <param name="ByRazorpay">How much of it Razorpay can send back to where it was paid from. 0 when it can't.</param>
public sealed record PosReturnBill(
    Guid SaleId,
    string BillNumber,
    DateTimeOffset SoldAt,
    string Counter,
    string SoldBy,
    decimal Total,
    string Version,
    decimal Most,
    decimal GivenBack,
    string? Locked,
    IReadOnlyList<PosPaidWith> Paid,
    IReadOnlyList<PosReturnLine> Lines,
    bool NeedsManager,
    decimal ByRazorpay);

/// <param name="Method">cash, upi, card, or another way recorded in the panel.</param>
public sealed record PosPaidWith(string Method, decimal Amount);

/// <param name="Left">How many can still come back.</param>
/// <param name="Amounts">What 1, 2, 3 and so on of them cost, up to <paramref name="Left"/>. Empty for something weighed.</param>
/// <param name="IsCounted">It can go back on the shelf and be counted there.</param>
/// <param name="IsPastBestBefore">It can't be sold again.</param>
/// <param name="Weighed">Null for packs.</param>
public sealed record PosReturnLine(
    Guid Id, string Name, int Sold, int Left, IReadOnlyList<decimal> Amounts, bool IsCounted, bool IsPastBestBefore,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PosWeighed? Weighed = null);

/// <summary>
/// What the POS needs to work out a weight that comes back. A sack has 25,000 grams, so an amount for each would be too much to
/// send. What q of them cost is what's left cost, less what's left after q cost, each rounded to the paisa.
/// </summary>
/// <param name="Unit">g or ml. How many were sold and are left is in that.</param>
/// <param name="Price">For a kg or a litre, with any GST in it.</param>
/// <param name="DiscountPercent">What came off it, with its share of what came off the bill.</param>
public sealed record PosWeighed(string Unit, decimal Price, decimal DiscountPercent);

/// <param name="Id">Made by the device. Sending the same one again gives the same return.</param>
/// <param name="Reason">One of <see cref="RefundReasons"/>.</param>
/// <param name="Method">How they give it back: cash, upi or card by hand, or razorpay, which sends it back by itself.</param>
/// <param name="ExpectedAmount">The money the button named. When it's no longer that, nothing is given back.</param>
public sealed record PosReturnRequest(
    Guid Id,
    Guid SaleId,
    Guid UnlockId,
    string? Version,
    IReadOnlyList<PosReturnRequestLine>? Lines,
    string? Reason,
    string? Method,
    decimal? ExpectedAmount);

/// <param name="CanSellAgain">It goes back on the shelf. No, unless somebody says so.</param>
public sealed record PosReturnRequestLine(Guid LineId, int Quantity, bool CanSellAgain = false);

/// <param name="Method">Null when nothing was given back, because the items were free.</param>
/// <param name="ApprovedBy">The manager who agreed. Null when a manager made it.</param>
/// <param name="Customer">Null for a walk-in customer.</param>
/// <param name="CreditNote">Null when it couldn't be made yet. The order's page offers to make it.</param>
/// <param name="Failed">Razorpay couldn't send the money back. It can be tried again on the order's page.</param>
public sealed record PosReturnResponse(
    Guid Id,
    Guid SaleId,
    string BillNumber,
    decimal Amount,
    string? Method,
    DateTimeOffset At,
    string By,
    string? ApprovedBy,
    string Currency,
    PosSoldTo? Customer,
    CreditNoteMade? CreditNote,
    bool Failed);
