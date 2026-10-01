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
    string RecipeSuffix);

/// <summary>
/// Recipe defaults keyed by the onboarding crop slugs (apps/web onboarding
/// config CROP_TYPES). Microgreens are per 1020 tray; herbs and flowers per
/// pot; mushrooms per block, where seed density is spawn weight and
/// germination and light days are colonization and fruiting.
/// </summary>
public static class CropPresets
{
    private static RecipePreset Tray(decimal seed, decimal soak, decimal germination, decimal light, decimal yield) =>
        new("1020_shallow", "coco_coir", seed, soak, germination, light, yield, 16, "1020");

    private static readonly RecipePreset Microgreen = Tray(30, 0, 3, 7, 250);

    private static readonly RecipePreset Herb = new("custom", "soil", 0.5m, 0, 7, 21, 60, 14, "pot");

    private static readonly RecipePreset Flower = new("custom", "soil", 0.5m, 0, 7, 38, 40, 14, "pot");

    private static readonly RecipePreset Mushroom = new("custom", "substrate_block", 250, 0, 14, 7, 500, 12, "block");

    private static readonly Dictionary<string, RecipePreset> BySlug = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sunflower"] = Tray(200, 8, 3, 6, 450),
        ["pea-shoots"] = Tray(250, 10, 3, 7, 500),
        ["radish"] = Tray(30, 0, 3, 5, 300),
        ["broccoli"] = Tray(25, 0, 3, 7, 250),
        ["amaranth"] = Tray(12, 0, 4, 8, 180),
        ["mustard"] = Tray(20, 0, 3, 6, 250),
        ["beet"] = Tray(40, 8, 4, 8, 250),
    };

    /// <param name="slug">The onboarding crop id, or null for a crop typed in by hand.</param>
    /// <param name="category">The crop_category value.</param>
    public static RecipePreset For(string? slug, string category) =>
        slug is not null && BySlug.TryGetValue(slug, out var preset)
            ? preset
            : category switch
            {
                "herbs" => Herb,
                "edible_flowers" => Flower,
                "mushrooms" => Mushroom,
                _ => Microgreen,
            };
}
