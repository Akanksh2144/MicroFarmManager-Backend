using System.Text.Json;
using MicroFarmManager.Api.Integrations;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// What a product may look like, checked before anything is written. Every message says how
/// to fix the field it sits beside, because the panel shows it there.
/// </summary>
public static class ProductGroupRules
{
    public const int MaxSizes = 100;
    public const int MaxImages = 20;
    public const int MaxOptions = 3;
    public const int MaxGoesWith = 8;
    private const int MaxCategories = 20;
    private const int MaxOptionLength = 40;
    internal const string OfferNotBelowPrice = "The offer price has to be below the price.";
    internal const string PriceAboveMrp = "The price can't be above the MRP.";

    private const decimal MaxPrice = 9_999_999.99m;
    internal const int MaxUnits = 1_000_000;

    /// <summary>The same for a loose size: 100,000 kg, counted in grams.</summary>
    internal const int MaxLooseUnits = 100_000_000;

    public const string InPacks = "none";

    public static readonly string[] Allergens = ["gluten", "crustaceans", "milk", "egg", "fish", "nuts", "soy", "sulphites"];

    private static readonly string[] VegMarks = ["veg", "non_veg", "vegan"];

    /// <summary>Checks a product and tidies what was typed. Keys are field names, such as <c>Sizes[1].UnitPrice</c>.</summary>
    public static Dictionary<string, string[]> Check(ProductGroupWrite request, out ProductDraft draft)
    {
        var errors = new Dictionary<string, string[]>();
        void Add(string field, string message) => errors.TryAdd(field, [message]);

        var name = EndpointHelpers.TrimOrNull(request.Name);
        if (name is null)
        {
            Add(nameof(request.Name), "Add a name.");
        }
        else if (name.Length > 150)
        {
            Add(nameof(request.Name), "Keep the name to 150 characters.");
        }

        var description = EndpointHelpers.TrimOrNull(request.Description);
        string? descriptionBody = null;
        if (request.DescriptionBody is { ValueKind: not JsonValueKind.Null } body)
        {
            // The words always come from the formatted text, so the two can't disagree.
            if (FormattedText.Read(body, out descriptionBody, out description) is { } bodyError)
            {
                Add(nameof(request.Description), bodyError);
            }
        }

        if (description?.Length > 10_000 || descriptionBody?.Length > FormattedText.MaxLength)
        {
            Add(nameof(request.Description), "Keep the description to 10,000 characters.");
        }

        var status = EndpointHelpers.TrimOrNull(request.Status)?.ToLowerInvariant();
        if (status is not (null or "on_sale" or "hidden"))
        {
            Add(nameof(request.Status), "Choose on sale or hidden.");
        }

        if (request.TaxRatePercent is { } rate && !IsRate(rate))
        {
            Add(nameof(request.TaxRatePercent), "Enter a GST rate from 0 to 100.");
        }

        if (!ZohoBooksSync.TryHsn(request.HsnSacCode, out var hsn))
        {
            Add(nameof(request.HsnSacCode), "An HSN code has 4 to 8 digits.");
        }

        var origin = EndpointHelpers.TrimOrNull(request.OriginCountry)?.ToUpperInvariant();
        if (origin is not null && !(origin.Length == 2 && origin.All(char.IsAsciiLetterUpper)))
        {
            Add(nameof(request.OriginCountry), "Choose a country.");
        }

        var makerName = EndpointHelpers.TrimOrNull(request.MakerName);
        if (makerName?.Length > 150)
        {
            Add(nameof(request.MakerName), "Keep the maker's name to 150 characters.");
        }

        var makerAddress = EndpointHelpers.TrimOrNull(request.MakerAddress);
        if (makerAddress?.Length > 300)
        {
            Add(nameof(request.MakerAddress), "Keep the address to 300 characters.");
        }

        if (request.ShelfLifeDays is <= 0 or > short.MaxValue)
        {
            Add(nameof(request.ShelfLifeDays), "Enter the shelf life in days, 1 or more.");
        }

        var productType = EndpointHelpers.TrimOrNull(request.ProductType)?.ToLowerInvariant();
        if (productType is not null && !ProductEndpoints.ProductTypes.Contains(productType))
        {
            Add(nameof(request.ProductType), "Choose what this product is.");
        }

        if (request.BlendItems is { Count: > 0 } blend && ProductEndpoints.ValidateBlend(blend) is { } blendError)
        {
            Add(nameof(request.BlendItems), blendError);
        }

        if (ProductEndpoints.ValidateImages(request.Images?.Select(i => new ProductImageInput(i.PublicUrl, i.StoragePath, i.AltText)).ToList()) is { } imageError)
        {
            Add(nameof(request.Images), imageError);
        }

        if (ProductEndpoints.ValidateFacts(request.Facts) is { } factError)
        {
            Add(nameof(request.Facts), factError);
        }

        if (ProductEndpoints.ValidateDetailSections(request.DetailSections) is { } sectionError)
        {
            Add(nameof(request.DetailSections), sectionError);
        }

        var looseUnit = EndpointHelpers.TrimOrNull(request.LooseUnit)?.ToLowerInvariant();
        if (looseUnit is not (null or "g" or "ml" or InPacks))
        {
            Add(nameof(request.LooseUnit), "Choose packs, weight or litres.");
        }

        var categories = request.CategoryIds?.Distinct().ToArray();
        if (categories?.Length > MaxCategories)
        {
            Add(nameof(request.CategoryIds), $"A product can be in {MaxCategories} categories at most.");
        }

        var optionNames = CheckOptionNames(request.OptionNames, Add);
        var extras = CheckExtras(request.Extras, status, Add);
        // One that goes on sale by itself needs its price now, because nobody is there to add it.
        var sizes = CheckSizes(request.Sizes, optionNames.Length, status != "hidden" || extras?.GoesOnSaleAt is not null, request.PriceIncludesTax ?? true, looseUnit is "g" or "ml" ? looseUnit : null, Add);
        var food = CheckFood(request.Food, sizes, Add);

        draft = new ProductDraft(name ?? string.Empty, description, descriptionBody, status, optionNames, hsn, origin, makerName, makerAddress, productType, categories, food, sizes)
        {
            LooseUnit = looseUnit,
            Extras = extras,
        };
        return errors;
    }

