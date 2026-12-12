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

    public static void MapDiscountsEndpoints(this IEndpointRouteBuilder app)
    {
        MapGroup(app.MapGroup("/api/Discounts").WithTags("Discounts"), defaultPaged: false);
        MapGroup(app.MapGroup("/api/v2/Discounts").WithTags("Discounts v2"), defaultPaged: true);
    }

    private static void MapGroup(RouteGroupBuilder group, bool defaultPaged)
    {
        var listPolicy = defaultPaged ? "PagedList" : "UnpagedList";

        group.MapGet("/", (
            HttpContext ctx,
            SqlConnectionFactory db,
            [FromQuery] string? accountNo,
            [FromQuery] string? discountStatus,
            [FromQuery] DateTime? fromDate,
            [FromQuery] DateTime? toDate,
            CancellationToken ct) =>
            QueryDiscountsAsync(ctx, db, accountNo, discountStatus, fromDate, toDate, forcePaged: defaultPaged, ct))
            .CacheOutput(listPolicy);

        group.MapGet("/paged", (
            HttpContext ctx,
            SqlConnectionFactory db,
            [FromQuery] string? accountNo,
            [FromQuery] string? discountStatus,
            [FromQuery] DateTime? fromDate,
            [FromQuery] DateTime? toDate,
            CancellationToken ct) =>
            QueryDiscountsAsync(ctx, db, accountNo, discountStatus, fromDate, toDate, forcePaged: true, ct))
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
        string? accountNo,
        string? discountStatus,
        DateTime? fromDate,
        DateTime? toDate,
        bool forcePaged,
        CancellationToken ct)
    {
        var paging = PaginationParams.FromQuery(ctx.Request.Query);
        var filter = new SqlFilterBuilder();
        filter.AddEquals("AccountNo", "AccountNo", accountNo);
        filter.AddEquals("DiscountStatus", "DiscountStatus", discountStatus);
        filter.AddDateRange("createddate", fromDate, toDate);
        filter.AddSearch(paging.Search, "AccountNo", "FullName", "DiscountID", "InvoiceUsed");

        var orderBy = OrderByHelper.Resolve(paging.SortBy, paging.SortDir, SortAllowlist, "ORDER BY id DESC");
        return ReadQueryExecutor.ExecuteListAsync<DiscountDto>(
            ctx, db, SelectColumns, TableName, filter.BuildWhere(), orderBy, filter.Parameters, paging, forcePaged, ct: ct);
    }
}
