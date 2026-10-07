using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Infrastructure.Persistence;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class TaskTests
{
    [Theory]
    [InlineData("seeding", true)]
    [InlineData("germination", true)]
    [InlineData("light_cycle", true)]
    [InlineData("watering", true)]
    [InlineData("harvest", true)]
    [InlineData("packaging", true)]
    [InlineData("sanitation", true)]
    [InlineData("maintenance", true)]
    [InlineData("ipm", true)]
    [InlineData("inspection", true)]
    [InlineData("other", true)]
    [InlineData("unknown_category", false)]
    public void TaskCategoryEnumParsingValidatesValues(string input, bool isValid)
    {
        var result = PgEnum.TryParse<TaskCategory>(input, out _);
        Assert.Equal(isValid, result);
    }

    [Theory]
    [InlineData("low", true)]
    [InlineData("medium", true)]
    [InlineData("high", true)]
    [InlineData("critical", true)]
    [InlineData("urgent", true)]
    [InlineData("extreme", false)]
    public void TaskPriorityEnumParsingValidatesValues(string input, bool isValid)
    {
        var result = PgEnum.TryParse<TaskPriority>(input, out _);
        Assert.Equal(isValid, result);
    }

    [Theory]
    [InlineData("pending", true)]
    [InlineData("assigned", true)]
    [InlineData("in_progress", true)]
    [InlineData("completed", true)]
    [InlineData("blocked", true)]
    [InlineData("cancelled", true)]
    [InlineData("bad_status", false)]
    public void TaskStatusEnumParsingValidatesValues(string input, bool isValid)
    {
        var result = PgEnum.TryParse<OperationalTaskStatus>(input, out _);
        Assert.Equal(isValid, result);
    }

    [Fact]
    public void TaskResponseMapsPropertiesCorrectly()
    {
        var record = new TaskRecord
        {
            Id = Guid.NewGuid(),
            OrganizationId = Guid.NewGuid(),
            FacilityId = Guid.NewGuid(),
            BatchId = Guid.NewGuid(),
            TaskNumber = "TSK-2026-001",
            Category = TaskCategory.Seeding,
            Priority = TaskPriority.High,
            Status = OperationalTaskStatus.Completed,
            Title = "Plant and humidity dome",
            Description = "Sow 8 trays of sunflower seed",
            DueDate = new DateOnly(2026, 9, 26),
            ScheduledStartAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
        };

        var response = TaskResponse.From(
            record,
            "today",
            new TaskBatchInfo(
                "SUN-2609-01",
                4,
                "Sunflower, Black Oil",
                IsBlend: false,
                TraysRemaining: 4,
                SowDate: new DateOnly(2026, 9, 26),
                HarvestDate: new DateOnly(2026, 10, 5)));

        Assert.Equal(record.Id, response.Id);
        Assert.Equal("Sep 26", response.PlantedDate);
        Assert.Equal("Oct 5", response.HarvestDate);
        Assert.Equal("Sat, Sep 26", response.DateStr);
        Assert.Equal("TSK-2026-001", response.TaskNumber);
        Assert.Equal("seeding", response.Category);
        Assert.Equal("high", response.Priority);
        Assert.Equal("Plant and humidity dome", response.Name);
        Assert.Equal("today", response.DateType);
        Assert.Equal("Sunflower, Black Oil", response.Crop);
        Assert.Equal("SUN-2609-01", response.BatchNumber);
        Assert.Equal(4, response.Trays);
        Assert.True(response.Completed);
        Assert.Null(response.TraysRemaining);
    }

    [Fact]
    public void HarvestTaskResponseCarriesTheTraysStillToHarvest()
    {
        var record = new TaskRecord
        {
            Id = Guid.NewGuid(),
            OrganizationId = Guid.NewGuid(),
            FacilityId = Guid.NewGuid(),
            BatchId = Guid.NewGuid(),
            TaskNumber = "TSK-2026-003",
            Category = TaskCategory.Harvest,
            Priority = TaskPriority.High,
            Status = OperationalTaskStatus.Pending,
            Title = "Harvest",
            DueDate = new DateOnly(2026, 9, 26),
        };

        var response = TaskResponse.From(record, "today", new TaskBatchInfo("SUN-2609-01", 4, "Sunflower", IsBlend: false, TraysRemaining: 3));

        Assert.Equal(4, response.Trays);
        Assert.Equal(3, response.TraysRemaining);
    }

    [Theory]
    [InlineData("Harvest SUN-2609-01 for The Green Fork", "Harvest Black Oil for The Green Fork")]
    [InlineData("Water sunflower trays (SUN-2609-01)", "Water sunflower trays")]
    [InlineData("Check sun-2609-01 [SUN-2609-01]", "Check sun-2609-01")]
    [InlineData("Plant and humidity dome", "Plant and humidity dome")]
    public void TitlesNameTheCropInsteadOfRepeatingTheBatchNumber(string stored, string expected)
    {
        var batch = new TaskBatchInfo("SUN-2609-01", 4, "Black Oil", IsBlend: false, TraysRemaining: 4);

        Assert.Equal(expected, TaskResponse.ReadableTitle(stored, batch));
        Assert.Equal(stored, TaskResponse.ReadableTitle(stored, null));
    }

    [Theory]
    [InlineData("Sunflower", "Standard", "Sunflower")]
    [InlineData("Sunflower", "standard", "Sunflower")]
    [InlineData("Radish", "Radish", "Radish")]
    [InlineData("Radish", null, "Radish")]
    [InlineData("Sunflower", "Black Oil", "Sunflower · Black Oil")]
    public void TasksNameTheCropAndOnlyAVarietyThatSaysSomething(string crop, string? variety, string expected) =>
        Assert.Equal(expected, CropLabel.For(crop, variety));

    [Fact]
    public void TaskWithoutABatchHasNoSowOrHarvestDate()
    {
        var record = new TaskRecord
        {
            Id = Guid.NewGuid(),
            OrganizationId = Guid.NewGuid(),
            FacilityId = Guid.NewGuid(),
            TaskNumber = "TSK-2026-004",
            Category = TaskCategory.Sanitation,
            Priority = TaskPriority.Medium,
            Status = OperationalTaskStatus.Pending,
            Title = "Sanitize racks",
            DueDate = new DateOnly(2026, 9, 26),
        };

        var response = TaskResponse.From(record, "today", null);

        Assert.Equal("-", response.PlantedDate);
        Assert.Equal("-", response.HarvestDate);
    }

    [Fact]
    public void CompletingWithoutCloseBatchKeepsTraysGrowing()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var request = JsonSerializer.Deserialize<CompleteTaskRequest>("""{"completedAt":"2026-09-26T08:00:00Z"}""", web)!;
        var harvest = JsonSerializer.Deserialize<LogHarvestRequest>("""{"traysHarvested":1,"grossYieldGrams":100}""", web)!;

        Assert.Null(request.CloseBatch);
        Assert.False(harvest.CloseBatch);
    }

    [Fact]
    public void TaskResponseWithoutBatchHasNoTrays()
    {
        var record = new TaskRecord
        {
            Id = Guid.NewGuid(),
            OrganizationId = Guid.NewGuid(),
            FacilityId = Guid.NewGuid(),
            TaskNumber = "TSK-2026-002",
            Category = TaskCategory.Other,
            Priority = TaskPriority.Low,
            Status = OperationalTaskStatus.Pending,
            Title = "Clean the soak area",
            DueDate = new DateOnly(2026, 9, 26),
        };

        var response = TaskResponse.From(record, "today", batch: null);

        Assert.Null(response.BatchNumber);
        Assert.Equal(0, response.Trays);
        Assert.Equal(string.Empty, response.Crop);
    }

    [Fact]
    public void SeedPrepResponseMapsPropertiesCorrectly()
    {
        var prep = new SeedPrepResponse(
            CropName: "Sunflower",
            Variety: "Black Oil",
            IsBlend: false,
            TraysNeeded: 10,
            SeedRateGrams: 120m,
            TotalDrySeedGrams: 1200m,
            InventoryStatus: "In Stock",
            StockOnHandKg: 25.5m,
            Prepped: false);

        Assert.Equal("Sunflower", prep.CropName);
        Assert.Equal("Black Oil", prep.Variety);
        Assert.Equal(10, prep.TraysNeeded);
        Assert.Equal(1200m, prep.TotalDrySeedGrams);
        Assert.Equal("In Stock", prep.InventoryStatus);
        Assert.False(prep.Prepped);
    }
}
