using Dapper;
using Microsoft.AspNetCore.Mvc;
using SwitchReadApi.Audit;
using SwitchReadApi.Common;
using SwitchReadApi.Data;
using SwitchReadApi.Models;
using SwitchReadApi.Services;

namespace SwitchReadApi.Endpoints;

public static partial class ServiceOrdersEndpoints
{
    public const string ServiceOrdersCacheTag = "serviceorders";
    private const string TableName = "dbo.ServiceOrders";

    private const string SelectColumns = """
        id AS Id,
        createdDate AS CreatedDate,
        accountNumber AS AccountNumber,
        DateInstalled AS DateInstalled,
        FullName AS FullName,
        ContactNumber AS ContactNumber,
        EmailAddress AS EmailAddress,
        Address AS Address,
        [Plan] AS [Plan],
        Provider AS Provider,
        Username AS Username,
        ConnectionType AS ConnectionType,
        RouterModemSN AS RouterModemSN,
        LCP AS Lcp,
        NAP AS Nap,
        PORT AS Port,
        VLAN AS Vlan,
        SupportStatus AS SupportStatus,
        Concern AS Concern,
        connectionRemarks AS ConnectionRemarks,
        PriorityLevel AS PriorityLevel,
        VisitStatus AS VisitStatus,
        VisitBy AS VisitBy,
        VisitWith AS VisitWith,
        visitWithOthers AS VisitWithOthers,
        VisitRemarks AS VisitRemarks,
        ModifiedBy AS ModifiedBy,
        ModifiedDate AS ModifiedDate,
        UserEmail AS UserEmail,
        Requestedby AS RequestedBy,
        AssignedEmail AS AssignedEmail,
        StartTimeStamp AS StartTimestamp,
        StopTimeStamp AS StopTimestamp,
        Duration AS Duration,
        RepairCategory AS RepairCategory,
        NewRouterModemSN AS NewRouterModemSN,
        NewLCP AS NewLCP,
        NewNAP AS NewNAP,
        NewPort AS NewPORT,
        NewVLAN AS NewVLAN,
        RouterModel AS RouterModel,
        ClientSignature AS ClientSignature,
        NewPlan AS NewPLAN,
        SupportRemarks AS SupportRemarks,
        pulloutRemarks AS PulloutRemarks,
        PulloutRouterModel AS PulloutRouterModel,
        PulloutRouterModelSN AS PulloutRouterModelSN,
        PulloutCPESN AS PulloutCPESN,
        ItemName AS ItemName,
        ItemQuantity AS ItemQuantity,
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
        Image1 AS Image1,
        Image2 AS Image2,
        Image3 AS Image3,
        Image4 AS Image4,
        ServiceCharge AS ServiceCharge,
        Barangay AS Barangay,
        City AS City,
        addressCoordinates AS AddressCoordinates,
        housefrontpicture AS HouseFrontPicture,
        techModifiedDate AS TechModifiedDate,
        assignedBy AS AssignedBy,
        assignedDate AS AssignedDate,
        AssignedTeamId AS AssignedTeamId
        """;

