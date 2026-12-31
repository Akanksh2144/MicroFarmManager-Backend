using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

/// <summary>Products with sizes and colours, saved whole. Order, stock and import routes keep using each size.</summary>
[Collection(ApiCollection.Name)]
public sealed class ProductGroupTests(ApiFactory factory)
{
    private const string Path = "/api/v1/product-groups";

    private static object Size(string option, decimal unitPrice, decimal? mrp = null, string? sku = null, Guid? id = null, string? barcode = null) =>
        new { id, options = new[] { option }, unitPrice, mrp, sku, barcode };

    private static object Photo(string name, short? optionPosition = null, string? optionValue = null) => new
    {
        publicUrl = $"https://cdn.example/{name}.jpg",
        storagePath = $"photos/{name}.jpg",
        optionPosition,
        optionValue,
    };

    private static Task<JsonElement> HoneyAsync(TestFarm brand, string name = "Forest honey", params object[] sizes) =>
        brand.Client.PostExpectingAsync(Path, new
        {
            name,
            optionNames = new[] { "Pack size" },
            sizes = sizes.Length > 0 ? sizes : [Size("250 g", 299m, 325m), Size("500 g", 549m, 600m), Size("1 kg", 999m, 1100m)],
        }, HttpStatusCode.Created);

    private static JsonElement SizeOf(JsonElement product, string option) =>
        product.GetProperty("sizes").EnumerateArray().Single(s => s.GetProperty("options")[0].GetString() == option);

    private static Task<long> CountAsync(TestFarm brand, string table = "product_groups") => IntegrationDatabase.ScalarAsync<long>(
        $"select count(*) from public.{table} where organization_id = @id", brand.OrganizationId);

    [IntegrationFact]
    public async Task AProductSavesWithItsSizesPhotosGstAndFoodDetails()
    {
        var brand = await factory.CreateFarmAsync("honey");

        var saved = await brand.Client.PostExpectingAsync(Path, new
        {
            name = " Forest honey ",
            description = "Raw, from the Nallamala forest.",
            optionNames = new[] { "Pack size" },
            taxRatePercent = 5m,
            hsnSacCode = "0409",
            originCountry = "in",
            shelfLifeDays = 540,
            images = new[] { Photo("jar"), Photo("large", 1, "1 KG") },
            food = new { vegMark = (string?)null, ingredients = "Honey", allergens = Array.Empty<string>(), energyKcal = 304m },
            sizes = new[] { Size("250 g", 299m, 325m), Size("500g", 549m, 600m), Size("1 kg", 999m, 1100m) },
        }, HttpStatusCode.Created);

        Assert.Equal("Forest honey", saved.Text("name"));
        Assert.Equal("on_sale", saved.Text("status"));
        Assert.True(saved.GetProperty("priceIncludesTax").GetBoolean());
        Assert.Equal("IN", saved.Text("originCountry"));
        Assert.Equal(540, saved.GetProperty("shelfLifeDays").GetInt32());
        Assert.Equal("100g", saved.GetProperty("food").Text("nutritionBasis"));
        Assert.Empty(saved.GetProperty("food").GetProperty("allergens").EnumerateArray());
        Assert.Equal("1 kg", saved.GetProperty("images")[1].Text("optionValue"));

        var half = SizeOf(saved, "500g");
        Assert.Equal("Forest honey, 500g", half.Text("name"));
        Assert.Equal("forest-honey-500g", half.Text("sku"));
        Assert.Equal("500 g", half.Text("amountLabel"));
        Assert.Equal(600m, half.GetProperty("mrp").GetDecimal());
        Assert.Equal(JsonValueKind.Null, half.GetProperty("lowestPrice30Days").ValueKind);

        // Orders, stock and imports still see one row for each size.
        var rows = (await brand.Client.GetExpectingOkAsync("/api/v1/products")).EnumerateArray().ToList();
        Assert.Equal(["Forest honey, 250 g", "Forest honey, 500g", "Forest honey, 1 kg"],
            rows.OrderBy(r => r.GetProperty("unitPrice").GetDecimal()).Select(r => r.Text("name")));
        Assert.All(rows, row =>
        {
            Assert.Equal(saved.Id(), row.GetProperty("groupId").GetGuid());
            Assert.Equal(5m, row.GetProperty("taxRatePercent").GetDecimal());
            Assert.Equal("0409", row.Text("hsnSacCode"));
            Assert.Equal(2, row.GetProperty("images").GetArrayLength());
            Assert.Equal("other", row.Text("productType"));
        });
        Assert.Equal(1000m, rows.Single(r => r.Text("sku") == "forest-honey-1-kg").GetProperty("targetNetWeightGrams").GetDecimal());

        var list = await brand.Client.GetExpectingOkAsync($"{Path}?search=HONEY 1");
        var item = Assert.Single(list.GetProperty("items").EnumerateArray());
        Assert.Equal((299m, 999m), (item.GetProperty("priceFrom").GetDecimal(), item.GetProperty("priceTo").GetDecimal()));
        Assert.Equal("https://cdn.example/jar.jpg", item.Text("coverUrl"));
        Assert.Equal(3, item.GetProperty("sizes").GetArrayLength());
        Assert.Equal(1, list.GetProperty("counts").GetProperty("onSale").GetInt32());
        Assert.Equal(0, list.GetProperty("counts").GetProperty("needsPhoto").GetInt32());
        Assert.Equal(0, (await brand.Client.GetExpectingOkAsync($"{Path}?needsPhoto=true")).GetProperty("total").GetInt32());
    }

    [IntegrationFact]
    public async Task AProductWithOneSizeNeedsOnlyANameAndAPriceEvenInTelugu()
    {
        var brand = await factory.CreateFarmAsync("telugu");

        var saved = await brand.Client.PostExpectingAsync(
            Path, new { name = "తేనె", sizes = new[] { new { unitPrice = 299m } } }, HttpStatusCode.Created);

        var size = Assert.Single(saved.GetProperty("sizes").EnumerateArray());
        Assert.Equal("తేనె", size.Text("name"));
        Assert.Matches("^p-[0-9a-f]{6}$", size.Text("sku"));
        Assert.Empty(size.GetProperty("options").EnumerateArray());
    }

    [IntegrationFact]
    public async Task ASaveThatFailsLeavesNothingBehind()
    {
        var brand = await factory.CreateFarmAsync("halfway");
        await HoneyAsync(brand, "Turmeric", Size("200 g", 120m, sku: "tur-200", barcode: "8901"));

        var taken = await brand.Client.PostExpectingAsync(Path, new
        {
            name = "Chilli",
            optionNames = new[] { "Pack size" },
            sizes = new[] { Size("100 g", 90m), Size("200 g", 170m, sku: "TUR 200", barcode: "8901") },
        }, HttpStatusCode.BadRequest);
        Assert.Equal("Turmeric, 200 g already has this SKU.", taken.GetProperty("errors").GetProperty("Sizes[1].Sku")[0].GetString());
        Assert.Equal("Turmeric, 200 g already has this barcode.", taken.GetProperty("errors").GetProperty("Sizes[1].Barcode")[0].GetString());

        // The category is checked last, after the product, its sizes and photos were written.
        await brand.Client.PostExpectingAsync(Path, new
        {
            name = "Chilli",
            optionNames = new[] { "Pack size" },
            images = new[] { Photo("chilli") },
            categoryIds = new[] { Guid.NewGuid() },
            sizes = new[] { Size("100 g", 90m), Size("200 g", 170m) },
        }, HttpStatusCode.BadRequest);
        // Shiso needs a photo, which is only known once everything else is in place.
        await brand.Client.PostExpectingAsync(Path, new
        {
            name = "Chilli",
            publishShiso = true,
            sizes = new[] { new { unitPrice = 90m } },
        }, HttpStatusCode.BadRequest);

        Assert.Equal(1L, await CountAsync(brand));
        Assert.Equal(1L, await CountAsync(brand, "products"));
        Assert.Equal(0L, await CountAsync(brand, "product_group_images"));
    }

