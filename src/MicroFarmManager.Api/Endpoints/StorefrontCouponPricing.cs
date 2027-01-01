using MicroFarmManager.Api.Orders;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Finds the one discount a basket gets: a farm's <c>storefront_coupons</c> code, or the best of its offers that
/// start by themselves. It comes off the product lines it works on; the delivery fee is never discounted.
/// </summary>
internal static class StorefrontCouponPricing
{
    /// <param name="Code">Null on an offer that starts by itself.</param>
    internal sealed record CouponRow(
        Guid Id,
        string? Code,
        DateOnly? EndsOn,
        string Eligibility,
        decimal? MinAmount,
        string PaymentMethod,
        int? MaxUses,
        int? MaxUsesPerUser,
        string? Description,
        CouponRule Rule);

    /// <param name="Code">What they typed, or null for an offer that started by itself.</param>
    /// <param name="Offer">What such an offer says. Exactly one of the two is filled.</param>
    internal sealed record AppliedCoupon(Guid CouponId, string? Code, string? Offer, decimal DiscountAmount, CouponRule Rule);

    /// <summary>An offer this basket could still reach.</summary>
    internal sealed record NextOffer(Guid Id, string Title, int BuyMore, int GetMore);

    /// <param name="CodeNotUsed">Why a good code was left out: <see cref="BetterOffer"/>, or null.</param>
    internal sealed record Found(IResult? Error, AppliedCoupon? Applied, string? CodeNotUsed = null, NextOffer? Next = null);

    internal const string BetterOffer = "better_offer";

    /// <summary>What <see cref="ReadRule"/> reads: what coupon <paramref name="coupon"/> takes off, and every size it's about.</summary>
    internal static string RuleSql(string coupon) => $"""
        {coupon}.percent, {coupon}.amount, {coupon}.max_discount, {coupon}.applies_to, {SizesSql(coupon, "storefront_coupon_products")},
        {coupon}.buy_quantity, {coupon}.get_quantity, {coupon}.max_sets,
        case when {coupon}.get_from = 'other' then {SizesSql(coupon, "storefront_coupon_get_products")} end
        """;

    private static string SizesSql(string coupon, string table) => $"""
        array(select size.id
              from public.{table} chosen
              join public.products size on size.group_id = chosen.group_id and size.organization_id = chosen.organization_id
              where chosen.coupon_id = {coupon}.id and chosen.organization_id = {coupon}.organization_id)
        """;

    internal static CouponRule ReadRule(NpgsqlDataReader reader, int at)
    {
        int? percent = reader.IsDBNull(at) ? null : reader.GetInt16(at);
        var reach = new CouponReach(reader.GetString(at + 3), reader.GetFieldValue<Guid[]>(at + 4));
        return reader.IsDBNull(at + 5)
            ? new CouponRule(
                percent, reader.IsDBNull(at + 1) ? null : reader.GetDecimal(at + 1), reader.IsDBNull(at + 2) ? null : reader.GetDecimal(at + 2), reach, null)
            : new CouponRule(null, null, null, reach, new BuyGet(
                reader.GetInt32(at + 5),
                reader.GetInt32(at + 6),
                percent!.Value,
                reader.IsDBNull(at + 8) ? null : reader.GetFieldValue<Guid[]>(at + 8),
                reader.IsDBNull(at + 7) ? null : reader.GetInt32(at + 7)));
    }

    /// <summary>
    /// Whether redemption <c>r</c> counts as a use. A cancelled order gives its use back, whoever cancelled
    /// it, and takes it again if it was cancelled for not paying and the money still comes.
    /// </summary>
    internal const string UsedSql = """
        not exists (
            select 1 from public.sales_orders called_off
            where called_off.id = r.sales_order_id and called_off.organization_id = r.organization_id
              and called_off.status = 'cancelled')
        """;

    /// <summary>Leaves out @user_id's own unpaid order, because a new basket replaces it. A prepaid card doesn't.</summary>
    private const string NotReplacedSql = """
        not exists (
            select 1 from public.sales_orders own
            where own.id = r.sales_order_id and own.organization_id = r.organization_id
              and own.consumer_user_id = @user_id and own.status = 'draft' and own.pay_by is not null
              and own.payment_status = 'pending')
        """;

