using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

/// <summary>
/// A batch with trays still growing closes only when the caller says so
/// (closeBatch); the default keeps the trays growing.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class PartialHarvestTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task FullHarvestClosesTheBatchAndItsHarvestTask()
    {
        var (farm, batchId, taskId) = await GrowingBatchWithHarvestTaskAsync("fullharvest", trays: 2);

        var log = await farm.Client.PostExpectingAsync(
            "/api/v1/harvest/log", new { batchId, traysHarvested = 2, grossYieldGrams = 800m }, HttpStatusCode.Created);

        Assert.Equal("completed", log.Text("batchStatus"));
        Assert.Equal(0, log.GetProperty("traysRemaining").GetInt32());
        Assert.Equal("completed", await TaskStatusAsync(taskId));
        Assert.Equal(0L, await CulledTraysAsync(batchId));
    }

    [IntegrationFact]
    public async Task PartialHarvestThenCompletingWithCloseBatchCullsTheRestAndClosesTheBatch()
    {
        var (farm, batchId, taskId) = await GrowingBatchWithHarvestTaskAsync("partialclose", trays: 4);
        var log = await farm.Client.PostExpectingAsync(
            "/api/v1/harvest/log", new { batchId, traysHarvested = 1, grossYieldGrams = 400m }, HttpStatusCode.Created);
        Assert.Equal("harvesting", log.Text("batchStatus"));
        Assert.Equal(3, log.GetProperty("traysRemaining").GetInt32());

        var listed = await HarvestTaskAsync(farm, taskId);
        Assert.Equal(4, listed.GetProperty("trays").GetInt32());
        Assert.Equal(3, listed.GetProperty("traysRemaining").GetInt32());

        var completed = await farm.Client.PostExpectingAsync(
            $"/api/v1/tasks/{taskId}/complete", new { closeBatch = true }, HttpStatusCode.OK);

        Assert.True(completed.GetProperty("completed").GetBoolean());
        Assert.Equal("completed", completed.Text("batchStatus"));
        Assert.Equal("completed", await TaskStatusAsync(taskId));
        var batch = await farm.Client.GetExpectingOkAsync($"/api/v1/batches/{batchId}");
        Assert.Equal("completed", batch.Text("status"));
        Assert.Equal(3L, await CulledTraysAsync(batchId));
        Assert.Equal(farm.UserId.ToString(), await CulledTraysUpdatedByAsync(batchId));
    }

    [IntegrationTheory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task PartialHarvestThenCompletingWithoutCloseBatchKeepsTheTraysGrowing(bool? closeBatch)
    {
        var (farm, batchId, taskId) = await GrowingBatchWithHarvestTaskAsync("partialkeep", trays: 4);
        await farm.Client.PostExpectingAsync(
            "/api/v1/harvest/log", new { batchId, traysHarvested = 1, grossYieldGrams = 400m }, HttpStatusCode.Created);

        object body = closeBatch is { } close ? new { closeBatch = close } : new { notes = "Cut the first tray" };
        var kept = await farm.Client.PostExpectingAsync($"/api/v1/tasks/{taskId}/complete", body, HttpStatusCode.OK);

        Assert.False(kept.GetProperty("completed").GetBoolean());
        Assert.Equal(JsonValueKind.Null, kept.GetProperty("completedAt").ValueKind);
        Assert.Equal("harvesting", kept.Text("batchStatus"));
        Assert.Equal(3, kept.GetProperty("traysRemaining").GetInt32());
        Assert.Equal("pending", await TaskStatusAsync(taskId));
        var batch = await farm.Client.GetExpectingOkAsync($"/api/v1/batches/{batchId}");
        Assert.Equal("harvesting", batch.Text("status"));
        Assert.Equal(0L, await CulledTraysAsync(batchId));

        var last = await farm.Client.PostExpectingAsync(
            "/api/v1/harvest/log", new { batchId, traysHarvested = 3, grossYieldGrams = 1200m }, HttpStatusCode.Created);
        Assert.Equal("completed", last.Text("batchStatus"));
        Assert.Equal("completed", await TaskStatusAsync(taskId));
    }

    [IntegrationFact]
    public async Task PartialHarvestLoggedWithCloseBatchClosesTheBatchInOneWrite()
    {
        var (farm, batchId, taskId) = await GrowingBatchWithHarvestTaskAsync("logclose", trays: 4);

        var log = await farm.Client.PostExpectingAsync(
            "/api/v1/harvest/log",
            new { batchId, traysHarvested = 1, grossYieldGrams = 400m, closeBatch = true },
            HttpStatusCode.Created);

        Assert.Equal("completed", log.Text("batchStatus"));
        Assert.Equal(0, log.GetProperty("traysRemaining").GetInt32());
        Assert.Equal(1, log.GetProperty("traysHarvested").GetInt32());
        Assert.Equal("completed", await TaskStatusAsync(taskId));
        Assert.Equal(3L, await CulledTraysAsync(batchId));
    }

    [IntegrationFact]
    public async Task PlanDerivedHarvestStepStaysListedUntilTheLastTray()
    {
        var farm = await factory.CreateFarmAsync("synthharvest");
        var recipeId = await farm.CreateRecipeAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));
        var batchId = await farm.CreateGrowingBatchAsync(recipeId, trayCount: 4);
        await farm.Client.PostExpectingAsync(
            "/api/v1/harvest/log", new { batchId, traysHarvested = 1, grossYieldGrams = 400m }, HttpStatusCode.Created);

        var step = await HarvestTaskAsync(farm, batchId);
        Assert.Equal(3, step.GetProperty("traysRemaining").GetInt32());

        var kept = await farm.Client.PostExpectingAsync($"/api/v1/tasks/{batchId}/complete", new { }, HttpStatusCode.OK);
        Assert.False(kept.GetProperty("completed").GetBoolean());
        Assert.Equal("harvesting", (await farm.Client.GetExpectingOkAsync($"/api/v1/batches/{batchId}")).Text("status"));

        var closed = await farm.Client.PostExpectingAsync(
            $"/api/v1/tasks/{batchId}/complete", new { closeBatch = true }, HttpStatusCode.OK);
        Assert.True(closed.GetProperty("completed").GetBoolean());
        Assert.Equal("completed", (await farm.Client.GetExpectingOkAsync($"/api/v1/batches/{batchId}")).Text("status"));
        Assert.Equal(3L, await CulledTraysAsync(batchId));
    }

    private async Task<(TestFarm Farm, Guid BatchId, Guid TaskId)> GrowingBatchWithHarvestTaskAsync(string name, int trays)
    {
        var farm = await factory.CreateFarmAsync(name);
        var recipeId = await farm.CreateRecipeAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));
        var batchId = await farm.CreateGrowingBatchAsync(recipeId, trayCount: trays);
        var task = await farm.Client.PostExpectingAsync("/api/v1/tasks", new
        {
            facilityId = farm.RequireFacility(),
            batchId,
            category = "harvest",
            priority = "high",
            title = "Harvest",
            dueDate = DateOnly.FromDateTime(DateTime.UtcNow),
        }, HttpStatusCode.Created);
        return (farm, batchId, task.Id());
    }

    /// <summary>Lists from five days ahead so the window reaches the batch's harvest date.</summary>
    private static async Task<JsonElement> HarvestTaskAsync(TestFarm farm, Guid taskId)
    {
        var date = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(5)).ToString("yyyy-MM-dd");
        var tasks = await farm.Client.GetExpectingOkAsync($"/api/v1/tasks?date={date}&facilityId={farm.RequireFacility()}");
        return tasks.EnumerateArray().Single(t => t.Id() == taskId && t.Text("category") == "harvest");
    }

    private static Task<string> TaskStatusAsync(Guid taskId) =>
        IntegrationDatabase.ScalarAsync<string>("select status::text from public.tasks where id = @id", taskId);

    private static Task<long> CulledTraysAsync(Guid batchId) =>
        IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.batch_trays where batch_id = @id and status = 'culled'", batchId);

    /// <summary>The raw-SQL cull runs on the EF transaction's connection; every culled tray must name the caller.</summary>
    private static Task<string> CulledTraysUpdatedByAsync(Guid batchId) =>
        IntegrationDatabase.ScalarAsync<string>(
            "select string_agg(distinct coalesce(updated_by_user_id::text, 'none'), ',') from public.batch_trays where batch_id = @id and status = 'culled'",
            batchId);
}
