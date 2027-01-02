using System.Security.Claims;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <param name="Source">spreadsheet or shopify.</param>
public sealed record StartProductImport(string? Source, string? FileName);

/// <summary>One product of an import: a new one, new details for one we have, or only its store items.</summary>
public sealed record ImportProductRequest
{
    /// <summary>The product to change. Left out for a new one.</summary>
    public Guid? GroupId { get; init; }

    /// <summary>What to save. Left out when an existing product stays as it is and only gets its store items.</summary>
    public ProductGroupWrite? Product { get; init; }

    /// <summary>Which store item each size is, so that store's orders find it.</summary>
    public IReadOnlyList<StoreItemLink>? StoreItems { get; init; }
}

/// <param name="Options">The size it is, as saved here. Empty for a product with only one.</param>
/// <param name="Key">The <c>externalKey</c> the store's product list gave.</param>
public sealed record StoreItemLink(IReadOnlyList<string>? Options, string? Key, string? Title);

public sealed record ImportedProductResponse(Guid Id, string Name, string Status, bool Added, bool NeedsPhoto);

/// <param name="StillHere">How many of the products it added are still in the list.</param>
public sealed record ProductImportResponse(
    Guid Id, string Source, string? FileName, int Added, int Updated, int StillHere, DateTimeOffset CreatedAt, DateTimeOffset? UndoneAt);

/// <param name="Reason">ordered, in_stock, repeat_order, or in_use for anything else.</param>
public sealed record KeptProduct(Guid Id, string Name, string Reason);

public sealed record UndoneImportResponse(int Removed, IReadOnlyList<KeptProduct> Kept);

/// <param name="OrdersBroughtIn">Store orders that were waiting for one of these products.</param>
public sealed record FinishedImportResponse(int OrdersBroughtIn, int OrdersWaiting);

/// <summary>
/// Adding many products from a spreadsheet or Shopify. The panel reads and checks the rows, then
/// saves one product at a time, so it can show progress, stop, and keep what was saved. The
/// import remembers what it added, so that can be undone.
/// </summary>
public static class ProductImportEndpoints
{
    private const int MaxListed = 10;
    private const int MaxFileName = 200;