    private static ProductExtrasWrite? CheckExtras(ProductExtrasWrite? extras, string? status, Action<string, string> add)
    {
        if (extras is null)
        {
            return null;
        }

        void Add(string field, string message) => add($"{nameof(ProductGroupWrite.Extras)}.{field}", message);

        if (extras.MaxPerOrder is < 1 or > 999)
        {
            Add(nameof(extras.MaxPerOrder), "Enter a number from 1 to 999, or leave it empty.");
        }

        var title = EndpointHelpers.TrimOrNull(extras.ListingTitle);
        if (title?.Length > 150)
        {
            Add(nameof(extras.ListingTitle), "Keep the title to 150 characters.");
        }

        var text = EndpointHelpers.TrimOrNull(extras.ListingText);
        if (text?.Length > 500)
        {
            Add(nameof(extras.ListingText), "Keep the text to 500 characters.");
        }

        var goesWith = extras.GoesWith?.Distinct().ToArray() ?? [];
        if (goesWith.Length > MaxGoesWith)
        {
            Add(nameof(extras.GoesWith), $"Pick {MaxGoesWith} products at most.");
        }

        return extras with
        {
            GoesOnSaleAt = status == "hidden" && extras.GoesOnSaleAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Unspecified) : null,
            ListingTitle = title,
            ListingText = text,
            WebAddress = extras.WebAddress?.Trim(),
            GoesWith = goesWith,
        };
    }

    /// <summary>What a loose size is priced per.</summary>
    internal static string PerWord(string looseUnit) => looseUnit == "g" ? "kg" : "litre";

    public static bool IsRate(decimal rate) => rate is >= 0 and <= 100 && decimal.Round(rate, 2) == rate;

    /// <summary>A barcode as it's kept, without the spaces printed between its digits. Null when there is none, or when it's too long.</summary>
    internal static string? ReadBarcode(string? text, out string? problem)
    {
        var barcode = EndpointHelpers.TrimOrNull(text)?.Replace(" ", "", StringComparison.Ordinal);
        problem = barcode?.Length > 100 ? "Keep the barcode to 100 characters." : null;
        return problem is null ? barcode : null;
    }

    private static string[] CheckOptionNames(IReadOnlyList<string>? names, Action<string, string> add)
    {
        var tidy = names?.Select(n => n?.Trim() ?? string.Empty).ToArray() ?? [];
        if (tidy.Length > MaxOptions)
        {
            add("OptionNames", "A product can differ in 3 ways at most, such as size and colour.");
            return tidy[..MaxOptions];
        }

        for (var i = 0; i < tidy.Length; i++)
        {
            if (tidy[i].Length == 0)
            {
                add($"OptionNames[{i}]", "Name this option, such as Pack size or Colour.");
            }
            else if (tidy[i].Length > MaxOptionLength)
            {
                add($"OptionNames[{i}]", $"Keep it to {MaxOptionLength} characters.");
            }
            else if (tidy.Take(i).Contains(tidy[i], StringComparer.OrdinalIgnoreCase))
            {
                add($"OptionNames[{i}]", $"{tidy[i]} is already an option. Pick another name.");
            }
        }

        return tidy;
    }

    /// <summary>What's wrong with an offer. A product's own page and a change to many products both ask here.</summary>
    internal static string? PriceProblem(decimal? price, bool mustHave) => price switch
    {
        < 0 or > MaxPrice => "Enter a price in rupees, such as 299.",
        null or 0 when mustHave => "Add a price.",
        null => "Enter a price in rupees, such as 299.",
        _ => null,
    };

    internal static string? MrpProblem(decimal? mrp) =>
        mrp is <= 0 or > MaxPrice ? "Enter the MRP printed on the pack, or leave it empty." : null;

    internal static IEnumerable<(string Field, string Message)> OfferProblems(decimal price, decimal? offer, DateOnly? starts, DateOnly? ends)
    {
        if (offer <= 0)
        {
            yield return (nameof(ProductSizeWrite.SalePrice), "Enter an offer price above 0.");
        }
        else if (offer >= price)
        {
            yield return (nameof(ProductSizeWrite.SalePrice), OfferNotBelowPrice);
        }

        if (offer is null && (starts is not null || ends is not null))
        {
            yield return (nameof(ProductSizeWrite.SalePrice), "Add the offer price.");
        }
        else if (ends < starts)
        {
            yield return (nameof(ProductSizeWrite.SaleEndsOn), "The offer ends before it starts.");
        }
    }

    private static List<SizeDraft> CheckSizes(
        IReadOnlyList<ProductSizeWrite>? sizes, int optionCount, bool needsPrice, bool includesTax, string? looseUnit, Action<string, string> add)
    {
        var drafts = new List<SizeDraft>();
        if (sizes is not { Count: > 0 })
        {
            add("Sizes", "Add a price.");
            return drafts;
        }

        if (sizes.Count > MaxSizes)
        {
            add("Sizes", $"A product can have {MaxSizes} sizes and colours at most.");
            return drafts;
        }

        if (optionCount == 0 && sizes.Count > 1)
        {
            add("OptionNames", "Say what the sizes differ by, such as Pack size.");
            return drafts;
        }

        var combinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skus = new HashSet<string>(StringComparer.Ordinal);
        var barcodes = new HashSet<string>(StringComparer.Ordinal);
        var ids = new HashSet<Guid>();
        for (var i = 0; i < sizes.Count; i++)
        {
            var size = sizes[i];
            void Add(string field, string message) => add($"Sizes[{i}].{field}", message);

            var options = size.Options?.Select(o => o?.Trim() ?? string.Empty).ToArray() ?? [];
            if (options.Length != optionCount || options.Any(o => o.Length == 0))
            {
                Add(nameof(size.Options), "Fill in every option for this size.");
                options = new string[optionCount];
            }
            else if (options.Any(o => o.Length > MaxOptionLength))
            {
                Add(nameof(size.Options), $"Keep each option to {MaxOptionLength} characters.");
            }
            else if (!combinations.Add(string.Join('\u001f', options)))
            {
                Add(nameof(size.Options), $"{string.Join(", ", options)} is here twice. Remove one.");
            }

            if (size.Id is { } id && !ids.Add(id))
            {
                Add(nameof(size.Id), "This size was sent twice.");
            }

            var sku = EndpointHelpers.TrimOrNull(size.Sku);
            if (sku is not null)
            {
                sku = EndpointHelpers.ToCode(sku);
                if (!EndpointHelpers.IsValidCode(sku))
                {
                    Add(nameof(size.Sku), "Use 2 to 50 letters, numbers, hyphens or underscores.");
                }
                else if (!skus.Add(sku))
                {
                    Add(nameof(size.Sku), "Another size here has the same SKU.");
                }
            }

            var barcode = ReadBarcode(size.Barcode, out var barcodeProblem);
            if (barcodeProblem is not null)
            {
                Add(nameof(size.Barcode), barcodeProblem);
            }
            else if (barcode is not null && !barcodes.Add(barcode))
            {
                Add(nameof(size.Barcode), "Another size here has the same barcode.");
            }

            var price = size.UnitPrice ?? 0;
            var mrp = size.Mrp;
            if (PriceProblem(price, needsPrice) is { } wrongPrice)
            {
                Add(nameof(size.UnitPrice), wrongPrice);
            }

            if (MrpProblem(mrp) is { } wrongMrp)
            {
                Add(nameof(size.Mrp), wrongMrp);
            }
            else if (includesTax && mrp is not null && price > mrp)
            {
                Add(nameof(size.UnitPrice), PriceAboveMrp);
            }

            foreach (var (field, message) in OfferProblems(price, size.SalePrice, size.SaleStartsOn, size.SaleEndsOn))
            {
                Add(field, message);
            }

            var (amount, unit, packs) = (size.NetAmount, EndpointHelpers.TrimOrNull(size.NetUnit)?.ToLowerInvariant(), size.PackCount ?? 1);
            if (amount is null && unit is null)
            {
                // "500 g" already says how much is in it, so nobody has to type it again.
                foreach (var option in options)
                {
                    if (ProductAmounts.TryRead(option, out var readAmount, out var readUnit, out var readPacks))
                    {
                        (amount, unit, packs) = (readAmount, readUnit, readPacks);
                        break;
                    }
                }
            }

            if (amount is <= 0 or >= 10_000_000)
            {
                Add(nameof(size.NetAmount), "Enter how much is in one pack, such as 500.");
            }
            else if (amount is not null && !ProductAmounts.Units.Contains(unit))
            {
                Add(nameof(size.NetUnit), "Choose g, kg, ml, litres or pieces.");
            }
            else if (amount is null && unit is not null)
            {
                unit = null;
            }

            if (packs is < 1 or > 999)
            {
                Add(nameof(size.PackCount), "Enter 1 to 999 packs.");
            }

            if (size.ParcelWeightGrams is <= 0 or > 1_000_000)
            {
                Add(nameof(size.ParcelWeightGrams), "Enter the parcel weight in grams, such as 600.");
            }

            if (size.UnitCost is < 0 or > MaxPrice)
            {
                Add(nameof(size.UnitCost), looseUnit is null ? "Enter what one costs you, such as 180." : $"Enter what one {PerWord(looseUnit)} costs you, such as 180.");
            }

            if (size.OpeningStock < 0 || size.OpeningStock > (looseUnit is null ? MaxUnits : MaxLooseUnits))
            {
                Add(nameof(size.OpeningStock), looseUnit is null
                    ? "Enter how many you have, from 0 to 1,000,000."
                    : $"Enter how much you have, from 0 to 100,000 {(looseUnit == "g" ? "kg" : "litres")}.");
            }

            drafts.Add(new SizeDraft(
                size.Id,
                options.ElementAtOrDefault(0),
                options.ElementAtOrDefault(1),
                options.ElementAtOrDefault(2),
                sku,
                barcode,
                OrderAmounts.Money(price),
                mrp is { } m ? OrderAmounts.Money(m) : null,
                size.SalePrice is { } o ? OrderAmounts.Money(o) : null,
                size.SaleStartsOn,
                size.SaleEndsOn,
                size.SoldOut ?? false,
                size.SoldOut == true ? size.BackOn : null,
                amount,
                amount is null ? null : unit,
                (short)Math.Clamp(packs, 1, 999),
                size.ParcelWeightGrams)
            {
                UnitCost = size.UnitCost is { } cost ? OrderAmounts.Money(cost) : null,
                OpeningStock = size.OpeningStock,
            });
        }

        return drafts;
    }

    private static ProductFoodDetails? CheckFood(ProductFoodDetails? food, List<SizeDraft> sizes, Action<string, string> add)
    {
        if (food is null)
        {
            return null;
        }

        void Add(string field, string message) => add($"Food.{field}", message);

        var veg = EndpointHelpers.TrimOrNull(food.VegMark)?.ToLowerInvariant();
        if (veg is not null && !VegMarks.Contains(veg))
        {
            Add(nameof(food.VegMark), "Choose veg, non-veg or vegan.");
        }

        var ingredients = EndpointHelpers.TrimOrNull(food.Ingredients);
        if (ingredients?.Length > 4000)
        {
            Add(nameof(food.Ingredients), "Keep the ingredients to 4,000 characters.");
        }

        var storage = EndpointHelpers.TrimOrNull(food.StorageNote);
        if (storage?.Length > 200)
        {
            Add(nameof(food.StorageNote), "Keep this to 200 characters.");
        }

        if (food.Allergens?.Any(a => !Allergens.Contains(a)) == true)
        {
            Add(nameof(food.Allergens), "Pick allergens from the list.");
        }

        if (food.MayContain?.Any(a => !Allergens.Contains(a)) == true)
        {
            Add(nameof(food.MayContain), "Pick allergens from the list.");
        }

        if (food.EnergyKcal is < 0 or > 900)
        {
            Add(nameof(food.EnergyKcal), "Enter 0 to 900 kcal for each 100.");
        }

        foreach (var (field, grams) in new[]
        {
            (nameof(food.ProteinG), food.ProteinG), (nameof(food.CarbohydrateG), food.CarbohydrateG),
            (nameof(food.TotalSugarsG), food.TotalSugarsG), (nameof(food.AddedSugarsG), food.AddedSugarsG),
            (nameof(food.TotalFatG), food.TotalFatG), (nameof(food.SaturatedFatG), food.SaturatedFatG),
            (nameof(food.TransFatG), food.TransFatG),
        })
        {
            if (grams is < 0 or > 100)
            {
                Add(field, "Enter 0 to 100 g for each 100.");
            }
        }

        foreach (var (field, milligrams) in new[] { (nameof(food.CholesterolMg), food.CholesterolMg), (nameof(food.SodiumMg), food.SodiumMg) })
        {
            if (milligrams is < 0 or > 100_000)
            {
                Add(field, "Enter 0 to 100,000 mg for each 100.");
            }
        }

        if (food.ServingSize is <= 0 or > 99_999)
        {
            Add(nameof(food.ServingSize), "Enter the serving size, such as 20.");
        }

        var basis = EndpointHelpers.TrimOrNull(food.NutritionBasis)?.ToLowerInvariant();
        if (basis is not (null or "100g" or "100ml"))
        {
            Add(nameof(food.NutritionBasis), "Choose 100 g or 100 ml.");
        }

        return food with
        {
            VegMark = veg,
            Ingredients = ingredients,
            StorageNote = storage,
            Allergens = food.Allergens?.Distinct().ToArray(),
            MayContain = food.MayContain?.Distinct().ToArray(),
            // A drink's label counts for each 100 ml, everything else for each 100 g.
            NutritionBasis = basis ?? (sizes.FirstOrDefault()?.NetUnit is "ml" or "l" ? "100ml" : "100g"),
        };
    }
}

