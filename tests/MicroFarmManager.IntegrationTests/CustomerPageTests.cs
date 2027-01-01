using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;

namespace MicroFarmManager.IntegrationTests;

/// <summary>A brand's customers: the list with what each one bought and owes, the page for one, notes, offers and downloads.</summary>
[Collection(ApiCollection.Name)]
public sealed class CustomerPageTests(ApiFactory factory)
{
    private const string Customers = "/api/v1/customers";
    private const string List = $"{Customers}/list";
    private const string Downloads = $"{Customers}/downloads";
    private const string Orders = "/api/v1/orders";

    [IntegrationFact]
    public async Task EveryCustomerIsInTheListWithWhatTheyBoughtAndOwe()
    {
        var brand = await factory.CreateBrandAsync("customer-list");
        var honey = await SizeAsync(brand, "Forest honey", "500 g");
        var asha = await AddAsync(brand, "Asha Rao", "+919845012345", new() { ["email"] = "asha@example.com", ["deliveryCity"] = "Hyderabad" });
        var bala = await AddAsync(brand, "Bala K", "98450 67890");
        var chitra = await AddAsync(brand, "Chitra", null);
        var ela = await AddAsync(brand, "Ela", "9000011111", new() { ["companyName"] = "Ela's Kitchen" });
        await PlaceAsync(brand, asha, honey, 2, "by_hand");
        await DeliverAsync(await PlaceAsync(brand, asha, honey, 1, "later"));
        // Part of it went back, a long time ago.
        await IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set order_date = @day, target_delivery_date = @day, reduced_amount = 100, refunded_amount = 100 where id = @id",
            ("day", Today.AddDays(-61)), ("id", await PlaceAsync(brand, bala, honey, 3, "by_hand")));
        await brand.Client.PostExpectingAsync($"{Orders}/{await PlaceAsync(brand, chitra, honey, 1, "later")}/cancel", new { reason = "Closed" }, HttpStatusCode.OK);
        var part = await PlaceAsync(brand, ela, honey, 5, "later");
        await brand.Client.PostExpectingAsync($"{Orders}/{part}/payments", new { amount = 200, method = "cash" }, HttpStatusCode.OK);
        await DeliverAsync(part);

        var all = await brand.Client.GetExpectingOkAsync(List);
        Assert.Equal([ela, asha, bala, chitra], Ids(all));
        Assert.Equal((4, 0, true), (Count(all, "total"), Count(all, "archivedMatches"), all.GetProperty("seesOrders").GetBoolean()));
        Assert.Equal((4, 2, 1, 1, 2, 0), Counts(all));
        Assert.Equal((2, 200m, 100m), Money(all, asha));
        Assert.Equal((1, 200m, 0m), Money(all, bala));
        Assert.Equal((0, 0m, 0m), Money(all, chitra));
        Assert.Equal((1, 200m, 300m), Money(all, ela));
        var first = Item(all, asha);
        Assert.Equal(("Hyderabad", "staff", $"{Today:yyyy-MM-dd}"), (first.Text("city"), first.Text("source"), first.Text("lastOrderOn")));
        Assert.Equal(JsonValueKind.Null, Item(all, chitra).GetProperty("lastOrderOn").ValueKind);

        Assert.Equal([ela, asha], await IdsAsync(brand, "group=new"));
        Assert.Equal([asha], await IdsAsync(brand, "group=repeat"));
        Assert.Equal([bala], await IdsAsync(brand, "group=not_back"));
        Assert.Equal([ela, asha], await IdsAsync(brand, "group=owes"));
        // It says "Not paid" on Orders for the same people.
        Assert.Equal(2, Count((await brand.Client.GetExpectingOkAsync($"{Orders}/list")).GetProperty("counts"), "notPaid"));

        foreach (var typed in new[] { "asha", "9845012345", "%2B91 98450 12345", "098450-12345", "asha@example" })
        {
            Assert.Equal([asha], await IdsAsync(brand, $"q={typed}"));
        }

