using System.Net;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

/// <summary>
/// Open stored tasks can be edited and deleted. Batch steps follow their batch, and
/// completed tasks stay in the record.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class TaskEditDeleteTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task AnOpenTaskCanBeEditedAndThenDeleted()
    {
        var farm = await factory.CreateFarmAsync("taskedit");
        var taskId = await CreateTaskAsync(farm, null, "maintenance", "Fix the fan");

        var edited = await farm.Client.SendExpectingAsync(
            HttpMethod.Patch,
            $"/api/v1/tasks/{taskId}",
            new { title = "  Replace the rack B fan  ", category = "sanitation", priority = "high", description = "Bring a spare." },
            HttpStatusCode.OK);

        Assert.Equal("Replace the rack B fan", edited.Text("name"));
        Assert.Equal("sanitation", edited.Text("category"));
        Assert.Equal("high", edited.Text("priority"));
        Assert.Equal("Bring a spare.", edited.Text("description"));

        await farm.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/tasks/{taskId}", new { title = " " }, HttpStatusCode.BadRequest);
        await farm.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/tasks/{taskId}", new { category = "nope" }, HttpStatusCode.BadRequest);

        await farm.Client.SendExpectingAsync(HttpMethod.Delete, $"/api/v1/tasks/{taskId}", null, HttpStatusCode.NoContent);
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>("select count(*) from public.tasks where id = @id", taskId));
        await farm.Client.SendExpectingAsync(HttpMethod.Delete, $"/api/v1/tasks/{taskId}", null, HttpStatusCode.NotFound);
    }

    [IntegrationFact]
    public async Task CompletedTasksStayAndCannotBeEdited()
    {
        var farm = await factory.CreateFarmAsync("taskdonestays");
        var taskId = await CreateTaskAsync(farm, null, "sanitation", "Sanitize racks");
        await farm.Client.PostExpectingAsync($"/api/v1/tasks/{taskId}/complete", new { }, HttpStatusCode.OK);

        await farm.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/tasks/{taskId}", new { title = "Renamed" }, HttpStatusCode.Conflict);
        await farm.Client.SendExpectingAsync(HttpMethod.Delete, $"/api/v1/tasks/{taskId}", null, HttpStatusCode.Conflict);

        await farm.Client.PostExpectingAsync($"/api/v1/tasks/{taskId}/reopen", new { }, HttpStatusCode.OK);
        await farm.Client.SendExpectingAsync(HttpMethod.Delete, $"/api/v1/tasks/{taskId}", null, HttpStatusCode.NoContent);
    }

    [IntegrationFact]
    public async Task BatchStepsFollowTheirBatch()
    {
        var farm = await factory.CreateFarmAsync("taskbatchstep");
        var recipeId = await farm.CreateRecipeAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));
        var batchId = await farm.CreateBatchAsync(recipeId, trayCount: 3);
        var soak = await CreateTaskAsync(farm, batchId, "seeding", "Pre-soak seed");
        var watering = await CreateTaskAsync(farm, batchId, "watering", "Water the trays");

        var renamed = await farm.Client.SendExpectingAsync(
            HttpMethod.Patch, $"/api/v1/tasks/{soak}", new { title = "Soak the pea seed", priority = "high" }, HttpStatusCode.OK);
        Assert.Equal("Soak the pea seed", renamed.Text("name"));
        await farm.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/tasks/{soak}", new { category = "other" }, HttpStatusCode.BadRequest);
        await farm.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/tasks/{watering}", new { category = "harvest" }, HttpStatusCode.BadRequest);
        await farm.Client.SendExpectingAsync(HttpMethod.Delete, $"/api/v1/tasks/{soak}", null, HttpStatusCode.Conflict);

        await farm.Client.SendExpectingAsync(HttpMethod.Delete, $"/api/v1/tasks/{watering}", null, HttpStatusCode.NoContent);

        await farm.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/tasks/{batchId}", new { title = "x" }, HttpStatusCode.Conflict);
        await farm.Client.SendExpectingAsync(HttpMethod.Delete, $"/api/v1/tasks/{batchId}", null, HttpStatusCode.Conflict);
        await farm.Client.SendExpectingAsync(HttpMethod.Delete, $"/api/v1/tasks/{Guid.NewGuid()}", null, HttpStatusCode.NotFound);
    }

    private static async Task<Guid> CreateTaskAsync(TestFarm farm, Guid? batchId, string category, string title)
    {
        var task = await farm.Client.PostExpectingAsync("/api/v1/tasks", new
        {
            facilityId = farm.RequireFacility(),
            batchId,
            category,
            priority = "medium",
            title,
            dueDate = DateOnly.FromDateTime(DateTime.UtcNow),
        }, HttpStatusCode.Created);
        return task.Id();
    }
}
