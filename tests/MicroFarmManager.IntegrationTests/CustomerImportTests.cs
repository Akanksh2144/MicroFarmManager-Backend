using System.Net;
using System.Text.Json;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;

namespace MicroFarmManager.IntegrationTests;

/// <summary>Bringing in customers from a file: the check, the import itself, stopping it and undoing it.</summary>
[Collection(ApiCollection.Name)]
public sealed class CustomerImportTests(ApiFactory factory)
{
    private const string Customers = "/api/v1/customers";
    private const string Imports = $"{Customers}/imports";

    [IntegrationFact]
    public async Task AShopifyFileIsCheckedComesInAndIsUndone()
    {
        var brand = await factory.CreateBrandAsync("import-shopify");
        var honey = await SizeAsync(brand, "Forest honey", null);
        var asha = await AddAsync(brand, "Asha Rao", "98480 12345");
        var bala = await AddAsync(brand, "Bala K", "9848067890");
        await brand.Client.SendExpectingAsync(HttpMethod.Delete, $"{Customers}/{bala}", null, HttpStatusCode.NoContent);
        object[] file =
        [
            new { row = 2, firstName = "Asha", lastName = "Rao", phone = "'+919848012345", email = "Asha@example.com", line1 = "12 Lake Road", city = "Hyderabad", state = "TG", postal = "'500081", country = "IN", pastOrders = "3", pastSpent = "1450.00" },
            new { row = 3, firstName = "Bala", lastName = "K", phone = "+919848067890" },
            new { row = 4, firstName = "Chitra", lastName = "", email = "chitra@example.com", pastOrders = "2", pastSpent = "900", offers = "no" },
            new { row = 5, firstName = "Dev", lastName = "Patel", phone = "+919000011111", note = "Calls first" },
            new { row = 6, firstName = "Dev", lastName = "Patel", phone = "90000 11111", email = "dev@example.com" },
            new { row = 7, firstName = "Ela", phone = "98480" },
            new { row = 8, city = "Pune" },
        ];

        var import = await ReadAsync(brand, "shopify", file);
        Assert.Equal(("checked", "customers.csv"), (import.Text("state"), import.Text("fileName")));
        Assert.Equal((7, 0, 3, 1, 0, 1, 1, 1, 2), Counts(import));
        var id = import.Id();
        // Nothing is saved yet.
        Assert.Equal(1, (await brand.Client.GetExpectingOkAsync($"{Customers}/list")).GetProperty("total").GetInt32());
        Assert.Equal(0, (await brand.Client.GetExpectingOkAsync(Imports)).GetArrayLength());

        var here = (await RowsAsync(brand, id, "here")).GetProperty("items");
        Assert.Equal(("filled", asha, "Asha Rao"), (here[0].Text("what"), here[0].GetProperty("customerId").GetGuid(), here[0].Text("customerName")));
        Assert.Equal(["email", "address", "past_orders"], Words(here[0], "fills"));
        Assert.Equal(("archived", bala), (here[1].Text("what"), here[1].GetProperty("customerId").GetGuid()));
        var problems = (await RowsAsync(brand, id, "problems")).GetProperty("items");
        Assert.Equal((7, "added", "Ela"), (problems[0].GetProperty("row").GetInt32(), problems[0].Text("what"), problems[0].Text("name")));
        Assert.Equal(["bad_phone"], Words(problems[0], "problems"));
        Assert.Equal((8, "left_out"), (problems[1].GetProperty("row").GetInt32(), problems[1].Text("what")));
        Assert.Equal((3, 1), ((await RowsAsync(brand, id, "added")).GetProperty("total").GetInt32(), (await RowsAsync(brand, id, "repeated")).GetProperty("total").GetInt32()));
        var second = await brand.Client.GetExpectingOkAsync($"{Imports}/{id}/rows?offset=1&limit=2");
        Assert.Equal((7, 2, 3), (second.GetProperty("total").GetInt32(), second.GetProperty("items").GetArrayLength(), second.GetProperty("items")[0].GetProperty("row").GetInt32()));

        var done = await BringInAsync(brand, id);
        Assert.Equal("done", done.Text("state"));
        Assert.Equal((7, 7, 3, 1, 0, 1, 1, 1, 2), Counts(done));
        Assert.Equal(id, Assert.Single((await brand.Client.GetExpectingOkAsync(Imports)).EnumerateArray()).Id());

        // The one who was here got what was missing, and kept what they had.
        var page = await brand.Client.GetExpectingOkAsync($"{Customers}/{asha}/page");
        var customer = page.GetProperty("customer");
        Assert.Equal(("98480 12345", "asha@example.com", "Telangana"), (customer.Text("phone"), customer.Text("email"), customer.Text("deliveryStateProvince")));
        var past = page.GetProperty("entries").EnumerateArray().Single(e => e.Text("kind") == "past_orders");
        Assert.Equal((3, 1450m), (past.GetProperty("pastOrders").GetInt32(), past.GetProperty("pastSpent").GetDecimal()));
        // What they bought before is never added to what they bought here.
        Assert.Equal(0, page.GetProperty("numbers").GetProperty("orders").GetInt32());

        var people = (await brand.Client.GetExpectingOkAsync($"{Customers}/list?source=shopify&sort=name")).GetProperty("items");
        Assert.Equal(["Chitra", "Dev Patel", "Ela"], people.EnumerateArray().Select(p => p.Text("name")));
        // The second row about Dev filled in the email the first didn't have.
        var dev = await brand.Client.GetExpectingOkAsync($"{Customers}/{people[1].Id()}/page");
        Assert.Equal("dev@example.com", dev.GetProperty("customer").Text("email"));
        Assert.Equal(("shopify_file", "Calls first"), (
            dev.GetProperty("entries").EnumerateArray().Single(e => e.Text("kind") == "added").Text("how"),
            dev.GetProperty("entries").EnumerateArray().Single(e => e.Text("kind") == "note").Text("body")));
        // Shopify writes no for everyone who was never asked.
        Assert.Equal(JsonValueKind.Null, (await brand.Client.GetExpectingOkAsync($"{Customers}/{people[0].Id()}/page")).GetProperty("offers").ValueKind);

        // The same file again adds nobody.
        var again = await ReadAsync(brand, "shopify", file);
        Assert.Equal((7, 0, 0, 0, 4, 1, 1, 1, 2), Counts(again));

        await OrderAsync(brand, people[1].Id(), (honey, 1));
        var undone = await brand.Client.PostExpectingAsync($"{Imports}/{id}/undo", new { }, HttpStatusCode.OK);
        Assert.Equal(2, undone.GetProperty("removed").GetInt32());
        var kept = Assert.Single(undone.GetProperty("kept").EnumerateArray());
        Assert.Equal(("Dev Patel", "ordered"), (kept.Text("name"), kept.Text("reason")));
        Assert.Equal("undone", (await brand.Client.GetExpectingOkAsync($"{Imports}/{id}")).Text("state"));
        await brand.Client.PostExpectingAsync($"{Imports}/{id}/undo", new { }, HttpStatusCode.Conflict);
        Assert.Equal(["Asha Rao", "Dev Patel"], (await brand.Client.GetExpectingOkAsync($"{Customers}/list?sort=name"))
            .GetProperty("items").EnumerateArray().Select(p => p.Text("name")));
    }

