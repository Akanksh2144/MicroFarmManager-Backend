using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// How tasks name a batch's crop: "Sunflower", or "Sunflower · Black Oil" when the
/// variety tells growers something the crop name doesn't.
/// </summary>
public static class CropLabel
{
    /// <summary>The variety onboarding gives every crop it creates.</summary>
    public const string DefaultVariety = "Standard";

    public static string For(string crop, string? variety) =>
        string.IsNullOrWhiteSpace(variety)
        || variety.Equals(DefaultVariety, StringComparison.OrdinalIgnoreCase)
        || variety.Equals(crop, StringComparison.OrdinalIgnoreCase)
            ? crop
            : $"{crop} · {variety}";

    public static async Task<Dictionary<Guid, (string Crop, string Variety)>> NamesAsync(
        MicroFarmDbContext db,
        IEnumerable<Guid> varietyIds,
        CancellationToken cancellationToken)
    {
        var ids = varietyIds.Distinct().ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        var rows = await (
                from v in db.CropVarieties.AsNoTracking()
                join c in db.Crops.AsNoTracking() on v.CropId equals c.Id
                where ids.Contains(v.Id)
                select new { v.Id, Crop = c.Name, Variety = v.Name })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return rows.ToDictionary(r => r.Id, r => (r.Crop, r.Variety));
    }
}
