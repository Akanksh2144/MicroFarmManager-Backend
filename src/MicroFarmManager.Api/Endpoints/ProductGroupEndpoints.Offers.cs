using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>Putting many sizes on offer at once, and ending their offers.</summary>
public static partial class ProductGroupEndpoints
{
    /// <summary>In one change. A request can hold several, and they're saved together.</summary>
    private const int MaxOffers = 2_000;

    /// <summary>What one change to offers did. Count is the sizes asked for that changed. Undo has every size it touched, as it was.</summary>
    private sealed record OffersDone(
        IReadOnlyCollection<Guid> Products, IReadOnlyList<ProductGroupSkipped> Skipped, IReadOnlyList<SizeOffer> Undo, int Count = 0, IResult? Problem = null);

    private sealed record OfferSize(
        Guid Id, Guid ProductId, string ProductName, string Name, decimal Price,
        decimal? SalePrice, DateOnly? Starts, DateOnly? Ends, DateOnly Today)
    {
        public bool IsOnOrAhead => SalePrice is not null && !(Ends < Today);
        public SizeOffer AsItIs => new(Id, SalePrice, Starts, Ends);
        public OfferSize With(SizeOffer offer) =>
            this with { SalePrice = offer.SalePrice, Starts = offer.SaleStartsOn, Ends = offer.SaleEndsOn };
    }

    private static (string Field, string Message)? CheckOffers(ProductGroupChange change)
    {
        const string Field = nameof(ProductGroupChange.Offers);
        if (change with { Offers = null, Undo = false } != new ProductGroupChange())
        {
            return (Field, "Send offers on their own, without another change.");
        }

        if (change.Offers is not { Count: > 0 and <= MaxOffers } offers)
        {
            return (Field, $"Send 1 to {MaxOffers} offers.");
        }

        var ids = new HashSet<Guid>();
        for (var i = 0; i < offers.Count; i++)
        {
            var offer = offers[i];
            if (!ids.Add(offer.Id))
            {
                return ($"{Field}[{i}].{nameof(offer.Id)}", "This one was sent twice.");
            }

            // Whether it's below the price is checked against the saved price, once nobody else can change it.
            foreach (var (field, message) in ProductGroupRules.OfferProblems(decimal.MaxValue, Rounded(offer.SalePrice), offer.SaleStartsOn, offer.SaleEndsOn))
            {
                return ($"{Field}[{i}].{field}", message);
            }

            if (offer.SalePrice is not null && offer.PriceSeen is null && !change.Undo)
            {
                return ($"{Field}[{i}].{nameof(offer.PriceSeen)}", "Send the price the offer was worked out from.");
            }
        }

        return null;
    }

