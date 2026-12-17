using Microsoft.AspNetCore.Mvc;
using SwitchReadApi.Models;
using SwitchReadApi.Services;

namespace SwitchReadApi.Endpoints;

public sealed class ReverseOrderMaterialsRequest
{
    public string? Reason { get; set; }
}

public static class InventoryEndpoints
{
    public static void MapInventoryEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v2/Inventory").WithTags("Inventory v2");

        group.MapGet("/dashboard", (InventoryService svc, CancellationToken ct) =>
            RunAsync(() => svc.GetDashboardAsync(ct)))
            .CacheOutput("InventoryList")
            .WithSummary("Get inventory KPIs, 14-day consumption, per-team summary, low stock alerts, and variances");

        // Categories
        group.MapGet("/categories", (
            InventoryService svc,
            [FromQuery] bool? includeInactive,
            CancellationToken ct) =>
            RunAsync(() => svc.ListCategoriesAsync(includeInactive ?? false, ct)))
            .CacheOutput("InventoryList")
            .WithSummary("List inventory categories");

        group.MapPost("/categories", (
            HttpContext ctx,
            [FromBody] SaveInvCategoryRequest req,
            InventoryService svc,
            CancellationToken ct) =>
            RunWithActorAsync(ctx, svc, actor => svc.SaveCategoryAsync(null, req, actor, ct), ct, StatusCodes.Status201Created))
            .WithSummary("Create an inventory category");

        group.MapPut("/categories/{id:int}", (
            HttpContext ctx,
            int id,
            [FromBody] SaveInvCategoryRequest req,
            InventoryService svc,
            CancellationToken ct) =>
            RunWithActorAsync(ctx, svc, actor => svc.SaveCategoryAsync(id, req, actor, ct), ct))
            .WithSummary("Update an inventory category");

        // Suppliers
        group.MapGet("/suppliers", (
            InventoryService svc,
            [FromQuery] bool? includeInactive,
            CancellationToken ct) =>
            RunAsync(() => svc.ListSuppliersAsync(includeInactive ?? false, ct)))
            .CacheOutput("InventoryList")
            .WithSummary("List inventory suppliers");

        group.MapPost("/suppliers", (
            HttpContext ctx,
            [FromBody] SaveInvSupplierRequest req,
            InventoryService svc,
            CancellationToken ct) =>
            RunWithActorAsync(ctx, svc, actor => svc.SaveSupplierAsync(null, req, actor, ct), ct, StatusCodes.Status201Created))
            .WithSummary("Create an inventory supplier");

        group.MapPut("/suppliers/{id:int}", (
            HttpContext ctx,
            int id,
            [FromBody] SaveInvSupplierRequest req,
            InventoryService svc,
            CancellationToken ct) =>
            RunWithActorAsync(ctx, svc, actor => svc.SaveSupplierAsync(id, req, actor, ct), ct))
            .WithSummary("Update an inventory supplier");

        // Locations & Kits
        group.MapGet("/locations", (InventoryService svc, CancellationToken ct) =>
            RunAsync(() => svc.ListLocationsAsync(ct)))
            .CacheOutput("InventoryList")
            .WithSummary("List warehouse, team van, quarantine, and RMA locations");

        group.MapGet("/kits", (
            InventoryService svc,
            [FromQuery] bool? includeInactive,
            CancellationToken ct) =>
            RunAsync(() => svc.ListKitsAsync(includeInactive ?? false, ct)))
            .CacheOutput("InventoryList")
            .WithSummary("List material kits and template line items");

        group.MapPost("/kits", (
            HttpContext ctx,
            [FromBody] SaveInvKitRequest req,
            InventoryService svc,
            CancellationToken ct) =>
            RunWithActorAsync(ctx, svc, actor => svc.SaveKitAsync(null, req, actor, ct), ct, StatusCodes.Status201Created))
            .WithSummary("Create a material kit template");

        group.MapPut("/kits/{id:int}", (
            HttpContext ctx,
            int id,
            [FromBody] SaveInvKitRequest req,
            InventoryService svc,
            CancellationToken ct) =>
            RunWithActorAsync(ctx, svc, actor => svc.SaveKitAsync(id, req, actor, ct), ct))
            .WithSummary("Update a material kit template");

