using System.Data;
using System.Globalization;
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

public static class AssignmentsEndpoints
{
    public const string AssignmentsCacheTag = "assignments";
    private const int MaxAssigneesPerWorkItem = 20;

    private static readonly string[] TerminalStatuses =
    [
        "Completed", "Activated", "Cancelled", "Done", "Resolved", "Closed", "Failed"
    ];

    public static void MapAssignmentsEndpoints(this IEndpointRouteBuilder app)
    {
        var assignGroup = app.MapGroup("/api/v2/Assignments").WithTags("Assignments v2");

        assignGroup.MapGet("/options", async (
            SqlConnectionFactory db,
            [FromQuery] string? teamType,
            [FromQuery] string? search,
            [FromQuery] bool? includeInactive,
            CancellationToken ct) =>
        {
            var onlyActive = !(includeInactive ?? false);

            var teamFilter = new SqlFilterBuilder();
            if (onlyActive)
            {
                teamFilter.AddEqualsBool("t.IsActive", "TeamIsActive", true);
            }

            if (!string.IsNullOrWhiteSpace(teamType))
            {
                teamFilter.AddEquals("t.TeamType", "TeamType", teamType.Trim().Replace(' ', '_').ToUpperInvariant());
            }

            teamFilter.AddSearch(search, "t.Code", "t.Name", "t.Email");

            var userFilter = new SqlFilterBuilder();
            if (onlyActive)
            {
                userFilter.AddEqualsBool("u.active", "UserIsActive", true);
            }

            userFilter.AddSearch(search, "u.fname", "u.lname", "u.username", "u.email");

            var teamsSql = $"""
                SELECT
                    t.Id AS Id,
                    t.Code AS Code,
                    t.Name AS Name,
                    t.TeamType AS TeamType,
                    t.Description AS Description,
                    t.Email AS Email,
                    t.LeaderUserId AS LeaderUserId,
                    NULLIF(LTRIM(RTRIM(CONCAT(COALESCE(lu.fname, N''), N' ', COALESCE(lu.lname, N'')))), N'') AS LeaderName,
                    lu.email AS LeaderEmail,
                    t.Color AS Color,
                    t.IsActive AS IsActive,
                    ISNULL(mc.MemberCount, 0) AS MemberCount,
                    t.CreatedBy AS CreatedBy,
                    t.CreatedDate AS CreatedDate,
                    t.ModifiedBy AS ModifiedBy,
                    t.ModifiedDate AS ModifiedDate
                FROM dbo.Teams t
                LEFT JOIN dbo.[User] lu ON t.LeaderUserId = lu.id
                LEFT JOIN (
                    SELECT TeamId, COUNT(*) AS MemberCount
                    FROM dbo.TeamMembers
                    WHERE IsActive = 1
                    GROUP BY TeamId
                ) mc ON mc.TeamId = t.Id
                {teamFilter.BuildWhere()}
                ORDER BY t.TeamType ASC, t.Name ASC, t.Id ASC;
                """;

            var usersSql = $"""
                SELECT
                    u.id AS Id,
                    COALESCE(NULLIF(LTRIM(RTRIM(CONCAT(COALESCE(u.fname, N''), N' ', COALESCE(u.lname, N'')))), N''), u.username, u.email, CAST(u.id AS nvarchar(20))) AS FullName,
                    u.username AS Username,
                    u.email AS Email,
                    u.accesslevel_id AS AccessLevelId,
                    al.Name AS AccessLevelName
                FROM dbo.[User] u
                LEFT JOIN dbo.accesslevel al ON u.accesslevel_id = al.Id
                {userFilter.BuildWhere()}
                ORDER BY u.fname ASC, u.lname ASC, u.id ASC;
                """;

            const string membershipsSql = """
                SELECT
                    tm.UserId AS UserId,
                    t.Id AS TeamId,
                    t.Code AS Code,
                    t.Name AS Name,
                    t.TeamType AS TeamType,
                    t.Color AS Color,
                    tm.RoleInTeam AS RoleInTeam
                FROM dbo.TeamMembers tm
                INNER JOIN dbo.Teams t ON tm.TeamId = t.Id
                WHERE tm.IsActive = 1 AND t.IsActive = 1
                ORDER BY t.Name ASC;
                """;

            await using var conn = db.CreateConnection();
            await conn.OpenAsync(ct);

            var teams = (await conn.QueryAsync<TeamDto>(
                new CommandDefinition(teamsSql, teamFilter.Parameters, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

            if (teams.Count > 0)
            {
                var membersMap = await TeamsEndpoints.FetchMembersByTeamIdsAsync(conn, teams.Select(t => t.Id).ToList(), ct);
                foreach (var team in teams)
                {
                    team.Members = membersMap.TryGetValue(team.Id, out var list) ? list : [];
                }
            }

            var users = (await conn.QueryAsync<AssignableUserDto>(
                new CommandDefinition(usersSql, userFilter.Parameters, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

            var badgeRows = await conn.QueryAsync<UserTeamMembershipRow>(
                new CommandDefinition(membershipsSql, commandTimeout: 15, cancellationToken: ct));

            var badgesByUser = new Dictionary<int, List<UserTeamBadgeDto>>();
            foreach (var b in badgeRows)
            {
                if (!badgesByUser.TryGetValue(b.UserId, out var list))
                {
                    list = [];
                    badgesByUser[b.UserId] = list;
                }

                list.Add(new UserTeamBadgeDto(b.TeamId, b.Code, b.Name, b.TeamType, b.Color, b.RoleInTeam));
            }

            foreach (var user in users)
            {
                user.Teams = badgesByUser.TryGetValue(user.Id, out var list) ? list : [];
            }

            return Results.Ok(new AssignmentOptionsResponse(teams, users));
        })
        .CacheOutput("AssignmentsList")
        .WithSummary("Fetch assignable teams (with members) and active users for JO/SO picker")
        .Produces<AssignmentOptionsResponse>(StatusCodes.Status200OK);

        assignGroup.MapGet("/my-work", async (
            HttpContext ctx,
            SqlConnectionFactory db,
            [FromQuery] int? userId,
            [FromQuery] string? email,
            [FromQuery] int? teamId,
            [FromQuery] string? entityType,
            [FromQuery] bool? onlyOpen,
            CancellationToken ct) =>
        {
            if (!userId.HasValue && string.IsNullOrWhiteSpace(email) && !teamId.HasValue)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["target"] = ["Provide at least one of userId, email, or teamId."]
                });
            }

            string? normalizedEntityType = null;
            if (!string.IsNullOrWhiteSpace(entityType))
            {
                normalizedEntityType = entityType.Trim().ToUpperInvariant() switch
                {
                    "JOB_ORDER" or "JOBORDER" or "JOBORDERS" or "JO" => "JOB_ORDER",
                    "SERVICE_ORDER" or "SERVICEORDER" or "SERVICEORDERS" or "SO" => "SERVICE_ORDER",
                    _ => "INVALID"
                };

                if (normalizedEntityType == "INVALID")
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["entityType"] = ["Invalid entityType. Allowed values: JOB_ORDER, SERVICE_ORDER."]
                    });
                }
            }

            var paging = PaginationParams.FromQuery(ctx.Request.Query);
            var openOnly = onlyOpen ?? true;

            await using var conn = db.CreateConnection();
            await conn.OpenAsync(ct);

            var resolvedUserId = userId;
            var resolvedEmail = string.IsNullOrWhiteSpace(email) ? null : email.Trim();

            if (resolvedUserId.HasValue && resolvedEmail is null)
            {
                resolvedEmail = await conn.QueryFirstOrDefaultAsync<string>(
                    new CommandDefinition("SELECT TOP 1 NULLIF(email, N'') FROM dbo.[User] WHERE id = @Id;", new { Id = resolvedUserId.Value }, commandTimeout: 10, cancellationToken: ct));
            }
            else if (!resolvedUserId.HasValue && resolvedEmail is not null)
            {
                resolvedUserId = await conn.QueryFirstOrDefaultAsync<int?>(
                    new CommandDefinition("SELECT TOP 1 id FROM dbo.[User] WHERE email = @Email;", new { Email = resolvedEmail }, commandTimeout: 10, cancellationToken: ct));
            }

            string? resolvedTeamEmail = null;
            if (teamId.HasValue)
            {
                resolvedTeamEmail = await conn.QueryFirstOrDefaultAsync<string>(
                    new CommandDefinition("SELECT TOP 1 NULLIF(Email, N'') FROM dbo.Teams WHERE Id = @Id;", new { Id = teamId.Value }, commandTimeout: 10, cancellationToken: ct));
            }

            var p = new DynamicParameters();
            p.Add("UserId", resolvedUserId, DbType.Int32);
            p.Add("UserEmail", resolvedEmail, DbType.String, size: 150);
            p.Add("TeamId", teamId, DbType.Int32);
            p.Add("TeamEmail", resolvedTeamEmail, DbType.String, size: 150);
            p.Add("Offset", paging.Offset, DbType.Int32);
            p.Add("PageSize", paging.PageSize, DbType.Int32);

            var includeJo = normalizedEntityType is null or "JOB_ORDER";
            var includeSo = normalizedEntityType is null or "SERVICE_ORDER";

            var joOpenClause = openOnly
                ? "AND ISNULL(jo.Status, N'') NOT IN (N'Completed', N'Activated', N'Cancelled', N'Done', N'Resolved', N'Closed', N'Failed')"
                : string.Empty;
            var soOpenClause = openOnly
                ? "AND ISNULL(so.SupportStatus, N'') NOT IN (N'Completed', N'Activated', N'Cancelled', N'Done', N'Resolved', N'Closed', N'Failed')"
                : string.Empty;

            var joTeamFilter = teamId.HasValue
                ? "(jo.AssignedTeamId = @TeamId OR EXISTS (SELECT 1 FROM dbo.WorkAssignments wa WHERE wa.EntityType = 'JOB_ORDER' AND wa.EntityId = jo.Id AND wa.IsActive = 1 AND wa.TeamId = @TeamId) OR (@TeamEmail IS NOT NULL AND jo.AssignedEmail = @TeamEmail))"
                : "1 = 1";
            var soTeamFilter = teamId.HasValue
                ? "(so.AssignedTeamId = @TeamId OR EXISTS (SELECT 1 FROM dbo.WorkAssignments wa WHERE wa.EntityType = 'SERVICE_ORDER' AND wa.EntityId = so.id AND wa.IsActive = 1 AND wa.TeamId = @TeamId) OR (@TeamEmail IS NOT NULL AND so.AssignedEmail = @TeamEmail))"
                : "1 = 1";

            var joUserFilter = (resolvedUserId.HasValue || resolvedEmail is not null)
                ? """
                  (
                      (@UserId IS NOT NULL AND EXISTS (
                          SELECT 1
                          FROM dbo.WorkAssignments wa
                          LEFT JOIN dbo.TeamMembers tm ON wa.AssigneeType = 'TEAM' AND wa.TeamId = tm.TeamId AND tm.IsActive = 1
                          WHERE wa.EntityType = 'JOB_ORDER'
                            AND wa.EntityId = jo.Id
                            AND wa.IsActive = 1
                            AND (wa.UserId = @UserId OR tm.UserId = @UserId)
                      ))
                      OR (@UserId IS NOT NULL AND EXISTS (
                          SELECT 1
                          FROM dbo.TeamMembers tm2
                          INNER JOIN dbo.Teams t2 ON tm2.TeamId = t2.Id
                          WHERE tm2.UserId = @UserId
                            AND tm2.IsActive = 1
                            AND t2.IsActive = 1
                            AND (jo.AssignedTeamId = t2.Id OR (t2.Email IS NOT NULL AND jo.AssignedEmail = t2.Email))
                      ))
                      OR (@UserEmail IS NOT NULL AND jo.AssignedEmail = @UserEmail)
                  )
                  """
                : "1 = 1";

            var soUserFilter = (resolvedUserId.HasValue || resolvedEmail is not null)
                ? """
                  (
                      (@UserId IS NOT NULL AND EXISTS (
                          SELECT 1
                          FROM dbo.WorkAssignments wa
                          LEFT JOIN dbo.TeamMembers tm ON wa.AssigneeType = 'TEAM' AND wa.TeamId = tm.TeamId AND tm.IsActive = 1
                          WHERE wa.EntityType = 'SERVICE_ORDER'
                            AND wa.EntityId = so.id
                            AND wa.IsActive = 1
                            AND (wa.UserId = @UserId OR tm.UserId = @UserId)
                      ))
                      OR (@UserId IS NOT NULL AND EXISTS (
                          SELECT 1
                          FROM dbo.TeamMembers tm2
                          INNER JOIN dbo.Teams t2 ON tm2.TeamId = t2.Id
                          WHERE tm2.UserId = @UserId
                            AND tm2.IsActive = 1
                            AND t2.IsActive = 1
                            AND (so.AssignedTeamId = t2.Id OR (t2.Email IS NOT NULL AND so.AssignedEmail = t2.Email))
                      ))
                      OR (@UserEmail IS NOT NULL AND so.AssignedEmail = @UserEmail)
                  )
                  """
                : "1 = 1";

            var joSelect = $"""
                SELECT
                    'JOB_ORDER' AS EntityType,
                    jo.Id AS EntityId,
                    COALESCE(NULLIF(jo.AccountNo, N''), jo.ApplicationId, CAST(jo.Id AS nvarchar(20))) AS ReferenceKey,
                    NULLIF(LTRIM(RTRIM(CONCAT(COALESCE(jo.FirstName, N''), N' ', COALESCE(jo.LastName, N'')))), N'') AS CustomerName,
                    jo.Status AS Status,
                    jo.OnsiteStatus AS SecondaryStatus,
                    jo.AssignedEmail AS AssignedEmail,
                    jo.AssignedTeamId AS AssignedTeamId,
                    jt.Name AS AssignedTeamName,
                    CASE
                        WHEN @UserId IS NOT NULL AND EXISTS (SELECT 1 FROM dbo.WorkAssignments wad WHERE wad.EntityType = 'JOB_ORDER' AND wad.EntityId = jo.Id AND wad.IsActive = 1 AND wad.UserId = @UserId) THEN 'DIRECT'
                        WHEN @UserId IS NOT NULL AND EXISTS (SELECT 1 FROM dbo.WorkAssignments wat INNER JOIN dbo.TeamMembers tmt ON wat.TeamId = tmt.TeamId AND tmt.IsActive = 1 WHERE wat.EntityType = 'JOB_ORDER' AND wat.EntityId = jo.Id AND wat.IsActive = 1 AND tmt.UserId = @UserId) THEN 'TEAM'
                        WHEN @TeamId IS NOT NULL AND (jo.AssignedTeamId = @TeamId OR EXISTS (SELECT 1 FROM dbo.WorkAssignments wat2 WHERE wat2.EntityType = 'JOB_ORDER' AND wat2.EntityId = jo.Id AND wat2.IsActive = 1 AND wat2.TeamId = @TeamId)) THEN 'TEAM'
                        ELSE 'LEGACY_EMAIL'
                    END AS AssignmentSource,
                    jo.createdDate AS CreatedDate,
                    jo.ModifiedDate AS ModifiedDate
                FROM dbo.JobOrder jo
                LEFT JOIN dbo.Teams jt ON jo.AssignedTeamId = jt.Id
                WHERE {joTeamFilter}
                  AND {joUserFilter}
                  {joOpenClause}
                """;

            var soSelect = $"""
                SELECT
                    'SERVICE_ORDER' AS EntityType,
                    so.id AS EntityId,
                    COALESCE(NULLIF(so.accountNumber, N''), CAST(so.id AS nvarchar(20))) AS ReferenceKey,
                    so.FullName AS CustomerName,
                    so.SupportStatus AS Status,
                    so.VisitStatus AS SecondaryStatus,
                    so.AssignedEmail AS AssignedEmail,
                    so.AssignedTeamId AS AssignedTeamId,
                    st.Name AS AssignedTeamName,
                    CASE
                        WHEN @UserId IS NOT NULL AND EXISTS (SELECT 1 FROM dbo.WorkAssignments wad WHERE wad.EntityType = 'SERVICE_ORDER' AND wad.EntityId = so.id AND wad.IsActive = 1 AND wad.UserId = @UserId) THEN 'DIRECT'
                        WHEN @UserId IS NOT NULL AND EXISTS (SELECT 1 FROM dbo.WorkAssignments wat INNER JOIN dbo.TeamMembers tmt ON wat.TeamId = tmt.TeamId AND tmt.IsActive = 1 WHERE wat.EntityType = 'SERVICE_ORDER' AND wat.EntityId = so.id AND wat.IsActive = 1 AND tmt.UserId = @UserId) THEN 'TEAM'
                        WHEN @TeamId IS NOT NULL AND (so.AssignedTeamId = @TeamId OR EXISTS (SELECT 1 FROM dbo.WorkAssignments wat2 WHERE wat2.EntityType = 'SERVICE_ORDER' AND wat2.EntityId = so.id AND wat2.IsActive = 1 AND wat2.TeamId = @TeamId)) THEN 'TEAM'
                        ELSE 'LEGACY_EMAIL'
                    END AS AssignmentSource,
                    so.createdDate AS CreatedDate,
                    so.ModifiedDate AS ModifiedDate
                FROM dbo.ServiceOrders so
                LEFT JOIN dbo.Teams st ON so.AssignedTeamId = st.Id
                WHERE {soTeamFilter}
                  AND {soUserFilter}
                  {soOpenClause}
                """;

            var unionBody = (includeJo, includeSo) switch
            {
                (true, true) => $"{joSelect}\nUNION ALL\n{soSelect}",
                (true, false) => joSelect,
                _ => soSelect
            };

            var sql = $"""
                DECLARE @Work TABLE (
                    EntityType varchar(20) NOT NULL,
                    EntityId int NOT NULL,
                    ReferenceKey nvarchar(100) NULL,
                    CustomerName nvarchar(300) NULL,
                    Status nvarchar(100) NULL,
                    SecondaryStatus nvarchar(100) NULL,
                    AssignedEmail nvarchar(150) NULL,
                    AssignedTeamId int NULL,
                    AssignedTeamName nvarchar(150) NULL,
                    AssignmentSource varchar(20) NOT NULL,
                    CreatedDate datetime NULL,
                    ModifiedDate datetime NULL
                );

                INSERT INTO @Work
                {unionBody};

                SELECT COUNT(*) FROM @Work;
                SELECT
                    EntityType, EntityId, ReferenceKey, CustomerName, Status, SecondaryStatus,
                    AssignedEmail, AssignedTeamId, AssignedTeamName, AssignmentSource, CreatedDate, ModifiedDate
                FROM @Work
                ORDER BY COALESCE(ModifiedDate, CreatedDate) DESC, EntityId DESC
                OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY;
                """;

            using var multi = await conn.QueryMultipleAsync(
                new CommandDefinition(sql, p, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

            var totalCount = await multi.ReadSingleAsync<int>();
            var items = (await multi.ReadAsync<MyWorkItemDto>()).AsList();

            ctx.Response.Headers["X-Total-Count"] = totalCount.ToString();
            return Results.Ok(PagedResult<MyWorkItemDto>.Create(items, paging.PageNumber, paging.PageSize, totalCount));
        })
        .CacheOutput("AssignmentsList")
        .WithSummary("Fetch open/all Job Orders and Service Orders assigned to a user (direct or via team) or team")
        .Produces<PagedResult<MyWorkItemDto>>(StatusCodes.Status200OK)
        .ProducesValidationProblem();

        assignGroup.MapGet("/workload", async (
            SqlConnectionFactory db,
            CancellationToken ct) =>
        {
            await using var conn = db.CreateConnection();
            await conn.OpenAsync(ct);

            var terminalList = string.Join(", ", TerminalStatuses.Select(s => $"N'{s}'"));

            var sql = $"""
                SELECT Id, Code, Name, Email, Color
                FROM dbo.Teams
                WHERE IsActive = 1
                ORDER BY TeamType ASC, Name ASC;

                SELECT
                    u.id AS Id,
                    COALESCE(NULLIF(LTRIM(RTRIM(CONCAT(COALESCE(u.fname, N''), N' ', COALESCE(u.lname, N'')))), N''), u.username, u.email, CAST(u.id AS nvarchar(20))) AS Name,
                    u.email AS Email
                FROM dbo.[User] u
                WHERE u.active = 1
                ORDER BY u.fname ASC, u.lname ASC;

                SELECT TeamId, UserId
                FROM dbo.TeamMembers
                WHERE IsActive = 1;

                SELECT Id AS EntityId, AssignedEmail, AssignedTeamId
                FROM dbo.JobOrder
                WHERE ISNULL(Status, N'') NOT IN ({terminalList});

                SELECT id AS EntityId, AssignedEmail, AssignedTeamId
                FROM dbo.ServiceOrders
                WHERE ISNULL(SupportStatus, N'') NOT IN ({terminalList});

                SELECT EntityType, EntityId, AssigneeType, UserId, TeamId
                FROM dbo.WorkAssignments
                WHERE IsActive = 1;
                """;

            using var multi = await conn.QueryMultipleAsync(
                new CommandDefinition(sql, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

            var teams = (await multi.ReadAsync<WorkloadTeamMeta>()).AsList();
            var users = (await multi.ReadAsync<WorkloadUserMeta>()).AsList();
            var memberships = (await multi.ReadAsync<WorkloadMembershipMeta>()).AsList();
            var openJos = (await multi.ReadAsync<OpenWorkItemMeta>()).AsList();
            var openSos = (await multi.ReadAsync<OpenWorkItemMeta>()).AsList();
            var activeAssigns = (await multi.ReadAsync<ActiveAssignMeta>()).AsList();

            var membersByTeam = new Dictionary<int, List<int>>();
            foreach (var m in memberships)
            {
                if (!membersByTeam.TryGetValue(m.TeamId, out var list))
                {
                    list = [];
                    membersByTeam[m.TeamId] = list;
                }

                list.Add(m.UserId);
            }

            var teamsByEmail = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in teams)
            {
                if (!string.IsNullOrWhiteSpace(t.Email))
                {
                    var em = t.Email.Trim();
                    if (!teamsByEmail.TryGetValue(em, out var list))
                    {
                        list = [];
                        teamsByEmail[em] = list;
                    }

                    list.Add(t.Id);
                }
            }

            var usersByEmail = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var u in users)
            {
                if (!string.IsNullOrWhiteSpace(u.Email))
                {
                    usersByEmail.TryAdd(u.Email.Trim(), u.Id);
                }
            }

            var waByKey = new Dictionary<(string EntityType, int EntityId), List<ActiveAssignMeta>>();
            foreach (var wa in activeAssigns)
            {
                var key = (wa.EntityType, wa.EntityId);
                if (!waByKey.TryGetValue(key, out var list))
                {
                    list = [];
                    waByKey[key] = list;
                }

                list.Add(wa);
            }

            var teamJoSet = teams.ToDictionary(t => t.Id, _ => new HashSet<int>());
            var teamSoSet = teams.ToDictionary(t => t.Id, _ => new HashSet<int>());
            var userJoSet = users.ToDictionary(u => u.Id, _ => new HashSet<int>());
            var userSoSet = users.ToDictionary(u => u.Id, _ => new HashSet<int>());

            void TallyItems(
                string entityType,
                List<OpenWorkItemMeta> rows,
                Dictionary<int, HashSet<int>> tSet,
                Dictionary<int, HashSet<int>> uSet)
            {
                foreach (var row in rows)
                {
                    var matchedTeams = new HashSet<int>();
                    var matchedUsers = new HashSet<int>();

                    if (waByKey.TryGetValue((entityType, row.EntityId), out var assigns))
                    {
                        foreach (var a in assigns)
                        {
                            if (a.AssigneeType == "TEAM" && a.TeamId.HasValue)
                            {
                                matchedTeams.Add(a.TeamId.Value);
                            }
                            else if (a.AssigneeType == "USER" && a.UserId.HasValue)
                            {
                                matchedUsers.Add(a.UserId.Value);
                            }
                        }
                    }

                    if (row.AssignedTeamId.HasValue)
                    {
                        matchedTeams.Add(row.AssignedTeamId.Value);
                    }

                    if (!string.IsNullOrWhiteSpace(row.AssignedEmail))
                    {
                        var em = row.AssignedEmail.Trim();
                        if (teamsByEmail.TryGetValue(em, out var emailTeams))
                        {
                            foreach (var tid in emailTeams)
                            {
                                matchedTeams.Add(tid);
                            }
                        }

                        if (usersByEmail.TryGetValue(em, out var uid))
                        {
                            matchedUsers.Add(uid);
                        }
                    }

                    foreach (var tid in matchedTeams)
                    {
                        if (tSet.TryGetValue(tid, out var set))
                        {
                            set.Add(row.EntityId);
                        }

                        if (membersByTeam.TryGetValue(tid, out var mems))
                        {
                            foreach (var uid in mems)
                            {
                                matchedUsers.Add(uid);
                            }
                        }
                    }

                    foreach (var uid in matchedUsers)
                    {
                        if (uSet.TryGetValue(uid, out var set))
                        {
                            set.Add(row.EntityId);
                        }
                    }
                }
            }

            TallyItems("JOB_ORDER", openJos, teamJoSet, userJoSet);
            TallyItems("SERVICE_ORDER", openSos, teamSoSet, userSoSet);

            var byTeam = teams.Select(t =>
            {
                var joCnt = teamJoSet[t.Id].Count;
                var soCnt = teamSoSet[t.Id].Count;
                return new WorkloadSummaryRow
                {
                    Id = t.Id,
                    Code = t.Code,
                    Name = t.Name,
                    Email = t.Email,
                    Color = t.Color,
                    ActiveJobOrders = joCnt,
                    ActiveServiceOrders = soCnt,
                    TotalActive = joCnt + soCnt
                };
            }).ToList();

            var byUser = users.Select(u =>
            {
                var joCnt = userJoSet[u.Id].Count;
                var soCnt = userSoSet[u.Id].Count;
                return new WorkloadSummaryRow
                {
                    Id = u.Id,
                    Code = null,
                    Name = u.Name,
                    Email = u.Email,
                    Color = null,
                    ActiveJobOrders = joCnt,
                    ActiveServiceOrders = soCnt,
                    TotalActive = joCnt + soCnt
                };
            })
            .OrderByDescending(u => u.TotalActive)
            .ThenBy(u => u.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

            return Results.Ok(new WorkloadResponse(byTeam, byUser));
        })
        .CacheOutput("AssignmentsList")
        .WithSummary("Active Job Order & Service Order workload counts by team and by user")
        .Produces<WorkloadResponse>(StatusCodes.Status200OK);

        var joGroup = app.MapGroup("/api/v2/JobOrders").WithTags("JobOrders v2");
        joGroup.MapGet("/{id:int}/assignments", (
            int id,
            SqlConnectionFactory db,
            CancellationToken ct) =>
            GetEntityAssignmentsAsync("JOB_ORDER", id, db, ct))
            .CacheOutput("AssignmentsList")
            .WithSummary("Get active team and user assignees for a Job Order")
            .Produces<WorkAssignmentsResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound);

        joGroup.MapPut("/{id:int}/assignments", (
            HttpContext ctx,
            int id,
            [FromBody] UpdateWorkAssignmentsRequest request,
            SqlConnectionFactory db,
            IOutputCacheStore outputCacheStore,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            CancellationToken ct) =>
            UpdateEntityAssignmentsAsync(ctx, "JOB_ORDER", id, request, db, outputCacheStore, auditWriter, userCache, ct))
            .WithSummary("Assign a team, single user, or multiple assignees to a Job Order")
            .Produces<WorkAssignmentsResponse>(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        var soGroup = app.MapGroup("/api/v2/ServiceOrders").WithTags("ServiceOrders v2");
        soGroup.MapGet("/{id:int}/assignments", (
            int id,
            SqlConnectionFactory db,
            CancellationToken ct) =>
            GetEntityAssignmentsAsync("SERVICE_ORDER", id, db, ct))
            .CacheOutput("AssignmentsList")
            .WithSummary("Get active team and user assignees for a Service Order")
            .Produces<WorkAssignmentsResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound);

        soGroup.MapPut("/{id:int}/assignments", (
            HttpContext ctx,
            int id,
            [FromBody] UpdateWorkAssignmentsRequest request,
            SqlConnectionFactory db,
            IOutputCacheStore outputCacheStore,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            CancellationToken ct) =>
            UpdateEntityAssignmentsAsync(ctx, "SERVICE_ORDER", id, request, db, outputCacheStore, auditWriter, userCache, ct))
            .WithSummary("Assign a team, single user, or multiple assignees to a Service Order")
            .Produces<WorkAssignmentsResponse>(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> GetEntityAssignmentsAsync(
        string entityType,
        int entityId,
        SqlConnectionFactory db,
        CancellationToken ct)
    {
        await using var conn = db.CreateConnection();
        await conn.OpenAsync(ct);

        var entity = await FetchTargetEntityAsync(conn, entityType, entityId, tx: null, ct);
        if (entity is null)
        {
            return NotFoundTarget(entityType, entityId);
        }

        var assignees = await FetchActiveAssigneesAsync(conn, entityType, entityId, tx: null, ct);
        return Results.Ok(new WorkAssignmentsResponse(
            entityType,
            entityId,
            entity.AssignedEmail,
            entity.AssignedTeamId,
            assignees));
    }

    private static async Task<IResult> UpdateEntityAssignmentsAsync(
        HttpContext ctx,
        string entityType,
        int entityId,
        UpdateWorkAssignmentsRequest request,
        SqlConnectionFactory db,
        IOutputCacheStore outputCacheStore,
        AuditWriter auditWriter,
        AuditUserCache userCache,
        CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var normalized = ValidateAssignees(request.Assignees, errors);
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        await using var conn = db.CreateWriteConnection();
        await conn.OpenAsync(ct);

        var target = await FetchTargetEntityAsync(conn, entityType, entityId, tx: null, ct);
        if (target is null)
        {
            return NotFoundTarget(entityType, entityId);
        }

        var userIds = normalized.Where(a => a.Type == "USER").Select(a => a.Id).ToList();
        var teamIds = normalized.Where(a => a.Type == "TEAM").Select(a => a.Id).ToList();

        if (userIds.Count > 0)
        {
            var missingUsers = await TeamsEndpoints.FindMissingUserIdsAsync(conn, userIds, ct);
            if (missingUsers.Count > 0)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["assignees"] = [$"User ID(s) not found: {string.Join(", ", missingUsers)}."]
                });
            }
        }

        var teamInfos = new Dictionary<int, TeamSyncMeta>();
        if (teamIds.Count > 0)
        {
            var foundTeams = await FetchTeamSyncMetaAsync(conn, teamIds, ct);
            foreach (var t in foundTeams)
            {
                teamInfos[t.Id] = t;
            }

            var missingTeams = teamIds.Where(id => !teamInfos.ContainsKey(id)).ToList();
            if (missingTeams.Count > 0)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["assignees"] = [$"Team ID(s) not found: {string.Join(", ", missingTeams)}."]
                });
            }
        }

        var userEmails = userIds.Count > 0
            ? await FetchUserEmailsAsync(conn, userIds, ct)
            : new Dictionary<int, string?>();

        string? newAssignedEmail = null;
        int? newAssignedTeamId = null;

        var primary = normalized.FirstOrDefault(a => a.IsPrimary);
        if (primary is not null)
        {
            if (primary.Type == "TEAM")
            {
                var tMeta = teamInfos[primary.Id];
                newAssignedTeamId = tMeta.Id;
                newAssignedEmail = !string.IsNullOrWhiteSpace(tMeta.Email) ? tMeta.Email.Trim() : tMeta.LeaderEmail?.Trim();
            }
            else
            {
                newAssignedTeamId = null;
                userEmails.TryGetValue(primary.Id, out var uEmail);
                newAssignedEmail = string.IsNullOrWhiteSpace(uEmail) ? null : uEmail.Trim();
            }
        }

        var actor = await AuditRequestContext.ResolveActorAsync(ctx, null, userCache, ct);
        var actorDisplay = AuditWriter.Truncate(actor.ActorEmail ?? actor.ActorName ?? "system", 100);

        var oldAssignees = await FetchActiveAssigneesAsync(conn, entityType, entityId, tx: null, ct);
        var oldSummary = FormatAssigneesSummary(oldAssignees, target.AssignedEmail, target.AssignedTeamId);

        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            const string deactivateSql = """
                UPDATE dbo.WorkAssignments
                SET IsActive = 0, UnassignedBy = @Actor, UnassignedAtUtc = SYSUTCDATETIME()
                WHERE EntityType = @EntityType AND EntityId = @EntityId AND IsActive = 1;
                """;
            await conn.ExecuteAsync(new CommandDefinition(
                deactivateSql,
                new { EntityType = entityType, EntityId = entityId, Actor = actorDisplay },
                transaction: tx,
                commandTimeout: db.CommandTimeoutSeconds,
                cancellationToken: ct));

            const string insertWaSql = """
                INSERT INTO dbo.WorkAssignments (
                    EntityType, EntityId, AssigneeType, UserId, TeamId, IsPrimary, IsActive, AssignedBy, AssignedAtUtc
                )
                VALUES (
                    @EntityType, @EntityId, @AssigneeType, @UserId, @TeamId, @IsPrimary, 1, @AssignedBy, SYSUTCDATETIME()
                );
                """;

            foreach (var item in normalized)
            {
                await conn.ExecuteAsync(new CommandDefinition(
                    insertWaSql,
                    new
                    {
                        EntityType = entityType,
                        EntityId = entityId,
                        AssigneeType = item.Type,
                        UserId = item.Type == "USER" ? item.Id : (int?)null,
                        TeamId = item.Type == "TEAM" ? item.Id : (int?)null,
                        item.IsPrimary,
                        AssignedBy = actorDisplay
                    },
                    transaction: tx,
                    commandTimeout: db.CommandTimeoutSeconds,
                    cancellationToken: ct));
            }

            var manilaNow = ManilaTime.Now();
            if (entityType == "JOB_ORDER")
            {
                const string updateJoSql = """
                    UPDATE dbo.JobOrder
                    SET
                        AssignedEmail = @AssignedEmail,
                        AssignedTeamId = @AssignedTeamId,
                        ModifiedBy = @ModifiedBy,
                        ModifiedDate = @ManilaNow
                    WHERE Id = @EntityId;
                    """;
                var up = new DynamicParameters();
                up.Add("EntityId", entityId, DbType.Int32);
                up.Add("AssignedEmail", newAssignedEmail, DbType.String, size: 100);
                up.Add("AssignedTeamId", newAssignedTeamId, DbType.Int32);
                up.Add("ModifiedBy", actorDisplay, DbType.String, size: 100);
                up.Add("ManilaNow", manilaNow, DbType.DateTime);
                await conn.ExecuteAsync(new CommandDefinition(
                    updateJoSql, up, transaction: tx, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));
            }
            else
            {
                const string updateSoSql = """
                    UPDATE dbo.ServiceOrders
                    SET
                        AssignedEmail = @AssignedEmail,
                        AssignedTeamId = @AssignedTeamId,
                        assignedBy = @AssignedBy,
                        assignedDate = CASE WHEN @AssignedEmail IS NULL AND @AssignedTeamId IS NULL THEN NULL ELSE @ManilaNow END,
                        ModifiedBy = @ModifiedBy,
                        ModifiedDate = @ManilaNow
                    WHERE id = @EntityId;
                    """;
                var up = new DynamicParameters();
                up.Add("EntityId", entityId, DbType.Int32);
                up.Add("AssignedEmail", newAssignedEmail, DbType.String, size: 100);
                up.Add("AssignedTeamId", newAssignedTeamId, DbType.Int32);
                up.Add("AssignedBy", actorDisplay, DbType.String, size: 100);
                up.Add("ModifiedBy", actorDisplay, DbType.String, size: 100);
                up.Add("ManilaNow", manilaNow, DbType.DateTime);
                await conn.ExecuteAsync(new CommandDefinition(
                    updateSoSql, up, transaction: tx, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));
            }

            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }

        var updatedAssignees = await FetchActiveAssigneesAsync(conn, entityType, entityId, tx: null, ct);
        var newSummary = FormatAssigneesSummary(updatedAssignees, newAssignedEmail, newAssignedTeamId);

        await outputCacheStore.EvictByTagAsync(AssignmentsCacheTag, ct);
        await outputCacheStore.EvictByTagAsync(
            entityType == "JOB_ORDER" ? JobOrdersEndpoints.JobOrdersCacheTag : ServiceOrdersEndpoints.ServiceOrdersCacheTag,
            ct);

        var beforeDict = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Assignments"] = oldSummary,
            ["AssignedEmail"] = target.AssignedEmail,
            ["AssignedTeamId"] = target.AssignedTeamId
        };
        var afterDict = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Assignments"] = newSummary,
            ["AssignedEmail"] = newAssignedEmail,
            ["AssignedTeamId"] = newAssignedTeamId
        };
        var diff = AuditWriter.BuildChangesJson(beforeDict, afterDict, "UPDATE");

        if (diff.ChangedFieldNames.Count > 0)
        {
            var auditEntityName = entityType == "JOB_ORDER" ? "JobOrder" : "ServiceOrders";
            await auditWriter.WriteDirectAsync(
                new AuditLogInsert(
                    EntityName: auditEntityName,
                    RecordId: entityId.ToString(CultureInfo.InvariantCulture),
                    RecordKey: target.RecordKey,
                    SecondaryKey: target.SecondaryKey,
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

        return Results.Ok(new WorkAssignmentsResponse(
            entityType,
            entityId,
            newAssignedEmail,
            newAssignedTeamId,
            updatedAssignees));
    }

    private static List<NormalizedAssignee> ValidateAssignees(
        IReadOnlyList<AssigneeInput>? inputs,
        Dictionary<string, string[]> errors)
    {
        if (inputs is null || inputs.Count == 0)
        {
            return [];
        }

        if (inputs.Count > MaxAssigneesPerWorkItem)
        {
            errors["assignees"] = [$"A maximum of {MaxAssigneesPerWorkItem} assignees may be attached to one record."];
            return [];
        }

        var map = new Dictionary<(string Type, int Id), NormalizedAssignee>();
        var order = new List<(string Type, int Id)>();

        foreach (var item in inputs)
        {
            var type = item.Type?.Trim().ToUpperInvariant();
            if (type is not ("USER" or "TEAM"))
            {
                errors["assignees"] = ["Each assignee type must be 'USER' or 'TEAM'."];
                return [];
            }

            if (item.Id <= 0)
            {
                errors["assignees"] = ["Each assignee id must be a positive integer."];
                return [];
            }

            var key = (type, item.Id);
            var isPrimary = item.IsPrimary == true;
            if (map.TryGetValue(key, out var existing))
            {
                if (isPrimary && !existing.IsPrimary)
                {
                    map[key] = existing with { IsPrimary = true };
                }
            }
            else
            {
                map[key] = new NormalizedAssignee(type, item.Id, isPrimary);
                order.Add(key);
            }
        }

        var result = order.Select(k => map[k]).ToList();
        var firstPrimaryIdx = result.FindIndex(a => a.IsPrimary);
        if (firstPrimaryIdx < 0)
        {
            firstPrimaryIdx = 0;
        }

        for (var i = 0; i < result.Count; i++)
        {
            result[i] = result[i] with { IsPrimary = i == firstPrimaryIdx };
        }

        return result;
    }

    private static async Task<TargetEntityMeta?> FetchTargetEntityAsync(
        SqlConnection conn,
        string entityType,
        int entityId,
        SqlTransaction? tx,
        CancellationToken ct)
    {
        var sql = entityType == "JOB_ORDER"
            ? "SELECT TOP 1 Id AS EntityId, ApplicationId AS RecordKey, AccountNo AS SecondaryKey, AssignedEmail, AssignedTeamId FROM dbo.JobOrder WHERE Id = @EntityId;"
            : "SELECT TOP 1 id AS EntityId, accountNumber AS RecordKey, CAST(NULL AS nvarchar(100)) AS SecondaryKey, AssignedEmail, AssignedTeamId FROM dbo.ServiceOrders WHERE id = @EntityId;";

        return await conn.QueryFirstOrDefaultAsync<TargetEntityMeta>(
            new CommandDefinition(sql, new { EntityId = entityId }, transaction: tx, commandTimeout: 15, cancellationToken: ct));
    }

    private static async Task<List<WorkAssigneeDto>> FetchActiveAssigneesAsync(
        SqlConnection conn,
        string entityType,
        int entityId,
        SqlTransaction? tx,
        CancellationToken ct)
    {
        const string sql = """
            SELECT
                wa.Id AS AssignmentId,
                wa.AssigneeType AS AssigneeType,
                wa.UserId AS UserId,
                wa.TeamId AS TeamId,
                CASE
                    WHEN wa.AssigneeType = 'TEAM' THEN t.Name
                    ELSE COALESCE(NULLIF(LTRIM(RTRIM(CONCAT(COALESCE(u.fname, N''), N' ', COALESCE(u.lname, N'')))), N''), u.username, u.email)
                END AS DisplayName,
                CASE
                    WHEN wa.AssigneeType = 'TEAM' THEN COALESCE(NULLIF(t.Email, N''), lu.email)
                    ELSE u.email
                END AS Email,
                t.Code AS TeamCode,
                t.TeamType AS TeamType,
                t.Color AS Color,
                wa.IsPrimary AS IsPrimary,
                wa.AssignedBy AS AssignedBy,
                wa.AssignedAtUtc AS AssignedAtUtc
            FROM dbo.WorkAssignments wa
            LEFT JOIN dbo.[User] u ON wa.UserId = u.id
            LEFT JOIN dbo.Teams t ON wa.TeamId = t.Id
            LEFT JOIN dbo.[User] lu ON t.LeaderUserId = lu.id
            WHERE wa.EntityType = @EntityType
              AND wa.EntityId = @EntityId
              AND wa.IsActive = 1
            ORDER BY wa.IsPrimary DESC, wa.Id ASC;
            """;

        var items = (await conn.QueryAsync<WorkAssigneeDto>(
            new CommandDefinition(sql, new { EntityType = entityType, EntityId = entityId }, transaction: tx, commandTimeout: 15, cancellationToken: ct))).AsList();

        var teamIds = items.Where(a => a.TeamId.HasValue).Select(a => a.TeamId!.Value).Distinct().ToList();
        if (teamIds.Count > 0)
        {
            var membersMap = await TeamsEndpoints.FetchMembersByTeamIdsAsync(conn, teamIds, ct);
            foreach (var item in items)
            {
                if (item.TeamId.HasValue)
                {
                    item.TeamMembers = membersMap.TryGetValue(item.TeamId.Value, out var list) ? list : [];
                }
            }
        }

        return items;
    }

    private static async Task<List<TeamSyncMeta>> FetchTeamSyncMetaAsync(
        SqlConnection conn,
        IReadOnlyList<int> teamIds,
        CancellationToken ct)
    {
        var p = new DynamicParameters();
        var holders = new string[teamIds.Count];
        for (var i = 0; i < teamIds.Count; i++)
        {
            var pName = $"Tid{i}";
            holders[i] = $"@{pName}";
            p.Add(pName, teamIds[i], DbType.Int32);
        }

        var sql = $"""
            SELECT t.Id, t.Email, lu.email AS LeaderEmail
            FROM dbo.Teams t
            LEFT JOIN dbo.[User] lu ON t.LeaderUserId = lu.id
            WHERE t.Id IN ({string.Join(", ", holders)});
            """;

        return (await conn.QueryAsync<TeamSyncMeta>(new CommandDefinition(sql, p, commandTimeout: 15, cancellationToken: ct))).AsList();
    }

    private static async Task<Dictionary<int, string?>> FetchUserEmailsAsync(
        SqlConnection conn,
        IReadOnlyList<int> userIds,
        CancellationToken ct)
    {
        var p = new DynamicParameters();
        var holders = new string[userIds.Count];
        for (var i = 0; i < userIds.Count; i++)
        {
            var pName = $"Uid{i}";
            holders[i] = $"@{pName}";
            p.Add(pName, userIds[i], DbType.Int32);
        }

        var sql = $"SELECT id AS Id, email AS Email FROM dbo.[User] WHERE id IN ({string.Join(", ", holders)});";
        var rows = await conn.QueryAsync<UserEmailMeta>(new CommandDefinition(sql, p, commandTimeout: 15, cancellationToken: ct));
        return rows.ToDictionary(r => r.Id, r => r.Email);
    }

    private static string? FormatAssigneesSummary(
        IReadOnlyList<WorkAssigneeDto> assignees,
        string? legacyEmail,
        int? legacyTeamId)
    {
        if (assignees.Count > 0)
        {
            return string.Join(
                ", ",
                assignees.Select(a =>
                {
                    var label = a.AssigneeType == "TEAM"
                        ? $"Team:{a.DisplayName ?? a.TeamCode} (#{a.TeamId})"
                        : $"User:{a.DisplayName ?? a.Email} (#{a.UserId})";
                    return a.IsPrimary ? $"{label} [Primary]" : label;
                }));
        }

        if (!string.IsNullOrWhiteSpace(legacyEmail) || legacyTeamId.HasValue)
        {
            return $"Legacy:{legacyEmail ?? legacyTeamId?.ToString(CultureInfo.InvariantCulture)}";
        }

        return null;
    }

    internal static void AddWorkAssignmentFilter(
        SqlFilterBuilder filter,
        string entityType,
        string tableName,
        string pkColumnName,
        int? assignedTeamId,
        int? assignedUserId)
    {
        var qualifiedPk = $"{tableName}.{pkColumnName}";
        var qualifiedTeam = $"{tableName}.AssignedTeamId";
        var qualifiedEmail = $"{tableName}.AssignedEmail";

        if (assignedTeamId.HasValue)
        {
            filter.Parameters.Add("FilterAssignedTeamId", assignedTeamId.Value, DbType.Int32);
            filter.AddRawCondition($"""
                (
                    {qualifiedTeam} = @FilterAssignedTeamId
                    OR EXISTS (
                        SELECT 1 FROM dbo.WorkAssignments waT
                        WHERE waT.EntityType = '{entityType}'
                          AND waT.EntityId = {qualifiedPk}
                          AND waT.IsActive = 1
                          AND waT.TeamId = @FilterAssignedTeamId
                    )
                    OR EXISTS (
                        SELECT 1 FROM dbo.Teams tFilter
                        WHERE tFilter.Id = @FilterAssignedTeamId
                          AND tFilter.Email IS NOT NULL
                          AND {qualifiedEmail} = tFilter.Email
                    )
                )
                """);
        }

        if (assignedUserId.HasValue)
        {
            filter.Parameters.Add("FilterAssignedUserId", assignedUserId.Value, DbType.Int32);
            filter.AddRawCondition($"""
                (
                    EXISTS (
                        SELECT 1
                        FROM dbo.WorkAssignments waU
                        LEFT JOIN dbo.TeamMembers tmU ON waU.AssigneeType = 'TEAM' AND waU.TeamId = tmU.TeamId AND tmU.IsActive = 1
                        WHERE waU.EntityType = '{entityType}'
                          AND waU.EntityId = {qualifiedPk}
                          AND waU.IsActive = 1
                          AND (waU.UserId = @FilterAssignedUserId OR tmU.UserId = @FilterAssignedUserId)
                    )
                    OR EXISTS (
                        SELECT 1
                        FROM dbo.TeamMembers tmL
                        INNER JOIN dbo.Teams tL ON tmL.TeamId = tL.Id
                        WHERE tmL.UserId = @FilterAssignedUserId
                          AND tmL.IsActive = 1
                          AND tL.IsActive = 1
                          AND ({qualifiedTeam} = tL.Id OR (tL.Email IS NOT NULL AND {qualifiedEmail} = tL.Email))
                    )
                    OR EXISTS (
                        SELECT 1
                        FROM dbo.[User] uL
                        WHERE uL.id = @FilterAssignedUserId
                          AND uL.email IS NOT NULL
                          AND {qualifiedEmail} = uL.email
                    )
                )
                """);
        }
    }

    private static IResult NotFoundTarget(string entityType, int entityId) => Results.Problem(
        statusCode: StatusCodes.Status404NotFound,
        title: entityType == "JOB_ORDER" ? "Job Order not found" : "Service Order not found",
        detail: $"{(entityType == "JOB_ORDER" ? "JobOrder" : "ServiceOrder")} #{entityId} was not found.");

    private sealed record NormalizedAssignee(string Type, int Id, bool IsPrimary);

    private sealed class UserTeamMembershipRow
    {
        public int UserId { get; set; }
        public int TeamId { get; set; }
        public string Code { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string TeamType { get; set; } = string.Empty;
        public string? Color { get; set; }
        public string RoleInTeam { get; set; } = "MEMBER";
    }

    private sealed class TargetEntityMeta
    {
        public int EntityId { get; set; }
        public string? RecordKey { get; set; }
        public string? SecondaryKey { get; set; }
        public string? AssignedEmail { get; set; }
        public int? AssignedTeamId { get; set; }
    }

    private sealed class TeamSyncMeta
    {
        public int Id { get; set; }
        public string? Email { get; set; }
        public string? LeaderEmail { get; set; }
    }

    private sealed class UserEmailMeta
    {
        public int Id { get; set; }
        public string? Email { get; set; }
    }

    private sealed class WorkloadTeamMeta
    {
        public int Id { get; set; }
        public string Code { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string? Email { get; set; }
        public string? Color { get; set; }
    }

    private sealed class WorkloadUserMeta
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? Email { get; set; }
    }

    private sealed class WorkloadMembershipMeta
    {
        public int TeamId { get; set; }
        public int UserId { get; set; }
    }

    private sealed class OpenWorkItemMeta
    {
        public int EntityId { get; set; }
        public string? AssignedEmail { get; set; }
        public int? AssignedTeamId { get; set; }
    }

    private sealed class ActiveAssignMeta
    {
        public string EntityType { get; set; } = string.Empty;
        public int EntityId { get; set; }
        public string AssigneeType { get; set; } = string.Empty;
        public int? UserId { get; set; }
        public int? TeamId { get; set; }
    }
}
