using System.Net;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace MicroFarmManager.IntegrationTests;

/// <summary>
/// The API and the database sit in different regions, so every round trip adds tens of
/// milliseconds. These budgets cover the reads the web app makes on every page load,
/// against a farm with data on every path, and fail when a change adds a query.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class RoundTripBudgetTests(ApiFactory factory, ITestOutputHelper output)
{
    [IntegrationFact]
    public async Task HotReadsStayWithinTheirRoundTripBudgets()
    {
        var farm = await factory.CreateFarmAsync("round-trips");
        var facilityId = farm.RequireFacility();
        var varietyId = await farm.CreateVarietyAsync(await farm.CreateCropAsync());
        var recipeId = await farm.CreateRecipeAsync(varietyId);
        var plannedBatchId = await farm.CreateBatchAsync(recipeId, trayCount: 6);
        await farm.CreateGrowingBatchAsync(recipeId, trayCount: 4);
        await farm.Client.PostExpectingAsync("/api/v1/tasks", new
        {
            facilityId,
            batchId = plannedBatchId,
            title = "Check the soak",
            dueDate = DateOnly.FromDateTime(DateTime.UtcNow),
            assignedToUserId = farm.UserId,
        }, HttpStatusCode.Created);

        var customerId = await farm.CreateCustomerAsync();
        var productId = await farm.CreateProductAsync(varietyId);
        var order = await farm.Client.PostExpectingAsync("/api/v1/orders", new
        {
            customerId,
            facilityId,
            targetDeliveryDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(3)),
            lines = new[] { new { productId, productName = "Sunflower 100g", quantityOrdered = 2, unitPrice = 150m } },
        }, HttpStatusCode.Created);

        var consumable = await farm.Client.PostExpectingAsync("/api/v1/inventory/consumables", new
        {
            name = "Coco coir block",
            sku = $"coir-{Guid.NewGuid():N}"[..16],
            category = "substrate",
            baseUnit = "g",
        }, HttpStatusCode.Created);
        await farm.Client.PostExpectingAsync("/api/v1/inventory/adjust", new
        {
            consumableItemId = consumable.Id(),
            quantityDelta = 25m,
            transactionType = "purchase_receipt",
        }, HttpStatusCode.OK);
        await farm.Client.PostExpectingAsync("/api/v1/inventory/seed-lots", new
        {
            facilityId,
            cropId = varietyId,
            lotNumber = $"SEED-{Guid.NewGuid():N}"[..20],
            quantityGrams = 500m,
        }, HttpStatusCode.Created);

        using var preTenant = factory.CreateClient(TestTokens.Issue(farm.UserId, farm.Email));
        (HttpClient Client, string Url, int Budget)[] reads =
        [
            // One extra query checks/extends active task_recurrences before listing.
            (farm.Client, "/api/v1/tasks", 5),
            (farm.Client, $"/api/v1/tasks?facilityId={facilityId}", 5),
            (farm.Client, "/api/v1/tasks/seed-prep", 3),
            (farm.Client, "/api/v1/orders", 3),
            (farm.Client, $"/api/v1/orders/{order.Id()}", 4),
            (farm.Client, "/api/v1/customers", 2),
            (farm.Client, $"/api/v1/customers/{customerId}", 2),
            (farm.Client, "/api/v1/inventory/items", 3),
            (farm.Client, "/api/v1/me", 1),
            (preTenant, "/api/v1/me", 1),
            (farm.Client, "/api/v1/organization/setup-list", 2),
            (farm.Client, "/api/v1/batches", 3),
            (farm.Client, "/api/v1/batches?status=growing", 3),
        ];

        using var roundTrips = new DatabaseRoundTrips();
        var overBudget = new List<string>();
        foreach (var (client, url, budget) in reads)
        {
            var commands = await roundTrips.GetAsync(client, url);
            var label = $"{url}{(ReferenceEquals(client, preTenant) ? " (no farm claim)" : "")}";
            output.WriteLine($"{label}: {commands.Count} round trips (budget {budget})");
            if (commands.Count > budget)
            {
                overBudget.Add($"{label}: {commands.Count} > {budget}{Environment.NewLine}  {string.Join($"{Environment.NewLine}  ", commands.Select(OneLine))}");
            }
        }

        Assert.True(overBudget.Count == 0, string.Join(Environment.NewLine, overBudget));
    }

    private static string OneLine(string sql)
    {
        var line = string.Join(' ', sql.Split((char[])['\r', '\n', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries));
        return line.Length > 160 ? line[..160] + "..." : line;
    }
}
