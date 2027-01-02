using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;

namespace MicroFarmManager.IntegrationTests;

/// <summary>Changing what's on an order that nobody has paid for or packed: its total, its stock, its coupon and who may.</summary>
[Collection(ApiCollection.Name)]
public sealed class OrderItemsTests(ApiFactory factory)
{
    private const string Orders = "/api/v1/orders";

    [IntegrationFact]
    public async Task ItemsAreAddedChangedAndTakenOffWithTheirStock()
    {
        var brand = await factory.CreateBrandAsync("items");
        var honey = await SizeAsync(brand, "Forest honey", "500 g");
        var dal = await SizeAsync(brand, "Black dal", null);
        await ReceiveAsync(brand, honey, 10);
        await ReceiveAsync(brand, dal, 5);
        var asha = await brand.CreateCustomerAsync("Asha");
        var id = (await OrderAsync(brand, asha, (honey, 6))).Id();
        var waits = (await OrderAsync(brand, asha, (honey, 6))).Id();
        await AssertNumbersAsync(brand, honey, 10, 10, 0);

        var order = await GetAsync(brand, id);
        Assert.Equal((true, JsonValueKind.Null), (Change(order).GetProperty("canChange").GetBoolean(), Change(order).GetProperty("locked").ValueKind));
        var changed = await ChangeAsync(brand, order, 700, Keep(order, 0, 4), Add(dal, 3));
        Assert.Equal((700m, "to_pack"), (Money(changed, "totalAmount"), (await GetAsync(brand, id)).Text("step")));
        // What came off went to the order that was waiting for it.
        Assert.Equal(6, (await GetAsync(brand, waits)).GetProperty("lines")[0].GetProperty("quantityAllocated").GetInt32());
        await AssertNumbersAsync(brand, honey, 10, 10, 0);
        await AssertNumbersAsync(brand, dal, 5, 3, 2);

        order = await GetAsync(brand, id);
        Assert.Equal([4, 3], order.GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("quantityOrdered").GetInt32()));
        var told = order.GetProperty("history")[0];
        Assert.Equal(("changed", 600m, 700m), (told.Text("kind"), Money(told.GetProperty("detail"), "from_total"), Money(told.GetProperty("detail"), "to_total")));
        Assert.Equal(["Forest honey, 500 g 6>4", "Black dal 0>3"], told.GetProperty("detail").GetProperty("items").EnumerateArray()
            .Select(i => $"{i.Text("name")} {i.GetProperty("from").GetInt32()}>{i.GetProperty("to").GetInt32()}"));

        // More than there is: it's saved, and the page says what's short.
        await ChangeAsync(brand, order, 800, Keep(order, 1, 8));
        order = await GetAsync(brand, id);
        var line = Assert.Single(order.GetProperty("lines").EnumerateArray());
        Assert.Equal((8, 5, 3), (line.GetProperty("quantityOrdered").GetInt32(), line.GetProperty("quantityAllocated").GetInt32(), line.GetProperty("unitsShort").GetInt32()));
        await AssertNumbersAsync(brand, honey, 10, 6, 4);

        // Saving without a change writes nothing.
        var before = order.GetProperty("history").GetArrayLength();
        await ChangeAsync(brand, order, 800, Keep(order, 0, 8));
        Assert.Equal(before, (await GetAsync(brand, id)).GetProperty("history").GetArrayLength());

