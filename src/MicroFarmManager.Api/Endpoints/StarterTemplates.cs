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
    decimal? TargetTempCelsius,
    decimal? TargetHumidityPercent,
    string ProductName,
    string ProductSku,
    decimal TargetNetWeightGrams,
    decimal DefaultUnitPrice,
    string Description)
{
    internal CatalogEntry ToEntry() => new(
        CropName,
        string.IsNullOrWhiteSpace(BotanicalName) ? null : BotanicalName,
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

/// <summary>
/// Starter crops a new farm can import. Figures are the 15 Oct 2026 library:
/// microgreen seed, soak, blackout and light days, and yields where a source had them.
/// A 1 g seed rate or yield is a placeholder because that figure was not in the sources.
/// </summary>
public static class StarterTemplates
{
    public static readonly IReadOnlyList<StarterTemplate> All =
    [
        new("tpl-mg-radish", "Radish (red/daikon/purple types)", "", "microgreens", "Mooli", "Radish (red/daikon/purple types) starter", "1020_shallow", "coco_coir", 28m, 4m, 3m, 5m, 322m, null, null, "Radish (red/daikon/purple types) (100 g)", "mg-radish", 100m, 0m, "Fast, high yield; BF flags 2nd harvest possible. 2nd harvest possible (BF)."),
        new("tpl-mg-sunflower", "Sunflower shoots", "", "microgreens", "Black oil sunflower", "Sunflower shoots starter", "1020_shallow", "coco_coir", 200m, 10m, 4m, 6m, 420m, null, null, "Sunflower shoots (200 g)", "mg-sunflower", 200m, 0m, "Soak; hulls stick—tamp/weight; mold-prone (BF). Mold-prone (BF). 2nd harvest possible (BF)."),
        new("tpl-mg-pea", "Pea shoots", "", "microgreens", "Matar", "Pea shoots starter", "1020_shallow", "coco_coir", 244m, 10m, 4m, 6m, 450m, null, null, "Pea shoots (200 g)", "mg-pea", 200m, 0m, "Soak; can regrow for 2nd cut (BF). Mold-prone (BF). 2nd harvest possible (BF)."),
        new("tpl-mg-broccoli", "Broccoli", "", "microgreens", "Calabrese, Purple", "Broccoli starter", "1020_shallow", "coco_coir", 18m, 0m, 4m, 6m, 323m, null, null, "Broccoli (100 g)", "mg-broccoli", 100m, 0m, "Easy; no blackout beyond stacking (BF). No presoak."),
        new("tpl-mg-kale", "Kale", "", "microgreens", "Red Russian, Black", "Kale starter", "1020_shallow", "coco_coir", 18m, 0m, 4m, 6m, 296m, null, null, "Kale (100 g)", "mg-kale", 100m, 0m, "No presoak."),
        new("tpl-mg-mustard", "Mustard (green/red/frilled)", "", "microgreens", "Sarson", "Mustard (green/red/frilled) starter", "1020_shallow", "coco_coir", 12m, 0m, 4m, 8m, 264m, null, null, "Mustard (green/red/frilled) (100 g)", "mg-mustard", 100m, 0m, "Spicy; India-relevant. No presoak. Sources disagree on density (8-25 g); trial before scaling."),
        new("tpl-mg-arugula", "Arugula / Rocket", "", "microgreens", "Rocket", "Arugula / Rocket starter", "1020_shallow", "coco_coir", 12m, 0m, 4m, 6m, 262m, null, null, "Arugula / Rocket (100 g)", "mg-arugula", 100m, 0m, "Mucilaginous seed—do not soak; mold-prone (BF). Mold-prone (BF). No presoak."),
        new("tpl-mg-amaranth", "Amaranth (red)", "", "microgreens", "Chaulai / Lal saag", "Amaranth (red) starter", "1020_shallow", "coco_coir", 15m, 0m, 4m, 9m, 167m, null, null, "Amaranth (red) (100 g)", "mg-amaranth", 100m, 0m, "Slow, low yield, mold-prone (BF). Mold-prone (BF). No presoak."),
        new("tpl-mg-beet", "Beet", "", "microgreens", "Chukandar", "Beet starter", "1020_shallow", "coco_coir", 25m, 7m, 4m, 10m, 236m, null, null, "Beet (100 g)", "mg-beet", 100m, 0m, "Soak; seed hulls; slow. Sources disagree strongly on density (20-100 g). Mold-prone (BF). Humidity dome suggested (BF). Sources disagree on density (20-100 g); trial before scaling."),
        new("tpl-mg-chard", "Swiss chard", "", "microgreens", "Bright Lights", "Swiss chard starter", "1020_shallow", "coco_coir", 32m, 8m, 4m, 10m, 270m, null, null, "Swiss chard (100 g)", "mg-chard", 100m, 0m, "Same handling as beet. Mold-prone (BF). Humidity dome suggested (BF). Sources disagree on density (20-100 g); trial before scaling."),
        new("tpl-mg-cilantro", "Coriander / Cilantro", "", "microgreens", "Dhania", "Coriander / Cilantro starter", "1020_shallow", "coco_coir", 35m, 0m, 5m, 13m, 175m, null, null, "Coriander / Cilantro (100 g)", "mg-cilantro", 100m, 0m, "Slow; use split seed for even germination (DL lists split). BF says soak whole seed 2-4 h; DL no soak. Mold-prone (BF)."),
        new("tpl-mg-basil", "Basil (sweet/Genovese)", "", "microgreens", "Sweet", "Basil (sweet/Genovese) starter", "1020_shallow", "coco_coir", 10m, 0m, 4m, 15m, 186m, null, null, "Basil (sweet/Genovese) (100 g)", "mg-basil", 100m, 0m, "Mucilaginous—no soak; slow; humidity dome (BF). Mold-prone (BF). Humidity dome suggested (BF). No presoak."),
        new("tpl-mg-cabbage-red", "Red cabbage", "", "microgreens", "Patta gobhi", "Red cabbage starter", "1020_shallow", "coco_coir", 18m, 0m, 4m, 6m, 260m, null, null, "Red cabbage (100 g)", "mg-cabbage-red", 100m, 0m, "2nd harvest possible (BF). No presoak."),
        new("tpl-mg-kohlrabi", "Kohlrabi (purple)", "", "microgreens", "Ganth gobhi", "Kohlrabi (purple) starter", "1020_shallow", "coco_coir", 18m, 0m, 4m, 6m, 296m, null, null, "Kohlrabi (purple) (100 g)", "mg-kohlrabi", 100m, 0m, "No presoak."),
        new("tpl-mg-mizuna", "Mizuna", "", "microgreens", "Japanese mustard green", "Mizuna starter", "1020_shallow", "coco_coir", 14m, 0m, 4m, 7m, 272m, null, null, "Mizuna (100 g)", "mg-mizuna", 100m, 0m, "Not in BF chart. No presoak."),
        new("tpl-mg-tatsoi", "Tatsoi", "", "microgreens", "Spoon mustard", "Tatsoi starter", "1020_shallow", "coco_coir", 8m, 0m, 0m, 14m, 241m, null, null, "Tatsoi (100 g)", "mg-tatsoi", 100m, 0m, "Only Johnny's data. No presoak."),
        new("tpl-mg-pac-choi", "Pak choi / Bok choy", "", "microgreens", "Red Pac", "Pak choi / Bok choy starter", "1020_shallow", "coco_coir", 26m, 0m, 4m, 8m, 282m, null, null, "Pak choi / Bok choy (100 g)", "mg-pac-choi", 100m, 0m, "No presoak. Sources disagree on density (10.5-41 g); trial before scaling."),
        new("tpl-mg-cress", "Cress (garden)", "", "microgreens", "Halim / Chandrashoor", "Cress (garden) starter", "1020_shallow", "coco_coir", 20m, 0m, 3m, 7m, 228m, null, null, "Cress (garden) (100 g)", "mg-cress", 100m, 0m, "Mucilaginous—no soak (BF says mold-prone). Mold-prone (BF). No presoak."),
        new("tpl-mg-fenugreek", "Fenugreek", "", "microgreens", "Methi", "Fenugreek starter", "1020_shallow", "coco_coir", 24m, 4m, 4m, 6m, 250m, null, null, "Fenugreek (100 g)", "mg-fenugreek", 100m, 0m, "India-relevant. BF no soak; DL soak 6-8 h; bitter if grown long."),
        new("tpl-mg-wheatgrass", "Wheatgrass", "", "microgreens", "Gehun ghaas", "Wheatgrass starter", "1020_shallow", "coco_coir", 325m, 8m, 3m, 7m, 350m, null, null, "Wheatgrass (100 g)", "mg-wheatgrass", 100m, 0m, "Usually juiced; BF density 450 g vs DL 200 g. Mold-prone (BF). 2nd harvest possible (BF)."),
        new("tpl-mg-corn", "Corn shoots", "", "microgreens", "Makka", "Corn shoots starter", "1020_shallow", "coco_coir", 225m, 8m, 6m, 2m, 400m, null, null, "Corn shoots (200 g)", "mg-corn", 200m, 0m, "Grown fully dark for yellow, sweet shoots. Mold-prone (BF)."),
        new("tpl-mg-nasturtium", "Nasturtium", "", "microgreens", "Empress of India, Alaska", "Nasturtium starter", "1020_shallow", "coco_coir", 168m, 10m, 4m, 11m, 220m, null, null, "Nasturtium (100 g)", "mg-nasturtium", 100m, 0m, "Large seed; soak; peppery. Mold-prone (BF). 2nd harvest possible (BF)."),
        new("tpl-mg-buckwheat", "Buckwheat", "", "microgreens", "Kuttu", "Buckwheat starter", "1020_shallow", "coco_coir", 68m, 6m, 4m, 6m, 300m, null, null, "Buckwheat (100 g)", "mg-buckwheat", 100m, 0m, "Soak; BF 100 g vs DL 36 g. Sources disagree on density (36-100 g); trial before scaling."),
        new("tpl-mg-celery", "Celery", "", "microgreens", "Ajmoda", "Celery starter", "1020_shallow", "coco_coir", 18m, 0m, 4m, 13m, 1m, null, null, "Celery (100 g)", "mg-celery", 100m, 0m, "Only BF data; slow. Mold-prone (BF). Humidity dome suggested (BF). No presoak. Gram yield was not in the sources, so the recipe uses 1 g until you set it."),
        new("tpl-mg-chia", "Chia", "Salvia hispanica", "microgreens", "Standard", "Chia starter", "1020_shallow", "coco_coir", 12m, 0m, 2m, 9m, 1m, null, null, "Chia (100 g)", "mg-chia", 100m, 0m, "Mucilaginous—do not soak; best on soil/mat. No presoak. Gram yield was not in the sources, so the recipe uses 1 g until you set it."),
        new("tpl-mg-onion", "Onion / Leek / Chives (allium)", "", "microgreens", "Pyaz, Hara pyaz", "Onion / Leek / Chives (allium) starter", "1020_shallow", "coco_coir", 35m, 0m, 5m, 13m, 170m, null, null, "Onion / Leek / Chives (allium) (100 g)", "mg-onion", 100m, 0m, "Slow; seed hulls stick; BF lumps onion/chives/leek. Humidity dome suggested (BF). 2nd harvest possible (BF). No presoak."),
        new("tpl-mg-shiso", "Shiso / Perilla", "", "microgreens", "Britton, red/green", "Shiso / Perilla starter", "1020_shallow", "coco_coir", 12m, 0m, 2m, 16m, 184m, null, null, "Shiso / Perilla (100 g)", "mg-shiso", 100m, 0m, "Slow; mold-prone (BF). Mold-prone (BF). Humidity dome suggested (BF). No presoak."),
        new("tpl-mg-sorrel", "Sorrel (red-veined)", "", "microgreens", "Standard", "Sorrel (red-veined) starter", "1020_shallow", "coco_coir", 3m, 0m, 7m, 15m, 182m, null, null, "Sorrel (red-veined) (100 g)", "mg-sorrel", 100m, 0m, "Very low density (3 g); slow; high value garnish. Humidity dome suggested (BF). No presoak."),
        new("tpl-mg-carrot", "Carrot", "", "microgreens", "Gajar", "Carrot starter", "1020_shallow", "coco_coir", 22m, 0m, 6m, 11m, 150m, null, null, "Carrot (100 g)", "mg-carrot", 100m, 0m, "Slow, low yield. Mold-prone (BF). Humidity dome suggested (BF). No presoak."),
        new("tpl-mg-fennel", "Fennel", "", "microgreens", "Saunf", "Fennel starter", "1020_shallow", "coco_coir", 25m, 0m, 4m, 14m, 1m, null, null, "Fennel (100 g)", "mg-fennel", 100m, 0m, "Only BF data. Mold-prone (BF). No presoak. Gram yield was not in the sources, so the recipe uses 1 g until you set it."),
        new("tpl-mg-borage", "Borage", "", "microgreens", "Standard", "Borage starter", "1020_shallow", "coco_coir", 41m, 0m, 4m, 10m, 180m, null, null, "Borage (100 g)", "mg-borage", 100m, 0m, "BF 10-15 g vs DL 70 g—wide disagreement. Mold-prone (BF). No presoak. Sources disagree on density (10-70 g); trial before scaling."),
        new("tpl-mg-dill", "Dill", "", "microgreens", "Suva", "Dill starter", "1020_shallow", "coco_coir", 22m, 0m, 4m, 14m, 150m, null, null, "Dill (100 g)", "mg-dill", 100m, 0m, "Slow. No presoak."),
        new("tpl-mg-parsley", "Parsley", "", "microgreens", "Standard", "Parsley starter", "1020_shallow", "coco_coir", 16m, 0m, 7m, 13m, 150m, null, null, "Parsley (100 g)", "mg-parsley", 100m, 0m, "Slow germination. Mold-prone (BF). Humidity dome suggested (BF). No presoak."),
        new("tpl-mg-turnip", "Turnip", "", "microgreens", "Shalgam", "Turnip starter", "1020_shallow", "coco_coir", 25m, 0m, 4m, 6m, 280m, null, null, "Turnip (100 g)", "mg-turnip", 100m, 0m, "Only DL data. No presoak."),
        new("tpl-mg-mung", "Mung bean shoots", "", "microgreens", "Moong", "Mung bean shoots starter", "1020_shallow", "coco_coir", 200m, 12m, 4m, 4m, 350m, null, null, "Mung bean shoots (100 g)", "mg-mung", 100m, 0m, "India-relevant; only DL data among sources used. Often grown as sprouts instead."),
        new("tpl-mg-spinach", "Spinach", "", "microgreens", "Palak", "Spinach starter", "1020_shallow", "coco_coir", 66m, 8m, 7m, 6m, 240m, null, null, "Spinach (100 g)", "mg-spinach", 100m, 0m, "Only DL data; notoriously slow/uneven."),
        new("tpl-mg-lentil", "Lentil shoots", "", "microgreens", "Masoor", "Lentil shoots starter", "1020_shallow", "coco_coir", 150m, 10m, 3m, 7m, 320m, null, null, "Lentil shoots (100 g)", "mg-lentil", 100m, 0m, "Only DL data."),
        new("tpl-mg-chickpea", "Chickpea shoots", "", "microgreens", "Chana", "Chickpea shoots starter", "1020_shallow", "coco_coir", 250m, 12m, 4m, 4m, 380m, null, null, "Chickpea shoots (100 g)", "mg-chickpea", 100m, 0m, "Only DL data."),
        new("tpl-mg-watercress", "Watercress", "", "microgreens", "Standard", "Watercress starter", "1020_shallow", "coco_coir", 3m, 0m, 4m, 9m, 200m, null, null, "Watercress (100 g)", "mg-watercress", 100m, 0m, "Only DL data. No presoak."),
        new("tpl-mush-oyster", "Oyster mushroom (grey/blue/pearl)", "Pleurotus ostreatus", "mushrooms", "Dhingri", "Oyster mushroom (grey/blue/pearl) starter", "custom", "substrate_block", 1m, 0m, 17m, 6m, 1m, 15.5m, 90m, "Oyster mushroom (grey/blue/pearl) (250 g)", "mush-oyster", 250m, 0m, "Straw 14-28 d / sawdust 10-20 d colonisation (FA); 10-14 d (MY); 14-21 d (MG). BE range blends MY (75-100%+) and FA summary. Seed weight was not in the sources, so the recipe uses 1 g as a placeholder. Gram yield was not in the sources, so the recipe uses 1 g until you set it."),
        new("tpl-mush-pink-oyster", "Pink oyster", "Pleurotus djamor", "mushrooms", "Standard", "Pink oyster starter", "custom", "substrate_block", 1m, 0m, 12m, 5m, 1m, 24m, 90m, "Pink oyster (250 g)", "mush-pink-oyster", 250m, 0m, "Warm-weather species—suits Indian summers (fruiting 18-30 °C per MY). Seed weight was not in the sources, so the recipe uses 1 g as a placeholder. Gram yield was not in the sources, so the recipe uses 1 g until you set it."),
        new("tpl-mush-lions-mane", "Lion's mane", "Hericium erinaceus", "mushrooms", "Standard", "Lion's mane starter", "custom", "substrate_block", 1m, 0m, 18m, 15m, 1m, 21m, 92.5m, "Lion's mane (250 g)", "mush-lions-mane", 250m, 0m, "BE sources disagree: MY 50-75%, MW 25-35%; default 35% (conservative). Pin 5-10 d + mature 7-10 d (MG). MW: ~55 d cycle. Seed weight was not in the sources, so the recipe uses 1 g as a placeholder. Gram yield was not in the sources, so the recipe uses 1 g until you set it."),
        new("tpl-mush-shiitake", "Shiitake (sawdust block)", "Lentinula edodes", "mushrooms", "Standard", "Shiitake (sawdust block) starter", "custom", "substrate_block", 1m, 0m, 80m, 15m, 1m, 15.5m, 85m, "Shiitake (sawdust block) (250 g)", "mush-shiitake", 250m, 0m, "Colonisation 42-84 d + 4-5 wk browning (FA); 60-120 d total (MW). Needs cold shock 5-10 °C (MW). BE: MY 75-125% (total), MW 25-30% (per flush?) — very inconsistent; default 60% total over 3 flushes is a judgment call, verify. Seed weight was not in the sources, so the recipe uses 1 g as a placeholder. Gram yield was not in the sources, so the recipe uses 1 g until you set it."),
        new("tpl-mush-button", "White button mushroom", "Agaricus bisporus", "mushrooms", "Standard", "White button mushroom starter", "custom", "substrate_block", 1m, 0m, 40m, 4m, 1m, 16m, 85m, "White button mushroom (250 g)", "mush-button", 250m, 0m, "Stages: compost 16-30 d (indoor 10-12 d) → spawn run 12-14 d → case run ~7 d → venting/pinning 3-7 d → pin to button 3-4 d → cropping. Yield usually expressed per kg compost, not BE (value not captured). 60-day room cycle (DMR). Seed weight was not in the sources, so the recipe uses 1 g as a placeholder. Gram yield was not in the sources, so the recipe uses 1 g until you set it."),
        new("tpl-herb-basil", "Basil (sweet)", "", "herbs", "Sweet", "Basil (sweet) starter", "custom", "coco_coir", 1m, 0m, 14m, 24m, 1m, null, null, "Basil (sweet) (50 g)", "herb-basil", 50m, 0m, "Pinch above 2nd node; replace after 3-4 months (RF). Seed weight was not in the sources, so the recipe uses 1 g as a placeholder. Gram yield was not in the sources, so the recipe uses 1 g until you set it."),
        new("tpl-herb-mint", "Mint", "", "herbs", "Pudina", "Mint starter", "custom", "coco_coir", 1m, 0m, 10m, 28m, 1m, null, null, "Mint (50 g)", "herb-mint", 50m, 0m, "Days counted from cutting, not seed. Seed weight was not in the sources, so the recipe uses 1 g as a placeholder. Gram yield was not in the sources, so the recipe uses 1 g until you set it."),
        new("tpl-herb-coriander", "Coriander / Cilantro (leaf)", "", "herbs", "Dhania", "Coriander / Cilantro (leaf) starter", "custom", "coco_coir", 1m, 0m, 10m, 30m, 1m, null, null, "Coriander / Cilantro (leaf) (50 g)", "herb-coriander", 50m, 0m, "Bolts in heat; cool temps (TL 10-21 °C). Sources disagree on days (HP 25-35 vs TL 50-55). Seed weight was not in the sources, so the recipe uses 1 g as a placeholder. Gram yield was not in the sources, so the recipe uses 1 g until you set it."),
        new("tpl-herb-parsley", "Parsley plants", "", "herbs", "Standard", "Parsley plants starter", "custom", "coco_coir", 1m, 0m, 21m, 29m, 1m, null, null, "Parsley plants (50 g)", "herb-parsley", 50m, 0m, "HP 40-50 d vs TL 70-90 d. Seed weight was not in the sources, so the recipe uses 1 g as a placeholder. Gram yield was not in the sources, so the recipe uses 1 g until you set it."),
        new("tpl-herb-dill", "Dill plants", "", "herbs", "Suva", "Dill plants starter", "custom", "coco_coir", 1m, 0m, 10m, 30m, 1m, null, null, "Dill plants (50 g)", "herb-dill", 50m, 0m, "Repeat interval not found in sources; often treated as single/limited harvest. Seed weight was not in the sources, so the recipe uses 1 g as a placeholder. Gram yield was not in the sources, so the recipe uses 1 g until you set it."),
        new("tpl-herb-thyme", "Thyme", "", "herbs", "Standard", "Thyme starter", "custom", "coco_coir", 1m, 0m, 21m, 28m, 1m, null, null, "Thyme (50 g)", "herb-thyme", 50m, 0m, "Slow; repeat interval unknown in sources. Seed weight was not in the sources, so the recipe uses 1 g as a placeholder. Gram yield was not in the sources, so the recipe uses 1 g until you set it."),
        new("tpl-flower-nasturtium", "Nasturtium blooms", "Tropaeolum majus", "edible_flowers", "Standard", "Nasturtium blooms starter", "custom", "soil", 1m, 0m, 0m, 50m, 1m, null, null, "Nasturtium blooms (30 g)", "flower-nasturtium", 30m, 0m, "Edible leaves too (JF). Seed weight was not in the sources, so the recipe uses 1 g as a placeholder. Gram yield was not in the sources, so the recipe uses 1 g until you set it."),
        new("tpl-flower-viola", "Viola", "Viola tricolor", "edible_flowers", "Viola tricolor / Johnny-jump-up", "Viola starter", "custom", "soil", 1m, 0m, 0m, 70m, 1m, null, null, "Viola (30 g)", "flower-viola", 30m, 0m, "Cool season; not all Viola species edible (CSU). Seed weight was not in the sources, so the recipe uses 1 g as a placeholder. Gram yield was not in the sources, so the recipe uses 1 g until you set it."),
        new("tpl-flower-pansy", "Pansy", "Viola × wittrockiana", "edible_flowers", "Standard", "Pansy starter", "custom", "soil", 1m, 0m, 0m, 70m, 1m, null, null, "Pansy (30 g)", "flower-pansy", 30m, 0m, "Data shared with viola (PA groups them). Seed weight was not in the sources, so the recipe uses 1 g as a placeholder. Gram yield was not in the sources, so the recipe uses 1 g until you set it."),
        new("tpl-flower-borage", "Borage blooms", "Borago officinalis", "edible_flowers", "Standard", "Borage blooms starter", "custom", "soil", 1m, 0m, 0m, 55m, 1m, null, null, "Borage blooms (30 g)", "flower-borage", 30m, 0m, "Self-seeds; cucumber flavour. Seed weight was not in the sources, so the recipe uses 1 g as a placeholder. Gram yield was not in the sources, so the recipe uses 1 g until you set it."),
        new("tpl-flower-calendula", "Calendula", "Calendula officinalis", "edible_flowers", "Pot marigold", "Calendula starter", "custom", "soil", 1m, 0m, 0m, 52m, 1m, null, null, "Calendula (30 g)", "flower-calendula", 30m, 0m, "Not the same as Tagetes marigold (genda). Seed weight was not in the sources, so the recipe uses 1 g as a placeholder. Gram yield was not in the sources, so the recipe uses 1 g until you set it."),

    ];

    public static readonly IReadOnlyDictionary<string, StarterTemplate> ById =
        All.ToDictionary(template => template.Id);
}
