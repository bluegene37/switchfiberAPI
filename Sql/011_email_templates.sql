-- SwitchFiber Reusable Email Templates (zero SQL triggers)
-- Compatible with Azure SQL (SWITCH_Staging / SWITCH_Prod) and SwitchReadApi v2.

IF OBJECT_ID(N'dbo.EmailTemplates', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.EmailTemplates (
        Id                    INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_EmailTemplates PRIMARY KEY CLUSTERED,
        Code                  NVARCHAR(64)      NOT NULL,
        Name                  NVARCHAR(120)     NOT NULL,
        Scope                 VARCHAR(30)       NOT NULL CONSTRAINT CK_EmailTemplates_Scope CHECK (Scope IN ('SUBSCRIBER', 'JOB_ORDER', 'SERVICE_ORDER', 'GENERAL')),
        Category              VARCHAR(40)       NOT NULL CONSTRAINT DF_EmailTemplates_Category DEFAULT ('CUSTOMER') CONSTRAINT CK_EmailTemplates_Category CHECK (Category IN ('CUSTOMER', 'CONTRACT', 'GENERAL')),
        SubjectTemplate       NVARCHAR(250)     NOT NULL,
        BodyTemplate          NVARCHAR(MAX)     NOT NULL,
        Description           NVARCHAR(300)     NULL,
        AttachContractDefault BIT               NOT NULL CONSTRAINT DF_EmailTemplates_AttachContractDefault DEFAULT (0),
        IsActive              BIT               NOT NULL CONSTRAINT DF_EmailTemplates_IsActive DEFAULT (1),
        IsDefault             BIT               NOT NULL CONSTRAINT DF_EmailTemplates_IsDefault DEFAULT (0),
        SortOrder             INT               NOT NULL CONSTRAINT DF_EmailTemplates_SortOrder DEFAULT (100),
        CreatedBy             NVARCHAR(150)     NULL,
        CreatedAtUtc          DATETIME2(3)      NOT NULL CONSTRAINT DF_EmailTemplates_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
        ModifiedBy            NVARCHAR(150)     NULL,
        ModifiedAtUtc         DATETIME2(3)      NOT NULL CONSTRAINT DF_EmailTemplates_ModifiedAtUtc DEFAULT (SYSUTCDATETIME())
    );
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.EmailTemplates') AND name = N'UX_EmailTemplates_Code'
)
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_EmailTemplates_Code
        ON dbo.EmailTemplates (Code ASC);
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.EmailTemplates') AND name = N'IX_EmailTemplates_Scope_Active_Sort'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_EmailTemplates_Scope_Active_Sort
        ON dbo.EmailTemplates (Scope ASC, IsActive DESC, SortOrder ASC, Id ASC)
        INCLUDE (Code, Name, Category, AttachContractDefault, IsDefault);
END;