        // Items Catalog & Detail
        group.MapGet("/items", (
            InventoryService svc,
            [FromQuery] string? search,
            [FromQuery] int? categoryId,
            [FromQuery] string? trackingMode,
            [FromQuery] string? fieldScope,
            [FromQuery] bool? lowStockOnly,
            [FromQuery] bool? includeInactive,
            [FromQuery] int? limit,
            CancellationToken ct) =>
            RunAsync(() => svc.ListItemsAsync(
                search,
                categoryId,
                trackingMode,
                fieldScope,
                lowStockOnly ?? false,
                includeInactive ?? false,
                limit,
                ct)))
            .CacheOutput("InventoryList")
            .WithSummary("List inventory items with warehouse + team van balances");

        group.MapGet("/items/{id:int}", async (int id, InventoryService svc, CancellationToken ct) =>
        {
            var detail = await svc.GetItemDetailAsync(id, ct);
            return detail is null
                ? Results.NotFound(new { error = $"Inventory item #{id} not found.", code = "ITEM_NOT_FOUND" })
                : Results.Ok(detail);
        })
        .CacheOutput("InventoryItem")
        .WithSummary("Get full item detail with location balances, movements, order usages, serials, borrowed and defective logs");

        group.MapPost("/items", (
            HttpContext ctx,
            [FromBody] SaveInvItemRequest req,
            InventoryService svc,
            CancellationToken ct) =>
            RunWithActorAsync(ctx, svc, actor => svc.SaveItemAsync(null, req, actor, ct), ct, StatusCodes.Status201Created))
            .WithSummary("Create an inventory item");

        group.MapPut("/items/{id:int}", (
            HttpContext ctx,
            int id,
            [FromBody] SaveInvItemRequest req,
            InventoryService svc,
            CancellationToken ct) =>
            RunWithActorAsync(ctx, svc, actor => svc.SaveItemAsync(id, req, actor, ct), ct))
            .WithSummary("Update an inventory item");

        // Warehouse Stock Operations
        group.MapPost("/stock-in", (
            HttpContext ctx,
            [FromBody] StockInRequest req,
            InventoryService svc,
            CancellationToken ct) =>
            RunWithActorAsync(ctx, svc, actor => svc.StockInAsync(req, actor, ct), ct, StatusCodes.Status201Created))
            .WithSummary("Record supplier stock-in to warehouse (including optional serialized ONTs)");

        group.MapPost("/issue-to-team", (
            HttpContext ctx,
            [FromBody] IssueToTeamRequest req,
            InventoryService svc,
            CancellationToken ct) =>
            RunWithActorAsync(ctx, svc, actor => svc.IssueToTeamAsync(req, actor, ct), ct, StatusCodes.Status201Created))
            .WithSummary("Transfer stock and optional serialized ONTs from warehouse to a field team van");

        group.MapPost("/return-to-warehouse", (
            HttpContext ctx,
            [FromBody] ReturnToWarehouseRequest req,
            InventoryService svc,
            CancellationToken ct) =>
            RunWithActorAsync(ctx, svc, actor => svc.ReturnToWarehouseAsync(req, actor, ct), ct, StatusCodes.Status201Created))
            .WithSummary("Return unused materials or ONTs from a field team van back to warehouse");

        group.MapPost("/adjust", (
            HttpContext ctx,
            [FromBody] StockAdjustmentRequest req,
            InventoryService svc,
            CancellationToken ct) =>
            RunWithActorAsync(ctx, svc, actor => svc.AdjustStockAsync(req, actor, ct), ct, StatusCodes.Status201Created))
            .WithSummary("Record a stock adjustment or direct site deployment");

        group.MapPost("/cycle-count", (
            HttpContext ctx,
            [FromBody] CycleCountRequest req,
            InventoryService svc,
            CancellationToken ct) =>
            RunWithActorAsync(ctx, svc, actor => svc.SubmitCycleCountAsync(req, actor, ct), ct, StatusCodes.Status201Created))
            .WithSummary("Submit physical cycle count for a warehouse or team van location");

        // Materials Transfer Forms (MTF)
        group.MapGet("/transfers", (
            InventoryService svc,
            [FromQuery] string? status,
            [FromQuery] string? transferType,
            [FromQuery] int? teamId,
            [FromQuery] DateTime? fromDate,
            [FromQuery] DateTime? toDate,
            [FromQuery] string? search,
            [FromQuery] int? limit,
            CancellationToken ct) =>
            RunAsync(() => svc.ListTransferFormsAsync(status, transferType, teamId, fromDate, toDate, search, limit, ct)))
            .CacheOutput("InventoryList")
            .WithSummary("List Materials Transfer Forms (MTF) with custody status and line totals");

