using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Infrastructure.Persistence;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class InventoryAndHarvestTests
{
    [Theory]
    [InlineData("substrate", true)]
    [InlineData("packaging", true)]
    [InlineData("nutrient", true)]
    [InlineData("sanitation", true)]
    [InlineData("tray_supply", true)]
    [InlineData("equipment_part", true)]
    [InlineData("general", true)]
    [InlineData("invalid_category", false)]
    public void ConsumableCategoryEnumParsingValidatesValues(string input, bool isValid)
    {
        var result = PgEnum.TryParse<ConsumableCategory>(input, out _);
        Assert.Equal(isValid, result);
    }

    [Theory]
    [InlineData("active", true)]
    [InlineData("quarantine", true)]
    [InlineData("depleted", true)]
    [InlineData("expired", true)]
    [InlineData("recalled", true)]
    [InlineData("archived", false)]
    public void SeedLotStatusEnumParsingValidatesValues(string input, bool isValid)
    {
        var result = PgEnum.TryParse<SeedLotStatus>(input, out _);
        Assert.Equal(isValid, result);
    }

    [Theory]
    [InlineData("grade_a", true)]
    [InlineData("grade_b", true)]
    [InlineData("substandard", true)]
    [InlineData("cull", true)]
    [InlineData("premium", false)]
    public void HarvestQualityGradeEnumParsingValidatesValues(string input, bool isValid)
    {
        var result = PgEnum.TryParse<HarvestQualityGrade>(input, out _);
        Assert.Equal(isValid, result);
    }

    [Fact]
    public void ConsumableItemResponseMapsCorrectly()
    {
        var record = new ConsumableItemRecord
        {
            Id = Guid.NewGuid(),
            OrganizationId = Guid.NewGuid(),
            Sku = "SUB-COCO-01",
            Name = "Organic Coco Coir 50L",
            Category = ConsumableCategory.Substrate,
            BaseUnit = "bags",
            DefaultCostPerUnit = 12.50m,
            ReorderPoint = 5m,
            ReorderQuantity = 20m,
            Description = "Washed and buffered coconut coir block",
            IsActive = true,
        };

        var response = ConsumableItemResponse.From(record);

        Assert.Equal(record.Id, response.Id);
        Assert.Equal("SUB-COCO-01", response.Sku);
        Assert.Equal("substrate", response.Category);
        Assert.Equal(12.50m, response.DefaultCostPerUnit);
        Assert.Equal(5m, response.ReorderPoint);
        Assert.True(response.IsActive);
    }

    [Fact]
    public void HarvestLogResponseMapsCorrectly()
    {
        var logId = Guid.NewGuid();
        var batchId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var response = new HarvestLogResponse(
            logId,
            batchId,
            "B-20261001-A1B2",
            "HL-B-20261001-A1B2-2610011200",
            10,
            2500m,
            150m,
            2350m,
            "grade_a",
            true,
            now,
            "Clean harvest, crisp shoots");

        Assert.Equal(logId, response.Id);
        Assert.Equal("B-20261001-A1B2", response.BatchNumber);
        Assert.Equal(10, response.TraysHarvested);
        Assert.Equal(2500m, response.GrossYieldGrams);
        Assert.Equal(150m, response.CullWasteGrams);
        Assert.Equal(2350m, response.NetYieldGrams);
        Assert.Equal("grade_a", response.QualityGrade);
        Assert.True(response.IsWashed);
    }

    [Fact]
    public void SalesOrderAllocationResponseMapsCorrectly()
    {
        var allocationId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var lineId = Guid.NewGuid();
        var stockId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var response = new SalesOrderAllocationResponse(
            allocationId,
            orderId,
            "SO-20261001-C3D4",
            lineId,
            "Sunflower Microgreens 100g",
            stockId,
            "PKG-20261001-01",
            12,
            12,
            now);

        Assert.Equal(allocationId, response.Id);
        Assert.Equal(orderId, response.SalesOrderId);
        Assert.Equal("SO-20261001-C3D4", response.OrderNumber);
        Assert.Equal(lineId, response.SalesOrderLineId);
        Assert.Equal("Sunflower Microgreens 100g", response.ProductName);
        Assert.Equal(stockId, response.PackagedStockId);
        Assert.Equal("PKG-20261001-01", response.PackageLotNumber);
        Assert.Equal(12, response.QuantityAllocated);
        Assert.Equal(12, response.QuantityFulfilled);
    }
}
