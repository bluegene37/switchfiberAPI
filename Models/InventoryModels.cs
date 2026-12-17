namespace SwitchReadApi.Models;

public sealed class InvCategoryDto
{
    public int Id { get; set; }
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string DefaultTrackingMode { get; set; } = "CONSUMABLE";
    public string DefaultFieldScope { get; set; } = "BOTH";
    public int SortOrder { get; set; }
    public bool IsActive { get; set; }
    public int ItemCount { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public string? ModifiedBy { get; set; }
    public DateTime? ModifiedAtUtc { get; set; }
}

public sealed class SaveInvCategoryRequest
{
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? DefaultTrackingMode { get; set; }
    public string? DefaultFieldScope { get; set; }
    public int SortOrder { get; set; }
    public bool IsActive { get; set; } = true;
}

public sealed class InvSupplierDto
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? ContactPerson { get; set; }
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public string? Address { get; set; }
    public string? Notes { get; set; }
    public bool IsActive { get; set; }
    public int LinkedItemCount { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public string? ModifiedBy { get; set; }
    public DateTime? ModifiedAtUtc { get; set; }
}

public sealed class SaveInvSupplierRequest
{
    public string Name { get; set; } = string.Empty;
    public string? ContactPerson { get; set; }
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public string? Address { get; set; }
    public string? Notes { get; set; }
    public bool IsActive { get; set; } = true;
}

public sealed class InvLocationDto
{
    public int Id { get; set; }
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string LocationType { get; set; } = string.Empty;
    public int? TeamId { get; set; }
    public string? TeamCode { get; set; }
    public string? TeamName { get; set; }
    public string? TeamColor { get; set; }
    public bool AllowNegativeOnFieldUsage { get; set; }
    public bool IsActive { get; set; }
}

public sealed class InvLocationBalanceDto
{
    public long BalanceId { get; set; }
    public int LocationId { get; set; }
    public string LocationCode { get; set; } = string.Empty;
    public string LocationName { get; set; } = string.Empty;
    public string LocationType { get; set; } = string.Empty;
    public int? TeamId { get; set; }
    public string? TeamName { get; set; }
    public string? TeamColor { get; set; }
    public decimal QtyOnHandBase { get; set; }
    public decimal QtyOnHandStockUnits { get; set; }
    public decimal QtyReservedBase { get; set; }
    public decimal TotalStockInBase { get; set; }
    public DateTime? LastMovementAtUtc { get; set; }
}

public sealed class InvItemDto
{
    public int Id { get; set; }
    public string SkuCode { get; set; } = string.Empty;
    public string? LegacyAppSheetRowId { get; set; }
    public int CategoryId { get; set; }
    public string CategoryCode { get; set; } = string.Empty;
    public string CategoryName { get; set; } = string.Empty;
    public string ItemName { get; set; } = string.Empty;
    public string? ItemDescription { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public string TrackingMode { get; set; } = "CONSUMABLE";
    public string FieldScope { get; set; } = "BOTH";
    public string StockUnit { get; set; } = "PCS";
    public string ConsumeUnit { get; set; } = "PCS";
    public decimal ConversionFactor { get; set; } = 1;
    public decimal ReorderLevelBase { get; set; }
    public decimal? MaxPerOrderThreshold { get; set; }
    public int? DefaultSupplierId { get; set; }
    public string? DefaultSupplierName { get; set; }
    public int? RouterId { get; set; }
    public string? RouterName { get; set; }
    public decimal? UnitCost { get; set; }
    public string? ImageUrl { get; set; }
    public string? Notes { get; set; }
    public bool IsActive { get; set; }
    public decimal WarehouseQtyBase { get; set; }
    public decimal TeamVansQtyBase { get; set; }
    public decimal TotalAvailableBase { get; set; }
    public decimal QtyOnHandStockUnits { get; set; }
    public decimal TotalStockInBase { get; set; }
    public bool IsLowStock { get; set; }
    public bool IsOutOfStock { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public string? ModifiedBy { get; set; }
    public DateTime? ModifiedAtUtc { get; set; }
}

public sealed class InvItemDetailDto
{
    public InvItemDto Item { get; set; } = new();
    public IReadOnlyList<InvLocationBalanceDto> BalancesByLocation { get; set; } = [];
    public IReadOnlyList<InvStockMovementDto> RecentMovements { get; set; } = [];
    public IReadOnlyList<InvOrderMaterialDto> RecentOrderUsages { get; set; } = [];
    public IReadOnlyList<InvSerializedUnitDto> SerializedUnits { get; set; } = [];
    public IReadOnlyList<InvBorrowedLogDto> BorrowedLogs { get; set; } = [];
    public IReadOnlyList<InvDefectiveLogDto> DefectiveLogs { get; set; } = [];
}

public sealed class SaveInvItemRequest
{
    public string? SkuCode { get; set; }
    public string? LegacyAppSheetRowId { get; set; }
    public int CategoryId { get; set; }
    public string ItemName { get; set; } = string.Empty;
    public string? ItemDescription { get; set; }
    public string? DisplayName { get; set; }
    public string TrackingMode { get; set; } = "CONSUMABLE";
    public string FieldScope { get; set; } = "BOTH";
    public string StockUnit { get; set; } = "PCS";
    public string ConsumeUnit { get; set; } = "PCS";
    public decimal ConversionFactor { get; set; } = 1;
    public decimal ReorderLevelBase { get; set; }
    public decimal? MaxPerOrderThreshold { get; set; }
    public int? DefaultSupplierId { get; set; }
    public int? RouterId { get; set; }
    public decimal? UnitCost { get; set; }
    public string? ImageUrl { get; set; }
    public string? Notes { get; set; }
    public bool IsActive { get; set; } = true;
}

public sealed class InvKitItemDto
{
    public int Id { get; set; }
    public int KitId { get; set; }
    public int ItemId { get; set; }
    public string SkuCode { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string StockUnit { get; set; } = "PCS";
    public string ConsumeUnit { get; set; } = "PCS";
    public decimal ConversionFactor { get; set; } = 1;
    public decimal DefaultQuantity { get; set; }
    public string Unit { get; set; } = "PCS";
    public int SortOrder { get; set; }
}

public sealed class InvKitDto
{
    public int Id { get; set; }
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string KitType { get; set; } = "FTTH_INSTALL";
    public string? Description { get; set; }
    public bool IsActive { get; set; }
    public IReadOnlyList<InvKitItemDto> Items { get; set; } = [];
}

public sealed class SaveInvKitItemLine
{
    public int ItemId { get; set; }
    public decimal DefaultQuantity { get; set; }
    public string? Unit { get; set; }
    public int SortOrder { get; set; }
}

public sealed class SaveInvKitRequest
{
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string KitType { get; set; } = "CUSTOM";
    public string? Description { get; set; }
    public bool IsActive { get; set; } = true;
    public List<SaveInvKitItemLine> Items { get; set; } = [];
}

public sealed class StockInLineRequest
{
    public int ItemId { get; set; }
    public decimal Quantity { get; set; }
    public string? Unit { get; set; }
    public List<string>? SerialNumbers { get; set; }
    public string? Remarks { get; set; }
}

public sealed class StockInRequest
{
    public int? SupplierId { get; set; }
    public string? DeliveryReference { get; set; }
    public int? DestinationLocationId { get; set; }
    public string? Remarks { get; set; }
    public List<StockInLineRequest> Lines { get; set; } = [];
}

public sealed class StockTransferLineRequest
{
    public int ItemId { get; set; }
    public decimal Quantity { get; set; }
    public string? Unit { get; set; }
    public List<string>? SerialNumbers { get; set; }
    public string? Remarks { get; set; }
}

public sealed class IssueToTeamRequest
{
    public int TeamId { get; set; }
    public int? SourceLocationId { get; set; }
    public string? ReferenceNo { get; set; }
    public string? Remarks { get; set; }
    public List<StockTransferLineRequest> Lines { get; set; } = [];
}

public sealed class ReturnToWarehouseRequest
{
    public int TeamId { get; set; }
    public int? DestinationLocationId { get; set; }
    public string? ReferenceNo { get; set; }
    public string? Remarks { get; set; }
    public List<StockTransferLineRequest> Lines { get; set; } = [];
}

public sealed class StockAdjustmentRequest
{
    public int LocationId { get; set; }
    public int ItemId { get; set; }
    public decimal QuantityDelta { get; set; }
    public string? Unit { get; set; }
    public string? MovementType { get; set; }
    public string Reason { get; set; } = string.Empty;
    public string? ReferenceId { get; set; }
}

public sealed class CycleCountLineRequest
{
    public int ItemId { get; set; }
    public decimal CountedQuantity { get; set; }
    public string? Unit { get; set; }
    public string? Remarks { get; set; }
}

public sealed class CycleCountRequest
{
    public int LocationId { get; set; }
    public string? ReferenceNo { get; set; }
    public string? Remarks { get; set; }
    public List<CycleCountLineRequest> Lines { get; set; } = [];
}

public sealed class BatchOperationResultDto
{
    public int ProcessedLines { get; set; }
    public int SerializedCount { get; set; }
    public string ReferenceNo { get; set; } = string.Empty;
    public IReadOnlyList<InvStockMovementDto> Movements { get; set; } = [];
}

public sealed class InvStockMovementDto
{
    public long Id { get; set; }
    public string MovementUid { get; set; } = string.Empty;
    public string MovementType { get; set; } = string.Empty;
    public int ItemId { get; set; }
    public string SkuCode { get; set; } = string.Empty;
    public string ItemDisplayName { get; set; } = string.Empty;
    public string ConsumeUnit { get; set; } = "PCS";
    public int? FromLocationId { get; set; }
    public string? FromLocationName { get; set; }
    public int? ToLocationId { get; set; }
    public string? ToLocationName { get; set; }
    public decimal QuantityBase { get; set; }
    public decimal QuantityInput { get; set; }
    public string InputUnit { get; set; } = "PCS";
    public string? ReferenceType { get; set; }
    public string? ReferenceId { get; set; }
    public string? OrderAccountNo { get; set; }
    public string? OrderCustomerName { get; set; }
    public int? SupplierId { get; set; }
    public string? SupplierName { get; set; }
    public string? SerialNumber { get; set; }
    public bool HasVariance { get; set; }
    public string? VarianceReason { get; set; }
    public string? Remarks { get; set; }
    public int? ActorUserId { get; set; }
    public string? ActorEmail { get; set; }
    public string Source { get; set; } = "API_V2";
    public DateTime OccurredAtUtc { get; set; }
    public decimal? BalanceAfterFromBase { get; set; }
    public decimal? BalanceAfterToBase { get; set; }
    public decimal InQtyBase { get; set; }
    public decimal OutQtyBase { get; set; }
    public decimal? RunningBalanceBase { get; set; }
    public long? TransferFormId { get; set; }
}

public sealed class InvSerializedUnitDto
{
    public long Id { get; set; }
    public int ItemId { get; set; }
    public string SkuCode { get; set; } = string.Empty;
    public string ItemDisplayName { get; set; } = string.Empty;
    public string SerialNumber { get; set; } = string.Empty;
    public string? MacAddress { get; set; }
    public string Status { get; set; } = "IN_WAREHOUSE";
    public int? CurrentLocationId { get; set; }
    public string? CurrentLocationName { get; set; }
    public int? CurrentTeamId { get; set; }
    public string? CurrentTeamName { get; set; }
    public string? AccountNo { get; set; }
    public string? LastOrderType { get; set; }
    public int? LastOrderId { get; set; }
    public int? SupplierId { get; set; }
    public string? SupplierName { get; set; }
    public string? DeliveryReference { get; set; }
    public DateTime ReceivedAtUtc { get; set; }
    public DateTime? IssuedAtUtc { get; set; }
    public DateTime? InstalledAtUtc { get; set; }
    public DateTime? PulledOutAtUtc { get; set; }
    public string? Notes { get; set; }
    public string? ModifiedBy { get; set; }
    public DateTime ModifiedAtUtc { get; set; }
}

public sealed class InvSerializedTimelineDto
{
    public InvSerializedUnitDto Unit { get; set; } = new();
    public IReadOnlyList<InvStockMovementDto> Movements { get; set; } = [];
    public IReadOnlyList<InvDefectiveLogDto> DefectiveLogs { get; set; } = [];
    public IReadOnlyList<InvOrderMaterialDto> OrderUsages { get; set; } = [];
}

public sealed class RegisterSerializedUnitsRequest
{
    public int ItemId { get; set; }
    public int? LocationId { get; set; }
    public int? TeamId { get; set; }
    public int? SupplierId { get; set; }
    public string? DeliveryReference { get; set; }
    public string? Notes { get; set; }
    public List<string> SerialNumbers { get; set; } = [];
}

public sealed class InspectPulloutRequest
{
    public string Outcome { get; set; } = "RESTOCK_GOOD"; // RESTOCK_GOOD | MARK_DEFECTIVE
    public string? Reason { get; set; }
    public string? Disposition { get; set; }
    public string? RmaReference { get; set; }
    public string? Notes { get; set; }
}

public sealed class InvBorrowedLogDto
{
    public long Id { get; set; }
    public int ItemId { get; set; }
    public string SkuCode { get; set; } = string.Empty;
    public string ItemDisplayName { get; set; } = string.Empty;
    public string CategoryName { get; set; } = string.Empty;
    public string? AssetTagOrSerial { get; set; }
    public int Quantity { get; set; }
    public int ReturnedQuantity { get; set; }
    public int RemainingQuantity => Math.Max(0, Quantity - ReturnedQuantity);
    public int? BorrowerTeamId { get; set; }
    public string? BorrowerTeamName { get; set; }
    public int? BorrowerUserId { get; set; }
    public string? BorrowerUserName { get; set; }
    public int? IssuedByUserId { get; set; }
    public string? IssuedByEmail { get; set; }
    public DateTime IssuedAtUtc { get; set; }
    public DateTime? ExpectedReturnDate { get; set; }
    public DateTime? ReturnedAtUtc { get; set; }
    public string? ReturnedCondition { get; set; }
    public string Status { get; set; } = "BORROWED";
    public bool IsOverdue { get; set; }
    public string? Remarks { get; set; }
    public DateTime ModifiedAtUtc { get; set; }
}

public sealed class CheckoutBorrowedRequest
{
    public int ItemId { get; set; }
    public string? AssetTagOrSerial { get; set; }
    public int Quantity { get; set; } = 1;
    public int? BorrowerTeamId { get; set; }
    public int? BorrowerUserId { get; set; }
    public DateTime? ExpectedReturnDate { get; set; }
    public string? Remarks { get; set; }
}

public sealed class ReturnBorrowedRequest
{
    public int? ReturnedQuantity { get; set; }
    public string ReturnedCondition { get; set; } = "GOOD"; // GOOD | DAMAGED | LOST
    public string? Remarks { get; set; }
}

public sealed class InvDefectiveLogDto
{
    public long Id { get; set; }
    public int ItemId { get; set; }
    public string SkuCode { get; set; } = string.Empty;
    public string ItemDisplayName { get; set; } = string.Empty;
    public string ConsumeUnit { get; set; } = "PCS";
    public long? SerializedUnitId { get; set; }
    public string? SerialNumber { get; set; }
    public decimal QuantityBase { get; set; }
    public string SourceType { get; set; } = string.Empty;
    public string? SourceOrderType { get; set; }
    public int? SourceOrderId { get; set; }
    public int? ReportedByUserId { get; set; }
    public string? ReportedByEmail { get; set; }
    public string Reason { get; set; } = string.Empty;
    public string Disposition { get; set; } = "PENDING_INSPECTION";
    public string? RmaReference { get; set; }
    public string? PhotoUrl { get; set; }
    public string? ResolutionNotes { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? ResolvedAtUtc { get; set; }
    public string? ResolvedByEmail { get; set; }
}

public sealed class CreateDefectiveLogRequest
{
    public int ItemId { get; set; }
    public int? LocationId { get; set; }
    public string? SerialNumber { get; set; }
    public decimal Quantity { get; set; } = 1;
    public string? Unit { get; set; }
    public string SourceType { get; set; } = "WAREHOUSE";
    public string? SourceOrderType { get; set; }
    public int? SourceOrderId { get; set; }
    public string Reason { get; set; } = string.Empty;
    public string? PhotoUrl { get; set; }
}

public sealed class UpdateDefectiveDispositionRequest
{
    public string Disposition { get; set; } = string.Empty;
    public string? RmaReference { get; set; }
    public string? ResolutionNotes { get; set; }
}

public sealed class InvOrderMaterialDto
{
    public long Id { get; set; }
    public string UsageUid { get; set; } = string.Empty;
    public string EntityType { get; set; } = string.Empty;
    public int EntityId { get; set; }
    public string? OrderReference { get; set; }
    public string? CustomerName { get; set; }
    public int ItemId { get; set; }
    public string SkuCode { get; set; } = string.Empty;
    public string ItemDisplayName { get; set; } = string.Empty;
    public string TrackingMode { get; set; } = string.Empty;
    public string ConsumeUnit { get; set; } = "PCS";
    public int LocationId { get; set; }
    public string LocationName { get; set; } = string.Empty;
    public int? TeamId { get; set; }
    public string? TeamName { get; set; }
    public decimal QuantityBase { get; set; }
    public decimal QuantityInput { get; set; }
    public string InputUnit { get; set; } = "PCS";
    public decimal PostedQuantityBase { get; set; }
    public string? SerialNumber { get; set; }
    public string ActionType { get; set; } = "CONSUMED";
    public string Status { get; set; } = "POSTED";
    public bool HasVariance { get; set; }
    public bool IsAnomaly { get; set; }
    public string? AnomalyReason { get; set; }
    public string? Remarks { get; set; }
    public int? RecordedByUserId { get; set; }
    public string? RecordedByEmail { get; set; }
    public string? LockedByEmail { get; set; }
    public DateTime? LockedAtUtc { get; set; }
    public string Source { get; set; } = "API_V2";
    public DateTime RecordedAtUtc { get; set; }
    public DateTime ModifiedAtUtc { get; set; }
}

public sealed class SyncOrderMaterialRequest
{
    public string? UsageUid { get; set; }
    public string EntityType { get; set; } = string.Empty;
    public int EntityId { get; set; }
    public int ItemId { get; set; }
    public int? TeamId { get; set; }
    public int? LocationId { get; set; }
    public decimal QuantityInput { get; set; }
    public string? InputUnit { get; set; }
    public string? SerialNumber { get; set; }
    public string? ActionType { get; set; }
    public string? Status { get; set; }
    public string? Remarks { get; set; }
    public int? RecordedByUserId { get; set; }
    public bool? AdminOverride { get; set; }
}

public sealed class ReplaceOrderMaterialLineRequest
{
    public string? UsageUid { get; set; }
    public int ItemId { get; set; }
    public decimal QuantityInput { get; set; }
    public string? InputUnit { get; set; }
    public string? SerialNumber { get; set; }
    public string? ActionType { get; set; }
    public string? Remarks { get; set; }
}

public sealed class ReplaceOrderMaterialsRequest
{
    public int? TeamId { get; set; }
    public bool? AdminOverride { get; set; }
    public List<ReplaceOrderMaterialLineRequest> Lines { get; set; } = [];
}

public sealed class OrderMaterialsResponseDto
{
    public string EntityType { get; set; } = string.Empty;
    public int EntityId { get; set; }
    public string? OrderReference { get; set; }
    public string? CustomerName { get; set; }
    public int? AssignedTeamId { get; set; }
    public string? AssignedTeamName { get; set; }
    public bool IsLocked { get; set; }
    public IReadOnlyList<InvOrderMaterialDto> Items { get; set; } = [];
}

public sealed class InvDailyConsumptionDto
{
    public string Day { get; set; } = string.Empty;
    public decimal TotalQuantityBase { get; set; }
    public decimal DropCableMeters { get; set; }
    public int OrderCount { get; set; }
}

public sealed class InvTeamConsumptionDto
{
    public int TeamId { get; set; }
    public string TeamCode { get; set; } = string.Empty;
    public string TeamName { get; set; } = string.Empty;
    public string? TeamColor { get; set; }
    public decimal TotalConsumedBase { get; set; }
    public decimal DropCableMeters { get; set; }
    public int OrdersWithMaterials { get; set; }
    public int VarianceCount { get; set; }
}

public sealed class InvTopConsumedItemDto
{
    public int ItemId { get; set; }
    public string SkuCode { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string ConsumeUnit { get; set; } = "PCS";
    public decimal TotalConsumedBase { get; set; }
    public int OrderCount { get; set; }
}

public sealed class InvDashboardDto
{
    public int TotalActiveItems { get; set; }
    public int LowStockCount { get; set; }
    public int OutOfStockCount { get; set; }
    public decimal Consumed30dBase { get; set; }
    public decimal DropCable30dMeters { get; set; }
    public int UnreconciledVarianceCount { get; set; }
    public int PendingPulloutsCount { get; set; }
    public int OverdueBorrowedCount { get; set; }
    public int PendingDefectiveCount { get; set; }
    public int PendingTransferFormsCount { get; set; }
    public IReadOnlyList<InvDailyConsumptionDto> DailyConsumption14d { get; set; } = [];
    public IReadOnlyList<InvTeamConsumptionDto> TeamConsumption30d { get; set; } = [];
    public IReadOnlyList<InvTopConsumedItemDto> TopConsumed30d { get; set; } = [];
    public IReadOnlyList<InvItemDto> LowStockItems { get; set; } = [];
    public IReadOnlyList<InvStockMovementDto> RecentVariances { get; set; } = [];
}

public sealed class InvTeamVarianceRowDto
{
    public int TeamId { get; set; }
    public string TeamCode { get; set; } = string.Empty;
    public string TeamName { get; set; } = string.Empty;
    public string? TeamColor { get; set; }
    public int LocationId { get; set; }
    public int ItemId { get; set; }
    public string SkuCode { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string ConsumeUnit { get; set; } = "PCS";
    public decimal IssuedBase { get; set; }
    public decimal OrderUsageBase { get; set; }
    public decimal ReturnedBase { get; set; }
    public decimal AdjustmentsBase { get; set; }
    public decimal ExpectedOnHandBase { get; set; }
    public decimal CurrentOnHandBase { get; set; }
    public decimal DiscrepancyBase { get; set; }
    public bool IsNegative { get; set; }
    public int VarianceEvents { get; set; }
}

public sealed class InvAnomalyDto
{
    public string AnomalyType { get; set; } = string.Empty; // NEGATIVE_VAN_STOCK | EXCESSIVE_USAGE | UNISSUED_USAGE | PENDING_PULLOUT_AGING | OVERDUE_BORROWED_TOOL
    public string Severity { get; set; } = "WARN";
    public string Title { get; set; } = string.Empty;
    public string Details { get; set; } = string.Empty;
    public int? TeamId { get; set; }
    public string? TeamName { get; set; }
    public int? ItemId { get; set; }
    public string? ItemDisplayName { get; set; }
    public string? ReferenceType { get; set; }
    public string? ReferenceId { get; set; }
    public string? SerialNumber { get; set; }
    public DateTime OccurredAtUtc { get; set; }
}

// -------------------------------------------------------------------------
// Materials Transfer Forms (MTF) & Stock Summary (Bin Card)
// -------------------------------------------------------------------------

public sealed class InvTransferFormItemDto
{
    public long Id { get; set; }
    public long TransferFormId { get; set; }
    public string TransferUid { get; set; } = string.Empty;
    public int? TeamId { get; set; }
    public int LineNo { get; set; }
    public int ItemId { get; set; }
    public string ItemSkuCode { get; set; } = string.Empty;
    public string ItemDisplayName { get; set; } = string.Empty;
    public string Uom { get; set; } = "PCS";
    public string ConsumeUnit { get; set; } = "PCS";
    public decimal RequestedQty { get; set; }
    public decimal ActualIssuedQty { get; set; }
    public decimal ActualIssuedBase { get; set; }
    public List<string> SerialNumbers { get; set; } = [];
    public string? Remarks { get; set; }
}

public sealed class InvTransferFormDto
{
    public long Id { get; set; }
    public string TransferUid { get; set; } = string.Empty;
    public string ReferenceNo { get; set; } = string.Empty;
    public string TransferType { get; set; } = "ISSUE_TO_TEAM"; // ISSUE_TO_TEAM | SITE_OUT | RETURN_TO_WAREHOUSE
    public string Status { get; set; } = "PENDING_RECEIPT"; // PENDING_RECEIPT | RECEIVED | CANCELLED
    public int FromLocationId { get; set; }
    public string FromLocationName { get; set; } = string.Empty;
    public int? ToLocationId { get; set; }
    public string? ToLocationName { get; set; }
    public int? TeamId { get; set; }
    public string? TeamName { get; set; }
    public string DestinationLabel { get; set; } = string.Empty;
    public DateTime TransferDate { get; set; }
    public int? ReleasedByUserId { get; set; }
    public string ReleasedByName { get; set; } = string.Empty;
    public string? ReleasedBySignature { get; set; }
    public DateTime ReleasedAtUtc { get; set; }
    public int? ReceivedByUserId { get; set; }
    public string? ReceivedByName { get; set; }
    public string? ReceivedBySignature { get; set; }
    public bool HasReceivedSignature { get; set; }
    public DateTime? ReceivedAtUtc { get; set; }
    public string? Remarks { get; set; }
    public string? ReceiptRemarks { get; set; }
    public DateTime? CancelledAtUtc { get; set; }
    public string? CancelledBy { get; set; }
    public string? CancelReason { get; set; }
    public string CreatedBy { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
    public DateTime ModifiedAtUtc { get; set; }
    public int LineCount { get; set; }
    public decimal TotalActualIssuedBase { get; set; }
    public IReadOnlyList<InvTransferFormItemDto> Items { get; set; } = [];
}

public sealed class CreateTransferFormLineRequest
{
    public int ItemId { get; set; }
    public decimal RequestedQty { get; set; }
    public decimal? ActualIssuedQty { get; set; }
    public string? Unit { get; set; }
    public List<string>? SerialNumbers { get; set; }
    public string? Remarks { get; set; }
}

public sealed class CreateTransferFormRequest
{
    public string TransferType { get; set; } = "ISSUE_TO_TEAM";
    public int? TeamId { get; set; }
    public int? SourceLocationId { get; set; }
    public int? DestinationLocationId { get; set; }
    public string? DestinationLabel { get; set; }
    public DateTime? TransferDate { get; set; }
    public string? ReferenceNo { get; set; }
    public string? ReleasedByName { get; set; }
    public string? ReleasedBySignature { get; set; }
    public string? ReceivedByName { get; set; }
    public string? ReceivedBySignature { get; set; }
    public bool ImmediateReceipt { get; set; }
    public string? Remarks { get; set; }
    public List<CreateTransferFormLineRequest> Lines { get; set; } = [];
}

public sealed class AcknowledgeTransferFormRequest
{
    public int? ReceivedByUserId { get; set; }
    public string? ReceivedByName { get; set; }
    public string? ReceivedBySignature { get; set; }
    public string? Remarks { get; set; }
}

public sealed class CancelTransferFormRequest
{
    public string? Reason { get; set; }
}

public sealed class InvStockSummaryRowDto
{
    public int ItemId { get; set; }
    public string SkuCode { get; set; } = string.Empty;
    public string ItemName { get; set; } = string.Empty;
    public string? ItemDescription { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public int CategoryId { get; set; }
    public string CategoryName { get; set; } = string.Empty;
    public string Uom { get; set; } = "PCS";
    public string StockUnit { get; set; } = "PCS";
    public decimal ConversionFactor { get; set; } = 1;
    public decimal BeginningBalance { get; set; }
    public decimal TotalStockIn { get; set; }
    public decimal TotalTransferOut { get; set; }
    public decimal TotalReturnIn { get; set; }
    public decimal OtherAdjustments { get; set; }
    public decimal CurrentBalance { get; set; }
    public decimal ReorderLevelBase { get; set; }
    public bool IsLowStock { get; set; }
    public bool IsOutOfStock { get; set; }
}

public sealed class InvStockSummaryResponseDto
{
    public int LocationId { get; set; }
    public string LocationCode { get; set; } = string.Empty;
    public string LocationName { get; set; } = string.Empty;
    public string LocationType { get; set; } = string.Empty;
    public DateTime? FromUtc { get; set; }
    public DateTime? ToUtc { get; set; }
    public IReadOnlyList<InvStockSummaryRowDto> Rows { get; set; } = [];
}
