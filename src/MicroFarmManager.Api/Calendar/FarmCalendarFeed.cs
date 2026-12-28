using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Mcp;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Planning;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Calendar;

/// <summary>
/// Builds one member's calendar: harvests and sowing for people who see production,
/// the tasks assigned to them, their delivery stops if they drive, and a daily
/// deliveries summary for people who manage orders. Each section is skipped when
/// their role can't see it.
/// </summary>
public sealed class FarmCalendarFeed(McpFarm farm, IProductionPlanningService planning, ILogger<FarmCalendarFeed> logger)
{
    public const int PastDays = 14;
    public const int AheadDays = 60;
    public const int SuggestionDays = 30;
    private const int MaxRows = 2000;

    public static readonly string[] SuggestionAccess = ["production:batch_create"];
    public static readonly string[] DeliveryStopAccess = ["deliveries:view", "deliveries:complete"];
    public static readonly string[] DeliverySummaryAccess = ["orders:create", "orders:edit", "orders:fulfill", "analytics:financial_view", "analytics:view"];

    private const string ActiveBatches = "('planned', 'soaking', 'germinating', 'growing', 'harvesting')";
    private const string LiveOrders = "('confirmed', 'in_preparation', 'packed', 'out_for_delivery', 'delivered')";

    public sealed record Sections(bool Harvests, bool Sowing, bool SuggestedSowing, bool Tasks, bool MyDeliveries, bool Deliveries)
    {
        public IReadOnlyList<string> Names =>
            new (bool On, string Name)[]
            {
                (Harvests, "harvests"), (Sowing, "sowing"), (SuggestedSowing, "suggestedSowing"),
                (Tasks, "tasks"), (MyDeliveries, "myDeliveries"), (Deliveries, "deliveries"),
            }.Where(s => s.On).Select(s => s.Name).ToList();
    }

    public async Task<Sections> SectionsAsync(CancellationToken cancellationToken)
    {
        var farming = await farm.HasModuleAsync(Modules.Farm, cancellationToken);
        var batches = farming && await farm.CanAsync(ReadAccess.Batches, cancellationToken);
        return new Sections(
            batches,
            batches,
            farming && await farm.CanAsync(SuggestionAccess, cancellationToken),
            await farm.CanAsync(ReadAccess.Tasks, cancellationToken),
            await farm.CanAsync(DeliveryStopAccess, cancellationToken),
            await farm.CanAsync(DeliverySummaryAccess, cancellationToken) && await farm.CanAsync(ReadAccess.Orders, cancellationToken));
    }

    public async Task<string> BuildAsync(Guid userId, CancellationToken cancellationToken)
    {
        var sections = await SectionsAsync(cancellationToken);
        var today = await farm.TodayAsync(cancellationToken);
        var from = today.AddDays(-PastDays);
        var to = today.AddDays(AheadDays);

        var events = new List<CalendarEvent>();
        if (sections.Harvests)
        {
            events.AddRange(await HarvestsAsync(from, to, cancellationToken));
        }

        if (sections.Sowing)
        {
            events.AddRange(await PlannedSowingAsync(from, to, cancellationToken));
        }

        if (sections.SuggestedSowing)
        {
            events.AddRange(await SuggestedSowingAsync(cancellationToken));
        }

        if (sections.Tasks)
        {
            events.AddRange(await TasksAsync(userId, from, to, cancellationToken));
        }

        if (sections.MyDeliveries)
        {
            events.AddRange(await DeliveryStopsAsync(userId, from, to, cancellationToken));
        }

        if (sections.Deliveries)
        {
            events.AddRange(await DeliverySummaryAsync(from, to, cancellationToken));
        }

        var farmName = (await farm.QueryAsync(
            "select name from public.organizations where id = @org",
            _ => { },
            r => r.GetString(0),
            cancellationToken)).FirstOrDefault() ?? "Farm";

        return IcsCalendar.Write(
            $"{farmName} (MicroFarm Manager)",
            "Harvests, sowing, tasks and deliveries from MicroFarm Manager.",
            events,
            DateTimeOffset.UtcNow);
    }

    private sealed record BatchRow(Guid FacilityId, string Facility, DateOnly Day, string Batch, string Crop, int Trays, decimal? Grams, string Status);

