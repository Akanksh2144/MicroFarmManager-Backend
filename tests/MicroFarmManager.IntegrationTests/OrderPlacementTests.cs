using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;

namespace MicroFarmManager.IntegrationTests;

/// <summary>Orders are saved before the payment gateway is asked, so a slow or broken one can't lose them or hold anyone up.</summary>
[Collection(ApiCollection.Name)]
public sealed class OrderPlacementTests(ApiFactory factory)
{
    private const string Basket = "/api/v1/app/checkout";
    private const string Prepaid = "/api/v1/app/prepaid-checkout";

    [IntegrationFact]
    public async Task AnOrderIsSavedBeforeASlowGatewayAnswers()
    {
        var shop = await FarmShopAsync("place-slow");
        var card = await CardAsync(shop);
        factory.Razorpay.SlowOrders(shop.KeyId, TimeSpan.FromSeconds(2.5));
        var (asha, ravi) = (await factory.ShopperAsync(), await factory.ShopperAsync());

        var basket = asha.Client.PostAsJsonAsync(Basket, Checkout(shop, asha, 2, "online", Guid.NewGuid()));
        var prepaid = ravi.Client.PostAsJsonAsync(Prepaid, Card(shop, ravi, card, Guid.NewGuid()));
        await Task.Delay(1200);
        Assert.False(basket.IsCompleted || prepaid.IsCompleted, "The gateway was meant to be slow.");
        Assert.Equal(2L, await CountAsync(shop, "status = 'draft'"));

        foreach (var answer in new[] { await basket, await prepaid })
        {
            await answer.AssertStatusAsync(HttpStatusCode.Created);
            var placed = await answer.Content.ReadFromJsonAsync<JsonElement>();
            Assert.StartsWith("order_", placed.GetProperty("payment").Text("razorpayOrderId"), StringComparison.Ordinal);
            answer.Dispose();
        }
    }

