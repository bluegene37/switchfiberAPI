using System.Data;
using System.Globalization;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Data.SqlClient;
using SwitchReadApi.Audit;
using SwitchReadApi.Common;
using SwitchReadApi.Data;
using SwitchReadApi.Infrastructure;
using SwitchReadApi.Models;
using SwitchReadApi.Services;

namespace SwitchReadApi.Endpoints;

public static partial class ServiceOrdersEndpoints
{
    private enum FieldKind
    {
        String,
        DateTime,
        Int32,
        Decimal
    }

    private sealed record ServiceOrderFieldSpec(
        string SqlColumn,
        string NormalizedKey,
        string DisplayName,
        FieldKind Kind,
        int MaxLength = 0,
        DbType StringDbType = DbType.String,
        string[]? ExtraKeys = null,
        Func<ServiceOrderDto, object?>? Getter = null);

    private static readonly ServiceOrderFieldSpec[] WritableFields =
    [
        new("accountNumber", "accountnumber", "accountNumber", FieldKind.String, 100, Getter: static d => d.AccountNumber),
        new("DateInstalled", "dateinstalled", "dateInstalled", FieldKind.DateTime, Getter: static d => d.DateInstalled),
        new("FullName", "fullname", "fullName", FieldKind.String, 255, Getter: static d => d.FullName),
        new("ContactNumber", "contactnumber", "contactNumber", FieldKind.String, 100, Getter: static d => d.ContactNumber),
        new("EmailAddress", "emailaddress", "emailAddress", FieldKind.String, 100, Getter: static d => d.EmailAddress),
        new("Address", "address", "address", FieldKind.String, 300, Getter: static d => d.Address),
        new("[Plan]", "plan", "plan", FieldKind.String, 50, Getter: static d => d.Plan),
        new("Provider", "provider", "provider", FieldKind.String, 255, Getter: static d => d.Provider),
        new("Username", "username", "username", FieldKind.String, 255, Getter: static d => d.Username),
        new("ConnectionType", "connectiontype", "connectionType", FieldKind.String, 100, Getter: static d => d.ConnectionType),
        new("RouterModemSN", "routermodemsn", "routerModemSN", FieldKind.String, 200, Getter: static d => d.RouterModemSN),
        new("LCP", "lcp", "lcp", FieldKind.String, 100, Getter: static d => d.Lcp),
        new("NAP", "nap", "nap", FieldKind.String, 100, Getter: static d => d.Nap),
        new("PORT", "port", "port", FieldKind.String, 100, Getter: static d => d.Port),
        new("VLAN", "vlan", "vlan", FieldKind.String, 100, Getter: static d => d.Vlan),
        new("SupportStatus", "supportstatus", "supportStatus", FieldKind.String, 100, Getter: static d => d.SupportStatus),
        new("Concern", "concern", "concern", FieldKind.String, 255, Getter: static d => d.Concern),
        new("connectionRemarks", "connectionremarks", "connectionRemarks", FieldKind.String, 1000, Getter: static d => d.ConnectionRemarks),
        new("PriorityLevel", "prioritylevel", "priorityLevel", FieldKind.String, 100, Getter: static d => d.PriorityLevel),
        new("VisitStatus", "visitstatus", "visitStatus", FieldKind.String, 100, Getter: static d => d.VisitStatus),
        new("VisitBy", "visitby", "visitBy", FieldKind.String, 100, Getter: static d => d.VisitBy),
        new("VisitWith", "visitwith", "visitWith", FieldKind.String, 100, Getter: static d => d.VisitWith),
        new("visitWithOthers", "visitwithothers", "visitWithOthers", FieldKind.String, 255, Getter: static d => d.VisitWithOthers),
        new("VisitRemarks", "visitremarks", "visitRemarks", FieldKind.String, 1000, Getter: static d => d.VisitRemarks),
        new("ModifiedBy", "modifiedby", "modifiedBy", FieldKind.String, 100, Getter: static d => d.ModifiedBy),
        new("ModifiedDate", "modifieddate", "modifiedDate", FieldKind.DateTime, Getter: static d => d.ModifiedDate),
        new("UserEmail", "useremail", "userEmail", FieldKind.String, 100, Getter: static d => d.UserEmail),
        new("Requestedby", "requestedby", "requestedBy", FieldKind.String, 100, Getter: static d => d.RequestedBy),
        new("AssignedEmail", "assignedemail", "assignedEmail", FieldKind.String, 100, Getter: static d => d.AssignedEmail),
        new("StartTimeStamp", "starttimestamp", "startTimestamp", FieldKind.DateTime, Getter: static d => d.StartTimestamp),
        new("StopTimeStamp", "stoptimestamp", "stopTimestamp", FieldKind.DateTime, ExtraKeys: ["endtimestamp"], Getter: static d => d.StopTimestamp),
        new("Duration", "duration", "duration", FieldKind.DateTime, Getter: static d => d.Duration),
        new("RepairCategory", "repaircategory", "repairCategory", FieldKind.String, 100, Getter: static d => d.RepairCategory),
        new("NewRouterModemSN", "newroutermodemsn", "newRouterModemSN", FieldKind.String, 100, Getter: static d => d.NewRouterModemSN),
        new("NewLCP", "newlcp", "newLCP", FieldKind.String, 100, Getter: static d => d.NewLCP),
        new("NewNAP", "newnap", "newNAP", FieldKind.String, 100, Getter: static d => d.NewNAP),
        new("NewPort", "newport", "newPORT", FieldKind.String, 100, Getter: static d => d.NewPORT),
        new("NewVLAN", "newvlan", "newVLAN", FieldKind.String, 100, Getter: static d => d.NewVLAN),
        new("RouterModel", "routermodel", "routerModel", FieldKind.String, 100, Getter: static d => d.RouterModel),
        new("NewPlan", "newplan", "newPLAN", FieldKind.String, 200, Getter: static d => d.NewPLAN),
        new("SupportRemarks", "supportremarks", "supportRemarks", FieldKind.String, 500, Getter: static d => d.SupportRemarks),
        new("pulloutRemarks", "pulloutremarks", "pulloutRemarks", FieldKind.String, 500, Getter: static d => d.PulloutRemarks),
        new("PulloutRouterModel", "pulloutroutermodel", "pulloutRouterModel", FieldKind.String, 200, Getter: static d => d.PulloutRouterModel),
        new("PulloutRouterModelSN", "pulloutroutermodelsn", "pulloutRouterModelSN", FieldKind.String, 200, Getter: static d => d.PulloutRouterModelSN),
        new("PulloutCPESN", "pulloutcpesn", "pulloutCPESN", FieldKind.String, 100, Getter: static d => d.PulloutCPESN),
        new("ItemName", "itemname", "itemName", FieldKind.String, 255, Getter: static d => d.ItemName),
        new("ItemQuantity", "itemquantity", "itemQuantity", FieldKind.Int32, Getter: static d => d.ItemQuantity),
        new("ItemName1", "itemname1", "itemName1", FieldKind.String, 255, Getter: static d => d.ItemName1),
        new("ItemQuantity1", "itemquantity1", "itemQuantity1", FieldKind.Int32, Getter: static d => d.ItemQuantity1),
        new("ItemName2", "itemname2", "itemName2", FieldKind.String, 255, Getter: static d => d.ItemName2),
        new("ItemQuantity2", "itemquantity2", "itemQuantity2", FieldKind.Int32, Getter: static d => d.ItemQuantity2),
        new("ItemName3", "itemname3", "itemName3", FieldKind.String, 255, Getter: static d => d.ItemName3),
        new("ItemQuantity3", "itemquantity3", "itemQuantity3", FieldKind.Int32, Getter: static d => d.ItemQuantity3),
        new("ItemName4", "itemname4", "itemName4", FieldKind.String, 255, Getter: static d => d.ItemName4),
        new("ItemQuantity4", "itemquantity4", "itemQuantity4", FieldKind.Int32, Getter: static d => d.ItemQuantity4),
        new("ItemName5", "itemname5", "itemName5", FieldKind.String, 255, Getter: static d => d.ItemName5),
        new("ItemQuantity5", "itemquantity5", "itemQuantity5", FieldKind.Int32, Getter: static d => d.ItemQuantity5),
        new("ItemName6", "itemname6", "itemName6", FieldKind.String, 255, Getter: static d => d.ItemName6),
        new("ItemQuantity6", "itemquantity6", "itemQuantity6", FieldKind.Int32, Getter: static d => d.ItemQuantity6),
        new("ItemName7", "itemname7", "itemName7", FieldKind.String, 255, Getter: static d => d.ItemName7),
        new("ItemQuantity7", "itemquantity7", "itemQuantity7", FieldKind.Int32, Getter: static d => d.ItemQuantity7),
        new("ItemName8", "itemname8", "itemName8", FieldKind.String, 255, Getter: static d => d.ItemName8),
        new("ItemQuantity8", "itemquantity8", "itemQuantity8", FieldKind.Int32, Getter: static d => d.ItemQuantity8),
        new("ItemName9", "itemname9", "itemName9", FieldKind.String, 255, Getter: static d => d.ItemName9),
        new("ItemQuantity9", "itemquantity9", "itemQuantity9", FieldKind.Int32, Getter: static d => d.ItemQuantity9),
        new("ItemName10", "itemname10", "itemName10", FieldKind.String, 255, Getter: static d => d.ItemName10),
        new("ItemQuantity10", "itemquantity10", "itemQuantity10", FieldKind.Int32, Getter: static d => d.ItemQuantity10),
        new("ServiceCharge", "servicecharge", "serviceCharge", FieldKind.Decimal, Getter: static d => d.ServiceCharge),
        new("Barangay", "barangay", "barangay", FieldKind.String, 255, Getter: static d => d.Barangay),
        new("City", "city", "city", FieldKind.String, 255, Getter: static d => d.City),
        new("addressCoordinates", "addresscoordinates", "addressCoordinates", FieldKind.String, 1000, Getter: static d => d.AddressCoordinates),
        new("techModifiedDate", "techmodifieddate", "techModifiedDate", FieldKind.DateTime, Getter: static d => d.TechModifiedDate),
        new("assignedBy", "assignedby", "assignedBy", FieldKind.String, 100, Getter: static d => d.AssignedBy),
        new("assignedDate", "assigneddate", "assignedDate", FieldKind.DateTime, Getter: static d => d.AssignedDate),
        new("AssignedTeamId", "assignedteamid", "assignedTeamId", FieldKind.Int32, Getter: static d => d.AssignedTeamId),
        new("LegacyOrderId", "legacyorderid", "legacyOrderId", FieldKind.String, 50, StringDbType: DbType.AnsiString)
    ];

