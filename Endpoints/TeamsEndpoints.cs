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
using SwitchReadApi.Models;

namespace SwitchReadApi.Endpoints;

public static partial class TeamsEndpoints
{
    public const string TeamsCacheTag = "teams";
    private const int MaxTeamTypesFilterCount = 30;
    private const int MaxTeamMembers = 100;

    private const string TeamFromAndJoinsSql = """
        FROM dbo.Teams t
        LEFT JOIN dbo.[User] u ON t.LeaderUserId = u.id
        LEFT JOIN (
            SELECT TeamId, COUNT(*) AS MemberCount
            FROM dbo.TeamMembers
            WHERE IsActive = 1
            GROUP BY TeamId
        ) mc ON mc.TeamId = t.Id
        """;

    private const string TeamSelectColumnsSql = """
        t.Id AS Id,
        t.Code AS Code,
        t.Name AS Name,
        t.TeamType AS TeamType,
        t.Description AS Description,
        t.Email AS Email,
        t.LeaderUserId AS LeaderUserId,
        NULLIF(LTRIM(RTRIM(CONCAT(COALESCE(u.fname, N''), N' ', COALESCE(u.lname, N'')))), N'') AS LeaderName,
        u.email AS LeaderEmail,
        t.Color AS Color,
        t.IsActive AS IsActive,
        ISNULL(mc.MemberCount, 0) AS MemberCount,
        t.CreatedBy AS CreatedBy,
        t.CreatedDate AS CreatedDate,
        t.ModifiedBy AS ModifiedBy,
        t.ModifiedDate AS ModifiedDate
        """;

