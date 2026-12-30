using Dapper;
using Microsoft.AspNetCore.Mvc;
using SwitchReadApi.Common;
using SwitchReadApi.Data;
using SwitchReadApi.Models;

namespace SwitchReadApi.Endpoints;

public static class RadiusUserEndpoints
{
    public const string RadiusUserCacheTag = "radiususer";
    private const string JoinFromSql = "dbo.BILLING_DETAILS b LEFT JOIN dbo.RadiusUser r ON r.name = b.USERNAME";

    private const string RadiusSelectColumns = """
        r.id AS Id,
        r.attributes AS Attributes,
        r.disabled AS Disabled,
        r.[group] AS [Group],
        r.name AS Name,
        r.otp_secret AS OtpSecret,
        r.password AS Password,
        r.shared_users AS SharedUsers,
        r.DateCreated AS DateCreated,
        r.DateModified AS DateModified,
        r.ModifiedBy AS ModifiedBy
        """;

    // Must start with b.ID AS Id (and contain no subsequent column named Id) so Dapper splitOn: "Id" splits cleanly.
    private const string BillingSelectColumns = """
        b.ID AS Id,
        b.ACCOUNTNO AS AccountNo,
        b.DATEINSTALLED AS DateInstalled,
        b.FULLNAME AS FullName,
        b.CONTACTNUMBER AS ContactNumber,
        b.EMAIL_ADDRESS AS EmailAddress,
        b.ADDRESS AS Address,
        b.LOCATION AS Location,
        b.[PLAN] AS [Plan],
        b.PROVIDER AS Provider,
        b.ACCOUNTBALANCE AS AccountBalance,
        b.BALANCEUPDATEDATE AS BalanceUpdateDate,
        b.USERNAME AS Username,
        b.CONNECTIONTYPE AS ConnectionType,
        b.[ROUTER/MODEMSN] AS RouterModemSn,
        b.IP AS Ip,
        b.LCP AS Lcp,
        b.NAP AS Nap,
        b.PORT AS Port,
        b.VLAN AS Vlan,
        b.LCPNAP AS LcpNap,
        b.STATUS AS Status,
        b.[GROUP] AS [Group],
        b.SPLYNX_ID AS SplynxId,
        b.MIKROTIK_ID AS MikrotikId,
        b.MODIFIEDBY AS ModifiedBy,
        b.MODIFIEDDATE AS ModifiedDate,
        b.USEREMAIL AS UserEmail,
        b.BILLINGDAY AS BillingDay,
        b.BILLINGSTATUS AS BillingStatus,
        b.DELIVERYSTATUS AS DeliveryStatus,
        b.ROUTERMODEL AS RouterModel,
        b.BARANGAY AS Barangay,
        b.CITY AS City,
        b.REGION AS Region,
        b.LCPNAPPORT AS LcpNapPort,
        b.USAGETYPE AS UsageType,
        b.RENTER AS Renter,
        b.ATTACHMENT1 AS Attachment1,
        b.ATTACHMENT2 AS Attachment2,
        b.ATTACHMENT3 AS Attachment3,
        b.REFERREDBY AS ReferredBy,
        b.SECONDCONTACTNUMBER AS SecondContactNumber,
        b.ADDRESSCOORDINATES AS AddressCoordinates,
        b.REFERRERSACCOUNTNUMBER AS ReferrersAccountNumber,
        b.Created AS Created,
        b.CreatedBy AS CreatedBy,
        b.LastModified AS LastModified,
        b.LastModifiedBy AS LastModifiedBy
        """;

    private const string FullSelectColumns = $"{RadiusSelectColumns},\n        {BillingSelectColumns}";

