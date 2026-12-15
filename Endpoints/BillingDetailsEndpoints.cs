using Dapper;
using Microsoft.AspNetCore.Mvc;
using SwitchReadApi.Common;
using SwitchReadApi.Data;
using SwitchReadApi.Models;

namespace SwitchReadApi.Endpoints;

public static class BillingDetailsEndpoints
{
    public const string BillingDetailsCacheTag = "billingdetails";
    private const string TableName = "dbo.BILLING_DETAILS";

    private const string SelectColumns = """
        ID AS Id,
        ACCOUNTNO AS AccountNo,
        DATEINSTALLED AS DateInstalled,
        FULLNAME AS FullName,
        CONTACTNUMBER AS ContactNumber,
        EMAIL_ADDRESS AS EmailAddress,
        ADDRESS AS Address,
        LOCATION AS Location,
        [PLAN] AS [Plan],
        PROVIDER AS Provider,
        ACCOUNTBALANCE AS AccountBalance,
        BALANCEUPDATEDATE AS BalanceUpdateDate,
        USERNAME AS Username,
        CONNECTIONTYPE AS ConnectionType,
        [ROUTER/MODEMSN] AS RouterModemSn,
        IP AS Ip,
        LCP AS Lcp,
        NAP AS Nap,
        PORT AS Port,
        VLAN AS Vlan,
        LCPNAP AS LcpNap,
        STATUS AS Status,
        [GROUP] AS [Group],
        SPLYNX_ID AS SplynxId,
        MIKROTIK_ID AS MikrotikId,
        MODIFIEDBY AS ModifiedBy,
        MODIFIEDDATE AS ModifiedDate,
        USEREMAIL AS UserEmail,
        BILLINGDAY AS BillingDay,
        BILLINGSTATUS AS BillingStatus,
        DELIVERYSTATUS AS DeliveryStatus,
        ROUTERMODEL AS RouterModel,
        BARANGAY AS Barangay,
        CITY AS City,
        REGION AS Region,
        LCPNAPPORT AS LcpNapPort,
        USAGETYPE AS UsageType,
        RENTER AS Renter,
        ATTACHMENT1 AS Attachment1,
        ATTACHMENT2 AS Attachment2,
        ATTACHMENT3 AS Attachment3,
        REFERREDBY AS ReferredBy,
        SECONDCONTACTNUMBER AS SecondContactNumber,
        ADDRESSCOORDINATES AS AddressCoordinates,
        REFERRERSACCOUNTNUMBER AS ReferrersAccountNumber
        """;

