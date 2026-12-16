-- SwitchFiber Integration Settings, Encrypted Secrets, and Health Checks (zero SQL triggers)
-- Compatible with Azure SQL (SWITCH_Staging / SWITCH_Prod) and SwitchReadApi v2.

IF OBJECT_ID(N'dbo.IntegrationSettings', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.IntegrationSettings (
        Id              INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_IntegrationSettings PRIMARY KEY CLUSTERED,
        EnvironmentName VARCHAR(30)       NOT NULL CONSTRAINT CK_IntegrationSettings_Env CHECK (EnvironmentName IN ('Development', 'Staging', 'Production')),
        Category        VARCHAR(30)       NOT NULL CONSTRAINT CK_IntegrationSettings_Category CHECK (Category IN ('EMAIL', 'SMS')),
        Provider        VARCHAR(40)       NOT NULL,
        SettingKey      VARCHAR(80)       NOT NULL,
        SettingValue    NVARCHAR(2000)    NULL,
        ValueType       VARCHAR(20)       NOT NULL CONSTRAINT DF_IntegrationSettings_ValueType DEFAULT ('STRING') CONSTRAINT CK_IntegrationSettings_ValueType CHECK (ValueType IN ('STRING', 'BOOL', 'INT', 'EMAIL', 'EMAIL_LIST', 'URL')),
        UpdatedByEmail  NVARCHAR(150)     NULL,
        UpdatedByName   NVARCHAR(150)     NULL,
        UpdatedAtUtc    DATETIME2(3)      NOT NULL CONSTRAINT DF_IntegrationSettings_UpdatedAtUtc DEFAULT (SYSUTCDATETIME())
    );
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.IntegrationSettings') AND name = N'UX_IntegrationSettings_Env_Cat_Prov_Key'
)
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_IntegrationSettings_Env_Cat_Prov_Key
        ON dbo.IntegrationSettings (EnvironmentName ASC, Category ASC, Provider ASC, SettingKey ASC);
END;

IF OBJECT_ID(N'dbo.IntegrationSecrets', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.IntegrationSecrets (
        Id              INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_IntegrationSecrets PRIMARY KEY CLUSTERED,
        EnvironmentName VARCHAR(30)       NOT NULL CONSTRAINT CK_IntegrationSecrets_Env CHECK (EnvironmentName IN ('Development', 'Staging', 'Production')),
        Category        VARCHAR(30)       NOT NULL CONSTRAINT CK_IntegrationSecrets_Category CHECK (Category IN ('EMAIL', 'SMS')),
        Provider        VARCHAR(40)       NOT NULL,
        SecretKey       VARCHAR(80)       NOT NULL,
        Ciphertext      VARBINARY(MAX)    NOT NULL,
        Nonce           VARBINARY(12)     NOT NULL,
        AuthTag         VARBINARY(16)     NOT NULL,
        KeyVersion      INT               NOT NULL CONSTRAINT DF_IntegrationSecrets_KeyVersion DEFAULT (1),
        MaskedHint      NVARCHAR(64)      NOT NULL,
        UpdatedByEmail  NVARCHAR(150)     NULL,
        UpdatedByName   NVARCHAR(150)     NULL,
        UpdatedAtUtc    DATETIME2(3)      NOT NULL CONSTRAINT DF_IntegrationSecrets_UpdatedAtUtc DEFAULT (SYSUTCDATETIME())
    );
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.IntegrationSecrets') AND name = N'UX_IntegrationSecrets_Env_Cat_Prov_Key'
)
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_IntegrationSecrets_Env_Cat_Prov_Key
        ON dbo.IntegrationSecrets (EnvironmentName ASC, Category ASC, Provider ASC, SecretKey ASC);
END;

IF OBJECT_ID(N'dbo.IntegrationHealthChecks', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.IntegrationHealthChecks (
        Id              INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_IntegrationHealthChecks PRIMARY KEY CLUSTERED,
        EnvironmentName VARCHAR(30)       NOT NULL CONSTRAINT CK_IntegrationHealthChecks_Env CHECK (EnvironmentName IN ('Development', 'Staging', 'Production')),
        Category        VARCHAR(30)       NOT NULL CONSTRAINT CK_IntegrationHealthChecks_Category CHECK (Category IN ('EMAIL', 'SMS')),
        Provider        VARCHAR(40)       NOT NULL,
        Status          VARCHAR(24)       NOT NULL CONSTRAINT CK_IntegrationHealthChecks_Status CHECK (Status IN ('WORKING', 'FAILED', 'NOT_CONFIGURED', 'KEY_ERROR')),
        Message         NVARCHAR(500)     NULL,
        LatencyMs       INT               NULL,
        TestedByEmail   NVARCHAR(150)     NULL,
        TestedAtUtc     DATETIME2(3)      NOT NULL CONSTRAINT DF_IntegrationHealthChecks_TestedAtUtc DEFAULT (SYSUTCDATETIME())
    );
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.IntegrationHealthChecks') AND name = N'UX_IntegrationHealthChecks_Env_Cat_Prov'
)
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_IntegrationHealthChecks_Env_Cat_Prov
        ON dbo.IntegrationHealthChecks (EnvironmentName ASC, Category ASC, Provider ASC);
END;