    private async Task<IEnumerable<CalendarEvent>> HarvestsAsync(DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        var rows = await BatchesAsync("b.planned_harvest_at", $"b.status in {ActiveBatches}", from, to, cancellationToken);
        return rows.GroupBy(r => (r.FacilityId, r.Day)).Select(g =>
        {
            var batches = g.ToList();
            var trays = batches.Sum(b => b.Trays);
            var summary = batches.Count <= 2
                ? "Harvest: " + string.Join(", ", batches.Select(b => $"{b.Crop} ({Trays(b.Trays)})"))
                : $"Harvest: {batches.Count} batches ({Trays(trays)})";
            var lines = batches.Select(b =>
                $"{b.Batch} {b.Crop}, {Trays(b.Trays)}{(b.Grams is { } grams ? $", about {Grams(grams)} expected" : "")} ({b.Status})");
            return new CalendarEvent(
                $"harvest-{g.Key.FacilityId:N}-{g.Key.Day:yyyyMMdd}",
                summary,
                string.Join("\n", lines),
                Day: g.Key.Day,
                Location: batches[0].Facility,
                Category: "Harvest");
        });
    }

    private async Task<IEnumerable<CalendarEvent>> PlannedSowingAsync(DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        var rows = await BatchesAsync("b.planned_sow_at", "b.status = 'planned'", from, to, cancellationToken);
        return rows.GroupBy(r => (r.FacilityId, r.Day)).Select(g =>
        {
            var batches = g.ToList();
            var summary = batches.Count <= 2
                ? "Sow: " + string.Join(", ", batches.Select(b => $"{b.Crop} ({Trays(b.Trays)})"))
                : $"Sow: {batches.Count} batches ({Trays(batches.Sum(b => b.Trays))})";
            return new CalendarEvent(
                $"sow-{g.Key.FacilityId:N}-{g.Key.Day:yyyyMMdd}",
                summary,
                string.Join("\n", batches.Select(b => $"{b.Batch} {b.Crop}, {Trays(b.Trays)}")),
                Day: g.Key.Day,
                Location: batches[0].Facility,
                Category: "Sowing");
        });
    }

    private Task<List<BatchRow>> BatchesAsync(string dateColumn, string condition, DateOnly from, DateOnly to, CancellationToken cancellationToken) =>
        farm.QueryAsync(
            $"""
            select f.id, f.name, ({dateColumn} at time zone f.timezone)::date, b.batch_number,
                   c.name, coalesce(b.tray_count_started, b.tray_count_planned),
                   b.expected_yield_total_grams, b.status::text
            from public.batches b
            join public.crops c on c.id = b.crop_id
            join public.facilities f on f.id = b.facility_id
            where b.organization_id = @org
              and {McpFarm.InScope("b.facility_id")}
              and {condition}
              and ({dateColumn} at time zone f.timezone)::date between @from and @to
            order by 3, f.name, c.name, b.batch_number
            limit {MaxRows}
            """,
            p =>
            {
                p.AddWithValue("from", NpgsqlDbType.Date, from);
                p.AddWithValue("to", NpgsqlDbType.Date, to);
            },
            r => new BatchRow(r.GetGuid(0), r.GetString(1), r.GetFieldValue<DateOnly>(2), r.GetString(3), r.GetString(4), r.Int(5) ?? 0, r.Dec(6), r.GetString(7)),
            cancellationToken);

