-- SwitchFiber Password Lifecycle v2 (zero SQL triggers)
-- Compatible with Azure SQL (SWITCH_Staging / SWITCH_Prod) and SwitchReadApi v2.

IF OBJECT_ID(N'dbo.UserPasswordResetTokens', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.UserPasswordResetTokens (
        Id                BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_UserPasswordResetTokens PRIMARY KEY CLUSTERED,
        UserId            INT                  NOT NULL CONSTRAINT FK_UserPasswordResetTokens_User FOREIGN KEY REFERENCES dbo.[User](id) ON DELETE CASCADE,
        TokenHash         VARBINARY(32)        NOT NULL,
        Purpose           VARCHAR(30)          NOT NULL CONSTRAINT DF_UserPasswordResetTokens_Purpose DEFAULT ('FORGOT_PASSWORD') CONSTRAINT CK_UserPasswordResetTokens_Purpose CHECK (Purpose IN ('FORGOT_PASSWORD', 'ADMIN_RESET', 'NEW_ACCOUNT_SETUP')),
        RecipientEmail    NVARCHAR(255)        NOT NULL,
        RequestedByUserId INT                  NULL,
        RequestedByEmail  NVARCHAR(150)        NULL,
        RequestIp         VARCHAR(45)          NULL,
        UserAgent         NVARCHAR(300)        NULL,
        CreatedAtUtc      DATETIME2(3)         NOT NULL CONSTRAINT DF_UserPasswordResetTokens_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
        ExpiresAtUtc      DATETIME2(3)         NOT NULL,
        UsedAtUtc         DATETIME2(3)         NULL,
        UsedIp            VARCHAR(45)          NULL,
        RevokedAtUtc      DATETIME2(3)         NULL,
        RevokedReason     VARCHAR(50)          NULL
    );
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.UserPasswordResetTokens') AND name = N'UX_UserPasswordResetTokens_TokenHash'
)
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_UserPasswordResetTokens_TokenHash
        ON dbo.UserPasswordResetTokens (TokenHash ASC);
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.UserPasswordResetTokens') AND name = N'IX_UserPasswordResetTokens_UserId_Active'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_UserPasswordResetTokens_UserId_Active
        ON dbo.UserPasswordResetTokens (UserId ASC, CreatedAtUtc DESC)
        WHERE UsedAtUtc IS NULL AND RevokedAtUtc IS NULL;
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.UserPasswordResetTokens') AND name = N'IX_UserPasswordResetTokens_ExpiresAt'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_UserPasswordResetTokens_ExpiresAt
        ON dbo.UserPasswordResetTokens (ExpiresAtUtc ASC);
END;

IF OBJECT_ID(N'dbo.UserPasswordSecurity', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.UserPasswordSecurity (
        UserId                  INT           NOT NULL CONSTRAINT PK_UserPasswordSecurity PRIMARY KEY CLUSTERED CONSTRAINT FK_UserPasswordSecurity_User FOREIGN KEY REFERENCES dbo.[User](id) ON DELETE CASCADE,
        MustChangePassword      BIT           NOT NULL CONSTRAINT DF_UserPasswordSecurity_MustChangePassword DEFAULT (0),
        PasswordChangedAtUtc    DATETIME2(3)  NULL,
        PasswordChangedBy       NVARCHAR(150) NULL,
        LastResetRequestedAtUtc DATETIME2(3)  NULL,
        UpdatedAtUtc            DATETIME2(3)  NOT NULL CONSTRAINT DF_UserPasswordSecurity_UpdatedAtUtc DEFAULT (SYSUTCDATETIME())
    );
END;
