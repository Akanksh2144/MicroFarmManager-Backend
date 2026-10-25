using System.Net;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class TaskCropNameTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task TasksAndSeedPrepNameTheCrop()
    {
        var farm = await factory.CreateFarmAsync("cropnames");
        var cropId = await farm.CreateCropAsync("Radish");
        var cropName = (await farm.Client.GetExpectingOkAsync($"/api/v1/crops/{cropId}")).Text("name");
        var batchId = await farm.CreateBatchAsync(cropId, trayCount: 4);
        var task = await farm.Client.PostExpectingAsync("/api/v1/tasks", new
        {
            facilityId = farm.RequireFacility(),
            batchId,
            category = "seeding",
            priority = "medium",
            title = "Sow",
            dueDate = DateOnly.FromDateTime(DateTime.UtcNow),
        }, HttpStatusCode.Created);

        var tasks = await farm.Client.GetExpectingOkAsync($"/api/v1/tasks?facilityId={farm.RequireFacility()}");
        Assert.Equal(cropName, tasks.EnumerateArray().Single(t => t.Id() == task.Id()).Text("crop"));

        var prep = await farm.Client.GetExpectingOkAsync($"/api/v1/tasks/seed-prep?facilityId={farm.RequireFacility()}");
        var row = Assert.Single(prep.EnumerateArray());
        Assert.Equal(cropName, row.Text("cropName"));
        Assert.Equal(cropName, row.Text("variety"));
    }
}
