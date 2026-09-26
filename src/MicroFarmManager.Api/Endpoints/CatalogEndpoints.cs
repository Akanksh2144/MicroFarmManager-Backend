using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Reference data the grow loop depends on: facilities, crops, varieties and
/// recipes. Every write stamps the tenant from the token; reads are already
/// filtered by the DbContext.
/// </summary>
public static class CatalogEndpoints
{
    public static IEndpointRouteBuilder MapCatalogEndpoints(this IEndpointRouteBuilder app)
    {
        MapFacilities(app);
        MapCrops(app);
        MapVarieties(app);
        MapRecipes(app);

        app.MapGet("/api/v1/reference/enums", () => Results.Ok(new
        {
            traySizes = PgEnum.Labels<TraySize>(),
            growingMedia = PgEnum.Labels<GrowingMedium>(),
            cropCategories = PgEnum.Labels<CropCategory>(),
            batchStatuses = PgEnum.Labels<BatchStatus>(),
            recipeTypes = PgEnum.Labels<RecipeType>(),
            customerTypes = PgEnum.Labels<CustomerType>(),
            paymentTerms = PgEnum.Labels<PaymentTermsType>(),
            orderStatuses = PgEnum.Labels<SalesOrderStatus>(),
            fulfillmentStatuses = PgEnum.Labels<OrderFulfillmentStatus>(),
            paymentStatuses = PgEnum.Labels<OrderPaymentStatus>(),
        }))
        .WithName("ListReferenceEnums")
        .RequireAuthorization();

        return app;
    }

    private static void MapFacilities(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/facilities").RequireAuthorization();

        group.MapGet("/", async (
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var facilities = await db.Facilities
                .AsNoTracking()
                .OrderByDescending(facility => facility.IsPrimary)
                .ThenBy(facility => facility.Name)
                .Select(facility => FacilityResponse.From(facility))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            return Results.Ok(facilities);
        })
        .WithName("ListFacilities");

        group.MapPost("/", async (
            CreateFacilityRequest request,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.Name))
            {
                return EndpointHelpers.Invalid(nameof(request.Name), "Name is required.");
            }

            if (string.IsNullOrWhiteSpace(request.Code))
            {
                return EndpointHelpers.Invalid(nameof(request.Code), "Code is required.");
            }

            if (request.Country is not { Length: 2 })
            {
                return EndpointHelpers.Invalid(nameof(request.Country), "Country must be a 2-letter ISO code.");
            }

            var facility = new FacilityRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = tenant.FarmId.Value,
                Name = request.Name.Trim(),
                Code = request.Code.Trim(),
                AddressLine1 = request.AddressLine1,
                AddressLine2 = request.AddressLine2,
                City = request.City,
                StateProvince = request.StateProvince,
                PostalCode = request.PostalCode,
                Country = request.Country.ToUpperInvariant(),
                Timezone = string.IsNullOrWhiteSpace(request.Timezone) ? "UTC" : request.Timezone,
                IsPrimary = request.IsPrimary,
            };

            db.Facilities.Add(facility);

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Created($"/api/v1/facilities/{facility.Id}", FacilityResponse.From(facility)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("CreateFacility");
    }

    private static void MapCrops(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/crops").RequireAuthorization();

        group.MapGet("/", async (
            [FromServices] MicroFarmDbContext db,
            bool? includeInactive,
            CancellationToken cancellationToken) =>
        {
            var query = db.Crops.AsNoTracking();

            if (includeInactive != true)
            {
                query = query.Where(crop => crop.IsActive);
            }

            var crops = await query
                .OrderBy(crop => crop.Name)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            return Results.Ok(crops.Select(CropResponse.From).ToList());
        })
        .WithName("ListCrops");

        group.MapPost("/", async (
            CreateCropRequest request,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.Name))
            {
                return EndpointHelpers.Invalid(nameof(request.Name), "Name is required.");
            }

            if (request.Category is not null && !PgEnum.TryParse<CropCategory>(request.Category, out _))
            {
                return EndpointHelpers.Invalid(
                    nameof(request.Category),
                    $"Unknown category. Expected one of: {string.Join(", ", PgEnum.Labels<CropCategory>())}.");
            }

            var crop = new CropRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = tenant.FarmId.Value,
                Name = request.Name.Trim(),
                BotanicalName = request.BotanicalName,
                CropCategory = PgEnum.ParseOrDefault(request.Category, CropCategory.Microgreens),
                ColorHex = request.ColorHex,
                Description = request.Description,
            };

