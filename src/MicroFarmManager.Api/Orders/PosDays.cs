using MicroFarmManager.Api.Endpoints;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Orders;

/// <summary>
/// A counter's day, from the cash in the drawer when it starts to the count when it closes. What should be in the drawer is
/// always worked out from the sales, the returns, and the list of cash put in and taken out, so a sale that comes in later
/// still counts.
/// </summary>
internal sealed record PosDay
{
    public required Guid Id { get; init; }

    public required Guid CounterId { get; init; }

    public required string Counter { get; init; }

    public required string Shop { get; init; }

    public required string Currency { get; init; }

    public required DateTimeOffset OpenedAt { get; init; }

    public required string OpenedBy { get; init; }

    public required decimal OpeningCash { get; init; }

    public DateTimeOffset? ClosedAt { get; init; }

    public string? ClosedBy { get; init; }

    public decimal? Counted { get; init; }

    public decimal? LeftInDrawer { get; init; }

    public string? Note { get; init; }

    /// <summary>In the order they happened, with the ones taken off as a mistake.</summary>
    public IReadOnlyList<PosDayCash> Cash { get; init; } = [];

    /// <summary>In the order they were counted. The last one closed the day.</summary>
    public IReadOnlyList<PosDayCount> Counts { get; init; } = [];

    /// <summary>What each person sold, whoever took the most first.</summary>
    public IReadOnlyList<PosDaySeller> Sellers { get; init; } = [];

    public required PosDaySales Sales { get; init; }

    /// <summary>What was given back on returns at this counter, whenever those were sold.</summary>
    public PosDayGivenBack GivenBack { get; init; } = PosDayGivenBack.None;

    /// <summary>Each of those returns, in the order they were made.</summary>
    public IReadOnlyList<PosDayReturn> Returns { get; init; } = [];

    public decimal CashIn => Cash.Where(c => c.Kind == PosDays.In && c.RemovedAt is null).Sum(c => c.Amount);

    public decimal CashOut => Cash.Where(c => c.Kind == PosDays.Out && c.RemovedAt is null).Sum(c => c.Amount);

    public decimal Expected => OpeningCash + Sales.Cash + CashIn - CashOut - GivenBack.Cash;
}

/// <param name="Taken">The money that came in. It's what was taken that day, whatever was given back later.</param>
/// <param name="Other">Money recorded another way in the panel, such as a bank transfer.</param>
/// <param name="Discount">What came off those bills.</param>
public sealed record PosDaySales(int Count, decimal Taken, decimal Cash, decimal Upi, decimal Card, decimal Other, decimal Discount)
{
    public static readonly PosDaySales None = new(0, 0m, 0m, 0m, 0m, 0m, 0m);

    public static PosDaySales operator +(PosDaySales a, PosDaySales b) => new(
        a.Count + b.Count, a.Taken + b.Taken, a.Cash + b.Cash, a.Upi + b.Upi, a.Card + b.Card, a.Other + b.Other, a.Discount + b.Discount);
}

/// <param name="Count">How many returns.</param>
public sealed record PosDayGivenBack(int Count, decimal Total, decimal Cash, decimal Upi, decimal Card)
{
    public static readonly PosDayGivenBack None = new(0, 0m, 0m, 0m, 0m);
}

/// <param name="By">Who made it at the counter.</param>
/// <param name="ApprovedBy">The manager who agreed. Null when a manager made it.</param>
/// <param name="SaleId">The order it's on.</param>
/// <param name="Amount">What was given back. 0 when the items were free, or when it was recorded by mistake and taken back.</param>
/// <param name="Method">cash, upi or card. Null when nothing was given back.</param>
/// <param name="Reason">One of <see cref="RefundReasons"/>.</param>
/// <param name="Items">What came back, such as 2 × Honey 500 g.</param>
public sealed record PosDayReturn(
    Guid Id,
    DateTimeOffset At,
    string By,
    string? ApprovedBy,
    Guid SaleId,
    string BillNumber,
    decimal Amount,
    string? Method,
    string? Reason,
    IReadOnlyList<string> Items);

public sealed record PosDaySeller(string Name, int Count, decimal Taken, decimal Discount);

