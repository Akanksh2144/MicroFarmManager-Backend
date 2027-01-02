using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Banners, categories, and coupons the farm places on Shiso and the branded app.
/// </summary>
public static partial class StorefrontPanelEndpoints
{
    private static readonly string[] ViewPermissions = ["crops:view", "crops:manage"];
    private static readonly string[] ManagePermissions = ["crops:manage"];
    private const int CouponUseDays = 30;
    private const int MaxCategories = 100;

    private const int MaxCategoryProducts = 2000;
    private const int MaxCategoryWords = 300;

    /// <summary>What can fill a category by itself: an offer today, or being added in the last 30 days.</summary>
    private static readonly string[] CategoryRules = ["on_offer", "new"];

    private static readonly string[] Destinations = ["none", "product", "flash_sales", "category", "refer"];

    public static IEndpointRouteBuilder MapStorefrontPanelEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/storefront").RequireAuthorization().RequireActiveMember();

        group.MapGet("/banners", (NpgsqlDataSource dataSource, ITenantContext tenant, CancellationToken cancellationToken) =>
            ListBannersAsync(dataSource, tenant.FarmId.Value, cancellationToken))
            .WithName("ListStorefrontBanners")
            .RequirePermission(ViewPermissions);

        group.MapPost("/banners", (StorefrontBannerWrite request, ClaimsPrincipal user, NpgsqlDataSource dataSource, ITenantContext tenant, CancellationToken cancellationToken) =>
            SaveBannerAsync(null, request, user, dataSource, tenant.FarmId.Value, cancellationToken))
            .WithName("CreateStorefrontBanner")
            .RequirePermission(ManagePermissions);

        group.MapPatch("/banners/{id:guid}", (Guid id, StorefrontBannerWrite request, ClaimsPrincipal user, NpgsqlDataSource dataSource, ITenantContext tenant, CancellationToken cancellationToken) =>
            SaveBannerAsync(id, request, user, dataSource, tenant.FarmId.Value, cancellationToken))
            .WithName("UpdateStorefrontBanner")
            .RequirePermission(ManagePermissions);

        group.MapDelete("/banners/{id:guid}", (Guid id, ClaimsPrincipal user, NpgsqlDataSource dataSource, ITenantContext tenant, CancellationToken cancellationToken) =>
            DeleteAsync("storefront_banners", id, "Banner", user, dataSource, tenant.FarmId.Value, cancellationToken))
            .WithName("DeleteStorefrontBanner")
            .RequirePermission(ManagePermissions);

        group.MapPut("/banners/order", (StorefrontOrderWrite request, ClaimsPrincipal user, NpgsqlDataSource dataSource, ITenantContext tenant, CancellationToken cancellationToken) =>
            ReorderAsync("storefront_banners", request, user, dataSource, tenant.FarmId.Value, cancellationToken))
            .WithName("ReorderStorefrontBanners")
            .RequirePermission(ManagePermissions);

        group.MapGet("/categories", (NpgsqlDataSource dataSource, ITenantContext tenant, CancellationToken cancellationToken) =>
            ListCategoriesAsync(dataSource, tenant.FarmId.Value, cancellationToken))
            .WithName("ListStorefrontCategories")
            .RequirePermission(ViewPermissions);

        group.MapPost("/categories", (StorefrontCategoryWrite request, ClaimsPrincipal user, NpgsqlDataSource dataSource, ITenantContext tenant, CancellationToken cancellationToken) =>
            SaveCategoryAsync(null, request, user, dataSource, tenant.FarmId.Value, cancellationToken))
            .WithName("CreateStorefrontCategory")
            .RequirePermission(ManagePermissions);

        group.MapPatch("/categories/{id:guid}", (Guid id, StorefrontCategoryWrite request, ClaimsPrincipal user, NpgsqlDataSource dataSource, ITenantContext tenant, CancellationToken cancellationToken) =>
            SaveCategoryAsync(id, request, user, dataSource, tenant.FarmId.Value, cancellationToken))
            .WithName("UpdateStorefrontCategory")
            .RequirePermission(ManagePermissions);

        group.MapDelete("/categories/{id:guid}", (Guid id, ClaimsPrincipal user, NpgsqlDataSource dataSource, ITenantContext tenant, CancellationToken cancellationToken) =>
            DeleteCategoryAsync(id, user, dataSource, tenant.FarmId.Value, cancellationToken))
            .WithName("DeleteStorefrontCategory")
            .RequirePermission(ManagePermissions);

        group.MapPut("/categories/order", (StorefrontOrderWrite request, ClaimsPrincipal user, NpgsqlDataSource dataSource, ITenantContext tenant, CancellationToken cancellationToken) =>
            ReorderAsync("storefront_categories", request, user, dataSource, tenant.FarmId.Value, cancellationToken))
            .WithName("ReorderStorefrontCategories")
            .RequirePermission(ManagePermissions);

        group.MapGet("/coupons", (NpgsqlDataSource dataSource, ITenantContext tenant, IPermissionChecker permissions, CancellationToken cancellationToken) =>
            ListCouponsAsync(dataSource, tenant.FarmId.Value, permissions, cancellationToken))
            .WithName("ListStorefrontCoupons")
            .RequirePermission(ViewPermissions);

        group.MapGet("/coupons/{id:guid}/redemptions", (Guid id, NpgsqlDataSource dataSource, ITenantContext tenant, CancellationToken cancellationToken) =>
            ListCouponRedemptionsAsync(id, dataSource, tenant.FarmId.Value, cancellationToken))
            .WithName("ListStorefrontCouponRedemptions")
            .RequirePermission(ViewPermissions);

        group.MapGet("/coupons/{id:guid}/daily-uses", (Guid id, NpgsqlDataSource dataSource, ITenantContext tenant, CancellationToken cancellationToken) =>
            CouponDailyUsesAsync(id, dataSource, tenant.FarmId.Value, cancellationToken))
            .WithName("GetStorefrontCouponDailyUses")
            .RequirePermission(ViewPermissions);

        group.MapGet("/coupons/{id:guid}/changes", (Guid id, ClaimsPrincipal user, NpgsqlDataSource dataSource, ITenantContext tenant, CancellationToken cancellationToken) =>
            ListCouponChangesAsync(id, user, dataSource, tenant.FarmId.Value, cancellationToken))
            .WithName("ListStorefrontCouponChanges")
            .RequirePermission(ViewPermissions);

        group.MapPost("/coupons", (StorefrontCouponWrite request, ClaimsPrincipal user, NpgsqlDataSource dataSource, ITenantContext tenant, CancellationToken cancellationToken) =>
            SaveCouponAsync(null, request, user, dataSource, tenant.FarmId.Value, cancellationToken))
            .WithName("CreateStorefrontCoupon")
            .RequirePermission(ManagePermissions);

        group.MapPatch("/coupons/{id:guid}", (Guid id, StorefrontCouponWrite request, ClaimsPrincipal user, NpgsqlDataSource dataSource, ITenantContext tenant, CancellationToken cancellationToken) =>
            SaveCouponAsync(id, request, user, dataSource, tenant.FarmId.Value, cancellationToken))
            .WithName("UpdateStorefrontCoupon")
            .RequirePermission(ManagePermissions);

        group.MapDelete("/coupons/{id:guid}", (Guid id, ClaimsPrincipal user, NpgsqlDataSource dataSource, ITenantContext tenant, CancellationToken cancellationToken) =>
            DeleteAsync("storefront_coupons", id, "Coupon", user, dataSource, tenant.FarmId.Value, cancellationToken))
            .WithName("DeleteStorefrontCoupon")
            .RequirePermission(ManagePermissions);

