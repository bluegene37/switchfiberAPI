using Dapper;
using Microsoft.AspNetCore.Mvc;
using SwitchReadApi.Common;
using SwitchReadApi.Data;
using SwitchReadApi.Models;

namespace SwitchReadApi.Endpoints;

public static partial class JobOrdersEndpoints
{
    public const string JobOrdersCacheTag = "joborders";
    private const string TableName = "dbo.JobOrder";

    private const string SelectColumns = """
        Id AS Id,
        [Timestamp] AS [Timestamp],
        EmailAddress AS EmailAddress,
        ReferredBy AS ReferredBy,
        FirstName AS FirstName,
        MiddleInitial AS MiddleInitial,
        LastName AS LastName,
        ContactNumber AS ContactNumber,
        ApplicantEmailAddress AS ApplicantEmailAddress,
        Address AS Address,
        Location AS Location,
        Barangay AS Barangay,
        City AS City,
        Region AS Region,
        PlanId AS PlanId,
        Remarks AS Remarks,
        InstallationFee AS InstallationFee,
        ContractTemplate AS ContractTemplate,
        BillingDay AS BillingDay,
        PreferredDay AS PreferredDay,
        JoRemarks AS JoRemarks,
        Status AS Status,
        VerifiedBy AS VerifiedBy,
        ModemRouterSN AS ModemRouterSN,
        Provider AS Provider,
        LcpId AS LcpId,
        NapId AS NapId,
        PortId AS PortId,
        VlanId AS VlanId,
        Username AS Username,
        VisitBy AS VisitBy,
        VisitWith AS VisitWith,
        VisitWithOther AS VisitWithOther,
        OnsiteStatus AS OnsiteStatus,
        OnsiteRemarks AS OnsiteRemarks,
        ModifiedBy AS ModifiedBy,
        ModifiedDate AS ModifiedDate,
        ContractLink AS ContractLink,
        ConnectionType AS ConnectionType,
        AssignedEmail AS AssignedEmail,
        SetupImage AS SetupImage,
        SpeedtestImage AS SpeedtestImage,
        StartTimeStamp AS StartTimeStamp,
        EndTimeStamp AS EndTimeStamp,
        Duration AS Duration,
        ExternalId AS ExternalId,
        LcpnapId AS LcpnapId,
        BillingStatus AS BillingStatus,
        RouterModel AS RouterModel,
        DateInstalled AS DateInstalled,
        installationdate AS InstallationDate,
        ClientSignature AS ClientSignature,
        Ip AS Ip,
        SignedContractImage AS SignedContractImage,
        BoxReadingImage AS BoxReadingImage,
        RouterReadingImage AS RouterReadingImage,
        UsernameStatus AS UsernameStatus,
        LcpnapportId AS LcpnapportId,
        ItemName1 AS ItemName1,
        ItemQuantity1 AS ItemQuantity1,
        ItemName2 AS ItemName2,
        ItemQuantity2 AS ItemQuantity2,
        ItemName3 AS ItemName3,
        ItemQuantity3 AS ItemQuantity3,
        ItemName4 AS ItemName4,
        ItemQuantity4 AS ItemQuantity4,
        ItemName5 AS ItemName5,
        ItemQuantity5 AS ItemQuantity5,
        ItemName6 AS ItemName6,
        ItemQuantity6 AS ItemQuantity6,
        ItemName7 AS ItemName7,
        ItemQuantity7 AS ItemQuantity7,
        ItemName8 AS ItemName8,
        ItemQuantity8 AS ItemQuantity8,
        ItemName9 AS ItemName9,
        ItemQuantity9 AS ItemQuantity9,
        ItemName10 AS ItemName10,
        ItemQuantity10 AS ItemQuantity10,
        UsageType AS UsageType,
        Renter AS Renter,
        InstallationLandmark AS InstallationLandmark,
        StatusRemarks AS StatusRemarks,
        PortLabelImage AS PortLabelImage,
        SecondContactNumber AS SecondContactNumber,
        AccountNo AS AccountNo,
        AddressCoordinates AS AddressCoordinates,
        ReferrersAccountNumber AS ReferrersAccountNumber,
        ApplicationId AS ApplicationId,
        HouseFront AS HouseFront,
        Choose_Plan AS ChoosePlan,
        LCPNAPPORT AS Lcpnapport,
        Lcnap AS Lcnap,
        Lcp AS Lcp,
        Nap AS Nap,
        Port AS Port,
        Preferred_Day AS PreferredDayLegacy,
        Verified_By AS VerifiedByLegacy,
        ApplicationIdValue AS ApplicationIdValue,
        Vlan AS Vlan,
        createdBy AS CreatedBy,
        createdDate AS CreatedDate,
        AssignedTeamId AS AssignedTeamId
        """;

