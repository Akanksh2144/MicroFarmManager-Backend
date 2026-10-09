using System.Globalization;
using System.Net;
using System.Text;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Infrastructure.Operations;
using MicroFarmManager.Infrastructure.Push;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Copies buyer alerts from <c>buyer_push_outbox</c> to the WhatsApp numbers of members who
/// asked for them, skipping kinds they turned off. Each row is stamped before sending, so an
/// alert goes out at most once; alerts older than an hour are not sent at all. Does nothing
/// while the Tatsoi WhatsApp number is not set up.
/// </summary>
public sealed class BuyerWhatsAppWorker(
    ILogger<BuyerWhatsAppWorker> logger,
    NpgsqlDataSource dataSource,
    ITatsoiWhatsApp whatsApp,
    WorkerHeartbeats heartbeats) : BackgroundService
{
    private const string Name = "BuyerWhatsApp";
    private const int BatchSize = 20;
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!whatsApp.Configured)
        {
            return;
        }

        heartbeats.Expect(Name, TimeSpan.FromMinutes(5));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await DrainAsync(dataSource, whatsApp, logger, stoppingToken, heartbeats);
                heartbeats.Succeeded(Name);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWorkerFailure(heartbeats, Name, ex, "Buyer WhatsApp alerts could not be sent.");
            }

            try
            {
                await Task.Delay(Interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private sealed record Alert(Guid BusinessId, Guid? LocationId, string Audience, string Title, string Body, Guid? UserId, string Kind);

    /// <summary>Sends every alert waiting now; returns how many messages went out.</summary>
    public static async Task<int> DrainAsync(
        NpgsqlDataSource dataSource, ITatsoiWhatsApp whatsApp, ILogger logger, CancellationToken cancellationToken, WorkerHeartbeats? heartbeats = null)
    {
        if (!whatsApp.Configured)
        {
            return 0;
        }

        heartbeats ??= new WorkerHeartbeats(TimeProvider.System);

        var sent = 0;
        while (true)
        {
            var alerts = new List<Alert>();
            await using (var claim = dataSource.CreateCommand("""
                update public.buyer_push_outbox o set whatsapp_sent_at = now()
                where o.id in (
                    select id from public.buyer_push_outbox
                    where whatsapp_sent_at is null and created_at > now() - interval '1 hour'
                    order by created_at
                    limit @limit
                    for update skip locked)
                returning o.buyer_business_id, o.buyer_location_id, o.audience, o.title, o.body, o.user_id, o.kind
                """))
            {
                claim.Parameters.AddWithValue("limit", BatchSize);
                await using var reader = await claim.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    alerts.Add(new Alert(
                        reader.GetGuid(0),
                        reader.IsDBNull(1) ? null : reader.GetGuid(1),
                        reader.GetString(2),
                        reader.GetString(3),
                        reader.GetString(4),
                        reader.IsDBNull(5) ? null : reader.GetGuid(5),
                        reader.GetString(6)));
                }
            }

            foreach (var alert in alerts)
            {
                foreach (var phone in await PhonesAsync(dataSource, alert, cancellationToken))
                {
                    try
                    {
                        await whatsApp.SendAlertAsync(phone, alert.Title, alert.Body, cancellationToken);
                        heartbeats.Succeeded("BuyerWhatsAppSend");
                        sent++;
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        logger.LogWorkerFailure(heartbeats, "BuyerWhatsAppSend", ex, "A buyer WhatsApp alert could not be sent.");
                    }
                }
            }

            if (alerts.Count < BatchSize)
            {
                return sent;
            }
        }
    }

    private static async Task<List<string>> PhonesAsync(NpgsqlDataSource dataSource, Alert alert, CancellationToken cancellationToken)
    {
        if (!BuyerNoticeKinds.AudienceRoles.TryGetValue(alert.Audience, out var roles))
        {
            return [];
        }

        await using var cmd = dataSource.CreateCommand("""
            select distinct p.whatsapp_phone
            from public.buyer_notification_prefs p
            join public.buyer_business_members m on m.user_id = p.user_id and m.status = 'active'
            where p.whatsapp and p.whatsapp_phone is not null
              and m.business_id = @business
              and m.role = any(@roles)
              and (@location::uuid is null or cardinality(m.location_ids) = 0 or @location::uuid = any(m.location_ids))
              and (@user::uuid is null or m.user_id = @user::uuid)
              and (@kind::text is null or not (@kind::text = any(p.push_off)))
            """);
        cmd.Parameters.AddWithValue("business", alert.BusinessId);
        cmd.Parameters.AddWithValue("roles", roles);
        cmd.Parameters.AddTyped("location", NpgsqlDbType.Uuid, alert.LocationId);
        cmd.Parameters.AddTyped("user", NpgsqlDbType.Uuid, alert.UserId);
        cmd.Parameters.AddTyped("kind", NpgsqlDbType.Text, BuyerNoticeKinds.For(alert.Kind));
        var phones = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            phones.Add(reader.GetString(0));
        }

        return phones;
    }
}

