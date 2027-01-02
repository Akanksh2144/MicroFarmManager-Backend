using System.Globalization;
using System.Net;
using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Infrastructure.Persistence;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Orders;

/// <summary>Who a bill is from or for, as they were the day it was made.</summary>
/// <param name="Name">The registered name.</param>
/// <param name="BrandName">What customers know it as, when that's another name.</param>
/// <param name="ServiceCode">The GST code of what we do. Only ours.</param>
public sealed record BillParty(
    string Name,
    string? BrandName = null,
    string? Line1 = null,
    string? Line2 = null,
    string? City = null,
    string? State = null,
    string? PostalCode = null,
    string? GstNumber = null,
    string? Pan = null,
    string? Email = null,
    string? Phone = null,
    string? ServiceCode = null);

/// <summary>Who we are on our bills, and where brands send the money.</summary>
internal sealed record OurDetails(
    BillParty Us, decimal GstRatePercent, string BillPrefix, string? UpiId, string? BankAccountName, string? BankAccountNumber, string? BankIfsc, string? BankName);

internal static class BillSteps
{
    public const string ToPay = "to_pay";
    public const string Late = "late";

    /// <summary>The brand says it paid, and our team hasn't looked yet.</summary>
    public const string Checking = "checking";
    public const string Paid = "paid";
}

internal static class BillPaymentStates
{
    public const string Checking = "checking";
    public const string Confirmed = "confirmed";
    public const string NotFound = "not_found";
    public const string Cancelled = "cancelled";
}

/// <summary>A bill in a list.</summary>
/// <param name="Covered">What our team saw come in, with tax the brand kept back.</param>
/// <param name="IsChecking">The brand says it paid, and our team hasn't looked yet.</param>
/// <param name="NotFound">Our team looked for the newest payment and it isn't there.</param>
internal sealed record PlatformBill(
    Guid Id, Guid OrganizationId, string Number, DateOnly Month, DateOnly BilledOn, DateOnly DueOn, decimal Total, decimal Covered, bool IsChecking, bool NotFound)
{
    public decimal Left => Math.Max(Total - Covered, 0m);

    public string StepOn(DateOnly today) =>
        Left == 0m ? BillSteps.Paid : IsChecking ? BillSteps.Checking : today > DueOn ? BillSteps.Late : BillSteps.ToPay;
}

/// <summary>
/// Our monthly bills to brands. One is made when a month is over, as soon as our own details are there, and never changes after
/// that. The brand's page, our team's page and a job that runs all day each make the ones that are due.
/// </summary>
internal static class PlatformBills
{
    public const int LastNumber = 9_999;

    /// <summary>Nobody is emailed about a bill that's older than this.</summary>
    private const int DaysToEmail = 7;

    private const string BillSql = $"""
        select b.id, b.organization_id, b.bill_number, b.month, b.billed_on, b.due_on, b.total,
               coalesce(p.covered, 0), coalesce(p.is_checking, false), coalesce(p.not_found, false)
        from public.platform_bills b
        left join lateral (
            select sum(p.amount + p.tax_kept_back) filter (where p.status = '{BillPaymentStates.Confirmed}') as covered,
                   bool_or(p.status = '{BillPaymentStates.Checking}') as is_checking,
                   (array_agg(p.status order by p.told_at desc) filter (where p.status <> '{BillPaymentStates.Cancelled}'))[1] = '{BillPaymentStates.NotFound}' as not_found
            from public.platform_bill_payments p where p.bill_id = b.id) p on true
        """;