/// <summary>
/// One whole product, saved together or not at all. Leaving out Images, Facts, DetailSections,
/// CategoryIds, Food, BlendItems or Extras keeps what is there. Everything else left out is emptied.
/// </summary>
public sealed record ProductGroupWrite
{
    public string? Name { get; init; }
    public string? Description { get; init; }

    /// <summary>
    /// The description with its formatting, as a TipTap document. Description is then made from it. Left out:
    /// the formatting stays while Description is the same words, and goes when it isn't.
    /// </summary>
    public JsonElement? DescriptionBody { get; init; }

    /// <summary>on_sale or hidden. Left out: on sale for a new product, unchanged for an old one.</summary>
    public string? Status { get; init; }

    /// <summary>
    /// g or ml when it's sold loose, by weight or volume: every count of it is then in that unit, and its prices and
    /// cost are per kg or per litre. none when it's sold in packs. Left out: packs for a new product, unchanged for an
    /// old one. It can't change once the product was sold or counted. A loose product is only sold at the counter, so it
    /// has no MRP, barcode or parcel weight.
    /// </summary>
    public string? LooseUnit { get; init; }

    /// <summary>What its sizes differ by, in order. Empty when it has only one.</summary>
    public IReadOnlyList<string>? OptionNames { get; init; }
    public bool? PublishShiso { get; init; }
    public bool? PublishBranded { get; init; }