            db.Crops.Add(crop);

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Created($"/api/v1/crops/{crop.Id}", CropResponse.From(crop)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("CreateCrop");
    }

    private static void MapVarieties(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/varieties").RequireAuthorization();

        group.MapGet("/", async (
            [FromServices] MicroFarmDbContext db,
            Guid? cropId,
            bool? includeInactive,
            CancellationToken cancellationToken) =>
        {
            var query = db.CropVarieties.AsNoTracking();

            if (cropId is { } crop)
            {
                query = query.Where(variety => variety.CropId == crop);
            }

            if (includeInactive != true)
            {
                query = query.Where(variety => variety.IsActive);
            }

            var varieties = await query
                .OrderBy(variety => variety.Name)
                .Select(variety => VarietyResponse.From(variety))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            return Results.Ok(varieties);
        })
        .WithName("ListVarieties");

        group.MapGet("/{id:guid}", async (
            Guid id,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var variety = await db.CropVarieties
                .AsNoTracking()
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);

            return variety is null
                ? Results.NotFound()
                : Results.Ok(VarietyResponse.From(variety));
        })
        .WithName("GetVariety");

        group.MapPost("/", async (
            CreateVarietyRequest request,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.Name))
            {
                return EndpointHelpers.Invalid(nameof(request.Name), "Name is required.");
            }

            if (request.CropId == Guid.Empty)
            {
                return EndpointHelpers.Invalid(nameof(request.CropId), "CropId is required. Create a crop first.");
            }

