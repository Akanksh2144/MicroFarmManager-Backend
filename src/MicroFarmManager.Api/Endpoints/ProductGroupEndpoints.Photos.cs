using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>Adding photos to many products at once, after the ones they have.</summary>
public static partial class ProductGroupEndpoints
{
    /// <summary>In one change. The panel sends the photos of a few products at a time, so stopping keeps what's saved.</summary>
    private const int MaxPhotos = 200;

    private sealed record PhotosDone(
        IReadOnlyCollection<Guid> Products, IReadOnlyList<ProductGroupSkipped> Skipped, IReadOnlyList<Guid> Undo, int Added = 0);

    private static (string Field, string Message)? CheckPhotos(ProductGroupChange change)
    {
        if (change.RemovePhotos is { } removed)
        {
            return change with { RemovePhotos = null, Undo = false } != new ProductGroupChange() || removed.Count is 0 or > MaxPhotos
                ? (nameof(change.RemovePhotos), $"Send 1 to {MaxPhotos} photos, without another change.")
                : null;
        }

        const string Field = nameof(ProductGroupChange.AddPhotos);
        if (change with { AddPhotos = null, Undo = false } != new ProductGroupChange() || change.AddPhotos is not { Count: > 0 and <= MaxPhotos } photos)
        {
            return (Field, $"Send 1 to {MaxPhotos} photos, without another change.");
        }

        for (var i = 0; i < photos.Count; i++)
        {
            if (ProductEndpoints.ValidateImages([new ProductImageInput(photos[i].PublicUrl, photos[i].StoragePath, null)]) is { } problem)
            {
                return ($"{Field}[{i}]", problem);
            }

            if (photos[i] is { OptionPosition: null } != photos[i] is { OptionValue: null } || photos[i].OptionPosition is < 1 or > 3)
            {
                return ($"{Field}[{i}].{nameof(ProductPhoto.OptionPosition)}", "Say which option the photo's value is of.");
            }
        }

        return null;
    }

