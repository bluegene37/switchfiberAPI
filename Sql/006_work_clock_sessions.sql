-- Work Clock Sessions for JobOrders and ServiceOrders (zero SQL triggers)
-- Tracks per-user, per-order clock-in/clock-out sessions with full history and offline idempotency.

IF OBJECT_ID(N'dbo.WorkClockSessions', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.WorkClockSessions (
        Id              BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_WorkClockSessions PRIMARY KEY CLUSTERED,
        SessionUid      NVARCHAR(64)         NOT NULL CONSTRAINT DF_WorkClockSessions_SessionUid DEFAULT (CONVERT(NVARCHAR(36), NEWID())),
        EntityType      VARCHAR(20)          NOT NULL CONSTRAINT CK_WorkClockSessions_EntityType CHECK (EntityType IN ('JOB_ORDER', 'SERVICE_ORDER')),
        EntityId        INT                  NOT NULL,
        UserId          INT                  NOT NULL CONSTRAINT FK_WorkClockSessions_User FOREIGN KEY REFERENCES dbo.[User](id),
        Status          VARCHAR(20)          NOT NULL CONSTRAINT DF_WorkClockSessions_Status DEFAULT ('RUNNING') CONSTRAINT CK_WorkClockSessions_Status CHECK (Status IN ('RUNNING', 'COMPLETED', 'CANCELLED')),
        StartedAtUtc    DATETIME2(3)         NOT NULL CONSTRAINT DF_WorkClockSessions_StartedAtUtc DEFAULT (SYSUTCDATETIME()),
        StoppedAtUtc    DATETIME2(3)         NULL,
        DurationSeconds INT                  NULL CONSTRAINT CK_WorkClockSessions_DurationNonNeg CHECK (DurationSeconds IS NULL OR DurationSeconds >= 0),
        StartNotes      NVARCHAR(500)        NULL,
        StopNotes       NVARCHAR(500)        NULL,
        PauseReason     NVARCHAR(100)        NULL,
        Source          VARCHAR(40)          NOT NULL CONSTRAINT DF_WorkClockSessions_Source DEFAULT ('API_V2'),
        CreatedAtUtc    DATETIME2(3)         NOT NULL CONSTRAINT DF_WorkClockSessions_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
        ModifiedAtUtc   DATETIME2(3)         NOT NULL CONSTRAINT DF_WorkClockSessions_ModifiedAtUtc DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT CK_WorkClockSessions_StateConsistency CHECK (
            (Status = 'RUNNING' AND StoppedAtUtc IS NULL)
            OR (Status IN ('COMPLETED', 'CANCELLED') AND StoppedAtUtc IS NOT NULL)
        )
    );
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.WorkClockSessions') AND name = N'UX_WorkClockSessions_SessionUid'
)
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_WorkClockSessions_SessionUid
        ON dbo.WorkClockSessions (SessionUid ASC);
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.WorkClockSessions') AND name = N'UX_WorkClockSessions_Active_User_Order'
)
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_WorkClockSessions_Active_User_Order
        ON dbo.WorkClockSessions (EntityType ASC, EntityId ASC, UserId ASC)
        WHERE Status = 'RUNNING';
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.WorkClockSessions') AND name = N'IX_WorkClockSessions_Entity_Started'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_WorkClockSessions_Entity_Started
        ON dbo.WorkClockSessions (EntityType ASC, EntityId ASC, StartedAtUtc DESC, Id DESC)
        INCLUDE (SessionUid, UserId, Status, StoppedAtUtc, DurationSeconds, StartNotes, StopNotes, PauseReason);
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.WorkClockSessions') AND name = N'IX_WorkClockSessions_User_Started'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_WorkClockSessions_User_Started
        ON dbo.WorkClockSessions (UserId ASC, Status ASC, StartedAtUtc DESC, Id DESC)
        INCLUDE (SessionUid, EntityType, EntityId, StoppedAtUtc, DurationSeconds, PauseReason);
END;

IF NOT EXISTS (SELECT 1 FROM cdc.change_tables WHERE capture_instance = N'dbo_WorkClockSessions')
BEGIN
    EXEC sys.sp_cdc_enable_table
        @source_schema = N'dbo',
        @source_name = N'WorkClockSessions',
        @role_name = N'cdc_reader',
        @supports_net_changes = 0,
        @capture_instance = N'dbo_WorkClockSessions';
END;
