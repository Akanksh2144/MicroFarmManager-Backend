using System.Net;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;

namespace MicroFarmManager.IntegrationTests;

/// <summary>How often a discount was used each day.</summary>
public sealed partial class AppCouponTests
{
    [IntegrationFact]
    public async Task UsesAreCountedForEachOfTheLastThirtyDays()
    {
        var shop = await ShopAsync("coupon-days", "shiso");
        await InsertCouponAsync(shop, "DAYS10", percent: 10, amount: null, publishShiso: true, publishBranded: false);
        var coupon = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.storefront_coupons where organization_id = @id", shop.Farm.OrganizationId);
        var path = $"{Coupons}/{coupon}/daily-uses";
        async Task<List<(DateOnly Day, int Uses)>> DaysAsync() => [.. (await shop.Farm.Client.GetExpectingOkAsync(path))
            .EnumerateArray().Select(d => (DateOnly.Parse(d.Text("day")!, System.Globalization.CultureInfo.InvariantCulture), d.GetProperty("uses").GetInt32()))];

        // Every day is there, oldest first, used or not.
        var today = await IntegrationDatabase.ScalarAsync<DateOnly>("select private.brand_today(@id)", shop.Farm.OrganizationId);
        var unused = await DaysAsync();
        Assert.Equal(Enumerable.Range(0, 30).Select(i => (today.AddDays(i - 29), 0)), unused);

        var orders = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            var placed = await shop.Client.PostExpectingAsync(
                Place, Checkout(shop, Today.AddDays(1), 1, "cod", Guid.NewGuid(), "DAYS10"), HttpStatusCode.Created);
            orders.Add(placed.GetProperty("orderId").GetGuid());
        }

        // Where the brand is, a minute before midnight is still the day before. 30 days ago has dropped off.
        await UsedAtAsync(orders[0], today, "00:00");
        await UsedAtAsync(orders[1], today.AddDays(-1), "23:59");
        await UsedAtAsync(orders[2], today.AddDays(-29), "00:00");
        await UsedAtAsync(orders[3], today.AddDays(-30), "23:59");
        await UsedAtAsync(orders[4], today, "00:01");
        await UsedAtAsync(orders[5], today, "00:02");
        Assert.Equal([(today.AddDays(-29), 1), (today.AddDays(-1), 1), (today, 3)], (await DaysAsync()).Where(d => d.Uses > 0));

        // A cancelled order gives its use back, as it does in the total.
        await IntegrationDatabase.ExecuteAsync("update public.sales_orders set status = 'cancelled' where id = @id", ("id", orders[5]));
        Assert.Equal((today, 2), (await DaysAsync())[^1]);

        // Another brand can't see it.
        var other = await factory.CreateBrandAsync("coupon-days-other");
        using var refused = await other.Client.GetAsync(path);
        await refused.AssertStatusAsync(HttpStatusCode.NotFound);

        Task UsedAtAsync(Guid order, DateOnly day, string time) => IntegrationDatabase.ExecuteAsync("""
            update public.storefront_coupon_redemptions r
            set created_at = (@day + @time::time) at time zone o.timezone
            from public.organizations o
            where o.id = r.organization_id and r.sales_order_id = @order
            """, ("order", order), ("day", day), ("time", time));
    }
}
