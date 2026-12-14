-- Add Image4 column to dbo.ServiceOrders and rotate PowerSync's CDC capture
-- instance (dbo_ServiceOrders_v2 -> dbo_ServiceOrders_v3) without touching the
-- original dbo_ServiceOrders capture instance used by SwitchReadApi audit collector.

IF COL_LENGTH(N'dbo.ServiceOrders', N'Image4') IS NULL
BEGIN
    ALTER TABLE dbo.ServiceOrders ADD Image4 VARCHAR(5000) NULL;
END;

IF NOT EXISTS (SELECT 1 FROM cdc.change_tables WHERE capture_instance = N'dbo_ServiceOrders_v3')
BEGIN
    IF EXISTS (SELECT 1 FROM cdc.change_tables WHERE capture_instance = N'dbo_ServiceOrders_v2')
    BEGIN
        EXEC sys.sp_cdc_disable_table
            @source_schema = N'dbo',
            @source_name = N'ServiceOrders',
            @capture_instance = N'dbo_ServiceOrders_v2';
    END;

    EXEC sys.sp_cdc_enable_table
        @source_schema = N'dbo',
        @source_name = N'ServiceOrders',
        @role_name = N'cdc_reader',
        @supports_net_changes = 0,
        @capture_instance = N'dbo_ServiceOrders_v3';
END;