        Assert.Equal([ela], await IdsAsync(brand, "q=kitchen"));
        Assert.Equal([asha, bala], await IdsAsync(brand, "q=98450&sort=name"));
        Assert.Empty(await IdsAsync(brand, "q=%25"));
        Assert.Equal([asha, bala, chitra, ela], await IdsAsync(brand, "sort=name"));
        Assert.Equal([ela, chitra, bala, asha], await IdsAsync(brand, "sort=added"));
        Assert.Equal(asha, (await IdsAsync(brand, "sort=orders"))[0]);
        Assert.Equal(chitra, (await IdsAsync(brand, "sort=spent"))[3]);
        Assert.Equal([chitra], await IdsAsync(brand, "sort=name&offset=2&limit=1"));
        Assert.Empty(await IdsAsync(brand, "source=shopify"));
        Assert.Equal(4, (await IdsAsync(brand, "source=staff")).Length);
        foreach (var bad in new[] { "group=vip", "sort=age", "source=moon", "limit=0", "limit=101", "offset=-1", $"q={new string('a', 101)}" })
        {
            await brand.Client.SendExpectingAsync(HttpMethod.Get, $"{List}?{bad}", null, HttpStatusCode.BadRequest);
        }

        // Archived ones leave the list, but a search still says they're there.
        await brand.Client.SendExpectingAsync(HttpMethod.Delete, $"{Customers}/{asha}", null, HttpStatusCode.NoContent);
        var found = await brand.Client.GetExpectingOkAsync($"{List}?q=asha");
        Assert.Equal((0, 1), (Count(found, "total"), Count(found, "archivedMatches")));
        Assert.Equal((3, 1, 0, 1, 1, 1), Counts(found));
        Assert.Equal([asha], await IdsAsync(brand, "group=archived"));
    }

    [IntegrationFact]
    public async Task PeopleOnlySeeWhatTheyAreAllowedTo()
    {
        var brand = await factory.CreateBrandAsync("customer-access");
        var honey = await SizeAsync(brand, "Forest honey", null);
        var asha = await AddAsync(brand, "Asha Rao", "9845012345");
        await PlaceAsync(brand, asha, honey, 2, "by_hand");
        var note = (await brand.Client.PostExpectingAsync($"{Customers}/{asha}/notes", new { body = "Likes it cold" }, HttpStatusCode.Created)).GetProperty("noteId").GetGuid();

        var other = await factory.CreateBrandAsync("customer-access-b");
        Assert.Empty(await IdsAsync(other, ""));
        await other.Client.SendExpectingAsync(HttpMethod.Get, $"{Customers}/{asha}/page", null, HttpStatusCode.NotFound);
        await other.Client.PostExpectingAsync($"{Customers}/{asha}/notes", new { body = "Hello" }, HttpStatusCode.NotFound);
        await other.Client.SendExpectingAsync(HttpMethod.Patch, $"{Customers}/{asha}/notes/{note}", new { removed = true }, HttpStatusCode.NotFound);
        await other.Client.SendExpectingAsync(HttpMethod.Put, $"{Customers}/{asha}/offers", new { agreed = true, how = "shop" }, HttpStatusCode.NotFound);
        Assert.Equal(0, (await other.Client.PostExpectingAsync(
            Downloads, new { which = "picked", fileType = "csv", customerIds = new[] { asha } }, HttpStatusCode.OK)).GetProperty("items").GetArrayLength());

        // Customers without Orders: the people, and no numbers.
        using var viewer = await factory.MemberAsync(brand, "customers", "view");
        var seen = await viewer.GetExpectingOkAsync(List);
        Assert.Equal((false, 0, 0m, JsonValueKind.Null, "9845012345"), (
            seen.GetProperty("seesOrders").GetBoolean(), Item(seen, asha).GetProperty("orders").GetInt32(), Item(seen, asha).GetProperty("spent").GetDecimal(),
            Item(seen, asha).GetProperty("source").ValueKind, Item(seen, asha).Text("phone")));
        Assert.Equal(JsonValueKind.Null, (await viewer.GetExpectingOkAsync($"{Customers}/{asha}/page")).GetProperty("numbers").ValueKind);
        await viewer.PostExpectingAsync($"{Customers}/{asha}/notes", new { body = "Hello" }, HttpStatusCode.Forbidden);
        await viewer.SendExpectingAsync(HttpMethod.Put, $"{Customers}/{asha}/offers", new { agreed = false }, HttpStatusCode.Forbidden);
        await viewer.PostExpectingAsync(Downloads, new { which = "all", fileType = "csv" }, HttpStatusCode.Forbidden);
        await viewer.SendExpectingAsync(HttpMethod.Get, Downloads, null, HttpStatusCode.Forbidden);

        // Orders at a place they don't work at aren't counted for them.
        var elsewhere = await IntegrationDatabase.ScalarAsync<Guid>("""
            insert into public.facilities (organization_id, name, code, address_line1, city, postal_code, country, timezone)
            select organization_id, 'Second shop', 'second-shop', address_line1, city, postal_code, country, timezone
            from public.facilities where organization_id = @id limit 1 returning id
            """, brand.OrganizationId);
        using var second = await factory.MemberAsync(
            brand, new Dictionary<string, string> { ["customers"] = "view", ["orders"] = "view" }, "Sita", [elsewhere]);
        Assert.Equal((0, 0m, 0m), Money(await second.GetExpectingOkAsync(List), asha));

        using var packer = await factory.MemberAsync(brand, "inventory", "view");
        await packer.SendExpectingAsync(HttpMethod.Get, List, null, HttpStatusCode.Forbidden);
        await packer.SendExpectingAsync(HttpMethod.Get, $"{Customers}/{asha}/page", null, HttpStatusCode.Forbidden);
    }

    [IntegrationFact]
    public async Task ThePageShowsTheirNumbersWhatTheyOweAndWhatHappened()
    {
        var brand = await factory.CreateBrandAsync("customer-page");
        var honey = await SizeAsync(brand, "Forest honey", null);
        var asha = await AddAsync(brand, "Asha Rao", "9845012345", new() { ["offersAgreed"] = "shop", ["standardDiscountPercent"] = 5 });
        await PlaceAsync(brand, asha, honey, 2, "by_hand");
        var owed = await PlaceAsync(brand, asha, honey, 4, "later");
        await DeliverAsync(owed);

        var page = await PageAsync(brand, asha);
        Assert.Equal(("Asha Rao", "staff", 5m, false), (
            page.GetProperty("customer").Text("name"), page.Text("source"), page.GetProperty("discountPercent").GetDecimal(), page.GetProperty("hasLogin").GetBoolean()));
        var numbers = page.GetProperty("numbers");
        // Five percent is their usual discount.
        Assert.Equal((2, 190m, 285m, 380m, $"{Today:yyyy-MM-dd}"), (
            numbers.GetProperty("orders").GetInt32(), numbers.GetProperty("spent").GetDecimal(), numbers.GetProperty("averageOrder").GetDecimal(),
            numbers.GetProperty("owed").GetDecimal(), numbers.Text("firstOrderOn")));
        var due = Assert.Single(page.GetProperty("owing").EnumerateArray());
        Assert.Equal((owed, 380m), (due.Id(), due.GetProperty("due").GetDecimal()));
        Assert.Equal((true, "shop"), (page.GetProperty("offers").GetProperty("agreed").GetBoolean(), page.GetProperty("offers").Text("how")));
        Assert.Equal(["agreed", "added"], Kinds(page));

        // Notes: added, removed and put back.
        var note = await brand.Client.PostExpectingAsync($"{Customers}/{asha}/notes", new { body = "  Likes it cold " }, HttpStatusCode.Created);
        Assert.Equal(("note", "Likes it cold", brand.Email.Split('@')[0]), (note.Text("kind"), note.Text("body"), note.Text("by")));
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, $"{Customers}/{asha}", new { phone = "9845099999", deliveryCity = "Pune" }, HttpStatusCode.OK);
        page = await PageAsync(brand, asha);
        Assert.Equal(["changed", "note", "agreed", "added"], Kinds(page));
        Assert.Equal(["phone", "address"], page.GetProperty("entries")[0].GetProperty("fields").EnumerateArray().Select(f => f.GetString()));
        // The yes was for the old number.
        Assert.Equal(JsonValueKind.Null, page.GetProperty("offers").ValueKind);
        var url = $"{Customers}/{asha}/notes/{note.Text("noteId")}";
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, url, new { removed = true }, HttpStatusCode.NoContent);
        Assert.DoesNotContain("note", Kinds(await PageAsync(brand, asha)));
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, url, new { removed = false }, HttpStatusCode.NoContent);
        Assert.Contains("note", Kinds(await PageAsync(brand, asha)));
        await brand.Client.PostExpectingAsync($"{Customers}/{asha}/notes", new { body = " " }, HttpStatusCode.BadRequest);
        await brand.Client.PostExpectingAsync($"{Customers}/{asha}/notes", new { body = new string('a', 2001) }, HttpStatusCode.BadRequest);

        await brand.Client.SendExpectingAsync(HttpMethod.Delete, $"{Customers}/{asha}", null, HttpStatusCode.NoContent);
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, $"{Customers}/{asha}", new { isActive = true }, HttpStatusCode.OK);
        Assert.Equal(["brought_back", "archived"], Kinds(await PageAsync(brand, asha)).Take(2));
        Assert.Equal(2, Count(await brand.Client.GetExpectingOkAsync($"{Orders}/list?customerId={asha}"), "total"));

        var chitra = await PageAsync(brand, await AddAsync(brand, "Chitra", null));
        Assert.Equal((0, JsonValueKind.Null, 0), (chitra.GetProperty("numbers").GetProperty("orders").GetInt32(),
            chitra.GetProperty("numbers").GetProperty("averageOrder").ValueKind, chitra.GetProperty("owing").GetArrayLength()));
    }

    [IntegrationFact]
    public async Task OffersNeedAYesAndAPhoneNumberAndStopCanOnlyBeUndoneByTheCustomer()
    {
        var brand = await factory.CreateBrandAsync("customer-offers");
        var asha = await AddAsync(brand, "Asha Rao", "9845012345");
        var url = $"{Customers}/{asha}/offers";
        Assert.Equal(JsonValueKind.Null, (await PageAsync(brand, asha)).GetProperty("offers").ValueKind);
        var unsaid = await brand.Client.SendExpectingAsync(HttpMethod.Put, url, new { agreed = true }, HttpStatusCode.OK);
        Assert.Equal((true, "unsaid", brand.Email.Split('@')[0]), (unsaid.GetProperty("agreed").GetBoolean(), unsaid.Text("how"), unsaid.Text("by")));
        await brand.Client.SendExpectingAsync(HttpMethod.Put, url, new { agreed = true, how = "stop" }, HttpStatusCode.BadRequest);
        var yes = await brand.Client.SendExpectingAsync(HttpMethod.Put, url, new { agreed = true, how = "form" }, HttpStatusCode.OK);
        Assert.Equal((true, "form", brand.Email.Split('@')[0]), (yes.GetProperty("agreed").GetBoolean(), yes.Text("how"), yes.Text("by")));
        var no = await brand.Client.SendExpectingAsync(HttpMethod.Put, url, new { agreed = false }, HttpStatusCode.OK);
        Assert.Equal((false, "told_us", brand.Email.Split('@')[0]), (no.GetProperty("agreed").GetBoolean(), no.Text("how"), no.Text("by")));

        await StopAsync(brand, false);
        var refused = await brand.Client.SendExpectingAsync(HttpMethod.Put, url, new { agreed = true, how = "shop" }, HttpStatusCode.Conflict);
        Assert.Equal("sent_stop", refused.Text("code"));
        await StopAsync(brand, true);
        Assert.Equal("whatsapp", (await PageAsync(brand, asha)).GetProperty("offers").Text("how"));

        // Someone without a number can't agree, and isn't saved half way.
        await brand.Client.PostExpectingAsync(Customers, new { name = "No number", currency = "INR", deliveryCountry = "IN", offersAgreed = "shop" }, HttpStatusCode.BadRequest);
        await brand.Client.PostExpectingAsync(Customers, new { name = "Odd", phone = "9845012345", currency = "INR", deliveryCountry = "IN", offersAgreed = "guess" }, HttpStatusCode.BadRequest);
        Assert.Equal([asha], await IdsAsync(brand, ""));

        var bala = await AddAsync(brand, "Bala", "9845067890", new() { ["offersAgreed"] = "unsaid" });
        Assert.Equal("unsaid", (await PageAsync(brand, bala)).GetProperty("offers").Text("how"));
    }

    [IntegrationFact]
    public async Task OnlySomeCanDownloadAndEachTimeIsKept()
    {
        var brand = await factory.CreateBrandAsync("customer-files");
        var honey = await SizeAsync(brand, "Forest honey", null);
        var asha = await AddAsync(brand, "Asha Rao", "9845012345", new() { ["offersAgreed"] = "shop", ["taxIdentifier"] = "36ABCDE1234F1Z5" });
        var bala = await AddAsync(brand, "Bala K", "9845067890");
        var chitra = await AddAsync(brand, "Chitra", null);
        await PlaceAsync(brand, asha, honey, 2, "by_hand");
        await brand.Client.SendExpectingAsync(HttpMethod.Delete, $"{Customers}/{chitra}", null, HttpStatusCode.NoContent);

        var all = await brand.Client.PostExpectingAsync(Downloads, new { which = "all", fileType = "xlsx" }, HttpStatusCode.OK);
        Assert.Equal(["Asha Rao", "Bala K"], Names(all));
        var row = all.GetProperty("items")[0];
        Assert.Equal((1, 200m, true, "36ABCDE1234F1Z5"), (
            row.GetProperty("orders").GetInt32(), row.GetProperty("spent").GetDecimal(), row.GetProperty("offers").GetBoolean(), row.Text("taxIdentifier")));
        Assert.Equal(JsonValueKind.Null, all.GetProperty("items")[1].GetProperty("offers").ValueKind);
        Assert.Equal(["Bala K"], Names(await brand.Client.PostExpectingAsync(Downloads, new { which = "shown", fileType = "csv", q = "bala", group = "all" }, HttpStatusCode.OK)));
        Assert.Equal(["Bala K", "Chitra"], Names(await brand.Client.PostExpectingAsync(
            Downloads, new { which = "picked", fileType = "csv", customerIds = new[] { chitra, bala, bala } }, HttpStatusCode.OK)));

        var kept = (await brand.Client.GetExpectingOkAsync(Downloads)).EnumerateArray().ToList();
        Assert.Equal([("picked", 2), ("shown", 1), ("all", 2)], kept.Select(d => (d.Text("which"), d.GetProperty("customers").GetInt32())));
        Assert.Equal((brand.Email.Split('@')[0], "xlsx"), (kept[2].Text("by"), kept[2].Text("fileType")));
        foreach (var bad in new object[]
        {
            new { which = "some", fileType = "csv" }, new { which = "all", fileType = "pdf" }, new { which = "picked", fileType = "csv" },
            new { which = "shown", fileType = "csv", group = "vip" },
        })
        {
            await brand.Client.PostExpectingAsync(Downloads, bad, HttpStatusCode.BadRequest);
        }

        using var helper = await factory.MemberAsync(brand, "customer_downloads", "edit");
        Assert.Equal(2, (await helper.PostExpectingAsync(Downloads, new { which = "all", fileType = "csv" }, HttpStatusCode.OK)).GetProperty("items").GetArrayLength());
    }

    [IntegrationFact]
    public async Task NewOrderCanScrollThroughEveryCustomer()
    {
        var brand = await factory.CreateBrandAsync("customer-choices");
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.customers (organization_id, name, currency, delivery_address_line1, delivery_city, delivery_postal_code, delivery_country)
            select @id, 'Customer ' || to_char(n, 'FM000'), 'INR', '', '', '', 'IN' from generate_series(1, 60) n
            """, ("id", brand.OrganizationId));
        var first = await brand.Client.GetExpectingOkAsync($"{Orders}/customers");
        var rest = await brand.Client.GetExpectingOkAsync($"{Orders}/customers?offset=50");
        Assert.Equal((50, 10), (first.GetArrayLength(), rest.GetArrayLength()));
        Assert.Equal(60, first.EnumerateArray().Concat(rest.EnumerateArray()).Select(c => c.Id()).Distinct().Count());
        await brand.Client.SendExpectingAsync(HttpMethod.Get, $"{Orders}/customers?offset=-1", null, HttpStatusCode.BadRequest);
    }

    [IntegrationFact]
    public async Task ACounterSaleCountsForWhoGaveTheirNumberAndTheWalkInIsNowhere()
    {
        var desk = await factory.DeskAsync("customer-counter");
        var honey = await desk.Brand.ItemAsync("Forest honey", 100m);
        object[] lines = [PosDesks.Line(honey)];
        var sold = await desk.SellAsync(desk.Sale(desk.NextBill, 100m, lines));
        var walkIn = (await desk.Brand.Client.GetExpectingOkAsync($"{Orders}/{sold.Id()}")).GetProperty("customerId").GetGuid();
        sold = await desk.SellAsync(desk.Sale(sold.Text("nextBillNumber"), 100m, lines, ("customer", new { phone = "98480 12345", name = "Meera Nair" })));
        var meera = sold.GetProperty("customer").Id();

        var list = await desk.Brand.Client.GetExpectingOkAsync(List);
        Assert.Equal([meera], Ids(list));
        Assert.Equal((1, 1, 0, 0, 0, 0), Counts(list));
        Assert.Equal(((1, 100m, 0m), "pos"), (Money(list, meera), Item(list, meera).Text("source")));
        Assert.Equal([meera], await IdsAsync(desk.Brand, "source=pos"));
        Assert.Empty(await IdsAsync(desk.Brand, "group=archived"));
        Assert.Equal(0, Count(await desk.Brand.Client.GetExpectingOkAsync($"{List}?q=walk-in"), "archivedMatches"));
        await desk.Brand.Client.SendExpectingAsync(HttpMethod.Get, $"{Customers}/{walkIn}/page", null, HttpStatusCode.NotFound);
        Assert.Equal(["Meera Nair"], Names(await desk.Brand.Client.PostExpectingAsync(Downloads, new { which = "all", fileType = "csv" }, HttpStatusCode.OK)));
        Assert.Contains("added", Kinds(await PageAsync(desk.Brand, meera)));
    }

    private static async Task<Guid> AddAsync(TestFarm brand, string name, string? phone, Dictionary<string, object?>? more = null) =>
        (await brand.Client.PostExpectingAsync(Customers, new Dictionary<string, object?>(more ?? [])
        {
            ["name"] = name, ["phone"] = phone, ["customerType"] = "direct_consumer", ["currency"] = "INR", ["deliveryCountry"] = "IN",
        }, HttpStatusCode.Created)).Id();

    private static async Task<Guid> PlaceAsync(TestFarm brand, Guid customerId, Guid productId, int quantity, string method) =>
        (await brand.Client.PostExpectingAsync(Orders, new
        {
            customerId,
            status = "confirmed",
            targetDeliveryDate = Today.AddDays(1),
            paymentMethod = method,
            paidBy = method == "by_hand" ? "upi" : null,
            lines = new[] { new { productId, quantityOrdered = quantity } },
        }, HttpStatusCode.Created)).Id();

    private static Task DeliverAsync(Guid orderId) =>
        IntegrationDatabase.ExecuteAsync("update public.sales_orders set status = 'delivered' where id = @id", ("id", orderId));

    private static Task StopAsync(TestFarm brand, bool wants) => IntegrationDatabase.ExecuteAsync(
        "select private.record_offers_reply(@id, '919845012345', @wants)", ("id", brand.OrganizationId), ("wants", wants));

    private static Task<JsonElement> PageAsync(TestFarm brand, Guid id) => brand.Client.GetExpectingOkAsync($"{Customers}/{id}/page");

    private static async Task<Guid[]> IdsAsync(TestFarm brand, string query) => Ids(await brand.Client.GetExpectingOkAsync($"{List}?{query}"));

    private static Guid[] Ids(JsonElement list) => [.. list.GetProperty("items").EnumerateArray().Select(c => c.Id())];

    private static string[] Names(JsonElement file) => [.. file.GetProperty("items").EnumerateArray().Select(c => c.Text("name"))];

    private static string[] Kinds(JsonElement page) => [.. page.GetProperty("entries").EnumerateArray().Select(e => e.Text("kind"))];

    private static JsonElement Item(JsonElement list, Guid id) => list.GetProperty("items").EnumerateArray().Single(c => c.Id() == id);

    private static int Count(JsonElement of, string name) => of.GetProperty(name).GetInt32();

    private static (int, int, int, int, int, int) Counts(JsonElement list)
    {
        var c = list.GetProperty("counts");
        return (Count(c, "all"), Count(c, "new"), Count(c, "repeat"), Count(c, "notBack"), Count(c, "owes"), Count(c, "archived"));
    }

    private static (int, decimal, decimal) Money(JsonElement list, Guid id)
    {
        var c = Item(list, id);
        return (Count(c, "orders"), c.GetProperty("spent").GetDecimal(), c.GetProperty("owed").GetDecimal());
    }
}
