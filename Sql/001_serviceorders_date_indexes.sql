IF NOT EXISTS (
    SELECT 1
    FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.ServiceOrders')
      AND name = N'IX_ServiceOrders_createdDate_id'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_ServiceOrders_createdDate_id
        ON dbo.ServiceOrders (createdDate DESC, id DESC);
END;

IF NOT EXISTS (
    SELECT 1
    FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.ServiceOrders')
      AND name = N'IX_ServiceOrders_AssignedEmail_createdDate_id'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_ServiceOrders_AssignedEmail_createdDate_id
        ON dbo.ServiceOrders (AssignedEmail, createdDate DESC, id DESC);
END;
