using Dapper;
using Microsoft.AspNetCore.Mvc;
using SwitchReadApi.Common;
using SwitchReadApi.Data;
using SwitchReadApi.Models;

namespace SwitchReadApi.Endpoints;

public static class ApplicationsEndpoints
{
    private const string TableName = "dbo.Application";

    private const string SelectColumns = """
        Id AS Id,
        [Timestamp] AS DateTime,
        EmailAddress AS EmailAddress,
        Region AS Region,
        City AS City,
        Barangay AS Barangay,
        ReferredBy AS ReferredBy,
        FirstName AS FirstName,
        MiddleName AS MiddleName,
        LastName AS LastName,
        MobileNumber AS MobileNumber,
        SecondaryMobileNumber AS SecondaryMobileNumber,
        InstallationAddress AS InstallationAddress,
        Landmark AS Landmark,
        DesiredPlan AS DesiredPlan,
        ProofOfBilling AS ProofOfBilling,
        GovernmentValidId AS GovernmentValidId,
        SecondGovernmentValidId AS SecondGovernmentValidId,
        HouseFrontPicture AS HouseFrontPicture,
        TermsAndConditionsAgreement AS TermsAndConditionsAgreement,
        FirstNearestLandmark AS FirstNearestLandmark,
        SecondNearestLandmark AS SecondNearestLandmark,
        ApplicablePromo AS ApplicablePromo,
        DocumentPicture AS DocumentPicture,
        CAST(N'' AS nvarchar(1)) AS Barangay1,
        CAST(N'' AS nvarchar(1)) AS Barangay2,
        CAST(N'' AS nvarchar(1)) AS PictureOfStatementBillingFromOtherProvider,
        ReferrersAccountNumber AS ReferrersAccountNumber,
        ApplyingFor AS ApplyingFor,
        Status AS Status,
        VisitBy AS VisitBy,
        VisitWith AS VisitWith,
        VisitWithOther AS VisitWithOther,
        Remarks AS Remarks,
        ModifiedBy AS ModifiedBy,
        ModifiedDate AS ModifiedDate,
        UserEmail AS UserEmail,
        applicationid AS Applicationid
        """;