/// <param name="Kind">in or out.</param>
/// <param name="Reason">What it was for, in their words.</param>
/// <param name="RemovedAt">When it was taken off as a mistake. It no longer counts.</param>
public sealed record PosDayCash(
    Guid Id, string Kind, decimal Amount, string Reason, string By, DateTimeOffset At, DateTimeOffset? RemovedAt, string? RemovedBy);

/// <param name="Expected">What should have been there, as the POS showed it then. Null when it was counted without internet.</param>
public sealed record PosDayCount(Guid Id, decimal Counted, decimal? Expected, string By, DateTimeOffset At);

internal static class PosDays
{
    public const string In = "in";
    public const string Out = "out";

    /// <summary>The returns made at the counter of a day aliased <c>d</c>, from its start to its end. One that was undone never happened.</summary>
    private const string ReturnsOfDaySql = """
        select r.id, r.created_at, s.name, a.name, o.id, upper(o.order_number),
               coalesce((select sum(m.amount) from public.order_refund_payments m
                         where m.refund_id = r.id and m.organization_id = r.organization_id
                           and (m.status = 'refunded' or (m.method = 'razorpay' and m.status in ('waiting', 'on_its_way')))), 0),
               (select case when m.method = 'razorpay' then 'upi' else m.hand_method end from public.order_refund_payments m
                where m.refund_id = r.id and m.organization_id = r.organization_id limit 1),
               r.reason,
               array(select case when l.unit is null then i.quantity || ' × ' || i.product_name
                                 when i.quantity < 1000 then i.quantity || ' ' || l.unit || ' of ' || i.product_name
                                 else trim_scale(i.quantity / 1000.0) || case when l.unit = 'g' then ' kg of ' when i.quantity = 1000 then ' litre of '
                                                                           else ' litres of ' end || i.product_name end
                     from public.order_refund_items i
                     left join public.sales_order_lines l on l.id = i.sales_order_line_id and l.organization_id = i.organization_id
                     where i.refund_id = r.id and i.organization_id = r.organization_id order by i.product_name, i.id)
        from public.pos_days d
        join public.order_refunds r on r.pos_counter_id = d.counter_id and r.organization_id = d.organization_id and r.undone_at is null
            and r.created_at >= d.opened_at and r.created_at < coalesce(d.closed_at, 'infinity')
        join public.sales_orders o on o.id = r.sales_order_id and o.organization_id = r.organization_id
        join public.pos_staff s on s.id = r.pos_staff_id and s.organization_id = r.organization_id
        left join public.pos_staff a on a.id = r.pos_approved_by and a.organization_id = r.organization_id
        """;

    public static async Task<PosDay?> LoadAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid organizationId, Guid dayId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            select d.id, d.counter_id, c.name, f.name, btrim(o.currency), d.opened_at, s.name, d.opening_cash, d.closed_at, e.name,
                   d.counted_cash, d.left_in_drawer, d.note
            from public.pos_days d
            join public.organizations o on o.id = d.organization_id
            join public.pos_counters c on c.id = d.counter_id and c.organization_id = d.organization_id
            join public.facilities f on f.id = c.facility_id and f.organization_id = c.organization_id
            join public.pos_staff s on s.id = d.opened_by and s.organization_id = d.organization_id
            left join public.pos_staff e on e.id = d.closed_by and e.organization_id = d.organization_id
            where d.id = @id and d.organization_id = @org_id;

            select m.id, m.kind, m.amount, m.reason, s.name, m.happened_at, m.removed_at, r.name
            from public.pos_cash_entries m
            join public.pos_staff s on s.id = m.staff_id and s.organization_id = m.organization_id
            left join public.pos_staff r on r.id = m.removed_by and r.organization_id = m.organization_id
            where m.day_id = @id and m.organization_id = @org_id
            order by m.happened_at, m.created_at, m.id;

            select n.id, n.counted, n.expected, s.name, n.counted_at
            from public.pos_cash_counts n
            join public.pos_staff s on s.id = n.staff_id and s.organization_id = n.organization_id
            where n.day_id = @id and n.organization_id = @org_id
            order by n.counted_at, n.created_at, n.id;

