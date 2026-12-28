using System.ComponentModel;
using MicroFarmManager.Api.Contracts;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Planning;
using MicroFarmManager.Domain.Common;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Mcp;

[McpServerToolType]
public sealed class ProductionTools(McpFarm farm, IProductionPlanningService planning)
{
    public static readonly string[] BatchStatuses = ["planned", "soaking", "germinating", "growing", "harvesting", "completed", "terminated"];
    public static readonly string[] TaskStatuses = ["pending", "assigned", "in_progress", "completed", "blocked", "cancelled"];
    private const string ActiveBatches = "('planned', 'soaking', 'germinating', 'growing', 'harvesting')";
    private const string OpenTasks = "('pending', 'assigned', 'in_progress', 'blocked')";

    public sealed record HarvestBatch(
        string Batch,
        string Crop,
        string Status,
        int Trays,
        decimal? ExpectedYieldGrams,
        DateOnly HarvestDate,
        string Facility);

    public sealed record HarvestDemand(
        string Product,
        int UnitsToFill,
        decimal? GramsPerUnit,
        decimal? GramsNeeded,
        int Orders,
        string DeliveryDates);

    public sealed record HarvestSchedule(DateOnly From, DateOnly To, IReadOnlyList<HarvestBatch> BatchesReady, IReadOnlyList<HarvestDemand> OrderDemand);

    public sealed record SowingGroup(
        string? Crop,
        string Form,
        DateOnly StartBy,
        bool Late,
        DateOnly? ReadyIfStartedToday,
        DateOnly SowDate,
        DateTime? SoakStartsAt,
        DateOnly LightStartDate,
        DateOnly HarvestDate,
        int Trays,
        decimal DemandGrams,
        decimal CoveredByExistingGrams,
        decimal ProjectedOutputGrams,
        decimal ShortfallGrams,
        IReadOnlyList<string> Why);

    public sealed record SowingPlan(
        DateOnly PlanningDate,
        DateOnly HorizonEnd,
        int TotalTrays,
        bool RequiresApproval,
        IReadOnlyList<SowingGroup> Groups,
        IReadOnlyList<string> Warnings);

    public sealed record FarmTask(
        string Number,
        string Title,
        string Category,
        string Priority,
        string Status,
        DateOnly? DueDate,
        bool Overdue,
        string? AssignedTo,
        string? Batch,
        string? Facility);

    public sealed record TaskList(DateOnly From, DateOnly To, int Count, bool Truncated, IReadOnlyList<FarmTask> Tasks);

    public sealed record Batch(
        string Number,
        string Crop,
        string Status,
        string ProductionType,
        int Trays,
        DateOnly? PlannedSow,
        DateOnly? Sown,
        DateOnly? PlannedHarvest,
        decimal? ExpectedYieldGrams,
        decimal? ActualYieldGrams,
        string Facility);

    public sealed record BatchList(int Count, bool Truncated, IReadOnlyList<Batch> Batches);

