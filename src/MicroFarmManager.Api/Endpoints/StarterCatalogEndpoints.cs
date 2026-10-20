using System.Security.Claims;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using MicroFarmManager.Api.Security;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Seeds a farm's catalog in one step: each entry is a crop, variety, growing
/// recipe and retail product saved together, so a new farm can plant and sell
/// straight away. Existing records with the same names are reused, which makes
/// importing the same starters twice harmless.
/// </summary>
public static class StarterCatalogEndpoints
{
    public static IEndpointRouteBuilder MapStarterCatalogEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/catalog").RequireAuthorization().RequireActiveMember();

        group.MapGet("/templates", () => Results.Ok(StarterTemplates.All))
            .WithName("ListStarterTemplates");

        group.MapPost("/fork-starter", async (
            ForkStarterRequest request,
            ClaimsPrincipal user,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            var ids = request.TemplateIds?.Distinct().ToList() ?? [];
            if (ids.Count == 0)
            {
                return EndpointHelpers.Invalid(nameof(request.TemplateIds), "Choose at least one starter template.");
            }

            var unknown = ids.Where(id => !StarterTemplates.ById.ContainsKey(id)).ToList();
            if (unknown.Count > 0)
            {
                return EndpointHelpers.Invalid(
                    nameof(request.TemplateIds),
                    $"Unknown starter templates: {string.Join(", ", unknown)}.");
            }

            var seeder = await CatalogSeeder.CreateAsync(db, tenant.FarmId.Value, UserId(user), cancellationToken)
                .ConfigureAwait(false);

            foreach (var template in ids.Select(id => StarterTemplates.ById[id]))
            {
                await seeder.AddAsync(template.ToEntry(), cancellationToken).ConfigureAwait(false);
            }

            var saved = await EndpointHelpers.SaveAsync(
                db,
                () => Results.Ok(new ForkStarterResponse(
                    Success: true,
                    Message: $"Imported {ids.Count} starter templates.",
                    ForkedCount: ids.Count,
                    seeder.CropsCreated,
                    seeder.VarietiesCreated,
                    seeder.RecipesCreated,
                    seeder.ProductsCreated)),
                cancellationToken).ConfigureAwait(false);
            if (EndpointHelpers.IsSuccess(saved))
            {
                await seeder.WritePendingStagesAsync(cancellationToken).ConfigureAwait(false);
            }

            return saved;
        })
        .WithName("ForkStarterCatalog")
        .RequirePermission("crops:manage");

        group.MapPost("/custom-entry", async (
            CustomCatalogEntryRequest request,
            ClaimsPrincipal user,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.CropName))
            {
                return EndpointHelpers.Invalid(nameof(request.CropName), "Crop name is required.");
            }

            if (string.IsNullOrWhiteSpace(request.VarietyName))
            {
                return EndpointHelpers.Invalid(nameof(request.VarietyName), "Variety name is required.");
            }

            if (request.Category is not null && !PgEnum.TryParse<CropCategory>(request.Category, out _))
            {
                return EndpointHelpers.Invalid(
                    nameof(request.Category),
                    $"Unknown category. Expected one of: {string.Join(", ", PgEnum.Labels<CropCategory>())}.");
            }

            if (!PgEnum.TryParse<TraySize>(request.TraySize ?? "1020_shallow", out var traySize))
            {
                return EndpointHelpers.Invalid(
                    nameof(request.TraySize),
                    $"Unknown tray size. Expected one of: {string.Join(", ", PgEnum.Labels<TraySize>())}.");
            }

            if (!PgEnum.TryParse<GrowingMedium>(request.Medium ?? "coco_coir", out var medium))
            {
                return EndpointHelpers.Invalid(
                    nameof(request.Medium),
                    $"Unknown medium. Expected one of: {string.Join(", ", PgEnum.Labels<GrowingMedium>())}.");
            }

            if (request.SeedDensityGrams <= 0)
            {
                return EndpointHelpers.Invalid(nameof(request.SeedDensityGrams), "Seed density must be greater than zero.");
            }

            if (request.ExpectedYieldGrams <= 0)
            {
                return EndpointHelpers.Invalid(nameof(request.ExpectedYieldGrams), "Expected yield must be greater than zero.");
            }

            if (request.UnitPrice < 0)
            {
                return EndpointHelpers.Invalid(nameof(request.UnitPrice), "Price cannot be negative.");
            }

            var netWeight = request.TargetNetWeightGrams is > 0 ? request.TargetNetWeightGrams.Value : 100m;
            var productName = string.IsNullOrWhiteSpace(request.ProductName)
                ? $"{request.CropName.Trim()} ({netWeight:0.##}g)"
                : request.ProductName.Trim();
            var sku = EndpointHelpers.ToCode(string.IsNullOrWhiteSpace(request.ProductSku) ? productName : request.ProductSku);
            if (!EndpointHelpers.IsValidCode(sku))
            {
                return EndpointHelpers.Invalid(
                    nameof(request.ProductSku),
                    "SKU must be 2-50 characters of lowercase letters, digits, '-' or '_'.");
            }

