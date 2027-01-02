using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Integrations;

/// <summary>
/// Which size here each item of a connected store is. One size is never two items of the same store, so every
/// change takes the store's lock first.
/// </summary>
internal static class ShopItemLinks
{
    /// <summary>A pack that's on sale here, as <c>h</c>. Needs @org_id.</summary>
    public const string HereSql = """
        here as materialized (
            select p.id, p.group_id, g.name as product, nullif(concat_ws(', ', p.option1, p.option2, p.option3), '') as label,
                   p.sku, p.barcode, trim_scale(p.net_amount)::text || ' ' || p.net_unit as contents
            from public.products p
            join public.product_groups g on g.id = p.group_id and g.organization_id = p.organization_id
            where p.organization_id = @org_id and p.is_active and g.removed_at is null and p.loose_unit is null
        )
        """;

    public static async Task LockAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid connectionId, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, "select pg_advisory_xact_lock(hashtextextended(@key, 0))");
        cmd.Parameters.AddTyped("key", NpgsqlDbType.Text, $"shop-items:{connectionId}");
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Saves one page of what the store sells. False when a newer reading has taken over, and then nothing is saved.
    /// </summary>
    public static async Task<bool> SavePageAsync(
        NpgsqlDataSource dataSource,
        Guid connectionId,
        Guid run,
        IReadOnlyList<ShopifyShopItem> items,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        await LockAsync(conn, tx, connectionId, cancellationToken);
        await using (var mine = EndpointHelpers.Sql(conn, tx,
            "select 1 from public.integration_connections where id = @id and items_reading = @run and disconnected_at is null"))
        {
            mine.Parameters.AddTyped("id", NpgsqlDbType.Uuid, connectionId).AddTyped("run", NpgsqlDbType.Uuid, run);
            if (await mine.ExecuteScalarAsync(cancellationToken) is null)
            {
                return false;
            }
        }

        // One that comes back may find its size linked to something else by now. The newer link stays.
        await using (var free = EndpointHelpers.Sql(conn, tx, """
            update public.integration_shop_items i
            set product_id = null, linked_by = null, linked_by_user_id = null, linked_at = null
            where i.connection_id = @id and i.variant_id = any(@variants) and i.gone_at is not null and i.product_id is not null
              and exists (
                  select 1 from public.integration_shop_items o
                  where o.connection_id = i.connection_id and o.product_id = i.product_id and o.variant_id <> i.variant_id
                    and (o.gone_at is null or (o.variant_id = any(@variants)
                         and (coalesce(o.linked_at, o.created_at), o.variant_id) > (coalesce(i.linked_at, i.created_at), i.variant_id))))
            """))
        {
            free.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, connectionId)
                .AddTyped("variants", NpgsqlDbType.Array | NpgsqlDbType.Text, items.Select(i => i.VariantId).ToArray());
            await free.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var save = EndpointHelpers.Sql(conn, tx, """
            insert into public.integration_shop_items as i
                (connection_id, organization_id, variant_id, shop_product_id, stock_item_id, external_key, title, size, sku, barcode,
                 photo_url, is_draft, counts_stock, sells_at_zero)
            select c.id, c.organization_id, p.*
            from unnest(@variants, @products, @stock, @keys, @titles, @sizes, @skus, @barcodes, @photos, @drafts, @counts, @zero) as p
            join public.integration_connections c on c.id = @id
            on conflict (connection_id, variant_id) do update set
                shop_product_id = excluded.shop_product_id,
                stock_item_id = excluded.stock_item_id,
                external_key = excluded.external_key,
                title = excluded.title,
                size = excluded.size,
                sku = excluded.sku,
                barcode = excluded.barcode,
                photo_url = excluded.photo_url,
                is_draft = excluded.is_draft,
                counts_stock = excluded.counts_stock,
                sells_at_zero = excluded.sells_at_zero,
                read_at = now(),
                gone_at = null
            """))
        {
            var unique = items.DistinctBy(i => i.VariantId).ToList();
            void Texts(string name, Func<ShopifyShopItem, string?> value) =>
                save.Parameters.AddTyped(name, NpgsqlDbType.Array | NpgsqlDbType.Text, unique.Select(value).ToArray());
            void Flags(string name, Func<ShopifyShopItem, bool> value) =>
                save.Parameters.AddTyped(name, NpgsqlDbType.Array | NpgsqlDbType.Boolean, unique.Select(value).ToArray());
            save.Parameters.AddTyped("id", NpgsqlDbType.Uuid, connectionId);
            Texts("variants", i => i.VariantId);
            Texts("products", i => i.ProductId);
            Texts("stock", i => i.StockItemId);
            Texts("keys", i => i.ExternalKey);
            Texts("titles", i => i.Title);
            Texts("sizes", i => i.Size);
            Texts("skus", i => i.Sku);
            Texts("barcodes", i => i.Barcode);
            Texts("photos", i => i.PhotoUrl);
            Flags("drafts", i => i.IsDraft);
            Flags("counts", i => i.CountsStock);
            Flags("zero", i => i.SellsAtZero);
            await save.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// The store was read to the end. What wasn't there has left it, and what can't be anything else is linked.
    /// Null when a newer reading has taken over.
    /// </summary>
    public static async Task<IReadOnlyList<SureMatch>?> FinishAsync(
        NpgsqlDataSource dataSource, Guid connectionId, Guid organizationId, Guid run, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        await LockAsync(conn, tx, connectionId, cancellationToken);
        await using (var gone = EndpointHelpers.Sql(conn, tx, """
            update public.integration_shop_items i set gone_at = now()
            from public.integration_connections c
            where c.id = @id and c.items_reading = @run and i.connection_id = c.id and i.gone_at is null and i.read_at < c.items_reading_since
            """))
        {
            gone.Parameters.AddTyped("id", NpgsqlDbType.Uuid, connectionId).AddTyped("run", NpgsqlDbType.Uuid, run);
            await gone.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var done = EndpointHelpers.Sql(conn, tx, """
            update public.integration_connections set items_read_at = now(), items_reading = null, items_reading_since = null
            where id = @id and items_reading = @run
            """))
        {
            done.Parameters.AddTyped("id", NpgsqlDbType.Uuid, connectionId).AddTyped("run", NpgsqlDbType.Uuid, run);
            if (await done.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                return null;
            }
        }

        var sure = await FindSureAsync(conn, tx, connectionId, organizationId, cancellationToken);
        if (sure.Count > 0)
        {
            await using var link = EndpointHelpers.Sql(conn, tx, """
                update public.integration_shop_items i
                set product_id = s.product_id, linked_by = s.linked_by, linked_by_user_id = null, linked_at = now()
                from unnest(@variants, @sizes, @by) as s(variant_id, product_id, linked_by)
                where i.connection_id = @id and i.variant_id = s.variant_id
                """);
            link.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, connectionId)
                .AddTyped("variants", NpgsqlDbType.Array | NpgsqlDbType.Text, sure.Select(s => s.VariantId).ToArray())
                .AddTyped("sizes", NpgsqlDbType.Array | NpgsqlDbType.Uuid, sure.Select(s => s.SizeId).ToArray())
                .AddTyped("by", NpgsqlDbType.Array | NpgsqlDbType.Text, sure.Select(s => s.By).ToArray());
            await link.ExecuteNonQueryAsync(cancellationToken);
            await RememberAsync(conn, tx, connectionId, [.. sure.Select(s => s.VariantId)], cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        return sure;
    }

    private static async Task<IReadOnlyList<SureMatch>> FindSureAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid connectionId, Guid organizationId, CancellationToken cancellationToken)
    {
        var sizes = await SizesAsync(conn, tx, organizationId, cancellationToken);
        var onSale = sizes.Select(s => s.Id).ToHashSet();
        var items = new List<ShopItemToMatch>();
        var open = new HashSet<string>(StringComparer.Ordinal);
        var taken = new HashSet<Guid>();
        await using (var cmd = EndpointHelpers.Sql(conn, tx, """
            select variant_id, external_key, title, size, sku, barcode, product_id, decided, skipped_at is not null
            from public.integration_shop_items
            where connection_id = @id and gone_at is null
            order by variant_id
            """))
        {
            cmd.Parameters.AddTyped("id", NpgsqlDbType.Uuid, connectionId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var item = new ShopItemToMatch(
                    reader.GetString(0), reader.GetString(1), reader.GetString(2), Text(reader, 3), Text(reader, 4), Text(reader, 5));
                items.Add(item);

                // A link to a product that was taken off the list here is as good as none, but it still holds its place.
                if (!reader.IsDBNull(6))
                {
                    taken.Add(reader.GetGuid(6));
                }

                if ((reader.IsDBNull(6) || !onSale.Contains(reader.GetGuid(6))) && !reader.GetBoolean(7) && !reader.GetBoolean(8))
                {
                    open.Add(item.VariantId);
                }
            }
        }

        var before = new Dictionary<string, Guid>(StringComparer.Ordinal);
        await using (var cmd = EndpointHelpers.Sql(conn, tx,
            "select external_key, product_id from public.integration_product_mappings where connection_id = @id"))
        {
            cmd.Parameters.AddTyped("id", NpgsqlDbType.Uuid, connectionId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                before[reader.GetString(0)] = reader.GetGuid(1);
            }
        }

        return ShopItemMatcher.Sure(items, open, sizes, taken, before);
    }

    /// <summary>Every size on sale here, for finding which one a store item is.</summary>
    public static async Task<IReadOnlyList<SizeToMatch>> SizesAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand($"with {HereSql} select h.id, h.product, h.label, h.sku, h.barcode, h.contents from here h", conn, tx);
        cmd.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
        var sizes = new List<SizeToMatch>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            sizes.Add(new(reader.GetGuid(0), reader.GetString(1), Text(reader, 2), reader.GetString(3), Text(reader, 4), Text(reader, 5)));
        }

        return sizes;
    }

    /// <summary>
    /// Keeps the key an order line is matched on pointing at the same size, for everything that looks there. A key
    /// that two items share says nothing about either, so it's left alone.
    /// </summary>
    public static async Task RememberAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid connectionId, string[] variantIds, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            insert into public.integration_product_mappings (connection_id, organization_id, external_key, external_title, product_id)
            select i.connection_id, i.organization_id, i.external_key, left(concat_ws(', ', i.title, i.size), 255), i.product_id
            from public.integration_shop_items i
            where i.connection_id = @id and i.variant_id = any(@variants) and i.product_id is not null
              and not exists (select 1 from public.integration_shop_items o
                              where o.connection_id = i.connection_id and o.external_key = i.external_key
                                and o.variant_id <> i.variant_id and o.gone_at is null)
            on conflict (connection_id, external_key) do update set
                external_title = excluded.external_title, product_id = excluded.product_id
            """);
        cmd.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, connectionId)
            .AddTyped("variants", NpgsqlDbType.Array | NpgsqlDbType.Text, variantIds);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// A person said what an order line is, or brought the product in. The store item with that key follows, unless
    /// its size already is another item. Then it stays unlinked, and only its orders find the size.
    /// </summary>
    public static async Task FollowAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid connectionId, string[] keys, Guid? userId, CancellationToken cancellationToken)
    {
        await LockAsync(conn, tx, connectionId, cancellationToken);
        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            with named as (
                select i.variant_id, i.external_key, count(*) over (partition by i.external_key) as same_key
                from public.integration_shop_items i
                where i.connection_id = @id and i.gone_at is null and i.external_key = any(@keys)
            ), told as (
                select distinct on (m.product_id) n.variant_id, m.product_id
                from named n
                join public.integration_product_mappings m on m.connection_id = @id and m.external_key = n.external_key
                where n.same_key = 1
                  and not exists (select 1 from public.integration_shop_items o
                                  where o.connection_id = @id and o.product_id = m.product_id and o.gone_at is null
                                    and o.variant_id <> n.variant_id)
                order by m.product_id, n.variant_id
            ), linked as (
                update public.integration_shop_items i
                set product_id = t.product_id, linked_by = 'person', linked_by_user_id = @user_id, linked_at = now(),
                    decided = true, skipped_at = null
                from told t
                where i.connection_id = @id and i.variant_id = t.variant_id
                returning i.variant_id
            )
            update public.integration_shop_items i
            set product_id = null, linked_by = null, linked_by_user_id = null, linked_at = null, decided = false, skipped_at = null
            from named n
            where i.connection_id = @id and i.variant_id = n.variant_id and i.variant_id not in (select variant_id from linked)
              and not exists (select 1 from public.products p
                              where p.id = i.product_id and p.organization_id = i.organization_id and p.is_active)
            """);
        cmd.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, connectionId)
            .AddTyped("keys", NpgsqlDbType.Array | NpgsqlDbType.Text, keys)
            .AddTyped("user_id", NpgsqlDbType.Uuid, userId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Orders that have one of these items, to try again: by the item's own number, and by what they're waiting for.</summary>
    public static string[] OrdersWith(IEnumerable<string> variantIds) =>
        [.. variantIds
            .Where(id => long.TryParse(id, out _))
            .Select(id => JsonSerializer.Serialize(new[] { new Dictionary<string, long> { ["variant_id"] = long.Parse(id, System.Globalization.CultureInfo.InvariantCulture) } }))];

    private static string? Text(NpgsqlDataReader reader, int at) => reader.IsDBNull(at) ? null : reader.GetString(at);
}
