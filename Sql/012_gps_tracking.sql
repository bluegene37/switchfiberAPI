-- SwitchFiber Technician GPS Tracking (Hot / Warm / Cold architecture, zero SQL triggers, zero CDC)
-- Compatible with Azure SQL (SWITCH_Staging / SWITCH_Prod) and SwitchReadApi v2.

IF OBJECT_ID(N'dbo.TechLiveLocation', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.TechLiveLocation (
        UserId            INT           NOT NULL CONSTRAINT PK_TechLiveLocation PRIMARY KEY CLUSTERED CONSTRAINT FK_TechLiveLocation_User FOREIGN KEY REFERENCES dbo.[User](id),
        TeamId            INT           NULL,
        Latitude          DECIMAL(9,6)  NOT NULL,
        Longitude         DECIMAL(9,6)  NOT NULL,
        AccuracyMeters    SMALLINT      NULL,
        SpeedKmh          DECIMAL(5,1)  NULL,
        HeadingDeg        SMALLINT      NULL,
        BatteryPct        TINYINT       NULL,
        Flags             TINYINT       NOT NULL CONSTRAINT DF_TechLiveLocation_Flags DEFAULT (0),
        ActivityState     VARCHAR(16)   NOT NULL CONSTRAINT DF_TechLiveLocation_ActivityState DEFAULT ('IDLE') CONSTRAINT CK_TechLiveLocation_ActivityState CHECK (ActivityState IN ('MOVING', 'IDLE', 'ON_SITE', 'OFF_DUTY')),
        ActiveEntityType  VARCHAR(20)   NULL,
        ActiveEntityId    INT           NULL,
        ActiveWorkClockId BIGINT        NULL,
        RecordedAtUtc     DATETIME2(0)  NOT NULL,
        ReceivedAtUtc     DATETIME2(0)  NOT NULL CONSTRAINT DF_TechLiveLocation_ReceivedAtUtc DEFAULT (SYSUTCDATETIME())
    );
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.TechLiveLocation') AND name = N'IX_TechLiveLocation_Team_Recorded'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_TechLiveLocation_Team_Recorded
        ON dbo.TechLiveLocation (TeamId ASC, RecordedAtUtc DESC);
END;

IF OBJECT_ID(N'dbo.TechGpsPings', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.TechGpsPings (
        UserId             INT          NOT NULL,
        RecordedAtUtc      DATETIME2(0) NOT NULL,
        Id                 BIGINT       IDENTITY(1,1) NOT NULL,
        Latitude           DECIMAL(9,6) NOT NULL,
        Longitude          DECIMAL(9,6) NOT NULL,
        AccuracyMeters     SMALLINT     NULL,
        SpeedKmh           DECIMAL(5,1) NULL,
        HeadingDeg         SMALLINT     NULL,
        BatteryPct         TINYINT      NULL,
        Flags              TINYINT      NOT NULL CONSTRAINT DF_TechGpsPings_Flags DEFAULT (0),
        TeamId             INT          NULL,
        WorkClockSessionId BIGINT       NULL,
        EntityType         TINYINT      NULL,
        EntityId           INT          NULL,
        CONSTRAINT PK_TechGpsPings PRIMARY KEY CLUSTERED (UserId ASC, RecordedAtUtc ASC, Id ASC) WITH (DATA_COMPRESSION = PAGE)
    );
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.TechGpsPings') AND name = N'UX_TechGpsPings_User_Recorded'
)
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_TechGpsPings_User_Recorded
        ON dbo.TechGpsPings (UserId ASC, RecordedAtUtc ASC)
        WITH (IGNORE_DUP_KEY = ON, DATA_COMPRESSION = PAGE);
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.TechGpsPings') AND name = N'IX_TechGpsPings_RecordedAt'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_TechGpsPings_RecordedAt
        ON dbo.TechGpsPings (RecordedAtUtc ASC)
        WITH (DATA_COMPRESSION = PAGE);
END;

IF OBJECT_ID(N'dbo.TechGpsDailyRoutes', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.TechGpsDailyRoutes (
        RouteDate        DATE          NOT NULL,
        UserId           INT           NOT NULL,
        TeamId           INT           NULL,
        TotalDistanceKm  DECIMAL(8,2)  NOT NULL CONSTRAINT DF_TechGpsDailyRoutes_Distance DEFAULT (0),
        MovingMinutes    SMALLINT      NOT NULL CONSTRAINT DF_TechGpsDailyRoutes_Moving DEFAULT (0),
        IdleMinutes      SMALLINT      NOT NULL CONSTRAINT DF_TechGpsDailyRoutes_Idle DEFAULT (0),
        StopsCount       SMALLINT      NOT NULL CONSTRAINT DF_TechGpsDailyRoutes_Stops DEFAULT (0),
        RawPingCount     INT           NOT NULL CONSTRAINT DF_TechGpsDailyRoutes_Pings DEFAULT (0),
        MockFlaggedCount INT           NOT NULL CONSTRAINT DF_TechGpsDailyRoutes_Mock DEFAULT (0),
        EncodedPolyline  NVARCHAR(MAX) NULL,
        StopsJson        NVARCHAR(MAX) NULL,
        FirstPingAtUtc   DATETIME2(0)  NULL,
        LastPingAtUtc    DATETIME2(0)  NULL,
        ComputedAtUtc    DATETIME2(3)  NOT NULL CONSTRAINT DF_TechGpsDailyRoutes_Computed DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT PK_TechGpsDailyRoutes PRIMARY KEY CLUSTERED (RouteDate DESC, UserId ASC) WITH (DATA_COMPRESSION = PAGE)
    );
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.TechGpsDailyRoutes') AND name = N'IX_TechGpsDailyRoutes_User_Date'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_TechGpsDailyRoutes_User_Date
        ON dbo.TechGpsDailyRoutes (UserId ASC, RouteDate DESC);
END;

IF OBJECT_ID(N'dbo.TechGpsConfig', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.TechGpsConfig (
        Id                         TINYINT       NOT NULL CONSTRAINT PK_TechGpsConfig PRIMARY KEY CLUSTERED CONSTRAINT CK_TechGpsConfig_Singleton CHECK (Id = 1),
        TrackingEnabled            BIT           NOT NULL CONSTRAINT DF_TechGpsConfig_Enabled DEFAULT (1),
        ShiftOnly                  BIT           NOT NULL CONSTRAINT DF_TechGpsConfig_ShiftOnly DEFAULT (1),
        MovingIntervalSeconds      INT           NOT NULL CONSTRAINT DF_TechGpsConfig_MovingInt DEFAULT (20),
        MinDistanceMeters          INT           NOT NULL CONSTRAINT DF_TechGpsConfig_MinDist DEFAULT (35),
        StationaryHeartbeatSeconds INT           NOT NULL CONSTRAINT DF_TechGpsConfig_Heartbeat DEFAULT (240),
        MaxAccuracyMeters          INT           NOT NULL CONSTRAINT DF_TechGpsConfig_MaxAcc DEFAULT (100),
        RawRetentionDays           INT           NOT NULL CONSTRAINT DF_TechGpsConfig_Retention DEFAULT (60),
        LiveStaleMinutes           INT           NOT NULL CONSTRAINT DF_TechGpsConfig_Stale DEFAULT (5),
        MaxBatchSize               INT           NOT NULL CONSTRAINT DF_TechGpsConfig_Batch DEFAULT (250),
        UpdatedBy                  NVARCHAR(150) NULL,
        UpdatedAtUtc               DATETIME2(3)  NOT NULL CONSTRAINT DF_TechGpsConfig_UpdatedAt DEFAULT (SYSUTCDATETIME())
    );
END;

IF NOT EXISTS (SELECT 1 FROM dbo.TechGpsConfig WHERE Id = 1)
BEGIN
    INSERT INTO dbo.TechGpsConfig (
        Id, TrackingEnabled, ShiftOnly, MovingIntervalSeconds, MinDistanceMeters,
        StationaryHeartbeatSeconds, MaxAccuracyMeters, RawRetentionDays, LiveStaleMinutes, MaxBatchSize, UpdatedBy
    )
    VALUES (1, 1, 1, 20, 35, 240, 100, 60, 5, 250, N'migration');
END;
