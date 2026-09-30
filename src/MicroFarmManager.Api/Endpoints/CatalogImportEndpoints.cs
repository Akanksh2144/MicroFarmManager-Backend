using MicroFarmManager.Api.Security;
using System.Security.Claims;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MicroFarmManager.Api.Endpoints;

public static class CatalogImportEndpoints
{
    public static IEndpointRouteBuilder MapCatalogImportEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/catalog").RequireAuthorization();

        group.MapGet("/templates", GetStarterTemplates)
            .WithName("GetStarterTemplates");

        group.MapPost("/fork-starter", ForkStarterTemplatesAsync)
            .WithName("ForkStarterTemplates")
            .RequirePermission("crops:manage");

        group.MapPost("/custom-entry", CreateCustomCatalogEntryAsync)
            .WithName("CreateCustomCatalogEntry")
            .RequirePermission("crops:manage");

        return app;
    }

    public record StarterTemplateItem(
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
        string Description
    );

    public static readonly StarterTemplateItem[] StarterTemplates =
    [
        new(
            "tpl-sunflower",
            "Black Oil Sunflower",
            "Helianthus annuus",
            "microgreens",
            "Peredovik Mammoth",
            "Sunflower Standard 1020",
            "1020_shallow",
            "coco_coir",
            120m,
            8m,
            3m,
            7m,
            480m,
            21m,
            55m,
            "Black Oil Sunflower Microgreens (200g Clamshell)",
            "sku-sun-200g",
            200m,
            8.00m,
            "Nutty, crunchy microgreen with large succulent leaves. High yield standard commercial crop."
        ),
        new(
            "tpl-pea",
            "Speckled Pea Shoots",
            "Pisum sativum",
            "microgreens",
            "Dwarf Grey Sugar Tendril",
            "Speckled Pea Tendril 1020",
            "1020_shallow",
            "coco_coir",
            240m,
            12m,
            3m,
            7m,
            520m,
            20m,
            60m,
            "Speckled Pea Shoots (200g Clamshell)",
            "sku-pea-200g",
            200m,
            7.50m,
            "Sweet, crisp shoots loaded with delicate tendrils. High market demand from restaurant chefs."
        ),
        new(
            "tpl-radish",
            "Rambo Radish Express",
            "Raphanus sativus",
            "microgreens",
            "Dark Purple Rambo",
            "Rambo Radish Express 1020",
            "1020_shallow",
            "coco_coir",
            35m,
            0m,
            2m,
            5m,
            360m,
            22m,
            50m,
            "Rambo Radish Microgreens (100g Clamshell)",
            "sku-rad-100g",
            100m,
            6.00m,
            "Vibrant purple cotyledons with a spicy peppery kick. Fast 7-day turnaround cycle."
        ),
        new(
            "tpl-broccoli",
            "Waltham 29 Broccoli",
            "Brassica oleracea",
            "microgreens",
            "Calabrese Brassica",
            "Broccoli Superfood 1020",
            "1020_shallow",
            "coco_coir",
            28m,
            0m,
            3m,
            6m,
            340m,
            21m,
            55m,
            "Waltham 29 Broccoli Microgreens (100g Clamshell)",
            "sku-broc-100g",
            100m,
            6.50m,
            "Mild, fresh superfood microgreen packed with sulforaphane. High grocery retail volume."
        ),
        new(
            "tpl-cabbage",
            "Red Acre Cabbage",
            "Brassica oleracea var. capitata",
            "microgreens",
            "Ruby Violet Stem",
            "Red Acre Cabbage 1020",
            "1020_shallow",
            "coco_coir",
            28m,
            0m,
            3m,
            7m,
            320m,
            21m,
            55m,
            "Red Acre Cabbage Microgreens (100g Clamshell)",
            "sku-cab-100g",
            100m,
            6.50m,
            "Stunning bright violet-pink stems with green leaves. Sweet earthy flavor."
        ),
        new(
            "tpl-basil",
            "Genovese Sweet Basil",
            "Ocimum basilicum",
            "herbs",
            "Sweet Italian Large Leaf",
            "Genovese Basil Culinary 1020",
            "1020_shallow",
            "coco_coir",
            14m,
            0m,
            4m,
            17m,
            300m,
            24m,
            65m,
            "Genovese Sweet Basil Live Tray (1020)",
            "sku-bas-1020",
            300m,
            16.00m,
            "Aromatic classic Italian culinary herb. Sold as live rooted trays or cut micro-herb."
        ),
        new(
            "tpl-salad-blend",
            "Salad Crunch Booster Blend",
            "Brassica mix",
            "microgreens",
            "Mild Sandwich Booster Mix",
            "Salad Booster Co-Seeded 1020",
            "1020_shallow",
            "coco_coir",
            33m,
            0m,
            3m,
            6m,
            370m,
            21m,
            55m,
            "Salad Crunch Booster Blend (150g Clamshell)",
            "sku-bld-150g",
            150m,
            7.00m,
            "Harmonious co-seeded mix of broccoli (40%), cabbage (30%), and radish (30%). Everyday culinary crunch."
        ),
        new(
            "tpl-blue-oyster",
            "Blue Oyster Mushroom",
            "Pleurotus ostreatus",
            "mushrooms",
            "Columbinus Fruiting Block",
            "Blue Oyster Substrate Block",
            "custom",
            "substrate_block",
            250m,
            0m,
            14m,
            7m,
            950m,
            18m,
            85m,
            "Blue Oyster Mushroom Bulk Fruiting Cluster (500g)",
            "sku-mus-500g",
            500m,
            14.00m,
            "Dense velvety blue clusters. High-yield gourmet mushroom for restaurants and farmers markets."
        )
    ];

    private static IResult GetStarterTemplates()
    {
        return Results.Ok(StarterTemplates);
    }

    public record ForkStarterRequest(string[]? TemplateIds);

    private static async Task<IResult> ForkStarterTemplatesAsync(
        ForkStarterRequest request,
        ClaimsPrincipal user,
        [FromServices] MicroFarmDbContext db,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        if (request.TemplateIds == null || request.TemplateIds.Length == 0)
        {
            return EndpointHelpers.Invalid(nameof(request.TemplateIds), "At least one template ID is required.");
        }

        Guid.TryParse(user.FindFirstValue("sub"), out var userId);
        var orgId = tenant.FarmId.Value;
        var selectedTemplates = StarterTemplates
            .Where(t => request.TemplateIds.Contains(t.Id, StringComparer.OrdinalIgnoreCase))
            .ToList();

        if (selectedTemplates.Count == 0)
        {
            return EndpointHelpers.Invalid(
                nameof(request.TemplateIds),
                $"No matching starter templates found. Valid template IDs: {string.Join(", ", StarterTemplates.Select(t => t.Id))}.");
        }

        var currency = await OrganizationCurrencyAsync(db, cancellationToken);
        var forkedCropsCount = 0;
        var forkedRecipesCount = 0;
        var forkedProductsCount = 0;

        foreach (var tpl in selectedTemplates)
        {
            // 1. Crop
            var crop = await db.Crops
                .FirstOrDefaultAsync(c => c.OrganizationId == orgId && c.Name.ToLower() == tpl.CropName.ToLower(), cancellationToken);

            if (crop == null)
            {
                var cat = PgEnum.ParseOrDefault(tpl.Category, CropCategory.Microgreens);
                crop = new CropRecord
                {
                    Id = Guid.NewGuid(),
                    OrganizationId = orgId,
                    Name = tpl.CropName,
                    BotanicalName = tpl.BotanicalName,
                    CropCategory = cat,
                    ColorHex = tpl.Category == "herbs" ? "#65a30d" : tpl.Category == "gourmet_mushrooms" ? "#2563eb" : "#10b981",
                    Description = tpl.Description,
                    IsActive = true,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    UpdatedByUserId = userId != Guid.Empty ? userId : null,
                };
                db.Crops.Add(crop);
                forkedCropsCount++;
            }

            // 2. Crop Variety
            var variety = await db.CropVarieties
                .FirstOrDefaultAsync(v => v.OrganizationId == orgId && v.CropId == crop.Id && v.Name.ToLower() == tpl.VarietyName.ToLower(), cancellationToken);

            if (variety == null)
            {
                variety = new CropVarietyRecord
                {
                    Id = Guid.NewGuid(),
                    OrganizationId = orgId,
                    CropId = crop.Id,
                    Name = tpl.VarietyName,
                    VisualDescription = tpl.Description,
                    IsActive = true,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    UpdatedByUserId = userId != Guid.Empty ? userId : null,
                };
                db.CropVarieties.Add(variety);
            }

            // 3. Growing Recipe
            var recipe = await db.GrowingRecipes
                .FirstOrDefaultAsync(r => r.OrganizationId == orgId && r.Name.ToLower() == tpl.RecipeName.ToLower(), cancellationToken);

            if (recipe == null)
            {
                var traySize = PgEnum.ParseOrDefault(tpl.TraySize, TraySize.Tray1020Shallow);
                var medium = PgEnum.ParseOrDefault(tpl.Medium, GrowingMedium.CocoCoir);

                recipe = new GrowingRecipeRecord
                {
                    Id = Guid.NewGuid(),
                    OrganizationId = orgId,
                    CropVarietyId = variety.Id,
                    Name = tpl.RecipeName,
                    Description = tpl.Description,
                    TraySize = traySize,
                    Medium = medium,
                    SeedDensityGrams = tpl.SeedDensityGrams,
                    SoakHours = tpl.SoakHours,
                    GerminationDays = tpl.GerminationDays,
                    LightDays = tpl.LightDays,
                    ExpectedYieldGrams = tpl.ExpectedYieldGrams,
                    TargetTempCelsius = tpl.TargetTempCelsius,
                    TargetHumidityPercent = tpl.TargetHumidityPercent,
                    IsDefault = !await HasDefaultRecipeAsync(db, variety.Id, cancellationToken),
                    IsActive = true,
                    RecipeType = RecipeType.SingleVariety,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    UpdatedByUserId = userId != Guid.Empty ? userId : null,
                };
                db.GrowingRecipes.Add(recipe);
                forkedRecipesCount++;
            }

            // 4. Product
            var product = await db.Products
                .FirstOrDefaultAsync(p => p.OrganizationId == orgId && p.Sku.ToLower() == tpl.ProductSku.ToLower(), cancellationToken);

            if (product == null)
            {
                product = new ProductRecord
                {
                    Id = Guid.NewGuid(),
                    OrganizationId = orgId,
                    Name = tpl.ProductName,
                    Sku = tpl.ProductSku,
                    CropVarietyId = variety.Id,
                    TargetNetWeightGrams = tpl.TargetNetWeightGrams,
                    UnitPrice = tpl.DefaultUnitPrice,
                    Currency = currency,
                    IsActive = true,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    UpdatedByUserId = userId != Guid.Empty ? userId : null,
                };
                db.Products.Add(product);
                forkedProductsCount++;
            }
        }

        return await EndpointHelpers.SaveAsync(
            db,
            () => Results.Ok(new
            {
                success = true,
                forkedCount = selectedTemplates.Count,
                cropsCreated = forkedCropsCount,
                recipesCreated = forkedRecipesCount,
                productsCreated = forkedProductsCount,
                message = $"Successfully forked {selectedTemplates.Count} templates into your farm catalog."
            }),
            cancellationToken);
    }

    private static Task<bool> HasDefaultRecipeAsync(MicroFarmDbContext db, Guid varietyId, CancellationToken cancellationToken) =>
        db.GrowingRecipes.AnyAsync(r => r.CropVarietyId == varietyId && r.IsDefault, cancellationToken);

    private static async Task<string> OrganizationCurrencyAsync(MicroFarmDbContext db, CancellationToken cancellationToken) =>
        await db.Organizations.Select(o => o.Currency).FirstOrDefaultAsync(cancellationToken) ?? "USD";

    public record CustomCatalogEntryRequest(
        string CropName,
        string? BotanicalName,
        string Category,
        string VarietyName,
        string? RecipeName,
        string? TraySize,
        string? Medium,
        decimal SeedDensityGrams,
        decimal SoakHours,
        decimal GerminationDays,
        decimal LightDays,
        decimal ExpectedYieldGrams,
        decimal? TargetTempCelsius,
        decimal? TargetHumidityPercent,
        string? ProductName,
        string? Sku,
        decimal? NetWeightGrams,
        decimal UnitPrice,
        string? ProductSku = null,
        decimal? TargetNetWeightGrams = null
    )
    {
        public string? EffectiveSku => string.IsNullOrWhiteSpace(Sku) ? ProductSku : Sku;

        public decimal? EffectiveNetWeightGrams => NetWeightGrams ?? TargetNetWeightGrams;
    }

    private static async Task<IResult> CreateCustomCatalogEntryAsync(
        CustomCatalogEntryRequest request,
        ClaimsPrincipal user,
        [FromServices] MicroFarmDbContext db,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.CropName))
        {
            return EndpointHelpers.Invalid(nameof(request.CropName), "Crop name is required.");
        }

        if (string.IsNullOrWhiteSpace(request.VarietyName))
        {
            return EndpointHelpers.Invalid(nameof(request.VarietyName), "Variety name is required.");
        }

        if (!string.IsNullOrWhiteSpace(request.Category) && !PgEnum.TryParse<CropCategory>(request.Category, out _))
        {
            return EndpointHelpers.Invalid(
                nameof(request.Category),
                $"Unknown category. Expected one of: {string.Join(", ", PgEnum.Labels<CropCategory>())}.");
        }

        if (!string.IsNullOrWhiteSpace(request.TraySize) && !PgEnum.TryParse<TraySize>(request.TraySize, out _))
        {
            return EndpointHelpers.Invalid(
                nameof(request.TraySize),
                $"Unknown tray size. Expected one of: {string.Join(", ", PgEnum.Labels<TraySize>())}.");
        }

        if (!string.IsNullOrWhiteSpace(request.Medium) && !PgEnum.TryParse<GrowingMedium>(request.Medium, out _))
        {
            return EndpointHelpers.Invalid(
                nameof(request.Medium),
                $"Unknown medium. Expected one of: {string.Join(", ", PgEnum.Labels<GrowingMedium>())}.");
        }

        if (request.SeedDensityGrams <= 0)
        {
            return EndpointHelpers.Invalid(nameof(request.SeedDensityGrams), "Seed density must be greater than zero.");
        }

        if (request.SoakHours < 0 || request.GerminationDays < 0 || request.LightDays < 0)
        {
            return EndpointHelpers.Invalid(nameof(request.GerminationDays), "Soak hours, germination days and light days cannot be negative.");
        }

        if (request.ExpectedYieldGrams <= 0)
        {
            return EndpointHelpers.Invalid(nameof(request.ExpectedYieldGrams), "Expected yield must be greater than zero.");
        }

        if (request.EffectiveNetWeightGrams is <= 0)
        {
            return EndpointHelpers.Invalid(nameof(request.TargetNetWeightGrams), "Net weight must be greater than zero.");
        }

        if (request.UnitPrice < 0)
        {
            return EndpointHelpers.Invalid(nameof(request.UnitPrice), "Unit price cannot be negative.");
        }

        Guid.TryParse(user.FindFirstValue("sub"), out var userId);
        var orgId = tenant.FarmId.Value;
        var cropName = request.CropName.Trim();
        var varietyName = request.VarietyName.Trim();
        var cat = PgEnum.ParseOrDefault(request.Category, CropCategory.Microgreens);

        // 1. Crop
        var crop = await db.Crops
            .FirstOrDefaultAsync(c => c.OrganizationId == orgId && c.Name.ToLower() == cropName.ToLower(), cancellationToken);

        if (crop == null)
        {
            crop = new CropRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = orgId,
                Name = cropName,
                BotanicalName = request.BotanicalName?.Trim(),
                CropCategory = cat,
                ColorHex = request.Category == "herbs" ? "#65a30d" : request.Category == "gourmet_mushrooms" ? "#2563eb" : "#10b981",
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                UpdatedByUserId = userId != Guid.Empty ? userId : null,
            };
            db.Crops.Add(crop);
        }

        // 2. Variety
        var variety = await db.CropVarieties
            .FirstOrDefaultAsync(v => v.OrganizationId == orgId && v.CropId == crop.Id && v.Name.ToLower() == varietyName.ToLower(), cancellationToken);

        if (variety == null)
        {
            variety = new CropVarietyRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = orgId,
                CropId = crop.Id,
                Name = varietyName,
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                UpdatedByUserId = userId != Guid.Empty ? userId : null,
            };
            db.CropVarieties.Add(variety);
        }

        // 3. Growing Recipe
        var recipeName = !string.IsNullOrWhiteSpace(request.RecipeName) 
            ? request.RecipeName.Trim() 
            : $"{cropName} {varietyName} Standard";
        var traySize = PgEnum.ParseOrDefault(request.TraySize, TraySize.Tray1020Shallow);
        var medium = PgEnum.ParseOrDefault(request.Medium, GrowingMedium.CocoCoir);

        if (await db.GrowingRecipes.AnyAsync(r => r.Name.ToLower() == recipeName.ToLower(), cancellationToken))
        {
            return Results.Problem(
                title: "Duplicate value",
                detail: $"A recipe named '{recipeName}' already exists.",
                statusCode: StatusCodes.Status409Conflict);
        }

        var recipe = new GrowingRecipeRecord
        {
            Id = Guid.NewGuid(),
            OrganizationId = orgId,
            CropVarietyId = variety.Id,
            Name = recipeName,
            TraySize = traySize,
            Medium = medium,
            SeedDensityGrams = request.SeedDensityGrams,
            SoakHours = request.SoakHours,
            GerminationDays = request.GerminationDays,
            LightDays = request.LightDays,
            ExpectedYieldGrams = request.ExpectedYieldGrams,
            TargetTempCelsius = request.TargetTempCelsius ?? 21m,
            TargetHumidityPercent = request.TargetHumidityPercent ?? 55m,
            IsDefault = !await HasDefaultRecipeAsync(db, variety.Id, cancellationToken),
            IsActive = true,
            RecipeType = RecipeType.SingleVariety,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            UpdatedByUserId = userId != Guid.Empty ? userId : null,
        };
        db.GrowingRecipes.Add(recipe);

        // 4. Product
        var productName = !string.IsNullOrWhiteSpace(request.ProductName)
            ? request.ProductName.Trim()
            : $"{cropName} ({varietyName}) Retail";
        var sku = string.IsNullOrWhiteSpace(request.EffectiveSku) ? string.Empty : EndpointHelpers.ToCode(request.EffectiveSku);
        if (!EndpointHelpers.IsValidCode(sku))
        {
            var prefix = EndpointHelpers.ToCode(cropName[..Math.Min(3, cropName.Length)]);
            sku = $"sku-{(prefix.Length > 0 ? prefix : "item")}-{DateTime.UtcNow:MMdd}-{Guid.NewGuid().ToString("N")[..4]}";
        }

        var product = await db.Products
            .FirstOrDefaultAsync(p => p.Name.ToLower() == productName.ToLower(), cancellationToken);
        if (product is null)
        {
            product = new ProductRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = orgId,
                Name = productName,
                Sku = sku,
                CropVarietyId = variety.Id,
                TargetNetWeightGrams = request.EffectiveNetWeightGrams ?? 100m,
                UnitPrice = request.UnitPrice > 0 ? request.UnitPrice : 6.00m,
                Currency = await OrganizationCurrencyAsync(db, cancellationToken),
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                UpdatedByUserId = userId != Guid.Empty ? userId : null,
            };
            db.Products.Add(product);
        }

        return await EndpointHelpers.SaveAsync(
            db,
            () => Results.Created($"/api/v1/catalog/crops/{crop.Id}", new
            {
                success = true,
                cropId = crop.Id,
                varietyId = variety.Id,
                recipeId = recipe.Id,
                productId = product.Id,
                message = $"Created custom crop '{cropName}', variety '{varietyName}', recipe, and product."
            }),
            cancellationToken);
    }
}