    public static IEndpointRouteBuilder MapProductImportEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/product-imports").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", ListAsync).WithName("ListProductImports").RequirePermission("crops:manage");
        group.MapGet("/photo", ReadPhotoAsync).WithName("ReadImportPhoto").RequirePermission("crops:manage");
        group.MapPost("/", StartAsync).WithName("StartProductImport").RequirePermission("crops:manage").WithIdempotency();
        group.MapPost("/{id:guid}/products", SaveProductAsync).WithName("SaveImportedProduct").RequirePermission("crops:manage").WithIdempotency();
        group.MapPost("/{id:guid}/finish", FinishAsync).WithName("FinishProductImport").RequirePermission("crops:manage");
        group.MapPost("/{id:guid}/undo", UndoAsync).WithName("UndoProductImport").RequirePermission("crops:manage");
        return app;
    }

    private static async Task<IResult> ListAsync(
        [FromServices] NpgsqlDataSource dataSource, [FromServices] ITenantContext tenant, CancellationToken cancellationToken)
    {
        // One that was started and saved nothing isn't worth showing.
        await using var command = dataSource.CreateCommand($"""
            select i.id, i.source, i.file_name, i.added_count, i.updated_count, i.created_at, i.undone_at,
                   (select count(*)::int from public.product_groups g
                    where g.import_id = i.id and g.organization_id = i.organization_id and g.removed_at is null)
            from public.product_imports i
            where i.organization_id = @org_id and i.added_count + i.updated_count > 0
            order by i.created_at desc
            limit {MaxListed}
            """);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
        var imports = new List<ProductImportResponse>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            imports.Add(new(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetInt32(3),
                reader.GetInt32(4),
                reader.GetInt32(7),
                reader.GetFieldValue<DateTimeOffset>(5),
                reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6)));
        }

        return Results.Ok(imports);
    }

    /// <summary>
    /// The photo behind a link in a sheet, for the panel to shrink and store. A read, because it changes
    /// nothing here. A link with no photo is a 422, so the panel can tell it from our own server failing.
    /// </summary>
    private static async Task<IResult> ReadPhotoAsync(
        [FromQuery] string? url, HttpContext context, [FromServices] IPhotoLinks photos, CancellationToken cancellationToken)
    {
        if (!PhotoLinks.TryParse(url, out var link))
        {
            return EndpointHelpers.Invalid("url", "Use a photo link that starts with https://.");
        }

        if (await photos.ReadAsync(link, cancellationToken) is not { } photo)
        {
            return Results.Problem(
                title: "No photo there",
                detail: "This link doesn't open a photo we can use.",
                statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        context.Response.Headers.CacheControl = "no-store";
        return Results.Bytes(photo.Bytes, photo.ContentType);
    }

    private static async Task<IResult> StartAsync(
        [FromBody] StartProductImport request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        var source = EndpointHelpers.TrimOrNull(request.Source)?.ToLowerInvariant();
        if (source is not ("spreadsheet" or "shopify"))
        {
            return EndpointHelpers.Invalid(nameof(request.Source), "Choose spreadsheet or shopify.");
        }

        var fileName = EndpointHelpers.TrimOrNull(request.FileName);
        var orgId = tenant.FarmId.Value;
        var userId = OrganizationAuthorization.CallerId(user);
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (connection, transaction) =>
        {
            await using var insert = EndpointHelpers.Sql(connection, transaction, """
                insert into public.product_imports (organization_id, source, file_name, created_by)
                values (@org_id, @source, @file_name, @user_id)
                returning id, created_at
                """);
            insert.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("source", NpgsqlDbType.Text, source)
                .AddTyped("file_name", NpgsqlDbType.Varchar, fileName is { Length: > MaxFileName } ? fileName[..MaxFileName] : fileName)
                .AddTyped("user_id", NpgsqlDbType.Uuid, userId);
            await using var reader = await insert.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            var id = reader.GetGuid(0);
            return Results.Created(
                $"/api/v1/product-imports/{id}",
                new ProductImportResponse(id, source, fileName, 0, 0, 0, reader.GetFieldValue<DateTimeOffset>(1), null));
        }, cancellationToken);
    }

    private static async Task<IResult> SaveProductAsync(
        Guid id,
        [FromBody] ImportProductRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        ProductDraft? draft = null;
        if (request.Product is null)
        {
            if (request.GroupId is null || request.StoreItems is not { Count: > 0 })
            {
                return EndpointHelpers.Invalid(nameof(request.Product), "Send the product to save.");
            }
        }
        else
        {
            var errors = ProductGroupRules.Check(request.Product, out draft);
            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }
        }

        if (CheckStoreItems(request.StoreItems) is { } itemError)
        {
            return EndpointHelpers.Invalid(nameof(request.StoreItems), itemError);
        }

        var orgId = tenant.FarmId.Value;
        var callerId = OrganizationAuthorization.CallerId(user);
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, callerId, async (connection, transaction) =>
        {
            if (await UndoneAsync(connection, transaction, orgId, id, forUpdate: false, cancellationToken) is not { } undone)
            {
                return EndpointHelpers.NotFound("Import not found.");
            }

            if (undone)
            {
                return AlreadyUndone();
            }

            var added = request.GroupId is null;
            Guid groupId;
            if (request.Product is null)
            {
                groupId = request.GroupId!.Value;
                if (await ProductGroupWriter.LockAsync(connection, transaction, orgId, groupId, cancellationToken) is null)
                {
                    return EndpointHelpers.NotFound("Product not found.");
                }
            }
            else
            {
                var before = ProductHistory.Nothing;
                if (request.GroupId is { } existing
                    && await ProductGroupWriter.LockAsync(connection, transaction, orgId, existing, cancellationToken) is not null)
                {
                    before = await ProductHistory.ReadAsync(connection, transaction, orgId, [existing], cancellationToken);
                }

                (groupId, var problem) = await ProductGroupWriter.SaveAsync(
                    connection, transaction, orgId, request.GroupId, request.Product, draft!, cancellationToken);
                if (problem is not null)
                {
                    return problem;
                }

                await ProductHistory.AddAsync(
                    connection, transaction, orgId, [groupId], before,
                    await SourceAsync(connection, transaction, orgId, id, cancellationToken), callerId, cancellationToken);
            }

            if (request.StoreItems is { Count: > 0 } items
                && await LinkAsync(connection, transaction, orgId, groupId, items, cancellationToken) is { } linkProblem)
            {
                return linkProblem;
            }

            // Counted last: this waits for an undo that is running, and then finds it undone.
            await using (var count = EndpointHelpers.Sql(connection, transaction, """
                update public.product_imports
                set added_count = added_count + @added, updated_count = updated_count + @updated
                where id = @id and organization_id = @org_id and undone_at is null
                """))
            {
                count.Parameters
                    .AddTyped("id", NpgsqlDbType.Uuid, id)
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("added", NpgsqlDbType.Integer, added ? 1 : 0)
                    .AddTyped("updated", NpgsqlDbType.Integer, !added && request.Product is not null ? 1 : 0);
                if (await count.ExecuteNonQueryAsync(cancellationToken) == 0)
                {
                    return AlreadyUndone();
                }
            }

            await using var finish = EndpointHelpers.Sql(connection, transaction, """
                update public.product_groups g
                set import_id = case when @added then @id else g.import_id end
                where g.id = @group_id and g.organization_id = @org_id
                returning g.name, g.status, not exists (
                    select 1 from public.product_group_images i
                    where i.group_id = g.id and i.organization_id = g.organization_id)
                """);
            finish.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, id)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("group_id", NpgsqlDbType.Uuid, groupId)
                .AddTyped("added", NpgsqlDbType.Boolean, added);
            await using var reader = await finish.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            return Results.Ok(new ImportedProductResponse(groupId, reader.GetString(0), reader.GetString(1), added, reader.GetBoolean(2)));
        }, cancellationToken);
    }

    private static string? CheckStoreItems(IReadOnlyList<StoreItemLink>? items)
    {
        if (items is null)
        {
            return null;
        }

        if (items.Count > ProductGroupRules.MaxSizes)
        {
            return $"Send {ProductGroupRules.MaxSizes} store items at most.";
        }

        return items.Any(item => item is null || EndpointHelpers.TrimOrNull(item.Key) is not { Length: <= 255 })
            ? "Each store item needs its key."
            : null;
    }

    /// <summary>
    /// Remembers which size each Shopify item is. Items without a SKU have nothing else to match on.
    /// An item that pointed somewhere else moves here, because this is what the brand asked for last.
    /// </summary>
    private static async Task<IResult?> LinkAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid groupId,
        IReadOnlyList<StoreItemLink> items,
        CancellationToken cancellationToken)
    {
        Guid storeId;
        await using (var store = EndpointHelpers.Sql(connection, transaction,
            "select id from public.integration_connections where organization_id = @org_id and provider = @provider and disconnected_at is null"))
        {
            store.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("provider", NpgsqlDbType.Text, StorefrontProviders.Shopify);
            if (await store.ExecuteScalarAsync(cancellationToken) is not Guid found)
            {
                return StorefrontImportEndpoints.NotConnected("Shopify");
            }

            storeId = found;
        }

        // The last one wins when two items share a key, as two Shopify variants with the same SKU do.
        var links = items
            .Select(item => (Key: item.Key!.Trim(), Title: Clip(item.Title, 255), Options: OptionKey(item.Options)))
            .GroupBy(item => item.Key, StringComparer.Ordinal)
            .Select(same => same.Last())
            .ToList();
        await using var insert = EndpointHelpers.Sql(connection, transaction, """
            insert into public.integration_product_mappings (connection_id, organization_id, external_key, external_title, product_id)
            select c.id, c.organization_id, link.key, link.title, p.id
            from unnest(@keys, @titles, @options) as link(key, title, options)
            join public.integration_connections c on c.id = @store_id
            join public.products p on p.group_id = @group_id and p.organization_id = @org_id and p.is_active
             and lower(concat_ws(chr(31), p.option1, p.option2, p.option3)) = lower(link.options)
            on conflict (connection_id, external_key) do update set
                external_title = coalesce(excluded.external_title, public.integration_product_mappings.external_title),
                product_id = excluded.product_id
            """);
        insert.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("group_id", NpgsqlDbType.Uuid, groupId)
            .AddTyped("store_id", NpgsqlDbType.Uuid, storeId)
            .AddTyped("keys", NpgsqlDbType.Array | NpgsqlDbType.Text, links.Select(l => l.Key).ToArray())
            .AddTyped("titles", NpgsqlDbType.Array | NpgsqlDbType.Text, links.Select(l => l.Title).ToArray())
            .AddTyped("options", NpgsqlDbType.Array | NpgsqlDbType.Text, links.Select(l => l.Options).ToArray());
        if (await insert.ExecuteNonQueryAsync(cancellationToken) != links.Count)
        {
            return EndpointHelpers.Invalid(nameof(ImportProductRequest.StoreItems), "One of these store items is a size this product doesn't have.");
        }

        await ShopItemLinks.FollowAsync(connection, transaction, storeId, [.. links.Select(l => l.Key)], null, cancellationToken);
        return null;
    }

    private static string OptionKey(IReadOnlyList<string>? options) =>
        string.Join('\u001f', (options ?? []).Select(o => o?.Trim() ?? string.Empty));

    /// <summary>Store orders that were waiting because they had one of these products can come in now.</summary>
    private static async Task<IResult> FinishAsync(
        Guid id,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] StorefrontOrderImporter importer,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        await using (var connection = await dataSource.OpenConnectionAsync(cancellationToken))
        {
            if (await UndoneAsync(connection, null, orgId, id, forUpdate: false, cancellationToken) is not { } undone)
            {
                return EndpointHelpers.NotFound("Import not found.");
            }

            if (undone)
            {
                return AlreadyUndone();
            }
        }

        int broughtIn = 0, waiting = 0;
        foreach (var provider in new[] { StorefrontProviders.Shopify, StorefrontProviders.WooCommerce })
        {
            if (await StorefrontImportEndpoints.LoadTargetAsync(dataSource, orgId, provider, cancellationToken) is { } store)
            {
                var retried = await StorefrontImportEndpoints.RetryImportsAsync(
                    dataSource, importer, store, [ImportStatuses.NeedsMapping], null, cancellationToken);
                broughtIn += retried.Imported;
                waiting += retried.NeedsMapping;
            }
        }

        return Results.Ok(new FinishedImportResponse(broughtIn, waiting));
    }

    /// <summary>
    /// Takes out what an import added. A product that was ordered, is in stock or is in somebody's
    /// repeat order stays, and so does everything the import only changed.
    /// </summary>
    private static async Task<IResult> UndoAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (connection, transaction) =>
        {
            if (await UndoneAsync(connection, transaction, orgId, id, forUpdate: true, cancellationToken) is not { } undone)
            {
                return EndpointHelpers.NotFound("Import not found.");
            }

            if (undone)
            {
                return AlreadyUndone();
            }

            var products = new List<(Guid Id, string Name, string? Reason)>();
            await using (var read = EndpointHelpers.Sql(connection, transaction, """
                select g.id, g.name, case
                    when exists (
                        select 1 from public.sales_order_lines l join public.products p on p.id = l.product_id
                        where p.group_id = g.id and l.organization_id = g.organization_id) then 'ordered'
                    when exists (
                        select 1 from public.packaged_stock s join public.products p on p.id = s.product_id
                        where p.group_id = g.id and s.organization_id = g.organization_id) then 'in_stock'
                    when exists (
                        select 1 from public.customer_standing_order_lines l join public.products p on p.id = l.product_id
                        where p.group_id = g.id and l.organization_id = g.organization_id) then 'repeat_order'
                    end
                from public.product_groups g
                where g.import_id = @id and g.organization_id = @org_id and g.removed_at is null
                order by lower(g.name), g.id
                for update of g
                """))
            {
                read.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                await using var reader = await read.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    products.Add((reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
                }
            }

            var kept = products.Where(p => p.Reason is not null).Select(p => new KeptProduct(p.Id, p.Name, p.Reason!)).ToList();
            var free = products.Where(p => p.Reason is null).ToList();
            var removed = 0;
            if (free.Count > 0)
            {
                if (await TryDeleteAsync(connection, transaction, orgId, [.. free.Select(p => p.Id)], cancellationToken))
                {
                    removed = free.Count;
                }
                else
                {
                    // Something else still points at one of them, so find out which.
                    foreach (var product in free)
                    {
                        if (await TryDeleteAsync(connection, transaction, orgId, [product.Id], cancellationToken))
                        {
                            removed++;
                        }
                        else
                        {
                            kept.Add(new(product.Id, product.Name, "in_use"));
                        }
                    }
                }
            }

            await using var finish = EndpointHelpers.Sql(connection, transaction,
                "update public.product_imports set undone_at = now() where id = @id and organization_id = @org_id");
            finish.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await finish.ExecuteNonQueryAsync(cancellationToken);
            return Results.Ok(new UndoneImportResponse(removed, kept));
        }, cancellationToken);
    }

    /// <summary>Deleting a product takes its sizes, photos and store items with it.</summary>
    private static async Task<bool> TryDeleteAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid[] groupIds, CancellationToken cancellationToken)
    {
        await transaction.SaveAsync("undo_products", cancellationToken);
        try
        {
            await using var delete = EndpointHelpers.Sql(connection, transaction, """
                delete from public.product_recipe_items
                where organization_id = @org_id
                  and product_id in (select p.id from public.products p where p.group_id = any(@ids) and p.organization_id = @org_id);
                delete from public.product_groups where id = any(@ids) and organization_id = @org_id;
                """);
            delete.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, groupIds);
            await delete.ExecuteNonQueryAsync(cancellationToken);
            await transaction.ReleaseAsync("undo_products", cancellationToken);
            return true;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            await transaction.RollbackAsync("undo_products", cancellationToken);
            return false;
        }
    }

    /// <summary>Whether this brand's import was undone. Null when it has no such import.</summary>
    /// <summary>spreadsheet or shopify, as the import and the product's history both say it.</summary>
    private static async Task<string> SourceAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid id, CancellationToken cancellationToken)
    {
        await using var read = EndpointHelpers.Sql(connection, transaction,
            "select source from public.product_imports where id = @id and organization_id = @org_id");
        read.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        return (string)(await read.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task<bool?> UndoneAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid orgId, Guid id, bool forUpdate, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"select undone_at is not null from public.product_imports where id = @id and organization_id = @org_id{(forUpdate ? " for update" : "")}",
            connection,
            transaction);
        command.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        return (bool?)await command.ExecuteScalarAsync(cancellationToken);
    }

    private static IResult AlreadyUndone() => Results.Problem(
        title: "Already undone",
        detail: "This import was undone. Start a new one.",
        statusCode: StatusCodes.Status409Conflict);

    private static string? Clip(string? value, int max)
    {
        var trimmed = EndpointHelpers.TrimOrNull(value);
        return trimmed is not null && trimmed.Length > max ? trimmed[..max] : trimmed;
    }
}
