namespace MicroFarmManager.Domain.Scheduling;

/// <summary>
/// One crop system, three fulfillment forms.
/// </summary>
public enum FulfillmentForm
{
    /// <summary>Harvested and sold by weight or package.</summary>
    FreshCut = 0,

    /// <summary>The customer receives the physical growing tray.</summary>
    LiveTray = 1,

    /// <summary>Harvested earlier and held as short-shelf-life finished stock.</summary>
    HarvestedStock = 2,
}
