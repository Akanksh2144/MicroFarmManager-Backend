using System.Net;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class OrderNumberTests(ApiFactory factory)
{
    private const string FarmDaySql = """
        select to_char(now() at time zone coalesce(nullif(timezone, ''), 'UTC'), 'YYMMDD')
        from public.organizations where id = @id
        """;

    [IntegrationFact]
    public async Task NewOrdersAreNumberedByChannelAndFarmDayWithRandomCharacters()
    {
        var farm = await factory.CreateFarmAsync("ordnum");
        var customerId = await farm.CreateCustomerAsync();
        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));
        var day = await IntegrationDatabase.ScalarAsync<string>(FarmDaySql, farm.OrganizationId);

        async Task<string> PlaceAsync(string? orderNumber = null)
        {
            var order = await farm.Client.PostExpectingAsync("/api/v1/orders", new
            {
                customerId,
                facilityId = farm.RequireFacility(),
                orderNumber,
                lines = new[] { new { productId, quantityOrdered = 1 } },
            }, HttpStatusCode.Created);
            return order.Text("orderNumber");
        }

        var numbers = new List<string>();
        for (var i = 0; i < 12; i++)
        {
            numbers.Add(await PlaceAsync());
        }

        Assert.All(numbers, n => Assert.Matches($"^F{day}-[23456789BCDFGHJKMNPQRSTVWXZ]{{3}}$", n));
        Assert.Equal(numbers.Count, numbers.Distinct().Count());
        Assert.Equal("SO-1002", await PlaceAsync("so-1002"));
        Assert.Equal("so-1002", await IntegrationDatabase.ScalarAsync<string>(
            "select order_number from public.sales_orders where organization_id = @id and order_number like 'so-%'", farm.OrganizationId));
    }

    [IntegrationFact]
    public async Task EachChannelHasItsLetterAndUnknownPrefixesAreRejected()
    {
        var farm = await factory.CreateFarmAsync("ordnumch");
        var day = await IntegrationDatabase.ScalarAsync<string>(FarmDaySql, farm.OrganizationId);

        foreach (var (prefix, letter) in new[] { ("so", "f"), ("shopify", "s"), ("woo", "w") })
        {
            var number = await IntegrationDatabase.ScalarAsync<string>(
                $"select public.next_order_number(@id, '{prefix}')", farm.OrganizationId);
            Assert.Matches($"^{letter}{day}-[23456789bcdfghjkmnpqrstvwxz]{{3}}$", number);
        }

        await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
            IntegrationDatabase.ScalarAsync<string>("select public.next_order_number(@id, 'xx')", farm.OrganizationId));
    }

    [IntegrationFact]
    public async Task BillsCountPerTaxYearFromAprilUnderTheBrandsCode()
    {
        var farm = await factory.CreateFarmAsync("invnum");
        var code = await IntegrationDatabase.ScalarAsync<string>(
            "select order_code from public.organizations where id = @id", farm.OrganizationId);
        Assert.Matches("^[a-z][a-z0-9]{1,3}$", code);

        Task<string> NextAsync(string date, string kind = "bill") => IntegrationDatabase.ScalarAsync<string>(
            $"select private.next_bill_number(@id, '{kind}', date '{date}')", farm.OrganizationId);

        Assert.Equal($"{code}-2627-00001", await NextAsync("2026-10-07"));
        Assert.Equal($"{code}-2627-00002", await NextAsync("2027-03-31"));
        Assert.Equal($"{code}-2728-00001", await NextAsync("2027-04-01"));
        Assert.Equal($"{code}-c2627-00001", await NextAsync("2027-03-31", "credit_note"));
        Assert.Equal($"{code}-2627-00003", await NextAsync("2026-04-01"));

        // A tax year keeps the letters it began with, so its bills are one unbroken run.
        var fresh = $"z{Guid.NewGuid().ToString("N")[..3]}";
        await farm.Client.SendExpectingAsync(HttpMethod.Patch, "/api/v1/organization", new { orderCode = fresh }, HttpStatusCode.OK);
        Assert.Equal($"{code}-2627-00004", await NextAsync("2026-12-01"));
        Assert.Equal($"{fresh}-2829-00001", await NextAsync("2028-04-01"));
    }

    [IntegrationFact]
    public async Task FarmCodesAreUniqueAndCanBeChangedInSettings()
    {
        var first = await factory.CreateFarmAsync("ordcodea");
        var second = await factory.CreateFarmAsync("ordcodeb");
        var firstCode = await IntegrationDatabase.ScalarAsync<string>(
            "select order_code from public.organizations where id = @id", first.OrganizationId);

        await second.Client.SendExpectingAsync(HttpMethod.Patch, "/api/v1/organization", new { orderCode = "1ab" }, HttpStatusCode.BadRequest);
        await second.Client.SendExpectingAsync(HttpMethod.Patch, "/api/v1/organization", new { orderCode = "toolong" }, HttpStatusCode.BadRequest);
        await second.Client.SendExpectingAsync(
            HttpMethod.Patch, "/api/v1/organization", new { orderCode = firstCode.ToUpperInvariant() }, HttpStatusCode.Conflict);

        var fresh = $"z{Guid.NewGuid().ToString("N")[..3]}";
        var updated = await second.Client.SendExpectingAsync(
            HttpMethod.Patch, "/api/v1/organization", new { orderCode = fresh.ToUpperInvariant() }, HttpStatusCode.OK);
        Assert.Equal(fresh, updated.Text("orderCode"));
        Assert.StartsWith($"{fresh}-", await IntegrationDatabase.ScalarAsync<string>(
            "select private.next_bill_number(@id, 'bill', current_date)", second.OrganizationId));
    }
}
