using MicroFarmManager.Api.Security;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Blank farm delivery spreadsheet. Ops and web both download this same file.
/// </summary>
public static class DeliverySpreadsheetTemplate
{
    public const string FileName = "delivery-route-template.xlsx";
    public const string ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    private const string ResourceName = "MicroFarmManager.Api.Resources.delivery-route-template.xlsx";

    public static IResult Get()
    {
        var assembly = typeof(DeliverySpreadsheetTemplate).Assembly;
        using var stream = assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Missing embedded resource {ResourceName}.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return Results.File(memory.ToArray(), ContentType, FileName);
    }
}
