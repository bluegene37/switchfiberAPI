-- Idempotent indexes and online maintenance for BILLING_DETAILS (Subscribers) and RadiusUser
-- Safe for Staging and Production (never blocks writes during index maintenance)

-- 1. Ensure dbo.RadiusUser has a clustered PK on id (fixes HEAP table on Staging)
IF NOT EXISTS (
    SELECT 1
    FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.RadiusUser')
      AND index_id = 1
)
BEGIN
    IF NOT EXISTS (SELECT 1 FROM dbo.RadiusUser WHERE id IS NULL)
       AND NOT EXISTS (SELECT id FROM dbo.RadiusUser GROUP BY id HAVING COUNT(*) > 1)
    BEGIN
        EXEC sp_executesql N'ALTER TABLE dbo.RadiusUser ALTER COLUMN id NVARCHAR(100) NOT NULL;';
        EXEC sp_executesql N'ALTER TABLE dbo.RadiusUser ADD CONSTRAINT PK_RadiusUser PRIMARY KEY CLUSTERED (id);';
    END;
END;

-- 2. BILLING_DETAILS narrow watermark + filter + sort indexes
IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.BILLING_DETAILS')
      AND name = N'IX_BILLING_DETAILS_Watermark'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_BILLING_DETAILS_Watermark
        ON dbo.BILLING_DETAILS (RowVersion DESC, MODIFIEDDATE DESC, ID DESC);
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.BILLING_DETAILS')
      AND name = N'IX_BILLING_DETAILS_BILLINGSTATUS_ID'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_BILLING_DETAILS_BILLINGSTATUS_ID
        ON dbo.BILLING_DETAILS (BILLINGSTATUS, ID DESC);
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.BILLING_DETAILS')
      AND name = N'IX_BILLING_DETAILS_PLAN_ID'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_BILLING_DETAILS_PLAN_ID
        ON dbo.BILLING_DETAILS ([PLAN], ID DESC);
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.BILLING_DETAILS')
      AND name = N'IX_BILLING_DETAILS_BARANGAY_ID'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_BILLING_DETAILS_BARANGAY_ID
        ON dbo.BILLING_DETAILS (BARANGAY, ID DESC);
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.BILLING_DETAILS')
      AND name = N'IX_BILLING_DETAILS_LCPNAP_ID'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_BILLING_DETAILS_LCPNAP_ID
        ON dbo.BILLING_DETAILS (LCPNAP, ID DESC);
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.BILLING_DETAILS')
      AND name = N'IX_BILLING_DETAILS_FULLNAME_ID'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_BILLING_DETAILS_FULLNAME_ID
        ON dbo.BILLING_DETAILS (FULLNAME, ID DESC);
END;

-- 3. RadiusUser covering/filter/watermark indexes
IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.RadiusUser')
      AND name = N'IX_RadiusUser_disabled_group_name'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_RadiusUser_disabled_group_name
        ON dbo.RadiusUser (disabled, [group], name)
        INCLUDE (id, DateCreated, DateModified);
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.RadiusUser')
      AND name = N'IX_RadiusUser_DateModified'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_RadiusUser_DateModified
        ON dbo.RadiusUser (DateModified DESC, id DESC)
        INCLUDE (disabled);
END;

-- 4. Online defragmentation & fresh query optimizer statistics
ALTER INDEX ALL ON dbo.BILLING_DETAILS REORGANIZE;
ALTER INDEX ALL ON dbo.RadiusUser REORGANIZE;
UPDATE STATISTICS dbo.BILLING_DETAILS;
UPDATE STATISTICS dbo.RadiusUser;
