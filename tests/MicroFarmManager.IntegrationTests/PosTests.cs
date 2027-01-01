using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;
using static MicroFarmManager.IntegrationTests.Infrastructure.PosDesks;

namespace MicroFarmManager.IntegrationTests;

/// <summary>
/// Selling at a counter: that a sale is saved once and whole, its bill is right, and the device there can do nothing else.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class PosTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task AShopIsSetUpAndMakesItsFirstSale()
    {
        var brand = await factory.CreateBrandAsync("pos-first");
        await brand.Client.SendExpectingAsync(HttpMethod.Get, Settings, null, HttpStatusCode.Forbidden);
        await brand.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/organization/modules/pos", new { enabled = true }, HttpStatusCode.OK);
        var page = await brand.Client.GetExpectingOkAsync(Settings);
        Assert.Equal((10m, 5, 0), (Money(page, "sellerDiscountPercent"), page.GetProperty("lockAfterMinutes").GetInt32(), page.GetProperty("counters").GetArrayLength()));
        Assert.Equal(["gst_type", "shop_address", "staff", "counter"], Words(page, "missing"));

        await IntegrationDatabase.ExecuteAsync("""
            update public.facilities set address_line1 = '4 Market Road', city = 'Hyderabad', postal_code = '500089' where organization_id = @id
            """, ("id", brand.OrganizationId));
        await brand.Client.SendExpectingAsync(HttpMethod.Put, Settings, new { sellerDiscountPercent = 5, lockAfterMinutes = 3, gstType = "registered" }, HttpStatusCode.OK);
        await brand.Client.PostExpectingAsync($"{Settings}/counters", new { name = " Front counter " }, HttpStatusCode.OK);
        page = await brand.Client.PostExpectingAsync($"{Settings}/staff", new { name = "Asha", pin = "4826" }, HttpStatusCode.OK);
        Assert.Equal(["gstin"], Words(page, "missing"));
        await IntegrationDatabase.ExecuteAsync("update public.organizations set tax_id = @gstin where id = @id", ("id", brand.OrganizationId), ("gstin", Gstin));

        // The device shows a code, and asks until the owner has typed it.
        var (code, token) = await factory.PairAsync();
        using var device = factory.CreateClient(token);
        Assert.Equal("waiting", (await device.GetExpectingOkAsync($"{Pos}/pairings/current")).Text("state"));
        await device.SendExpectingAsync(HttpMethod.Get, $"{Pos}/start", null, HttpStatusCode.Unauthorized);
        var counter = page.GetProperty("counters")[0];
        Assert.Equal(("Front counter", "A", JsonValueKind.Null), (counter.Text("name"), counter.Text("letter"), counter.GetProperty("device").ValueKind));
        page = await brand.Client.PostExpectingAsync(
            $"{Settings}/counters/{counter.Id()}/device", new { code = $"{code[..3].ToLowerInvariant()} {code[3..]}" }, HttpStatusCode.OK);
        Assert.Equal("Android tablet", page.GetProperty("counters")[0].GetProperty("device").Text("name"));
        Assert.Empty(Words(page, "missing"));
        Assert.Equal("ready", (await device.GetExpectingOkAsync($"{Pos}/pairings/current")).Text("state"));

        var start = await device.GetExpectingOkAsync($"{Pos}/start");
        Assert.Equal(("Front counter", "INR", 5m, 3, "registered"),
            (start.Text("counter"), start.Text("currency"), Money(start, "sellerDiscountPercent"), start.GetProperty("lockAfterMinutes").GetInt32(), start.Text("gstType")));
        Assert.Equal(JsonValueKind.Null, start.GetProperty("upiId").ValueKind);
        var asha = Assert.Single(start.GetProperty("staff").EnumerateArray());
        Assert.Equal(["id", "kind", "name", "pinMark"], asha.EnumerateObject().Select(p => p.Name).Order());
        var bill = start.Text("nextBillNumber");
        Assert.Matches("^[A-Z][A-Z0-9]{1,3}A-[0-9]{4}-00001$", bill);

        var honey = await brand.ItemAsync("Forest honey", 450m, taxRate: 5m, size: "500 g", hsn: "0409");
        await ReceiveAsync(brand, honey, 10);
        var item = Assert.Single((await device.GetExpectingOkAsync($"{Pos}/products")).GetProperty("items").EnumerateArray());
        var size = Assert.Single(item.GetProperty("sizes").EnumerateArray());
        Assert.Equal(("Forest honey", "500 g", 450m, 5m, 10), (item.Text("name"), size.Text("size"), Money(size, "price"), Money(size, "taxRatePercent"), size.GetProperty("left").GetInt32()));

        var unlock = await device.PostExpectingAsync($"{Pos}/unlock", new { staffId = asha.Id(), pin = "4826" }, HttpStatusCode.OK);
        var saleId = Guid.NewGuid();
        var sold = await device.PostExpectingAsync($"{Pos}/sales", new
        {
            id = saleId,
            billNumber = bill,
            unlockId = unlock.GetProperty("unlockId").GetGuid(),
            lines = new[] { Line(honey, 2) },
            expectedTotal = 900,
            payments = new[] { new { method = "cash", amount = 900, cashGiven = 1000 } },
        }, HttpStatusCode.OK);
        Assert.Equal((saleId, bill, "tax_invoice", 900m, 0m, 42.86m, "Asha"),
            (sold.Id(), sold.Text("billNumber"), sold.Text("billType"), Money(sold, "total"), Money(sold, "roundedOff"), Money(sold, "tax"), sold.Text("soldBy")));
        Assert.Equal((JsonValueKind.Null, 100m), (sold.GetProperty("customer").ValueKind, Money(sold.GetProperty("payments")[0], "change")));
        Assert.EndsWith("-00002", sold.Text("nextBillNumber"), StringComparison.Ordinal);
        await AssertNumbersAsync(brand, honey, 8, 0, 8);

        // The owner sees it as one more order: paid, handed over, and with who sold it where.
        var listed = Assert.Single((await brand.Client.GetExpectingOkAsync("/api/v1/orders/list")).GetProperty("items").EnumerateArray());
        Assert.Equal((saleId, bill, "pos", "paid"), (listed.Id(), listed.Text("orderNumber"), listed.Text("source"), listed.Text("paymentStatus")));
        var order = await brand.Client.GetExpectingOkAsync($"/api/v1/orders/{saleId}");
        Assert.Equal(("delivered", "pos", "by_hand", 900m, "Walk-in customer"),
            (order.Text("status"), order.Text("source"), order.Text("paymentMethod"), Money(order, "totalAmount"), order.Text("customerName")));
        var pos = order.GetProperty("pos");
        Assert.Equal(("Front counter", "Asha", bill, sold.Text("billCode")), (pos.Text("counter"), pos.Text("soldBy"), pos.Text("billNumber"), pos.Text("billCode")));
        Assert.True(pos.GetProperty("isWalkIn").GetBoolean());
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null, false),
            (order.GetProperty("actions").GetProperty("nextStatus").ValueKind, order.GetProperty("actions").GetProperty("backStatus").ValueKind, order.GetProperty("actions").GetProperty("canCancel").GetBoolean()));
    }

    [IntegrationFact]
    public async Task ABillSaysWhatTheLawAsksAndNeverWhoTheCustomerIs()
    {
        var desk = await factory.DeskAsync("pos-bill");
        await IntegrationDatabase.ExecuteAsync("update public.organizations set legal_name = 'Sunrise Foods LLP' where id = @id", ("id", desk.Brand.OrganizationId));
        var honey = await desk.Brand.ItemAsync("Forest honey", 450m, 5m, size: "500 g", hsn: "0409");
        var ghee = await desk.Brand.ItemAsync("Ghee", 600m, 12m, priceIncludesTax: false, hsn: "0405");
        var rice = await desk.Brand.ItemAsync("Rice", 80.50m);
        // 450 + 2 × 672 + 80.50 is 1,874.50, and 74.50 off leaves 1,800.
        var sold = await desk.SellAsync(desk.Sale(desk.NextBill, 1800m, [Line(honey), Line(ghee, 2), Line(rice)],
            ("discount", new { amount = 74.50m }), ("customer", new { phone = "98480 12345", name = "Meera Nair" })));
        Assert.Equal(("invoice_cum_bill_of_supply", 74.50m, "Meera Nair", "+919848012345"),
            (sold.Text("billType"), Money(sold, "discount"), sold.GetProperty("customer").Text("name"), sold.GetProperty("customer").Text("phone")));

        using var anyone = factory.CreateClient();
        using var response = await anyone.GetAsync($"/api/v1/bills/{sold.Text("billCode")}");
        await response.AssertStatusAsync(HttpStatusCode.OK);
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Equal("noindex, nofollow", Assert.Single(response.Headers.GetValues("X-Robots-Tag")));
        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("Meera", text, StringComparison.Ordinal);
        Assert.DoesNotContain("98480", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Asha", text, StringComparison.Ordinal);

        var bill = JsonDocument.Parse(text).RootElement;
        var seller = bill.GetProperty("seller");
        Assert.Equal((desk.NextBill, "4 Market Road", "Hyderabad", "Telangana", "36", Gstin, "10012022000123", "Counter 1"),
            (bill.Text("billNumber"), seller.Text("line1"), seller.Text("city"), seller.Text("state"), seller.Text("stateCode"), seller.Text("gstin"), seller.Text("fssai"), seller.Text("counter")));
        Assert.Equal("Sunrise Foods LLP", seller.Text("legalName"));
        Assert.Equal((1800m, 74.50m, 0m, "SGST"), (Money(bill, "total"), Money(bill, "discount"), Money(bill, "roundedOff"), bill.Text("stateTaxName")));
        Assert.Equal(["Forest honey, 500 g|0409", "Ghee|0405", "Rice|"], bill.GetProperty("lines").EnumerateArray().Select(l => $"{l.Text("name")}|{l.Text("hsn")}"));
        Assert.Equal((672m, 1344m, 12m), (Money(bill.GetProperty("lines")[1], "price"), Money(bill.GetProperty("lines")[1], "amount"), Money(bill.GetProperty("lines")[1], "taxRatePercent")));
        var taxes = bill.GetProperty("taxes").EnumerateArray().ToList();
        Assert.Equal([0m, 5m, 12m], taxes.Select(t => Money(t, "taxRatePercent")));
        Assert.Equal(1800m, taxes.Sum(t => Money(t, "taxable") + Money(t, "cgst") + Money(t, "sgst")));
        Assert.All(taxes, t => Assert.Equal((Money(t, "sgst"), 0m), (Money(t, "cgst"), Money(t, "igst"))));

        // It stays as it was given, whatever the brand changes later.
        await IntegrationDatabase.ExecuteAsync("""
            update public.facilities set address_line1 = 'Somewhere else' where organization_id = @id;
            update public.organizations set gst_type = 'unregistered', tax_id = null, legal_name = 'Someone else' where id = @id;
            update public.products set name = 'Renamed', unit_price = 1 where organization_id = @id;
            """, ("id", desk.Brand.OrganizationId));
        Assert.Equal(text, await anyone.GetStringAsync($"/api/v1/bills/{sold.Text("billCode")}"));

        foreach (var wrong in new[] { "x", new string('A', 22), $"{sold.Text("billCode")}A", "%27%20or%201=1--" })
        {
            await anyone.SendExpectingAsync(HttpMethod.Get, $"/api/v1/bills/{wrong}", null, HttpStatusCode.NotFound);
        }
    }

    [IntegrationFact]
    public async Task EachKindOfBrandGivesItsOwnKindOfBill()
    {
        foreach (var (gstType, price, billType, tax) in new[]
        {
            ("registered", 105m, "tax_invoice", 5m), ("composition", 100m, "bill_of_supply", 0m), ("unregistered", 100m, "receipt", 0m),
        })
        {
            var desk = await factory.DeskAsync($"pos-{gstType}"[..12], gstType);
            // A price written without GST: only a registered brand may add it.
            var oil = await desk.Brand.ItemAsync("Groundnut oil", 100m, 5m, priceIncludesTax: false);
            var size = (await desk.Device.GetExpectingOkAsync($"{Pos}/products")).GetProperty("items")[0].GetProperty("sizes")[0];
            Assert.Equal((price, tax), (Money(size, "price"), Money(size, "taxRatePercent")));
            var sold = await desk.SellAsync(desk.Sale(desk.NextBill, price, [Line(oil)]));
            Assert.Equal((billType, tax), (sold.Text("billType"), Money(sold, "tax")));

            var bill = await desk.Device.GetExpectingOkAsync($"/api/v1/bills/{sold.Text("billCode")}");
            // The page needs it to say "composition taxable person" at the top, which the law asks for.
            Assert.Equal(gstType, bill.GetProperty("seller").Text("gstType"));
            Assert.Equal((gstType == "unregistered", gstType == "registered" ? 1 : 0),
                (bill.GetProperty("seller").GetProperty("gstin").ValueKind == JsonValueKind.Null, bill.GetProperty("taxes").GetArrayLength()));
        }
    }

    [IntegrationFact]
    public async Task TheSameSaleSentAgainOrTogetherIsOneSale()
    {
        var desk = await factory.DeskAsync("pos-twice");
        var honey = await desk.Brand.ItemAsync("Honey", 100m);
        await ReceiveAsync(desk.Brand, honey, 20);
        var sale = desk.Sale(desk.NextBill, 300m, [Line(honey, 3)], ("customer", new { phone = "9848011111" }));

        var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => desk.SellAsync(sale)));
        var again = await desk.SellAsync(sale);
        Assert.All(answers, a => Assert.Equal(again.ToString(), a.ToString()));
        await AssertNumbersAsync(desk.Brand, honey, 17, 0, 17);
        Assert.Equal((1L, 1L, 1L, 1L), (await CountAsync(desk, "sales_orders"), await CountAsync(desk, "payments"), await CountAsync(desk, "invoices"), await CountAsync(desk, "customers")));
        Assert.EndsWith("-00002", (await desk.Device.GetExpectingOkAsync($"{Pos}/start")).Text("nextBillNumber"), StringComparison.Ordinal);

        // Someone else's id is refused, and says nothing about the sale.
        var next = await factory.DeskAsync("pos-twice-b");
        var theirs = next.Sale(next.NextBill, 1m, [new { name = "Bag", unitPrice = 1, quantity = 1 }], ("id", sale["id"]));
        var refused = await next.RefusedAsync(theirs, HttpStatusCode.Conflict, "sale_id");
        Assert.DoesNotContain(desk.NextBill, refused.ToString(), StringComparison.OrdinalIgnoreCase);
        // And another counter of the same brand can't be given the first one's sale.
        var second = await factory.CounterAsync(desk.Brand, "Counter 2");
        await second.RefusedAsync(second.Sale(second.NextBill, 300m, [Line(honey, 3)], ("id", sale["id"])), HttpStatusCode.Conflict, "sale_id");
    }

    [IntegrationFact]
    public async Task BillNumbersNeverRepeatOrLeaveAGap()
    {
        var desk = await factory.DeskAsync("pos-numbers");
        var honey = await desk.Brand.ItemAsync("Honey", 100m);
        await ReceiveAsync(desk.Brand, honey, 100);

        // Eight sales that all think they're next. One is; the others hear the right number and send again.
        async Task<string> UntilSoldAsync()
        {
            var sale = desk.Sale(desk.NextBill, 100m, [Line(honey)]);
            while (true)
            {
                using var response = await desk.Device.PostAsJsonAsync($"{Pos}/sales", sale);
                var body = await response.Content.ReadFromJsonAsync<JsonElement>();
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    return body.Text("billNumber");
                }

                Assert.Equal((HttpStatusCode.Conflict, "bill_number"), (response.StatusCode, body.Text("code")));
                sale["billNumber"] = body.Text("nextBillNumber");
            }
        }

        var numbers = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => UntilSoldAsync()));
        Assert.Equal(Enumerable.Range(1, 8).Select(i => $"{desk.NextBill[..^5]}{i:00000}"), numbers.Order());
        await AssertNumbersAsync(desk.Brand, honey, 92, 0, 92);

        // A sale that's refused uses no number, and neither does one with a number out of turn.
        var nine = $"{desk.NextBill[..^5]}00009";
        await desk.RefusedAsync(desk.Sale(nine, 90m, [Line(honey)]), HttpStatusCode.Conflict, "total_changed");
        foreach (var wrong in new[] { $"{desk.NextBill[..^5]}00010", $"{desk.NextBill[..^5]}00003", $"{desk.NextBill[..^10]}2526-00009", "ZZZA-2627-00009" })
        {
            Assert.Equal(nine, (await desk.RefusedAsync(desk.Sale(wrong, 100m, [Line(honey)]), HttpStatusCode.Conflict, "bill_number")).Text("nextBillNumber"));
        }

        Assert.Equal(nine, (await desk.SellAsync(desk.Sale(nine, 100m, [Line(honey)]))).Text("billNumber"));

        // Another counter has its own.
        var second = await factory.CounterAsync(desk.Brand, "Counter 2");
        Assert.EndsWith("-00001", second.NextBill, StringComparison.Ordinal);
        Assert.NotEqual(desk.NextBill, second.NextBill);
    }

    [IntegrationFact]
    public async Task TwoCountersCanSellTheSameThingsAtTheSameMoment()
    {
        var one = await factory.DeskAsync("pos-busy");
        var two = await factory.CounterAsync(one.Brand, "Counter 2");
        var honey = await one.Brand.ItemAsync("Honey", 100m);
        var ghee = await one.Brand.ItemAsync("Ghee", 200m);
        foreach (var item in new[] { honey, ghee })
        {
            await ReceiveAsync(one.Brand, item, 100);
        }

        async Task SellAsync(PosDesk desk, object[] lines)
        {
            var bill = desk.NextBill;
            for (var i = 0; i < 12; i++)
            {
                bill = (await desk.SellAsync(desk.Sale(bill, 300m, lines, ("customer", new { phone = $"98480{i:00000}" })))).Text("nextBillNumber");
            }
        }

        // Each picks the two items up in the other order.
        await Task.WhenAll(SellAsync(one, [Line(honey), Line(ghee)]), SellAsync(two, [Line(ghee), Line(honey)]));
        await AssertNumbersAsync(one.Brand, honey, 76, 0, 76);
        await AssertNumbersAsync(one.Brand, ghee, 76, 0, 76);
        Assert.Equal((24L, 12L), (await CountAsync(one, "sales_orders"), await CountAsync(one, "customers")));
    }

    [IntegrationFact]
    public async Task ItTakesCashUpiCardAndAnyMixOfThem()
    {
        var desk = await factory.DeskAsync("pos-pay");
        var honey = await desk.Brand.ItemAsync("Honey", 924m);
        object Pay(string method, decimal amount, decimal? cashGiven = null, string? reference = null) => new { method, amount, cashGiven, reference };

        var sale = desk.Sale(desk.NextBill, 1848m, [Line(honey, 2)],
            ("payments", new[] { Pay("cash", 1000m, 2000m), Pay("upi", 500m, reference: "4312"), Pay("card", 348m) }));
        var sold = await desk.SellAsync(sale);
        Assert.Equal(["cash 1000 1000", "upi 500 ", "card 348 "], sold.GetProperty("payments").EnumerateArray().Select(p => $"{p.Text("method")} {Money(p, "amount"):0} {(p.GetProperty("change").ValueKind == JsonValueKind.Null ? "" : $"{Money(p, "change"):0}")}"));
        var money = await desk.Brand.Client.GetExpectingOkAsync($"/api/v1/orders/{sold.Id()}/payments");
        Assert.Equal((1848m, 0m, "paid"), (Money(money, "amountPaid"), Money(money, "balanceDue"), money.Text("paymentStatus")));
        Assert.Equal(1848m, await IntegrationDatabase.ScalarAsync<decimal>(
            "select sum(credit_amount) from public.customer_account_ledger where organization_id = @id and entry_type = 'payment_received'", desk.Brand.OrganizationId));
        Assert.Equal("paid", await IntegrationDatabase.ScalarAsync<string>("select status::text from public.invoices where organization_id = @id", desk.Brand.OrganizationId));

        // Too little, too much, and what makes no sense.
        var next = sold.Text("nextBillNumber");
        foreach (var amount in new[] { 923m, 925m })
        {
            Assert.Equal(924m - amount, Money(await desk.RefusedAsync(
                desk.Sale(next, 924m, [Line(honey)], ("payments", new[] { Pay("cash", amount) })), HttpStatusCode.Conflict, "not_paid"), "left"));
        }

        foreach (var bad in new[] { Pay("cash", 924m, 900m), Pay("upi", 924m, 1000m), Pay("bitcoin", 924m), Pay("cash", 924.001m), Pay("cash", -924m) })
        {
            await desk.SellAsync(desk.Sale(next, 924m, [Line(honey)], ("payments", new[] { bad })), HttpStatusCode.BadRequest);
        }

        // Something free needs no payment, and it's paid.
        var free = desk.Sale(next, 0m, [new { name = "Sample", unitPrice = 10, quantity = 1, discount = new { percent = 100 } }]);
        await ApproveAsync(desk, free, 10m);
        sold = await desk.SellAsync(free);
        Assert.Equal((0m, 10m, 0), (Money(sold, "total"), Money(sold, "discount"), sold.GetProperty("payments").GetArrayLength()));
        Assert.Equal("paid", (await desk.Brand.Client.GetExpectingOkAsync($"/api/v1/orders/{sold.Id()}")).Text("paymentStatus"));
    }

    [IntegrationFact]
    public async Task ALargeDiscountNeedsAManagerForThatSaleAndThatMuch()
    {
        var desk = await factory.DeskAsync("pos-discount");
        var honey = await desk.Brand.ItemAsync("Honey", 1000m);

        // A seller can give ten percent.
        var sold = await desk.SellAsync(desk.Sale(desk.NextBill, 900m, [new { productId = honey, quantity = 1, discount = new { percent = 10 } }]));
        var next = sold.Text("nextBillNumber");
        var sale = desk.Sale(next, 700m, [Line(honey)], ("discount", new { amount = 300 }));
        Assert.Equal(300m, Money(await desk.RefusedAsync(sale, HttpStatusCode.Forbidden, "approval_needed"), "discount"));

        // Asha can't approve her own, a manager's word for less doesn't count, and neither does one for another sale.
        await desk.Device.PostExpectingAsync($"{Pos}/approvals", new { saleId = sale["id"], staffId = desk.SellerId, pin = PosDesk.SellerPin, discount = 300 }, HttpStatusCode.Forbidden);
        await desk.Device.PostExpectingAsync($"{Pos}/approvals", new { saleId = sale["id"], staffId = desk.ManagerId, pin = PosDesk.SellerPin, discount = 300 }, HttpStatusCode.Forbidden);
        await ApproveAsync(desk, sale, 299m);
        await ApproveAsync(desk, desk.Sale(next, 1m, []), 300m);
        await desk.RefusedAsync(sale, HttpStatusCode.Forbidden, "approval_needed");
        Assert.Equal("Ravi", (await ApproveAsync(desk, sale, 300m)).Text("approvedBy"));
        sold = await desk.SellAsync(sale);
        Assert.Equal((700m, 300m, "Asha"), (Money(sold, "total"), Money(sold, "discount"), sold.Text("soldBy")));

        // A manager who sells needs nobody else.
        var ravi = await desk.Device.PostExpectingAsync($"{Pos}/unlock", new { staffId = desk.ManagerId, pin = PosDesk.ManagerPin }, HttpStatusCode.OK);
        sold = await desk.SellAsync(desk.Sale(sold.Text("nextBillNumber"), 500m, [Line(honey)], ("discount", new { percent = 50 }), ("unlockId", ravi.GetProperty("unlockId").GetGuid())));
        Assert.Equal("Ravi", sold.Text("soldBy"));
        // Asha's PIN was for before Ravi's.
        await desk.RefusedAsync(desk.Sale(sold.Text("nextBillNumber"), 1000m, [Line(honey)]), HttpStatusCode.Forbidden, "locked");
    }

    [IntegrationFact]
    public async Task NobodyPaysAPriceTheyWerentTold()
    {
        var desk = await factory.DeskAsync("pos-price");
        var honey = await desk.Brand.ItemAsync("Honey", 100m);
        await IntegrationDatabase.ExecuteAsync("""
            update public.products set sale_price = 80, sale_starts_on = current_date - 5, sale_ends_on = current_date + 5 where id = @id
            """, ("id", honey));
        var size = (await desk.Device.GetExpectingOkAsync($"{Pos}/products")).GetProperty("items")[0].GetProperty("sizes")[0];
        Assert.Equal((80m, 100m), (Money(size, "price"), Money(size, "usualPrice")));

        // The offer ends while it's on the bill.
        await IntegrationDatabase.ExecuteAsync("update public.products set sale_price = null, sale_starts_on = null, sale_ends_on = null where id = @id", ("id", honey));
        var sale = desk.Sale(desk.NextBill, 80m, [Line(honey)]);
        Assert.Equal(100m, Money(await desk.RefusedAsync(sale, HttpStatusCode.Conflict, "total_changed"), "total"));
        await desk.SellAsync(desk.Sale(desk.NextBill, 80m, [new { productId = honey, quantity = 1, unitPrice = 80 }]), HttpStatusCode.BadRequest);

        // It's taken off sale, or it's another brand's.
        await IntegrationDatabase.ExecuteAsync("update public.products set is_active = false where id = @id", ("id", honey));
        Assert.Equal(honey.ToString(), (await desk.RefusedAsync(sale, HttpStatusCode.Conflict, "product_gone")).Text("productId"));
        var other = await factory.CreateBrandAsync("pos-price-b");
        await desk.RefusedAsync(desk.Sale(desk.NextBill, 100m, [Line(await SizeAsync(other, "Theirs", null))]), HttpStatusCode.Conflict, "product_gone");
        Assert.Equal(0L, await CountAsync(desk, "sales_orders"));
    }

    [IntegrationFact]
    public async Task WhatTheCustomerHoldsCanAlwaysBeSold()
    {
        var desk = await factory.DeskAsync("pos-none-left");
        var honey = await desk.Brand.ItemAsync("Honey", 100m);
        await ReceiveAsync(desk.Brand, honey, 2);
        await IntegrationDatabase.ExecuteAsync("update public.products set sold_out = true where id = @id", ("id", honey));
        var size = (await desk.Device.GetExpectingOkAsync($"{Pos}/products")).GetProperty("items")[0].GetProperty("sizes")[0];
        Assert.Equal((2, true), (size.GetProperty("left").GetInt32(), size.GetProperty("soldOut").GetBoolean()));

        // Five are in the basket and the count says two. A bag isn't in the list at all.
        var sold = await desk.SellAsync(desk.Sale(desk.NextBill, 505m, [Line(honey, 5), new { name = " Paper bag ", unitPrice = 5.50m, quantity = 1 }]));
        Assert.Equal((505m, 0.50m), (Money(sold, "total"), Money(sold, "roundedOff")));
        await AssertNumbersAsync(desk.Brand, honey, 0, 0, 0);
        var order = await desk.Brand.Client.GetExpectingOkAsync($"/api/v1/orders/{sold.Id()}");
        Assert.Equal((505m, 0.50m, "Paper bag"), (Money(order, "totalAmount"), Money(order.GetProperty("pos"), "roundedOff"), order.GetProperty("lines")[1].Text("productName")));
    }

    [IntegrationFact]
    public async Task ACustomerIsFoundByTheirWholeNumberOrAddedOnce()
    {
        var desk = await factory.DeskAsync("pos-customer");
        var other = await factory.CreateBrandAsync("pos-customer-b");
        var meera = await CustomerAsync(desk.Brand, "Meera Nair", "098480 12345");
        await CustomerAsync(other, "Not theirs", "+919848012345");

        async Task<List<string>> FindAsync(string phone) =>
            (await desk.Device.GetExpectingOkAsync($"{Pos}/customers?phone={Uri.EscapeDataString(phone)}")).EnumerateArray().Select(c => c.ToString()).ToList();
        var found = Assert.Single(await FindAsync("+91 98480 12345"));
        Assert.Equal($$"""{"id":"{{meera}}","name":"Meera Nair"}""", found);
        Assert.Empty(await FindAsync("9848012346"));
        Assert.Empty(await FindAsync("984801234"));
        foreach (var part in new[] { "", "98480", "Meera", "98480%" })
        {
            await desk.Device.SendExpectingAsync(HttpMethod.Get, $"{Pos}/customers?phone={Uri.EscapeDataString(part)}", null, HttpStatusCode.BadRequest);
        }

        object[] bag = [new { name = "Bag", unitPrice = 5, quantity = 1 }];
        var sold = await desk.SellAsync(desk.Sale(desk.NextBill, 5m, bag, ("customer", new { id = meera })));
        Assert.Equal(meera, sold.GetProperty("customer").Id());
        sold = await desk.SellAsync(desk.Sale(sold.Text("nextBillNumber"), 5m, bag, ("customer", new { phone = "9848012345", name = "Someone else" })));
        Assert.Equal((meera, "Meera Nair"), (sold.GetProperty("customer").Id(), sold.GetProperty("customer").Text("name")));

        // Two new numbers. One gave no name.
        sold = await desk.SellAsync(desk.Sale(sold.Text("nextBillNumber"), 5m, bag, ("customer", new { phone = "9000000001", name = " Kiran " })));
        var kiran = sold.GetProperty("customer");
        Assert.Equal(("Kiran", "+919000000001"), (kiran.Text("name"), kiran.Text("phone")));
        Assert.False((await desk.Brand.Client.GetExpectingOkAsync($"/api/v1/orders/{sold.Id()}")).GetProperty("pos").GetProperty("isWalkIn").GetBoolean());
        sold = await desk.SellAsync(desk.Sale(sold.Text("nextBillNumber"), 5m, bag, ("customer", new { phone = "9000000002" })));
        Assert.Equal("+919000000002", sold.GetProperty("customer").Text("name"));

        // Someone else's customer, one who was hidden, and half a number.
        var next = sold.Text("nextBillNumber");
        await desk.RefusedAsync(desk.Sale(next, 5m, bag, ("customer", new { id = await CustomerAsync(other, "Theirs", "9111111111") })), HttpStatusCode.Conflict, "customer_gone");
        await desk.SellAsync(desk.Sale(next, 5m, bag, ("customer", new { phone = "98480" })), HttpStatusCode.BadRequest);

        // The walk-in is one hidden customer, however many walk in, and it's on no list.
        for (var i = 0; i < 2; i++)
        {
            next = (await desk.SellAsync(desk.Sale(next, 5m, bag))).Text("nextBillNumber");
        }

        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.customers where organization_id = @id and account_number = 'pos-walk-in' and not is_active", desk.Brand.OrganizationId));
        foreach (var url in new[] { "/api/v1/customers", "/api/v1/customers?includeInactive=true", "/api/v1/orders/customers" })
        {
            var list = (await desk.Brand.Client.GetExpectingOkAsync(url)).ToString();
            Assert.Contains("Meera Nair", list, StringComparison.Ordinal);
            Assert.DoesNotContain("Walk-in", list, StringComparison.Ordinal);
        }
    }

    [IntegrationFact]
    public async Task ACustomerCanSayYesToOffersAtTheCounter()
    {
        var desk = await factory.DeskAsync("pos-offers");
        object[] bag = [new { name = "Bag", unitPrice = 5, quantity = 1 }];
        async Task<string> OffersAsync(Guid customer) =>
            (await desk.Brand.Client.GetExpectingOkAsync($"/api/v1/customers/{customer}/page")).GetProperty("offers") is { ValueKind: JsonValueKind.Object } offers
                ? $"{offers.GetProperty("agreed").GetBoolean()} {offers.Text("how")}" : "nobody asked";

        // Giving a number for the bill isn't a yes.
        var sold = await desk.SellAsync(desk.Sale(desk.NextBill, 5m, bag, ("customer", new { phone = "9848012345", name = "Meera Nair" })));
        var meera = sold.GetProperty("customer").Id();
        Assert.Equal("nobody asked", await OffersAsync(meera));
        sold = await desk.SellAsync(desk.Sale(sold.Text("nextBillNumber"), 5m, bag, ("customer", new { id = meera, wantsOffers = true })));
        Assert.Equal("True shop", await OffersAsync(meera));
        sold = await desk.SellAsync(desk.Sale(sold.Text("nextBillNumber"), 5m, bag, ("customer", new { id = meera })));
        Assert.Equal("True shop", await OffersAsync(meera));

        // After STOP only they can turn them on again, and the sale still goes through.
        await IntegrationDatabase.ExecuteAsync("select private.record_offers_reply(@id, '919848012345', false)", ("id", desk.Brand.OrganizationId));
        await desk.SellAsync(desk.Sale(sold.Text("nextBillNumber"), 5m, bag, ("customer", new { phone = "9848012345", wantsOffers = true })));
        Assert.Equal("False stop", await OffersAsync(meera));
    }

    [IntegrationFact]
    public async Task FiveWrongPinsLockThatPersonForFiveMinutes()
    {
        var desk = await factory.DeskAsync("pos-pin");
        Task<JsonElement> TryAsync(string? pin, HttpStatusCode expected, Guid? who = null) =>
            desk.Device.PostExpectingAsync($"{Pos}/unlock", new { staffId = who ?? desk.SellerId, pin }, expected);

        await TryAsync("12", HttpStatusCode.BadRequest);
        await TryAsync(null, HttpStatusCode.BadRequest);
        var wrong = await TryAsync("0000", HttpStatusCode.Forbidden);
        Assert.Equal(("wrong_pin", 4), (wrong.Text("code"), wrong.GetProperty("triesLeft").GetInt32()));

        // The right one starts the count again.
        await TryAsync(PosDesk.SellerPin, HttpStatusCode.OK);
        Assert.Equal(4, (await TryAsync("0000", HttpStatusCode.Forbidden)).GetProperty("triesLeft").GetInt32());

        // Many at once get no more tries than one after another, and then not even the right one works.
        await Task.WhenAll(Enumerable.Range(0, 10).Select(i => TryAsync($"000{i}", HttpStatusCode.Forbidden)));
        var locked = await TryAsync(PosDesk.SellerPin, HttpStatusCode.Forbidden);
        Assert.Equal("pin_locked", locked.Text("code"));
        Assert.InRange(locked.GetProperty("lockedUntil").GetDateTimeOffset(), DateTimeOffset.UtcNow.AddMinutes(4), DateTimeOffset.UtcNow.AddMinutes(6));
        await TryAsync(PosDesk.ManagerPin, HttpStatusCode.OK, desk.ManagerId);

        await IntegrationDatabase.ExecuteAsync("update public.pos_staff set locked_until = now() - interval '1 second' where id = @id", ("id", desk.SellerId));
        Assert.Equal(4, (await TryAsync("0000", HttpStatusCode.Forbidden)).GetProperty("triesLeft").GetInt32());
        await TryAsync(PosDesk.SellerPin, HttpStatusCode.OK);

        // The owner can let someone in with a new PIN, and it's never sent back.
        await IntegrationDatabase.ExecuteAsync("update public.pos_staff set wrong_tries = 5, locked_until = now() + interval '5 minutes' where id = @id", ("id", desk.SellerId));
        var page = await desk.Brand.Client.SendExpectingAsync(HttpMethod.Patch, $"{Settings}/staff/{desk.SellerId}", new { pin = "5291" }, HttpStatusCode.OK);
        Assert.DoesNotContain("5291", page.ToString(), StringComparison.Ordinal);
        await TryAsync("5291", HttpStatusCode.OK);
        await TryAsync(PosDesk.SellerPin, HttpStatusCode.Forbidden);
        foreach (var bad in new[] { "1234", "2222", "12a4", "12345" })
        {
            await desk.Brand.Client.SendExpectingAsync(HttpMethod.Patch, $"{Settings}/staff/{desk.SellerId}", new { pin = bad }, HttpStatusCode.BadRequest);
        }

        // Someone who left can't come back in, and what was open closes.
        var open = await TryAsync("5291", HttpStatusCode.OK);
        await desk.Brand.Client.SendExpectingAsync(HttpMethod.Delete, $"{Settings}/staff/{desk.SellerId}", null, HttpStatusCode.OK);
        await TryAsync("5291", HttpStatusCode.NotFound);
        await desk.RefusedAsync(
            desk.Sale(desk.NextBill, 5m, [new { name = "Bag", unitPrice = 5, quantity = 1 }], ("unlockId", open.GetProperty("unlockId").GetGuid())), HttpStatusCode.Forbidden, "locked");
    }

    [IntegrationFact]
    public async Task ALockedOrForgottenPosCantSell()
    {
        var desk = await factory.DeskAsync("pos-lock");
        object[] bag = [new { name = "Bag", unitPrice = 5, quantity = 1 }];
        await desk.Device.PostExpectingAsync($"{Pos}/lock", new { }, HttpStatusCode.NoContent);
        var sale = desk.Sale(desk.NextBill, 5m, bag);
        await desk.RefusedAsync(sale, HttpStatusCode.Forbidden, "locked");

        // The bill is still there after the PIN.
        async Task<Guid> UnlockAsync(PosDesk at) =>
            (await at.Device.PostExpectingAsync($"{Pos}/unlock", new { staffId = desk.SellerId, pin = PosDesk.SellerPin }, HttpStatusCode.OK)).GetProperty("unlockId").GetGuid();
        sale["unlockId"] = await UnlockAsync(desk);
        var next = (await desk.SellAsync(sale)).Text("nextBillNumber");

        // Left open overnight, or opened on another device.
        await IntegrationDatabase.ExecuteAsync("update public.pos_unlocks set started_at = now() - interval '17 hours' where id = @id", ("id", sale["unlockId"]));
        await desk.RefusedAsync(desk.Sale(next, 5m, bag, ("unlockId", sale["unlockId"])), HttpStatusCode.Forbidden, "locked");
        var second = await factory.CounterAsync(desk.Brand, "Counter 2");
        await desk.RefusedAsync(desk.Sale(next, 5m, bag, ("unlockId", second.UnlockId)), HttpStatusCode.Forbidden, "locked");
    }

    [IntegrationFact]
    public async Task ADeviceCanOnlySellAndStopsWhenItsSwitchedOff()
    {
        var desk = await factory.DeskAsync("pos-device");
        foreach (var url in new[]
        {
            "/api/v1/orders", "/api/v1/orders/list", "/api/v1/customers", "/api/v1/products", "/api/v1/me", "/api/v1/organization", Settings, "/api/v1/stock",
        })
        {
            await desk.Device.SendExpectingAsync(HttpMethod.Get, url, null, HttpStatusCode.Unauthorized);
        }

        // And a person, even the owner, isn't a device.
        await desk.Brand.Client.SendExpectingAsync(HttpMethod.Get, $"{Pos}/start", null, HttpStatusCode.Unauthorized);
        using var made = factory.CreateClient($"mfm_pos_{new string('A', 32)}");
        await made.SendExpectingAsync(HttpMethod.Get, $"{Pos}/start", null, HttpStatusCode.Unauthorized);

        var counter = $"{Settings}/counters/{desk.CounterId}";
        await desk.Brand.Client.SendExpectingAsync(HttpMethod.Delete, $"{counter}/device", null, HttpStatusCode.OK);
        await desk.Device.SendExpectingAsync(HttpMethod.Get, $"{Pos}/start", null, HttpStatusCode.Unauthorized);
        await desk.SellAsync(desk.Sale(desk.NextBill, 5m, [new { name = "Bag", unitPrice = 5, quantity = 1 }]), HttpStatusCode.Unauthorized);
        Assert.Equal("expired", (await desk.Device.GetExpectingOkAsync($"{Pos}/pairings/current")).Text("state"));
        await desk.Brand.Client.SendExpectingAsync(HttpMethod.Delete, $"{counter}/device", null, HttpStatusCode.NotFound);

        // Another device takes its place, and a third only once the owner has said so.
        var (code, token) = await factory.PairAsync();
        await desk.Brand.Client.PostExpectingAsync($"{counter}/device", new { code }, HttpStatusCode.OK);
        using var next = factory.CreateClient(token);
        await next.GetExpectingOkAsync($"{Pos}/start");
        (code, token) = await factory.PairAsync();
        Assert.Equal("counter_in_use", (await desk.Brand.Client.PostExpectingAsync($"{counter}/device", new { code }, HttpStatusCode.Conflict)).Text("code"));
        await next.GetExpectingOkAsync($"{Pos}/start");
        await desk.Brand.Client.PostExpectingAsync($"{counter}/device", new { code, replace = true }, HttpStatusCode.OK);
        await next.SendExpectingAsync(HttpMethod.Get, $"{Pos}/start", null, HttpStatusCode.Unauthorized);
        using var third = factory.CreateClient(token);
        await third.GetExpectingOkAsync($"{Pos}/start");

        // Switching POS off, or closing the counter, stops it too.
        await desk.Brand.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/organization/modules/pos", new { enabled = false }, HttpStatusCode.OK);
        await third.SendExpectingAsync(HttpMethod.Get, $"{Pos}/start", null, HttpStatusCode.Forbidden);
        await desk.Brand.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/organization/modules/pos", new { enabled = true }, HttpStatusCode.OK);
        await third.GetExpectingOkAsync($"{Pos}/start");
        await desk.Brand.Client.SendExpectingAsync(HttpMethod.Delete, counter, null, HttpStatusCode.OK);
        await third.SendExpectingAsync(HttpMethod.Get, $"{Pos}/start", null, HttpStatusCode.Unauthorized);
    }

    [IntegrationFact]
    public async Task ACodeWorksOnceAndForTenMinutes()
    {
        var brand = await factory.PosBrandAsync("pos-code");
        var page = await brand.Client.PostExpectingAsync($"{Settings}/counters", new { name = "One" }, HttpStatusCode.OK);
        page = await brand.Client.PostExpectingAsync($"{Settings}/counters", new { name = "Two" }, HttpStatusCode.OK);
        var counters = page.GetProperty("counters").EnumerateArray().Select(c => c.Id()).ToList();
        async Task<string> TypeAsync(Guid counter, string code, HttpStatusCode expected) =>
            (await brand.Client.PostExpectingAsync($"{Settings}/counters/{counter}/device", new { code }, expected)).ToString();

        var (code, token) = await factory.PairAsync();
        await TypeAsync(counters[0], "ABC", HttpStatusCode.BadRequest);
        await TypeAsync(counters[0], code, HttpStatusCode.OK);
        Assert.Contains("wrong_code", await TypeAsync(counters[1], code, HttpStatusCode.Conflict), StringComparison.Ordinal);

        (code, token) = await factory.PairAsync();
        await IntegrationDatabase.ExecuteAsync(
            "update public.pos_pairings set created_at = now() - interval '11 minutes', expires_at = now() - interval '1 minute' where code = @code", ("code", code));
        Assert.Contains("wrong_code", await TypeAsync(counters[1], code, HttpStatusCode.Conflict), StringComparison.Ordinal);
        using var device = factory.CreateClient(token);
        Assert.Equal("expired", (await device.GetExpectingOkAsync($"{Pos}/pairings/current")).Text("state"));
        using var nobody = factory.CreateClient();
        await nobody.SendExpectingAsync(HttpMethod.Get, $"{Pos}/pairings/current", null, HttpStatusCode.Unauthorized);

        // Neither the code nor the secret is kept anywhere a reader of the database could use.
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select (select count(*) from public.pos_pairings where token_hash like 'mfm%') + (select count(*) from public.pos_devices where token_hash like 'mfm%')"));

        await using var limited = factory.WithWebHostBuilder(builder => builder.UseSetting("RateLimiting:PosPairingsPerMinute", "3"));
        using var greedy = limited.CreateClient();
        var answers = new List<HttpStatusCode>();
        for (var i = 0; i < 6; i++)
        {
            using var response = await greedy.PostAsJsonAsync($"{Pos}/pairings", new { });
            answers.Add(response.StatusCode);
        }

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.TooManyRequests), (answers[0], answers[^1]));
    }

    [IntegrationFact]
    public async Task OnlyTheOwnerSetsItUpAndOnlyForTheirOwnBrand()
    {
        var desk = await factory.DeskAsync("pos-owner");
        using var packer = await factory.MemberAsync(desk.Brand, "orders", "edit");
        await packer.SendExpectingAsync(HttpMethod.Get, Settings, null, HttpStatusCode.Forbidden);
        await packer.SendExpectingAsync(HttpMethod.Post, $"{Settings}/staff", new { name = "Me", pin = "4826" }, HttpStatusCode.Forbidden);

        var other = await factory.PosBrandAsync("pos-owner-b");
        var (code, _) = await factory.PairAsync();
        foreach (var (method, url, body) in new (HttpMethod, string, object?)[]
        {
            (HttpMethod.Patch, $"counters/{desk.CounterId}", new { name = "Mine" }),
            (HttpMethod.Delete, $"counters/{desk.CounterId}", null),
            (HttpMethod.Post, $"counters/{desk.CounterId}/device", new { code, replace = true }),
            (HttpMethod.Delete, $"counters/{desk.CounterId}/device", null),
            (HttpMethod.Patch, $"staff/{desk.SellerId}", new { pin = "5291" }),
            (HttpMethod.Delete, $"staff/{desk.SellerId}", null),
        })
        {
            await other.Client.SendExpectingAsync(method, $"{Settings}/{url}", body, HttpStatusCode.NotFound);
        }

        await other.Client.PostExpectingAsync($"{Settings}/counters", new { name = "Theirs", facilityId = desk.Brand.FacilityId }, HttpStatusCode.BadRequest);
        var theirs = await factory.CounterAsync(other, "Counter 1");
        await theirs.Device.PostExpectingAsync($"{Pos}/unlock", new { staffId = desk.SellerId, pin = PosDesk.SellerPin }, HttpStatusCode.NotFound);
        var page = (await other.Client.GetExpectingOkAsync(Settings)).ToString();
        Assert.All(new[] { desk.CounterId, desk.SellerId, desk.ManagerId }, id => Assert.DoesNotContain(id.ToString(), page, StringComparison.Ordinal));
        await desk.Device.GetExpectingOkAsync($"{Pos}/start");

        // Two with one name can't be told apart on the screen.
        Assert.Equal("name_taken", (await desk.Brand.Client.PostExpectingAsync($"{Settings}/staff", new { name = "asha", pin = "5291" }, HttpStatusCode.Conflict)).Text("code"));
        Assert.Equal("name_taken", (await desk.Brand.Client.PostExpectingAsync($"{Settings}/counters", new { name = "COUNTER 1" }, HttpStatusCode.Conflict)).Text("code"));
        await desk.Brand.Client.SendExpectingAsync(HttpMethod.Put, Settings, new { sellerDiscountPercent = 101, lockAfterMinutes = 0, gstType = "maybe" }, HttpStatusCode.BadRequest);

        // What isn't filled in stops a sale, and says what it is.
        await IntegrationDatabase.ExecuteAsync("update public.facilities set address_line1 = null where organization_id = @id", ("id", desk.Brand.OrganizationId));
        var refused = await desk.RefusedAsync(desk.Sale(desk.NextBill, 5m, [new { name = "Bag", unitPrice = 5, quantity = 1 }]), HttpStatusCode.Conflict, "not_ready");
        Assert.Equal(["shop_address"], Words(refused, "missing"));
    }

    [IntegrationFact]
    public async Task ACounterSaleIsntADeliveryAndDoesntGoBackwards()
    {
        var desk = await factory.DeskAsync("pos-orders");
        var honey = await desk.Brand.ItemAsync("Honey", 100m);
        await ReceiveAsync(desk.Brand, honey, 5);
        var sold = await desk.SellAsync(desk.Sale(desk.NextBill, 100m, [Line(honey)]));
        var customer = await CustomerAsync(desk.Brand, "Meera Nair", "9848012345");
        var order = await OrderAsync(desk.Brand, customer, (honey, 1));

        var back = await desk.Brand.Client.PostExpectingAsync($"/api/v1/orders/{sold.Id()}/back", new { status = "delivered" }, HttpStatusCode.Conflict);
        Assert.Equal("cant_go_back", back.Text("code"));
        Assert.Contains("counter", back.Text("detail"), StringComparison.Ordinal);
        Assert.Equal("delivered", await OrderStatusAsync(sold.Id()));

        var pos = (await desk.Brand.Client.GetExpectingOkAsync("/api/v1/orders/list?source=pos")).GetProperty("items");
        Assert.Equal(sold.Id(), Assert.Single(pos.EnumerateArray()).Id());
        var kept = (await desk.Brand.Client.GetExpectingOkAsync($"/api/v1/orders/{order.Id()}")).GetProperty("pos");
        Assert.Equal(JsonValueKind.Null, kept.ValueKind);
        Assert.Equal("placed", (await desk.Brand.Client.GetExpectingOkAsync($"/api/v1/orders/{sold.Id()}")).GetProperty("history").EnumerateArray().Last().Text("kind"));
        var days = (await desk.Brand.Client.GetExpectingOkAsync(
            $"/api/v1/deliveries?from={Today:yyyy-MM-dd}&to={Today.AddDays(1):yyyy-MM-dd}&date={Today:yyyy-MM-dd}")).ToString();
        Assert.DoesNotContain(sold.Id().ToString(), days, StringComparison.Ordinal);
    }

    private static decimal Money(JsonElement element, string property) => element.GetProperty(property).GetDecimal();

    private static List<string> Words(JsonElement element, string property) =>
        element.GetProperty(property).EnumerateArray().Select(w => w.GetString()!).ToList();

    private static Task<JsonElement> ApproveAsync(PosDesk desk, Dictionary<string, object?> sale, decimal discount) =>
        desk.Device.PostExpectingAsync($"{Pos}/approvals", new { saleId = sale["id"], staffId = desk.ManagerId, pin = PosDesk.ManagerPin, discount }, HttpStatusCode.OK);

    private static async Task<Guid> CustomerAsync(TestFarm brand, string name, string phone) =>
        await IntegrationDatabase.ScalarAsync<Guid>("""
            insert into public.customers (organization_id, name, phone, customer_type, currency, delivery_address_line1, delivery_city, delivery_postal_code, delivery_country)
            values (@id, @name, @phone, 'direct_consumer', 'INR', '1 Hill Road', 'Hyderabad', '500001', 'IN') returning id
            """, ("id", brand.OrganizationId), ("name", name), ("phone", phone));

    private static Task<long> CountAsync(PosDesk desk, string table) =>
        IntegrationDatabase.ScalarAsync<long>($"select count(*) from public.{table} where organization_id = @id", desk.Brand.OrganizationId);
}
