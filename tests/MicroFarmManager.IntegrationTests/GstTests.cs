using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;

namespace MicroFarmManager.IntegrationTests;

/// <summary>What a brand says about GST, and what that does to its prices, its delivery charge and its bill numbers.</summary>
[Collection(ApiCollection.Name)]
public sealed class GstTests(ApiFactory factory)
{
    private const string Settings = "/api/v1/gst-settings";
    private const string Orders = "/api/v1/orders";
    private const string Telangana = "36ABCDE1234F1Z1";

    [IntegrationFact]
    public async Task TheSettingsAreSavedAndTheSampleBillsFollow()
    {
        var brand = await factory.CreateBrandAsync("gst-page");
        var page = await brand.Client.GetExpectingOkAsync(Settings);
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null, true, false),
            (page.GetProperty("gstType").ValueKind, page.GetProperty("gstNumber").ValueKind, page.GetProperty("isExample").GetBoolean(), page.GetProperty("hasShop").GetBoolean()));
        Assert.Equal(["registered/tax_invoice", "composition/bill_of_supply", "unregistered/receipt"],
            page.GetProperty("samples").EnumerateArray().Select(s => $"{s.Text("gstType")}/{s.Text("billType")}"));
        Assert.Equal((1, 1), (Next(page, "number"), Next(page, "lowest")));
        Assert.Matches("^[A-Z][A-Z0-9]{1,3}-[0-9]{4}-00001$", page.GetProperty("nextBill").Text("text"));
        var noNumber = await brand.Client.SendExpectingAsync(HttpMethod.Put, Settings, new { gstType = "registered" }, HttpStatusCode.BadRequest);
        Assert.Equal(["GstNumber"], noNumber.GetProperty("errors").EnumerateObject().Select(e => e.Name));

        await IntegrationDatabase.ExecuteAsync("""
            update public.facilities set pickup_latitude = 17.4, pickup_longitude = 78.4, pickup_label = 'Here' where organization_id = @id
            """, ("id", brand.OrganizationId));
        await ItemAsync(brand, "Forest honey", 450m, 5m);
        page = await SaveAsync(brand, new
        {
            gstType = "registered",
            gstNumber = " 36abcde1234f1z1 ",
            legalName = " Asha Foods Private Limited ",
            fssai = "10012022000123",
            usualTaxRatePercent = 5,
            address = new { line1 = "4 Market Road", line2 = "", city = "Hyderabad", state = "Telangana", postalCode = "500089" },
            nextBill = 42,
        });
        Assert.Equal(("registered", Telangana, "Asha Foods Private Limited", "10012022000123", 5m, false),
            (page.Text("gstType"), page.Text("gstNumber"), page.Text("legalName"), page.Text("fssai"), Money(page, "usualTaxRatePercent"), page.GetProperty("isExample").GetBoolean()));
        Assert.Equal(("4 Market Road", "Telangana"), (page.GetProperty("address").Text("line1"), page.GetProperty("address").Text("state")));
        Assert.Equal((42, 1), (Next(page, "number"), Next(page, "lowest")));
        Assert.Equal(["Forest honey"], page.GetProperty("samples")[0].GetProperty("lines").EnumerateArray().Select(l => l.Text("name")));
        Assert.Equal(1, await IntegrationDatabase.ScalarAsync<int>(
            "select count(*)::int from public.facilities where organization_id = @id and is_primary and pickup_latitude is null and pickup_label is null", brand.OrganizationId));
        Assert.Equal(("registered", "Telangana"), await OrganizationAsync(brand));

        // What isn't sent stays, and what is sent empty goes.
        page = await SaveAsync(brand, new { gstType = "registered", gstNumber = Telangana, legalName = "" });
        Assert.Equal((JsonValueKind.Null, "10012022000123", 5m, 42),
            (page.GetProperty("legalName").ValueKind, page.Text("fssai"), Money(page, "usualTaxRatePercent"), Next(page, "number")));

        // A slip can be put right until a bill has the number.
        Assert.Equal(40, Next(await SaveAsync(brand, new { gstType = "registered", gstNumber = Telangana, nextBill = 40 }), "number"));
        Assert.EndsWith("-00040", await IntegrationDatabase.ScalarAsync<string>(
            "select private.next_bill_number(@id, 'bill', private.brand_today(@id))", brand.OrganizationId), StringComparison.Ordinal);
        page = await brand.Client.GetExpectingOkAsync(Settings);
        Assert.Equal((41, 41), (Next(page, "number"), Next(page, "lowest")));

        foreach (var (field, body) in new (string, object)[]
        {
            ("GstType", new { }),
            ("GstType", new { gstType = "maybe" }),
            ("GstNumber", new { gstType = "registered" }),
            ("GstNumber", new { gstType = "composition", gstNumber = "36ABCDE1234F1Z" }),
            ("GstNumber", new { gstType = "registered", gstNumber = "36ABCDE1234F1Z5" }),
            ("GstNumber", new { gstType = "registered", gstNumber = "00ABCDE1234F1Z1" }),
            ("LegalName", new { gstType = "unregistered", legalName = new string('a', 151) }),
            ("Fssai", new { gstType = "unregistered", fssai = "12" }),
            ("UsualTaxRatePercent", new { gstType = "unregistered", usualTaxRatePercent = 101 }),
            ("NextBill", new { gstType = "unregistered", nextBill = 40 }),
            ("NextBill", new { gstType = "unregistered", nextBill = 100_000 }),
            ("Address.PostalCode", new { gstType = "unregistered", address = new { line1 = "4 Market Road", city = "Hyderabad", state = "Telangana" } }),
        })
        {
            var problem = await brand.Client.SendExpectingAsync(HttpMethod.Put, Settings, body, HttpStatusCode.BadRequest);
            Assert.Equal([field], problem.GetProperty("errors").EnumerateObject().Select(e => e.Name));
        }

        // A brand that isn't registered keeps the number it had, but it's on no bill.
        page = await SaveAsync(brand, new { gstType = "unregistered" });
        Assert.Equal(("unregistered", Telangana), (page.Text("gstType"), page.Text("gstNumber")));
    }

    [IntegrationFact]
    public async Task OnlyWhoRunsTheBrandSeesOrChangesThem()
    {
        var brand = await factory.CreateBrandAsync("gst-who");
        using var packer = await factory.MemberAsync(brand, "orders", "edit");
        await packer.SendExpectingAsync(HttpMethod.Get, Settings, null, HttpStatusCode.Forbidden);
        await packer.SendExpectingAsync(HttpMethod.Put, Settings, new { gstType = "unregistered" }, HttpStatusCode.Forbidden);
        using var nobody = factory.CreateClient();
        await nobody.SendExpectingAsync(HttpMethod.Get, Settings, null, HttpStatusCode.Unauthorized);
        Assert.Equal((null, null), await OrganizationAsync(brand));
    }

    [IntegrationFact]
    public async Task OnlyARegisteredBrandChargesGst()
    {
        var brand = await factory.CreateBrandAsync("gst-kinds");
        var asha = await brand.CreateCustomerAsync("Asha");
        var ghee = await ItemAsync(brand, "Ghee", 100m, 12m, inside: false);
        var honey = await ItemAsync(brand, "Forest honey", 105m, 5m);

        // Until the brand answers, everything is as it was.
        Assert.Equal((257m, 17m, 40m, 0m), await PlaceAsync(brand, asha, 40m, ghee, honey));
        await SaveAsync(brand, new { gstType = "registered", gstNumber = Telangana });
        // The customer pays the same. 112 of the 217 is at 12%, so that much of the 40 is too.
        Assert.Equal((257m, 20.13m, 40m, 3.13m), await PlaceAsync(brand, asha, 40m, ghee, honey));
        foreach (var body in new object[] { new { gstType = "composition", gstNumber = Telangana }, new { gstType = "unregistered" } })
        {
            await SaveAsync(brand, body);
            Assert.Equal((245m, 0m, 40m, 0m), await PlaceAsync(brand, asha, 40m, ghee, honey));
        }

        // The products kept their rates, for when they register again. New ones follow the brand's usual rate.
        Assert.Equal(17m, await IntegrationDatabase.ScalarAsync<decimal>("select sum(tax_rate_percent) from public.product_groups where organization_id = @id", brand.OrganizationId));
        await SaveAsync(brand, new { gstType = "registered", gstNumber = Telangana });
        Assert.Equal((257m, 20.13m, 40m, 3.13m), await PlaceAsync(brand, asha, 40m, ghee, honey));
    }

    [IntegrationFact]
    public async Task DeliveryGstFollowsTheItemsWhenTheyChangeOrComeBack()
    {
        var brand = await factory.CreateBrandAsync("gst-delivery");
        await SaveAsync(brand, new { gstType = "registered", gstNumber = Telangana });
        var asha = await brand.CreateCustomerAsync("Asha");
        var honey = await ItemAsync(brand, "Forest honey", 300m, 5m);
        var soap = await ItemAsync(brand, "Soap", 100m, 18m);
        var placed = await brand.Client.PostExpectingAsync(Orders, Body(asha, 40m, honey, soap), HttpStatusCode.Created);
        Assert.Equal((440m, 40m, 2.96m), (Money(placed, "totalAmount"), Money(placed, "deliveryFee"), Money(placed, "deliveryTax")));
        Assert.Equal(["30.00 at 5", "10.00 at 18"], await ChargesAsync(placed.Id()));
        Assert.Equal(2, placed.GetProperty("lines").GetArrayLength());

        // Without the soap all of it is at 5%, and it's still one charge of 40.
        var order = await brand.Client.GetExpectingOkAsync($"{Orders}/{placed.Id()}");
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, $"{Orders}/{placed.Id()}/items", new
        {
            version = order.GetProperty("itemsChange").Text("version"),
            expectedTotal = 340,
            lines = new[] { new { lineId = order.GetProperty("lines").EnumerateArray().Single(l => Money(l, "unitPrice") == 300m).Id(), quantity = 1 } },
        }, HttpStatusCode.OK);
        Assert.Equal(["40.00 at 5"], await ChargesAsync(placed.Id()));

        // Both parts of the charge can be given back, each with its own GST.
        var paid = await brand.Client.PostExpectingAsync(Orders, Body(asha, 40m, honey, soap, "by_hand"), HttpStatusCode.Created);
        var quote = await brand.Client.PostExpectingAsync($"{Orders}/{paid.Id()}/refunds/quote", new { }, HttpStatusCode.OK);
        var charge = quote.GetProperty("lines").EnumerateArray().Where(l => l.Text("kind") == "delivery_fee").Select(l => new { lineId = l.GetProperty("lineId").GetGuid(), quantity = 1 }).ToArray();
        Assert.Equal(2, charge.Length);
        quote = await brand.Client.PostExpectingAsync($"{Orders}/{paid.Id()}/refunds/quote", new { lines = charge }, HttpStatusCode.OK);
        Assert.Equal(40m, Money(quote, "suggested"));
        await brand.Client.PostExpectingAsync($"{Orders}/{paid.Id()}/refunds", new
        {
            lines = charge, reason = "quality", handMethod = "cash", version = quote.Text("version"), expectedAmount = 40, cancelsOrder = false,
        }, HttpStatusCode.OK);
        Assert.Equal(2.96m, await IntegrationDatabase.ScalarAsync<decimal>("select sum(tax_amount) from public.order_refund_items where organization_id = @id", brand.OrganizationId));
        order = await brand.Client.GetExpectingOkAsync($"{Orders}/{paid.Id()}");
        Assert.Equal((400m, 40m), (Money(order, "totalAmount") - Money(order, "reducedAmount"), Money(order, "refundedAmount")));
    }

    [IntegrationFact]
    public async Task AnAppOrderKnowsItsStateAndWarnsWhereTheBrandMayNotSell()
    {
        var shop = await factory.ShopAsync("gst-state");
        var asha = await factory.ShopperAsync();
        await IntegrationDatabase.ExecuteAsync("""
            update public.facilities set address_line1 = '4 Market Road', city = 'Hyderabad', state_province = 'TS', postal_code = '500089', country = 'IN' where organization_id = @id
            """, ("id", shop.Brand.OrganizationId));
        var id = (await asha.Client.PostExpectingAsync("/api/v1/app/checkout", Checkout(shop, asha, 1, "cod", Guid.NewGuid()), HttpStatusCode.Created)).GetProperty("orderId").GetGuid();

        async Task<JsonElement> OrderAsync() => await shop.Brand.Client.GetExpectingOkAsync($"{Orders}/{id}");
        var order = await OrderAsync();
        Assert.Equal(("Karnataka", JsonValueKind.Null), (order.Text("deliveryStateProvince"), order.GetProperty("otherState").ValueKind));

        await SaveAsync(shop.Brand, new { gstType = "registered", gstNumber = Telangana });
        Assert.Equal(JsonValueKind.Null, (await OrderAsync()).GetProperty("otherState").ValueKind);
        await SaveAsync(shop.Brand, new { gstType = "unregistered" });
        Assert.Equal(("unregistered", "Telangana"), await OrganizationAsync(shop.Brand));
        var warned = (await OrderAsync()).GetProperty("otherState");
        Assert.Equal(("unregistered", "Telangana", "Karnataka"), (warned.Text("gstType"), warned.Text("from"), warned.Text("to")));

        // It never stops the order, and there's nothing to say once it's there.
        await ReceiveAsync(shop.Brand, shop.ProductId, 5);
        foreach (var step in new[] { "packed", "out_for_delivery", "delivered" })
        {
            await StatusAsync(shop.Brand, id, step);
        }

        Assert.Equal(JsonValueKind.Null, (await OrderAsync()).GetProperty("otherState").ValueKind);
    }

    [IntegrationFact]
    public async Task ProductsNobodyGaveARateCanBeFoundAndGivenOne()
    {
        var brand = await factory.CreateBrandAsync("gst-check");
        await SaveAsync(brand, new { gstType = "registered", gstNumber = Telangana });
        await ItemAsync(brand, "Forest honey", 300m, 5m);
        await SizeAsync(brand, "Rice", null);
        await SizeAsync(brand, "Dal", null);

        Assert.Equal(2, (await brand.Client.GetExpectingOkAsync(Settings)).GetProperty("productsWithoutRate").GetInt32());
        var list = await brand.Client.GetExpectingOkAsync("/api/v1/product-groups?needsTaxRate=true");
        Assert.Equal((2, "Dal,Rice"), (list.GetProperty("total").GetInt32(), string.Join(',', list.GetProperty("items").EnumerateArray().Select(p => p.Text("name")))));

        // No GST is an answer too.
        await brand.Client.PostExpectingAsync("/api/v1/product-groups/changes", new { changes = new[] { new { ids = new[] { list.GetProperty("items")[0].Id() }, taxRatePercent = 0 } } }, HttpStatusCode.OK);
        list = await brand.Client.GetExpectingOkAsync("/api/v1/product-groups?needsTaxRate=true");
        Assert.Equal("Rice", Assert.Single(list.GetProperty("items").EnumerateArray()).Text("name"));

        // A usual rate answers for the rest.
        Assert.Equal(0, (await SaveAsync(brand, new { gstType = "registered", gstNumber = Telangana, usualTaxRatePercent = 5 })).GetProperty("productsWithoutRate").GetInt32());
        Assert.Equal(0, (await brand.Client.GetExpectingOkAsync("/api/v1/product-groups?needsTaxRate=true")).GetProperty("total").GetInt32());
    }

    private static Task<JsonElement> SaveAsync(TestFarm brand, object body) =>
        brand.Client.SendExpectingAsync(HttpMethod.Put, Settings, body, HttpStatusCode.OK);

    private static async Task<(string?, string?)> OrganizationAsync(TestFarm brand)
    {
        var brandNow = await brand.Client.GetExpectingOkAsync("/api/v1/organization");
        return (brandNow.GetProperty("gstType").GetString(), brandNow.GetProperty("homeState").GetString());
    }

    /// <summary>A product with its own rate, as the product page saves it.</summary>
    private static async Task<Guid> ItemAsync(TestFarm brand, string name, decimal price, decimal rate, bool inside = true)
    {
        var id = await SizeAsync(brand, name, null);
        await IntegrationDatabase.ExecuteAsync("""
            update public.product_groups set tax_rate_percent = @rate where id = (select group_id from public.products where id = @id);
            update public.products set unit_price = @price, price_includes_tax = @inside where id = @id;
            """, ("id", id), ("price", price), ("rate", rate), ("inside", inside));
        return id;
    }

    private static object Body(Guid customerId, decimal fee, Guid first, Guid second, string method = "later") => new
    {
        customerId,
        status = "confirmed",
        targetDeliveryDate = Today.AddDays(1),
        deliveryFee = fee,
        paymentMethod = method,
        paidBy = method == "by_hand" ? "cash" : null,
        lines = new[] { new { productId = first, quantityOrdered = 1 }, new { productId = second, quantityOrdered = 1 } },
    };

    private static async Task<(decimal Total, decimal Tax, decimal Fee, decimal FeeTax)> PlaceAsync(TestFarm brand, Guid customerId, decimal fee, Guid first, Guid second)
    {
        var order = await brand.Client.PostExpectingAsync(Orders, Body(customerId, fee, first, second), HttpStatusCode.Created);
        return (Money(order, "totalAmount"), Money(order, "taxAmount"), Money(order, "deliveryFee"), Money(order, "deliveryTax"));
    }

    private static async Task<string[]> ChargesAsync(Guid orderId) => (await IntegrationDatabase.ScalarAsync<string>("""
        select string_agg(line_total || ' at ' || trim_scale(tax_rate_percent), ',' order by tax_rate_percent)
        from public.sales_order_lines where sales_order_id = @id and line_kind = 'delivery_fee'
        """, orderId)).Split(',');

    private static int Next(JsonElement page, string part) => page.GetProperty("nextBill").GetProperty(part).GetInt32();

    private static decimal Money(JsonElement element, string property) => element.GetProperty(property).GetDecimal();
}
