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
}
