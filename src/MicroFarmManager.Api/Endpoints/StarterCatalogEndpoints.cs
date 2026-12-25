using System.Security.Claims;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using MicroFarmManager.Api.Security;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Seeds a farm catalog in one step: each entry is a crop (with grow params) and
/// optional retail product. Existing records with the same names are reused.
/// </summary>
public static class StarterCatalogEndpoints
{
    public static IEndpointRouteBuilder MapStarterCatalogEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/catalog").RequireAuthorization().RequireActiveMember().RequireModule(Modules.Farm);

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
                request.Currency,
                request.Stages);

            var result = await seeder.AddAsync(entry, cancellationToken).ConfigureAwait(false);

            var saved = await EndpointHelpers.SaveAsync(
                db,
                () => Results.Created(
                    $"/api/v1/products/{result.ProductId}",
                    new CustomCatalogEntryResponse(result.CropId, result.ProductId)),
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

internal sealed record SeededEntry(Guid CropId, Guid ProductId);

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

    public int ProductsCreated { get; private set; }

    private readonly List<(Guid CropId, IReadOnlyList<GrowStageDto> Stages)> _pendingStages = [];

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
            c => c.Name.ToLower() == entry.CropName.ToLower(),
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
                CropKind = CropKind.Single,
                ColorHex = entry.ColorHex,
                Description = entry.Description,
                TraySize = entry.TraySize,
                Medium = entry.Medium,
                SeedDensityGrams = entry.SeedDensityGrams,
                SoakHours = entry.SoakHours,
                GerminationDays = entry.GerminationDays,
                LightDays = entry.LightDays,
                ExpectedYieldGrams = entry.ExpectedYieldGrams,
                TargetTempCelsius = entry.TargetTempCelsius,
                TargetHumidityPercent = entry.TargetHumidityPercent,
                UpdatedByUserId = _userId,
            };
            if (entry.Stages is { Count: > 0 } stages)
            {
                GrowStages.ApplyLegacyColumns(crop, stages);
                _pendingStages.Add((crop.Id, stages));
            }

            _db.Crops.Add(crop);
            CropsCreated++;
        }

        var product = await FindAsync(
            _db.Products,
            product => product.Sku == entry.ProductSku,
            cancellationToken).ConfigureAwait(false);
        if (product is null)
        {
            product = await FindAsync(
                _db.Products,
                product => product.Name.ToLower() == entry.ProductName.ToLower()
                    && product.TargetNetWeightGrams == entry.TargetNetWeightGrams,
                cancellationToken).ConfigureAwait(false);
        }
        if (product is null)
        {
            product = new ProductRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = _organizationId,
                Name = entry.ProductName,
                Sku = entry.ProductSku,
                ProductType = ProductType.SingleVarietyCut,
                CropId = crop.Id,
                TargetNetWeightGrams = entry.TargetNetWeightGrams,
                UnitPrice = entry.UnitPrice,
                Currency = string.IsNullOrWhiteSpace(entry.Currency) ? _currency : entry.Currency.Trim().ToUpperInvariant(),
                UpdatedByUserId = _userId,
            };
            _db.Products.Add(product);
            ProductsCreated++;
        }

        return new SeededEntry(crop.Id, product.Id);
    }

    public async Task WritePendingStagesAsync(CancellationToken cancellationToken)
    {
        foreach (var (cropId, stages) in _pendingStages)
        {
            await GrowStages.ReplaceCropAsync(_db, _organizationId, cropId, stages, cancellationToken)
                .ConfigureAwait(false);
        }

        _pendingStages.Clear();
    }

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
    int ProductsCreated);

public sealed record CustomCatalogEntryRequest
{
    public string CropName { get; init; } = string.Empty;
    public string? BotanicalName { get; init; }
    public string? Category { get; init; }
    public string? ColorHex { get; init; }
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
    public IReadOnlyList<GrowStageDto>? Stages { get; init; }
}

public sealed record CustomCatalogEntryResponse(Guid CropId, Guid ProductId)
{
    public bool Success => true;
}
