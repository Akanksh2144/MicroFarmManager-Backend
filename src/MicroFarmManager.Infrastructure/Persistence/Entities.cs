namespace MicroFarmManager.Infrastructure.Persistence;

/// <summary>
/// Persistence records mapped onto the existing Supabase schema. The SQL
/// migration repo owns the schema; these classes only describe how EF Core
/// reads and writes it. The tenant column everywhere is organization_id.
/// </summary>
public sealed class OrganizationRecord
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Slug { get; set; } = string.Empty;

    public string? LogoUrl { get; set; }

    public string Currency { get; set; } = "USD";

    public string MeasurementSystem { get; set; } = "metric";

    /// <summary>IANA time zone; all farm-local scheduling resolves against it.</summary>
    public string Timezone { get; set; } = "UTC";

    public string Status { get; set; } = "active";

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid? UpdatedByUserId { get; set; }
}

public sealed class FacilityRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Code { get; set; } = string.Empty;

    public string? AddressLine1 { get; set; }

    public string? AddressLine2 { get; set; }

    public string? City { get; set; }

    public string? StateProvince { get; set; }

    public string? PostalCode { get; set; }

    public string Country { get; set; } = string.Empty;

    public string Timezone { get; set; } = "UTC";

    public bool IsPrimary { get; set; }

    public bool IsActive { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid? UpdatedByUserId { get; set; }
}

public sealed class CropRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? BotanicalName { get; set; }

    public CropCategory CropCategory { get; set; } = CropCategory.Microgreens;

    public string? ColorHex { get; set; }

    public string? Description { get; set; }

    public bool IsActive { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid? UpdatedByUserId { get; set; }
}

public sealed class CropVarietyRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public Guid CropId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? SkuCode { get; set; }

    public string? FlavorNotes { get; set; }

    public string? VisualDescription { get; set; }

    public decimal? AverageSeedCountPerGram { get; set; }

    public bool IsActive { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid? UpdatedByUserId { get; set; }
}

public sealed class GrowingRecipeRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public Guid? CropVarietyId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    public TraySize TraySize { get; set; } = TraySize.Tray1020Shallow;

    public GrowingMedium Medium { get; set; } = GrowingMedium.Soil;

    public decimal SeedDensityGrams { get; set; }

    public decimal SoakHours { get; set; }

    public decimal GerminationDays { get; set; } = 3m;

    public decimal LightDays { get; set; } = 7m;

    /// <summary>Expected saleable yield per tray, in grams.</summary>
    public decimal ExpectedYieldGrams { get; set; }

    public decimal? TargetTempCelsius { get; set; }

    public decimal? TargetHumidityPercent { get; set; }

    public int? TargetCo2Ppm { get; set; }

    public decimal? LightHoursPerDay { get; set; }

    public string? Instructions { get; set; }

    public bool IsDefault { get; set; }

    public bool IsActive { get; set; } = true;

    public RecipeType RecipeType { get; set; } = RecipeType.SingleVariety;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid? UpdatedByUserId { get; set; }
}

public sealed class CustomerRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? AccountNumber { get; set; }

    public CustomerType CustomerType { get; set; } = CustomerType.Restaurant;

    public string? CompanyName { get; set; }

    public string? ContactName { get; set; }

    public string? Email { get; set; }

    public string? Phone { get; set; }

    public string? BillingEmail { get; set; }

    public string Currency { get; set; } = "USD";

    public PaymentTermsType PaymentTerms { get; set; } = PaymentTermsType.DueOnReceipt;

    public short? PaymentTermsDays { get; set; }

    public decimal CreditLimit { get; set; }

    public decimal StandardDiscountPercent { get; set; }

    public string? TaxIdentifier { get; set; }

    public bool IsTaxExempt { get; set; }

    public string DeliveryAddressLine1 { get; set; } = string.Empty;

    public string? DeliveryAddressLine2 { get; set; }

    public string DeliveryCity { get; set; } = string.Empty;

    public string? DeliveryStateProvince { get; set; }

    public string DeliveryPostalCode { get; set; } = string.Empty;

    public string DeliveryCountry { get; set; } = string.Empty;

    public string? DeliveryRouteCode { get; set; }

    public string? DeliveryInstructions { get; set; }

    public bool BillingAddressSameAsDelivery { get; set; } = true;

    public string? Notes { get; set; }

    public bool IsActive { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid? UpdatedByUserId { get; set; }
}

