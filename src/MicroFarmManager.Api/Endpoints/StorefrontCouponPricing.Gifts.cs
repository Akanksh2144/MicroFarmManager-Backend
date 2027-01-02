using MicroFarmManager.Api.Orders;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>Which free gift a basket gets.</summary>
internal static partial class StorefrontCouponPricing
{
    /// <summary>A gift this shopper can have right now.</summary>
    /// <param name="Item">Priced as if they bought it. The coupon takes all of that off.</param>
    internal sealed record GiftChoice(OrderItem Item, string? ImageUrl);

    /// <param name="Given">The one they picked, or the first one the brand has in stock.</param>
    /// <param name="Choices">All they can have, in the brand's order. <paramref name="Given"/> is one of them.</param>
    internal sealed record GiftPick(GiftChoice Given, IReadOnlyList<GiftChoice> Choices)
    {
        /// <summary>
        /// What it counts as beside other discounts. Picking a cheaper gift keeps it at what the first one is worth,
        /// or another discount would take the gift away from them.
        /// </summary>
        public decimal Worth => Math.Max(Given.Item.Amounts.Gross, Choices[0].Item.Amounts.Gross);
    }

    /// <summary>The gift they typed a code for, or that starts by itself, is out because their code is worth more.</summary>
    internal const string BetterCode = "better_code";

    /// <summary>Every gift on the list is sold out.</summary>
    private const string GiftSoldOut = "gift_sold_out";

    /// <summary>
    /// Finds the gift for this basket. One has to be left on top of what they buy of it. A brand can give away
    /// something it doesn't sell in the app, so it doesn't have to be there. Null when none is left.
    /// </summary>
    private static async Task<GiftPick?> PickGiftAsync(
        NpgsqlConnection conn,
        Guid organizationId,
        CouponRequest request,
        FreeGift gift,
        IReadOnlyList<OrderItem> items,
        CancellationToken cancellationToken)
    {
        var ids = gift.ProductIds.ToArray();
        var images = new Dictionary<Guid, string?>();
        await using (var cmd = new NpgsqlCommand($"""
            select p.id, img.public_url
            from public.products p
            join public.organizations o on o.id = p.organization_id and btrim(o.currency) = btrim(p.currency)
            left join ({AppCheckoutEndpoints.LeftOfSomeSql}) stock on stock.product_id = p.id
            left join unnest(@bought_ids, @bought) as basket(product_id, quantity) on basket.product_id = p.id
            left join lateral (
                select public_url
                from public.product_group_images
                where group_id = p.group_id and organization_id = p.organization_id
                order by private.size_photo_rank(option_position, option_values, p.option1, p.option2, p.option3), sort_order
                limit 1
            ) img on true
            where p.organization_id = @org_id and p.id = any(@ids) and p.is_active and not p.sold_out
              and coalesce(stock.left_to_sell > coalesce(basket.quantity, 0), true)
            """, conn))
        {
            var bought = items.Where(i => i.ProductId is not null).ToList();
            cmd.Parameters.AddWithValue("org_id", organizationId);
            cmd.Parameters.AddWithValue("user_id", request.UserId);
            cmd.Parameters.AddWithValue("ids", ids);
            cmd.Parameters.AddTyped("bought_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, bought.Select(i => i.ProductId!.Value).ToArray());
            cmd.Parameters.AddTyped("bought", NpgsqlDbType.Array | NpgsqlDbType.Integer, bought.Select(i => i.Quantity).ToArray());
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                images[reader.GetGuid(0)] = reader.IsDBNull(1) ? null : reader.GetString(1);
            }
        }

        if (images.Count == 0)
        {
            return null;
        }

        var products = await OrderPlacement.ProductsAsync(conn, null, organizationId, images.Keys, request.Today, cancellationToken);
        var choices = new List<GiftChoice>();
        foreach (var id in ids.Where(images.ContainsKey))
        {
            if (products.TryGetValue(id, out var product)
                && OrderLinePricing.Resolve(new CreateOrderLineItem(), product, product.Currency, canOverride: false).Line is { UnitPrice: > 0m } line)
            {
                choices.Add(new GiftChoice(OrderPlacement.Item(id, line, 1, discountPercent: 0m) with { IsGift = true }, images[id]));
            }
        }

        return choices.Count == 0
            ? null
            : new GiftPick(choices.Find(c => c.Item.ProductId == request.GiftProductId) ?? choices[0], choices);
    }

    /// <summary>The gift they saw isn't the one they'd get, so they see the new one before they pay.</summary>
    /// <param name="productId">The one they'd get now. Null when there's none.</param>
    internal static IResult GiftChanged(Guid? productId) => Results.Problem(
        title: "The free gift has changed",
        detail: productId is null
            ? "The free gift isn't available any more. Check your order again."
            : "That gift isn't available any more, so there's another one. Check your order again.",
        statusCode: StatusCodes.Status409Conflict,
        extensions: new Dictionary<string, object?> { ["code"] = "gift_changed", ["giftProductId"] = productId });
}
