using System.Net;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Npgsql;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

/// <summary>
/// UTC+14 and UTC-12 farms: at every UTC hour at least one of their dates differs from
/// the UTC date, so a query on the server's <c>current_date</c> fails one of these.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class FarmLocalDateTests(ApiFactory factory)
{
    private const string Ahead = "Pacific/Kiritimati";
    private const string Behind = "Etc/GMT+12";

    [IntegrationFact]
    public async Task StatementsJudgeOverdueInvoicesByTheFarmsDate()
    {
        var behind = await FarmInZoneAsync("overdue-behind", Behind);
        var behindCustomer = await behind.CreateCustomerAsync("Behind Cafe");
        await IssueInvoiceAsync(behind, behindCustomer, FarmClock.TodayInZone(Behind, DateTimeOffset.UtcNow));

        var ahead = await FarmInZoneAsync("overdue-ahead", Ahead);
        var aheadCustomer = await ahead.CreateCustomerAsync("Ahead Cafe");
        await IssueInvoiceAsync(ahead, aheadCustomer, FarmClock.TodayInZone(Ahead, DateTimeOffset.UtcNow).AddDays(-1));

        var dueToday = await behind.Client.GetExpectingOkAsync($"/api/v1/customers/{behindCustomer}/statement");
        Assert.Equal(100m, dueToday.GetProperty("total").GetProperty("invoicedDue").GetDecimal());
        Assert.Equal(0m, dueToday.GetProperty("total").GetProperty("overdue").GetDecimal());

        var dueYesterday = await ahead.Client.GetExpectingOkAsync($"/api/v1/customers/{aheadCustomer}/statement");
        Assert.Equal(100m, dueYesterday.GetProperty("total").GetProperty("overdue").GetDecimal());
    }

    [IntegrationFact]
    public async Task GatewayPaymentsAreDatedOnTheFarmsDate()
    {
        foreach (var zone in new[] { Ahead, Behind })
        {
            var farm = await FarmInZoneAsync("gateway-date", zone);
            var customerId = await farm.CreateCustomerAsync();
            var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()), unitPrice: 100m);
            var order = await farm.Client.PostExpectingAsync("/api/v1/orders", new
            {
                customerId,
                status = "confirmed",
                lines = new[] { new { productId, quantityOrdered = 1, unitPrice = 100m, taxRatePercent = 0m } },
            }, HttpStatusCode.Created);

            var expected = FarmClock.TodayInZone(zone, DateTimeOffset.UtcNow);
            var paymentId = $"pay_{Guid.NewGuid():N}"[..18];
            var link = new GatewayPayments.LinkRow(
                Guid.NewGuid(), farm.OrganizationId, order.Id(), null, "razorpay", "link", $"plink_{Guid.NewGuid():N}",
                null, 100m, 0m, "INR", "created", null, null, DateTimeOffset.UtcNow);
            await using (var conn = new NpgsqlConnection(IntegrationDatabase.ApiConnectionString))
            {
                await conn.OpenAsync();
                var outcome = await GatewayPayments.ApplyAsync(
                    conn, null, link, "paid", 100m, [new GatewayPayments.CapturedPayment(paymentId, 100m, "INR", "upi", 0m)], CancellationToken.None);
                Assert.Equal(1, outcome.PaymentsRecorded);
            }

            Assert.Equal(expected.ToDateTime(TimeOnly.MinValue), await IntegrationDatabase.ScalarAsync<DateTime>(
                $"select payment_date::timestamp from public.payments where organization_id = @id and gateway_transaction_id = '{paymentId}'",
                farm.OrganizationId));
        }
    }

    [IntegrationFact]
    public async Task PackagingRunsAreDatedOnTheFarmsDate()
    {
        foreach (var (organizationZone, facilityZone) in new[] { ("UTC", Ahead), (Behind, Behind) })
        {
            var farm = await FarmInZoneAsync("pack-date", organizationZone, facilityZone);
            var varietyId = await farm.CreateVarietyAsync(await farm.CreateCropAsync());
            var productId = await farm.CreateProductAsync(varietyId);
            var shelfLifeDays = await IntegrationDatabase.ScalarAsync<int>(
                "select expected_shelf_life_days::int from public.products where id = @id", productId);
            var harvestId = await farm.CreateHarvestLogAsync(varietyId);

            await OnOneFarmDateAsync(facilityZone, async today =>
            {
                var run = await farm.Client.PostExpectingAsync("/api/v1/packaged-stock", new
                {
                    facilityId = farm.RequireFacility(),
                    productId,
                    primaryHarvestLogId = harvestId,
                    unitsPackaged = 2,
                }, HttpStatusCode.Created);

                return () =>
                {
                    Assert.Equal(today, DateOnly.Parse(run.Text("packDate")));
                    Assert.Equal(today.AddDays(shelfLifeDays), DateOnly.Parse(run.Text("bestByDate")));
                    Assert.Contains(today.ToString("yyyyMMdd"), run.Text("packageLotNumber"));
                    return AssertStoredPackDateAsync(run.Id(), today);
                };
            });
        }
    }

    [IntegrationFact]
    public async Task SeedLotsReceivedWithoutADateUseTheFarmsDate()
    {
        foreach (var (organizationZone, facilityZone) in new[] { ("UTC", Ahead), (Behind, Behind) })
        {
            var farm = await FarmInZoneAsync("seed-date", organizationZone, facilityZone);
            var varietyId = await farm.CreateVarietyAsync(await farm.CreateCropAsync());

            await OnOneFarmDateAsync(facilityZone, async today =>
            {
                var lot = await farm.Client.PostExpectingAsync("/api/v1/inventory/seed-lots", new
                {
                    facilityId = farm.RequireFacility(),
                    cropVarietyId = varietyId,
                    lotNumber = $"SEED-{Guid.NewGuid():N}"[..20],
                    quantityGrams = 500m,
                }, HttpStatusCode.Created);

                return () => AssertReceivedDateAsync(lot.Id(), today);
            });

            var explicitDate = new DateOnly(2026, 1, 15);
            var dated = await farm.Client.PostExpectingAsync("/api/v1/inventory/seed-lots", new
            {
                facilityId = farm.RequireFacility(),
                cropVarietyId = varietyId,
                lotNumber = $"SEED-{Guid.NewGuid():N}"[..20],
                quantityGrams = 500m,
                receivedDate = explicitDate,
            }, HttpStatusCode.Created);
            await AssertReceivedDateAsync(dated.Id(), explicitDate);
        }
    }

    /// <summary>
    /// Runs the request and its assertions against the farm date, retrying once if the
    /// farm's midnight passed while the request was in flight.
    /// </summary>
    private static async Task OnOneFarmDateAsync(string zone, Func<DateOnly, Task<Func<Task>>> act)
    {
        for (var attempt = 0; ; attempt++)
        {
            var before = FarmClock.TodayInZone(zone, DateTimeOffset.UtcNow);
            var assertions = await act(before);
            if (attempt == 0 && FarmClock.TodayInZone(zone, DateTimeOffset.UtcNow) != before)
            {
                continue;
            }

            await assertions();
            return;
        }
    }

    private static async Task AssertStoredPackDateAsync(Guid stockId, DateOnly expected) =>
        Assert.Equal(expected.ToDateTime(TimeOnly.MinValue), await IntegrationDatabase.ScalarAsync<DateTime>(
            "select pack_date::timestamp from public.packaged_stock where id = @id", stockId));

    private static async Task AssertReceivedDateAsync(Guid seedLotId, DateOnly expected) =>
        Assert.Equal(expected.ToDateTime(TimeOnly.MinValue), await IntegrationDatabase.ScalarAsync<DateTime>(
            "select received_date::timestamp from public.seed_lots where id = @id", seedLotId));

    private async Task<TestFarm> FarmInZoneAsync(string label, string organizationZone, string facilityZone)
    {
        var farm = await FarmInZoneAsync(label, organizationZone);
        await IntegrationDatabase.ExecuteAsync(
            "update public.facilities set timezone = @zone where organization_id = @id",
            ("zone", facilityZone),
            ("id", farm.OrganizationId));
        return farm;
    }

    private async Task<TestFarm> FarmInZoneAsync(string label, string zone)
    {
        var farm = await factory.CreateFarmAsync(label);
        await IntegrationDatabase.ExecuteAsync(
            "update public.organizations set timezone = @zone where id = @id",
            ("zone", zone),
            ("id", farm.OrganizationId));
        return farm;
    }

    private static Task IssueInvoiceAsync(TestFarm farm, Guid customerId, DateOnly dueDate) =>
        IntegrationDatabase.ExecuteAsync("""
            insert into public.invoices (
                organization_id, facility_id, customer_id, invoice_number, status, invoice_date, due_date, currency,
                subtotal_amount, total_amount, billing_name, billing_address_line1, billing_city, billing_postal_code, billing_country)
            select @org_id, f.id, @customer_id, @number, 'issued', @due_date - 7, @due_date, 'INR',
                   100, 100, 'Cafe', '12 MG Road', 'Bengaluru', '560001', 'IN'
            from public.facilities f where f.organization_id = @org_id
            limit 1
            """,
            ("org_id", farm.OrganizationId),
            ("customer_id", customerId),
            ("number", $"inv-{Guid.NewGuid():N}"[..20]),
            ("due_date", dueDate));
}
