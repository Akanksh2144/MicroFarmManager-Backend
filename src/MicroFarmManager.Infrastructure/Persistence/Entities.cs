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

    /// <summary>Public URL of the wide photo shown with the farm. Null hides it.</summary>
    public string? HeroImageUrl { get; set; }

    /// <summary>UPI ID customers can pay directly.</summary>
    public string? UpiId { get; set; }

    /// <summary>Short line under the farm name on invoices.</summary>
    public string? Tagline { get; set; }

    /// <summary>Farm contact phone customers and drivers can call.</summary>
    public string? ContactPhone { get; set; }

    /// <summary>Farm contact email for invoices; separate from any member's sign-in email.</summary>
    public string? ContactEmail { get; set; }

    /// <summary>GSTIN or PAN in India, or the local tax registration elsewhere; stored upper-case.</summary>
    public string? TaxId { get; set; }

    /// <summary>FSSAI licence number for storefront store-information; null until the farm sets it.</summary>
    public string? Fssai { get; set; }

    /// <summary>GST rate for products without their own. 0 for a brand that isn't registered for GST.</summary>
    public decimal DefaultTaxRatePercent { get; set; }

    /// <summary>registered, composition or unregistered; null until the brand says. Saved with the GST settings.</summary>
    public string? GstType { get; set; }

    /// <summary>What the brand answered when it signed up, as JSON. Null for one that never answered.</summary>
    public string? OnboardingDetails { get; set; }

    /// <summary>Short farm code that starts invoice numbers, e.g. mdm; the database picks one for a new farm.</summary>
    public string? OrderCode { get; set; }

    public string Currency { get; set; } = "USD";

    public string MeasurementSystem { get; set; } = "metric";

    /// <summary>IANA time zone; all farm-local scheduling resolves against it.</summary>
    public string Timezone { get; set; } = "UTC";

    public string Status { get; set; } = "active";

    /// <summary>none, pending, or active. The farm can only ask (pending); active is set when the add-on is approved.</summary>
    public string BrandedAppStatus { get; set; } = "none";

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

    public double? PickupLatitude { get; set; }

    public double? PickupLongitude { get; set; }

    public string? PickupLabel { get; set; }

    public bool PickupIsOverride { get; set; }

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

    public CropKind CropKind { get; set; } = CropKind.Single;

    public string? ColorHex { get; set; }

    public string? Description { get; set; }

    public string? SkuCode { get; set; }

    public string? FlavorNotes { get; set; }

    public string? VisualDescription { get; set; }

    public decimal? SeedsPerGram { get; set; }

    public decimal? ReorderPointGrams { get; set; }

    public decimal? ReorderQuantityGrams { get; set; }

    public TraySize TraySize { get; set; } = TraySize.Tray1020Shallow;

    public GrowingMedium Medium { get; set; } = GrowingMedium.Soil;

    public decimal SeedDensityGrams { get; set; } = 25m;

    public decimal SoakHours { get; set; }

    public decimal GerminationDays { get; set; } = 3m;

    public decimal LightDays { get; set; } = 7m;

    /// <summary>Expected saleable yield per tray, in grams.</summary>
    public decimal ExpectedYieldGrams { get; set; } = 100m;

    public decimal? TargetTempCelsius { get; set; }

    public decimal? TargetHumidityPercent { get; set; }

    public int? TargetCo2Ppm { get; set; }

    public decimal? LightHoursPerDay { get; set; }

    public string? Instructions { get; set; }

    public Guid? ForkedFromCropId { get; set; }

    public string? TemplateKey { get; set; }

    public bool IsActive { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid? UpdatedByUserId { get; set; }
}

public sealed class CropGrowStageRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public Guid CropId { get; set; }

    public short Position { get; set; }

    public string Name { get; set; } = string.Empty;

    public decimal Amount { get; set; }

    public string Unit { get; set; } = "days";

    public string Color { get; set; } = "#475569";
}

