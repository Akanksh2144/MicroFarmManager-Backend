using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Integrations;

public sealed record CatalogImportResult(int Created, int Updated, int Skipped, bool Complete)
{
    public static CatalogImportResult operator +(CatalogImportResult left, CatalogImportResult right) =>
        new(left.Created + right.Created, left.Updated + right.Updated, left.Skipped + right.Skipped, left.Complete && right.Complete);
}

/// <summary>
/// Writes store catalog items onto the farm's products. A matching SKU is updated.
/// A new SKU becomes a shop product with no crop. The buyer app and Shiso stay off.
/// </summary>
public static class StorefrontCatalogImporter
{
    public const int MaxPages = 20;

    public static async Task<CatalogImportResult> ImportShopifyAsync(
        IShopifyClient shopify,
        NpgsqlDataSource dataSource,
        Guid organizationId,
        Guid connectionId,
        string shopDomain,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var shop = await shopify.GetShopAsync(shopDomain, accessToken, cancellationToken);
        var (currency, branded) = await FarmFlagsAsync(dataSource, organizationId, cancellationToken);
        var created = 0;
        var updated = 0;
        var skipped = 0;
        string? pageInfo = null;
        var complete = false;
        for (var page = 0; page < MaxPages; page++)
        {
            var result = await shopify.ListProductsAsync(shopDomain, accessToken, pageInfo, cancellationToken);
            foreach (var product in result.Products)
            {
                var read = StoreCatalog.FromShopify(product, shop.Currency);
                var applied = await ApplyAsync(dataSource, organizationId, connectionId, currency, branded, read.Items, read.Skipped, cancellationToken);
                created += applied.Created;
                updated += applied.Updated;
                skipped += applied.Skipped;
            }

            pageInfo = result.NextPageInfo;
            if (pageInfo is null)
            {
                complete = true;
                break;
            }
        }

        return new(created, updated, skipped, complete);
    }

    public static async Task<CatalogImportResult> ImportWooCommerceAsync(
        IWooCommerceClient woo,
        NpgsqlDataSource dataSource,
        Guid organizationId,
        Guid connectionId,
        string storeAddress,
        WooCommerceCredentials credentials,
        CancellationToken cancellationToken)
    {
        var settings = await woo.GetSettingsAsync(storeAddress, credentials, cancellationToken);
        var (currency, branded) = await FarmFlagsAsync(dataSource, organizationId, cancellationToken);
        var created = 0;
        var updated = 0;
        var skipped = 0;
        var complete = false;
        for (var page = 1; page <= MaxPages; page++)
        {
            var result = await woo.ListProductsAsync(storeAddress, credentials, page, cancellationToken);
            foreach (var product in result.Products)
            {
                var variations = new List<JsonElement>();
                if (product.TryGetProperty("type", out var type) && type.GetString() == "variable"
                    && product.TryGetProperty("id", out var id) && id.TryGetInt64(out var productId))
                {
                    for (var variationPage = 1; variationPage <= MaxPages; variationPage++)
                    {
                        var variationResult = await woo.ListVariationsAsync(storeAddress, credentials, productId, variationPage, cancellationToken);
                        variations.AddRange(variationResult.Products);
                        if (!variationResult.HasMore)
                        {
                            break;
                        }
                    }
                }

                var read = StoreCatalog.FromWooCommerce(product, variations, settings.Currency, settings.WeightUnit);
                var applied = await ApplyAsync(dataSource, organizationId, connectionId, currency, branded, read.Items, read.Skipped, cancellationToken);
                created += applied.Created;
                updated += applied.Updated;
                skipped += applied.Skipped;
            }

            if (!result.HasMore)
            {
                complete = true;
                break;
            }
        }

        return new(created, updated, skipped, complete);
    }

    private static async Task<(string Currency, bool Branded)> FarmFlagsAsync(
        NpgsqlDataSource dataSource,
        Guid organizationId,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "select currency, branded_app_status from public.organizations where id = @id";
        cmd.Parameters.AddWithValue("id", organizationId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return ("INR", false);
        }

        return (reader.GetString(0).Trim(), reader.GetString(1) == "active");
    }

    public static async Task<CatalogImportResult> ApplyAsync(
        NpgsqlDataSource dataSource,
        Guid organizationId,
        Guid connectionId,
        string farmCurrency,
        bool publishBranded,
        IReadOnlyList<StoreCatalogItem> items,
        int skippedAlready,
        CancellationToken cancellationToken)
    {
        var created = 0;
        var updated = 0;
        var skipped = skippedAlready;
        var currency = farmCurrency.Trim().ToUpperInvariant();
        foreach (var item in items)
        {
            if (!string.Equals(item.Currency, currency, StringComparison.Ordinal))
            {
                skipped++;
                continue;
            }

            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var tx = await conn.BeginTransactionAsync(cancellationToken);
            var outcome = await ApplyOneAsync(conn, tx, organizationId, connectionId, publishBranded, item, cancellationToken);
            await tx.CommitAsync(cancellationToken);
            switch (outcome)
            {
                case ApplyOutcome.Created:
                    created++;
                    break;
                case ApplyOutcome.Updated:
                    updated++;
                    break;
                default:
                    skipped++;
                    break;
            }
        }

        return new(created, updated, skipped, true);
    }

    private enum ApplyOutcome { Created, Updated, Skipped }