    private static readonly IReadOnlyDictionary<string, string> SortAllowlist =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["id"] = "ID",
            ["accountNo"] = "ACCOUNTNO",
            ["fullName"] = "FULLNAME",
            ["username"] = "USERNAME",
            ["status"] = "STATUS",
            ["billingStatus"] = "BILLINGSTATUS",
            ["billingDay"] = "BILLINGDAY",
            ["accountBalance"] = "ACCOUNTBALANCE",
            ["dateInstalled"] = "DATEINSTALLED",
            ["plan"] = "[PLAN]",
            ["barangay"] = "BARANGAY",
            ["city"] = "CITY",
            ["lcpNap"] = "LCPNAP",
            ["modifiedDate"] = "MODIFIEDDATE"
        };

    private const string WatermarkSql =
        "SELECT CONCAT(COUNT(*), '|', ISNULL(MAX(ID), 0), '|', ISNULL(CAST(CAST(MAX(RowVersion) AS bigint) AS varchar(30)), ''), '|', ISNULL(CONVERT(varchar(30), MAX(MODIFIEDDATE), 126), '')) FROM dbo.BILLING_DETAILS";

    public static void MapBillingDetailsEndpoints(this IEndpointRouteBuilder app)
    {
        MapGroup(app.MapGroup("/api/BillingDetails").WithTags("BillingDetails"), defaultPaged: false);
        MapGroup(app.MapGroup("/api/v2/BillingDetails").WithTags("BillingDetails v2"), defaultPaged: true);
    }

    private static void MapGroup(RouteGroupBuilder group, bool defaultPaged)
    {
        var listPolicy = defaultPaged ? "BillingDetailsList" : "PagedList";
        var itemPolicy = defaultPaged ? "BillingDetailsItem" : "SingleItem";

        var baseGet = group.MapGet("/", (
            HttpContext ctx,
            SqlConnectionFactory db,
            WatermarkSnapshotCache snapshotCache,
            [FromQuery] string? accountNo,
            [FromQuery] string? status,
            [FromQuery] string? billingStatus,
            [FromQuery] string? username,
            [FromQuery] string? barangay,
            [FromQuery] string? plan,
            [FromQuery] string? city,
            [FromQuery] string? lcpNap,
            [FromQuery] string? connectionType,
            [FromQuery] int? billingDay,
            [FromQuery] DateTime? fromDate,
            [FromQuery] DateTime? toDate,
            CancellationToken ct) =>
            QueryBillingDetailsAsync(
                ctx, db, snapshotCache, accountNo, status, billingStatus, username, barangay, plan,
                city, lcpNap, connectionType, billingDay, fromDate, toDate, forcePaged: defaultPaged, ct));

        if (defaultPaged)
        {
            baseGet.CacheOutput(listPolicy);
        }
        else
        {
            baseGet.CacheOutput("V1QueryOnly");
        }

        group.MapGet("/paged", (
            HttpContext ctx,
            SqlConnectionFactory db,
            WatermarkSnapshotCache snapshotCache,
            [FromQuery] string? accountNo,
            [FromQuery] string? status,
            [FromQuery] string? billingStatus,
            [FromQuery] string? username,
            [FromQuery] string? barangay,
            [FromQuery] string? plan,
            [FromQuery] string? city,
            [FromQuery] string? lcpNap,
            [FromQuery] string? connectionType,
            [FromQuery] int? billingDay,
            [FromQuery] DateTime? fromDate,
            [FromQuery] DateTime? toDate,
            CancellationToken ct) =>
            QueryBillingDetailsAsync(
                ctx, db, snapshotCache, accountNo, status, billingStatus, username, barangay, plan,
                city, lcpNap, connectionType, billingDay, fromDate, toDate, forcePaged: true, ct))
            .CacheOutput(listPolicy);

        if (defaultPaged)
        {
            group.MapGet("/summary", async (SqlConnectionFactory db, CancellationToken ct) =>
            {
                await using var conn = db.CreateConnection();
                await conn.OpenAsync(ct);

                var sql = $"""
                    SELECT
                        COUNT(*) AS TotalSubscribers,
                        CAST(ISNULL(SUM(ISNULL(ACCOUNTBALANCE, 0)), 0) AS decimal(18,2)) AS TotalAccountBalance
                    FROM {TableName};

                    SELECT ISNULL(NULLIF(LTRIM(RTRIM(STATUS)), ''), 'Unassigned') AS [Key], COUNT(*) AS [Count]
                    FROM {TableName}
                    GROUP BY ISNULL(NULLIF(LTRIM(RTRIM(STATUS)), ''), 'Unassigned')
                    ORDER BY [Count] DESC;

                    SELECT ISNULL(NULLIF(LTRIM(RTRIM(BILLINGSTATUS)), ''), 'Unassigned') AS [Key], COUNT(*) AS [Count]
                    FROM {TableName}
                    GROUP BY ISNULL(NULLIF(LTRIM(RTRIM(BILLINGSTATUS)), ''), 'Unassigned')
                    ORDER BY [Count] DESC;

                    SELECT ISNULL(NULLIF(LTRIM(RTRIM([PLAN])), ''), 'Unassigned') AS [Key], COUNT(*) AS [Count]
                    FROM {TableName}
                    GROUP BY ISNULL(NULLIF(LTRIM(RTRIM([PLAN])), ''), 'Unassigned')
                    ORDER BY [Count] DESC;

                    SELECT ISNULL(NULLIF(LTRIM(RTRIM(BARANGAY)), ''), 'Unassigned') AS [Key], COUNT(*) AS [Count]
                    FROM {TableName}
                    GROUP BY ISNULL(NULLIF(LTRIM(RTRIM(BARANGAY)), ''), 'Unassigned')
                    ORDER BY [Count] DESC;
                    """;

                using var multi = await conn.QueryMultipleAsync(
                    new CommandDefinition(sql, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

                var totals = await multi.ReadSingleAsync<BillingTotalsRow>();
                var byStatus = (await multi.ReadAsync<CountBucketDto>()).AsList();
                var byBillingStatus = (await multi.ReadAsync<CountBucketDto>()).AsList();
                var byPlan = (await multi.ReadAsync<CountBucketDto>()).AsList();
                var byBarangay = (await multi.ReadAsync<CountBucketDto>()).AsList();

                return Results.Ok(new BillingDetailsSummaryDto(
                    totals.TotalSubscribers,
                    totals.TotalAccountBalance,
                    byStatus,
                    byBillingStatus,
                    byPlan,
                    byBarangay));
            }).CacheOutput(listPolicy);
        }

        group.MapGet("/{id:int}", async (int id, SqlConnectionFactory db, CancellationToken ct) =>
        {
            await using var conn = db.CreateConnection();
            await conn.OpenAsync(ct);

            var sql = $"SELECT TOP 1 {SelectColumns} FROM {TableName} WHERE ID = @Id;";
            var item = await conn.QueryFirstOrDefaultAsync<BillingDetailDto>(
                new CommandDefinition(sql, new { Id = id }, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

            return item is null ? Results.NotFound() : Results.Ok(item);
        }).CacheOutput(itemPolicy);
    }

    private static Task<IResult> QueryBillingDetailsAsync(
        HttpContext ctx,
        SqlConnectionFactory db,
        WatermarkSnapshotCache snapshotCache,
        string? accountNo,
        string? status,
        string? billingStatus,
        string? username,
        string? barangay,
        string? plan,
        string? city,
        string? lcpNap,
        string? connectionType,
        int? billingDay,
        DateTime? fromDate,
        DateTime? toDate,
        bool forcePaged,
        CancellationToken ct)
    {
        var paging = PaginationParams.FromQuery(ctx.Request.Query);
        var filter = new SqlFilterBuilder();
        filter.AddEquals("ACCOUNTNO", "AccountNo", accountNo);
        filter.AddEquals("STATUS", "Status", status);
        filter.AddEquals("BILLINGSTATUS", "BillingStatus", billingStatus);
        filter.AddEquals("USERNAME", "Username", username);
        filter.AddEquals("BARANGAY", "Barangay", barangay);
        filter.AddEquals("[PLAN]", "Plan", plan);
        filter.AddEquals("CITY", "City", city);
        filter.AddEquals("LCPNAP", "LcpNap", lcpNap);
        filter.AddEquals("CONNECTIONTYPE", "ConnectionType", connectionType);
        filter.AddEqualsInt("BILLINGDAY", "BillingDay", billingDay);
        var hasSearchId = filter.AddDateRangeAndSearchWithId(
            "DATEINSTALLED",
            fromDate,
            toDate,
            paging.Search,
            "ID",
            ["ACCOUNTNO", "FULLNAME", "USERNAME", "CONTACTNUMBER", "[ROUTER/MODEMSN]", "IP"]);

        var orderBy = OrderByHelper.PrioritizeExactId(
            OrderByHelper.Resolve(paging.SortBy, paging.SortDir, SortAllowlist, "ORDER BY ID DESC", tieBreakerColumnSql: "ID"),
            "ID",
            hasSearchId);

        // Unpaginated GET /api/BillingDetails returns { "billingDetails": [...] } to match App.Api.dll
        return ReadQueryExecutor.ExecuteListAsync<BillingDetailDto>(
            ctx,
            db,
            SelectColumns,
            TableName,
            filter.BuildWhere(),
            orderBy,
            filter.Parameters,
            paging,
            forcePaged,
            unpagedWrapper: items => new { billingDetails = items },
            snapshotCache: snapshotCache,
            cacheKey: "BillingDetails",
            watermarkSql: WatermarkSql,
            keyColumnSql: "ID",
            ct: ct);
    }

    private sealed class BillingTotalsRow
    {
        public int TotalSubscribers { get; set; }
        public decimal TotalAccountBalance { get; set; }
    }
}
