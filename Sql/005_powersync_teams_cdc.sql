-- Enable PowerSync CDC capture on Team & WorkAssignment tables and create
-- v2 capture instances for JobOrder & ServiceOrders (including AssignedTeamId)
-- without dropping original capture instances used by SwitchReadApi audit collector.

IF NOT EXISTS (SELECT 1 FROM cdc.change_tables WHERE capture_instance = N'dbo_Teams')
BEGIN
    EXEC sys.sp_cdc_enable_table
        @source_schema = N'dbo',
        @source_name = N'Teams',
        @role_name = N'cdc_reader',
        @supports_net_changes = 0,
        @capture_instance = N'dbo_Teams';
END;

IF NOT EXISTS (SELECT 1 FROM cdc.change_tables WHERE capture_instance = N'dbo_TeamMembers')
BEGIN
    EXEC sys.sp_cdc_enable_table
        @source_schema = N'dbo',
        @source_name = N'TeamMembers',
        @role_name = N'cdc_reader',
        @supports_net_changes = 0,
        @capture_instance = N'dbo_TeamMembers';
END;

IF NOT EXISTS (SELECT 1 FROM cdc.change_tables WHERE capture_instance = N'dbo_WorkAssignments')
BEGIN
    EXEC sys.sp_cdc_enable_table
        @source_schema = N'dbo',
        @source_name = N'WorkAssignments',
        @role_name = N'cdc_reader',
        @supports_net_changes = 0,
        @capture_instance = N'dbo_WorkAssignments';
END;

IF NOT EXISTS (SELECT 1 FROM cdc.change_tables WHERE capture_instance = N'dbo_JobOrder_v2')
BEGIN
    EXEC sys.sp_cdc_enable_table
        @source_schema = N'dbo',
        @source_name = N'JobOrder',
        @role_name = N'cdc_reader',
        @supports_net_changes = 0,
        @capture_instance = N'dbo_JobOrder_v2';
END;

IF NOT EXISTS (SELECT 1 FROM cdc.change_tables WHERE capture_instance = N'dbo_ServiceOrders_v2')
BEGIN
    EXEC sys.sp_cdc_enable_table
        @source_schema = N'dbo',
        @source_name = N'ServiceOrders',
        @role_name = N'cdc_reader',
        @supports_net_changes = 0,
        @capture_instance = N'dbo_ServiceOrders_v2';
END;

IF OBJECT_ID(N'dbo.AuditSyncCheckpoints', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM dbo.AuditSyncCheckpoints WHERE CaptureInstance = N'dbo_Teams')
BEGIN
    DECLARE @maxLsn BINARY(10) = ISNULL(sys.fn_cdc_get_max_lsn(), 0x00000000000000000000);
    INSERT INTO dbo.AuditSyncCheckpoints (CaptureInstance, EntityName, LastLsn, LastSeqVal, TotalEvents, UpdatedAtUtc)
    VALUES (N'dbo_Teams', N'Teams', @maxLsn, 0x00000000000000000000, 0, SYSUTCDATETIME());
END;
