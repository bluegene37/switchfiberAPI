IF COL_LENGTH(N'dbo.Status', N'isenabled') IS NULL
BEGIN
    ALTER TABLE dbo.Status
        ADD isenabled BIT NOT NULL
            CONSTRAINT DF_Status_isenabled DEFAULT (1) WITH VALUES;
END;

IF COL_LENGTH(N'dbo.Status', N'color') IS NULL
BEGIN
    ALTER TABLE dbo.Status
        ADD color NVARCHAR(50) NULL;
END;

IF NOT EXISTS (
    SELECT 1
    FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.Status')
      AND name = N'IX_Status_type_isenabled_covering'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_Status_type_isenabled_covering
        ON dbo.Status ([type] ASC, isenabled ASC, [name] ASC, id ASC)
        INCLUDE (code, description, color, createdby, createddate);
END;
