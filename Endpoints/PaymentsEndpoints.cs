using Dapper;
using Microsoft.AspNetCore.Mvc;
using SwitchReadApi.Common;
using SwitchReadApi.Data;
using SwitchReadApi.Models;

namespace SwitchReadApi.Endpoints;

public static class PaymentsEndpoints
{
    private const string TableName = "dbo.Payments";

    private const string SelectColumns = """
        id AS Id,
        TransactionID AS TransactionID,
        AccountNo AS AccountNo,
        FullName AS FullName,
        ContactNo AS ContactNo,
        ReceivedPayment AS ReceivedPayment,
        DateProcessed AS DateProcessed,
        ProcessedBy AS ProcessedBy,
        PaymentMethod AS PaymentMethod,
        ReferenceNo AS ReferenceNo,
        ORNo AS OrNo,
        Remarks AS Remarks,
        ModifiedBy AS ModifiedBy,
        ModifiedDate AS ModifiedDate,
        UserEmail AS UserEmail,
        Status AS Status,
        Provider AS Provider,
        TransactionType AS TransactionType,
        Location AS Location,
        PaymentDate AS PaymentDate,
        Barangay AS Barangay,
        City AS City,
        Image AS Image,
        [Plan] AS [Plan],
        AccountBalance AS AccountBalance
        """;