        group.MapGet("/transfers/{idOrUid}", async (
            string idOrUid,
            InventoryService svc,
            CancellationToken ct) =>
        {
            var form = await svc.GetTransferFormAsync(idOrUid, ct);
            return form is null
                ? Results.NotFound(new { error = $"Transfer form '{idOrUid}' not found.", code = "TRANSFER_NOT_FOUND" })
                : Results.Ok(form);
        })
        .CacheOutput("InventoryItem")
        .WithSummary("Get full Materials Transfer Form slip with line items and signatures");

        group.MapPost("/transfers", (
            HttpContext ctx,
            [FromBody] CreateTransferFormRequest req,
            InventoryService svc,
            CancellationToken ct) =>
            RunWithActorAsync(ctx, svc, actor => svc.CreateTransferFormAsync(req, actor, ct), ct, StatusCodes.Status201Created))
            .WithSummary("Create a Materials Transfer Form (MTF) and atomically post warehouse/van movements");

        group.MapPost("/transfers/{idOrUid}/acknowledge", (
            HttpContext ctx,
            string idOrUid,
            [FromBody] AcknowledgeTransferFormRequest req,
            InventoryService svc,
            CancellationToken ct) =>
            RunWithActorAsync(ctx, svc, actor => svc.AcknowledgeTransferFormAsync(idOrUid, req, actor, ct), ct))
            .WithSummary("Record technician or in-person receipt signature on a Materials Transfer Form");

        group.MapPost("/transfers/{id:long}/cancel", (
            HttpContext ctx,
            long id,
            [FromBody] CancelTransferFormRequest? req,
            InventoryService svc,
            CancellationToken ct) =>
            RunWithActorAsync(ctx, svc, actor => svc.CancelTransferFormAsync(id, req, actor, ct), ct))
            .WithSummary("Cancel a Materials Transfer Form and atomically reverse stock movements");

        // Serialized Units & Pullouts
        group.MapGet("/serialized", (
            InventoryService svc,
            [FromQuery] int? itemId,
            [FromQuery] string? status,
            [FromQuery] int? teamId,
            [FromQuery] string? search,
            [FromQuery] int? limit,
            CancellationToken ct) =>
            RunAsync(() => svc.ListSerializedUnitsAsync(itemId, status, teamId, search, limit, ct)))
            .CacheOutput("InventoryList")
            .WithSummary("List serialized CPE/modem units");

