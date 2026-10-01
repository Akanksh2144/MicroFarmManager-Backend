using System.Net;
using System.Net.Http.Json;
using System.Text;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class LabelTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task TrayLabelsPrintLocationForShelvedTrays()
    {
        var farm = await factory.CreateFarmAsync("labels");
        var recipeId = await farm.CreateRecipeAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));
        var batchId = await farm.CreateBatchAsync(recipeId, trayCount: 2);

        var shelfId = await IntegrationDatabase.ScalarAsync<Guid>("""
            insert into public.batch_trays (organization_id, batch_id, tray_number, barcode, current_shelf_id, current_slot_number)
            select b.organization_id, b.id, 1, 'LBL-' || b.id, s.id, 1
            from public.batches b
            join public.shelves s on s.facility_id = b.facility_id and s.zone_id is not null
            where b.id = @id
            limit 1
            returning current_shelf_id
            """, batchId);
        Assert.NotEqual(Guid.Empty, shelfId);

        using var response = await farm.Client.PostAsJsonAsync("/api/v1/labels/render", new
        {
            kind = "tray",
            items = new[] { new { id = batchId, copies = 2 } },
            layout = new { fields = new[] { "batch", "location" } },
        });

        await response.AssertStatusAsync(HttpStatusCode.OK);
        Assert.Equal("application/pdf", response.Content.Headers.ContentType?.MediaType);
        var pdf = await response.Content.ReadAsByteArrayAsync();
        Assert.StartsWith("%PDF", Encoding.ASCII.GetString(pdf, 0, 4));
    }

    [IntegrationFact]
    public async Task LabelDefaultsKeepLocationAndCopiesChoice()
    {
        var farm = await factory.CreateFarmAsync("label-defaults");

        var initial = await farm.Client.GetExpectingOkAsync("/api/v1/labels/settings");
        Assert.True(initial.GetProperty("tray").GetProperty("copiesMatchCount").GetBoolean());

        await farm.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/labels/settings", new
        {
            tray = new { fields = new[] { "batch", "location" }, copiesMatchCount = false },
        }, HttpStatusCode.OK);

        var saved = await farm.Client.GetExpectingOkAsync("/api/v1/labels/settings");
        var tray = saved.GetProperty("tray");
        Assert.False(tray.GetProperty("copiesMatchCount").GetBoolean());
        Assert.Equal(["batch", "location"], tray.GetProperty("fields").EnumerateArray().Select(f => f.GetString()));
        Assert.True(saved.GetProperty("pack").GetProperty("copiesMatchCount").GetBoolean());
    }
}
