using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;

namespace MicroFarmManager.IntegrationTests;

/// <summary>Adding an order by hand: finding who it's for and what to sell, and saving it with its charges and payment.</summary>
[Collection(ApiCollection.Name)]
public sealed class OrderNewTests(ApiFactory factory)
{
    private const string Orders = "/api/v1/orders";
    private const string Customers = $"{Orders}/customers";

    [IntegrationFact]
    public async Task CustomersAreFoundByNameOrPhoneAndTheLastToOrderComesFirst()
    {
        var brand = await factory.CreateBrandAsync("new-customers");
        var honey = await SizeAsync(brand, "Forest honey", "500 g");
        var asha = await AddAsync(brand, new { name = "Asha Rao", phone = "+919845012345", customerType = "direct_consumer", currency = "INR", deliveryCountry = "IN" });
        var bala = await AddAsync(brand, new
        {
            name = "Bala K", phone = "98450 67890", currency = "INR", deliveryCountry = "IN", standardDiscountPercent = 10,
            deliveryAddressLine1 = "12 Lake Road", deliveryCity = "Hyderabad", deliveryStateProvince = "Telangana", deliveryPostalCode = "500001",
        });
        var chitra = await AddAsync(brand, new { name = "Chitra", currency = "INR", deliveryCountry = "IN" });
        await OrderAsync(brand, chitra, (honey, 1));
        await OrderAsync(brand, bala, (honey, 1));

        var all = await brand.Client.GetExpectingOkAsync(Customers);
        Assert.Equal([bala, chitra, asha], Ids(all));
        Assert.Equal((1, 10m), (all[0].GetProperty("orders").GetInt32(), all[0].GetProperty("discountPercent").GetDecimal()));
        Assert.Equal(("12 Lake Road", "Hyderabad", "Telangana", "500001"),
            (all[0].Text("addressLine1"), all[0].Text("city"), all[0].Text("stateProvince"), all[0].Text("postalCode")));
        Assert.Equal(JsonValueKind.Null, all[2].GetProperty("addressLine1").ValueKind);
        Assert.Equal(JsonValueKind.Null, all[2].GetProperty("lastOrderAt").ValueKind);

        Assert.Equal([asha], Ids(await FindAsync(brand, "ASHA")));
        Assert.Equal([asha], Ids(await FindAsync(brand, "9845012345")));
        Assert.Equal([bala], Ids(await FindAsync(brand, "+91 98450 67890")));
        Assert.Equal([bala, asha], Ids(await FindAsync(brand, "98450")));
        Assert.Empty(Ids(await FindAsync(brand, "%")));

        var other = await factory.CreateBrandAsync("new-customers-b");
        Assert.Empty(Ids(await other.Client.GetExpectingOkAsync(Customers)));
        using var counter = await factory.MemberAsync(brand, "inventory", "view");
        await counter.SendExpectingAsync(HttpMethod.Get, Customers, null, HttpStatusCode.Forbidden);
        await counter.SendExpectingAsync(HttpMethod.Get, $"{Orders}/products", null, HttpStatusCode.Forbidden);
    }

    [IntegrationFact]
    public async Task ProductsShowTodaysPriceAndWhatIsLeft()
    {
        var brand = await factory.CreateBrandAsync("new-products");
        var honey = await SizeAsync(brand, "Forest honey", "500 g");
        var dal = await SizeAsync(brand, "Black dal", null);
        await ReceiveAsync(brand, honey, 5);
        await OrderAsync(brand, await brand.CreateCustomerAsync(), (honey, 2));
        await IntegrationDatabase.ExecuteAsync(
            "update public.products set sale_price = 80, sale_starts_on = @today, sale_ends_on = @today, barcode = '8901234567890' where id = @id",
            ("today", Today), ("id", honey));
        var gone = await SizeAsync(brand, "Old jam", null);
        await IntegrationDatabase.ExecuteAsync("update public.products set is_active = false where id = @id", ("id", gone));

        var products = await brand.Client.GetExpectingOkAsync($"{Orders}/products");
        Assert.Equal(["Black dal", "Forest honey"], products.EnumerateArray().Select(p => p.Text("name")));
        var plain = products[0].GetProperty("sizes")[0];
        Assert.Equal((dal, JsonValueKind.Null, JsonValueKind.Null), (plain.GetProperty("productId").GetGuid(), plain.GetProperty("label").ValueKind, plain.GetProperty("toSell").ValueKind));
        var size = products[1].GetProperty("sizes")[0];
        Assert.Equal((honey, "500 g", "8901234567890", 3), (size.GetProperty("productId").GetGuid(), size.Text("label"), size.Text("barcode"), size.GetProperty("toSell").GetInt32()));
        Assert.Equal((100m, 80m), (size.GetProperty("unitPrice").GetDecimal(), size.GetProperty("priceToday").GetDecimal()));

        var other = await factory.CreateBrandAsync("new-products-b");
        Assert.Equal(0, (await other.Client.GetExpectingOkAsync($"{Orders}/products")).GetArrayLength());
    }

