using System.Net;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

/// <summary>The task list looks 7 days ahead by default and up to 30 when asked.</summary>
[Collection(ApiCollection.Name)]
public sealed class TaskListWindowTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task DaysWidensTheWindowUpToThirty()
    {
        var farm = await factory.CreateFarmAsync("taskwindow");
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        foreach (var (title, offset) in new[] { ("Week task", 5), ("Month task", 20), ("Far task", 40) })
        {
            await farm.Client.PostExpectingAsync("/api/v1/tasks", new
            {
                facilityId = farm.RequireFacility(),
                category = "maintenance",
                priority = "medium",
                title,
                dueDate = today.AddDays(offset),
            }, HttpStatusCode.Created);
        }

        Assert.Equal(["Week task"], await TitlesAsync(farm, ""));
        Assert.Equal(["Week task", "Month task"], await TitlesAsync(farm, "&days=30"));
        Assert.Equal(["Week task", "Month task"], await TitlesAsync(farm, "&days=365"));
    }

    private static async Task<string[]> TitlesAsync(TestFarm farm, string query)
    {
        var tasks = await farm.Client.GetExpectingOkAsync($"/api/v1/tasks?facilityId={farm.RequireFacility()}{query}");
        return tasks.EnumerateArray().Select(t => t.Text("name")).ToArray();
    }
}
