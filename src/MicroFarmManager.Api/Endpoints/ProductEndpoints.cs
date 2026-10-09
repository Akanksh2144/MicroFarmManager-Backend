using System.Security.Claims;
using System.Text.Json;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Sellable products (public.products) and their blend recipes
/// (public.product_recipe_items). product_type is not mapped in EF, so these
/// endpoints use SQL directly; blend recipes are written through
/// save_product_blend_recipe so the deferred blend trigger validates them.
/// </summary>
public static class ProductEndpoints
{
    public static readonly string[] ProductTypes = ["single_variety_cut", "blend_mix_cut", "live_tray", "bulk_cut", "other"];

    private static readonly string[] ViewPermissions = ["crops:view", "orders:view", "orders:create", "inventory:view"];

    private const string HsnError = "An HSN/SAC code has 4 to 8 digits.";

    public static IEndpointRouteBuilder MapProductEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/products").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", async (
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            bool? includeInactive,
            string? type,
            string? search,
            CancellationToken cancellationToken) =>
        {
            if (!string.IsNullOrWhiteSpace(type) && !ProductTypes.Contains(type.Trim().ToLowerInvariant()))
            {
                return EndpointHelpers.Invalid(nameof(type), $"Product type must be one of: {string.Join(", ", ProductTypes)}.");
            }

            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            var products = await ReadProductsAsync(
                connection,
                null,
                tenant.FarmId.Value,
                """
                (@include_inactive or p.is_active)
                and (@type::text is null or p.product_type::text = @type)
                and (@search::text is null or p.name ilike @search or p.sku ilike @search)
                """,
                p => p
                    .AddTyped("include_inactive", NpgsqlDbType.Boolean, includeInactive == true)
                    .AddTyped("type", NpgsqlDbType.Text, EndpointHelpers.TrimOrNull(type)?.ToLowerInvariant())
                    .AddTyped("search", NpgsqlDbType.Text, EndpointHelpers.ContainsPattern(search)),
                cancellationToken).ConfigureAwait(false);

            return Results.Ok(products);
        })
        .WithName("ListProducts")
        .RequirePermission(ViewPermissions);

        group.MapGet("/{id:guid}", async (
            Guid id,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            var product = (await ReadProductsAsync(connection, null, tenant.FarmId.Value, "p.id = @id",
                p => p.AddTyped("id", NpgsqlDbType.Uuid, id), cancellationToken).ConfigureAwait(false)).FirstOrDefault();

            return product is null ? EndpointHelpers.NotFound("Product not found.") : Results.Ok(product);
        })
        .WithName("GetProduct")
        .RequirePermission(ViewPermissions);

        group.MapPost("/", async (
            CreateProductRequest request,
            ClaimsPrincipal user,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            var errors = ValidateCreate(request, out var productType, out var sku, out var hsn);
            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            var orgId = tenant.FarmId.Value;
            return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (connection, transaction) =>
            {
                Guid productId;
                await using (var insert = EndpointHelpers.Sql(connection, transaction, """
                    insert into public.products
                        (organization_id, name, sku, product_type, crop_variety_id, target_net_weight_grams,
                         unit_price, currency, expected_shelf_life_days, description, hsn_sac_code)
                    values (@org_id, @name, @sku, @product_type::product_type, @variety_id, @net_weight,
                            @unit_price, coalesce(@currency, (select currency from public.organizations where id = @org_id)),
                            coalesce(@shelf_life, 10), @description, @hsn)
                    returning id
                    """))
                {
                    insert.Parameters
                        .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                        .AddTyped("name", NpgsqlDbType.Varchar, request.Name.Trim())
                        .AddTyped("sku", NpgsqlDbType.Varchar, sku)
                        .AddTyped("product_type", NpgsqlDbType.Text, productType)
                        .AddTyped("variety_id", NpgsqlDbType.Uuid, productType == "blend_mix_cut" ? null : request.CropVarietyId)
                        .AddTyped("net_weight", NpgsqlDbType.Numeric, request.TargetNetWeightGrams)
                        .AddTyped("unit_price", NpgsqlDbType.Numeric, request.UnitPrice)
                        .AddTyped("currency", NpgsqlDbType.Char, EndpointHelpers.TrimOrNull(request.Currency)?.ToUpperInvariant())
                        .AddTyped("shelf_life", NpgsqlDbType.Smallint, request.ExpectedShelfLifeDays is { } days ? (short)days : null)
                        .AddTyped("description", NpgsqlDbType.Text, EndpointHelpers.TrimOrNull(request.Description))
                        .AddTyped("hsn", NpgsqlDbType.Varchar, hsn);
                    productId = (Guid)(await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
                }

                if (productType == "blend_mix_cut")
                {
                    await SaveBlendAsync(connection, transaction, orgId, productId, request.BlendItems!, cancellationToken).ConfigureAwait(false);
                }

                var created = (await ReadProductsAsync(connection, transaction, orgId, "p.id = @id",
                    p => p.AddTyped("id", NpgsqlDbType.Uuid, productId), cancellationToken).ConfigureAwait(false)).First();
                return Results.Created($"/api/v1/products/{productId}", created);
            }, cancellationToken).ConfigureAwait(false);
        })
        .WithName("CreateProduct")
        .RequirePermission("crops:manage");

        group.MapPatch("/{id:guid}", async (
            Guid id,
            UpdateProductRequest request,
            ClaimsPrincipal user,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            var errors = ValidateUpdate(request, out var sku, out var hsn);
            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            var orgId = tenant.FarmId.Value;
            return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (connection, transaction) =>
            {
                string productType;
                await using (var lookup = EndpointHelpers.Sql(connection, transaction,
                    "select product_type::text, updated_at from public.products where id = @id and organization_id = @org_id for update"))
                {
                    lookup.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                    await using var reader = await lookup.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        return EndpointHelpers.NotFound("Product not found.");
                    }

                    productType = reader.GetString(0);
                    if (EndpointHelpers.StaleCopy(request.ExpectedUpdatedAt, reader.GetFieldValue<DateTimeOffset>(1)) is { } stale)
                    {
                        return stale;
                    }
                }

                if (request.BlendItems is not null && productType != "blend_mix_cut")
                {
                    return EndpointHelpers.Invalid(nameof(request.BlendItems), "Only blend products have blend items.");
                }

                await using (var update = EndpointHelpers.Sql(connection, transaction, """
                    update public.products
                    set name = coalesce(@name, name),
                        sku = coalesce(@sku, sku),
                        unit_price = coalesce(@unit_price, unit_price),
                        target_net_weight_grams = case when @clear_net_weight then null else coalesce(@net_weight, target_net_weight_grams) end,
                        expected_shelf_life_days = coalesce(@shelf_life, expected_shelf_life_days),
                        description = coalesce(@description, description),
                        hsn_sac_code = case when @set_hsn then @hsn else hsn_sac_code end,
                        is_active = coalesce(@is_active, is_active)
                    where id = @id and organization_id = @org_id
                    """))
                {
                    update.Parameters
                        .AddTyped("name", NpgsqlDbType.Varchar, EndpointHelpers.TrimOrNull(request.Name))
                        .AddTyped("sku", NpgsqlDbType.Varchar, sku)
                        .AddTyped("unit_price", NpgsqlDbType.Numeric, request.UnitPrice)
                        .AddTyped("clear_net_weight", NpgsqlDbType.Boolean, request.TargetNetWeightGrams is 0)
                        .AddTyped("net_weight", NpgsqlDbType.Numeric, request.TargetNetWeightGrams is > 0 ? request.TargetNetWeightGrams : null)
                        .AddTyped("shelf_life", NpgsqlDbType.Smallint, request.ExpectedShelfLifeDays is { } days ? (short)days : null)
                        .AddTyped("description", NpgsqlDbType.Text, request.Description?.Trim())
                        .AddTyped("set_hsn", NpgsqlDbType.Boolean, request.HsnSacCode is not null)
                        .AddTyped("hsn", NpgsqlDbType.Varchar, hsn)
                        .AddTyped("is_active", NpgsqlDbType.Boolean, request.IsActive)
                        .AddTyped("id", NpgsqlDbType.Uuid, id)
                        .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                    await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                if (request.BlendItems is not null)
                {
                    await SaveBlendAsync(connection, transaction, orgId, id, request.BlendItems, cancellationToken).ConfigureAwait(false);
                }

                var updated = (await ReadProductsAsync(connection, transaction, orgId, "p.id = @id",
                    p => p.AddTyped("id", NpgsqlDbType.Uuid, id), cancellationToken).ConfigureAwait(false)).First();
                return Results.Ok(updated);
            }, cancellationToken).ConfigureAwait(false);
        })
        .WithName("UpdateProduct")
        .RequirePermission("crops:manage");

        group.MapDelete("/{id:guid}", async (
            Guid id,
            ClaimsPrincipal user,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            var orgId = tenant.FarmId.Value;
            return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (connection, transaction) =>
            {
                await using (var lookup = EndpointHelpers.Sql(connection, transaction,
                    "select 1 from public.products where id = @id and organization_id = @org_id for update"))
                {
                    lookup.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                    if (await lookup.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
                    {
                        return EndpointHelpers.NotFound("Product not found.");
                    }
                }

                // Products referenced by stock, orders, price lists or
                // subscriptions must stay for history, so a foreign-key
                // failure falls back to deactivating the product.
                await transaction.SaveAsync("delete_product", cancellationToken).ConfigureAwait(false);
                try
                {
                    await using var delete = EndpointHelpers.Sql(connection, transaction, """
                        delete from public.product_recipe_items where product_id = @id and organization_id = @org_id;
                        delete from public.products where id = @id and organization_id = @org_id;
                        """);
                    delete.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                    await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    return Results.Ok(new DeleteProductResponse(id, "deleted"));
                }
                catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.ForeignKeyViolation)
                {
                    await transaction.RollbackAsync("delete_product", cancellationToken).ConfigureAwait(false);
                }

                await using var deactivate = EndpointHelpers.Sql(connection, transaction,
                    "update public.products set is_active = false where id = @id and organization_id = @org_id");
                deactivate.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                await deactivate.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                return Results.Ok(new DeleteProductResponse(id, "deactivated"));
            }, cancellationToken).ConfigureAwait(false);
        })
        .WithName("DeleteProduct")
        .RequirePermission("crops:manage");

        return app;
    }

    public static Dictionary<string, string[]> ValidateCreate(CreateProductRequest request, out string productType, out string sku, out string? hsn)
    {
        var errors = new Dictionary<string, string[]>();
        if (!ZohoBooksSync.TryHsn(request.HsnSacCode, out hsn))
        {
            errors[nameof(request.HsnSacCode)] = [HsnError];
        }

        var hasBlend = request.BlendItems is { Count: > 0 };
        productType = EndpointHelpers.TrimOrNull(request.ProductType)?.ToLowerInvariant()
            ?? (hasBlend ? "blend_mix_cut" : "single_variety_cut");
        sku = EndpointHelpers.ToCode(string.IsNullOrWhiteSpace(request.Sku) ? request.Name ?? string.Empty : request.Sku);

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            errors[nameof(request.Name)] = ["Name is required."];
        }

        if (!EndpointHelpers.IsValidCode(sku))
        {
            errors[nameof(request.Sku)] = ["SKU must have 2-50 letters, numbers, hyphens or underscores."];
        }

        if (!ProductTypes.Contains(productType))
        {
            errors[nameof(request.ProductType)] = [$"Product type must be one of: {string.Join(", ", ProductTypes)}."];
        }
        else if (productType == "single_variety_cut" && request.CropVarietyId is null)
        {
            errors[nameof(request.CropVarietyId)] = ["A single-variety product needs a crop variety."];
        }
        else if (productType == "blend_mix_cut")
        {
            if (request.CropVarietyId is not null)
            {
                errors[nameof(request.CropVarietyId)] = ["A blend product takes its varieties from blendItems, not cropVarietyId."];
            }

            if (ValidateBlend(request.BlendItems) is { } blendError)
            {
                errors[nameof(request.BlendItems)] = [blendError];
            }
        }
        else if (hasBlend)
        {
            errors[nameof(request.BlendItems)] = ["Only blend products have blend items."];
        }

        AddCommonErrors(errors, request.UnitPrice, request.TargetNetWeightGrams, request.ExpectedShelfLifeDays);

        if (request.Currency is { } currency && !System.Text.RegularExpressions.Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
        {
            errors[nameof(request.Currency)] = ["Currency must be a 3-letter ISO code."];
        }

        return errors;
    }

    public static Dictionary<string, string[]> ValidateUpdate(UpdateProductRequest request, out string? sku, out string? hsn)
    {
        var errors = new Dictionary<string, string[]>();
        sku = null;
        if (!ZohoBooksSync.TryHsn(request.HsnSacCode, out hsn))
        {
            errors[nameof(request.HsnSacCode)] = [HsnError];
        }

        if (request.Name is not null && string.IsNullOrWhiteSpace(request.Name))
        {
            errors[nameof(request.Name)] = ["Name cannot be blank."];
        }

        if (!string.IsNullOrWhiteSpace(request.Sku))
        {
            sku = EndpointHelpers.ToCode(request.Sku);
            if (!EndpointHelpers.IsValidCode(sku))
            {
                errors[nameof(request.Sku)] = ["SKU must have 2-50 letters, numbers, hyphens or underscores."];
            }
        }

        if (request.BlendItems is not null && ValidateBlend(request.BlendItems) is { } blendError)
        {
            errors[nameof(request.BlendItems)] = [blendError];
        }

        AddCommonErrors(errors, request.UnitPrice, request.TargetNetWeightGrams is 0 ? null : request.TargetNetWeightGrams, request.ExpectedShelfLifeDays);
        return errors;
    }

    /// <summary>Blend recipes need at least two distinct varieties whose percentages total exactly 100.</summary>
    public static string? ValidateBlend(IReadOnlyList<ProductBlendItem>? items)
    {
        if (items is null || items.Count < 2)
        {
            return "A blend needs at least two varieties.";
        }

        if (items.Any(i => i.CropVarietyId == Guid.Empty))
        {
            return "Every blend item needs a crop variety.";
        }

        if (items.Select(i => i.CropVarietyId).Distinct().Count() != items.Count)
        {
            return "Each variety can appear only once in a blend.";
        }

        if (items.Any(i => i.Percentage is <= 0 or > 100))
        {
            return "Each blend percentage must be greater than 0 and at most 100.";
        }

        var total = items.Sum(i => i.Percentage);
        return total == 100m ? null : $"Blend percentages must total 100 (currently {total}).";
    }

    private static void AddCommonErrors(Dictionary<string, string[]> errors, decimal? unitPrice, decimal? netWeight, int? shelfLifeDays)
    {
        if (unitPrice is < 0)
        {
            errors["UnitPrice"] = ["Unit price cannot be negative."];
        }

        if (netWeight is <= 0)
        {
            errors["TargetNetWeightGrams"] = ["Target net weight must be greater than zero."];
        }

        if (shelfLifeDays is <= 0 or > short.MaxValue)
        {
            errors["ExpectedShelfLifeDays"] = ["Shelf life must be a positive number of days."];
        }
    }

    private static async Task SaveBlendAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid productId,
        IReadOnlyList<ProductBlendItem> items,
        CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Serialize(items.Select(i => new Dictionary<string, object?>
        {
            ["crop_variety_id"] = i.CropVarietyId,
            ["percentage"] = i.Percentage,
            ["notes"] = EndpointHelpers.TrimOrNull(i.Notes),
        }));

        await using var save = EndpointHelpers.Sql(connection, transaction, "select public.save_product_blend_recipe(@org_id, @product_id, @items)");
        save.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("product_id", NpgsqlDbType.Uuid, productId)
            .AddTyped("items", NpgsqlDbType.Jsonb, payload);
        await save.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<List<ProductResponse>> ReadProductsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        Guid orgId,
        string filter,
        Action<NpgsqlParameterCollection> bind,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            select p.id, p.name, p.sku, p.product_type::text, p.crop_variety_id, v.name,
                   p.target_net_weight_grams, p.unit_price, p.currency::text, p.expected_shelf_life_days,
                   p.description, p.is_active,
                   coalesce((
                       select jsonb_agg(jsonb_build_object(
                                  'cropVarietyId', i.crop_variety_id,
                                  'percentage', i.percentage,
                                  'notes', i.notes) order by i.percentage desc)::text
                       from public.product_recipe_items i
                       where i.product_id = p.id and i.organization_id = p.organization_id), '[]'),
                   p.tax_rate_percent, p.hsn_sac_code, p.updated_at
            from public.products p
            left join public.crop_varieties v on v.id = p.crop_variety_id and v.organization_id = p.organization_id
            where p.organization_id = @org_id and {filter}
            order by p.name
            limit 500
            """, connection, transaction);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        bind(command.Parameters);

        var products = new List<ProductResponse>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            products.Add(new ProductResponse(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetGuid(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetDecimal(6),
                reader.GetDecimal(7),
                reader.GetDecimal(13),
                reader.GetString(8).Trim(),
                reader.GetInt16(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.GetBoolean(11),
                JsonSerializer.Deserialize<List<ProductBlendItem>>(reader.GetString(12), BlendJson) ?? [],
                reader.IsDBNull(14) ? null : reader.GetString(14))
            {
                UpdatedAt = reader.GetFieldValue<DateTimeOffset>(15),
            });
        }

        return products;
    }

    private static readonly JsonSerializerOptions BlendJson = new(JsonSerializerDefaults.Web);
}

public sealed record ProductBlendItem(Guid CropVarietyId, decimal Percentage, string? Notes);

public sealed record ProductResponse(
    Guid Id,
    string Name,
    string Sku,
    string ProductType,
    Guid? CropVarietyId,
    string? CropVarietyName,
    decimal? TargetNetWeightGrams,
    decimal UnitPrice,
    decimal TaxRatePercent,
    string Currency,
    int ExpectedShelfLifeDays,
    string? Description,
    bool IsActive,
    IReadOnlyList<ProductBlendItem> BlendItems,
    string? HsnSacCode)
{
    /// <summary>Send back as expectedUpdatedAt when editing, so a change made meanwhile isn't overwritten.</summary>
    public DateTimeOffset UpdatedAt { get; init; }
}

public sealed record CreateProductRequest
{
    public string Name { get; init; } = string.Empty;
    public string? Sku { get; init; }
    public string? ProductType { get; init; }
    public Guid? CropVarietyId { get; init; }
    public IReadOnlyList<ProductBlendItem>? BlendItems { get; init; }
    public decimal? TargetNetWeightGrams { get; init; }
    public decimal UnitPrice { get; init; }
    public string? Currency { get; init; }
    public int? ExpectedShelfLifeDays { get; init; }
    public string? Description { get; init; }
    public string? HsnSacCode { get; init; }
}

public sealed record UpdateProductRequest
{
    public string? Name { get; init; }
    public string? Sku { get; init; }
    public decimal? UnitPrice { get; init; }
    public decimal? TargetNetWeightGrams { get; init; }
    public int? ExpectedShelfLifeDays { get; init; }
    public string? Description { get; init; }
    public bool? IsActive { get; init; }
    public IReadOnlyList<ProductBlendItem>? BlendItems { get; init; }

    /// <summary>Null leaves the code as it is; an empty string clears it.</summary>
    public string? HsnSacCode { get; init; }

    /// <summary>The product's updatedAt when the caller loaded it; a newer stored copy is a 409.</summary>
    public DateTimeOffset? ExpectedUpdatedAt { get; init; }
}

public sealed record DeleteProductResponse(Guid Id, string Outcome);