    /// <summary>The newest of our details. Null until our team saves them, and no bill is made before that.</summary>
    public static async Task<OurDetails?> DetailsAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken)
    {
        await using var load = new NpgsqlCommand("""
            select legal_name, address_line1, address_line2, city, state, postal_code, gst_number, pan, email, phone, service_code,
                   gst_rate_percent, bill_prefix, upi_id, bank_account_name, bank_account_number, bank_ifsc, bank_name
            from public.platform_details order by id desc limit 1
            """, connection, transaction);
        await using var reader = await load.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        string? Text(int at) => reader.IsDBNull(at) ? null : reader.GetString(at);
        return new(
            new(reader.GetString(0), null, Text(1), Text(2), Text(3), Text(4), Text(5), Text(6), Text(7), Text(8), Text(9), Text(10)),
            reader.GetDecimal(11), reader.GetString(12), Text(13), Text(14), Text(15), Text(16), Text(17));
    }

    /// <summary>Makes every bill that's due for a brand. The brand is locked, so a month never gets two.</summary>
    public static async Task MakeDueAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, FeeBrand brand, CancellationToken cancellationToken)
    {
        if (await DetailsAsync(connection, transaction, cancellationToken) is not { } ours)
        {
            return;
        }

        var (fees, billed) = (new SortedDictionary<DateOnly, decimal>(), new HashSet<DateOnly>());
        await using (var find = EndpointHelpers.Sql(connection, transaction, """
            select m.month, m.fee_amount from public.platform_fee_months m
            where m.organization_id = @org_id and m.fee_amount > 0
              and not exists (select 1 from public.platform_bills b where b.organization_id = m.organization_id and b.month = m.month);
            select b.month from public.platform_bills b where b.organization_id = @org_id
            """))
        {
            find.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, brand.OrganizationId);
            await using var reader = await find.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                fees[reader.GetFieldValue<DateOnly>(0)] = reader.GetDecimal(1);
            }

            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                billed.Add(reader.GetFieldValue<DateOnly>(0));
            }
        }

        var waiting = await WaitingAsync(connection, transaction, brand.OrganizationId, cancellationToken);
        var months = fees.Keys
            // A line that came after its own month's bill goes on the next one.
            .Concat(waiting.Where(w => w.Kind != BillLineKinds.Off).Select(w =>
            {
                var month = FeeMath.FirstOf(w.AddedOn);
                while (billed.Contains(month))
                {
                    month = month.AddMonths(1);
                }

                return month;
            }))
            .Where(m => m < brand.Month).Distinct().Order().ToList();
        if (months.Count == 0)
        {
            return;
        }

        var buyer = await BuyerAsync(connection, transaction, brand.OrganizationId, cancellationToken);
        foreach (var month in months)
        {
            var lines = BillSums.Lines(
                $"Online selling, {MonthText(month)}", fees.GetValueOrDefault(month), [.. waiting.Where(w => w.AddedOn < month.AddMonths(1))]);
            if (lines.Count == 0)
            {
                continue;
            }

            await SaveAsync(connection, transaction, brand, month, ours, buyer, lines, cancellationToken);
            waiting = [.. waiting.Select(w => w with { Left = w.Left - Math.Abs(lines.Where(l => l.ExtraId == w.Id).Sum(l => l.Amount)) }).Where(w => w.Left > 0m)];
        }
    }

    /// <summary>The extra lines of a brand that no bill has yet, or not all of, oldest first.</summary>
    public static async Task<List<WaitingExtra>> WaitingAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var load = EndpointHelpers.Sql(connection, transaction, """
            select e.id, e.kind, e.label, e.amount - coalesce(used.amount, 0), (e.added_at at time zone o.timezone)::date
            from public.platform_fee_extras e
            join public.organizations o on o.id = e.organization_id
            left join lateral (select sum(abs(l.amount)) as amount from public.platform_bill_lines l where l.extra_id = e.id) used on true
            where e.organization_id = @org_id and e.cancelled_at is null and e.amount > coalesce(used.amount, 0)
            order by e.added_at, e.id
            """);
        load.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
        var waiting = new List<WaitingExtra>();
        await using var reader = await load.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            waiting.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetDecimal(3), reader.GetFieldValue<DateOnly>(4)));
        }

        return waiting;
    }

    /// <summary>Every bill of a brand, newest first.</summary>
    public static async Task<List<PlatformBill>> OfAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var load = new NpgsqlCommand($"{BillSql} where b.organization_id = @org_id order by b.month desc", connection, transaction);
        load.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
        return await ReadAsync(load, cancellationToken);
    }

    /// <summary>For every brand, the bills that aren't paid and the newest one.</summary>
    public static async Task<ILookup<Guid, PlatformBill>> OpenAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var load = new NpgsqlCommand($"""
            {BillSql}
            where b.total > coalesce(p.covered, 0)
               or not exists (select 1 from public.platform_bills later where later.organization_id = b.organization_id and later.month > b.month)
            order by b.month desc
            """, connection);
        return (await ReadAsync(load, cancellationToken)).ToLookup(b => b.OrganizationId);
    }

    /// <summary>One bill of a brand. Null when it isn't that brand's.</summary>
    public static async Task<PlatformBill?> FindAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid organizationId, Guid billId, CancellationToken cancellationToken)
    {
        await using var load = EndpointHelpers.Sql(connection, transaction, $"{BillSql} where b.organization_id = @org_id and b.id = @id");
        load.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, organizationId).AddTyped("id", NpgsqlDbType.Uuid, billId);
        return (await ReadAsync(load, cancellationToken)).SingleOrDefault();
    }

    /// <summary>Emails the owner about each new bill, once. A bill that can't be sent is tried again the next time.</summary>
    /// <returns>How many bills somebody was emailed about.</returns>
    public static async Task<int> EmailDueAsync(
        NpgsqlDataSource dataSource, IEmailSender email, string? webUrl, Action<Guid, Exception> failed, CancellationToken cancellationToken)
    {
        if (!email.Configured || webUrl is null)
        {
            return 0;
        }

        var due = new List<(Guid Id, string From, DateOnly Month, decimal Total, DateOnly DueOn, string[] To)>();
        await using (var find = dataSource.CreateCommand($"""
            select b.id, b.seller ->> 'name', b.month, b.total, b.due_on, owners.emails
            from public.platform_bills b
            cross join lateral (
                select array_agg(distinct lower(btrim(u.email))) as emails
                from public.organization_memberships m
                join public.membership_roles mr on mr.membership_id = m.id
                join public.roles r on r.id = mr.role_id and r.code = 'owner'
                join auth.users u on u.id = m.user_id
                where m.organization_id = b.organization_id and m.status = 'active' and nullif(btrim(u.email), '') is not null and u.email_confirmed_at is not null
            ) owners
            where b.emailed_at is null and b.total > 0 and b.created_at > now() - interval '{DaysToEmail} days' and owners.emails is not null
            order by b.created_at
            """))
        {
            await using var reader = await find.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                due.Add((
                    reader.GetGuid(0), reader.GetString(1), reader.GetFieldValue<DateOnly>(2), reader.GetDecimal(3), reader.GetFieldValue<DateOnly>(4),
                    reader.GetFieldValue<string[]>(5)));
            }
        }

        var sent = 0;
        foreach (var bill in due)
        {
            // Two servers can look at once, so each bill is taken first.
            if (!await MarkAsync(dataSource, bill.Id, isSent: true, cancellationToken))
            {
                continue;
            }

            var (subject, html, text) = Email(bill.From, bill.Month, bill.Total, bill.DueOn, $"{webUrl}/settings?tab=plan&bill={bill.Id}");
            var reached = false;
            foreach (var to in bill.To)
            {
                try
                {
                    await email.SendAsync(to, subject, html, text, cancellationToken);
                    reached = true;
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    failed(bill.Id, exception);
                }
            }

            if (reached)
            {
                sent++;
            }
            else
            {
                await MarkAsync(dataSource, bill.Id, isSent: false, cancellationToken);
            }
        }

        return sent;
    }

    /// <summary>It never has our bank details, so nobody gets used to paying what an email says.</summary>
    internal static (string Subject, string Html, string Text) Email(string from, DateOnly month, decimal total, DateOnly dueOn, string link)
    {
        var (amount, due) = (EndpointHelpers.PriceText(total, "INR"), dueOn.ToString("d MMMM yyyy", CultureInfo.InvariantCulture));
        var subject = $"Your bill for {MonthText(month)} is {amount}";
        var say = $"Your bill for {MonthText(month)} is {amount}. Please pay it by {due}.";
        return (
            subject,
            $"""
             <p>{WebUtility.HtmlEncode(say)}</p>
             <p><a href="{WebUtility.HtmlEncode(link)}">See the bill and pay</a></p>
             <p>{WebUtility.HtmlEncode(from)}</p>
             """,
            $"{say}\n\nSee the bill and pay: {link}\n\n{from}");
    }

    internal static string MonthText(DateOnly month) => month.ToString("MMMM yyyy", CultureInfo.InvariantCulture);

    private static async Task<bool> MarkAsync(NpgsqlDataSource dataSource, Guid billId, bool isSent, CancellationToken cancellationToken)
    {
        await using var mark = dataSource.CreateCommand(isSent
            ? "update public.platform_bills set emailed_at = now() where id = @id and emailed_at is null"
            : "update public.platform_bills set emailed_at = null where id = @id");
        mark.Parameters.AddTyped("id", NpgsqlDbType.Uuid, billId);
        return await mark.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>The brand as its own GST page has it: its registered name, its number and its main place.</summary>
    private static async Task<(BillParty Party, string? State)> BuyerAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var load = EndpointHelpers.Sql(connection, transaction, """
            select o.name, o.legal_name, o.gst_type, o.tax_id, f.address_line1, f.address_line2, f.city, f.state_province, f.postal_code
            from public.organizations o
            left join lateral (
                select * from public.facilities p where p.organization_id = o.id and p.is_active order by p.is_primary desc, p.created_at limit 1) f on true
            where o.id = @org_id
            """);
        load.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
        await using var reader = await load.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        string? Text(int at) => reader.IsDBNull(at) ? null : EndpointHelpers.TrimOrNull(reader.GetString(at));
        var (name, legal, gstType, taxId) = (Text(0)!, Text(1), Text(2), Text(3));
        var state = Gstin.HomeState(gstType, taxId, Text(7), Text(8));
        var hasNumber = gstType is GstTypes.Registered or GstTypes.Composition && Gstin.IsValid(taxId);
        return (new(
            legal ?? name, legal is not null && !string.Equals(legal, name, StringComparison.OrdinalIgnoreCase) ? name : null,
            Text(4), Text(5), Text(6), IndianStates.Of(Text(7), Text(8)) ?? Text(7) ?? state, Text(8), hasNumber ? taxId : null), state);
    }

    private static async Task SaveAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, FeeBrand brand, DateOnly month, OurDetails ours,
        (BillParty Party, string? State) buyer, IReadOnlyList<NewBillLine> lines, CancellationToken cancellationToken)
    {
        var subtotal = lines.Sum(l => l.Amount);
        var home = Gstin.HomeState(ours.Us.GstNumber is null ? null : GstTypes.Registered, ours.Us.GstNumber, ours.Us.State, ours.Us.PostalCode);
        // A brand whose state we don't know is billed as one in ours, which is what GST says to do.
        var gst = BillSums.Gst(subtotal, ours.Us.GstNumber is null ? null : ours.GstRatePercent, buyer.State is not null && buyer.State != home);

        // A tax year starts in April.
        var year = brand.Today.Month >= 4 ? brand.Today.Year : brand.Today.Year - 1;
        int number;
        await using (var next = EndpointHelpers.Sql(connection, transaction, """
            insert into public.platform_bill_numbers as n (fiscal_year_start, last_number) values (@year, 1)
            on conflict (fiscal_year_start) do update set last_number = n.last_number + 1
            returning last_number
            """))
        {
            next.Parameters.AddTyped("year", NpgsqlDbType.Integer, year);
            number = (int)(await next.ExecuteScalarAsync(cancellationToken))!;
        }

        await using var save = EndpointHelpers.Sql(connection, transaction, """
            with bill as (
                insert into public.platform_bills (
                    organization_id, month, bill_number, billed_on, due_on, seller, buyer, subtotal, gst_rate_percent, cgst_amount, sgst_amount, igst_amount)
                values (@org_id, @month, @number, @today, @due, @seller, @buyer, @subtotal, @rate, @cgst, @sgst, @igst)
                returning id, organization_id)
            insert into public.platform_bill_lines (bill_id, organization_id, position, kind, label, amount, extra_id)
            select bill.id, bill.organization_id, l.position, l.kind, l.label, l.amount, l.extra_id
            from bill, unnest(@kinds, @labels, @amounts, @extras) with ordinality as l(kind, label, amount, extra_id, position)
            """);
        save.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, brand.OrganizationId)
            .AddTyped("month", NpgsqlDbType.Date, month)
            .AddTyped("number", NpgsqlDbType.Text, NumberText(ours.BillPrefix, brand.Today, number))
            .AddTyped("today", NpgsqlDbType.Date, brand.Today)
            .AddTyped("due", NpgsqlDbType.Date, brand.Today.AddDays(BillSums.DaysToPay))
            .AddTyped("seller", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(ours.Us, BillEndpoints.Json))
            .AddTyped("buyer", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(buyer.Party, BillEndpoints.Json))
            .AddTyped("subtotal", NpgsqlDbType.Numeric, subtotal)
            .AddTyped("rate", NpgsqlDbType.Numeric, gst.RatePercent)
            .AddTyped("cgst", NpgsqlDbType.Numeric, gst.Cgst)
            .AddTyped("sgst", NpgsqlDbType.Numeric, gst.Sgst)
            .AddTyped("igst", NpgsqlDbType.Numeric, gst.Igst)
            .AddTyped("kinds", NpgsqlDbType.Array | NpgsqlDbType.Text, lines.Select(l => l.Kind).ToArray())
            .AddTyped("labels", NpgsqlDbType.Array | NpgsqlDbType.Text, lines.Select(l => l.Label).ToArray())
            .AddTyped("amounts", NpgsqlDbType.Array | NpgsqlDbType.Numeric, lines.Select(l => l.Amount).ToArray())
            .AddTyped("extras", NpgsqlDbType.Array | NpgsqlDbType.Uuid, lines.Select(l => l.ExtraId).ToArray());
        await save.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Such as MFM-2728-0001: 16 characters at most, which is what GST allows.</summary>
    internal static string NumberText(string prefix, DateOnly day, int number) =>
        $"{prefix}-{PosBillNumber.YearOf(day)}-{number.ToString("0000", CultureInfo.InvariantCulture)}";

    private static async Task<List<PlatformBill>> ReadAsync(NpgsqlCommand load, CancellationToken cancellationToken)
    {
        var bills = new List<PlatformBill>();
        await using var reader = await load.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            bills.Add(new(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetFieldValue<DateOnly>(3), reader.GetFieldValue<DateOnly>(4),
                reader.GetFieldValue<DateOnly>(5), reader.GetDecimal(6), reader.GetDecimal(7), reader.GetBoolean(8), reader.GetBoolean(9)));
        }

        return bills;
    }
}
