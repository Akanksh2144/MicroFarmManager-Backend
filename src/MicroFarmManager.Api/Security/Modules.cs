namespace MicroFarmManager.Api.Security;

/// <summary>Module codes the API enforces. They match public.modules.code.</summary>
public static class Modules
{
    /// <summary>Crops, batches, planner, harvests and growing reports.</summary>
    public const string Farm = "farm";

    /// <summary>Selling at a counter: counters, staff PINs and GST bills.</summary>
    public const string Pos = "pos";

    /// <summary>Delivering with the brand's own people: areas, times, charges and riders.</summary>
    public const string Riders = "riders";

    /// <summary>Delivering by courier. There is no such module to switch on yet.</summary>
    public const string Couriers = "couriers";
}