    /// <summary>Its own GST rate. Null uses the brand's.</summary>
    public decimal? TaxRatePercent { get; init; }
    public string? HsnSacCode { get; init; }

    /// <summary>Whether GST is inside the prices. True unless told otherwise.</summary>
    public bool? PriceIncludesTax { get; init; }
    public string? OriginCountry { get; init; }
    public string? MakerName { get; init; }
    public string? MakerAddress { get; init; }
    public int? ShelfLifeDays { get; init; }

    /// <summary>For growers. Everyone else leaves it out. It can't change later.</summary>
    public string? ProductType { get; init; }
    public Guid? CropId { get; init; }
    public IReadOnlyList<ProductBlendItem>? BlendItems { get; init; }
    public IReadOnlyList<ProductGroupImageWrite>? Images { get; init; }
    public IReadOnlyList<ProductFactInput>? Facts { get; init; }
    public IReadOnlyList<ProductDetailSectionInput>? DetailSections { get; init; }
    public IReadOnlyList<Guid>? CategoryIds { get; init; }
    public ProductFoodDetails? Food { get; init; }
    public ProductExtrasWrite? Extras { get; init; }
    public IReadOnlyList<ProductSizeWrite>? Sizes { get; init; }

    /// <summary>The version that was read. A save over a newer one is refused.</summary>
    public string? Version { get; init; }
}