/// <summary>
/// Emails each Tatsoi user who asked for it a statement of last month at each of their farms:
/// what was invoiced, what is still owed and what is overdue. Sent during the first week of the
/// month (India time), once per user per month. Does nothing while email is not set up.
/// </summary>
public sealed class BuyerStatementWorker(
    ILogger<BuyerStatementWorker> logger,
    NpgsqlDataSource dataSource,
    IEmailSender email,
    WorkerHeartbeats heartbeats) : BackgroundService
{
    private const string Name = "BuyerStatements";
    private const int MaxPerPass = 200;
    private const int SendDays = 7;
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    private static readonly TimeSpan IndiaOffset = TimeSpan.FromMinutes(330);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!email.Configured)
        {
            return;
        }

        heartbeats.Expect(Name, Interval * 3);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(IndiaOffset).DateTime);
                var sent = await SendDueAsync(dataSource, email, logger, today, stoppingToken, heartbeats);
                if (sent > 0)
                {
                    logger.LogInformation("Buyer statements: emailed {Count}.", sent);
                }

                heartbeats.Succeeded(Name);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                heartbeats.Failed(Name);
                logger.LogError(ex, "Buyer statement pass failed.");
            }

            try
            {
                await Task.Delay(Interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public sealed record StatementLine(string BusinessName, string FarmName, string Currency, int Invoices, decimal Invoiced, decimal Owed, decimal Overdue);

    /// <summary>Emails last month's statement to everyone due one on <paramref name="today"/>; returns how many were sent.</summary>
    public static async Task<int> SendDueAsync(
        NpgsqlDataSource dataSource, IEmailSender email, ILogger logger, DateOnly today, CancellationToken cancellationToken,
        WorkerHeartbeats? heartbeats = null)
    {
        if (!email.Configured || today.Day > SendDays)
        {
            return 0;
        }

        heartbeats ??= new WorkerHeartbeats(TimeProvider.System);

        var period = new DateOnly(today.Year, today.Month, 1).AddMonths(-1);
        var due = new List<(Guid UserId, string Email)>();
        await using (var cmd = dataSource.CreateCommand($"""
            select p.user_id, u.email
            from public.buyer_notification_prefs p
            join auth.users u on u.id = p.user_id
            where p.email_statements and u.email is not null
              and not exists (select 1 from public.buyer_statement_sends s where s.user_id = p.user_id and s.period = @period)
            limit {MaxPerPass}
            """))
        {
            cmd.Parameters.AddWithValue("period", period);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                due.Add((reader.GetGuid(0), reader.GetString(1)));
            }
        }

        var sent = 0;
        foreach (var (userId, address) in due)
        {
            await using (var claim = dataSource.CreateCommand("""
                insert into public.buyer_statement_sends (user_id, period) values (@user_id, @period)
                on conflict do nothing
                """))
            {
                claim.Parameters.AddWithValue("user_id", userId);
                claim.Parameters.AddWithValue("period", period);
                if (await claim.ExecuteNonQueryAsync(cancellationToken) == 0)
                {
                    continue;
                }
            }

            // The claim is kept only once the email is out (or there was nothing to send).
            var done = false;
            try
            {
                var lines = await LinesAsync(dataSource, userId, period, today, cancellationToken);
                if (lines.Count == 0)
                {
                    done = true;
                    continue;
                }

                var month = period.ToString("MMMM yyyy", CultureInfo.InvariantCulture);
                await email.SendAsync(address, $"Your Tatsoi statement for {month}", Html(month, lines), Text(month, lines), cancellationToken);
                done = true;
                heartbeats.Succeeded("BuyerStatementEmail");
                sent++;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWorkerFailure(heartbeats, "BuyerStatementEmail", ex, "A buyer statement could not be emailed.");
            }
            finally
            {
                if (!done)
                {
                    await using var release = dataSource.CreateCommand("delete from public.buyer_statement_sends where user_id = @user_id and period = @period");
                    release.Parameters.AddWithValue("user_id", userId);
                    release.Parameters.AddWithValue("period", period);
                    await release.ExecuteNonQueryAsync(CancellationToken.None);
                }
            }
        }

        return sent;
    }

    /// <summary>One line per business and farm the user can see money for, leaving out farms with nothing to report.</summary>
    public static async Task<List<StatementLine>> LinesAsync(
        NpgsqlDataSource dataSource, Guid userId, DateOnly period, DateOnly today, CancellationToken cancellationToken)
    {
        var lines = new List<StatementLine>();
        await using var cmd = dataSource.CreateCommand("""
            select b.name, o.name, i.currency,
                   count(*) filter (where i.invoice_date >= @from and i.invoice_date < @to),
                   coalesce(sum(i.total_amount) filter (where i.invoice_date >= @from and i.invoice_date < @to), 0),
                   coalesce(sum(i.balance_due) filter (where i.status::text not in ('paid', 'written_off')), 0),
                   coalesce(sum(i.balance_due) filter (where i.status::text not in ('paid', 'written_off') and i.due_date < @today), 0)
            from public.buyer_business_members m
            join public.buyer_businesses b on b.id = m.business_id
            join public.buyer_orders bo on bo.buyer_business_id = m.business_id
            join public.invoices i on i.sales_order_id = bo.sales_order_id and i.organization_id = bo.organization_id
            join public.organizations o on o.id = i.organization_id
            where m.user_id = @user_id and m.status = 'active'
              and m.role in ('admin', 'accounts', 'outlet_manager')
              and (m.role <> 'outlet_manager' or cardinality(m.location_ids) = 0 or bo.buyer_location_id = any(m.location_ids))
              and i.status::text not in ('void', 'draft')
            group by b.name, o.name, i.currency
            order by b.name, o.name
            """);
        cmd.Parameters.AddWithValue("user_id", userId);
        cmd.Parameters.AddWithValue("from", period);
        cmd.Parameters.AddWithValue("to", period.AddMonths(1));
        cmd.Parameters.AddWithValue("today", today);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var line = new StatementLine(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2).Trim(),
                (int)reader.GetInt64(3),
                reader.GetDecimal(4),
                reader.GetDecimal(5),
                reader.GetDecimal(6));
            if (line.Invoices > 0 || line.Owed > 0)
            {
                lines.Add(line);
            }
        }

        return lines;
    }

    private static string Money(string currency, decimal amount) =>
        $"{(currency == "INR" ? "₹" : currency + " ")}{amount.ToString("#,##0.##", CultureInfo.InvariantCulture)}";

    private static string Html(string month, List<StatementLine> lines)
    {
        var html = new StringBuilder();
        html.Append("<div style=\"font-family:system-ui,sans-serif;color:#1f2a1f;max-width:560px\">");
        html.Append(CultureInfo.InvariantCulture, $"<h2 style=\"margin:0 0 4px\">Your statement for {WebUtility.HtmlEncode(month)}</h2>");
        html.Append("<p style=\"margin:0 0 16px;color:#5b665b\">What your farms invoiced last month and what is still owed today.</p>");
        foreach (var business in lines.GroupBy(l => l.BusinessName))
        {
            html.Append(CultureInfo.InvariantCulture, $"<h3 style=\"margin:16px 0 8px\">{WebUtility.HtmlEncode(business.Key)}</h3>");
            html.Append("<table style=\"width:100%;border-collapse:collapse;font-size:14px\">");
            html.Append("<tr style=\"text-align:left;color:#5b665b\"><th style=\"padding:6px 0\">Farm</th><th>Invoiced</th><th>Owed</th><th>Overdue</th></tr>");
            foreach (var l in business)
            {
                html.Append(CultureInfo.InvariantCulture, $"""
                    <tr style="border-top:1px solid #e3e8e0"><td style="padding:6px 0">{WebUtility.HtmlEncode(l.FarmName)}</td><td>{Money(l.Currency, l.Invoiced)} ({l.Invoices})</td><td>{Money(l.Currency, l.Owed)}</td><td>{(l.Overdue > 0 ? Money(l.Currency, l.Overdue) : "—")}</td></tr>
                    """);
            }

            html.Append("</table>");
        }

        html.Append("<p style=\"margin:16px 0 0;color:#5b665b\">Open Tatsoi to see each invoice and pay. You can stop these emails in Tatsoi under Account → Notifications.</p></div>");
        return html.ToString();
    }

    private static string Text(string month, List<StatementLine> lines)
    {
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"Your Tatsoi statement for {month}");
        foreach (var business in lines.GroupBy(l => l.BusinessName))
        {
            text.AppendLine().AppendLine(business.Key);
            foreach (var l in business)
            {
                text.AppendLine(CultureInfo.InvariantCulture,
                    $"- {l.FarmName}: invoiced {Money(l.Currency, l.Invoiced)} ({l.Invoices}), owed {Money(l.Currency, l.Owed)}{(l.Overdue > 0 ? $", overdue {Money(l.Currency, l.Overdue)}" : "")}");
            }
        }

        text.AppendLine().AppendLine("Open Tatsoi to see each invoice and pay. You can stop these emails in Tatsoi under Account → Notifications.");
        return text.ToString();
    }
}
