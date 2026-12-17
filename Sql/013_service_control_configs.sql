-- SwitchFiber API Services & Background Worker Control Registry (zero SQL triggers, zero CDC)
-- Compatible with Azure SQL (SWITCH_Staging / SWITCH_Prod) and SwitchReadApi v2.

IF OBJECT_ID(N'dbo.ServiceControlConfigs', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ServiceControlConfigs (
        Id                     INT           IDENTITY(1,1) NOT NULL CONSTRAINT PK_ServiceControlConfigs PRIMARY KEY CLUSTERED,
        EnvironmentName        VARCHAR(30)   NOT NULL,
        ServiceKey             VARCHAR(64)   NOT NULL,
        DisplayName            NVARCHAR(120) NOT NULL,
        Category               VARCHAR(40)   NOT NULL,
        RuntimeKind            VARCHAR(40)   NOT NULL,
        WindowsServiceName     NVARCHAR(120) NULL,
        HostConfigPath         NVARCHAR(300) NULL,
        Description            NVARCHAR(400) NULL,
        IsEnabled              BIT           NOT NULL CONSTRAINT DF_ServiceControlConfigs_IsEnabled DEFAULT (1),
        DesiredState           VARCHAR(20)   NOT NULL CONSTRAINT DF_ServiceControlConfigs_DesiredState DEFAULT ('RUNNING') CONSTRAINT CK_ServiceControlConfigs_DesiredState CHECK (DesiredState IN ('RUNNING', 'PAUSED', 'STOPPED')),
        PollingIntervalSeconds INT           NULL,
        ScheduleDayOfMonth     TINYINT       NULL,
        ConfigJson             NVARCHAR(MAX) NULL,
        RunNowRequestedUtc     DATETIME2(3)  NULL,
        RestartRequestedUtc    DATETIME2(3)  NULL,
        LastHeartbeatUtc       DATETIME2(3)  NULL,
        LastRunStatus          VARCHAR(30)   NULL,
        LastRunMessage         NVARCHAR(500) NULL,
        UpdatedBy              NVARCHAR(150) NULL,
        UpdatedAtUtc           DATETIME2(3)  NOT NULL CONSTRAINT DF_ServiceControlConfigs_UpdatedAtUtc DEFAULT (SYSUTCDATETIME())
    );
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.ServiceControlConfigs') AND name = N'UX_ServiceControlConfigs_Env_Key'
)
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_ServiceControlConfigs_Env_Key
        ON dbo.ServiceControlConfigs (EnvironmentName ASC, ServiceKey ASC);
END;