    [IntegrationFact]
    public async Task AnOrderIsSavedWithItsDeliveryChargeDiscountAndPayment()
    {
        var brand = await factory.CreateBrandAsync("new-order");
        var honey = await SizeAsync(brand, "Forest honey", "500 g");
        await IntegrationDatabase.ExecuteAsync("update public.products set tax_rate_percent = 5, price_includes_tax = true where id = @id", ("id", honey));
        await ReceiveAsync(brand, honey, 10);
        // Only a name and a number, as when someone calls.
        var asha = await AddAsync(brand, new { name = "Asha Rao", phone = "+919845012345", customerType = "direct_consumer", currency = "INR", deliveryCountry = "IN" });

        var paid = await PlaceAsync(brand, asha, honey, new() { ["deliveryFee"] = 40, ["discountPercent"] = 10, ["paymentMethod"] = "by_hand", ["paidBy"] = "upi", ["paymentReference"] = "4312", ["expectedTotal"] = 220 });
        Assert.Equal((220m, 40m, 20m), (Money(paid, "totalAmount"), Money(paid, "deliveryFee"), Money(paid, "discountAmount")));
        Assert.Equal(("paid", "by_hand", false), (paid.Text("paymentStatus"), paid.Text("paymentMethod"), paid.GetProperty("paymentFailed").GetBoolean()));
        Assert.Equal(1, paid.GetProperty("lines").GetArrayLength());
        await AssertNumbersAsync(brand, honey, 10, 2, 8);
        var saved = await brand.Client.GetExpectingOkAsync($"{Orders}/{paid.Id()}");
        Assert.Equal(("paid", "to_pack"), (saved.Text("paymentStatus"), saved.Text("step")));
        Assert.Equal(["paid", "placed"], saved.GetProperty("history").EnumerateArray().Select(e => e.Text("kind")).Order());
        var payments = await brand.Client.GetExpectingOkAsync($"{Orders}/{paid.Id()}/payments");
        Assert.Equal((220m, 0m), (Money(payments, "amountPaid"), Money(payments, "balanceDue")));
        Assert.Equal(("upi", "Ref 4312"), (payments.GetProperty("payments")[0].Text("method"), payments.GetProperty("payments")[0].Text("notes")));

        var later = await PlaceAsync(brand, asha, honey, new() { ["paymentMethod"] = "later" });
        Assert.Equal((200m, 0m, "pending", "later"), (Money(later, "totalAmount"), Money(later, "deliveryFee"), later.Text("paymentStatus"), later.Text("paymentMethod")));
        // A sample is free, so nothing is due.
        var sample = await PlaceAsync(brand, asha, honey, new() { ["discountPercent"] = 100, ["paymentMethod"] = "later" });
        Assert.Equal((0m, "paid"), (Money(sample, "totalAmount"), sample.Text("paymentStatus")));

        // A price that changed while they were typing is shown before anything is saved.
        await IntegrationDatabase.ExecuteAsync("update public.products set unit_price = 120 where id = @id", ("id", honey));
        var refused = await brand.Client.PostExpectingAsync(Orders, Body(asha, honey, new() { ["expectedTotal"] = 200, ["paymentMethod"] = "later" }), HttpStatusCode.Conflict);
        Assert.Equal(("total_changed", 240m), (refused.Text("code"), Money(refused, "total")));
        await AssertNumbersAsync(brand, honey, 10, 6, 4);

        foreach (var bad in new Dictionary<string, object?>[]
        {
            new() { ["deliveryFee"] = -1 }, new() { ["deliveryFee"] = 10.555 }, new() { ["discountPercent"] = 101 },
            new() { ["paymentMethod"] = "online" }, new() { ["paymentMethod"] = "by_hand" }, new() { ["paymentMethod"] = "by_hand", ["paidBy"] = "shells" },
            new() { ["paymentMethod"] = "by_hand", ["paidBy"] = "cash", ["status"] = "draft" },
        })
        {
            await brand.Client.PostExpectingAsync(Orders, Body(asha, honey, bad), HttpStatusCode.BadRequest);
        }
    }

    [IntegrationFact]
    public async Task PressingTwiceSavesOneOrderAndOnePayment()
    {
        var brand = await factory.CreateBrandAsync("new-twice");
        var honey = await SizeAsync(brand, "Forest honey", "500 g");
        var asha = await brand.CreateCustomerAsync("Asha");
        var key = Guid.NewGuid().ToString();
        var ids = new List<Guid>();
        for (var i = 0; i < 2; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Orders);
            request.Headers.Add("Idempotency-Key", key);
            request.Content = JsonContent.Create(Body(asha, honey, new() { ["paymentMethod"] = "by_hand", ["paidBy"] = "cash" }));
            using var response = await brand.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            ids.Add((await response.Content.ReadFromJsonAsync<JsonElement>()).Id());
        }

        Assert.Equal(ids[0], ids[1]);
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>("select count(*) from public.payments where organization_id = @id", brand.OrganizationId));
    }

    private static Dictionary<string, object?> Body(Guid customerId, Guid productId, Dictionary<string, object?> more)
    {
        var body = new Dictionary<string, object?>
        {
            ["customerId"] = customerId,
            ["status"] = "confirmed",
            ["targetDeliveryDate"] = Today.AddDays(1),
            ["lines"] = new[] { new { productId, quantityOrdered = 2 } },
        };
        foreach (var (name, value) in more)
        {
            body[name] = value;
        }

        return body;
    }

    private static Task<JsonElement> PlaceAsync(TestFarm brand, Guid customerId, Guid productId, Dictionary<string, object?> more) =>
        brand.Client.PostExpectingAsync(Orders, Body(customerId, productId, more), HttpStatusCode.Created);

    private static async Task<Guid> AddAsync(TestFarm brand, object customer) =>
        (await brand.Client.PostExpectingAsync("/api/v1/customers", customer, HttpStatusCode.Created)).Id();

    private static Task<JsonElement> FindAsync(TestFarm brand, string text) =>
        brand.Client.GetExpectingOkAsync($"{Customers}?q={Uri.EscapeDataString(text)}");

    private static IEnumerable<Guid> Ids(JsonElement items) => items.EnumerateArray().Select(i => i.Id());

    private static decimal Money(JsonElement item, string name) => item.GetProperty(name).GetDecimal();
}
