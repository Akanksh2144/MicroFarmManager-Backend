using MicroFarmManager.Domain.Scheduling;
using MicroFarmManager.Infrastructure.Persistence;
using MicroFarmManager.Infrastructure.Planning;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class ProductDemandConverterTests
{
    private static ProductRecord SingleVarietyProduct(Guid? varietyId = null, decimal? weight = 50m) => new()
    {
        Id = Guid.NewGuid(),
        OrganizationId = Guid.NewGuid(),
        Name = "Sunflower Cut",
        Sku = "sun-cut",
        ProductType = ProductType.SingleVarietyCut,
        CropVarietyId = varietyId ?? Guid.NewGuid(),
        TargetNetWeightGrams = weight,
    };

    [Fact]
    public void SingleVarietyConvertsUnitsToGrams()
    {
        var varietyId = Guid.NewGuid();
        var result = ProductDemandConverter.ConvertUnits(
            SingleVarietyProduct(varietyId, 50m), [], 4);

        var demand = Assert.Single(result.Demands);
        Assert.Equal(varietyId, demand.VarietyId);
        Assert.Equal(200m, demand.Grams);
        Assert.Equal(4, demand.Units);
        Assert.Equal(50m, demand.GramsPerUnit);
        Assert.Equal(FulfillmentForm.FreshCut, demand.Form);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void MissingWeightProducesWarningAndNoDemand()
    {
        var result = ProductDemandConverter.ConvertUnits(
            SingleVarietyProduct(weight: null), [], 4);

        Assert.Empty(result.Demands);
        var warning = Assert.Single(result.Warnings);
        Assert.Equal(PlanWarningCode.MissingProductWeight, warning.Code);
    }

    [Fact]
    public void BlendSplitsDemandByPercentage()
    {
        var varietyA = Guid.NewGuid();
        var varietyB = Guid.NewGuid();
        var product = SingleVarietyProduct(weight: 100m);
        product.ProductType = ProductType.BlendMixCut;
        product.CropVarietyId = null;

        var items = new List<ProductRecipeItemRecord>
        {
            new() { Id = Guid.NewGuid(), OrganizationId = product.OrganizationId, ProductId = product.Id, CropVarietyId = varietyA, Percentage = 60m },
            new() { Id = Guid.NewGuid(), OrganizationId = product.OrganizationId, ProductId = product.Id, CropVarietyId = varietyB, Percentage = 40m },
        };

        var result = ProductDemandConverter.ConvertUnits(product, items, 2);

        Assert.Equal(2, result.Demands.Count);
        Assert.Equal(120m, result.Demands.Single(d => d.VarietyId == varietyA).Grams);
        Assert.Equal(80m, result.Demands.Single(d => d.VarietyId == varietyB).Grams);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void BlendWithoutRecipeItemsIsUnplannable()
    {
        var product = SingleVarietyProduct(weight: 100m);
        product.ProductType = ProductType.BlendMixCut;
        product.CropVarietyId = null;

        var result = ProductDemandConverter.ConvertUnits(product, [], 2);

        Assert.Empty(result.Demands);
        Assert.Equal(PlanWarningCode.UnplannableProduct, Assert.Single(result.Warnings).Code);
    }

    [Fact]
    public void LiveTrayPlansWholeTraysWithoutConversion()
    {
        var varietyId = Guid.NewGuid();
        var product = SingleVarietyProduct(varietyId);
        product.ProductType = ProductType.LiveTray;

        var result = ProductDemandConverter.ConvertUnits(product, [], 3);

        var demand = Assert.Single(result.Demands);
        Assert.Equal(FulfillmentForm.LiveTray, demand.Form);
        Assert.Equal(3, demand.Units);
        Assert.Equal(0m, demand.Grams);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void LiveTrayWithoutVarietyIsUnplannable()
    {
        var product = SingleVarietyProduct();
        product.ProductType = ProductType.LiveTray;
        product.CropVarietyId = null;

        var result = ProductDemandConverter.ConvertUnits(product, [], 3);

        Assert.Empty(result.Demands);
        Assert.Equal(PlanWarningCode.UnplannableProduct, Assert.Single(result.Warnings).Code);
    }

    [Fact]
    public void ZeroUnitsProducesNothing()
    {
        var result = ProductDemandConverter.ConvertUnits(SingleVarietyProduct(), [], 0);

        Assert.Empty(result.Demands);
        Assert.Empty(result.Warnings);
    }
}