            select s.name, x.sales, x.taken, x.cash, x.upi, x.card, x.discount
            from public.pos_days d
            cross join lateral private.pos_counter_sales(d.organization_id, d.counter_id, d.opened_at, d.closed_at) x
            left join public.pos_staff s on s.id = x.staff_id and s.organization_id = d.organization_id
            where d.id = @id and d.organization_id = @org_id
            order by x.taken desc, x.sales desc, s.name;

            select x.* from public.pos_days d
            cross join lateral private.pos_counter_returns(d.organization_id, d.counter_id, d.opened_at, d.closed_at) x
            where d.id = @id and d.organization_id = @org_id;

            {ReturnsOfDaySql}
            where d.id = @id and d.organization_id = @org_id
            order by r.created_at, r.id;
            """, conn, tx);
        command.Parameters.AddTyped("id", NpgsqlDbType.Uuid, dayId).AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var day = new PosDay
        {
            Id = reader.GetGuid(0),
            CounterId = reader.GetGuid(1),
            Counter = reader.GetString(2).Trim(),
            Shop = reader.GetString(3).Trim(),
            Currency = reader.GetString(4),
            OpenedAt = reader.GetFieldValue<DateTimeOffset>(5),
            OpenedBy = reader.GetString(6).Trim(),
            OpeningCash = reader.GetDecimal(7),
            ClosedAt = reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8),
            ClosedBy = reader.IsDBNull(9) ? null : reader.GetString(9).Trim(),
            Counted = reader.IsDBNull(10) ? null : reader.GetDecimal(10),
            LeftInDrawer = reader.IsDBNull(11) ? null : reader.GetDecimal(11),
            Note = reader.IsDBNull(12) ? null : reader.GetString(12),
            Sales = PosDaySales.None,
        };

        await reader.NextResultAsync(cancellationToken);
        var cash = new List<PosDayCash>();
        while (await reader.ReadAsync(cancellationToken))
        {
            cash.Add(new PosDayCash(
                reader.GetGuid(0), reader.GetString(1), reader.GetDecimal(2), reader.GetString(3).Trim(), reader.GetString(4).Trim(),
                reader.GetFieldValue<DateTimeOffset>(5),
                reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
                reader.IsDBNull(7) ? null : reader.GetString(7).Trim()));
        }

        await reader.NextResultAsync(cancellationToken);
        var counts = new List<PosDayCount>();
        while (await reader.ReadAsync(cancellationToken))
        {
            counts.Add(new PosDayCount(
                reader.GetGuid(0), reader.GetDecimal(1), reader.IsDBNull(2) ? null : reader.GetDecimal(2), reader.GetString(3).Trim(),
                reader.GetFieldValue<DateTimeOffset>(4)));
        }

        await reader.NextResultAsync(cancellationToken);
        var sellers = new List<PosDaySeller>();
        var sales = PosDaySales.None;
        while (await reader.ReadAsync(cancellationToken))
        {
            var sold = ReadSales(reader, 1);
            sales += sold;
            sellers.Add(new PosDaySeller(reader.IsDBNull(0) ? string.Empty : reader.GetString(0).Trim(), sold.Count, sold.Taken, sold.Discount));
        }

        await reader.NextResultAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var givenBack = ReadGivenBack(reader, 0);
        await reader.NextResultAsync(cancellationToken);
        return day with
        {
            Cash = cash,
            Counts = counts,
            Sellers = sellers,
            Sales = sales,
            GivenBack = givenBack,
            Returns = await ReadReturnsAsync(reader, cancellationToken),
        };
    }

    /// <summary>Reads what <c>private.pos_counter_sales</c> gives, from its number of sales on.</summary>
    public static PosDaySales ReadSales(NpgsqlDataReader reader, int at)
    {
        var (taken, cash, upi, card) = (reader.GetDecimal(at + 1), reader.GetDecimal(at + 2), reader.GetDecimal(at + 3), reader.GetDecimal(at + 4));
        return new PosDaySales(reader.GetInt32(at), taken, cash, upi, card, taken - cash - upi - card, reader.GetDecimal(at + 5));
    }

    /// <summary>Reads what <c>private.pos_counter_returns</c> gives, from its number of returns on.</summary>
    public static PosDayGivenBack ReadGivenBack(NpgsqlDataReader reader, int at) => new(
        reader.GetInt32(at), reader.GetDecimal(at + 1), reader.GetDecimal(at + 2), reader.GetDecimal(at + 3), reader.GetDecimal(at + 4));

    private static async Task<List<PosDayReturn>> ReadReturnsAsync(NpgsqlDataReader reader, CancellationToken cancellationToken)
    {
        var returns = new List<PosDayReturn>();
        while (await reader.ReadAsync(cancellationToken))
        {
            returns.Add(new PosDayReturn(
                reader.GetGuid(0),
                reader.GetFieldValue<DateTimeOffset>(1),
                reader.GetString(2).Trim(),
                reader.IsDBNull(3) ? null : reader.GetString(3).Trim(),
                reader.GetGuid(4),
                reader.GetString(5),
                reader.GetDecimal(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.GetFieldValue<string[]>(9)));
        }

        return returns;
    }

    /// <summary>The day that's open at a counter, as its device shows it, and what was left in the drawer the last time one was closed.</summary>
    public static async Task<(PosOpenDay? Day, PosLastClose? Last)> AtCounterAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid organizationId, Guid counterId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            select d.id, d.opened_at, s.name, d.opening_cash
            from public.pos_days d
            join public.pos_staff s on s.id = d.opened_by and s.organization_id = d.organization_id
            where d.counter_id = @counter_id and d.organization_id = @org_id and d.closed_at is null;

            select m.id, m.kind, m.amount, m.reason, s.name, m.happened_at
            from public.pos_days d
            join public.pos_cash_entries m on m.day_id = d.id and m.organization_id = d.organization_id
            join public.pos_staff s on s.id = m.staff_id and s.organization_id = m.organization_id
            where d.counter_id = @counter_id and d.organization_id = @org_id and d.closed_at is null and m.removed_at is null
            order by m.happened_at, m.created_at, m.id;

            select d.left_in_drawer, d.closed_at
            from public.pos_days d
            where d.counter_id = @counter_id and d.organization_id = @org_id and d.closed_at is not null
            order by d.opened_at desc
            limit 1;

            {ReturnsOfDaySql}
            where d.counter_id = @counter_id and d.organization_id = @org_id and d.closed_at is null
            order by r.created_at, r.id;
            """, conn, tx);
        command.Parameters.AddTyped("counter_id", NpgsqlDbType.Uuid, counterId).AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var cash = new List<PosOpenDayCash>();
        PosOpenDay? day = await reader.ReadAsync(cancellationToken)
            ? new PosOpenDay(reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1), reader.GetString(2).Trim(), reader.GetDecimal(3), cash)
            : null;
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            cash.Add(new PosOpenDayCash(
                reader.GetGuid(0), reader.GetString(1), reader.GetDecimal(2), reader.GetString(3).Trim(), reader.GetString(4).Trim(),
                reader.GetFieldValue<DateTimeOffset>(5)));
        }

        await reader.NextResultAsync(cancellationToken);
        var last = await reader.ReadAsync(cancellationToken)
            ? new PosLastClose(reader.GetDecimal(0), reader.GetFieldValue<DateTimeOffset>(1))
            : null;
        await reader.NextResultAsync(cancellationToken);
        return (day is null ? null : day with { Returns = await ReadReturnsAsync(reader, cancellationToken) }, last);
    }
}

/// <summary>
/// The day that's open at a counter. It doesn't say what should be in the drawer, because staff count the cash first.
/// </summary>
/// <param name="Cash">Put in and taken out so far, without what was taken off as a mistake.</param>
public sealed record PosOpenDay(Guid Id, DateTimeOffset OpenedAt, string OpenedBy, decimal OpeningCash, IReadOnlyList<PosOpenDayCash> Cash)
{
    /// <summary>What was given back at this counter so far.</summary>
    public IReadOnlyList<PosDayReturn> Returns { get; init; } = [];
}

/// <param name="Kind">in or out.</param>
public sealed record PosOpenDayCash(Guid Id, string Kind, decimal Amount, string Reason, string By, DateTimeOffset At);

/// <param name="Left">What stayed in the drawer, which is what should be there now.</param>
public sealed record PosLastClose(decimal Left, DateTimeOffset ClosedAt);
