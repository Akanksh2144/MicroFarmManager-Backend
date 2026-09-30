using System.Security.Claims;
using System.Text.RegularExpressions;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using MicroFarmManager.Api.Security;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// The sellable catalog: what goes on an order line and into a packaged lot.
/// Products are deactivated rather than deleted because stock and order
/// history reference them.
/// </summary>
public static partial class ProductEndpoints
{
    public static IEndpointRouteBuilder MapProductEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/products").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", async (
            [FromServices] MicroFarmDbContext db,
            bool? includeInactive,
            string? type,
            CancellationToken cancellationToken) =>
        {
            var query = db.Products.AsNoTracking();

            if (includeInactive != true)
            {
                query = query.Where(product => product.IsActive);
            }

            if (!string.IsNullOrWhiteSpace(type))
            {
                if (!PgEnum.TryParse<ProductType>(type, out var productType))
                {
                    return UnknownType(nameof(type));
                }

                query = query.Where(product => product.ProductType == productType);
            }

            var products = await query
                .OrderBy(product => product.Name)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var blendIds = products
                .Where(product => product.ProductType == ProductType.BlendMixCut)
                .Select(product => product.Id)
                .ToList();

            var blendItems = await db.ProductRecipeItems
                .AsNoTracking()
                .Where(item => blendIds.Contains(item.ProductId))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var itemsByProduct = blendItems.ToLookup(item => item.ProductId);

            return Results.Ok(products
                .Select(product => ProductResponse.From(product, itemsByProduct[product.Id]))
                .ToList());
        })
        .WithName("ListProducts");

        group.MapGet("/{id:guid}", async (
            Guid id,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var product = await db.Products
                .AsNoTracking()
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (product is null)
            {
                return Results.NotFound();
            }

            var items = await db.ProductRecipeItems
                .AsNoTracking()
                .Where(item => item.ProductId == id)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            return Results.Ok(ProductResponse.From(product, items));
        })
        .WithName("GetProduct");

        group.MapPost("/", async (
            CreateProductRequest request,
            ClaimsPrincipal user,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.Name))
            {
                return EndpointHelpers.Invalid(nameof(request.Name), "Name is required.");
            }

            var productType = request.CropVarietyId is null ? ProductType.Other : ProductType.SingleVarietyCut;
            if (!string.IsNullOrWhiteSpace(request.ProductType)
                && !PgEnum.TryParse(request.ProductType, out productType))
            {
                return UnknownType(nameof(request.ProductType));
            }

            var sku = request.Sku is null ? SkuFromName(request.Name) : NormalizeSku(request.Sku);
            if (!SkuPattern().IsMatch(sku))
            {
                return EndpointHelpers.Invalid(
                    nameof(request.Sku),
                    "SKU must be 2-50 characters of lowercase letters, digits, '-' or '_'.");
            }

            var shape = ValidateShape(productType, request.CropVarietyId, request.BlendItems);
            if (shape is not null)
            {
                return shape;
            }

            var numbers = ValidateNumbers(request.UnitPrice, request.TargetNetWeightGrams, request.ExpectedShelfLifeDays);
            if (numbers is not null)
            {
                return numbers;
            }

            var currency = request.Currency?.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(currency))
            {
                currency = await db.Organizations
                    .AsNoTracking()
                    .Where(org => org.Id == tenant.FarmId.Value)
                    .Select(org => org.Currency)
                    .FirstAsync(cancellationToken)
                    .ConfigureAwait(false);
                currency = currency.Trim();
            }

            if (!CurrencyPattern().IsMatch(currency))
            {
                return EndpointHelpers.Invalid(nameof(request.Currency), "Currency must be a 3-letter ISO code.");
            }

            Guid.TryParse(user.FindFirstValue("sub"), out var userId);

            var product = new ProductRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = tenant.FarmId.Value,
                Name = request.Name.Trim(),
                Sku = sku,
                ProductType = productType,
                CropVarietyId = productType == ProductType.BlendMixCut ? null : request.CropVarietyId,
                TargetNetWeightGrams = request.TargetNetWeightGrams,
                UnitPrice = request.UnitPrice,
                Currency = currency,
                ExpectedShelfLifeDays = request.ExpectedShelfLifeDays ?? 10,
                UpdatedByUserId = userId == Guid.Empty ? null : userId,
            };

            db.Products.Add(product);
            var items = AddBlendItems(db, product, request.BlendItems);

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Created($"/api/v1/products/{product.Id}", ProductResponse.From(product, items)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("CreateProduct")
        .RequirePermission("crops:manage");

        group.MapPatch("/{id:guid}", async (
            Guid id,
            UpdateProductRequest request,
            ClaimsPrincipal user,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var product = await db.Products
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (product is null)
            {
                return Results.NotFound();
            }

            if (request.Name is not null)
            {
                if (string.IsNullOrWhiteSpace(request.Name))
                {
                    return EndpointHelpers.Invalid(nameof(request.Name), "Name cannot be blank.");
                }

                product.Name = request.Name.Trim();
            }

            if (request.Sku is not null)
            {
                var sku = NormalizeSku(request.Sku);
                if (!SkuPattern().IsMatch(sku))
                {
                    return EndpointHelpers.Invalid(
                        nameof(request.Sku),
                        "SKU must be 2-50 characters of lowercase letters, digits, '-' or '_'.");
                }

                product.Sku = sku;
            }

            var numbers = ValidateNumbers(
                request.UnitPrice ?? product.UnitPrice,
                request.TargetNetWeightGrams ?? product.TargetNetWeightGrams,
                request.ExpectedShelfLifeDays ?? product.ExpectedShelfLifeDays);
            if (numbers is not null)
            {
                return numbers;
            }

            product.UnitPrice = request.UnitPrice ?? product.UnitPrice;
            product.TargetNetWeightGrams = request.TargetNetWeightGrams ?? product.TargetNetWeightGrams;
            product.ExpectedShelfLifeDays = request.ExpectedShelfLifeDays ?? product.ExpectedShelfLifeDays;
            product.IsActive = request.IsActive ?? product.IsActive;

            List<ProductRecipeItemRecord> items;
            if (request.BlendItems is not null)
            {
                if (product.ProductType != ProductType.BlendMixCut)
                {
                    return EndpointHelpers.Invalid(nameof(request.BlendItems), "Only blend products have blend items.");
                }

                var shape = ValidateShape(product.ProductType, null, request.BlendItems);
                if (shape is not null)
                {
                    return shape;
                }

                var existing = await db.ProductRecipeItems
                    .Where(item => item.ProductId == id)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                db.ProductRecipeItems.RemoveRange(existing);
                items = AddBlendItems(db, product, request.BlendItems);
            }
            else
            {
                items = await db.ProductRecipeItems
                    .AsNoTracking()
                    .Where(item => item.ProductId == id)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
            }

            if (Guid.TryParse(user.FindFirstValue("sub"), out var userId))
            {
                product.UpdatedByUserId = userId;
            }

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Ok(ProductResponse.From(product, items)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("UpdateProduct")
        .RequirePermission("crops:manage");

        group.MapDelete("/{id:guid}", async (
            Guid id,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var product = await db.Products
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (product is null)
            {
                return Results.NotFound();
            }

            product.IsActive = false;

            return await EndpointHelpers.SaveAsync(db, () => Results.NoContent(), cancellationToken)
                .ConfigureAwait(false);
        })
        .WithName("DeactivateProduct")
        .RequirePermission("crops:manage");

        return app;
    }

    internal static string NormalizeSku(string raw) =>
        WhitespacePattern().Replace(raw.Trim().ToLowerInvariant(), "-");

    internal static string SkuFromName(string name)
    {
        var slug = NonSkuCharacters().Replace(name.ToLowerInvariant(), "-").Trim('-');
        return slug.Length > 50 ? slug[..50].TrimEnd('-') : slug;
    }

    private static IResult UnknownType(string field) =>
        EndpointHelpers.Invalid(
            field,
            $"Unknown product type. Expected one of: {string.Join(", ", PgEnum.Labels<ProductType>())}.");

    private static IResult? ValidateShape(
        ProductType productType,
        Guid? cropVarietyId,
        IReadOnlyList<BlendItemRequest>? blendItems)
    {
        if (productType == ProductType.SingleVarietyCut && cropVarietyId is null)
        {
            return EndpointHelpers.Invalid(nameof(CreateProductRequest.CropVarietyId), "A single-variety product needs a variety.");
        }

        if (productType != ProductType.BlendMixCut)
        {
            return blendItems is { Count: > 0 }
                ? EndpointHelpers.Invalid(nameof(CreateProductRequest.BlendItems), "Only blend products have blend items.")
                : null;
        }

        if (blendItems is null || blendItems.Count < 2)
        {
            return EndpointHelpers.Invalid(nameof(CreateProductRequest.BlendItems), "A blend needs at least 2 varieties.");
        }

        if (blendItems.Select(item => item.CropVarietyId).Distinct().Count() != blendItems.Count)
        {
            return EndpointHelpers.Invalid(nameof(CreateProductRequest.BlendItems), "Each variety can appear only once in a blend.");
        }

        if (blendItems.Any(item => item.Percentage is <= 0 or > 100))
        {
            return EndpointHelpers.Invalid(nameof(CreateProductRequest.BlendItems), "Each percentage must be between 0.01 and 100.");
        }

        return blendItems.Sum(item => Math.Round(item.Percentage, 2)) == 100m
            ? null
            : EndpointHelpers.Invalid(nameof(CreateProductRequest.BlendItems), "Blend percentages must add up to exactly 100.");
    }

    private static IResult? ValidateNumbers(decimal unitPrice, decimal? netWeightGrams, short? shelfLifeDays)
    {
        if (unitPrice < 0)
        {
            return EndpointHelpers.Invalid(nameof(CreateProductRequest.UnitPrice), "Price cannot be negative.");
        }

        if (netWeightGrams is <= 0)
        {
            return EndpointHelpers.Invalid(nameof(CreateProductRequest.TargetNetWeightGrams), "Net weight must be greater than zero.");
        }

        return shelfLifeDays is <= 0
            ? EndpointHelpers.Invalid(nameof(CreateProductRequest.ExpectedShelfLifeDays), "Shelf life must be at least 1 day.")
            : null;
    }

    private static List<ProductRecipeItemRecord> AddBlendItems(
        MicroFarmDbContext db,
        ProductRecord product,
        IReadOnlyList<BlendItemRequest>? blendItems)
    {
        var items = (blendItems ?? [])
            .Select(item => new ProductRecipeItemRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = product.OrganizationId,
                ProductId = product.Id,
                CropVarietyId = item.CropVarietyId,
                Percentage = Math.Round(item.Percentage, 2),
                Notes = item.Notes,
            })
            .ToList();

        db.ProductRecipeItems.AddRange(items);
        return items;
    }

    [GeneratedRegex("^[a-z0-9_-]{2,50}$")]
    internal static partial Regex SkuPattern();

    [GeneratedRegex("^[A-Z]{3}$")]
    private static partial Regex CurrencyPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespacePattern();

    [GeneratedRegex("[^a-z0-9_]+")]
    private static partial Regex NonSkuCharacters();
}

public sealed record BlendItemRequest(Guid CropVarietyId, decimal Percentage, string? Notes = null);

public sealed record CreateProductRequest
{
    public string Name { get; init; } = string.Empty;

    /// <summary>Derived from the name when omitted.</summary>
    public string? Sku { get; init; }

    /// <summary>Defaults to single_variety_cut when a variety is given, otherwise other.</summary>
    public string? ProductType { get; init; }

    public Guid? CropVarietyId { get; init; }

    public IReadOnlyList<BlendItemRequest>? BlendItems { get; init; }

    public decimal? TargetNetWeightGrams { get; init; }

    public decimal UnitPrice { get; init; }

    /// <summary>Defaults to the organization's currency.</summary>
    public string? Currency { get; init; }

    public short? ExpectedShelfLifeDays { get; init; }
}

public sealed record UpdateProductRequest
{
    public string? Name { get; init; }

    public string? Sku { get; init; }

    public decimal? UnitPrice { get; init; }

    public decimal? TargetNetWeightGrams { get; init; }

    public short? ExpectedShelfLifeDays { get; init; }

    public bool? IsActive { get; init; }

    /// <summary>Replaces the whole blend when provided.</summary>
    public IReadOnlyList<BlendItemRequest>? BlendItems { get; init; }
}

public sealed record BlendItemResponse(Guid CropVarietyId, decimal Percentage, string? Notes);

public sealed record ProductResponse(
    Guid Id,
    string Name,
    string Sku,
    string ProductType,
    Guid? CropVarietyId,
    decimal? TargetNetWeightGrams,
    decimal UnitPrice,
    string Currency,
    short ExpectedShelfLifeDays,
    bool IsActive,
    IReadOnlyList<BlendItemResponse> BlendItems)
{
    public static ProductResponse From(ProductRecord record, IEnumerable<ProductRecipeItemRecord> items) => new(
        record.Id,
        record.Name,
        record.Sku,
        PgEnum.Label(record.ProductType),
        record.CropVarietyId,
        record.TargetNetWeightGrams,
        record.UnitPrice,
        record.Currency.Trim(),
        record.ExpectedShelfLifeDays,
        record.IsActive,
        items.Select(item => new BlendItemResponse(item.CropVarietyId, item.Percentage, item.Notes)).ToList());
}