    [IntegrationFact]
    public async Task WhenTheGatewayFailsACardAndAFarmBasketLetGoAndTheSameTapWorksAgain()
    {
        var shop = await FarmShopAsync("place-fail");
        var card = await CardAsync(shop);
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.storefront_coupons (organization_id, code, percent, publish_shiso, publish_branded, max_uses)
            values (@id, 'ONCE', 10, true, true, 1), (@id, 'CARD', 10, true, true, 1)
            """, ("id", shop.Brand.OrganizationId));
        var who = await factory.ShopperAsync();

        var basket = Checkout(shop, who, 2, "online", Guid.NewGuid(), "ONCE");
        factory.Razorpay.FailNextOrder();
        await who.Client.PostExpectingAsync(Basket, basket, HttpStatusCode.BadGateway);
        Assert.Equal(0L, await CountAsync(shop, "true"));
        await who.Client.PostExpectingAsync(Basket, basket, HttpStatusCode.Created);

        // A card's order can't be deleted, so it stays as one nobody paid for: out of the list, and its coupon is free again.
        var prepaid = Card(shop, who, card, Guid.NewGuid(), "CARD");
        factory.Razorpay.FailNextOrder();
        await who.Client.PostExpectingAsync(Prepaid, prepaid, HttpStatusCode.BadGateway);
        Assert.Equal(1L, await CountAsync(shop, "status = 'cancelled' and unpaid_cancelled_at is not null"));
        Assert.Equal("cancelled", await IntegrationDatabase.ScalarAsync<string>(
            "select string_agg(status, ' ') from public.customer_subscription_purchases where organization_id = @id", shop.Brand.OrganizationId));
        var placed = await who.Client.PostExpectingAsync(Prepaid, prepaid, HttpStatusCode.Created);
        Assert.Equal(720m, placed.GetProperty("total").GetDecimal());
        Assert.Equal(2L, await CountAsync(shop, "status = 'draft'"));
        await factory.PayAsync(who, placed.GetProperty("orderId").GetGuid(), placed.GetProperty("payment").Text("razorpayOrderId"));
        Assert.Equal("awaiting_confirmation", await IntegrationDatabase.ScalarAsync<string>(
            "select status from public.customer_subscription_purchases where sales_order_id = @id", placed.GetProperty("orderId").GetGuid()));
    }

    [IntegrationFact]
    public async Task TwoTapsOnACardMakeOneOrderToPayFor()
    {
        var shop = await FarmShopAsync("place-taps");
        var card = await CardAsync(shop);
        var who = await factory.ShopperAsync();
        factory.Razorpay.SlowOrders(shop.KeyId, TimeSpan.FromMilliseconds(600));

        var taps = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => who.Client.PostAsJsonAsync(Prepaid, Card(shop, who, card, Guid.NewGuid()))));
        var bodies = await Task.WhenAll(taps.Select(t => t.Content.ReadFromJsonAsync<JsonElement>()));
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.Created], taps.Select(t => t.StatusCode).Order());
        Assert.Single(bodies.Select(b => b.GetProperty("orderId").GetGuid()).Distinct());
        Assert.Single(bodies.Select(b => b.GetProperty("payment").Text("razorpayOrderId")).Distinct());
        Assert.Equal(1L, await CountAsync(shop, "true"));
    }

    [IntegrationFact]
    public async Task TwoPeopleCantBothUseTheLastOfACoupon()
    {
        var shop = await factory.ShopAsync("place-coupon");
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.storefront_coupons (organization_id, code, percent, publish_shiso, publish_branded, max_uses)
            values (@id, 'LAST', 10, true, true, 1)
            """, ("id", shop.Brand.OrganizationId));
        var people = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => factory.ShopperAsync()));
        var answers = await Task.WhenAll(people.Select(who =>
            who.Client.PostAsJsonAsync(Basket, Checkout(shop, who, 1, "cod", Guid.NewGuid(), "LAST"))));
        Assert.Single(answers, a => a.StatusCode == HttpStatusCode.Created);
        Assert.Equal(3, answers.Count(a => a.StatusCode == HttpStatusCode.BadRequest));
        Assert.Equal(1L, await CountAsync(shop, "true"));
    }

    [IntegrationFact]
    public async Task ANumberSomeoneTypesIsKeptAndCantBeUsedTwice()
    {
        var brand = await factory.CreateBrandAsync("place-number");
        var honey = await SizeAsync(brand, "Forest honey", "500 g");
        var customerId = await brand.CreateCustomerAsync();
        object Order(string? number) => new { customerId, orderNumber = number, lines = new[] { new { productId = honey, quantityOrdered = 1 } } };

        var placed = await brand.Client.PostExpectingAsync("/api/v1/orders", Order(" Phone-12 "), HttpStatusCode.Created);
        Assert.Equal("phone-12", placed.Text("orderNumber"), ignoreCase: true);
        await brand.Client.PostExpectingAsync("/api/v1/orders", Order("PHONE-12"), HttpStatusCode.Conflict);
        await brand.Client.PostExpectingAsync("/api/v1/orders", Order(null), HttpStatusCode.Created);
        Assert.Equal(2L, await IntegrationDatabase.ScalarAsync<long>("select count(*) from public.sales_orders where organization_id = @id", brand.OrganizationId));
    }

    /// <summary>A farm, whose baskets and cards used to call the gateway while they were being saved.</summary>
    private async Task<Shop> FarmShopAsync(string label)
    {
        var shop = await factory.ShopAsync(label);
        await shop.Brand.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/organization/modules/farm", new { enabled = true }, HttpStatusCode.OK);
        return shop;
    }

    private static Task<Guid> CardAsync(Shop shop) => IntegrationDatabase.ScalarAsync<Guid>("""
        with plan as (
            insert into public.customer_subscription_plans (organization_id, name) values (@id, 'Weekly') returning id)
        insert into public.customer_subscription_variants (organization_id, plan_id, name, box_size_grams, deliveries_total, price_total)
        select @id, plan.id, 'Weekly box', 250, 8, 800 from plan
        returning id
        """, shop.Brand.OrganizationId);

    private static object Card(Shop shop, Shopper who, Guid variantId, Guid key, string? couponCode = null) => new
    {
        scope = "shiso", organizationId = shop.Brand.OrganizationId, variantId, addressId = who.AddressId, clientRequestId = key, method = "online", couponCode,
    };

    private static Task<long> CountAsync(Shop shop, string where) =>
        IntegrationDatabase.ScalarAsync<long>($"select count(*) from public.sales_orders where organization_id = @id and {where}", shop.Brand.OrganizationId);
}
