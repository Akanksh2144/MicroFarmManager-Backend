using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

/// <summary>
/// The same Shopify orders, WooCommerce orders and spreadsheet stops must keep being saved as they were before imports
/// went through OrderPlacement. The answers are in ImportTotals.txt, written by the code that came before it. To write
/// them again after a change that is meant, run with <c>ORDER_TOTALS_WRITE=1</c>. <c>IMPORT_TOTALS_FULL=path</c> also
/// writes every saved column, to compare two versions of the server.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed partial class ImportTotalsTests(ApiFactory factory)
{
    private const int Baskets = 40;
    private static readonly decimal[] Rates = [0m, 5m, 12m, 18m, 40m];
    private static readonly string[] Skus = ["honey", "dal", "ghee", "jam", "tea", "oil", "nuts", "rice"];

    [IntegrationFact]
    public async Task EveryImportIsStillSavedAsItWas()
    {
        var totals = new StringBuilder();
        var full = new StringBuilder();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var importer = scope.ServiceProvider.GetRequiredService<StorefrontOrderImporter>();
            foreach (var provider in new[] { StorefrontProviders.Shopify, StorefrontProviders.WooCommerce })
            {
                foreach (var autoConfirm in new[] { true, false })
                {
                    var target = await ConnectAsync(provider, autoConfirm);
                    var random = new Random(43);
                    for (var i = 0; i < Baskets / 2; i++)
                    {
                        var order = provider == StorefrontProviders.Shopify ? Shopify(random, i) : WooCommerce(random, i);
                        var outcome = await importer.ImportAsync(target, order, CancellationToken.None);
                        await WriteAsync($"{provider} {(autoConfirm ? "confirmed" : "checked first")} {i:00}", outcome, totals, full);
                    }
                }
            }
        }

        await SpreadsheetAsync(totals, full);

        var path = Path.Combine(Folder(), "ImportTotals.txt");
        if (Environment.GetEnvironmentVariable("IMPORT_TOTALS_FULL") is { Length: > 0 } fullPath)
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

    private async Task SpreadsheetAsync(StringBuilder totals, StringBuilder full)
    {
        var farm = await factory.CreateFarmAsync("totals-sheet");
        var day = BrandShop.Today.AddDays(1);
        object Stop(string name, string? phone, string? address, string? pack, string? orderId) => new
        {
            name, phone, address, packDetails = pack, orderId, latitude = 17.4123456, longitude = 78.3654321,
            email = $"{name.ToLowerInvariant()}@example.test",
        };
        await farm.Client.PostExpectingAsync("/api/v1/deliveries/import", new
        {
            date = day,
            stops = new[]
            {
                Stop("Asha", "9876500001", "12 Lake Road", "2 packs sunflower, 1 pack radish", null),
                Stop("Bala", "9876500002", null, "   ", null),
                Stop("Chitra", null, "7 Hill Street", new string('p', 400), "MGM-7"),
            },
        }, System.Net.HttpStatusCode.OK);
        foreach (var name in new[] { "Asha", "Bala", "Chitra" })
        {
            var id = await IntegrationDatabase.ScalarAsync<Guid>(
                "select id from public.sales_orders where organization_id = @org and delivery_recipient_name = @name",
                ("org", farm.OrganizationId), ("name", name));
            await WriteAsync($"spreadsheet {name}", new(ImportStatuses.Imported, id, [], null), totals, full);
        }
    }

    private static async Task WriteAsync(string name, ImportOutcome outcome, StringBuilder totals, StringBuilder full)
    {
        if (outcome.SalesOrderId is not { } id)
        {
            totals.Append(name).Append(' ').Append(outcome.Status).Append(' ').Append(outcome.Error).Append('\n');
            full.Append(name).Append(' ').Append(outcome.Status).Append(' ').Append(outcome.Error).Append('\n');
            return;
        }

        var note = await IntegrationDatabase.ScalarAsync<string>("select coalesce(internal_notes, '') from public.sales_orders where id = @id", id);
        totals.Append(name).Append(' ').Append(await OrderTotalsTests.SumsAsync(id)).Append(" | ").Append(Day().Replace(note, "DAY")).Append('\n');
        full.Append(name).Append(' ').Append(await OrderTotalsTests.EveryColumnAsync(id)).Append('\n');
    }

    /// <summary>Prices with GST inside or on top, with discounts a line shares, as Shopify sends them.</summary>
    private static JsonElement Shopify(Random random, int number)
    {
        var lines = Pick(random).Select((sku, index) =>
        {
            var price = Price(random);
            var quantity = random.Next(1, 9);
            var discount = random.Next(3) == 0 ? Math.Round(price * quantity * random.Next(1, 101) / 100m, 2) : 0m;
            var rate = Rates[random.Next(Rates.Length)];
            return new Dictionary<string, object?>
            {
                ["variant_id"] = 100 + index, ["sku"] = sku, ["title"] = $"{sku} jar", ["quantity"] = quantity, ["price"] = Text(price),
                ["tax_lines"] = rate == 0m ? [] : new[] { new { rate = rate / 200m }, new { rate = rate / 200m } },
                ["discount_allocations"] = discount == 0m ? [] : new[] { new { amount = Text(discount) } },
            };
        }).ToArray();
        return JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["id"] = 9000 + number, ["name"] = $"#{9000 + number}", ["order_number"] = 9000 + number, ["currency"] = "INR",
            ["created_at"] = "2026-12-01T10:00:00Z", ["taxes_included"] = random.Next(2) == 0,
            ["financial_status"] = new[] { "paid", "pending", "partially_paid", "refunded", "voided" }[random.Next(5)],
            ["email"] = random.Next(4) == 0 ? null : $"buyer{number % 5}@example.com", ["note"] = random.Next(3) == 0 ? "Ring the bell" : null,
            ["customer"] = new { first_name = "Asha", last_name = $"Rao {number % 5}" },
            ["shipping_address"] = random.Next(4) == 0 ? null : new
            {
                name = "Asha Rao", address1 = "12 MG Road", address2 = "Flat 3", city = "Bengaluru", province = "Karnataka", zip = "560001",
                country_code = "IN", phone = "+919876500001",
            },
            ["line_items"] = lines,
        });
    }

    /// <summary>Line totals before tax, with the tax beside them, as WooCommerce sends them.</summary>
    private static JsonElement WooCommerce(Random random, int number)
    {
        var lines = Pick(random).Select((sku, index) =>
        {
            var quantity = random.Next(1, 9);
            var subtotal = Price(random) * quantity;
            var total = random.Next(3) == 0 ? Math.Round(subtotal * random.Next(0, 100) / 100m, 2) : subtotal;
            var rate = Rates[random.Next(Rates.Length)];
            return new Dictionary<string, object?>
            {
                ["product_id"] = 100 + index, ["variation_id"] = 0, ["sku"] = sku, ["name"] = $"{sku} jar", ["quantity"] = quantity,
                ["subtotal"] = Text(subtotal), ["subtotal_tax"] = Text(Math.Round(subtotal * rate / 100m, 2)),
                ["total"] = Text(total), ["total_tax"] = Text(Math.Round(total * rate / 100m, 2)),
            };
        }).ToArray();
        var address = new
        {
            first_name = "Asha", last_name = "Rao", address_1 = "12 MG Road", address_2 = "Flat 3", city = "Bengaluru", state = "KA", postcode = "560001",
            country = "IN", phone = "+919876500001", email = $"buyer{number % 5}@example.com",
        };
        return JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["id"] = 9000 + number, ["number"] = $"{9000 + number}", ["currency"] = "INR", ["date_created_gmt"] = "2026-12-01T10:00:00",
            ["status"] = new[] { "processing", "on-hold", "completed", "refunded" }[random.Next(4)],
            ["date_paid_gmt"] = random.Next(2) == 0 ? "2026-12-01T10:05:00" : null, ["customer_note"] = random.Next(3) == 0 ? "Ring the bell" : "",
            ["billing"] = address, ["shipping"] = random.Next(4) == 0 ? new { } : address, ["line_items"] = lines,
        });
    }

    private static List<string> Pick(Random random) => Skus.OrderBy(_ => random.Next()).Take(random.Next(1, 5)).ToList();

    private static decimal Price(Random random) => random.Next(1, 200000) / 100m;

    private static string Text(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    private async Task<StorefrontConnectionTarget> ConnectAsync(string provider, bool autoConfirm)
    {
        var brand = await factory.CreateBrandAsync($"totals-{provider}");
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.products (organization_id, name, sku, product_type, unit_price, currency)
            select @org, initcap(sku), sku, 'other', 10, 'INR' from unnest(@skus) as sku
            """, ("org", brand.OrganizationId), ("skus", Skus));
        return await StorefrontConnection.AddAsync(brand, provider, autoConfirm);
    }

    [GeneratedRegex(@"\d{4}-\d\d-\d\d")]
    private static partial Regex Day();

    private static string Folder([CallerFilePath] string file = "") => Path.GetDirectoryName(file)!;
}