    private static readonly IReadOnlyDictionary<string, string> SortAllowlist =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["id"] = "id",
            ["createdDate"] = "createdDate",
            ["accountNumber"] = "accountNumber",
            ["fullName"] = "FullName",
            ["supportStatus"] = "SupportStatus",
            ["visitStatus"] = "VisitStatus",
            ["assignedTeamId"] = "AssignedTeamId",
            ["modifiedDate"] = "ModifiedDate"
        };

    private const string WatermarkSql =
        "SELECT CONCAT(COUNT(*), '|', ISNULL(MAX(id), 0), '|', ISNULL(CONVERT(varchar(30), MAX(ModifiedDate), 126), ''), '|', ISNULL(CONVERT(varchar(30), MAX(techModifiedDate), 126), ''), '|', ISNULL(CONVERT(varchar(30), MAX(assignedDate), 126), '')) FROM dbo.ServiceOrders";

    public static void MapServiceOrdersEndpoints(this IEndpointRouteBuilder app)
    {
        MapGroup(app.MapGroup("/api/ServiceOrders").WithTags("ServiceOrders"), defaultPaged: false);
        MapGroup(app.MapGroup("/api/v2/ServiceOrders").WithTags("ServiceOrders v2"), defaultPaged: true);
    }

    private static void MapGroup(RouteGroupBuilder group, bool defaultPaged)
    {
        var pagedPolicy = defaultPaged ? "ServiceOrdersList" : "PagedList";
        var itemPolicy = defaultPaged ? "ServiceOrdersItem" : "SingleItem";

        var baseGet = group.MapGet("/", (
            HttpContext ctx,
            SqlConnectionFactory db,
            WatermarkSnapshotCache snapshotCache,
            [FromQuery] string? accountNumber,
            [FromQuery] string? supportStatus,
            [FromQuery] string? visitStatus,
            [FromQuery] string? assignedEmail,
            [FromQuery] int? assignedTeamId,
            [FromQuery] int? assignedUserId,
            [FromQuery] string? barangay,
            [FromQuery] string? city,
            [FromQuery] DateTime? fromDate,
            [FromQuery] DateTime? toDate,
            CancellationToken ct) =>
            QueryServiceOrdersAsync(ctx, db, snapshotCache, accountNumber, supportStatus, visitStatus, assignedEmail, assignedTeamId, assignedUserId, barangay, city, fromDate, toDate, forcePaged: defaultPaged, ct));

        if (defaultPaged)
        {
            baseGet.CacheOutput(pagedPolicy);
        }
        else
        {
            baseGet.CacheOutput("V1QueryOnly");
        }

        group.MapGet("/paged", (
            HttpContext ctx,
            SqlConnectionFactory db,
            WatermarkSnapshotCache snapshotCache,
            [FromQuery] string? accountNumber,
            [FromQuery] string? supportStatus,
            [FromQuery] string? visitStatus,
            [FromQuery] string? assignedEmail,
            [FromQuery] int? assignedTeamId,
            [FromQuery] int? assignedUserId,
            [FromQuery] string? barangay,
            [FromQuery] string? city,
            [FromQuery] DateTime? fromDate,
            [FromQuery] DateTime? toDate,
            CancellationToken ct) =>
            QueryServiceOrdersAsync(ctx, db, snapshotCache, accountNumber, supportStatus, visitStatus, assignedEmail, assignedTeamId, assignedUserId, barangay, city, fromDate, toDate, forcePaged: true, ct))
            .CacheOutput(pagedPolicy);

        group.MapGet("/{id:int}", async (int id, SqlConnectionFactory db, CancellationToken ct) =>
        {
            await using var conn = db.CreateConnection();
            await conn.OpenAsync(ct);

            var sql = $"SELECT TOP 1 {SelectColumns} FROM {TableName} WHERE id = @Id;";
            var item = await conn.QueryFirstOrDefaultAsync<ServiceOrderDto>(
                new CommandDefinition(sql, new { Id = id }, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

            return item is null ? Results.NotFound() : Results.Ok(item);
        }).CacheOutput(itemPolicy);

        if (defaultPaged)
        {
            MapV2WriteAndUtilityEndpoints(group, itemPolicy);
        }
    }

    private static Task<IResult> QueryServiceOrdersAsync(
        HttpContext ctx,
        SqlConnectionFactory db,
        WatermarkSnapshotCache snapshotCache,
        string? accountNumber,
        string? supportStatus,
        string? visitStatus,
        string? assignedEmail,
        int? assignedTeamId,
        int? assignedUserId,
        string? barangay,
        string? city,
        DateTime? fromDate,
        DateTime? toDate,
        bool forcePaged,
        CancellationToken ct)
    {
        var paging = PaginationParams.FromQuery(ctx.Request.Query);
        var filter = new SqlFilterBuilder();
        filter.AddEquals("accountNumber", "AccountNumber", accountNumber);
        filter.AddEquals("SupportStatus", "SupportStatus", supportStatus);
        filter.AddEquals("VisitStatus", "VisitStatus", visitStatus);
        filter.AddEquals("AssignedEmail", "AssignedEmail", assignedEmail);
        filter.AddEquals("Barangay", "Barangay", barangay);
        filter.AddEquals("City", "City", city);
        AssignmentsEndpoints.AddWorkAssignmentFilter(filter, "SERVICE_ORDER", TableName, "id", assignedTeamId, assignedUserId);
        var hasSearchId = filter.AddDateRangeAndSearchWithId(
            "createdDate",
            fromDate,
            toDate,
            paging.Search,
            "id",
            ["accountNumber", "FullName", "Username", "Concern", "ContactNumber"]);

        var orderBy = OrderByHelper.PrioritizeExactId(
            OrderByHelper.Resolve(paging.SortBy, paging.SortDir, SortAllowlist, "ORDER BY id DESC", tieBreakerColumnSql: "id"),
            "id",
            hasSearchId);
        return ReadQueryExecutor.ExecuteListAsync<ServiceOrderDto>(
            ctx, db, SelectColumns, TableName, filter.BuildWhere(), orderBy, filter.Parameters, paging, forcePaged,
            snapshotCache: snapshotCache, cacheKey: "ServiceOrders", watermarkSql: WatermarkSql, keyColumnSql: "id", ct: ct);
    }
}
