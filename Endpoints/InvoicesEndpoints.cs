using Dapper;
using Microsoft.AspNetCore.Mvc;
using SwitchReadApi.Common;
using SwitchReadApi.Data;
using SwitchReadApi.Models;

namespace SwitchReadApi.Endpoints;

public static class InvoicesEndpoints
{
    private const string TableName = "dbo.Invoices";

    private const string SelectColumns = """
        Id AS Id,
        AccountNo AS AccountNo,
        InvoiceNo AS InvoiceNo,
        InvoiceDate AS InvoiceDate,
        FullName AS FullName,
        ContactNumber AS ContactNumber,
        EmailAddress AS EmailAddress,
        Address AS Address,
        Location AS Location,
        [Plan] AS [Plan],
        InvoiceBalance AS InvoiceBalance,
        OthersandBasicCharges AS OthersandBasicCharges,
        TotalAmount AS TotalAmount,
        ReceivedPayment AS ReceivedPayment,
        DateProcessed AS DateProcessed,
        ProcessedBy AS ProcessedBy,
        DueDate AS DueDate,
        InvoiceStatus AS InvoiceStatus,
        EmailStatus AS EmailStatus,
        SMSStatus AS SmsStatus,
        PaymentMethod AS PaymentMethod,
        ReferenceNo AS ReferenceNo,
        ORNo AS OrNo,
        ModifiedBy AS ModifiedBy,
        ModifiedDate AS ModifiedDate,
        UserEmail AS UserEmail,
        TransactionID AS TransactionID,
        Barangay AS Barangay,
        City AS City
        """;

    private static readonly IReadOnlyDictionary<string, string> SortAllowlist =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["id"] = "Id",
            ["accountNo"] = "AccountNo",
            ["invoiceNo"] = "InvoiceNo",
            ["invoiceDate"] = "InvoiceDate",
            ["dueDate"] = "DueDate",
            ["totalAmount"] = "TotalAmount",
            ["invoiceBalance"] = "InvoiceBalance",
            ["invoiceStatus"] = "InvoiceStatus",
            ["fullName"] = "FullName"
        };

    private const string WatermarkSql =
        "SELECT CONCAT(COUNT(*), '|', ISNULL(MAX(Id), 0), '|', ISNULL(CONVERT(varchar(30), MAX(ModifiedDate), 126), ''), '|', ISNULL(CAST(MAX(RowVersion) AS varchar(30)), ''), '|', ISNULL(CAST(SUM(ISNULL(ReceivedPayment, 0)) AS varchar(40)), '')) FROM dbo.Invoices";

    public static void MapInvoicesEndpoints(this IEndpointRouteBuilder app)
    {
        MapInvoiceGroup(app.MapGroup("/api/Invoice").WithTags("Invoice"), defaultPaged: false);
        MapInvoiceGroup(app.MapGroup("/api/Invoices").WithTags("Invoices"), defaultPaged: false);
        MapInvoiceGroup(app.MapGroup("/api/v2/Invoice").WithTags("Invoice v2"), defaultPaged: true);
        MapInvoiceGroup(app.MapGroup("/api/v2/Invoices").WithTags("Invoices v2"), defaultPaged: true);
    }

    private static void MapInvoiceGroup(RouteGroupBuilder group, bool defaultPaged)
    {
        var baseGet = group.MapGet("/", (
            HttpContext ctx,
            SqlConnectionFactory db,
            WatermarkSnapshotCache snapshotCache,
            [FromQuery] string? accountNo,
            [FromQuery] string? invoiceNo,
            [FromQuery] string? invoiceStatus,
            [FromQuery] DateTime? fromDate,
            [FromQuery] DateTime? toDate,
            CancellationToken ct) =>
            QueryInvoicesAsync(ctx, db, snapshotCache, accountNo, invoiceNo, invoiceStatus, fromDate, toDate, forcePaged: defaultPaged, ct));

        if (defaultPaged)
        {
            baseGet.CacheOutput("PagedList");
        }

        group.MapGet("/paged", (
            HttpContext ctx,
            SqlConnectionFactory db,
            WatermarkSnapshotCache snapshotCache,
            [FromQuery] string? accountNo,
            [FromQuery] string? invoiceNo,
            [FromQuery] string? invoiceStatus,
            [FromQuery] DateTime? fromDate,
            [FromQuery] DateTime? toDate,
            CancellationToken ct) =>
            QueryInvoicesAsync(ctx, db, snapshotCache, accountNo, invoiceNo, invoiceStatus, fromDate, toDate, forcePaged: true, ct))
            .CacheOutput("PagedList");

        group.MapGet("/{id:int}", async (int id, SqlConnectionFactory db, CancellationToken ct) =>
        {
            await using var conn = db.CreateConnection();
            await conn.OpenAsync(ct);

            var sql = $"SELECT TOP 1 {SelectColumns} FROM {TableName} WHERE Id = @Id;";
            var item = await conn.QueryFirstOrDefaultAsync<InvoiceDto>(
                new CommandDefinition(sql, new { Id = id }, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

            return item is null ? Results.NotFound() : Results.Ok(item);
        }).CacheOutput("SingleItem");
    }

    private static Task<IResult> QueryInvoicesAsync(
        HttpContext ctx,
        SqlConnectionFactory db,
        WatermarkSnapshotCache snapshotCache,
        string? accountNo,
        string? invoiceNo,
        string? invoiceStatus,
        DateTime? fromDate,
        DateTime? toDate,
        bool forcePaged,
        CancellationToken ct)
    {
        var paging = PaginationParams.FromQuery(ctx.Request.Query);
        var filter = new SqlFilterBuilder();
        filter.AddEquals("AccountNo", "AccountNo", accountNo);
        filter.AddEquals("InvoiceNo", "InvoiceNo", invoiceNo);
        filter.AddEquals("InvoiceStatus", "InvoiceStatus", invoiceStatus);
        filter.AddDateRange("InvoiceDate", fromDate, toDate);
        filter.AddSearch(paging.Search, "AccountNo", "InvoiceNo", "FullName", "TransactionID", "ORNo");

        var orderBy = OrderByHelper.Resolve(paging.SortBy, paging.SortDir, SortAllowlist, "ORDER BY Id DESC");
        return ReadQueryExecutor.ExecuteListAsync<InvoiceDto>(
            ctx, db, SelectColumns, TableName, filter.BuildWhere(), orderBy, filter.Parameters, paging, forcePaged,
            snapshotCache: snapshotCache, cacheKey: "Invoices", watermarkSql: WatermarkSql, ct: ct);
    }
}
