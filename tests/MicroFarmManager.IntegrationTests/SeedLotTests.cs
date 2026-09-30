using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class SeedLotTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task SeedLotIsCreatedWithOpeningStockOnTheLedger()
    {
        var farm = await factory.CreateFarmAsync("seedlot");
        var varietyId = await farm.CreateVarietyAsync(await farm.CreateCropAsync());

        var lot = await farm.Client.PostExpectingAsync("/api/v1/inventory/seed-lots", new
        {
            cropVarietyId = varietyId,
            lotNumber = "KZ-2026-01",
            supplierName = "Kitazawa Seed Co",
            quantityGrams = 1000m,
            costPerGram = 0.8m,
            germinationRatePercent = 94m,
            seedsPerGram = 18m,
        }, HttpStatusCode.Created);
        var lotId = lot.Id();

        var items = await farm.Client.GetExpectingOkAsync("/api/v1/inventory/items");
        var listed = items.EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == lotId);
        Assert.Equal(1000m, listed.GetProperty("currentStockBase").GetDecimal());

        var receipts = await farm.Client.GetExpectingOkAsync($"/api/v1/inventory/transactions?seedLotId={lotId}");
        var receipt = Assert.Single(receipts.EnumerateArray());
        Assert.Equal("purchase_receipt", receipt.GetProperty("transactionType").GetString());
        Assert.Equal(1000m, receipt.GetProperty("quantityDelta").GetDecimal());

        var spoilage = await farm.Client.PostExpectingAsync("/api/v1/inventory/adjust", new
        {
            seedLotId = lotId,
            quantityDelta = -200m,
            transactionType = "spoilage_waste",
            reason = "Damp bag",
        }, HttpStatusCode.OK);
        Assert.Equal(800m, spoilage.GetProperty("quantityOnHand").GetDecimal());
    }

    [IntegrationFact]
    public async Task DuplicateLotFromTheSameSupplierIsRefused()
    {
        var farm = await factory.CreateFarmAsync("seeddup");
        var varietyId = await farm.CreateVarietyAsync(await farm.CreateCropAsync());

        object Lot(string lotNumber, string supplier) => new
        {
            cropVarietyId = varietyId,
            lotNumber,
            supplierName = supplier,
            quantityGrams = 500m,
        };

        await farm.Client.PostExpectingAsync("/api/v1/inventory/seed-lots", Lot("L-100", "True Leaf Market"), HttpStatusCode.Created);

        using var duplicate = await farm.Client.PostAsJsonAsync("/api/v1/inventory/seed-lots", Lot("l-100", "TRUE LEAF MARKET"));
        await duplicate.AssertStatusAsync(HttpStatusCode.Conflict);

        await farm.Client.PostExpectingAsync("/api/v1/inventory/seed-lots", Lot("L-100", "Johnny's Seeds"), HttpStatusCode.Created);
    }

    [IntegrationFact]
    public async Task ArchivedSupplierIsReusedByName()
    {
        var farm = await factory.CreateFarmAsync("seedarch");
        var varietyId = await farm.CreateVarietyAsync(await farm.CreateCropAsync());

        var first = await farm.Client.PostExpectingAsync("/api/v1/inventory/seed-lots", new
        {
            cropVarietyId = varietyId,
            lotNumber = "A-1",
            supplierName = "Old Seed House",
            quantityGrams = 100m,
        }, HttpStatusCode.Created);
        Assert.False(await IntegrationDatabase.ScalarAsync<bool>(
            "update public.suppliers set is_active = false where id = (select supplier_id from public.seed_lots where id = @id) returning is_active",
            first.Id()));

        var second = await farm.Client.PostExpectingAsync("/api/v1/inventory/seed-lots", new
        {
            cropVarietyId = varietyId,
            lotNumber = "A-2",
            supplierName = "old seed house",
            quantityGrams = 100m,
        }, HttpStatusCode.Created);

        Assert.True(await IntegrationDatabase.ScalarAsync<bool>(
            "select is_active from public.suppliers where id = (select supplier_id from public.seed_lots where id = @id)",
            second.Id()));
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(distinct supplier_id) from public.seed_lots where organization_id = (select organization_id from public.seed_lots where id = @id)",
            second.Id()));
    }

    [IntegrationFact]
    public async Task InvalidSeedLotsAreRejected()
    {
        var farm = await factory.CreateFarmAsync("seedbad");
        var varietyId = await farm.CreateVarietyAsync(await farm.CreateCropAsync());

        async Task AssertRejected(object body)
        {
            using var response = await farm.Client.PostAsJsonAsync("/api/v1/inventory/seed-lots", body);
            await response.AssertStatusAsync(HttpStatusCode.BadRequest);
        }

        await AssertRejected(new { cropVarietyId = Guid.NewGuid(), lotNumber = "X1", quantityGrams = 10m });
        await AssertRejected(new { cropVarietyId = varietyId, lotNumber = "X2", quantityGrams = 0m });
        await AssertRejected(new { cropVarietyId = varietyId, lotNumber = " ", quantityGrams = 10m });
        await AssertRejected(new { cropVarietyId = varietyId, lotNumber = "X3", quantityGrams = 10m, germinationRatePercent = 120m });
        await AssertRejected(new
        {
            cropVarietyId = varietyId,
            lotNumber = "X4",
            quantityGrams = 10m,
            receivedDate = "2026-09-10",
            expiresAt = "2026-09-01",
        });
    }

    [IntegrationFact]
    public async Task AnotherFarmsVarietyCannotBeUsed()
    {
        var owner = await factory.CreateFarmAsync("seedowner");
        var intruder = await factory.CreateFarmAsync("seedintruder");
        var varietyId = await owner.CreateVarietyAsync(await owner.CreateCropAsync());

        using var response = await intruder.Client.PostAsJsonAsync("/api/v1/inventory/seed-lots", new
        {
            cropVarietyId = varietyId,
            lotNumber = "STOLEN-1",
            quantityGrams = 100m,
        });
        await response.AssertStatusAsync(HttpStatusCode.BadRequest);
    }

    [IntegrationFact]
    public async Task ConsumableCanBeCreatedWithOpeningStock()
    {
        var farm = await factory.CreateFarmAsync("opening");

        var item = await farm.Client.PostExpectingAsync("/api/v1/inventory/consumables", new
        {
            name = "Hemp mat",
            sku = $"hemp-{Guid.NewGuid():N}"[..16],
            category = "substrate",
            baseUnit = "each",
            defaultCostPerUnit = 35m,
            reorderPoint = 20m,
            openingQuantity = 40m,
        }, HttpStatusCode.Created);

        var detail = await farm.Client.GetExpectingOkAsync($"/api/v1/inventory/consumables/{item.Id()}");
        Assert.Equal(40m, detail.GetProperty("quantityOnHand").GetDecimal());
        var receipt = Assert.Single(detail.GetProperty("recentTransactions").EnumerateArray());
        Assert.Equal("purchase_receipt", receipt.GetProperty("transactionType").GetString());

        using var negative = await farm.Client.PostAsJsonAsync("/api/v1/inventory/consumables", new
        {
            name = "Hemp mat large",
            sku = $"hmpl-{Guid.NewGuid():N}"[..16],
            openingQuantity = -1m,
        });
        await negative.AssertStatusAsync(HttpStatusCode.BadRequest);

        var withoutStock = await farm.Client.PostExpectingAsync("/api/v1/inventory/consumables", new
        {
            name = "Hemp mat small",
            sku = $"hmps-{Guid.NewGuid():N}"[..16],
        }, HttpStatusCode.Created);
        var emptyDetail = await farm.Client.GetExpectingOkAsync($"/api/v1/inventory/consumables/{withoutStock.Id()}");
        Assert.Equal(0m, emptyDetail.GetProperty("quantityOnHand").GetDecimal());
        Assert.Equal(JsonValueKind.Array, emptyDetail.GetProperty("recentTransactions").ValueKind);
        Assert.Empty(emptyDetail.GetProperty("recentTransactions").EnumerateArray());
    }
}
