using System.Net;
using System.Net.Http.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class InventoryAndSettingsTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task ConsumableStockIsReceivedAndRecorded()
    {
        var farm = await factory.CreateFarmAsync("inventory");

        var item = await farm.Client.PostExpectingAsync("/api/v1/inventory/consumables", new
        {
            name = "Coco coir block",
            sku = $"coir-{Guid.NewGuid():N}"[..16],
            category = "substrate",
            baseUnit = "g",
            defaultCostPerUnit = 0.04m,
        }, HttpStatusCode.Created);
        var itemId = item.Id();
        Assert.Equal("gram", item.Text("baseUnit"));

        using var nonCanonicalUnit = await farm.Client.PostAsJsonAsync("/api/v1/inventory/consumables", new
        {
            name = "Coco coir bale",
            sku = $"bale-{Guid.NewGuid():N}"[..16],
            baseUnit = "kg",
        });
        await nonCanonicalUnit.AssertStatusAsync(HttpStatusCode.BadRequest);

        using var receipt = await farm.Client.PostAsJsonAsync("/api/v1/inventory/adjust", new
        {
            consumableItemId = itemId,
            quantityDelta = 25m,
            transactionType = "purchase_receipt",
            reason = "Supplier delivery",
        });
        await receipt.AssertStatusAsync(HttpStatusCode.OK);

        var detail = await farm.Client.GetExpectingOkAsync($"/api/v1/inventory/consumables/{itemId}");
        Assert.Contains("25", detail.ToString());

        var listed = (await farm.Client.GetExpectingOkAsync("/api/v1/inventory/items")).EnumerateArray().Single(i => i.Id() == itemId);
        Assert.Equal(25m, listed.GetProperty("currentStockBase").GetDecimal());
        Assert.Equal(1m, listed.GetProperty("totalValue").GetDecimal());

        var transactions = await farm.Client.GetExpectingOkAsync("/api/v1/inventory/transactions");
        Assert.Contains(transactions.EnumerateArray(), entry => entry.GetProperty("consumableItemId").ToString() == itemId.ToString());
    }

    [IntegrationFact]
    public async Task LowStockFilterFindsItemsPastTheListCap()
    {
        var farm = await factory.CreateFarmAsync("lowstock");
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.consumable_items (organization_id, name, sku, category)
            select @org, 'Bulk tray ' || lpad(n::text, 3, '0'), 'bulk-' || n, 'packaging'
            from generate_series(1, 501) as n
            """, ("org", farm.OrganizationId));
        var low = await farm.Client.PostExpectingAsync("/api/v1/inventory/consumables", new
        {
            name = "Zinc plant tag",
            sku = $"zinc-{Guid.NewGuid():N}"[..16],
            category = "packaging",
            reorderPoint = 10m,
        }, HttpStatusCode.Created);

        using var everything = await farm.Client.GetAsync("/api/v1/inventory/items");
        await everything.AssertStatusAsync(HttpStatusCode.OK);
        Assert.True(everything.Headers.Contains("X-Truncated"));

        var lowStock = await farm.Client.GetExpectingOkAsync("/api/v1/inventory/items?lowStockOnly=true");
        Assert.Equal(low.Id(), Assert.Single(lowStock.EnumerateArray()).Id());
    }

    [IntegrationFact]
    public async Task AdjustmentsApplyExactlyOnce()
    {
        var farm = await factory.CreateFarmAsync("ledger");
        var item = await farm.Client.PostExpectingAsync("/api/v1/inventory/consumables", new
        {
            name = "Clamshell 50g",
            sku = $"clm-{Guid.NewGuid():N}"[..16],
            category = "packaging",
        }, HttpStatusCode.Created);

        var receipt = await farm.Client.PostExpectingAsync("/api/v1/inventory/adjust", new
        {
            consumableItemId = item.Id(),
            quantityDelta = 25m,
            transactionType = "purchase_receipt",
        }, HttpStatusCode.OK);
        Assert.Equal(25m, receipt.GetProperty("quantityOnHand").GetDecimal());

        var spoilage = await farm.Client.PostExpectingAsync("/api/v1/inventory/adjust", new
        {
            consumableItemId = item.Id(),
            quantityDelta = -10m,
            transactionType = "spoilage_waste",
            reason = "Crushed",
        }, HttpStatusCode.OK);
        Assert.Equal(15m, spoilage.GetProperty("quantityOnHand").GetDecimal());

        using var negativeReceipt = await farm.Client.PostAsJsonAsync("/api/v1/inventory/adjust", new
        {
            consumableItemId = item.Id(),
            quantityDelta = -1m,
            transactionType = "purchase_receipt",
        });
        await negativeReceipt.AssertStatusAsync(HttpStatusCode.BadRequest);
    }

    [IntegrationFact]
    public async Task ConsumingMoreThanOnHandIsRefused()
    {
        var farm = await factory.CreateFarmAsync("overdraw");
        var item = await farm.Client.PostExpectingAsync("/api/v1/inventory/consumables", new
        {
            name = "Clamshell 100g",
            sku = $"clam-{Guid.NewGuid():N}"[..16],
            category = "packaging",
        }, HttpStatusCode.Created);

        using var overdraw = await farm.Client.PostAsJsonAsync("/api/v1/inventory/adjust", new
        {
            consumableItemId = item.Id(),
            quantityDelta = -50m,
            transactionType = "spoilage_waste",
            reason = "Test",
        });

        await overdraw.AssertClientErrorAsync();
    }

    [IntegrationFact]
    public async Task OwnerCanManageFacilitiesZonesAndSettings()
    {
        var farm = await factory.CreateFarmAsync("settings");

        var facility = await farm.Client.PostExpectingAsync("/api/v1/facilities", new
        {
            name = "Second site",
            code = $"S{Guid.NewGuid():N}"[..8].ToUpperInvariant(),
            country = "IN",
            timezone = "Asia/Kolkata",
        }, HttpStatusCode.Created);

        using var rename = await farm.Client.PatchAsJsonAsync($"/api/v1/facilities/{facility.Id()}", new { city = "Mysuru" });
        await rename.AssertStatusAsync(HttpStatusCode.OK);

        var zone = await farm.Client.PostExpectingAsync("/api/v1/facilities/zones", new
        {
            facilityId = facility.Id(),
            name = "Germination room",
        }, HttpStatusCode.Created);

        using var deleteZone = await farm.Client.DeleteAsync($"/api/v1/facilities/zones/{zone.Id()}");
        await deleteZone.AssertSuccessAsync();

        using var updateOrganization = await farm.Client.PatchAsJsonAsync("/api/v1/organization", new { name = "Renamed Farm" });
        await updateOrganization.AssertStatusAsync(HttpStatusCode.OK);
        Assert.Contains("Renamed Farm", await updateOrganization.Content.ReadAsStringAsync());
    }

    [IntegrationFact]
    public async Task CustomerCanBeUpdatedAndDeactivated()
    {
        var farm = await factory.CreateFarmAsync("custedit");
        var customerId = await farm.CreateCustomerAsync("Leafy Bistro");

        using var update = await farm.Client.PatchAsJsonAsync($"/api/v1/customers/{customerId}", new
        {
            phone = "+919876543210",
            billingEmail = "accounts@leafy.example",
        });
        await update.AssertStatusAsync(HttpStatusCode.OK);

        using var delete = await farm.Client.DeleteAsync($"/api/v1/customers/{customerId}");
        await delete.AssertSuccessAsync();
    }
}
