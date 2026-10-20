namespace MicroFarmManager.Api.Endpoints;

/// <summary>Growing defaults for a crop picked during onboarding, written as its first recipe.</summary>
public sealed record RecipePreset(
    string TraySize,
    string Medium,
    decimal SeedDensityGrams,
    decimal SoakHours,
    decimal GerminationDays,
    decimal LightDays,
    decimal ExpectedYieldGrams,
    decimal LightHoursPerDay,
    string RecipeSuffix,
    IReadOnlyList<GrowStageDto>? Stages = null);

/// <summary>
/// Recipe defaults keyed by the onboarding crop slugs (apps/web onboarding
/// config CROP_TYPES). Figures match crop-templates.json (15 Oct 2026).
/// Microgreens are per 1020 tray; herbs and flowers per pot; mushrooms per
/// block, where germination and light days are the first day-stage and the
/// remaining day-stages.
/// </summary>
public static class CropPresets
{
    private static GrowStageDto Stage(string name, decimal amount, string unit, string color) =>
        new() { Name = name, Amount = amount, Unit = unit, Color = color };

    private static RecipePreset Tray(
        decimal seed,
        decimal soak,
        decimal germination,
        decimal light,
        decimal yield,
        IReadOnlyList<GrowStageDto> stages) =>
        new("1020_shallow", "coco_coir", seed, soak, germination, light, yield, 16, "1020", stages);

    private static RecipePreset MicrogreenFallback { get; } = Tray(
        30, 0, 3, 7, 250,
        [Stage("Blackout", 3, "days", "#475569"), Stage("Lights", 7, "days", "#65a30d")]);

    private static RecipePreset Herb(
        decimal propagation,
        decimal veg,
        decimal yield = 1m) =>
        new(
            "custom",
            "coco_coir",
            1m,
            0,
            propagation,
            veg,
            yield,
            14,
            "pot",
            [Stage("Propagation", propagation, "days", "#0ea5e9"), Stage("Veg growth", veg, "days", "#65a30d")]);

    private static RecipePreset Flower(decimal sowToBloom) =>
        new(
            "custom",
            "soil",
            1m,
            0,
            sowToBloom,
            0,
            1m,
            14,
            "pot",
            [Stage("Sow to bloom", sowToBloom, "days", "#f43f5e")]);

    private static readonly Dictionary<string, RecipePreset> BySlug = new(StringComparer.OrdinalIgnoreCase)
    {
        // Microgreens — crop-templates.json mg_* defaults
        ["sunflower"] = Tray(200, 10, 4, 6, 420, [
            Stage("Soak", 10, "hours", "#0ea5e9"), Stage("Blackout", 4, "days", "#475569"), Stage("Lights", 6, "days", "#65a30d")]),
        ["pea-shoots"] = Tray(244, 10, 4, 6, 450, [
            Stage("Soak", 10, "hours", "#0ea5e9"), Stage("Blackout", 4, "days", "#475569"), Stage("Lights", 6, "days", "#65a30d")]),
        ["radish"] = Tray(28, 4, 3, 5, 322, [
            Stage("Soak", 4, "hours", "#0ea5e9"), Stage("Blackout", 3, "days", "#475569"), Stage("Lights", 5, "days", "#65a30d")]),
        ["broccoli"] = Tray(18, 0, 4, 6, 323, [
            Stage("Blackout", 4, "days", "#475569"), Stage("Lights", 6, "days", "#65a30d")]),
        ["amaranth"] = Tray(15, 0, 4, 9, 167, [
            Stage("Blackout", 4, "days", "#475569"), Stage("Lights", 9, "days", "#65a30d")]),
        ["mustard"] = Tray(12, 0, 4, 8, 264, [
            Stage("Blackout", 4, "days", "#475569"), Stage("Lights", 8, "days", "#65a30d")]),
        ["beet"] = Tray(25, 7, 4, 10, 236, [
            Stage("Soak", 7, "hours", "#0ea5e9"), Stage("Blackout", 4, "days", "#475569"), Stage("Lights", 10, "days", "#65a30d")]),
        ["kale"] = Tray(18, 0, 4, 6, 296, [
            Stage("Blackout", 4, "days", "#475569"), Stage("Lights", 6, "days", "#65a30d")]),
        ["arugula"] = Tray(12, 0, 4, 6, 262, [
            Stage("Blackout", 4, "days", "#475569"), Stage("Lights", 6, "days", "#65a30d")]),
        ["fenugreek"] = Tray(24, 4, 4, 6, 250, [
            Stage("Soak", 4, "hours", "#0ea5e9"), Stage("Blackout", 4, "days", "#475569"), Stage("Lights", 6, "days", "#65a30d")]),

        // Herbs — crop-templates.json herb_*
        ["basil"] = Herb(14, 21),
        ["mint"] = Herb(10, 25),
        ["coriander"] = Herb(10, 20),
        ["parsley"] = Herb(21, 25),
        ["dill"] = Herb(10, 25),
        ["thyme"] = Herb(21, 28),

        // Edible flowers — crop-templates.json flower_*
        ["nasturtium"] = Flower(50),
        ["viola"] = Flower(70),
        ["pansy"] = Flower(70),
        ["borage"] = Flower(55),
        ["calendula"] = Flower(52),

        // Mushrooms — crop-templates.json mush_* (colonization + fruiting as legacy pair)
        ["oyster"] = new(
            "custom", "substrate_block", 1m, 0, 17, 6, 1m, 12, "block",
            [Stage("Colonization", 17, "days", "#475569"), Stage("Fruiting", 6, "days", "#65a30d")]),
        ["pink-oyster"] = new(
            "custom", "substrate_block", 1m, 0, 12, 5, 1m, 12, "block",
            [Stage("Colonization", 12, "days", "#475569"), Stage("Fruiting", 5, "days", "#65a30d")]),
        ["lions-mane"] = new(
            "custom", "substrate_block", 1m, 0, 18, 15, 1m, 12, "block",
            [Stage("Colonization", 18, "days", "#475569"), Stage("Fruiting", 15, "days", "#65a30d")]),
        ["shiitake"] = new(
            "custom", "substrate_block", 1m, 0, 80, 15, 1m, 12, "block",
            [Stage("Colonization", 80, "days", "#475569"), Stage("Fruiting", 15, "days", "#65a30d")]),
        ["button"] = new(
            "custom", "substrate_block", 1m, 0, 16, 28, 1m, 12, "block",
            [
                Stage("Composting", 16, "days", "#a47148"),
                Stage("Spawn run", 13, "days", "#475569"),
                Stage("Case run", 7, "days", "#6366f1"),
                Stage("Pinning", 4, "days", "#0ea5e9"),
                Stage("Pin to harvest", 4, "days", "#65a30d"),
            ]),
    };

    /// <param name="slug">The onboarding crop id, or null for a crop typed in by hand.</param>
    /// <param name="category">The crop_category value.</param>
    public static RecipePreset For(string? slug, string category) =>
        slug is not null && BySlug.TryGetValue(slug, out var preset)
            ? preset
            : category switch
            {
                "herbs" => Herb(7, 21),
                "edible_flowers" => Flower(45),
                "mushrooms" => new(
                    "custom", "substrate_block", 1m, 0, 14, 7, 1m, 12, "block",
                    [Stage("Colonization", 14, "days", "#475569"), Stage("Fruiting", 7, "days", "#65a30d")]),
                _ => MicrogreenFallback,
            };
}
