using System.Security.Claims;
using System.Text.Json;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Api.Security;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Who made and changed a coupon. Every save that changes something adds one line, in the same transaction, with its
/// rules before and after. The panel says in words what's different.
/// </summary>
public static partial class StorefrontPanelEndpoints
{
    private const int CouponChangesShown = 200;

    /// <summary>
    /// Holds a saved coupon until this save is done, and reads its rules. Two people saving at once then take turns, so
    /// each line starts from what the one before it left. Null when the brand doesn't have it.
    /// </summary>
    private static async Task<string?> HoldCouponAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid couponId, CancellationToken cancellationToken)
    {
        await using (var hold = EndpointHelpers.Sql(connection, transaction,
            "select 1 from public.storefront_coupons where id = @id and organization_id = @org_id for no key update"))
        {
            hold.Parameters.AddTyped("id", NpgsqlDbType.Uuid, couponId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await hold.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return await ReadRulesAsync(connection, transaction, orgId, couponId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Adds the line for a save. One that changed nothing adds none.</summary>
    /// <param name="before">From <see cref="HoldCouponAsync"/>, or null for a new one.</param>
    private static async Task AddCouponChangeAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid couponId,
        Guid? actorId,
        string? before,
        CancellationToken cancellationToken)
    {
        var after = await ReadRulesAsync(connection, transaction, orgId, couponId, cancellationToken).ConfigureAwait(false);
        if (after is null || after == before)
        {
            return;
        }

        await using var add = EndpointHelpers.Sql(connection, transaction, """
            insert into public.storefront_coupon_changes (organization_id, coupon_id, rules_before, rules_after, actor_user_id, actor_name)
            values (@org_id, @id, @before, @after, @actor_id,
                    (select coalesce(nullif(btrim(m.display_name), ''), split_part(m.invited_email, '@', 1))
                     from public.organization_memberships m
                     where m.organization_id = @org_id and m.user_id = @actor_id))
            """);
        add.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("id", NpgsqlDbType.Uuid, couponId)
            .AddTyped("before", NpgsqlDbType.Jsonb, before)
            .AddTyped("after", NpgsqlDbType.Jsonb, after)
            .AddTyped("actor_id", NpgsqlDbType.Uuid, actorId);
        await add.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string?> ReadRulesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid couponId, CancellationToken cancellationToken) =>
        await LoadCouponsAsync(connection, transaction, orgId, couponId, cancellationToken).ConfigureAwait(false) is [var coupon]
            ? JsonSerializer.Serialize(StorefrontCouponRules.Of(coupon), JsonSerializerOptions.Web)
            : null;

    private static async Task<IResult> ListCouponChangesAsync(
        Guid couponId, ClaimsPrincipal user, NpgsqlDataSource dataSource, Guid orgId, CancellationToken cancellationToken)
    {
        // A coupon from before this was kept has no lines yet, and that isn't the same as no coupon.
        await using var command = dataSource.CreateCommand("""
            select h.id, h.created_at, (h.created_at at time zone coalesce(nullif(btrim(o.timezone), ''), 'UTC'))::date,
                   h.rules_before::text, h.rules_after::text, h.actor_user_id, h.actor_name
            from public.storefront_coupons c
            join public.organizations o on o.id = c.organization_id
            left join public.storefront_coupon_changes h on h.coupon_id = c.id and h.organization_id = c.organization_id
            where c.id = @id and c.organization_id = @org_id
            order by h.id desc
            limit @limit
            """);
        command.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, couponId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("limit", NpgsqlDbType.Integer, CouponChangesShown);

        var callerId = OrganizationAuthorization.CallerId(user);
        var isSaved = false;
        var changes = new List<StorefrontCouponChange>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            isSaved = true;
            if (reader.IsDBNull(0))
            {
                break;
            }

            changes.Add(new StorefrontCouponChange(
                reader.GetInt64(0),
                reader.GetFieldValue<DateTimeOffset>(1),
                reader.GetFieldValue<DateOnly>(2),
                reader.IsDBNull(3) ? null : Rules(reader.GetString(3)),
                Rules(reader.GetString(4)),
                !reader.IsDBNull(5) && reader.GetGuid(5) == callerId,
                reader.IsDBNull(6) ? null : reader.GetString(6)));
        }

        return isSaved ? Results.Ok(changes) : EndpointHelpers.NotFound("Coupon not found.");

        // Sent as it was kept, so a rule that didn't exist yet stays missing instead of looking like a choice.
        static JsonElement Rules(string json) => JsonSerializer.Deserialize<JsonElement>(json, JsonSerializerOptions.Web);
    }
}

/// <summary>What someone can change about a coupon, as its history keeps it.</summary>
public sealed record StorefrontCouponRules(
    string? Code,
    int? Percent,
    decimal? Amount,
    decimal? MaxDiscount,
    StorefrontCouponBuyGet? BuyGet,
    PriceSetRule? Set,
    StorefrontCouponGift? Gift,
    string AppliesTo,
    IReadOnlyList<StorefrontCouponProduct> Products,
    decimal? MinAmount,
    string CustomerEligibility,
    string PaymentMethod,
    int? MaxUses,
    int? MaxUsesPerUser,
    bool PublishShiso,
    bool PublishBranded,
    DateOnly? StartsOn,
    DateOnly? EndsOn,
    string? Description,
    IReadOnlyList<StorefrontCouponCustomer> ChosenCustomers)
{
    public static StorefrontCouponRules Of(StorefrontCouponDto coupon) => new(
        coupon.Code, coupon.Percent, coupon.Amount, coupon.MaxDiscount, coupon.BuyGet, coupon.Set, coupon.Gift,
        coupon.AppliesTo, coupon.Products, coupon.MinAmount, coupon.CustomerEligibility, coupon.PaymentMethod,
        coupon.MaxUses, coupon.MaxUsesPerUser, coupon.PublishShiso, coupon.PublishBranded,
        coupon.StartsOn, coupon.EndsOn, coupon.Description,
        // These lines are never changed, so they don't keep the names of people, who can ask a brand to forget them.
        StorefrontPanelEndpoints.WithoutPeople(coupon.ChosenCustomers));
}

/// <param name="Day">The day it happened where the brand is.</param>
/// <param name="Before">Its <see cref="StorefrontCouponRules"/> before, or null when it was made.</param>
/// <param name="After">Its <see cref="StorefrontCouponRules"/> after.</param>
/// <param name="ByName">Their name at the time. Null when nobody knows.</param>
public sealed record StorefrontCouponChange(
    long Id, DateTimeOffset At, DateOnly Day, JsonElement? Before, JsonElement After, bool ByYou, string? ByName);
