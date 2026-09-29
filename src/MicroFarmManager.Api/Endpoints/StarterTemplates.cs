using MicroFarmManager.Infrastructure.Persistence;

namespace MicroFarmManager.Api.Endpoints;

public sealed record StarterTemplate(
    string Id,
    string CropName,
    string BotanicalName,
    string Category,
    string VarietyName,
    string RecipeName,
    string TraySize,
    string Medium,
    decimal SeedDensityGrams,
    decimal SoakHours,
    decimal GerminationDays,
    decimal LightDays,
    decimal ExpectedYieldGrams,
    decimal TargetTempCelsius,
    decimal TargetHumidityPercent,
    string ProductName,
    string ProductSku,
    decimal TargetNetWeightGrams,
    decimal DefaultUnitPrice,
    string Description)
{
    internal CatalogEntry ToEntry() => new(
        CropName,
        BotanicalName,
        PgEnum.ParseOrDefault(Category, CropCategory.Microgreens),
        ColorHex: null,
        Description,
        VarietyName,
        RecipeName,
        PgEnum.ParseOrDefault(TraySize, Infrastructure.Persistence.TraySize.Tray1020Shallow),
        PgEnum.ParseOrDefault(Medium, GrowingMedium.CocoCoir),
        SeedDensityGrams,
        SoakHours,
        GerminationDays,
        LightDays,
        ExpectedYieldGrams,
        TargetTempCelsius,
        TargetHumidityPercent,
        ProductName,
        ProductSku,
        TargetNetWeightGrams,
        DefaultUnitPrice,
        Currency: null);
}

/// <summary>The starter catalog a new farm can import in one click.</summary>
public static class StarterTemplates
{
    public static readonly IReadOnlyList<StarterTemplate> All =
    [
        new("tpl-sunflower", "Black Oil Sunflower", "Helianthus annuus", "microgreens", "Peredovik Mammoth",
            "Sunflower Standard 1020", "1020_shallow", "coco_coir", 120, 8, 3, 7, 480, 21, 55,
            "Black Oil Sunflower Microgreens (200g Clamshell)", "sun-200g", 200, 8.0m,
            "Nutty, crunchy microgreen with large succulent leaves. High yield standard commercial crop."),
        new("tpl-pea", "Speckled Pea Shoots", "Pisum sativum", "microgreens", "Dwarf Grey Sugar Tendril",
            "Speckled Pea Tendril 1020", "1020_shallow", "coco_coir", 240, 12, 3, 7, 520, 20, 60,
            "Speckled Pea Shoots (200g Clamshell)", "pea-200g", 200, 7.5m,
            "Sweet, crisp shoots loaded with delicate tendrils. High market demand from restaurant chefs."),
        new("tpl-radish", "Rambo Radish Express", "Raphanus sativus", "microgreens", "Dark Purple Rambo",
            "Rambo Radish Fast-Cycle 1020", "1020_shallow", "coco_coir", 30, 0, 3, 4, 380, 22, 50,
            "Rambo Radish Microgreens (100g Clamshell)", "rad-100g", 100, 6.0m,
            "Vibrant deep purple foliage with an intense spicy wasabi-like kick. Quick 6-7 day turnaround."),
        new("tpl-broccoli", "Waltham 29 Broccoli", "Brassica oleracea var. italica", "microgreens", "Waltham Sulforaphane Select",
            "Broccoli Commercial 1020", "1020_shallow", "coco_coir", 28, 0, 3, 6, 360, 21, 50,
            "Broccoli Microgreens Superfood (100g Clamshell)", "broc-100g", 100, 6.5m,
            "Mild brassica flavor loaded with sulforaphane antioxidant compounds. Staple health food seller."),
        new("tpl-cabbage", "Red Acre Cabbage", "Brassica oleracea var. capitata", "microgreens", "Red Acre Violet",
            "Red Acre Cabbage 1020", "1020_shallow", "coco_coir", 28, 0, 3, 6, 340, 21, 50,
            "Red Acre Cabbage Microgreens (100g Clamshell)", "cab-100g", 100, 6.5m,
            "Striking violet-pink stems with green cotyledons. Adds visual flair and delicate sweet crunch."),
        new("tpl-basil", "Genovese Sweet Basil", "Ocimum basilicum", "herbs", "Italian Large Leaf",
            "Genovese Basil High-Aroma 1020", "1020_shallow", "coco_coir", 14, 0, 4, 16, 220, 24, 60,
            "Genovese Basil Micro-Herbs (50g Clamshell)", "bas-50g", 50, 5.5m,
            "Intense sweet aromatic oils. Premium micro-herb favored by fine-dining Italian restaurants."),
        new("tpl-salad-blend", "Spicy Salad Brassica Mix", "Brassica mix", "microgreens", "Commercial 4-Way Blend",
            "Spicy Salad Mix Co-Sown 1020", "1020_shallow", "coco_coir", 32, 0, 3, 6, 390, 21, 50,
            "Spicy Salad Microgreen Blend (150g Clamshell)", "salad-150g", 150, 7.0m,
            "Balanced commercial mix of broccoli, radish, cabbage, and mustard for effortless salad garnishes."),
        new("tpl-oyster", "Pearl Oyster Mushroom", "Pleurotus ostreatus", "mushrooms", "Commercial White Pearl",
            "Oyster Hardwood Fruiting Block", "custom", "substrate_block", 350, 0, 14, 7, 900, 19, 88,
            "Fresh Pearl Oyster Clusters (250g Punnet)", "oys-250g", 250, 7.5m,
            "Tender, velvety edible mushroom with savory umami flavor. Fast colonizing high yielding strain."),
    ];

    public static readonly IReadOnlyDictionary<string, StarterTemplate> ById =
        All.ToDictionary(template => template.Id);
}
