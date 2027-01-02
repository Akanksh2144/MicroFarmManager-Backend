using System.Security.Claims;
using System.Text.Json;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Products as people see them: one product with its sizes and colours, photos, GST and food
/// details. Each size is a row in public.products, which orders, stock and imports use
/// through <see cref="ProductEndpoints"/>.
/// </summary>
public static partial class ProductGroupEndpoints
{
    private const int DefaultPageSize = 25;
    private const int MaxPageSize = 100;
    private const int MaxFullPageSize = 50;
    private const int MaxChangedProducts = 500;

    // Undoing one change can take an entry for each product, one for stock and one for a category.
    private const int MaxChanges = MaxChangedProducts + 2;

    private static readonly string[] ViewPermissions = ["crops:view", "orders:view", "orders:create", "inventory:view"];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapProductGroupEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/product-groups").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", ListAsync).WithName("ListProductGroups").RequirePermission(ViewPermissions);
        group.MapGet("/full", ListFullAsync).WithName("ListFullProductGroups").RequirePermission(ViewPermissions);
        group.MapGet("/costs", CostsAsync).WithName("ListProductCosts").RequirePermission(CostPermissions);
        group.MapGet("/address", CheckAddressAsync).WithName("CheckProductAddress").RequirePermission("crops:manage");
        group.MapGet("/{id:guid}", GetAsync).WithName("GetProductGroup").RequirePermission(ViewPermissions);
        group.MapGet("/{id:guid}/neighbours", NeighboursAsync).WithName("GetProductGroupNeighbours").RequirePermission(ViewPermissions);
        group.MapGet("/{id:guid}/changes", HistoryAsync).WithName("ListProductGroupChanges").RequirePermission(ViewPermissions);
        group.MapGet("/{id:guid}/bought-together", BoughtTogetherAsync).WithName("ListProductsBoughtTogether").RequirePermission(ViewPermissions);
        group.MapGet("/{id:guid}/sales", SalesAsync).WithName("GetProductGroupSales").RequirePermission(SalesPermissions);
        group.MapPost("/", CreateAsync).WithName("CreateProductGroup").RequirePermission("crops:manage").WithIdempotency();
        group.MapPut("/{id:guid}", UpdateAsync).WithName("UpdateProductGroup").RequirePermission("crops:manage");
        group.MapDelete("/{id:guid}", DeleteAsync).WithName("DeleteProductGroup").RequirePermission("crops:manage");
        group.MapPut("/{id:guid}/stock", SetStockAsync).WithName("SetProductGroupStock").RequirePermission("crops:manage");
        group.MapPost("/changes", ChangeAsync).WithName("ChangeProductGroups").RequirePermission("crops:manage");
        return app;
    }

    private static async Task<IResult> ListAsync(
        [AsParameters] ListQuery query,
        int? page,
        int? pageSize,
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IPermissionChecker permissions,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        var seesSales = await permissions.HasAnyPermissionAsync(SalesPermissions, cancellationToken);
        var (filter, problem) = await ListFilter.ReadAsync(orgId, query, seesSales, http, cancellationToken);
        if (problem is not null)
        {
            return problem;
        }

        var take = Math.Clamp(pageSize ?? DefaultPageSize, 1, MaxPageSize);
        var number = Math.Max(page ?? 1, 1);

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var batch = new NpgsqlBatch(connection);
        void AddCommand(string sql)
        {
            var command = new NpgsqlBatchCommand(sql);
            filter.AddTo(command.Parameters);
            command.Parameters
                .AddTyped("take", NpgsqlDbType.Integer, take)
                .AddTyped("skip", NpgsqlDbType.Integer, (int)Math.Min((long)(number - 1) * take, int.MaxValue));
            batch.BatchCommands.Add(command);
        }

        AddCommand($"select count(*)::int from public.product_groups g where {ListFilter.Sql}");
        AddCommand($"""
            select g.id from (
                select g.id, g.name, {filter.SortKeySql} as sort_key
                from public.product_groups g {filter.SortFromSql}
                where {ListFilter.Sql}) g
            order by {filter.OrderSql}
            limit @take offset @skip
            """);
        AddCommand($"""
            select count(*)::int,
                   count(*) filter (where g.status = 'on_sale')::int,
                   count(*) filter (where g.status = 'hidden')::int,
                   count(*) filter (where g.loose_unit is null and not exists (
                       select 1 from public.product_group_images i
                       where i.group_id = g.id and i.organization_id = g.organization_id))::int,
                   count(*) filter (where exists (
                       select 1 from public.products s
                       where s.group_id = g.id and s.organization_id = g.organization_id and s.is_active and {IsSoldOutSql}))::int,
                   case when {ChargesGstSql} then count(*) filter (where {NeedsTaxRateSql})::int end,
                   case when {ChargesGstSql} then count(*) filter (where {NeedsHsnSql})::int end,
                   count(*) filter (where {NeedsFoodSql})::int
            from public.product_groups g
            where g.organization_id = @org_id and g.removed_at is null
            """);

        int total;
        var ids = new List<Guid>();
        ProductGroupCounts counts;
        await using (var reader = await batch.ExecuteReaderAsync(cancellationToken))
        {
            await reader.ReadAsync(cancellationToken);
            total = reader.GetInt32(0);
            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                ids.Add(reader.GetGuid(0));
            }

            await reader.NextResultAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            counts = new ProductGroupCounts(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4))
            {
                NeedsTaxRate = reader.IsDBNull(5) ? null : reader.GetInt32(5),
                NeedsHsn = reader.IsDBNull(6) ? null : reader.GetInt32(6),
                NeedsFood = reader.GetInt32(7),
            };
        }

        var items = await ReadListItemsAsync(connection, null, orgId, ids, cancellationToken);
        if (seesSales && items.Count > 0)
        {
            var sold = await ReadSoldAsync(connection, filter, ids, cancellationToken);
            items = items.ConvertAll(item => item with { Sold30Days = sold.GetValueOrDefault(item.Id) });
        }

        return Results.Ok(new ProductGroupListResponse(items, total, number, take, counts));
    }

    /// <summary>
    /// Every product with everything about it, for a spreadsheet of them all. Orders and stock are
    /// left out, so the counts in each size are 0.
    /// </summary>
    private static async Task<IResult> ListFullAsync(
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        int? page,
        int? pageSize,
        CancellationToken cancellationToken)
    {
        var take = Math.Clamp(pageSize ?? MaxFullPageSize, 1, MaxFullPageSize);
        var number = Math.Max(page ?? 1, 1);
        var orgId = tenant.FarmId.Value;
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            select count(*)::int from public.product_groups g where g.organization_id = @org_id and g.removed_at is null;
            select g.id from public.product_groups g
            where g.organization_id = @org_id and g.removed_at is null
            order by lower(g.name), g.id
            limit @take offset @skip;
            """, connection);
        command.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("take", NpgsqlDbType.Integer, take)
            .AddTyped("skip", NpgsqlDbType.Integer, (int)Math.Min((long)(number - 1) * take, int.MaxValue));
        int total;
        var ids = new List<Guid>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            await reader.ReadAsync(cancellationToken);
            total = reader.GetInt32(0);
            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                ids.Add(reader.GetGuid(0));
            }
        }

        var items = await ReadManyAsync(connection, null, orgId, [.. ids], withUsage: false, cancellationToken);
        return Results.Ok(new FullProductGroupListResponse(items, total, number, take));
    }

    private static async Task<IResult> GetAsync(
        Guid id,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IPermissionChecker permissions,
        CancellationToken cancellationToken)
    {
        var seesCosts = await permissions.HasAnyPermissionAsync(CostPermissions, cancellationToken);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var product = await ReadAsync(connection, null, tenant.FarmId.Value, id, cancellationToken);
        if (product is null)
        {
            return EndpointHelpers.NotFound("Product not found.");
        }

        return Results.Ok(seesCosts ? await WithCostsAsync(connection, null, tenant.FarmId.Value, product, cancellationToken) : product);
    }

    private static Task<IResult> CreateAsync(
        [FromBody] ProductGroupWrite request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IPermissionChecker permissions,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken) =>
        SaveAsync(null, request, user, dataSource, tenant.FarmId.Value, permissions, realtime, cancellationToken);

    private static Task<IResult> UpdateAsync(
        Guid id,
        [FromBody] ProductGroupWrite request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IPermissionChecker permissions,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken) =>
        SaveAsync(id, request, user, dataSource, tenant.FarmId.Value, permissions, realtime, cancellationToken);

    private static async Task<IResult> SaveAsync(
        Guid? id, ProductGroupWrite request, ClaimsPrincipal user, NpgsqlDataSource dataSource, Guid orgId,
        IPermissionChecker permissions, IRealtimeEventService realtime, CancellationToken cancellationToken)
    {
        var errors = ProductGroupRules.Check(request, out var draft);
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        if (await RefuseOpeningStockAsync(id, draft, permissions, cancellationToken) is { } refused)
        {
            return refused;
        }

        var callerId = OrganizationAuthorization.CallerId(user);
        var seesCosts = await permissions.HasAnyPermissionAsync(CostPermissions, cancellationToken);
        var counted = Array.Empty<Guid>();
        var result = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, callerId, async (connection, transaction) =>
        {
            var before = ProductHistory.Nothing;
            if (id is { } existing && await ProductGroupWriter.LockAsync(connection, transaction, orgId, existing, cancellationToken) is not null)
            {
                before = await ProductHistory.ReadAsync(connection, transaction, orgId, [existing], cancellationToken);
            }

            var (savedId, problem) = await ProductGroupWriter.SaveAsync(connection, transaction, orgId, id, request, draft, cancellationToken);
            if (problem is not null)
            {
                return problem;
            }

            counted = await SaveCostsAndStockAsync(connection, transaction, orgId, savedId, draft, seesCosts, callerId, cancellationToken);
            await ProductHistory.AddAsync(connection, transaction, orgId, [savedId], before, ProductChangeSources.Form, callerId, cancellationToken);
            var saved = (await ReadAsync(connection, transaction, orgId, savedId, cancellationToken))!;
            if (seesCosts)
            {
                saved = await WithCostsAsync(connection, transaction, orgId, saved, cancellationToken);
            }

            return id is null ? Results.Created($"/api/v1/product-groups/{savedId}", saved) : Results.Ok(saved);
        }, cancellationToken);
        if (counted.Length > 0 && EndpointHelpers.IsSuccess(result))
        {
            realtime.Publish(orgId, "stock.changed", new { productIds = counted });
        }

        return result;
    }

    private static async Task<IResult> DeleteAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (connection, transaction) =>
        {
            if (await ProductGroupWriter.LockAsync(connection, transaction, orgId, id, cancellationToken) is null)
            {
                return EndpointHelpers.NotFound("Product not found.");
            }

            // Orders, stock, repeat orders and store links keep the sizes they use, so such a product is only put away.
            var used = await ProductGroupWriter.InUseAsync(
                connection, transaction, orgId, await ProductGroupWriter.SizeIdsAsync(connection, transaction, orgId, id, cancellationToken), cancellationToken);
            await transaction.SaveAsync("delete_product", cancellationToken);
            try
            {
                if (used.Count > 0)
                {
                    return await PutAwayAsync();
                }

                await using var delete = EndpointHelpers.Sql(connection, transaction, """
                    delete from public.product_recipe_items
                    where organization_id = @org_id
                      and product_id in (select p.id from public.products p where p.group_id = @id and p.organization_id = @org_id);
                    delete from public.product_groups where id = @id and organization_id = @org_id;
                    """);
                delete.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                await delete.ExecuteNonQueryAsync(cancellationToken);
                return Results.Ok(new DeleteProductGroupResponse(id, "deleted"));
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.ForeignKeyViolation)
            {
                await transaction.RollbackAsync("delete_product", cancellationToken);
            }

            return await PutAwayAsync();

            async Task<IResult> PutAwayAsync()
            {
                await using var remove = EndpointHelpers.Sql(connection, transaction,
                    "update public.product_groups set removed_at = now() where id = @id and organization_id = @org_id");
                remove.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                await remove.ExecuteNonQueryAsync(cancellationToken);
                return Results.Ok(new DeleteProductGroupResponse(id, "removed"));
            }
        }, cancellationToken);
    }

    private static async Task<IResult> SetStockAsync(
        Guid id,
        [FromBody] ProductStockWrite request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        if (request.SoldOut is not { } soldOut)
        {
            return EndpointHelpers.Invalid(nameof(request.SoldOut), "Say whether it's sold out.");
        }

        var orgId = tenant.FarmId.Value;
        var callerId = OrganizationAuthorization.CallerId(user);
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, callerId, async (connection, transaction) =>
        {
            // The same order of locks as a save, so the two wait for each other instead of colliding.
            if (await ProductGroupWriter.LockAsync(connection, transaction, orgId, id, cancellationToken) is null)
            {
                return EndpointHelpers.NotFound("Product not found.");
            }

            var before = await ProductHistory.ReadAsync(connection, transaction, orgId, [id], cancellationToken);
            await using (var update = EndpointHelpers.Sql(connection, transaction, """
                update public.products p
                set sold_out = @sold_out, back_on = case when @sold_out then @back_on end
                from public.product_groups g
                where g.id = p.group_id and g.organization_id = p.organization_id and g.removed_at is null
                  and p.group_id = @id and p.organization_id = @org_id and p.is_active
                  and (@sizes::uuid[] is null or p.id = any(@sizes))
                """))
            {
                update.Parameters
                    .AddTyped("id", NpgsqlDbType.Uuid, id)
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("sold_out", NpgsqlDbType.Boolean, soldOut)
                    .AddTyped("back_on", NpgsqlDbType.Date, request.BackOn)
                    .AddTyped("sizes", NpgsqlDbType.Array | NpgsqlDbType.Uuid, request.SizeIds?.ToArray());
                if (await update.ExecuteNonQueryAsync(cancellationToken) == 0)
                {
                    return EndpointHelpers.NotFound("Product not found.");
                }
            }

            await ProductHistory.AddAsync(connection, transaction, orgId, [id], before, ProductChangeSources.Form, callerId, cancellationToken);
            return Results.Ok((await ReadListItemsAsync(connection, transaction, orgId, [id], cancellationToken)).Single());
        }, cancellationToken);
    }

    private sealed record Before(
        Guid Id, string Name, string Status, bool Shiso, bool Branded, decimal? Tax, string? Hsn,
        bool HasPhoto, bool HasPrices, Dictionary<Guid, int> Categories, SoldOutSize[] SoldOut, bool IsLoose, DateTime? GoesOnSaleAt);

    /// <summary>
    /// Changes several products at once, and answers with the changes that would put them back.
    /// A product that can't go on sale yet, because it has no photo or price, is left alone and named.
    /// </summary>
    private static async Task<IResult> ChangeAsync(
        [FromBody] ProductGroupChangesRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        if (request.Changes is not { Count: > 0 and <= MaxChanges } changes)
        {
            return EndpointHelpers.Invalid(nameof(request.Changes), $"Send 1 to {MaxChanges} changes.");
        }

        for (var i = 0; i < changes.Count; i++)
        {
            if (CheckChange(changes[i]) is var (field, message))
            {
                return EndpointHelpers.Invalid($"Changes[{i}].{field}", message);
            }
        }

        var orgId = tenant.FarmId.Value;
        var callerId = OrganizationAuthorization.CallerId(user);
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, callerId, async (connection, transaction) =>
        {
            if (changes.Any(c => c.PublishBranded == true)
                && !await ProductEndpoints.BrandedAppActiveAsync(connection, transaction, orgId, cancellationToken))
            {
                return EndpointHelpers.Invalid(nameof(ProductGroupChange.PublishBranded), "Your own app isn't on yet.");
            }

            var changed = new HashSet<Guid>();
            var skipped = new List<ProductGroupSkipped>();
            var undo = new List<ProductGroupChange>();
            var (offers, prices, photos) = (0, 0, 0);
            var locked = await LockChangedAsync(connection, transaction, orgId, changes, cancellationToken);
            var was = await ProductHistory.ReadAsync(connection, transaction, orgId, locked, cancellationToken);
            foreach (var change in changes)
            {
                if (change.Prices is not null)
                {
                    var done = await ChangePricesAsync(connection, transaction, orgId, change, cancellationToken);
                    changed.UnionWith(done.Products);
                    skipped.AddRange(done.Skipped);
                    prices += done.Undo.Count;
                    if (done.Undo.Count > 0)
                    {
                        undo.Insert(0, new ProductGroupChange { Prices = done.Undo, Undo = true });
                    }

                    continue;
                }

                if (change.AddPhotos is not null || change.RemovePhotos is not null)
                {
                    var done = change.AddPhotos is { } added
                        ? await AddPhotosAsync(connection, transaction, orgId, added, cancellationToken)
                        : await RemovePhotosAsync(connection, transaction, orgId, change.RemovePhotos!, cancellationToken);
                    changed.UnionWith(done.Products);
                    skipped.AddRange(done.Skipped);
                    photos += done.Added;
                    if (done.Undo.Count > 0)
                    {
                        undo.Insert(0, new ProductGroupChange { RemovePhotos = done.Undo, Undo = true });
                    }

                    continue;
                }

                if (change.Offers is not null)
                {
                    var done = await ChangeOffersAsync(connection, transaction, orgId, change, cancellationToken);
                    if (done.Problem is not null)
                    {
                        return done.Problem;
                    }

                    changed.UnionWith(done.Products);
                    skipped.AddRange(done.Skipped);
                    offers += done.Count;
                    // Clearing old offers can add sizes nobody asked for, so this can be more than one change holds.
                    undo.InsertRange(0, done.Undo.Chunk(MaxOffers).Select(part => new ProductGroupChange { Offers = part, Undo = true }));
                    continue;
                }

                var before = await ReadBeforeAsync(connection, transaction, orgId, change.Ids!.Distinct().ToArray(), cancellationToken);
                var ready = new List<Before>();
                foreach (var product in before)
                {
                    if (NotReady(product, change) is { } reason)
                    {
                        skipped.Add(new ProductGroupSkipped(product.Id, product.Name, reason));
                    }
                    else
                    {
                        ready.Add(product);
                    }
                }

                if (ready.Count == 0)
                {
                    continue;
                }

                if (!await ApplyAsync(connection, transaction, orgId, change, ready.Select(p => p.Id).ToArray(), cancellationToken))
                {
                    return EndpointHelpers.Invalid(nameof(change.AddCategoryId), "That category was deleted. Pick another.");
                }

                changed.UnionWith(ready.Select(p => p.Id));
                undo.InsertRange(0, UndoOf(change, ready));
            }

            await ProductHistory.AddAsync(
                connection, transaction, orgId, [.. changed], was,
                changes.All(c => c.Undo) ? ProductChangeSources.Undo : ProductChangeSources.Several, callerId, cancellationToken);
            return Results.Ok(new ProductGroupChangesResponse(changed.Count, skipped, undo, offers, prices, photos));
        }, cancellationToken);
    }

    private static (string Field, string Message)? CheckChange(ProductGroupChange change)
    {
        if (change.Offers is not null)
        {
            return CheckOffers(change);
        }

        if (change.Prices is not null)
        {
            return CheckPrices(change);
        }

        if (change.AddPhotos is not null || change.RemovePhotos is not null)
        {
            return CheckPhotos(change);
        }

        if (change.Ids is not { Count: > 0 and <= MaxChangedProducts })
        {
            return (nameof(change.Ids), $"Pick 1 to {MaxChangedProducts} products.");
        }

        if (change.Status is not (null or "on_sale" or "hidden"))
        {
            return (nameof(change.Status), "Choose on sale or hidden.");
        }

        if (change.GoesOnSaleAt is not null && change is not { Undo: true, Status: "hidden" })
        {
            return (nameof(change.GoesOnSaleAt), "Set the day on the product's own page.");
        }

        if (change.TaxRatePercent is { } rate && !ProductGroupRules.IsRate(rate))
        {
            return (nameof(change.TaxRatePercent), "Enter a GST rate from 0 to 100.");
        }

        if (change is { UseDefaultTaxRate: true, TaxRatePercent: not null })
        {
            return (nameof(change.TaxRatePercent), "Set a rate, or use the brand's, not both.");
        }

        if (!Integrations.ZohoBooksSync.TryHsn(change.HsnSacCode, out _))
        {
            return (nameof(change.HsnSacCode), "An HSN code has 4 to 8 digits.");
        }

        if (change.RestoreCategory is { } restore
            && (restore.Places is not { Count: > 0 and <= MaxChangedProducts } || restore.Places.Any(p => p.Position < 1)))
        {
            return (nameof(change.RestoreCategory), "Say where each product goes in the category.");
        }

        return change is { SoldOut: not null, SoldOutSizes: not null }
            ? (nameof(change.SoldOut), "Mark all of them, or name the sizes, not both.")
            : null;
    }

    /// <summary>Only a change that puts a product on sale asks whether it's ready for that.</summary>
    private static string? NotReady(Before product, ProductGroupChange change)
    {
        if (product.IsLoose && (change.PublishShiso == true || change.PublishBranded == true))
        {
            return "It's sold loose, only at the counter.";
        }

        if (product.IsLoose && change.UseDefaultTaxRate && !change.Undo)
        {
            return "It's sold loose, so it needs its own GST rate.";
        }

        if ((change.Status ?? product.Status) != "on_sale")
        {
            return null;
        }

        if (change.Status == "on_sale" && product.Status != "on_sale" && !product.HasPrices && !change.Undo)
        {
            return "Add a price first.";
        }

        var shiso = change.PublishShiso ?? product.Shiso;
        var wasOnShiso = product.Shiso && product.Status == "on_sale";
        return shiso && !wasOnShiso && !product.HasPhoto ? "Add a photo first. Shiso needs one." : null;
    }

    private static async Task<List<Before>> ReadBeforeAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid[] ids, CancellationToken cancellationToken)
    {
        await using var command = EndpointHelpers.Sql(connection, transaction, """
            select g.id, g.name, g.status, g.publish_shiso, g.publish_branded, g.tax_rate_percent, g.hsn_sac_code,
                   exists (select 1 from public.product_group_images i where i.group_id = g.id and i.organization_id = g.organization_id),
                   not exists (
                       select 1 from public.products p
                       where p.group_id = g.id and p.organization_id = g.organization_id and p.is_active and p.unit_price = 0),
                   (select coalesce(jsonb_object_agg(c.category_id, c.sort_order), '{}')::text
                    from public.product_group_categories c where c.group_id = g.id and c.organization_id = g.organization_id),
                   (select coalesce(jsonb_agg(jsonb_build_object('id', p.id, 'backOn', p.back_on)), '[]')::text
                    from public.products p
                    where p.group_id = g.id and p.organization_id = g.organization_id and p.is_active and p.sold_out),
                   g.loose_unit is not null, private.brand_clock(g.organization_id, g.goes_on_sale_at)
            from public.product_groups g
            where g.organization_id = @org_id and g.id = any(@ids) and g.removed_at is null
            order by g.id
            for update of g
            """);
        command.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids);
        var products = new List<Before>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            products.Add(new Before(
                reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3), reader.GetBoolean(4),
                reader.IsDBNull(5) ? null : reader.GetDecimal(5), Text(reader, 6), reader.GetBoolean(7), reader.GetBoolean(8),
                JsonSerializer.Deserialize<Dictionary<Guid, int>>(reader.GetString(9), Json) ?? [],
                JsonSerializer.Deserialize<SoldOutSize[]>(reader.GetString(10), Json) ?? [],
                reader.GetBoolean(11),
                reader.IsDBNull(12) ? null : reader.GetDateTime(12)));
        }

        return products;
    }

    private static async Task<bool> ApplyAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, ProductGroupChange change, Guid[] ids, CancellationToken cancellationToken)
    {
        Integrations.ZohoBooksSync.TryHsn(change.HsnSacCode, out var hsn);
        await using (var update = EndpointHelpers.Sql(connection, transaction, """
            update public.product_groups
            set status = coalesce(@status, status),
                goes_on_sale_at = case when @status is null then goes_on_sale_at else private.brand_moment(@org_id, @goes_on_sale) end,
                publish_shiso = coalesce(@shiso, publish_shiso),
                publish_branded = coalesce(@branded, publish_branded),
                tax_rate_percent = case when @default_tax then null else coalesce(@tax, tax_rate_percent) end,
                hsn_sac_code = case when @set_hsn then @hsn else hsn_sac_code end
            where organization_id = @org_id and id = any(@ids)
            """))
        {
            update.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids)
                .AddTyped("status", NpgsqlDbType.Text, change.Status)
                .AddTyped("goes_on_sale", NpgsqlDbType.Timestamp, change.GoesOnSaleAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Unspecified) : null)
                .AddTyped("shiso", NpgsqlDbType.Boolean, change.PublishShiso)
                .AddTyped("branded", NpgsqlDbType.Boolean, change.PublishBranded)
                .AddTyped("default_tax", NpgsqlDbType.Boolean, change.UseDefaultTaxRate)
                .AddTyped("tax", NpgsqlDbType.Numeric, change.TaxRatePercent)
                .AddTyped("set_hsn", NpgsqlDbType.Boolean, change.HsnSacCode is not null)
                .AddTyped("hsn", NpgsqlDbType.Text, hsn);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        if (change.Status == "on_sale")
        {
            // An older screen could switch off every size of a product. On sale means it has some.
            await using var sizes = EndpointHelpers.Sql(connection, transaction, """
                update public.products p
                set is_active = true
                where p.organization_id = @org_id and p.group_id = any(@ids) and not p.is_active
                  and not exists (
                      select 1 from public.products other
                      where other.group_id = p.group_id and other.organization_id = p.organization_id and other.is_active)
                """);
            sizes.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids);
            await sizes.ExecuteNonQueryAsync(cancellationToken);
        }

        if (change.SoldOut is not null)
        {
            await using var stock = EndpointHelpers.Sql(connection, transaction, """
                update public.products
                set sold_out = @sold_out, back_on = null
                where organization_id = @org_id and group_id = any(@ids) and is_active and sold_out <> @sold_out
                """);
            stock.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids)
                .AddTyped("sold_out", NpgsqlDbType.Boolean, change.SoldOut);
            await stock.ExecuteNonQueryAsync(cancellationToken);
        }

        if (change.SoldOutSizes is { } soldOut)
        {
            await using var stock = EndpointHelpers.Sql(connection, transaction, """
                update public.products p
                set sold_out = was.sold_out, back_on = was.back_on
                from (
                    select q.id, s.id is not null as sold_out, s.back_on
                    from public.products q
                    left join unnest(@sizes, @back_on) as s(id, back_on) on s.id = q.id
                    where q.organization_id = @org_id and q.group_id = any(@ids) and q.is_active) as was
                where p.id = was.id and p.organization_id = @org_id
                  and (p.sold_out, p.back_on) is distinct from (was.sold_out, was.back_on)
                """);
            stock.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids)
                .AddTyped("sizes", NpgsqlDbType.Array | NpgsqlDbType.Uuid, soldOut.Select(s => s.Id).ToArray())
                .AddTyped("back_on", NpgsqlDbType.Array | NpgsqlDbType.Date, soldOut.Select(s => s.BackOn).ToArray());
            await stock.ExecuteNonQueryAsync(cancellationToken);
        }

        if (change.RemoveCategoryId is { } removeFrom)
        {
            await using var remove = EndpointHelpers.Sql(connection, transaction, """
                delete from public.product_group_categories
                where organization_id = @org_id and category_id = @category_id and group_id = any(@ids)
                """);
            remove.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("category_id", NpgsqlDbType.Uuid, removeFrom)
                .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids);
            await remove.ExecuteNonQueryAsync(cancellationToken);
        }

        if (change.RestoreCategory is { } restore)
        {
            var places = restore.Places!.Where(p => ids.Contains(p.Id)).ToArray();
            await using var put = EndpointHelpers.Sql(connection, transaction, """
                insert into public.product_group_categories (category_id, organization_id, group_id, sort_order)
                select c.id, @org_id, place.id, place.position
                from unnest(@ids, @positions) as place(id, position)
                join public.storefront_categories c on c.id = @category_id and c.organization_id = @org_id and c.rule is null
                on conflict (category_id, group_id) do nothing
                """);
            put.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("category_id", NpgsqlDbType.Uuid, restore.CategoryId)
                .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, places.Select(p => p.Id).ToArray())
                .AddTyped("positions", NpgsqlDbType.Array | NpgsqlDbType.Integer, places.Select(p => p.Position).ToArray());
            if (await put.ExecuteNonQueryAsync(cancellationToken) == 0 && places.Length > 0
                && !await ProductGroupWriter.CategoryExistsAsync(connection, transaction, orgId, restore.CategoryId, cancellationToken))
            {
                return false;
            }
        }

        return change.AddCategoryId is not { } addTo
            || await ProductGroupWriter.AddToCategoryAsync(connection, transaction, orgId, ids, addTo, cancellationToken);
    }

    /// <summary>What to send back to undo a change. Products that had the same values share one entry.</summary>
    private static IEnumerable<ProductGroupChange> UndoOf(ProductGroupChange change, List<Before> products)
    {
        var entries = products
            .Select(p => (p.Id, Change: new ProductGroupChange
            {
                Status = change.Status is null || change.Status == p.Status && p.GoesOnSaleAt is null ? null : p.Status,
                GoesOnSaleAt = change.Status is null ? null : p.GoesOnSaleAt,
                PublishShiso = change.PublishShiso is null || change.PublishShiso == p.Shiso ? null : p.Shiso,
                PublishBranded = change.PublishBranded is null || change.PublishBranded == p.Branded ? null : p.Branded,
                TaxRatePercent = change.TaxRatePercent is not null || change.UseDefaultTaxRate ? p.Tax : null,
                UseDefaultTaxRate = change.TaxRatePercent is not null && p.Tax is null,
                HsnSacCode = change.HsnSacCode is null ? null : p.Hsn ?? string.Empty,
                RemoveCategoryId = change.AddCategoryId is { } added && !p.Categories.ContainsKey(added) ? added : null,
            }))
            .GroupBy(e => e.Change)
            .Where(g => g.Key != new ProductGroupChange())
            .Select(g => g.Key with { Ids = g.Select(e => e.Id).ToArray(), Undo = true });
        foreach (var entry in entries)
        {
            yield return entry;
        }

        if (change.RemoveCategoryId is { } removed && products.Where(p => p.Categories.ContainsKey(removed)).ToArray() is { Length: > 0 } inIt)
        {
            yield return new ProductGroupChange
            {
                Ids = inIt.Select(p => p.Id).ToArray(),
                RestoreCategory = new CategoryPlaces(removed, inIt.Select(p => new CategoryPlace(p.Id, p.Categories[removed])).ToArray()),
                Undo = true,
            };
        }

        if (change.SoldOut is not null || change.SoldOutSizes is not null)
        {
            yield return new ProductGroupChange
            {
                Ids = products.Select(p => p.Id).ToArray(),
                SoldOutSizes = products.SelectMany(p => p.SoldOut).ToArray(),
                Undo = true,
            };
        }
    }

    private static async Task<List<ProductGroupListItem>> ReadListItemsAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid orgId, IReadOnlyList<Guid> ids, CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        var sizes = await ReadSizesAsync(connection, transaction, orgId, ids.ToArray(), withUsage: false, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            select g.id, g.name, g.status, g.option_names, g.publish_shiso, g.publish_branded,
                   g.tax_rate_percent, g.hsn_sac_code, o.currency::text, g.updated_at,
                   (select i.public_url from public.product_group_images i
                    where i.group_id = g.id and i.organization_id = g.organization_id
                    order by i.sort_order limit 1),
                   {CategoriesSql}, g.loose_unit, private.brand_clock(g.organization_id, g.goes_on_sale_at)
            from public.product_groups g
            join public.organizations o on o.id = g.organization_id
            where g.organization_id = @org_id and g.id = any(@ids)
            order by array_position(@ids, g.id)
            """, connection, transaction);
        command.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids.ToArray());
        var items = new List<ProductGroupListItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = reader.GetGuid(0);
            var mine = sizes.GetValueOrDefault(id) ?? [];
            items.Add(new ProductGroupListItem(
                id,
                reader.GetString(1),
                reader.GetString(2),
                Text(reader, 10),
                reader.GetFieldValue<string[]>(3),
                reader.GetBoolean(4),
                reader.GetBoolean(5),
                reader.IsDBNull(6) ? null : reader.GetDecimal(6),
                Text(reader, 7),
                reader.GetString(8).Trim(),
                mine.Count == 0 ? 0 : mine.Min(s => s.PriceToday),
                mine.Count == 0 ? 0 : mine.Max(s => s.PriceToday),
                mine.Count > 0 && mine.All(s => s.SoldOut || s.NoneLeft),
                JsonSerializer.Deserialize<List<ProductGroupCategory>>(reader.GetString(11), Json) ?? [],
                mine,
                reader.GetFieldValue<DateTimeOffset>(9))
            {
                LooseUnit = Text(reader, 12),
                GoesOnSaleAt = reader.IsDBNull(13) ? null : reader.GetDateTime(13),
            });
        }

        return items;
    }

    private const string CategoriesSql = """
        coalesce((
            select jsonb_agg(jsonb_build_object('id', c.id, 'name', c.name) order by c.sort_order)::text
            from public.product_group_categories gc
            join public.storefront_categories c on c.id = gc.category_id and c.organization_id = gc.organization_id
            where gc.group_id = g.id and gc.organization_id = g.organization_id), '[]')
        """;

    /// <summary>
    /// The sizes on offer, in order. A product whose every size was switched off by an older screen
    /// shows them all, so it can be put right.
    /// </summary>
    private static async Task<Dictionary<Guid, List<ProductSizeResponse>>> ReadSizesAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid orgId, Guid[] groupIds, bool withUsage, CancellationToken cancellationToken)
    {
        var usage = withUsage
            ? """
              private.lowest_price_before(p.id, coalesce(private.offer_began_on(p.id, day.today), p.sale_starts_on, day.today), 30),
              (select count(distinct l.sales_order_id)::int
               from public.sales_order_lines l
               join public.sales_orders so on so.id = l.sales_order_id and so.organization_id = l.organization_id
               where l.product_id = p.id and l.organization_id = p.organization_id
                 and so.status in ('draft', 'confirmed', 'in_preparation', 'packed')),
              (select count(distinct l.standing_order_id)::int
               from public.customer_standing_order_lines l
               join public.customer_standing_orders so on so.id = l.standing_order_id and so.organization_id = l.organization_id
               where l.product_id = p.id and l.organization_id = p.organization_id and so.status = 'active'),
              (select coalesce(sum(s.units_on_hand - s.units_reserved), 0)::int
               from public.packaged_stock s
               where s.product_id = p.id and s.organization_id = p.organization_id and s.status in ('available', 'allocated')),
              private.offer_began_on(p.id, day.today),
              (select jsonb_agg(jsonb_build_object('from', s.first_day, 'to', s.last_day, 'price', s.price) order by s.first_day)::text
               from private.price_stretches(p.id, coalesce(private.offer_began_on(p.id, day.today), day.today) - 30, day.today) s)
              """
            : "null::numeric, 0, 0, 0, null::date, null::text";
        await using var command = new NpgsqlCommand($"""
            select p.group_id, p.id, p.name, p.option1, p.option2, p.option3, p.sku, p.barcode, p.unit_price,
                   private.product_price_on(p.unit_price, p.sale_price, p.sale_starts_on, p.sale_ends_on, day.today),
                   p.mrp, p.sale_price, p.sale_starts_on, p.sale_ends_on, p.sold_out, p.back_on,
                   p.net_amount, p.net_unit, p.pack_count, p.parcel_weight_grams,
                   {usage}, n.to_sell
            from public.products p
            join public.organizations o on o.id = p.organization_id
            left join private.stock_numbers(@org_id, array(
                select mine.id from public.products mine
                where mine.organization_id = @org_id and mine.group_id = any(@ids))) n on n.product_id = p.id
            cross join lateral (select (now() at time zone coalesce(nullif(o.timezone, ''), 'UTC'))::date as today) as day
            where p.organization_id = @org_id and p.group_id = any(@ids)
              and (p.is_active or not exists (
                  select 1 from public.products other
                  where other.group_id = p.group_id and other.organization_id = p.organization_id and other.is_active))
            order by p.size_order, p.name, p.id
            """, connection, transaction);
        command.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, groupIds);
        var sizes = new Dictionary<Guid, List<ProductSizeResponse>>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var groupId = reader.GetGuid(0);
            if (!sizes.TryGetValue(groupId, out var list))
            {
                sizes[groupId] = list = [];
            }

            decimal? Number(int column) => reader.IsDBNull(column) ? null : reader.GetDecimal(column);
            DateOnly? Day(int column) => reader.IsDBNull(column) ? null : reader.GetFieldValue<DateOnly>(column);
            list.Add(new ProductSizeResponse(
                reader.GetGuid(1),
                reader.GetString(2),
                new[] { Text(reader, 3), Text(reader, 4), Text(reader, 5) }.OfType<string>().ToArray(),
                reader.GetString(6),
                Text(reader, 7),
                reader.GetDecimal(8),
                reader.GetDecimal(9),
                Number(10),
                Number(11),
                Day(12),
                Day(13),
                reader.GetBoolean(14),
                Day(15),
                Number(16) is { } amount ? ProductAmounts.Tidy(amount) : null,
                Text(reader, 17),
                reader.GetInt16(18),
                ProductAmounts.Label(Number(16), Text(reader, 17), reader.GetInt16(18)),
                reader.IsDBNull(19) ? null : reader.GetInt32(19))
            {
                LowestPrice30Days = Number(20),
                OpenOrders = reader.GetInt32(21),
                RepeatOrders = reader.GetInt32(22),
                UnitsInStock = reader.GetInt32(23),
                OfferBeganOn = Day(24),
                PriceStretches = JsonSerializer.Deserialize<List<PriceStretch>>(Text(reader, 25) ?? "[]", Json) ?? [],
                ToSell = reader.IsDBNull(26) ? null : reader.GetInt32(26),
            });
        }

        return sizes;
    }

    internal static async Task<ProductGroupResponse?> ReadAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid orgId, Guid id, CancellationToken cancellationToken) =>
        (await ReadManyAsync(connection, transaction, orgId, [id], withUsage: true, cancellationToken)).SingleOrDefault();

    /// <summary>These products in the order asked for, without any that were removed.</summary>
    private static async Task<List<ProductGroupResponse>> ReadManyAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid orgId, Guid[] ids, bool withUsage, CancellationToken cancellationToken)
    {
        if (ids.Length == 0)
        {
            return [];
        }

        var sizes = await ReadSizesAsync(connection, transaction, orgId, ids, withUsage, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            select g.name, g.description, g.status, g.option_names, g.publish_shiso, g.publish_branded,
                   g.tax_rate_percent, o.default_tax_rate_percent, g.hsn_sac_code, g.origin_country::text, g.maker_name, g.maker_address,
                   o.currency::text, g.updated_at, {ProductGroupWriter.VersionSql},
                   first_size.product_type::text, first_size.crop_id, coalesce(first_size.price_includes_tax, true), first_size.expected_shelf_life_days,
                   coalesce((
                       select jsonb_agg(jsonb_build_object('cropId', r.crop_id, 'percentage', r.percentage, 'notes', r.notes) order by r.percentage desc)::text
                       from public.product_recipe_items r
                       where r.product_id = first_size.id and r.organization_id = g.organization_id), '[]'),
                   coalesce((
                       select jsonb_agg(jsonb_build_object(
                                  'id', i.id, 'publicUrl', i.public_url, 'storagePath', i.storage_path, 'altText', i.alt_text,
                                  'sortOrder', i.sort_order, 'optionPosition', i.option_position, 'optionValue', i.option_value,
                                  'optionValues', i.option_values)
                                  order by i.sort_order)::text
                       from public.product_group_images i
                       where i.group_id = g.id and i.organization_id = g.organization_id), '[]'),
                   coalesce((
                       select jsonb_agg(jsonb_build_object('label', f.label, 'value', f.value) order by f.position)::text
                       from public.product_group_facts f
                       where f.group_id = g.id and f.organization_id = g.organization_id), '[]'),
                   coalesce((
                       select jsonb_agg(jsonb_build_object('title', s.title, 'format', s.format, 'note', s.note, 'body', s.body) order by s.sort_order)::text
                       from public.product_group_sections s
                       where s.group_id = g.id and s.organization_id = g.organization_id), '[]'),
                   {CategoriesSql},
                   (select jsonb_build_object(
                               'notNeeded', d.not_needed, 'vegMark', d.veg_mark, 'ingredients', d.ingredients,
                               'allergens', d.allergens, 'mayContain', d.may_contain, 'nutritionBasis', d.nutrition_basis,
                               'energyKcal', d.energy_kcal, 'proteinG', d.protein_g, 'carbohydrateG', d.carbohydrate_g,
                               'totalSugarsG', d.total_sugars_g, 'addedSugarsG', d.added_sugars_g, 'totalFatG', d.total_fat_g,
                               'saturatedFatG', d.saturated_fat_g, 'transFatG', d.trans_fat_g, 'cholesterolMg', d.cholesterol_mg,
                               'sodiumMg', d.sodium_mg, 'servingSize', d.serving_size, 'storageNote', d.storage_note)::text
                    from public.product_food_details d
                    where d.group_id = g.id and d.organization_id = g.organization_id),
                   g.id, g.description_body::text, g.loose_unit,
                   {(withUsage ? "private.product_was_used(g.id)" : "false")}, {ExtrasSql}
            from public.product_groups g
            join public.organizations o on o.id = g.organization_id
            left join lateral (
                select p.id, p.product_type, p.crop_id, p.price_includes_tax, p.expected_shelf_life_days
                from public.products p
                where p.group_id = g.id and p.organization_id = g.organization_id
                order by p.is_active desc, p.size_order, p.id
                limit 1) as first_size on true
            where g.id = any(@ids) and g.organization_id = @org_id and g.removed_at is null
            order by array_position(@ids, g.id)
            """, connection, transaction);
        command.Parameters
            .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids)
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        var products = new List<ProductGroupResponse>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            products.Add(ReadProduct(reader, sizes));
        }

        return products;
    }

    private static ProductGroupResponse ReadProduct(NpgsqlDataReader reader, Dictionary<Guid, List<ProductSizeResponse>> sizes)
    {
        var id = reader.GetGuid(25);
        return new ProductGroupResponse(
            id,
            reader.GetString(0),
            Text(reader, 1),
            reader.GetString(2),
            reader.GetFieldValue<string[]>(3),
            reader.GetBoolean(4),
            reader.GetBoolean(5),
            reader.IsDBNull(6) ? null : reader.GetDecimal(6),
            reader.GetDecimal(7),
            Text(reader, 8),
            reader.GetBoolean(17),
            Text(reader, 9),
            Text(reader, 10),
            Text(reader, 11),
            reader.IsDBNull(18) ? null : reader.GetInt16(18),
            Text(reader, 15) ?? "other",
            reader.IsDBNull(16) ? null : reader.GetGuid(16),
            JsonSerializer.Deserialize<List<ProductBlendItem>>(reader.GetString(19), Json) ?? [],
            reader.GetString(12).Trim(),
            JsonSerializer.Deserialize<List<ProductGroupImageResponse>>(reader.GetString(20), Json) ?? [],
            JsonSerializer.Deserialize<List<ProductFactResponse>>(reader.GetString(21), Json) ?? [],
            JsonSerializer.Deserialize<List<ProductDetailSectionResponse>>(reader.GetString(22), Json) ?? [],
            JsonSerializer.Deserialize<List<ProductGroupCategory>>(reader.GetString(23), Json) ?? [],
            reader.IsDBNull(24) ? null : JsonSerializer.Deserialize<ProductFoodDetails>(reader.GetString(24), Json),
            sizes.GetValueOrDefault(id) ?? [],
            reader.GetFieldValue<DateTimeOffset>(13),
            reader.GetString(14))
        {
            LooseUnit = Text(reader, 27),
            WasUsed = reader.GetBoolean(28),
            Extras = JsonSerializer.Deserialize<ProductExtras>(reader.GetString(29), Json)!,
            DescriptionBody = reader.IsDBNull(26) ? null : JsonSerializer.Deserialize<JsonElement>(reader.GetString(26)),
        };
    }

    private static string? Text(NpgsqlDataReader reader, int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
}