public sealed record ProductSizeWrite
{
    public Guid? Id { get; init; }
    public IReadOnlyList<string>? Options { get; init; }

    /// <summary>Left out: made from the name for a new size, unchanged for an old one.</summary>
    public string? Sku { get; init; }
    public string? Barcode { get; init; }
    public decimal? UnitPrice { get; init; }
    public decimal? Mrp { get; init; }
    public decimal? SalePrice { get; init; }
    public DateOnly? SaleStartsOn { get; init; }
    public DateOnly? SaleEndsOn { get; init; }
    public bool? SoldOut { get; init; }
    public DateOnly? BackOn { get; init; }
    public decimal? NetAmount { get; init; }
    public string? NetUnit { get; init; }
    public int? PackCount { get; init; }
    public int? ParcelWeightGrams { get; init; }

    /// <summary>
    /// What one costs the brand, or what a kg or litre of it does. Left out, or sent by someone who can't open Stock: it stays as it was.
    /// 0 empties it. The import routes don't read it.
    /// </summary>
    public decimal? UnitCost { get; init; }

    /// <summary>How many there are now, in grams or millilitres when it's loose. Only for a new product; after that it's changed in Stock. Left out: not counted.</summary>
    public int? OpeningStock { get; init; }
}

/// <summary>
/// A photo. One with an option belongs to those colours or sizes, the rest to the whole product.
/// OptionValue is how older screens name just one, and is read only when OptionValues is left out.
/// </summary>
public sealed record ProductGroupImageWrite(
    Guid? Id, string PublicUrl, string StoragePath, string? AltText = null, short? OptionPosition = null, string? OptionValue = null,
    IReadOnlyList<string>? OptionValues = null)
{
    public IReadOnlyList<string> Shows() => OptionValues ?? (OptionValue is null ? [] : [OptionValue]);
}