    private static readonly IReadOnlyDictionary<string, string> SortAllowlist =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["id"] = "Id",
            ["accountNo"] = "AccountNo",
            ["applicationId"] = "ApplicationId",
            ["status"] = "Status",
            ["onsiteStatus"] = "OnsiteStatus",
            ["assignedTeamId"] = "AssignedTeamId",
            ["createdDate"] = "createdDate",
            ["modifiedDate"] = "ModifiedDate",
            ["firstName"] = "FirstName",
            ["lastName"] = "LastName"
        };

    private const string WatermarkSql =
        "SELECT CONCAT(COUNT(*), '|', ISNULL(MAX(Id), 0), '|', ISNULL(CONVERT(varchar(30), MAX(ModifiedDate), 126), ''), '|', ISNULL(CONVERT(varchar(30), MAX(createdDate), 126), ''), '|', ISNULL(CONVERT(varchar(30), MAX(EndTimeStamp), 126), '')) FROM dbo.JobOrder";

    public static void MapJobOrdersEndpoints(this IEndpointRouteBuilder app)
    {
        MapGroup(app.MapGroup("/api/JobOrders").WithTags("JobOrders"), defaultPaged: false, includeWorkflowRoutes: false);
        MapGroup(app.MapGroup("/api/v2/JobOrders").WithTags("JobOrders v2"), defaultPaged: true, includeWorkflowRoutes: true);
    }

    private static void MapGroup(RouteGroupBuilder group, bool defaultPaged, bool includeWorkflowRoutes)
    {
        var listPolicy = defaultPaged ? "JobOrdersList" : "UnpagedList";
        var pagedPolicy = defaultPaged ? "JobOrdersList" : "PagedList";
        var itemPolicy = defaultPaged ? "JobOrdersItem" : "SingleItem";

        var baseGet = group.MapGet("/", (
            HttpContext ctx,
            SqlConnectionFactory db,
            WatermarkSnapshotCache snapshotCache,
            [FromQuery] string? accountNo,
            [FromQuery] string? applicationId,
            [FromQuery] string? status,
            [FromQuery] string? onsiteStatus,
            [FromQuery] string? assignedEmail,
            [FromQuery] int? assignedTeamId,
            [FromQuery] int? assignedUserId,
            [FromQuery] string? barangay,
            [FromQuery] string? city,
            [FromQuery] DateTime? fromDate,
            [FromQuery] DateTime? toDate,
            [FromQuery] string? dateField,
            CancellationToken ct) =>
            QueryJobOrdersAsync(ctx, db, snapshotCache, accountNo, applicationId, status, onsiteStatus, assignedEmail, assignedTeamId, assignedUserId, barangay, city, fromDate, toDate, dateField, createdBy: null, forcePaged: defaultPaged, ct));

        if (defaultPaged)
        {
            baseGet.CacheOutput(pagedPolicy);
        }

        group.MapGet("/paged", (
            HttpContext ctx,
            SqlConnectionFactory db,
            WatermarkSnapshotCache snapshotCache,
            [FromQuery] string? accountNo,
            [FromQuery] string? applicationId,
            [FromQuery] string? status,
            [FromQuery] string? onsiteStatus,
            [FromQuery] string? assignedEmail,
            [FromQuery] int? assignedTeamId,
            [FromQuery] int? assignedUserId,
            [FromQuery] string? barangay,
            [FromQuery] string? city,
            [FromQuery] DateTime? fromDate,
            [FromQuery] DateTime? toDate,
            [FromQuery] string? dateField,
            CancellationToken ct) =>
            QueryJobOrdersAsync(ctx, db, snapshotCache, accountNo, applicationId, status, onsiteStatus, assignedEmail, assignedTeamId, assignedUserId, barangay, city, fromDate, toDate, dateField, createdBy: null, forcePaged: true, ct))
            .CacheOutput(pagedPolicy);

        if (defaultPaged)
        {
            group.MapGet("/summary", async (
                SqlConnectionFactory db,
                [FromQuery] DateTime? fromDate,
                [FromQuery] DateTime? toDate,
                [FromQuery] string? dateField,
                [FromQuery] string? city,
                [FromQuery] string? barangay,
                CancellationToken ct) =>
            {
                var filter = new SqlFilterBuilder();
                filter.AddEquals("City", "City", city);
                filter.AddEquals("Barangay", "Barangay", barangay);
                filter.AddDateRange(ResolveDateFilterColumn(dateField), fromDate, toDate);
                var whereSql = filter.BuildWhere();

                await using var conn = db.CreateConnection();
                await conn.OpenAsync(ct);

                var sql = $"""
                    SELECT COUNT(*) FROM {TableName} {whereSql};

                    SELECT ISNULL(NULLIF(LTRIM(RTRIM(Status)), N''), N'Unassigned') AS [Key], COUNT(*) AS [Count]
                    FROM {TableName} {whereSql}
                    GROUP BY ISNULL(NULLIF(LTRIM(RTRIM(Status)), N''), N'Unassigned')
                    ORDER BY [Count] DESC;

                    SELECT ISNULL(NULLIF(LTRIM(RTRIM(OnsiteStatus)), N''), N'Unassigned') AS [Key], COUNT(*) AS [Count]
                    FROM {TableName} {whereSql}
                    GROUP BY ISNULL(NULLIF(LTRIM(RTRIM(OnsiteStatus)), N''), N'Unassigned')
                    ORDER BY [Count] DESC;

                    SELECT COALESCE(NULLIF(LTRIM(RTRIM(Choose_Plan)), N''), NULLIF(LTRIM(RTRIM(PlanId)), N''), N'Unassigned') AS [Key], COUNT(*) AS [Count]
                    FROM {TableName} {whereSql}
                    GROUP BY COALESCE(NULLIF(LTRIM(RTRIM(Choose_Plan)), N''), NULLIF(LTRIM(RTRIM(PlanId)), N''), N'Unassigned')
                    ORDER BY [Count] DESC;

                    SELECT ISNULL(NULLIF(LTRIM(RTRIM(City)), N''), N'Unassigned') AS [Key], COUNT(*) AS [Count]
                    FROM {TableName} {whereSql}
                    GROUP BY ISNULL(NULLIF(LTRIM(RTRIM(City)), N''), N'Unassigned')
                    ORDER BY [Count] DESC;

                    SELECT ISNULL(NULLIF(LTRIM(RTRIM(Barangay)), N''), N'Unassigned') AS [Key], COUNT(*) AS [Count]
                    FROM {TableName} {whereSql}
                    GROUP BY ISNULL(NULLIF(LTRIM(RTRIM(Barangay)), N''), N'Unassigned')
                    ORDER BY [Count] DESC;
                    """;

                using var multi = await conn.QueryMultipleAsync(
                    new CommandDefinition(sql, filter.Parameters, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

                var total = await multi.ReadSingleAsync<int>();
                var byStatus = (await multi.ReadAsync<CountBucketDto>()).AsList();
                var byOnsiteStatus = (await multi.ReadAsync<CountBucketDto>()).AsList();
                var byPlan = (await multi.ReadAsync<CountBucketDto>()).AsList();
                var byCity = (await multi.ReadAsync<CountBucketDto>()).AsList();
                var byBarangay = (await multi.ReadAsync<CountBucketDto>()).AsList();

                return Results.Ok(new JobOrdersSummaryDto(total, byStatus, byOnsiteStatus, byPlan, byCity, byBarangay));
            }).CacheOutput(pagedPolicy);
        }

        group.MapGet("/status/{status}", (
            string status,
            HttpContext ctx,
            SqlConnectionFactory db,
            WatermarkSnapshotCache snapshotCache,
            CancellationToken ct) =>
            QueryJobOrdersAsync(ctx, db, snapshotCache, null, null, status, null, null, null, null, null, null, null, null, null, null, forcePaged: defaultPaged, ct))
            .CacheOutput(listPolicy);

        group.MapGet("/status-assigned", (
            HttpContext ctx,
            SqlConnectionFactory db,
            WatermarkSnapshotCache snapshotCache,
            [FromQuery] string? status,
            [FromQuery] string? assignedEmail,
            CancellationToken ct) =>
            QueryJobOrdersAsync(ctx, db, snapshotCache, null, null, status, null, assignedEmail, null, null, null, null, null, null, null, null, forcePaged: defaultPaged, ct))
            .CacheOutput(listPolicy);

        group.MapGet("/status-date", (
            HttpContext ctx,
            SqlConnectionFactory db,
            WatermarkSnapshotCache snapshotCache,
            [FromQuery] string? status,
            [FromQuery] DateTime? dateFrom,
            [FromQuery] DateTime? dateTo,
            CancellationToken ct) =>
            QueryJobOrdersAsync(ctx, db, snapshotCache, null, null, status, null, null, null, null, null, null, dateFrom, dateTo, null, null, forcePaged: defaultPaged, ct))
            .CacheOutput(listPolicy);

        group.MapGet("/applicationid/{applicationId}", (
            string applicationId,
            [FromQuery] int? createdBy,
            HttpContext ctx,
            SqlConnectionFactory db,
            WatermarkSnapshotCache snapshotCache,
            CancellationToken ct) =>
            QueryJobOrdersAsync(ctx, db, snapshotCache, null, applicationId, null, null, null, null, null, null, null, null, null, null, createdBy, forcePaged: defaultPaged, ct))
            .CacheOutput(listPolicy);

        group.MapGet("/{id:int}", async (int id, SqlConnectionFactory db, CancellationToken ct) =>
        {
            await using var conn = db.CreateConnection();
            await conn.OpenAsync(ct);

            var sql = $"SELECT TOP 1 {SelectColumns} FROM {TableName} WHERE Id = @Id;";
            var item = await conn.QueryFirstOrDefaultAsync<JobOrderDto>(
                new CommandDefinition(sql, new { Id = id }, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

            return item is null ? Results.NotFound() : Results.Ok(item);
        }).CacheOutput(itemPolicy);

        if (includeWorkflowRoutes)
        {
            MapWorkflowRoutes(group);
        }
    }

    internal static string ResolveDateFilterColumn(string? dateField)
    {
        return (dateField ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "modifieddate" => "COALESCE(ModifiedDate, DateInstalled, createdDate)",
            "dateinstalled" => "COALESCE(DateInstalled, installationdate, createdDate)",
            _ => "createdDate"
        };
    }

    private static Task<IResult> QueryJobOrdersAsync(
        HttpContext ctx,
        SqlConnectionFactory db,
        WatermarkSnapshotCache snapshotCache,
        string? accountNo,
        string? applicationId,
        string? status,
        string? onsiteStatus,
        string? assignedEmail,
        int? assignedTeamId,
        int? assignedUserId,
        string? barangay,
        string? city,
        DateTime? fromDate,
        DateTime? toDate,
        string? dateField,
        int? createdBy,
        bool forcePaged,
        CancellationToken ct)
    {
        var paging = PaginationParams.FromQuery(ctx.Request.Query);
        var filter = new SqlFilterBuilder();
        filter.AddEquals("AccountNo", "AccountNo", accountNo);
        filter.AddEquals("ApplicationId", "ApplicationId", applicationId);
        filter.AddEquals("Status", "Status", status);
        filter.AddEquals("OnsiteStatus", "OnsiteStatus", onsiteStatus);
        filter.AddEquals("AssignedEmail", "AssignedEmail", assignedEmail);
        filter.AddEqualsInt("createdBy", "CreatedBy", createdBy);
        filter.AddEquals("Barangay", "Barangay", barangay);
        filter.AddEquals("City", "City", city);
        AssignmentsEndpoints.AddWorkAssignmentFilter(filter, "JOB_ORDER", TableName, "Id", assignedTeamId, assignedUserId);
        var dateColumn = ResolveDateFilterColumn(dateField);
        var hasSearchId = filter.AddDateRangeAndSearchWithId(
            dateColumn,
            fromDate,
            toDate,
            paging.Search,
            "Id",
            ["AccountNo", "ApplicationId", "FirstName", "LastName", "ContactNumber", "Username"]);

        var orderBy = OrderByHelper.PrioritizeExactId(
            OrderByHelper.Resolve(paging.SortBy, paging.SortDir, SortAllowlist, "ORDER BY Id DESC"),
            "Id",
            hasSearchId);
        return ReadQueryExecutor.ExecuteListAsync<JobOrderDto>(
            ctx, db, SelectColumns, TableName, filter.BuildWhere(), orderBy, filter.Parameters, paging, forcePaged,
            snapshotCache: snapshotCache, cacheKey: "JobOrders", watermarkSql: WatermarkSql, ct: ct);
    }
}