    [McpServerTool(Name = "harvest_schedule", Title = "Harvest schedule", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("What to harvest: growing batches due for harvest in the date range, and the order quantities still to fill for deliveries in the same range, per product. Defaults to today and tomorrow.")]
    public async Task<HarvestSchedule> GetHarvestSchedule(
        [Description("First date, yyyy-MM-dd. Defaults to today.")] string? from = null,
        [Description("Last date, yyyy-MM-dd. Defaults to tomorrow.")] string? to = null,
        CancellationToken cancellationToken = default)
    {
        await farm.RequireModuleAsync(Modules.Farm, cancellationToken);
        await farm.RequireAsync("harvests", ReadAccess.Harvest, cancellationToken);
        var today = await farm.TodayAsync(cancellationToken);
        var (start, end) = McpArgs.Range(from, to, today, today.AddDays(1));

        var batches = await farm.QueryAsync(
            $"""
            select b.batch_number, c.name, b.status::text,
                   coalesce(b.tray_count_started, b.tray_count_planned), b.expected_yield_total_grams,
                   (b.planned_harvest_at at time zone f.timezone)::date, f.name
            from public.batches b
            join public.crops c on c.id = b.crop_id
            join public.facilities f on f.id = b.facility_id
            where b.organization_id = @org
              and {McpFarm.InScope("b.facility_id")}
              and b.status in {ActiveBatches}
              and (b.planned_harvest_at at time zone f.timezone)::date between @from and @to
            order by 6, 2
            limit 200
            """,
            p =>
            {
                p.AddWithValue("from", NpgsqlDbType.Date, start);
                p.AddWithValue("to", NpgsqlDbType.Date, end);
            },
            r => new HarvestBatch(r.GetString(0), r.GetString(1), r.GetString(2), r.Int(3) ?? 0, r.Dec(4), r.GetFieldValue<DateOnly>(5), r.GetString(6)),
            cancellationToken);

        var demand = await farm.QueryAsync(
            $"""
            select l.product_name, sum(greatest(l.quantity_ordered - l.quantity_fulfilled, 0))::int,
                   max(p.target_net_weight_grams), count(distinct o.id)::int,
                   string_agg(distinct to_char(o.target_delivery_date, 'YYYY-MM-DD'), ', ')
            from public.sales_order_lines l
            join public.sales_orders o on o.id = l.sales_order_id and o.organization_id = l.organization_id
            left join public.products p on p.id = l.product_id and p.organization_id = l.organization_id
            where o.organization_id = @org
              and l.line_kind = 'product'
              and {McpFarm.InScope("o.facility_id")}
              and o.status in ('draft', 'confirmed', 'in_preparation', 'packed')
              and o.target_delivery_date between @from and @to
            group by l.product_name
            having sum(greatest(l.quantity_ordered - l.quantity_fulfilled, 0)) > 0
            order by l.product_name
            limit 200
            """,
            p =>
            {
                p.AddWithValue("from", NpgsqlDbType.Date, start);
                p.AddWithValue("to", NpgsqlDbType.Date, end);
            },
            r =>
            {
                var units = r.GetInt32(1);
                var grams = r.Dec(2);
                return new HarvestDemand(r.GetString(0), units, grams, grams * units, r.GetInt32(3), r.GetString(4));
            },
            cancellationToken);

        return new HarvestSchedule(start, end, batches, demand);
    }

    [McpServerTool(Name = "sowing_plan", Title = "Sowing plan", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("What to soak and sow, and when, to cover confirmed orders: the same plan the Planning screen previews, from today's orders and growing batches. Nothing is created. startBy is the first soak or sow day; when it has passed, late is true and readyIfStartedToday is when that crop would be ready if started today, so suggest packed stock, a later delivery or a smaller order instead.")]
    public async Task<SowingPlan> GetSowingPlan(
        [Description("How many days ahead to plan for (1-90, default 14).")] int? horizonDays = null,
        CancellationToken cancellationToken = default)
    {
        await farm.RequireModuleAsync(Modules.Farm, cancellationToken);
        await farm.RequireAsync("the production plan", ["production:batch_view"], cancellationToken);
        var days = Math.Clamp(horizonDays ?? 14, 1, 90);

        var scope = await farm.ScopeAsync(cancellationToken);
        Guid? facilityId = null;
        if (!scope.AllFacilities)
        {
            var (resolved, error) = await DefaultFacility.ResolveAsync(farm.Db, scope, null, "facilityId", cancellationToken);
            if (error is not null)
            {
                throw new McpException("Your membership has no facility to plan for.");
            }

            facilityId = resolved;
        }

        var planDate = await FarmCalendar.TodayAsync(farm.Db, facilityId, cancellationToken);
        var horizon = planDate.AddDays(days);
        var proposal = await planning.PreviewAsync(FarmId.From(farm.OrganizationId), facilityId, planDate, horizon, cancellationToken);
        var response = await PlanningEndpoints.WithVarietyNamesAsync(farm.Db, PlanPreviewResponse.From(proposal), cancellationToken);

        return new SowingPlan(
            planDate,
            horizon,
            response.TotalTrays,
            response.RequiresApproval,
            response.Groups
                .OrderBy(g => g.SowDate)
                .ThenBy(g => g.VarietyName)
                .Select(g =>
                {
                    var startBy = g.SoakStartsAt is { } soak ? DateOnly.FromDateTime(soak) : g.SowDate;
                    var daysLate = planDate.DayNumber - startBy.DayNumber;
                    return new SowingGroup(
                        g.VarietyName, g.FulfillmentForm, startBy, daysLate > 0, daysLate > 0 ? g.HarvestDate.AddDays(daysLate) : null,
                        g.SowDate, g.SoakStartsAt, g.LightStartDate, g.HarvestDate,
                        g.PhysicalTrays, g.DemandGrams, g.CoveredByExistingGrams, g.ProjectedOutputGrams, g.ProjectedShortfallGrams,
                        g.Explanation);
                })
                .ToList(),
            response.Warnings.Select(w => w.Message).ToList());
    }

    [McpServerTool(Name = "list_tasks", Title = "List tasks", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Farm tasks (seeding, watering, harvest, packing...) due in the date range, with who they're assigned to. Open tasks only unless includeDone; overdue open tasks are included. Defaults to today.")]
    public async Task<TaskList> ListTasks(
        [Description("First due date, yyyy-MM-dd. Defaults to today.")] string? from = null,
        [Description("Last due date, yyyy-MM-dd. Defaults to the first date.")] string? to = null,
        [Description("Include completed and cancelled tasks. Default false.")] bool includeDone = false,
        [Description("Include open tasks due before the first date. Default true.")] bool includeOverdue = true,
        [Description("At most this many tasks (1-200, default 50).")] int? limit = null,
        CancellationToken cancellationToken = default)
    {
        await farm.RequireAsync("tasks", ReadAccess.Tasks, cancellationToken);
        var farming = await farm.HasModuleAsync(Modules.Farm, cancellationToken);
        var today = await farm.TodayAsync(cancellationToken);
        var first = McpArgs.Date(from, "from") ?? today;
        var (start, end) = McpArgs.Range(from, to, first, first);
        var take = McpArgs.Limit(limit);

        var rows = await farm.QueryAsync(
            $"""
            select t.task_number, t.title, t.category::text, t.priority::text, t.status::text, t.due_date,
                   t.due_date < @today and t.status in {OpenTasks},
                   coalesce(m.display_name, m.invited_email), b.batch_number, f.name
            from public.tasks t
            left join public.facilities f on f.id = t.facility_id
            left join public.organization_memberships m on m.user_id = t.assigned_to_user_id and m.organization_id = t.organization_id
            left join public.batches b on b.id = t.batch_id
            where t.organization_id = @org
              and (t.facility_id is null or {McpFarm.InScope("t.facility_id")})
              and (t.due_date between @from and @to or (@overdue and t.due_date < @from and t.status in {OpenTasks}))
              and (@done or t.status in {OpenTasks})
              and (@farming or t.batch_id is null)
            order by t.due_date nulls last,
                     case t.priority when 'urgent' then 0 when 'critical' then 1 when 'high' then 2 when 'medium' then 3 else 4 end,
                     t.created_at
            limit @take
            """,
            p =>
            {
                p.AddWithValue("today", NpgsqlDbType.Date, today);
                p.AddWithValue("from", NpgsqlDbType.Date, start);
                p.AddWithValue("to", NpgsqlDbType.Date, end);
                p.AddWithValue("overdue", NpgsqlDbType.Boolean, includeOverdue);
                p.AddWithValue("done", NpgsqlDbType.Boolean, includeDone);
                p.AddWithValue("farming", NpgsqlDbType.Boolean, farming);
                p.AddWithValue("take", NpgsqlDbType.Integer, take + 1);
            },
            r => new FarmTask(
                r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.Day(5),
                !r.IsDBNull(6) && r.GetBoolean(6), r.Str(7), r.Str(8), r.Str(9)),
            cancellationToken);

        return new TaskList(start, end, Math.Min(rows.Count, take), rows.Count > take, rows.Take(take).ToList());
    }

    [McpServerTool(Name = "list_batches", Title = "List batches", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Growing batches with crop, stage, trays, sow and harvest dates and expected yield. Defaults to batches still in progress, next harvest first.")]
    public async Task<BatchList> ListBatches(
        [Description("Only this stage: planned, soaking, germinating, growing, harvesting, completed or terminated.")] string? status = null,
        [Description("Only crops or varieties whose name contains this text.")] string? crop = null,
        [Description("At most this many batches (1-200, default 50).")] int? limit = null,
        CancellationToken cancellationToken = default)
    {
        await farm.RequireModuleAsync(Modules.Farm, cancellationToken);
        await farm.RequireAsync("batches", ReadAccess.Batches, cancellationToken);
        var stage = McpArgs.OneOf(status, "status", BatchStatuses);
        var take = McpArgs.Limit(limit);

        var rows = await farm.QueryAsync(
            $"""
            select b.batch_number, c.name, b.status::text, b.production_type::text,
                   coalesce(b.tray_count_started, b.tray_count_planned),
                   (b.planned_sow_at at time zone f.timezone)::date, (b.actual_sow_at at time zone f.timezone)::date,
                   (b.planned_harvest_at at time zone f.timezone)::date,
                   b.expected_yield_total_grams, b.actual_yield_total_grams, f.name
            from public.batches b
            join public.crops c on c.id = b.crop_id
            join public.facilities f on f.id = b.facility_id
            where b.organization_id = @org
              and {McpFarm.InScope("b.facility_id")}
              and (case when @status::text is null then b.status in {ActiveBatches} else b.status::text = @status::text end)
              and (@crop::text is null or c.name ilike @crop::text)
            order by b.planned_harvest_at nulls last, b.batch_number
            limit @take
            """,
            p =>
            {
                p.AddWithValue("status", NpgsqlDbType.Text, (object?)stage ?? DBNull.Value);
                p.AddWithValue("crop", NpgsqlDbType.Text, (object?)McpArgs.Like(crop) ?? DBNull.Value);
                p.AddWithValue("take", NpgsqlDbType.Integer, take + 1);
            },
            r => new Batch(
                r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.Int(4) ?? 0,
                r.Day(5), r.Day(6), r.Day(7), r.Dec(8), r.Dec(9), r.GetString(10)),
            cancellationToken);

        return new BatchList(Math.Min(rows.Count, take), rows.Count > take, rows.Take(take).ToList());
    }
}