    private static readonly IReadOnlyDictionary<string, string> SortAllowlist =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["id"] = "Id",
            ["applicationid"] = "applicationid",
            ["status"] = "Status",
            ["firstName"] = "FirstName",
            ["lastName"] = "LastName",
            ["barangay"] = "Barangay",
            ["city"] = "City",
            ["dateTime"] = "TRY_CONVERT(datetime2, LEFT([Timestamp], 19))"
        };

    private const string WatermarkSql =
        "SELECT CONCAT(COUNT(*), '|', ISNULL(MAX(Id), 0), '|', ISNULL(MAX(ModifiedDate), N''), '|', ISNULL(MAX([Timestamp]), N'')) FROM dbo.Application";

    public static void MapApplicationsEndpoints(this IEndpointRouteBuilder app)
    {
        MapGroup(app.MapGroup("/api/Applications").WithTags("Applications"), defaultPaged: false);
        MapGroup(app.MapGroup("/api/v2/Applications").WithTags("Applications v2"), defaultPaged: true);
    }

    private static void MapGroup(RouteGroupBuilder group, bool defaultPaged)
    {
        var listPolicy = defaultPaged ? "PagedList" : "UnpagedList";

        var baseGet = group.MapGet("/", (
            HttpContext ctx,
            SqlConnectionFactory db,
            WatermarkSnapshotCache snapshotCache,
            [FromQuery] string? status,
            [FromQuery] DateTime? fromDate,
            [FromQuery] DateTime? toDate,
            [FromQuery] string? barangay,
            [FromQuery] string? city,
            CancellationToken ct) =>
            QueryApplicationsAsync(ctx, db, snapshotCache, status, fromDate, toDate, barangay, city, forcePaged: defaultPaged, ct));

        if (defaultPaged)
        {
            baseGet.CacheOutput("PagedList");
        }

        group.MapGet("/paged", (
            HttpContext ctx,
            SqlConnectionFactory db,
            WatermarkSnapshotCache snapshotCache,
            [FromQuery] string? status,
            [FromQuery] DateTime? fromDate,
            [FromQuery] DateTime? toDate,
            [FromQuery] string? barangay,
            [FromQuery] string? city,
            CancellationToken ct) =>
            QueryApplicationsAsync(ctx, db, snapshotCache, status, fromDate, toDate, barangay, city, forcePaged: true, ct))
            .CacheOutput("PagedList");

        if (defaultPaged)
        {
            group.MapGet("/summary", async (
                SqlConnectionFactory db,
                [FromQuery] DateTime? fromDate,
                [FromQuery] DateTime? toDate,
                [FromQuery] string? city,
                [FromQuery] string? barangay,
                CancellationToken ct) =>
            {
                var filter = new SqlFilterBuilder();
                filter.AddEquals("City", "City", city);
                filter.AddEquals("Barangay", "Barangay", barangay);
                filter.AddDateRange("TRY_CONVERT(datetime2, LEFT([Timestamp], 19))", fromDate, toDate);
                var whereSql = filter.BuildWhere();

                await using var conn = db.CreateConnection();
                await conn.OpenAsync(ct);

                var sql = $"""
                    SELECT COUNT(*) FROM {TableName} {whereSql};

                    SELECT ISNULL(NULLIF(LTRIM(RTRIM(Status)), N''), N'Unassigned') AS [Key], COUNT(*) AS [Count]
                    FROM {TableName} {whereSql}
                    GROUP BY ISNULL(NULLIF(LTRIM(RTRIM(Status)), N''), N'Unassigned')
                    ORDER BY [Count] DESC;

                    SELECT ISNULL(NULLIF(LTRIM(RTRIM(DesiredPlan)), N''), N'Unassigned') AS [Key], COUNT(*) AS [Count]
                    FROM {TableName} {whereSql}
                    GROUP BY ISNULL(NULLIF(LTRIM(RTRIM(DesiredPlan)), N''), N'Unassigned')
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
                var byPlan = (await multi.ReadAsync<CountBucketDto>()).AsList();
                var byCity = (await multi.ReadAsync<CountBucketDto>()).AsList();
                var byBarangay = (await multi.ReadAsync<CountBucketDto>()).AsList();

                return Results.Ok(new ApplicationsSummaryDto(total, byStatus, byPlan, byCity, byBarangay));
            }).CacheOutput("PagedList");
        }

        group.MapGet("/filter", (
            HttpContext ctx,
            SqlConnectionFactory db,
            WatermarkSnapshotCache snapshotCache,
            [FromQuery] string? status,
            [FromQuery] DateTime? fromDate,
            [FromQuery] DateTime? toDate,
            CancellationToken ct) =>
            QueryApplicationsAsync(ctx, db, snapshotCache, status, fromDate, toDate, barangay: null, city: null, forcePaged: defaultPaged, ct))
            .CacheOutput(listPolicy);

        group.MapGet("/{id}", async (string id, SqlConnectionFactory db, CancellationToken ct) =>
        {
            await using var conn = db.CreateConnection();
            await conn.OpenAsync(ct);

            var trimmed = id.Trim();
            var parameters = new DynamicParameters();
            parameters.Add("ApplicationId", trimmed);

            string whereSql;
            if (trimmed.Length <= 10 && int.TryParse(trimmed, out var numericId))
            {
                parameters.Add("Id", numericId);
                whereSql = "WHERE Id = @Id OR applicationid = @ApplicationId";
            }
            else
            {
                whereSql = "WHERE applicationid = @ApplicationId";
            }

            var sql = $"SELECT TOP 1 {SelectColumns} FROM {TableName} {whereSql};";
            var item = await conn.QueryFirstOrDefaultAsync<ApplicationDto>(
                new CommandDefinition(sql, parameters, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

            return item is null ? Results.NotFound() : Results.Ok(item);
        }).CacheOutput("SingleItem");
    }

    private static Task<IResult> QueryApplicationsAsync(
        HttpContext ctx,
        SqlConnectionFactory db,
        WatermarkSnapshotCache snapshotCache,
        string? status,
        DateTime? fromDate,
        DateTime? toDate,
        string? barangay,
        string? city,
        bool forcePaged,
        CancellationToken ct)
    {
        var paging = PaginationParams.FromQuery(ctx.Request.Query);
        var filter = new SqlFilterBuilder();
        filter.AddEquals("Status", "Status", status);
        filter.AddEquals("Barangay", "Barangay", barangay);
        filter.AddEquals("City", "City", city);
        var hasSearchId = filter.AddDateRangeAndSearchWithId(
            "TRY_CONVERT(datetime2, LEFT([Timestamp], 19))",
            fromDate,
            toDate,
            paging.Search,
            "Id",
            ["applicationid", "EmailAddress", "FirstName", "LastName", "MobileNumber"]);

        var orderBy = OrderByHelper.PrioritizeExactId(
            OrderByHelper.Resolve(paging.SortBy, paging.SortDir, SortAllowlist, "ORDER BY Id DESC"),
            "Id",
            hasSearchId);
        return ReadQueryExecutor.ExecuteListAsync<ApplicationDto>(
            ctx, db, SelectColumns, TableName, filter.BuildWhere(), orderBy, filter.Parameters, paging, forcePaged,
            snapshotCache: snapshotCache, cacheKey: "Applications", watermarkSql: WatermarkSql, ct: ct);
    }
}