    [IntegrationFact]
    public async Task AYesAboutOffersCountsOnlyWhenTheBrandConfirmsIt()
    {
        var brand = await factory.CreateBrandAsync("import-offers");
        object[] file =
        [
            new { row = 2, name = "Asha", phone = "9848012345", offers = "Yes" },
            new { row = 3, name = "Bala", phone = "9848067890", offers = "No" },
            new { row = 4, name = "Chitra", phone = "9848011111", offers = "Not asked" },
        ];
        var import = await ReadAsync(brand, "spreadsheet", file);
        Assert.Equal((1, 1), (import.GetProperty("counts").GetProperty("offersYes").GetInt32(), import.GetProperty("counts").GetProperty("offersNo").GetInt32()));
        await BringInAsync(brand, import.Id(), confirmed: false);
        // A no is kept, whatever the brand says.
        Assert.Equal(["Asha:", "Bala:file no", "Chitra:"], await OffersAsync(brand));

        var again = await ReadAsync(brand, "spreadsheet", file);
        await BringInAsync(brand, again.Id(), confirmed: true);
        Assert.Equal(["Asha:file yes", "Bala:file no", "Chitra:"], await OffersAsync(brand));
    }

    [IntegrationFact]
    public async Task ABigFileComesInByPartsAndCanBeStopped()
    {
        var brand = await factory.CreateBrandAsync("import-big");
        var import = await ReadAsync(brand, "spreadsheet", [.. Enumerable.Range(2, 450).Select(row => (object)new { row, name = $"Person {row:000}", phone = $"98{row:00000000}" })]);
        var id = import.Id();
        await brand.Client.PostExpectingAsync($"{Imports}/{id}/undo", new { }, HttpStatusCode.Conflict);
        var running = await brand.Client.PostExpectingAsync($"{Imports}/{id}/start", new { offersConfirmed = false }, HttpStatusCode.OK);
        Assert.Equal(("running", 0), (running.Text("state"), running.GetProperty("counts").GetProperty("done").GetInt32()));
        await brand.Client.PostExpectingAsync($"{Imports}/{id}/undo", new { }, HttpStatusCode.Conflict);
        await brand.Client.PostExpectingAsync($"{Imports}/{id}/start", new { offersConfirmed = false }, HttpStatusCode.Conflict);

        Assert.Equal(250, await IntegrationDatabase.ScalarAsync<int>("select private.bring_in_customers(@id, 200)", id));
        var halfway = await brand.Client.GetExpectingOkAsync($"{Imports}/{id}");
        Assert.Equal(("running", 200, 450), (
            halfway.Text("state"), halfway.GetProperty("counts").GetProperty("done").GetInt32(), halfway.GetProperty("counts").GetProperty("rows").GetInt32()));

        var stopped = await brand.Client.PostExpectingAsync($"{Imports}/{id}/stop", new { }, HttpStatusCode.OK);
        Assert.Equal("stopped", stopped.Text("state"));
        Assert.Equal((450, 200, 200, 0, 0, 0, 0, 0, 0), Counts(stopped));
        await FinishAsync();
        Assert.Equal(200, (await brand.Client.GetExpectingOkAsync($"{Customers}/list")).GetProperty("total").GetInt32());
        Assert.Equal("not_reached", (await brand.Client.GetExpectingOkAsync($"{Imports}/{id}/rows?offset=200&limit=1")).GetProperty("items")[0].Text("what"));
        Assert.Equal(200, (await brand.Client.PostExpectingAsync($"{Imports}/{id}/undo", new { }, HttpStatusCode.OK)).GetProperty("removed").GetInt32());
        Assert.Equal(0, (await brand.Client.GetExpectingOkAsync($"{Customers}/list")).GetProperty("total").GetInt32());
    }

