using System.Globalization;
using System.Net;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Infrastructure.Persistence;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Orders;

internal static class BillNoticeKinds
{
    public const string DueSoon = "due_soon";
    public const string Late = "late";

    /// <summary>It names the day from which our team may pause the brand's online orders.</summary>
    public const string MayPause = "may_pause";
    public const string Paused = "paused";
    public const string Started = "started";

    public const string Reminders = $"'{DueSoon}', '{Late}', '{MayPause}'";
}

/// <param name="Month">The month of the bill it's about.</param>
/// <param name="EmailedAt">Null when no email reached anybody.</param>
internal sealed record BillNotice(string Kind, DateOnly Month, DateOnly? PauseFrom, DateTimeOffset MadeAt, DateTimeOffset? EmailedAt);

/// <summary>What the email to an owner says. It never has our bank details, so nobody gets used to paying what an email says.</summary>
internal sealed record OwnerLetter(string Subject, IReadOnlyList<string> Lines, string LinkText, string Link, string From)
{
    public string Html =>
        $"""
         {string.Join("\n", Lines.Select(line => $"<p>{WebUtility.HtmlEncode(line)}</p>"))}
         <p><a href="{WebUtility.HtmlEncode(Link)}">{WebUtility.HtmlEncode(LinkText)}</a></p>
         <p>{WebUtility.HtmlEncode(From)}</p>
         """;

    public string Text => $"{string.Join("\n\n", Lines)}\n\n{LinkText}: {Link}\n\n{From}";

    /// <summary>Who owns a brand and has an email address we know is theirs, as <c>owners.emails</c>.</summary>
    public static string OwnersSql(string organization) => $"""
        cross join lateral (
            select array_agg(distinct lower(btrim(u.email))) as emails
            from public.organization_memberships m
            join public.membership_roles mr on mr.membership_id = m.id
            join public.roles r on r.id = mr.role_id and r.code = 'owner'
            join auth.users u on u.id = m.user_id
            where m.organization_id = {organization} and m.status = 'active' and nullif(btrim(u.email), '') is not null and u.email_confirmed_at is not null
        ) owners
        """;

    /// <returns>Whether it went out to at least one of them.</returns>
    public async Task<bool> SendAsync(IEmailSender email, IEnumerable<string> owners, Action<Exception> failed, CancellationToken cancellationToken)
    {
        var reached = false;
        foreach (var owner in owners)
        {
            try
            {
                await email.SendAsync(owner, Subject, Html, Text, cancellationToken);
                reached = true;
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                failed(exception);
            }
        }

        return reached;
    }
}

/// <summary>
/// What an owner is told about a bill that isn't paid. Two days before it's due, the day after, and a week after. The last one
/// names the day from which our team may pause the brand's online orders. Nothing is said while a payment is being checked.
/// </summary>
internal static class BillNotices
{
    private const int DaysBefore = 2;
    private const int DaysUntilWarned = 7;
    private const int DaysUntilPause = 15;

    /// <summary>However late the warning itself was, this many days come after it.</summary>
    private const int DaysOfWarning = 8;

    /// <summary>An email that couldn't go out for this long would only confuse.</summary>
    private const int DaysToEmail = 3;