public sealed class CropSeedMixComponentRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public Guid CropId { get; set; }

    public Guid ComponentCropId { get; set; }

    public decimal SeedDensityGramsPerTray { get; set; }

    public decimal RatioPercentage { get; set; }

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

    public string? TaxExemptCertificateNumber { get; set; }

    public string DeliveryAddressLine1 { get; set; } = string.Empty;

    public string? DeliveryAddressLine2 { get; set; }

    public string DeliveryCity { get; set; } = string.Empty;

    public string? DeliveryStateProvince { get; set; }

    public string DeliveryPostalCode { get; set; } = string.Empty;

    public string DeliveryCountry { get; set; } = string.Empty;

    public string? DeliveryRouteCode { get; set; }

    public string? DeliveryInstructions { get; set; }

    /// <summary>Weekday numbers, 0 (Sunday) to 6 (Saturday), unique (chk_customers_delivery_days).</summary>
    public short[]? PreferredDeliveryDays { get; set; }

    public bool BillingAddressSameAsDelivery { get; set; } = true;

    public string? BillingAddressLine1 { get; set; }

    public string? BillingAddressLine2 { get; set; }

    public string? BillingCity { get; set; }

    public string? BillingStateProvince { get; set; }

    public string? BillingPostalCode { get; set; }

    public string? BillingCountry { get; set; }

    public string? Notes { get; set; }

    public bool IsActive { get; set; } = true;

    /// <summary>The record this one was joined into. It is then empty except for its name, and hidden.</summary>
    public Guid? JoinedInto { get; set; }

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

    public Guid? CustomerLocationId { get; set; }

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

    /// <summary>Money given back, with what is on its way. Only the database changes it.</summary>
    public decimal RefundedAmount { get; private set; }

    /// <summary>How much less it's worth than <see cref="TotalAmount"/>. Only the database changes it.</summary>
    public decimal ReducedAmount { get; private set; }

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

    /// <summary>The business the bill is for, when a business buys.</summary>
    public string? BillingName { get; set; }

    /// <summary>That business's GST number.</summary>
    public string? BillingTaxIdentifier { get; set; }

    public string? CustomerNotes { get; set; }

    public string? InternalNotes { get; set; }

    public string? AppScope { get; set; }

    /// <summary>Where the order came from. The database fills it in when it is null on insert.</summary>
    public string? Channel { get; set; }

    public string? PaymentMethod { get; set; }

    public string? CourierName { get; set; }

    public string? TrackingNumber { get; set; }

    public string? TrackingUrl { get; set; }

    /// <summary>own or courier. Null on an order nobody chose for.</summary>
    public string? CarriedBy { get; set; }

    public Guid? AssignedDriverUserId { get; set; }

    public DateTimeOffset? DeliveryStartedAt { get; set; }

    public string? CancelReason { get; set; }

    public string? SubscriptionDeliverySource { get; set; }

    public Guid? SubscriptionDeliveryPurchaseId { get; set; }

    public int? SubscriptionDeliveryNumber { get; set; }

    public bool SubscriptionDeliveryHidden { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid? UpdatedByUserId { get; set; }
}

/// <summary>
/// What a sales order line sells. A delivery fee line has no product and needs no
/// stock; it is created with quantity_allocated = quantity_ordered.
/// </summary>
public static class SalesOrderLineKinds
{
    public const string Product = "product";
    public const string DeliveryFee = "delivery_fee";
    public const string DeliveryFeeName = "Delivery fee";
}

public sealed class SalesOrderLineRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public Guid SalesOrderId { get; set; }

    public string LineKind { get; set; } = SalesOrderLineKinds.Product;

    /// <summary>Null on a delivery fee, and on a note line that is not a catalog product.</summary>
    public Guid? ProductId { get; set; }

    public short LineNumber { get; set; }

    public string ProductName { get; set; } = string.Empty;

    public string ProductSku { get; set; } = string.Empty;

    public int QuantityOrdered { get; set; }

    public int QuantityAllocated { get; set; }

    public int QuantityFulfilled { get; set; }

    /// <summary>How many were refunded after the order was sent. Only the database changes it.</summary>
    public int RefundedQuantity { get; private set; }

    public decimal UnitPrice { get; set; }

    public decimal TaxRatePercent { get; set; }

    /// <summary>GST is already inside <see cref="UnitPrice"/>, so the line's total is the price itself.</summary>
    public bool PriceIncludesTax { get; set; }

    public decimal DiscountPercent { get; set; }

    /// <summary>A free gift a coupon put on the order, so all of it is taken off.</summary>
    public bool IsGift { get; private set; }

    /// <summary>
    /// g or ml when it was weighed at the counter. Every count of the line is then in that, and <see cref="UnitPrice"/> is for one of it.
    /// </summary>
    public string? Unit { get; private set; }

    public decimal? LineSubtotal { get; set; }

    public decimal? LineTax { get; set; }

    public decimal? LineTotal { get; set; }

    public string? Notes { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid? UpdatedByUserId { get; set; }
}