    [IntegrationFact]
    public async Task OnlyTheBrandItselfAndPeopleWhoManageCustomersBringThemIn()
    {
        var brand = await factory.CreateBrandAsync("import-access");
        var id = (await brand.Client.PostExpectingAsync(Imports, new { source = "spreadsheet", fileName = "a.xlsx" }, HttpStatusCode.Created)).Id();
        var row = new { rows = new[] { new { row = 2, name = "Asha", phone = "9848012345" } } };

        var other = await factory.CreateBrandAsync("import-access-b");
        await other.Client.PostExpectingAsync($"{Imports}/{id}/rows", row, HttpStatusCode.NotFound);
        foreach (var step in new[] { "check", "start", "stop", "undo" })
        {
            await other.Client.PostExpectingAsync($"{Imports}/{id}/{step}", new { }, HttpStatusCode.NotFound);
        }

        await other.Client.SendExpectingAsync(HttpMethod.Get, $"{Imports}/{id}", null, HttpStatusCode.NotFound);
        await other.Client.SendExpectingAsync(HttpMethod.Get, $"{Imports}/{id}/rows", null, HttpStatusCode.NotFound);

        using var viewer = await factory.MemberAsync(brand, "customers", "view");
        await viewer.PostExpectingAsync(Imports, new { source = "spreadsheet" }, HttpStatusCode.Forbidden);
        await viewer.SendExpectingAsync(HttpMethod.Get, Imports, null, HttpStatusCode.Forbidden);
        await viewer.PostExpectingAsync($"{Imports}/{id}/rows", row, HttpStatusCode.Forbidden);

        await brand.Client.PostExpectingAsync(Imports, new { source = "wix" }, HttpStatusCode.BadRequest);
        await brand.Client.PostExpectingAsync($"{Imports}/{id}/rows", new { rows = Array.Empty<object>() }, HttpStatusCode.BadRequest);
        await brand.Client.PostExpectingAsync($"{Imports}/{id}/rows", new { rows = new[] { new { row = 0, name = "Asha" } } }, HttpStatusCode.BadRequest);
        // It has to be checked before it can start, and what was sent twice is there once.
        await brand.Client.PostExpectingAsync($"{Imports}/{id}/start", new { offersConfirmed = false }, HttpStatusCode.Conflict);
        await brand.Client.PostExpectingAsync($"{Imports}/{id}/rows", row, HttpStatusCode.NoContent);
        await brand.Client.PostExpectingAsync($"{Imports}/{id}/rows", row, HttpStatusCode.NoContent);
        Assert.Equal(1, (await brand.Client.PostExpectingAsync($"{Imports}/{id}/check", new { }, HttpStatusCode.OK)).GetProperty("counts").GetProperty("rows").GetInt32());
        await brand.Client.PostExpectingAsync($"{Imports}/{id}/rows", row, HttpStatusCode.Conflict);

        // Picking another file forgets the one that was never brought in.
        await brand.Client.PostExpectingAsync(Imports, new { source = "spreadsheet", fileName = "b.xlsx" }, HttpStatusCode.Created);
        await brand.Client.SendExpectingAsync(HttpMethod.Get, $"{Imports}/{id}", null, HttpStatusCode.NotFound);
    }