            var seeder = await CatalogSeeder.CreateAsync(db, tenant.FarmId.Value, UserId(user), cancellationToken)
                .ConfigureAwait(false);

            var entry = new CatalogEntry(
                request.CropName.Trim(),
                request.BotanicalName,
                PgEnum.ParseOrDefault(request.Category, CropCategory.Microgreens),
                request.ColorHex,
                Description: null,
                request.VarietyName.Trim(),
                string.IsNullOrWhiteSpace(request.RecipeName)
                    ? $"{request.VarietyName.Trim()} Standard Recipe"
                    : request.RecipeName.Trim(),
                traySize,
                medium,
                request.SeedDensityGrams,
                request.SoakHours ?? 0,
                request.GerminationDays,
                request.LightDays,
                request.ExpectedYieldGrams,
                request.TargetTempCelsius,
                request.TargetHumidityPercent,
                productName,
                sku,
                netWeight,
                request.UnitPrice,
                request.Currency);

            var result = await seeder.AddAsync(entry, cancellationToken).ConfigureAwait(false);

            var saved = await EndpointHelpers.SaveAsync(
                db,
                () => Results.Created(
                    $"/api/v1/products/{result.ProductId}",
                    new CustomCatalogEntryResponse(result.CropId, result.VarietyId, result.RecipeId, result.ProductId)),
                cancellationToken).ConfigureAwait(false);
            if (EndpointHelpers.IsSuccess(saved))
            {
                await seeder.WritePendingStagesAsync(cancellationToken).ConfigureAwait(false);
            }

            return saved;
        })
        .WithName("CreateCustomCatalogEntry")
        .RequirePermission("crops:manage");

        return app;
    }

    private static Guid? UserId(ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirstValue("sub"), out var id) ? id : null;
}

internal sealed record CatalogEntry(
    string CropName,
    string? BotanicalName,
    CropCategory Category,
    string? ColorHex,
    string? Description,
    string VarietyName,
    string RecipeName,
    TraySize TraySize,
    GrowingMedium Medium,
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
    decimal UnitPrice,
    string? Currency,
    IReadOnlyList<GrowStageDto>? Stages = null);

internal sealed record SeededEntry(Guid CropId, Guid VarietyId, Guid RecipeId, Guid ProductId);

/// <summary>
/// Adds catalog entries to the context, matching existing rows the way the
/// schema's unique indexes do (case-insensitive names, SKU per organization).
/// Tracks what it adds so several entries can share a new crop in one save.
/// </summary>
internal sealed class CatalogSeeder
{
    private readonly MicroFarmDbContext _db;
    private readonly Guid _organizationId;
    private readonly Guid? _userId;
    private readonly string _currency;

    private CatalogSeeder(MicroFarmDbContext db, Guid organizationId, Guid? userId, string currency)
    {
        _db = db;
        _organizationId = organizationId;
        _userId = userId;
        _currency = currency;
    }

    public int CropsCreated { get; private set; }

    public int VarietiesCreated { get; private set; }

    public int RecipesCreated { get; private set; }

    public int ProductsCreated { get; private set; }

    /// <summary>New recipes that still need their grow stages written after SaveChanges.</summary>
    private readonly List<(Guid RecipeId, IReadOnlyList<GrowStageDto> Stages)> _pendingStages = [];

    public static async Task<CatalogSeeder> CreateAsync(
        MicroFarmDbContext db,
        Guid organizationId,
        Guid? userId,
        CancellationToken cancellationToken)
    {
        var currency = await db.Organizations
            .AsNoTracking()
            .Where(org => org.Id == organizationId)
            .Select(org => org.Currency)
            .FirstAsync(cancellationToken)
            .ConfigureAwait(false);

        return new CatalogSeeder(db, organizationId, userId, currency.Trim());
    }

    public async Task<SeededEntry> AddAsync(CatalogEntry entry, CancellationToken cancellationToken)
    {
        var crop = await FindAsync(
            _db.Crops,
            crop => crop.Name.ToLower() == entry.CropName.ToLower(),
            cancellationToken).ConfigureAwait(false);
        if (crop is null)
        {
            crop = new CropRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = _organizationId,
                Name = entry.CropName,
                BotanicalName = entry.BotanicalName,
                CropCategory = entry.Category,
                ColorHex = entry.ColorHex,
                Description = entry.Description,
                UpdatedByUserId = _userId,
            };
            _db.Crops.Add(crop);
            CropsCreated++;
        }

