IF OBJECT_ID(N'dbo.AuditLogs', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.AuditLogs (
        Id            BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AuditLogs PRIMARY KEY CLUSTERED,
        EntityName    NVARCHAR(64)   NOT NULL,
        RecordId      NVARCHAR(64)   NOT NULL,
        RecordKey     NVARCHAR(100)  NULL,
        SecondaryKey  NVARCHAR(100)  NULL,
        [Action]      VARCHAR(16)    NOT NULL,
        ChangedFields NVARCHAR(1000) NULL,
        ChangesJson   NVARCHAR(MAX)  NULL,
        ActorId       NVARCHAR(64)   NULL,
        ActorEmail    NVARCHAR(150)  NULL,
        ActorName     NVARCHAR(150)  NULL,
        [Source]      VARCHAR(40)    NOT NULL,
        IpAddress     VARCHAR(45)    NULL,
        UserAgent     NVARCHAR(250)  NULL,
        OccurredAtUtc DATETIME2(3)   NOT NULL CONSTRAINT DF_AuditLogs_OccurredAtUtc DEFAULT (SYSUTCDATETIME()),
        CaptureMethod VARCHAR(16)    NOT NULL,
        CdcLsn        BINARY(10)     NULL,
        CdcSeqVal     BINARY(10)     NULL
    );
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.AuditLogs') AND name = N'IX_AuditLogs_Entity_Record_OccurredAt'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_AuditLogs_Entity_Record_OccurredAt
        ON dbo.AuditLogs (EntityName ASC, RecordId ASC, OccurredAtUtc DESC, Id DESC);
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.AuditLogs') AND name = N'IX_AuditLogs_RecordKey_OccurredAt'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_AuditLogs_RecordKey_OccurredAt
        ON dbo.AuditLogs (RecordKey ASC, OccurredAtUtc DESC, Id DESC)
        WHERE RecordKey IS NOT NULL;
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.AuditLogs') AND name = N'IX_AuditLogs_SecondaryKey_OccurredAt'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_AuditLogs_SecondaryKey_OccurredAt
        ON dbo.AuditLogs (SecondaryKey ASC, OccurredAtUtc DESC, Id DESC)
        WHERE SecondaryKey IS NOT NULL;
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.AuditLogs') AND name = N'IX_AuditLogs_Actor_OccurredAt'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_AuditLogs_Actor_OccurredAt
        ON dbo.AuditLogs (ActorEmail ASC, OccurredAtUtc DESC, Id DESC)
        WHERE ActorEmail IS NOT NULL;
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.AuditLogs') AND name = N'IX_AuditLogs_OccurredAt'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_AuditLogs_OccurredAt
        ON dbo.AuditLogs (OccurredAtUtc DESC, Id DESC)
        INCLUDE (EntityName, RecordId, RecordKey, [Action], ActorEmail, [Source]);
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.AuditLogs') AND name = N'UX_AuditLogs_CdcDedup'
)
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_AuditLogs_CdcDedup
        ON dbo.AuditLogs (EntityName ASC, CdcLsn ASC, CdcSeqVal ASC)
        WHERE CdcLsn IS NOT NULL AND CdcSeqVal IS NOT NULL;
END;

IF OBJECT_ID(N'dbo.AuditSyncCheckpoints', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.AuditSyncCheckpoints (
        CaptureInstance NVARCHAR(128) NOT NULL CONSTRAINT PK_AuditSyncCheckpoints PRIMARY KEY CLUSTERED,
        EntityName      NVARCHAR(64)  NOT NULL,
        LastLsn         BINARY(10)    NOT NULL,
        LastSeqVal      BINARY(10)    NOT NULL,
        TotalEvents     BIGINT        NOT NULL CONSTRAINT DF_AuditSyncCheckpoints_TotalEvents DEFAULT (0),
        UpdatedAtUtc    DATETIME2(3)  NOT NULL CONSTRAINT DF_AuditSyncCheckpoints_UpdatedAtUtc DEFAULT (SYSUTCDATETIME())
    );
END;

IF NOT EXISTS (SELECT 1 FROM cdc.change_tables WHERE source_object_id = OBJECT_ID(N'dbo.Application'))
BEGIN
    EXEC sys.sp_cdc_enable_table
        @source_schema = N'dbo',
        @source_name = N'Application',
        @role_name = NULL,
        @supports_net_changes = 0;
END;

IF NOT EXISTS (SELECT 1 FROM cdc.change_tables WHERE source_object_id = OBJECT_ID(N'dbo.BILLING_DETAILS'))
BEGIN
    EXEC sys.sp_cdc_enable_table
        @source_schema = N'dbo',
        @source_name = N'BILLING_DETAILS',
        @role_name = NULL,
        @supports_net_changes = 0;
END;

IF NOT EXISTS (SELECT 1 FROM cdc.change_tables WHERE source_object_id = OBJECT_ID(N'dbo.Payments'))
BEGIN
    EXEC sys.sp_cdc_enable_table
        @source_schema = N'dbo',
        @source_name = N'Payments',
        @role_name = NULL,
        @supports_net_changes = 0;
END;

IF NOT EXISTS (SELECT 1 FROM cdc.change_tables WHERE source_object_id = OBJECT_ID(N'dbo.Invoices'))
BEGIN
    EXEC sys.sp_cdc_enable_table
        @source_schema = N'dbo',
        @source_name = N'Invoices',
        @role_name = NULL,
        @supports_net_changes = 0;
END;

IF NOT EXISTS (SELECT 1 FROM cdc.change_tables WHERE source_object_id = OBJECT_ID(N'dbo.Discounts'))
BEGIN
    EXEC sys.sp_cdc_enable_table
        @source_schema = N'dbo',
        @source_name = N'Discounts',
        @role_name = NULL,
        @supports_net_changes = 0;
END;

IF NOT EXISTS (SELECT 1 FROM cdc.change_tables WHERE source_object_id = OBJECT_ID(N'dbo.Status'))
BEGIN
    EXEC sys.sp_cdc_enable_table
        @source_schema = N'dbo',
        @source_name = N'Status',
        @role_name = NULL,
        @supports_net_changes = 0;
END;
