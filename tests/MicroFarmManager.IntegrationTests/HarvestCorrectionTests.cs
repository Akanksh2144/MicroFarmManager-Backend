using System.Net;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

/// <summary>
/// A mistyped harvest weight is corrected in place; the old weight stays in an
/// append-only correction record and the batch totals follow.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class HarvestCorrectionTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task CorrectingAWeightUpdatesTheLogTheBatchAndKeepsTheOriginal()
    {
        var (farm, batchId, logId) = await HarvestedBatchAsync("correctweight", grossYieldGrams: 5000m, cullWasteGrams: 0m);

        var corrected = await farm.Client.PostExpectingAsync(
            $"/api/v1/harvest/logs/{logId}/correct",
            new { grossYieldGrams = 1800m, cullWasteGrams = 100m, reason = "Typed 5 kg instead of 1.8 kg" },
            HttpStatusCode.OK);

        Assert.Equal(1800m, corrected.GetProperty("grossYieldGrams").GetDecimal());
        Assert.Equal(1700m, corrected.GetProperty("netYieldGrams").GetDecimal());
        Assert.Equal(5000m, corrected.GetProperty("originalGrossYieldGrams").GetDecimal());
        Assert.Equal("Typed 5 kg instead of 1.8 kg", corrected.Text("correctionReason"));

        var batch = await farm.Client.GetExpectingOkAsync($"/api/v1/batches/{batchId}");
        Assert.Equal(1700m, batch.GetProperty("actualYieldTotalGrams").GetDecimal());
        Assert.Equal(100m, batch.GetProperty("wasteGrams").GetDecimal());

        var listed = (await farm.Client.GetExpectingOkAsync($"/api/v1/harvest/logs?batchId={batchId}")).EnumerateArray().Single();
        Assert.Equal(1800m, listed.GetProperty("grossYieldGrams").GetDecimal());
        Assert.Equal(5000m, listed.GetProperty("originalGrossYieldGrams").GetDecimal());

        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.harvest_log_corrections where harvest_log_id = @id and previous_gross_yield_grams = 5000", logId));
    }

    [IntegrationFact]
    public async Task ASecondCorrectionStillReportsTheFirstLoggedWeight()
    {
        var (farm, _, logId) = await HarvestedBatchAsync("correcttwice", grossYieldGrams: 5000m, cullWasteGrams: 0m);
        await farm.Client.PostExpectingAsync(
            $"/api/v1/harvest/logs/{logId}/correct", new { grossYieldGrams = 1500m, cullWasteGrams = 0m, reason = "Typo" }, HttpStatusCode.OK);

        var again = await farm.Client.PostExpectingAsync(
            $"/api/v1/harvest/logs/{logId}/correct", new { grossYieldGrams = 1600m, cullWasteGrams = 0m, reason = "Reweighed" }, HttpStatusCode.OK);

        Assert.Equal(5000m, again.GetProperty("originalGrossYieldGrams").GetDecimal());
        Assert.Equal("Reweighed", again.Text("correctionReason"));
    }

    [IntegrationTheory]
    [InlineData(0, 0, "Typo")]
    [InlineData(1000, 1200, "Typo")]
    [InlineData(1000, 0, " ")]
    public async Task InvalidCorrectionsAreRejected(int gross, int cull, string reason)
    {
        var (farm, _, logId) = await HarvestedBatchAsync("correctinvalid", grossYieldGrams: 5000m, cullWasteGrams: 0m);

        await farm.Client.PostExpectingAsync(
            $"/api/v1/harvest/logs/{logId}/correct", new { grossYieldGrams = gross, cullWasteGrams = cull, reason }, HttpStatusCode.BadRequest);
    }

    [IntegrationFact]
    public async Task UnchangedWeightsAreAConflict()
    {
        var (farm, _, logId) = await HarvestedBatchAsync("correctsame", grossYieldGrams: 900m, cullWasteGrams: 0m);

        await farm.Client.PostExpectingAsync(
            $"/api/v1/harvest/logs/{logId}/correct", new { grossYieldGrams = 900m, cullWasteGrams = 0m, reason = "No change" }, HttpStatusCode.Conflict);
    }

    [IntegrationFact]
    public async Task AnotherFarmCannotCorrectTheLog()
    {
        var (_, _, logId) = await HarvestedBatchAsync("correctowner", grossYieldGrams: 5000m, cullWasteGrams: 0m);
        var other = await factory.CreateFarmAsync("correctother");

        await other.Client.PostExpectingAsync(
            $"/api/v1/harvest/logs/{logId}/correct", new { grossYieldGrams = 1000m, cullWasteGrams = 0m, reason = "Not mine" }, HttpStatusCode.NotFound);
    }

    [IntegrationFact]
    public async Task HarvestLogsStayImmutableOutsideACorrection()
    {
        var (_, _, logId) = await HarvestedBatchAsync("correctimmutable", grossYieldGrams: 900m, cullWasteGrams: 0m);

        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => IntegrationDatabase.ScalarAsync<long>(
            "with u as (update public.harvest_logs set gross_yield_grams = 1 where id = @id returning 1) select count(*) from u", logId));
    }

    private async Task<(TestFarm Farm, Guid BatchId, Guid LogId)> HarvestedBatchAsync(string name, decimal grossYieldGrams, decimal cullWasteGrams)
    {
        var farm = await factory.CreateFarmAsync(name);
        var recipeId = await farm.CreateRecipeAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));
        var batchId = await farm.CreateGrowingBatchAsync(recipeId, trayCount: 4);
        var log = await farm.Client.PostExpectingAsync(
            "/api/v1/harvest/log",
            new { batchId, traysHarvested = 4, grossYieldGrams, cullWasteGrams },
            HttpStatusCode.Created);
        return (farm, batchId, log.Id());
    }
}
