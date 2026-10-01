using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class EditAndDeleteTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task CropCanBeEditedAndAnUnusedCropIsRemoved()
    {
        var farm = await factory.CreateFarmAsync("cropedit");
        var cropId = await farm.CreateCropAsync("Pea");

        var renamed = await farm.Client.SendExpectingAsync(
            HttpMethod.Patch, $"/api/v1/crops/{cropId}", new { name = "Pea Shoots", category = "leafy_greens" }, HttpStatusCode.OK);
        Assert.Equal("Pea Shoots", renamed.Text("name"));
        Assert.Equal("leafy_greens", renamed.Text("category"));

        using var badCategory = await farm.Client.PatchAsJsonAsync($"/api/v1/crops/{cropId}", new { category = "vegetable" });
        await badCategory.AssertStatusAsync(HttpStatusCode.BadRequest);

        var delete = await farm.Client.SendExpectingAsync(HttpMethod.Delete, $"/api/v1/crops/{cropId}", null, HttpStatusCode.OK);
        Assert.Equal("deleted", delete.Text("outcome"));

        var all = await farm.Client.GetExpectingOkAsync("/api/v1/crops?includeInactive=true");
        Assert.DoesNotContain(all.EnumerateArray(), crop => crop.Id() == cropId);
    }

    [IntegrationFact]
    public async Task CropThatWasGrownIsArchivedWithItsVarietiesAndRecipes()
    {
        var farm = await factory.CreateFarmAsync("croparch");
        var cropId = await farm.CreateCropAsync();
        var varietyId = await farm.CreateVarietyAsync(cropId);
        var recipeId = await farm.CreateRecipeAsync(varietyId);
        var batchId = await farm.CreateBatchAsync(recipeId, trayCount: 2);

        var delete = await farm.Client.SendExpectingAsync(HttpMethod.Delete, $"/api/v1/crops/{cropId}", null, HttpStatusCode.OK);
        Assert.Equal("deactivated", delete.Text("outcome"));

        var all = await farm.Client.GetExpectingOkAsync("/api/v1/crops?includeInactive=true");
        var archived = all.EnumerateArray().Single(crop => crop.Id() == cropId);
        Assert.False(archived.GetProperty("isActive").GetBoolean());

        var varieties = await farm.Client.GetExpectingOkAsync($"/api/v1/varieties?cropId={cropId}");
        Assert.Empty(varieties.EnumerateArray());

        var recipe = await farm.Client.GetExpectingOkAsync($"/api/v1/recipes/{recipeId}");
        Assert.False(recipe.GetProperty("isActive").GetBoolean());

        await farm.Client.GetExpectingOkAsync($"/api/v1/batches/{batchId}");
    }

    [IntegrationFact]
    public async Task RecipeEditsAreValidatedAndAUsedRecipeIsArchived()
    {
        var farm = await factory.CreateFarmAsync("recipeedit");
        var varietyId = await farm.CreateVarietyAsync(await farm.CreateCropAsync());
        var recipeId = await farm.CreateRecipeAsync(varietyId);

        var updated = await farm.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/recipes/{recipeId}", new
        {
            seedDensityGrams = 250m,
            germinationDays = 4m,
            lightDays = 6m,
            medium = "hemp_mat",
        }, HttpStatusCode.OK);
        Assert.Equal(250m, updated.GetProperty("seedDensityGrams").GetDecimal());
        Assert.Equal(10m, updated.GetProperty("totalCycleDays").GetDecimal());
        Assert.Equal("hemp_mat", updated.Text("medium"));

        using var zeroDensity = await farm.Client.PatchAsJsonAsync($"/api/v1/recipes/{recipeId}", new { seedDensityGrams = 0m });
        await zeroDensity.AssertStatusAsync(HttpStatusCode.BadRequest);

        using var changeType = await farm.Client.PatchAsJsonAsync($"/api/v1/recipes/{recipeId}", new { recipeType = "pre_harvest_blend" });
        await changeType.AssertStatusAsync(HttpStatusCode.BadRequest);

        await farm.CreateBatchAsync(recipeId, trayCount: 1);
        var deleteUsed = await farm.Client.SendExpectingAsync(HttpMethod.Delete, $"/api/v1/recipes/{recipeId}", null, HttpStatusCode.OK);
        Assert.Equal("deactivated", deleteUsed.Text("outcome"));
        var archived = await farm.Client.GetExpectingOkAsync($"/api/v1/recipes/{recipeId}");
        Assert.False(archived.GetProperty("isActive").GetBoolean());

        var unusedId = await farm.CreateRecipeAsync(varietyId);
        var deleteUnused = await farm.Client.SendExpectingAsync(HttpMethod.Delete, $"/api/v1/recipes/{unusedId}", null, HttpStatusCode.OK);
        Assert.Equal("deleted", deleteUnused.Text("outcome"));
        using var gone = await farm.Client.GetAsync($"/api/v1/recipes/{unusedId}");
        await gone.AssertStatusAsync(HttpStatusCode.NotFound);
    }

    [IntegrationFact]
    public async Task ConsumableCanBeEditedAndIsArchivedOnceStockMoved()
    {
        var farm = await factory.CreateFarmAsync("consedit");
        var unused = await CreateConsumableAsync(farm);

        var updated = await farm.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/inventory/consumables/{unused}", new
        {
            name = "Clamshell 200g",
            sku = "CLAM-200",
            reorderPoint = 40m,
        }, HttpStatusCode.OK);
        Assert.Equal("clam-200", updated.Text("sku"));
        Assert.Equal("Clamshell 200g", updated.Text("name"));

        using var badCategory = await farm.Client.PatchAsJsonAsync($"/api/v1/inventory/consumables/{unused}", new { category = "seed_lot" });
        await badCategory.AssertStatusAsync(HttpStatusCode.BadRequest);

        using var deleteUnused = await farm.Client.DeleteAsync($"/api/v1/inventory/consumables/{unused}");
        await deleteUnused.AssertStatusAsync(HttpStatusCode.NoContent);
        using var gone = await farm.Client.GetAsync($"/api/v1/inventory/consumables/{unused}");
        await gone.AssertStatusAsync(HttpStatusCode.NotFound);

        var stocked = await CreateConsumableAsync(farm);
        using var receipt = await farm.Client.PostAsJsonAsync("/api/v1/inventory/adjust", new
        {
            consumableItemId = stocked,
            quantityDelta = 100m,
            transactionType = "purchase_receipt",
            reason = "Supplier delivery",
        });
        await receipt.AssertStatusAsync(HttpStatusCode.OK);

        using var changeUnit = await farm.Client.PatchAsJsonAsync($"/api/v1/inventory/consumables/{stocked}", new { baseUnit = "gram" });
        await changeUnit.AssertStatusAsync(HttpStatusCode.Conflict);

        using var deleteStocked = await farm.Client.DeleteAsync($"/api/v1/inventory/consumables/{stocked}");
        await deleteStocked.AssertStatusAsync(HttpStatusCode.NoContent);
        var archived = await farm.Client.GetExpectingOkAsync($"/api/v1/inventory/consumables/{stocked}");
        Assert.False(archived.GetProperty("item").GetProperty("isActive").GetBoolean());
    }

    [IntegrationFact]
    public async Task ReschedulingAPlannedBatchMovesItsTasks()
    {
        var farm = await factory.CreateFarmAsync("resched");
        var recipeId = await farm.CreateRecipeAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));
        var batchId = await farm.CreateBatchAsync(recipeId, trayCount: 2);
        var batch = await farm.Client.GetExpectingOkAsync($"/api/v1/batches/{batchId}");
        var sowAt = batch.GetProperty("plannedSowAt").GetDateTimeOffset();
        var harvestAt = batch.GetProperty("plannedHarvestAt").GetDateTimeOffset();

        var task = await farm.Client.PostExpectingAsync("/api/v1/tasks", new
        {
            facilityId = farm.RequireFacility(),
            batchId,
            title = "Sow trays",
            category = "seeding",
            dueDate = DateOnly.FromDateTime(sowAt.UtcDateTime),
        }, HttpStatusCode.Created);
        Assert.Equal(2, task.GetProperty("trays").GetInt32());
        Assert.Equal(batch.GetProperty("batchNumber").GetString(), task.GetProperty("batchNumber").GetString());

        var moved = await farm.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/batches/{batchId}", new
        {
            trayCountPlanned = 4,
            plannedSowAt = sowAt.AddDays(2),
            plannedHarvestAt = harvestAt.AddDays(2),
            notes = "Pushed back two days",
        }, HttpStatusCode.OK);

        Assert.Equal(1800m, moved.GetProperty("expectedYieldTotalGrams").GetDecimal());
        Assert.Equal(sowAt.AddDays(5), moved.GetProperty("plannedLightAt").GetDateTimeOffset());
        Assert.Equal(sowAt.AddDays(2).AddHours(-8), moved.GetProperty("plannedSoakAt").GetDateTimeOffset());

        var dueDate = await IntegrationDatabase.ScalarAsync<DateOnly>("select due_date from public.tasks where id = @id", task.Id());
        Assert.Equal(DateOnly.FromDateTime(sowAt.UtcDateTime).AddDays(2), dueDate);

        using var backwards = await farm.Client.PatchAsJsonAsync($"/api/v1/batches/{batchId}", new
        {
            plannedSowAt = harvestAt.AddDays(5),
            plannedHarvestAt = harvestAt,
        });
        await backwards.AssertStatusAsync(HttpStatusCode.BadRequest);

        using var stageJump = await farm.Client.PatchAsJsonAsync($"/api/v1/batches/{batchId}", new { status = "growing" });
        await stageJump.AssertStatusAsync(HttpStatusCode.BadRequest);
    }

    [IntegrationFact]
    public async Task OnlyAPlannedBatchCanBeDeleted()
    {
        var farm = await factory.CreateFarmAsync("batchdel");
        var recipeId = await farm.CreateRecipeAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));

        var plannedId = await farm.CreateBatchAsync(recipeId, trayCount: 1);
        await farm.Client.PostExpectingAsync("/api/v1/tasks", new
        {
            facilityId = farm.RequireFacility(),
            batchId = plannedId,
            title = "Soak seed",
        }, HttpStatusCode.Created);

        using var deletePlanned = await farm.Client.DeleteAsync($"/api/v1/batches/{plannedId}");
        await deletePlanned.AssertStatusAsync(HttpStatusCode.NoContent);
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>("select count(*) from public.tasks where batch_id = @id", plannedId));

        var startedId = await farm.CreateBatchAsync(recipeId, trayCount: 1);
        await farm.Client.PostExpectingAsync(
            $"/api/v1/batches/{startedId}/advance", new { status = "germinating" }, HttpStatusCode.OK);

        using var resize = await farm.Client.PatchAsJsonAsync($"/api/v1/batches/{startedId}", new { trayCountPlanned = 3 });
        await resize.AssertStatusAsync(HttpStatusCode.Conflict);

        var noted = await farm.Client.SendExpectingAsync(
            HttpMethod.Patch, $"/api/v1/batches/{startedId}", new { notes = "Uneven germination" }, HttpStatusCode.OK);
        Assert.Equal("Uneven germination", noted.Text("notes"));

        using var deleteStarted = await farm.Client.DeleteAsync($"/api/v1/batches/{startedId}");
        await deleteStarted.AssertStatusAsync(HttpStatusCode.Conflict);
    }

    [IntegrationFact]
    public async Task GrowRoomEditUpdatesTargetsAndRacks()
    {
        var farm = await factory.CreateFarmAsync("roomedit");
        var zone = await farm.Client.PostExpectingAsync("/api/v1/facilities/zones", new
        {
            facilityId = farm.RequireFacility(),
            name = "Grow room A",
            racksCount = 2,
            totalTraySlots = 32,
        }, HttpStatusCode.Created);
        var zoneId = zone.Id();

        await farm.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/facilities/zones/{zoneId}", new
        {
            name = "Grow room North",
            targetTempCelsius = 21m,
            racksCount = 3,
            totalTraySlots = 50,
        }, HttpStatusCode.OK);

        var room = await GetZoneAsync(farm, zoneId);
        Assert.Equal("Grow room North", room.Text("name"));
        Assert.Equal(21m, room.GetProperty("targetTempCelsius").GetDecimal());
        Assert.Equal(3, room.GetProperty("racksCount").GetInt64());
        Assert.Equal(50, room.GetProperty("totalTrayCapacity").GetInt64());

        await farm.Client.SendExpectingAsync(
            HttpMethod.Patch, $"/api/v1/facilities/zones/{zoneId}", new { targetTempCelsius = (decimal?)null, racksCount = 1 }, HttpStatusCode.OK);

        room = await GetZoneAsync(farm, zoneId);
        Assert.Equal("Grow room North", room.Text("name"));
        Assert.Equal(JsonValueKind.Null, room.GetProperty("targetTempCelsius").ValueKind);
        Assert.Equal(1, room.GetProperty("racksCount").GetInt64());
        Assert.Equal(50, room.GetProperty("totalTrayCapacity").GetInt64());

        await farm.Client.SendExpectingAsync(
            HttpMethod.Patch, $"/api/v1/facilities/zones/{zoneId}", new { racksCount = 2 }, HttpStatusCode.OK);
        Assert.Equal(2, (await GetZoneAsync(farm, zoneId)).GetProperty("racksCount").GetInt64());
        Assert.Equal(3L, await IntegrationDatabase.ScalarAsync<long>("select count(*) from public.racks where zone_id = @id", zoneId));

        using var badType = await farm.Client.PatchAsJsonAsync($"/api/v1/facilities/zones/{zoneId}", new { zoneType = "attic" });
        await badType.AssertStatusAsync(HttpStatusCode.BadRequest);

        using var move = await farm.Client.PatchAsJsonAsync($"/api/v1/facilities/zones/{zoneId}", new { facilityId = Guid.NewGuid() });
        await move.AssertStatusAsync(HttpStatusCode.BadRequest);
    }

    [IntegrationFact]
    public async Task AnotherFarmCannotEditOrDeleteRecords()
    {
        var owner = await factory.CreateFarmAsync("editown");
        var intruder = await factory.CreateFarmAsync("editintr");
        var cropId = await owner.CreateCropAsync();
        var recipeId = await owner.CreateRecipeAsync(await owner.CreateVarietyAsync(cropId));
        var batchId = await owner.CreateBatchAsync(recipeId, trayCount: 1);
        var zone = await owner.Client.PostExpectingAsync(
            "/api/v1/facilities/zones", new { facilityId = owner.RequireFacility(), name = "Private room" }, HttpStatusCode.Created);

        using var editCrop = await intruder.Client.PatchAsJsonAsync($"/api/v1/crops/{cropId}", new { name = "Mine now" });
        await editCrop.AssertStatusAsync(HttpStatusCode.NotFound);

        using var deleteRecipe = await intruder.Client.DeleteAsync($"/api/v1/recipes/{recipeId}");
        await deleteRecipe.AssertStatusAsync(HttpStatusCode.NotFound);

        using var deleteBatch = await intruder.Client.DeleteAsync($"/api/v1/batches/{batchId}");
        await deleteBatch.AssertStatusAsync(HttpStatusCode.NotFound);

        using var editZone = await intruder.Client.PatchAsJsonAsync($"/api/v1/facilities/zones/{zone.Id()}", new { racksCount = 9 });
        await editZone.AssertStatusAsync(HttpStatusCode.NotFound);
    }

    private static async Task<Guid> CreateConsumableAsync(TestFarm farm)
    {
        var item = await farm.Client.PostExpectingAsync("/api/v1/inventory/consumables", new
        {
            name = $"Clamshell {Guid.NewGuid():N}"[..20],
            sku = $"clam-{Guid.NewGuid():N}"[..16],
            category = "packaging",
        }, HttpStatusCode.Created);
        return item.Id();
    }

    private static async Task<JsonElement> GetZoneAsync(TestFarm farm, Guid zoneId)
    {
        var zones = await farm.Client.GetExpectingOkAsync("/api/v1/facilities/zones");
        return zones.EnumerateArray().Single(zone => zone.Id() == zoneId);
    }
}
