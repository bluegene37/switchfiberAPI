using Dapper;
using Microsoft.AspNetCore.Mvc;
using SwitchReadApi.Common;
using SwitchReadApi.Data;
using SwitchReadApi.Models;

namespace SwitchReadApi.Endpoints;

public static class DiscountsEndpoints
{
    private const string TableName = "dbo.Discounts";

    private const string SelectColumns = """
        id AS Id,
        FullName AS FullName,
        ContactNumber AS ContactNumber,
        EmailAddress AS EmailAddress,
        Address AS Address,
        COALESCE(Location, N'') AS Location,
        [Plan] AS [Plan],
        Provider AS Provider,
        DiscountID AS DiscountId,
        DiscountAmount AS DiscountAmount,
        DiscountStatus AS DiscountStatus,
        UsedDate AS UsedDate,
        ProcessedBy AS ProcessedBy,
        processdate AS ProcessDate,
        ApprovedBy AS ApprovedBy,
        ModifiedBy AS ModifiedBy,
        ModifiedDate AS ModifiedDate,
        UserEmail AS UserEmail,
        COALESCE(InvoiceUsed, N'') AS InvoiceUsed,
        Remarks AS Remarks,
        Remaining AS Remaining,
        Barangay AS Barangay,
        City AS City,
        createddate AS CreatedDate,
        createdby AS CreatedBy,
        discounttype_id AS DiscountTypeId,
        AccountNo AS AccountNo
        """;

    private static readonly IReadOnlyDictionary<string, string> SortAllowlist =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["id"] = "id",
            ["accountNo"] = "AccountNo",
            ["discountId"] = "DiscountID",
            ["discountStatus"] = "DiscountStatus",
            ["fullName"] = "FullName",
            ["createdDate"] = "createddate",
            ["usedDate"] = "UsedDate"
        };

    private const string WatermarkSql =
        "SELECT CONCAT(COUNT(*), '|', ISNULL(MAX(id), 0), '|', ISNULL(CONVERT(varchar(30), MAX(ModifiedDate), 126), ''), '|', ISNULL(CONVERT(varchar(30), MAX(UsedDate), 126), ''), '|', ISNULL(CONVERT(varchar(30), MAX(processdate), 126), '')) FROM dbo.Discounts";

    public static void MapDiscountsEndpoints(this IEndpointRouteBuilder app)
    {
        MapGroup(app.MapGroup("/api/Discounts").WithTags("Discounts"), defaultPaged: false);
        MapGroup(app.MapGroup("/api/v2/Discounts").WithTags("Discounts v2"), defaultPaged: true);
    }

    private static void MapGroup(RouteGroupBuilder group, bool defaultPaged)
    {
        var baseGet = group.MapGet("/", (
            HttpContext ctx,
            SqlConnectionFactory db,
            WatermarkSnapshotCache snapshotCache,
            [FromQuery] string? accountNo,
            [FromQuery] string? discountStatus,
            [FromQuery] string? barangay,
            [FromQuery] string? city,
            [FromQuery] DateTime? fromDate,
            [FromQuery] DateTime? toDate,
            CancellationToken ct) =>
            QueryDiscountsAsync(ctx, db, snapshotCache, accountNo, discountStatus, barangay, city, fromDate, toDate, forcePaged: defaultPaged, ct));

        if (defaultPaged)
        {
            baseGet.CacheOutput("PagedList");
        }

        group.MapGet("/paged", (
            HttpContext ctx,
            SqlConnectionFactory db,
            WatermarkSnapshotCache snapshotCache,
            [FromQuery] string? accountNo,
            [FromQuery] string? discountStatus,
            [FromQuery] string? barangay,
            [FromQuery] string? city,
            [FromQuery] DateTime? fromDate,
            [FromQuery] DateTime? toDate,
            CancellationToken ct) =>
            QueryDiscountsAsync(ctx, db, snapshotCache, accountNo, discountStatus, barangay, city, fromDate, toDate, forcePaged: true, ct))
            .CacheOutput("PagedList");

        group.MapGet("/{id:int}", async (int id, SqlConnectionFactory db, CancellationToken ct) =>
        {
            await using var conn = db.CreateConnection();
            await conn.OpenAsync(ct);

            var sql = $"SELECT TOP 1 {SelectColumns} FROM {TableName} WHERE id = @Id;";
            var item = await conn.QueryFirstOrDefaultAsync<DiscountDto>(
                new CommandDefinition(sql, new { Id = id }, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

            return item is null ? Results.NotFound() : Results.Ok(item);
        }).CacheOutput("SingleItem");
    }

    private static Task<IResult> QueryDiscountsAsync(
        HttpContext ctx,
        SqlConnectionFactory db,
        WatermarkSnapshotCache snapshotCache,
        string? accountNo,
        string? discountStatus,
        string? barangay,
        string? city,
        DateTime? fromDate,
        DateTime? toDate,
        bool forcePaged,
        CancellationToken ct)
    {
        var paging = PaginationParams.FromQuery(ctx.Request.Query);
        var filter = new SqlFilterBuilder();
        filter.AddEquals("AccountNo", "AccountNo", accountNo);
        filter.AddEquals("DiscountStatus", "DiscountStatus", discountStatus);
        filter.AddEquals("Barangay", "Barangay", barangay);
        filter.AddEquals("City", "City", city);
        var hasSearchId = filter.AddDateRangeAndSearchWithId(
            "createddate",
            fromDate,
            toDate,
            paging.Search,
            "id",
            ["AccountNo", "FullName", "DiscountID", "InvoiceUsed"]);

        var orderBy = OrderByHelper.PrioritizeExactId(
            OrderByHelper.Resolve(paging.SortBy, paging.SortDir, SortAllowlist, "ORDER BY id DESC"),
            "id",
            hasSearchId);
        return ReadQueryExecutor.ExecuteListAsync<DiscountDto>(
            ctx, db, SelectColumns, TableName, filter.BuildWhere(), orderBy, filter.Parameters, paging, forcePaged,
            snapshotCache: snapshotCache, cacheKey: "Discounts", watermarkSql: WatermarkSql, ct: ct);
    }
}
