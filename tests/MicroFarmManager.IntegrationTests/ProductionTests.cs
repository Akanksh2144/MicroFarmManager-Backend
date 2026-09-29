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

        var harvested = await farm.Client.PostExpectingAsync(
            $"/api/v1/batches/{batch.Id()}/harvest", new { actualYieldGrams = 820m, wasteGrams = 20m }, HttpStatusCode.OK);

        Assert.Equal("completed", harvested.Text("status"));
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