    private static readonly Dictionary<string, ServiceOrderFieldSpec> FieldByNormalizedKey = BuildFieldLookup();

    private static Dictionary<string, ServiceOrderFieldSpec> BuildFieldLookup()
    {
        var map = new Dictionary<string, ServiceOrderFieldSpec>(StringComparer.OrdinalIgnoreCase);
        foreach (var spec in WritableFields)
        {
            map[spec.NormalizedKey] = spec;
            if (spec.ExtraKeys is not null)
            {
                foreach (var alias in spec.ExtraKeys)
                {
                    map[NormalizeKey(alias)] = spec;
                }
            }
        }
        return map;
    }

    private sealed record ParsedWriteInput(
        Dictionary<string, string?> ScalarValues,
        Dictionary<ServiceOrderImageSlotSpec, IFormFile> UploadedFiles,
        HashSet<ServiceOrderImageSlotSpec> DeleteSlots);

    private static void MapV2WriteAndUtilityEndpoints(RouteGroupBuilder group, string itemPolicy)
    {
        group.MapGet("/summary", async (SqlConnectionFactory db, CancellationToken ct) =>
        {
            await using var conn = db.CreateConnection();
            await conn.OpenAsync(ct);

            var sql = $"""
                SELECT COUNT(*) FROM {TableName};

                SELECT ISNULL(NULLIF(LTRIM(RTRIM(SupportStatus)), N''), N'Unassigned') AS [Key], COUNT(*) AS [Count]
                FROM {TableName}
                GROUP BY ISNULL(NULLIF(LTRIM(RTRIM(SupportStatus)), N''), N'Unassigned')
                ORDER BY [Count] DESC;

                SELECT ISNULL(NULLIF(LTRIM(RTRIM(VisitStatus)), N''), N'Unassigned') AS [Key], COUNT(*) AS [Count]
                FROM {TableName}
                GROUP BY ISNULL(NULLIF(LTRIM(RTRIM(VisitStatus)), N''), N'Unassigned')
                ORDER BY [Count] DESC;

                SELECT ISNULL(NULLIF(LTRIM(RTRIM(Concern)), N''), N'Unspecified') AS [Key], COUNT(*) AS [Count]
                FROM {TableName}
                GROUP BY ISNULL(NULLIF(LTRIM(RTRIM(Concern)), N''), N'Unspecified')
                ORDER BY [Count] DESC;

                SELECT ISNULL(NULLIF(LTRIM(RTRIM(PriorityLevel)), N''), N'Unspecified') AS [Key], COUNT(*) AS [Count]
                FROM {TableName}
                GROUP BY ISNULL(NULLIF(LTRIM(RTRIM(PriorityLevel)), N''), N'Unspecified')
                ORDER BY [Count] DESC;
                """;

            using var multi = await conn.QueryMultipleAsync(
                new CommandDefinition(sql, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

            var total = await multi.ReadSingleAsync<int>();
            var bySupport = (await multi.ReadAsync<CountBucketDto>()).AsList();
            var byVisit = (await multi.ReadAsync<CountBucketDto>()).AsList();
            var byConcern = (await multi.ReadAsync<CountBucketDto>()).AsList();
            var byPriority = (await multi.ReadAsync<CountBucketDto>()).AsList();

            return Results.Ok(new ServiceOrdersSummaryDto(total, bySupport, byVisit, byConcern, byPriority));
        })
        .CacheOutput("ServiceOrdersList")
        .WithSummary("Fetch ServiceOrders summary counts by support status, visit status, concern, and priority")
        .Produces<ServiceOrdersSummaryDto>(StatusCodes.Status200OK);

        group.MapGet("/{id:int}/images", async (
            int id,
            SqlConnectionFactory db,
            ServiceOrderImageStorage imageStorage,
            CancellationToken ct) =>
        {
            await using var conn = db.CreateConnection();
            await conn.OpenAsync(ct);

            var sql = $"""
                SELECT TOP 1
                    ClientSignature,
                    Image1,
                    Image2,
                    Image3,
                    Image4,
                    housefrontpicture AS HouseFrontPicture
                FROM {TableName}
                WHERE id = @Id;
                """;

            var row = await conn.QueryFirstOrDefaultAsync<ServiceOrderImagePathsRow>(
                new CommandDefinition(sql, new { Id = id }, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

            if (row is null)
            {
                return Results.NotFound(new { message = $"ServiceOrder {id} not found." });
            }

            var clientSigTask = imageStorage.ReadSlotAsync(row.ClientSignature, ct);
            var img1Task = imageStorage.ReadSlotAsync(row.Image1, ct);
            var img2Task = imageStorage.ReadSlotAsync(row.Image2, ct);
            var img3Task = imageStorage.ReadSlotAsync(row.Image3, ct);
            var img4Task = imageStorage.ReadSlotAsync(row.Image4, ct);
            var houseTask = imageStorage.ReadSlotAsync(row.HouseFrontPicture, ct);

            await Task.WhenAll(clientSigTask, img1Task, img2Task, img3Task, img4Task, houseTask);

            return Results.Ok(new ServiceOrderImagesResponse(
                Id: id,
                ClientSignature: clientSigTask.Result,
                Image1: img1Task.Result,
                Image2: img2Task.Result,
                Image3: img3Task.Result,
                Image4: img4Task.Result,
                HouseFrontPicture: houseTask.Result));
        })
        .CacheOutput(itemPolicy)
        .WithSummary("Fetch ServiceOrder image payloads or URLs without mutating disk files")
        .Produces<ServiceOrderImagesResponse>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/", (
            HttpContext ctx,
            SqlConnectionFactory db,
            ServiceOrderImageStorage imageStorage,
            TransactionalEmailService emailService,
            EmailLogWriter emailLogWriter,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            WatermarkSnapshotCache snapshotCache,
            IOutputCacheStore outputCacheStore,
            CancellationToken ct) =>
            CreateServiceOrderAsync(ctx, db, imageStorage, emailService, emailLogWriter, auditWriter, userCache, snapshotCache, outputCacheStore, ct))
        .DisableAntiforgery()
        .WithServiceOrderWriteRequestBody("ServiceOrder payload (application/json or multipart/form-data with optional image files)")
        .WithSummary("Create a ServiceOrder (supports application/json and multipart/form-data image uploads)")
        .Produces<ServiceOrderDto>(StatusCodes.Status201Created)
        .ProducesValidationProblem();

        group.MapPatch("/{id:int}", (
            int id,
            HttpContext ctx,
            SqlConnectionFactory db,
            ServiceOrderImageStorage imageStorage,
            TransactionalEmailService emailService,
            EmailLogWriter emailLogWriter,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            WatermarkSnapshotCache snapshotCache,
            IOutputCacheStore outputCacheStore,
            CancellationToken ct) =>
            UpdateServiceOrderAsync(id, ctx, db, imageStorage, emailService, emailLogWriter, auditWriter, userCache, snapshotCache, outputCacheStore, ct))
        .DisableAntiforgery()
        .WithServiceOrderWriteRequestBody("Partial ServiceOrder fields and/or image uploads or delete flags")
        .WithSummary("Partially update a ServiceOrder while preserving omitted fields and images")
        .Produces<ServiceOrderDto>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPut("/{id:int}", (
            int id,
            HttpContext ctx,
            SqlConnectionFactory db,
            ServiceOrderImageStorage imageStorage,
            TransactionalEmailService emailService,
            EmailLogWriter emailLogWriter,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            WatermarkSnapshotCache snapshotCache,
            IOutputCacheStore outputCacheStore,
            CancellationToken ct) =>
            UpdateServiceOrderAsync(id, ctx, db, imageStorage, emailService, emailLogWriter, auditWriter, userCache, snapshotCache, outputCacheStore, ct))
        .DisableAntiforgery()
        .WithServiceOrderWriteRequestBody("ServiceOrder fields and/or image uploads or delete flags")
        .WithSummary("Update a ServiceOrder safely while preserving omitted fields and images")
        .Produces<ServiceOrderDto>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> CreateServiceOrderAsync(
        HttpContext ctx,
        SqlConnectionFactory db,
        ServiceOrderImageStorage imageStorage,
        TransactionalEmailService emailService,
        EmailLogWriter emailLogWriter,
        AuditWriter auditWriter,
        AuditUserCache userCache,
        WatermarkSnapshotCache snapshotCache,
        IOutputCacheStore outputCacheStore,
        CancellationToken ct)
    {
        var (parsed, parseError) = await ParseWriteInputAsync(ctx, imageStorage, ct);
        if (parseError is not null)
        {
            return parseError;
        }

        var errors = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        var manilaNow = GetManilaNow();

        var columns = new List<string>();
        var values = new List<string>();
        var sqlParams = new DynamicParameters();
        var setColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string? supportStatusVal = null;
        string? visitStatusVal = null;
        string? concernVal = null;
        string? repairCategoryVal = null;
        string? barangayVal = null;
        string? cityVal = null;

        foreach (var spec in WritableFields)
        {
            if (!parsed!.ScalarValues.TryGetValue(spec.NormalizedKey, out var raw))
            {
                continue;
            }

            var paramName = $"p_{spec.NormalizedKey}";
            if (!TryAddTypedParameter(spec, raw, isCreate: true, paramName, sqlParams, errors, out var parsedString))
            {
                continue;
            }

            columns.Add(spec.SqlColumn);
            values.Add($"@{paramName}");
            setColumns.Add(spec.NormalizedKey);

            switch (spec.NormalizedKey)
            {
                case "supportstatus":
                    supportStatusVal = parsedString;
                    break;
                case "visitstatus":
                    visitStatusVal = parsedString;
                    break;
                case "concern":
                    concernVal = parsedString;
                    break;
                case "repaircategory":
                    repairCategoryVal = parsedString;
                    break;
                case "barangay":
                    barangayVal = parsedString;
                    break;
                case "city":
                    cityVal = parsedString;
                    break;
            }
        }

        if (!setColumns.Contains("createddate"))
        {
            columns.Add("createdDate");
            values.Add("@p_createddate");
            sqlParams.Add("p_createddate", manilaNow, DbType.DateTime);
        }

        if (!setColumns.Contains("modifieddate"))
        {
            columns.Add("ModifiedDate");
            values.Add("@p_modifieddate");
            sqlParams.Add("p_modifieddate", manilaNow, DbType.DateTime);
        }

        if (!setColumns.Contains("supportstatus") || string.IsNullOrWhiteSpace(supportStatusVal))
        {
            supportStatusVal = !string.IsNullOrWhiteSpace(visitStatusVal)
                ? DeriveSupportStatusFromVisitStatus(visitStatusVal) ?? "Pending"
                : "Pending";

            if (!setColumns.Contains("supportstatus"))
            {
                columns.Add("SupportStatus");
                values.Add("@p_supportstatus");
                sqlParams.Add("p_supportstatus", supportStatusVal, DbType.String, size: 100);
            }
            else
            {
                var idx = columns.FindIndex(c => string.Equals(c, "SupportStatus", StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                {
                    values[idx] = "@p_supportstatus_sync";
                    sqlParams.Add("p_supportstatus_sync", supportStatusVal, DbType.String, size: 100);
                }
            }
        }

        if (!setColumns.Contains("legacyorderid"))
        {
            columns.Add("LegacyOrderId");
            values.Add("@p_legacyorderid");
            sqlParams.Add("p_legacyorderid", manilaNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture), DbType.AnsiString, size: 50);
        }

        foreach (var slot in ServiceOrderImageStorage.Slots)
        {
            if (parsed!.UploadedFiles.ContainsKey(slot) || parsed.DeleteSlots.Contains(slot))
            {
                continue;
            }

            var slotNorm = NormalizeKey(slot.JsonFieldName);
            if (parsed.ScalarValues.TryGetValue(slotNorm, out var rawSlotPath) && !IsEmptyOrNullToken(rawSlotPath))
            {
                var trimmed = rawSlotPath!.Trim();
                if (trimmed.Length > 5000)
                {
                    errors[slot.JsonFieldName] = [$"{slot.JsonFieldName} must not exceed 5000 characters."];
                    continue;
                }

                var paramName = $"p_img_{slot.SlotName}";
                columns.Add(slot.DbColumnName);
                values.Add($"@{paramName}");
                sqlParams.Add(paramName, trimmed, DbType.AnsiString, size: 5000);
            }
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        await using var conn = db.CreateWriteConnection();
        await conn.OpenAsync(ct);

        await ResolveAndAddDerivedCodesAsync(
            conn,
            resolveSupportStatus: true,
            supportStatusVal,
            resolveVisitStatus: !string.IsNullOrWhiteSpace(visitStatusVal),
            visitStatusVal,
            resolveConcern: !string.IsNullOrWhiteSpace(concernVal),
            concernVal,
            resolveRepairCategory: !string.IsNullOrWhiteSpace(repairCategoryVal),
            repairCategoryVal,
            resolveBarangay: !string.IsNullOrWhiteSpace(barangayVal),
            barangayVal,
            cityVal,
            columns,
            values,
            assignments: null,
            sqlParams,
            ct);

        var insertSql = $"""
            INSERT INTO {TableName} ({string.Join(", ", columns)})
            OUTPUT INSERTED.id
            VALUES ({string.Join(", ", values)});
            """;

        var savedDiskFiles = new List<string>();
        int newId;

        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            newId = await conn.ExecuteScalarAsync<int>(
                new CommandDefinition(insertSql, sqlParams, transaction: tx, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

            if (parsed!.UploadedFiles.Count > 0)
            {
                var imageAssignments = new List<string>();
                var imgParams = new DynamicParameters();
                imgParams.Add("Id", newId, DbType.Int32);

                foreach (var (slot, file) in parsed.UploadedFiles)
                {
                    var savedPath = await imageStorage.SaveAsync(newId, slot.SlotName, file, ct);
                    savedDiskFiles.Add(savedPath);

                    var pName = $"img_{slot.SlotName}";
                    imageAssignments.Add($"{slot.DbColumnName} = @{pName}");
                    imgParams.Add(pName, savedPath, DbType.AnsiString, size: 5000);
                }

                var updateImgSql = $"""
                    UPDATE {TableName}
                    SET {string.Join(", ", imageAssignments)}
                    WHERE id = @Id;
                    """;

                await conn.ExecuteAsync(
                    new CommandDefinition(updateImgSql, imgParams, transaction: tx, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));
            }

            await tx.CommitAsync(ct);
        }
        catch
        {
            try
            {
                await tx.RollbackAsync(CancellationToken.None);
            }
            catch
            {
                // Ignore rollback failure
            }

            foreach (var filePath in savedDiskFiles)
            {
                imageStorage.TryDeleteFileSafe(filePath);
            }

            throw;
        }

        var created = await FetchByIdAsync(conn, newId, db.CommandTimeoutSeconds, ct);
        if (created is null)
        {
            return Results.Problem("ServiceOrder was created but could not be reloaded.", statusCode: StatusCodes.Status500InternalServerError);
        }

        await EvictServiceOrderCachesAsync(outputCacheStore, ct);
        await WriteServiceOrderAuditAsync(
            ctx,
            action: "CREATE",
            before: null,
            after: created,
            auditWriter,
            userCache,
            ct);

        await ApplySubscriberLifecycleAsync(
            ctx,
            conn,
            db.CommandTimeoutSeconds,
            created,
            auditWriter,
            userCache,
            snapshotCache,
            outputCacheStore,
            useLegacyFallbackActor: true,
            ct);

        var emailResult = await emailService.SendServiceOrderCreatedAsync(created, ct);
        ctx.Response.Headers["X-Email-Notification"] = emailResult.HeaderValue;

        if (emailResult.Attempted || !string.IsNullOrWhiteSpace(created.EmailAddress))
        {
            var actor = await AuditRequestContext.ResolveActorAsync(
                ctx,
                created.ModifiedBy ?? created.UserEmail ?? created.RequestedBy,
                userCache,
                ct);
            await LogServiceOrderEmailAsync(
                ctx,
                emailService,
                emailLogWriter,
                created,
                category: "SERVICE_ORDER_CREATED",
                subject: $"Your Service Order (#{created.Id.ToString(CultureInfo.InvariantCulture)}) has been received",
                bodyPreview: $"Service Order #{created.Id.ToString(CultureInfo.InvariantCulture)} received ({created.Concern ?? "Support Request"}).",
                emailResult,
                actor,
                ct);
        }

        return Results.Created($"/api/v2/ServiceOrders/{created.Id}", created);
    }

    private static async Task<IResult> UpdateServiceOrderAsync(
        int id,
        HttpContext ctx,
        SqlConnectionFactory db,
        ServiceOrderImageStorage imageStorage,
        TransactionalEmailService emailService,
        EmailLogWriter emailLogWriter,
        AuditWriter auditWriter,
        AuditUserCache userCache,
        WatermarkSnapshotCache snapshotCache,
        IOutputCacheStore outputCacheStore,
        CancellationToken ct)
    {
        var (parsed, parseError) = await ParseWriteInputAsync(ctx, imageStorage, ct);
        if (parseError is not null)
        {
            return parseError;
        }

        await using var conn = db.CreateWriteConnection();
        await conn.OpenAsync(ct);

        var existing = await FetchByIdAsync(conn, id, db.CommandTimeoutSeconds, ct);
        if (existing is null)
        {
            return Results.NotFound(new { message = $"ServiceOrder {id} not found." });
        }

        var errors = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        var assignments = new List<string>();
        var sqlParams = new DynamicParameters();
        sqlParams.Add("Id", id, DbType.Int32);

        var hasSupportStatus = false;
        var hasVisitStatus = false;
        var hasConcern = false;
        var hasRepairCategory = false;
        var hasBarangay = false;
        var hasExplicitModifiedBy = false;
        var hasExplicitActorField = false;

        string? supportStatusVal = null;
        string? visitStatusVal = null;
        string? concernVal = null;
        string? repairCategoryVal = null;
        string? barangayVal = null;
        var effectiveCity = existing.City;

        foreach (var spec in WritableFields)
        {
            if (string.Equals(spec.NormalizedKey, "modifieddate", StringComparison.Ordinal))
            {
                continue;
            }

            if (!parsed!.ScalarValues.TryGetValue(spec.NormalizedKey, out var raw))
            {
                continue;
            }

            var paramName = $"p_{spec.NormalizedKey}";
            if (!TryAddTypedParameter(spec, raw, isCreate: false, paramName, sqlParams, errors, out var parsedString))
            {
                continue;
            }

            assignments.Add($"{spec.SqlColumn} = @{paramName}");

            switch (spec.NormalizedKey)
            {
                case "modifiedby":
                    if (!IsEmptyOrNullToken(raw))
                    {
                        hasExplicitModifiedBy = true;
                        hasExplicitActorField = true;
                    }
                    break;
                case "useremail":
                    if (!IsEmptyOrNullToken(raw))
                    {
                        hasExplicitActorField = true;
                    }
                    break;
                case "supportstatus":
                    hasSupportStatus = true;
                    supportStatusVal = parsedString;
                    break;
                case "visitstatus":
                    hasVisitStatus = true;
                    visitStatusVal = parsedString;
                    break;
                case "concern":
                    hasConcern = true;
                    concernVal = parsedString;
                    break;
                case "repaircategory":
                    hasRepairCategory = true;
                    repairCategoryVal = parsedString;
                    break;
                case "barangay":
                    hasBarangay = true;
                    barangayVal = parsedString;
                    break;
                case "city":
                    effectiveCity = parsedString;
                    break;
            }
        }

        if (hasVisitStatus && !string.IsNullOrWhiteSpace(visitStatusVal))
        {
            var visitStatusChanged = !string.Equals(
                visitStatusVal.Trim(),
                existing.VisitStatus?.Trim(),
                StringComparison.OrdinalIgnoreCase);
            var supportStatusBlankOrUnchanged = !hasSupportStatus ||
                string.IsNullOrWhiteSpace(supportStatusVal) ||
                string.Equals(supportStatusVal.Trim(), existing.SupportStatus?.Trim(), StringComparison.OrdinalIgnoreCase);

            if (!hasSupportStatus || (visitStatusChanged && supportStatusBlankOrUnchanged))
            {
                var derivedSupport = DeriveSupportStatusFromVisitStatus(visitStatusVal);
                if (!string.IsNullOrWhiteSpace(derivedSupport))
                {
                    supportStatusVal = derivedSupport;
                    assignments.RemoveAll(a => a.StartsWith("SupportStatus =", StringComparison.OrdinalIgnoreCase));
                    assignments.Add("SupportStatus = @p_supportstatus_sync");
                    sqlParams.Add("p_supportstatus_sync", supportStatusVal, DbType.String, size: 100);
                    hasSupportStatus = true;
                }
            }
        }

        foreach (var slot in ServiceOrderImageStorage.Slots)
        {
            var slotNorm = NormalizeKey(slot.JsonFieldName);
            if (!parsed!.UploadedFiles.ContainsKey(slot) &&
                !parsed.DeleteSlots.Contains(slot) &&
                parsed.ScalarValues.TryGetValue(slotNorm, out var rawSlotPath) &&
                !IsEmptyOrNullToken(rawSlotPath))
            {
                var trimmed = rawSlotPath!.Trim();
                if (trimmed.Length > 5000)
                {
                    errors[slot.JsonFieldName] = [$"{slot.JsonFieldName} must not exceed 5000 characters."];
                    continue;
                }

                var existingSlotPath = GetExistingSlotPath(existing, slot);
                if (!string.Equals(existingSlotPath, trimmed, StringComparison.Ordinal))
                {
                    var pName = $"p_img_{slot.SlotName}";
                    assignments.Add($"{slot.DbColumnName} = @{pName}");
                    sqlParams.Add(pName, trimmed, DbType.AnsiString, size: 5000);
                }
            }
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        if (assignments.Count == 0 && parsed!.UploadedFiles.Count == 0 && parsed.DeleteSlots.Count == 0)
        {
            return Results.Ok(existing);
        }

        assignments.Add("ModifiedDate = @p_modifieddate");
        sqlParams.Add("p_modifieddate", ManilaTime.Now(), DbType.DateTime);

        if (!hasExplicitModifiedBy)
        {
            var resolvedActor = await AuditRequestContext.ResolveActorAsync(ctx, fallbackActor: null, userCache, ct);
            var actorLabel = !string.IsNullOrWhiteSpace(resolvedActor.ActorEmail)
                ? resolvedActor.ActorEmail.Trim()
                : (!string.IsNullOrWhiteSpace(resolvedActor.ActorName) ? resolvedActor.ActorName.Trim() : null);
            if (!string.IsNullOrWhiteSpace(actorLabel))
            {
                var truncatedActor = actorLabel.Length <= 100 ? actorLabel : actorLabel[..100];
                assignments.RemoveAll(a => a.StartsWith("ModifiedBy =", StringComparison.OrdinalIgnoreCase));
                assignments.Add("ModifiedBy = @p_modifiedby_actor");
                sqlParams.Add("p_modifiedby_actor", truncatedActor, DbType.String, size: 100);
            }
        }

        await ResolveAndAddDerivedCodesAsync(
            conn,
            resolveSupportStatus: hasSupportStatus,
            supportStatusVal,
            resolveVisitStatus: hasVisitStatus,
            visitStatusVal,
            resolveConcern: hasConcern,
            concernVal,
            resolveRepairCategory: hasRepairCategory,
            repairCategoryVal,
            resolveBarangay: hasBarangay,
            barangayVal,
            effectiveCity,
            columns: null,
            values: null,
            assignments: assignments,
            sqlParams: sqlParams,
            ct: ct);

        var slotsToDeleteAfterCommit = new List<(ServiceOrderImageSlotSpec Slot, string? ExistingPath)>();
        foreach (var slot in parsed!.DeleteSlots)
        {
            if (parsed.UploadedFiles.ContainsKey(slot))
            {
                continue;
            }

            var existingPath = GetExistingSlotPath(existing, slot);
            slotsToDeleteAfterCommit.Add((slot, existingPath));
            assignments.Add($"{slot.DbColumnName} = NULL");
        }

        var stagedUploads = new List<(ServiceOrderImageSlotSpec Slot, string TempPath, string FinalPath)>();
        try
        {
            foreach (var (slot, file) in parsed.UploadedFiles)
            {
                var (tempPath, finalPath) = await imageStorage.StageUploadAsync(id, slot.SlotName, file, ct);
                stagedUploads.Add((slot, tempPath, finalPath));
                var pName = $"p_imgfile_{slot.SlotName}";
                assignments.Add($"{slot.DbColumnName} = @{pName}");
                sqlParams.Add(pName, finalPath, DbType.AnsiString, size: 5000);
            }

            var updateSql = $"""
                UPDATE {TableName}
                SET {string.Join(", ", assignments)}
                WHERE id = @Id;
                """;

            await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
            try
            {
                await conn.ExecuteAsync(
                    new CommandDefinition(updateSql, sqlParams, transaction: tx, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

                await tx.CommitAsync(ct);
            }
            catch
            {
                try
                {
                    await tx.RollbackAsync(CancellationToken.None);
                }
                catch
                {
                    // Ignore rollback failure
                }

                throw;
            }
        }
        catch
        {
            foreach (var staged in stagedUploads)
            {
                imageStorage.TryDeleteFileSafe(staged.TempPath);
            }

            throw;
        }

        foreach (var staged in stagedUploads)
        {
            imageStorage.CommitStagedUpload(id, staged.Slot.SlotName, staged.TempPath, staged.FinalPath);
        }

        foreach (var (slot, existingPath) in slotsToDeleteAfterCommit)
        {
            imageStorage.DeleteSlotFiles(id, slot.SlotName, existingPath);
        }

        var updated = await FetchByIdAsync(conn, id, db.CommandTimeoutSeconds, ct);
        if (updated is null)
        {
            return Results.NotFound(new { message = $"ServiceOrder {id} not found." });
        }

        await EvictServiceOrderCachesAsync(outputCacheStore, ct);
        await WriteServiceOrderAuditAsync(
            ctx,
            action: "UPDATE",
            before: existing,
            after: updated,
            auditWriter,
            userCache,
            ct,
            useLegacyFallbackActor: hasExplicitActorField);

        await ApplySubscriberLifecycleAsync(
            ctx,
            conn,
            db.CommandTimeoutSeconds,
            updated,
            auditWriter,
            userCache,
            snapshotCache,
            outputCacheStore,
            useLegacyFallbackActor: hasExplicitActorField,
            ct);

        if (ShouldSendRescheduleEmail(existing.VisitStatus, updated.VisitStatus))
        {
            var emailResult = await emailService.SendServiceOrderRescheduledAsync(updated, ct);
            ctx.Response.Headers["X-Email-Notification"] = emailResult.HeaderValue;

            if (emailResult.Attempted || !string.IsNullOrWhiteSpace(updated.EmailAddress))
            {
                var actor = await AuditRequestContext.ResolveActorAsync(
                    ctx,
                    hasExplicitActorField ? (updated.ModifiedBy ?? updated.UserEmail ?? updated.RequestedBy) : null,
                    userCache,
                    ct);
                await LogServiceOrderEmailAsync(
                    ctx,
                    emailService,
                    emailLogWriter,
                    updated,
                    category: "SERVICE_ORDER_RESCHEDULED",
                    subject: $"Service Order (#{updated.Id.ToString(CultureInfo.InvariantCulture)}) — Reschedule Request Received",
                    bodyPreview: $"Service Order #{updated.Id.ToString(CultureInfo.InvariantCulture)} updated for rescheduling ({updated.Concern ?? "Support Request"}).",
                    emailResult,
                    actor,
                    ct);
            }
        }

        return Results.Ok(updated);
    }

    private static async Task<(ParsedWriteInput? Input, IResult? Error)> ParseWriteInputAsync(
        HttpContext ctx,
        ServiceOrderImageStorage imageStorage,
        CancellationToken ct)
    {
        var scalarValues = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var uploadedFiles = new Dictionary<ServiceOrderImageSlotSpec, IFormFile>();
        var deleteSlots = new HashSet<ServiceOrderImageSlotSpec>();
        var errors = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

        if (ctx.Request.HasFormContentType)
        {
            IFormCollection form;
            try
            {
                form = await ctx.Request.ReadFormAsync(ct);
            }
            catch (InvalidDataException ex)
            {
                errors["body"] = [$"Invalid multipart/form-data payload: {ex.Message}"];
                return (null, Results.ValidationProblem(errors));
            }

            if (TryGetFormJsonBlob(form, out var blobJson))
            {
                if (!TryParseJsonBlobIntoScalars(blobJson, scalarValues, errors))
                {
                    return (null, Results.ValidationProblem(errors));
                }
            }

            foreach (var kvp in form)
            {
                var norm = NormalizeKey(kvp.Key);
                if (norm is "data" or "payload")
                {
                    continue;
                }

                scalarValues[norm] = kvp.Value.ToString();
            }

            foreach (var file in form.Files)
            {
                var slot = MatchFileSlot(file.Name);
                if (slot is null)
                {
                    continue;
                }

                var fileErr = imageStorage.ValidateFile(file, slot.JsonFieldName, out _);
                if (fileErr is not null)
                {
                    errors[slot.JsonFieldName] = [fileErr];
                    continue;
                }

                uploadedFiles[slot] = file;
            }
        }
        else
        {
            try
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    errors["body"] = ["Request body must be a JSON object."];
                    return (null, Results.ValidationProblem(errors));
                }

                ExtractJsonObject(doc.RootElement, scalarValues);
            }
            catch (JsonException)
            {
                errors["body"] = ["Request body is not valid JSON."];
                return (null, Results.ValidationProblem(errors));
            }
        }

        foreach (var slot in ServiceOrderImageStorage.Slots)
        {
            foreach (var delAlias in slot.DeleteAliases)
            {
                if (scalarValues.TryGetValue(NormalizeKey(delAlias), out var rawDel) &&
                    IsTruthyFlag(rawDel))
                {
                    deleteSlots.Add(slot);
                    break;
                }
            }
        }

        if (errors.Count > 0)
        {
            return (null, Results.ValidationProblem(errors));
        }

        return (new ParsedWriteInput(scalarValues, uploadedFiles, deleteSlots), null);
    }

    private static bool TryGetFormJsonBlob(IFormCollection form, out string json)
    {
        foreach (var key in new[] { "data", "payload" })
        {
            if (form.TryGetValue(key, out var val))
            {
                var s = val.ToString().Trim();
                if (!string.IsNullOrEmpty(s))
                {
                    json = s;
                    return true;
                }
            }
        }

        json = string.Empty;
        return false;
    }

    private static bool TryParseJsonBlobIntoScalars(
        string json,
        Dictionary<string, string?> scalarValues,
        Dictionary<string, string[]> errors)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                errors["data"] = ["Form 'data' field must be a JSON object."];
                return false;
            }

            ExtractJsonObject(doc.RootElement, scalarValues);
            return true;
        }
        catch (JsonException)
        {
            errors["data"] = ["Form 'data' field contains invalid JSON."];
            return false;
        }
    }

    private static void ExtractJsonObject(JsonElement root, Dictionary<string, string?> target)
    {
        foreach (var prop in root.EnumerateObject())
        {
            var norm = NormalizeKey(prop.Name);
            target[norm] = prop.Value.ValueKind switch
            {
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                JsonValueKind.String => prop.Value.GetString(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Number => prop.Value.GetRawText(),
                _ => prop.Value.GetRawText()
            };
        }
    }

    private static bool TryAddTypedParameter(
        ServiceOrderFieldSpec spec,
        string? raw,
        bool isCreate,
        string paramName,
        DynamicParameters sqlParams,
        Dictionary<string, string[]> errors,
        out string? parsedString)
    {
        parsedString = null;
        var isEmpty = IsEmptyOrNullToken(raw);

        switch (spec.Kind)
        {
            case FieldKind.String:
                if (isEmpty)
                {
                    if (!isCreate)
                    {
                        sqlParams.Add(paramName, null, spec.StringDbType, size: spec.MaxLength);
                        return true;
                    }

                    sqlParams.Add(paramName, null, spec.StringDbType, size: spec.MaxLength);
                    return true;
                }

                var trimmed = raw!.Trim();
                if (spec.MaxLength > 0 && trimmed.Length > spec.MaxLength)
                {
                    errors[spec.DisplayName] = [$"{spec.DisplayName} must not exceed {spec.MaxLength} characters."];
                    return false;
                }

                parsedString = trimmed;
                sqlParams.Add(paramName, trimmed, spec.StringDbType, size: spec.MaxLength);
                return true;

            case FieldKind.DateTime:
                if (isEmpty)
                {
                    sqlParams.Add(paramName, null, DbType.DateTime);
                    return true;
                }

                if (!TryParseManilaDateTime(raw!, out var dt))
                {
                    errors[spec.DisplayName] = [$"{spec.DisplayName} must be a valid date/time value."];
                    return false;
                }

                sqlParams.Add(paramName, dt, DbType.DateTime);
                return true;

            case FieldKind.Int32:
                if (isEmpty)
                {
                    sqlParams.Add(paramName, null, DbType.Int32);
                    return true;
                }

                if (!int.TryParse(raw!.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var intVal))
                {
                    errors[spec.DisplayName] = [$"{spec.DisplayName} must be a valid integer."];
                    return false;
                }

                sqlParams.Add(paramName, intVal, DbType.Int32);
                return true;

            case FieldKind.Decimal:
                if (isEmpty)
                {
                    sqlParams.Add(paramName, null, DbType.Decimal);
                    return true;
                }

                if (!decimal.TryParse(raw!.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var decVal))
                {
                    errors[spec.DisplayName] = [$"{spec.DisplayName} must be a valid decimal number."];
                    return false;
                }

                sqlParams.Add(paramName, decVal, DbType.Decimal);
                return true;

            default:
                return false;
        }
    }

    private static async Task ResolveAndAddDerivedCodesAsync(
        SqlConnection conn,
        bool resolveSupportStatus,
        string? supportStatusVal,
        bool resolveVisitStatus,
        string? visitStatusVal,
        bool resolveConcern,
        string? concernVal,
        bool resolveRepairCategory,
        string? repairCategoryVal,
        bool resolveBarangay,
        string? barangayVal,
        string? cityVal,
        List<string>? columns,
        List<string>? values,
        List<string>? assignments,
        DynamicParameters sqlParams,
        CancellationToken ct)
    {
        if (resolveSupportStatus)
        {
            var code = await LookupStatusCodeAsync(conn, "SO_SUPPORT", supportStatusVal, ct);
            AddDerivedParam("SupportStatusCode", "d_supportstatuscode", code, DbType.AnsiString, 30, columns, values, assignments, sqlParams);
        }

        if (resolveVisitStatus)
        {
            var code = await LookupStatusCodeAsync(conn, "SO_VISIT", visitStatusVal, ct);
            AddDerivedParam("VisitStatusCode", "d_visitstatuscode", code, DbType.AnsiString, 30, columns, values, assignments, sqlParams);
        }

        if (resolveConcern)
        {
            var code = await LookupStatusCodeAsync(conn, "CONCERN", concernVal, ct);
            AddDerivedParam("ConcernCode", "d_concerncode", code, DbType.AnsiString, 40, columns, values, assignments, sqlParams);
        }

        if (resolveRepairCategory)
        {
            var code = await LookupStatusCodeAsync(conn, "REPAIR_CATEGORY", repairCategoryVal, ct);
            AddDerivedParam("RepairCategoryCode", "d_repaircategorycode", code, DbType.AnsiString, 40, columns, values, assignments, sqlParams);
        }

        if (resolveBarangay)
        {
            int? barangayId = null;
            if (!string.IsNullOrWhiteSpace(barangayVal))
            {
                const string brgySql = """
                    SELECT TOP 1 id
                    FROM dbo.Barangay
                    WHERE LOWER(LTRIM(RTRIM(name))) = LOWER(@Name)
                    ORDER BY CASE WHEN @City IS NOT NULL AND LOWER(LTRIM(RTRIM(ISNULL(city, N'')))) = LOWER(@City) THEN 0 ELSE 1 END, id ASC;
                    """;
                barangayId = await conn.QueryFirstOrDefaultAsync<int?>(
                    new CommandDefinition(brgySql, new
                    {
                        Name = barangayVal.Trim(),
                        City = string.IsNullOrWhiteSpace(cityVal) ? null : cityVal.Trim()
                    }, commandTimeout: 10, cancellationToken: ct));
            }

            if (columns is not null && values is not null)
            {
                columns.Add("BarangayId");
                values.Add("@d_barangayid");
            }
            else if (assignments is not null)
            {
                assignments.Add("BarangayId = @d_barangayid");
            }

            sqlParams.Add("d_barangayid", barangayId, DbType.Int32);
        }
    }

    private static async Task<string?> LookupStatusCodeAsync(
        SqlConnection conn,
        string type,
        string? rawValue,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return null;
        }

        const string sql = """
            SELECT TOP 1 code
            FROM dbo.Status
            WHERE [type] = @Type
              AND (
                    LOWER(LTRIM(RTRIM([name]))) = LOWER(@Val)
                 OR LOWER(LTRIM(RTRIM(code))) = LOWER(@Val)
                 OR (@Type = N'SO_VISIT' AND LOWER(@Val) = N'rescheduled' AND LOWER(LTRIM(RTRIM([name]))) = N'reschedule')
              )
            ORDER BY CASE WHEN isenabled = 1 THEN 0 ELSE 1 END, id ASC;
            """;

        return await conn.QueryFirstOrDefaultAsync<string?>(
            new CommandDefinition(sql, new { Type = type, Val = rawValue.Trim() }, commandTimeout: 10, cancellationToken: ct));
    }

    private static void AddDerivedParam(
        string sqlColumn,
        string paramName,
        string? value,
        DbType dbType,
        int size,
        List<string>? columns,
        List<string>? values,
        List<string>? assignments,
        DynamicParameters sqlParams)
    {
        if (columns is not null && values is not null)
        {
            columns.Add(sqlColumn);
            values.Add($"@{paramName}");
        }
        else if (assignments is not null)
        {
            assignments.Add($"{sqlColumn} = @{paramName}");
        }

        sqlParams.Add(paramName, value, dbType, size: size);
    }

    private static Task<ServiceOrderDto?> FetchByIdAsync(SqlConnection conn, int id, int timeoutSeconds, CancellationToken ct)
    {
        var sql = $"SELECT TOP 1 {SelectColumns} FROM {TableName} WHERE id = @Id;";
        return conn.QueryFirstOrDefaultAsync<ServiceOrderDto>(
            new CommandDefinition(sql, new { Id = id }, commandTimeout: timeoutSeconds, cancellationToken: ct));
    }

    private static async Task EvictServiceOrderCachesAsync(IOutputCacheStore outputCacheStore, CancellationToken ct)
    {
        await outputCacheStore.EvictByTagAsync(ServiceOrdersCacheTag, ct);
        await outputCacheStore.EvictByTagAsync(AssignmentsEndpoints.AssignmentsCacheTag, ct);
    }

    private static async Task WriteServiceOrderAuditAsync(
        HttpContext ctx,
        string action,
        ServiceOrderDto? before,
        ServiceOrderDto after,
        AuditWriter auditWriter,
        AuditUserCache userCache,
        CancellationToken ct,
        bool useLegacyFallbackActor = true)
    {
        var beforeDict = before is null ? null : ToAuditDict(before);
        var afterDict = ToAuditDict(after);
        var diff = AuditWriter.BuildChangesJson(beforeDict, afterDict, action);

        if (diff.ChangedFieldNames.Count == 0)
        {
            return;
        }

        var fallbackActor = useLegacyFallbackActor
            ? (after.ModifiedBy ?? after.UserEmail ?? after.RequestedBy)
            : null;
        var actor = await AuditRequestContext.ResolveActorAsync(ctx, fallbackActor, userCache, ct);

        await auditWriter.WriteDirectAsync(
            new AuditLogInsert(
                EntityName: "ServiceOrders",
                RecordId: after.Id.ToString(CultureInfo.InvariantCulture),
                RecordKey: after.AccountNumber,
                SecondaryKey: null,
                Action: action,
                ChangedFields: diff.ChangedFieldsCsv,
                ChangesJson: diff.ChangesJson,
                ActorId: actor.ActorId,
                ActorEmail: actor.ActorEmail,
                ActorName: actor.ActorName,
                Source: AuditRequestContext.ResolveSource(ctx),
                IpAddress: AuditRequestContext.ResolveClientIp(ctx),
                UserAgent: AuditRequestContext.ResolveUserAgent(ctx),
                OccurredAtUtc: DateTime.UtcNow,
                CaptureMethod: "API_V2"),
            ct);
    }

    private static Dictionary<string, object?> ToAuditDict(ServiceOrderDto dto)
    {
        var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var spec in WritableFields)
        {
            if (spec.Getter is not null)
            {
                dict[spec.SqlColumn.Trim('[', ']')] = spec.Getter(dto);
            }
        }

        dict["createdDate"] = dto.CreatedDate;
        dict["ClientSignature"] = dto.ClientSignature;
        dict["Image1"] = dto.Image1;
        dict["Image2"] = dto.Image2;
        dict["Image3"] = dto.Image3;
        dict["Image4"] = dto.Image4;
        dict["housefrontpicture"] = dto.HouseFrontPicture;
        return dict;
    }

    private static ServiceOrderImageSlotSpec? MatchFileSlot(string? fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName))
        {
            return null;
        }

        var norm = NormalizeKey(fieldName);
        foreach (var slot in ServiceOrderImageStorage.Slots)
        {
            foreach (var alias in slot.FileAliases)
            {
                if (string.Equals(norm, NormalizeKey(alias), StringComparison.Ordinal))
                {
                    return slot;
                }
            }
        }

        return null;
    }

    private static Task LogServiceOrderEmailAsync(
        HttpContext ctx,
        TransactionalEmailService emailService,
        EmailLogWriter emailLogWriter,
        ServiceOrderDto order,
        string category,
        string subject,
        string bodyPreview,
        EmailNotificationResult result,
        ResolvedAuditActor actor,
        CancellationToken ct) =>
        emailLogWriter.TryInsertAsync(
            new EmailLogInsert(
                EntityType: "SERVICE_ORDER",
                EntityId: order.Id.ToString(CultureInfo.InvariantCulture),
                AccountNumber: order.AccountNumber,
                JobOrderId: null,
                Category: category,
                RecipientName: order.FullName,
                RecipientEmail: string.IsNullOrWhiteSpace(order.EmailAddress) ? "(none)" : order.EmailAddress.Trim(),
                EffectiveRecipient: result.EffectiveRecipient,
                IsRedirected: result.IsRedirected,
                FromEmail: result.FromEmail ?? emailService.ResolveBaseFromEmail(),
                Subject: emailService.FormatBaseEffectiveSubject(subject),
                BodyPreview: bodyPreview,
                BodyText: bodyPreview,
                AttachmentName: null,
                Provider: result.Provider ?? emailService.ResolveBaseProviderName(),
                ProviderMessageId: result.MessageId,
                Status: EmailLogWriter.MapStatus(result),
                ErrorMessage: result.Error ?? result.SkippedReason,
                TriggerMode: "AUTO",
                SentByEmail: actor.ActorEmail,
                SentByName: actor.ActorName,
                Source: AuditRequestContext.ResolveSource(ctx),
                ClientIp: AuditRequestContext.ResolveClientIp(ctx)),
            ct);

    private static string? GetExistingSlotPath(ServiceOrderDto dto, ServiceOrderImageSlotSpec slot) =>
        slot.SlotName switch
        {
            "ClientSignature" => dto.ClientSignature,
            "Image1" => dto.Image1,
            "Image2" => dto.Image2,
            "Image3" => dto.Image3,
            "Image4" => dto.Image4,
            "HouseFrontPicture" => dto.HouseFrontPicture,
            _ => null
        };

    private static bool ShouldSendRescheduleEmail(string? previousVisitStatus, string? newVisitStatus)
    {
        if (string.IsNullOrWhiteSpace(newVisitStatus))
        {
            return false;
        }

        var isNowReschedule = IsRescheduleStatus(newVisitStatus);
        var wasAlreadyReschedule = IsRescheduleStatus(previousVisitStatus);
        return isNowReschedule && !wasAlreadyReschedule;
    }

    private static bool IsRescheduleStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return false;
        }