        // It can still be packed and sent afterwards, with its stock leaving once.
        await ReceiveAsync(brand, dal, 3);
        await StatusAsync(brand, id, "packed");
        await StatusAsync(brand, id, "out_for_delivery");
        await AssertNumbersAsync(brand, dal, 0, 0, 0);
    }

    [IntegrationFact]
    public async Task WhatWasOnItKeepsItsPriceAndWhatIsAddedCostsTodaysPrice()
    {
        var brand = await factory.CreateBrandAsync("items-price");
        var honey = await SizeAsync(brand, "Forest honey", "500 g");
        var dal = await SizeAsync(brand, "Black dal", null);
        await SqlAsync("update public.products set tax_rate_percent = 5, price_includes_tax = true where id = @id", honey);
        var asha = await brand.CreateCustomerAsync("Asha");
        var id = (await brand.Client.PostExpectingAsync(Orders, new
        {
            customerId = asha, status = "confirmed", targetDeliveryDate = Today.AddDays(1), discountPercent = 10, deliveryFee = 40,
            lines = new[] { new { productId = honey, quantityOrdered = 2 } },
        }, HttpStatusCode.Created)).Id();
        await SqlAsync("update public.products set unit_price = 150, tax_rate_percent = 12 where id = @id", honey);

        // Two at 100 stay at 100, one at 100 is added, all with the order's 10% off, and the delivery charge stays.
        var order = await GetAsync(brand, id);
        Assert.Equal(220m, Money(order, "totalAmount"));
        var changed = await ChangeAsync(brand, order, 400, Keep(order, 0, 3), Add(dal, 1));
        Assert.Equal((400m, 40m, 40m), (Money(changed, "totalAmount"), Money(changed, "deliveryFee"), Money(changed, "discountAmount")));

        // The same size again is a line of its own at today's price.
        order = await GetAsync(brand, id);
        changed = await ChangeAsync(brand, order, 535, Keep(order, 0, 3), Keep(order, 1, 1), Add(honey, 1));
        Assert.Equal(535m, Money(changed, "totalAmount"));

        // Someone typed a price, a discount and a charge.
        order = await GetAsync(brand, id);
        Assert.Equal([5m, 0m, 12m], order.GetProperty("lines").EnumerateArray().Select(l => Money(l, "taxRatePercent")));
        changed = await ChangeWithAsync(brand, order, 85.50m, new() { ["discountPercent"] = 5, ["deliveryFee"] = 0 }, Keep(order, 0, 1, 90));
        Assert.Equal((85.50m, 0m), (Money(changed, "totalAmount"), Money(changed, "deliveryFee")));
        order = await GetAsync(brand, id);
        Assert.Equal(["items", "delivery_charge", "discount"],
            order.GetProperty("history")[0].GetProperty("detail").GetProperty("fields").EnumerateArray().Select(f => f.GetString()));
        Assert.Equal(order.GetProperty("totalAmount").GetDecimal(), await IntegrationDatabase.ScalarAsync<decimal>(
            "select sum(line_total) from public.sales_order_lines where sales_order_id = @id", id));

        // The total moved since they looked.
        await SqlAsync("update public.products set unit_price = 200 where id = @id", dal);
        var refused = await SendAsync(brand, order, HttpStatusCode.Conflict, new() { ["expectedTotal"] = 180.5m }, Keep(order, 0, 1), Add(dal, 1));
        Assert.Equal(("total_changed", 275.50m), (refused.Text("code"), Money(refused, "total")));
        Assert.Equal(85.50m, Money(await GetAsync(brand, id), "totalAmount"));
    }

    [IntegrationFact]
    public async Task AnOrderCanBecomeFreeAndStopBeingFree()
    {
        var brand = await factory.CreateBrandAsync("items-free");
        var honey = await SizeAsync(brand, "Forest honey", "500 g");
        var id = (await brand.Client.PostExpectingAsync(Orders, new
        {
            customerId = await brand.CreateCustomerAsync("Asha"), status = "confirmed", targetDeliveryDate = Today.AddDays(1), paymentMethod = "later",
            lines = new[] { new { productId = honey, quantityOrdered = 1 } },
        }, HttpStatusCode.Created)).Id();

        var order = await GetAsync(brand, id);
        var free = await ChangeWithAsync(brand, order, 0, new() { ["discountPercent"] = 100 }, Keep(order, 0, 1));
        Assert.Equal("paid", free.Text("paymentStatus"));
        order = await GetAsync(brand, id);
        var due = await ChangeWithAsync(brand, order, 200, new() { ["discountPercent"] = 0 }, Keep(order, 0, 2));
        Assert.Equal(("pending", 200m), (due.Text("paymentStatus"), Money(due, "totalAmount")));
    }

    [IntegrationFact]
    public async Task ACouponFollowsTheItemsAndComesOffWhenItNoLongerFits()
    {
        var shop = await factory.ShopAsync("items-coupon");
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.storefront_coupons (organization_id, code, percent, max_discount, min_amount, publish_shiso, publish_branded, max_uses)
            values (@id, 'FRESH10', 10, 45, 300, true, true, 1)
            """, ("id", shop.Brand.OrganizationId));
        var who = await factory.ShopperAsync();
        var id = (await who.Client.PostExpectingAsync(
            "/api/v1/app/checkout", Checkout(shop, who, 4, "cod", Guid.NewGuid(), "FRESH10"), HttpStatusCode.Created)).GetProperty("orderId").GetGuid();
        await IntegrationDatabase.ExecuteAsync("update public.storefront_coupons set ends_on = @day where organization_id = @id",
            ("day", Today.AddDays(-1)), ("id", shop.Brand.OrganizationId));

        var order = await GetAsync(shop.Brand, id);
        Assert.Equal(360m, Money(order, "totalAmount"));
        var coupon = Change(order).GetProperty("coupon");
        Assert.Equal(("FRESH10", 10, 45m, 300m), (coupon.Text("code"), coupon.GetProperty("percent").GetInt32(), Money(coupon, "maxDiscount"), Money(coupon, "minAmount")));
        await SendAsync(shop.Brand, order, HttpStatusCode.BadRequest, new() { ["discountPercent"] = 5 }, Keep(order, 0, 4));

        // Five are 500, and 10% stops at 45.
        await ChangeAsync(shop.Brand, order, 455, Keep(order, 0, 5));
        Assert.Equal(45m, await IntegrationDatabase.ScalarAsync<decimal>("select discount_amount from public.storefront_coupon_redemptions where sales_order_id = @id", id));

        // Two are under its minimum, so it comes off and they can use it again.
        order = await GetAsync(shop.Brand, id);
        await ChangeAsync(shop.Brand, order, 200, Keep(order, 0, 2));
        order = await GetAsync(shop.Brand, id);
        Assert.Equal(JsonValueKind.Null, Change(order).GetProperty("coupon").ValueKind);
        Assert.Equal("FRESH10", order.GetProperty("history")[0].GetProperty("detail").Text("coupon_off"));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>("select count(*) from public.storefront_coupon_redemptions where sales_order_id = @id", id));
        // The shopper sees what the brand changed.
        var theirs = await who.Client.GetExpectingOkAsync($"/api/v1/app/orders/{id}?scope=shiso");
        Assert.Equal(200m, Money(theirs, "total"));
    }

    [IntegrationFact]
    public async Task ACouponForChosenProductsFollowsThoseOnly()
    {
        var shop = await factory.ShopAsync("items-coupon-products");
        var dal = await SizeAsync(shop.Brand, "Black dal", null);
        await IntegrationDatabase.ExecuteAsync("""
            with code as (
                insert into public.storefront_coupons (organization_id, code, percent, min_amount, publish_shiso, publish_branded, applies_to)
                values (@id, 'HONEY10', 10, 300, true, true, 'only')
                returning id
            )
            insert into public.storefront_coupon_products (coupon_id, organization_id, group_id)
            select code.id, @id, p.group_id from code, public.products p where p.id = @honey
            """, ("id", shop.Brand.OrganizationId), ("honey", shop.ProductId));
        var who = await factory.ShopperAsync();
        var id = (await who.Client.PostExpectingAsync(
            "/api/v1/app/checkout", Checkout(shop, who, 4, "cod", Guid.NewGuid(), "HONEY10"), HttpStatusCode.Created)).GetProperty("orderId").GetGuid();

        var order = await GetAsync(shop.Brand, id);
        Assert.Equal(360m, Money(order, "totalAmount"));
        var coupon = Change(order).GetProperty("coupon");
        Assert.Equal("only", coupon.Text("appliesTo"));
        Assert.Equal(shop.ProductId, Assert.Single(coupon.GetProperty("productIds").EnumerateArray()).GetGuid());

        // Dal is 100 each and never discounted: 10% comes off the 400 of honey.
        await ChangeAsync(shop.Brand, order, 560, Keep(order, 0, 4), Add(dal, 2));
        order = await GetAsync(shop.Brand, id);
        Assert.Equal([10m, 0m], order.GetProperty("lines").EnumerateArray().Select(l => Money(l, "discountPercent")));

        // One honey and two dal are 300, which is enough, because the whole order counts.
        await ChangeAsync(shop.Brand, order, 290, Keep(order, 0, 1), Keep(order, 1, 2));
        Assert.Equal(10m, await IntegrationDatabase.ScalarAsync<decimal>("select discount_amount from public.storefront_coupon_redemptions where sales_order_id = @id", id));

        // Without honey there's nothing for it to work on.
        order = await GetAsync(shop.Brand, id);
        await ChangeAsync(shop.Brand, order, 500, Keep(order, 1, 5));
        order = await GetAsync(shop.Brand, id);
        Assert.Equal(JsonValueKind.Null, Change(order).GetProperty("coupon").ValueKind);
        Assert.Equal("HONEY10", order.GetProperty("history")[0].GetProperty("detail").Text("coupon_off"));
    }

    [IntegrationFact]
    public async Task AnOfferGrowsShrinksAndComesOffWithTheItems()
    {
        var shop = await factory.ShopAsync("items-offer");
        var dal = await SizeAsync(shop.Brand, "Black dal", null);
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.storefront_coupons (organization_id, percent, publish_shiso, publish_branded, buy_quantity, get_quantity, get_from, max_uses)
            values (@id, 100, true, true, 2, 1, 'same', 1)
            """, ("id", shop.Brand.OrganizationId));
        var who = await factory.ShopperAsync();
        var id = (await who.Client.PostExpectingAsync(
            "/api/v1/app/checkout", Checkout(shop, who, 3, "cod", Guid.NewGuid()), HttpStatusCode.Created)).GetProperty("orderId").GetGuid();
        // They already have it, so its last day and its limit don't take it away.
        await IntegrationDatabase.ExecuteAsync("update public.storefront_coupons set ends_on = @day where organization_id = @id",
            ("day", Today.AddDays(-1)), ("id", shop.Brand.OrganizationId));

        async Task<decimal> UsedAsync() => await IntegrationDatabase.ScalarAsync<decimal>(
            "select coalesce(sum(discount_amount), 0) from public.storefront_coupon_redemptions where sales_order_id = @id", id);

        var order = await GetAsync(shop.Brand, id);
        Assert.Equal((200m, 100m), (Money(order, "totalAmount"), await UsedAsync()));
        var coupon = Change(order).GetProperty("coupon");
        Assert.Equal((JsonValueKind.Null, "Buy 2, get 1 free", JsonValueKind.Null, 2, 1, 100, "same"),
            (coupon.GetProperty("code").ValueKind, coupon.Text("offer"), coupon.GetProperty("percent").ValueKind, coupon.GetProperty("buyGet").GetProperty("buyQuantity").GetInt32(),
             coupon.GetProperty("buyGet").GetProperty("getQuantity").GetInt32(), coupon.GetProperty("buyGet").GetProperty("percent").GetInt32(), coupon.GetProperty("buyGet").Text("getFrom")));
        await SendAsync(shop.Brand, order, HttpStatusCode.BadRequest, new() { ["discountPercent"] = 5 }, Keep(order, 0, 3));

        // Six get two free, and a dal at 100 counts too: 7 is still two.
        await ChangeAsync(shop.Brand, order, 400, Keep(order, 0, 6));
        Assert.Equal(200m, await UsedAsync());
        order = await GetAsync(shop.Brand, id);
        await ChangeAsync(shop.Brand, order, 500, Keep(order, 0, 6), Add(dal, 1));
        Assert.Equal(200m, await UsedAsync());

        // Three get one.
        order = await GetAsync(shop.Brand, id);
        await ChangeAsync(shop.Brand, order, 200, Keep(order, 0, 3));
        Assert.Equal(100m, await UsedAsync());

        // Two get nothing, so it comes off and says which one it was.
        order = await GetAsync(shop.Brand, id);
        await ChangeAsync(shop.Brand, order, 200, Keep(order, 0, 2));
        Assert.Equal(0m, await UsedAsync());
        order = await GetAsync(shop.Brand, id);
        Assert.Equal(JsonValueKind.Null, Change(order).GetProperty("coupon").ValueKind);
        Assert.Equal("Buy 2, get 1 free", order.GetProperty("history")[0].GetProperty("detail").Text("coupon_off"));
        Assert.Equal(0m, Money(order.GetProperty("lines")[0], "discountPercent"));
    }

    [IntegrationFact]
    public async Task ASetAndAnAutomaticAmountFollowTheItems()
    {
        var shop = await factory.ShopAsync("items-set");
        var dal = await SizeAsync(shop.Brand, "Black dal", null);
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.storefront_coupons (organization_id, amount, min_amount, publish_shiso, publish_branded, buy_quantity, set_takes)
            values (@id, 250, null, true, true, 3, 'costliest'), (@id, 30, 200, true, true, null, null)
            """, ("id", shop.Brand.OrganizationId));
        var who = await factory.ShopperAsync();
        async Task<Guid> PlacedAsync(int quantity) => (await who.Client.PostExpectingAsync(
            "/api/v1/app/checkout", Checkout(shop, who, quantity, "cod", Guid.NewGuid()), HttpStatusCode.Created)).GetProperty("orderId").GetGuid();
        async Task<decimal> UsedAsync(Guid id) => await IntegrationDatabase.ScalarAsync<decimal>(
            "select coalesce(sum(discount_amount), 0) from public.storefront_coupon_redemptions where sales_order_id = @id", id);

        // Three honeys at 100 are 250 together.
        var three = await PlacedAsync(3);
        var order = await GetAsync(shop.Brand, three);
        var coupon = Change(order).GetProperty("coupon");
        Assert.Equal((250m, "Any 3 for ₹250", JsonValueKind.Null, JsonValueKind.Null), (Money(order, "totalAmount"), coupon.Text("offer"), coupon.GetProperty("amount").ValueKind, coupon.GetProperty("buyGet").ValueKind));
        var set = coupon.GetProperty("set");
        Assert.Equal((3, 250m, "costliest", JsonValueKind.Null),
            (set.GetProperty("quantity").GetInt32(), Money(set, "price"), set.Text("takes"), set.GetProperty("maxPerOrder").ValueKind));
        // Six make two sets, a dal is a seventh at full price, and two are none.
        await ChangeAsync(shop.Brand, order, 600, Keep(order, 0, 6), Add(dal, 1));
        Assert.Equal(100m, await UsedAsync(three));
        order = await GetAsync(shop.Brand, three);
        await SendAsync(shop.Brand, order, HttpStatusCode.OK, [], Keep(order, 0, 2));
        order = await GetAsync(shop.Brand, three);
        Assert.Equal((200m, 0m, "Any 3 for ₹250"), (Money(order, "totalAmount"), await UsedAsync(three), order.GetProperty("history")[0].GetProperty("detail").Text("coupon_off")));

        // Two are exactly the 200 the other one needs, and one is less.
        var two = await PlacedAsync(2);
        order = await GetAsync(shop.Brand, two);
        Assert.Equal((170m, "₹30 off"), (Money(order, "totalAmount"), Change(order).GetProperty("coupon").Text("offer")));
        await ChangeAsync(shop.Brand, order, 100, Keep(order, 0, 1));
        Assert.Equal(0m, await UsedAsync(two));
    }

    [IntegrationFact]
    public async Task AFreeGiftStaysWhileTheyBuyEnough()
    {
        var shop = await factory.ShopAsync("items-gift");
        var brand = shop.Brand;
        var dal = await SizeAsync(brand, "Black dal", null);
        var ghee = await SizeAsync(brand, "Ghee", "100 g");
        await ReceiveAsync(brand, ghee, 5);
        await SqlAsync("update public.products set unit_price = 150 where id = @id", ghee);
        await brand.Client.PostExpectingAsync(
            "/api/v1/storefront/coupons", new { kind = "gift", minAmount = 300, gift = new { sizeIds = new[] { ghee } }, publishShiso = true }, HttpStatusCode.NoContent);
        var who = await factory.ShopperAsync();
        async Task<Guid> PlacedAsync() => (await who.Client.PostExpectingAsync(
            "/api/v1/app/checkout", Checkout(shop, who, 4, "cod", Guid.NewGuid()), HttpStatusCode.Created)).GetProperty("orderId").GetGuid();
        async Task<decimal> UsedAsync(Guid id) => await IntegrationDatabase.ScalarAsync<decimal>(
            "select coalesce(sum(discount_amount), 0) from public.storefront_coupon_redemptions where sales_order_id = @id", id);

        // Four honeys at 100, and the gift.
        var id = await PlacedAsync();
        var order = await GetAsync(brand, id);
        Assert.Equal((400m, 150m, "Free gift"), (Money(order, "totalAmount"), await UsedAsync(id), Change(order).GetProperty("coupon").Text("offer")));
        await AssertNumbersAsync(brand, ghee, 5, 1, 4);

        // It can only stay as it is or come off.
        await SendAsync(brand, order, HttpStatusCode.BadRequest, [], Keep(order, 0, 4), Keep(order, 1, 2));
        await SendAsync(brand, order, HttpStatusCode.BadRequest, [], Keep(order, 0, 4), Keep(order, 1, 1, 10m));
        await SendAsync(brand, order, HttpStatusCode.BadRequest, [], Keep(order, 1, 1));

        // 300 is exactly enough, whatever else changes. A dal that's added isn't free.
        await ChangeAsync(brand, order, 300, Keep(order, 0, 2), Keep(order, 1, 1), Add(dal, 1));
        order = await GetAsync(brand, id);
        Assert.Equal([(0m, false), (100m, true), (0m, false)], order.GetProperty("lines").EnumerateArray().Select(l => (Money(l, "discountPercent"), l.GetProperty("isGift").GetBoolean())));
        Assert.Equal(150m, await UsedAsync(id));

        // The coupon is something else now. This order still has its gift.
        await SqlAsync("""
            update public.storefront_coupons set get_from = null, percent = 10 where organization_id = @id
            """, brand.OrganizationId);
        await ChangeAsync(brand, order, 400, Keep(order, 0, 3), Keep(order, 1, 1), Keep(order, 2, 1));
        Assert.Equal(150m, await UsedAsync(id));

        // 200 isn't enough, so the gift goes back on the shelf even though the page still sent it.
        order = await GetAsync(brand, id);
        await ChangeAsync(brand, order, 200, Keep(order, 0, 1), Keep(order, 1, 1), Keep(order, 2, 1));
        order = await GetAsync(brand, id);
        Assert.Equal((2, 200m, 0m, "Free gift", JsonValueKind.Null),
            (order.GetProperty("lines").GetArrayLength(), Money(order, "totalAmount"), await UsedAsync(id),
             order.GetProperty("history")[0].GetProperty("detail").Text("coupon_off"), Change(order).GetProperty("coupon").ValueKind));
        await AssertNumbersAsync(brand, ghee, 5, 0, 5);

        // Staff can take it off too, and then whoever had it can use the offer again.
        await SqlAsync("update public.storefront_coupons set get_from = 'gift', percent = 100 where organization_id = @id", brand.OrganizationId);
        id = await PlacedAsync();
        order = await GetAsync(brand, id);
        await ChangeAsync(brand, order, 400, Keep(order, 0, 4));
        Assert.Equal((1, 0m), ((await GetAsync(brand, id)).GetProperty("lines").GetArrayLength(), await UsedAsync(id)));
    }

    [IntegrationFact]
    public async Task ItSaysWhyAnOrderCantChange()
    {
        var shop = await factory.ShopAsync("items-locked");
        var brand = shop.Brand;
        var asha = await brand.CreateCustomerAsync("Asha");

        async Task<Guid> PlacedAsync() => (await OrderAsync(brand, asha, (shop.ProductId, 2))).Id();
        async Task LockedAsync(Guid id, string reason)
        {
            var order = await GetAsync(brand, id);
            Assert.Equal((false, reason), (Change(order).GetProperty("canChange").GetBoolean(), Change(order).Text("locked")));
            var refused = await SendAsync(brand, order, HttpStatusCode.Conflict, [], Keep(order, 0, 1));
            Assert.Equal(("items_locked", reason), (refused.Text("code"), refused.Text("reason")));
            Assert.Equal(200m, Money(await GetAsync(brand, id), "totalAmount"));
        }

        var packed = await PlacedAsync();
        await StatusAsync(brand, packed, "packed");
        await LockedAsync(packed, "packed");
        await brand.Client.PostExpectingAsync($"{Orders}/{packed}/back", new { status = "packed" }, HttpStatusCode.OK);
        var open = await GetAsync(brand, packed);
        await ChangeAsync(brand, open, 100, Keep(open, 0, 1));

        var cancelled = await PlacedAsync();
        await brand.Client.PostExpectingAsync($"{Orders}/{cancelled}/cancel", new { reason = "No" }, HttpStatusCode.OK);
        await LockedAsync(cancelled, "step");

        var paid = await PlacedAsync();
        await brand.Client.PostExpectingAsync($"{Orders}/{paid}/payments", new { amount = 50, method = "cash" }, HttpStatusCode.OK);
        await LockedAsync(paid, "paid");
        // Packing it doesn't hide the reason that stays.
        await StatusAsync(brand, paid, "packed");
        await LockedAsync(paid, "paid");

        var linked = await PlacedAsync();
        var link = await brand.Client.PostExpectingAsync($"{Orders}/{linked}/payment-links", new { }, HttpStatusCode.Created);
        await LockedAsync(linked, "link");
        await brand.Client.PostExpectingAsync($"{Orders}/{linked}/payment-links/{link.Id()}/cancel", new { }, HttpStatusCode.OK);
        var free = await GetAsync(brand, linked);
        await ChangeAsync(brand, free, 300, Keep(free, 0, 3));

        foreach (var (channel, reason) in new[] { ("shopify", "shop"), ("woocommerce", "shop"), ("spreadsheet", "spreadsheet"), ("subscription", "subscription") })
        {
            var order = await PlacedAsync();
            await IntegrationDatabase.ExecuteAsync("update public.sales_orders set channel = @channel where id = @id", ("channel", channel), ("id", order));
            await LockedAsync(order, reason);
        }

        // Someone still choosing how to pay in the app.
        var who = await factory.ShopperAsync();
        var waiting = (await who.Client.PostExpectingAsync(
            "/api/v1/app/checkout", Checkout(shop, who, 2, "online", Guid.NewGuid()), HttpStatusCode.Created)).GetProperty("orderId").GetGuid();
        await LockedAsync(waiting, "step");
    }

    [IntegrationFact]
    public async Task OnlyThoseWhoMayEditOrdersCanAndNeverAnotherBrandsOrAFarms()
    {
        var brand = await factory.CreateBrandAsync("items-who");
        var honey = await SizeAsync(brand, "Forest honey", "500 g");
        var asha = await brand.CreateCustomerAsync("Asha");
        var id = (await OrderAsync(brand, asha, (honey, 2))).Id();
        var order = await GetAsync(brand, id);
        var body = Body(order, [], Keep(order, 0, 1));

        using var viewer = await factory.MemberAsync(brand, "orders", "view");
        Assert.False(Change(await viewer.GetExpectingOkAsync($"{Orders}/{id}")).GetProperty("canChange").GetBoolean());
        await viewer.SendExpectingAsync(HttpMethod.Patch, $"{Orders}/{id}/items", body, HttpStatusCode.Forbidden);
        using var editor = await factory.MemberAsync(brand, "orders", "edit");
        await editor.SendExpectingAsync(HttpMethod.Patch, $"{Orders}/{id}/items", body, HttpStatusCode.OK);

        var other = await factory.CreateBrandAsync("items-other");
        await other.Client.SendExpectingAsync(HttpMethod.Patch, $"{Orders}/{id}/items", body, HttpStatusCode.NotFound);
        var theirs = await SizeAsync(other, "Their jam", null);
        order = await GetAsync(brand, id);
        await SendAsync(brand, order, HttpStatusCode.BadRequest, [], Keep(order, 0, 1), Add(theirs, 1));
        var otherLine = (await GetAsync(other, (await OrderAsync(other, await other.CreateCustomerAsync(), (theirs, 1))).Id()));
        await SendAsync(brand, order, HttpStatusCode.BadRequest, [], Keep(otherLine, 0, 1));

        foreach (var (more, lines) in new (Dictionary<string, object?>, Dictionary<string, object?>[])[]
        {
            ([], []),
            ([], [Keep(order, 0, 0)]),
            ([], [Keep(order, 0, 1), Keep(order, 0, 1)]),
            ([], [Keep(order, 0, 1, -1)]),
            ([], [new() { ["quantity"] = 1 }]),
            (new() { ["discountPercent"] = 101 }, [Keep(order, 0, 1)]),
            (new() { ["deliveryFee"] = -1 }, [Keep(order, 0, 1)]),
        })
        {
            await SendAsync(brand, order, HttpStatusCode.BadRequest, more, lines);
        }

        var farm = await factory.CreateFarmAsync("items-farm");
        var product = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));
        var farmOrder = await GetAsync(farm, (await OrderAsync(farm, await farm.CreateCustomerAsync(), (product, 2))).Id());
        Assert.Equal(JsonValueKind.Null, farmOrder.GetProperty("itemsChange").ValueKind);
        await farm.Client.SendExpectingAsync(HttpMethod.Patch, $"{Orders}/{farmOrder.Id()}/items", new
        {
            version = "x", lines = new[] { new { lineId = farmOrder.GetProperty("lines")[0].Id(), quantity = 1 } },
        }, HttpStatusCode.Conflict);
    }

    [IntegrationFact]
    public async Task TwoPeopleCantChangeItOverEachOtherAndPressingTwiceSavesOnce()
    {
        var brand = await factory.CreateBrandAsync("items-two");
        var honey = await SizeAsync(brand, "Forest honey", "500 g");
        await ReceiveAsync(brand, honey, 20);
        var id = (await OrderAsync(brand, await brand.CreateCustomerAsync("Asha"), (honey, 2))).Id();
        var order = await GetAsync(brand, id);

        var answers = await Task.WhenAll(Enumerable.Range(3, 5).Select(async quantity =>
        {
            using var response = await brand.Client.PatchAsJsonAsync($"{Orders}/{id}/items", Body(order, [], Keep(order, 0, quantity)));
            return (response.StatusCode, Body: await response.Content.ReadFromJsonAsync<JsonElement>());
        }));
        Assert.Single(answers, a => a.StatusCode == HttpStatusCode.OK);
        Assert.All(answers.Where(a => a.StatusCode != HttpStatusCode.OK), a => Assert.Equal((HttpStatusCode.Conflict, "items_changed"), (a.StatusCode, a.Body.Text("code"))));

        order = await GetAsync(brand, id);
        var key = Guid.NewGuid().ToString();
        for (var i = 0; i < 2; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Patch, $"{Orders}/{id}/items");
            request.Headers.Add("Idempotency-Key", key);
            request.Content = JsonContent.Create(Body(order, [], Keep(order, 0, 9)));
            using var response = await brand.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        await AssertNumbersAsync(brand, honey, 20, 9, 11);
        Assert.Equal(2, (await GetAsync(brand, id)).GetProperty("history").EnumerateArray().Count(e => e.Text("kind") == "changed"));
    }

    [IntegrationFact]
    public async Task ALinkMadeWhileTheItemsChangeIsCalledOff()
    {
        var shop = await factory.ShopAsync("items-link");
        var brand = shop.Brand;
        var id = (await OrderAsync(brand, await brand.CreateCustomerAsync("Asha"), (shop.ProductId, 2))).Id();
        var order = await GetAsync(brand, id);
        factory.Razorpay.DuringNextLink(shop.KeyId, () => ChangeAsync(brand, order, 300, Keep(order, 0, 3)));

        var links = $"{Orders}/{id}/payment-links";
        await brand.Client.PostExpectingAsync(links, new { }, HttpStatusCode.Conflict);
        Assert.Equal("cancelled", Assert.Single(factory.Razorpay.LinksFor(id)).Status);
        Assert.Equal(0, (await brand.Client.GetExpectingOkAsync(links)).GetArrayLength());

        var link = await brand.Client.PostExpectingAsync(links, new { }, HttpStatusCode.Created);
        Assert.Equal(300m, Money(link, "amount"));
    }

    private static Dictionary<string, object?> Keep(JsonElement order, int line, int quantity, decimal? unitPrice = null) =>
        new() { ["lineId"] = order.GetProperty("lines")[line].Id(), ["quantity"] = quantity, ["unitPrice"] = unitPrice };

    private static Dictionary<string, object?> Add(Guid productId, int quantity) => new() { ["productId"] = productId, ["quantity"] = quantity };

    private static Dictionary<string, object?> Body(JsonElement order, Dictionary<string, object?> more, params Dictionary<string, object?>[] lines) =>
        new(more) { ["lines"] = lines, ["version"] = Change(order).Text("version") };

    private static Task<JsonElement> SendAsync(
        TestFarm brand, JsonElement order, HttpStatusCode expected, Dictionary<string, object?> more, params Dictionary<string, object?>[] lines) =>
        brand.Client.SendExpectingAsync(HttpMethod.Patch, $"{Orders}/{order.Id()}/items", Body(order, more, lines), expected);

    private static Task<JsonElement> ChangeAsync(TestFarm brand, JsonElement order, decimal total, params Dictionary<string, object?>[] lines) =>
        ChangeWithAsync(brand, order, total, [], lines);

    private static Task<JsonElement> ChangeWithAsync(
        TestFarm brand, JsonElement order, decimal total, Dictionary<string, object?> more, params Dictionary<string, object?>[] lines) =>
        SendAsync(brand, order, HttpStatusCode.OK, new(more) { ["expectedTotal"] = total }, lines);

    private static Task<JsonElement> GetAsync(TestFarm brand, Guid id) => brand.Client.GetExpectingOkAsync($"{Orders}/{id}");

    private static JsonElement Change(JsonElement order) => order.GetProperty("itemsChange");

    private static decimal Money(JsonElement item, string name) => item.GetProperty(name).GetDecimal();

    private static Task SqlAsync(string sql, Guid id) => IntegrationDatabase.ExecuteAsync(sql, ("id", id));
}