/// <summary>One copied grow stage on a batch. The task list reads it with the batch, so it stays one query.</summary>
public sealed class BatchGrowStageRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public Guid BatchId { get; set; }

    public short Position { get; set; }

    public string Name { get; set; } = string.Empty;

    public decimal Amount { get; set; }

    public string Unit { get; set; } = "days";
}

public sealed class BatchRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public Guid FacilityId { get; set; }

    public Guid CropId { get; set; }

    public string BatchNumber { get; set; } = string.Empty;

    public BatchStatus Status { get; set; } = BatchStatus.Planned;

    /// <summary>Open grow stage. Matches the stage count once the batch is at To cut.</summary>
    public int GrowStageIndex { get; set; }

    public int TrayCountPlanned { get; set; }

    public int? TrayCountStarted { get; set; }

    /// <summary>Denormalized crop snapshot name, kept for traceability.</summary>
    public string CropName { get; set; } = string.Empty;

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

public sealed class TaskRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public Guid FacilityId { get; set; }

    public Guid? BatchId { get; set; }

    public Guid? TaskRecurrenceId { get; set; }

    public string TaskNumber { get; set; } = string.Empty;

    public TaskCategory Category { get; set; } = TaskCategory.Other;

    public string Title { get; set; } = string.Empty;

    public string? Description { get; set; }

    public TaskPriority Priority { get; set; } = TaskPriority.Medium;

    public OperationalTaskStatus Status { get; set; } = OperationalTaskStatus.Pending;

    public DateOnly DueDate { get; set; }

    public DateTimeOffset? ScheduledStartAt { get; set; }

    public DateTimeOffset? ScheduledEndAt { get; set; }

    public DateTimeOffset? StartedAt { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    public Guid? CompletedByUserId { get; set; }

    public Guid? AssignedToUserId { get; set; }

    public DateTimeOffset? AssignedAt { get; set; }

    public string? CancellationReason { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid? UpdatedByUserId { get; set; }
}

public sealed class TaskRecurrenceRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public Guid FacilityId { get; set; }

    public string Title { get; set; } = string.Empty;

    public string? Description { get; set; }

    public TaskCategory Category { get; set; } = TaskCategory.Other;

    public TaskPriority Priority { get; set; } = TaskPriority.Medium;

    public TaskRecurrenceFrequency Frequency { get; set; }

    public int? IntervalDays { get; set; }

    public DateOnly StartDate { get; set; }

    public DateOnly? EndDate { get; set; }

    public bool IsActive { get; set; } = true;

    public DateOnly? MaterializedThrough { get; set; }

    public Guid? CreatedByUserId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class SalesOrderAllocationRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public Guid FacilityId { get; set; }

    public Guid SalesOrderId { get; set; }

    public Guid SalesOrderLineId { get; set; }

    public Guid PackagedStockId { get; set; }

    public int QuantityAllocated { get; set; }

    public int QuantityFulfilled { get; set; }

    public DateTimeOffset AllocatedAt { get; set; }

    public DateTimeOffset? FulfilledAt { get; set; }
}

public sealed class ConsumableItemRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Sku { get; set; } = string.Empty;

    public ConsumableCategory Category { get; set; } = ConsumableCategory.General;

    public UomDimension UomDimension { get; set; } = UomDimension.Count;

    public string BaseUnit { get; set; } = "each";

    public decimal? DefaultCostPerUnit { get; set; }

    public decimal? ReorderPoint { get; set; }

    public decimal? ReorderQuantity { get; set; }

    public string? Description { get; set; }

    public bool IsActive { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid? UpdatedByUserId { get; set; }
}

