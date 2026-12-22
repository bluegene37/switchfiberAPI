using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Data.SqlClient;
using SwitchReadApi.Audit;
using SwitchReadApi.Common;
using SwitchReadApi.Data;
using SwitchReadApi.Infrastructure;
using SwitchReadApi.Models;

namespace SwitchReadApi.Endpoints;

public static partial class StatusEndpoints
{
    public const string StatusCacheTag = "status";
    private const string TableName = "dbo.Status";
    private const int MaxTypeFilterCount = 50;

    private const string SelectColumns = """
        id AS Id,
        code AS Code,
        [type] AS [Type],
        [name] AS [Name],
        description AS Description,
        isenabled AS IsEnabled,
        color AS Color,
        createdby AS CreatedBy,
        createddate AS CreatedDate
        """;

    private const string OutputInsertedColumns = """
        INSERTED.id AS Id,
        INSERTED.code AS Code,
        INSERTED.[type] AS [Type],
        INSERTED.[name] AS [Name],
        INSERTED.description AS Description,
        INSERTED.isenabled AS IsEnabled,
        INSERTED.color AS Color,
        INSERTED.createdby AS CreatedBy,
        INSERTED.createddate AS CreatedDate
        """;

    private const string OutputAuditUpdateColumns = """
        DELETED.id AS OldId,
        DELETED.code AS OldCode,
        DELETED.[type] AS OldType,
        DELETED.[name] AS OldName,
        DELETED.description AS OldDescription,
        DELETED.isenabled AS OldIsEnabled,
        DELETED.color AS OldColor,
        DELETED.createdby AS OldCreatedBy,
        DELETED.createddate AS OldCreatedDate,
        INSERTED.id AS Id,
        INSERTED.code AS Code,
        INSERTED.[type] AS [Type],
        INSERTED.[name] AS [Name],
        INSERTED.description AS Description,
        INSERTED.isenabled AS IsEnabled,
        INSERTED.color AS Color,
        INSERTED.createdby AS CreatedBy,
        INSERTED.createddate AS CreatedDate
        """;