public sealed class SalesOrderRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public Guid FacilityId { get; set; }

    public Guid CustomerId { get; set; }

    public string OrderNumber { get; set; } = string.Empty;

    public SalesOrderStatus Status { get; set; } = SalesOrderStatus.Draft;

    public OrderFulfillmentStatus FulfillmentStatus { get; set; } = OrderFulfillmentStatus.Unfulfilled;

    public OrderPaymentStatus PaymentStatus { get; set; } = OrderPaymentStatus.Pending;

    public DateOnly OrderDate { get; set; }

    public DateOnly TargetDeliveryDate { get; set; }

    public DateOnly? ActualDeliveryDate { get; set; }

    public string? DeliveryRouteCode { get; set; }

    public string Currency { get; set; } = "USD";

    public decimal SubtotalAmount { get; set; }

    public decimal DiscountAmount { get; set; }

    public decimal TaxAmount { get; set; }

    public decimal TotalAmount { get; set; }

    public string DeliveryRecipientName { get; set; } = string.Empty;

    public string? DeliveryPhone { get; set; }

    public string? DeliveryEmail { get; set; }

    public string DeliveryAddressLine1 { get; set; } = string.Empty;

    public string? DeliveryAddressLine2 { get; set; }

    public string DeliveryCity { get; set; } = string.Empty;

    public string? DeliveryStateProvince { get; set; }

    public string DeliveryPostalCode { get; set; } = string.Empty;

    public string DeliveryCountry { get; set; } = string.Empty;

    public string? DeliveryInstructions { get; set; }

    public string? CustomerNotes { get; set; }

    public string? InternalNotes { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid? UpdatedByUserId { get; set; }
}

public sealed class SalesOrderLineRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public Guid SalesOrderId { get; set; }

    public Guid ProductId { get; set; }

    public short LineNumber { get; set; }

    public string ProductName { get; set; } = string.Empty;

    public string ProductSku { get; set; } = string.Empty;

    public int QuantityOrdered { get; set; }

    public int QuantityAllocated { get; set; }

    public int QuantityFulfilled { get; set; }

    public decimal UnitPrice { get; set; }

    public decimal TaxRatePercent { get; set; }

    public decimal DiscountPercent { get; set; }

    public decimal? LineSubtotal { get; set; }

    public decimal? LineTax { get; set; }

    public decimal? LineTotal { get; set; }

    public string? Notes { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid? UpdatedByUserId { get; set; }
}

public sealed class BatchRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public Guid FacilityId { get; set; }

    public Guid? CropVarietyId { get; set; }

    public Guid? GrowingRecipeId { get; set; }

    public string BatchNumber { get; set; } = string.Empty;

    public BatchStatus Status { get; set; } = BatchStatus.Planned;

    public int TrayCountPlanned { get; set; }

    public int? TrayCountStarted { get; set; }

    /// <summary>Denormalized recipe snapshot name, kept for traceability.</summary>
    public string RecipeName { get; set; } = string.Empty;

    public TraySize TraySize { get; set; }

    public GrowingMedium Medium { get; set; }

    public decimal SeedDensityGrams { get; set; }

    public decimal SoakHours { get; set; }

    public decimal GerminationDays { get; set; } = 3m;

    public decimal LightDays { get; set; } = 7m;

    public decimal ExpectedYieldPerTrayGrams { get; set; }

    public decimal? TargetTempCelsius { get; set; }

    public decimal? TargetHumidityPercent { get; set; }

    public int? TargetCo2Ppm { get; set; }

    public decimal? LightHoursPerDay { get; set; }

    public DateTimeOffset? PlannedSoakAt { get; set; }

    public DateTimeOffset PlannedSowAt { get; set; }

    public DateTimeOffset? PlannedLightAt { get; set; }

    public DateTimeOffset PlannedHarvestAt { get; set; }

    public DateTimeOffset? ActualSoakAt { get; set; }

    public DateTimeOffset? ActualSowAt { get; set; }

    public DateTimeOffset? ActualLightAt { get; set; }

    public DateTimeOffset? ActualHarvestAt { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    public decimal ExpectedYieldTotalGrams { get; set; }

    public decimal? ActualYieldTotalGrams { get; set; }

    public decimal? WasteGrams { get; set; }

    public string? TerminationReason { get; set; }

    public string? Notes { get; set; }

    public BatchProductionType ProductionType { get; set; } = BatchProductionType.SingleVariety;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid? UpdatedByUserId { get; set; }
}
