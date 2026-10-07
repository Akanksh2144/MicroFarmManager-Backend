using System.Net;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

/// <summary>
/// Onboarding gives every crop a "Standard" variety, so tasks and seed prep must name the crop,
/// not the variety, or every crop on the farm reads "Standard".
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class TaskCropNameTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task TasksAndSeedPrepNameTheCropOfAStandardVariety()
    {
        var farm = await factory.CreateFarmAsync("cropnames");
        var cropName = $"Radish {Guid.NewGuid():N}"[..20];
        var cropId = (await farm.Client.PostExpectingAsync(
            "/api/v1/crops", new { name = cropName, category = "microgreens" }, HttpStatusCode.Created)).Id();
        var variety = await farm.Client.PostExpectingAsync(
            "/api/v1/varieties", new { cropId, name = "Standard" }, HttpStatusCode.Created);
        var recipeId = await farm.CreateRecipeAsync(variety.Id());
        var batchId = await farm.CreateBatchAsync(recipeId, trayCount: 4);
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
        Assert.Equal("Standard", row.Text("variety"));
    }
}
