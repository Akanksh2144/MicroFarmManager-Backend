namespace MicroFarmManager.Api.Security;

/// <summary>Module codes the API enforces. They match public.modules.code.</summary>
public static class Modules
{
    /// <summary>Crops, batches, planner, harvests and growing reports.</summary>
    public const string Farm = "farm";

    /// <summary>Selling at a counter: counters, staff PINs and GST bills.</summary>
    public const string Pos = "pos";
}