        var variety = await FindAsync(
            _db.CropVarieties,
            variety => variety.CropId == crop.Id && variety.Name.ToLower() == entry.VarietyName.ToLower(),
            cancellationToken).ConfigureAwait(false);
        if (variety is null)
        {
            variety = new CropVarietyRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = _organizationId,
                CropId = crop.Id,
                Name = entry.VarietyName,
                UpdatedByUserId = _userId,
            };
            _db.CropVarieties.Add(variety);
            VarietiesCreated++;
        }

        var recipe = await FindAsync(
            _db.GrowingRecipes,
            recipe => recipe.CropVarietyId == variety.Id && recipe.Name.ToLower() == entry.RecipeName.ToLower(),
            cancellationToken).ConfigureAwait(false);
        if (recipe is null)
        {
            var hasDefault = await _db.GrowingRecipes
                .AnyAsync(existing => existing.CropVarietyId == variety.Id && existing.IsDefault, cancellationToken)
                .ConfigureAwait(false);

            recipe = new GrowingRecipeRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = _organizationId,
                CropVarietyId = variety.Id,
                RecipeType = RecipeType.SingleVariety,
                Name = entry.RecipeName,
                TraySize = entry.TraySize,
                Medium = entry.Medium,
                SeedDensityGrams = entry.SeedDensityGrams,
                SoakHours = entry.SoakHours,
                GerminationDays = entry.GerminationDays,
                LightDays = entry.LightDays,
                ExpectedYieldGrams = entry.ExpectedYieldGrams,
                TargetTempCelsius = entry.TargetTempCelsius,
                TargetHumidityPercent = entry.TargetHumidityPercent,
                IsDefault = !hasDefault,
            };
            if (entry.Stages is { Count: > 0 } stages)
            {
                GrowStages.ApplyLegacyColumns(recipe, stages);
                _pendingStages.Add((recipe.Id, stages));
            }

            _db.GrowingRecipes.Add(recipe);
            RecipesCreated++;
        }

        var product = await FindAsync(
            _db.Products,
            product => product.Sku == entry.ProductSku || product.Name.ToLower() == entry.ProductName.ToLower(),
            cancellationToken).ConfigureAwait(false);
        if (product is null)
        {
            product = new ProductRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = _organizationId,
                Name = entry.ProductName,
                Sku = entry.ProductSku,
                ProductType = ProductType.SingleVarietyCut,
                CropVarietyId = variety.Id,
                TargetNetWeightGrams = entry.TargetNetWeightGrams,
                UnitPrice = entry.UnitPrice,
                Currency = string.IsNullOrWhiteSpace(entry.Currency) ? _currency : entry.Currency.Trim().ToUpperInvariant(),
                UpdatedByUserId = _userId,
            };
            _db.Products.Add(product);
            ProductsCreated++;
        }

        return new SeededEntry(crop.Id, variety.Id, recipe.Id, product.Id);
    }

    /// <summary>Writes grow stages for recipes created in this request. Call after SaveChanges.</summary>
    public async Task WritePendingStagesAsync(CancellationToken cancellationToken)
    {
        foreach (var (recipeId, stages) in _pendingStages)
        {
            await GrowStages.ReplaceRecipeAsync(_db, _organizationId, recipeId, stages, cancellationToken)
                .ConfigureAwait(false);
        }

        _pendingStages.Clear();
    }

    /// <summary>Looks in rows added earlier in this request before querying the database.</summary>
    private static async Task<T?> FindAsync<T>(
        DbSet<T> set,
        System.Linq.Expressions.Expression<Func<T, bool>> predicate,
        CancellationToken cancellationToken)
        where T : class
    {
        var pending = set.Local.AsQueryable().FirstOrDefault(predicate);
        return pending ?? await set.FirstOrDefaultAsync(predicate, cancellationToken).ConfigureAwait(false);
    }
}

public sealed record ForkStarterRequest(IReadOnlyList<string>? TemplateIds);

public sealed record ForkStarterResponse(
    bool Success,
    string Message,
    int ForkedCount,
    int CropsCreated,
    int VarietiesCreated,
    int RecipesCreated,
    int ProductsCreated);

public sealed record CustomCatalogEntryRequest
{
    public string CropName { get; init; } = string.Empty;
    public string? BotanicalName { get; init; }
    public string? Category { get; init; }
    public string? ColorHex { get; init; }
    public string VarietyName { get; init; } = string.Empty;
    public string? RecipeName { get; init; }
    public string? TraySize { get; init; }
    public string? Medium { get; init; }
    public decimal SeedDensityGrams { get; init; }
    public decimal? SoakHours { get; init; }
    public decimal GerminationDays { get; init; } = 3m;
    public decimal LightDays { get; init; } = 7m;
    public decimal ExpectedYieldGrams { get; init; }
    public decimal? TargetTempCelsius { get; init; }
    public decimal? TargetHumidityPercent { get; init; }
    public string? ProductName { get; init; }
    public string? ProductSku { get; init; }
    public decimal? TargetNetWeightGrams { get; init; }
    public decimal UnitPrice { get; init; }
    public string? Currency { get; init; }
}

public sealed record CustomCatalogEntryResponse(Guid CropId, Guid VarietyId, Guid RecipeId, Guid ProductId)
{
    public bool Success => true;
}