    private static async Task<OffersDone> ChangeOffersAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, ProductGroupChange change, CancellationToken cancellationToken)
    {
        var asked = change.Offers!.ToDictionary(o => o.Id);
        var sizes = await LockOfferSizesAsync(connection, transaction, orgId, asked.Keys.ToArray(), cancellationToken);
        if (sizes.Count == 0)
        {
            return new OffersDone([], [], []);
        }

        var today = sizes[0].Today;
        if (!change.Undo && asked.Values.Any(o => o.SaleEndsOn < today))
        {
            return new OffersDone([], [], [], Problem: EndpointHelpers.Invalid(
                nameof(ProductSizeWrite.SaleEndsOn), "Pick today or a later day for the offer to end."));
        }

        var products = new HashSet<Guid>();
        var skipped = new List<ProductGroupSkipped>();
        var before = new List<OfferSize>();
        var after = new List<OfferSize>();
        foreach (var product in sizes.GroupBy(s => s.ProductId))
        {
            var left = new List<ProductGroupSkipped>();
            var next = new Dictionary<Guid, OfferSize>();
            foreach (var size in product)
            {
                if (!asked.TryGetValue(size.Id, out var offer))
                {
                    continue;
                }

                if (WhyLeftAlone(size, offer) is { } reason)
                {
                    left.Add(new ProductGroupSkipped(size.Id, size.Name, reason));
                    continue;
                }

                // An offer with no start begins today, so its 30-day price has a day to count from.
                next[size.Id] = size.With(offer.SalePrice is null || change.Undo
                    ? offer
                    : offer with { SalePrice = OrderAmounts.Money(offer.SalePrice.Value), SaleStartsOn = offer.SaleStartsOn ?? today });
            }

            if (!change.Undo && next.Values.Any(s => s.SalePrice is not null))
            {
                if (product.Select(s => next.GetValueOrDefault(s.Id, s)).Where(s => s.IsOnOrAhead).Select(s => (s.Starts, s.Ends)).Distinct().Count() > 1)
                {
                    var first = product.First();
                    skipped.Add(new ProductGroupSkipped(
                        first.ProductId, first.ProductName, "Part of it would be on offer on other dates. Give all of it the same dates."));
                    continue;
                }

                // An old offer left on another size would show its own dates on the product's page.
                foreach (var old in product.Where(s => s.SalePrice is not null && !s.IsOnOrAhead && !next.ContainsKey(s.Id)))
                {
                    next[old.Id] = old.With(new SizeOffer(old.Id));
                }
            }

            skipped.AddRange(left);
            foreach (var size in product.Where(s => next.TryGetValue(s.Id, out var now) && now != s))
            {
                products.Add(size.ProductId);
                before.Add(size);
                after.Add(next[size.Id]);
            }
        }

        if (after.Count > 0)
        {
            await SaveOffersAsync(connection, transaction, orgId, after, cancellationToken);
        }

        return new OffersDone(products, skipped, before.Select(s => s.AsItIs).ToArray(), before.Count(s => asked.ContainsKey(s.Id)));
    }

    /// <summary>Kept to paise, as the database keeps it, so what's checked is what's saved.</summary>
    private static decimal? Rounded(decimal? price) => price is { } value ? OrderAmounts.Money(value) : null;

    /// <summary>Ending an offer always works. Starting one needs the price to be what it was worked out from.</summary>
    private static string? WhyLeftAlone(OfferSize size, SizeOffer offer)
    {
        if (offer.SalePrice is not { } salePrice)
        {
            return null;
        }

        if (offer.PriceSeen is { } seen && seen != size.Price)
        {
            return "Its price has changed. Check it and try again.";
        }

        return OrderAmounts.Money(salePrice) >= size.Price ? ProductGroupRules.OfferNotBelowPrice : null;
    }

    /// <summary>
    /// Every size of the products these sizes belong to, locked in the same order as a save: products first, then sizes.
    /// Sizes that were removed, or belong to another brand, aren't found.
    /// </summary>
    private static async Task<List<OfferSize>> LockOfferSizesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid[] ids, CancellationToken cancellationToken)
    {
        var groups = new List<Guid>();
        await using (var lockProducts = EndpointHelpers.Sql(connection, transaction, """
            select g.id
            from public.product_groups g
            where g.organization_id = @org_id and g.removed_at is null
              and g.id in (select p.group_id from public.products p
                           where p.organization_id = @org_id and p.id = any(@ids) and p.is_active)
            order by g.id
            for update of g
            """))
        {
            lockProducts.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids);
            await using var reader = await lockProducts.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                groups.Add(reader.GetGuid(0));
            }
        }

        await using var command = EndpointHelpers.Sql(connection, transaction, """
            select p.id, p.group_id, g.name, p.name, p.unit_price, p.sale_price, p.sale_starts_on, p.sale_ends_on,
                   (now() at time zone coalesce(nullif(o.timezone, ''), 'UTC'))::date
            from public.products p
            join public.product_groups g on g.id = p.group_id and g.organization_id = p.organization_id
            join public.organizations o on o.id = p.organization_id
            where p.organization_id = @org_id and p.group_id = any(@groups) and p.is_active
            order by p.group_id, p.id
            for update of p
            """);
        command.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("groups", NpgsqlDbType.Array | NpgsqlDbType.Uuid, groups.ToArray());
        var sizes = new List<OfferSize>();
        await using var rows = await command.ExecuteReaderAsync(cancellationToken);
        while (await rows.ReadAsync(cancellationToken))
        {
            sizes.Add(new OfferSize(
                rows.GetGuid(0), rows.GetGuid(1), rows.GetString(2), rows.GetString(3), rows.GetDecimal(4),
                rows.IsDBNull(5) ? null : rows.GetDecimal(5), Day(rows, 6), Day(rows, 7), rows.GetFieldValue<DateOnly>(8)));
        }

        return sizes;

        static DateOnly? Day(NpgsqlDataReader reader, int column) => reader.IsDBNull(column) ? null : reader.GetFieldValue<DateOnly>(column);
    }

    private static async Task SaveOffersAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, List<OfferSize> sizes, CancellationToken cancellationToken)
    {
        await using var update = EndpointHelpers.Sql(connection, transaction, """
            update public.products p
            set sale_price = offer.price, sale_starts_on = offer.starts, sale_ends_on = offer.ends
            from unnest(@ids, @prices, @starts, @ends) as offer(id, price, starts, ends)
            where p.id = offer.id and p.organization_id = @org_id
            """);
        update.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, sizes.Select(s => s.Id).ToArray())
            .AddTyped("prices", NpgsqlDbType.Array | NpgsqlDbType.Numeric, sizes.Select(s => s.SalePrice).ToArray())
            .AddTyped("starts", NpgsqlDbType.Array | NpgsqlDbType.Date, sizes.Select(s => s.Starts).ToArray())
            .AddTyped("ends", NpgsqlDbType.Array | NpgsqlDbType.Date, sizes.Select(s => s.Ends).ToArray());
        await update.ExecuteNonQueryAsync(cancellationToken);
    }
}