    [IntegrationFact]
    public async Task PressingSaveTwiceMakesOneProduct()
    {
        var brand = await factory.CreateFarmAsync("twice");
        var key = Guid.NewGuid();

        async Task<Guid> SaveAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Path)
            {
                Content = JsonContent.Create(new { name = "Forest honey", sizes = new[] { new { unitPrice = 299m } } }),
            };
            request.Headers.Add("Idempotency-Key", key.ToString());
            using var response = await brand.Client.SendAsync(request);
            await response.AssertStatusAsync(HttpStatusCode.Created);
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).Id();
        }

        Assert.Equal(await SaveAsync(), await SaveAsync());
        Assert.Equal(1L, await CountAsync(brand));

        var again = await brand.Client.PostExpectingAsync(
            Path, new { name = "forest HONEY", sizes = new[] { new { unitPrice = 1m } } }, HttpStatusCode.BadRequest);
        Assert.Contains("already have a product", again.GetProperty("errors").GetProperty("Name")[0].GetString());
    }

    [IntegrationFact]
    public async Task TheSecondPersonToSaveIsToldInsteadOfOverwritingTheFirst()
    {
        var brand = await factory.CreateFarmAsync("two-editors");
        var read = await HoneyAsync(brand, "Forest honey", Size("250 g", 299m));
        var sizeId = SizeOf(read, "250 g").Id();
        object Edit(decimal price) => new
        {
            name = "Forest honey",
            optionNames = new[] { "Pack size" },
            version = read.Text("version"),
            sizes = new[] { Size("250 g", price, id: sizeId) },
        };

        var first = await brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Path}/{read.Id()}", Edit(310m), HttpStatusCode.OK);
        await brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Path}/{read.Id()}", Edit(280m), HttpStatusCode.Conflict);

        Assert.NotEqual(read.Text("version"), first.Text("version"));
        var now = await brand.Client.GetExpectingOkAsync($"{Path}/{read.Id()}");
        Assert.Equal(310m, SizeOf(now, "250 g").GetProperty("unitPrice").GetDecimal());
        Assert.Equal(first.Text("version"), now.Text("version"));
    }

    [IntegrationFact]
    public async Task APriceAboveTheMrpIsRefusedByEveryRoute()
    {
        var brand = await factory.CreateFarmAsync("mrp");
        var refused = await brand.Client.PostExpectingAsync(Path, new
        {
            name = "Forest honey",
            sizes = new[] { new { unitPrice = 326m, mrp = 325m } },
        }, HttpStatusCode.BadRequest);
        Assert.Equal("The price can't be above the MRP.", refused.GetProperty("errors").GetProperty("Sizes[0].UnitPrice")[0].GetString());

        var saved = await HoneyAsync(brand, "Forest honey", Size("250 g", 299m, 325m));
        var old = await brand.Client.SendExpectingAsync(
            HttpMethod.Patch, $"/api/v1/products/{SizeOf(saved, "250 g").Id()}", new { unitPrice = 326m }, HttpStatusCode.BadRequest);
        Assert.Equal("The price can't be above the MRP.", old.Text("detail"));
    }

    [IntegrationFact]
    public async Task SizesCanSwapNamesAndSkusAndPhotosKeepTheirIds()
    {
        var brand = await factory.CreateFarmAsync("swap");
        var saved = await brand.Client.PostExpectingAsync(Path, new
        {
            name = "Cotton tee",
            optionNames = new[] { "Colour" },
            images = new[] { Photo("front"), Photo("red", 1, "Red") },
            sizes = new[] { Size("Red", 499m, sku: "tee-red", barcode: "111"), Size("Blue", 549m, sku: "tee-blue", barcode: "222") },
        }, HttpStatusCode.Created);
        var (red, blue) = (SizeOf(saved, "Red").Id(), SizeOf(saved, "Blue").Id());
        var photos = saved.GetProperty("images").EnumerateArray().Select(i => i.Id()).ToArray();

        var swapped = await brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Path}/{saved.Id()}", new
        {
            name = "Cotton tee",
            optionNames = new[] { "Colour" },
            version = saved.Text("version"),
            images = new object[]
            {
                new { id = photos[1], publicUrl = "https://cdn.example/red.jpg", storagePath = "photos/red.jpg", optionPosition = 1, optionValue = "Green" },
                new { id = photos[0], publicUrl = "https://cdn.example/front.jpg", storagePath = "photos/front.jpg" },
            },
            sizes = new[]
            {
                Size("Blue", 499m, sku: "tee-blue", id: red, barcode: "222"),
                Size("Red", 549m, sku: "tee-red", id: blue, barcode: "111"),
            },
        }, HttpStatusCode.OK);

        Assert.Equal((red, "tee-blue", "222"), (SizeOf(swapped, "Blue").Id(), SizeOf(swapped, "Blue").Text("sku"), SizeOf(swapped, "Blue").Text("barcode")));
        Assert.Equal((blue, "tee-red", "111"), (SizeOf(swapped, "Red").Id(), SizeOf(swapped, "Red").Text("sku"), SizeOf(swapped, "Red").Text("barcode")));
        Assert.Equal([photos[1], photos[0]], swapped.GetProperty("images").EnumerateArray().Select(i => i.Id()));
        // No size is green, so that photo is one of the whole product again.
        Assert.Equal(JsonValueKind.Null, swapped.GetProperty("images")[0].GetProperty("optionValue").ValueKind);
    }

    [IntegrationFact]
    public async Task OnePhotoCanShowSeveralSizesAndKeepsTheRestWhenOneIsRenamedOrRemoved()
    {
        var brand = await factory.CreateFarmAsync("shared-photo");
        static object Shared(string name, params string[] shows) =>
            new { publicUrl = $"https://cdn.example/{name}.jpg", storagePath = $"photos/{name}.jpg", optionPosition = 1, optionValues = shows };
        static string[] Shows(JsonElement product, int photo) =>
            [.. product.GetProperty("images")[photo].GetProperty("optionValues").EnumerateArray().Select(v => v.GetString()!)];
        object Honey(object photo, object[] sizes, string? version = null) => new
        {
            name = "Forest honey",
            version,
            optionNames = new[] { "Pack size" },
            images = new[] { Photo("jar"), photo },
            sizes,
        };

        var saved = await brand.Client.PostExpectingAsync(
            Path, Honey(Shared("pouch", "1 KG", "250 g", "250 G", "5 kg"), [Size("250 g", 299m), Size("500 g", 549m), Size("1 kg", 999m)]), HttpStatusCode.Created);
        Assert.Empty(Shows(saved, 0));
        // In the order of the sizes, once each, without one the product doesn't have.
        Assert.Equal(["250 g", "1 kg"], Shows(saved, 1));
        Assert.Equal("250 g", saved.GetProperty("images")[1].Text("optionValue"));

        var small = SizeOf(saved, "250 g").Id();
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/products/{small}", new { targetNetWeightGrams = 200m }, HttpStatusCode.OK);
        var renamed = await brand.Client.GetExpectingOkAsync($"{Path}/{saved.Id()}");
        Assert.Equal(["200 g", "1 kg"], Shows(renamed, 1));

        var without = await brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Path}/{saved.Id()}", Honey(
            Shared("pouch", "200 g", "1 kg"),
            [Size("500 g", 549m, id: SizeOf(saved, "500 g").Id()), Size("1 kg", 999m, id: SizeOf(saved, "1 kg").Id())],
            renamed.Text("version")), HttpStatusCode.OK);
        Assert.Equal(["1 kg"], Shows(without, 1));

        // A screen left open from before names only one, and that still works.
        var older = await brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Path}/{saved.Id()}", Honey(
            Photo("pouch", 1, "500 g"),
            [Size("500 g", 549m, id: SizeOf(saved, "500 g").Id()), Size("1 kg", 999m, id: SizeOf(saved, "1 kg").Id())],
            without.Text("version")), HttpStatusCode.OK);
        Assert.Equal(["500 g"], Shows(older, 1));
    }

    [IntegrationFact]
    public async Task ANewSizeCanTakeTheNameAndCodesOfOneThatIsRenamed()
    {
        var brand = await factory.CreateFarmAsync("take-over");
        var saved = await HoneyAsync(brand, "Forest honey", Size("500 g", 549m, sku: "honey-500", barcode: "111"));
        var old = SizeOf(saved, "500 g").Id();

        var changed = await brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Path}/{saved.Id()}", new
        {
            name = "Forest honey",
            optionNames = new[] { "Pack size" },
            version = saved.Text("version"),
            sizes = new[] { Size("500 g", 499m, sku: "honey-500", barcode: "111"), Size("1 kg", 999m, id: old) },
        }, HttpStatusCode.OK);

        var (half, whole) = (SizeOf(changed, "500 g"), SizeOf(changed, "1 kg"));
        Assert.Equal((old, "forest-honey-1-kg"), (whole.Id(), whole.Text("sku")));
        Assert.NotEqual(old, half.Id());
        Assert.Equal(("honey-500", "111"), (half.Text("sku"), half.Text("barcode")));
    }

    [IntegrationFact]
    public async Task AProductCanGoFromOneUnnamedSizeToSeveralAndBack()
    {
        var brand = await factory.CreateFarmAsync("one-size");
        var single = await brand.Client.PostExpectingAsync(
            Path, new { name = "Forest honey", sizes = new[] { new { unitPrice = 299m } } }, HttpStatusCode.Created);
        var first = single.GetProperty("sizes")[0].Id();
        await brand.Client.PostExpectingAsync("/api/v1/orders", new
        {
            customerId = await brand.CreateCustomerAsync(),
            facilityId = brand.RequireFacility(),
            targetDeliveryDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(3)),
            lines = new[] { new { productId = first, quantityOrdered = 1 } },
        }, HttpStatusCode.Created);

        // The ordered one had no name, and stays behind for its order.
        var replaced = await brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Path}/{single.Id()}", new
        {
            name = "Forest honey",
            optionNames = new[] { "Pack size" },
            version = single.Text("version"),
            sizes = new[] { Size("250 g", 299m), Size("500 g", 549m) },
        }, HttpStatusCode.OK);
        Assert.Equal(2, replaced.GetProperty("sizes").GetArrayLength());

        var back = await brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Path}/{single.Id()}", new
        {
            name = "Forest honey",
            version = replaced.Text("version"),
            sizes = new[] { new { id = SizeOf(replaced, "250 g").Id(), unitPrice = 310m } },
        }, HttpStatusCode.OK);
        Assert.Equal(SizeOf(replaced, "250 g").Id(), Assert.Single(back.GetProperty("sizes").EnumerateArray()).Id());
        Assert.Equal("Forest honey", back.GetProperty("sizes")[0].Text("name"));
    }

    [IntegrationFact]
    public async Task ASizeThatWasOrderedKeepsItsOrdersAndComesBackAsItself()
    {
        var brand = await factory.CreateFarmAsync("ordered-size");
        var saved = await HoneyAsync(brand, "Forest honey", Size("250 g", 299m), Size("500 g", 549m, sku: "honey-500"));
        var (small, large) = (SizeOf(saved, "250 g").Id(), SizeOf(saved, "500 g").Id());
        await brand.Client.PostExpectingAsync("/api/v1/orders", new
        {
            customerId = await brand.CreateCustomerAsync(),
            facilityId = brand.RequireFacility(),
            targetDeliveryDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(3)),
            lines = new[] { new { productId = large, quantityOrdered = 2 } },
        }, HttpStatusCode.Created);

        var read = await brand.Client.GetExpectingOkAsync($"{Path}/{saved.Id()}");
        Assert.Equal((0, 1), (SizeOf(read, "250 g").GetProperty("openOrders").GetInt32(), SizeOf(read, "500 g").GetProperty("openOrders").GetInt32()));

        Task<JsonElement> SaveAsync(JsonElement from, params object[] sizes) => brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Path}/{saved.Id()}", new
        {
            name = "Forest honey",
            optionNames = new[] { "Pack size" },
            version = from.Text("version"),
            sizes,
        }, HttpStatusCode.OK);

        // Neither size is wanted. Only the one nobody ordered is really deleted.
        var removed = await SaveAsync(read, Size("1 kg", 999m, sku: "HONEY-500"));
        Assert.Equal("honey-500", Assert.Single(removed.GetProperty("sizes").EnumerateArray()).Text("sku"));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>("select count(*) from public.products where id = @id", small));
        Assert.False(await IntegrationDatabase.ScalarAsync<bool>("select is_active from public.products where id = @id", large));

        var back = await SaveAsync(removed, Size("500 G", 560m));
        Assert.Equal(large, Assert.Single(back.GetProperty("sizes").EnumerateArray()).Id());
        Assert.Equal("Forest honey, 500 G", Assert.Single(back.GetProperty("sizes").EnumerateArray()).Text("name"));

        var deleted = await brand.Client.SendExpectingAsync(HttpMethod.Delete, $"{Path}/{saved.Id()}", null, HttpStatusCode.OK);
        Assert.Equal("removed", deleted.Text("outcome"));
        Assert.Equal(0, (await brand.Client.GetExpectingOkAsync(Path)).GetProperty("total").GetInt32());
        Assert.Empty((await brand.Client.GetExpectingOkAsync("/api/v1/products")).EnumerateArray());
        // Its name, SKU and barcode are free again, and so are those of a size that was only removed.
        var other = await HoneyAsync(brand, "Neem honey", Size("250 g", 299m, sku: "honey-250"), Size("500 g", 549m, sku: "neem-500"));
        await IntegrationDatabase.ExecuteAsync(
            "update public.products set is_active = false where id = @id", ("id", SizeOf(other, "250 g").Id()));
        await HoneyAsync(brand, "Acacia honey", Size("250 g", 299m, sku: "honey-250"));
        await HoneyAsync(brand, "Forest honey", Size("500 g", 549m, sku: "honey-500"));
    }

    [IntegrationFact]
    public async Task ChangingSeveralProductsCanBeUndone()
    {
        var brand = await factory.CreateFarmAsync("bulk");
        var category = (await brand.Client.PostExpectingAsync(
            "/api/v1/storefront/categories", new { name = "Honey", publishShiso = false, publishBranded = false }, HttpStatusCode.OK)).Id();
        var plain = await HoneyAsync(brand, "Forest honey");
        var special = await brand.Client.PostExpectingAsync(Path, new
        {
            name = "Neem honey",
            taxRatePercent = 18m,
            hsnSacCode = "0409",
            images = new[] { Photo("neem") },
            categoryIds = new[] { category },
            sizes = new[] { new { unitPrice = 399m, soldOut = true } },
        }, HttpStatusCode.Created);
        var ids = new[] { plain.Id(), special.Id() };

        async Task<string> StateAsync() => string.Join('\n', (await brand.Client.GetExpectingOkAsync(Path)).GetProperty("items").EnumerateArray().Select(i =>
            $"{i.Text("name")} {i.GetProperty("taxRatePercent")} {i.GetProperty("hsnSacCode")} {i.GetProperty("publishShiso")} "
            + $"{i.GetProperty("categories").GetArrayLength()} {string.Join(',', i.GetProperty("sizes").EnumerateArray().Select(s => s.GetProperty("soldOut")))}"));
        var before = await StateAsync();

        var changed = await brand.Client.PostExpectingAsync($"{Path}/changes", new
        {
            changes = new object[] { new { ids, taxRatePercent = 5m, hsnSacCode = "", addCategoryId = category, soldOut = true } },
        }, HttpStatusCode.OK);
        Assert.Equal(2, changed.GetProperty("changed").GetInt32());
        Assert.NotEqual(before, await StateAsync());
        Assert.Equal(5m, await IntegrationDatabase.ScalarAsync<decimal>(
            "select max(tax_rate_percent) from public.products where organization_id = @id", brand.OrganizationId));

        var undone = await brand.Client.PostExpectingAsync(
            $"{Path}/changes", new { changes = changed.GetProperty("undo") }, HttpStatusCode.OK);
        Assert.Equal(before, await StateAsync());
        Assert.Equal(2, undone.GetProperty("changed").GetInt32());

        // Shiso needs a photo, so the one without is left alone and named.
        var sold = await brand.Client.PostExpectingAsync(
            $"{Path}/changes", new { changes = new[] { new { ids, publishShiso = true } } }, HttpStatusCode.OK);
        Assert.Equal(1, sold.GetProperty("changed").GetInt32());
        Assert.Equal("Forest honey", Assert.Single(sold.GetProperty("skipped").EnumerateArray()).Text("name"));
    }

    [IntegrationFact]
    public async Task UndoBringsBackReturnDaysCategoryPlacesAndProductsWithoutAPrice()
    {
        var brand = await factory.CreateFarmAsync("exact-undo");
        var first = await HoneyAsync(brand, "Forest honey", Size("250 g", 299m));
        var second = await HoneyAsync(brand, "Neem honey", Size("250 g", 399m));
        var category = (await brand.Client.PostExpectingAsync(
            "/api/v1/storefront/categories", new { name = "Honey", groupIds = new[] { first.Id(), second.Id() } }, HttpStatusCode.OK)).Id();
        var backOn = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(9)).ToString("yyyy-MM-dd");
        await brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Path}/{first.Id()}/stock", new { soldOut = true, backOn }, HttpStatusCode.OK);
        await IntegrationDatabase.ExecuteAsync(
            "update public.products set unit_price = 0 where group_id = @id", ("id", first.Id()));

        Task<string> PlacesAsync() => IntegrationDatabase.ScalarAsync<string>(
            "select string_agg(group_id::text || sort_order, ',' order by sort_order) from public.product_group_categories where category_id = @id", category);
        var places = await PlacesAsync();

        var changed = await brand.Client.PostExpectingAsync($"{Path}/changes", new
        {
            changes = new object[] { new { ids = new[] { first.Id() }, status = "hidden", soldOut = false, removeCategoryId = category } },
        }, HttpStatusCode.OK);
        Assert.NotEqual(places, await PlacesAsync());

        var undone = await brand.Client.PostExpectingAsync(
            $"{Path}/changes", new { changes = changed.GetProperty("undo") }, HttpStatusCode.OK);
        Assert.Empty(undone.GetProperty("skipped").EnumerateArray());
        Assert.Equal(places, await PlacesAsync());
        var now = await brand.Client.GetExpectingOkAsync($"{Path}/{first.Id()}");
        Assert.Equal("on_sale", now.Text("status"));
        Assert.True(now.GetProperty("sizes")[0].GetProperty("soldOut").GetBoolean());
        Assert.Equal(backOn, now.GetProperty("sizes")[0].Text("backOn"));
    }

    [IntegrationFact]
    public async Task AFormattedDescriptionComesBackTheSameAndNewPlainWordsReplaceIt()
    {
        var brand = await factory.CreateFarmAsync("formatted");
        static object Doc(string text, string href = "https://example.com/lab") => new
        {
            type = "doc",
            content = new object[]
            {
                new { type = "heading", attrs = new { level = 2 }, content = new[] { new { type = "text", text = "About it" } } },
                new { type = "paragraph", content = new[] { new { type = "text", text, marks = new object[] { new { type = "bold" }, new { type = "link", attrs = new { href } } } } } },
            },
        };
        var product = await HoneyAsync(brand);
        async Task<JsonElement> SaveAsync(object? body, string? words, HttpStatusCode expected = HttpStatusCode.OK)
        {
            var answer = await brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Path}/{product.Id()}", new
            {
                name = "Forest honey",
                version = product.Text("version"),
                description = words,
                descriptionBody = body,
                optionNames = new[] { "Pack size" },
                sizes = product.GetProperty("sizes").EnumerateArray().Select(s => new { id = s.Id(), options = s.GetProperty("options"), unitPrice = s.GetProperty("unitPrice") }),
            }, expected);
            product = expected == HttpStatusCode.OK ? answer : product;
            return answer;
        }

        await SaveAsync(Doc("Lab tested"), null);
        Assert.Equal("About it\n\nLab tested", product.Text("description"));
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(Doc("Lab tested")), product.GetProperty("descriptionBody")));

        // Bold alone changes no words, but someone else's older page must still be told.
        var before = product.Text("version");
        await SaveAsync(Doc("Lab tested", "https://example.com/other"), null);
        Assert.NotEqual(before, product.Text("version"));

        // A spreadsheet that didn't touch the words leaves the formatting.
        await SaveAsync(null, "About it\n\nLab tested");
        Assert.Equal(JsonValueKind.Object, product.GetProperty("descriptionBody").ValueKind);
        await SaveAsync(null, "Raw");
        Assert.Equal("Raw", product.Text("description"));
        Assert.Equal(JsonValueKind.Null, product.GetProperty("descriptionBody").ValueKind);

        var refused = await SaveAsync(Doc("Lab tested", "javascript:alert(1)"), null, HttpStatusCode.BadRequest);
        Assert.True(refused.GetProperty("errors").TryGetProperty("Description", out _));

        // The older product route changes only the words.
        await SaveAsync(Doc("Lab tested"), null);
        await brand.Client.SendExpectingAsync(
            HttpMethod.Patch, $"/api/v1/products/{product.GetProperty("sizes")[0].Id()}", new { description = "Older words" }, HttpStatusCode.OK);
        product = await brand.Client.GetExpectingOkAsync($"{Path}/{product.Id()}");
        Assert.Equal("Older words", product.Text("description"));
        Assert.Equal(JsonValueKind.Null, product.GetProperty("descriptionBody").ValueKind);
    }

    [IntegrationFact]
    public async Task AnotherBrandCannotReadOrChangeAProduct()
    {
        var owner = await factory.CreateFarmAsync("own-products");
        var other = await factory.CreateFarmAsync("nosy-products");
        var product = await HoneyAsync(owner);
        var id = product.Id();

        await other.Client.SendExpectingAsync(HttpMethod.Get, $"{Path}/{id}", null, HttpStatusCode.NotFound);
        await other.Client.SendExpectingAsync(HttpMethod.Delete, $"{Path}/{id}", null, HttpStatusCode.NotFound);
        await other.Client.SendExpectingAsync(HttpMethod.Put, $"{Path}/{id}/stock", new { soldOut = true }, HttpStatusCode.NotFound);
        await other.Client.SendExpectingAsync(HttpMethod.Put, $"{Path}/{id}", new
        {
            name = "Mine now",
            version = product.Text("version"),
            sizes = new[] { new { unitPrice = 1m } },
        }, HttpStatusCode.NotFound);
        var changed = await other.Client.PostExpectingAsync(
            $"{Path}/changes", new { changes = new[] { new { ids = new[] { id }, status = "hidden" } } }, HttpStatusCode.OK);
        Assert.Equal(0, changed.GetProperty("changed").GetInt32());

        // Nor put someone else's size or category on its own product.
        var category = (await owner.Client.PostExpectingAsync(
            "/api/v1/storefront/categories", new { name = "Honey", groupIds = new[] { id } }, HttpStatusCode.OK)).Id();
        await other.Client.PostExpectingAsync(Path, new
        {
            name = "Copy",
            categoryIds = new[] { category },
            sizes = new[] { new { unitPrice = 1m } },
        }, HttpStatusCode.BadRequest);
        await other.Client.PostExpectingAsync(
            "/api/v1/storefront/categories", new { name = "Copied", groupIds = new[] { id } }, HttpStatusCode.BadRequest);

        Assert.Equal(product.Text("version"), (await owner.Client.GetExpectingOkAsync($"{Path}/{id}")).Text("version"));
    }

    [IntegrationFact]
    public async Task TheStockSwitchWorksForOneSizeAndForAll()
    {
        var brand = await factory.CreateFarmAsync("stock-switch");
        var product = await HoneyAsync(brand);

        var one = await brand.Client.SendExpectingAsync(
            HttpMethod.Put, $"{Path}/{product.Id()}/stock", new { soldOut = true, sizeIds = new[] { SizeOf(product, "1 kg").Id() } }, HttpStatusCode.OK);
        Assert.False(one.GetProperty("soldOut").GetBoolean());
        Assert.True(SizeOf(one, "1 kg").GetProperty("soldOut").GetBoolean());
        Assert.Equal(1, (await brand.Client.GetExpectingOkAsync($"{Path}?soldOut=true")).GetProperty("total").GetInt32());

        var all = await brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Path}/{product.Id()}/stock", new { soldOut = true }, HttpStatusCode.OK);
        Assert.True(all.GetProperty("soldOut").GetBoolean());
    }

    [IntegrationFact]
    public async Task AListOf300SizesArrivesWhole()
    {
        var brand = await factory.CreateFarmAsync("many-sizes");
        await IntegrationDatabase.ExecuteAsync("""
            with made as (
                insert into public.product_groups (organization_id, name, option_names)
                select @id, 'Product ' || lpad(n::text, 3, '0'), array['Pack size'] from generate_series(1, 100) n
                returning id, name)
            insert into public.products (organization_id, group_id, name, sku, product_type, option1, size_order, unit_price, currency)
            select @id, made.id, made.name, 'p' || right(made.name, 3) || '-' || size.place, 'other', size.label, size.place, 100 * size.place, 'INR'
            from made cross join (values (1, '100 g'), (2, '200 g'), (3, '500 g')) as size(place, label)
            """, ("id", brand.OrganizationId));

        Assert.Equal(300, (await brand.Client.GetExpectingOkAsync("/api/v1/products")).GetArrayLength());

        var fourth = await brand.Client.GetExpectingOkAsync($"{Path}?page=4");
        Assert.Equal(100, fourth.GetProperty("total").GetInt32());
        Assert.Equal(25, fourth.GetProperty("items").GetArrayLength());
        Assert.Equal("Product 100", fourth.GetProperty("items")[24].Text("name"));
        Assert.Equal(0, (await brand.Client.GetExpectingOkAsync($"{Path}?page=9")).GetProperty("items").GetArrayLength());
    }

    [IntegrationFact]
    public async Task OlderScreensEditTheSameProduct()
    {
        var brand = await factory.CreateFarmAsync("older-screens");
        var crop = await brand.CreateCropAsync();
        async Task<JsonElement> AddAsync(decimal grams, decimal price) => await brand.Client.PostExpectingAsync("/api/v1/products", new
        {
            name = "Pea shoots",
            sku = $"pea-{grams}",
            cropId = crop,
            targetNetWeightGrams = grams,
            unitPrice = price,
            images = new[] { new { publicUrl = "https://cdn.example/pea.jpg", storagePath = "pea.jpg" } },
        }, HttpStatusCode.Created);
        var small = await AddAsync(50m, 90m);
        Assert.Equal("Pea shoots", small.Text("name"));
        var large = await AddAsync(100m, 160m);
        Assert.Equal("Pea shoots, 100 g", large.Text("name"));
        Assert.Equal(small.GetProperty("groupId").GetGuid(), large.GetProperty("groupId").GetGuid());

        var product = await brand.Client.GetExpectingOkAsync($"{Path}/{large.GetProperty("groupId").GetGuid()}");
        Assert.Equal(["50 g", "100 g"], product.GetProperty("sizes").EnumerateArray().Select(s => s.GetProperty("options")[0].GetString()));
        var photo = Assert.Single(product.GetProperty("images").EnumerateArray()).Id();

        // Renaming one size renames them all, and a new weight renames that size.
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/products/{large.Id()}", new
        {
            name = "Pea greens, 100 g",
            targetNetWeightGrams = 120m,
            description = "Sweet",
            images = new[] { new { publicUrl = "https://cdn.example/pea.jpg", storagePath = "pea.jpg" } },
        }, HttpStatusCode.OK);
        product = await brand.Client.GetExpectingOkAsync($"{Path}/{product.Id()}");
        Assert.Equal("Pea greens", product.Text("name"));
        Assert.Equal("Sweet", product.Text("description"));
        Assert.Equal(["Pea greens, 50 g", "Pea greens, 120 g"], product.GetProperty("sizes").EnumerateArray().Select(s => s.Text("name")));
        Assert.Equal(photo, Assert.Single(product.GetProperty("images").EnumerateArray()).Id());

        await brand.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/products/{small.Id()}", new { isActive = false }, HttpStatusCode.OK);
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/products/{large.Id()}", new { isActive = false }, HttpStatusCode.OK);
        product = await brand.Client.GetExpectingOkAsync($"{Path}/{product.Id()}");
        Assert.Equal("hidden", product.Text("status"));
        Assert.Equal(2, product.GetProperty("sizes").GetArrayLength());

        await brand.Client.PostExpectingAsync(
            $"{Path}/changes", new { changes = new[] { new { ids = new[] { product.Id() }, status = "on_sale" } } }, HttpStatusCode.OK);
        Assert.Equal(2, (await brand.Client.GetExpectingOkAsync("/api/v1/products")).GetArrayLength());

        await brand.Client.SendExpectingAsync(HttpMethod.Delete, $"/api/v1/products/{small.Id()}", null, HttpStatusCode.OK);
        await brand.Client.SendExpectingAsync(HttpMethod.Delete, $"/api/v1/products/{large.Id()}", null, HttpStatusCode.OK);
        Assert.Equal(0L, await CountAsync(brand));
    }

    [IntegrationFact]
    public async Task OlderScreensKeepTheNameChannelsPhotosAndWayOfPricing()
    {
        var brand = await factory.CreateFarmAsync("older-saves");
        var saved = await brand.Client.PostExpectingAsync(Path, new
        {
            name = "Forest honey",
            optionNames = new[] { "Pack size" },
            priceIncludesTax = false,
            taxRatePercent = 5m,
            publishShiso = true,
            images = new[] { Photo("jar", 1, "500 g") }.Concat(Enumerable.Range(1, 7).Select(n => Photo($"extra-{n}"))),
            sizes = new[] { Size("250 g", 299m), Size("500 g", 549m) },
        }, HttpStatusCode.Created);
        var half = SizeOf(saved, "500 g").Id();

        // They take the size off the name and leave the comma, then send back all they read.
        async Task<JsonElement> SaveAsync(bool isActive)
        {
            var read = await brand.Client.GetExpectingOkAsync($"/api/v1/products/{half}");
            return await brand.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/products/{half}", new
            {
                name = "Forest honey,",
                isActive,
                publishShiso = read.GetProperty("publishShiso").GetBoolean(),
                images = read.GetProperty("images"),
            }, HttpStatusCode.OK);
        }

        await brand.Client.PostExpectingAsync(
            $"{Path}/changes", new { changes = new[] { new { ids = new[] { saved.Id() }, status = "hidden" } } }, HttpStatusCode.OK);
        Assert.False((await SaveAsync(isActive: false)).GetProperty("isActive").GetBoolean());
        Assert.Empty((await brand.Client.GetExpectingOkAsync("/api/v1/products")).EnumerateArray());
        Assert.True((await SaveAsync(isActive: true)).GetProperty("isActive").GetBoolean());

        var now = await brand.Client.GetExpectingOkAsync($"{Path}/{saved.Id()}");
        Assert.Equal(("Forest honey", "on_sale"), (now.Text("name"), now.Text("status")));
        Assert.True(now.GetProperty("publishShiso").GetBoolean());
        Assert.Equal(8, now.GetProperty("images").GetArrayLength());
        Assert.Equal(2, now.GetProperty("sizes").GetArrayLength());

        // A new weight renames the size, and its photo stays its photo.
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/products/{half}", new { targetNetWeightGrams = 450m }, HttpStatusCode.OK);
        now = await brand.Client.GetExpectingOkAsync($"{Path}/{saved.Id()}");
        Assert.Equal("450 g", now.GetProperty("images")[0].Text("optionValue"));

        // A size added there joins the same product, with GST on top like the others.
        var added = await brand.Client.PostExpectingAsync("/api/v1/products", new
        {
            name = "Forest honey,",
            sku = "honey-1kg",
            productType = "other",
            targetNetWeightGrams = 1000m,
            unitPrice = 999m,
        }, HttpStatusCode.Created);
        Assert.Equal(saved.Id(), added.GetProperty("groupId").GetGuid());
        Assert.False(added.GetProperty("priceIncludesTax").GetBoolean());
    }

    [IntegrationFact]
    public async Task AGrowersMixKeepsItsCropsInEverySize()
    {
        var farm = await factory.CreateFarmAsync("mix-sizes");
        var (pea, radish) = (await farm.CreateCropAsync(), await farm.CreateCropAsync("Radish"));

        var saved = await farm.Client.PostExpectingAsync(Path, new
        {
            name = "Salad mix",
            optionNames = new[] { "Pack size" },
            blendItems = new[] { new { cropId = pea, percentage = 60m }, new { cropId = radish, percentage = 40m } },
            sizes = new[] { Size("50 g", 90m), Size("100 g", 160m) },
        }, HttpStatusCode.Created);
        Assert.Equal("blend_mix_cut", saved.Text("productType"));
        Assert.Equal(10, saved.GetProperty("shelfLifeDays").GetInt32());

        var more = await farm.Client.SendExpectingAsync(HttpMethod.Put, $"{Path}/{saved.Id()}", new
        {
            name = "Salad mix",
            optionNames = new[] { "Pack size" },
            version = saved.Text("version"),
            sizes = new[]
            {
                Size("50 g", 90m, id: SizeOf(saved, "50 g").Id()),
                Size("100 g", 160m, id: SizeOf(saved, "100 g").Id()),
                Size("200 g", 300m),
            },
        }, HttpStatusCode.OK);

        Assert.Equal(3, more.GetProperty("sizes").GetArrayLength());
        Assert.Equal(6L, await CountAsync(farm, "product_recipe_items"));
        await farm.Client.PostExpectingAsync(Path, new
        {
            name = "Half a mix",
            blendItems = new[] { new { cropId = pea, percentage = 60m } },
            sizes = new[] { new { unitPrice = 90m } },
        }, HttpStatusCode.BadRequest);
    }

    [IntegrationFact]
    public async Task TheBrandsGstRateReachesEveryProductWithoutItsOwn()
    {
        var brand = await factory.CreateFarmAsync("brand-gst");
        var follows = await HoneyAsync(brand, "Forest honey", Size("250 g", 299m));
        var own = await brand.Client.PostExpectingAsync(
            Path, new { name = "Gift box", taxRatePercent = 18m, sizes = new[] { new { unitPrice = 999m } } }, HttpStatusCode.Created);

        await brand.Client.SendExpectingAsync(HttpMethod.Patch, "/api/v1/organization", new { defaultTaxRatePercent = 101m }, HttpStatusCode.BadRequest);
        var settings = await brand.Client.SendExpectingAsync(
            HttpMethod.Patch, "/api/v1/organization", new { defaultTaxRatePercent = 5m }, HttpStatusCode.OK);
        Assert.Equal(5m, settings.GetProperty("defaultTaxRatePercent").GetDecimal());

        var rates = (await brand.Client.GetExpectingOkAsync("/api/v1/products")).EnumerateArray()
            .ToDictionary(p => p.GetProperty("groupId").GetGuid(), p => p.GetProperty("taxRatePercent").GetDecimal());
        Assert.Equal((5m, 18m), (rates[follows.Id()], rates[own.Id()]));
        Assert.Equal(5m, (await brand.Client.GetExpectingOkAsync($"{Path}/{follows.Id()}")).GetProperty("defaultTaxRatePercent").GetDecimal());
    }

    [IntegrationFact]
    public async Task AnOfferShowsTheLowestPriceOfThe30DaysBefore()
    {
        var brand = await factory.CreateFarmAsync("offer");
        var saved = await HoneyAsync(brand, "Forest honey", Size("250 g", 299m));
        var sizeId = SizeOf(saved, "250 g").Id();
        await IntegrationDatabase.ExecuteAsync(
            "update public.product_price_history set changed_at = now() - interval '40 days' where product_id = @id", ("id", sizeId));

        var offer = await brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Path}/{saved.Id()}", new
        {
            name = "Forest honey",
            optionNames = new[] { "Pack size" },
            version = saved.Text("version"),
            sizes = new[] { new { id = sizeId, options = new[] { "250 g" }, unitPrice = 320m, salePrice = 280m } },
        }, HttpStatusCode.OK);

        var size = SizeOf(offer, "250 g");
        Assert.Equal(280m, size.GetProperty("priceToday").GetDecimal());
        Assert.Equal(299m, size.GetProperty("lowestPrice30Days").GetDecimal());
        // An offer with no start begins today, so the 30 days have a day to count from.
        Assert.NotEqual(JsonValueKind.Null, size.GetProperty("saleStartsOn").ValueKind);

        // Staff orders take today's price without needing permission to change it.
        var order = await brand.Client.PostExpectingAsync("/api/v1/orders", new
        {
            customerId = await brand.CreateCustomerAsync(),
            facilityId = brand.RequireFacility(),
            targetDeliveryDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(3)),
            lines = new[] { new { productId = sizeId, quantityOrdered = 1 } },
        }, HttpStatusCode.Created);
        Assert.Equal(280m, order.GetProperty("totalAmount").GetDecimal());
    }

    private static string Day(int fromNow) => DateOnly.FromDateTime(DateTime.UtcNow.AddDays(fromNow)).ToString("yyyy-MM-dd");

    private static object Offer(JsonElement size, decimal? salePrice, string? starts = null, string? ends = null, decimal? seen = null) => new
    {
        id = size.Id(),
        salePrice,
        saleStartsOn = starts,
        saleEndsOn = ends,
        priceSeen = salePrice is null ? (decimal?)null : seen ?? size.GetProperty("unitPrice").GetDecimal(),
    };

    private static Task<JsonElement> ChangeOffersAsync(HttpClient client, params object[] offers) =>
        client.PostExpectingAsync($"{Path}/changes", new { changes = new[] { new { offers } } }, HttpStatusCode.OK);

    /// <summary>Every size's offer as saved, so an undo can be compared to the letter.</summary>
    private static Task<string> OffersAsync(TestFarm brand) => IntegrationDatabase.ScalarAsync<string>("""
        select string_agg(concat_ws(' ', name, coalesce(sale_price::text, '-'), coalesce(sale_starts_on::text, '-'), coalesce(sale_ends_on::text, '-')), E'\n' order by name, id)
        from public.products where organization_id = @id
        """, brand.OrganizationId);

    [IntegrationFact]
    public async Task ManySizesGoOnOfferTogetherAndUndoPutsThemBack()
    {
        var brand = await factory.CreateFarmAsync("offers");
        var honey = await HoneyAsync(brand);
        var ghee = await HoneyAsync(brand, "Ghee", Size("500 g", 650m));
        var before = await OffersAsync(brand);

        var changed = await ChangeOffersAsync(
            brand.Client,
            Offer(SizeOf(honey, "250 g"), 269m, Day(2), Day(9)),
            Offer(SizeOf(honey, "500 g"), 494m, Day(2), Day(9)),
            Offer(SizeOf(ghee, "500 g"), 585.004m));
        Assert.Equal((2, 3), (changed.GetProperty("changed").GetInt32(), changed.GetProperty("offers").GetInt32()));
        Assert.Empty(changed.GetProperty("skipped").EnumerateArray());

        var now = await brand.Client.GetExpectingOkAsync($"{Path}/{honey.Id()}");
        Assert.Equal((Day(2), Day(9)), (SizeOf(now, "250 g").Text("saleStartsOn"), SizeOf(now, "250 g").Text("saleEndsOn")));
        Assert.Equal(299m, SizeOf(now, "250 g").GetProperty("priceToday").GetDecimal());
        Assert.Equal(JsonValueKind.Null, SizeOf(now, "1 kg").GetProperty("salePrice").ValueKind);
        // With no start it begins today, like an offer set on the product's own page.
        var onNow = SizeOf(await brand.Client.GetExpectingOkAsync($"{Path}/{ghee.Id()}"), "500 g");
        Assert.Equal(585m, onNow.GetProperty("priceToday").GetDecimal());
        Assert.NotEqual(JsonValueKind.Null, onNow.GetProperty("saleStartsOn").ValueKind);
        // Someone with the product open is told it changed, instead of saving over the offer.
        Assert.NotEqual(honey.Text("version"), now.Text("version"));

        var on = await OffersAsync(brand);
        var ended = await ChangeOffersAsync(brand.Client, Offer(SizeOf(honey, "250 g"), null), Offer(SizeOf(honey, "500 g"), null), Offer(SizeOf(honey, "1 kg"), null));
        // The third had no offer to end.
        Assert.Equal((1, 2), (ended.GetProperty("changed").GetInt32(), ended.GetProperty("offers").GetInt32()));
        await brand.Client.PostExpectingAsync($"{Path}/changes", new { changes = ended.GetProperty("undo") }, HttpStatusCode.OK);
        Assert.Equal(on, await OffersAsync(brand));

        await brand.Client.PostExpectingAsync($"{Path}/changes", new { changes = changed.GetProperty("undo") }, HttpStatusCode.OK);
        Assert.Equal(before, await OffersAsync(brand));
    }

    [IntegrationFact]
    public async Task AnOfferIsLeftOffWhatItNoLongerFits()
    {
        var brand = await factory.CreateFarmAsync("offers-skip");
        var honey = await HoneyAsync(brand);
        var ghee = await HoneyAsync(brand, "Ghee", Size("250 g", 350m), Size("500 g", 650m));

        // Someone changed the price while the offer was being worked out. The rest is still saved.
        var moved = await ChangeOffersAsync(brand.Client, Offer(SizeOf(honey, "250 g"), 249m, seen: 279m), Offer(SizeOf(honey, "500 g"), 494m), Offer(SizeOf(ghee, "500 g"), 650m));
        Assert.Equal(1, moved.GetProperty("offers").GetInt32());
        Assert.Equal(["Forest honey, 250 g", "Ghee, 500 g"], moved.GetProperty("skipped").EnumerateArray().Select(s => s.Text("name")).Order());

        // One product keeps one pair of dates.
        var other = await ChangeOffersAsync(brand.Client, Offer(SizeOf(honey, "1 kg"), 899m, Day(5), Day(9)), Offer(SizeOf(ghee, "250 g"), 299m, Day(5), Day(9)));
        Assert.Equal(1, other.GetProperty("offers").GetInt32());
        var left = Assert.Single(other.GetProperty("skipped").EnumerateArray());
        Assert.Equal((honey.Id(), "Forest honey"), (left.Id(), left.Text("name")));

        // Changing both together is fine.
        var both = await ChangeOffersAsync(brand.Client, Offer(SizeOf(honey, "1 kg"), 899m, Day(5), Day(9)), Offer(SizeOf(honey, "500 g"), 499m, Day(5), Day(9)));
        Assert.Equal(2, both.GetProperty("offers").GetInt32());
        Assert.Empty(both.GetProperty("skipped").EnumerateArray());
    }

    [IntegrationFact]
    public async Task AnOldOfferOnAnotherSizeGivesWayAndUndoBringsItBack()
    {
        var brand = await factory.CreateFarmAsync("offers-old");
        var honey = await HoneyAsync(brand);
        await IntegrationDatabase.ExecuteAsync(
            "update public.products set sale_price = 900, sale_starts_on = current_date - 30, sale_ends_on = current_date - 20 where id = @id",
            ("id", SizeOf(honey, "1 kg").Id()));
        var before = await OffersAsync(brand);

        var changed = await ChangeOffersAsync(brand.Client, Offer(SizeOf(honey, "250 g"), 269m, ends: Day(9)));
        Assert.Empty(changed.GetProperty("skipped").EnumerateArray());
        var now = await brand.Client.GetExpectingOkAsync($"{Path}/{honey.Id()}");
        Assert.Equal(JsonValueKind.Null, SizeOf(now, "1 kg").GetProperty("saleEndsOn").ValueKind);

        // The old offer is over, and still comes back as it was.
        await brand.Client.PostExpectingAsync($"{Path}/changes", new { changes = changed.GetProperty("undo") }, HttpStatusCode.OK);
        Assert.Equal(before, await OffersAsync(brand));
    }

    [IntegrationFact]
    public async Task OffersThatMakeNoSenseAreRefusedWhole()
    {
        var brand = await factory.CreateFarmAsync("offers-wrong");
        var honey = await HoneyAsync(brand);
        var size = SizeOf(honey, "250 g");
        var before = await OffersAsync(brand);
        object[] wrong =
        [
            new { offers = Array.Empty<object>() },
            new { offers = new[] { Offer(size, 0m) } },
            new { offers = new[] { Offer(size, 0.004m) } },
            new { offers = new[] { Offer(size, 269m, Day(9), Day(5)) } },
            new { offers = new[] { Offer(size, 269m, Day(-9), Day(-5)) } },
            new { offers = new[] { Offer(size, null, Day(1)) } },
            new { offers = new[] { new { id = size.Id(), salePrice = 269m } } },
            new { offers = new[] { Offer(size, 269m), Offer(size, 259m) } },
            new { offers = new[] { Offer(size, 269m) }, status = "hidden" },
            new { offers = new[] { Offer(size, 269m) }, ids = new[] { honey.Id() } },
        ];
        foreach (var change in wrong)
        {
            // A good change beside it isn't saved either.
            await brand.Client.PostExpectingAsync($"{Path}/changes", new
            {
                changes = new[] { new { offers = new[] { Offer(SizeOf(honey, "500 g"), 494m) } }, change },
            }, HttpStatusCode.BadRequest);
        }

        Assert.Equal(before, await OffersAsync(brand));
    }

    [IntegrationFact]
    public async Task OnlyTheBrandsOwnPeopleWhoManageProductsChangeOffers()
    {
        var owner = await factory.CreateFarmAsync("offers-own");
        var other = await factory.CreateFarmAsync("offers-nosy");
        var honey = await HoneyAsync(owner);
        var size = SizeOf(honey, "250 g");
        await ChangeOffersAsync(owner.Client, Offer(size, 269m));
        var before = await OffersAsync(owner);

        foreach (var offer in new[] { Offer(size, 1m), Offer(size, null) })
        {
            var changed = await ChangeOffersAsync(other.Client, offer);
            Assert.Equal((0, 0), (changed.GetProperty("changed").GetInt32(), changed.GetProperty("offers").GetInt32()));
            // Nothing in the answer gives away that it exists.
            Assert.Empty(changed.GetProperty("skipped").EnumerateArray());
            Assert.Empty(changed.GetProperty("undo").EnumerateArray());
        }

        // An undo is only a change, so it can't be used to get around that.
        await other.Client.PostExpectingAsync(
            $"{Path}/changes", new { changes = new[] { new { offers = new[] { Offer(size, 1m) }, undo = true } } }, HttpStatusCode.OK);

        using var viewer = await factory.MemberAsync(owner, "catalog", "view");
        await viewer.PostExpectingAsync($"{Path}/changes", new { changes = new[] { new { offers = new[] { Offer(size, null) } } } }, HttpStatusCode.Forbidden);
        Assert.Equal(before, await OffersAsync(owner));
    }

    [IntegrationFact]
    public async Task MoreThan500ProductsGoOnOfferInOneGo()
    {
        var brand = await factory.CreateFarmAsync("offers-many");
        // Each has a second size with an old offer, which gives way. So undo has twice as many sizes as were asked for.
        await IntegrationDatabase.ExecuteAsync("""
            with made as (
                insert into public.product_groups (organization_id, name, option_names)
                select @org, 'Jar ' || n, array['Pack size'] from generate_series(1, 2100) n
                returning id, name)
            insert into public.products (organization_id, group_id, name, sku, product_type, option1, unit_price, currency, sale_price, sale_starts_on, sale_ends_on)
            select @org, made.id, made.name || ', ' || size.name, lower(replace(made.name || ' ' || size.name, ' ', '-')), 'other', size.name, size.price, 'INR',
                   size.offer, size.starts, size.ends
            from made, (values
                ('250 g', 200, null::numeric, null::date, null::date),
                ('500 g', 400, 350, current_date - 30, current_date - 20)) as size(name, price, offer, starts, ends)
            """, ("org", brand.OrganizationId));
        var before = await OffersAsync(brand);
        var ids = (await IntegrationDatabase.ScalarAsync<Guid[]>(
            "select array_agg(id) from public.products where organization_id = @id and unit_price = 200", brand.OrganizationId))!;

        // One request, in parts of up to 2,000.
        var changed = await brand.Client.PostExpectingAsync($"{Path}/changes", new
        {
            changes = ids.Chunk(2000).Select(part => new { offers = part.Select(id => new { id, salePrice = 180m, priceSeen = 200m }) }),
        }, HttpStatusCode.OK);
        Assert.Equal((2100, 2100), (changed.GetProperty("changed").GetInt32(), changed.GetProperty("offers").GetInt32()));
        Assert.Equal(2100, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.products where organization_id = @id and sale_price = 180", brand.OrganizationId));

        await brand.Client.PostExpectingAsync($"{Path}/changes", new { changes = changed.GetProperty("undo") }, HttpStatusCode.OK);
        Assert.Equal(before, await OffersAsync(brand));
    }
}
