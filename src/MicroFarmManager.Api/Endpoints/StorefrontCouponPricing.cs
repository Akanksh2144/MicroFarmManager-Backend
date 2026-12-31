using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Resolve and apply a farm <c>storefront_coupons</c> code to a produce basket.
/// Discount is on product lines only; delivery fee is never discounted.
/// </summary>
internal static class StorefrontCouponPricing
{
    internal sealed record CouponRow(
        Guid Id,
        string Code,
        int? Percent,
        decimal? Amount,
        DateOnly? EndsOn,
        string Eligibility,
        decimal? MinAmount,
        string PaymentMethod,
        decimal? MaxDiscount,
        int? MaxUses,
        int? MaxUsesPerUser);

    /// <param name="Percent">What each item gets off, when the coupon is a plain percent.</param>
    internal sealed record AppliedCoupon(Guid CouponId, string Code, decimal DiscountAmount, int? Percent);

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

    internal static async Task<(IResult? Error, AppliedCoupon? Applied)> TryApplyAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid organizationId,
        string scope,
        DateOnly today,
        Guid userId,
        string? couponCode,
        decimal productGross,
        string? paymentMethod,
        CancellationToken cancellationToken,
        bool replacesUnpaid)
    {
        var normalized = NormalizeCode(couponCode);
        if (normalized is null)
        {
            if (!string.IsNullOrWhiteSpace(couponCode))
            {
                return (EndpointHelpers.Invalid("couponCode", "not_found"), null);
            }

            return (null, null);
        }

        var hasRedemptions = await TableExistsAsync(conn, tx, cancellationToken);
        var coupon = await LoadAsync(conn, tx, organizationId, scope, today, normalized, hasRedemptions, cancellationToken);
        if (coupon is null)
        {
            return (EndpointHelpers.Invalid("couponCode", "not_found"), null);
        }

        if (coupon.EndsOn is { } ends && ends < today)
        {
            return (EndpointHelpers.Invalid("couponCode", "expired"), null);
        }

        if (coupon.MinAmount is { } min && productGross < min)
        {
            return (EndpointHelpers.Invalid("couponCode", "min_amount"), null);
        }

        if (await EligibilityErrorAsync(conn, tx, organizationId, userId, coupon.Eligibility, cancellationToken) is { } eligibility)
        {
            return (eligibility, null);
        }

        if (paymentMethod is not null
            && coupon.PaymentMethod != "any"
            && !string.Equals(coupon.PaymentMethod, paymentMethod, StringComparison.Ordinal))
        {
            return (EndpointHelpers.Invalid("couponCode", "payment_method"), null);
        }

        if (coupon.MaxUses is { } maxUses && hasRedemptions)
        {
            var used = await CountUsesAsync(conn, tx, organizationId, coupon.Id, userId, replacesUnpaid, cancellationToken);
            if (used >= maxUses)
            {
                return (EndpointHelpers.Invalid("couponCode", "max_uses"), null);
            }
        }

        if (coupon.MaxUsesPerUser is { } maxUsesPerUser && hasRedemptions)
        {
            var usedByUser = await CountUsesByUserAsync(
                conn, tx, organizationId, coupon.Id, userId, replacesUnpaid, cancellationToken);
            if (usedByUser >= maxUsesPerUser)
            {
                return (EndpointHelpers.Invalid("couponCode", "max_uses_per_user"), null);
            }
        }

        if (productGross <= 0m)
        {
            return (EndpointHelpers.Invalid("couponCode", "min_amount"), null);
        }

        var discount = Worth(coupon.Percent, coupon.Amount, coupon.MaxDiscount, productGross);
        if (discount <= 0m)
        {
            return (EndpointHelpers.Invalid("couponCode", "not_found"), null);
        }

        return (null, new AppliedCoupon(coupon.Id, coupon.Code, discount, coupon.Percent));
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

        if (maxUses is { } limit
            && await CountUsesAsync(conn, tx, organizationId, applied.CouponId, userId, replacesUnpaid, cancellationToken) >= limit)
        {
            return EndpointHelpers.Invalid("couponCode", "max_uses");
        }

        return maxUsesPerUser is { } each
            && await CountUsesByUserAsync(conn, tx, organizationId, applied.CouponId, userId, replacesUnpaid, cancellationToken) >= each
                ? EndpointHelpers.Invalid("couponCode", "max_uses_per_user")
                : null;
    }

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
                organization_id, coupon_id, sales_order_id, consumer_user_id, code, discount_amount)
            values (
                @org_id, @coupon_id, @order_id, @user_id, @code, @discount)
            """);
        insert.Parameters.AddWithValue("org_id", organizationId);
        insert.Parameters.AddWithValue("coupon_id", applied.CouponId);
        insert.Parameters.AddWithValue("order_id", salesOrderId);
        insert.Parameters.AddWithValue("user_id", userId);
        insert.Parameters.AddWithValue("code", applied.Code);
        insert.Parameters.AddWithValue("discount", applied.DiscountAmount);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    internal static async Task<string?> LoadCodeForOrderAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid organizationId,
        Guid salesOrderId,
        CancellationToken cancellationToken)
    {
        if (!await TableExistsAsync(conn, tx, cancellationToken))
        {
            return null;
        }

        await using var cmd = new NpgsqlCommand("""
            select code
            from public.storefront_coupon_redemptions
            where organization_id = @org_id and sales_order_id = @order_id
            """, conn, tx);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        cmd.Parameters.AddWithValue("order_id", salesOrderId);
        var value = await cmd.ExecuteScalarAsync(cancellationToken);
        return value is string code ? code : null;
    }

    private static async Task<bool> TableExistsAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, CancellationToken cancellationToken)
    {
        await using var probe = new NpgsqlCommand(
            "select to_regclass('public.storefront_coupon_redemptions') is not null", conn, tx);
        return await probe.ExecuteScalarAsync(cancellationToken) is true;
    }

    /// <summary>The most codes a farm can have on or scheduled at once. Ended ones don't count.</summary>
    internal const int MaxLive = 100;

    /// <summary>
    /// A coupon aliased <c>c</c> that has reached its first day. One that hasn't is treated as if it doesn't exist,
    /// so nobody finds out about it early.
    /// </summary>
    private const string StartedSql = "(c.starts_on is null or c.starts_on <= @today)";

    private static async Task<CouponRow?> LoadAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid organizationId,
        string scope,
        DateOnly today,
        string code,
        bool hasRedemptions,
        CancellationToken cancellationToken)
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
            select c.id, c.code, c.percent, c.amount, c.ends_on, c.customer_eligibility, c.min_amount,
                   c.payment_method, c.max_discount, c.max_uses, c.max_uses_per_user
            from public.storefront_coupons c
            where c.organization_id = @org_id
              and lower(c.code) = lower(@code)
              and case when @scope = 'shiso' then c.publish_shiso else c.publish_branded end
              and {StartedSql}
            order by ({activePredicate}) desc, c.created_at desc, c.id desc
            limit 1
            """, conn, tx);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        cmd.Parameters.AddWithValue("code", code);
        cmd.Parameters.AddWithValue("scope", scope);
        cmd.Parameters.AddWithValue("today", today);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new CouponRow(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetInt16(2),
            reader.IsDBNull(3) ? null : reader.GetDecimal(3),
            reader.IsDBNull(4) ? null : reader.GetFieldValue<DateOnly>(4),
            reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetDecimal(6),
            reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetDecimal(8),
            reader.IsDBNull(9) ? null : reader.GetInt32(9),
            reader.IsDBNull(10) ? null : reader.GetInt32(10));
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

    private static async Task<IResult?> EligibilityErrorAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid organizationId,
        Guid userId,
        string eligibility,
        CancellationToken cancellationToken)
    {
        if (eligibility is "all")
        {
            return null;
        }

        var hasPaid = await HasPaidOrderAsync(conn, tx, organizationId, userId, cancellationToken);
        if (eligibility == "new" && hasPaid)
        {
            return EndpointHelpers.Invalid("couponCode", "eligibility");
        }

        if (eligibility == "existing" && !hasPaid)
        {
            return EndpointHelpers.Invalid("couponCode", "eligibility");
        }

        return null;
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

    /// <summary>One coupon the signed-in customer can still use, as the apps list it.</summary>
    internal sealed record ListedCoupon(
        string Code,
        string? Description,
        int? Percent,
        decimal? Amount,
        decimal? MaxDiscount,
        decimal? MinAmount,
        string PaymentMethod,
        DateOnly? EndsOn,
        string CustomerEligibility);

    /// <summary>
    /// Coupons published to this app that have started, are not expired, not past max_uses, and that the
    /// customer's own history still allows (new/existing rule, per-customer limit). Basket
    /// rules (min_amount, payment_method) depend on the basket, so they are returned as
    /// fields instead of filtering. Uses the same counts and checks as <see cref="TryApplyAsync"/>.
    /// </summary>
    internal static async Task<List<ListedCoupon>> ListAvailableAsync(
        NpgsqlConnection conn,
        Guid organizationId,
        string scope,
        DateOnly today,
        Guid userId,
        CancellationToken cancellationToken)
    {
        var hasRedemptions = await TableExistsAsync(conn, null, cancellationToken);
        var rows = new List<(CouponRow Row, string? Description)>();
        await using (var cmd = new NpgsqlCommand($"""
            select c.id, c.code, c.percent, c.amount, c.ends_on, c.customer_eligibility, c.min_amount,
                   c.payment_method, c.max_discount, c.max_uses, c.max_uses_per_user, c.description
            from public.storefront_coupons c
            where c.organization_id = @org_id
              and case when @scope = 'shiso' then c.publish_shiso else c.publish_branded end
              and {StartedSql}
              and (c.ends_on is null or c.ends_on >= @today)
            order by c.created_at desc, c.id desc
            limit {MaxLive}
            """, conn))
        {
            cmd.Parameters.AddWithValue("org_id", organizationId);
            cmd.Parameters.AddWithValue("scope", scope);
            cmd.Parameters.AddWithValue("today", today);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var row = new CouponRow(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetInt16(2),
                    reader.IsDBNull(3) ? null : reader.GetDecimal(3),
                    reader.IsDBNull(4) ? null : reader.GetFieldValue<DateOnly>(4),
                    reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetDecimal(6),
                    reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetDecimal(8),
                    reader.IsDBNull(9) ? null : reader.GetInt32(9),
                    reader.IsDBNull(10) ? null : reader.GetInt32(10));
                rows.Add((row, reader.IsDBNull(11) ? null : reader.GetString(11)));
            }
        }

        var hasPaid = rows.Any(r => r.Row.Eligibility != "all")
            && await HasPaidOrderAsync(conn, null, organizationId, userId, cancellationToken);
        var listed = new List<ListedCoupon>();
        foreach (var (coupon, description) in rows)
        {
            if ((coupon.Eligibility == "new" && hasPaid) || (coupon.Eligibility == "existing" && !hasPaid))
            {
                continue;
            }

            if (hasRedemptions)
            {
                if (coupon.MaxUses is { } maxUses
                    && await CountUsesAsync(conn, null, organizationId, coupon.Id, userId, true, cancellationToken) >= maxUses)
                {
                    continue;
                }

                if (coupon.MaxUsesPerUser is { } perUser
                    && await CountUsesByUserAsync(conn, null, organizationId, coupon.Id, userId, true, cancellationToken) >= perUser)
                {
                    continue;
                }
            }

            listed.Add(new ListedCoupon(
                coupon.Code, description, coupon.Percent, coupon.Amount, coupon.MaxDiscount,
                coupon.MinAmount, coupon.PaymentMethod, coupon.EndsOn, coupon.Eligibility));
        }

        return listed;
    }
}
