using NpgsqlTypes;

// CLR mirrors of the PostgreSQL enum types that live in the Supabase schema.
// The schema repo owns these types; [PgName] values must match the DB labels.

namespace MicroFarmManager.Infrastructure.Persistence;

public enum CropCategory
{
    [PgName("microgreens")] Microgreens,
    [PgName("edible_flowers")] EdibleFlowers,
    [PgName("leafy_greens")] LeafyGreens,
    [PgName("herbs")] Herbs,
    [PgName("mushrooms")] Mushrooms,
    [PgName("other")] Other,
}

public enum BatchStatus
{
    [PgName("planned")] Planned,
    [PgName("soaking")] Soaking,
    [PgName("germinating")] Germinating,
    [PgName("growing")] Growing,
    [PgName("harvesting")] Harvesting,
    [PgName("completed")] Completed,
    [PgName("terminated")] Terminated,
}

public enum BatchProductionType
{
    [PgName("single_variety")] SingleVariety,
    [PgName("pre_harvest_blend")] PreHarvestBlend,
}

public enum TraySize
{
    [PgName("1020_shallow")] Tray1020Shallow,
    [PgName("1020_deep")] Tray1020Deep,
    [PgName("1010")] Tray1010,
    [PgName("mesh_flat")] MeshFlat,
    [PgName("custom")] Custom,
}

public enum GrowingMedium
{
    [PgName("soil")] Soil,
    [PgName("coco_coir")] CocoCoir,
    [PgName("peat_moss")] PeatMoss,
    [PgName("biostrate_felt")] BiostrateFelt,
    [PgName("hemp_mat")] HempMat,
    [PgName("hydroponic_mesh")] HydroponicMesh,
    [PgName("substrate_block")] SubstrateBlock,
    [PgName("other")] Other,
}

public enum CustomerType
{
    [PgName("restaurant")] Restaurant,
    [PgName("grocery_retail")] GroceryRetail,
    [PgName("distributor_wholesale")] DistributorWholesale,
    [PgName("caterer_institutional")] CatererInstitutional,
    [PgName("direct_consumer")] DirectConsumer,
    [PgName("other")] Other,
}

public enum PaymentTermsType
{
    [PgName("prepaid")] Prepaid,
    [PgName("cod")] Cod,
    [PgName("due_on_receipt")] DueOnReceipt,
    [PgName("net")] Net,
    [PgName("custom")] Custom,
}

public enum SalesOrderStatus
{
    [PgName("draft")] Draft,
    [PgName("confirmed")] Confirmed,
    [PgName("in_preparation")] InPreparation,
    [PgName("packed")] Packed,
    [PgName("out_for_delivery")] OutForDelivery,
    [PgName("delivered")] Delivered,
    [PgName("cancelled")] Cancelled,
}

public enum OrderFulfillmentStatus
{
    [PgName("unfulfilled")] Unfulfilled,
    [PgName("partially_allocated")] PartiallyAllocated,
    [PgName("allocated")] Allocated,
    [PgName("partially_fulfilled")] PartiallyFulfilled,
    [PgName("fulfilled")] Fulfilled,
    [PgName("cancelled")] Cancelled,
}

public enum OrderPaymentStatus
{
    [PgName("pending")] Pending,
    [PgName("partially_paid")] PartiallyPaid,
    [PgName("paid")] Paid,
    [PgName("refunded")] Refunded,
    [PgName("voided")] Voided,
}

public enum RecipeType
{
    [PgName("single_variety")] SingleVariety,
    [PgName("pre_harvest_blend")] PreHarvestBlend,
}

public enum ProductType
{
    [PgName("single_variety_cut")] SingleVarietyCut,
    [PgName("blend_mix_cut")] BlendMixCut,
    [PgName("live_tray")] LiveTray,
    [PgName("bulk_cut")] BulkCut,
    [PgName("other")] Other,
}

public enum TaskCategory
{
    [PgName("seeding")] Seeding,
    [PgName("germination")] Germination,
    [PgName("light_cycle")] LightCycle,
    [PgName("watering")] Watering,
    [PgName("harvest")] Harvest,
    [PgName("packaging")] Packaging,
    [PgName("sanitation")] Sanitation,
    [PgName("maintenance")] Maintenance,
    [PgName("ipm")] Ipm,
    [PgName("inspection")] Inspection,
    [PgName("other")] Other,
}

public enum TaskPriority
{
    [PgName("low")] Low,
    [PgName("medium")] Medium,
    [PgName("high")] High,
    [PgName("critical")] Critical,
    [PgName("urgent")] Urgent,
}

public enum OperationalTaskStatus
{
    [PgName("pending")] Pending,
    [PgName("assigned")] Assigned,
    [PgName("in_progress")] InProgress,
    [PgName("completed")] Completed,
    [PgName("blocked")] Blocked,
    [PgName("cancelled")] Cancelled,
}

public enum TaskRecurrenceFrequency
{
    [PgName("daily")] Daily,
    [PgName("weekly")] Weekly,
    [PgName("every_n_days")] EveryNDays,
}

public enum UomDimension
{
    [PgName("count")] Count,
    [PgName("mass")] Mass,
    [PgName("volume")] Volume,
}

public enum ConsumableCategory
{
    [PgName("substrate")] Substrate,
    [PgName("packaging")] Packaging,
    [PgName("nutrient")] Nutrient,
    [PgName("sanitation")] Sanitation,
    [PgName("tray_supply")] TraySupply,
    [PgName("equipment_part")] EquipmentPart,
    [PgName("general")] General,
}

public enum SeedLotStatus
{
    [PgName("active")] Active,
    [PgName("quarantine")] Quarantine,
    [PgName("depleted")] Depleted,
    [PgName("expired")] Expired,
    [PgName("recalled")] Recalled,
}

public enum InventoryTransactionType
{
    [PgName("purchase_receipt")] PurchaseReceipt,
    [PgName("batch_consumption")] BatchConsumption,
    [PgName("internal_transfer_out")] InternalTransferOut,
    [PgName("internal_transfer_in")] InternalTransferIn,
    [PgName("cycle_count_adjustment")] CycleCountAdjustment,
    [PgName("spoilage_waste")] SpoilageWaste,
    [PgName("return_to_supplier")] ReturnToSupplier,
}

public enum HarvestQualityGrade
{
    [PgName("grade_a")] GradeA,
    [PgName("grade_b")] GradeB,
    [PgName("substandard")] Substandard,
    [PgName("cull")] Cull,
}

public enum PackagedStockStatus
{
    [PgName("available")] Available,
    [PgName("allocated")] Allocated,
    [PgName("quarantine")] Quarantine,
    [PgName("depleted")] Depleted,
    [PgName("expired")] Expired,
    [PgName("recalled")] Recalled,
}

public enum InventoryLocationType
{
    [PgName("room")] Room,
    [PgName("rack_section")] RackSection,
    [PgName("cabinet")] Cabinet,
    [PgName("shelf")] Shelf,
    [PgName("bin")] Bin,
    [PgName("pallet_spot")] PalletSpot,
    [PgName("staging_area")] StagingArea,
    [PgName("other")] Other,
}


