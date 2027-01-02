using MicroFarmManager.Api.Orders;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>Changing the price and MRP of many sizes at once.</summary>
public static partial class ProductGroupEndpoints
{
    /// <summary>In one change. A request can hold several, and they're saved together.</summary>
    private const int MaxPrices = 2_000;

    private sealed record PricesDone(
        IReadOnlyCollection<Guid> Products, IReadOnlyList<ProductGroupSkipped> Skipped, IReadOnlyList<SizePrice> Undo);

    private sealed record PricedSize(
        Guid Id, Guid ProductId, string Name, decimal Price, decimal? Mrp, decimal? SalePrice, bool OfferEnded, bool IncludesTax, bool IsLoose);

    private static (string Field, string Message)? CheckPrices(ProductGroupChange change)
    {
        const string Field = nameof(ProductGroupChange.Prices);
        if (change with { Prices = null, Undo = false } != new ProductGroupChange())
        {
            return (Field, "Send prices on their own, without another change.");
        }

        if (change.Prices is not { Count: > 0 and <= MaxPrices } prices)
        {
            return (Field, $"Send 1 to {MaxPrices} prices.");
        }

        var ids = new HashSet<Guid>();
        for (var i = 0; i < prices.Count; i++)
        {
            var price = prices[i];
            if (!ids.Add(price.Id))
            {
                return ($"{Field}[{i}].{nameof(price.Id)}", "This one was sent twice.");
            }

            if (price.PriceSeen is null)
            {
                return ($"{Field}[{i}].{nameof(price.PriceSeen)}", "Send the price it had when you changed it.");
            }

            if (ProductGroupRules.PriceProblem(price.Price, mustHave: !change.Undo) is { } wrongPrice)
            {
                return ($"{Field}[{i}].{nameof(price.Price)}", wrongPrice);
            }

            if (ProductGroupRules.MrpProblem(price.Mrp) is { } wrongMrp)
            {
                return ($"{Field}[{i}].{nameof(price.Mrp)}", wrongMrp);
            }
        }

        return null;
    }

    private static async Task<PricesDone> ChangePricesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, ProductGroupChange change, CancellationToken cancellationToken)
    {
        var asked = change.Prices!.ToDictionary(p => p.Id);
        var products = new HashSet<Guid>();
        var skipped = new List<ProductGroupSkipped>();
        var saved = new List<(PricedSize Was, decimal Price, decimal? Mrp)>();
        foreach (var size in await LockPricedSizesAsync(connection, transaction, orgId, [.. asked.Keys], cancellationToken))
        {
            var ask = asked[size.Id];
            var price = OrderAmounts.Money(ask.Price!.Value);
            // Only what's packed has an MRP.
            var mrp = size.IsLoose ? null : Rounded(ask.Mrp);
            if (WhyKept(size, ask, price, mrp) is { } reason)
            {
                skipped.Add(new ProductGroupSkipped(size.Id, size.Name, reason));
            }
            else if (price != size.Price || mrp != size.Mrp)
            {
                products.Add(size.ProductId);
                saved.Add((size, price, mrp));
            }
        }

        if (saved.Count > 0)
        {
            await using var update = EndpointHelpers.Sql(connection, transaction, """
                update public.products p
                set unit_price = new.price, mrp = new.mrp,
                    sale_price = case when new.ends_offer then null else p.sale_price end,
                    sale_starts_on = case when new.ends_offer then null else p.sale_starts_on end,
                    sale_ends_on = case when new.ends_offer then null else p.sale_ends_on end
                from unnest(@ids, @prices, @mrps, @ends_offer) as new(id, price, mrp, ends_offer)
                where p.id = new.id and p.organization_id = @org_id
                """);
            update.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, saved.Select(s => s.Was.Id).ToArray())
                .AddTyped("prices", NpgsqlDbType.Array | NpgsqlDbType.Numeric, saved.Select(s => s.Price).ToArray())
                .AddTyped("mrps", NpgsqlDbType.Array | NpgsqlDbType.Numeric, saved.Select(s => s.Mrp).ToArray())
                // An old offer that's over can be above the new price, and nobody sees it any more.
                .AddTyped("ends_offer", NpgsqlDbType.Array | NpgsqlDbType.Boolean, saved.Select(s => s.Was.OfferEnded && s.Was.SalePrice >= s.Price).ToArray());
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        return new PricesDone(
            products, skipped, saved.Select(s => new SizePrice(s.Was.Id, s.Was.Price, s.Was.Mrp, s.Price, s.Mrp)).ToArray());
    }

    private static string? WhyKept(PricedSize size, SizePrice ask, decimal price, decimal? mrp)
    {
        if (ask.PriceSeen != size.Price || (!size.IsLoose && ask.MrpSeen != size.Mrp))
        {
            return "Someone else changed its price. Check it and try again.";
        }

        if (size.IncludesTax && price > mrp)
        {
            return ProductGroupRules.PriceAboveMrp;
        }

        return size is { SalePrice: { } offer, OfferEnded: false } && offer >= price
            ? "Its offer isn't below this price. End the offer first, or set a higher price."
            : null;
    }

    /// <summary>Their products are locked already. Sizes that were removed, or belong to another brand, aren't found.</summary>
    private static async Task<List<PricedSize>> LockPricedSizesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid[] ids, CancellationToken cancellationToken)
    {
        await using var command = EndpointHelpers.Sql(connection, transaction, """
            select p.id, p.group_id, p.name, p.unit_price, p.mrp, p.sale_price,
                   coalesce(p.sale_ends_on < private.brand_today(p.organization_id), false), p.price_includes_tax, p.loose_unit is not null
            from public.products p
            join public.product_groups g on g.id = p.group_id and g.organization_id = p.organization_id and g.removed_at is null
            where p.organization_id = @org_id and p.id = any(@ids) and p.is_active
            order by p.group_id, p.id
            for update of p
            """);
        command.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids);
        var sizes = new List<PricedSize>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            decimal? Number(int column) => reader.IsDBNull(column) ? null : reader.GetDecimal(column);
            sizes.Add(new PricedSize(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetDecimal(3), Number(4), Number(5),
                reader.GetBoolean(6), reader.GetBoolean(7), reader.GetBoolean(8)));
        }

        return sizes;
    }
}