    private static async Task<JsonElement> ReadAsync(TestFarm brand, string source, object[] rows)
    {
        var id = (await brand.Client.PostExpectingAsync(Imports, new { source, fileName = "customers.csv" }, HttpStatusCode.Created)).Id();
        await brand.Client.PostExpectingAsync($"{Imports}/{id}/rows", new { rows }, HttpStatusCode.NoContent);
        return await brand.Client.PostExpectingAsync($"{Imports}/{id}/check", new { }, HttpStatusCode.OK);
    }

    private async Task<JsonElement> BringInAsync(TestFarm brand, Guid id, bool confirmed = false)
    {
        await brand.Client.PostExpectingAsync($"{Imports}/{id}/start", new { offersConfirmed = confirmed }, HttpStatusCode.OK);
        await FinishAsync();
        return await brand.Client.GetExpectingOkAsync($"{Imports}/{id}");
    }

    private async Task FinishAsync()
    {
        using var scope = factory.Services.CreateScope();
        await CustomerImportWorker.BringInDueAsync(
            scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>(), NullLogger.Instance, CancellationToken.None);
    }

    private static Task<JsonElement> RowsAsync(TestFarm brand, Guid id, string show) =>
        brand.Client.GetExpectingOkAsync($"{Imports}/{id}/rows?show={show}");

    private static async Task<string[]> OffersAsync(TestFarm brand)
    {
        var found = new List<string>();
        foreach (var person in (await brand.Client.GetExpectingOkAsync($"{Customers}/list?sort=name")).GetProperty("items").EnumerateArray())
        {
            var offers = (await brand.Client.GetExpectingOkAsync($"{Customers}/{person.Id()}/page")).GetProperty("offers");
            found.Add($"{person.Text("name")}:{(offers.ValueKind == JsonValueKind.Null ? "" : $"{offers.Text("how")} {(offers.GetProperty("agreed").GetBoolean() ? "yes" : "no")}")}");
        }

        return [.. found];
    }

    private static async Task<Guid> AddAsync(TestFarm brand, string name, string phone) =>
        (await brand.Client.PostExpectingAsync(
            Customers, new { name, phone, customerType = "direct_consumer", currency = "INR", deliveryCountry = "IN" }, HttpStatusCode.Created)).Id();

    private static string[] Words(JsonElement row, string name) => [.. row.GetProperty(name).EnumerateArray().Select(w => w.GetString()!)];

    private static (int Rows, int Done, int Added, int Filled, int Same, int Archived, int Repeated, int LeftOut, int Problems) Counts(JsonElement import)
    {
        var c = import.GetProperty("counts");
        int Of(string name) => c.GetProperty(name).GetInt32();
        return (Of("rows"), Of("done"), Of("added"), Of("filled"), Of("same"), Of("archived"), Of("repeated"), Of("leftOut"), Of("problems"));
    }
}