    private static readonly IReadOnlyDictionary<string, string> SortAllowlist =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["id"] = "id",
            ["transactionID"] = "TransactionID",
            ["accountNo"] = "AccountNo",
            ["fullName"] = "FullName",
            ["receivedPayment"] = "ReceivedPayment",
            ["dateProcessed"] = "DateProcessed",
            ["paymentDate"] = "PaymentDate",
            ["status"] = "Status",
            ["paymentMethod"] = "PaymentMethod"
        };

    private const string WatermarkSql =
        "SELECT CONCAT(COUNT(*), '|', ISNULL(MAX(id), 0), '|', ISNULL(CONVERT(varchar(30), MAX(ModifiedDate), 126), ''), '|', ISNULL(CONVERT(varchar(30), MAX(DateProcessed), 126), ''), '|', ISNULL(CAST(SUM(ISNULL(ReceivedPayment, 0)) AS varchar(40)), '')) FROM dbo.Payments";

    public static void MapPaymentsEndpoints(this IEndpointRouteBuilder app)
    {
        MapGroup(app.MapGroup("/api/Payments").WithTags("Payments"), defaultPaged: false);
        MapGroup(app.MapGroup("/api/v2/Payments").WithTags("Payments v2"), defaultPaged: true);
    }

    private static void MapGroup(RouteGroupBuilder group, bool defaultPaged)
    {
        var listPolicy = defaultPaged ? "PagedList" : "UnpagedList";

        var baseGet = group.MapGet("/", (
            HttpContext ctx,
            SqlConnectionFactory db,
            WatermarkSnapshotCache snapshotCache,
            [FromQuery] string? accountNo,
            [FromQuery] string? status,
            [FromQuery] string? paymentMethod,
            [FromQuery] DateTime? fromDate,
            [FromQuery] DateTime? toDate,
            CancellationToken ct) =>
            QueryPaymentsAsync(ctx, db, snapshotCache, accountNo, status, paymentMethod, fromDate, toDate, forcePaged: defaultPaged, ct));

        if (defaultPaged)
        {
            baseGet.CacheOutput("PagedList");
        }

        group.MapGet("/paged", (
            HttpContext ctx,
            SqlConnectionFactory db,
            WatermarkSnapshotCache snapshotCache,
            [FromQuery] string? accountNo,
            [FromQuery] string? status,
            [FromQuery] string? paymentMethod,
            [FromQuery] DateTime? fromDate,
            [FromQuery] DateTime? toDate,
            CancellationToken ct) =>
            QueryPaymentsAsync(ctx, db, snapshotCache, accountNo, status, paymentMethod, fromDate, toDate, forcePaged: true, ct))
            .CacheOutput("PagedList");

        group.MapGet("/search", async (
            HttpContext ctx,
            SqlConnectionFactory db,
            [FromQuery] string? transactionID,
            [FromQuery] string? accountNo,
            [FromQuery] string? fullName,
            [FromQuery] string? contactNumber,
            CancellationToken ct) =>
        {
            var paging = PaginationParams.FromQuery(ctx.Request.Query);
            var filter = new SqlFilterBuilder();
            filter.AddEquals("TransactionID", "TransactionID", transactionID);
            filter.AddEquals("AccountNo", "AccountNo", accountNo);
            filter.AddLike("FullName", "FullName", fullName);
            filter.AddLike("ContactNo", "ContactNo", contactNumber);

            var orderBy = OrderByHelper.Resolve(paging.SortBy, paging.SortDir, SortAllowlist, "ORDER BY id DESC");
            return await ReadQueryExecutor.ExecuteListAsync<PaymentDto>(
                ctx, db, SelectColumns, TableName, filter.BuildWhere(), orderBy, filter.Parameters, paging, forcePaged: defaultPaged, ct: ct);
        }).CacheOutput(listPolicy);

        group.MapGet("/{id}", async (
            string id,
            [FromQuery] string? transactionID,
            SqlConnectionFactory db,
            CancellationToken ct) =>
        {
            await using var conn = db.CreateConnection();
            await conn.OpenAsync(ct);

            string whereSql;
            var parameters = new DynamicParameters();

            if (int.TryParse(id, out var numericId))
            {
                parameters.Add("Id", numericId);
                if (!string.IsNullOrWhiteSpace(transactionID))
                {
                    parameters.Add("TransactionID", transactionID.Trim());
                    whereSql = "WHERE id = @Id AND TransactionID = @TransactionID";
                }
                else
                {
                    whereSql = "WHERE id = @Id";
                }
            }
            else
            {
                parameters.Add("TransactionID", id.Trim());
                whereSql = "WHERE TransactionID = @TransactionID";
            }

            var sql = $"SELECT TOP 1 {SelectColumns} FROM {TableName} {whereSql};";
            var item = await conn.QueryFirstOrDefaultAsync<PaymentDto>(
                new CommandDefinition(sql, parameters, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

            return item is null ? Results.NotFound() : Results.Ok(item);
        }).CacheOutput("SingleItem");
    }

    private static Task<IResult> QueryPaymentsAsync(
        HttpContext ctx,
        SqlConnectionFactory db,
        WatermarkSnapshotCache snapshotCache,
        string? accountNo,
        string? status,
        string? paymentMethod,
        DateTime? fromDate,
        DateTime? toDate,
        bool forcePaged,
        CancellationToken ct)
    {
        var paging = PaginationParams.FromQuery(ctx.Request.Query);
        var filter = new SqlFilterBuilder();
        filter.AddEquals("AccountNo", "AccountNo", accountNo);
        filter.AddEquals("Status", "Status", status);
        filter.AddEquals("PaymentMethod", "PaymentMethod", paymentMethod);
        filter.AddDateRange("PaymentDate", fromDate, toDate, dateOnlyColumn: true);
        filter.AddSearch(paging.Search, "TransactionID", "AccountNo", "FullName", "ReferenceNo", "ORNo");

        var orderBy = OrderByHelper.Resolve(paging.SortBy, paging.SortDir, SortAllowlist, "ORDER BY id DESC");
        return ReadQueryExecutor.ExecuteListAsync<PaymentDto>(
            ctx, db, SelectColumns, TableName, filter.BuildWhere(), orderBy, filter.Parameters, paging, forcePaged,
            snapshotCache: snapshotCache, cacheKey: "Payments", watermarkSql: WatermarkSql, ct: ct);
    }
}