    private async Task<IEnumerable<CalendarEvent>> SuggestedSowingAsync(CancellationToken cancellationToken)
    {
        ProductionTools.SowingPlan plan;
        try
        {
            plan = await new ProductionTools(farm, planning).GetSowingPlan(SuggestionDays, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Calendar feed skipped suggested sowing for farm {FarmId}", farm.OrganizationId);
            return [];
        }

        return plan.Groups
            .Where(g => g.Trays > 0)
            .Select(g =>
            {
                var crop = g.Crop ?? "Unknown variety";
                var why = new List<string>
                {
                    "Suggested by the sowing plan to cover confirmed orders. Create the batch in Planning to schedule it.",
                    $"Harvest {g.HarvestDate:ddd d MMM}; short by {Grams(g.ShortfallGrams)} without it.",
                };
                if (g.SoakStartsAt is { } soak)
                {
                    why.Add($"Start soaking {soak.ToString("ddd d MMM HH:mm", CultureInfo.InvariantCulture)}.");
                }

                why.AddRange(g.Why);
                return new CalendarEvent(
                    $"suggest-{g.SowDate:yyyyMMdd}-{ShortHash($"{crop}|{g.Form}")}",
                    $"Suggested sowing: {crop} ({Trays(g.Trays)})",
                    string.Join("\n", why),
                    Day: g.SowDate,
                    Category: "Sowing",
                    Tentative: true);
            });
    }

    private async Task<IEnumerable<CalendarEvent>> TasksAsync(Guid userId, DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        var farming = await farm.HasModuleAsync(Modules.Farm, cancellationToken);
        var rows = await farm.QueryAsync(
            $"""
            select t.id, t.task_number, t.title, t.description, t.priority::text, t.status::text, t.due_date,
                   t.scheduled_start_at, t.scheduled_end_at, f.name, b.batch_number
            from public.tasks t
            left join public.facilities f on f.id = t.facility_id
            left join public.batches b on b.id = t.batch_id
            where t.organization_id = @org
              and t.assigned_to_user_id = @me
              and (@farming or t.batch_id is null)
              and (t.facility_id is null or {McpFarm.InScope("t.facility_id")})
              and t.status <> 'cancelled'
              and coalesce((t.scheduled_start_at at time zone coalesce(f.timezone, 'UTC'))::date, t.due_date) between @from and @to
            order by coalesce((t.scheduled_start_at at time zone coalesce(f.timezone, 'UTC'))::date, t.due_date), t.created_at
            limit {MaxRows}
            """,
            p =>
            {
                p.AddWithValue("me", NpgsqlDbType.Uuid, userId);
                p.AddWithValue("farming", NpgsqlDbType.Boolean, farming);
                p.AddWithValue("from", NpgsqlDbType.Date, from);
                p.AddWithValue("to", NpgsqlDbType.Date, to);
            },
            r => new
            {
                Id = r.GetGuid(0),
                Number = r.GetString(1),
                Title = r.GetString(2),
                Description = r.Str(3),
                Priority = r.GetString(4),
                Status = r.GetString(5),
                Due = r.Day(6),
                Start = r.Time(7),
                End = r.Time(8),
                Facility = r.Str(9),
                Batch = r.Str(10),
            },
            cancellationToken);

        return rows.Select(t =>
        {
            var prefix = t.Status == "completed" ? "Done: "
                : t.Priority is "urgent" or "critical" ? "Urgent: "
                : "";
            var details = new List<string> { $"{t.Number} · {Label(t.Status)} · {Label(t.Priority)} priority" };
            if (t.Batch is not null)
            {
                details.Add("Batch " + t.Batch);
            }

            if (!string.IsNullOrWhiteSpace(t.Description))
            {
                details.Add(t.Description!);
            }

            return t.Start is { } start
                ? new CalendarEvent($"task-{t.Id:N}", prefix + t.Title, string.Join("\n", details), Start: start, End: t.End, Location: t.Facility, Category: "Task")
                : new CalendarEvent($"task-{t.Id:N}", prefix + t.Title, string.Join("\n", details), Day: t.Due, Location: t.Facility, Category: "Task");
        });
    }

    private async Task<IEnumerable<CalendarEvent>> DeliveryStopsAsync(Guid userId, DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        var rows = await farm.QueryAsync(
            $"""
            select o.id, o.order_number, o.target_delivery_date, o.delivery_stop_sequence, o.status::text,
                   coalesce(nullif(btrim(o.delivery_recipient_name), ''), c.name),
                   concat_ws(', ', nullif(btrim(o.delivery_address_line1), ''), nullif(btrim(o.delivery_address_line2), ''),
                             nullif(btrim(o.delivery_city), ''), nullif(btrim(o.delivery_postal_code), '')),
                   o.delivery_phone, o.delivery_instructions
            from public.sales_orders o
            left join public.customers c on c.id = o.customer_id and c.organization_id = o.organization_id
            where o.organization_id = @org
              and {McpFarm.InScope("o.facility_id")}
              and o.assigned_driver_user_id = @me
              and o.status in {LiveOrders}
              and (o.internal_notes is null or o.internal_notes not like 'spreadsheet:%')
              and o.target_delivery_date between @from and @to
              {DeliveryStopFilters.NotAwaitingPrepaid}
            order by o.target_delivery_date, o.delivery_stop_sequence nulls last, o.created_at, o.id
            limit {MaxRows}
            """,
            p =>
            {
                p.AddWithValue("me", NpgsqlDbType.Uuid, userId);
                p.AddWithValue("from", NpgsqlDbType.Date, from);
                p.AddWithValue("to", NpgsqlDbType.Date, to);
            },
            r => new
            {
                Id = r.GetGuid(0),
                Number = r.GetString(1).ToUpperInvariant(),
                Day = r.GetFieldValue<DateOnly>(2),
                Stop = r.Int(3),
                Status = r.GetString(4),
                Customer = r.Str(5) ?? "Customer",
                Address = r.Str(6),
                Phone = r.Str(7),
                Instructions = r.Str(8),
            },
            cancellationToken);

        return rows.Select(o =>
        {
            var details = new List<string> { $"Order {o.Number} · {Label(o.Status)}" };
            if (!string.IsNullOrWhiteSpace(o.Phone))
            {
                details.Add("Phone " + o.Phone);
            }

            if (!string.IsNullOrWhiteSpace(o.Instructions))
            {
                details.Add(o.Instructions!);
            }

            var prefix = o.Status == "delivered" ? "Delivered: " : o.Stop is { } stop ? $"Stop {stop}: " : "Deliver: ";
            return new CalendarEvent(
                $"stop-{o.Id:N}",
                prefix + o.Customer,
                string.Join("\n", details),
                Day: o.Day,
                Location: string.IsNullOrWhiteSpace(o.Address) ? null : o.Address,
                Category: "Delivery");
        });
    }

    private async Task<IEnumerable<CalendarEvent>> DeliverySummaryAsync(DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        var rows = await farm.QueryAsync(
            $"""
            select o.target_delivery_date, o.order_number, coalesce(nullif(btrim(o.delivery_recipient_name), ''), c.name), o.status::text,
                   o.delivery_city
            from public.sales_orders o
            left join public.customers c on c.id = o.customer_id and c.organization_id = o.organization_id
            where o.organization_id = @org
              and {McpFarm.InScope("o.facility_id")}
              and o.status in {LiveOrders}
              and (o.internal_notes is null or o.internal_notes not like 'spreadsheet:%')
              and o.target_delivery_date between @from and @to
              {DeliveryStopFilters.NotAwaitingPrepaid}
            order by o.target_delivery_date, o.delivery_route_code nulls last, o.delivery_stop_sequence nulls last, o.created_at, o.id
            limit {MaxRows}
            """,
            p =>
            {
                p.AddWithValue("from", NpgsqlDbType.Date, from);
                p.AddWithValue("to", NpgsqlDbType.Date, to);
            },
            r => new
            {
                Day = r.GetFieldValue<DateOnly>(0),
                Number = r.GetString(1).ToUpperInvariant(),
                Customer = r.Str(2) ?? "Customer",
                Status = r.GetString(3),
                City = r.Str(4),
            },
            cancellationToken);

        return rows.GroupBy(o => o.Day).Select(g =>
        {
            var orders = g.ToList();
            var open = orders.Count(o => o.Status != "delivered");
            var summary = open == 0
                ? $"Delivered: {Orders(orders.Count)}"
                : $"Deliveries: {Orders(orders.Count)}{(open < orders.Count ? $" ({open} to go)" : "")}";
            var lines = orders.Select(o =>
                $"{o.Number} {o.Customer}{(string.IsNullOrWhiteSpace(o.City) ? "" : $", {o.City}")} ({Label(o.Status)})");
            return new CalendarEvent(
                $"deliveries-{farm.OrganizationId:N}-{g.Key:yyyyMMdd}",
                summary,
                string.Join("\n", lines),
                Day: g.Key,
                Category: "Delivery");
        });
    }

    private static string Trays(int trays) => trays == 1 ? "1 tray" : $"{trays} trays";

    private static string Orders(int orders) => orders == 1 ? "1 order" : $"{orders} orders";

    private static string Grams(decimal grams) => grams >= 1000
        ? (grams / 1000m).ToString("0.#", CultureInfo.InvariantCulture) + " kg"
        : grams.ToString("0", CultureInfo.InvariantCulture) + " g";

    private static string Label(string value)
    {
        var text = value.Replace('_', ' ');
        return text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
    }

    private static string ShortHash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..12];
}
