-- =============================================================================
-- 016_inventory_transfer_forms.sql
-- Stage 2: Materials Transfer Form (MTF) custody workflow, running balances
--          on InvStockMovements, and Azure SQL CDC for PowerSync v17.
-- Target: SWITCH_Staging / SWITCH_Prod. Zero SQL triggers (EF Core + CDC compliant).
-- =============================================================================

SET NOCOUNT ON;
SET XACT_ABORT ON;

IF DB_NAME() NOT IN (N'SWITCH_Staging', N'SWITCH_Prod')
BEGIN
    RAISERROR(N'016_inventory_transfer_forms.sql must be executed against SWITCH_Staging or SWITCH_Prod.', 16, 1);
    RETURN;
END;

-- 1. Materials Transfer Form Header Table
IF OBJECT_ID(N'dbo.InvTransferForms', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.InvTransferForms (
        Id                  BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_InvTransferForms PRIMARY KEY CLUSTERED,
        TransferUid         NVARCHAR(64)         NOT NULL,
        ReferenceNo         NVARCHAR(32)         NOT NULL,
        TransferType        VARCHAR(24)          NOT NULL CONSTRAINT CK_InvTransferForms_Type CHECK (TransferType IN ('ISSUE_TO_TEAM', 'SITE_OUT', 'RETURN_TO_WAREHOUSE')),
        Status              VARCHAR(24)          NOT NULL CONSTRAINT DF_InvTransferForms_Status DEFAULT ('PENDING_RECEIPT') CONSTRAINT CK_InvTransferForms_Status CHECK (Status IN ('PENDING_RECEIPT', 'RECEIVED', 'CANCELLED')),
        FromLocationId      INT                  NOT NULL CONSTRAINT FK_InvTransferForms_FromLoc FOREIGN KEY REFERENCES dbo.InvLocations(Id),
        FromLocationName    NVARCHAR(150)        NOT NULL,
        ToLocationId        INT                  NULL CONSTRAINT FK_InvTransferForms_ToLoc FOREIGN KEY REFERENCES dbo.InvLocations(Id),
        ToLocationName      NVARCHAR(150)        NULL,
        TeamId              INT                  NULL CONSTRAINT FK_InvTransferForms_Team FOREIGN KEY REFERENCES dbo.Teams(Id),
        TeamName            NVARCHAR(150)        NULL,
        DestinationLabel    NVARCHAR(200)        NOT NULL,
        TransferDate        DATE                 NOT NULL,
        ReleasedByUserId    INT                  NULL,
        ReleasedByName      NVARCHAR(150)        NOT NULL,
        ReleasedBySignature NVARCHAR(MAX)        NULL,
        ReleasedAtUtc       DATETIME2(3)         NOT NULL CONSTRAINT DF_InvTransferForms_ReleasedAtUtc DEFAULT (SYSUTCDATETIME()),
        ReceivedByUserId    INT                  NULL,
        ReceivedByName      NVARCHAR(150)        NULL,
        ReceivedBySignature NVARCHAR(MAX)        NULL,
        ReceivedAtUtc       DATETIME2(3)         NULL,
        Remarks             NVARCHAR(500)        NULL,
        ReceiptRemarks      NVARCHAR(500)        NULL,
        CancelledAtUtc      DATETIME2(3)         NULL,
        CancelledBy         NVARCHAR(150)        NULL,
        CancelReason        NVARCHAR(500)        NULL,
        CreatedBy           NVARCHAR(150)        NOT NULL,
        CreatedAtUtc        DATETIME2(3)         NOT NULL CONSTRAINT DF_InvTransferForms_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
        ModifiedAtUtc       DATETIME2(3)         NOT NULL CONSTRAINT DF_InvTransferForms_ModifiedAtUtc DEFAULT (SYSUTCDATETIME())
    );
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvTransferForms') AND name = N'UX_InvTransferForms_Uid')
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_InvTransferForms_Uid ON dbo.InvTransferForms (TransferUid ASC);
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvTransferForms') AND name = N'UX_InvTransferForms_RefNo')
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_InvTransferForms_RefNo ON dbo.InvTransferForms (ReferenceNo ASC);
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvTransferForms') AND name = N'IX_InvTransferForms_Team_Status')
BEGIN
    CREATE NONCLUSTERED INDEX IX_InvTransferForms_Team_Status
        ON dbo.InvTransferForms (TeamId ASC, Status ASC, TransferDate DESC);
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvTransferForms') AND name = N'IX_InvTransferForms_Status_Date')
BEGIN
    CREATE NONCLUSTERED INDEX IX_InvTransferForms_Status_Date
        ON dbo.InvTransferForms (Status ASC, TransferDate DESC, Id DESC);
END;

-- 2. Materials Transfer Form Line Items Table
IF OBJECT_ID(N'dbo.InvTransferFormItems', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.InvTransferFormItems (
        Id                BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_InvTransferFormItems PRIMARY KEY CLUSTERED,
        TransferFormId    BIGINT               NOT NULL CONSTRAINT FK_InvTransferFormItems_Form FOREIGN KEY REFERENCES dbo.InvTransferForms(Id),
        TransferUid       NVARCHAR(64)         NOT NULL,
        TeamId            INT                  NULL,
        [LineNo]          INT                  NOT NULL,
        ItemId            INT                  NOT NULL CONSTRAINT FK_InvTransferFormItems_Item FOREIGN KEY REFERENCES dbo.InvItems(Id),
        ItemSkuCode       NVARCHAR(64)         NOT NULL,
        ItemDisplayName   NVARCHAR(250)        NOT NULL,
        Uom               VARCHAR(20)          NOT NULL,
        RequestedQty      DECIMAL(14,3)        NOT NULL,
        ActualIssuedQty   DECIMAL(14,3)        NOT NULL,
        ActualIssuedBase  DECIMAL(14,3)        NOT NULL,
        SerialNumbersJson NVARCHAR(MAX)        NULL,
        Remarks           NVARCHAR(300)        NULL
    );
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvTransferFormItems') AND name = N'IX_InvTransferFormItems_Form')
BEGIN
    CREATE NONCLUSTERED INDEX IX_InvTransferFormItems_Form
        ON dbo.InvTransferFormItems (TransferFormId ASC, [LineNo] ASC);
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvTransferFormItems') AND name = N'IX_InvTransferFormItems_Uid')
BEGIN
    CREATE NONCLUSTERED INDEX IX_InvTransferFormItems_Uid
        ON dbo.InvTransferFormItems (TransferUid ASC, [LineNo] ASC);
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.InvTransferFormItems') AND name = N'IX_InvTransferFormItems_Team')
BEGIN
    EXEC(N'CREATE NONCLUSTERED INDEX IX_InvTransferFormItems_Team ON dbo.InvTransferFormItems (TeamId ASC, TransferFormId ASC) WHERE TeamId IS NOT NULL;');
END;

-- 3. Update CK_InvStockMovements_Type to allow TRANSFER_REVERSAL and add Running Balance columns
IF EXISTS (
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'dbo.InvStockMovements')
      AND name = N'CK_InvStockMovements_Type'
      AND definition NOT LIKE N'%TRANSFER_REVERSAL%'
)
BEGIN
    ALTER TABLE dbo.InvStockMovements DROP CONSTRAINT CK_InvStockMovements_Type;
    ALTER TABLE dbo.InvStockMovements ADD CONSTRAINT CK_InvStockMovements_Type CHECK (MovementType IN (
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
        'CYCLE_COUNT_ADJUSTMENT',
        'TRANSFER_REVERSAL'
    ));
END;

IF COL_LENGTH(N'dbo.InvStockMovements', N'BalanceAfterFromBase') IS NULL
BEGIN
    ALTER TABLE dbo.InvStockMovements ADD BalanceAfterFromBase DECIMAL(14,3) NULL;
END;

IF COL_LENGTH(N'dbo.InvStockMovements', N'BalanceAfterToBase') IS NULL
BEGIN
    ALTER TABLE dbo.InvStockMovements ADD BalanceAfterToBase DECIMAL(14,3) NULL;
END;

-- 4. Backfill BalanceAfterFromBase & BalanceAfterToBase cleanly via dynamic SQL
EXEC(N'
;WITH Legs AS (
    SELECT
        m.Id AS MovementId,
        m.ItemId,
        m.FromLocationId AS LocationId,
        ''FROM'' AS Side,
        -m.QuantityBase AS Delta,
        m.OccurredAtUtc
    FROM dbo.InvStockMovements m
    WHERE m.FromLocationId IS NOT NULL

    UNION ALL

    SELECT
        m.Id AS MovementId,
        m.ItemId,
        m.ToLocationId AS LocationId,
        ''TO'' AS Side,
        m.QuantityBase AS Delta,
        m.OccurredAtUtc
    FROM dbo.InvStockMovements m
    WHERE m.ToLocationId IS NOT NULL
),
LocTotals AS (
    SELECT
        ItemId,
        LocationId,
        SUM(Delta) AS NetSum
    FROM Legs
    GROUP BY ItemId, LocationId
),
Running AS (
    SELECT
        l.MovementId,
        l.Side,
        (ISNULL(b.QtyOnHandBase, 0) - ISNULL(lt.NetSum, 0))
            + SUM(l.Delta) OVER (
                PARTITION BY l.ItemId, l.LocationId
                ORDER BY l.OccurredAtUtc ASC, l.MovementId ASC
                ROWS UNBOUNDED PRECEDING
            ) AS BalanceAfter
    FROM Legs l
    LEFT JOIN LocTotals lt ON lt.ItemId = l.ItemId AND lt.LocationId = l.LocationId
    LEFT JOIN dbo.InvStockBalances b ON b.ItemId = l.ItemId AND b.LocationId = l.LocationId
),
Pivoted AS (
    SELECT
        MovementId,
        MAX(CASE WHEN Side = ''FROM'' THEN BalanceAfter END) AS FromBal,
        MAX(CASE WHEN Side = ''TO'' THEN BalanceAfter END) AS ToBal
    FROM Running
    GROUP BY MovementId
)
UPDATE m
SET m.BalanceAfterFromBase = COALESCE(m.BalanceAfterFromBase, p.FromBal),
    m.BalanceAfterToBase   = COALESCE(m.BalanceAfterToBase, p.ToBal)
FROM dbo.InvStockMovements m
INNER JOIN Pivoted p ON p.MovementId = m.Id
WHERE m.BalanceAfterFromBase IS NULL
   OR m.BalanceAfterToBase IS NULL;
');

-- 5. Enable Azure SQL CDC (@supports_net_changes = 0) on InvTransferForms & InvTransferFormItems
IF NOT EXISTS (SELECT 1 FROM cdc.change_tables WHERE capture_instance = N'dbo_InvTransferForms')
BEGIN
    EXEC sys.sp_cdc_enable_table
        @source_schema = N'dbo',
        @source_name = N'InvTransferForms',
        @role_name = N'cdc_reader',
        @supports_net_changes = 0,
        @capture_instance = N'dbo_InvTransferForms';
END;

IF NOT EXISTS (SELECT 1 FROM cdc.change_tables WHERE capture_instance = N'dbo_InvTransferFormItems')
BEGIN
    EXEC sys.sp_cdc_enable_table
        @source_schema = N'dbo',
        @source_name = N'InvTransferFormItems',
        @role_name = N'cdc_reader',
        @supports_net_changes = 0,
        @capture_instance = N'dbo_InvTransferFormItems';
END;
