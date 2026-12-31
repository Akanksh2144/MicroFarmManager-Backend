using System.Globalization;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

/// <summary>
/// The same baskets, for a brand and for a farm, bought in both apps and typed in by staff, must keep adding up to
/// what they did before every order went through OrderPlacement. The answers are in OrderTotals.txt, written by the
/// code that came before it. To write them again after a change that is meant, run with <c>ORDER_TOTALS_WRITE=1</c>.
/// <c>ORDER_TOTALS_FULL=path</c> also writes every saved column, to compare two versions of the server.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class OrderTotalsTests(ApiFactory factory)
{
    private const int AppBaskets = 40;
    private const int StaffBaskets = 60;
    private static readonly DateOnly Today = BrandShop.Today;

    // Price, tax, whether the tax is inside, and an offer that is on, over or not started.
    private static readonly (string Sku, decimal Price, decimal Tax, bool Inside, decimal? Offer, int From, int To)[] Products =
    [
        ("honey", 499m, 5m, true, null, 0, 0),
        ("dal", 100m, 0m, false, null, 0, 0),
        ("ghee", 1249.50m, 12m, true, 1099.99m, -1, 1),
        ("jam", 33.33m, 18m, false, null, 0, 0),
        ("tea", 0.99m, 5m, false, 0.49m, 0, 0),
        ("oil", 215.75m, 5m, true, 199m, 1, 5),
        ("nuts", 777.77m, 12m, false, 650.65m, -9, -1),
        ("rice", 64.05m, 5m, true, 60m, 0, 9),
    ];

    private static readonly (string Code, int? Percent, decimal? Amount, decimal? Most, decimal? Least)[] Coupons =
    [
        ("TEN", 10, null, null, null), ("THIRD", 33, null, null, null), ("FLAT75", null, 75m, null, null),
        ("CAP50", 40, null, 50m, null), ("BIG", 15, null, null, 1000m), ("ALL", 100, null, null, null),
    ];

    [IntegrationFact]
    public async Task EveryBasketStillAddsUpToWhatItDid()
    {
        var totals = new StringBuilder();
        var full = new StringBuilder();
        foreach (var isFarm in new[] { false, true })
        {
            var kind = isFarm ? "farm" : "brand";
            var brand = isFarm ? await factory.CreateFarmAsync("totals-farm") : await factory.CreateBrandAsync("totals-brand");
            var ids = await StockShelvesAsync(brand);
            foreach (var scope in new[] { "shiso", "branded" })
            {
                await AppAsync(brand, ids, scope, $"{kind} {scope}", totals, full);
            }

            await StaffAsync(brand, ids, $"{kind} staff", totals, full);
        }

        var path = Path.Combine(Folder(), "OrderTotals.txt");
        if (Environment.GetEnvironmentVariable("ORDER_TOTALS_FULL") is { Length: > 0 } fullPath)
        {
            await File.WriteAllTextAsync(fullPath, full.ToString());
        }

        if (Environment.GetEnvironmentVariable("ORDER_TOTALS_WRITE") == "1")
        {
            await File.WriteAllTextAsync(path, totals.ToString());
        }

        var expected = (await File.ReadAllTextAsync(path)).ReplaceLineEndings("\n").Split('\n');
        var actual = totals.ToString().Split('\n');
        Assert.Equal(expected.Length, actual.Length);
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i], actual[i]);
        }
    }

    private async Task AppAsync(
        TestFarm brand, Dictionary<string, Guid> ids, string scope, string label, StringBuilder totals, StringBuilder full)
    {
        var random = new Random(41);
        var address = Guid.Empty;
        HttpClient? client = null;
        for (var i = 0; i < AppBaskets; i++)
        {
            if (i % 10 == 0)
            {
                (client, address) = await ShopperAsync(brand, scope);
            }

            var lines = Pick(random).Select(sku => new { productId = ids[sku], quantity = random.Next(1, 7) }).ToArray();
            var coupon = random.Next(3) == 0 ? null : Coupons[random.Next(Coupons.Length)].Code;
            var body = new Dictionary<string, object?>
            {
                ["scope"] = scope, ["organizationId"] = brand.OrganizationId, ["addressId"] = address,
                ["deliveryDate"] = Today.AddDays(1), ["lines"] = lines, ["couponCode"] = coupon,
            };
            var (quoted, quote) = await SendAsync(client!, "/api/v1/app/quote", body);
            body["method"] = "cod";
            body["clientRequestId"] = Guid.NewGuid();
            var (status, placed) = await SendAsync(client!, "/api/v1/app/checkout", body);
            var name = $"{label} {i:00} {coupon ?? "-"}";
            totals.Append(name).Append(" quote ").Append(quoted == 200 ? Sums(quote) : Refusal(quoted, quote));
            await WriteAsync(name, status, placed, "orderId", totals, full);
            if (quoted == 200 && status == 201)
            {
                // What the shopper saw is what's saved, to the paisa.
                Assert.Equal(
                    Sums(quote).Split(' ')[1],
                    await IntegrationDatabase.ScalarAsync<string>(
                        "select discount_amount::text from public.sales_orders where id = @id", placed.GetProperty("orderId").GetGuid()));
            }
        }
    }

    private static async Task StaffAsync(
        TestFarm brand, Dictionary<string, Guid> ids, string label, StringBuilder totals, StringBuilder full)
    {
        var random = new Random(42);
        // A shopper, a cafe with a usual discount, and a chain whose second outlet has its own.
        var people = new List<(Guid Id, Guid? Outlet)>();
        foreach (var discount in new[] { 0m, 7.5m, 12.25m })
        {
            var id = await brand.CreateCustomerAsync($"Customer {discount.ToString(CultureInfo.InvariantCulture)}");
            await IntegrationDatabase.ExecuteAsync(
                "update public.customers set standard_discount_percent = @discount where id = @id", ("discount", discount), ("id", id));
            people.Add((id, null));
        }

        var outlet = await IntegrationDatabase.ScalarAsync<Guid>("""
            insert into public.customer_locations (
                organization_id, customer_id, name, status, is_primary, address_line1, city, postal_code, country, contact_name, standard_discount_percent)
            values (@org, @customer, 'Airport', 'active', false, '9 Runway', 'Bengaluru', '560300', 'IN', 'Meena', 20)
            returning id
            """, ("org", brand.OrganizationId), ("customer", people[2].Id));
        people.Add((people[2].Id, outlet));

        for (var i = 0; i < StaffBaskets; i++)
        {
            var (customerId, customerLocationId) = people[random.Next(people.Count)];
            var lines = Pick(random).Select(sku =>
            {
                var line = new Dictionary<string, object?> { ["productId"] = ids[sku], ["quantityOrdered"] = random.Next(1, 9) };
                switch (random.Next(8))
                {
                    case 0: line["discountPercent"] = random.Next(0, 101); break;
                    case 1: line["unitPrice"] = Math.Round(random.Next(1, 90000) / 100m, 2); break;
                    case 2: line["taxRatePercent"] = 18; break;
                    case 3: line["notes"] = "  Extra ice "; break;
                }

                return line;
            }).ToList();
            var body = new Dictionary<string, object?>
            {
                ["customerId"] = customerId, ["customerLocationId"] = customerLocationId, ["targetDeliveryDate"] = Today.AddDays(1),
                ["status"] = random.Next(4) == 0 ? "draft" : "confirmed", ["lines"] = lines,
            };
            switch (random.Next(6))
            {
                case 0: body["deliveryFee"] = 40; break;
                case 1: body["discountPercent"] = random.Next(0, 101); break;
                case 2: body["deliveryFee"] = 25.5m; body["discountPercent"] = 12.5m; break;
                case 3: body["paymentMethod"] = "later"; break;
            }

            var name = $"{label} {i:00}";
            totals.Append(name);
            var (status, placed) = await SendAsync(brand.Client, "/api/v1/orders", body);
            await WriteAsync(name, status, placed, "id", totals, full);
        }

        // Orders that are refused, with what the person is told.
        var gone = Guid.NewGuid();
        await IntegrationDatabase.ExecuteAsync("update public.products set is_active = false where id = @id", ("id", ids["tea"]));
        var refused = new (string Name, object Line, string? Currency)[]
        {
            ("missing", new { productId = gone, quantityOrdered = 1 }, null),
            ("inactive", new { productId = ids["tea"], quantityOrdered = 1 }, null),
            ("none", new { productId = ids["dal"], quantityOrdered = 0 }, null),
            ("negative", new { productId = ids["dal"], quantityOrdered = 1, unitPrice = -1 }, null),
            ("tax", new { productId = ids["dal"], quantityOrdered = 1, taxRatePercent = 101 }, null),
            ("discount", new { productId = ids["dal"], quantityOrdered = 1, discountPercent = 101 }, null),
            ("dollars", new { productId = ids["dal"], quantityOrdered = 1 }, "USD"),
            ("dollar price", new { productId = ids["dal"], quantityOrdered = 3, unitPrice = 1.255m }, "USD"),
        };
        foreach (var (name, line, currency) in refused)
        {
            totals.Append(label).Append(' ').Append(name);
            var (status, placed) = await SendAsync(brand.Client, "/api/v1/orders", new
            {
                customerId = people[0].Id, targetDeliveryDate = Today.AddDays(1), currency, lines = new[] { line },
            });
            await WriteAsync($"{label} {name}", status, placed, "id", totals, full);
        }
    }

    /// <summary>One line of what was saved, and with ORDER_TOTALS_FULL every column of it.</summary>
    private static async Task WriteAsync(string name, int status, JsonElement body, string idName, StringBuilder totals, StringBuilder full)
    {
        if (status != 201)
        {
            totals.Append(' ').Append(Refusal(status, body)).Append('\n');
            full.Append(name).Append(' ').Append(Refusal(status, body)).Append('\n');
            return;
        }

        var id = body.GetProperty(idName).GetGuid();
        totals.Append(" saved ").Append(await SumsAsync(id)).Append('\n');
        full.Append(name).Append(' ').Append(await EveryColumnAsync(id)).Append('\n');
    }

    /// <summary>What an order was saved as: its sums, then each line's.</summary>
    internal static Task<string> SumsAsync(Guid orderId) => IntegrationDatabase.ScalarAsync<string>("""
        select concat_ws(' ', status, payment_status, subtotal_amount, discount_amount, tax_amount, total_amount) || ' = '
            || (select string_agg(concat_ws(' ', product_sku, quantity_ordered, unit_price, tax_rate_percent,
                                 case when discount_percent = round(discount_percent, 2) then round(discount_percent, 2) else trim_scale(discount_percent) end, line_total), ', ' order by line_number)
                from public.sales_order_lines where sales_order_id = so.id)
        from public.sales_orders so where id = @id
        """, orderId);

    /// <summary>Everything saved for an order, with what differs on every run replaced by "set".</summary>
    internal static Task<string> EveryColumnAsync(Guid orderId) => IntegrationDatabase.ScalarAsync<string>("""
        select jsonb_build_object(
            'order', (select jsonb_object_agg(key, case when key = any(array['id','organization_id','facility_id','customer_id','order_number','created_at',
                    'updated_at','confirmed_at','delivery_phone','delivery_email','internal_notes','updated_by_user_id','consumer_user_id','client_request_id',
                    'customer_location_id','order_date','target_delivery_date']) then '"set"' else value end)
                from jsonb_each(jsonb_strip_nulls(to_jsonb(so)))),
            'lines', (select jsonb_agg(jsonb_strip_nulls(to_jsonb(l)) - array['id','organization_id','sales_order_id','product_id','created_at','updated_at','updated_by_user_id']
                    || jsonb_build_object('product', l.product_id is not null, 'by', l.updated_by_user_id is not null) order by l.line_number)
                from public.sales_order_lines l where l.sales_order_id = so.id),
            'history', (select jsonb_agg(concat_ws(' ', e.kind, e.from_status, e.to_status, e.detail, e.actor_user_id is not null) order by e.created_at, e.kind)
                from public.sales_order_events e where e.sales_order_id = so.id),
            'coupon', (select jsonb_agg(r.code || ' ' || r.discount_amount) from public.storefront_coupon_redemptions r where r.sales_order_id = so.id))::text
        from public.sales_orders so where id = @id
        """, orderId);

    private static IEnumerable<string> Pick(Random random) =>
        Products.OrderBy(_ => random.Next()).Take(random.Next(1, 5)).Select(p => p.Sku).ToList();

    private static async Task<(int Status, JsonElement Body)> SendAsync(HttpClient client, string url, object body)
    {
        using var response = await client.PostAsJsonAsync(url, body);
        return ((int)response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>());
    }

    private static string Sums(JsonElement quote) => string.Join(' ', new[] { "subtotal", "discount", "tax", "deliveryFee", "total" }
        .Select(name => quote.GetProperty(name).GetDecimal().ToString("0.00", CultureInfo.InvariantCulture)));

    private static string Refusal(int status, JsonElement body) => body.TryGetProperty("errors", out var errors)
        ? $"{status} {errors.EnumerateObject().First().Name}: {errors.EnumerateObject().First().Value[0].GetString()}"
        : $"{status} {body.GetProperty("detail").GetString()}";

    private static async Task<Dictionary<string, Guid>> StockShelvesAsync(TestFarm brand)
    {
        var ids = new Dictionary<string, Guid>();
        foreach (var (sku, price, tax, inside, offer, from, to) in Products)
        {
            ids[sku] = await IntegrationDatabase.ScalarAsync<Guid>("""
                with made as (
                    insert into public.product_groups (organization_id, name, tax_rate_percent, publish_shiso, publish_branded)
                    values (@org, initcap(@sku), @tax, true, true) returning id)
                insert into public.products (
                    organization_id, group_id, name, sku, product_type, unit_price, currency, price_includes_tax,
                    sale_price, sale_starts_on, sale_ends_on, publish_shiso, publish_branded)
                select @org, made.id, initcap(@sku), @sku, 'other', @price, 'INR', @inside,
                       @offer::numeric, case when @offer::numeric is not null then @from::date end, case when @offer::numeric is not null then @to::date end, true, true
                from made returning id
                """,
                ("org", brand.OrganizationId), ("sku", sku), ("price", price), ("tax", tax), ("inside", inside), ("offer", offer),
                ("from", Today.AddDays(from)), ("to", Today.AddDays(to)));
        }

        foreach (var (code, percent, amount, most, least) in Coupons)
        {
            await IntegrationDatabase.ExecuteAsync("""
                insert into public.storefront_coupons (organization_id, code, percent, amount, max_discount, min_amount, publish_shiso, publish_branded)
                values (@org, @code, @percent, @amount, @most, @least, true, true)
                """,
                ("org", brand.OrganizationId), ("code", code), ("percent", percent), ("amount", amount), ("most", most), ("least", least));
        }

        await IntegrationDatabase.ExecuteAsync("""
            insert into public.branded_app_settings (organization_id, delivery_charge, free_delivery_limit, online_payments_enabled, cod_enabled)
            values (@id, 35.5, 1500, true, true);
            update public.organizations set branded_app_status = 'active' where id = @id;
            """, ("id", brand.OrganizationId));
        await brand.AddDeliveryAreaAsync("560001");
        return ids;
    }

    private async Task<(HttpClient Client, Guid AddressId)> ShopperAsync(TestFarm brand, string scope)
    {
        var email = $"totals-{Guid.NewGuid():N}@example.com";
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.shiso_customers (user_id, name, phone, email) values (@id, 'Asha Rao', @phone, @email);
            insert into public.app_accounts (user_id, app_id) values (@id, @app);
            insert into public.app_customer_addresses (user_id, label, line1, city, pincode) values (@id, 'Home', '12 Lake Road', 'Bengaluru', '560001');
            """,
            ("id", userId), ("phone", $"+919{Random.Shared.NextInt64(0, 1_000_000_000):000000000}"), ("email", email),
            ("app", scope == "shiso" ? "shiso" : $"branded:{brand.OrganizationId:D}"));
        return (
            factory.CreateClient(TestTokens.Issue(userId, email)),
            await IntegrationDatabase.ScalarAsync<Guid>("select id from public.app_customer_addresses where user_id = @id", userId));
    }

    private static string Folder([CallerFilePath] string file = "") => Path.GetDirectoryName(file)!;
}