        var trimmed = status.Trim();
        return string.Equals(trimmed, "Reschedule", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "Rescheduled", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseManilaDateTime(string raw, out DateTime parsed)
    {
        if (!DateTime.TryParse(
                raw.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind | DateTimeStyles.AllowWhiteSpaces,
                out var dt))
        {
            parsed = default;
            return false;
        }

        if (dt.Kind == DateTimeKind.Utc)
        {
            dt = ManilaTime.ConvertUtcToManila(dt);
        }
        else if (dt.Kind == DateTimeKind.Local)
        {
            dt = ManilaTime.ConvertUtcToManila(dt.ToUniversalTime());
        }

        dt = DateTime.SpecifyKind(dt, DateTimeKind.Unspecified);
        if (dt.Year < 1753)
        {
            parsed = default;
            return false;
        }

        parsed = dt;
        return true;
    }

    private static DateTime GetManilaNow() => ManilaTime.Now();

    private static string NormalizeKey(string key) =>
        key.Trim().Replace("_", string.Empty, StringComparison.Ordinal).ToLowerInvariant();

    private static bool IsEmptyOrNullToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        var trimmed = raw.Trim();
        return string.Equals(trimmed, "null", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "undefined", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTruthyFlag(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        return string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "1", StringComparison.Ordinal) ||
               string.Equals(trimmed, "yes", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class ServiceOrderImagePathsRow
    {
        public string? ClientSignature { get; set; }
        public string? Image1 { get; set; }
        public string? Image2 { get; set; }
        public string? Image3 { get; set; }
        public string? Image4 { get; set; }
        public string? HouseFrontPicture { get; set; }
    }

    private sealed class LifecycleBillingRow
    {
        public int Id { get; set; }
        public string? AccountNo { get; set; }
        public string? Username { get; set; }
        public string? Group { get; set; }
        public string? BillingStatus { get; set; }
        public string? Status { get; set; }
    }

    private static string? DeriveSupportStatusFromVisitStatus(string? visitStatus)
    {
        if (string.IsNullOrWhiteSpace(visitStatus))
        {
            return null;
        }

        var token = new string(
            visitStatus.Trim()
                .Where(c => !char.IsWhiteSpace(c) && c != '-' && c != '_')
                .Select(char.ToLowerInvariant)
                .ToArray());

        return token switch
        {
            "" => null,
            "inprogress" => "In Progress",
            "pending" => "Pending",
            "scheduled" or "dispatched" or "reschedule" or "rescheduled" or "forvisit" => "For Visit",
            "done" or "completed" or "resolved" or "closed" => "Resolved",
            "cancelled" or "canceled" => "Cancelled",
            "failed" => "Failed",
            _ => "In Progress"
        };
    }

    private static bool IsTerminalServiceOrderCompletion(string? visitStatus, string? supportStatus)
    {
        var visit = visitStatus?.Trim();
        var support = supportStatus?.Trim();

        return string.Equals(visit, "Done", StringComparison.OrdinalIgnoreCase)
            || string.Equals(visit, "Completed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(support, "Resolved", StringComparison.OrdinalIgnoreCase)
            || string.Equals(support, "Closed", StringComparison.OrdinalIgnoreCase);
    }

    private static string? MatchLifecycleAction(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var clean = raw.Trim().ToLowerInvariant();
        if (clean.Contains("pullout", StringComparison.Ordinal) || clean.Contains("pull out", StringComparison.Ordinal))
        {
            return "Pullout";
        }

        if (clean.Contains("reconnect", StringComparison.Ordinal))
        {
            return "Reconnect";
        }

        if (clean.Contains("disconnect", StringComparison.Ordinal))
        {
            return "Disconnect";
        }

        if (clean == "retain" || clean.StartsWith("retain ", StringComparison.Ordinal))
        {
            return "Retain";
        }

        return null;
    }

    private static async Task ApplySubscriberLifecycleAsync(
        HttpContext ctx,
        SqlConnection conn,
        int commandTimeoutSeconds,
        ServiceOrderDto order,
        AuditWriter auditWriter,
        AuditUserCache userCache,
        WatermarkSnapshotCache snapshotCache,
        IOutputCacheStore outputCacheStore,
        bool useLegacyFallbackActor,
        CancellationToken ct)
    {
        if (!IsTerminalServiceOrderCompletion(order.VisitStatus, order.SupportStatus))
        {
            return;
        }

        var action = MatchLifecycleAction(order.RepairCategory) ?? MatchLifecycleAction(order.Concern);
        if (action is null)
        {
            return;
        }

        var (targetBillingStatus, targetConnectionStatus, shouldDisable) = action switch
        {
            "Pullout" => ("Pullout", "Inactive", true),
            "Disconnect" => ("Inactive", "Inactive", true),
            "Reconnect" => ("Active", "Online", false),
            "Retain" => ("Active", "Online", false),
            _ => (null, null, false)
        };

        if (targetBillingStatus is null || targetConnectionStatus is null)
        {
            return;
        }

        var acct = string.IsNullOrWhiteSpace(order.AccountNumber) ? null : order.AccountNumber.Trim();
        var uname = string.IsNullOrWhiteSpace(order.Username) ? null : order.Username.Trim();
        if (acct is null && uname is null)
        {
            return;
        }

        LifecycleBillingRow? billingRow = null;
        if (acct is not null)
        {
            const string byAcctSql = """
                SELECT TOP 1
                    ID AS Id,
                    CAST(ACCOUNTNO AS NVARCHAR(100)) AS AccountNo,
                    USERNAME AS Username,
                    [GROUP] AS [Group],
                    BILLINGSTATUS AS BillingStatus,
                    STATUS AS Status
                FROM dbo.BILLING_DETAILS
                WHERE CAST(ACCOUNTNO AS NVARCHAR(100)) = @AccountNo
                ORDER BY ID DESC;
                """;
            billingRow = await conn.QueryFirstOrDefaultAsync<LifecycleBillingRow>(
                new CommandDefinition(byAcctSql, new { AccountNo = acct }, commandTimeout: commandTimeoutSeconds, cancellationToken: ct));
        }

        if (billingRow is null && uname is not null)
        {
            const string byUserSql = """
                SELECT TOP 1
                    ID AS Id,
                    CAST(ACCOUNTNO AS NVARCHAR(100)) AS AccountNo,
                    USERNAME AS Username,
                    [GROUP] AS [Group],
                    BILLINGSTATUS AS BillingStatus,
                    STATUS AS Status
                FROM dbo.BILLING_DETAILS
                WHERE USERNAME = @Username
                ORDER BY ID DESC;
                """;
            billingRow = await conn.QueryFirstOrDefaultAsync<LifecycleBillingRow>(
                new CommandDefinition(byUserSql, new { Username = uname }, commandTimeout: commandTimeoutSeconds, cancellationToken: ct));
        }

        var fallbackActor = useLegacyFallbackActor
            ? (order.ModifiedBy ?? order.UserEmail ?? order.RequestedBy)
            : null;
        var actor = await AuditRequestContext.ResolveActorAsync(ctx, fallbackActor, userCache, ct);
        var actorLabel = !string.IsNullOrWhiteSpace(actor.ActorEmail)
            ? actor.ActorEmail.Trim()
            : (!string.IsNullOrWhiteSpace(actor.ActorName) ? actor.ActorName.Trim() : "ServiceOrderLifecycle");
        var actorTruncated = actorLabel.Length <= 255 ? actorLabel : actorLabel[..255];
        var radiusActor = actorLabel.Length <= 200 ? actorLabel : actorLabel[..200];
        var manilaNow = GetManilaNow();

        var billingUpdated = false;
        if (billingRow is not null)
        {
            var isRetain = string.Equals(action, "Retain", StringComparison.Ordinal);
            static string? CleanOpt(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

            const string updateBillingSql = """
                UPDATE dbo.BILLING_DETAILS
                SET
                    BILLINGSTATUS = @BillingStatus,
                    STATUS = @Status,
                    LCP = COALESCE(@NewLcp, LCP),
                    NAP = COALESCE(@NewNap, NAP),
                    PORT = COALESCE(@NewPort, PORT),
                    VLAN = COALESCE(@NewVlan, VLAN),
                    [PLAN] = COALESCE(@NewPlan, [PLAN]),
                    [ROUTER/MODEMSN] = COALESCE(@NewRouterModemSn, [ROUTER/MODEMSN]),
                    ROUTERMODEL = COALESCE(@RouterModel, ROUTERMODEL),
                    MODIFIEDBY = @ModifiedBy,
                    MODIFIEDDATE = @Now,
                    LastModified = @Now,
                    LastModifiedBy = @ModifiedBy
                WHERE ID = @Id;
                """;

            var rows = await conn.ExecuteAsync(new CommandDefinition(
                updateBillingSql,
                new
                {
                    Id = billingRow.Id,
                    BillingStatus = targetBillingStatus,
                    Status = targetConnectionStatus,
                    NewLcp = isRetain ? CleanOpt(order.NewLCP) : null,
                    NewNap = isRetain ? CleanOpt(order.NewNAP) : null,
                    NewPort = isRetain ? CleanOpt(order.NewPORT) : null,
                    NewVlan = isRetain ? CleanOpt(order.NewVLAN) : null,
                    NewPlan = isRetain ? CleanOpt(order.NewPLAN) : null,
                    NewRouterModemSn = isRetain ? CleanOpt(order.NewRouterModemSN) : null,
                    RouterModel = isRetain ? CleanOpt(order.RouterModel) : null,
                    ModifiedBy = actorTruncated,
                    Now = manilaNow
                },
                commandTimeout: commandTimeoutSeconds,
                cancellationToken: ct));

            billingUpdated = rows > 0;
        }

        var resolvedUsername = uname ?? (string.IsNullOrWhiteSpace(billingRow?.Username) ? null : billingRow.Username.Trim());
        var radiusUpdated = false;
        if (!string.IsNullOrWhiteSpace(resolvedUsername))
        {
            var restoreGroup = !shouldDisable &&
                !string.IsNullOrWhiteSpace(billingRow?.Group) &&
                !string.Equals(billingRow.Group.Trim(), "Disconnected", StringComparison.OrdinalIgnoreCase)
                ? billingRow.Group.Trim()
                : null;

            const string updateRadiusSql = """
                UPDATE dbo.RadiusUser
                SET
                    disabled = @Disabled,
                    [group] = CASE
                        WHEN @Disabled = 0 AND LOWER(LTRIM(RTRIM(ISNULL([group], N'')))) = N'disconnected' AND @RestoreGroup IS NOT NULL
                            THEN @RestoreGroup
                        ELSE [group]
                    END,
                    DateModified = @Now,
                    ModifiedBy = @ModifiedBy
                WHERE name = @Username;
                """;

            var rRows = await conn.ExecuteAsync(new CommandDefinition(
                updateRadiusSql,
                new
                {
                    Disabled = shouldDisable ? 1 : 0,
                    RestoreGroup = restoreGroup,
                    Now = manilaNow,
                    ModifiedBy = radiusActor,
                    Username = resolvedUsername
                },
                commandTimeout: commandTimeoutSeconds,
                cancellationToken: ct));

            radiusUpdated = rRows > 0;
        }

        if (billingUpdated || radiusUpdated)
        {
            snapshotCache.Invalidate("BillingDetails");
            snapshotCache.Invalidate("RadiusUser");
            await outputCacheStore.EvictByTagAsync(BillingDetailsEndpoints.BillingDetailsCacheTag, ct);
            await outputCacheStore.EvictByTagAsync(RadiusUserEndpoints.RadiusUserCacheTag, ct);

            await auditWriter.WriteDirectAsync(
                new AuditLogInsert(
                    EntityName: "BillingDetails",
                    RecordId: (billingRow?.Id ?? order.Id).ToString(CultureInfo.InvariantCulture),
                    RecordKey: billingRow?.AccountNo ?? acct,
                    SecondaryKey: resolvedUsername,
                    Action: "SO_SUBSCRIBER_LIFECYCLE",
                    ChangedFields: "BILLINGSTATUS,STATUS,disabled",
                    ChangesJson: JsonSerializer.Serialize(new
                    {
                        ServiceOrderId = order.Id,
                        LifecycleAction = action,
                        BillingStatus = targetBillingStatus,
                        ConnectionStatus = targetConnectionStatus,
                        Disabled = shouldDisable,
                        BillingUpdated = billingUpdated,
                        RadiusUpdated = radiusUpdated
                    }),
                    ActorId: actor.ActorId,
                    ActorEmail: actor.ActorEmail,
                    ActorName: actor.ActorName,
                    Source: AuditRequestContext.ResolveSource(ctx),
                    IpAddress: AuditRequestContext.ResolveClientIp(ctx),
                    UserAgent: AuditRequestContext.ResolveUserAgent(ctx),
                    OccurredAtUtc: DateTime.UtcNow,
                    CaptureMethod: "API_V2"),
                ct);
        }
    }
}
