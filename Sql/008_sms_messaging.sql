-- SwitchFiber SMS Messaging: reusable templates + outbound SMS audit logs (zero SQL triggers)
-- Compatible with Azure SQL (SWITCH_Staging / SWITCH_Prod) and SwitchReadApi v2.

IF OBJECT_ID(N'dbo.SmsTemplates', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.SmsTemplates (
        Id                 INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_SmsTemplates PRIMARY KEY CLUSTERED,
        Code               NVARCHAR(64)      NOT NULL,
        Name               NVARCHAR(120)     NOT NULL,
        Scope              VARCHAR(30)       NOT NULL CONSTRAINT CK_SmsTemplates_Scope CHECK (Scope IN ('SERVICE_ORDER', 'SUBSCRIBER', 'GENERAL')),
        MatchVisitStatus   NVARCHAR(60)      NULL,
        MatchSupportStatus NVARCHAR(60)      NULL,
        MatchConcern       NVARCHAR(120)     NULL,
        BodyTemplate       NVARCHAR(1000)    NOT NULL,
        Description        NVARCHAR(300)     NULL,
        IsActive           BIT               NOT NULL CONSTRAINT DF_SmsTemplates_IsActive DEFAULT (1),
        IsDefault          BIT               NOT NULL CONSTRAINT DF_SmsTemplates_IsDefault DEFAULT (0),
        SortOrder          INT               NOT NULL CONSTRAINT DF_SmsTemplates_SortOrder DEFAULT (100),
        CreatedBy          NVARCHAR(150)     NULL,
        CreatedAtUtc       DATETIME2(3)      NOT NULL CONSTRAINT DF_SmsTemplates_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
        ModifiedBy         NVARCHAR(150)     NULL,
        ModifiedAtUtc      DATETIME2(3)      NOT NULL CONSTRAINT DF_SmsTemplates_ModifiedAtUtc DEFAULT (SYSUTCDATETIME())
    );
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.SmsTemplates') AND name = N'UX_SmsTemplates_Code'
)
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_SmsTemplates_Code
        ON dbo.SmsTemplates (Code ASC);
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.SmsTemplates') AND name = N'IX_SmsTemplates_Scope_Active_Sort'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_SmsTemplates_Scope_Active_Sort
        ON dbo.SmsTemplates (Scope ASC, IsActive DESC, SortOrder ASC, Id ASC)
        INCLUDE (Code, Name, MatchVisitStatus, MatchSupportStatus, MatchConcern, IsDefault);
END;