    private const string WatermarkSql = """
        SELECT CONCAT(
            (SELECT COUNT(*) FROM dbo.RadiusUser), '|',
            ISNULL((SELECT MAX(id) FROM dbo.RadiusUser), ''), '|',
            ISNULL((SELECT CONVERT(varchar(30), MAX(DateModified), 126) FROM dbo.RadiusUser), ''), '|',
            ISNULL((SELECT SUM(CASE WHEN disabled = 1 THEN 1 ELSE 0 END) FROM dbo.RadiusUser), 0), '|',
            (SELECT COUNT(*) FROM dbo.BILLING_DETAILS), '|',
            ISNULL((SELECT MAX(ID) FROM dbo.BILLING_DETAILS), 0), '|',
            ISNULL((SELECT CAST(CAST(MAX(RowVersion) AS bigint) AS varchar(30)) FROM dbo.BILLING_DETAILS), ''), '|',
            ISNULL((SELECT CONVERT(varchar(30), MAX(MODIFIEDDATE), 126) FROM dbo.BILLING_DETAILS), '')
        )
        """;

    private static readonly IReadOnlyDictionary<string, string> SortAllowlist =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["id"] = "b.ID",
            ["radiusId"] = "r.id",
            ["name"] = "COALESCE(NULLIF(r.name, N''), b.USERNAME)",
            ["username"] = "b.USERNAME",
            ["group"] = "COALESCE(NULLIF(r.[group], N''), b.[GROUP])",
            ["disabled"] = "r.disabled",
            ["dateCreated"] = "r.DateCreated",
            ["dateModified"] = "r.DateModified",
            ["accountNo"] = "b.ACCOUNTNO",
            ["fullName"] = "b.FULLNAME",
            ["status"] = "b.STATUS",
            ["billingStatus"] = "b.BILLINGSTATUS",
            ["plan"] = "b.[PLAN]",
            ["barangay"] = "b.BARANGAY",
            ["city"] = "b.CITY",
            ["lcpNap"] = "b.LCPNAP",
            ["accountBalance"] = "b.ACCOUNTBALANCE",
            ["billingDay"] = "b.BILLINGDAY",
            ["dateInstalled"] = "b.DATEINSTALLED"
        };

    public static void MapRadiusUserEndpoints(this IEndpointRouteBuilder app)
    {
        MapGroup(app.MapGroup("/api/RadiusUser").WithTags("RadiusUser"), defaultPaged: false);
        MapGroup(app.MapGroup("/api/v2/RadiusUser").WithTags("RadiusUser v2"), defaultPaged: true);
    }

    private static void MapGroup(RouteGroupBuilder group, bool defaultPaged)
    {
        var baseGet = group.MapGet("/", (
            HttpContext ctx,
            SqlConnectionFactory db,
            WatermarkSnapshotCache snapshotCache,
            [FromQuery] string? name,
            [FromQuery] string? username,
            [FromQuery] string? accountNo,
            [FromQuery] string? group,
            [FromQuery] bool? disabled,
            [FromQuery] string? status,
            [FromQuery] string? billingStatus,
            [FromQuery] string? barangay,
            [FromQuery] string? city,
            [FromQuery] string? plan,
            [FromQuery] string? lcpNap,
            [FromQuery] bool? includeSecrets,
            CancellationToken ct) =>
            QueryRadiusUsersAsync(
                ctx, db, snapshotCache, name, username, accountNo, group, disabled,
                status, billingStatus, barangay, city, plan, lcpNap, includeSecrets,
                forcePaged: defaultPaged, ct));

        baseGet.CacheOutput(defaultPaged ? "RadiusUserList" : "V1QueryOnly");

        group.MapGet("/paged", (
            HttpContext ctx,
            SqlConnectionFactory db,
            WatermarkSnapshotCache snapshotCache,
            [FromQuery] string? name,
            [FromQuery] string? username,
            [FromQuery] string? accountNo,
            [FromQuery] string? group,
            [FromQuery] bool? disabled,
            [FromQuery] string? status,
            [FromQuery] string? billingStatus,
            [FromQuery] string? barangay,
            [FromQuery] string? city,
            [FromQuery] string? plan,
            [FromQuery] string? lcpNap,
            [FromQuery] bool? includeSecrets,
            CancellationToken ct) =>
            QueryRadiusUsersAsync(
                ctx, db, snapshotCache, name, username, accountNo, group, disabled,
                status, billingStatus, barangay, city, plan, lcpNap, includeSecrets,
                forcePaged: true, ct))
            .CacheOutput(defaultPaged ? "RadiusUserList" : "PagedList");

        if (defaultPaged)
        {
            group.MapGet("/summary", async (SqlConnectionFactory db, CancellationToken ct) =>
            {
                await using var conn = db.CreateConnection();
                await conn.OpenAsync(ct);

                var sql = $"""
                    SELECT
                        COUNT(*) AS TotalUsers,
                        SUM(CASE WHEN r.disabled = 0 OR r.disabled IS NULL THEN 1 ELSE 0 END) AS EnabledCount,
                        SUM(CASE WHEN r.disabled = 1 THEN 1 ELSE 0 END) AS DisabledCount
                    FROM {JoinFromSql};

                    SELECT ISNULL(NULLIF(LTRIM(RTRIM(COALESCE(NULLIF(LTRIM(RTRIM(r.[group])), ''), b.[GROUP]))), ''), 'Unassigned') AS [Key], COUNT(*) AS [Count]
                    FROM {JoinFromSql}
                    GROUP BY ISNULL(NULLIF(LTRIM(RTRIM(COALESCE(NULLIF(LTRIM(RTRIM(r.[group])), ''), b.[GROUP]))), ''), 'Unassigned')
                    ORDER BY [Count] DESC;

                    SELECT ISNULL(NULLIF(LTRIM(RTRIM(b.STATUS)), ''), 'Unassigned') AS [Key], COUNT(*) AS [Count]
                    FROM {JoinFromSql}
                    GROUP BY ISNULL(NULLIF(LTRIM(RTRIM(b.STATUS)), ''), 'Unassigned')
                    ORDER BY [Count] DESC;

                    SELECT ISNULL(NULLIF(LTRIM(RTRIM(b.BILLINGSTATUS)), ''), 'Unassigned') AS [Key], COUNT(*) AS [Count]
                    FROM {JoinFromSql}
                    GROUP BY ISNULL(NULLIF(LTRIM(RTRIM(b.BILLINGSTATUS)), ''), 'Unassigned')
                    ORDER BY [Count] DESC;

                    SELECT ISNULL(NULLIF(LTRIM(RTRIM(b.[PLAN])), ''), 'Unassigned') AS [Key], COUNT(*) AS [Count]
                    FROM {JoinFromSql}
                    GROUP BY ISNULL(NULLIF(LTRIM(RTRIM(b.[PLAN])), ''), 'Unassigned')
                    ORDER BY [Count] DESC;
                    """;

                using var multi = await conn.QueryMultipleAsync(
                    new CommandDefinition(sql, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

                var totals = await multi.ReadSingleAsync<RadiusTotalsRow>();
                var byGroup = (await multi.ReadAsync<CountBucketDto>()).AsList();
                var byStatus = (await multi.ReadAsync<CountBucketDto>()).AsList();
                var byBillingStatus = (await multi.ReadAsync<CountBucketDto>()).AsList();
                var byPlan = (await multi.ReadAsync<CountBucketDto>()).AsList();

                return Results.Ok(new RadiusUserSummaryDto(
                    totals.TotalUsers,
                    totals.EnabledCount,
                    totals.DisabledCount,
                    byGroup,
                    byStatus,
                    byBillingStatus,
                    byPlan));
            }).CacheOutput("RadiusUserList");
        }

        group.MapGet("/{key}", async (
            string key,
            [FromQuery] bool? includeSecrets,
            SqlConnectionFactory db,
            CancellationToken ct) =>
        {
            await using var conn = db.CreateConnection();
            await conn.OpenAsync(ct);

            var sql = $"""
                SELECT TOP 1
                    {FullSelectColumns}
                FROM {JoinFromSql}
                WHERE b.USERNAME = @Key
                   OR r.name = @Key
                   OR r.id = @Key
                   OR CAST(b.ACCOUNTNO AS NVARCHAR(100)) = @Key
                   OR (TRY_CAST(@Key AS INT) IS NOT NULL AND b.ID = TRY_CAST(@Key AS INT));
                """;

            var stripPassword = includeSecrets == false;
            var stripOtpSecret = includeSecrets != true;
            var items = await conn.QueryAsync<RadiusUserRecordDto?, RadiusBillingDetailDto, RadiusUserItemDto>(
                new CommandDefinition(sql, new { Key = key }, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct),
                (ru, bd) => MapItem(ru, bd, stripPassword, stripOtpSecret),
                splitOn: "Id");

            var item = items.FirstOrDefault();
            return item is null ? Results.NotFound() : Results.Ok(item);
        }).CacheOutput(defaultPaged ? "RadiusUserItem" : "SingleItem");
    }

    private static async Task<IResult> QueryRadiusUsersAsync(
        HttpContext ctx,
        SqlConnectionFactory db,
        WatermarkSnapshotCache snapshotCache,
        string? name,
        string? username,
        string? accountNo,
        string? group,
        bool? disabled,
        string? status,
        string? billingStatus,
        string? barangay,
        string? city,
        string? plan,
        string? lcpNap,
        bool? includeSecrets,
        bool forcePaged,
        CancellationToken ct)
    {
        var paging = PaginationParams.FromQuery(ctx.Request.Query);
        var filter = new SqlFilterBuilder();
        filter.AddEquals("COALESCE(NULLIF(r.name, N''), b.USERNAME)", "Name", name);
        filter.AddEquals("b.USERNAME", "Username", username);
        filter.AddEquals("b.ACCOUNTNO", "AccountNo", accountNo);
        if (!string.IsNullOrWhiteSpace(group))
        {
            filter.AddRawCondition("COALESCE(NULLIF(LTRIM(RTRIM(r.[group])), N''), b.[GROUP]) = @Group");
            filter.Parameters.Add("Group", group.Trim());
        }
        if (disabled == false)
        {
            filter.AddRawCondition("(r.disabled = 0 OR r.disabled IS NULL)");
        }
        else if (disabled == true)
        {
            filter.AddEqualsBool("r.disabled", "Disabled", true);
        }
        filter.AddEquals("b.STATUS", "Status", status);
        filter.AddEquals("b.BILLINGSTATUS", "BillingStatus", billingStatus);
        filter.AddEquals("b.BARANGAY", "Barangay", barangay);
        filter.AddEquals("b.CITY", "City", city);
        filter.AddEquals("b.[PLAN]", "Plan", plan);
        filter.AddEquals("b.LCPNAP", "LcpNap", lcpNap);
        var hasSearchId = filter.AddDateRangeAndSearchWithId(
            dateColumnSql: null,
            fromDate: null,
            toDate: null,
            paging.Search,
            "b.ID",
            ["b.USERNAME", "r.name", "b.ACCOUNTNO", "b.FULLNAME", "b.CONTACTNUMBER", "b.[ROUTER/MODEMSN]", "b.IP", "r.[group]", "b.[GROUP]"]);

        var whereSql = filter.BuildWhere();
        var orderBy = OrderByHelper.PrioritizeExactId(
            OrderByHelper.Resolve(paging.SortBy, paging.SortDir, SortAllowlist, "ORDER BY b.ID DESC", tieBreakerColumnSql: "b.ID"),
            "b.ID",
            hasSearchId);
        var stripPassword = includeSecrets == false;
        var stripOtpSecret = includeSecrets != true;

        if (!forcePaged &&
            !paging.IsPagedRequested &&
            string.IsNullOrEmpty(whereSql) &&
            paging.SortBy is null &&
            !stripPassword &&
            stripOtpSecret)
        {
            var fullSql = $"SELECT {FullSelectColumns} FROM {JoinFromSql} ORDER BY b.ID DESC;";
            return await snapshotCache.ExecuteSnapshotAsync<RadiusUserItemDto>(
                ctx,
                db,
                "RadiusUser",
                WatermarkSql,
                async (conn, token) =>
                {
                    var rows = await conn.QueryAsync<RadiusUserRecordDto?, RadiusBillingDetailDto, RadiusUserItemDto>(
                        new CommandDefinition(fullSql, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: token),
                        static (ru, bd) => MapItem(ru, bd, stripPassword: false, stripOtpSecret: true),
                        splitOn: "Id");
                    return rows.AsList();
                },
                paging.Fresh,
                ct: ct);
        }

        await using var conn = db.CreateConnection();
        await conn.OpenAsync(ct);

        if (forcePaged || paging.IsPagedRequested)
        {
            filter.Parameters.Add("Offset", paging.Offset);
            filter.Parameters.Add("PageSize", paging.PageSize);

            var sql = $"""
                SELECT COUNT(*) FROM {JoinFromSql} {whereSql};
                WITH PageKeys AS (
                    SELECT b.ID AS BillingId, r.id AS RadiusId
                    FROM {JoinFromSql}
                    {whereSql}
                    {orderBy}
                    OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY
                )
                SELECT {FullSelectColumns}
                FROM PageKeys pk
                INNER JOIN dbo.BILLING_DETAILS b ON b.ID = pk.BillingId
                LEFT JOIN dbo.RadiusUser r ON r.id = pk.RadiusId
                {orderBy};
                """;

            using var multi = await conn.QueryMultipleAsync(
                new CommandDefinition(sql, filter.Parameters, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

            var totalCount = await multi.ReadSingleAsync<int>();
            var items = multi.Read<RadiusUserRecordDto?, RadiusBillingDetailDto, RadiusUserItemDto>(
                (ru, bd) => MapItem(ru, bd, stripPassword, stripOtpSecret),
                splitOn: "Id").AsList();

            ctx.Response.Headers["X-Total-Count"] = totalCount.ToString();
            return Results.Ok(PagedResult<RadiusUserItemDto>.Create(items, paging.PageNumber, paging.PageSize, totalCount));
        }
        else
        {
            var sql = $"SELECT {FullSelectColumns} FROM {JoinFromSql} {whereSql} {orderBy};";
            var items = (await conn.QueryAsync<RadiusUserRecordDto?, RadiusBillingDetailDto, RadiusUserItemDto>(
                new CommandDefinition(sql, filter.Parameters, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct),
                (ru, bd) => MapItem(ru, bd, stripPassword, stripOtpSecret),
                splitOn: "Id")).AsList();

            ctx.Response.Headers["X-Total-Count"] = items.Count.ToString();
            return Results.Ok(items);
        }
    }

    private static RadiusUserItemDto MapItem(RadiusUserRecordDto? ru, RadiusBillingDetailDto bd, bool stripPassword, bool stripOtpSecret)
    {
        var radius = ru ?? new RadiusUserRecordDto
        {
            Id = null,
            Name = bd.Username,
            Group = bd.Group,
            Disabled = false,
            SharedUsers = 1
        };

        if (stripPassword)
        {
            radius.Password = null;
        }

        if (stripOtpSecret)
        {
            radius.OtpSecret = null;
        }

        return new RadiusUserItemDto
        {
            RadiusUser = radius,
            BillingDetails = bd
        };
    }

    private sealed class RadiusTotalsRow
    {
        public int TotalUsers { get; set; }
        public int EnabledCount { get; set; }
        public int DisabledCount { get; set; }
    }
}