        group.MapGet("/serialized/lookup", async (
            [FromQuery] string sn,
            InventoryService svc,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(sn))
            {
                return Results.BadRequest(new { error = "Query parameter 'sn' is required.", code = "SN_REQUIRED" });
            }

            var timeline = await svc.LookupSerialTimelineAsync(sn, ct);
            return timeline is null
                ? Results.NotFound(new { error = $"Serial number '{sn}' not found.", code = "SERIAL_NOT_FOUND" })
                : Results.Ok(timeline);
        })
        .WithSummary("Lookup full serial number lifecycle timeline");

        group.MapPost("/serialized/register", (
            HttpContext ctx,
            [FromBody] RegisterSerializedUnitsRequest req,
            InventoryService svc,
            CancellationToken ct) =>
            RunWithActorAsync(ctx, svc, actor => svc.RegisterSerializedUnitsAsync(req, actor, ct), ct, StatusCodes.Status201Created))
            .WithSummary("Batch register serialized unit numbers");

        group.MapPost("/serialized/{id:long}/inspect-pullout", (
            HttpContext ctx,
            long id,
            [FromBody] InspectPulloutRequest req,
            InventoryService svc,
            CancellationToken ct) =>
            RunWithActorAsync(ctx, svc, actor => svc.InspectPulloutAsync(id, req, actor, ct), ct))
            .WithSummary("Inspect pulled-out modem: restock good to warehouse or mark defective/RMA");

        // Borrowed Tools Custody
        group.MapGet("/borrowed", (
            InventoryService svc,
            [FromQuery] int? itemId,
            [FromQuery] string? status,
            [FromQuery] int? teamId,
            [FromQuery] bool? overdueOnly,
            [FromQuery] int? limit,
            CancellationToken ct) =>
            RunAsync(() => svc.ListBorrowedLogsAsync(itemId, status, teamId, overdueOnly ?? false, limit, ct)))
            .CacheOutput("InventoryList")
            .WithSummary("List borrowed tools custody logs");

        group.MapPost("/borrowed/checkout", (
            HttpContext ctx,
            [FromBody] CheckoutBorrowedRequest req,
            InventoryService svc,
            CancellationToken ct) =>
            RunWithActorAsync(ctx, svc, actor => svc.CheckoutBorrowedToolAsync(req, actor, ct), ct, StatusCodes.Status201Created))
            .WithSummary("Check out a borrowable tool/ladder/equipment to a team or technician");

        group.MapPost("/borrowed/{id:long}/return", (
            HttpContext ctx,
            long id,
            [FromBody] ReturnBorrowedRequest req,
            InventoryService svc,
            CancellationToken ct) =>
            RunWithActorAsync(ctx, svc, actor => svc.ReturnBorrowedToolAsync(id, req, actor, ct), ct))
            .WithSummary("Return a borrowed tool with condition check (GOOD, DAMAGED, LOST)");

        // Defective & RMA Logs
        group.MapGet("/defective", (
            InventoryService svc,
            [FromQuery] int? itemId,
            [FromQuery] string? disposition,
            [FromQuery] int? limit,
            CancellationToken ct) =>
            RunAsync(() => svc.ListDefectiveLogsAsync(itemId, disposition, limit, ct)))
            .CacheOutput("InventoryList")
            .WithSummary("List defective and RMA logs");

        group.MapPost("/defective", (
            HttpContext ctx,
            [FromBody] CreateDefectiveLogRequest req,
            InventoryService svc,
            CancellationToken ct) =>
            RunWithActorAsync(ctx, svc, actor => svc.CreateDefectiveLogAsync(req, actor, ct), ct, StatusCodes.Status201Created))
            .WithSummary("Report a defective material or unit");

        group.MapPatch("/defective/{id:long}/disposition", (
            HttpContext ctx,
            long id,
            [FromBody] UpdateDefectiveDispositionRequest req,
            InventoryService svc,
            CancellationToken ct) =>
            RunWithActorAsync(ctx, svc, actor => svc.UpdateDefectiveDispositionAsync(id, req, actor, ct), ct))
            .WithSummary("Update defective item disposition (QUARANTINE, SENT_RMA, REPAIRED_RESTOCKED, SCRAPPED)");

        // Order Materials (JobOrder / ServiceOrder)
        group.MapGet("/orders/{entityType}/{entityId:int}", async (
            string entityType,
            int entityId,
            InventoryService svc,
            CancellationToken ct) =>
        {
            try
            {
                var res = await svc.GetOrderMaterialsAsync(entityType, entityId, ct);
                return res is null
                    ? Results.NotFound(new { error = $"{entityType} #{entityId} not found.", code = "ORDER_NOT_FOUND" })
                    : Results.Ok(res);
            }
            catch (InventoryOperationException ex)
            {
                return ToErrorResult(ex);
            }
        })
        .CacheOutput("InventoryItem")
        .WithSummary("Get structured materials logged on a JobOrder or ServiceOrder");

        group.MapPut("/orders/{entityType}/{entityId:int}", (
            HttpContext ctx,
            string entityType,
            int entityId,
            [FromBody] ReplaceOrderMaterialsRequest req,
            InventoryService svc,
            CancellationToken ct) =>
            RunWithActorAsync(ctx, svc, actor => svc.ReplaceOrderMaterialsAsync(entityType, entityId, req, actor, ct), ct))
            .WithSummary("Replace order materials list atomically with delta stock adjustments");

        group.MapPost("/orders/sync", (
            HttpContext ctx,
            [FromBody] SyncOrderMaterialRequest req,
            InventoryService svc,
            CancellationToken ct) =>
            RunWithActorAsync(ctx, svc, actor => svc.SyncSingleOrderMaterialAsync(req, actor, ct), ct))
            .WithSummary("Idempotently sync a single PowerSync order material usage line");

        group.MapPost("/orders/{entityType}/{entityId:int}/lock", (
            HttpContext ctx,
            string entityType,
            int entityId,
            InventoryService svc,
            CancellationToken ct) =>
            RunWithActorAsync(ctx, svc, actor => svc.SetOrderMaterialsLockAsync(entityType, entityId, locked: true, actor, ct), ct))
            .WithSummary("Lock order materials against further mobile edits");

        group.MapPost("/orders/{entityType}/{entityId:int}/unlock", (
            HttpContext ctx,
            string entityType,
            int entityId,
            InventoryService svc,
            CancellationToken ct) =>
            RunWithActorAsync(ctx, svc, actor => svc.SetOrderMaterialsLockAsync(entityType, entityId, locked: false, actor, ct), ct))
            .WithSummary("Unlock order materials");

        group.MapPost("/orders/{entityType}/{entityId:int}/reverse", (
            HttpContext ctx,
            string entityType,
            int entityId,
            [FromBody] ReverseOrderMaterialsRequest? req,
            InventoryService svc,
            CancellationToken ct) =>
            RunWithActorAsync(ctx, svc, actor => svc.ReverseOrderMaterialsAsync(entityType, entityId, req?.Reason, actor, ct), ct))
            .WithSummary("Reverse all deducted materials for a cancelled or failed order");

        // Monitoring Ledger & Reports
        group.MapGet("/movements", (
            InventoryService svc,
            [FromQuery] int? itemId,
            [FromQuery] int? locationId,
            [FromQuery] string? movementType,
            [FromQuery] bool? hasVarianceOnly,
            [FromQuery] DateTime? fromUtc,
            [FromQuery] DateTime? toUtc,
            [FromQuery] string? search,
            [FromQuery] int? limit,
            CancellationToken ct) =>
            RunAsync(() => svc.ListMovementsAsync(
                itemId, locationId, movementType, hasVarianceOnly ?? false, fromUtc, toUtc, search, limit, ct)))
            .CacheOutput("InventoryList")
            .WithSummary("Query immutable stock movement ledger");

        group.MapGet("/reports/stock-summary", (
            InventoryService svc,
            [FromQuery] int? locationId,
            [FromQuery] DateTime? fromUtc,
            [FromQuery] DateTime? toUtc,
            [FromQuery] int? categoryId,
            [FromQuery] string? search,
            [FromQuery] bool? includeZero,
            CancellationToken ct) =>
            RunAsync(() => svc.GetStockSummaryAsync(
                locationId, fromUtc, toUtc, categoryId, search, includeZero ?? true, ct)))
            .CacheOutput("InventoryList")
            .WithSummary("Bin-card stock summary per location (Beginning Balance, Stock-In, Transfer Out, Return In, Current Balance)");

        group.MapGet("/reports/team-variance", (
            InventoryService svc,
            [FromQuery] int? teamId,
            [FromQuery] DateTime? fromUtc,
            [FromQuery] DateTime? toUtc,
            CancellationToken ct) =>
            RunAsync(() => svc.GetTeamVarianceReportAsync(teamId, fromUtc, toUtc, ct)))
            .CacheOutput("InventoryList")
            .WithSummary("Team van accountability and variance report");

        group.MapGet("/reports/anomalies", (InventoryService svc, CancellationToken ct) =>
            RunAsync(() => svc.GetAnomaliesAsync(ct)))
            .CacheOutput("InventoryList")
            .WithSummary("Inventory anomaly queue (negative van stock, threshold breaches, aged pullouts, overdue tools)");
    }

    private static async Task<IResult> RunAsync<T>(Func<Task<T>> action)
    {
        try
        {
            var data = await action();
            return Results.Ok(data);
        }
        catch (InventoryOperationException ex)
        {
            return ToErrorResult(ex);
        }
    }

    private static async Task<IResult> RunWithActorAsync<T>(
        HttpContext ctx,
        InventoryService svc,
        Func<InventoryActorContext, Task<T>> action,
        CancellationToken ct,
        int successStatusCode = StatusCodes.Status200OK)
    {
        try
        {
            var actor = await svc.ResolveActorAsync(ctx, ct);
            var data = await action(actor);
            return successStatusCode == StatusCodes.Status201Created
                ? Results.Json(data, statusCode: StatusCodes.Status201Created)
                : Results.Ok(data);
        }
        catch (InventoryOperationException ex)
        {
            return ToErrorResult(ex);
        }
    }

    private static IResult ToErrorResult(InventoryOperationException ex) =>
        Results.Json(new { error = ex.Message, code = ex.Code }, statusCode: ex.StatusCode);
}