IF OBJECT_ID(N'dbo.SmsLogs', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.SmsLogs (
        Id                   BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_SmsLogs PRIMARY KEY CLUSTERED,
        EntityType           VARCHAR(30)          NOT NULL CONSTRAINT CK_SmsLogs_EntityType CHECK (EntityType IN ('SERVICE_ORDER', 'SUBSCRIBER', 'GENERAL')),
        EntityId             NVARCHAR(64)         NULL,
        AccountNumber        NVARCHAR(64)         NULL,
        RecipientName        NVARCHAR(200)        NULL,
        RecipientNumber      VARCHAR(20)          NOT NULL,
        EffectiveRecipient   VARCHAR(20)          NOT NULL,
        TemplateCode         NVARCHAR(64)         NULL,
        MessageBody          NVARCHAR(1600)       NOT NULL,
        Encoding             VARCHAR(16)          NOT NULL CONSTRAINT DF_SmsLogs_Encoding DEFAULT ('GSM7'),
        CharacterCount       INT                  NOT NULL CONSTRAINT DF_SmsLogs_CharacterCount DEFAULT (0),
        SegmentCount         INT                  NOT NULL CONSTRAINT DF_SmsLogs_SegmentCount DEFAULT (1),
        Provider             VARCHAR(30)          NOT NULL,
        SenderName           NVARCHAR(32)         NULL,
        ProviderMessageId    NVARCHAR(120)        NULL,
        Status               VARCHAR(30)          NOT NULL CONSTRAINT CK_SmsLogs_Status CHECK (Status IN ('DRY_RUN', 'QUEUED', 'SENT', 'DELIVERED', 'FAILED', 'REJECTED', 'EXPIRED')),
        ErrorMessage         NVARCHAR(500)        NULL,
        ProviderResponseJson NVARCHAR(2000)       NULL,
        SentByEmail          NVARCHAR(150)        NULL,
        SentByName           NVARCHAR(150)        NULL,
        Source               VARCHAR(40)          NOT NULL CONSTRAINT DF_SmsLogs_Source DEFAULT ('API_V2'),
        ClientIp             VARCHAR(45)          NULL,
        SentAtUtc            DATETIME2(3)         NOT NULL CONSTRAINT DF_SmsLogs_SentAtUtc DEFAULT (SYSUTCDATETIME()),
        DeliveryUpdatedAtUtc DATETIME2(3)         NULL
    );
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.SmsLogs') AND name = N'IX_SmsLogs_Entity_SentAt'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_SmsLogs_Entity_SentAt
        ON dbo.SmsLogs (EntityType ASC, EntityId ASC, SentAtUtc DESC, Id DESC)
        INCLUDE (AccountNumber, RecipientNumber, EffectiveRecipient, TemplateCode, Status, Provider, SegmentCount, SentByEmail);
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.SmsLogs') AND name = N'IX_SmsLogs_Account_SentAt'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_SmsLogs_Account_SentAt
        ON dbo.SmsLogs (AccountNumber ASC, SentAtUtc DESC, Id DESC)
        INCLUDE (EntityType, EntityId, RecipientNumber, TemplateCode, Status, Provider, SegmentCount, SentByEmail)
        WHERE AccountNumber IS NOT NULL;
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.SmsLogs') AND name = N'IX_SmsLogs_Recipient_SentAt'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_SmsLogs_Recipient_SentAt
        ON dbo.SmsLogs (RecipientNumber ASC, SentAtUtc DESC, Id DESC)
        INCLUDE (Status, Provider, MessageBody);
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.SmsLogs') AND name = N'IX_SmsLogs_ProviderMsgId'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_SmsLogs_ProviderMsgId
        ON dbo.SmsLogs (Provider ASC, ProviderMessageId ASC)
        WHERE ProviderMessageId IS NOT NULL;
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.SmsLogs') AND name = N'IX_SmsLogs_SentAt'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_SmsLogs_SentAt
        ON dbo.SmsLogs (SentAtUtc DESC, Id DESC)
        INCLUDE (EntityType, EntityId, AccountNumber, RecipientNumber, Status, Provider, SegmentCount);
END;

;WITH SeedRows (
    Code,
    Name,
    Scope,
    MatchVisitStatus,
    MatchSupportStatus,
    MatchConcern,
    BodyTemplate,
    Description,
    IsActive,
    IsDefault,
    SortOrder
) AS (
    SELECT
        N'SO_RECEIVED',
        N'Service Order Received',
        'SERVICE_ORDER',
        NULL,
        N'Pending',
        NULL,
        N'Hi {{fullName}}, SwitchFiber received your Service Order #{{serviceOrderId}} (Acct {{accountNumber}}) for {{concern}}. Our team will update you soon. Support: 09154077565.',
        N'Default acknowledgment when a Service Order is newly logged or pending.',
        CAST(1 AS BIT),
        CAST(1 AS BIT),
        10
    UNION ALL
    SELECT
        N'SO_SCHEDULED',
        N'Technician Visit Scheduled',
        'SERVICE_ORDER',
        N'Scheduled',
        NULL,
        NULL,
        N'Hi {{fullName}}, your SwitchFiber Service Order #{{serviceOrderId}} (Acct {{accountNumber}}) is scheduled for field visit. Please keep your line open. Questions: 09154077565.',
        N'Sent when a Service Order visit status is Scheduled.',
        CAST(1 AS BIT),
        CAST(0 AS BIT),
        20
    UNION ALL
    SELECT
        N'SO_DISPATCHED',
        N'Technician Dispatched / On The Way',
        'SERVICE_ORDER',
        N'Dispatched',
        NULL,
        NULL,
        N'Hi {{fullName}}, our SwitchFiber technician {{visitBy}} is now dispatched for Service Order #{{serviceOrderId}} in {{barangay}}. Please expect our team shortly. Hotline: 09154077565.',
        N'Sent when a technician or field team is dispatched to the customer location.',
        CAST(1 AS BIT),
        CAST(0 AS BIT),
        30
    UNION ALL
    SELECT
        N'SO_IN_PROGRESS',
        N'Repair / Visit In Progress',
        'SERVICE_ORDER',
        N'inprogress',
        NULL,
        NULL,
        N'Hi {{fullName}}, work is currently in progress for SwitchFiber Service Order #{{serviceOrderId}} (Acct {{accountNumber}} - {{concern}}). We will notify you once completed. Support: 09154077565.',
        N'Sent while repair or onsite inspection is actively in progress.',
        CAST(1 AS BIT),
        CAST(0 AS BIT),
        40
    UNION ALL
    SELECT
        N'SO_RESCHEDULED',
        N'Service Order Rescheduled',
        'SERVICE_ORDER',
        N'Reschedule',
        NULL,
        NULL,
        N'Hi {{fullName}}, your SwitchFiber Service Order #{{serviceOrderId}} (Acct {{accountNumber}}) has been rescheduled. Reason: {{visitRemarks}}. Our dispatch team will coordinate a new visit. Hotline: 09154077565.',
        N'Sent when a Service Order requires rescheduling.',
        CAST(1 AS BIT),
        CAST(0 AS BIT),
        50
    UNION ALL
    SELECT
        N'SO_UNABLE_TO_REACH',
        N'Customer Unreachable / Visit Attempted',
        'SERVICE_ORDER',
        N'Failed',
        NULL,
        NULL,
        N'Hi {{fullName}}, our SwitchFiber tech attempted to reach you for Service Order #{{serviceOrderId}} (Acct {{accountNumber}}). Notes: {{visitRemarks}}. Please call 09154077565 / 09154077555 to rebook.',
        N'Sent when the field team could not reach the subscriber onsite or by phone.',
        CAST(1 AS BIT),
        CAST(0 AS BIT),
        60
    UNION ALL
    SELECT
        N'SO_COMPLETED',
        N'Service Order Completed',
        'SERVICE_ORDER',
        N'Done',
        NULL,
        NULL,
        N'Hi {{fullName}}, your SwitchFiber Service Order #{{serviceOrderId}} (Acct {{accountNumber}}) is now completed. Thank you for choosing SwitchFiber! For assistance, call 09154077565 / 09154077555.',
        N'Sent once the Service Order repair or visit is marked Done or Completed.',
        CAST(1 AS BIT),
        CAST(0 AS BIT),
        70
    UNION ALL
    SELECT
        N'SUB_BILLING_REMINDER',
        N'Billing Balance Reminder',
        'SUBSCRIBER',
        NULL,
        NULL,
        NULL,
        N'Hi {{fullName}}, friendly reminder from SwitchFiber: Acct {{accountNumber}} ({{plan}}) has a current balance of PHP {{accountBalance}}. Please settle promptly to avoid interruption. Support: 09154077565.',
        N'Default billing balance reminder for active subscribers.',
        CAST(1 AS BIT),
        CAST(1 AS BIT),
        110
    UNION ALL
    SELECT
        N'SUB_DISCONNECTION_WARNING',
        N'Overdue / Disconnection Notice',
        'SUBSCRIBER',
        NULL,
        NULL,
        NULL,
        N'SwitchFiber Notice: Hi {{fullName}}, Acct {{accountNumber}} has an overdue balance of PHP {{accountBalance}} and is due for disconnection. Please settle today to keep your fiber active. Call 09154077565.',
        N'Overdue payment warning prior to temporary disconnection.',
        CAST(1 AS BIT),
        CAST(0 AS BIT),
        120
    UNION ALL
    SELECT
        N'SUB_RECONNECTED',
        N'Service Reconnection Confirmed',
        'SUBSCRIBER',
        NULL,
        NULL,
        NULL,
        N'Hi {{fullName}}, your SwitchFiber connection for Acct {{accountNumber}} ({{plan}}) has been restored. Please restart your router if needed. Thank you! Support: 09154077565.',
        N'Confirmation sent after payment posting and reconnection.',
        CAST(1 AS BIT),
        CAST(0 AS BIT),
        130
    UNION ALL
    SELECT
        N'SUB_OUTAGE_ADVISORY',
        N'Area Maintenance / Outage Advisory',
        'SUBSCRIBER',
        NULL,
        NULL,
        NULL,
        N'SwitchFiber Advisory: Hi {{fullName}}, there is an ongoing network activity affecting {{barangay}}, {{city}} (Acct {{accountNumber}}). Our engineers are restoring service ASAP. Apologies for the delay.',
        N'Area outage or fiber maintenance advisory for affected subscribers.',
        CAST(1 AS BIT),
        CAST(0 AS BIT),
        140
)
INSERT INTO dbo.SmsTemplates (
    Code, Name, Scope, MatchVisitStatus, MatchSupportStatus, MatchConcern,
    BodyTemplate, Description, IsActive, IsDefault, SortOrder, CreatedBy, ModifiedBy
)
SELECT
    s.Code,
    s.Name,
    s.Scope,
    s.MatchVisitStatus,
    s.MatchSupportStatus,
    s.MatchConcern,
    s.BodyTemplate,
    s.Description,
    s.IsActive,
    s.IsDefault,
    s.SortOrder,
    N'migration',
    N'migration'
FROM SeedRows s
WHERE NOT EXISTS (
    SELECT 1 FROM dbo.SmsTemplates t WHERE t.Code = s.Code
);