    internal static string? NormalizeCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var code = raw.Trim();
        return code.Length is < 1 or > 20 ? null : code;
    }

    /// <summary>
    /// Finds what comes off a basket. A code they typed has to work. Offers without one are tried on every basket,
    /// and whichever is worth most is used. An order never gets two.
    /// </summary>
    internal static async Task<Found> FindAsync(
        NpgsqlConnection conn,
        Guid organizationId,
        CouponRequest request,
        IReadOnlyList<OrderItem> items,
        CancellationToken cancellationToken)
    {
        var check = new Check(conn, organizationId, request, items, await TableExistsAsync(conn, null, cancellationToken));
        AppliedCoupon? typed = null;
        if (!string.IsNullOrWhiteSpace(request.Code))
        {
            var coupon = NormalizeCode(request.Code) is { } code
                ? await LoadAsync(conn, organizationId, request, code, check.HasRedemptions, cancellationToken)
                : null;
            (var reason, typed) = coupon is null ? ("not_found", null) : await check.RunAsync(coupon, cancellationToken);
            if (reason is not null)
            {
                return new Found(EndpointHelpers.Invalid("couponCode", reason), null);
            }
        }

        AppliedCoupon? best = null;
        NextOffer? next = null;
        foreach (var offer in await LoadOffersAsync(conn, organizationId, request, items, cancellationToken))
        {
            // Most baskets have nothing to do with most offers, and those need no more looking up.
            var missing = offer.Rule.Worth(items) > 0m ? null : offer.Rule.BuyGet!.Missing(items, offer.Rule.Reach);
            if (missing is null ? offer.Rule.Worth(items) <= (best?.DiscountAmount ?? 0m) : (typed ?? best) is not null)
            {
                continue;
            }

            var (reason, applied) = await check.RunAsync(offer, cancellationToken);
            if (applied is not null)
            {
                best = applied;
            }
            else if (reason == Quantity && missing is { } more && (next is null || more.BuyMore + more.GetMore < next.BuyMore + next.GetMore))
            {
                next = new NextOffer(offer.Id, offer.Rule.BuyGet!.Title, more.BuyMore, more.GetMore);
            }
        }

        if (typed is null && best is null)
        {
            return new Found(null, null, Next: next);
        }

        return best is null || typed?.DiscountAmount >= best.DiscountAmount
            ? new Found(null, typed)
            : new Found(null, best, typed is null ? null : BetterOffer);
    }

    /// <summary>A buy X, get Y works on something in the basket, but there isn't enough of it.</summary>
    private const string Quantity = "quantity";

    /// <summary>Whether a coupon works for this shopper and basket, and why not.</summary>
    private sealed class Check(
        NpgsqlConnection conn, Guid organizationId, CouponRequest request, IReadOnlyList<OrderItem> items, bool hasRedemptions)
    {
        private bool? hasPaid;

        public bool HasRedemptions => hasRedemptions;

        public async Task<(string? Reason, AppliedCoupon? Applied)> RunAsync(CouponRow coupon, CancellationToken cancellationToken)
        {
            if (coupon.EndsOn is { } ends && ends < request.Today)
            {
                return ("expired", null);
            }

            if (items.Count > 0 && !items.Any(coupon.Rule.WorksOn))
            {
                return ("products", null);
            }

            // The smallest order is about the whole basket, not only what the discount comes off.
            if (coupon.MinAmount is { } min && items.Sum(i => i.Amounts.Gross) < min)
            {
                return ("min_amount", null);
            }

            if (coupon.Eligibility != "all")
            {
                hasPaid ??= await HasPaidOrderAsync(conn, null, organizationId, request.UserId, cancellationToken);
                if (hasPaid == (coupon.Eligibility == "new"))
                {
                    return ("eligibility", null);
                }
            }

            if (request.PaymentMethod is not null
                && coupon.PaymentMethod != "any"
                && !string.Equals(coupon.PaymentMethod, request.PaymentMethod, StringComparison.Ordinal))
            {
                return ("payment_method", null);
            }

            if (hasRedemptions && await UsedUpAsync(
                conn, null, organizationId, coupon.Id, request.UserId, coupon.MaxUses, coupon.MaxUsesPerUser, request.ReplacesUnpaid, cancellationToken) is { } usedUp)
            {
                return (usedUp, null);
            }

            if (items.Where(coupon.Rule.WorksOn).Sum(i => i.Amounts.Gross) <= 0m)
            {
                return ("min_amount", null);
            }

            var discount = coupon.Rule.Worth(items);
            return discount > 0m
                ? (null, new AppliedCoupon(coupon.Id, coupon.Code, coupon.Code is null ? coupon.Rule.BuyGet!.Title : null, discount, coupon.Rule))
                : (coupon.Rule.BuyGet is null ? "not_found" : Quantity, null);
        }
    }

    /// <summary>Which limit a coupon has reached, if any.</summary>
    private static async Task<string?> UsedUpAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid organizationId,
        Guid couponId,
        Guid userId,
        int? maxUses,
        int? maxUsesPerUser,
        bool replacesUnpaid,
        CancellationToken cancellationToken)
    {
        if (maxUses is { } all && await CountUsesAsync(conn, tx, organizationId, couponId, userId, replacesUnpaid, cancellationToken) >= all)
        {
            return "max_uses";
        }

        return maxUsesPerUser is { } each
            && await CountUsesByUserAsync(conn, tx, organizationId, couponId, userId, replacesUnpaid, cancellationToken) >= each
                ? "max_uses_per_user"
                : null;
    }

    /// <summary>What a coupon takes off items that add up to <paramref name="gross"/>.</summary>
    internal static decimal Worth(int? percent, decimal? amount, decimal? maxDiscount, decimal gross)
    {
        if (gross <= 0m)
        {
            return 0m;
        }

        var discount = OrderAmounts.Money(percent is { } off ? gross * off / 100m : amount ?? 0m);
        return Math.Min(Math.Min(discount, OrderAmounts.Money(maxDiscount ?? discount)), gross);
    }

    /// <summary>
    /// Holds a coupon that has a limit until this order is saved, and counts its uses again. Two people
    /// checking out at once both saw one use left when their baskets were priced; the second one waits here.
    /// </summary>
    internal static async Task<IResult?> HoldLimitedAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid organizationId,
        Guid userId,
        AppliedCoupon applied,
        bool replacesUnpaid,
        CancellationToken cancellationToken)
    {
        int? maxUses;
        int? maxUsesPerUser;
        await using (var hold = EndpointHelpers.Sql(conn, tx, """
            select max_uses, max_uses_per_user
            from public.storefront_coupons
            where id = @coupon_id and organization_id = @org_id and (max_uses is not null or max_uses_per_user is not null)
            for no key update
            """))
        {
            hold.Parameters.AddWithValue("coupon_id", applied.CouponId);
            hold.Parameters.AddWithValue("org_id", organizationId);
            await using var reader = await hold.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            maxUses = reader.IsDBNull(0) ? null : reader.GetInt32(0);
            maxUsesPerUser = reader.IsDBNull(1) ? null : reader.GetInt32(1);
        }

        return await UsedUpAsync(
            conn, tx, organizationId, applied.CouponId, userId, maxUses, maxUsesPerUser, replacesUnpaid, cancellationToken) is { } usedUp
                ? applied.Code is null ? TotalChanged(null) : EndpointHelpers.Invalid("couponCode", usedUp)
                : null;
    }

    /// <summary>They never typed anything, so they only need to know that it costs something else now.</summary>
    /// <param name="total">What it costs now. Null when that isn't known here, and the app asks again.</param>
    internal static IResult TotalChanged(decimal? total) => Results.Problem(
        title: "The total has changed",
        detail: "An offer ended or a price changed. Check the new total.",
        statusCode: StatusCodes.Status409Conflict,
        extensions: new Dictionary<string, object?> { ["code"] = "total_changed", ["total"] = total });

    internal static async Task InsertRedemptionAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid organizationId,
        Guid salesOrderId,
        Guid userId,
        AppliedCoupon applied,
        CancellationToken cancellationToken)
    {
        if (!await TableExistsAsync(conn, tx, cancellationToken))
        {
            throw new InvalidOperationException("storefront_coupon_redemptions is missing.");
        }

        await using var insert = EndpointHelpers.Sql(conn, tx, """
            insert into public.storefront_coupon_redemptions (
                organization_id, coupon_id, sales_order_id, consumer_user_id, code, offer, discount_amount)
            values (
                @org_id, @coupon_id, @order_id, @user_id, @code, @offer, @discount)
            """);
        insert.Parameters.AddWithValue("org_id", organizationId);
        insert.Parameters.AddWithValue("coupon_id", applied.CouponId);
        insert.Parameters.AddWithValue("order_id", salesOrderId);
        insert.Parameters.AddWithValue("user_id", userId);
        insert.Parameters.AddTyped("code", NpgsqlDbType.Varchar, applied.Code);
        insert.Parameters.AddTyped("offer", NpgsqlDbType.Text, applied.Offer);
        insert.Parameters.AddWithValue("discount", applied.DiscountAmount);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>What an order used: its code, or what the offer that started by itself said.</summary>
    internal static async Task<(string? Code, string? Offer)> LoadForOrderAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid organizationId,
        Guid salesOrderId,
        CancellationToken cancellationToken)
    {
        if (!await TableExistsAsync(conn, tx, cancellationToken))
        {
            return (null, null);
        }

        await using var cmd = new NpgsqlCommand("""
            select code, offer
            from public.storefront_coupon_redemptions
            where organization_id = @org_id and sales_order_id = @order_id
            """, conn, tx);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        cmd.Parameters.AddWithValue("order_id", salesOrderId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? (reader.IsDBNull(0) ? null : reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1))
            : (null, null);
    }

    private static async Task<bool> TableExistsAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, CancellationToken cancellationToken)
    {
        await using var probe = new NpgsqlCommand(
            "select to_regclass('public.storefront_coupon_redemptions') is not null", conn, tx);
        return await probe.ExecuteScalarAsync(cancellationToken) is true;
    }

    /// <summary>The most codes and offers a farm can have on or scheduled at once. Ended ones don't count.</summary>
    internal const int MaxLive = 100;

    /// <summary>
    /// A coupon aliased <c>c</c> that has reached its first day. One that hasn't is treated as if it doesn't exist,
    /// so nobody finds out about it early.
    /// </summary>
    private const string StartedSql = "(c.starts_on is null or c.starts_on <= @today)";

    /// <summary>A coupon aliased <c>c</c> that this app shows today.</summary>
    private const string InThisAppSql = $"""
        c.organization_id = @org_id
              and case when @scope = 'shiso' then c.publish_shiso else c.publish_branded end
              and {StartedSql}
        """;

    private static readonly string RowSql = $"""
        select c.id, c.code, c.ends_on, c.customer_eligibility, c.min_amount, c.payment_method, c.max_uses, c.max_uses_per_user, c.description,
               {RuleSql("c")}
            from public.storefront_coupons c
        """;

    private static CouponRow ReadRow(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.IsDBNull(1) ? null : reader.GetString(1),
        reader.IsDBNull(2) ? null : reader.GetFieldValue<DateOnly>(2),
        reader.GetString(3),
        reader.IsDBNull(4) ? null : reader.GetDecimal(4),
        reader.GetString(5),
        reader.IsDBNull(6) ? null : reader.GetInt32(6),
        reader.IsDBNull(7) ? null : reader.GetInt32(7),
        reader.IsDBNull(8) ? null : reader.GetString(8),
        ReadRule(reader, 9));

    private static async Task<CouponRow?> LoadAsync(
        NpgsqlConnection conn, Guid organizationId, CouponRequest request, string code, bool hasRedemptions, CancellationToken cancellationToken)
    {
        var activePredicate = hasRedemptions
            ? $"""
              (c.ends_on is null or c.ends_on >= @today)
              and (
                  c.max_uses is null
                  or (
                      select count(*)
                      from public.storefront_coupon_redemptions r
                      where r.coupon_id = c.id and r.organization_id = c.organization_id
                        and {UsedSql}
                  ) < c.max_uses
              )
              """
            : "(c.ends_on is null or c.ends_on >= @today)";

        await using var cmd = new NpgsqlCommand($"""
            {RowSql}
            where {InThisAppSql}
              and lower(c.code) = lower(@code)
            order by ({activePredicate}) desc, c.created_at desc, c.id desc
            limit 1
            """, conn);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        cmd.Parameters.AddWithValue("code", code);
        cmd.Parameters.AddWithValue("scope", request.Scope);
        cmd.Parameters.AddWithValue("today", request.Today);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadRow(reader) : null;
    }

    /// <summary>
    /// The offers that start by themselves, newest first. One that needs a way to pay waits until they have picked it,
    /// so the total they saw never goes up. A prepaid plan isn't a product, so it gets none.
    /// </summary>
    private static async Task<List<CouponRow>> LoadOffersAsync(
        NpgsqlConnection conn, Guid organizationId, CouponRequest request, IReadOnlyList<OrderItem> items, CancellationToken cancellationToken)
    {
        if (items.All(i => i.ProductId is null))
        {
            return [];
        }

        await using var cmd = new NpgsqlCommand($"""
            {RowSql}
            where {InThisAppSql}
              and c.code is null
              and (c.ends_on is null or c.ends_on >= @today)
              and (c.payment_method = 'any' or c.payment_method = @payment)
            order by c.created_at desc, c.id desc
            limit {MaxLive}
            """, conn);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        cmd.Parameters.AddWithValue("scope", request.Scope);
        cmd.Parameters.AddWithValue("today", request.Today);
        cmd.Parameters.AddTyped("payment", NpgsqlDbType.Text, request.PaymentMethod);
        return await ReadRowsAsync(cmd, cancellationToken);
    }

    private static async Task<List<CouponRow>> ReadRowsAsync(NpgsqlCommand cmd, CancellationToken cancellationToken)
    {
        var rows = new List<CouponRow>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(ReadRow(reader));
        }

        return rows;
    }

    private static async Task<long> CountUsesAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid organizationId,
        Guid couponId,
        Guid userId,
        bool replacesUnpaid,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand($"""
            select count(*)::bigint
            from public.storefront_coupon_redemptions r
            where r.organization_id = @org_id and r.coupon_id = @coupon_id and {UsedSql} and (not @replaces or {NotReplacedSql})
            """, conn, tx);
        cmd.Parameters.AddWithValue("replaces", replacesUnpaid);
        cmd.Parameters.AddWithValue("user_id", userId);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        cmd.Parameters.AddWithValue("coupon_id", couponId);
        return await cmd.ExecuteScalarAsync(cancellationToken) is long count ? count : 0L;
    }

    private static async Task<long> CountUsesByUserAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid organizationId,
        Guid couponId,
        Guid userId,
        bool replacesUnpaid,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand($"""
            select count(*)::bigint
            from public.storefront_coupon_redemptions r
            where r.organization_id = @org_id
              and r.coupon_id = @coupon_id
              and r.consumer_user_id = @user_id
              and {UsedSql}
              and (not @replaces or {NotReplacedSql})
            """, conn, tx);
        cmd.Parameters.AddWithValue("replaces", replacesUnpaid);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        cmd.Parameters.AddWithValue("coupon_id", couponId);
        cmd.Parameters.AddWithValue("user_id", userId);
        return await cmd.ExecuteScalarAsync(cancellationToken) is long count ? count : 0L;
    }

    private static async Task<bool> HasPaidOrderAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid organizationId,
        Guid userId,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            select exists (
                select 1
                from public.sales_orders so
                where so.organization_id = @org_id
                  and so.consumer_user_id = @user_id
                  and so.payment_status = 'paid'
                  and so.status::text not in ('cancelled', 'draft')
            )
            """, conn, tx);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        cmd.Parameters.AddWithValue("user_id", userId);
        return await cmd.ExecuteScalarAsync(cancellationToken) is true;
    }

    /// <summary>
    /// Coupons and offers published to this app that have started, are not expired, not past max_uses, and that the
    /// customer's own history still allows (new/existing rule, per-customer limit). Basket
    /// rules (min_amount, payment_method, applies_to, how many to buy) depend on the basket, so the apps get them
    /// as fields instead. Uses the same counts and checks as <see cref="FindAsync"/>.
    /// </summary>
    internal static async Task<List<CouponRow>> ListAvailableAsync(
        NpgsqlConnection conn,
        Guid organizationId,
        string scope,
        DateOnly today,
        Guid userId,
        CancellationToken cancellationToken)
    {
        var hasRedemptions = await TableExistsAsync(conn, null, cancellationToken);
        List<CouponRow> rows;
        await using (var cmd = new NpgsqlCommand($"""
            {RowSql}
            where {InThisAppSql}
              and (c.ends_on is null or c.ends_on >= @today)
            order by c.created_at desc, c.id desc
            limit {MaxLive}
            """, conn))
        {
            cmd.Parameters.AddWithValue("org_id", organizationId);
            cmd.Parameters.AddWithValue("scope", scope);
            cmd.Parameters.AddWithValue("today", today);
            rows = await ReadRowsAsync(cmd, cancellationToken);
        }

        var hasPaid = rows.Any(r => r.Eligibility != "all")
            && await HasPaidOrderAsync(conn, null, organizationId, userId, cancellationToken);
        var listed = new List<CouponRow>();
        foreach (var coupon in rows.Where(r => r.Eligibility == "all" || hasPaid == (r.Eligibility == "existing")))
        {
            if (!hasRedemptions || await UsedUpAsync(
                conn, null, organizationId, coupon.Id, userId, coupon.MaxUses, coupon.MaxUsesPerUser, true, cancellationToken) is null)
            {
                listed.Add(coupon);
            }
        }

        return listed;
    }
}

/// <summary>Which items a coupon takes money off.</summary>
/// <param name="AppliesTo">all, only or except.</param>
/// <param name="ProductIds">Every size of the chosen products. Empty for all.</param>
internal sealed record CouponReach(string AppliesTo, IReadOnlyCollection<Guid> ProductIds)
{
    private readonly HashSet<Guid> chosen = [.. ProductIds];

    /// <summary>
    /// A prepaid plan isn't a product, so "only" never covers one. "Only" with no products left covers nothing:
    /// deleting a product must not make its code work on everything.
    /// </summary>
    public bool Covers(OrderItem item)
    {
        var isChosen = item.ProductId is { } id && chosen.Contains(id);
        return AppliesTo switch
        {
            "only" => isChosen,
            "except" => !isChosen,
            _ => true,
        };
    }
}