public sealed class SeedLotRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public Guid CropId { get; set; }

    public Guid SupplierId { get; set; }

    public string LotNumber { get; set; } = string.Empty;

    public DateOnly ReceivedDate { get; set; }

    public DateOnly? ExpiresAt { get; set; }

    public SeedLotStatus Status { get; set; } = SeedLotStatus.Active;

    public decimal? GerminationRatePercent { get; set; }

    public decimal? PurityPercent { get; set; }

    public decimal? SeedsPerGram { get; set; }

    public decimal InitialQuantityGrams { get; set; }

    public decimal CostPerGram { get; set; }

    public string? Notes { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid? UpdatedByUserId { get; set; }
}

public sealed class SupplierRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public string Name { get; set; } = string.Empty;

    public bool IsActive { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid? UpdatedByUserId { get; set; }
}

public sealed class InventoryTransactionRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public Guid BalanceId { get; set; }

    public Guid FacilityId { get; set; }

    public Guid LocationId { get; set; }

    public Guid? ConsumableItemId { get; set; }

    public Guid? SeedLotId { get; set; }

    public Guid? BatchId { get; set; }

    public Guid? SupplierId { get; set; }

    public Guid? DestinationLocationId { get; set; }

    public Guid? TransferGroupId { get; set; }

    public InventoryTransactionType TransactionType { get; set; } = InventoryTransactionType.CycleCountAdjustment;

    public decimal QuantityDelta { get; set; }

    public decimal UnitCost { get; set; }

    public string Currency { get; set; } = "USD";

    public string? ReferenceCode { get; set; }

    public string? Reason { get; set; }

    public string? Notes { get; set; }

    public DateTimeOffset TransactedAt { get; set; }

    public Guid? PerformedByUserId { get; set; }

    public string? IdempotencyKey { get; set; }

    public decimal? PurchaseQuantity { get; set; }

    public string? PurchaseUnit { get; set; }

    public Guid? ReversesTransactionId { get; set; }

    public Guid? ReceiptGroupId { get; set; }
}

public sealed class ProductRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Sku { get; set; } = string.Empty;

    public Guid? CropId { get; set; }

    public ProductType ProductType { get; set; } = ProductType.SingleVarietyCut;

    public decimal? TargetNetWeightGrams { get; set; }

    /// <summary>
    /// Matches the schema default (expected_shelf_life_days smallint default 10). Null on something
    /// that isn't grown and doesn't go off, such as a T-shirt.
    /// </summary>
    public short? ExpectedShelfLifeDays { get; set; } = 10;

    public decimal UnitPrice { get; set; }

    public string Currency { get; set; } = "USD";

    public bool IsActive { get; set; } = true;

    /// <summary>The brand counts this size. Only the stock functions in the database change it.</summary>
    public bool CountsStock { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid? UpdatedByUserId { get; set; }
}

