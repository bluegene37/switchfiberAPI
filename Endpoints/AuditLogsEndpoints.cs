using System.Data;
using System.Globalization;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using SwitchReadApi.Audit;
using SwitchReadApi.Common;
using SwitchReadApi.Data;
using SwitchReadApi.Models;

namespace SwitchReadApi.Endpoints;

public static class AuditLogsEndpoints
{
    private const string TableName = "dbo.AuditLogs";
    private const int MaxEntitiesFilterCount = 20;
    private const int MaxGroupedItemsLimit = 2000;

    private const string SelectColumns = """
        Id AS Id,
        EntityName AS EntityName,
        RecordId AS RecordId,
        RecordKey AS RecordKey,
        SecondaryKey AS SecondaryKey,
        [Action] AS [Action],
        ChangedFields AS ChangedFields,
        ChangesJson AS ChangesJson,
        ActorId AS ActorId,
        ActorEmail AS ActorEmail,
        ActorName AS ActorName,
        [Source] AS [Source],
        IpAddress AS IpAddress,
        UserAgent AS UserAgent,
        OccurredAtUtc AS OccurredAtUtc,
        CaptureMethod AS CaptureMethod
        """;

    private static readonly IReadOnlyDictionary<string, string> SortAllowlist =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["id"] = "Id",
            ["entityName"] = "EntityName",
            ["entity"] = "EntityName",
            ["recordId"] = "RecordId",
            ["recordKey"] = "RecordKey",
            ["action"] = "[Action]",
            ["actorEmail"] = "ActorEmail",
            ["source"] = "[Source]",
            ["occurredAtUtc"] = "OccurredAtUtc"
        };

    private sealed record AuditGroupBySpec(
        string CanonicalName,
        string ColumnSql,
        Func<AuditLogDto, string?> KeySelector);

    private static readonly IReadOnlyDictionary<string, AuditGroupBySpec> GroupByAllowlist =
        new Dictionary<string, AuditGroupBySpec>(StringComparer.OrdinalIgnoreCase)
        {
            ["entity"] = new("entity", "EntityName", static a => a.EntityName),
            ["action"] = new("action", "[Action]", static a => a.Action),
            ["actorEmail"] = new("actorEmail", "ActorEmail", static a => a.ActorEmail),
            ["source"] = new("source", "[Source]", static a => a.Source)
        };

    public static void MapAuditLogsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v2/AuditLogs").WithTags("AuditLogs v2");

        group.MapGet("/", (
            HttpContext ctx,
            SqlConnectionFactory db,
            [FromQuery] string? entity,
            [FromQuery] string? entities,
            [FromQuery] string? recordId,
            [FromQuery] string? recordKey,
            [FromQuery] string? action,
            [FromQuery] string? actorEmail,
            [FromQuery] string? source,
            [FromQuery] string? field,
            [FromQuery] DateTime? fromDate,
            [FromQuery] DateTime? toDate,
            [FromQuery] string? groupBy,
            [FromQuery] bool? includeItems,
            [FromQuery] string? groupSortDir,
            CancellationToken ct) =>
        {
            var paging = PaginationParams.FromQuery(ctx.Request.Query);
            var (filter, error) = BuildFilter(
                entity, entities, recordId, recordKey, action, actorEmail, source, field, fromDate, toDate, paging.Search);
            if (error is not null)
            {
                return Task.FromResult(error);
            }

            if (!string.IsNullOrWhiteSpace(groupBy))
            {
                return ExecuteGroupedAsync(
                    ctx, db, groupBy, includeItems ?? true, groupSortDir, filter, paging, ct);
            }

            return ExecutePagedAuditQueryAsync(ctx, db, filter, paging, ct);
        })
        .CacheOutput("AuditList")
        .WithSummary("Query global audit logs (paged or grouped)")
        .WithDescription("Supports filtering by entity, entities, recordId, recordKey, action, actorEmail, source, field, date range, search, and groupBy (entity, action, actorEmail, source).")
        .Produces<PagedResult<AuditLogDto>>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status400BadRequest);

        group.MapGet("/summary", async (
            HttpContext ctx,
            SqlConnectionFactory db,
            [FromQuery] string? groupBy,
            [FromQuery] string? entity,
            [FromQuery] string? source,
            [FromQuery] string? actorEmail,
            [FromQuery] DateTime? fromDate,
            [FromQuery] DateTime? toDate,
            CancellationToken ct) =>
        {
            var effectiveGroupBy = string.IsNullOrWhiteSpace(groupBy) ? "entity" : groupBy.Trim();
            if (!GroupByAllowlist.TryGetValue(effectiveGroupBy, out var spec))
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["groupBy"] = ["Invalid groupBy modifier. Allowed values: entity, action, actorEmail, source."]
                });
            }

            var (filter, error) = BuildFilter(
                entity, null, null, null, null, actorEmail, source, null, fromDate, toDate, null);
            if (error is not null)
            {
                return error;
            }

            var sql = $"""
                SELECT
                    {spec.ColumnSql} AS [Key],
                    COUNT(*) AS [Count],
                    SUM(CASE WHEN [Action] = 'CREATE' THEN 1 ELSE 0 END) AS CreateCount,
                    SUM(CASE WHEN [Action] = 'UPDATE' THEN 1 ELSE 0 END) AS UpdateCount,
                    SUM(CASE WHEN [Action] = 'DELETE' THEN 1 ELSE 0 END) AS DeleteCount
                FROM {TableName}
                {filter.BuildWhere()}
                GROUP BY {spec.ColumnSql}
                ORDER BY COUNT(*) DESC, {spec.ColumnSql} ASC;
                """;

            await using var conn = db.CreateConnection();
            await conn.OpenAsync(ct);

            var rows = (await conn.QueryAsync<AuditSummaryItemDto>(
                new CommandDefinition(sql, filter.Parameters, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

            ctx.Response.Headers["X-Total-Count"] = rows.Count.ToString();
            return Results.Ok(rows);
        })
        .CacheOutput("AuditList")
        .WithSummary("Fast aggregate audit counts by entity, action, actorEmail, or source")
        .Produces<IReadOnlyList<AuditSummaryItemDto>>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status400BadRequest);

        group.MapGet("/entities", async (
            SqlConnectionFactory db,
            CancellationToken ct) =>
        {
            await using var conn = db.CreateConnection();
            await conn.OpenAsync(ct);

            const string sql = "SELECT CaptureInstance, TotalEvents, UpdatedAtUtc FROM dbo.AuditSyncCheckpoints;";
            var checkpoints = (await conn.QueryAsync<CheckpointStatusRow>(
                new CommandDefinition(sql, commandTimeout: 15, cancellationToken: ct)))
                .ToDictionary(c => c.CaptureInstance, StringComparer.OrdinalIgnoreCase);

            var list = new List<AuditEntityStatusDto>(AuditEntityRegistry.All.Count);
            foreach (var spec in AuditEntityRegistry.All)
            {
                var found = checkpoints.TryGetValue(spec.CaptureInstance, out var cp);
                list.Add(new AuditEntityStatusDto(
                    EntityName: spec.EntityName,
                    TableName: spec.SqlTableName,
                    CaptureInstance: spec.CaptureInstance,
                    Aliases: spec.Aliases,
                    TotalEvents: found ? cp!.TotalEvents : 0,
                    LastSyncedAtUtc: found ? cp!.UpdatedAtUtc : null,
                    CheckpointInitialized: found));
            }

            return Results.Ok(list);
        })
        .CacheOutput("AuditList")
        .WithSummary("List audited entities and CDC sync checkpoint status")
        .Produces<IReadOnlyList<AuditEntityStatusDto>>(StatusCodes.Status200OK);

        group.MapGet("/health", (CdcAuditCollectorService collector) =>
            Results.Ok(collector.GetHealthSnapshot()))
        .WithSummary("Live CDC audit collector health and telemetry")
        .Produces<AuditHealthDto>(StatusCodes.Status200OK);

        group.MapGet("/timeline/{recordKey}", async (
            HttpContext ctx,
            string recordKey,
            SqlConnectionFactory db,
            [FromQuery] string? entity,
            [FromQuery] string? action,
            [FromQuery] DateTime? fromDate,
            [FromQuery] DateTime? toDate,
            CancellationToken ct) =>
        {
            var trimmedKey = recordKey.Trim();
            if (string.IsNullOrEmpty(trimmedKey))
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["recordKey"] = ["recordKey is required."]
                });
            }

            var paging = PaginationParams.FromQuery(ctx.Request.Query);
            var (filter, error) = BuildFilter(
                entity, null, null, null, action, null, null, null, fromDate, toDate, paging.Search);
            if (error is not null)
            {
                return error;
            }

            var baseWhere = filter.BuildWhere();
            var keyPredicate = "(RecordKey = @TimelineKey OR SecondaryKey = @TimelineKey)";
            var fullWhere = string.IsNullOrEmpty(baseWhere)
                ? $"WHERE {keyPredicate}"
                : $"{baseWhere} AND {keyPredicate}";
            filter.Parameters.Add("TimelineKey", trimmedKey, DbType.String, size: 100);

            var orderBy = OrderByHelper.Resolve(
                paging.SortBy,
                paging.SortDir,
                SortAllowlist,
                "ORDER BY OccurredAtUtc DESC, Id DESC",
                tieBreakerColumnSql: "Id");

            var paged = await QueryPagedRowsAsync(db, fullWhere, orderBy, filter.Parameters, paging, ct);
            ctx.Response.Headers["X-Total-Count"] = paged.TotalCount.ToString();
            return Results.Ok(paged);
        })
        .CacheOutput("AuditList")
        .WithSummary("Cross-table lifecycle timeline by ApplicationId, AccountNo, InvoiceNo, TransactionID, DiscountID, or Status code")
        .Produces<PagedResult<AuditLogDto>>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status400BadRequest);

        group.MapGet("/{entity}/{recordId}", async (
            HttpContext ctx,
            string entity,
            string recordId,
            SqlConnectionFactory db,
            AuditUserCache userCache,
            [FromQuery] string? action,
            [FromQuery] string? field,
            [FromQuery] DateTime? fromDate,
            [FromQuery] DateTime? toDate,
            [FromQuery] bool? includeOrigin,
            CancellationToken ct) =>
        {
            if (!AuditEntityRegistry.TryResolveEntity(entity, out var spec))
            {
                var allowed = string.Join(", ", AuditEntityRegistry.All.Select(e => e.EntityName));
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["entity"] = [$"Unknown audited entity '{entity}'. Allowed values: {allowed}."]
                });
            }

            var trimmedId = recordId.Trim();
            if (string.IsNullOrEmpty(trimmedId))
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["recordId"] = ["recordId is required."]
                });
            }

            var paging = PaginationParams.FromQuery(ctx.Request.Query);
            var (filter, error) = BuildFilter(
                spec.EntityName, null, null, null, action, null, null, field, fromDate, toDate, paging.Search);
            if (error is not null)
            {
                return error;
            }

            var isNumericPk = long.TryParse(trimmedId, NumberStyles.None, CultureInfo.InvariantCulture, out var numericPk) && numericPk > 0;
            filter.Parameters.Add("TargetLookup", trimmedId, DbType.String, size: 100);

            var recordPredicate = isNumericPk
                ? "RecordId = @TargetLookup"
                : "(RecordId = @TargetLookup OR RecordKey = @TargetLookup OR SecondaryKey = @TargetLookup)";

            var baseWhere = filter.BuildWhere();
            var fullWhere = string.IsNullOrEmpty(baseWhere)
                ? $"WHERE {recordPredicate}"
                : $"{baseWhere} AND {recordPredicate}";

            var orderBy = OrderByHelper.Resolve(
                paging.SortBy,
                paging.SortDir,
                SortAllowlist,
                "ORDER BY OccurredAtUtc DESC, Id DESC",
                tieBreakerColumnSql: "Id");

            var paged = await QueryPagedRowsAsync(db, fullWhere, orderBy, filter.Parameters, paging, ct);

            RecordOriginDto? origin = null;
            string? resolvedRecordId = trimmedId;
            string? resolvedRecordKey = paged.Items.FirstOrDefault(i => !string.IsNullOrEmpty(i.RecordKey))?.RecordKey;

            if (includeOrigin ?? true)
            {
                var createEvent = paged.Items.FirstOrDefault(i => string.Equals(i.Action, "CREATE", StringComparison.Ordinal));
                var originRow = await FetchSourceOriginRowAsync(db, spec, trimmedId, isNumericPk ? numericPk : null, ct);
                if (originRow is not null)
                {
                    resolvedRecordId = originRow.RecordId ?? resolvedRecordId;
                    resolvedRecordKey ??= originRow.RecordKey;
                }

                var hasSubFilters =
                    !string.IsNullOrWhiteSpace(action) ||
                    !string.IsNullOrWhiteSpace(field) ||
                    fromDate.HasValue ||
                    toDate.HasValue ||
                    !string.IsNullOrWhiteSpace(paging.Search);

                if (createEvent is null && (paged.TotalCount > paged.Items.Count || hasSubFilters))
                {
                    createEvent = await FetchCreateAuditRowAsync(db, spec.EntityName, resolvedRecordId, ct);
                }

                origin = await BuildOriginAsync(spec, createEvent, originRow, userCache, ct);
            }

            ctx.Response.Headers["X-Total-Count"] = paged.TotalCount.ToString();
            return Results.Ok(RecordAuditHistoryResponse.Create(
                entityName: spec.EntityName,
                recordId: resolvedRecordId,
                recordKey: resolvedRecordKey,
                origin: origin,
                items: paged.Items,
                pageNumber: paged.PageNumber,
                pageSize: paged.PageSize,
                totalCount: paged.TotalCount));
        })
        .CacheOutput("AuditList")
        .WithSummary("Per-record audit history and creation origin for a specific table row")
        .Produces<RecordAuditHistoryResponse>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status400BadRequest);
    }

    private static (SqlFilterBuilder Filter, IResult? Error) BuildFilter(
        string? entity,
        string? entities,
        string? recordId,
        string? recordKey,
        string? action,
        string? actorEmail,
        string? source,
        string? field,
        DateTime? fromDate,
        DateTime? toDate,
        string? search)
    {
        var filter = new SqlFilterBuilder();

        if (!string.IsNullOrWhiteSpace(entity))
        {
            if (!AuditEntityRegistry.TryResolveEntity(entity, out var spec))
            {
                var allowed = string.Join(", ", AuditEntityRegistry.All.Select(e => e.EntityName));
                return (filter, Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["entity"] = [$"Unknown audited entity '{entity}'. Allowed values: {allowed}."]
                }));
            }

            filter.AddEquals("EntityName", "EntityName", spec.EntityName);
        }

        if (!string.IsNullOrWhiteSpace(entities))
        {
            var rawTokens = entities.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var resolved = new List<string>(rawTokens.Length);
            foreach (var token in rawTokens)
            {
                if (!AuditEntityRegistry.TryResolveEntity(token, out var spec))
                {
                    var allowed = string.Join(", ", AuditEntityRegistry.All.Select(e => e.EntityName));
                    return (filter, Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["entities"] = [$"Unknown audited entity '{token}'. Allowed values: {allowed}."]
                    }));
                }

                resolved.Add(spec.EntityName);
            }

            if (resolved.Count > MaxEntitiesFilterCount)
            {
                return (filter, Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["entities"] = [$"A maximum of {MaxEntitiesFilterCount} entities may be filtered in one request."]
                }));
            }

            filter.AddIn("EntityName", "EntityIn", resolved);
        }

        filter.AddEquals("RecordId", "RecordId", recordId);

        if (!string.IsNullOrWhiteSpace(recordKey))
        {
            filter.AddEquals("RecordKey", "RecordKey", recordKey);
        }

        if (!string.IsNullOrWhiteSpace(action))
        {
            var normalizedAction = action.Trim().ToUpperInvariant();
            if (normalizedAction is not ("CREATE" or "UPDATE" or "DELETE"))
            {
                return (filter, Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["action"] = ["Invalid action. Allowed values: CREATE, UPDATE, DELETE."]
                }));
            }

            filter.AddEquals("[Action]", "Action", normalizedAction);
        }

        filter.AddEquals("ActorEmail", "ActorEmail", actorEmail);

        if (!string.IsNullOrWhiteSpace(source))
        {
            filter.AddEquals("[Source]", "Source", source.Trim().ToUpperInvariant());
        }

        filter.AddLike("ChangedFields", "Field", field);
        filter.AddDateRange("OccurredAtUtc", fromDate, toDate);
        filter.AddSearch(search, "RecordId", "RecordKey", "SecondaryKey", "ActorEmail", "ActorName", "ChangedFields", "ChangesJson");

        return (filter, null);
    }

    private static async Task<IResult> ExecutePagedAuditQueryAsync(
        HttpContext ctx,
        SqlConnectionFactory db,
        SqlFilterBuilder filter,
        PaginationParams paging,
        CancellationToken ct)
    {
        var orderBy = OrderByHelper.Resolve(
            paging.SortBy,
            paging.SortDir,
            SortAllowlist,
            "ORDER BY OccurredAtUtc DESC, Id DESC",
            tieBreakerColumnSql: "Id");

        var paged = await QueryPagedRowsAsync(db, filter.BuildWhere(), orderBy, filter.Parameters, paging, ct);
        ctx.Response.Headers["X-Total-Count"] = paged.TotalCount.ToString();
        return Results.Ok(paged);
    }

    private static async Task<PagedResult<AuditLogDto>> QueryPagedRowsAsync(
        SqlConnectionFactory db,
        string whereSql,
        string orderBySql,
        DynamicParameters parameters,
        PaginationParams paging,
        CancellationToken ct)
    {
        parameters.Add("Offset", paging.Offset);
        parameters.Add("PageSize", paging.PageSize);

        var sql = $"""
            SELECT COUNT(*) FROM {TableName} {whereSql};
            SELECT {SelectColumns}
            FROM {TableName}
            {whereSql}
            {orderBySql}
            OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY;
            """;

        await using var conn = db.CreateConnection();
        await conn.OpenAsync(ct);

        using var multi = await conn.QueryMultipleAsync(
            new CommandDefinition(sql, parameters, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

        var totalCount = await multi.ReadSingleAsync<int>();
        var rawRows = (await multi.ReadAsync<AuditLogRow>()).AsList();

        var items = new List<AuditLogDto>(rawRows.Count);
        foreach (var row in rawRows)
        {
            items.Add(MapRowToDto(row));
        }

        return PagedResult<AuditLogDto>.Create(items, paging.PageNumber, paging.PageSize, totalCount);
    }

    private static async Task<IResult> ExecuteGroupedAsync(
        HttpContext ctx,
        SqlConnectionFactory db,
        string groupBy,
        bool includeItems,
        string? groupSortDir,
        SqlFilterBuilder filter,
        PaginationParams paging,
        CancellationToken ct)
    {
        if (!GroupByAllowlist.TryGetValue(groupBy.Trim(), out var spec))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["groupBy"] = ["Invalid groupBy modifier. Allowed values: entity, action, actorEmail, source."]
            });
        }

        var groupDir = string.Equals(groupSortDir?.Trim(), "asc", StringComparison.OrdinalIgnoreCase)
            ? "ASC"
            : "DESC";
        var whereSql = filter.BuildWhere();

        await using var conn = db.CreateConnection();
        await conn.OpenAsync(ct);

        if (!includeItems)
        {
            var aggSql = $"""
                SELECT
                    {spec.ColumnSql} AS [Key],
                    COUNT(*) AS [Count],
                    SUM(CASE WHEN [Action] = 'CREATE' THEN 1 ELSE 0 END) AS CreateCount,
                    SUM(CASE WHEN [Action] = 'UPDATE' THEN 1 ELSE 0 END) AS UpdateCount,
                    SUM(CASE WHEN [Action] = 'DELETE' THEN 1 ELSE 0 END) AS DeleteCount
                FROM {TableName}
                {whereSql}
                GROUP BY {spec.ColumnSql}
                ORDER BY COUNT(*) {groupDir}, {spec.ColumnSql} ASC;
                """;

            var aggRows = (await conn.QueryAsync<AuditSummaryItemDto>(
                new CommandDefinition(aggSql, filter.Parameters, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

            var groups = new List<AuditGroupDto>(aggRows.Count);
            var totalCount = 0;
            foreach (var row in aggRows)
            {
                totalCount += row.Count;
                groups.Add(new AuditGroupDto(row.Key, row.Count, row.CreateCount, row.UpdateCount, row.DeleteCount, Items: null));
            }

            ctx.Response.Headers["X-Total-Count"] = totalCount.ToString();
            return Results.Ok(new AuditGroupedResponse(spec.CanonicalName, totalCount, groups.Count, groups));
        }

        var itemOrderBy = OrderByHelper.Resolve(
            paging.SortBy,
            paging.SortDir,
            SortAllowlist,
            "ORDER BY OccurredAtUtc DESC, Id DESC",
            tieBreakerColumnSql: "Id");
        var itemOrderCols = itemOrderBy["ORDER BY ".Length..];
        var filteredItemOrderCols = string.Join(
            ", ",
            itemOrderCols
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Where(p => !p.StartsWith(spec.ColumnSql + " ", StringComparison.OrdinalIgnoreCase)));
        if (string.IsNullOrEmpty(filteredItemOrderCols))
        {
            filteredItemOrderCols = "OccurredAtUtc DESC, Id DESC";
        }

        var itemsSql = $"""
            SELECT TOP ({MaxGroupedItemsLimit}) {SelectColumns}
            FROM {TableName}
            {whereSql}
            ORDER BY {spec.ColumnSql} {(string.Equals(groupSortDir?.Trim(), "desc", StringComparison.OrdinalIgnoreCase) ? "DESC" : "ASC")}, {filteredItemOrderCols};
            """;

        var rawRows = (await conn.QueryAsync<AuditLogRow>(
            new CommandDefinition(itemsSql, filter.Parameters, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

        var accumulators = new List<GroupAccumulator>();
        var map = new Dictionary<string, GroupAccumulator>(StringComparer.OrdinalIgnoreCase);
        GroupAccumulator? nullGroup = null;

        foreach (var raw in rawRows)
        {
            var dto = MapRowToDto(raw);
            var key = spec.KeySelector(dto);
            GroupAccumulator acc;
            if (key is null)
            {
                if (nullGroup is null)
                {
                    nullGroup = new GroupAccumulator(null);
                    accumulators.Add(nullGroup);
                }

                acc = nullGroup;
            }
            else if (!map.TryGetValue(key, out acc!))
            {
                acc = new GroupAccumulator(key);
                map[key] = acc;
                accumulators.Add(acc);
            }

            acc.Add(dto);
        }

        var groupDtos = accumulators.Select(static a => a.ToDto()).ToList();
        ctx.Response.Headers["X-Total-Count"] = rawRows.Count.ToString();
        return Results.Ok(new AuditGroupedResponse(spec.CanonicalName, rawRows.Count, groupDtos.Count, groupDtos));
    }

    private static async Task<SourceOriginRow?> FetchSourceOriginRowAsync(
        SqlConnectionFactory db,
        AuditEntitySpec spec,
        string rawLookup,
        long? numericId,
        CancellationToken ct)
    {
        await using var conn = db.CreateConnection();
        await conn.OpenAsync(ct);

        if (numericId.HasValue)
        {
            object paramVal = numericId.Value <= int.MaxValue ? (int)numericId.Value : numericId.Value;
            return await conn.QueryFirstOrDefaultAsync<SourceOriginRow>(
                new CommandDefinition(spec.OriginByIdSql, new { NumericId = paramVal }, commandTimeout: 10, cancellationToken: ct));
        }

        if (spec.OriginByKeySql is not null)
        {
            var byKey = await conn.QueryFirstOrDefaultAsync<SourceOriginRow>(
                new CommandDefinition(spec.OriginByKeySql, new { LookupKey = rawLookup }, commandTimeout: 10, cancellationToken: ct));
            if (byKey is not null)
            {
                return byKey;
            }
        }

        if (spec.OriginBySecondaryKeySql is not null)
        {
            return await conn.QueryFirstOrDefaultAsync<SourceOriginRow>(
                new CommandDefinition(spec.OriginBySecondaryKeySql, new { LookupKey = rawLookup }, commandTimeout: 10, cancellationToken: ct));
        }

        return null;
    }

    private static async Task<AuditLogDto?> FetchCreateAuditRowAsync(
        SqlConnectionFactory db,
        string entityName,
        string recordId,
        CancellationToken ct)
    {
        var sql = $"""
            SELECT TOP 1 {SelectColumns}
            FROM {TableName}
            WHERE EntityName = @EntityName
              AND RecordId = @RecordId
              AND [Action] = 'CREATE'
            ORDER BY OccurredAtUtc ASC, Id ASC;
            """;

        await using var conn = db.CreateConnection();
        await conn.OpenAsync(ct);

        var row = await conn.QueryFirstOrDefaultAsync<AuditLogRow>(
            new CommandDefinition(sql, new { EntityName = entityName, RecordId = recordId }, commandTimeout: 10, cancellationToken: ct));
        return row is null ? null : MapRowToDto(row);
    }

    private static async Task<RecordOriginDto?> BuildOriginAsync(
        AuditEntitySpec spec,
        AuditLogDto? createEvent,
        SourceOriginRow? originRow,
        AuditUserCache userCache,
        CancellationToken ct)
    {
        if (createEvent is null && originRow is null)
        {
            return null;
        }

        var createdActor = originRow?.CreatedByRaw is not null
            ? await userCache.ResolveAsync(originRow.CreatedByRaw, ct)
            : new ResolvedAuditActor(null, null, null);

        var modifiedActor = originRow?.LastModifiedByRaw is not null
            ? await userCache.ResolveAsync(originRow.LastModifiedByRaw, ct)
            : new ResolvedAuditActor(null, null, null);

        string originSource;
        string? createdAt;
        string? createdBy;
        string? createdByName;
        bool fromLegacy;

        if (createEvent is not null)
        {
            originSource = createEvent.Source;
            createdAt = createEvent.OccurredAtUtc.ToString("O", CultureInfo.InvariantCulture);
            createdBy = createEvent.ActorEmail ?? createEvent.ActorId ?? originRow?.CreatedByRaw;
            createdByName = createEvent.ActorName ?? createdActor.ActorName;
            fromLegacy = false;
        }
        else
        {
            fromLegacy = true;
            createdAt = originRow!.CreatedAt;
            createdBy = createdActor.ActorEmail ?? originRow.CreatedByRaw;
            createdByName = createdActor.ActorName;

            if (string.Equals(spec.EntityName, "Application", StringComparison.Ordinal) &&
                string.IsNullOrWhiteSpace(originRow.CreatedByRaw))
            {
                originSource = "PUBLIC_WEB";
            }
            else if (string.IsNullOrWhiteSpace(createdBy) && string.IsNullOrWhiteSpace(createdByName))
            {
                originSource = "SYSTEM_JOB";
            }
            else
            {
                originSource = "ADMIN_PORTAL";
            }
        }

        return new RecordOriginDto(
            CreatedAt: createdAt,
            CreatedBy: createdBy,
            CreatedByName: createdByName,
            Source: originSource,
            LastModifiedAt: originRow?.LastModifiedAt,
            LastModifiedBy: modifiedActor.ActorEmail ?? originRow?.LastModifiedByRaw,
            LastModifiedByName: modifiedActor.ActorName,
            AssignedBy: originRow?.AssignedByRaw,
            AssignedAt: originRow?.AssignedAt,
            FromLegacyColumns: fromLegacy);
    }

    private static AuditLogDto MapRowToDto(AuditLogRow row)
    {
        IReadOnlyList<string> fields = string.IsNullOrWhiteSpace(row.ChangedFields)
            ? []
            : row.ChangedFields.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        JsonElement? changes = null;
        if (!string.IsNullOrWhiteSpace(row.ChangesJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(row.ChangesJson);
                changes = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                changes = null;
            }
        }

        return new AuditLogDto(
            Id: row.Id,
            EntityName: row.EntityName,
            RecordId: row.RecordId,
            RecordKey: row.RecordKey,
            SecondaryKey: row.SecondaryKey,
            Action: row.Action,
            ChangedFields: fields,
            Changes: changes,
            ActorId: row.ActorId,
            ActorEmail: row.ActorEmail,
            ActorName: row.ActorName,
            Source: row.Source,
            IpAddress: row.IpAddress,
            UserAgent: row.UserAgent,
            OccurredAtUtc: DateTime.SpecifyKind(row.OccurredAtUtc, DateTimeKind.Utc),
            CaptureMethod: row.CaptureMethod);
    }

    private sealed class AuditLogRow
    {
        public long Id { get; set; }
        public string EntityName { get; set; } = string.Empty;
        public string RecordId { get; set; } = string.Empty;
        public string? RecordKey { get; set; }
        public string? SecondaryKey { get; set; }
        public string Action { get; set; } = string.Empty;
        public string? ChangedFields { get; set; }
        public string? ChangesJson { get; set; }
        public string? ActorId { get; set; }
        public string? ActorEmail { get; set; }
        public string? ActorName { get; set; }
        public string Source { get; set; } = string.Empty;
        public string? IpAddress { get; set; }
        public string? UserAgent { get; set; }
        public DateTime OccurredAtUtc { get; set; }
        public string CaptureMethod { get; set; } = string.Empty;
    }

    private sealed class CheckpointStatusRow
    {
        public string CaptureInstance { get; set; } = string.Empty;
        public long TotalEvents { get; set; }
        public DateTime UpdatedAtUtc { get; set; }
    }

    private sealed class SourceOriginRow
    {
        public string? RecordId { get; set; }
        public string? RecordKey { get; set; }
        public string? SecondaryKey { get; set; }
        public string? CreatedAt { get; set; }
        public string? CreatedByRaw { get; set; }
        public string? LastModifiedAt { get; set; }
        public string? LastModifiedByRaw { get; set; }
        public string? AssignedByRaw { get; set; }
        public string? AssignedAt { get; set; }
    }

    private sealed class GroupAccumulator(string? key)
    {
        private int _createCount;
        private int _updateCount;
        private int _deleteCount;
        private readonly List<AuditLogDto> _items = [];

        public void Add(AuditLogDto item)
        {
            _items.Add(item);
            switch (item.Action)
            {
                case "CREATE":
                    _createCount++;
                    break;
                case "UPDATE":
                    _updateCount++;
                    break;
                case "DELETE":
                    _deleteCount++;
                    break;
            }
        }

        public AuditGroupDto ToDto() => new(key, _items.Count, _createCount, _updateCount, _deleteCount, _items);
    }
}