            var variety = new CropVarietyRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = tenant.FarmId.Value,
                CropId = request.CropId,
                Name = request.Name.Trim(),
                SkuCode = string.IsNullOrWhiteSpace(request.SkuCode) ? null : request.SkuCode.Trim(),
                FlavorNotes = request.FlavorNotes,
                VisualDescription = request.VisualDescription,
                AverageSeedCountPerGram = request.AverageSeedCountPerGram,
            };

            db.CropVarieties.Add(variety);

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Created($"/api/v1/varieties/{variety.Id}", VarietyResponse.From(variety)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("CreateVariety");

        group.MapPatch("/{id:guid}", async (
            Guid id,
            UpdateVarietyRequest request,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var variety = await db.CropVarieties
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (variety is null)
            {
                return Results.NotFound();
            }

            variety.Name = string.IsNullOrWhiteSpace(request.Name) ? variety.Name : request.Name.Trim();
            variety.SkuCode = request.SkuCode ?? variety.SkuCode;
            variety.FlavorNotes = request.FlavorNotes ?? variety.FlavorNotes;
            variety.VisualDescription = request.VisualDescription ?? variety.VisualDescription;
            variety.AverageSeedCountPerGram = request.AverageSeedCountPerGram ?? variety.AverageSeedCountPerGram;
            variety.IsActive = request.IsActive ?? variety.IsActive;

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Ok(VarietyResponse.From(variety)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("UpdateVariety");
    }

    private static void MapRecipes(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/recipes").RequireAuthorization();

        group.MapGet("/", async (
            [FromServices] MicroFarmDbContext db,
            Guid? varietyId,
            bool? includeInactive,
            CancellationToken cancellationToken) =>
        {
            var query = db.GrowingRecipes.AsNoTracking();

            if (varietyId is { } variety)
            {
                query = query.Where(recipe => recipe.CropVarietyId == variety);
            }

            if (includeInactive != true)
            {
                query = query.Where(recipe => recipe.IsActive);
            }

            var recipes = await query
                .OrderBy(recipe => recipe.Name)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            return Results.Ok(recipes.Select(RecipeResponse.From).ToList());
        })
        .WithName("ListRecipes");

        group.MapGet("/{id:guid}", async (
            Guid id,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var recipe = await db.GrowingRecipes
                .AsNoTracking()
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);

            return recipe is null
                ? Results.NotFound()
                : Results.Ok(RecipeResponse.From(recipe));
        })
        .WithName("GetRecipe");

        group.MapPost("/", async (
            CreateRecipeRequest request,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.Name))
            {
                return EndpointHelpers.Invalid(nameof(request.Name), "Name is required.");
            }

            if (request.SeedDensityGrams <= 0)
            {
                return EndpointHelpers.Invalid(nameof(request.SeedDensityGrams), "Seed density must be greater than zero.");
            }

            if (request.ExpectedYieldGrams <= 0)
            {
                return EndpointHelpers.Invalid(nameof(request.ExpectedYieldGrams), "Expected yield must be greater than zero.");
            }

            if (request.SoakHours is < 0 or > 168)
            {
                return EndpointHelpers.Invalid(nameof(request.SoakHours), "Soak hours must be between 0 and 168.");
            }

            if (!PgEnum.TryParse<TraySize>(request.TraySize ?? "1020_shallow", out var traySize))
            {
                return EndpointHelpers.Invalid(
                    nameof(request.TraySize),
                    $"Unknown tray size. Expected one of: {string.Join(", ", PgEnum.Labels<TraySize>())}.");
            }

            if (!PgEnum.TryParse<GrowingMedium>(request.Medium ?? "soil", out var medium))
            {
                return EndpointHelpers.Invalid(
                    nameof(request.Medium),
                    $"Unknown medium. Expected one of: {string.Join(", ", PgEnum.Labels<GrowingMedium>())}.");
            }

            // The schema enforces the pairing: a single-variety recipe must name
            // a variety, a blend must not. Deriving the type from the payload
            // keeps callers from having to know that rule.
            var recipeType = request.CropVarietyId is null
                ? RecipeType.PreHarvestBlend
                : RecipeType.SingleVariety;

            var recipe = new GrowingRecipeRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = tenant.FarmId.Value,
                CropVarietyId = request.CropVarietyId,
                Name = request.Name.Trim(),
                Description = request.Description,
                TraySize = traySize,
                Medium = medium,
                SeedDensityGrams = request.SeedDensityGrams,
                SoakHours = request.SoakHours,
                GerminationDays = request.GerminationDays,
                LightDays = request.LightDays,
                ExpectedYieldGrams = request.ExpectedYieldGrams,
                TargetTempCelsius = request.TargetTempCelsius,
                TargetHumidityPercent = request.TargetHumidityPercent,
                TargetCo2Ppm = request.TargetCo2Ppm,
                LightHoursPerDay = request.LightHoursPerDay,
                Instructions = request.Instructions,
                IsDefault = request.IsDefault,
                RecipeType = recipeType,
            };

            db.GrowingRecipes.Add(recipe);

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Created($"/api/v1/recipes/{recipe.Id}", RecipeResponse.From(recipe)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("CreateRecipe");
    }
}

public sealed record CreateFacilityRequest
{
    public string Name { get; init; } = string.Empty;

    public string Code { get; init; } = string.Empty;

    public string Country { get; init; } = string.Empty;

    public string? Timezone { get; init; }

    public string? AddressLine1 { get; init; }

    public string? AddressLine2 { get; init; }

    public string? City { get; init; }

    public string? StateProvince { get; init; }

    public string? PostalCode { get; init; }

    public bool IsPrimary { get; init; }
}

public sealed record FacilityResponse(
    Guid Id,
    string Name,
    string Code,
    string Country,
    string Timezone,
    bool IsPrimary,
    bool IsActive)
{
    public static FacilityResponse From(FacilityRecord record) => new(
        record.Id,
        record.Name,
        record.Code,
        record.Country,
        record.Timezone,
        record.IsPrimary,
        record.IsActive);
}

public sealed record CreateCropRequest
{
    public string Name { get; init; } = string.Empty;

    public string? BotanicalName { get; init; }

    public string? Category { get; init; }

    public string? ColorHex { get; init; }

    public string? Description { get; init; }
}

public sealed record CropResponse(
    Guid Id,
    string Name,
    string? BotanicalName,
    string Category,
    string? ColorHex,
    bool IsActive)
{
    public static CropResponse From(CropRecord record) => new(
        record.Id,
        record.Name,
        record.BotanicalName,
        PgEnum.Label(record.CropCategory),
        record.ColorHex,
        record.IsActive);
}

public sealed record CreateVarietyRequest
{
    public Guid CropId { get; init; }

    public string Name { get; init; } = string.Empty;

    public string? SkuCode { get; init; }

    public string? FlavorNotes { get; init; }

    public string? VisualDescription { get; init; }

    public decimal? AverageSeedCountPerGram { get; init; }
}

public sealed record UpdateVarietyRequest
{
    public string? Name { get; init; }

    public string? SkuCode { get; init; }

    public string? FlavorNotes { get; init; }

    public string? VisualDescription { get; init; }

    public decimal? AverageSeedCountPerGram { get; init; }

    public bool? IsActive { get; init; }
}

public sealed record VarietyResponse(
    Guid Id,
    Guid CropId,
    string Name,
    string? SkuCode,
    string? FlavorNotes,
    decimal? AverageSeedCountPerGram,
    bool IsActive)
{
    public static VarietyResponse From(CropVarietyRecord record) => new(
        record.Id,
        record.CropId,
        record.Name,
        record.SkuCode,
        record.FlavorNotes,
        record.AverageSeedCountPerGram,
        record.IsActive);
}

public sealed record CreateRecipeRequest
{
    public Guid? CropVarietyId { get; init; }

    public string Name { get; init; } = string.Empty;

    public string? Description { get; init; }

    public string? TraySize { get; init; }

    public string? Medium { get; init; }

    public decimal SeedDensityGrams { get; init; }

    public decimal SoakHours { get; init; }

    public decimal GerminationDays { get; init; } = 3m;

    public decimal LightDays { get; init; } = 7m;

    public decimal ExpectedYieldGrams { get; init; }

    public decimal? TargetTempCelsius { get; init; }

    public decimal? TargetHumidityPercent { get; init; }

    public int? TargetCo2Ppm { get; init; }

    public decimal? LightHoursPerDay { get; init; }

    public string? Instructions { get; init; }

    public bool IsDefault { get; init; }
}

public sealed record RecipeResponse(
    Guid Id,
    Guid? CropVarietyId,
    string Name,
    string RecipeType,
    string TraySize,
    string Medium,
    decimal SeedDensityGrams,
    decimal SoakHours,
    decimal GerminationDays,
    decimal LightDays,
    decimal TotalCycleDays,
    decimal ExpectedYieldGrams,
    bool IsDefault,
    bool IsActive)
{
    public static RecipeResponse From(GrowingRecipeRecord record) => new(
        record.Id,
        record.CropVarietyId,
        record.Name,
        PgEnum.Label(record.RecipeType),
        PgEnum.Label(record.TraySize),
        PgEnum.Label(record.Medium),
        record.SeedDensityGrams,
        record.SoakHours,
        record.GerminationDays,
        record.LightDays,
        record.GerminationDays + record.LightDays,
        record.ExpectedYieldGrams,
        record.IsDefault,
        record.IsActive);
}