    private static readonly IReadOnlyDictionary<string, string> SortAllowlist =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["id"] = "id",
            ["code"] = "code",
            ["type"] = "[type]",
            ["name"] = "[name]",
            ["isEnabled"] = "isenabled",
            ["color"] = "color",
            ["createdBy"] = "createdby",
            ["createdDate"] = "createddate"
        };

    private sealed record GroupBySpec(
        string CanonicalName,
        string ColumnSql,
        string SqlKeyExpr,
        Func<StatusDto, string?> KeySelector);

    private static readonly IReadOnlyDictionary<string, GroupBySpec> GroupByAllowlist =
        new Dictionary<string, GroupBySpec>(StringComparer.OrdinalIgnoreCase)
        {
            ["type"] = new("type", "[type]", "[type]", static s => s.Type),
            ["isEnabled"] = new(
                "isEnabled",
                "isenabled",
                "CASE WHEN isenabled = 1 THEN N'true' ELSE N'false' END",
                static s => s.IsEnabled ? "true" : "false"),
            ["color"] = new("color", "color", "color", static s => s.Color),
            ["createdBy"] = new("createdBy", "createdby", "createdby", static s => s.CreatedBy)
        };

    private static readonly HashSet<string> ReservedCodes =
        new(StringComparer.OrdinalIgnoreCase) { "paged", "grouped", "types" };

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_\-\.]*$", RegexOptions.CultureInvariant)]
    private static partial Regex CodeRegex();

    [GeneratedRegex(@"^#(?:[0-9a-fA-F]{3}|[0-9a-fA-F]{4}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$", RegexOptions.CultureInvariant)]
    private static partial Regex HexColorRegex();

    [GeneratedRegex(@"^(?:rgb|rgba|hsl|hsla)\([0-9.,%\s/]+\)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CssFuncColorRegex();

    [GeneratedRegex(@"^[a-zA-Z][a-zA-Z0-9-]{0,49}$", RegexOptions.CultureInvariant)]
    private static partial Regex TokenColorRegex();

    public static void MapStatusEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v2/Status").WithTags("Status v2");

        group.MapGet("/", (
            HttpContext ctx,
            SqlConnectionFactory db,
            [FromQuery] string? groupBy,
            [FromQuery] bool? includeItems,
            [FromQuery] string? groupSortDir,
            [FromQuery] string? type,
            [FromQuery] string? types,
            [FromQuery] string? code,
            [FromQuery] bool? isEnabled,
            [FromQuery] string? color,
            [FromQuery] string? createdBy,
            CancellationToken ct) =>
        {
            var paging = PaginationParams.FromQuery(ctx.Request.Query);
            var (filter, filterError) = BuildFilter(type, types, code, isEnabled, color, createdBy, paging.Search);
            if (filterError is not null)
            {
                return Task.FromResult(filterError);
            }

            if (!string.IsNullOrWhiteSpace(groupBy))
            {
                return ExecuteGroupedQueryAsync(
                    ctx, db, groupBy, includeItems ?? true, groupSortDir, filter, paging, ct);
            }

            var itemOrderCols = ResolveItemOrderColumns(paging, excludeColumnSql: null);
            return ReadQueryExecutor.ExecuteListAsync<StatusDto>(
                ctx,
                db,
                SelectColumns,
                TableName,
                filter.BuildWhere(),
                $"ORDER BY {itemOrderCols}",
                filter.Parameters,
                paging,
                forcePaged: true,
                keyColumnSql: null,
                ct: ct);
        })
        .CacheOutput("StatusList")
        .WithSummary("List or group statuses (v2)")
        .WithDescription("Returns a paged list of statuses, or grouped statuses when groupBy (type, isEnabled, color, createdBy) is supplied.")
        .Produces<PagedResult<StatusDto>>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status400BadRequest);

        group.MapGet("/paged", (
            HttpContext ctx,
            SqlConnectionFactory db,
            [FromQuery] string? type,
            [FromQuery] string? types,
            [FromQuery] string? code,
            [FromQuery] bool? isEnabled,
            [FromQuery] string? color,
            [FromQuery] string? createdBy,
            CancellationToken ct) =>
        {
            var paging = PaginationParams.FromQuery(ctx.Request.Query);
            var (filter, filterError) = BuildFilter(type, types, code, isEnabled, color, createdBy, paging.Search);
            if (filterError is not null)
            {
                return Task.FromResult(filterError);
            }

            var itemOrderCols = ResolveItemOrderColumns(paging, excludeColumnSql: null);
            return ReadQueryExecutor.ExecuteListAsync<StatusDto>(
                ctx,
                db,
                SelectColumns,
                TableName,
                filter.BuildWhere(),
                $"ORDER BY {itemOrderCols}",
                filter.Parameters,
                paging,
                forcePaged: true,
                keyColumnSql: null,
                ct: ct);
        })
        .CacheOutput("StatusList")
        .WithSummary("Paged list of statuses")
        .Produces<PagedResult<StatusDto>>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status400BadRequest);

        group.MapGet("/grouped", (
            HttpContext ctx,
            SqlConnectionFactory db,
            [FromQuery] string? groupBy,
            [FromQuery] bool? includeItems,
            [FromQuery] string? groupSortDir,
            [FromQuery] string? type,
            [FromQuery] string? types,
            [FromQuery] string? code,
            [FromQuery] bool? isEnabled,
            [FromQuery] string? color,
            [FromQuery] string? createdBy,
            CancellationToken ct) =>
        {
            var paging = PaginationParams.FromQuery(ctx.Request.Query);
            var (filter, filterError) = BuildFilter(type, types, code, isEnabled, color, createdBy, paging.Search);
            if (filterError is not null)
            {
                return Task.FromResult(filterError);
            }

            var effectiveGroupBy = string.IsNullOrWhiteSpace(groupBy) ? "type" : groupBy;
            return ExecuteGroupedQueryAsync(
                ctx, db, effectiveGroupBy, includeItems ?? true, groupSortDir, filter, paging, ct);
        })
        .CacheOutput("StatusList")
        .WithSummary("Group statuses by modifier (type, isEnabled, color, createdBy)")
        .Produces<GroupedStatusResponse>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status400BadRequest);

        group.MapGet("/types", async (
            HttpContext ctx,
            SqlConnectionFactory db,
            [FromQuery] bool? isEnabled,
            [FromQuery] string? search,
            CancellationToken ct) =>
        {
            var filter = new SqlFilterBuilder();
            filter.AddEqualsBool("isenabled", "IsEnabled", isEnabled);
            filter.AddSearch(search, "[type]");

            var sql = $"""
                SELECT
                    [type] AS [Type],
                    COUNT(*) AS [Count],
                    SUM(CASE WHEN isenabled = 1 THEN 1 ELSE 0 END) AS EnabledCount,
                    SUM(CASE WHEN isenabled = 0 THEN 1 ELSE 0 END) AS DisabledCount
                FROM {TableName}
                {filter.BuildWhere()}
                GROUP BY [type]
                ORDER BY [type] ASC;
                """;

            await using var conn = db.CreateConnection();
            await conn.OpenAsync(ct);

            var typesList = (await conn.QueryAsync<StatusTypeSummaryDto>(
                new CommandDefinition(sql, filter.Parameters, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

            ctx.Response.Headers["X-Total-Count"] = typesList.Count.ToString();
            return Results.Ok(typesList);
        })
        .CacheOutput("StatusList")
        .WithSummary("List distinct status types with enabled/disabled counts")
        .Produces<IReadOnlyList<StatusTypeSummaryDto>>(StatusCodes.Status200OK);

        group.MapGet("/{idOrCode}", async (
            string idOrCode,
            SqlConnectionFactory db,
            CancellationToken ct) =>
        {
            var parameters = new DynamicParameters();
            if (!TryBuildLookupPredicate(idOrCode, parameters, out var lookupWhere))
            {
                return NotFoundStatus(idOrCode);
            }

            await using var conn = db.CreateConnection();
            await conn.OpenAsync(ct);

            var sql = $"SELECT TOP 1 {SelectColumns} FROM {TableName} WHERE {lookupWhere};";
            var item = await conn.QueryFirstOrDefaultAsync<StatusDto>(
                new CommandDefinition(sql, parameters, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

            return item is null ? NotFoundStatus(idOrCode) : Results.Ok(item);
        })
        .CacheOutput("StatusItem")
        .WithSummary("Get a single status by numeric ID or code")
        .Produces<StatusDto>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/", async (
            HttpContext ctx,
            [FromBody] CreateStatusRequest request,
            SqlConnectionFactory db,
            IOutputCacheStore outputCacheStore,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            CancellationToken ct) =>
        {
            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);

            var trimmedType = request.Type?.Trim();
            if (string.IsNullOrEmpty(trimmedType))
            {
                errors["type"] = ["Type is required."];
            }
            else if (trimmedType.Length > 300)
            {
                errors["type"] = ["Type must not exceed 300 characters."];
            }

            var trimmedName = request.Name?.Trim();
            if (string.IsNullOrEmpty(trimmedName))
            {
                errors["name"] = ["Name is required."];
            }
            else if (trimmedName.Length > 300)
            {
                errors["name"] = ["Name must not exceed 300 characters."];
            }

            var trimmedDesc = string.IsNullOrWhiteSpace(request.Description) ? string.Empty : request.Description.Trim();
            if (trimmedDesc.Length > 1000)
            {
                errors["description"] = ["Description must not exceed 1000 characters."];
            }

            var trimmedCreatedBy = string.IsNullOrWhiteSpace(request.CreatedBy) ? "system" : request.CreatedBy.Trim();
            if (trimmedCreatedBy.Length > 50)
            {
                errors["createdBy"] = ["CreatedBy must not exceed 50 characters."];
            }

            ValidateColor(request.Color, errors, out var normalizedColor);

            var wasAutoGenerated = string.IsNullOrWhiteSpace(request.Code);
            string codeToInsert;
            if (wasAutoGenerated)
            {
                codeToInsert = GenerateCode(trimmedType ?? string.Empty, trimmedName ?? string.Empty);
            }
            else
            {
                codeToInsert = request.Code!.Trim();
                ValidateCode(codeToInsert, errors);
            }

            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            var isEnabled = request.IsEnabled ?? true;

            var insertSql = $"""
                INSERT INTO {TableName} (code, [type], [name], description, createdby, createddate, isenabled, color)
                OUTPUT {OutputInsertedColumns}
                VALUES (@Code, @Type, @Name, @Description, @CreatedBy, @ManilaNow, @IsEnabled, @Color);
                """;

            await using var conn = db.CreateWriteConnection();
            await conn.OpenAsync(ct);

            StatusDto? created = null;
            var currentCode = codeToInsert;
            var manilaNow = ManilaTime.Now();
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var parameters = new DynamicParameters();
                parameters.Add("Code", currentCode, DbType.String, size: 50);
                parameters.Add("Type", trimmedType, DbType.String, size: 300);
                parameters.Add("Name", trimmedName, DbType.String, size: 300);
                parameters.Add("Description", trimmedDesc, DbType.String, size: 1000);
                parameters.Add("CreatedBy", trimmedCreatedBy, DbType.String, size: 50);
                parameters.Add("ManilaNow", manilaNow, DbType.DateTime);
                parameters.Add("IsEnabled", isEnabled, DbType.Boolean);
                parameters.Add("Color", normalizedColor, DbType.String, size: 50);

                try
                {
                    created = await conn.QuerySingleAsync<StatusDto>(
                        new CommandDefinition(insertSql, parameters, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));
                    break;
                }
                catch (SqlException ex) when (ex.Number is 2601 or 2627)
                {
                    if (wasAutoGenerated && attempt == 0)
                    {
                        currentCode = AppendRandomSuffix(codeToInsert);
                        continue;
                    }

                    return DuplicateCodeConflict(currentCode);
                }
            }

            await outputCacheStore.EvictByTagAsync(StatusCacheTag, ct);
            await WriteStatusCreateAuditAsync(ctx, created!, auditWriter, userCache, ct);
            return Results.Created($"/api/v2/Status/{created!.Id}", created);
        })
        .WithSummary("Create a new status (v2)")
        .Produces<StatusDto>(StatusCodes.Status201Created)
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPut("/{idOrCode}", async (
            HttpContext ctx,
            string idOrCode,
            [FromBody] UpdateStatusRequest request,
            SqlConnectionFactory db,
            IOutputCacheStore outputCacheStore,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            CancellationToken ct) =>
        {
            var lookupParams = new DynamicParameters();
            if (!TryBuildLookupPredicate(idOrCode, lookupParams, out var lookupWhere))
            {
                return NotFoundStatus(idOrCode);
            }

            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);

            var trimmedType = request.Type?.Trim();
            if (string.IsNullOrEmpty(trimmedType))
            {
                errors["type"] = ["Type is required."];
            }
            else if (trimmedType.Length > 300)
            {
                errors["type"] = ["Type must not exceed 300 characters."];
            }

            var trimmedName = request.Name?.Trim();
            if (string.IsNullOrEmpty(trimmedName))
            {
                errors["name"] = ["Name is required."];
            }
            else if (trimmedName.Length > 300)
            {
                errors["name"] = ["Name must not exceed 300 characters."];
            }

            var trimmedDesc = string.IsNullOrWhiteSpace(request.Description) ? string.Empty : request.Description.Trim();
            if (trimmedDesc.Length > 1000)
            {
                errors["description"] = ["Description must not exceed 1000 characters."];
            }

            string? trimmedCode = null;
            if (!string.IsNullOrWhiteSpace(request.Code))
            {
                trimmedCode = request.Code.Trim();
                ValidateCode(trimmedCode, errors);
            }

            ValidateColor(request.Color, errors, out var normalizedColor);

            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            lookupParams.Add("Code", trimmedCode, DbType.String, size: 50);
            lookupParams.Add("Type", trimmedType, DbType.String, size: 300);
            lookupParams.Add("Name", trimmedName, DbType.String, size: 300);
            lookupParams.Add("Description", trimmedDesc, DbType.String, size: 1000);
            lookupParams.Add("IsEnabled", request.IsEnabled, DbType.Boolean);
            lookupParams.Add("Color", normalizedColor, DbType.String, size: 50);

            var updateSql = $"""
                UPDATE {TableName}
                SET
                    code = COALESCE(@Code, code),
                    [type] = @Type,
                    [name] = @Name,
                    description = @Description,
                    isenabled = COALESCE(@IsEnabled, isenabled),
                    color = @Color
                OUTPUT {OutputAuditUpdateColumns}
                WHERE {lookupWhere};
                """;

            await using var conn = db.CreateWriteConnection();
            await conn.OpenAsync(ct);

            StatusUpdateAuditRow? updatedRow;
            try
            {
                updatedRow = await conn.QueryFirstOrDefaultAsync<StatusUpdateAuditRow>(
                    new CommandDefinition(updateSql, lookupParams, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627)
            {
                return DuplicateCodeConflict(trimmedCode ?? idOrCode.Trim());
            }

            if (updatedRow is null)
            {
                return NotFoundStatus(idOrCode);
            }

            var updated = updatedRow.ToStatusDto();
            await outputCacheStore.EvictByTagAsync(StatusCacheTag, ct);
            await WriteStatusUpdateAuditAsync(ctx, updatedRow, auditWriter, userCache, ct);
            return Results.Ok(updated);
        })
        .WithSummary("Update an existing status by ID or code")
        .Produces<StatusDto>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPatch("/{idOrCode}", async (
            HttpContext ctx,
            string idOrCode,
            [FromBody] PatchStatusRequest request,
            SqlConnectionFactory db,
            IOutputCacheStore outputCacheStore,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            CancellationToken ct) =>
        {
            if (request.Code is null &&
                request.Type is null &&
                request.Name is null &&
                request.Description is null &&
                !request.IsEnabled.HasValue &&
                request.Color is null)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["request"] = ["At least one field must be supplied for a PATCH request."]
                });
            }

            var lookupParams = new DynamicParameters();
            if (!TryBuildLookupPredicate(idOrCode, lookupParams, out var lookupWhere))
            {
                return NotFoundStatus(idOrCode);
            }

            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
            var assignments = new List<string>(6);
            string? validatedCode = null;

            if (request.Code is not null)
            {
                if (string.IsNullOrWhiteSpace(request.Code))
                {
                    errors["code"] = ["Code cannot be empty or whitespace."];
                }
                else
                {
                    validatedCode = request.Code.Trim();
                    ValidateCode(validatedCode, errors);
                    assignments.Add("code = @Code");
                    lookupParams.Add("Code", validatedCode, DbType.String, size: 50);
                }
            }

            if (request.Type is not null)
            {
                if (string.IsNullOrWhiteSpace(request.Type))
                {
                    errors["type"] = ["Type cannot be empty or whitespace."];
                }
                else
                {
                    var trimmedType = request.Type.Trim();
                    if (trimmedType.Length > 300)
                    {
                        errors["type"] = ["Type must not exceed 300 characters."];
                    }
                    else
                    {
                        assignments.Add("[type] = @Type");
                        lookupParams.Add("Type", trimmedType, DbType.String, size: 300);
                    }
                }
            }

            if (request.Name is not null)
            {
                if (string.IsNullOrWhiteSpace(request.Name))
                {
                    errors["name"] = ["Name cannot be empty or whitespace."];
                }
                else
                {
                    var trimmedName = request.Name.Trim();
                    if (trimmedName.Length > 300)
                    {
                        errors["name"] = ["Name must not exceed 300 characters."];
                    }
                    else
                    {
                        assignments.Add("[name] = @Name");
                        lookupParams.Add("Name", trimmedName, DbType.String, size: 300);
                    }
                }
            }

            if (request.Description is not null)
            {
                if (string.IsNullOrWhiteSpace(request.Description))
                {
                    assignments.Add("description = N''");
                }
                else
                {
                    var trimmedDesc = request.Description.Trim();
                    if (trimmedDesc.Length > 1000)
                    {
                        errors["description"] = ["Description must not exceed 1000 characters."];
                    }
                    else
                    {
                        assignments.Add("description = @Description");
                        lookupParams.Add("Description", trimmedDesc, DbType.String, size: 1000);
                    }
                }
            }

            if (request.IsEnabled.HasValue)
            {
                assignments.Add("isenabled = @IsEnabled");
                lookupParams.Add("IsEnabled", request.IsEnabled.Value, DbType.Boolean);
            }

            if (request.Color is not null)
            {
                if (string.IsNullOrWhiteSpace(request.Color))
                {
                    assignments.Add("color = NULL");
                }
                else
                {
                    ValidateColor(request.Color, errors, out var normalizedColor);
                    assignments.Add("color = @Color");
                    lookupParams.Add("Color", normalizedColor, DbType.String, size: 50);
                }
            }

            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            var patchSql = $"""
                UPDATE {TableName}
                SET {string.Join(", ", assignments)}
                OUTPUT {OutputAuditUpdateColumns}
                WHERE {lookupWhere};
                """;

            await using var conn = db.CreateWriteConnection();
            await conn.OpenAsync(ct);

            StatusUpdateAuditRow? updatedRow;
            try
            {
                updatedRow = await conn.QueryFirstOrDefaultAsync<StatusUpdateAuditRow>(
                    new CommandDefinition(patchSql, lookupParams, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627)
            {
                return DuplicateCodeConflict(validatedCode ?? idOrCode.Trim());
            }

            if (updatedRow is null)
            {
                return NotFoundStatus(idOrCode);
            }

            var updated = updatedRow.ToStatusDto();
            await outputCacheStore.EvictByTagAsync(StatusCacheTag, ct);
            await WriteStatusUpdateAuditAsync(ctx, updatedRow, auditWriter, userCache, ct);
            return Results.Ok(updated);
        })
        .WithSummary("Partially update a status (enable/disable, color, name, etc.)")
        .Produces<StatusDto>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static (SqlFilterBuilder Filter, IResult? Error) BuildFilter(
        string? type,
        string? types,
        string? code,
        bool? isEnabled,
        string? color,
        string? createdBy,
        string? search)
    {
        var filter = new SqlFilterBuilder();
        filter.AddEquals("[type]", "Type", type);

        if (!string.IsNullOrWhiteSpace(types))
        {
            var parsedTypes = types
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (parsedTypes.Count > MaxTypeFilterCount)
            {
                return (filter, Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["types"] = [$"A maximum of {MaxTypeFilterCount} status types may be filtered in one request."]
                }));
            }

            filter.AddIn("[type]", "TypeIn", parsedTypes);
        }

        filter.AddEquals("code", "Code", code);
        filter.AddEqualsBool("isenabled", "IsEnabled", isEnabled);
        filter.AddEquals("color", "Color", color);
        filter.AddEquals("createdby", "CreatedBy", createdBy);
        filter.AddSearch(search, "code", "[type]", "[name]", "description", "color");

        return (filter, null);
    }

    private static async Task<IResult> ExecuteGroupedQueryAsync(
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
                ["groupBy"] = ["Invalid groupBy modifier. Allowed values: type, isEnabled, color, createdBy."]
            });
        }

        var groupDir = string.Equals(groupSortDir?.Trim(), "desc", StringComparison.OrdinalIgnoreCase)
            ? "DESC"
            : "ASC";
        var whereSql = filter.BuildWhere();

        await using var conn = db.CreateConnection();
        await conn.OpenAsync(ct);

        if (!includeItems)
        {
            var aggSql = $"""
                SELECT
                    {spec.SqlKeyExpr} AS [Key],
                    COUNT(*) AS [Count],
                    SUM(CASE WHEN isenabled = 1 THEN 1 ELSE 0 END) AS EnabledCount,
                    SUM(CASE WHEN isenabled = 0 THEN 1 ELSE 0 END) AS DisabledCount
                FROM {TableName}
                {whereSql}
                GROUP BY {spec.ColumnSql}
                ORDER BY {spec.ColumnSql} {groupDir};
                """;

            var aggRows = (await conn.QueryAsync<GroupAggregateRow>(
                new CommandDefinition(aggSql, filter.Parameters, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

            var summaryGroups = new List<StatusGroupDto>(aggRows.Count);
            var totalCount = 0;
            foreach (var row in aggRows)
            {
                totalCount += row.Count;
                summaryGroups.Add(new StatusGroupDto(row.Key, row.Count, row.EnabledCount, row.DisabledCount, Items: null));
            }

            ctx.Response.Headers["X-Total-Count"] = totalCount.ToString();
            return Results.Ok(new GroupedStatusResponse(spec.CanonicalName, totalCount, summaryGroups.Count, summaryGroups));
        }

        var itemOrderCols = ResolveItemOrderColumns(paging, spec.ColumnSql);
        var itemsSql = $"""
            SELECT {SelectColumns}
            FROM {TableName}
            {whereSql}
            ORDER BY {spec.ColumnSql} {groupDir}, {itemOrderCols};
            """;

        var rows = (await conn.QueryAsync<StatusDto>(
            new CommandDefinition(itemsSql, filter.Parameters, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

        var accumulators = new List<GroupAccumulator>();
        var keyedMap = new Dictionary<string, GroupAccumulator>(StringComparer.OrdinalIgnoreCase);
        GroupAccumulator? nullGroup = null;

        foreach (var row in rows)
        {
            var key = spec.KeySelector(row);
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
            else if (!keyedMap.TryGetValue(key, out acc!))
            {
                acc = new GroupAccumulator(key);
                keyedMap[key] = acc;
                accumulators.Add(acc);
            }

            acc.Items.Add(row);
            if (row.IsEnabled)
            {
                acc.EnabledCount++;
            }
            else
            {
                acc.DisabledCount++;
            }
        }

        var resultGroups = new List<StatusGroupDto>(accumulators.Count);
        foreach (var acc in accumulators)
        {
            resultGroups.Add(acc.ToDto());
        }

        ctx.Response.Headers["X-Total-Count"] = rows.Count.ToString();
        return Results.Ok(new GroupedStatusResponse(spec.CanonicalName, rows.Count, resultGroups.Count, resultGroups));
    }

    private static string ResolveItemOrderColumns(PaginationParams paging, string? excludeColumnSql)
    {
        var effectiveDir = string.IsNullOrWhiteSpace(paging.SortDir) ? "asc" : paging.SortDir;
        var resolved = OrderByHelper.Resolve(
            paging.SortBy,
            effectiveDir,
            SortAllowlist,
            "ORDER BY id ASC",
            tieBreakerColumnSql: "id");

        var cols = resolved["ORDER BY ".Length..];
        if (string.IsNullOrWhiteSpace(excludeColumnSql))
        {
            return cols;
        }

        var parts = cols
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(part => !part.StartsWith(excludeColumnSql + " ", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        return parts.Length > 0 ? string.Join(", ", parts) : "id ASC";
    }

    private static bool TryBuildLookupPredicate(string idOrCode, DynamicParameters parameters, out string lookupWhere)
    {
        var trimmed = idOrCode.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            lookupWhere = string.Empty;
            return false;
        }

        if (int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var numericId) && numericId > 0)
        {
            parameters.Add("LookupId", numericId, DbType.Int32);
            lookupWhere = "id = @LookupId";
            return true;
        }

        parameters.Add("LookupCode", trimmed, DbType.String, size: 50);
        lookupWhere = "code = @LookupCode";
        return true;
    }

    private static void ValidateCode(string trimmedCode, Dictionary<string, string[]> errors)
    {
        if (trimmedCode.Length > 50)
        {
            errors["code"] = ["Code must not exceed 50 characters."];
        }
        else if (!CodeRegex().IsMatch(trimmedCode))
        {
            errors["code"] = ["Code must start with a letter or digit and contain only letters, digits, underscores, hyphens, or dots."];
        }
        else if (trimmedCode.All(char.IsDigit))
        {
            errors["code"] = ["Code cannot consist solely of digits."];
        }
        else if (ReservedCodes.Contains(trimmedCode))
        {
            errors["code"] = ["Code cannot be a reserved route name ('paged', 'grouped', 'types')."];
        }
    }

    private static void ValidateColor(string? rawColor, Dictionary<string, string[]> errors, out string? normalizedColor)
    {
        if (string.IsNullOrWhiteSpace(rawColor))
        {
            normalizedColor = null;
            return;
        }

        var trimmed = rawColor.Trim();
        if (trimmed.Length > 50)
        {
            errors["color"] = ["Color must not exceed 50 characters."];
            normalizedColor = null;
            return;
        }

        if (!HexColorRegex().IsMatch(trimmed) &&
            !CssFuncColorRegex().IsMatch(trimmed) &&
            !TokenColorRegex().IsMatch(trimmed))
        {
            errors["color"] = ["Color must be a valid hex code (e.g. #22C55E), CSS color function (rgb/rgba/hsl/hsla), or named token (e.g. emerald, red-500)."];
            normalizedColor = null;
            return;
        }

        normalizedColor = trimmed;
    }

    private static string GenerateCode(string type, string name)
    {
        var typePart = SanitizeCodeSegment(type);
        var namePart = SanitizeCodeSegment(name);

        var combined = (typePart.Length, namePart.Length) switch
        {
            ( > 0, > 0) => $"{typePart}_{namePart}",
            ( > 0, 0) => typePart,
            (0, > 0) => namePart,
            _ => "ST_ITEM"
        };

        if (combined.All(char.IsDigit) || ReservedCodes.Contains(combined))
        {
            combined = $"ST_{combined}";
        }

        if (combined.Length > 50)
        {
            combined = combined[..50].TrimEnd('_');
        }

        if (string.IsNullOrEmpty(combined) || combined.All(char.IsDigit) || ReservedCodes.Contains(combined))
        {
            return "ST_ITEM";
        }

        return combined;
    }

    private static string SanitizeCodeSegment(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(value.Length);
        var lastWasUnderscore = true;
        foreach (var ch in value.Trim().ToUpperInvariant())
        {
            if ((ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9'))
            {
                sb.Append(ch);
                lastWasUnderscore = false;
            }
            else if (!lastWasUnderscore)
            {
                sb.Append('_');
                lastWasUnderscore = true;
            }
        }

        return sb.ToString().Trim('_');
    }

    private static string AppendRandomSuffix(string baseCode)
    {
        var prefix = baseCode.Length > 45 ? baseCode[..45].TrimEnd('_') : baseCode;
        if (string.IsNullOrEmpty(prefix))
        {
            prefix = "ST";
        }

        return $"{prefix}_{RandomNumberGenerator.GetHexString(4)}";
    }

    private static IResult NotFoundStatus(string idOrCode) => Results.Problem(
        statusCode: StatusCodes.Status404NotFound,
        title: "Status not found",
        detail: $"Status '{idOrCode.Trim()}' was not found.");

    private static IResult DuplicateCodeConflict(string code) => Results.Problem(
        statusCode: StatusCodes.Status409Conflict,
        title: "Duplicate status code",
        detail: $"A status with code '{code}' already exists.");

    private static async Task WriteStatusCreateAuditAsync(
        HttpContext ctx,
        StatusDto created,
        AuditWriter auditWriter,
        AuditUserCache userCache,
        CancellationToken ct)
    {
        var afterDict = ToAuditDict(created.Code, created.Type, created.Name, created.Description, created.IsEnabled, created.Color, created.CreatedBy);
        var diff = AuditWriter.BuildChangesJson(null, afterDict, "CREATE");
        var actor = await ResolveAuditActorAsync(ctx, created.CreatedBy, userCache, ct);

        await auditWriter.WriteDirectAsync(
            new AuditLogInsert(
                EntityName: "Status",
                RecordId: created.Id.ToString(CultureInfo.InvariantCulture),
                RecordKey: created.Code,
                SecondaryKey: null,
                Action: "CREATE",
                ChangedFields: diff.ChangedFieldsCsv,
                ChangesJson: diff.ChangesJson,
                ActorId: actor.ActorId,
                ActorEmail: actor.ActorEmail,
                ActorName: actor.ActorName,
                Source: ResolveAuditSource(ctx),
                IpAddress: ResolveClientIp(ctx),
                UserAgent: AuditWriter.Truncate(ctx.Request.Headers.UserAgent.ToString(), 250),
                OccurredAtUtc: DateTime.UtcNow,
                CaptureMethod: "API_V2"),
            ct);
    }

    private static async Task WriteStatusUpdateAuditAsync(
        HttpContext ctx,
        StatusUpdateAuditRow row,
        AuditWriter auditWriter,
        AuditUserCache userCache,
        CancellationToken ct)
    {
        var oldDict = ToAuditDict(row.OldCode, row.OldType, row.OldName, row.OldDescription, row.OldIsEnabled, row.OldColor, row.OldCreatedBy);
        var newDict = ToAuditDict(row.Code, row.Type, row.Name, row.Description, row.IsEnabled, row.Color, row.CreatedBy);
        var diff = AuditWriter.BuildChangesJson(oldDict, newDict, "UPDATE");

        if (diff.ChangedFieldNames.Count == 0)
        {
            return;
        }

        var actor = await ResolveAuditActorAsync(ctx, row.CreatedBy, userCache, ct);

        await auditWriter.WriteDirectAsync(
            new AuditLogInsert(
                EntityName: "Status",
                RecordId: row.Id.ToString(CultureInfo.InvariantCulture),
                RecordKey: row.Code,
                SecondaryKey: null,
                Action: "UPDATE",
                ChangedFields: diff.ChangedFieldsCsv,
                ChangesJson: diff.ChangesJson,
                ActorId: actor.ActorId,
                ActorEmail: actor.ActorEmail,
                ActorName: actor.ActorName,
                Source: ResolveAuditSource(ctx),
                IpAddress: ResolveClientIp(ctx),
                UserAgent: AuditWriter.Truncate(ctx.Request.Headers.UserAgent.ToString(), 250),
                OccurredAtUtc: DateTime.UtcNow,
                CaptureMethod: "API_V2"),
            ct);
    }

    private static Dictionary<string, object?> ToAuditDict(
        string? code,
        string? type,
        string? name,
        string? description,
        bool isEnabled,
        string? color,
        string? createdBy) =>
        new(StringComparer.Ordinal)
        {
            ["code"] = code,
            ["type"] = type,
            ["name"] = name,
            ["description"] = description,
            ["isEnabled"] = isEnabled,
            ["color"] = color,
            ["createdBy"] = createdBy
        };

    private static Task<ResolvedAuditActor> ResolveAuditActorAsync(
        HttpContext ctx,
        string? fallbackActor,
        AuditUserCache userCache,
        CancellationToken ct)
    {
        var rawActor =
            FirstNonEmptyHeader(ctx.Request.Headers, "X-Actor-Email") ??
            FirstNonEmptyHeader(ctx.Request.Headers, "X-User-Email") ??
            FirstNonEmptyHeader(ctx.Request.Headers, "X-Actor-Id") ??
            fallbackActor;

        return userCache.ResolveAsync(rawActor, ct);
    }

    private static string ResolveAuditSource(HttpContext ctx)
    {
        var explicitSource = FirstNonEmptyHeader(ctx.Request.Headers, "X-App-Source");
        if (explicitSource is not null)
        {
            var upper = explicitSource.ToUpperInvariant();
            if (upper is "ADMIN_PORTAL" or "PUBLIC_WEB" or "MOBILE_TECH_APP" or "API_V2" or "SYSTEM_JOB")
            {
                return upper;
            }
        }

        var origin = ctx.Request.Headers.Origin.ToString();
        if (origin.Contains("admin", StringComparison.OrdinalIgnoreCase))
        {
            return "ADMIN_PORTAL";
        }

        if (origin.Contains("switchfiber.ph", StringComparison.OrdinalIgnoreCase))
        {
            return "PUBLIC_WEB";
        }

        return "API_V2";
    }

    private static string? ResolveClientIp(HttpContext ctx)
    {
        var forwarded = FirstNonEmptyHeader(ctx.Request.Headers, "X-Forwarded-For");
        if (forwarded is not null)
        {
            var commaIdx = forwarded.IndexOf(',');
            var firstIp = (commaIdx >= 0 ? forwarded[..commaIdx] : forwarded).Trim();
            if (!string.IsNullOrEmpty(firstIp))
            {
                return AuditWriter.Truncate(firstIp, 45);
            }
        }

        return AuditWriter.Truncate(ctx.Connection.RemoteIpAddress?.ToString(), 45);
    }

    private static string? FirstNonEmptyHeader(IHeaderDictionary headers, string key)
    {
        if (!headers.TryGetValue(key, out var val))
        {
            return null;
        }

        var s = val.ToString().Trim();
        return string.IsNullOrEmpty(s) ? null : s;
    }

    private sealed class StatusUpdateAuditRow
    {
        public int OldId { get; set; }
        public string? OldCode { get; set; }
        public string? OldType { get; set; }
        public string? OldName { get; set; }
        public string? OldDescription { get; set; }
        public bool OldIsEnabled { get; set; }
        public string? OldColor { get; set; }
        public string? OldCreatedBy { get; set; }
        public DateTime? OldCreatedDate { get; set; }

        public int Id { get; set; }
        public string? Code { get; set; }
        public string? Type { get; set; }
        public string? Name { get; set; }
        public string? Description { get; set; }
        public bool IsEnabled { get; set; }
        public string? Color { get; set; }
        public string? CreatedBy { get; set; }
        public DateTime? CreatedDate { get; set; }

        public StatusDto ToStatusDto() => new()
        {
            Id = Id,
            Code = Code,
            Type = Type,
            Name = Name,
            Description = Description,
            IsEnabled = IsEnabled,
            Color = Color,
            CreatedBy = CreatedBy,
            CreatedDate = CreatedDate
        };
    }

    private sealed class GroupAggregateRow
    {
        public string? Key { get; set; }
        public int Count { get; set; }
        public int EnabledCount { get; set; }
        public int DisabledCount { get; set; }
    }

    private sealed class GroupAccumulator(string? key)
    {
        public string? Key { get; } = key;
        public int EnabledCount { get; set; }
        public int DisabledCount { get; set; }
        public List<StatusDto> Items { get; } = [];

        public StatusGroupDto ToDto() => new(Key, Items.Count, EnabledCount, DisabledCount, Items);
    }
}
