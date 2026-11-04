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
                if (request.PublishBranded == true && !await BrandedAppActiveAsync(connection, transaction, orgId, cancellationToken).ConfigureAwait(false))
                {
                    return EndpointHelpers.Invalid(nameof(request.PublishBranded), "The branded app add-on is not active.");
                }

                Guid productId;
                await using (var insert = EndpointHelpers.Sql(connection, transaction, """
                    insert into public.products
                        (organization_id, name, sku, product_type, crop_id, target_net_weight_grams,
                         unit_price, currency, expected_shelf_life_days, description, hsn_sac_code,
                         sale_price, sale_starts_on, sale_ends_on, sold_out, back_on,
                         publish_tatsoi, publish_shiso, publish_branded)
                    values (@org_id, @name, @sku, @product_type::product_type, @variety_id, @net_weight,
                            @unit_price, coalesce(@currency, (select currency from public.organizations where id = @org_id)),
                            coalesce(@shelf_life, 10), @description, @hsn,
                            @sale_price, @sale_starts, @sale_ends, @sold_out, case when @sold_out then @back_on else null end,
                            coalesce(@publish_tatsoi, true), coalesce(@publish_shiso, false), coalesce(@publish_branded, false))
                    returning id
                    """))
                {
                    insert.Parameters
                        .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                        .AddTyped("name", NpgsqlDbType.Varchar, request.Name.Trim())
                        .AddTyped("sku", NpgsqlDbType.Varchar, sku)
                        .AddTyped("product_type", NpgsqlDbType.Text, productType)
                        .AddTyped("variety_id", NpgsqlDbType.Uuid, productType == "blend_mix_cut" ? null : request.CropId)
                        .AddTyped("net_weight", NpgsqlDbType.Numeric, request.TargetNetWeightGrams)
                        .AddTyped("unit_price", NpgsqlDbType.Numeric, request.UnitPrice)
                        .AddTyped("currency", NpgsqlDbType.Char, EndpointHelpers.TrimOrNull(request.Currency)?.ToUpperInvariant())
                        .AddTyped("shelf_life", NpgsqlDbType.Smallint, request.ExpectedShelfLifeDays is { } days ? (short)days : null)
                        .AddTyped("description", NpgsqlDbType.Text, EndpointHelpers.TrimOrNull(request.Description))
                        .AddTyped("hsn", NpgsqlDbType.Varchar, hsn)
                        .AddTyped("sale_price", NpgsqlDbType.Numeric, request.SalePrice)
                        .AddTyped("sale_starts", NpgsqlDbType.Date, request.SaleStartsOn)
                        .AddTyped("sale_ends", NpgsqlDbType.Date, request.SaleEndsOn)
                        .AddTyped("sold_out", NpgsqlDbType.Boolean, request.SoldOut == true)
                        .AddTyped("back_on", NpgsqlDbType.Date, request.BackOn)
                        .AddTyped("publish_tatsoi", NpgsqlDbType.Boolean, request.PublishTatsoi)
                        .AddTyped("publish_shiso", NpgsqlDbType.Boolean, request.PublishShiso)
                        .AddTyped("publish_branded", NpgsqlDbType.Boolean, request.PublishBranded);
                    productId = (Guid)(await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
                }

                if (productType == "blend_mix_cut")
                {
                    await SaveBlendAsync(connection, transaction, orgId, productId, request.BlendItems!, cancellationToken).ConfigureAwait(false);
                }

                if (request.Images is not null)
                {
                    await ReplaceImagesAsync(connection, transaction, orgId, productId, request.Images, cancellationToken).ConfigureAwait(false);
                }

                if (request.Facts is not null)
                {
                    await ReplaceFactsAsync(connection, transaction, orgId, productId, request.Facts, cancellationToken).ConfigureAwait(false);
                }

                if (request.DetailSections is not null)
                {
                    await ReplaceDetailSectionsAsync(connection, transaction, orgId, productId, request.DetailSections, cancellationToken).ConfigureAwait(false);
                }

                if (request.PublishShiso == true
                    && !await HasProductImagesAsync(connection, transaction, orgId, productId, cancellationToken).ConfigureAwait(false))
                {
                    return EndpointHelpers.Invalid(nameof(request.Images), "Shiso needs at least one photo.");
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
                    "select product_type::text from public.products where id = @id and organization_id = @org_id for update"))
                {
                    lookup.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                    if (await lookup.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not string existingType)
                    {
                        return EndpointHelpers.NotFound("Product not found.");
                    }

                    productType = existingType;
                }

                if (request.BlendItems is not null && productType != "blend_mix_cut")
                {
                    return EndpointHelpers.Invalid(nameof(request.BlendItems), "Only blend products have blend items.");
                }

                if (request.PublishBranded == true && !await BrandedAppActiveAsync(connection, transaction, orgId, cancellationToken).ConfigureAwait(false))
                {
                    return EndpointHelpers.Invalid(nameof(request.PublishBranded), "The branded app add-on is not active.");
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
                        is_active = coalesce(@is_active, is_active),
                        sale_price = case when @clear_sale then null when @sale_price is not null then @sale_price else sale_price end,
                        sale_starts_on = case when @clear_sale or @set_sale_window then @sale_starts else sale_starts_on end,
                        sale_ends_on = case when @clear_sale or @set_sale_window then @sale_ends else sale_ends_on end,
                        sold_out = coalesce(@sold_out, sold_out),
                        back_on = case
                            when coalesce(@sold_out, sold_out) = false then null
                            when @sold_out is true then @back_on
                            else back_on end,
                        publish_tatsoi = coalesce(@publish_tatsoi, publish_tatsoi),
                        publish_shiso = coalesce(@publish_shiso, publish_shiso),
                        publish_branded = coalesce(@publish_branded, publish_branded)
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
                        .AddTyped("clear_sale", NpgsqlDbType.Boolean, request.ClearSalePrice)
                        .AddTyped("sale_price", NpgsqlDbType.Numeric, request.SalePrice)
                        .AddTyped("set_sale_window", NpgsqlDbType.Boolean, request.SetSaleWindow)
                        .AddTyped("sale_starts", NpgsqlDbType.Date, request.ClearSalePrice ? null : request.SaleStartsOn)
                        .AddTyped("sale_ends", NpgsqlDbType.Date, request.ClearSalePrice ? null : request.SaleEndsOn)
                        .AddTyped("sold_out", NpgsqlDbType.Boolean, request.SoldOut)
                        .AddTyped("back_on", NpgsqlDbType.Date, request.BackOn)
                        .AddTyped("publish_tatsoi", NpgsqlDbType.Boolean, request.PublishTatsoi)
                        .AddTyped("publish_shiso", NpgsqlDbType.Boolean, request.PublishShiso)
                        .AddTyped("publish_branded", NpgsqlDbType.Boolean, request.PublishBranded)
                        .AddTyped("id", NpgsqlDbType.Uuid, id)
                        .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                    await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                if (request.Images is not null)
                {
                    await ReplaceImagesAsync(connection, transaction, orgId, id, request.Images, cancellationToken).ConfigureAwait(false);
                }

                if (request.Facts is not null)
                {
                    await ReplaceFactsAsync(connection, transaction, orgId, id, request.Facts, cancellationToken).ConfigureAwait(false);
                }

                if (request.DetailSections is not null)
                {
                    await ReplaceDetailSectionsAsync(connection, transaction, orgId, id, request.DetailSections, cancellationToken).ConfigureAwait(false);
                }

                if (request.BlendItems is not null)
                {
                    await SaveBlendAsync(connection, transaction, orgId, id, request.BlendItems, cancellationToken).ConfigureAwait(false);
                }

                await using (var publishCheck = EndpointHelpers.Sql(connection, transaction, """
                    select publish_shiso from public.products
                    where id = @id and organization_id = @org_id
                    """))
                {
                    publishCheck.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                    if (await publishCheck.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true
                        && !await HasProductImagesAsync(connection, transaction, orgId, id, cancellationToken).ConfigureAwait(false))
                    {
                        return EndpointHelpers.Invalid(nameof(request.Images), "Shiso needs at least one photo.");
                    }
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
        sku = EndpointHelpers.ToCode(string.IsNullOrWhiteSpace(request.Sku)
            ? DefaultSku(request.Name, request.TargetNetWeightGrams)
            : request.Sku);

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
        else if (productType == "single_variety_cut" && request.CropId is null)
        {
            errors[nameof(request.CropId)] = ["A single-variety product needs a crop variety."];
        }
        else if (productType == "blend_mix_cut")
        {
            if (request.CropId is not null)
            {
                errors[nameof(request.CropId)] = ["A blend product takes its varieties from blendItems, not cropId."];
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
        AddStorefrontErrors(errors, request.SalePrice, request.UnitPrice, request.SaleStartsOn, request.SaleEndsOn, request.SaleStartsOn is not null || request.SaleEndsOn is not null, request.Images, request.Facts, request.DetailSections, request.SoldOut, request.BackOn);

        if (request.Currency is { } currency && !System.Text.RegularExpressions.Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
        {
            errors[nameof(request.Currency)] = ["Currency must be a 3-letter ISO code."];
        }

        return errors;
    }

    /// <summary>
    /// A missing SKU follows the name. When the pack has a weight, the grams are part of the code
    /// so two sizes of one name stay distinct.
    /// </summary>
    private static string DefaultSku(string? name, decimal? grams)
    {
        if (grams is not > 0)
        {
            return name ?? string.Empty;
        }

        var weight = grams.Value.ToString("0.########", System.Globalization.CultureInfo.InvariantCulture);
        return string.IsNullOrWhiteSpace(name) ? weight : $"{name.Trim()} {weight}";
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
        AddStorefrontErrors(
            errors,
            request.ClearSalePrice ? null : request.SalePrice,
            request.UnitPrice,
            request.SaleStartsOn,
            request.SaleEndsOn,
            request.SetSaleWindow || request.ClearSalePrice,
            request.Images,
            request.Facts,
            request.DetailSections,
            request.SoldOut,
            request.BackOn);
        if (request.ClearSalePrice && request.SalePrice is not null)
        {
            errors[nameof(request.SalePrice)] = ["Clear the sale price, or set a new one, not both."];
        }

        return errors;
    }

    /// <summary>Blend recipes need at least two distinct varieties whose percentages total exactly 100.</summary>
    public static string? ValidateBlend(IReadOnlyList<ProductBlendItem>? items)
    {
        if (items is null || items.Count < 2)
        {
            return "A blend needs at least two varieties.";
        }

        if (items.Any(i => i.CropId == Guid.Empty))
        {
            return "Every blend item needs a crop variety.";
        }

        if (items.Select(i => i.CropId).Distinct().Count() != items.Count)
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

    /// <summary>
    /// Sale price sits below the regular price. A window needs both dates. Photos and facts
    /// are replaced as a whole list when sent.
    /// </summary>
    public static void AddStorefrontErrors(
        Dictionary<string, string[]> errors,
        decimal? salePrice,
        decimal? unitPrice,
        DateOnly? saleStarts,
        DateOnly? saleEnds,
        bool setWindow,
        IReadOnlyList<ProductImageInput>? images,
        IReadOnlyList<ProductFactInput>? facts,
        IReadOnlyList<ProductDetailSectionInput>? detailSections,
        bool? soldOut,
        DateOnly? backOn)
    {
        if (salePrice is < 0)
        {
            errors["SalePrice"] = ["Sale price cannot be negative."];
        }
        else if (salePrice is not null && unitPrice is not null && salePrice >= unitPrice)
        {
            errors["SalePrice"] = ["Sale price must be below the regular price."];
        }

        if (setWindow && salePrice is null && (saleStarts is not null || saleEnds is not null))
        {
            errors["SalePrice"] = ["A sale window needs a sale price."];
        }

        if (setWindow && (saleStarts is null ^ saleEnds is null))
        {
            errors["SaleEndsOn"] = ["Set both sale dates, or neither."];
        }
        else if (saleStarts is not null && saleEnds is not null && saleEnds < saleStarts)
        {
            errors["SaleEndsOn"] = ["The sale end is before the start."];
        }

        if (soldOut == false && backOn is not null)
        {
            errors["BackOn"] = ["A return date is only for an out-of-stock product."];
        }

        if (ValidateImages(images) is { } imageError)
        {
            errors["Images"] = [imageError];
        }

        if (ValidateFacts(facts) is { } factError)
        {
            errors["Facts"] = [factError];
        }

        if (ValidateDetailSections(detailSections) is { } sectionError)
        {
            errors["DetailSections"] = [sectionError];
        }
    }

    public static string? ValidateImages(IReadOnlyList<ProductImageInput>? images)
    {
        if (images is null)
        {
            return null;
        }

        if (images.Count > 6)
        {
            return "A product can have at most 6 photos.";
        }

        foreach (var image in images)
        {
            var url = image.PublicUrl?.Trim() ?? string.Empty;
            if (url.Length is 0 or > 2048 || !Uri.TryCreate(url, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("http" or "https"))
            {
                return "Each photo needs an http or https URL.";
            }

            var path = image.StoragePath?.Trim() ?? string.Empty;
            if (path.Length is 0 or > 512)
            {
                return "Each photo needs a storage path.";
            }

            if (image.AltText is { } alt && alt.Trim().Length > 200)
            {
                return "Photo descriptions can be at most 200 characters.";
            }
        }

        return null;
    }

    public static string? ValidateFacts(IReadOnlyList<ProductFactInput>? facts)
    {
        if (facts is null)
        {
            return null;
        }

        if (facts.Count > 20)
        {
            return "A product can have at most 20 facts.";
        }

        var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fact in facts)
        {
            var label = fact.Label?.Trim() ?? string.Empty;
            var value = fact.Value?.Trim() ?? string.Empty;
            if (label.Length is 0 or > 40 || value.Length is 0 or > 80)
            {
                return "Each fact needs a label (up to 40 characters) and a value (up to 80).";
            }

            if (!labels.Add(label))
            {
                return "Each fact label can be used only once.";
            }
        }

        return null;
    }

    private static readonly HashSet<string> DetailSectionFormats = new(StringComparer.Ordinal)
    {
        "paragraph", "bullets", "table",
    };

    /// <summary>TipTap textStyle colors farms may use in section bodies.</summary>
    private static readonly HashSet<string> DetailSectionColors = new(StringComparer.OrdinalIgnoreCase)
    {
        "#0F172A", "#334155", "#64748B", "#047857", "#B45309", "#B91C1C", "#1D4ED8",
    };

    public static string? ValidateDetailSections(IReadOnlyList<ProductDetailSectionInput>? sections)
    {
        if (sections is null)
        {
            return null;
        }

        if (sections.Count > 5)
        {
            return "A product can have at most 5 detail sections.";
        }

        foreach (var section in sections)
        {
            var title = section.Title?.Trim() ?? string.Empty;
            if (title.Length is 0 or > 80)
            {
                return "Each section needs a title of at most 80 characters.";
            }

            var format = section.Format?.Trim().ToLowerInvariant() ?? string.Empty;
            if (!DetailSectionFormats.Contains(format))
            {
                return "Each section format must be paragraph, bullets, or table.";
            }

            if (section.Note is { } note)
            {
                var trimmed = note.Trim();
                if (trimmed.Length is 0 or > 500)
                {
                    return "A section note can be at most 500 characters.";
                }
            }

            if (section.Body.ValueKind is not JsonValueKind.Object)
            {
                return "Each section body must be a JSON object.";
            }

            var raw = section.Body.GetRawText();
            if (raw.Length > 50_000)
            {
                return "A section body is too large.";
            }

            if (ContainsDisallowedColor(section.Body))
            {
                return "Section text can only use the farm color palette.";
            }
        }

        return null;
    }

    private static bool ContainsDisallowedColor(JsonElement node)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                if (node.TryGetProperty("attrs", out var attrs)
                    && attrs.ValueKind == JsonValueKind.Object
                    && attrs.TryGetProperty("color", out var color)
                    && color.ValueKind == JsonValueKind.String)
                {
                    var value = color.GetString() ?? string.Empty;
                    if (value.Length > 0 && !DetailSectionColors.Contains(value))
                    {
                        return true;
                    }
                }

                foreach (var property in node.EnumerateObject())
                {
                    if (ContainsDisallowedColor(property.Value))
                    {
                        return true;
                    }
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in node.EnumerateArray())
                {
                    if (ContainsDisallowedColor(item))
                    {
                        return true;
                    }
                }

                break;
        }

        return false;
    }

    private static async Task<bool> BrandedAppActiveAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, CancellationToken cancellationToken)
    {
        await using var command = EndpointHelpers.Sql(connection, transaction,
            "select branded_app_status from public.organizations where id = @org_id");
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is "active";
    }

    private static async Task<bool> HasProductImagesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid productId,
        CancellationToken cancellationToken)
    {
        await using var command = EndpointHelpers.Sql(connection, transaction, """
            select exists(
                select 1 from public.product_images
                where product_id = @product_id and organization_id = @org_id)
            """);
        command.Parameters.AddTyped("product_id", NpgsqlDbType.Uuid, productId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    private static async Task ReplaceImagesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid productId,
        IReadOnlyList<ProductImageInput> images,
        CancellationToken cancellationToken)
    {
        await using (var delete = EndpointHelpers.Sql(connection, transaction,
            "delete from public.product_images where product_id = @product_id and organization_id = @org_id"))
        {
            delete.Parameters.AddTyped("product_id", NpgsqlDbType.Uuid, productId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        short order = 1;
        foreach (var image in images)
        {
            await using var insert = EndpointHelpers.Sql(connection, transaction, """
                insert into public.product_images (organization_id, product_id, storage_path, public_url, alt_text, sort_order)
                values (@org_id, @product_id, @path, @url, @alt, @sort)
                """);
            insert.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("product_id", NpgsqlDbType.Uuid, productId)
                .AddTyped("path", NpgsqlDbType.Text, image.StoragePath.Trim())
                .AddTyped("url", NpgsqlDbType.Text, image.PublicUrl.Trim())
                .AddTyped("alt", NpgsqlDbType.Text, EndpointHelpers.TrimOrNull(image.AltText))
                .AddTyped("sort", NpgsqlDbType.Smallint, order++);
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task ReplaceFactsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid productId,
        IReadOnlyList<ProductFactInput> facts,
        CancellationToken cancellationToken)
    {
        await using (var delete = EndpointHelpers.Sql(connection, transaction,
            "delete from public.product_facts where product_id = @product_id and organization_id = @org_id"))
        {
            delete.Parameters.AddTyped("product_id", NpgsqlDbType.Uuid, productId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        short position = 1;
        foreach (var fact in facts)
        {
            await using var insert = EndpointHelpers.Sql(connection, transaction, """
                insert into public.product_facts (organization_id, product_id, position, label, value)
                values (@org_id, @product_id, @position, @label, @value)
                """);
            insert.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("product_id", NpgsqlDbType.Uuid, productId)
                .AddTyped("position", NpgsqlDbType.Smallint, position++)
                .AddTyped("label", NpgsqlDbType.Varchar, fact.Label.Trim())
                .AddTyped("value", NpgsqlDbType.Varchar, fact.Value.Trim());
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task ReplaceDetailSectionsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid productId,
        IReadOnlyList<ProductDetailSectionInput> sections,
        CancellationToken cancellationToken)
    {
        await using (var delete = EndpointHelpers.Sql(connection, transaction,
            "delete from public.product_detail_sections where product_id = @product_id and organization_id = @org_id"))
        {
            delete.Parameters.AddTyped("product_id", NpgsqlDbType.Uuid, productId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        short order = 1;
        foreach (var section in sections)
        {
            await using var insert = EndpointHelpers.Sql(connection, transaction, """
                insert into public.product_detail_sections
                    (organization_id, product_id, sort_order, title, format, note, body)
                values (@org_id, @product_id, @sort, @title, @format, @note, @body)
                """);
            insert.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("product_id", NpgsqlDbType.Uuid, productId)
                .AddTyped("sort", NpgsqlDbType.Smallint, order++)
                .AddTyped("title", NpgsqlDbType.Varchar, section.Title.Trim())
                .AddTyped("format", NpgsqlDbType.Text, section.Format.Trim().ToLowerInvariant())
                .AddTyped("note", NpgsqlDbType.Text, EndpointHelpers.TrimOrNull(section.Note))
                .AddTyped("body", NpgsqlDbType.Jsonb, section.Body.GetRawText());
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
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
            ["crop_id"] = i.CropId,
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
            select p.id, p.name, p.sku, p.product_type::text, p.crop_id, v.name,
                   p.target_net_weight_grams, p.unit_price, p.currency::text, p.expected_shelf_life_days,
                   p.description, p.is_active,
                   coalesce((
                       select jsonb_agg(jsonb_build_object(
                                  'cropId', i.crop_id,
                                  'percentage', i.percentage,
                                  'notes', i.notes) order by i.percentage desc)::text
                       from public.product_recipe_items i
                       where i.product_id = p.id and i.organization_id = p.organization_id), '[]'),
                   p.tax_rate_percent, p.hsn_sac_code,
                   p.sale_price, p.sale_starts_on, p.sale_ends_on, p.sold_out, p.back_on,
                   p.publish_tatsoi, p.publish_shiso, p.publish_branded,
                   coalesce((
                       select jsonb_agg(jsonb_build_object(
                                  'publicUrl', img.public_url,
                                  'storagePath', img.storage_path,
                                  'altText', img.alt_text,
                                  'sortOrder', img.sort_order) order by img.sort_order)::text
                       from public.product_images img
                       where img.product_id = p.id and img.organization_id = p.organization_id), '[]'),
                   coalesce((
                       select jsonb_agg(jsonb_build_object(
                                  'label', f.label,
                                  'value', f.value) order by f.position)::text
                       from public.product_facts f
                       where f.product_id = p.id and f.organization_id = p.organization_id), '[]'),
                   coalesce((
                       select jsonb_agg(jsonb_build_object(
                                  'title', s.title,
                                  'format', s.format,
                                  'note', s.note,
                                  'body', s.body) order by s.sort_order)::text
                       from public.product_detail_sections s
                       where s.product_id = p.id and s.organization_id = p.organization_id), '[]'),
                   coalesce((
                       select jsonb_agg(jsonb_build_object(
                                  'id', sib.id,
                                  'name', sib.name,
                                  'targetNetWeightGrams', sib.target_net_weight_grams,
                                  'unitPrice', sib.unit_price,
                                  'salePrice', sib.sale_price,
                                  'soldOut', sib.sold_out,
                                  'publishShiso', sib.publish_shiso) order by sib.target_net_weight_grams nulls last, sib.name)::text
                       from public.products sib
                       where sib.organization_id = p.organization_id
                         and sib.is_active
                         and p.crop_id is not null
                         and sib.crop_id = p.crop_id), '[]')
            from public.products p
            left join public.crops v on v.id = p.crop_id and v.organization_id = p.organization_id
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
                reader.IsDBNull(14) ? null : reader.GetString(14),
                reader.IsDBNull(15) ? null : reader.GetDecimal(15),
                reader.IsDBNull(16) ? null : reader.GetFieldValue<DateOnly>(16),
                reader.IsDBNull(17) ? null : reader.GetFieldValue<DateOnly>(17),
                reader.GetBoolean(18),
                reader.IsDBNull(19) ? null : reader.GetFieldValue<DateOnly>(19),
                reader.GetBoolean(20),
                reader.GetBoolean(21),
                reader.GetBoolean(22),
                JsonSerializer.Deserialize<List<ProductImageResponse>>(reader.GetString(23), BlendJson) ?? [],
                JsonSerializer.Deserialize<List<ProductFactResponse>>(reader.GetString(24), BlendJson) ?? [],
                JsonSerializer.Deserialize<List<ProductDetailSectionResponse>>(reader.GetString(25), BlendJson) ?? [],
                JsonSerializer.Deserialize<List<ProductPackSiblingResponse>>(reader.GetString(26), BlendJson) ?? []));
        }

        return products;
    }

    private static readonly JsonSerializerOptions BlendJson = new(JsonSerializerDefaults.Web);
}

public sealed record ProductBlendItem(Guid CropId, decimal Percentage, string? Notes);

public sealed record ProductResponse(
    Guid Id,
    string Name,
    string Sku,
    string ProductType,
    Guid? CropId,
    string? CropName,
    decimal? TargetNetWeightGrams,
    decimal UnitPrice,
    decimal TaxRatePercent,
    string Currency,
    int ExpectedShelfLifeDays,
    string? Description,
    bool IsActive,
    IReadOnlyList<ProductBlendItem> BlendItems,
    string? HsnSacCode,
    decimal? SalePrice = null,
    DateOnly? SaleStartsOn = null,
    DateOnly? SaleEndsOn = null,
    bool SoldOut = false,
    DateOnly? BackOn = null,
    bool PublishTatsoi = true,
    bool PublishShiso = false,
    bool PublishBranded = false,
    IReadOnlyList<ProductImageResponse>? Images = null,
    IReadOnlyList<ProductFactResponse>? Facts = null,
    IReadOnlyList<ProductDetailSectionResponse>? DetailSections = null,
    IReadOnlyList<ProductPackSiblingResponse>? PackSiblings = null);

public sealed record CreateProductRequest
{
    public string Name { get; init; } = string.Empty;
    public string? Sku { get; init; }
    public string? ProductType { get; init; }
    public Guid? CropId { get; init; }
    public IReadOnlyList<ProductBlendItem>? BlendItems { get; init; }
    public decimal? TargetNetWeightGrams { get; init; }
    public decimal UnitPrice { get; init; }
    public string? Currency { get; init; }
    public int? ExpectedShelfLifeDays { get; init; }
    public string? Description { get; init; }
    public string? HsnSacCode { get; init; }
    public decimal? SalePrice { get; init; }
    public DateOnly? SaleStartsOn { get; init; }
    public DateOnly? SaleEndsOn { get; init; }
    public bool? SoldOut { get; init; }
    public DateOnly? BackOn { get; init; }
    public bool? PublishTatsoi { get; init; }
    public bool? PublishShiso { get; init; }
    public bool? PublishBranded { get; init; }
    public IReadOnlyList<ProductImageInput>? Images { get; init; }
    public IReadOnlyList<ProductFactInput>? Facts { get; init; }
    public IReadOnlyList<ProductDetailSectionInput>? DetailSections { get; init; }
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
    public decimal? SalePrice { get; init; }
    public bool ClearSalePrice { get; init; }
    public bool SetSaleWindow { get; init; }
    public DateOnly? SaleStartsOn { get; init; }
    public DateOnly? SaleEndsOn { get; init; }
    public bool? SoldOut { get; init; }
    public DateOnly? BackOn { get; init; }
    public bool? PublishTatsoi { get; init; }
    public bool? PublishShiso { get; init; }
    public bool? PublishBranded { get; init; }
    public IReadOnlyList<ProductImageInput>? Images { get; init; }
    public IReadOnlyList<ProductFactInput>? Facts { get; init; }
    public IReadOnlyList<ProductDetailSectionInput>? DetailSections { get; init; }
}

public sealed record ProductImageInput(string PublicUrl, string StoragePath, string? AltText);

public sealed record ProductImageResponse(string PublicUrl, string StoragePath, string? AltText, int SortOrder);

public sealed record ProductFactInput(string Label, string Value);

public sealed record ProductFactResponse(string Label, string Value);

public sealed record ProductDetailSectionInput(string Title, string Format, JsonElement Body, string? Note = null);

public sealed record ProductDetailSectionResponse(string Title, string Format, JsonElement Body, string? Note = null);

public sealed record ProductPackSiblingResponse(
    Guid Id,
    string Name,
    decimal? TargetNetWeightGrams,
    decimal UnitPrice,
    decimal? SalePrice,
    bool SoldOut,
    bool PublishShiso);

public sealed record DeleteProductResponse(Guid Id, string Outcome);