/// <summary>What a food label has to say. Null allergens means not filled in yet, and empty means none.</summary>
public sealed record ProductFoodDetails
{
    public bool NotNeeded { get; init; }
    public string? VegMark { get; init; }
    public string? Ingredients { get; init; }
    public string[]? Allergens { get; init; }
    public string[]? MayContain { get; init; }
    public string? NutritionBasis { get; init; }
    public decimal? EnergyKcal { get; init; }
    public decimal? ProteinG { get; init; }
    public decimal? CarbohydrateG { get; init; }
    public decimal? TotalSugarsG { get; init; }
    public decimal? AddedSugarsG { get; init; }
    public decimal? TotalFatG { get; init; }
    public decimal? SaturatedFatG { get; init; }
    public decimal? TransFatG { get; init; }
    public decimal? CholesterolMg { get; init; }
    public decimal? SodiumMg { get; init; }
    public decimal? ServingSize { get; init; }
    public string? StorageNote { get; init; }

    internal bool HasNutrition() =>
        (EnergyKcal ?? ProteinG ?? CarbohydrateG ?? TotalSugarsG ?? AddedSugarsG ?? TotalFatG ?? SaturatedFatG ?? TransFatG ?? CholesterolMg ?? SodiumMg) is not null;

    internal bool IsEmpty() =>
        !NotNeeded && !HasNutrition() && VegMark is null && Ingredients is null && Allergens is null && MayContain is null
        && ServingSize is null && StorageNote is null;
}

/// <summary>A checked product, ready to write.</summary>
public sealed record ProductDraft(
    string Name,
    string? Description,
    string? DescriptionBody,
    string? Status,
    string[] OptionNames,
    string? HsnSacCode,
    string? OriginCountry,
    string? MakerName,
    string? MakerAddress,
    string? ProductType,
    Guid[]? CategoryIds,
    ProductFoodDetails? Food,
    List<SizeDraft> Sizes)
{
    /// <summary>As it was sent: g, ml, none, or null to leave it as it is.</summary>
    public string? LooseUnit { get; init; }

    /// <summary>Null leaves them as they are.</summary>
    public ProductExtrasWrite? Extras { get; init; }

    /// <summary>Leaves out what only a pack has.</summary>
    public void SellLoose()
    {
        for (var i = 0; i < Sizes.Count; i++)
        {
            Sizes[i] = Sizes[i] with { Barcode = null, Mrp = null, NetAmount = null, NetUnit = null, PackCount = 1, ParcelWeightGrams = null };
        }
    }
}

public sealed record SizeDraft(
    Guid? Id,
    string? Option1,
    string? Option2,
    string? Option3,
    string? Sku,
    string? Barcode,
    decimal UnitPrice,
    decimal? Mrp,
    decimal? SalePrice,
    DateOnly? SaleStartsOn,
    DateOnly? SaleEndsOn,
    bool SoldOut,
    DateOnly? BackOn,
    decimal? NetAmount,
    string? NetUnit,
    short PackCount,
    int? ParcelWeightGrams)
{
    public decimal? UnitCost { get; init; }
    public int? OpeningStock { get; init; }

    public string Key => KeyOf(Option1, Option2, Option3);

    public static string KeyOf(string? option1, string? option2, string? option3) =>
        $"{option1}\u001f{option2}\u001f{option3}".ToLowerInvariant();
}

public sealed record FullProductGroupListResponse(IReadOnlyList<ProductGroupResponse> Items, int Total, int Page, int PageSize);

public sealed record ProductGroupImageResponse(
    Guid Id, string PublicUrl, string StoragePath, string? AltText, int SortOrder, short? OptionPosition, string? OptionValue,
    IReadOnlyList<string> OptionValues);

public sealed record ProductGroupCategory(Guid Id, string Name);

/// <summary>One size as the panel reads it. The three counts say what hiding or removing it would touch.</summary>
public sealed record ProductSizeResponse(
    Guid Id,
    string Name,
    IReadOnlyList<string> Options,
    string Sku,
    string? Barcode,
    decimal UnitPrice,
    decimal PriceToday,
    decimal? Mrp,
    decimal? SalePrice,
    DateOnly? SaleStartsOn,
    DateOnly? SaleEndsOn,
    bool SoldOut,
    DateOnly? BackOn,
    decimal? NetAmount,
    string? NetUnit,
    short PackCount,
    string? AmountLabel,
    int? ParcelWeightGrams)
{
    /// <summary>The lowest price of the 30 days before its offer, or before today without one. Null when it had none.</summary>
    public decimal? LowestPrice30Days { get; init; }

    /// <summary>The day the offer that runs today really began. Null without one.</summary>
    public DateOnly? OfferBeganOn { get; init; }

    /// <summary>What it cost each day, from 30 days before its offer, or before today without one. Only filled in for one product.</summary>
    public IReadOnlyList<PriceStretch> PriceStretches { get; init; } = [];
    public int OpenOrders { get; init; }
    public int RepeatOrders { get; init; }
    public int UnitsInStock { get; init; }

    /// <summary>How many are left to sell, in grams or millilitres when it's loose. Null when it isn't counted.</summary>
    public int? ToSell { get; init; }

    /// <summary>It's counted and there's nothing left to sell, so shoppers see it as sold out whatever <c>SoldOut</c> says.</summary>
    public bool NoneLeft => ToSell <= 0;

    /// <summary>What one costs the brand. Only filled in for one product, and for people who can open Stock.</summary>
    public decimal? UnitCost { get; init; }

    /// <summary>The day of the delivery that <c>UnitCost</c> came from. Null when someone typed it.</summary>
    public DateOnly? CostDeliveredOn { get; init; }
}