public sealed class HarvestLogRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public Guid FacilityId { get; set; }

    public Guid BatchId { get; set; }

    public string HarvestLotNumber { get; set; } = string.Empty;

    public int TraysHarvested { get; set; }

    public decimal GrossYieldGrams { get; set; }

    public decimal CullWasteGrams { get; set; }

    public decimal? NetYieldGrams { get; set; }

    public HarvestQualityGrade QualityGrade { get; set; } = HarvestQualityGrade.GradeA;

    public bool IsWashed { get; set; }

    public decimal? WashWaterSanitizerPpm { get; set; }

    public decimal? PostHarvestTempCelsius { get; set; }

    public DateTimeOffset HarvestedAt { get; set; }

    public Guid? HarvestedByUserId { get; set; }

    public string? Notes { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class PackagedStockRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public Guid FacilityId { get; set; }

    public Guid ProductId { get; set; }

    public Guid? LocationId { get; set; }

    public string PackageLotNumber { get; set; } = string.Empty;

    public Guid? PrimaryHarvestLogId { get; set; }

    public PackagedStockStatus Status { get; set; } = PackagedStockStatus.Available;

    public int UnitsPackaged { get; set; }

    public int UnitsOnHand { get; set; }

    public int UnitsReserved { get; set; }

    public int? UnitsAvailable { get; set; }

    public decimal? ActualNetWeightGrams { get; set; }

    public decimal UnitCost { get; set; }

    public DateOnly PackDate { get; set; }

    /// <summary>Null when it doesn't go off, or the brand left the expiry date out.</summary>
    public DateOnly? BestByDate { get; set; }

    public string? Notes { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid? UpdatedByUserId { get; set; }
}

public sealed class InventoryLocationRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public Guid FacilityId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Code { get; set; } = string.Empty;

    public InventoryLocationType LocationType { get; set; } = InventoryLocationType.Shelf;

    public bool IsTemperatureControlled { get; set; }

    public bool IsActive { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid? UpdatedByUserId { get; set; }
}

public sealed class InventoryBalanceRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public Guid FacilityId { get; set; }

    public Guid LocationId { get; set; }

    public Guid? ConsumableItemId { get; set; }

    public Guid? SeedLotId { get; set; }

    public string BaseUnit { get; set; } = "units";

    public decimal QuantityOnHand { get; set; }

    public decimal QuantityReserved { get; set; }

    public decimal? QuantityAvailable { get; set; }

    public decimal UnitCost { get; set; }

    public string Currency { get; set; } = "USD";

    public DateTimeOffset? LastCountedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid? UpdatedByUserId { get; set; }
}

public sealed class SystemAlertRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public Guid? FacilityId { get; set; }

    public string AlertType { get; set; } = string.Empty;

    public string Severity { get; set; } = "warning";

    public string Title { get; set; } = string.Empty;

    public string Message { get; set; } = string.Empty;

    public string? EntityType { get; set; }

    public Guid? EntityId { get; set; }

    public string? Metadata { get; set; }

    public bool IsRead { get; set; }

    public bool IsDismissed { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class ProductRecipeItemRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public Guid ProductId { get; set; }

    public Guid CropId { get; set; }

    public decimal Percentage { get; set; }

    public string? Notes { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class ProductionPlanVersionRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public Guid FacilityId { get; set; }

    public Guid IdempotencyKey { get; set; }

    public DateOnly PlanningDate { get; set; }

    public DateOnly HorizonEnd { get; set; }

    public string ProposalHash { get; set; } = string.Empty;

    public int BatchesCreated { get; set; }

    public int TraysPlanned { get; set; }

    public decimal ExpectedYieldGrams { get; set; }

    public string? Summary { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class BatchLossRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public Guid FacilityId { get; set; }

    public Guid BatchId { get; set; }

    public int TraysLost { get; set; }

    public string Reason { get; set; } = string.Empty;

    public string? Notes { get; set; }

    public bool TerminatedBatch { get; set; }

    public Guid? LoggedByUserId { get; set; }

    public DateTimeOffset LoggedAt { get; set; }
}

public sealed class SurplusLotRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public Guid FacilityId { get; set; }

    public Guid BatchId { get; set; }

    public string Kind { get; set; } = string.Empty;

    public decimal Quantity { get; set; }

    public string Unit { get; set; } = string.Empty;

    public string? Location { get; set; }

    public string Status { get; set; } = "available";

    public string? Note { get; set; }

    public Guid? CreatedByUserId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class StandingOrderRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public Guid CustomerId { get; set; }

    public string Cadence { get; set; } = "weekly";

    public string[] DeliveryDays { get; set; } = [];

    public string? WindowLabel { get; set; }

    public string Status { get; set; } = "active";

    public DateOnly NextDeliveryDate { get; set; }

    public bool AutoGenerateBatches { get; set; }

    public Guid? CreatedByUserId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class StandingOrderLineRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public Guid StandingOrderId { get; set; }

    public Guid? ProductId { get; set; }

    public string Description { get; set; } = string.Empty;

    public decimal Quantity { get; set; }

    public string Unit { get; set; } = string.Empty;

    public decimal UnitPrice { get; set; }

    public short Position { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class BatchCustomerAllocationRecord
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public Guid BatchId { get; set; }

    public Guid CustomerId { get; set; }

    public int TrayCount { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}