    private static async Task<ApplyOutcome> ApplyOneAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid organizationId,
        Guid connectionId,
        bool publishBranded,
        StoreCatalogItem item,
        CancellationToken cancellationToken)
    {
        Guid? existingId = null;
        await using (var find = EndpointHelpers.Sql(conn, tx, """
            select id from public.products
            where organization_id = @org_id and sku = @sku
            """))
        {
            find.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, organizationId).AddTyped("sku", NpgsqlDbType.Varchar, item.Sku);
            if (await find.ExecuteScalarAsync(cancellationToken) is Guid id)
            {
                existingId = id;
            }
        }

        Guid productId;
        var outcome = ApplyOutcome.Updated;
        if (existingId is { } found)
        {
            productId = found;
            await using var update = EndpointHelpers.Sql(conn, tx, """
                update public.products p set
                    name = case when exists (
                        select 1 from public.products o
                        where o.organization_id = p.organization_id and o.id <> p.id
                          and lower(o.name) = lower(@name)
                          and coalesce(o.target_net_weight_grams, 0) = coalesce(p.target_net_weight_grams, 0)
                    ) then p.name else @name end,
                    unit_price = @price,
                    description = coalesce(@description, p.description)
                where p.id = @id and p.organization_id = @org_id
                """);
            update.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, productId)
                .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
                .AddTyped("name", NpgsqlDbType.Varchar, item.Name)
                .AddTyped("price", NpgsqlDbType.Numeric, item.Price)
                .AddTyped("description", NpgsqlDbType.Text, item.Description);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        else
        {
            await using (var clash = EndpointHelpers.Sql(conn, tx, """
                select 1 from public.products
                where organization_id = @org_id and lower(name) = lower(@name)
                  and coalesce(target_net_weight_grams, 0) = coalesce(@weight, 0)
                """))
            {
                clash.Parameters
                    .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
                    .AddTyped("name", NpgsqlDbType.Varchar, item.Name)
                    .AddTyped("weight", NpgsqlDbType.Numeric, item.Grams);
                if (await clash.ExecuteScalarAsync(cancellationToken) is not null)
                {
                    return ApplyOutcome.Skipped;
                }
            }

            await using var insert = EndpointHelpers.Sql(conn, tx, """
                insert into public.products
                    (organization_id, name, sku, product_type, crop_id, target_net_weight_grams,
                     unit_price, currency, description, publish_tatsoi, publish_shiso, publish_branded)
                values (@org_id, @name, @sku, 'other', null, @weight,
                        @price, @currency, @description, false, false, @publish_branded)
                returning id
                """);
            insert.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
                .AddTyped("name", NpgsqlDbType.Varchar, item.Name)
                .AddTyped("sku", NpgsqlDbType.Varchar, item.Sku)
                .AddTyped("weight", NpgsqlDbType.Numeric, item.Grams)
                .AddTyped("price", NpgsqlDbType.Numeric, item.Price)
                .AddTyped("currency", NpgsqlDbType.Char, item.Currency)
                .AddTyped("description", NpgsqlDbType.Text, item.Description)
                .AddTyped("publish_branded", NpgsqlDbType.Boolean, publishBranded);
            productId = (Guid)(await insert.ExecuteScalarAsync(cancellationToken))!;
            outcome = ApplyOutcome.Created;
        }

        if (item.ImageUrls.Count > 0)
        {
            await ReplaceImagesAsync(conn, tx, organizationId, productId, item.ImageUrls, cancellationToken);
        }

        await using var map = EndpointHelpers.Sql(conn, tx, """
            insert into public.integration_product_mappings
                (connection_id, organization_id, external_key, external_title, product_id)
            values (@connection_id, @org_id, @key, @title, @product_id)
            on conflict (connection_id, external_key) do update set
                external_title = excluded.external_title,
                product_id = excluded.product_id
            """);
        map.Parameters
            .AddTyped("connection_id", NpgsqlDbType.Uuid, connectionId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
            .AddTyped("key", NpgsqlDbType.Varchar, item.ExternalKey)
            .AddTyped("title", NpgsqlDbType.Varchar, item.Name.Length > 255 ? item.Name[..255] : item.Name)
            .AddTyped("product_id", NpgsqlDbType.Uuid, productId);
        await map.ExecuteNonQueryAsync(cancellationToken);
        return outcome;
    }

    private static async Task ReplaceImagesAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid organizationId,
        Guid productId,
        IReadOnlyList<string> urls,
        CancellationToken cancellationToken)
    {
        await using (var delete = EndpointHelpers.Sql(conn, tx,
            "delete from public.product_images where product_id = @product_id and organization_id = @org_id"))
        {
            delete.Parameters.AddTyped("product_id", NpgsqlDbType.Uuid, productId).AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        short order = 1;
        foreach (var url in urls.Take(6))
        {
            await using var insert = EndpointHelpers.Sql(conn, tx, """
                insert into public.product_images (organization_id, product_id, storage_path, public_url, sort_order)
                values (@org_id, @product_id, @path, @url, @sort)
                """);
            insert.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
                .AddTyped("product_id", NpgsqlDbType.Uuid, productId)
                .AddTyped("path", NpgsqlDbType.Text, $"external/{order}")
                .AddTyped("url", NpgsqlDbType.Text, url)
                .AddTyped("sort", NpgsqlDbType.Smallint, order);
            await insert.ExecuteNonQueryAsync(cancellationToken);
            order++;
        }
    }
}