;WITH SeedBase (
    ServiceKey,
    DisplayName,
    Category,
    RuntimeKind,
    WindowsServiceName,
    HostConfigPath,
    Description,
    IsEnabled,
    DesiredState,
    PollingIntervalSeconds,
    ScheduleDayOfMonth,
    ConfigJson
) AS (
    SELECT
        'cdc-audit-collector',
        N'CDC Audit Collector',
        'IN_PROCESS_WORKER',
        'IN_PROCESS',
        NULL,
        NULL,
        N'Polls Azure SQL Change Data Capture (CDC) tables and materializes compact field diffs into dbo.AuditLogs.',
        CAST(1 AS BIT),
        'RUNNING',
        15,
        NULL,
        N'{"batchSize":200,"retentionCleanup":false}'
    UNION ALL
    SELECT
        'gps-rollup-service',
        N'GPS Daily Rollup & Pruner',
        'IN_PROCESS_WORKER',
        'IN_PROCESS',
        NULL,
        NULL,
        N'Rolls up raw dbo.TechGpsPings into compressed dbo.TechGpsDailyRoutes polylines and prunes expired GPS history.',
        CAST(1 AS BIT),
        'RUNNING',
        3600,
        NULL,
        N'{"rollupLookbackDays":2,"simplifyMaxPoints":1500}'
    UNION ALL
    SELECT
        'integration-config-store',
        N'Integration Config Store',
        'IN_PROCESS_WORKER',
        'IN_PROCESS',
        NULL,
        NULL,
        N'Caches DB-backed Email and SMS provider settings and decrypted runtime credentials inside SwitchReadApi.',
        CAST(1 AS BIT),
        'RUNNING',
        30,
        NULL,
        N'{"cacheTtlSeconds":30}'
    UNION ALL
    SELECT
        'switch-billing',
        N'Switch Billing Invoice Service',
        'BACKGROUND_WORKER',
        'WINDOWS_SERVICE',
        N'SwitchBillingService',
        N'C:\SwitchInvoicing\appsettings.json',
        N'Generates monthly subscriber invoices (INV-YYYYMMDD-AccountNo) from active BillingDetails, Plans, and Discounts.',
        CAST(0 AS BIT),
        'STOPPED',
        60,
        CAST(16 AS TINYINT),
        N'{"dayExecution":16,"graceDays":7,"batchMode":"daily"}'
    UNION ALL
    SELECT
        'switch-connect-disconnect',
        N'Switch Connect / Disconnect Service',
        'BACKGROUND_WORKER',
        'WINDOWS_SERVICE',
        NULL,
        NULL,
        N'Evaluates overdue invoices on the configured billing day and syncs MikroTik RADIUS Disconnect / Reconnect states.',
        CAST(0 AS BIT),
        'STOPPED',
        30,
        CAST(7 AS TINYINT),
        N'{"dayExecution":7,"balanceThresholdPhp":100,"disconnectGroup":"Disconnected","reconnectGroup":"SwitchLite"}'
    UNION ALL
    SELECT
        'switch-send-email',
        N'Switch Statement Email Service',
        'BACKGROUND_WORKER',
        'WINDOWS_SERVICE',
        NULL,
        N'C:\Services\appsettings.json',
        N'Sends Statement of Account (SOA) balance reminder emails and processes incoming Excel statement batches.',
        CAST(0 AS BIT),
        'STOPPED',
        30,
        NULL,
        N'{"excelFilePattern":"*.xlsx","archiveProcessedFiles":true,"provider":"Resend"}'
    UNION ALL
    SELECT
        'switch-soa',
        N'Switch SOA Report Service',
        'BACKGROUND_WORKER',
        'WINDOWS_SERVICE',
        NULL,
        NULL,
        N'Polls unpaid invoices and renders Statement of Account PDFs via SQL Server Reporting Services (SSRS).',
        CAST(0 AS BIT),
        'STOPPED',
        60,
        NULL,
        N'{"reportFormat":"PDF","reportPath":"/SOAReport","reportName":"SOAReport"}'
    UNION ALL
    SELECT
        'switch-microtic-status',
        N'MikroTik RADIUS Status Sync Service',
        'BACKGROUND_WORKER',
        'WINDOWS_SERVICE',
        NULL,
        NULL,
        N'Polls MikroTik User Manager REST API for subscriber users and active sessions and syncs RadiusUser / RadiusSessions.',
        CAST(0 AS BIT),
        'STOPPED',
        10,
        NULL,
        N'{"syncSessions":true,"syncRadiusUsers":true}'
),
SeedEnvs (EnvironmentName) AS (
    SELECT 'Staging'
    UNION ALL
    SELECT 'Production'
)
INSERT INTO dbo.ServiceControlConfigs (
    EnvironmentName, ServiceKey, DisplayName, Category, RuntimeKind, WindowsServiceName,
    HostConfigPath, Description, IsEnabled, DesiredState, PollingIntervalSeconds,
    ScheduleDayOfMonth, ConfigJson, UpdatedBy
)
SELECT
    e.EnvironmentName,
    b.ServiceKey,
    b.DisplayName,
    b.Category,
    b.RuntimeKind,
    b.WindowsServiceName,
    b.HostConfigPath,
    b.Description,
    b.IsEnabled,
    b.DesiredState,
    b.PollingIntervalSeconds,
    b.ScheduleDayOfMonth,
    b.ConfigJson,
    N'migration'
FROM SeedBase b
CROSS JOIN SeedEnvs e
WHERE NOT EXISTS (
    SELECT 1
    FROM dbo.ServiceControlConfigs t
    WHERE t.EnvironmentName = e.EnvironmentName
      AND t.ServiceKey = b.ServiceKey
);
