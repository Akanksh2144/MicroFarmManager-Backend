using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;

namespace MicroFarmManager.IntegrationTests;

/// <summary>What goes well with a product, its web address, its words for Google, its sale date and its limit for one order.</summary>
[Collection(ApiCollection.Name)]
public sealed class ProductExtrasTests(ApiFactory factory)
{
    private const string Products = "/api/v1/product-groups";

    private static string Clock(DateTime at) => at.ToString("yyyy-MM-dd'T'HH:mm");

    private static DateTime BrandNow => DateTime.UtcNow.AddHours(5.5);

    private static Task<JsonElement> AddAsync(
        TestFarm brand, string name, object? extras = null, string status = "on_sale", decimal? price = 300m, HttpStatusCode expected = HttpStatusCode.Created) =>
        brand.Client.PostExpectingAsync(Products, new { name, status, extras, sizes = new[] { new { unitPrice = price } } }, expected);

    private static Task<JsonElement> SaveAsync(
        TestFarm brand, JsonElement product, object? extras, string? name = null, string status = "on_sale", HttpStatusCode expected = HttpStatusCode.OK)
    {
        var size = product.GetProperty("sizes")[0];
        return brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Products}/{product.Id()}", new
        {
            name = name ?? product.Text("name"),
            status,
            extras,
            version = product.Text("version"),
            sizes = new[] { new { id = size.Id(), unitPrice = size.GetProperty("unitPrice").GetDecimal() } },
        }, expected);
    }

    private static JsonElement Extras(JsonElement product) => product.GetProperty("extras");

    private static string[] GoesWith(JsonElement product) => [.. Extras(product).GetProperty("goesWith").EnumerateArray().Select(p => p.Text("name"))];

    private static Task SetAsync(Guid productId, string set) =>
        IntegrationDatabase.ExecuteAsync($"update public.product_groups g set {set} from public.products p where p.group_id = g.id and p.id = @id", ("id", productId));

    [IntegrationFact]
    public async Task EverythingIsSavedAndAPageThatDoesntKnowItLeavesItAlone()
    {
        var brand = await factory.CreateBrandAsync("extras");
        var other = await factory.CreateBrandAsync("extras-other");
        var (tea, ghee) = (await AddAsync(brand, "Tea"), await AddAsync(brand, "Ghee"));
        var theirs = await AddAsync(other, "Theirs");
        var saved = await AddAsync(brand, "Honey", new
        {
            maxPerOrder = 3, listingTitle = "  Raw honey from Araku ", listingText = "Not heated.", goesWith = new[] { ghee.Id(), tea.Id() },
        });

        Assert.Equal((3, "Raw honey from Araku", "Not heated.", "honey"), (
            Extras(saved).GetProperty("maxPerOrder").GetInt32(), Extras(saved).Text("listingTitle"), Extras(saved).Text("listingText"), Extras(saved).Text("webAddress")));
        Assert.Equal(["Ghee", "Tea"], GoesWith(saved));

        saved = await SaveAsync(brand, saved, null);
        Assert.Equal(3, Extras(saved).GetProperty("maxPerOrder").GetInt32());
        Assert.Equal(["Ghee", "Tea"], GoesWith(saved));

        foreach (var wrong in new object[]
        {
            new { maxPerOrder = 0 },
            new { listingTitle = new string('x', 151) },
            new { listingText = new string('x', 501) },
            new { goesWith = new[] { theirs.Id() } },
            new { goesWith = new[] { saved.Id() } },
            new { goesWith = Enumerable.Range(0, 9).Select(_ => Guid.NewGuid()).ToArray() },
            new { webAddress = "తేనె" },
        })
        {
            await SaveAsync(brand, saved, wrong, expected: HttpStatusCode.BadRequest);
        }

        // Sent empty, all of it goes. Its address stays.
        saved = await SaveAsync(brand, saved, new { });
        Assert.Equal(JsonValueKind.Null, Extras(saved).GetProperty("maxPerOrder").ValueKind);
        Assert.Equal(JsonValueKind.Null, Extras(saved).GetProperty("listingTitle").ValueKind);
        Assert.Equal("honey", Extras(saved).Text("webAddress"));
        Assert.Empty(GoesWith(saved));
    }

    [IntegrationFact]
    public async Task AnOldLinkStillFindsTheProduct()
    {
        var shop = await factory.ShopAsync("extras-links");
        var who = await factory.ShopperAsync();
        var (brand, client) = (shop.Brand, shop.Brand.Client);
        var honey = await client.GetExpectingOkAsync(
            $"{Products}/{await IntegrationDatabase.ScalarAsync<Guid>("select group_id from public.products where id = @id", shop.ProductId)}");
        Assert.Equal("forest-honey", Extras(honey).Text("webAddress"));
        Assert.True(Extras(honey).GetProperty("wasOnSale").GetBoolean());

        await IntegrationDatabase.ExecuteAsync(
            "select private.use_product_address(@org, @id, 'raw-honey', true)", ("org", brand.OrganizationId), ("id", honey.Id()));
        foreach (var address in new[] { "raw-honey", "forest-honey", "Forest-Honey" })
        {
            var found = await who.Client.GetExpectingOkAsync($"/api/v1/app/{brand.OrganizationId}/product-addresses/{address}?scope=shiso");
            Assert.Equal((honey.Id(), "raw-honey"), (found.GetProperty("groupId").GetGuid(), found.Text("address")));
        }

        // Nobody else can have either of them, in this brand.
        var check = await client.GetExpectingOkAsync($"{Products}/address?address=Forest%20Honey");
        Assert.Equal(("forest-honey", false), (check.Text("address"), check.GetProperty("isFree").GetBoolean()));
        Assert.Equal(["forest-honey-2", "forest-honey-3"], check.GetProperty("others").EnumerateArray().Select(o => o.GetString()));
        Assert.True((await client.GetExpectingOkAsync($"{Products}/address?address=forest-honey&id={honey.Id()}")).GetProperty("isFree").GetBoolean());
        await AddAsync(brand, "Tea", new { webAddress = "forest-honey" }, expected: HttpStatusCode.BadRequest);
        Assert.Equal("forest-honey-2", Extras(await AddAsync(brand, "Forest Honey!")).Text("webAddress"));

        var other = await factory.CreateBrandAsync("extras-links-other");
        Assert.Equal("forest-honey", Extras(await AddAsync(other, "Forest honey")).Text("webAddress"));
        await who.Client.SendExpectingAsync(
            HttpMethod.Get, $"/api/v1/app/{other.OrganizationId}/product-addresses/raw-honey?scope=shiso", null, HttpStatusCode.NotFound);
    }

    [IntegrationFact]
    public async Task ADatedProductGoesOnSaleByItself()
    {
        var brand = await factory.CreateBrandAsync("extras-date");
        var at = Clock(BrandNow.AddDays(3));
        await AddAsync(brand, "No price", new { goesOnSaleAt = at }, "hidden", null, HttpStatusCode.BadRequest);
        await AddAsync(brand, "Too late", new { goesOnSaleAt = Clock(BrandNow.AddMinutes(-5)) }, "hidden", expected: HttpStatusCode.BadRequest);

        var honey = await AddAsync(brand, "Honey", new { goesOnSaleAt = at }, "hidden");
        Assert.Equal(("hidden", $"{at}:00"), (honey.Text("status"), Extras(honey).Text("goesOnSaleAt")));
        var row = (await brand.Client.GetExpectingOkAsync(Products)).GetProperty("items").EnumerateArray().Single();
        Assert.Equal($"{at}:00", row.Text("goesOnSaleAt"));

        // Putting it on sale now takes the date away, and Undo brings it back.
        var changed = await brand.Client.PostExpectingAsync(
            $"{Products}/changes", new { changes = new[] { new { ids = new[] { honey.Id() }, status = "on_sale" } } }, HttpStatusCode.OK);
        Assert.Equal(JsonValueKind.Null, Extras(await ReadAsync(brand, honey)).GetProperty("goesOnSaleAt").ValueKind);
        await brand.Client.PostExpectingAsync($"{Products}/changes", new { changes = changed.GetProperty("undo") }, HttpStatusCode.OK);
        var back = await ReadAsync(brand, honey);
        Assert.Equal(("hidden", $"{at}:00"), (back.Text("status"), Extras(back).Text("goesOnSaleAt")));

        // What the every-minute job does, without waiting for it.
        await IntegrationDatabase.ExecuteAsync(
            "update public.product_groups set goes_on_sale_at = now() - interval '1 second' where id = @id", ("id", honey.Id()));
        await IntegrationDatabase.ExecuteAsync("select private.put_products_on_sale()");
        var now = await ReadAsync(brand, honey);
        Assert.Equal("on_sale", now.Text("status"));
        Assert.Equal(JsonValueKind.Null, Extras(now).GetProperty("goesOnSaleAt").ValueKind);
    }

    [IntegrationFact]
    public async Task ShoppersCantGoOverTheLimitAndStaffCan()
    {
        var shop = await factory.ShopAsync("extras-limit");
        var who = await factory.ShopperAsync();
        var large = await IntegrationDatabase.ScalarAsync<Guid>("""
            insert into public.products (organization_id, group_id, name, sku, product_type, option1, unit_price, currency, tax_rate_percent, publish_shiso)
            select organization_id, group_id, 'Forest honey, 1 kg', 'large-' || substr(md5(random()::text), 1, 12), 'other', '1 kg', 180, 'INR', 0, true
            from public.products where id = @id returning id
            """, shop.ProductId);
        await SetAsync(shop.ProductId, "max_per_order = 3");

        object Basket(int small, int big) => new
        {
            scope = "shiso",
            organizationId = shop.Brand.OrganizationId,
            addressId = who.AddressId,
            deliveryDate = Today.AddDays(1),
            lines = new[] { new { productId = shop.ProductId, quantity = small }, new { productId = large, quantity = big } },
            method = "cod",
            clientRequestId = Guid.NewGuid(),
        };

        await who.Client.PostExpectingAsync("/api/v1/app/quote", Basket(1, 2), HttpStatusCode.OK);
        var refused = await who.Client.PostExpectingAsync("/api/v1/app/quote", Basket(2, 2), HttpStatusCode.Conflict);
        Assert.Contains("You can buy up to 3 of Forest honey in one order.", refused.GetRawText());
        await who.Client.PostExpectingAsync("/api/v1/app/checkout", Basket(2, 2), HttpStatusCode.Conflict);

        var items = (await who.Client.GetExpectingOkAsync($"/api/v1/app/{shop.Brand.OrganizationId}/shop?scope=shiso")).GetRawText();
        Assert.Contains("\"maxPerOrder\":3", items);
        await OrderAsync(shop.Brand, await shop.Brand.CreateCustomerAsync(), (shop.ProductId, 5));
    }

    [IntegrationFact]
    public async Task ShoppersSeeOnlyWhatTheyCanBuyBesideIt()
    {
        var shop = await factory.ShopAsync("extras-beside");
        var who = await factory.ShopperAsync();
        var (tea, ghee, oil) = (await SizeAsync(shop.Brand, "Tea", null), await SizeAsync(shop.Brand, "Ghee", null), await SizeAsync(shop.Brand, "Oil", null));
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.product_goes_with (organization_id, group_id, with_group_id, position)
            select honey.organization_id, honey.group_id, other.group_id, array_position(@others, other.id)
            from public.products honey join public.products other on other.id = any(@others)
            where honey.id = @id
            """, ("id", shop.ProductId), ("others", new[] { oil, tea, ghee }));
        await IntegrationDatabase.ExecuteAsync("update public.products set sold_out = true where id = @id", ("id", tea));
        await SetAsync(ghee, "status = 'hidden'");

        var honey = await GroupAsync(shop.ProductId);
        var page = await who.Client.GetExpectingOkAsync($"/api/v1/app/{shop.Brand.OrganizationId}/products/{honey}?scope=shiso");
        Assert.Equal([await GroupAsync(oil)], page.GetProperty("goesWith").EnumerateArray().Select(g => g.GetGuid()));

        // The brand still sees all three, and why.
        var mine = Extras(await shop.Brand.Client.GetExpectingOkAsync($"{Products}/{honey}")).GetProperty("goesWith").EnumerateArray().ToArray();
        Assert.Equal(["Oil", "Tea", "Ghee"], mine.Select(p => p.Text("name")));
        Assert.Equal((true, "hidden"), (mine[1].GetProperty("soldOut").GetBoolean(), mine[2].Text("status")));
    }

    [IntegrationFact]
    public async Task ThreeOrdersTogetherMakeASuggestion()
    {
        var brand = await factory.CreateBrandAsync("extras-together");
        var customer = await brand.CreateCustomerAsync();
        var (honey, tea, ghee) = (await SizeAsync(brand, "Honey", null), await SizeAsync(brand, "Tea", null), await SizeAsync(brand, "Ghee", null));
        for (var i = 0; i < 2; i++)
        {
            await OrderAsync(brand, customer, (honey, 1), (tea, 1), (ghee, 1));
        }

        var path = $"{Products}/{await GroupAsync(honey)}/bought-together";
        Assert.Empty((await brand.Client.GetExpectingOkAsync(path)).EnumerateArray());
        await OrderAsync(brand, customer, (honey, 1), (tea, 1));
        Assert.Equal(["Tea"], (await brand.Client.GetExpectingOkAsync(path)).EnumerateArray().Select(p => p.Text("name")));

        var other = await factory.CreateBrandAsync("extras-together-other");
        Assert.Empty((await other.Client.GetExpectingOkAsync(path)).EnumerateArray());
    }

    private static Task<Guid> GroupAsync(Guid productId) =>
        IntegrationDatabase.ScalarAsync<Guid>("select group_id from public.products where id = @id", productId);

    private static Task<JsonElement> ReadAsync(TestFarm brand, JsonElement product) => brand.Client.GetExpectingOkAsync($"{Products}/{product.Id()}");
}
