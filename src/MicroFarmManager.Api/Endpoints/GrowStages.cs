using Microsoft.EntityFrameworkCore;
using MicroFarmManager.Infrastructure.Persistence;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Grow stages live on the recipe and are copied onto the batch when it is sown.
/// Completing the last one leaves the batch at To cut. There is no harvest stage.
/// </summary>
public static class GrowStages
{
    public const int MaxStages = 12;

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "to cut",
        "packing",
        "ready",
        "out for delivery",
        "delivered",
        "cancelled",
        "harvest",
    };

    public static string? Validate(IReadOnlyList<GrowStageDto>? stages)
    {
        if (stages is null)
        {
            return null;
        }

        if (stages.Count is < 1 or > MaxStages)
        {
            return $"A crop needs between 1 and {MaxStages} grow stages.";
        }

        var colors = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var stage in stages)
        {
            var name = stage.Name?.Trim() ?? "";
            if (name.Length is < 1 or > 40)
            {
                return "Each grow stage needs a name of 1 to 40 characters.";
            }

            if (ReservedNames.Contains(name))
            {
                return $"\"{name}\" is a fixed stage. Grow stages stop before To cut.";
            }

            var unit = stage.Unit?.Trim().ToLowerInvariant();
            if (unit is not ("hours" or "days" or "weeks" or "months"))
            {
                return "Each grow stage is measured in hours, days, weeks, or months.";
            }

            if (stage.Amount <= 0
                || (unit == "hours" && stage.Amount > 168)
                || (unit == "days" && stage.Amount > 365)
                || (unit == "weeks" && stage.Amount > 52)
                || (unit == "months" && stage.Amount > 12))
            {
                return unit switch
                {
                    "hours" => "Hour stages must be above 0 and at most 168.",
                    "weeks" => "Week stages must be above 0 and at most 52.",
                    "months" => "Month stages must be above 0 and at most 12.",
                    _ => "Day stages must be above 0 and at most 365.",
                };
            }

            var color = stage.Color?.Trim().ToLowerInvariant() ?? "";
            if (color.Length != 7 || color[0] != '#' || !color[1..].All(Uri.IsHexDigit))
            {
                return "Each grow stage needs a color like #65a30d.";
            }

            var key = name.ToLowerInvariant();
            if (colors.TryGetValue(key, out var existing) && existing != color)
            {
                return $"\"{name}\" can only have one color.";
            }

            colors[key] = color;
        }

        return null;
    }

    /// <summary>
    /// Keeps the planner's three numbers in step with the stage list.
    /// Hour stages sum to soak. The first day stage is blackout. The rest sum to light days.
    /// </summary>
    public static void ApplyLegacyColumns(GrowingRecipeRecord recipe, IReadOnlyList<GrowStageDto> stages)
    {
        var soak = stages.Where(stage => IsHours(stage)).Sum(stage => stage.Amount);
        var days = stages.Where(stage => !IsHours(stage)).ToList();
        recipe.SoakHours = Math.Round(Math.Min(soak, 168m), 1);
        recipe.GerminationDays = days.Count > 0 ? Math.Round(Math.Min(StageDays(days[0]), 999.9m), 1) : 0m;
        recipe.LightDays = days.Count > 1 ? Math.Round(Math.Min(days.Skip(1).Sum(StageDays), 999.9m), 1) : 0m;
    }

    public static async Task ReplaceRecipeAsync(
        MicroFarmDbContext db,
        Guid organizationId,
        Guid recipeId,
        IReadOnlyList<GrowStageDto> stages,
        CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"delete from public.growing_recipe_stages where growing_recipe_id = {recipeId} and organization_id = {organizationId}",
            cancellationToken).ConfigureAwait(false);

        short position = 1;
        foreach (var stage in stages)
        {
            var name = stage.Name.Trim();
            var unit = stage.Unit.Trim().ToLowerInvariant();
            var color = stage.Color.Trim().ToLowerInvariant();
            var amount = Math.Round(stage.Amount, 1);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                insert into public.growing_recipe_stages
                    (organization_id, growing_recipe_id, position, name, amount, unit, color)
                values ({organizationId}, {recipeId}, {position}, {name}, {amount}, {unit}, {color})
                """,
                cancellationToken).ConfigureAwait(false);
            position++;
        }

        await SyncSharedColorsAsync(db, organizationId, stages, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The color belongs to the stage name for the farm. Saving one crop repaints every
    /// recipe and batch that uses that name.
    /// </summary>
    public static async Task SyncSharedColorsAsync(
        MicroFarmDbContext db,
        Guid organizationId,
        IReadOnlyList<GrowStageDto> stages,
        CancellationToken cancellationToken)
    {
        var colors = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var stage in stages)
        {
            colors[stage.Name.Trim().ToLowerInvariant()] = stage.Color.Trim().ToLowerInvariant();
        }

        foreach (var (nameKey, color) in colors)
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                insert into public.grow_stage_colors (organization_id, name_key, color)
                values ({organizationId}, {nameKey}, {color})
                on conflict (organization_id, name_key) do update set color = excluded.color
                """,
                cancellationToken).ConfigureAwait(false);

            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                update public.growing_recipe_stages
                set color = {color}
                where organization_id = {organizationId} and lower(btrim(name)) = {nameKey}
                """,
                cancellationToken).ConfigureAwait(false);

            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                update public.batch_grow_stages
                set color = {color}
                where organization_id = {organizationId} and lower(btrim(name)) = {nameKey}
                """,
                cancellationToken).ConfigureAwait(false);
        }
    }

    public static async Task CopyRecipeToBatchAsync(
        MicroFarmDbContext db,
        Guid organizationId,
        Guid recipeId,
        Guid batchId,
        CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            insert into public.batch_grow_stages
                (organization_id, batch_id, position, name, amount, unit, color)
            select organization_id, {batchId}, position, name, amount, unit, color
            from public.growing_recipe_stages
            where growing_recipe_id = {recipeId} and organization_id = {organizationId}
            order by position
            """,
            cancellationToken).ConfigureAwait(false);
    }

    public static async Task<Dictionary<Guid, List<GrowStageDto>>> ReadForRecipesAsync(
        MicroFarmDbContext db,
        Guid organizationId,
        CancellationToken cancellationToken)
    {
        var rows = await db.Database.SqlQuery<StoredGrowStage>(
            $"""
            select stage.growing_recipe_id as "ParentId", stage.position as "Position", stage.name as "Name",
                   stage.amount as "Amount", stage.unit as "Unit",
                   coalesce(legend.color, stage.color) as "Color"
            from public.growing_recipe_stages as stage
            left join public.grow_stage_colors as legend
              on legend.organization_id = stage.organization_id
             and legend.name_key = lower(btrim(stage.name))
            where stage.organization_id = {organizationId}
            order by stage.growing_recipe_id, stage.position
            """)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return Group(rows);
    }

    public static async Task<IReadOnlyList<GrowStageDto>> ReadForRecipeAsync(
        MicroFarmDbContext db,
        Guid organizationId,
        Guid recipeId,
        CancellationToken cancellationToken)
    {
        var rows = await db.Database.SqlQuery<StoredGrowStage>(
            $"""
            select stage.growing_recipe_id as "ParentId", stage.position as "Position", stage.name as "Name",
                   stage.amount as "Amount", stage.unit as "Unit",
                   coalesce(legend.color, stage.color) as "Color"
            from public.growing_recipe_stages as stage
            left join public.grow_stage_colors as legend
              on legend.organization_id = stage.organization_id
             and legend.name_key = lower(btrim(stage.name))
            where stage.growing_recipe_id = {recipeId} and stage.organization_id = {organizationId}
            order by stage.position
            """)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows.Select(ToDto).ToList();
    }

    public static async Task<IReadOnlyList<GrowStageDto>> ReadForBatchAsync(
        MicroFarmDbContext db,
        Guid organizationId,
        Guid batchId,
        CancellationToken cancellationToken)
    {
        var rows = await db.Database.SqlQuery<StoredGrowStage>(
            $"""
            select stage.batch_id as "ParentId", stage.position as "Position", stage.name as "Name",
                   stage.amount as "Amount", stage.unit as "Unit",
                   coalesce(legend.color, stage.color) as "Color"
            from public.batch_grow_stages as stage
            left join public.grow_stage_colors as legend
              on legend.organization_id = stage.organization_id
             and legend.name_key = lower(btrim(stage.name))
            where stage.batch_id = {batchId} and stage.organization_id = {organizationId}
            order by stage.position
            """)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows.Select(ToDto).ToList();
    }

    public static async Task<Dictionary<Guid, List<GrowStageDto>>> ReadForBatchesAsync(
        MicroFarmDbContext db,
        Guid organizationId,
        IReadOnlyCollection<Guid> batchIds,
        CancellationToken cancellationToken)
    {
        if (batchIds.Count == 0)
        {
            return [];
        }

        var wanted = batchIds.ToHashSet();
        var rows = await db.Database.SqlQuery<StoredGrowStage>(
            $"""
            select stage.batch_id as "ParentId", stage.position as "Position", stage.name as "Name",
                   stage.amount as "Amount", stage.unit as "Unit",
                   coalesce(legend.color, stage.color) as "Color"
            from public.batch_grow_stages as stage
            left join public.grow_stage_colors as legend
              on legend.organization_id = stage.organization_id
             and legend.name_key = lower(btrim(stage.name))
            where stage.organization_id = {organizationId}
            order by stage.batch_id, stage.position
            """)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return Group(rows.Where(row => wanted.Contains(row.ParentId)).ToList());
    }

    /// <summary>When the stage ends. The last stage ends on the planned cut.</summary>
    public static DateTimeOffset DueAt(IReadOnlyList<GrowStageDto> stages, int index, DateTimeOffset plannedCutAt)
    {
        var after = TimeSpan.Zero;
        for (var later = index + 1; later < stages.Count; later++)
        {
            after += Span(stages[later]);
        }

        return plannedCutAt - after;
    }

    public static string CategoryLabel(GrowStageDto stage, int index) =>
        IsHours(stage) ? "seeding" : index == 0 ? "germination" : "light_cycle";

    private static TimeSpan Span(GrowStageDto stage) =>
        IsHours(stage)
            ? TimeSpan.FromHours((double)stage.Amount)
            : TimeSpan.FromDays((double)StageDays(stage));

    private static decimal StageDays(GrowStageDto stage) =>
        stage.Unit?.Trim().ToLowerInvariant() switch
        {
            "weeks" => stage.Amount * 7m,
            "months" => stage.Amount * 30m,
            _ => stage.Amount,
        };

    private static bool IsHours(GrowStageDto stage) =>
        string.Equals(stage.Unit?.Trim(), "hours", StringComparison.OrdinalIgnoreCase);

    private static GrowStageDto ToDto(StoredGrowStage row) => new()
    {
        Name = row.Name,
        Amount = row.Amount,
        Unit = row.Unit,
        Color = row.Color,
    };

    private static Dictionary<Guid, List<GrowStageDto>> Group(List<StoredGrowStage> rows)
    {
        var grouped = new Dictionary<Guid, List<GrowStageDto>>();
        foreach (var row in rows)
        {
            if (!grouped.TryGetValue(row.ParentId, out var list))
            {
                list = [];
                grouped[row.ParentId] = list;
            }

            list.Add(ToDto(row));
        }

        return grouped;
    }
}

public sealed class GrowStageDto
{
    public string Name { get; set; } = string.Empty;

    public decimal Amount { get; set; }

    public string Unit { get; set; } = "days";

    public string Color { get; set; } = "#475569";
}

public sealed class StoredGrowStage
{
    public Guid ParentId { get; set; }

    public short Position { get; set; }

    public string Name { get; set; } = string.Empty;

    public decimal Amount { get; set; }

    public string Unit { get; set; } = "days";

    public string Color { get; set; } = "#475569";
}