;WITH SeedRows (
    Code,
    Name,
    Scope,
    Category,
    SubjectTemplate,
    BodyTemplate,
    Description,
    AttachContractDefault,
    IsActive,
    IsDefault,
    SortOrder
) AS (
    SELECT
        N'BILLING_REMINDER',
        N'Billing Balance Reminder',
        'SUBSCRIBER',
        'CUSTOMER',
        N'SwitchFiber Billing Reminder - Account {{accountNumber}}',
        CAST(
            N'Dear {{fullName}},' + CHAR(10) + CHAR(10) +
            N'This is a friendly billing reminder for your SwitchFiber internet account:' + CHAR(10) +
            N'- Account Number: {{accountNumber}}' + CHAR(10) +
            N'- Plan: {{plan}}' + CHAR(10) +
            N'- Current Balance: PHP {{accountBalance}}' + CHAR(10) + CHAR(10) +
            N'Please settle your balance promptly to keep your fiber connection active and uninterrupted.' + CHAR(10) + CHAR(10) +
            N'If you have already settled this amount, please disregard this reminder or send us your payment confirmation.' + CHAR(10) + CHAR(10) +
            N'Regards,' + CHAR(10) +
            N'SwitchFiber Support'
        AS NVARCHAR(MAX)),
        N'Friendly billing reminder showing the subscriber account number, plan, and current balance.',
        CAST(0 AS BIT),
        CAST(1 AS BIT),
        CAST(1 AS BIT),
        10
    UNION ALL
    SELECT
        N'ACCOUNT_WELCOME',
        N'Account Activation / Welcome',
        'SUBSCRIBER',
        'CUSTOMER',
        N'Welcome to SwitchFiber - Account {{accountNumber}} Activated',
        CAST(
            N'Dear {{fullName}},' + CHAR(10) + CHAR(10) +
            N'Welcome to SwitchFiber! Your fiber internet service is now active.' + CHAR(10) +
            N'- Account Number: {{accountNumber}}' + CHAR(10) +
            N'- Username: {{username}}' + CHAR(10) +
            N'- Plan: {{plan}}' + CHAR(10) +
            N'- Service Area: {{barangay}}, {{city}}' + CHAR(10) + CHAR(10) +
            N'For any technical support or billing concerns, you can reach us at 09154077565 / 09154077555.' + CHAR(10) + CHAR(10) +
            N'Thank you for choosing SwitchFiber!' + CHAR(10) +
            N'SwitchFiber Support'
        AS NVARCHAR(MAX)),
        N'Welcome email sent after subscriber account activation with service credentials and plan summary.',
        CAST(0 AS BIT),
        CAST(1 AS BIT),
        CAST(0 AS BIT),
        20
    UNION ALL
    SELECT
        N'DISCONNECTION_WARNING',
        N'Overdue / Disconnection Notice',
        'SUBSCRIBER',
        'CUSTOMER',
        N'SwitchFiber Notice: Overdue Balance for Account {{accountNumber}}',
        CAST(
            N'Dear {{fullName}},' + CHAR(10) + CHAR(10) +
            N'Our records show an overdue balance on your SwitchFiber account ({{accountNumber}}, {{plan}}):' + CHAR(10) +
            N'- Current Balance: PHP {{accountBalance}}' + CHAR(10) + CHAR(10) +
            N'Please settle your overdue balance today to avoid temporary service disconnection. For assistance, contact us at 09154077565 / 09154077555.' + CHAR(10) + CHAR(10) +
            N'Regards,' + CHAR(10) +
            N'SwitchFiber Billing Team'
        AS NVARCHAR(MAX)),
        N'Overdue balance warning prior to temporary fiber service disconnection.',
        CAST(0 AS BIT),
        CAST(1 AS BIT),
        CAST(0 AS BIT),
        30
    UNION ALL
    SELECT
        N'RECONNECTION_CONFIRMED',
        N'Service Reconnection Confirmed',
        'SUBSCRIBER',
        'CUSTOMER',
        N'SwitchFiber Connection Restored - Account {{accountNumber}}',
        CAST(
            N'Dear {{fullName}},' + CHAR(10) + CHAR(10) +
            N'Your SwitchFiber internet connection for Account {{accountNumber}} ({{plan}}) has been restored.' + CHAR(10) + CHAR(10) +
            N'If your connection does not come back online automatically, please restart your modem/router and wait 2-3 minutes. For further help, contact us at 09154077565 / 09154077555.' + CHAR(10) + CHAR(10) +
            N'Thank you,' + CHAR(10) +
            N'SwitchFiber Support'
        AS NVARCHAR(MAX)),
        N'Confirmation email sent after payment verification and fiber reconnection.',
        CAST(0 AS BIT),
        CAST(1 AS BIT),
        CAST(0 AS BIT),
        40
    UNION ALL
    SELECT
        N'SERVICE_FOLLOW_UP',
        N'Service / Account Follow-Up',
        'SUBSCRIBER',
        'CUSTOMER',
        N'SwitchFiber Account Update - {{accountNumber}}',
        CAST(
            N'Dear {{fullName}},' + CHAR(10) + CHAR(10) +
            N'We are reaching out regarding your SwitchFiber account ({{accountNumber}}, {{plan}}).' + CHAR(10) + CHAR(10) +
            N'[Write your update here]' + CHAR(10) + CHAR(10) +
            N'Please let us know if you need any assistance by replying to this email or calling 09154077565 / 09154077555.' + CHAR(10) + CHAR(10) +
            N'Regards,' + CHAR(10) +
            N'SwitchFiber Support'
        AS NVARCHAR(MAX)),
        N'General subscriber follow-up template with editable message section.',
        CAST(0 AS BIT),
        CAST(1 AS BIT),
        CAST(0 AS BIT),
        50
    UNION ALL
    SELECT
        N'JO_CONTRACT_FOLLOWUP',
        N'Job Order Welcome & Subscription Agreement',
        'JOB_ORDER',
        'CONTRACT',
        N'SwitchFiber Welcome & Subscription Agreement - JO #{{jobOrderId}}',
        CAST(
            N'Dear {{fullName}},' + CHAR(10) + CHAR(10) +
            N'Thank you for choosing SwitchFiber! Attached to this email is your official Subscription Agreement PDF for Job Order #{{jobOrderId}}:' + CHAR(10) +
            N'- Account / Reference No.: {{accountNumber}}' + CHAR(10) +
            N'- Selected Plan: {{plan}}' + CHAR(10) + CHAR(10) +
            N'If you have any questions or concerns, please contact us at {{hotline}}.' + CHAR(10) + CHAR(10) +
            N'Regards,' + CHAR(10) +
            N'SwitchFiber Support'
        AS NVARCHAR(MAX)),
        N'Default Job Order email that attaches the Subscription Agreement PDF automatically.',
        CAST(1 AS BIT),
        CAST(1 AS BIT),
        CAST(1 AS BIT),
        10
    UNION ALL
    SELECT
        N'JO_INSTALLATION_UPDATE',
        N'Job Order Installation Schedule Update',
        'JOB_ORDER',
        'CUSTOMER',
        N'SwitchFiber Installation Update - Job Order #{{jobOrderId}}',
        CAST(
            N'Dear {{fullName}},' + CHAR(10) + CHAR(10) +
            N'Here is an update regarding your SwitchFiber installation (Job Order #{{jobOrderId}}, Account {{accountNumber}}):' + CHAR(10) +
            N'- Plan: {{plan}}' + CHAR(10) +
            N'- Service Area: {{barangay}}, {{city}}' + CHAR(10) + CHAR(10) +
            N'Our field installation team will coordinate with you shortly. For assistance, please contact us at {{hotline}}.' + CHAR(10) + CHAR(10) +
            N'Thank you,' + CHAR(10) +
            N'SwitchFiber Dispatch'
        AS NVARCHAR(MAX)),
        N'Installation schedule or dispatch status update for a Job Order.',
        CAST(0 AS BIT),
        CAST(1 AS BIT),
        CAST(0 AS BIT),
        20
    UNION ALL
    SELECT
        N'SO_STATUS_UPDATE',
        N'Service Order Status Update',
        'SERVICE_ORDER',
        'CUSTOMER',
        N'SwitchFiber Service Order #{{serviceOrderId}} Update - {{accountNumber}}',
        CAST(
            N'Dear {{fullName}},' + CHAR(10) + CHAR(10) +
            N'Here is the latest update on your SwitchFiber Service Order #{{serviceOrderId}} (Account {{accountNumber}}):' + CHAR(10) +
            N'- Reported Concern: {{concern}}' + CHAR(10) +
            N'- Visit Status: {{visitStatus}}' + CHAR(10) +
            N'- Support Status: {{supportStatus}}' + CHAR(10) + CHAR(10) +
            N'If you have additional questions or need to reschedule, please contact our support team at {{hotline}}.' + CHAR(10) + CHAR(10) +
            N'Regards,' + CHAR(10) +
            N'SwitchFiber Support'
        AS NVARCHAR(MAX)),
        N'Default status and technician visit update email for Service Orders.',
        CAST(0 AS BIT),
        CAST(1 AS BIT),
        CAST(1 AS BIT),
        10
    UNION ALL
    SELECT
        N'GENERAL_ADVISORY',
        N'General Customer Advisory',
        'GENERAL',
        'GENERAL',
        N'SwitchFiber Customer Advisory - {{accountNumber}}',
        CAST(
            N'Dear {{fullName}},' + CHAR(10) + CHAR(10) +
            N'This is an important service advisory from SwitchFiber regarding your account ({{accountNumber}}) in {{barangay}}, {{city}}.' + CHAR(10) + CHAR(10) +
            N'[Write advisory details here]' + CHAR(10) + CHAR(10) +
            N'For inquiries, please contact SwitchFiber Support at {{hotline}}.' + CHAR(10) + CHAR(10) +
            N'Thank you for your continued support,' + CHAR(10) +
            N'SwitchFiber Team'
        AS NVARCHAR(MAX)),
        N'General announcement or maintenance advisory template for any customer communication.',
        CAST(0 AS BIT),
        CAST(1 AS BIT),
        CAST(1 AS BIT),
        10
)
INSERT INTO dbo.EmailTemplates (
    Code, Name, Scope, Category, SubjectTemplate, BodyTemplate, Description,
    AttachContractDefault, IsActive, IsDefault, SortOrder, CreatedBy, ModifiedBy
)
SELECT
    s.Code,
    s.Name,
    s.Scope,
    s.Category,
    s.SubjectTemplate,
    s.BodyTemplate,
    s.Description,
    s.AttachContractDefault,
    s.IsActive,
    s.IsDefault,
    s.SortOrder,
    N'migration',
    N'migration'
FROM SeedRows s
WHERE NOT EXISTS (
    SELECT 1 FROM dbo.EmailTemplates t WHERE t.Code = s.Code
);
