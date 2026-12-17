-- Inventory Management & Field Material Usage System (zero SQL triggers)
-- Supports Two-Tier Warehouse -> Team Van Stock, Dual-Unit Conversion,
-- Full ONT/Modem Serial Lifecycle, Borrowed Tools Custody, Defective/RMA,
-- and Offline-First PowerSync CDC Sync (dbo_InvStockBalances, dbo_InvOrderMaterials,
-- dbo_InvSerializedUnits, dbo_InvBorrowedLogs).

IF OBJECT_ID(N'dbo.InvCategories', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.InvCategories (
        Id                  INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_InvCategories PRIMARY KEY CLUSTERED,
        Code                NVARCHAR(50)      NOT NULL,
        Name                NVARCHAR(100)     NOT NULL,
        Description         NVARCHAR(500)     NULL,
        DefaultTrackingMode VARCHAR(30)       NOT NULL CONSTRAINT CK_InvCategories_TrackingMode CHECK (DefaultTrackingMode IN ('CONSUMABLE', 'SERIALIZED_CPE', 'BORROWABLE_TOOL', 'ADMIN_INFRA')),
        DefaultFieldScope   VARCHAR(20)       NOT NULL CONSTRAINT CK_InvCategories_FieldScope CHECK (DefaultFieldScope IN ('FTTH', 'OSP', 'BOTH', 'ADMIN_ONLY')),
        SortOrder           INT               NOT NULL CONSTRAINT DF_InvCategories_SortOrder DEFAULT (0),
        IsActive            BIT               NOT NULL CONSTRAINT DF_InvCategories_IsActive DEFAULT (1),
        CreatedBy           NVARCHAR(150)     NULL,
        CreatedAtUtc        DATETIME2(3)      NOT NULL CONSTRAINT DF_InvCategories_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
        ModifiedBy          NVARCHAR(150)     NULL,
        ModifiedAtUtc       DATETIME2(3)      NULL
    );
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvCategories') AND name = N'UX_InvCategories_Code')
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_InvCategories_Code ON dbo.InvCategories (Code ASC);
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvCategories') AND name = N'UX_InvCategories_Name')
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_InvCategories_Name ON dbo.InvCategories (Name ASC);
END;

IF OBJECT_ID(N'dbo.InvSuppliers', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.InvSuppliers (
        Id            INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_InvSuppliers PRIMARY KEY CLUSTERED,
        Name          NVARCHAR(150)     NOT NULL,
        ContactPerson NVARCHAR(150)     NULL,
        Phone         NVARCHAR(60)      NULL,
        Email         NVARCHAR(150)     NULL,
        Address       NVARCHAR(500)     NULL,
        Notes         NVARCHAR(1000)    NULL,
        IsActive      BIT               NOT NULL CONSTRAINT DF_InvSuppliers_IsActive DEFAULT (1),
        CreatedBy     NVARCHAR(150)     NULL,
        CreatedAtUtc  DATETIME2(3)      NOT NULL CONSTRAINT DF_InvSuppliers_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
        ModifiedBy    NVARCHAR(150)     NULL,
        ModifiedAtUtc DATETIME2(3)      NULL
    );
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvSuppliers') AND name = N'UX_InvSuppliers_Name')
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_InvSuppliers_Name ON dbo.InvSuppliers (Name ASC);
END;

IF OBJECT_ID(N'dbo.InvItems', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.InvItems (
        Id                   INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_InvItems PRIMARY KEY CLUSTERED,
        SkuCode              NVARCHAR(64)      NOT NULL,
        LegacyAppSheetRowId  NVARCHAR(64)      NULL,
        CategoryId           INT               NOT NULL CONSTRAINT FK_InvItems_Category FOREIGN KEY REFERENCES dbo.InvCategories(Id),
        ItemName             NVARCHAR(200)     NOT NULL,
        ItemDescription      NVARCHAR(300)     NULL,
        DisplayName          NVARCHAR(300)     NOT NULL,
        TrackingMode         VARCHAR(30)       NOT NULL CONSTRAINT CK_InvItems_TrackingMode CHECK (TrackingMode IN ('CONSUMABLE', 'SERIALIZED_CPE', 'BORROWABLE_TOOL', 'ADMIN_INFRA')),
        FieldScope           VARCHAR(20)       NOT NULL CONSTRAINT CK_InvItems_FieldScope CHECK (FieldScope IN ('FTTH', 'OSP', 'BOTH', 'ADMIN_ONLY')),
        StockUnit            VARCHAR(20)       NOT NULL CONSTRAINT DF_InvItems_StockUnit DEFAULT ('PCS'),
        ConsumeUnit          VARCHAR(20)       NOT NULL CONSTRAINT DF_InvItems_ConsumeUnit DEFAULT ('PCS'),
        ConversionFactor     DECIMAL(12,4)     NOT NULL CONSTRAINT DF_InvItems_ConversionFactor DEFAULT (1) CONSTRAINT CK_InvItems_ConversionPos CHECK (ConversionFactor > 0),
        ReorderLevelBase     DECIMAL(14,3)     NOT NULL CONSTRAINT DF_InvItems_ReorderLevelBase DEFAULT (0) CONSTRAINT CK_InvItems_ReorderNonNeg CHECK (ReorderLevelBase >= 0),
        MaxPerOrderThreshold DECIMAL(14,3)     NULL CONSTRAINT CK_InvItems_MaxThresholdNonNeg CHECK (MaxPerOrderThreshold IS NULL OR MaxPerOrderThreshold >= 0),
        DefaultSupplierId    INT               NULL CONSTRAINT FK_InvItems_DefaultSupplier FOREIGN KEY REFERENCES dbo.InvSuppliers(Id),
        RouterId             INT               NULL CONSTRAINT FK_InvItems_Router FOREIGN KEY REFERENCES dbo.ROUTER(id),
        UnitCost             DECIMAL(12,2)     NULL,
        ImageUrl             NVARCHAR(500)     NULL,
        Notes                NVARCHAR(1000)    NULL,
        IsActive             BIT               NOT NULL CONSTRAINT DF_InvItems_IsActive DEFAULT (1),
        CreatedBy            NVARCHAR(150)     NULL,
        CreatedAtUtc         DATETIME2(3)      NOT NULL CONSTRAINT DF_InvItems_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
        ModifiedBy           NVARCHAR(150)     NULL,
        ModifiedAtUtc        DATETIME2(3)      NULL
    );
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvItems') AND name = N'UX_InvItems_SkuCode')
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_InvItems_SkuCode ON dbo.InvItems (SkuCode ASC);
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvItems') AND name = N'UX_InvItems_DisplayName')
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_InvItems_DisplayName ON dbo.InvItems (DisplayName ASC);
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvItems') AND name = N'UX_InvItems_LegacyAppSheetRowId')
BEGIN
    EXEC(N'CREATE UNIQUE NONCLUSTERED INDEX UX_InvItems_LegacyAppSheetRowId ON dbo.InvItems (LegacyAppSheetRowId ASC) WHERE LegacyAppSheetRowId IS NOT NULL;');
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvItems') AND name = N'IX_InvItems_Mode_Scope_Active')
BEGIN
    CREATE NONCLUSTERED INDEX IX_InvItems_Mode_Scope_Active
        ON dbo.InvItems (TrackingMode ASC, FieldScope ASC, IsActive ASC, CategoryId ASC)
        INCLUDE (SkuCode, DisplayName, StockUnit, ConsumeUnit, ConversionFactor, ReorderLevelBase, RouterId);
END;

IF OBJECT_ID(N'dbo.InvLocations', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.InvLocations (
        Id                        INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_InvLocations PRIMARY KEY CLUSTERED,
        Code                      NVARCHAR(64)      NOT NULL,
        Name                      NVARCHAR(150)     NOT NULL,
        LocationType              VARCHAR(24)       NOT NULL CONSTRAINT CK_InvLocations_Type CHECK (LocationType IN ('WAREHOUSE', 'TEAM_VAN', 'QUARANTINE', 'RMA_VENDOR', 'SITE')),
        TeamId                    INT               NULL CONSTRAINT FK_InvLocations_Team FOREIGN KEY REFERENCES dbo.Teams(Id),
        AllowNegativeOnFieldUsage BIT               NOT NULL CONSTRAINT DF_InvLocations_AllowNeg DEFAULT (1),
        IsActive                  BIT               NOT NULL CONSTRAINT DF_InvLocations_IsActive DEFAULT (1),
        CreatedAtUtc              DATETIME2(3)      NOT NULL CONSTRAINT DF_InvLocations_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
        ModifiedAtUtc             DATETIME2(3)      NULL
    );
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvLocations') AND name = N'UX_InvLocations_Code')
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_InvLocations_Code ON dbo.InvLocations (Code ASC);
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvLocations') AND name = N'UX_InvLocations_TeamId')
BEGIN
    EXEC(N'CREATE UNIQUE NONCLUSTERED INDEX UX_InvLocations_TeamId ON dbo.InvLocations (TeamId ASC) WHERE TeamId IS NOT NULL;');
END;

IF OBJECT_ID(N'dbo.InvStockBalances', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.InvStockBalances (
        Id                BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_InvStockBalances PRIMARY KEY CLUSTERED,
        LocationId        INT                  NOT NULL CONSTRAINT FK_InvStockBalances_Location FOREIGN KEY REFERENCES dbo.InvLocations(Id),
        TeamId            INT                  NULL,
        ItemId            INT                  NOT NULL CONSTRAINT FK_InvStockBalances_Item FOREIGN KEY REFERENCES dbo.InvItems(Id),
        QtyOnHandBase     DECIMAL(14,3)        NOT NULL CONSTRAINT DF_InvStockBalances_OnHand DEFAULT (0),
        QtyReservedBase   DECIMAL(14,3)        NOT NULL CONSTRAINT DF_InvStockBalances_Reserved DEFAULT (0),
        TotalStockInBase  DECIMAL(14,3)        NOT NULL CONSTRAINT DF_InvStockBalances_TotalIn DEFAULT (0),
        LastMovementAtUtc DATETIME2(3)         NULL,
        ModifiedAtUtc     DATETIME2(3)         NOT NULL CONSTRAINT DF_InvStockBalances_ModifiedAtUtc DEFAULT (SYSUTCDATETIME())
    );
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvStockBalances') AND name = N'UX_InvStockBalances_Location_Item')
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_InvStockBalances_Location_Item
        ON dbo.InvStockBalances (LocationId ASC, ItemId ASC);
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvStockBalances') AND name = N'IX_InvStockBalances_TeamId')
BEGIN
    EXEC(N'CREATE NONCLUSTERED INDEX IX_InvStockBalances_TeamId ON dbo.InvStockBalances (TeamId ASC) INCLUDE (LocationId, ItemId, QtyOnHandBase, QtyReservedBase, TotalStockInBase, LastMovementAtUtc) WHERE TeamId IS NOT NULL;');
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvStockBalances') AND name = N'IX_InvStockBalances_ItemId')
BEGIN
    CREATE NONCLUSTERED INDEX IX_InvStockBalances_ItemId
        ON dbo.InvStockBalances (ItemId ASC, LocationId ASC)
        INCLUDE (TeamId, QtyOnHandBase, QtyReservedBase, TotalStockInBase);
END;

IF OBJECT_ID(N'dbo.InvStockMovements', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.InvStockMovements (
        Id             BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_InvStockMovements PRIMARY KEY CLUSTERED,
        MovementUid    NVARCHAR(64)         NOT NULL,
        MovementType   VARCHAR(32)          NOT NULL CONSTRAINT CK_InvStockMovements_Type CHECK (MovementType IN (
            'OPENING_BALANCE',
            'STOCK_IN',
            'ISSUE_TO_TEAM',
            'RETURN_TO_WAREHOUSE',
            'ORDER_USAGE',
            'ORDER_USAGE_REVERSAL',
            'PULLOUT_RECOVERY',
            'DEFECTIVE_WRITE_OFF',
            'STOCK_ADJUSTMENT',
            'SITE_OUT',
            'CYCLE_COUNT_ADJUSTMENT'
        )),
        ItemId         INT                  NOT NULL CONSTRAINT FK_InvStockMovements_Item FOREIGN KEY REFERENCES dbo.InvItems(Id),
        FromLocationId INT                  NULL CONSTRAINT FK_InvStockMovements_FromLoc FOREIGN KEY REFERENCES dbo.InvLocations(Id),
        ToLocationId   INT                  NULL CONSTRAINT FK_InvStockMovements_ToLoc FOREIGN KEY REFERENCES dbo.InvLocations(Id),
        QuantityBase   DECIMAL(14,3)        NOT NULL,
        QuantityInput  DECIMAL(14,3)        NOT NULL,
        InputUnit      VARCHAR(20)          NOT NULL,
        ReferenceType  VARCHAR(32)          NULL,
        ReferenceId    NVARCHAR(64)         NULL,
        SupplierId     INT                  NULL CONSTRAINT FK_InvStockMovements_Supplier FOREIGN KEY REFERENCES dbo.InvSuppliers(Id),
        SerialNumber   NVARCHAR(128)        NULL,
        HasVariance    BIT                  NOT NULL CONSTRAINT DF_InvStockMovements_HasVariance DEFAULT (0),
        VarianceReason NVARCHAR(250)        NULL,
        Remarks        NVARCHAR(500)        NULL,
        ActorUserId    INT                  NULL,
        ActorEmail     NVARCHAR(150)        NULL,
        [Source]       VARCHAR(40)          NOT NULL CONSTRAINT DF_InvStockMovements_Source DEFAULT ('API_V2'),
        OccurredAtUtc  DATETIME2(3)         NOT NULL CONSTRAINT DF_InvStockMovements_OccurredAtUtc DEFAULT (SYSUTCDATETIME())
    );
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvStockMovements') AND name = N'UX_InvStockMovements_MovementUid')
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_InvStockMovements_MovementUid ON dbo.InvStockMovements (MovementUid ASC);
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvStockMovements') AND name = N'IX_InvStockMovements_Item_Occurred')
BEGIN
    CREATE NONCLUSTERED INDEX IX_InvStockMovements_Item_Occurred
        ON dbo.InvStockMovements (ItemId ASC, OccurredAtUtc DESC, Id DESC)
        INCLUDE (MovementType, FromLocationId, ToLocationId, QuantityBase, QuantityInput, InputUnit, ReferenceType, ReferenceId, SerialNumber, HasVariance);
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvStockMovements') AND name = N'IX_InvStockMovements_Ref')
BEGIN
    CREATE NONCLUSTERED INDEX IX_InvStockMovements_Ref
        ON dbo.InvStockMovements (ReferenceType ASC, ReferenceId ASC, OccurredAtUtc DESC)
        INCLUDE (ItemId, MovementType, QuantityBase, SerialNumber, HasVariance);
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvStockMovements') AND name = N'IX_InvStockMovements_Variance_Occurred')
BEGIN
    CREATE NONCLUSTERED INDEX IX_InvStockMovements_Variance_Occurred
        ON dbo.InvStockMovements (HasVariance ASC, OccurredAtUtc DESC)
        INCLUDE (ItemId, MovementType, FromLocationId, ToLocationId, QuantityBase, ReferenceType, ReferenceId);
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvStockMovements') AND name = N'IX_InvStockMovements_SerialNumber')
BEGIN
    EXEC(N'CREATE NONCLUSTERED INDEX IX_InvStockMovements_SerialNumber ON dbo.InvStockMovements (SerialNumber ASC, OccurredAtUtc DESC) WHERE SerialNumber IS NOT NULL;');
END;

IF OBJECT_ID(N'dbo.InvOrderMaterials', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.InvOrderMaterials (
        Id                 BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_InvOrderMaterials PRIMARY KEY CLUSTERED,
        UsageUid           NVARCHAR(64)         NOT NULL,
        EntityType         VARCHAR(20)          NOT NULL CONSTRAINT CK_InvOrderMaterials_EntityType CHECK (EntityType IN ('JOB_ORDER', 'SERVICE_ORDER')),
        EntityId           INT                  NOT NULL,
        ItemId             INT                  NOT NULL CONSTRAINT FK_InvOrderMaterials_Item FOREIGN KEY REFERENCES dbo.InvItems(Id),
        LocationId         INT                  NOT NULL CONSTRAINT FK_InvOrderMaterials_Location FOREIGN KEY REFERENCES dbo.InvLocations(Id),
        TeamId             INT                  NULL,
        QuantityBase       DECIMAL(14,3)        NOT NULL CONSTRAINT CK_InvOrderMaterials_QtyBaseNonNeg CHECK (QuantityBase >= 0),
        QuantityInput      DECIMAL(14,3)        NOT NULL CONSTRAINT CK_InvOrderMaterials_QtyInputNonNeg CHECK (QuantityInput >= 0),
        InputUnit          VARCHAR(20)          NOT NULL,
        PostedQuantityBase DECIMAL(14,3)        NOT NULL CONSTRAINT DF_InvOrderMaterials_PostedQty DEFAULT (0),
        SerialNumber       NVARCHAR(128)        NULL,
        ActionType         VARCHAR(20)          NOT NULL CONSTRAINT DF_InvOrderMaterials_ActionType DEFAULT ('CONSUMED') CONSTRAINT CK_InvOrderMaterials_ActionType CHECK (ActionType IN ('CONSUMED', 'INSTALLED', 'PULLED_OUT')),
        Status             VARCHAR(20)          NOT NULL CONSTRAINT DF_InvOrderMaterials_Status DEFAULT ('POSTED') CONSTRAINT CK_InvOrderMaterials_Status CHECK (Status IN ('POSTED', 'REVERSED', 'LOCKED')),
        HasVariance        BIT                  NOT NULL CONSTRAINT DF_InvOrderMaterials_HasVariance DEFAULT (0),
        IsAnomaly          BIT                  NOT NULL CONSTRAINT DF_InvOrderMaterials_IsAnomaly DEFAULT (0),
        AnomalyReason      NVARCHAR(250)        NULL,
        Remarks            NVARCHAR(500)        NULL,
        RecordedByUserId   INT                  NULL,
        RecordedByEmail    NVARCHAR(150)        NULL,
        LockedByEmail      NVARCHAR(150)        NULL,
        LockedAtUtc        DATETIME2(3)         NULL,
        [Source]           VARCHAR(40)          NOT NULL CONSTRAINT DF_InvOrderMaterials_Source DEFAULT ('API_V2'),
        RecordedAtUtc      DATETIME2(3)         NOT NULL CONSTRAINT DF_InvOrderMaterials_RecordedAtUtc DEFAULT (SYSUTCDATETIME()),
        ModifiedAtUtc      DATETIME2(3)         NOT NULL CONSTRAINT DF_InvOrderMaterials_ModifiedAtUtc DEFAULT (SYSUTCDATETIME())
    );
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvOrderMaterials') AND name = N'UX_InvOrderMaterials_UsageUid')
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_InvOrderMaterials_UsageUid ON dbo.InvOrderMaterials (UsageUid ASC);
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvOrderMaterials') AND name = N'IX_InvOrderMaterials_Order_Status')
BEGIN
    CREATE NONCLUSTERED INDEX IX_InvOrderMaterials_Order_Status
        ON dbo.InvOrderMaterials (EntityType ASC, EntityId ASC, Status ASC)
        INCLUDE (UsageUid, ItemId, LocationId, TeamId, QuantityBase, QuantityInput, InputUnit, PostedQuantityBase, SerialNumber, ActionType, HasVariance, IsAnomaly);
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvOrderMaterials') AND name = N'IX_InvOrderMaterials_Item_Recorded')
BEGIN
    CREATE NONCLUSTERED INDEX IX_InvOrderMaterials_Item_Recorded
        ON dbo.InvOrderMaterials (ItemId ASC, RecordedAtUtc DESC)
        INCLUDE (EntityType, EntityId, TeamId, QuantityBase, Status, HasVariance, IsAnomaly);
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvOrderMaterials') AND name = N'IX_InvOrderMaterials_Team_Recorded')
BEGIN
    CREATE NONCLUSTERED INDEX IX_InvOrderMaterials_Team_Recorded
        ON dbo.InvOrderMaterials (TeamId ASC, RecordedAtUtc DESC)
        INCLUDE (EntityType, EntityId, ItemId, QuantityBase, Status, HasVariance);
END;

IF OBJECT_ID(N'dbo.InvSerializedUnits', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.InvSerializedUnits (
        Id                BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_InvSerializedUnits PRIMARY KEY CLUSTERED,
        ItemId            INT                  NOT NULL CONSTRAINT FK_InvSerializedUnits_Item FOREIGN KEY REFERENCES dbo.InvItems(Id),
        SerialNumber      NVARCHAR(128)        NOT NULL,
        MacAddress        NVARCHAR(64)         NULL,
        Status            VARCHAR(32)          NOT NULL CONSTRAINT DF_InvSerializedUnits_Status DEFAULT ('IN_WAREHOUSE') CONSTRAINT CK_InvSerializedUnits_Status CHECK (Status IN (
            'IN_WAREHOUSE',
            'ISSUED_TO_TEAM',
            'INSTALLED',
            'PULLED_OUT_IN_TRANSIT',
            'DEFECTIVE',
            'RMA',
            'RETIRED'
        )),
        CurrentLocationId INT                  NULL CONSTRAINT FK_InvSerializedUnits_Location FOREIGN KEY REFERENCES dbo.InvLocations(Id),
        CurrentTeamId     INT                  NULL,
        AccountNo         NVARCHAR(100)        NULL,
        LastOrderType     VARCHAR(20)          NULL,
        LastOrderId       INT                  NULL,
        SupplierId        INT                  NULL CONSTRAINT FK_InvSerializedUnits_Supplier FOREIGN KEY REFERENCES dbo.InvSuppliers(Id),
        DeliveryReference NVARCHAR(100)        NULL,
        ReceivedAtUtc     DATETIME2(3)         NOT NULL CONSTRAINT DF_InvSerializedUnits_ReceivedAtUtc DEFAULT (SYSUTCDATETIME()),
        IssuedAtUtc       DATETIME2(3)         NULL,
        InstalledAtUtc    DATETIME2(3)         NULL,
        PulledOutAtUtc    DATETIME2(3)         NULL,
        Notes             NVARCHAR(500)        NULL,
        ModifiedBy        NVARCHAR(150)        NULL,
        ModifiedAtUtc     DATETIME2(3)         NOT NULL CONSTRAINT DF_InvSerializedUnits_ModifiedAtUtc DEFAULT (SYSUTCDATETIME())
    );
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvSerializedUnits') AND name = N'UX_InvSerializedUnits_SerialNumber')
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_InvSerializedUnits_SerialNumber ON dbo.InvSerializedUnits (SerialNumber ASC);
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvSerializedUnits') AND name = N'IX_InvSerializedUnits_Team_Status')
BEGIN
    EXEC(N'CREATE NONCLUSTERED INDEX IX_InvSerializedUnits_Team_Status ON dbo.InvSerializedUnits (CurrentTeamId ASC, Status ASC) INCLUDE (ItemId, SerialNumber, CurrentLocationId, IssuedAtUtc, PulledOutAtUtc) WHERE CurrentTeamId IS NOT NULL;');
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvSerializedUnits') AND name = N'IX_InvSerializedUnits_Item_Status')
BEGIN
    CREATE NONCLUSTERED INDEX IX_InvSerializedUnits_Item_Status
        ON dbo.InvSerializedUnits (ItemId ASC, Status ASC)
        INCLUDE (SerialNumber, CurrentLocationId, CurrentTeamId, AccountNo, ModifiedAtUtc);
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvSerializedUnits') AND name = N'IX_InvSerializedUnits_AccountNo')
BEGIN
    EXEC(N'CREATE NONCLUSTERED INDEX IX_InvSerializedUnits_AccountNo ON dbo.InvSerializedUnits (AccountNo ASC) WHERE AccountNo IS NOT NULL;');
END;

IF OBJECT_ID(N'dbo.InvBorrowedLogs', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.InvBorrowedLogs (
        Id                 BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_InvBorrowedLogs PRIMARY KEY CLUSTERED,
        ItemId             INT                  NOT NULL CONSTRAINT FK_InvBorrowedLogs_Item FOREIGN KEY REFERENCES dbo.InvItems(Id),
        AssetTagOrSerial   NVARCHAR(128)        NULL,
        Quantity           INT                  NOT NULL CONSTRAINT CK_InvBorrowedLogs_QtyPos CHECK (Quantity > 0),
        ReturnedQuantity   INT                  NOT NULL CONSTRAINT DF_InvBorrowedLogs_ReturnedQty DEFAULT (0) CONSTRAINT CK_InvBorrowedLogs_ReturnedNonNeg CHECK (ReturnedQuantity >= 0),
        BorrowerTeamId     INT                  NULL CONSTRAINT FK_InvBorrowedLogs_Team FOREIGN KEY REFERENCES dbo.Teams(Id),
        BorrowerUserId     INT                  NULL CONSTRAINT FK_InvBorrowedLogs_User FOREIGN KEY REFERENCES dbo.[User](id),
        IssuedByUserId     INT                  NULL,
        IssuedByEmail      NVARCHAR(150)        NULL,
        IssuedAtUtc        DATETIME2(3)         NOT NULL CONSTRAINT DF_InvBorrowedLogs_IssuedAtUtc DEFAULT (SYSUTCDATETIME()),
        ExpectedReturnDate DATE                 NULL,
        ReturnedAtUtc      DATETIME2(3)         NULL,
        ReturnedCondition  VARCHAR(20)          NULL CONSTRAINT CK_InvBorrowedLogs_Condition CHECK (ReturnedCondition IS NULL OR ReturnedCondition IN ('GOOD', 'DAMAGED', 'LOST')),
        Status             VARCHAR(20)          NOT NULL CONSTRAINT DF_InvBorrowedLogs_Status DEFAULT ('BORROWED') CONSTRAINT CK_InvBorrowedLogs_Status CHECK (Status IN ('BORROWED', 'PARTIAL_RETURN', 'RETURNED', 'OVERDUE', 'LOST')),
        Remarks            NVARCHAR(500)        NULL,
        ModifiedAtUtc      DATETIME2(3)         NOT NULL CONSTRAINT DF_InvBorrowedLogs_ModifiedAtUtc DEFAULT (SYSUTCDATETIME())
    );
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvBorrowedLogs') AND name = N'IX_InvBorrowedLogs_Status_Team_User')
BEGIN
    CREATE NONCLUSTERED INDEX IX_InvBorrowedLogs_Status_Team_User
        ON dbo.InvBorrowedLogs (Status ASC, BorrowerTeamId ASC, BorrowerUserId ASC, IssuedAtUtc DESC)
        INCLUDE (ItemId, AssetTagOrSerial, Quantity, ReturnedQuantity, ExpectedReturnDate);
END;

IF OBJECT_ID(N'dbo.InvDefectiveLogs', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.InvDefectiveLogs (
        Id               BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_InvDefectiveLogs PRIMARY KEY CLUSTERED,
        ItemId           INT                  NOT NULL CONSTRAINT FK_InvDefectiveLogs_Item FOREIGN KEY REFERENCES dbo.InvItems(Id),
        SerializedUnitId BIGINT               NULL CONSTRAINT FK_InvDefectiveLogs_Unit FOREIGN KEY REFERENCES dbo.InvSerializedUnits(Id),
        SerialNumber     NVARCHAR(128)        NULL,
        QuantityBase     DECIMAL(14,3)        NOT NULL CONSTRAINT CK_InvDefectiveLogs_QtyPos CHECK (QuantityBase > 0),
        SourceType       VARCHAR(32)          NOT NULL CONSTRAINT CK_InvDefectiveLogs_SourceType CHECK (SourceType IN ('WAREHOUSE', 'TEAM_RETURN', 'SERVICE_ORDER_PULLOUT', 'BORROWED_TOOL')),
        SourceOrderType  VARCHAR(20)          NULL,
        SourceOrderId    INT                  NULL,
        ReportedByUserId INT                  NULL,
        ReportedByEmail  NVARCHAR(150)        NULL,
        Reason           NVARCHAR(500)        NOT NULL,
        Disposition      VARCHAR(32)          NOT NULL CONSTRAINT DF_InvDefectiveLogs_Disposition DEFAULT ('PENDING_INSPECTION') CONSTRAINT CK_InvDefectiveLogs_Disposition CHECK (Disposition IN ('PENDING_INSPECTION', 'QUARANTINE', 'SENT_RMA', 'REPAIRED_RESTOCKED', 'SCRAPPED')),
        RmaReference     NVARCHAR(100)        NULL,
        PhotoUrl         NVARCHAR(500)        NULL,
        ResolutionNotes  NVARCHAR(500)        NULL,
        CreatedAtUtc     DATETIME2(3)         NOT NULL CONSTRAINT DF_InvDefectiveLogs_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
        ResolvedAtUtc    DATETIME2(3)         NULL,
        ResolvedByEmail  NVARCHAR(150)        NULL
    );
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvDefectiveLogs') AND name = N'IX_InvDefectiveLogs_Disposition_Created')
BEGIN
    CREATE NONCLUSTERED INDEX IX_InvDefectiveLogs_Disposition_Created
        ON dbo.InvDefectiveLogs (Disposition ASC, CreatedAtUtc DESC)
        INCLUDE (ItemId, SerializedUnitId, SerialNumber, QuantityBase, SourceType);
END;

IF OBJECT_ID(N'dbo.InvMaterialKits', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.InvMaterialKits (
        Id            INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_InvMaterialKits PRIMARY KEY CLUSTERED,
        Code          NVARCHAR(50)      NOT NULL,
        Name          NVARCHAR(150)     NOT NULL,
        KitType       VARCHAR(30)       NOT NULL CONSTRAINT CK_InvMaterialKits_Type CHECK (KitType IN ('FTTH_INSTALL', 'MODEM_SWAP', 'DAILY_TEAM_RESTOCK', 'OSP_BUILD', 'CUSTOM')),
        Description   NVARCHAR(500)     NULL,
        IsActive      BIT               NOT NULL CONSTRAINT DF_InvMaterialKits_IsActive DEFAULT (1),
        CreatedAtUtc  DATETIME2(3)      NOT NULL CONSTRAINT DF_InvMaterialKits_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
        ModifiedAtUtc DATETIME2(3)      NULL
    );
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvMaterialKits') AND name = N'UX_InvMaterialKits_Code')
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_InvMaterialKits_Code ON dbo.InvMaterialKits (Code ASC);
END;

IF OBJECT_ID(N'dbo.InvMaterialKitItems', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.InvMaterialKitItems (
        Id              INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_InvMaterialKitItems PRIMARY KEY CLUSTERED,
        KitId           INT               NOT NULL CONSTRAINT FK_InvMaterialKitItems_Kit FOREIGN KEY REFERENCES dbo.InvMaterialKits(Id) ON DELETE CASCADE,
        ItemId          INT               NOT NULL CONSTRAINT FK_InvMaterialKitItems_Item FOREIGN KEY REFERENCES dbo.InvItems(Id),
        DefaultQuantity DECIMAL(14,3)     NOT NULL CONSTRAINT CK_InvMaterialKitItems_QtyPos CHECK (DefaultQuantity > 0),
        Unit            VARCHAR(20)       NOT NULL,
        SortOrder       INT               NOT NULL CONSTRAINT DF_InvMaterialKitItems_SortOrder DEFAULT (0)
    );
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvMaterialKitItems') AND name = N'UX_InvMaterialKitItems_Kit_Item')
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_InvMaterialKitItems_Kit_Item ON dbo.InvMaterialKitItems (KitId ASC, ItemId ASC);
END;

-- Enable Azure SQL CDC (@supports_net_changes = 0) on PowerSync-replicated Inventory tables
IF NOT EXISTS (SELECT 1 FROM cdc.change_tables WHERE capture_instance = N'dbo_InvStockBalances')
BEGIN
    EXEC sys.sp_cdc_enable_table
        @source_schema = N'dbo',
        @source_name = N'InvStockBalances',
        @role_name = N'cdc_reader',
        @supports_net_changes = 0,
        @capture_instance = N'dbo_InvStockBalances';
END;

IF NOT EXISTS (SELECT 1 FROM cdc.change_tables WHERE capture_instance = N'dbo_InvOrderMaterials')
BEGIN
    EXEC sys.sp_cdc_enable_table
        @source_schema = N'dbo',
        @source_name = N'InvOrderMaterials',
        @role_name = N'cdc_reader',
        @supports_net_changes = 0,
        @capture_instance = N'dbo_InvOrderMaterials';
END;

IF NOT EXISTS (SELECT 1 FROM cdc.change_tables WHERE capture_instance = N'dbo_InvSerializedUnits')
BEGIN
    EXEC sys.sp_cdc_enable_table
        @source_schema = N'dbo',
        @source_name = N'InvSerializedUnits',
        @role_name = N'cdc_reader',
        @supports_net_changes = 0,
        @capture_instance = N'dbo_InvSerializedUnits';
END;

IF NOT EXISTS (SELECT 1 FROM cdc.change_tables WHERE capture_instance = N'dbo_InvBorrowedLogs')
BEGIN
    EXEC sys.sp_cdc_enable_table
        @source_schema = N'dbo',
        @source_name = N'InvBorrowedLogs',
        @role_name = N'cdc_reader',
        @supports_net_changes = 0,
        @capture_instance = N'dbo_InvBorrowedLogs';
END;