    private static async Task<PhotosDone> AddPhotosAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, IReadOnlyList<ProductPhoto> photos, CancellationToken cancellationToken)
    {
        // Sending the same ones again after a lost answer adds nothing, and Undo still names them.
        await using var add = EndpointHelpers.Sql(connection, transaction, """
            with asked as (
                select a.*, row_number() over (partition by a.group_id order by a.nr) as place
                from (
                    select distinct on (x.group_id, x.path) x.*
                    from unnest(@groups, @urls, @paths, @positions, @texts) with ordinality as x(group_id, url, path, option_position, option_value, nr)
                    order by x.group_id, x.path, x.nr) a
                join public.product_groups g on g.id = a.group_id and g.organization_id = @org_id and g.removed_at is null
                where not exists (
                    select 1 from public.product_group_images i
                    where i.group_id = a.group_id and i.organization_id = @org_id and i.storage_path = a.path)
            ),
            had as (
                select g.id, g.name, count(i.id) as photos, coalesce(max(i.sort_order), 0) as last
                from public.product_groups g
                left join public.product_group_images i on i.group_id = g.id and i.organization_id = g.organization_id
                where g.organization_id = @org_id and g.id = any(@groups) and g.removed_at is null
                group by g.id
            ),
            added as (
                insert into public.product_group_images (organization_id, group_id, storage_path, public_url, sort_order, option_position, option_values)
                select @org_id, a.group_id, a.path, a.url, h.last + a.place,
                    -- A variant that went meanwhile makes it a photo of the whole product.
                    case when v.value is not null then a.option_position end,
                    case when v.value is not null then array[v.value] else '{}' end
                from asked a
                join had h on h.id = a.group_id
                left join lateral (
                    select case a.option_position when 1 then p.option1 when 2 then p.option2 else p.option3 end as value
                    from public.products p
                    where p.group_id = a.group_id and p.organization_id = @org_id and p.is_active
                      and lower(case a.option_position when 1 then p.option1 when 2 then p.option2 else p.option3 end) = lower(btrim(a.option_value))
                    limit 1) v on true
                where h.last + a.place <= @most
                returning id, group_id, storage_path
            )
            select h.id, h.name,
                (select count(*) from added n where n.group_id = h.id)::integer,
                (select count(*) from asked a where a.group_id = h.id and h.last + a.place > @most)::integer,
                coalesce((
                    select array_agg(x.id) from (
                        select n.id from added n where n.group_id = h.id
                        union all
                        select i.id from public.product_group_images i
                        where i.group_id = h.id and i.organization_id = @org_id and i.storage_path = any(@paths)) x), '{}')
            from had h
            order by h.id
            """);
        add.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("most", NpgsqlDbType.Integer, ProductGroupRules.MaxImages)
            .AddTyped("groups", NpgsqlDbType.Array | NpgsqlDbType.Uuid, photos.Select(p => p.ProductId).ToArray())
            .AddTyped("urls", NpgsqlDbType.Array | NpgsqlDbType.Text, photos.Select(p => p.PublicUrl.Trim()).ToArray())
            .AddTyped("paths", NpgsqlDbType.Array | NpgsqlDbType.Text, photos.Select(p => p.StoragePath.Trim()).ToArray())
            .AddTyped("positions", NpgsqlDbType.Array | NpgsqlDbType.Smallint, photos.Select(p => p.OptionPosition).ToArray())
            .AddTyped("texts", NpgsqlDbType.Array | NpgsqlDbType.Text, photos.Select(p => p.OptionValue).ToArray());
        var products = new HashSet<Guid>();
        var found = new HashSet<Guid>();
        var skipped = new List<ProductGroupSkipped>();
        var undo = new List<Guid>();
        var total = 0;
        await using (var reader = await add.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var id = reader.GetGuid(0);
                found.Add(id);
                undo.AddRange(reader.GetFieldValue<Guid[]>(4));
                total += reader.GetInt32(2);
                if (reader.GetInt32(2) > 0)
                {
                    products.Add(id);
                }

                if (reader.GetInt32(3) is > 0 and var over)
                {
                    skipped.Add(new ProductGroupSkipped(
                        id, reader.GetString(1), $"A product can have {ProductGroupRules.MaxImages} photos, so {over} {(over == 1 ? "wasn't" : "weren't")} added."));
                }
            }
        }

        skipped.AddRange(photos.Select(p => p.ProductId).Distinct().Where(id => !found.Contains(id))
            .Select(id => new ProductGroupSkipped(id, "A product", "It was deleted.")));
        await TouchAsync(connection, transaction, orgId, products, cancellationToken);
        return new PhotosDone(products, skipped, undo, total);
    }

    /// <summary>Takes photos off again. One that someone removed since isn't there, and that's fine.</summary>
    private static async Task<PhotosDone> RemovePhotosAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, IReadOnlyList<Guid> ids, CancellationToken cancellationToken)
    {
        await using var remove = EndpointHelpers.Sql(connection, transaction, """
            with these as (
                select g.id, g.name,
                    (g.status = 'on_sale' or g.goes_on_sale_at is not null) and g.publish_shiso and not exists (
                        select 1 from public.product_group_images other
                        where other.group_id = g.id and other.organization_id = @org_id and other.id <> all(@ids)) as must_stay
                from public.product_groups g
                where g.organization_id = @org_id and g.removed_at is null
                  and g.id in (select i.group_id from public.product_group_images i where i.organization_id = @org_id and i.id = any(@ids))
            ),
            gone as (
                delete from public.product_group_images i
                using these t
                where i.organization_id = @org_id and i.group_id = t.id and i.id = any(@ids) and not t.must_stay
                returning i.id
            )
            select t.id, t.name, t.must_stay, (select count(*) from gone) from these t order by t.id
            """);
        remove.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids.ToArray());
        var products = new HashSet<Guid>();
        var skipped = new List<ProductGroupSkipped>();
        await using (var reader = await remove.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                if (reader.GetBoolean(2))
                {
                    skipped.Add(new ProductGroupSkipped(reader.GetGuid(0), reader.GetString(1), "It's on Shiso, which needs a photo."));
                }
                else
                {
                    products.Add(reader.GetGuid(0));
                }
            }
        }

        // No gaps, so the next one added fits.
        await using var order = EndpointHelpers.Sql(connection, transaction, """
            update public.product_group_images i
            set sort_order = n.place
            from (
                select id, row_number() over (partition by group_id order by sort_order) as place
                from public.product_group_images where organization_id = @org_id and group_id = any(@groups)) n
            where i.id = n.id and i.sort_order <> n.place
            """);
        order.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("groups", NpgsqlDbType.Array | NpgsqlDbType.Uuid, products.ToArray());
        await order.ExecuteNonQueryAsync(cancellationToken);
        await TouchAsync(connection, transaction, orgId, products, cancellationToken);
        return new PhotosDone(products, skipped, []);
    }

    /// <summary>Photos are in a table of their own, so someone with the product open is told it changed.</summary>
    private static async Task TouchAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, IReadOnlyCollection<Guid> products, CancellationToken cancellationToken)
    {
        await using var touch = EndpointHelpers.Sql(connection, transaction,
            "update public.product_groups set updated_at = now() where organization_id = @org_id and id = any(@ids)");
        touch.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, products.ToArray());
        await touch.ExecuteNonQueryAsync(cancellationToken);
    }
}