/// <summary>Days in a row with one price, both ends included. Days it wasn't for sale are in none.</summary>
public sealed record PriceStretch(DateOnly From, DateOnly To, decimal Price);

public sealed record ProductGroupResponse(
    Guid Id,
    string Name,
    string? Description,
    string Status,
    IReadOnlyList<string> OptionNames,
    bool PublishShiso,
    bool PublishBranded,
    decimal? TaxRatePercent,
    decimal DefaultTaxRatePercent,
    string? HsnSacCode,
    bool PriceIncludesTax,
    string? OriginCountry,
    string? MakerName,
    string? MakerAddress,
    int? ShelfLifeDays,
    string ProductType,
    Guid? CropId,
    IReadOnlyList<ProductBlendItem> BlendItems,
    string Currency,
    IReadOnlyList<ProductGroupImageResponse> Images,
    IReadOnlyList<ProductFactResponse> Facts,
    IReadOnlyList<ProductDetailSectionResponse> DetailSections,
    IReadOnlyList<ProductGroupCategory> Categories,
    ProductFoodDetails? Food,
    IReadOnlyList<ProductSizeResponse> Sizes,
    DateTimeOffset UpdatedAt,
    string Version)
{
    /// <summary>g or ml when it's sold loose: prices are per kg or litre, and counts are in grams or millilitres.</summary>
    public string? LooseUnit { get; init; }

    /// <summary>It was sold or counted, so it can't switch between packs and loose any more. Only filled in for one product.</summary>
    public bool WasUsed { get; init; }

    /// <summary>The description with its formatting. Null when it is plain words.</summary>
    public JsonElement? DescriptionBody { get; init; }

    public ProductExtras Extras { get; init; } = new(null, null, null, null, "", false, []);
}

/// <summary>One row of the product list, with its sizes for when it is opened.</summary>
public sealed record ProductGroupListItem(
    Guid Id,
    string Name,
    string Status,
    string? CoverUrl,
    IReadOnlyList<string> OptionNames,
    bool PublishShiso,
    bool PublishBranded,
    decimal? TaxRatePercent,
    string? HsnSacCode,
    string Currency,
    decimal PriceFrom,
    decimal PriceTo,
    bool SoldOut,
    IReadOnlyList<ProductGroupCategory> Categories,
    IReadOnlyList<ProductSizeResponse> Sizes,
    DateTimeOffset UpdatedAt)
{
    /// <summary>g or ml when it's sold loose: prices are per kg or litre.</summary>
    public string? LooseUnit { get; init; }

    /// <summary>When a hidden one goes on sale by itself, on the clock where the brand is.</summary>
    public DateTime? GoesOnSaleAt { get; init; }

    /// <summary>How many sold in the last 30 days, in grams or millilitres when it's loose. Null for people who can't see sales.</summary>
    public int? Sold30Days { get; init; }
}

/// <summary>How many products the whole brand has, whatever the filters say.</summary>
public sealed record ProductGroupCounts(int All, int OnSale, int Hidden, int NeedsPhoto, int SoldOut)
{
    /// <summary>Null for a brand that isn't registered for GST, which needs neither a rate nor a code.</summary>
    public int? NeedsTaxRate { get; init; }
    public int? NeedsHsn { get; init; }

    public int NeedsFood { get; init; }
}

public sealed record ProductGroupListResponse(
    IReadOnlyList<ProductGroupListItem> Items, int Total, int Page, int PageSize, ProductGroupCounts Counts);

/// <summary>Marks a product, or some of its sizes, sold out or back in stock.</summary>
public sealed record ProductStockWrite(bool? SoldOut, IReadOnlyList<Guid>? SizeIds = null, DateOnly? BackOn = null);

/// <summary>One change to several products. Only what is filled in changes.</summary>
public sealed record ProductGroupChange
{
    public IReadOnlyList<Guid>? Ids { get; init; }

    /// <summary>on_sale or hidden. Either one also takes away a date it was going on sale.</summary>
    public string? Status { get; init; }

    /// <summary>Puts that date back on a hidden product. Undo uses it.</summary>
    public DateTime? GoesOnSaleAt { get; init; }
    public bool? PublishShiso { get; init; }
    public bool? PublishBranded { get; init; }
    public decimal? TaxRatePercent { get; init; }

