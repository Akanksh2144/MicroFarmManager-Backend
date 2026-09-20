namespace MicroFarmManager.Infrastructure.Persistence;

/// <summary>Persistence records. Kept separate from the domain model on purpose.</summary>
public class FarmRecord
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>IANA time zone; all farm-local scheduling is resolved against it.</summary>
    public string TimeZoneId { get; set; } = "Asia/Kolkata";

    public DateTimeOffset CreatedAtUtc { get; set; }
}

public class VarietyRecord
{
    public Guid Id { get; set; }

    public Guid FarmId { get; set; }

    public string Name { get; set; } = string.Empty;

    public bool IsActive { get; set; } = true;
}

public class RecipeVersionRecord
{
    public Guid Id { get; set; }

    public Guid FarmId { get; set; }

    public Guid VarietyId { get; set; }

    public int Version { get; set; }

    public decimal SoakHours { get; set; }

    public int BlackoutDays { get; set; }

    public int LightDays { get; set; }

    public int DaysToHarvest { get; set; }

    public decimal ExpectedSaleableYieldGramsPerTray { get; set; }

    public decimal SeedGramsPerTray { get; set; }

    public bool IsCurrent { get; set; }
}

public class CustomerRecord
{
    public Guid Id { get; set; }

    public Guid FarmId { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>Chef, Retail, Market or Subscriber.</summary>
    public string Segment { get; set; } = "Chef";

    public string? Phone { get; set; }

    public bool IsActive { get; set; } = true;
}

public class OrderRecord
{
    public Guid Id { get; set; }

    public Guid FarmId { get; set; }

    public Guid CustomerId { get; set; }

    public DateOnly DeliveryDate { get; set; }

    /// <summary>Draft, Confirmed, Fulfilled or Cancelled.</summary>
    public string Status { get; set; } = "Draft";

    public DateTimeOffset CreatedAtUtc { get; set; }
}

public class OrderLineRecord
{
    public Guid Id { get; set; }

    public Guid FarmId { get; set; }

    public Guid OrderId { get; set; }

    public Guid VarietyId { get; set; }

    /// <summary>FreshCut, LiveTray or HarvestedStock.</summary>
    public string FulfillmentForm { get; set; } = "FreshCut";

    public decimal QuantityGrams { get; set; }

    public int LiveTrayCount { get; set; }
}

public class BatchRecord
{
    public Guid Id { get; set; }

    public Guid FarmId { get; set; }

    public Guid VarietyId { get; set; }

    public Guid RecipeVersionId { get; set; }

    public DateOnly SowDate { get; set; }

    public DateOnly ExpectedHarvestDate { get; set; }

    public int TrayCount { get; set; }

    /// <summary>Planned, Soaking, Blackout, Light, Harvested or Lost.</summary>
    public string Stage { get; set; } = "Planned";

    public decimal? HarvestedGrams { get; set; }

    public decimal? UnallocatedGrams { get; set; }
}
