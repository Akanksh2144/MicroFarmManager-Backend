using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class ProductionTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task BatchRunsFromPlannedThroughHarvest()
    {
        var farm = await factory.CreateFarmAsync("batch");
        var varietyId = await farm.CreateVarietyAsync(await farm.CreateCropAsync());
        var recipeId = await farm.CreateRecipeAsync(varietyId);

        var batch = await farm.Client.PostExpectingAsync("/api/v1/batches", new
        {
            facilityId = farm.RequireFacility(),
            recipeId,
            trayCount = 4,
            targetHarvestAt = DateTimeOffset.UtcNow.AddDays(10),
        }, HttpStatusCode.Created);
        var batchId = batch.Id();
        Assert.Equal("planned", batch.Text("status"));

        foreach (var stage in new[] { "soaking", "germinating", "growing", "harvesting" })
        {
            var advanced = await farm.Client.PostExpectingAsync(
                $"/api/v1/batches/{batchId}/advance", new { status = stage }, HttpStatusCode.OK);
            Assert.Equal(stage, advanced.Text("status"));
        }

        await farm.Client.PostExpectingAsync("/api/v1/harvest/log", new
        {
            batchId,
            traysHarvested = 4,
            grossYieldGrams = 1700m,
            cullWasteGrams = 50m,
            qualityGrade = "grade_a",
            isWashed = false,
        }, HttpStatusCode.Created);

        var harvested = await farm.Client.GetExpectingOkAsync($"/api/v1/batches/{batchId}");
        Assert.Equal("completed", harvested.Text("status"));

        var logs = await farm.Client.GetExpectingOkAsync($"/api/v1/harvest/logs?batchId={batchId}");
        Assert.Equal(1, logs.GetArrayLength());

        using var harvestAgain = await farm.Client.PostAsJsonAsync($"/api/v1/batches/{batchId}/harvest", new { actualYieldGrams = 100m });
        await harvestAgain.AssertStatusAsync(HttpStatusCode.Conflict);
    }

    [IntegrationFact]
    public async Task BatchCanBeHarvestedDirectly()
    {
        var farm = await factory.CreateFarmAsync("direct");
        var recipeId = await farm.CreateRecipeAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));
        var batch = await farm.Client.PostExpectingAsync("/api/v1/batches", new
        {
            facilityId = farm.RequireFacility(),
            recipeId,
            trayCount = 2,
            targetHarvestAt = DateTimeOffset.UtcNow.AddDays(10),
        }, HttpStatusCode.Created);
        await farm.AdvanceToGrowingAsync(batch.Id());

        var harvested = await farm.Client.PostExpectingAsync(
            $"/api/v1/batches/{batch.Id()}/harvest", new { actualYieldGrams = 820m, wasteGrams = 20m }, HttpStatusCode.OK);

        Assert.Equal("completed", harvested.Text("status"));

        var logs = await farm.Client.GetExpectingOkAsync($"/api/v1/harvest/logs?batchId={batch.Id()}");
        var log = Assert.Single(logs.EnumerateArray());
        Assert.Equal(2, log.GetProperty("traysHarvested").GetInt32());
        Assert.Equal(840m, log.GetProperty("grossYieldGrams").GetDecimal());
        Assert.Equal(820m, log.GetProperty("netYieldGrams").GetDecimal());
    }

    [IntegrationFact]
    public async Task PartialHarvestsAddUpAndTheFinalHarvestClosesTheBatch()
    {
        var farm = await factory.CreateFarmAsync("partial");
        var recipeId = await farm.CreateRecipeAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));
        var batchId = await farm.CreateGrowingBatchAsync(recipeId, trayCount: 4);

        await farm.Client.PostExpectingAsync(
            "/api/v1/harvest/log", new { batchId, traysHarvested = 1, grossYieldGrams = 400m, cullWasteGrams = 10m }, HttpStatusCode.Created);
        var afterFirst = await farm.Client.GetExpectingOkAsync($"/api/v1/batches/{batchId}");
        Assert.Equal("harvesting", afterFirst.Text("status"));

        using var tooManyTrays = await farm.Client.PostAsJsonAsync(
            "/api/v1/harvest/log", new { batchId, traysHarvested = 4, grossYieldGrams = 1600m });
        await tooManyTrays.AssertStatusAsync(HttpStatusCode.BadRequest);

        var closed = await farm.Client.PostExpectingAsync(
            $"/api/v1/batches/{batchId}/harvest", new { actualYieldGrams = 1200m, wasteGrams = 30m }, HttpStatusCode.OK);
        Assert.Equal("completed", closed.Text("status"));
        Assert.Equal(1590m, closed.GetProperty("actualYieldTotalGrams").GetDecimal());
        Assert.Equal(40m, closed.GetProperty("wasteGrams").GetDecimal());

        var logs = await farm.Client.GetExpectingOkAsync($"/api/v1/harvest/logs?batchId={batchId}");
        Assert.Equal(4, logs.EnumerateArray().Sum(log => log.GetProperty("traysHarvested").GetInt32()));

        using var logAfterClose = await farm.Client.PostAsJsonAsync(
            "/api/v1/harvest/log", new { batchId, traysHarvested = 1, grossYieldGrams = 100m });
        await logAfterClose.AssertStatusAsync(HttpStatusCode.Conflict);
    }

    [IntegrationFact]
    public async Task EmptyHarvestIsRejected()
    {
        var farm = await factory.CreateFarmAsync("empty");
        var recipeId = await farm.CreateRecipeAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));
        var batchId = await farm.CreateBatchAsync(recipeId, trayCount: 2);

        using var response = await farm.Client.PostAsJsonAsync($"/api/v1/batches/{batchId}/harvest", new { actualYieldGrams = 0m });

        await response.AssertStatusAsync(HttpStatusCode.BadRequest);
    }

    [IntegrationFact]
    public async Task PackagedLotMustComeFromAHarvestOfTheSameVariety()
    {
        var farm = await factory.CreateFarmAsync("lotsrc");
        var sunflower = await farm.CreateVarietyAsync(await farm.CreateCropAsync());
        var radish = await farm.CreateVarietyAsync(await farm.CreateCropAsync("Radish"));
        var batchId = await farm.CreateGrowingBatchAsync(await farm.CreateRecipeAsync(sunflower), trayCount: 2);
        await farm.Client.PostExpectingAsync(
            $"/api/v1/batches/{batchId}/harvest", new { actualYieldGrams = 800m }, HttpStatusCode.OK);
        var logs = await farm.Client.GetExpectingOkAsync($"/api/v1/harvest/logs?batchId={batchId}");
        var harvestLogId = logs[0].Id();

        var radishProduct = await farm.CreateProductAsync(radish, "Radish 50g");
        using var mismatched = await farm.Client.PostAsJsonAsync("/api/v1/packaged-stock", new
        {
            facilityId = farm.RequireFacility(),
            productId = radishProduct,
            primaryHarvestLogId = harvestLogId,
            unitsPackaged = 8,
        });
        await mismatched.AssertStatusAsync(HttpStatusCode.BadRequest);

        var sunflowerProduct = await farm.CreateProductAsync(sunflower);
        await farm.Client.PostExpectingAsync("/api/v1/packaged-stock", new
        {
            facilityId = farm.RequireFacility(),
            productId = sunflowerProduct,
            primaryHarvestLogId = harvestLogId,
            unitsPackaged = 8,
        }, HttpStatusCode.Created);
    }

    [IntegrationFact]
    public async Task BatchCannotSkipStages()
    {
        var farm = await factory.CreateFarmAsync("skip");
        var recipeId = await farm.CreateRecipeAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));
        var batch = await farm.Client.PostExpectingAsync("/api/v1/batches", new
        {
            facilityId = farm.RequireFacility(),
            recipeId,
            trayCount = 2,
            targetHarvestAt = DateTimeOffset.UtcNow.AddDays(10),
        }, HttpStatusCode.Created);

        using var response = await farm.Client.PostAsJsonAsync(
            $"/api/v1/batches/{batch.Id()}/advance", new { status = "harvesting" });

        await response.AssertStatusAsync(HttpStatusCode.Conflict);
    }

    [IntegrationFact]
    public async Task CreateBatchAcceptsStatusAndCustomerAllocations()
    {
        var farm = await factory.CreateFarmAsync("batch-alloc");
        var recipeId = await farm.CreateRecipeAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));
        var cafe = await farm.CreateCustomerAsync("Green Bowl Cafe");
        var market = await farm.CreateCustomerAsync("Saturday Market");

        var created = await farm.Client.PostExpectingAsync("/api/v1/batches", new
        {
            facilityId = farm.RequireFacility(),
            recipeId,
            trayCount = 10,
            targetHarvestAt = DateTimeOffset.UtcNow.AddDays(8),
            status = "growing",
            allocations = new[]
            {
                new { customerId = cafe, trayCount = 6 },
                new { customerId = market, trayCount = 3 },
            },
        }, HttpStatusCode.Created);

        Assert.Equal("growing", created.Text("status"));
        Assert.Equal(10, created.GetProperty("trayCountStarted").GetInt32());
        var rows = created.GetProperty("allocations").EnumerateArray().ToList();
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, row => row.GetProperty("customerId").GetGuid() == cafe && row.GetProperty("trayCount").GetInt32() == 6);
        Assert.Contains(rows, row => row.GetProperty("customerId").GetGuid() == market && row.GetProperty("trayCount").GetInt32() == 3);

        var listed = Assert.Single(
            (await farm.Client.GetExpectingOkAsync("/api/v1/batches")).EnumerateArray());
        Assert.Equal(2, listed.GetProperty("allocations").GetArrayLength());

        using var soaking = await farm.Client.PostAsJsonAsync("/api/v1/batches", new
        {
            facilityId = farm.RequireFacility(),
            recipeId,
            trayCount = 2,
            targetHarvestAt = DateTimeOffset.UtcNow.AddDays(8),
            status = "soaking",
        });
        await soaking.AssertStatusAsync(HttpStatusCode.BadRequest);

        using var tooMany = await farm.Client.PostAsJsonAsync("/api/v1/batches", new
        {
            facilityId = farm.RequireFacility(),
            recipeId,
            trayCount = 2,
            targetHarvestAt = DateTimeOffset.UtcNow.AddDays(8),
            allocations = new[] { new { customerId = cafe, trayCount = 3 } },
        });
        await tooMany.AssertStatusAsync(HttpStatusCode.BadRequest);
    }

    [IntegrationFact]
    public async Task BatchCanBeTerminatedWithAReason()
    {
        var farm = await factory.CreateFarmAsync("terminate");
        var recipeId = await farm.CreateRecipeAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));
        var batch = await farm.Client.PostExpectingAsync("/api/v1/batches", new
        {
            facilityId = farm.RequireFacility(),
            recipeId,
            trayCount = 2,
            targetHarvestAt = DateTimeOffset.UtcNow.AddDays(10),
        }, HttpStatusCode.Created);

        using var withoutReason = await farm.Client.PostAsJsonAsync(
            $"/api/v1/batches/{batch.Id()}/terminate", new { reason = "" });
        await withoutReason.AssertStatusAsync(HttpStatusCode.BadRequest);

        var terminated = await farm.Client.PostExpectingAsync(
            $"/api/v1/batches/{batch.Id()}/terminate", new { reason = "Mould in two trays", wasteGrams = 300m }, HttpStatusCode.OK);
        Assert.Equal("terminated", terminated.Text("status"));
    }

    [IntegrationFact]
    public async Task BatchListFiltersOpenAndClosedBatchesByStatus()
    {
        var farm = await factory.CreateFarmAsync("batch-status");
        var recipeId = await farm.CreateRecipeAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));
        async Task<JsonElement> CreateBatchAsync() => await farm.Client.PostExpectingAsync("/api/v1/batches", new
        {
            facilityId = farm.RequireFacility(),
            recipeId,
            trayCount = 2,
            targetHarvestAt = DateTimeOffset.UtcNow.AddDays(10),
        }, HttpStatusCode.Created);
        var open = await CreateBatchAsync();
        var closed = await CreateBatchAsync();
        await farm.Client.PostExpectingAsync($"/api/v1/batches/{closed.Id()}/terminate", new { reason = "Mould" }, HttpStatusCode.OK);

        async Task<List<Guid>> ListAsync(string query) =>
            (await farm.Client.GetExpectingOkAsync($"/api/v1/batches{query}")).EnumerateArray().Select(b => b.Id()).ToList();
        Assert.Equal([open.Id()], await ListAsync(""));
        Assert.Equal([open.Id()], await ListAsync($"?status={open.Text("status")}"));
        Assert.Equal([closed.Id()], await ListAsync("?status=terminated"));
        Assert.Empty(await ListAsync("?status=completed"));
        Assert.Equal([open.Id(), closed.Id()], await ListAsync("?includeClosed=true"));
    }

    [IntegrationFact]
    public async Task TaskCanBeCreatedCompletedAndRescheduled()
    {
        var farm = await factory.CreateFarmAsync("tasks");
        var facilityId = farm.RequireFacility();

        var toComplete = await farm.Client.PostExpectingAsync("/api/v1/tasks", new
        {
            facilityId,
            category = "watering",
            priority = "medium",
            title = "Water rack A",
            dueDate = DateOnly.FromDateTime(DateTime.UtcNow),
        }, HttpStatusCode.Created);
        var toReschedule = await farm.Client.PostExpectingAsync("/api/v1/tasks", new
        {
            facilityId,
            category = "sanitation",
            priority = "low",
            title = "Sanitise trays",
            dueDate = DateOnly.FromDateTime(DateTime.UtcNow),
        }, HttpStatusCode.Created);

        await farm.Client.PostExpectingAsync(
            $"/api/v1/tasks/{toComplete.Id()}/complete", new { notes = "Done" }, HttpStatusCode.OK);
        await farm.Client.PostExpectingAsync(
            $"/api/v1/tasks/{toReschedule.Id()}/reschedule",
            new { newDueDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(2)) },
            HttpStatusCode.OK);
    }

    [IntegrationFact]
    public async Task PlanCommitIsIdempotent()
    {
        var farm = await factory.CreateFarmAsync("plan");
        var request = new { facilityId = farm.RequireFacility(), idempotencyKey = Guid.NewGuid() };

        using var first = await farm.Client.PostAsJsonAsync("/api/v1/planning/commit", request);
        using var second = await farm.Client.PostAsJsonAsync("/api/v1/planning/commit", request);

        await first.AssertSuccessAsync();
        await second.AssertSuccessAsync();
        using var firstBody = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        using var secondBody = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        var original = firstBody.RootElement;
        var replay = secondBody.RootElement;
        Assert.False(original.GetProperty("wasReplayed").GetBoolean());
        Assert.True(replay.GetProperty("wasReplayed").GetBoolean());
        Assert.Equal(original.Text("planVersionId"), replay.Text("planVersionId"));
        Assert.Equal(
            original.GetProperty("batchesCreated").GetInt32(),
            replay.GetProperty("batchesCreated").GetInt32());
        Assert.Equal(
            original.GetProperty("totalExpectedYieldGrams").GetDecimal(),
            replay.GetProperty("totalExpectedYieldGrams").GetDecimal());
    }
}