    /// <summary>Goes back to the brand's GST rate.</summary>
    public bool UseDefaultTaxRate { get; init; }

    /// <summary>Null leaves the code as it is; an empty string clears it.</summary>
    public string? HsnSacCode { get; init; }
    public Guid? AddCategoryId { get; init; }
    public Guid? RemoveCategoryId { get; init; }

    /// <summary>Marks every size sold out, or all of them in stock.</summary>
    public bool? SoldOut { get; init; }

    /// <summary>Marks exactly these sizes sold out, each with the day it's back, and the rest in stock. Undo uses it.</summary>
    public IReadOnlyList<SoldOutSize>? SoldOutSizes { get; init; }

    /// <summary>Puts products back in a category, where they were. Undo uses it.</summary>
    public CategoryPlaces? RestoreCategory { get; init; }

    /// <summary>
    /// Puts these sizes on offer, or ends their offers. Sent on its own, without Ids, because it's about sizes.
    /// The offers on one product keep the same dates, as they do on its own page.
    /// </summary>
    public IReadOnlyList<SizeOffer>? Offers { get; init; }

    /// <summary>Changes the price and MRP of these sizes. Sent on its own, without Ids, because it's about sizes.</summary>
    public IReadOnlyList<SizePrice>? Prices { get; init; }

    /// <summary>Adds these photos after the ones each product has, in the order sent. Sent on its own, without Ids.</summary>
    public IReadOnlyList<ProductPhoto>? AddPhotos { get; init; }

    /// <summary>Takes these photos off again. Undo uses it.</summary>
    public IReadOnlyList<Guid>? RemovePhotos { get; init; }

    /// <summary>Set on what undoes a change. It only puts back what was there, so a missing price doesn't stop it.</summary>
    public bool Undo { get; init; }
}

public sealed record SoldOutSize(Guid Id, DateOnly? BackOn);

/// <summary>
/// The offer on one size, or no SalePrice to end it. No start means today. PriceSeen is the normal price the
/// offer was worked out from: if it has changed since, the size is left alone.
/// </summary>
public sealed record SizeOffer(
    Guid Id, decimal? SalePrice = null, DateOnly? SaleStartsOn = null, DateOnly? SaleEndsOn = null, decimal? PriceSeen = null);

/// <summary>
/// The new price and MRP of one size, both as they should be afterwards. The ones seen are what the new ones were
/// worked out from: if someone changed either since, the size is left alone.
/// </summary>
public sealed record SizePrice(Guid Id, decimal? Price, decimal? Mrp = null, decimal? PriceSeen = null, decimal? MrpSeen = null);

/// <summary>A stored photo and its product. With an option and its value, such as 500 g, it's only for those variants.</summary>
public sealed record ProductPhoto(Guid ProductId, string PublicUrl, string StoragePath, short? OptionPosition = null, string? OptionValue = null);

public sealed record CategoryPlaces(Guid CategoryId, IReadOnlyList<CategoryPlace>? Places);

public sealed record CategoryPlace(Guid Id, int Position);

public sealed record ProductGroupChangesRequest(IReadOnlyList<ProductGroupChange>? Changes);

/// <summary>What was left alone, and why. For prices it's one size. For offers it's one size, or the whole product when none of its sizes could change.</summary>
public sealed record ProductGroupSkipped(Guid Id, string Name, string Reason);

/// <summary>Changed counts products, Offers and Prices the sizes asked for that changed, and Photos the ones added. Send Undo back as Changes to put everything as it was.</summary>
public sealed record ProductGroupChangesResponse(
    int Changed, IReadOnlyList<ProductGroupSkipped> Skipped, IReadOnlyList<ProductGroupChange> Undo, int Offers = 0, int Prices = 0, int Photos = 0);

public sealed record DeleteProductGroupResponse(Guid Id, string Outcome);

/// <summary>A product beside this one in the list.</summary>
public sealed record ProductGroupNeighbour(Guid Id, string Name);

/// <summary>Position is null when the product itself isn't in the filtered list, such as after it got the photo it needed.</summary>
public sealed record ProductGroupNeighboursResponse(
    ProductGroupNeighbour? Previous, ProductGroupNeighbour? Next, int? Position, int Total);

/// <summary>What one size sold. A size that was taken off the product is still here if it sold.</summary>
public sealed record ProductSizeSales(Guid Id, IReadOnlyList<string> Options, int Units, decimal Amount);

/// <summary>What one of a size costs the brand now. Only for people who can open Stock.</summary>
public sealed record ProductSizeCost(Guid Id, decimal UnitCost);

/// <summary>Amount is what customers pay for the items: after discounts, with GST, without delivery.</summary>
public sealed record ProductGroupSalesResponse(
    int Days, DateOnly From, DateOnly To, int Units, decimal Amount, string Currency, IReadOnlyList<ProductSizeSales> Sizes);
