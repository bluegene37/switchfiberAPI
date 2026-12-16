-- SwitchFiber Transactional & Manual Email History Logs (zero SQL triggers)
-- Compatible with Azure SQL (SWITCH_Staging / SWITCH_Prod) and SwitchReadApi v2.

IF OBJECT_ID(N'dbo.EmailLogs', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.EmailLogs (
        Id                 BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_EmailLogs PRIMARY KEY CLUSTERED,
        EntityType         VARCHAR(30)          NOT NULL CONSTRAINT CK_EmailLogs_EntityType CHECK (EntityType IN ('SUBSCRIBER', 'JOB_ORDER', 'SERVICE_ORDER', 'GENERAL')),
        EntityId           NVARCHAR(64)         NULL,
        AccountNumber      NVARCHAR(64)         NULL,
        JobOrderId         INT                  NULL,
        Category           VARCHAR(40)          NOT NULL CONSTRAINT DF_EmailLogs_Category DEFAULT ('CUSTOMER'),
        RecipientName      NVARCHAR(200)        NULL,
        RecipientEmail     NVARCHAR(255)        NOT NULL,
        EffectiveRecipient NVARCHAR(500)        NULL,
        IsRedirected       BIT                  NOT NULL CONSTRAINT DF_EmailLogs_IsRedirected DEFAULT (0),
        FromEmail          NVARCHAR(255)        NULL,
        Subject            NVARCHAR(300)        NOT NULL,
        BodyPreview        NVARCHAR(1000)       NULL,
        BodyText           NVARCHAR(MAX)        NULL,
        AttachmentName     NVARCHAR(255)        NULL,
        Provider           VARCHAR(30)          NOT NULL CONSTRAINT DF_EmailLogs_Provider DEFAULT ('Smtp'),
        ProviderMessageId  NVARCHAR(200)        NULL,
        Status             VARCHAR(20)          NOT NULL CONSTRAINT CK_EmailLogs_Status CHECK (Status IN ('SENT', 'FAILED', 'SKIPPED')),
        ErrorMessage       NVARCHAR(500)        NULL,
        TriggerMode        VARCHAR(20)          NOT NULL CONSTRAINT DF_EmailLogs_TriggerMode DEFAULT ('MANUAL'),
        SentByEmail        NVARCHAR(150)        NULL,
        SentByName         NVARCHAR(150)        NULL,
        [Source]           VARCHAR(40)          NOT NULL CONSTRAINT DF_EmailLogs_Source DEFAULT ('API_V2'),
        ClientIp           VARCHAR(45)          NULL,
        SentAtUtc          DATETIME2(3)         NOT NULL CONSTRAINT DF_EmailLogs_SentAtUtc DEFAULT (SYSUTCDATETIME())
    );
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.EmailLogs') AND name = N'IX_EmailLogs_Account_SentAt'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_EmailLogs_Account_SentAt
        ON dbo.EmailLogs (AccountNumber ASC, SentAtUtc DESC, Id DESC)
        INCLUDE (EntityType, EntityId, JobOrderId, Category, RecipientEmail, EffectiveRecipient, IsRedirected, Subject, AttachmentName, Status, Provider, TriggerMode, SentByEmail)
        WHERE AccountNumber IS NOT NULL;
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.EmailLogs') AND name = N'IX_EmailLogs_Entity_SentAt'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_EmailLogs_Entity_SentAt
        ON dbo.EmailLogs (EntityType ASC, EntityId ASC, SentAtUtc DESC, Id DESC)
        INCLUDE (AccountNumber, JobOrderId, Category, RecipientEmail, EffectiveRecipient, IsRedirected, Subject, AttachmentName, Status, Provider, TriggerMode, SentByEmail);
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.EmailLogs') AND name = N'IX_EmailLogs_JobOrder_SentAt'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_EmailLogs_JobOrder_SentAt
        ON dbo.EmailLogs (JobOrderId ASC, SentAtUtc DESC, Id DESC)
        INCLUDE (EntityType, EntityId, AccountNumber, Category, RecipientEmail, EffectiveRecipient, IsRedirected, Subject, AttachmentName, Status, Provider, TriggerMode, SentByEmail)
        WHERE JobOrderId IS NOT NULL;
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.EmailLogs') AND name = N'IX_EmailLogs_Recipient_SentAt'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_EmailLogs_Recipient_SentAt
        ON dbo.EmailLogs (RecipientEmail ASC, SentAtUtc DESC, Id DESC)
        INCLUDE (EntityType, EntityId, AccountNumber, JobOrderId, Category, Status, Provider, Subject);
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.EmailLogs') AND name = N'IX_EmailLogs_SentAt'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_EmailLogs_SentAt
        ON dbo.EmailLogs (SentAtUtc DESC, Id DESC)
        INCLUDE (EntityType, EntityId, AccountNumber, JobOrderId, Category, RecipientEmail, Status, Provider, TriggerMode);
END;