    /// <summary>
    /// Makes the reminders that are due today. Each is made once. When a day was missed, because this server was asleep or a
    /// payment was being checked, only the one for today is made.
    /// </summary>
    /// <param name="organizationId">One brand, or every one.</param>
    public static async Task MakeDueAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid? organizationId, CancellationToken cancellationToken)
    {
        await using var make = new NpgsqlCommand($"""
            insert into public.platform_bill_notices (bill_id, organization_id, kind, pause_from)
            select b.id, b.organization_id, due.kind,
                   case when due.kind = '{BillNoticeKinds.MayPause}' then greatest(b.due_on + {DaysUntilPause}, today.day + {DaysOfWarning}) end
            from public.platform_bills b
            {PlatformBills.PaidSql}
            cross join lateral (select private.brand_today(b.organization_id) as day) today
            cross join lateral (
                select case when today.day >= b.due_on + {DaysUntilWarned} then '{BillNoticeKinds.MayPause}'
                            when today.day > b.due_on then '{BillNoticeKinds.Late}'
                            when today.day >= b.due_on - {DaysBefore} then '{BillNoticeKinds.DueSoon}' end as kind) due
            where (@org_id is null or b.organization_id = @org_id)
              and b.total > coalesce(paid.covered, 0) and not coalesce(paid.is_checking, false) and due.kind is not null
              and not exists (select 1 from public.platform_bill_notices n where n.bill_id = b.id and n.kind = due.kind)
            on conflict (bill_id, kind) where kind in ({BillNoticeKinds.Reminders}) do nothing
            """, connection, transaction);
        make.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
        await make.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>What was told about the bills of a brand that aren't paid, newest first.</summary>
    public static async Task<List<BillNotice>> OfAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var load = EndpointHelpers.Sql(connection, transaction, $"""
            select n.kind, b.month, n.pause_from, n.made_at, n.emailed_at
            from public.platform_bill_notices n
            join public.platform_bills b on b.id = n.bill_id
            {PlatformBills.PaidSql}
            where n.organization_id = @org_id and b.total > coalesce(paid.covered, 0)
            order by n.made_at desc, n.id
            """);
        load.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
        var notices = new List<BillNotice>();
        await using var reader = await load.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            notices.Add(new(
                reader.GetString(0), reader.GetFieldValue<DateOnly>(1), reader.IsDBNull(2) ? null : reader.GetFieldValue<DateOnly>(2),
                reader.GetFieldValue<DateTimeOffset>(3), reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4)));
        }

        return notices;
    }

    /// <summary>
    /// Emails the owners whatever they haven't been emailed yet, once. One that can't be sent is tried again the next time. One
    /// that isn't true any more, such as a reminder for a bill that's paid by now, is never sent.
    /// </summary>
    /// <param name="organizationId">One brand, or every one.</param>
    /// <returns>How many went out.</returns>
    public static async Task<int> EmailDueAsync(
        NpgsqlDataSource dataSource, IEmailSender email, string? webUrl, Guid? organizationId, Action<Guid, Exception> failed, CancellationToken cancellationToken)
    {
        if (!email.Configured || webUrl is null)
        {
            return 0;
        }

        var due = new List<(Guid Id, string[] To, OwnerLetter Letter)>();
        await using (var find = dataSource.CreateCommand($"""
            select n.id, owners.emails, n.kind, b.seller ->> 'name', o.name, b.month, b.total - coalesce(paid.covered, 0), b.total, b.due_on, n.pause_from, b.id
            from public.platform_bill_notices n
            join public.platform_bills b on b.id = n.bill_id
            join public.organizations o on o.id = n.organization_id
            {PlatformBills.PaidSql}
            {OwnerLetter.OwnersSql("n.organization_id")}
            where n.emailed_at is null and n.made_at > now() - interval '{DaysToEmail} days' and owners.emails is not null
              and (@org_id is null or n.organization_id = @org_id)
              and case n.kind
                    when '{BillNoticeKinds.Paused}' then {BrandPauses.IsPausedSql("n.organization_id")}
                    when '{BillNoticeKinds.Started}' then not {BrandPauses.IsPausedSql("n.organization_id")}
                    else b.total > coalesce(paid.covered, 0) and not coalesce(paid.is_checking, false) end
              and not exists (
                  select 1 from public.platform_bill_notices later
                  where later.bill_id = n.bill_id and later.made_at > n.made_at
                    and (later.kind in ({BillNoticeKinds.Reminders})) = (n.kind in ({BillNoticeKinds.Reminders})))
            order by n.made_at
            """))
        {
            find.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
            await using var reader = await find.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                due.Add((reader.GetGuid(0), reader.GetFieldValue<string[]>(1), Letter(
                    reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetFieldValue<DateOnly>(5), reader.GetDecimal(6), reader.GetDecimal(7),
                    reader.GetFieldValue<DateOnly>(8), reader.IsDBNull(9) ? null : reader.GetFieldValue<DateOnly>(9), webUrl, reader.GetGuid(10))));
            }
        }

        var sent = 0;
        foreach (var (id, to, letter) in due)
        {
            // Two servers can look at once, so each one is taken first.
            if (!await MarkAsync(dataSource, id, isSent: true, cancellationToken))
            {
                continue;
            }

            if (await letter.SendAsync(email, to, exception => failed(id, exception), cancellationToken))
            {
                sent++;
            }
            else
            {
                await MarkAsync(dataSource, id, isSent: false, cancellationToken);
            }
        }

        return sent;
    }

    /// <param name="from">Us.</param>
    /// <param name="left">What's still to pay of <paramref name="total"/>.</param>
    internal static OwnerLetter Letter(
        string kind, string from, string brand, DateOnly month, decimal left, decimal total, DateOnly dueOn, DateOnly? pauseFrom, string webUrl, Guid billId)
    {
        static string Day(DateOnly day) => day.ToString("d MMMM yyyy", CultureInfo.InvariantCulture);
        var bill = $"bill for {PlatformBills.MonthText(month)}";
        var owed = left < total
            ? $"{EndpointHelpers.PriceText(left, "INR")} is still to pay on your {bill}."
            : $"Your {bill} is {EndpointHelpers.PriceText(left, "INR")}.";
        var (due, was) = (Day(dueOn), $"{owed} It was due on {Day(dueOn)}.");
        const string works = "Your panel, your shop counter and the orders you already have keep working.";
        var (subject, lines) = kind switch
        {
            BillNoticeKinds.DueSoon => ($"Your {bill} is due on {due}", (string[])[$"{owed} Please pay it by {due}."]),
            BillNoticeKinds.Late => ($"Your {bill} is late", [was]),
            BillNoticeKinds.MayPause => (
                $"Please pay by {Day(pauseFrom!.Value.AddDays(-1))} to keep your online orders on",
                [was, $"If it isn't paid, we may pause your online orders from {Day(pauseFrom.Value)}. {works}"]),
            BillNoticeKinds.Paused => ("Your online orders are paused", [was, $"Customers can't place new online orders until it's paid. {works}"]),
            _ => ("Your online orders are on again", [$"Customers can place online orders with {brand} again."]),
        };
        return kind == BillNoticeKinds.Started
            ? new(subject, lines, "See your orders", $"{webUrl}/orders", from)
            : new(subject, lines, "See the bill and pay", PlatformBills.LinkTo(webUrl, billId), from);
    }

    private static async Task<bool> MarkAsync(NpgsqlDataSource dataSource, Guid noticeId, bool isSent, CancellationToken cancellationToken)
    {
        await using var mark = dataSource.CreateCommand(isSent
            ? "update public.platform_bill_notices set emailed_at = now() where id = @id and emailed_at is null"
            : "update public.platform_bill_notices set emailed_at = null where id = @id");
        mark.Parameters.AddTyped("id", NpgsqlDbType.Uuid, noticeId);
        return await mark.ExecuteNonQueryAsync(cancellationToken) == 1;
    }
}
