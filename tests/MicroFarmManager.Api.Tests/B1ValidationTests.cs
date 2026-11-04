using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Json;
using MicroFarmManager.Infrastructure.Persistence;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class B1ValidationTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new UtcDateTimeOffsetConverter() },
    };

    private sealed record Stamped(DateTimeOffset At, DateTimeOffset? MaybeAt);

    [Theory]
    [InlineData("2026-09-30T14:30:00+05:30", "2026-09-30T09:00:00+00:00")]
    [InlineData("2026-09-30T09:00:00-04:00", "2026-09-30T13:00:00+00:00")]
    [InlineData("2026-09-30T09:00:00Z", "2026-09-30T09:00:00+00:00")]
    [InlineData("2026-09-30T09:00:00", "2026-09-30T09:00:00+00:00")]
    public void UtcConverterNormalisesEveryOffsetToUtc(string input, string expected)
    {
        var result = JsonSerializer.Deserialize<Stamped>($$"""{"at":"{{input}}","maybeAt":"{{input}}"}""", Json)!;

        Assert.Equal(TimeSpan.Zero, result.At.Offset);
        Assert.Equal(DateTimeOffset.Parse(expected), result.At);
        Assert.Equal(TimeSpan.Zero, result.MaybeAt!.Value.Offset);
        Assert.Equal(result.At, result.MaybeAt);
    }

    [Fact]
    public void UtcConverterKeepsNullForNullableTimestamps()
    {
        var result = JsonSerializer.Deserialize<Stamped>("""{"at":"2026-09-30T09:00:00Z","maybeAt":null}""", Json)!;

        Assert.Null(result.MaybeAt);
    }

    [Theory]
    [InlineData("\"not a date\"")]
    [InlineData("12345")]
    public void UtcConverterRejectsInvalidInput(string at)
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Stamped>($$"""{"at":{{at}}}""", Json));
    }

    [Fact]
    public void ValidSeedLotHasNoErrors()
    {
        var request = new CreateSeedLotRequest
        {
            CropId = Guid.NewGuid(),
            LotNumber = "SUN-2026-01",
            QuantityGrams = 500,
            CostPerGram = 0.05m,
            SupplierName = "True Leaf",
            GerminationRatePercent = 95,
            ReceivedDate = new DateOnly(2026, 9, 1),
            ExpiresAt = new DateOnly(2027, 9, 1),
        };

        Assert.Empty(InventoryEndpoints.ValidateSeedLot(request));
    }

    [Fact]
    public void SeedLotValidationReportsEveryInvalidField()
    {
        var request = new CreateSeedLotRequest
        {
            CropId = Guid.Empty,
            LotNumber = " ",
            QuantityGrams = 0,
            CostPerGram = -1,
            GerminationRatePercent = 120,
            SeedsPerGram = 0,
            ReceivedDate = new DateOnly(2026, 9, 1),
            ExpiresAt = new DateOnly(2026, 8, 1),
        };

        var errors = InventoryEndpoints.ValidateSeedLot(request);

        Assert.Contains(nameof(CreateSeedLotRequest.CropId), errors.Keys);
        Assert.Contains(nameof(CreateSeedLotRequest.LotNumber), errors.Keys);
        Assert.Contains(nameof(CreateSeedLotRequest.QuantityGrams), errors.Keys);
        Assert.Contains(nameof(CreateSeedLotRequest.CostPerGram), errors.Keys);
        Assert.Contains(nameof(CreateSeedLotRequest.GerminationRatePercent), errors.Keys);
        Assert.Contains(nameof(CreateSeedLotRequest.SeedsPerGram), errors.Keys);
        Assert.Contains(nameof(CreateSeedLotRequest.ExpiresAt), errors.Keys);
    }

    [Theory]
    [InlineData(null, InventoryTransactionType.CycleCountAdjustment)]
    [InlineData("adjustment", InventoryTransactionType.CycleCountAdjustment)]
    [InlineData("cycle_count_adjustment", InventoryTransactionType.CycleCountAdjustment)]
    [InlineData("waste", InventoryTransactionType.SpoilageWaste)]
    [InlineData("spoilage_waste", InventoryTransactionType.SpoilageWaste)]
    [InlineData("batch_consumption", InventoryTransactionType.BatchConsumption)]
    [InlineData("purchase_receipt", InventoryTransactionType.PurchaseReceipt)]
    public void AdjustAcceptsWhitelistedTypes(string? input, InventoryTransactionType expected)
    {
        Assert.True(InventoryEndpoints.TryResolveAdjustmentType(input, out var type, out _));
        Assert.Equal(expected, type);
    }

    [Theory]
    [InlineData("internal_transfer_in")]
    [InlineData("internal_transfer_out")]
    [InlineData("return_to_supplier")]
    [InlineData("packaging_production")]
    [InlineData("anything")]
    public void AdjustRejectsTypesOutsideTheWhitelist(string input)
    {
        Assert.False(InventoryEndpoints.TryResolveAdjustmentType(input, out _, out var error));
        Assert.NotEmpty(error);
    }

    [Theory]
    [InlineData(InventoryTransactionType.CycleCountAdjustment, "inventory:adjust")]
    [InlineData(InventoryTransactionType.SpoilageWaste, "inventory:adjust")]
    [InlineData(InventoryTransactionType.BatchConsumption, "inventory:consume")]
    [InlineData(InventoryTransactionType.PurchaseReceipt, "inventory:receive")]
    public void AdjustTypesRequireTheirOwnPermission(InventoryTransactionType type, string permission)
    {
        Assert.Contains(permission, InventoryEndpoints.AdjustmentPermission(type));
    }

    [Fact]
    public void BatchConsumptionRequiresABatch()
    {
        var request = new AdjustStockRequest
        {
            ConsumableItemId = Guid.NewGuid(),
            QuantityDelta = -5,
            TransactionType = "batch_consumption",
        };

        var errors = InventoryEndpoints.ValidateAdjustment(request, out _);

        Assert.Contains(nameof(AdjustStockRequest.BatchId), errors.Keys);
    }

    [Fact]
    public void SeedReceiptsMustUseTheSeedLotEndpoint()
    {
        var request = new AdjustStockRequest
        {
            SeedLotId = Guid.NewGuid(),
            QuantityDelta = 100,
            TransactionType = "purchase_receipt",
        };

        var errors = InventoryEndpoints.ValidateAdjustment(request, out _);

        Assert.Contains(nameof(AdjustStockRequest.SeedLotId), errors.Keys);
    }

    [Fact]
    public void AdjustmentNeedsExactlyOneItem()
    {
        var request = new AdjustStockRequest
        {
            ConsumableItemId = Guid.NewGuid(),
            SeedLotId = Guid.NewGuid(),
            QuantityDelta = 1,
        };

        Assert.Contains("ItemId", InventoryEndpoints.ValidateAdjustment(request, out _).Keys);
    }

    [Theory]
    [InlineData(0, null, "Out of Stock")]
    [InlineData(5, null, InventoryEndpoints.NotTracked)]
    [InlineData(5, 10, "Low Stock")]
    [InlineData(50, 10, "In Stock")]
    public void StockStatusReportsUnknownReorderPointsAsNotTracked(int stock, int? reorderPoint, string expected)
    {
        Assert.Equal(expected, InventoryEndpoints.StockStatus((decimal)stock, (decimal?)reorderPoint));
    }

    [Fact]
    public void SeedMixTotallingOneHundredIsValid()
    {
        var mix = new[]
        {
            new CropSeedMixItem { CropId = Guid.NewGuid(), Percentage = 60 },
            new CropSeedMixItem { CropId = Guid.NewGuid(), Percentage = 40 },
        };

        Assert.Null(CatalogEndpoints.ValidateSeedMix(mix));
    }

    [Theory]
    [InlineData(60, 30)]
    [InlineData(70, 40)]
    [InlineData(100, 0)]
    public void SeedMixMustTotalOneHundredWithPositiveShares(int first, int second)
    {
        var mix = new[]
        {
            new CropSeedMixItem { CropId = Guid.NewGuid(), Percentage = (decimal)first },
            new CropSeedMixItem { CropId = Guid.NewGuid(), Percentage = (decimal)second },
        };

        Assert.NotNull(CatalogEndpoints.ValidateSeedMix(mix));
    }

    [Fact]
    public void SeedMixRejectsDuplicateAndSingleVarieties()
    {
        var variety = Guid.NewGuid();

        Assert.NotNull(CatalogEndpoints.ValidateSeedMix(
        [
            new CropSeedMixItem { CropId = variety, Percentage = 50 },
            new CropSeedMixItem { CropId = variety, Percentage = 50 },
        ]));
        Assert.NotNull(CatalogEndpoints.ValidateSeedMix([new CropSeedMixItem { CropId = variety, Percentage = 100 }]));
        Assert.NotNull(CatalogEndpoints.ValidateSeedMix(null));
    }

    [Fact]
    public void BlendProductsNeedTwoVarietiesTotallingOneHundred()
    {
        Assert.Null(ProductEndpoints.ValidateBlend(
        [
            new ProductBlendItem(Guid.NewGuid(), 50, null),
            new ProductBlendItem(Guid.NewGuid(), 50, null),
        ]));
        Assert.NotNull(ProductEndpoints.ValidateBlend([new ProductBlendItem(Guid.NewGuid(), 100, null)]));
    }

    [Fact]
    public void SingleVarietyProductRequiresAVariety()
    {
        var errors = ProductEndpoints.ValidateCreate(
            new CreateProductRequest { Name = "Sunflower 100g", UnitPrice = 6 },
            out var type,
            out var sku,
            out _);

        Assert.Equal("single_variety_cut", type);
        Assert.Equal("sunflower-100g", sku);
        Assert.Contains(nameof(CreateProductRequest.CropId), errors.Keys);
    }

    [Theory]
    [InlineData(null, "100", "sunflower-shoots-100")]
    [InlineData(null, "200", "sunflower-shoots-200")]
    [InlineData(null, "100.50", "sunflower-shoots-100-5")]
    [InlineData("sun-100", "200", "sun-100")]
    [InlineData("  ", "100", "sunflower-shoots-100")]
    public void ANewWeightGetsItsOwnSku(string? sku, string grams, string expected)
    {
        ProductEndpoints.ValidateCreate(
            new CreateProductRequest
            {
                Name = "Sunflower shoots",
                Sku = sku,
                UnitPrice = 120,
                TargetNetWeightGrams = decimal.Parse(grams, System.Globalization.CultureInfo.InvariantCulture),
                CropId = Guid.NewGuid(),
            },
            out _,
            out var code,
            out _);

        Assert.Equal(expected, code);
    }

    [Fact]
    public void SalePriceMustBeBelowTheRegularPrice()
    {
        var errors = new Dictionary<string, string[]>();
        ProductEndpoints.AddStorefrontErrors(errors, 6, 6, null, null, false, null, null, null, null, null);
        Assert.Contains("SalePrice", errors.Keys);

        errors.Clear();
        ProductEndpoints.AddStorefrontErrors(errors, 4, 6, new DateOnly(2026, 10, 20), new DateOnly(2026, 10, 1), true, null, null, null, false, new DateOnly(2026, 10, 18));
        Assert.Contains("SaleEndsOn", errors.Keys);
        Assert.Contains("BackOn", errors.Keys);
    }

    [Fact]
    public void AProductKeepsAtMostSixPhotosAndUniqueFacts()
    {
        var images = Enumerable.Range(0, 7)
            .Select(i => new ProductImageInput($"https://cdn.example/{i}.jpg", $"{i}.jpg", null))
            .ToList();
        Assert.NotNull(ProductEndpoints.ValidateImages(images));

        var facts = new List<ProductFactInput> { new("Protein", "2 g"), new("protein", "3 g") };
        Assert.NotNull(ProductEndpoints.ValidateFacts(facts));

        var sections = Enumerable.Range(0, 6)
            .Select(i => new ProductDetailSectionInput(
                $"Section {i}",
                "paragraph",
                JsonSerializer.SerializeToElement(new { type = "doc", content = Array.Empty<object>() })))
            .ToList();
        Assert.NotNull(ProductEndpoints.ValidateDetailSections(sections));
    }

    [Fact]
    public void PackagingRunNeedsHarvestAllocations()
    {
        var today = new DateOnly(2026, 9, 30);
        var request = new CreatePackagedStockRequest(Guid.NewGuid(), Guid.NewGuid(), null, null, null, 10, null, null, null, null, null);

        Assert.Contains(
            nameof(CreatePackagedStockRequest.HarvestAllocations),
            PackagedStockEndpoints.ValidatePackagingRun(request, today).Keys);

        var withAllocation = request with { HarvestAllocations = [new PackagingHarvestAllocation(Guid.NewGuid(), 1000)] };
        Assert.Empty(PackagedStockEndpoints.ValidatePackagingRun(withAllocation, today));
    }

    [Theory]
    [InlineData(0, null, "Out of Stock")]
    [InlineData(5, null, "In Stock")]
    [InlineData(5, 10, "Low Stock")]
    public void SkuStatusHasNoHardcodedThreshold(int available, int? threshold, string expected)
    {
        Assert.Equal(expected, PackagedStockEndpoints.SkuStatus(available, threshold));
    }

    [Fact]
    public void HarvestRejectsSanitizerReadingWithoutWashing()
    {
        var request = new LogHarvestRequest
        {
            BatchId = Guid.NewGuid(),
            TraysHarvested = 2,
            GrossYieldGrams = 800,
            IsWashed = false,
            WashWaterSanitizerPpm = 50,
        };

        Assert.Contains(nameof(LogHarvestRequest.WashWaterSanitizerPpm), HarvestAllocationEndpoints.ValidateHarvest(request).Keys);
    }

    [Theory]
    [InlineData("grow", true)]
    [InlineData("cold_storage", true)]
    [InlineData("basement", false)]
    public void ZoneTypeMustBeASchemaValue(string input, bool valid)
    {
        Assert.Equal(valid, CatalogEndpoints.TryZoneType(input, out _));
    }
}