        return app;
    }

    private static async Task<IResult> ListBannersAsync(NpgsqlDataSource dataSource, Guid orgId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("""
            select b.id, b.storage_path, b.public_url, b.sort_order, b.publish_shiso, b.publish_branded,
                   b.destination, b.product_id, p.name, b.category_id, c.name
            from public.storefront_banners b
            left join public.products p on p.id = b.product_id and p.organization_id = b.organization_id
            left join public.storefront_categories c on c.id = b.category_id and c.organization_id = b.organization_id
            where b.organization_id = @org_id
            order by b.sort_order
            """, connection);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        var rows = new List<StorefrontBannerDto>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new StorefrontBannerDto(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt16(3),
                reader.GetBoolean(4),
                reader.GetBoolean(5),
                reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetGuid(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetGuid(9),
                reader.IsDBNull(10) ? null : reader.GetString(10)));
        }

        return Results.Ok(rows);
    }

    private static async Task<IResult> SaveBannerAsync(
        Guid? id,
        StorefrontBannerWrite request,
        ClaimsPrincipal user,
        NpgsqlDataSource dataSource,
        Guid orgId,
        CancellationToken cancellationToken)
    {
        var destination = request.Destination?.Trim().ToLowerInvariant();
        if (destination is null || !Destinations.Contains(destination))
        {
            return EndpointHelpers.Invalid(nameof(request.Destination), "Choose where a tap goes.");
        }

        var apps = AppsError(request.PublishShiso, request.PublishBranded);
        if (apps is not null) return apps;

        if (destination is "none" or "flash_sales" or "refer")
        {
            if (request.ProductId is not null || request.CategoryId is not null)
            {
                return EndpointHelpers.Invalid(nameof(request.Destination), "That destination does not use a product or a category.");
            }
        }
        else if (destination == "product")
        {
            if (request.ProductId is null || request.CategoryId is not null)
            {
                return EndpointHelpers.Invalid(nameof(request.ProductId), "Choose a product.");
            }
        }
        else if (request.CategoryId is null || request.ProductId is not null)
        {
            return EndpointHelpers.Invalid(nameof(request.CategoryId), "Choose a category.");
        }

        var path = EndpointHelpers.TrimOrNull(request.StoragePath);
        var url = EndpointHelpers.TrimOrNull(request.PublicUrl);
        if (path is null || !Regex.IsMatch(path, $"^{Regex.Escape(orgId.ToString())}/[0-9a-fA-F-]{{36}}\\.jpg$"))
        {
            return EndpointHelpers.Invalid(nameof(request.StoragePath), "Upload the banner photo first.");
        }

        if (url is null || !url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return EndpointHelpers.Invalid(nameof(request.PublicUrl), "Upload the banner photo first.");
        }

        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (connection, transaction) =>
        {
            if (request.PublishBranded && !await BrandedAppActiveAsync(connection, transaction, orgId, cancellationToken).ConfigureAwait(false))
            {
                return EndpointHelpers.Invalid(nameof(request.PublishBranded), "The branded app add-on is not active.");
            }

            if (request.ProductId is { } productId
                && !await RowExistsAsync(connection, transaction, "products", productId, orgId, cancellationToken).ConfigureAwait(false))
            {
                return EndpointHelpers.Invalid(nameof(request.ProductId), "That product is not on this farm.");
            }

            if (request.CategoryId is { } categoryId
                && !await RowExistsAsync(connection, transaction, "storefront_categories", categoryId, orgId, cancellationToken).ConfigureAwait(false))
            {
                return EndpointHelpers.Invalid(nameof(request.CategoryId), "That category is not on this farm.");
            }

            if (id is null)
            {
                var sort = await NextSortAsync(connection, transaction, "storefront_banners", orgId, 12, cancellationToken).ConfigureAwait(false);
                if (sort is null) return EndpointHelpers.Invalid(nameof(request.StoragePath), "Twelve banners is the limit.");
                await using var insert = EndpointHelpers.Sql(connection, transaction, """
                    insert into public.storefront_banners
                        (organization_id, storage_path, public_url, sort_order, publish_shiso, publish_branded,
                         destination, product_id, category_id)
                    values (@org_id, @path, @url, @sort, @shiso, @branded, @destination, @product_id, @category_id)
                    returning id
                    """);
                insert.Parameters
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("path", NpgsqlDbType.Text, path)
                    .AddTyped("url", NpgsqlDbType.Text, url)
                    .AddTyped("sort", NpgsqlDbType.Smallint, sort.Value)
                    .AddTyped("shiso", NpgsqlDbType.Boolean, request.PublishShiso)
                    .AddTyped("branded", NpgsqlDbType.Boolean, request.PublishBranded)
                    .AddTyped("destination", NpgsqlDbType.Text, destination)
                    .AddTyped("product_id", NpgsqlDbType.Uuid, request.ProductId)
                    .AddTyped("category_id", NpgsqlDbType.Uuid, request.CategoryId);
                await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await using var update = EndpointHelpers.Sql(connection, transaction, """
                    update public.storefront_banners
                    set storage_path = @path,
                        public_url = @url,
                        publish_shiso = @shiso,
                        publish_branded = @branded,
                        destination = @destination,
                        product_id = @product_id,
                        category_id = @category_id,
                        updated_at = now()
                    where id = @id and organization_id = @org_id
                    """);
                update.Parameters
                    .AddTyped("id", NpgsqlDbType.Uuid, id)
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("path", NpgsqlDbType.Text, path)
                    .AddTyped("url", NpgsqlDbType.Text, url)
                    .AddTyped("shiso", NpgsqlDbType.Boolean, request.PublishShiso)
                    .AddTyped("branded", NpgsqlDbType.Boolean, request.PublishBranded)
                    .AddTyped("destination", NpgsqlDbType.Text, destination)
                    .AddTyped("product_id", NpgsqlDbType.Uuid, request.ProductId)
                    .AddTyped("category_id", NpgsqlDbType.Uuid, request.CategoryId);
                if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
                {
                    return EndpointHelpers.NotFound("Banner not found.");
                }
            }

            return Results.NoContent();
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult> ListCategoriesAsync(NpgsqlDataSource dataSource, Guid orgId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var categories = new List<StorefrontCategoryDto>();
        await using (var command = new NpgsqlCommand("""
            select id, name, sort_order, publish_shiso, publish_branded, description, picture_url, picture_path, rule
            from public.storefront_categories
            where organization_id = @org_id
            order by sort_order
            """, connection))
        {
            command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                categories.Add(new StorefrontCategoryDto(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetInt16(2),
                    reader.GetBoolean(3),
                    reader.GetBoolean(4),
                    [],
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : new StorefrontCategoryPicture(reader.GetString(6), reader.GetString(7)),
                    reader.IsDBNull(8) ? null : reader.GetString(8)));
            }
        }

        var products = new Dictionary<Guid, List<StorefrontCategoryProductDto>>();
        await using (var command = new NpgsqlCommand("""
            select gc.category_id, g.id, g.name, gc.sort_order, first_size.id
            from private.category_products(@org_id) gc
            join public.product_groups g on g.id = gc.group_id and g.organization_id = @org_id
            join lateral (
                select p.id from public.products p
                where p.group_id = g.id and p.organization_id = g.organization_id
                order by p.is_active desc, p.size_order, p.id
                limit 1) as first_size on true
            order by gc.sort_order, g.id
            """, connection))
        {
            command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var categoryId = reader.GetGuid(0);
                if (!products.TryGetValue(categoryId, out var list))
                {
                    list = [];
                    products[categoryId] = list;
                }

                list.Add(new StorefrontCategoryProductDto(reader.GetGuid(4), reader.GetString(2), reader.GetInt32(3), reader.GetGuid(1)));
            }
        }

        return Results.Ok(categories.Select(category => category with
        {
            Products = products.TryGetValue(category.Id, out var list) ? list : [],
        }));
    }

    private static async Task<IResult> SaveCategoryAsync(
        Guid? id,
        StorefrontCategoryWrite request,
        ClaimsPrincipal user,
        NpgsqlDataSource dataSource,
        Guid orgId,
        CancellationToken cancellationToken)
    {
        var name = EndpointHelpers.TrimOrNull(request.Name);
        if (name is null || name.Length > 40)
        {
            return EndpointHelpers.Invalid(nameof(request.Name), "Give the category a name, up to 40 characters.");
        }

        var productIds = (request.GroupIds ?? request.ProductIds)?.Distinct().ToArray();
        if (productIds?.Length > MaxCategoryProducts)
        {
            return EndpointHelpers.Invalid(nameof(request.GroupIds), $"A category can hold {MaxCategoryProducts:N0} products at most.");
        }

        var description = EndpointHelpers.TrimOrNull(request.Description);
        if (description?.Length > MaxCategoryWords)
        {
            return EndpointHelpers.Invalid(nameof(request.Description), $"Keep the description under {MaxCategoryWords} characters.");
        }

        if (request.Picture is { } picture
            && (ProductEndpoints.ValidateImages([new ProductImageInput(picture.PublicUrl, picture.StoragePath, null)]) is not null
                || !picture.StoragePath.StartsWith($"{orgId}/", StringComparison.OrdinalIgnoreCase)))
        {
            return EndpointHelpers.Invalid(nameof(request.Picture), "Upload the picture again.");
        }

        if (request.Rule is not null && (id is not null || !CategoryRules.Contains(request.Rule)))
        {
            return EndpointHelpers.Invalid(nameof(request.Rule), "Choose what fills it when you add a category. It can't change later.");
        }

        var callerId = OrganizationAuthorization.CallerId(user);
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, callerId, async (connection, transaction) =>
        {
            if (request.PublishBranded && !await BrandedAppActiveAsync(connection, transaction, orgId, cancellationToken).ConfigureAwait(false))
            {
                return EndpointHelpers.Invalid(nameof(request.PublishBranded), "The branded app add-on is not active.");
            }

            if (productIds is { Length: > 0 }
                && (request.Rule is not null || id is { } own && await FillsItselfAsync(connection, transaction, orgId, own, cancellationToken).ConfigureAwait(false)))
            {
                return EndpointHelpers.Invalid(nameof(request.GroupIds), "This category fills itself, so products can't be picked for it.");
            }

            if (request.Rule is not null && await HasRuleAsync(connection, transaction, orgId, request.Rule, cancellationToken).ConfigureAwait(false))
            {
                return EndpointHelpers.Invalid(nameof(request.Rule), "You already have a category like this.");
            }

            var groupIds = productIds is null
                ? null
                : await ProductGroupsOfAsync(connection, transaction, orgId, productIds, cancellationToken).ConfigureAwait(false);
            if (productIds is not null && groupIds is null)
            {
                return EndpointHelpers.Invalid(nameof(request.GroupIds), "One of those products was removed. Pick again.");
            }

            Guid categoryId;
            var (moved, before) = (groupIds ?? [], ProductHistory.Nothing);
            if (id is null)
            {
                before = await ProductHistory.ReadAsync(connection, transaction, orgId, moved, cancellationToken).ConfigureAwait(false);
                var sort = await NextSortAsync(connection, transaction, "storefront_categories", orgId, MaxCategories, cancellationToken).ConfigureAwait(false);
                if (sort is null) return EndpointHelpers.Invalid(nameof(request.Name), $"You can have {MaxCategories} categories at most.");
                await using var insert = EndpointHelpers.Sql(connection, transaction, """
                    insert into public.storefront_categories
                        (organization_id, name, sort_order, publish_shiso, publish_branded, description, picture_url, picture_path, rule)
                    values (@org_id, @name, @sort, @shiso, @branded, @description, @picture_url, @picture_path, @rule)
                    returning id
                    """);
                insert.Parameters
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("name", NpgsqlDbType.Varchar, name)
                    .AddTyped("description", NpgsqlDbType.Text, description)
                    .AddTyped("picture_url", NpgsqlDbType.Text, request.Picture?.PublicUrl.Trim())
                    .AddTyped("picture_path", NpgsqlDbType.Text, request.Picture?.StoragePath.Trim())
                    .AddTyped("rule", NpgsqlDbType.Text, request.Rule)
                    .AddTyped("sort", NpgsqlDbType.Smallint, sort.Value)
                    .AddTyped("shiso", NpgsqlDbType.Boolean, request.PublishShiso)
                    .AddTyped("branded", NpgsqlDbType.Boolean, request.PublishBranded);
                categoryId = (Guid)(await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
            }
            else
            {
                await using var update = EndpointHelpers.Sql(connection, transaction, """
                    update public.storefront_categories
                    set name = @name, publish_shiso = @shiso, publish_branded = @branded, updated_at = now(),
                        description = case when @keeps_words then description else @description end,
                        picture_url = case when @keeps_picture then picture_url else @picture_url end,
                        picture_path = case when @keeps_picture then picture_path else @picture_path end
                    where id = @id and organization_id = @org_id
                    """);
                update.Parameters
                    .AddTyped("keeps_words", NpgsqlDbType.Boolean, request.Description is null)
                    .AddTyped("description", NpgsqlDbType.Text, description)
                    .AddTyped("keeps_picture", NpgsqlDbType.Boolean, request.Picture is null && !request.RemovePicture)
                    .AddTyped("picture_url", NpgsqlDbType.Text, request.Picture?.PublicUrl.Trim())
                    .AddTyped("picture_path", NpgsqlDbType.Text, request.Picture?.StoragePath.Trim())
                    .AddTyped("id", NpgsqlDbType.Uuid, id)
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("name", NpgsqlDbType.Varchar, name)
                    .AddTyped("shiso", NpgsqlDbType.Boolean, request.PublishShiso)
                    .AddTyped("branded", NpgsqlDbType.Boolean, request.PublishBranded);
                if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
                {
                    return EndpointHelpers.NotFound("Category not found.");
                }

                categoryId = id.Value;
                if (groupIds is not null)
                {
                    // Only the ones that come in or go out. A new name isn't a change to its products.
                    var members = await MembersAsync(connection, transaction, orgId, categoryId, cancellationToken).ConfigureAwait(false);
                    moved = [.. members.Except(groupIds), .. groupIds.Except(members)];
                    before = await ProductHistory.ReadAsync(connection, transaction, orgId, moved, cancellationToken).ConfigureAwait(false);
                    await using var clear = EndpointHelpers.Sql(connection, transaction, """
                        delete from public.product_group_categories
                        where category_id = @id and organization_id = @org_id
                        """);
                    clear.Parameters.AddTyped("id", NpgsqlDbType.Uuid, categoryId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                    await clear.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            if (groupIds is { Length: > 0 })
            {
                await ProductGroupWriter.AddToCategoryAsync(connection, transaction, orgId, groupIds, categoryId, cancellationToken).ConfigureAwait(false);
            }

            await ProductHistory.AddAsync(connection, transaction, orgId, moved, before, ProductChangeSources.Several, callerId, cancellationToken)
                .ConfigureAwait(false);

            return id is null ? Results.Ok(new StorefrontCategoryCreated(categoryId)) : Results.NoContent();
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> FillsItselfAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid categoryId, CancellationToken cancellationToken)
    {
        await using var read = EndpointHelpers.Sql(connection, transaction,
            "select rule is not null from public.storefront_categories where id = @id and organization_id = @org_id");
        read.Parameters.AddTyped("id", NpgsqlDbType.Uuid, categoryId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        return await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    private static async Task<bool> HasRuleAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, string rule, CancellationToken cancellationToken)
    {
        await using var read = EndpointHelpers.Sql(connection, transaction,
            "select exists(select 1 from public.storefront_categories where organization_id = @org_id and rule = @rule)");
        read.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId).AddTyped("rule", NpgsqlDbType.Text, rule);
        return await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    private static async Task<Guid[]> MembersAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid categoryId, CancellationToken cancellationToken)
    {
        await using var read = EndpointHelpers.Sql(connection, transaction, """
            select coalesce(array_agg(group_id), '{}') from public.product_group_categories
            where category_id = @id and organization_id = @org_id
            """);
        read.Parameters.AddTyped("id", NpgsqlDbType.Uuid, categoryId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        return (Guid[])(await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    /// <summary>
    /// The products behind these IDs, in the same order. Each can be a product or one of its
    /// sizes, because older screens only know sizes. Null when one is neither.
    /// </summary>
    private static async Task<Guid[]?> ProductGroupsOfAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid[] ids, CancellationToken cancellationToken)
    {
        await using var command = EndpointHelpers.Sql(connection, transaction, """
            select coalesce(g.id, size_group.id)
            from unnest(@ids) with ordinality as chosen(id, place)
            left join public.product_groups g
              on g.id = chosen.id and g.organization_id = @org_id and g.removed_at is null
            left join public.products p on p.id = chosen.id and p.organization_id = @org_id
            left join public.product_groups size_group
              on size_group.id = p.group_id and size_group.organization_id = p.organization_id
            order by chosen.place
            """);
        command.Parameters
            .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids)
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        var groups = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (reader.IsDBNull(0))
            {
                return null;
            }

            groups.Add(reader.GetGuid(0));
        }

        return groups.Distinct().ToArray();
    }

    private static async Task<IResult> DeleteCategoryAsync(
        Guid id, ClaimsPrincipal user, NpgsqlDataSource dataSource, Guid orgId, CancellationToken cancellationToken) =>
        await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (connection, transaction) =>
        {
            await using (var used = EndpointHelpers.Sql(connection, transaction, """
                select exists(
                    select 1 from public.storefront_banners
                    where category_id = @id and organization_id = @org_id)
                """))
            {
                used.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                if (await used.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true)
                {
                    return EndpointHelpers.InUse("A banner opens this category. Change that banner first.");
                }
            }

            var members = await MembersAsync(connection, transaction, orgId, id, cancellationToken).ConfigureAwait(false);
            var before = await ProductHistory.ReadAsync(connection, transaction, orgId, members, cancellationToken).ConfigureAwait(false);
            await using var delete = EndpointHelpers.Sql(connection, transaction, """
                delete from public.storefront_categories where id = @id and organization_id = @org_id
                """);
            delete.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            if (await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                return EndpointHelpers.NotFound("Category not found.");
            }

            await ProductHistory.AddAsync(
                connection, transaction, orgId, members, before, ProductChangeSources.Several, OrganizationAuthorization.CallerId(user), cancellationToken)
                .ConfigureAwait(false);

            return Results.NoContent();
        }, cancellationToken).ConfigureAwait(false);

    private static async Task<IResult> DeleteAsync(
        string table, Guid id, string label, ClaimsPrincipal user, NpgsqlDataSource dataSource, Guid orgId, CancellationToken cancellationToken) =>
        await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (connection, transaction) =>
        {
            await using var delete = EndpointHelpers.Sql(connection, transaction, $"""
                delete from public.{table} where id = @id and organization_id = @org_id
                """);
            delete.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            if (await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                return EndpointHelpers.NotFound($"{label} not found.");
            }

            return Results.NoContent();
        }, cancellationToken).ConfigureAwait(false);

    private static async Task<IResult> ReorderAsync(
        string table, StorefrontOrderWrite request, ClaimsPrincipal user, NpgsqlDataSource dataSource, Guid orgId, CancellationToken cancellationToken)
    {
        var ids = request.Ids?.Distinct().ToArray() ?? [];
        if (ids.Length == 0) return EndpointHelpers.Invalid(nameof(request.Ids), "Send the rows in their new order.");

        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (connection, transaction) =>
        {
            var existing = new List<Guid>();
            await using (var command = EndpointHelpers.Sql(connection, transaction, $"""
                select id from public.{table} where organization_id = @org_id order by sort_order
                """))
            {
                command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) existing.Add(reader.GetGuid(0));
            }

            if (existing.Count != ids.Length || existing.Except(ids).Any())
            {
                return EndpointHelpers.Invalid(nameof(request.Ids), "Send every row, once.");
            }

            for (var index = 0; index < ids.Length; index++)
            {
                await using var update = EndpointHelpers.Sql(connection, transaction, $"""
                    update public.{table} set sort_order = @sort, updated_at = now()
                    where id = @id and organization_id = @org_id
                    """);
                update.Parameters
                    .AddTyped("sort", NpgsqlDbType.Smallint, (short)(index + 1))
                    .AddTyped("id", NpgsqlDbType.Uuid, ids[index])
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            return Results.NoContent();
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult> ListCouponsAsync(
        NpgsqlDataSource dataSource, Guid orgId, IPermissionChecker permissions, CancellationToken cancellationToken)
    {
        var seesCustomers = await permissions.HasAnyPermissionAsync(CustomerEndpoints.ViewCustomers, cancellationToken).ConfigureAwait(false);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var coupons = await LoadCouponsAsync(connection, null, orgId, null, cancellationToken).ConfigureAwait(false);
        return Results.Ok(seesCustomers ? coupons : coupons.ConvertAll(c => c with { ChosenCustomers = WithoutPeople(c.ChosenCustomers) }));
    }

    /// <summary>The same list, without the names of people.</summary>
    internal static List<StorefrontCouponCustomer> WithoutPeople(IReadOnlyList<StorefrontCouponCustomer> chosen) =>
        [.. chosen.Select(c => c.Kind == "person" ? c with { Name = null } : c)];

    /// <param name="id">Only this one, or null for all of them.</param>
    private static async Task<List<StorefrontCouponDto>> LoadCouponsAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid orgId, Guid? id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            select c.id, c.code, c.percent, c.amount, c.publish_shiso, c.publish_branded, c.ends_on,
                   c.description, c.customer_eligibility, c.min_amount, c.payment_method, c.max_discount, c.max_uses,
                   c.max_uses_per_user, c.starts_on,
                   c.created_at,
                   (select count(*)::int
                    from public.storefront_coupon_redemptions r
                    where r.coupon_id = c.id and r.organization_id = c.organization_id and {StorefrontCouponPricing.UsedSql}) as used_count,
                   (select coalesce(sum(r.discount_amount), 0)
                    from public.storefront_coupon_redemptions r
                    where r.coupon_id = c.id and r.organization_id = c.organization_id and {StorefrontCouponPricing.UsedSql}) as total_discount,
                   (select coalesce(sum(so.total_amount - so.reduced_amount), 0)
                    from public.storefront_coupon_redemptions r
                    join public.sales_orders so
                        on so.id = r.sales_order_id and so.organization_id = r.organization_id
                    where r.coupon_id = c.id and r.organization_id = c.organization_id and {StorefrontCouponPricing.UsedSql}) as total_sales,
                   (select count(distinct r.consumer_user_id)::int
                    from public.storefront_coupon_redemptions r
                    where r.coupon_id = c.id and r.organization_id = c.organization_id and {StorefrontCouponPricing.UsedSql}) as client_count,
                   c.applies_to,
                   (select coalesce(json_agg(json_build_object('id', g.id, 'name', btrim(g.name)) order by lower(g.name), g.id), '[]')::text
                    from public.storefront_coupon_products chosen
                    join public.product_groups g on g.id = chosen.group_id and g.organization_id = chosen.organization_id
                    where chosen.coupon_id = c.id and chosen.organization_id = c.organization_id) as products,
                   c.buy_quantity, c.get_quantity, c.get_from, c.max_sets,
                   (select coalesce(json_agg(json_build_object(
                               'id', g.id, 'name', btrim(g.name), 'sizeId', size.id,
                               'size', nullif(concat_ws(', ', size.option1, size.option2, size.option3), ''))
                           order by given.position, lower(g.name), g.id), '[]')::text
                    from public.storefront_coupon_get_products given
                    join public.product_groups g on g.id = given.group_id and g.organization_id = given.organization_id
                    left join public.products size on size.id = given.product_id and size.organization_id = given.organization_id
                    where given.coupon_id = c.id and given.organization_id = c.organization_id) as get_products,
                   c.set_takes, {ChosenCustomersSql} as chosen_customers
            from public.storefront_coupons c
            where c.organization_id = @org_id and (@id is null or c.id = @id)
            order by c.code, c.created_at desc, c.id desc
            """, connection, transaction);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId).AddTyped("id", NpgsqlDbType.Uuid, id);
        var rows = new List<StorefrontCouponDto>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            int? percent = reader.IsDBNull(2) ? null : reader.GetInt16(2);
            decimal? amount = reader.IsDBNull(3) ? null : reader.GetDecimal(3);
            int? maxPerOrder = reader.IsDBNull(25) ? null : reader.GetInt32(25);
            var set = reader.IsDBNull(27) ? null : new PriceSetRule(reader.GetInt32(22), amount!.Value, reader.GetString(27), maxPerOrder);
            var offer = reader.IsDBNull(22) || set is not null
                ? null
                : new StorefrontCouponBuyGet(
                    reader.GetInt32(22), reader.GetInt32(23), percent!.Value, reader.GetString(24), Products(26), maxPerOrder);
            var gift = !reader.IsDBNull(24) && reader.GetString(24) == Gift ? new StorefrontCouponGift(Products(26)) : null;
            rows.Add(new StorefrontCouponDto(
                reader.GetGuid(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                offer is null && gift is null ? percent : null,
                set is null ? amount : null,
                reader.GetBoolean(4),
                reader.GetBoolean(5),
                reader.IsDBNull(14) ? null : reader.GetFieldValue<DateOnly>(14),
                reader.IsDBNull(6) ? null : reader.GetFieldValue<DateOnly>(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetDecimal(9),
                reader.GetString(10),
                reader.IsDBNull(11) ? null : reader.GetDecimal(11),
                reader.IsDBNull(12) ? null : reader.GetInt32(12),
                reader.IsDBNull(13) ? null : reader.GetInt32(13),
                reader.GetFieldValue<DateTimeOffset>(15),
                reader.GetInt32(16),
                reader.GetDecimal(17),
                reader.GetDecimal(18),
                reader.GetInt32(19),
                reader.GetString(20),
                Products(21),
                offer,
                set,
                gift,
                JsonSerializer.Deserialize<List<StorefrontCouponCustomer>>(reader.GetString(28), JsonSerializerOptions.Web)!));
        }

        return rows;

        List<StorefrontCouponProduct> Products(int at) =>
            JsonSerializer.Deserialize<List<StorefrontCouponProduct>>(reader.GetString(at), JsonSerializerOptions.Web)!;
    }

    /// <summary>Replaces the products a coupon names. False when this brand doesn't have one of them.</summary>
    private static async Task<bool> SaveCouponProductsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid couponId,
        Guid[] productIds,
        CancellationToken cancellationToken)
    {
        await using (var clear = EndpointHelpers.Sql(connection, transaction,
            "delete from public.storefront_coupon_products where coupon_id = @id and organization_id = @org_id"))
        {
            clear.Parameters.AddTyped("id", NpgsqlDbType.Uuid, couponId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await clear.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (productIds.Length == 0)
        {
            return true;
        }

        await using var add = EndpointHelpers.Sql(connection, transaction, """
            insert into public.storefront_coupon_products (coupon_id, organization_id, group_id)
            select @id, g.organization_id, g.id
            from public.product_groups g
            where g.organization_id = @org_id and g.id = any(@product_ids)
            """);
        add.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, couponId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("product_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, productIds);
        return await add.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == productIds.Length;
    }

    /// <summary>
    /// Replaces what a coupon gives: every size of some products, and exact sizes in their order. False when this brand
    /// doesn't have one of them, when it's sold loose, or when a gift has no price, because then there's nothing to take off.
    /// </summary>
    private static async Task<bool> SaveGivenAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid couponId,
        Guid[] productIds,
        Guid[] sizeIds,
        bool needsPrice,
        CancellationToken cancellationToken)
    {
        await using var save = EndpointHelpers.Sql(connection, transaction, """
            delete from public.storefront_coupon_get_products where coupon_id = @id and organization_id = @org_id;

            insert into public.storefront_coupon_get_products (coupon_id, organization_id, group_id, product_id, position)
            select @id, g.organization_id, g.id, null, 0
            from public.product_groups g
            where g.organization_id = @org_id and g.id = any(@product_ids) and g.loose_unit is null
            union all
            select @id, p.organization_id, p.group_id, p.id, (chosen.number - 1)::integer
            from unnest(@size_ids) with ordinality as chosen(id, number)
            join public.products p on p.id = chosen.id and p.organization_id = @org_id and p.loose_unit is null
            where not @needs_price or p.unit_price > 0;

            select count(*)::integer
            from public.storefront_coupon_get_products
            where coupon_id = @id and organization_id = @org_id;
            """);
        save.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, couponId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("product_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, productIds)
            .AddTyped("size_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, sizeIds)
            .AddTyped("needs_price", NpgsqlDbType.Boolean, needsPrice);
        return await save.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is int saved && saved == productIds.Length + sizeIds.Length;
    }

    /// <summary>What a buy X, get Y gives never counts as bought, so there has to be something else left to buy.</summary>
    private static async Task<bool> CanBeBoughtAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid couponId, CancellationToken cancellationToken)
    {
        await using var command = EndpointHelpers.Sql(connection, transaction, """
            select exists (
                select 1
                from public.storefront_coupon_products bought
                join public.products size
                  on size.group_id = bought.group_id and size.organization_id = bought.organization_id and size.loose_unit is null
                where bought.coupon_id = @id and bought.organization_id = @org_id
                  and not exists (
                      select 1 from public.storefront_coupon_get_products given
                      where given.coupon_id = bought.coupon_id and given.group_id = size.group_id
                        and (given.product_id is null or given.product_id = size.id)))
            """);
        command.Parameters.AddTyped("id", NpgsqlDbType.Uuid, couponId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    private static async Task<IResult> ListCouponRedemptionsAsync(
        Guid couponId, NpgsqlDataSource dataSource, Guid orgId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using (var exists = new NpgsqlCommand("""
            select exists(
                select 1 from public.storefront_coupons
                where id = @id and organization_id = @org_id)
            """, connection))
        {
            exists.Parameters.AddTyped("id", NpgsqlDbType.Uuid, couponId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            if (await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
            {
                return EndpointHelpers.NotFound("Coupon not found.");
            }
        }

        await using var command = new NpgsqlCommand($"""
            select r.id, so.order_number, so.delivery_recipient_name, r.discount_amount, r.created_at
            from public.storefront_coupon_redemptions r
            join public.sales_orders so
                on so.id = r.sales_order_id and so.organization_id = r.organization_id
            where r.coupon_id = @id and r.organization_id = @org_id and {StorefrontCouponPricing.UsedSql}
            order by r.created_at desc
            limit 200
            """, connection);
        command.Parameters.AddTyped("id", NpgsqlDbType.Uuid, couponId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);

        var rows = new List<StorefrontCouponRedemptionDto>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new StorefrontCouponRedemptionDto(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetDecimal(3),
                reader.GetFieldValue<DateTimeOffset>(4)));
        }

        return Results.Ok(rows);
    }

    /// <summary>
    /// How often a coupon was used on each of the last days, with every one counted: the list of uses stops at 200.
    /// A day is the brand's own, and the last one is today.
    /// </summary>
    private static async Task<IResult> CouponDailyUsesAsync(
        Guid couponId, NpgsqlDataSource dataSource, Guid orgId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"""
            with coupon as materialized (
                select c.id, c.organization_id, private.brand_today(c.organization_id) as today,
                       coalesce(nullif(btrim(o.timezone), ''), 'UTC') as zone
                from public.storefront_coupons c
                join public.organizations o on o.id = c.organization_id
                where c.id = @id and c.organization_id = @org_id
            ),
            used as (
                select (r.created_at at time zone coupon.zone)::date as day, count(*)::int as uses
                from coupon
                join public.storefront_coupon_redemptions r on r.coupon_id = coupon.id and r.organization_id = coupon.organization_id
                where {StorefrontCouponPricing.UsedSql}
                group by 1
            )
            select coupon.today - ago.days as day, coalesce(used.uses, 0)
            from coupon
            cross join generate_series(0, @days - 1) as ago(days)
            left join used on used.day = coupon.today - ago.days
            order by day
            """);
        command.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, couponId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("days", NpgsqlDbType.Integer, CouponUseDays);

        var days = new List<StorefrontCouponDay>(CouponUseDays);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            days.Add(new StorefrontCouponDay(reader.GetFieldValue<DateOnly>(0), reader.GetInt32(1)));
        }

        return days.Count == 0 ? EndpointHelpers.NotFound("Coupon not found.") : Results.Ok(days);
    }

    private static async Task<IResult> SaveCouponAsync(
        Guid? id,
        StorefrontCouponWrite request,
        ClaimsPrincipal user,
        NpgsqlDataSource dataSource,
        Guid orgId,
        CancellationToken cancellationToken)
    {
        // A page that was open before offers existed doesn't say which kind it is, and only knows plain codes.
        var kind = EndpointHelpers.TrimOrNull(request.Kind)?.ToLowerInvariant();
        if (kind is not (null or "percent" or "amount" or "buy_get" or "set" or Gift))
        {
            return EndpointHelpers.Invalid(nameof(request.Kind), "Choose a percentage, an amount, buy X, get Y, a set at one price, or a free gift.");
        }

        var offer = kind == "buy_get" ? request.BuyGet : null;
        var set = kind == "set" ? request.Set : null;
        var gift = kind == Gift ? request.Gift : null;
        if (kind switch
        {
            "buy_get" => BuyGetError(request.BuyGet, isNew: id is null),
            "set" => SetError(request.Set),
            Gift => GiftError(request, isNew: id is null),
            _ => null,
        } is { } badOffer)
        {
            return badOffer;
        }

        // Without one it starts by itself. A page that doesn't say the kind has no such choice, so it forgot the code.
        var code = EndpointHelpers.TrimOrNull(request.Code)?.ToUpperInvariant();
        if (code is null ? kind is null : !Regex.IsMatch(code, "^[A-Z0-9]{1,20}$"))
        {
            return EndpointHelpers.Invalid(nameof(request.Code), "Use letters and numbers, up to 20.");
        }

        var hasPercent = request.Percent is not null;
        var hasAmount = request.Amount is not null;
        if (offer is not null || set is not null || gift is not null)
        {
            if (hasPercent || hasAmount || request.MaxDiscount is not null)
            {
                return offer is not null ? EndpointHelpers.Invalid(nameof(request.BuyGet), "A buy X, get Y can't take off anything else.")
                    : set is not null ? EndpointHelpers.Invalid(nameof(request.Set), "A set at one price can't take off anything else.")
                    : EndpointHelpers.Invalid(nameof(request.Gift), "A free gift can't take off anything else.");
            }
        }
        else if (hasPercent == hasAmount || (hasPercent && request.Percent is < 1 or > 100) || (hasAmount && request.Amount <= 0))
        {
            return EndpointHelpers.Invalid(nameof(request.Percent), "Choose a percentage from 1 to 100, or an amount greater than zero.");
        }

        var description = EndpointHelpers.TrimOrNull(request.Description);
        if (description is { Length: > 80 })
        {
            return EndpointHelpers.Invalid(nameof(request.Description), "Keep the description to 80 characters.");
        }

        var eligibility = (EndpointHelpers.TrimOrNull(request.CustomerEligibility) ?? "all").ToLowerInvariant();
        if (eligibility is not ("all" or "new" or "existing" or StorefrontCouponPricing.Chosen))
        {
            return EndpointHelpers.Invalid(nameof(request.CustomerEligibility), "Choose all, new, existing, or chosen customers.");
        }

        if (request.MinAmount is <= 0)
        {
            return EndpointHelpers.Invalid(nameof(request.MinAmount), "Enter a minimum order greater than zero.");
        }

        var payment = (EndpointHelpers.TrimOrNull(request.PaymentMethod) ?? "any").ToLowerInvariant();
        if (payment is not ("any" or "online" or "cod"))
        {
            return EndpointHelpers.Invalid(nameof(request.PaymentMethod), "Choose any payment method, online, or cash on delivery.");
        }

        if (request.MaxDiscount is <= 0 || (request.MaxDiscount is not null && !hasPercent))
        {
            return EndpointHelpers.Invalid(nameof(request.MaxDiscount), "A percentage can stop at an amount greater than zero.");
        }

        if (request.MaxUses is <= 0)
        {
            return EndpointHelpers.Invalid(nameof(request.MaxUses), "Enter a use limit greater than zero.");
        }

        if (request.MaxUsesPerUser is <= 0)
        {
            return EndpointHelpers.Invalid(nameof(request.MaxUsesPerUser), "Enter a per-customer use limit greater than zero.");
        }

        if (request.StartsOn is { } first && request.EndsOn < first)
        {
            return EndpointHelpers.Invalid(nameof(request.EndsOn), "The last day can't be before the first day.");
        }

        // A page that was open before this choice existed doesn't send it. Its code keeps the products it has.
        var appliesTo = EndpointHelpers.TrimOrNull(request.AppliesTo)?.ToLowerInvariant();
        if (appliesTo is not (null or "all" or "only" or "except"))
        {
            return EndpointHelpers.Invalid(nameof(request.AppliesTo), "Choose all products, only some, or all except some.");
        }

        if (gift is not null)
        {
            if (appliesTo is "only" or "except")
            {
                return EndpointHelpers.Invalid(nameof(request.AppliesTo), "Everything they buy counts towards a free gift.");
            }

            appliesTo = "all";
        }

        var productIds = appliesTo is "only" or "except" ? request.ProductIds?.Distinct().ToArray() ?? [] : [];
        if (appliesTo is "only" or "except" && productIds.Length == 0)
        {
            return EndpointHelpers.Invalid(nameof(request.ProductIds), "Choose at least one product.");
        }

        var apps = AppsError(request.PublishShiso, request.PublishBranded);
        if (apps is not null) return apps;

        var callerId = OrganizationAuthorization.CallerId(user);
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, callerId, async (connection, transaction) =>
        {
            var before = id is { } held ? await HoldCouponAsync(connection, transaction, orgId, held, cancellationToken).ConfigureAwait(false) : null;
            if (id is not null && before is null)
            {
                return EndpointHelpers.NotFound("Coupon not found.");
            }

            if (request.PublishBranded && !await BrandedAppActiveAsync(connection, transaction, orgId, cancellationToken).ConfigureAwait(false))
            {
                return EndpointHelpers.Invalid(nameof(request.PublishBranded), "The branded app add-on is not active.");
            }

            var (isPlainCode, givenFrom, hasSizes, wasChosen) = id is { } saved
                ? await SavedKindAsync(connection, transaction, orgId, saved, cancellationToken).ConfigureAwait(false)
                : (true, null, false, false);
            if (ChosenCustomersError(eligibility, request, wasChosen) is { } noOne)
            {
                return noOne;
            }

            if (kind is null && !isPlainCode)
            {
                return OutOfDate();
            }

            // Left out, the products it gives stay as they are, so one whose products were deleted can still be ended.
            var keepsGiven = offer is { GetFrom: "other", GetProductIds: null, GetSizeIds: null } || gift is { SizeIds: null };
            if (keepsGiven && givenFrom != (gift is null ? "other" : Gift))
            {
                return gift is null ? NoProductChosen() : NoGiftChosen();
            }

            // A page from before exact sizes only knows whole products, and would give away every size of them.
            if (hasSizes && offer is { GetFrom: "other", GetProductIds: not null, GetSizeIds: null })
            {
                return OutOfDate();
            }

            await using (var lockCmd = EndpointHelpers.Sql(connection, transaction,
                "select pg_advisory_xact_lock(hashtextextended(@lock_key, 0))"))
            {
                lockCmd.Parameters.AddTyped("lock_key", NpgsqlDbType.Text, $"storefront_coupon:{orgId:D}:{code?.ToLowerInvariant()}");
                await lockCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            var today = await FarmTodayAsync(connection, transaction, orgId, cancellationToken).ConfigureAwait(false);
            var savingLive = request.EndsOn is null || request.EndsOn >= today;
            var savingActive = savingLive;
            if (savingActive && id is { } existingId && request.MaxUses is { } maxUses)
            {
                await using var usedCmd = EndpointHelpers.Sql(connection, transaction, $"""
                    select count(*)::int
                    from public.storefront_coupon_redemptions r
                    where r.coupon_id = @id and r.organization_id = @org_id and {StorefrontCouponPricing.UsedSql}
                    """);
                usedCmd.Parameters.AddTyped("id", NpgsqlDbType.Uuid, existingId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                if (Convert.ToInt32(await usedCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) >= maxUses)
                {
                    savingActive = false;
                }
            }

            if (savingActive && code is not null && await ActiveCouponCodeExistsAsync(connection, transaction, orgId, code, request.StartsOn, request.EndsOn, today, id, cancellationToken).ConfigureAwait(false))
            {
                return Results.Problem(
                    title: "Already exists",
                    detail: "This code is already on or scheduled for some of these days.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            if (savingLive)
            {
                await using var count = EndpointHelpers.Sql(connection, transaction, """
                    select count(*)::int
                    from public.storefront_coupons
                    where organization_id = @org_id
                      and (@id is null or id <> @id)
                      and (ends_on is null or ends_on >= @today)
                    """);
                count.Parameters
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("id", NpgsqlDbType.Uuid, id)
                    .AddTyped("today", NpgsqlDbType.Date, today);
                if (await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is >= StorefrontCouponPricing.MaxLive)
                {
                    return EndpointHelpers.Invalid(
                        nameof(request.Code), $"You can have {StorefrontCouponPricing.MaxLive} codes and offers on or scheduled at once. End one first.");
                }
            }

            Guid savedId;
            if (id is null)
            {
                await using var insert = EndpointHelpers.Sql(connection, transaction, """
                    insert into public.storefront_coupons
                        (organization_id, code, percent, amount, publish_shiso, publish_branded, starts_on, ends_on,
                         description, customer_eligibility, min_amount, payment_method, max_discount, max_uses,
                         max_uses_per_user, applies_to, buy_quantity, get_quantity, get_from, max_sets, set_takes)
                    values (@org_id, @code, @percent, @amount, @shiso, @branded, @starts_on, @ends_on,
                            @description, @eligibility, @min_amount, @payment, @max_discount, @max_uses,
                            @max_uses_per_user, coalesce(@applies_to, 'all'), @buy, @get, @get_from, @max_sets, @set_takes)
                    returning id
                    """);
                insert.Parameters
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("code", NpgsqlDbType.Varchar, code)
                    .AddTyped("percent", NpgsqlDbType.Smallint, (short?)(gift is not null ? 100 : offer?.Percent ?? request.Percent))
                    .AddTyped("amount", NpgsqlDbType.Numeric, set?.Price ?? request.Amount)
                    .AddTyped("shiso", NpgsqlDbType.Boolean, request.PublishShiso)
                    .AddTyped("branded", NpgsqlDbType.Boolean, request.PublishBranded)
                    .AddTyped("starts_on", NpgsqlDbType.Date, request.StartsOn)
                    .AddTyped("ends_on", NpgsqlDbType.Date, request.EndsOn)
                    .AddTyped("description", NpgsqlDbType.Varchar, description)
                    .AddTyped("eligibility", NpgsqlDbType.Text, eligibility)
                    .AddTyped("min_amount", NpgsqlDbType.Numeric, request.MinAmount)
                    .AddTyped("payment", NpgsqlDbType.Text, payment)
                    .AddTyped("max_discount", NpgsqlDbType.Numeric, request.MaxDiscount)
                    .AddTyped("max_uses", NpgsqlDbType.Integer, request.MaxUses)
                    .AddTyped("max_uses_per_user", NpgsqlDbType.Integer, request.MaxUsesPerUser)
                    .AddTyped("applies_to", NpgsqlDbType.Text, appliesTo)
                    .AddTyped("buy", NpgsqlDbType.Integer, set?.Quantity ?? offer?.BuyQuantity)
                    .AddTyped("get", NpgsqlDbType.Integer, offer?.GetQuantity)
                    .AddTyped("get_from", NpgsqlDbType.Text, gift is not null ? Gift : offer?.GetFrom)
                    .AddTyped("max_sets", NpgsqlDbType.Integer, set?.MaxPerOrder ?? offer?.MaxPerOrder)
                    .AddTyped("set_takes", NpgsqlDbType.Text, set?.Takes);
                savedId = (Guid)(await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
            }
            else
            {
                await using var update = EndpointHelpers.Sql(connection, transaction, """
                    update public.storefront_coupons
                    set code = @code, percent = @percent, amount = @amount,
                        publish_shiso = @shiso, publish_branded = @branded,
                        starts_on = @starts_on, ends_on = @ends_on,
                        description = @description, customer_eligibility = @eligibility,
                        min_amount = @min_amount, payment_method = @payment,
                        max_discount = @max_discount, max_uses = @max_uses,
                        max_uses_per_user = @max_uses_per_user,
                        applies_to = coalesce(@applies_to, applies_to),
                        buy_quantity = @buy, get_quantity = @get, get_from = @get_from, max_sets = @max_sets,
                        set_takes = @set_takes, updated_at = now()
                    where id = @id and organization_id = @org_id
                    """);
                update.Parameters
                    .AddTyped("id", NpgsqlDbType.Uuid, id)
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("code", NpgsqlDbType.Varchar, code)
                    .AddTyped("percent", NpgsqlDbType.Smallint, (short?)(gift is not null ? 100 : offer?.Percent ?? request.Percent))
                    .AddTyped("amount", NpgsqlDbType.Numeric, set?.Price ?? request.Amount)
                    .AddTyped("shiso", NpgsqlDbType.Boolean, request.PublishShiso)
                    .AddTyped("branded", NpgsqlDbType.Boolean, request.PublishBranded)
                    .AddTyped("starts_on", NpgsqlDbType.Date, request.StartsOn)
                    .AddTyped("ends_on", NpgsqlDbType.Date, request.EndsOn)
                    .AddTyped("description", NpgsqlDbType.Varchar, description)
                    .AddTyped("eligibility", NpgsqlDbType.Text, eligibility)
                    .AddTyped("min_amount", NpgsqlDbType.Numeric, request.MinAmount)
                    .AddTyped("payment", NpgsqlDbType.Text, payment)
                    .AddTyped("max_discount", NpgsqlDbType.Numeric, request.MaxDiscount)
                    .AddTyped("max_uses", NpgsqlDbType.Integer, request.MaxUses)
                    .AddTyped("max_uses_per_user", NpgsqlDbType.Integer, request.MaxUsesPerUser)
                    .AddTyped("applies_to", NpgsqlDbType.Text, appliesTo)
                    .AddTyped("buy", NpgsqlDbType.Integer, set?.Quantity ?? offer?.BuyQuantity)
                    .AddTyped("get", NpgsqlDbType.Integer, offer?.GetQuantity)
                    .AddTyped("get_from", NpgsqlDbType.Text, gift is not null ? Gift : offer?.GetFrom)
                    .AddTyped("max_sets", NpgsqlDbType.Integer, set?.MaxPerOrder ?? offer?.MaxPerOrder)
                    .AddTyped("set_takes", NpgsqlDbType.Text, set?.Takes);
                await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                savedId = id.Value;
            }

            const string deleted = "One of these products was deleted. Choose them again.";
            if (appliesTo is not null
                && !await SaveCouponProductsAsync(connection, transaction, orgId, savedId, productIds, cancellationToken).ConfigureAwait(false))
            {
                return EndpointHelpers.Invalid(nameof(request.ProductIds), deleted);
            }

            // Left out, it stays for who it was for, so a page from before this choice can still change the rest.
            IReadOnlyList<StorefrontCouponCustomerWrite>? chosen = eligibility == StorefrontCouponPricing.Chosen ? request.ChosenCustomers : [];
            if (chosen is not null
                && !await SaveChosenCustomersAsync(connection, transaction, orgId, savedId, chosen, cancellationToken).ConfigureAwait(false))
            {
                return EndpointHelpers.Invalid(nameof(request.ChosenCustomers), "One of these was deleted. Choose them again.");
            }

            if (kind is null || keepsGiven)
            {
                return await DoneAsync().ConfigureAwait(false);
            }

            var givesOther = offer is { GetFrom: "other" };
            Guid[] getIds = givesOther ? [.. (offer!.GetProductIds ?? []).Distinct()] : [];
            Guid[] sizeIds = [.. (gift is not null ? gift.SizeIds! : givesOther ? offer!.GetSizeIds ?? [] : []).Distinct()];
            if (!await SaveGivenAsync(connection, transaction, orgId, savedId, getIds, sizeIds, needsPrice: gift is not null, cancellationToken).ConfigureAwait(false))
            {
                return gift is null
                    ? EndpointHelpers.Invalid("BuyGet.GetProductIds", deleted)
                    : EndpointHelpers.Invalid("Gift.SizeIds", "One of these was deleted or has no price. Choose them again.");
            }

            return givesOther && appliesTo == "only"
                && !await CanBeBoughtAsync(connection, transaction, orgId, savedId, cancellationToken).ConfigureAwait(false)
                    ? EndpointHelpers.Invalid("BuyGet.GetProductIds", "They already buy these. Choose the same products instead.")
                    : await DoneAsync().ConfigureAwait(false);

            // Last, once its products are saved too.
            async Task<IResult> DoneAsync()
            {
                await AddCouponChangeAsync(connection, transaction, orgId, savedId, callerId, before, cancellationToken).ConfigureAwait(false);
                return Results.NoContent();
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    private static IResult OutOfDate() => Results.Problem(
        title: "This page is out of date",
        detail: "Reload the page to change this offer.",
        statusCode: StatusCodes.Status409Conflict);

    private static IResult NoProductChosen() => EndpointHelpers.Invalid("BuyGet.GetProductIds", "Choose at least one product.");

    private static IResult NoGiftChosen() => EndpointHelpers.Invalid("Gift.SizeIds", "Choose at least one gift.");

    private static IResult? GiftError(StorefrontCouponWrite request, bool isNew)
    {
        if (request.Gift is not { } gift || (gift.SizeIds is null && isNew) || gift.SizeIds is { Count: 0 })
        {
            return NoGiftChosen();
        }

        return request.MinAmount is null
            ? EndpointHelpers.Invalid(nameof(request.MinAmount), "Enter how much they have to spend.")
            : null;
    }

    private static IResult? BuyGetError(StorefrontCouponBuyGetWrite? offer, bool isNew)
    {
        if (offer is null)
        {
            return EndpointHelpers.Invalid("BuyGet", "Say how many to buy and how many they get.");
        }

        if (offer.BuyQuantity is < 1 or > MaxOfferQuantity)
        {
            return EndpointHelpers.Invalid("BuyGet.BuyQuantity", $"Enter how many to buy, from 1 to {MaxOfferQuantity}.");
        }

        if (offer.GetQuantity is < 1 or > MaxOfferQuantity)
        {
            return EndpointHelpers.Invalid("BuyGet.GetQuantity", $"Enter how many they get, from 1 to {MaxOfferQuantity}.");
        }

        if (offer.Percent is < 1 or > 100)
        {
            return EndpointHelpers.Invalid("BuyGet.Percent", "Choose a percentage from 1 to 100.");
        }

        if (offer.MaxPerOrder is < 1)
        {
            return EndpointHelpers.Invalid("BuyGet.MaxPerOrder", "Enter how many times one order can get it, or leave it empty.");
        }

        if (offer.GetFrom is not ("same" or "other"))
        {
            return EndpointHelpers.Invalid("BuyGet.GetFrom", "Choose the same products or other ones.");
        }

        var keepsGiven = offer is { GetProductIds: null, GetSizeIds: null } && !isNew;
        return offer.GetFrom == "same" || keepsGiven || offer.GetProductIds is { Count: > 0 } || offer.GetSizeIds is { Count: > 0 }
            ? null
            : NoProductChosen();
    }

    private static IResult? SetError(StorefrontCouponSetWrite? set)
    {
        if (set is null)
        {
            return EndpointHelpers.Invalid("Set", "Say how many, and what they cost together.");
        }

        if (set.Quantity is < 2 or > MaxOfferQuantity)
        {
            return EndpointHelpers.Invalid("Set.Quantity", $"Enter how many make a set, from 2 to {MaxOfferQuantity}.");
        }

        if (set.Price <= 0m)
        {
            return EndpointHelpers.Invalid("Set.Price", "Enter a price greater than zero.");
        }

        if (set.Takes is not (PriceSetRule.Costliest or PriceSetRule.Cheapest))
        {
            return EndpointHelpers.Invalid("Set.Takes", "Choose whether the costliest or the cheapest count.");
        }

        return set.MaxPerOrder is < 1
            ? EndpointHelpers.Invalid("Set.MaxPerOrder", "Enter how many sets one order can have, or leave it empty.")
            : null;
    }

    /// <summary>As many as one line of a basket can have.</summary>
    private const int MaxOfferQuantity = 999;

    /// <summary>The kind, and what get_from says for it.</summary>
    private const string Gift = "gift";

    /// <summary>
    /// Whether a saved one is the only kind older pages know, a percent or an amount with a code. Then where what it
    /// gives comes from: same, other or gift. And whether that has exact sizes, which older pages don't know either. Last,
    /// whether it's for chosen customers.
    /// </summary>
    private static async Task<(bool IsPlainCode, string? GetFrom, bool HasSizes, bool IsChosen)> SavedKindAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid couponId, CancellationToken cancellationToken)
    {
        await using var command = EndpointHelpers.Sql(connection, transaction, """
            select c.code is not null and c.buy_quantity is null and c.get_from is null, c.get_from,
                   exists (select 1 from public.storefront_coupon_get_products given
                           where given.coupon_id = c.id and given.organization_id = c.organization_id and given.product_id is not null),
                   c.customer_eligibility = 'chosen'
            from public.storefront_coupons c
            where c.id = @id and c.organization_id = @org_id
            """);
        command.Parameters.AddTyped("id", NpgsqlDbType.Uuid, couponId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? (reader.GetBoolean(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetBoolean(2), reader.GetBoolean(3))
            : (true, null, false, false);
    }

    private static IResult? AppsError(bool shiso, bool branded) =>
        shiso || branded ? null : EndpointHelpers.Invalid("publishShiso", "Choose Shiso, the branded app, or both.");

    private static async Task<bool> BrandedAppActiveAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, CancellationToken cancellationToken)
    {
        await using var command = EndpointHelpers.Sql(connection, transaction,
            "select branded_app_status from public.organizations where id = @org_id");
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is "active";
    }

    private static async Task<DateOnly> FarmTodayAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, CancellationToken cancellationToken)
    {
        await using var command = EndpointHelpers.Sql(connection, transaction,
            "select timezone from public.organizations where id = @org_id");
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        var zone = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        return FarmCalendar.Today(zone);
    }

    /// <summary>
    /// Whether another coupon with uses left has the same letters on any of the same days. Two that never meet can
    /// share a code, so next month's can be scheduled while this month's is still on.
    /// </summary>
    private static async Task<bool> ActiveCouponCodeExistsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        string code,
        DateOnly? startsOn,
        DateOnly? endsOn,
        DateOnly today,
        Guid? excludeId,
        CancellationToken cancellationToken)
    {
        await using var command = EndpointHelpers.Sql(connection, transaction, $"""
            select exists(
                select 1
                from public.storefront_coupons c
                where c.organization_id = @org_id
                  and lower(c.code) = lower(@code)
                  and (@exclude_id is null or c.id <> @exclude_id)
                  and (c.ends_on is null or c.ends_on >= @from)
                  and (c.starts_on is null or @to is null or c.starts_on <= @to)
                  and (
                      c.max_uses is null
                      or (
                          select count(*)
                          from public.storefront_coupon_redemptions r
                          where r.coupon_id = c.id and r.organization_id = c.organization_id
                            and {StorefrontCouponPricing.UsedSql}
                      ) < c.max_uses
                  )
            )
            """);
        command.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("code", NpgsqlDbType.Varchar, code)
            .AddTyped("from", NpgsqlDbType.Date, startsOn > today ? startsOn : today)
            .AddTyped("to", NpgsqlDbType.Date, endsOn)
            .AddTyped("exclude_id", NpgsqlDbType.Uuid, excludeId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    private static async Task<bool> RowExistsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string table, Guid id, Guid orgId, CancellationToken cancellationToken)
    {
        await using var command = EndpointHelpers.Sql(connection, transaction, $"""
            select exists(select 1 from public.{table} where id = @id and organization_id = @org_id)
            """);
        command.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    private static async Task<short?> NextSortAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string table, Guid orgId, int limit, CancellationToken cancellationToken)
    {
        await using var command = EndpointHelpers.Sql(connection, transaction, $"""
            select coalesce(max(sort_order), 0) from public.{table} where organization_id = @org_id
            """);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        var max = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        return max >= limit ? null : (short)(max + 1);
    }
}

public sealed record StorefrontBannerDto(
    Guid Id,
    string StoragePath,
    string PublicUrl,
    int SortOrder,
    bool PublishShiso,
    bool PublishBranded,
    string Destination,
    Guid? ProductId,
    string? ProductName,
    Guid? CategoryId,
    string? CategoryName);

public sealed record StorefrontBannerWrite(
    string StoragePath,
    string PublicUrl,
    bool PublishShiso,
    bool PublishBranded,
    string Destination,
    Guid? ProductId,
    Guid? CategoryId);

/// <summary>A product in a category. ProductId is its first size, for screens that only know sizes.</summary>
public sealed record StorefrontCategoryProductDto(Guid ProductId, string Name, int SortOrder, Guid GroupId);

public sealed record StorefrontCategoryCreated(Guid Id);

public sealed record StorefrontCategoryPicture(string PublicUrl, string StoragePath);

/// <param name="Rule">Null when the brand picks the products. Otherwise on_offer or new, and they come and go by themselves.</param>
public sealed record StorefrontCategoryDto(
    Guid Id,
    string Name,
    int SortOrder,
    bool PublishShiso,
    bool PublishBranded,
    IReadOnlyList<StorefrontCategoryProductDto> Products,
    string? Description,
    StorefrontCategoryPicture? Picture,
    string? Rule);

/// <summary>GroupIds are its products in order. Leaving both lists out keeps the ones it has.</summary>
/// <param name="Description">Leaving it out keeps the one it has, and an empty one takes it away.</param>
/// <param name="Picture">Leaving it out keeps the one it has, unless <paramref name="RemovePicture"/> is on.</param>
/// <param name="Rule">Only when adding one: on_offer or new.</param>
public sealed record StorefrontCategoryWrite(
    string Name, bool PublishShiso, bool PublishBranded, Guid[]? ProductIds = null, Guid[]? GroupIds = null,
    string? Description = null, StorefrontCategoryPicture? Picture = null, bool RemovePicture = false, string? Rule = null);

public sealed record StorefrontOrderWrite(Guid[]? Ids);

/// <param name="Code">Null on an offer that starts by itself.</param>
/// <param name="BuyGet">Filled for a buy X, get Y. Then there's no percent or amount.</param>
/// <param name="Set">Filled for a set at one price, the same way.</param>
/// <param name="Gift">Filled for a free gift, the same way. <paramref name="MinAmount"/> is what they have to spend.</param>
/// <param name="ChosenCustomers">Who it's for when <paramref name="CustomerEligibility"/> is chosen. Being in one is enough, and empty is nobody.</param>
public sealed record StorefrontCouponDto(
    Guid Id,
    string? Code,
    int? Percent,
    decimal? Amount,
    bool PublishShiso,
    bool PublishBranded,
    DateOnly? StartsOn,
    DateOnly? EndsOn,
    string? Description,
    string CustomerEligibility,
    decimal? MinAmount,
    string PaymentMethod,
    decimal? MaxDiscount,
    int? MaxUses,
    int? MaxUsesPerUser,
    DateTimeOffset CreatedAt,
    int UsedCount,
    decimal TotalDiscount,
    decimal TotalSales,
    int ClientCount,
    string AppliesTo,
    IReadOnlyList<StorefrontCouponProduct> Products,
    StorefrontCouponBuyGet? BuyGet,
    PriceSetRule? Set,
    StorefrontCouponGift? Gift,
    IReadOnlyList<StorefrontCouponCustomer> ChosenCustomers);

/// <param name="Percent">What comes off the ones they get. 100 is free.</param>
/// <param name="GetFrom">same: the cheapest of what they buy. other: one of <paramref name="GetProducts"/>.</param>
/// <param name="MaxPerOrder">How many times one order can get it. Null means no end.</param>
public sealed record StorefrontCouponBuyGet(
    int BuyQuantity, int GetQuantity, int Percent, string GetFrom, IReadOnlyList<StorefrontCouponProduct> GetProducts, int? MaxPerOrder);

/// <param name="Products">The sizes to choose from, in order. The first one in stock goes in by itself. Empty once all were deleted.</param>
public sealed record StorefrontCouponGift(IReadOnlyList<StorefrontCouponProduct> Products);

/// <summary>A product a coupon works on, leaves out or gives.</summary>
/// <param name="SizeId">When it's one exact size of the product. Null means every size.</param>
/// <param name="Size">What that size is called, such as "100 g". Null when the product has only one.</param>
public sealed record StorefrontCouponProduct(Guid Id, string Name, Guid? SizeId = null, string? Size = null);

public sealed record StorefrontCouponRedemptionDto(
    Guid Id,
    string OrderNumber,
    string CustomerName,
    decimal DiscountAmount,
    DateTimeOffset CreatedAt);

/// <summary>How often a coupon was used on one day. Cancelled orders don't count.</summary>
public sealed record StorefrontCouponDay(DateOnly Day, int Uses);

/// <param name="Code">Left out for one that starts by itself.</param>
/// <param name="Kind">percent, amount, buy_get, set or gift. A page from before offers existed leaves it out.</param>
/// <param name="ChosenCustomers">Who it's for, when that's chosen customers. Left out while changing one, it keeps who it has.</param>
public sealed record StorefrontCouponWrite(
    string? Code,
    int? Percent,
    decimal? Amount,
    bool PublishShiso,
    bool PublishBranded,
    DateOnly? StartsOn,
    DateOnly? EndsOn,
    string? Description,
    string? CustomerEligibility,
    decimal? MinAmount,
    string? PaymentMethod,
    decimal? MaxDiscount,
    int? MaxUses,
    int? MaxUsesPerUser,
    string? AppliesTo = null,
    IReadOnlyList<Guid>? ProductIds = null,
    string? Kind = null,
    StorefrontCouponBuyGetWrite? BuyGet = null,
    StorefrontCouponSetWrite? Set = null,
    StorefrontCouponGiftWrite? Gift = null,
    IReadOnlyList<StorefrontCouponCustomerWrite>? ChosenCustomers = null);

/// <param name="SizeIds">The exact sizes, in the order to try them. Left out while changing one, it keeps the ones it has.</param>
public sealed record StorefrontCouponGiftWrite(IReadOnlyList<Guid>? SizeIds = null);

/// <param name="Takes">costliest or cheapest.</param>
public sealed record StorefrontCouponSetWrite(int Quantity, decimal Price, string? Takes, int? MaxPerOrder = null);

/// <param name="GetProductIds">Products they can get in every size.</param>
/// <param name="GetSizeIds">Exact sizes they can get. With both lists left out while changing one, it keeps what it has.</param>
public sealed record StorefrontCouponBuyGetWrite(
    int BuyQuantity, int GetQuantity, int Percent, string? GetFrom, IReadOnlyList<Guid>? GetProductIds = null, int? MaxPerOrder = null,
    IReadOnlyList<Guid>? GetSizeIds = null);