    private static readonly IReadOnlyDictionary<string, string> SortAllowlist =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["id"] = "t.Id",
            ["code"] = "t.Code",
            ["name"] = "t.Name",
            ["teamType"] = "t.TeamType",
            ["isActive"] = "t.IsActive",
            ["color"] = "t.Color",
            ["memberCount"] = "ISNULL(mc.MemberCount, 0)",
            ["createdDate"] = "t.CreatedDate"
        };

    private sealed record TeamGroupBySpec(
        string CanonicalName,
        string ColumnSql,
        string SqlKeyExpr,
        Func<TeamDto, string?> KeySelector);

    private static readonly IReadOnlyDictionary<string, TeamGroupBySpec> GroupByAllowlist =
        new Dictionary<string, TeamGroupBySpec>(StringComparer.OrdinalIgnoreCase)
        {
            ["teamType"] = new("teamType", "t.TeamType", "t.TeamType", static t => t.TeamType),
            ["isActive"] = new(
                "isActive",
                "t.IsActive",
                "CASE WHEN t.IsActive = 1 THEN N'true' ELSE N'false' END",
                static t => t.IsActive ? "true" : "false"),
            ["color"] = new("color", "t.Color", "t.Color", static t => t.Color)
        };

    private static readonly HashSet<string> ReservedCodes =
        new(StringComparer.OrdinalIgnoreCase) { "types", "paged", "grouped" };

    private static readonly HashSet<string> AllowedRoles =
        new(StringComparer.OrdinalIgnoreCase) { "LEAD", "MEMBER", "HELPER" };

    [GeneratedRegex(@"^[A-Z0-9][A-Z0-9_\-]{0,49}$", RegexOptions.CultureInvariant)]
    private static partial Regex TeamTypeRegex();

    public static void MapTeamsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v2/Teams").WithTags("Teams v2");

        group.MapGet("/", async (
            HttpContext ctx,
            SqlConnectionFactory db,
            [FromQuery] string? groupBy,
            [FromQuery] bool? includeItems,
            [FromQuery] string? groupSortDir,
            [FromQuery] string? teamType,
            [FromQuery] string? teamTypes,
            [FromQuery] bool? isActive,
            [FromQuery] bool? includeMembers,
            [FromQuery] int? leaderUserId,
            [FromQuery] int? memberUserId,
            CancellationToken ct) =>
        {
            var paging = PaginationParams.FromQuery(ctx.Request.Query);
            var (filter, error) = BuildFilter(teamType, teamTypes, isActive, leaderUserId, memberUserId, paging.Search);
            if (error is not null)
            {
                return error;
            }

            if (!string.IsNullOrWhiteSpace(groupBy))
            {
                return await ExecuteGroupedAsync(
                    ctx, db, groupBy, includeItems ?? true, includeMembers ?? false, groupSortDir, filter, paging, ct);
            }

            return await ExecutePagedAsync(ctx, db, filter, paging, includeMembers ?? false, ct);
        })
        .CacheOutput("TeamsList")
        .WithSummary("List or group teams (v2)")
        .WithDescription("Supports filtering by teamType, teamTypes, isActive, leaderUserId, memberUserId, search, includeMembers, and groupBy (teamType, isActive, color).")
        .Produces<PagedResult<TeamDto>>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status400BadRequest);

        group.MapGet("/types", async (
            HttpContext ctx,
            SqlConnectionFactory db,
            [FromQuery] bool? isActive,
            [FromQuery] string? search,
            CancellationToken ct) =>
        {
            var filter = new SqlFilterBuilder();
            filter.AddEqualsBool("IsActive", "IsActive", isActive);
            filter.AddSearch(search, "TeamType");

            var sql = $"""
                SELECT
                    TeamType AS TeamType,
                    COUNT(*) AS [Count],
                    SUM(CASE WHEN IsActive = 1 THEN 1 ELSE 0 END) AS ActiveCount,
                    SUM(CASE WHEN IsActive = 0 THEN 1 ELSE 0 END) AS InactiveCount
                FROM dbo.Teams
                {filter.BuildWhere()}
                GROUP BY TeamType
                ORDER BY TeamType ASC;
                """;

            await using var conn = db.CreateConnection();
            await conn.OpenAsync(ct);

            var rows = (await conn.QueryAsync<TeamTypeSummaryDto>(
                new CommandDefinition(sql, filter.Parameters, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

            ctx.Response.Headers["X-Total-Count"] = rows.Count.ToString();
            return Results.Ok(rows);
        })
        .CacheOutput("TeamsList")
        .WithSummary("List distinct team types with active/inactive counts")
        .Produces<IReadOnlyList<TeamTypeSummaryDto>>(StatusCodes.Status200OK);

        group.MapGet("/{idOrCode}", async (
            string idOrCode,
            SqlConnectionFactory db,
            CancellationToken ct) =>
        {
            var lookupParams = new DynamicParameters();
            if (!TryBuildLookupPredicate(idOrCode, "t.", lookupParams, out var lookupWhere))
            {
                return NotFoundTeam(idOrCode);
            }

            await using var conn = db.CreateConnection();
            await conn.OpenAsync(ct);

            var team = await FetchSingleTeamAsync(conn, lookupWhere, lookupParams, includeMembers: true, ct);
            return team is null ? NotFoundTeam(idOrCode) : Results.Ok(team);
        })
        .CacheOutput("TeamsList")
        .WithSummary("Get a single team with active members by ID or code")
        .Produces<TeamDto>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/", async (
            HttpContext ctx,
            [FromBody] CreateTeamRequest request,
            SqlConnectionFactory db,
            IOutputCacheStore outputCacheStore,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            CancellationToken ct) =>
        {
            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);

            var trimmedName = request.Name?.Trim();
            if (string.IsNullOrEmpty(trimmedName))
            {
                errors["name"] = ["Team name is required."];
            }
            else if (trimmedName.Length > 150)
            {
                errors["name"] = ["Team name must not exceed 150 characters."];
            }

            var normalizedType = NormalizeTeamType(request.TeamType, defaultIfEmpty: true, errors);
            var trimmedDesc = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();
            if (trimmedDesc is not null && trimmedDesc.Length > 500)
            {
                errors["description"] = ["Description must not exceed 500 characters."];
            }

            var trimmedEmail = string.IsNullOrWhiteSpace(request.Email) ? null : request.Email.Trim();
            if (trimmedEmail is not null && trimmedEmail.Length > 150)
            {
                errors["email"] = ["Email must not exceed 150 characters."];
            }

            InputValidationHelper.ValidateColor(request.Color, errors, out var normalizedColor);

            var wasAutoCode = string.IsNullOrWhiteSpace(request.Code);
            var codeToInsert = wasAutoCode
                ? GenerateTeamCode(trimmedName ?? string.Empty)
                : request.Code!.Trim();
            if (!wasAutoCode)
            {
                InputValidationHelper.ValidateCode(codeToInsert, ReservedCodes, errors);
            }

            var parsedMembers = ValidateMembersInput(request.Members, errors);

            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            var actor = await AuditRequestContext.ResolveActorAsync(ctx, request.CreatedBy, userCache, ct);
            var createdByDisplay = AuditWriter.Truncate(actor.ActorEmail ?? actor.ActorName ?? request.CreatedBy ?? "system", 100);

            await using var conn = db.CreateWriteConnection();
            await conn.OpenAsync(ct);

            var userIdsToCheck = new HashSet<int>();
            if (request.LeaderUserId.HasValue)
            {
                userIdsToCheck.Add(request.LeaderUserId.Value);
            }

            foreach (var m in parsedMembers)
            {
                userIdsToCheck.Add(m.UserId);
            }

            if (userIdsToCheck.Count > 0)
            {
                var missingIds = await FindMissingUserIdsAsync(conn, userIdsToCheck, ct);
                if (missingIds.Count > 0)
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["users"] = [$"User ID(s) not found: {string.Join(", ", missingIds)}."]
                    });
                }
            }

            var isActive = request.IsActive ?? true;
            var newTeamId = 0;
            var currentCode = codeToInsert;

            await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
            try
            {
                const string insertSql = """
                    INSERT INTO dbo.Teams (
                        Code, Name, TeamType, Description, Email, LeaderUserId, Color, IsActive, CreatedBy, CreatedDate
                    )
                    OUTPUT INSERTED.Id
                    VALUES (
                        @Code, @Name, @TeamType, @Description, @Email, @LeaderUserId, @Color, @IsActive, @CreatedBy, SYSUTCDATETIME()
                    );
                    """;

                for (var attempt = 0; attempt < 2; attempt++)
                {
                    var p = new DynamicParameters();
                    p.Add("Code", currentCode, DbType.String, size: 50);
                    p.Add("Name", trimmedName, DbType.String, size: 150);
                    p.Add("TeamType", normalizedType, DbType.String, size: 50);
                    p.Add("Description", trimmedDesc, DbType.String, size: 500);
                    p.Add("Email", trimmedEmail, DbType.String, size: 150);
                    p.Add("LeaderUserId", request.LeaderUserId, DbType.Int32);
                    p.Add("Color", normalizedColor, DbType.String, size: 50);
                    p.Add("IsActive", isActive, DbType.Boolean);
                    p.Add("CreatedBy", createdByDisplay, DbType.String, size: 100);

                    try
                    {
                        newTeamId = await conn.ExecuteScalarAsync<int>(
                            new CommandDefinition(insertSql, p, transaction: tx, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));
                        break;
                    }
                    catch (SqlException ex) when (ex.Number is 2601 or 2627)
                    {
                        if (wasAutoCode && attempt == 0)
                        {
                            currentCode = AppendRandomSuffix(codeToInsert);
                            continue;
                        }

                        await tx.RollbackAsync(ct);
                        return DuplicateCodeConflict(currentCode);
                    }
                }

                if (parsedMembers.Count > 0)
                {
                    const string memberSql = """
                        INSERT INTO dbo.TeamMembers (TeamId, UserId, RoleInTeam, IsActive, JoinedDate)
                        VALUES (@TeamId, @UserId, @RoleInTeam, 1, SYSUTCDATETIME());
                        """;

                    foreach (var m in parsedMembers)
                    {
                        await conn.ExecuteAsync(new CommandDefinition(
                            memberSql,
                            new { TeamId = newTeamId, m.UserId, m.RoleInTeam },
                            transaction: tx,
                            commandTimeout: db.CommandTimeoutSeconds,
                            cancellationToken: ct));
                    }
                }

                await tx.CommitAsync(ct);
            }
            catch
            {
                await tx.RollbackAsync(ct);
                throw;
            }

            var lookupP = new DynamicParameters();
            lookupP.Add("LookupId", newTeamId, DbType.Int32);
            var created = (await FetchSingleTeamAsync(conn, "t.Id = @LookupId", lookupP, includeMembers: true, ct))!;

            await EvictCachesAsync(outputCacheStore, ct);
            await WriteTeamAuditAsync(ctx, "CREATE", created, beforeSnapshot: null, afterSnapshot: ToAuditSnapshot(created), auditWriter, actor, ct);

            return Results.Created($"/api/v2/Teams/{created.Id}", created);
        })
        .WithSummary("Create a new team with optional initial members")
        .Produces<TeamDto>(StatusCodes.Status201Created)
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPut("/{idOrCode}", async (
            HttpContext ctx,
            string idOrCode,
            [FromBody] UpdateTeamRequest request,
            SqlConnectionFactory db,
            IOutputCacheStore outputCacheStore,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            CancellationToken ct) =>
        {
            var lookupParams = new DynamicParameters();
            if (!TryBuildLookupPredicate(idOrCode, "t.", lookupParams, out var lookupWhere))
            {
                return NotFoundTeam(idOrCode);
            }

            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
            var trimmedName = request.Name?.Trim();
            if (string.IsNullOrEmpty(trimmedName))
            {
                errors["name"] = ["Team name is required."];
            }
            else if (trimmedName.Length > 150)
            {
                errors["name"] = ["Team name must not exceed 150 characters."];
            }

            var normalizedType = NormalizeTeamType(request.TeamType, defaultIfEmpty: false, errors);
            var trimmedDesc = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();
            if (trimmedDesc is not null && trimmedDesc.Length > 500)
            {
                errors["description"] = ["Description must not exceed 500 characters."];
            }

            var trimmedEmail = string.IsNullOrWhiteSpace(request.Email) ? null : request.Email.Trim();
            if (trimmedEmail is not null && trimmedEmail.Length > 150)
            {
                errors["email"] = ["Email must not exceed 150 characters."];
            }

            string? trimmedCode = null;
            if (!string.IsNullOrWhiteSpace(request.Code))
            {
                trimmedCode = request.Code.Trim();
                InputValidationHelper.ValidateCode(trimmedCode, ReservedCodes, errors);
            }

            InputValidationHelper.ValidateColor(request.Color, errors, out var normalizedColor);

            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            await using var conn = db.CreateWriteConnection();
            await conn.OpenAsync(ct);

            var existing = await FetchSingleTeamAsync(conn, lookupWhere, lookupParams, includeMembers: false, ct);
            if (existing is null)
            {
                return NotFoundTeam(idOrCode);
            }

            if (request.LeaderUserId.HasValue)
            {
                var missing = await FindMissingUserIdsAsync(conn, [request.LeaderUserId.Value], ct);
                if (missing.Count > 0)
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["leaderUserId"] = [$"Leader user ID {request.LeaderUserId.Value} was not found."]
                    });
                }
            }

            var actor = await AuditRequestContext.ResolveActorAsync(ctx, null, userCache, ct);
            var modifiedBy = AuditWriter.Truncate(actor.ActorEmail ?? actor.ActorName ?? "system", 100);

            var p = new DynamicParameters();
            p.Add("Id", existing.Id, DbType.Int32);
            p.Add("Code", trimmedCode, DbType.String, size: 50);
            p.Add("Name", trimmedName, DbType.String, size: 150);
            p.Add("TeamType", normalizedType, DbType.String, size: 50);
            p.Add("Description", trimmedDesc, DbType.String, size: 500);
            p.Add("Email", trimmedEmail, DbType.String, size: 150);
            p.Add("LeaderUserId", request.LeaderUserId, DbType.Int32);
            p.Add("Color", normalizedColor, DbType.String, size: 50);
            p.Add("IsActive", request.IsActive, DbType.Boolean);
            p.Add("ModifiedBy", modifiedBy, DbType.String, size: 100);

            const string updateSql = """
                UPDATE dbo.Teams
                SET
                    Code = COALESCE(@Code, Code),
                    Name = @Name,
                    TeamType = @TeamType,
                    Description = @Description,
                    Email = @Email,
                    LeaderUserId = @LeaderUserId,
                    Color = @Color,
                    IsActive = COALESCE(@IsActive, IsActive),
                    ModifiedBy = @ModifiedBy,
                    ModifiedDate = SYSUTCDATETIME()
                WHERE Id = @Id;
                """;

            try
            {
                await conn.ExecuteAsync(new CommandDefinition(updateSql, p, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627)
            {
                return DuplicateCodeConflict(trimmedCode ?? existing.Code);
            }

            var updatedParams = new DynamicParameters();
            updatedParams.Add("LookupId", existing.Id, DbType.Int32);
            var updated = (await FetchSingleTeamAsync(conn, "t.Id = @LookupId", updatedParams, includeMembers: true, ct))!;

            await EvictCachesAsync(outputCacheStore, ct);
            await WriteTeamAuditAsync(ctx, "UPDATE", updated, ToAuditSnapshot(existing), ToAuditSnapshot(updated), auditWriter, actor, ct);

            return Results.Ok(updated);
        })
        .WithSummary("Update an existing team by ID or code")
        .Produces<TeamDto>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPatch("/{idOrCode}", async (
            HttpContext ctx,
            string idOrCode,
            [FromBody] PatchTeamRequest request,
            SqlConnectionFactory db,
            IOutputCacheStore outputCacheStore,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            CancellationToken ct) =>
        {
            if (request.Code is null &&
                request.Name is null &&
                request.TeamType is null &&
                request.Description is null &&
                request.Email is null &&
                !request.LeaderUserId.HasValue &&
                request.ClearLeader != true &&
                request.Color is null &&
                !request.IsActive.HasValue)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["request"] = ["At least one field must be provided for PATCH."]
                });
            }

            var lookupParams = new DynamicParameters();
            if (!TryBuildLookupPredicate(idOrCode, "t.", lookupParams, out var lookupWhere))
            {
                return NotFoundTeam(idOrCode);
            }

            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
            var assignments = new List<string>(8);
            var updateParams = new DynamicParameters();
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
                    InputValidationHelper.ValidateCode(validatedCode, ReservedCodes, errors);
                    assignments.Add("Code = @Code");
                    updateParams.Add("Code", validatedCode, DbType.String, size: 50);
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
                    if (trimmedName.Length > 150)
                    {
                        errors["name"] = ["Name must not exceed 150 characters."];
                    }
                    else
                    {
                        assignments.Add("Name = @Name");
                        updateParams.Add("Name", trimmedName, DbType.String, size: 150);
                    }
                }
            }

            if (request.TeamType is not null)
            {
                var normalizedType = NormalizeTeamType(request.TeamType, defaultIfEmpty: false, errors);
                assignments.Add("TeamType = @TeamType");
                updateParams.Add("TeamType", normalizedType, DbType.String, size: 50);
            }

            if (request.Description is not null)
            {
                if (string.IsNullOrWhiteSpace(request.Description))
                {
                    assignments.Add("Description = NULL");
                }
                else
                {
                    var trimmedDesc = request.Description.Trim();
                    if (trimmedDesc.Length > 500)
                    {
                        errors["description"] = ["Description must not exceed 500 characters."];
                    }
                    else
                    {
                        assignments.Add("Description = @Description");
                        updateParams.Add("Description", trimmedDesc, DbType.String, size: 500);
                    }
                }
            }

            if (request.Email is not null)
            {
                if (string.IsNullOrWhiteSpace(request.Email))
                {
                    assignments.Add("Email = NULL");
                }
                else
                {
                    var trimmedEmail = request.Email.Trim();
                    if (trimmedEmail.Length > 150)
                    {
                        errors["email"] = ["Email must not exceed 150 characters."];
                    }
                    else
                    {
                        assignments.Add("Email = @Email");
                        updateParams.Add("Email", trimmedEmail, DbType.String, size: 150);
                    }
                }
            }

            if (request.ClearLeader == true)
            {
                assignments.Add("LeaderUserId = NULL");
            }
            else if (request.LeaderUserId.HasValue)
            {
                assignments.Add("LeaderUserId = @LeaderUserId");
                updateParams.Add("LeaderUserId", request.LeaderUserId.Value, DbType.Int32);
            }

            if (request.Color is not null)
            {
                if (string.IsNullOrWhiteSpace(request.Color))
                {
                    assignments.Add("Color = NULL");
                }
                else
                {
                    InputValidationHelper.ValidateColor(request.Color, errors, out var normalizedColor);
                    assignments.Add("Color = @Color");
                    updateParams.Add("Color", normalizedColor, DbType.String, size: 50);
                }
            }

            if (request.IsActive.HasValue)
            {
                assignments.Add("IsActive = @IsActive");
                updateParams.Add("IsActive", request.IsActive.Value, DbType.Boolean);
            }

            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            await using var conn = db.CreateWriteConnection();
            await conn.OpenAsync(ct);

            var existing = await FetchSingleTeamAsync(conn, lookupWhere, lookupParams, includeMembers: false, ct);
            if (existing is null)
            {
                return NotFoundTeam(idOrCode);
            }

            if (request.ClearLeader != true && request.LeaderUserId.HasValue)
            {
                var missing = await FindMissingUserIdsAsync(conn, [request.LeaderUserId.Value], ct);
                if (missing.Count > 0)
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["leaderUserId"] = [$"Leader user ID {request.LeaderUserId.Value} was not found."]
                    });
                }
            }

            var actor = await AuditRequestContext.ResolveActorAsync(ctx, null, userCache, ct);
            var modifiedBy = AuditWriter.Truncate(actor.ActorEmail ?? actor.ActorName ?? "system", 100);
            assignments.Add("ModifiedBy = @ModifiedBy");
            assignments.Add("ModifiedDate = SYSUTCDATETIME()");
            updateParams.Add("ModifiedBy", modifiedBy, DbType.String, size: 100);
            updateParams.Add("Id", existing.Id, DbType.Int32);

            var patchSql = $"UPDATE dbo.Teams SET {string.Join(", ", assignments)} WHERE Id = @Id;";
            try
            {
                await conn.ExecuteAsync(new CommandDefinition(patchSql, updateParams, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627)
            {
                return DuplicateCodeConflict(validatedCode ?? existing.Code);
            }

            var updatedParams = new DynamicParameters();
            updatedParams.Add("LookupId", existing.Id, DbType.Int32);
            var updated = (await FetchSingleTeamAsync(conn, "t.Id = @LookupId", updatedParams, includeMembers: true, ct))!;

            await EvictCachesAsync(outputCacheStore, ct);
            await WriteTeamAuditAsync(ctx, "UPDATE", updated, ToAuditSnapshot(existing), ToAuditSnapshot(updated), auditWriter, actor, ct);

            return Results.Ok(updated);
        })
        .WithSummary("Partially update a team (name, color, leader, active toggle, etc.)")
        .Produces<TeamDto>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPut("/{idOrCode}/members", async (
            HttpContext ctx,
            string idOrCode,
            [FromBody] SyncTeamMembersRequest request,
            SqlConnectionFactory db,
            IOutputCacheStore outputCacheStore,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            CancellationToken ct) =>
        {
            var lookupParams = new DynamicParameters();
            if (!TryBuildLookupPredicate(idOrCode, "t.", lookupParams, out var lookupWhere))
            {
                return NotFoundTeam(idOrCode);
            }

            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
            var parsedMembers = ValidateMembersInput(request.Members, errors);
            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            await using var conn = db.CreateWriteConnection();
            await conn.OpenAsync(ct);

            var existing = await FetchSingleTeamAsync(conn, lookupWhere, lookupParams, includeMembers: true, ct);
            if (existing is null)
            {
                return NotFoundTeam(idOrCode);
            }

            if (parsedMembers.Count > 0)
            {
                var missingIds = await FindMissingUserIdsAsync(conn, parsedMembers.Select(m => m.UserId), ct);
                if (missingIds.Count > 0)
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["members"] = [$"User ID(s) not found: {string.Join(", ", missingIds)}."]
                    });
                }
            }

            var actor = await AuditRequestContext.ResolveActorAsync(ctx, null, userCache, ct);
            var modifiedBy = AuditWriter.Truncate(actor.ActorEmail ?? actor.ActorName ?? "system", 100);
            var oldSummary = FormatMembersSummary(existing.Members);

            await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
            try
            {
                if (parsedMembers.Count == 0)
                {
                    await conn.ExecuteAsync(new CommandDefinition(
                        "UPDATE dbo.TeamMembers SET IsActive = 0, RemovedDate = SYSUTCDATETIME() WHERE TeamId = @TeamId AND IsActive = 1;",
                        new { TeamId = existing.Id },
                        transaction: tx,
                        commandTimeout: db.CommandTimeoutSeconds,
                        cancellationToken: ct));
                }
                else
                {
                    var keepParams = new DynamicParameters();
                    keepParams.Add("TeamId", existing.Id, DbType.Int32);
                    var keepHolders = new string[parsedMembers.Count];
                    for (var i = 0; i < parsedMembers.Count; i++)
                    {
                        var pName = $"Keep{i}";
                        keepHolders[i] = $"@{pName}";
                        keepParams.Add(pName, parsedMembers[i].UserId, DbType.Int32);
                    }

                    var deactivateSql = $"""
                        UPDATE dbo.TeamMembers
                        SET IsActive = 0, RemovedDate = SYSUTCDATETIME()
                        WHERE TeamId = @TeamId
                          AND IsActive = 1
                          AND UserId NOT IN ({string.Join(", ", keepHolders)});
                        """;
                    await conn.ExecuteAsync(new CommandDefinition(
                        deactivateSql, keepParams, transaction: tx, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

                    const string upsertMemberSql = """
                        UPDATE dbo.TeamMembers
                        SET RoleInTeam = @RoleInTeam, IsActive = 1, RemovedDate = NULL
                        WHERE TeamId = @TeamId AND UserId = @UserId;

                        IF @@ROWCOUNT = 0
                        BEGIN
                            INSERT INTO dbo.TeamMembers (TeamId, UserId, RoleInTeam, IsActive, JoinedDate)
                            VALUES (@TeamId, @UserId, @RoleInTeam, 1, SYSUTCDATETIME());
                        END;
                        """;

                    foreach (var m in parsedMembers)
                    {
                        await conn.ExecuteAsync(new CommandDefinition(
                            upsertMemberSql,
                            new { TeamId = existing.Id, m.UserId, m.RoleInTeam },
                            transaction: tx,
                            commandTimeout: db.CommandTimeoutSeconds,
                            cancellationToken: ct));
                    }
                }

                await conn.ExecuteAsync(new CommandDefinition(
                    "UPDATE dbo.Teams SET ModifiedBy = @ModifiedBy, ModifiedDate = SYSUTCDATETIME() WHERE Id = @TeamId;",
                    new { TeamId = existing.Id, ModifiedBy = modifiedBy },
                    transaction: tx,
                    commandTimeout: db.CommandTimeoutSeconds,
                    cancellationToken: ct));

                await tx.CommitAsync(ct);
            }
            catch
            {
                await tx.RollbackAsync(ct);
                throw;
            }

            var updatedParams = new DynamicParameters();
            updatedParams.Add("LookupId", existing.Id, DbType.Int32);
            var updated = (await FetchSingleTeamAsync(conn, "t.Id = @LookupId", updatedParams, includeMembers: true, ct))!;

            var newSummary = FormatMembersSummary(updated.Members);
            await EvictCachesAsync(outputCacheStore, ct);

            if (!string.Equals(oldSummary, newSummary, StringComparison.Ordinal))
            {
                await WriteMembersAuditAsync(ctx, updated, oldSummary, newSummary, auditWriter, actor, ct);
            }

            return Results.Ok(updated);
        })
        .WithSummary("Replace/sync the full member roster of a team")
        .Produces<TeamDto>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{idOrCode}/members", async (
            HttpContext ctx,
            string idOrCode,
            [FromBody] TeamMemberInput request,
            SqlConnectionFactory db,
            IOutputCacheStore outputCacheStore,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            CancellationToken ct) =>
        {
            var lookupParams = new DynamicParameters();
            if (!TryBuildLookupPredicate(idOrCode, "t.", lookupParams, out var lookupWhere))
            {
                return NotFoundTeam(idOrCode);
            }

            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
            var parsed = ValidateMembersInput([request], errors);
            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            var member = parsed[0];
            await using var conn = db.CreateWriteConnection();
            await conn.OpenAsync(ct);

            var existing = await FetchSingleTeamAsync(conn, lookupWhere, lookupParams, includeMembers: true, ct);
            if (existing is null)
            {
                return NotFoundTeam(idOrCode);
            }

            var missing = await FindMissingUserIdsAsync(conn, [member.UserId], ct);
            if (missing.Count > 0)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["userId"] = [$"User ID {member.UserId} was not found."]
                });
            }

            var actor = await AuditRequestContext.ResolveActorAsync(ctx, null, userCache, ct);
            var modifiedBy = AuditWriter.Truncate(actor.ActorEmail ?? actor.ActorName ?? "system", 100);
            var oldSummary = FormatMembersSummary(existing.Members);

            const string upsertSql = """
                UPDATE dbo.TeamMembers
                SET RoleInTeam = @RoleInTeam, IsActive = 1, RemovedDate = NULL
                WHERE TeamId = @TeamId AND UserId = @UserId;

                IF @@ROWCOUNT = 0
                BEGIN
                    INSERT INTO dbo.TeamMembers (TeamId, UserId, RoleInTeam, IsActive, JoinedDate)
                    VALUES (@TeamId, @UserId, @RoleInTeam, 1, SYSUTCDATETIME());
                END;

                UPDATE dbo.Teams SET ModifiedBy = @ModifiedBy, ModifiedDate = SYSUTCDATETIME() WHERE Id = @TeamId;
                """;

            try
            {
                await conn.ExecuteAsync(new CommandDefinition(
                    upsertSql,
                    new { TeamId = existing.Id, member.UserId, member.RoleInTeam, ModifiedBy = modifiedBy },
                    commandTimeout: db.CommandTimeoutSeconds,
                    cancellationToken: ct));
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627)
            {
                const string retryUpdateSql = """
                    UPDATE dbo.TeamMembers
                    SET RoleInTeam = @RoleInTeam, IsActive = 1, RemovedDate = NULL
                    WHERE TeamId = @TeamId AND UserId = @UserId;

                    UPDATE dbo.Teams SET ModifiedBy = @ModifiedBy, ModifiedDate = SYSUTCDATETIME() WHERE Id = @TeamId;
                    """;

                await conn.ExecuteAsync(new CommandDefinition(
                    retryUpdateSql,
                    new { TeamId = existing.Id, member.UserId, member.RoleInTeam, ModifiedBy = modifiedBy },
                    commandTimeout: db.CommandTimeoutSeconds,
                    cancellationToken: ct));
            }

            var updatedParams = new DynamicParameters();
            updatedParams.Add("LookupId", existing.Id, DbType.Int32);
            var updated = (await FetchSingleTeamAsync(conn, "t.Id = @LookupId", updatedParams, includeMembers: true, ct))!;

            var newSummary = FormatMembersSummary(updated.Members);
            await EvictCachesAsync(outputCacheStore, ct);
            if (!string.Equals(oldSummary, newSummary, StringComparison.Ordinal))
            {
                await WriteMembersAuditAsync(ctx, updated, oldSummary, newSummary, auditWriter, actor, ct);
            }

            return Results.Ok(updated);
        })
        .WithSummary("Add or update a single team member")
        .Produces<TeamDto>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapDelete("/{idOrCode}/members/{userId:int}", async (
            HttpContext ctx,
            string idOrCode,
            int userId,
            SqlConnectionFactory db,
            IOutputCacheStore outputCacheStore,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            CancellationToken ct) =>
        {
            var lookupParams = new DynamicParameters();
            if (!TryBuildLookupPredicate(idOrCode, "t.", lookupParams, out var lookupWhere))
            {
                return NotFoundTeam(idOrCode);
            }

            await using var conn = db.CreateWriteConnection();
            await conn.OpenAsync(ct);

            var existing = await FetchSingleTeamAsync(conn, lookupWhere, lookupParams, includeMembers: true, ct);
            if (existing is null)
            {
                return NotFoundTeam(idOrCode);
            }

            var affected = await conn.ExecuteAsync(new CommandDefinition(
                "UPDATE dbo.TeamMembers SET IsActive = 0, RemovedDate = SYSUTCDATETIME() WHERE TeamId = @TeamId AND UserId = @UserId AND IsActive = 1;",
                new { TeamId = existing.Id, UserId = userId },
                commandTimeout: db.CommandTimeoutSeconds,
                cancellationToken: ct));

            if (affected == 0)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status404NotFound,
                    title: "Team member not found",
                    detail: $"User {userId} is not an active member of team '{existing.Code}'.");
            }

            var actor = await AuditRequestContext.ResolveActorAsync(ctx, null, userCache, ct);
            var modifiedBy = AuditWriter.Truncate(actor.ActorEmail ?? actor.ActorName ?? "system", 100);
            await conn.ExecuteAsync(new CommandDefinition(
                "UPDATE dbo.Teams SET ModifiedBy = @ModifiedBy, ModifiedDate = SYSUTCDATETIME() WHERE Id = @TeamId;",
                new { TeamId = existing.Id, ModifiedBy = modifiedBy },
                commandTimeout: db.CommandTimeoutSeconds,
                cancellationToken: ct));

            var updatedParams = new DynamicParameters();
            updatedParams.Add("LookupId", existing.Id, DbType.Int32);
            var updated = (await FetchSingleTeamAsync(conn, "t.Id = @LookupId", updatedParams, includeMembers: true, ct))!;

            var oldSummary = FormatMembersSummary(existing.Members);
            var newSummary = FormatMembersSummary(updated.Members);
            await EvictCachesAsync(outputCacheStore, ct);
            await WriteMembersAuditAsync(ctx, updated, oldSummary, newSummary, auditWriter, actor, ct);

            return Results.Ok(updated);
        })
        .WithSummary("Remove (deactivate) a member from a team")
        .Produces<TeamDto>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status404NotFound);
    }

    internal static async Task<Dictionary<int, List<TeamMemberDto>>> FetchMembersByTeamIdsAsync(
        SqlConnection conn,
        IReadOnlyCollection<int> teamIds,
        CancellationToken ct)
    {
        var result = new Dictionary<int, List<TeamMemberDto>>();
        if (teamIds.Count == 0)
        {
            return result;
        }

        var distinctIds = teamIds.Distinct().ToList();
        var parameters = new DynamicParameters();
        var placeholders = new string[distinctIds.Count];
        for (var i = 0; i < distinctIds.Count; i++)
        {
            var pName = $"Tid{i}";
            placeholders[i] = $"@{pName}";
            parameters.Add(pName, distinctIds[i], DbType.Int32);
        }

        var sql = $"""
            SELECT
                tm.TeamId AS TeamId,
                tm.UserId AS UserId,
                COALESCE(NULLIF(LTRIM(RTRIM(CONCAT(COALESCE(u.fname, N''), N' ', COALESCE(u.lname, N'')))), N''), u.username, u.email, CAST(tm.UserId AS nvarchar(20))) AS FullName,
                u.username AS Username,
                u.email AS Email,
                al.Name AS AccessLevelName,
                tm.RoleInTeam AS RoleInTeam,
                tm.IsActive AS IsActive,
                tm.JoinedDate AS JoinedDate
            FROM dbo.TeamMembers tm
            INNER JOIN dbo.[User] u ON tm.UserId = u.id
            LEFT JOIN dbo.accesslevel al ON u.accesslevel_id = al.Id
            WHERE tm.TeamId IN ({string.Join(", ", placeholders)})
              AND tm.IsActive = 1
            ORDER BY
                CASE tm.RoleInTeam WHEN N'LEAD' THEN 0 WHEN N'MEMBER' THEN 1 ELSE 2 END,
                u.fname ASC,
                u.lname ASC;
            """;

        var rows = await conn.QueryAsync<TeamMemberRow>(
            new CommandDefinition(sql, parameters, commandTimeout: 30, cancellationToken: ct));

        foreach (var row in rows)
        {
            if (!result.TryGetValue(row.TeamId, out var list))
            {
                list = [];
                result[row.TeamId] = list;
            }

            list.Add(new TeamMemberDto
            {
                UserId = row.UserId,
                FullName = row.FullName,
                Username = row.Username,
                Email = row.Email,
                AccessLevelName = row.AccessLevelName,
                RoleInTeam = row.RoleInTeam,
                IsActive = row.IsActive,
                JoinedDate = row.JoinedDate
            });
        }

        return result;
    }

    internal static async Task<List<int>> FindMissingUserIdsAsync(
        SqlConnection conn,
        IEnumerable<int> userIds,
        CancellationToken ct)
    {
        var distinct = userIds.Distinct().ToList();
        if (distinct.Count == 0)
        {
            return [];
        }

        var parameters = new DynamicParameters();
        var placeholders = new string[distinct.Count];
        for (var i = 0; i < distinct.Count; i++)
        {
            var pName = $"Uid{i}";
            placeholders[i] = $"@{pName}";
            parameters.Add(pName, distinct[i], DbType.Int32);
        }

        var sql = $"SELECT id FROM dbo.[User] WHERE id IN ({string.Join(", ", placeholders)});";
        var found = new HashSet<int>(await conn.QueryAsync<int>(
            new CommandDefinition(sql, parameters, commandTimeout: 15, cancellationToken: ct)));

        return distinct.Where(id => !found.Contains(id)).ToList();
    }

    private static (SqlFilterBuilder Filter, IResult? Error) BuildFilter(
        string? teamType,
        string? teamTypes,
        bool? isActive,
        int? leaderUserId,
        int? memberUserId,
        string? search)
    {
        var filter = new SqlFilterBuilder();

        if (!string.IsNullOrWhiteSpace(teamType))
        {
            filter.AddEquals("t.TeamType", "TeamType", teamType.Trim().Replace(' ', '_').ToUpperInvariant());
        }

        if (!string.IsNullOrWhiteSpace(teamTypes))
        {
            var parsed = teamTypes
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => s.Replace(' ', '_').ToUpperInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (parsed.Count > MaxTeamTypesFilterCount)
            {
                return (filter, Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["teamTypes"] = [$"A maximum of {MaxTeamTypesFilterCount} team types may be filtered in one request."]
                }));
            }

            filter.AddIn("t.TeamType", "TeamTypeIn", parsed);
        }

        filter.AddEqualsBool("t.IsActive", "IsActive", isActive);
        filter.AddEqualsInt("t.LeaderUserId", "LeaderUserId", leaderUserId);

        if (memberUserId.HasValue)
        {
            filter.Parameters.Add("MemberUserId", memberUserId.Value, DbType.Int32);
            filter.AddRawCondition(
                "EXISTS (SELECT 1 FROM dbo.TeamMembers tmFilter WHERE tmFilter.TeamId = t.Id AND tmFilter.UserId = @MemberUserId AND tmFilter.IsActive = 1)");
        }

        filter.AddSearch(search, "t.Code", "t.Name", "t.TeamType", "t.Email", "u.fname", "u.lname");
        return (filter, null);
    }

    private static async Task<IResult> ExecutePagedAsync(
        HttpContext ctx,
        SqlConnectionFactory db,
        SqlFilterBuilder filter,
        PaginationParams paging,
        bool includeMembers,
        CancellationToken ct)
    {
        var orderCols = ResolveItemOrderColumns(paging, excludeColumnSql: null);
        var whereSql = filter.BuildWhere();

        filter.Parameters.Add("Offset", paging.Offset, DbType.Int32);
        filter.Parameters.Add("PageSize", paging.PageSize, DbType.Int32);

        var sql = $"""
            SELECT COUNT(*)
            {TeamFromAndJoinsSql}
            {whereSql};

            SELECT {TeamSelectColumnsSql}
            {TeamFromAndJoinsSql}
            {whereSql}
            ORDER BY {orderCols}
            OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY;
            """;

        await using var conn = db.CreateConnection();
        await conn.OpenAsync(ct);

        using var multi = await conn.QueryMultipleAsync(
            new CommandDefinition(sql, filter.Parameters, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

        var totalCount = await multi.ReadSingleAsync<int>();
        var items = (await multi.ReadAsync<TeamDto>()).AsList();

        if (includeMembers && items.Count > 0)
        {
            var membersMap = await FetchMembersByTeamIdsAsync(conn, items.Select(i => i.Id).ToList(), ct);
            foreach (var item in items)
            {
                item.Members = membersMap.TryGetValue(item.Id, out var list) ? list : [];
            }
        }

        ctx.Response.Headers["X-Total-Count"] = totalCount.ToString();
        return Results.Ok(PagedResult<TeamDto>.Create(items, paging.PageNumber, paging.PageSize, totalCount));
    }

    private static async Task<IResult> ExecuteGroupedAsync(
        HttpContext ctx,
        SqlConnectionFactory db,
        string groupBy,
        bool includeItems,
        bool includeMembers,
        string? groupSortDir,
        SqlFilterBuilder filter,
        PaginationParams paging,
        CancellationToken ct)
    {
        if (!GroupByAllowlist.TryGetValue(groupBy.Trim(), out var spec))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["groupBy"] = ["Invalid groupBy modifier. Allowed values: teamType, isActive, color."]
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
                    SUM(CASE WHEN t.IsActive = 1 THEN 1 ELSE 0 END) AS ActiveCount,
                    SUM(CASE WHEN t.IsActive = 0 THEN 1 ELSE 0 END) AS InactiveCount
                {TeamFromAndJoinsSql}
                {whereSql}
                GROUP BY {spec.ColumnSql}
                ORDER BY {spec.ColumnSql} {groupDir};
                """;

            var rows = (await conn.QueryAsync<GroupAggregateRow>(
                new CommandDefinition(aggSql, filter.Parameters, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

            var groups = new List<TeamGroupDto>(rows.Count);
            var total = 0;
            foreach (var r in rows)
            {
                total += r.Count;
                groups.Add(new TeamGroupDto(r.Key, r.Count, r.ActiveCount, r.InactiveCount, Items: null));
            }

            ctx.Response.Headers["X-Total-Count"] = total.ToString();
            return Results.Ok(new GroupedTeamsResponse(spec.CanonicalName, total, groups.Count, groups));
        }

        var itemOrderCols = ResolveItemOrderColumns(paging, spec.ColumnSql);
        var itemsSql = $"""
            SELECT {TeamSelectColumnsSql}
            {TeamFromAndJoinsSql}
            {whereSql}
            ORDER BY {spec.ColumnSql} {groupDir}, {itemOrderCols};
            """;

        var items = (await conn.QueryAsync<TeamDto>(
            new CommandDefinition(itemsSql, filter.Parameters, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

        if (includeMembers && items.Count > 0)
        {
            var membersMap = await FetchMembersByTeamIdsAsync(conn, items.Select(i => i.Id).ToList(), ct);
            foreach (var item in items)
            {
                item.Members = membersMap.TryGetValue(item.Id, out var list) ? list : [];
            }
        }

        var accumulators = new List<GroupAccumulator>();
        var keyedMap = new Dictionary<string, GroupAccumulator>(StringComparer.OrdinalIgnoreCase);
        GroupAccumulator? nullGroup = null;

        foreach (var item in items)
        {
            var key = spec.KeySelector(item);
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

            acc.Add(item);
        }

        var resultGroups = accumulators.Select(static a => a.ToDto()).ToList();
        ctx.Response.Headers["X-Total-Count"] = items.Count.ToString();
        return Results.Ok(new GroupedTeamsResponse(spec.CanonicalName, items.Count, resultGroups.Count, resultGroups));
    }

    private static async Task<TeamDto?> FetchSingleTeamAsync(
        SqlConnection conn,
        string whereClause,
        DynamicParameters parameters,
        bool includeMembers,
        CancellationToken ct)
    {
        var sql = $"""
            SELECT TOP 1 {TeamSelectColumnsSql}
            {TeamFromAndJoinsSql}
            WHERE {whereClause};
            """;

        var team = await conn.QueryFirstOrDefaultAsync<TeamDto>(
            new CommandDefinition(sql, parameters, commandTimeout: 30, cancellationToken: ct));

        if (team is null)
        {
            return null;
        }

        if (includeMembers)
        {
            var membersMap = await FetchMembersByTeamIdsAsync(conn, [team.Id], ct);
            team.Members = membersMap.TryGetValue(team.Id, out var list) ? list : [];
        }

        return team;
    }

    private static string ResolveItemOrderColumns(PaginationParams paging, string? excludeColumnSql)
    {
        var effectiveDir = string.IsNullOrWhiteSpace(paging.SortDir) ? "asc" : paging.SortDir;
        var resolved = OrderByHelper.Resolve(
            paging.SortBy,
            effectiveDir,
            SortAllowlist,
            "ORDER BY t.Id ASC",
            tieBreakerColumnSql: "t.Id");

        var cols = resolved["ORDER BY ".Length..];
        if (string.IsNullOrWhiteSpace(excludeColumnSql))
        {
            return cols;
        }

        var parts = cols
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(part => !part.StartsWith(excludeColumnSql + " ", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        return parts.Length > 0 ? string.Join(", ", parts) : "t.Id ASC";
    }

    private static bool TryBuildLookupPredicate(
        string idOrCode,
        string aliasPrefix,
        DynamicParameters parameters,
        out string lookupWhere)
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
            lookupWhere = $"{aliasPrefix}Id = @LookupId";
            return true;
        }

        parameters.Add("LookupCode", trimmed, DbType.String, size: 50);
        lookupWhere = $"{aliasPrefix}Code = @LookupCode";
        return true;
    }

    private static string NormalizeTeamType(string? rawType, bool defaultIfEmpty, Dictionary<string, string[]> errors)
    {
        if (string.IsNullOrWhiteSpace(rawType))
        {
            if (defaultIfEmpty)
            {
                return "FIELD_TECH";
            }

            errors["teamType"] = ["TeamType is required."];
            return string.Empty;
        }

        var normalized = rawType.Trim().Replace(' ', '_').ToUpperInvariant();
        if (!TeamTypeRegex().IsMatch(normalized))
        {
            errors["teamType"] = ["TeamType must be 1–50 characters of letters, digits, underscores, or hyphens."];
        }

        return normalized;
    }

    private static List<(int UserId, string RoleInTeam)> ValidateMembersInput(
        IReadOnlyList<TeamMemberInput>? inputs,
        Dictionary<string, string[]> errors)
    {
        var result = new List<(int UserId, string RoleInTeam)>();
        if (inputs is null || inputs.Count == 0)
        {
            return result;
        }

        if (inputs.Count > MaxTeamMembers)
        {
            errors["members"] = [$"A team cannot have more than {MaxTeamMembers} members."];
            return result;
        }

        var seen = new HashSet<int>();
        foreach (var item in inputs)
        {
            if (item.UserId <= 0)
            {
                errors["members"] = ["Each team member must have a valid positive userId."];
                return result;
            }

            var role = string.IsNullOrWhiteSpace(item.RoleInTeam)
                ? "MEMBER"
                : item.RoleInTeam.Trim().ToUpperInvariant();

            if (!AllowedRoles.Contains(role))
            {
                errors["members"] = ["Invalid roleInTeam. Allowed values: LEAD, MEMBER, HELPER."];
                return result;
            }

            if (seen.Add(item.UserId))
            {
                result.Add((item.UserId, role));
            }
        }

        return result;
    }

    private static string GenerateTeamCode(string name)
    {
        var sb = new StringBuilder("TEAM_");
        var lastUnderscore = true;
        foreach (var ch in name.Trim().ToUpperInvariant())
        {
            if ((ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9'))
            {
                sb.Append(ch);
                lastUnderscore = false;
            }
            else if (!lastUnderscore)
            {
                sb.Append('_');
                lastUnderscore = true;
            }
        }

        var code = sb.ToString().TrimEnd('_');
        if (code.Length <= 5)
        {
            code = "TEAM_ITEM";
        }

        if (code.Length > 50)
        {
            code = code[..50].TrimEnd('_');
        }

        return code;
    }

    private static string AppendRandomSuffix(string baseCode)
    {
        var prefix = baseCode.Length > 45 ? baseCode[..45].TrimEnd('_') : baseCode;
        return $"{prefix}_{RandomNumberGenerator.GetHexString(4)}";
    }

    private static async Task EvictCachesAsync(IOutputCacheStore outputCacheStore, CancellationToken ct)
    {
        await outputCacheStore.EvictByTagAsync(TeamsCacheTag, ct);
        await outputCacheStore.EvictByTagAsync(AssignmentsEndpoints.AssignmentsCacheTag, ct);
    }

    private static Dictionary<string, object?> ToAuditSnapshot(TeamDto team) =>
        new(StringComparer.Ordinal)
        {
            ["code"] = team.Code,
            ["name"] = team.Name,
            ["teamType"] = team.TeamType,
            ["description"] = team.Description,
            ["email"] = team.Email,
            ["leaderUserId"] = team.LeaderUserId,
            ["color"] = team.Color,
            ["isActive"] = team.IsActive,
            ["members"] = team.Members is null ? null : FormatMembersSummary(team.Members)
        };

    private static string FormatMembersSummary(IReadOnlyList<TeamMemberDto>? members)
    {
        if (members is null || members.Count == 0)
        {
            return string.Empty;
        }

        return string.Join(
            ", ",
            members.OrderBy(m => m.UserId).Select(m => $"{m.FullName} (#{m.UserId}:{m.RoleInTeam})"));
    }

    private static async Task WriteTeamAuditAsync(
        HttpContext ctx,
        string action,
        TeamDto team,
        IReadOnlyDictionary<string, object?>? beforeSnapshot,
        IReadOnlyDictionary<string, object?> afterSnapshot,
        AuditWriter auditWriter,
        ResolvedAuditActor actor,
        CancellationToken ct)
    {
        var diff = AuditWriter.BuildChangesJson(beforeSnapshot, afterSnapshot, action);
        if (string.Equals(action, "UPDATE", StringComparison.Ordinal) && diff.ChangedFieldNames.Count == 0)
        {
            return;
        }

        await auditWriter.WriteDirectAsync(
            new AuditLogInsert(
                EntityName: "Teams",
                RecordId: team.Id.ToString(CultureInfo.InvariantCulture),
                RecordKey: team.Code,
                SecondaryKey: team.Email,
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

    private static async Task WriteMembersAuditAsync(
        HttpContext ctx,
        TeamDto team,
        string oldSummary,
        string newSummary,
        AuditWriter auditWriter,
        ResolvedAuditActor actor,
        CancellationToken ct)
    {
        var before = new Dictionary<string, object?>(StringComparer.Ordinal) { ["members"] = oldSummary };
        var after = new Dictionary<string, object?>(StringComparer.Ordinal) { ["members"] = newSummary };
        var diff = AuditWriter.BuildChangesJson(before, after, "UPDATE");
        if (diff.ChangedFieldNames.Count == 0)
        {
            return;
        }

        await auditWriter.WriteDirectAsync(
            new AuditLogInsert(
                EntityName: "Teams",
                RecordId: team.Id.ToString(CultureInfo.InvariantCulture),
                RecordKey: team.Code,
                SecondaryKey: team.Email,
                Action: "UPDATE",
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

    private static IResult NotFoundTeam(string idOrCode) => Results.Problem(
        statusCode: StatusCodes.Status404NotFound,
        title: "Team not found",
        detail: $"Team '{idOrCode.Trim()}' was not found.");

    private static IResult DuplicateCodeConflict(string code) => Results.Problem(
        statusCode: StatusCodes.Status409Conflict,
        title: "Duplicate team code",
        detail: $"A team with code '{code}' already exists.");

    private sealed class TeamMemberRow
    {
        public int TeamId { get; set; }
        public int UserId { get; set; }
        public string FullName { get; set; } = string.Empty;
        public string? Username { get; set; }
        public string? Email { get; set; }
        public string? AccessLevelName { get; set; }
        public string RoleInTeam { get; set; } = "MEMBER";
        public bool IsActive { get; set; }
        public DateTime JoinedDate { get; set; }
    }

    private sealed class GroupAggregateRow
    {
        public string? Key { get; set; }
        public int Count { get; set; }
        public int ActiveCount { get; set; }
        public int InactiveCount { get; set; }
    }

    private sealed class GroupAccumulator(string? key)
    {
        private int _activeCount;
        private int _inactiveCount;
        private readonly List<TeamDto> _items = [];

        public void Add(TeamDto item)
        {
            _items.Add(item);
            if (item.IsActive)
            {
                _activeCount++;
            }
            else
            {
                _inactiveCount++;
            }
        }

        public TeamGroupDto ToDto() => new(key, _items.Count, _activeCount, _inactiveCount, _items);
    }
}
