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

namespace SwitchReadApi.Endpoints;

public static class WorkClocksEndpoints
{
    public const string WorkClocksCacheTag = "workclocks";

    private const int DefaultHistoryPageSize = 50;
    private const int MaxHistoryPageSize = 200;
    private const int MaxNotesLength = 500;
    private const int MaxPauseReasonLength = 100;
    private const int MaxSessionUidLength = 64;
    private static readonly DateTime MinAllowedTimestampUtc = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly JsonSerializerOptions BodyJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private const string SessionSelectColumns = """
        s.Id AS Id,
        s.SessionUid AS SessionUid,
        s.EntityType AS EntityType,
        s.EntityId AS EntityId,
        CASE
            WHEN s.EntityType = 'JOB_ORDER'
                THEN COALESCE(NULLIF(jo.AccountNo, N''), NULLIF(jo.ApplicationId, N''), CAST(s.EntityId AS nvarchar(20)))
            ELSE COALESCE(NULLIF(so.accountNumber, N''), CAST(s.EntityId AS nvarchar(20)))
        END AS OrderReference,
        CASE
            WHEN s.EntityType = 'JOB_ORDER'
                THEN NULLIF(LTRIM(RTRIM(CONCAT(COALESCE(jo.FirstName, N''), N' ', COALESCE(jo.LastName, N'')))), N'')
            ELSE NULLIF(LTRIM(RTRIM(so.FullName)), N'')
        END AS CustomerName,
        CASE
            WHEN s.EntityType = 'JOB_ORDER'
                THEN COALESCE(NULLIF(jo.OnsiteStatus, N''), NULLIF(jo.Status, N''))
            ELSE COALESCE(NULLIF(so.VisitStatus, N''), NULLIF(so.SupportStatus, N''))
        END AS OrderStatus,
        s.UserId AS UserId,
        COALESCE(
            NULLIF(LTRIM(RTRIM(CONCAT(COALESCE(u.fname, N''), N' ', COALESCE(u.lname, N'')))), N''),
            u.username,
            u.email,
            CAST(s.UserId AS nvarchar(20))
        ) AS UserFullName,
        u.email AS UserEmail,
        u.username AS Username,
        s.Status AS Status,
        s.StartedAtUtc AS StartedAtUtc,
        s.StoppedAtUtc AS StoppedAtUtc,
        s.DurationSeconds AS DurationSeconds,
        s.StartNotes AS StartNotes,
        s.StopNotes AS StopNotes,
        s.PauseReason AS PauseReason,
        s.[Source] AS [Source],
        s.CreatedAtUtc AS CreatedAtUtc,
        s.ModifiedAtUtc AS ModifiedAtUtc
        """;

    private const string SessionFromJoins = """
        FROM dbo.WorkClockSessions s
        LEFT JOIN dbo.[User] u ON s.UserId = u.id
        LEFT JOIN dbo.JobOrder jo ON s.EntityType = 'JOB_ORDER' AND s.EntityId = jo.Id
        LEFT JOIN dbo.ServiceOrders so ON s.EntityType = 'SERVICE_ORDER' AND s.EntityId = so.id
        """;

    public static void MapWorkClocksEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v2/WorkClocks").WithTags("WorkClocks v2");

        group.MapPost("/start", async (
            HttpContext ctx,
            SqlConnectionFactory db,
            IOutputCacheStore outputCacheStore,
            WatermarkSnapshotCache snapshotCache,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            CancellationToken ct) =>
        {
            var (request, parseError) = await ReadOptionalJsonBodyAsync<StartWorkClockRequest>(ctx, ct);
            if (parseError is not null)
            {
                return parseError;
            }

            return await HandleStartClockAsync(
                ctx, request ?? new StartWorkClockRequest(), null, null,
                db, outputCacheStore, snapshotCache, auditWriter, userCache, ct);
        })
        .WithJsonRequestBody<StartWorkClockRequest>(required: false, "Work clock start payload")
        .WithSummary("Start a work clock session for a JobOrder or ServiceOrder")
        .Produces<WorkClockSessionDto>(StatusCodes.Status201Created)
        .Produces<WorkClockSessionDto>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .Produces(StatusCodes.Status404NotFound)
        .Produces(StatusCodes.Status409Conflict);

        group.MapPost("/stop", async (
            HttpContext ctx,
            SqlConnectionFactory db,
            IOutputCacheStore outputCacheStore,
            WatermarkSnapshotCache snapshotCache,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            CancellationToken ct) =>
        {
            var (request, parseError) = await ReadOptionalJsonBodyAsync<StopWorkClockRequest>(ctx, ct);
            if (parseError is not null)
            {
                return parseError;
            }

            return await HandleStopClockByBodyAsync(
                ctx, request ?? new StopWorkClockRequest(), null, null,
                db, outputCacheStore, snapshotCache, auditWriter, userCache, ct);
        })
        .WithJsonRequestBody<StopWorkClockRequest>(required: false, "Work clock stop payload")
        .WithSummary("Stop an active work clock session by sessionUid or (entityType, entityId, userId)")
        .Produces<WorkClockSessionDto>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .Produces(StatusCodes.Status404NotFound)
        .Produces(StatusCodes.Status409Conflict);

        group.MapPost("/{id:long}/stop", async (
            long id,
            HttpContext ctx,
            SqlConnectionFactory db,
            IOutputCacheStore outputCacheStore,
            WatermarkSnapshotCache snapshotCache,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            CancellationToken ct) =>
        {
            var (request, parseError) = await ReadOptionalJsonBodyAsync<StopWorkClockRequest>(ctx, ct);
            if (parseError is not null)
            {
                return parseError;
            }

            return await HandleStopClockByIdentifierAsync(
                ctx, id, null, request ?? new StopWorkClockRequest(),
                db, outputCacheStore, snapshotCache, auditWriter, userCache, ct);
        })
        .WithJsonRequestBody<StopWorkClockRequest>(required: false, "Optional stop notes and timestamp")
        .WithSummary("Stop a work clock session by numeric ID")
        .Produces<WorkClockSessionDto>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .Produces(StatusCodes.Status404NotFound)
        .Produces(StatusCodes.Status409Conflict);

        group.MapPost("/by-uid/{sessionUid}/stop", async (
            string sessionUid,
            HttpContext ctx,
            SqlConnectionFactory db,
            IOutputCacheStore outputCacheStore,
            WatermarkSnapshotCache snapshotCache,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            CancellationToken ct) =>
        {
            var (request, parseError) = await ReadOptionalJsonBodyAsync<StopWorkClockRequest>(ctx, ct);
            if (parseError is not null)
            {
                return parseError;
            }

            return await HandleStopClockByIdentifierAsync(
                ctx, null, sessionUid, request ?? new StopWorkClockRequest(),
                db, outputCacheStore, snapshotCache, auditWriter, userCache, ct);
        })
        .WithJsonRequestBody<StopWorkClockRequest>(required: false, "Optional stop notes and timestamp")
        .WithSummary("Stop a work clock session by client SessionUid")
        .Produces<WorkClockSessionDto>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .Produces(StatusCodes.Status404NotFound)
        .Produces(StatusCodes.Status409Conflict);

        group.MapPost("/sync", async (
            HttpContext ctx,
            SqlConnectionFactory db,
            IOutputCacheStore outputCacheStore,
            WatermarkSnapshotCache snapshotCache,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            CancellationToken ct) =>
        {
            var (request, parseError) = await ReadRequiredJsonBodyAsync<SyncWorkClockRequest>(ctx, ct);
            if (parseError is not null)
            {
                return parseError;
            }

            return await HandleSyncClockAsync(
                ctx, request!, db, outputCacheStore, snapshotCache, auditWriter, userCache, ct);
        })
        .WithJsonRequestBody<SyncWorkClockRequest>(required: true, "Offline work clock session upsert payload")
        .WithSummary("Idempotent offline sync upsert for a work clock session keyed by SessionUid")
        .Produces<WorkClockSessionDto>(StatusCodes.Status201Created)
        .Produces<WorkClockSessionDto>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .Produces(StatusCodes.Status404NotFound)
        .Produces(StatusCodes.Status409Conflict);

        group.MapPost("/{id:long}/cancel", async (
            long id,
            HttpContext ctx,
            SqlConnectionFactory db,
            IOutputCacheStore outputCacheStore,
            WatermarkSnapshotCache snapshotCache,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            CancellationToken ct) =>
        {
            var (request, parseError) = await ReadOptionalJsonBodyAsync<CancelWorkClockRequest>(ctx, ct);
            if (parseError is not null)
            {
                return parseError;
            }

            return await HandleCancelClockAsync(
                ctx, id, null, request ?? new CancelWorkClockRequest(),
                db, outputCacheStore, snapshotCache, auditWriter, userCache, ct);
        })
        .WithJsonRequestBody<CancelWorkClockRequest>(required: false, "Optional cancellation notes or pause reason")
        .WithSummary("Cancel a work clock session by numeric ID")
        .Produces<WorkClockSessionDto>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .Produces(StatusCodes.Status404NotFound);

        group.MapPost("/by-uid/{sessionUid}/cancel", async (
            string sessionUid,
            HttpContext ctx,
            SqlConnectionFactory db,
            IOutputCacheStore outputCacheStore,
            WatermarkSnapshotCache snapshotCache,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            CancellationToken ct) =>
        {
            var (request, parseError) = await ReadOptionalJsonBodyAsync<CancelWorkClockRequest>(ctx, ct);
            if (parseError is not null)
            {
                return parseError;
            }

            return await HandleCancelClockAsync(
                ctx, null, sessionUid, request ?? new CancelWorkClockRequest(),
                db, outputCacheStore, snapshotCache, auditWriter, userCache, ct);
        })
        .WithJsonRequestBody<CancelWorkClockRequest>(required: false, "Optional cancellation notes or pause reason")
        .WithSummary("Cancel a work clock session by client SessionUid")
        .Produces<WorkClockSessionDto>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .Produces(StatusCodes.Status404NotFound);

        group.MapPatch("/{id:long}", async (
            long id,
            HttpContext ctx,
            SqlConnectionFactory db,
            IOutputCacheStore outputCacheStore,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            CancellationToken ct) =>
        {
            var (request, parseError) = await ReadRequiredJsonBodyAsync<UpdateWorkClockNotesRequest>(ctx, ct);
            if (parseError is not null)
            {
                return parseError;
            }

            return await HandlePatchNotesAsync(
                ctx, id, request!, db, outputCacheStore, auditWriter, userCache, ct);
        })
        .WithJsonRequestBody<UpdateWorkClockNotesRequest>(required: true, "Notes or pause reason fields to update")
        .WithSummary("Update notes or pause reason on a work clock session")
        .Produces<WorkClockSessionDto>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .Produces(StatusCodes.Status404NotFound);

        group.MapGet("/active", async (
            HttpContext ctx,
            SqlConnectionFactory db,
            [FromQuery] int? userId,
            [FromQuery] string? entityType,
            [FromQuery] int? entityId,
            CancellationToken ct) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";

            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
            string? normalizedType = null;
            if (!string.IsNullOrWhiteSpace(entityType))
            {
                normalizedType = NormalizeEntityType(entityType);
                if (normalizedType is null)
                {
                    errors["entityType"] = ["EntityType must be JOB_ORDER or SERVICE_ORDER."];
                }
            }

            if (entityId.HasValue && entityId.Value <= 0)
            {
                errors["entityId"] = ["EntityId must be greater than zero."];
            }

            if (userId.HasValue && userId.Value <= 0)
            {
                errors["userId"] = ["UserId must be greater than zero."];
            }

            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            var filter = new SqlFilterBuilder();
            filter.AddEquals("s.Status", "Status", "RUNNING");
            filter.AddEqualsInt("s.UserId", "UserId", userId);
            filter.AddEquals("s.EntityType", "EntityType", normalizedType);
            filter.AddEqualsInt("s.EntityId", "EntityId", entityId);

            var sql = $"""
                SELECT {SessionSelectColumns}
                {SessionFromJoins}
                {filter.BuildWhere()}
                ORDER BY s.StartedAtUtc DESC, s.Id DESC;
                """;

            await using var conn = db.CreateConnection();
            await conn.OpenAsync(ct);

            var items = (await conn.QueryAsync<WorkClockSessionDto>(
                new CommandDefinition(sql, filter.Parameters, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

            var utcNow = DateTime.UtcNow;
            NormalizeSessions(items, utcNow);

            ctx.Response.Headers["X-Total-Count"] = items.Count.ToString(CultureInfo.InvariantCulture);
            return Results.Ok(new WorkClockActiveResponse(items.Count, items));
        })
        .WithSummary("List currently running work clock sessions")
        .Produces<WorkClockActiveResponse>(StatusCodes.Status200OK)
        .ProducesValidationProblem();

        group.MapGet("/history", async (
            HttpContext ctx,
            SqlConnectionFactory db,
            [FromQuery] string? entityType,
            [FromQuery] int? entityId,
            [FromQuery] int? userId,
            [FromQuery] string? status,
            [FromQuery] string? fromUtc,
            [FromQuery] string? toUtc,
            [FromQuery] string? search,
            [FromQuery] int? pageNumber,
            [FromQuery] int? page,
            [FromQuery] int? pageSize,
            CancellationToken ct) =>
        {
            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);

            string? normalizedType = null;
            if (!string.IsNullOrWhiteSpace(entityType))
            {
                normalizedType = NormalizeEntityType(entityType);
                if (normalizedType is null)
                {
                    errors["entityType"] = ["EntityType must be JOB_ORDER or SERVICE_ORDER."];
                }
            }

            if (entityId.HasValue && entityId.Value <= 0)
            {
                errors["entityId"] = ["EntityId must be greater than zero."];
            }

            if (userId.HasValue && userId.Value <= 0)
            {
                errors["userId"] = ["UserId must be greater than zero."];
            }

            string? normalizedStatus = null;
            if (!string.IsNullOrWhiteSpace(status))
            {
                normalizedStatus = NormalizeClockStatus(status);
                if (normalizedStatus is null)
                {
                    errors["status"] = ["Status must be RUNNING, COMPLETED, or CANCELLED."];
                }
            }

            DateTime? fromBoundUtc = null;
            if (!string.IsNullOrWhiteSpace(fromUtc) && !TryParseUtcTimestamp(fromUtc, out fromBoundUtc))
            {
                errors["fromUtc"] = ["fromUtc must be a valid ISO-8601 timestamp."];
            }

            DateTime? toBoundUtc = null;
            var toIsDateOnly = false;
            if (!string.IsNullOrWhiteSpace(toUtc))
            {
                if (!TryParseUtcTimestamp(toUtc, out toBoundUtc))
                {
                    errors["toUtc"] = ["toUtc must be a valid ISO-8601 timestamp."];
                }
                else
                {
                    toIsDateOnly = toUtc.Trim().Length <= 10 && !toUtc.Contains('T') && !toUtc.Contains(':');
                }
            }

            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            var resolvedPage = Math.Max(1, pageNumber ?? page ?? 1);
            var resolvedSize = Math.Clamp(pageSize ?? DefaultHistoryPageSize, 1, MaxHistoryPageSize);
            var offset = (resolvedPage - 1) * resolvedSize;

            var filter = new SqlFilterBuilder();
            filter.AddEquals("s.EntityType", "EntityType", normalizedType);
            filter.AddEqualsInt("s.EntityId", "EntityId", entityId);
            filter.AddEqualsInt("s.UserId", "UserId", userId);
            filter.AddEquals("s.Status", "Status", normalizedStatus);

            if (fromBoundUtc.HasValue)
            {
                filter.AddRawCondition("s.StartedAtUtc >= @FromUtc");
                filter.Parameters.Add("FromUtc", fromBoundUtc.Value, DbType.DateTime2);
            }

            if (toBoundUtc.HasValue)
            {
                if (toIsDateOnly)
                {
                    filter.AddRawCondition("s.StartedAtUtc < @ToUtcExclusive");
                    filter.Parameters.Add("ToUtcExclusive", toBoundUtc.Value.Date.AddDays(1), DbType.DateTime2);
                }
                else
                {
                    filter.AddRawCondition("s.StartedAtUtc <= @ToUtc");
                    filter.Parameters.Add("ToUtc", toBoundUtc.Value, DbType.DateTime2);
                }
            }

            filter.AddSearch(
                search,
                "s.StartNotes",
                "s.StopNotes",
                "s.PauseReason",
                "u.fname",
                "u.lname",
                "u.email",
                "u.username",
                "jo.AccountNo",
                "jo.ApplicationId",
                "jo.FirstName",
                "jo.LastName",
                "so.accountNumber",
                "so.FullName");

            var whereSql = filter.BuildWhere();
            filter.Parameters.Add("Offset", offset, DbType.Int32);
            filter.Parameters.Add("PageSize", resolvedSize, DbType.Int32);

            var sql = $"""
                SELECT
                    COUNT(*) AS TotalCount,
                    ISNULL(SUM(CAST(ISNULL(s.DurationSeconds, 0) AS BIGINT)), 0) AS TotalDurationSeconds
                {SessionFromJoins}
                {whereSql};

                SELECT {SessionSelectColumns}
                {SessionFromJoins}
                {whereSql}
                ORDER BY s.StartedAtUtc DESC, s.Id DESC
                OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY;
                """;

            await using var conn = db.CreateConnection();
            await conn.OpenAsync(ct);

            using var multi = await conn.QueryMultipleAsync(
                new CommandDefinition(sql, filter.Parameters, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

            var counts = await multi.ReadSingleAsync<HistoryCountsRow>();
            var items = (await multi.ReadAsync<WorkClockSessionDto>()).AsList();

            NormalizeSessions(items, DateTime.UtcNow);

            var totalPages = counts.TotalCount <= 0 ? 0 : (int)Math.Ceiling(counts.TotalCount / (double)resolvedSize);
            ctx.Response.Headers["X-Total-Count"] = counts.TotalCount.ToString(CultureInfo.InvariantCulture);

            return Results.Ok(new WorkClockHistoryResponse(
                Items: items,
                TotalCount: counts.TotalCount,
                PageNumber: resolvedPage,
                PageSize: resolvedSize,
                TotalPages: totalPages,
                TotalDurationSeconds: counts.TotalDurationSeconds));
        })
        .CacheOutput("WorkClocksList")
        .WithSummary("Query paged work clock history across JobOrders, ServiceOrders, and Users")
        .Produces<WorkClockHistoryResponse>(StatusCodes.Status200OK)
        .ProducesValidationProblem();

        group.MapGet("/{id:long}", async (long id, SqlConnectionFactory db, CancellationToken ct) =>
        {
            await using var conn = db.CreateConnection();
            await conn.OpenAsync(ct);

            var item = await FetchSessionByIdAsync(conn, id, tx: null, db.CommandTimeoutSeconds, ct);
            if (item is null)
            {
                return NotFoundSession(id.ToString(CultureInfo.InvariantCulture));
            }

            NormalizeSession(item, DateTime.UtcNow);
            return Results.Ok(item);
        })
        .WithSummary("Get a single work clock session by numeric ID")
        .Produces<WorkClockSessionDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound);

        group.MapGet("/by-uid/{sessionUid}", async (string sessionUid, SqlConnectionFactory db, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(sessionUid))
            {
                return NotFoundSession(sessionUid);
            }

            await using var conn = db.CreateConnection();
            await conn.OpenAsync(ct);

            var item = await FetchSessionByUidAsync(conn, sessionUid.Trim(), tx: null, db.CommandTimeoutSeconds, ct);
            if (item is null)
            {
                return NotFoundSession(sessionUid);
            }

            NormalizeSession(item, DateTime.UtcNow);
            return Results.Ok(item);
        })
        .WithSummary("Get a single work clock session by client SessionUid")
        .Produces<WorkClockSessionDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound);

        MapOrderClockRoutes(
            app.MapGroup("/api/v2/JobOrders/{id:int}/clocks").WithTags("JobOrders v2"),
            "JOB_ORDER");

        MapOrderClockRoutes(
            app.MapGroup("/api/v2/ServiceOrders/{id:int}/clocks").WithTags("ServiceOrders v2"),
            "SERVICE_ORDER");
    }

    private static void MapOrderClockRoutes(RouteGroupBuilder group, string entityType)
    {
        group.MapGet("/", async (
            int id,
            HttpContext ctx,
            SqlConnectionFactory db,
            AuditUserCache userCache,
            [FromQuery] int? userId,
            [FromQuery] bool? includeCancelled,
            CancellationToken ct) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";

            await using var conn = db.CreateConnection();
            await conn.OpenAsync(ct);

            var orderMeta = await FetchOrderMetaAsync(conn, entityType, id, tx: null, db.CommandTimeoutSeconds, ct);
            if (orderMeta is null)
            {
                return NotFoundOrder(entityType, id);
            }

            var resolvedActorUserId = userId;
            if (!resolvedActorUserId.HasValue)
            {
                var actor = await AuditRequestContext.ResolveActorAsync(ctx, null, userCache, ct);
                if (int.TryParse(actor.ActorId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var actorId) && actorId > 0)
                {
                    resolvedActorUserId = actorId;
                }
            }

            var includeCancelledFlag = includeCancelled ?? false;
            var sql = $"""
                SELECT {SessionSelectColumns}
                {SessionFromJoins}
                WHERE s.EntityType = @EntityType
                  AND s.EntityId = @EntityId
                  AND (@IncludeCancelled = 1 OR s.Status <> 'CANCELLED')
                ORDER BY s.StartedAtUtc DESC, s.Id DESC;
                """;

            var sessions = (await conn.QueryAsync<WorkClockSessionDto>(
                new CommandDefinition(
                    sql,
                    new { EntityType = entityType, EntityId = id, IncludeCancelled = includeCancelledFlag ? 1 : 0 },
                    commandTimeout: db.CommandTimeoutSeconds,
                    cancellationToken: ct))).AsList();

            var utcNow = DateTime.UtcNow;
            NormalizeSessions(sessions, utcNow);

            var nonCancelled = sessions
                .Where(s => !string.Equals(s.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
                .ToList();

            var activeSessions = nonCancelled
                .Where(s => string.Equals(s.Status, "RUNNING", StringComparison.OrdinalIgnoreCase))
                .ToList();

            var myActive = resolvedActorUserId.HasValue
                ? activeSessions.FirstOrDefault(s => s.UserId == resolvedActorUserId.Value)
                : null;

            var totalCompletedSeconds = nonCancelled
                .Where(s => string.Equals(s.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase))
                .Sum(s => (long)(s.DurationSeconds ?? 0));

            var totalElapsedSeconds = nonCancelled.Sum(s => (long)s.ElapsedSeconds);

            var firstStarted = nonCancelled.Count > 0
                ? DateTime.SpecifyKind(nonCancelled.Min(s => s.StartedAtUtc), DateTimeKind.Utc)
                : (DateTime?)null;

            var completedStopped = nonCancelled
                .Where(s => s.StoppedAtUtc.HasValue)
                .Select(s => s.StoppedAtUtc!.Value)
                .ToList();

            var latestStopped = activeSessions.Count == 0 && completedStopped.Count > 0
                ? DateTime.SpecifyKind(completedStopped.Max(), DateTimeKind.Utc)
                : (DateTime?)null;

            return Results.Ok(new WorkClockOrderSummaryResponse(
                EntityType: entityType,
                EntityId: id,
                OrderReference: orderMeta.OrderReference,
                CustomerName: orderMeta.CustomerName,
                OrderStatus: orderMeta.OrderStatus,
                HasActiveClock: activeSessions.Count > 0,
                ActiveSessions: activeSessions,
                MyActiveSession: myActive,
                TotalCompletedSeconds: totalCompletedSeconds,
                TotalElapsedSeconds: totalElapsedSeconds,
                SessionCount: nonCancelled.Count,
                FirstStartedAtUtc: firstStarted,
                LatestStoppedAtUtc: latestStopped,
                Sessions: sessions));
        })
        .WithSummary("Get active clocks, full clock history, and totals for a specific order")
        .Produces<WorkClockOrderSummaryResponse>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound);

        group.MapPost("/start", async (
            int id,
            HttpContext ctx,
            SqlConnectionFactory db,
            IOutputCacheStore outputCacheStore,
            WatermarkSnapshotCache snapshotCache,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            CancellationToken ct) =>
        {
            var (request, parseError) = await ReadOptionalJsonBodyAsync<StartWorkClockRequest>(ctx, ct);
            if (parseError is not null)
            {
                return parseError;
            }

            return await HandleStartClockAsync(
                ctx, request ?? new StartWorkClockRequest(), entityType, id,
                db, outputCacheStore, snapshotCache, auditWriter, userCache, ct);
        })
        .WithJsonRequestBody<StartWorkClockRequest>(required: false, "Optional start notes, userId, or sessionUid")
        .WithSummary("Start a work clock session scoped to this order")
        .Produces<WorkClockSessionDto>(StatusCodes.Status201Created)
        .Produces<WorkClockSessionDto>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .Produces(StatusCodes.Status404NotFound)
        .Produces(StatusCodes.Status409Conflict);

        group.MapPost("/stop", async (
            int id,
            HttpContext ctx,
            SqlConnectionFactory db,
            IOutputCacheStore outputCacheStore,
            WatermarkSnapshotCache snapshotCache,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            CancellationToken ct) =>
        {
            var (request, parseError) = await ReadOptionalJsonBodyAsync<StopWorkClockRequest>(ctx, ct);
            if (parseError is not null)
            {
                return parseError;
            }

            return await HandleStopClockByBodyAsync(
                ctx, request ?? new StopWorkClockRequest(), entityType, id,
                db, outputCacheStore, snapshotCache, auditWriter, userCache, ct);
        })
        .WithJsonRequestBody<StopWorkClockRequest>(required: false, "Optional stop notes, userId, or sessionUid")
        .WithSummary("Stop an active work clock session scoped to this order")
        .Produces<WorkClockSessionDto>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .Produces(StatusCodes.Status404NotFound)
        .Produces(StatusCodes.Status409Conflict);
    }

    private static async Task<IResult> HandleStartClockAsync(
        HttpContext ctx,
        StartWorkClockRequest request,
        string? routeEntityType,
        int? routeEntityId,
        SqlConnectionFactory db,
        IOutputCacheStore outputCacheStore,
        WatermarkSnapshotCache snapshotCache,
        AuditWriter auditWriter,
        AuditUserCache userCache,
        CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);

        var rawType = routeEntityType ?? request.EntityType;
        var entityType = NormalizeEntityType(rawType);
        if (entityType is null)
        {
            errors["entityType"] = ["EntityType must be JOB_ORDER or SERVICE_ORDER."];
        }

        var entityId = routeEntityId ?? request.EntityId ?? 0;
        if (entityId <= 0)
        {
            errors["entityId"] = ["EntityId must be greater than zero."];
        }

        var sessionUid = NormalizeOptionalSessionUid(request.SessionUid, errors) ?? Guid.NewGuid().ToString("D");

        var startNotes = NormalizeOptionalNotes(request.StartNotes ?? request.Notes, MaxNotesLength, "startNotes", errors);

        DateTime? startedAtUtc = null;
        if (!string.IsNullOrWhiteSpace(request.StartedAtUtc))
        {
            if (!TryParseBoundedUtcTimestamp(request.StartedAtUtc, out var parsedStart))
            {
                errors["startedAtUtc"] = ["StartedAtUtc must be a valid ISO-8601 timestamp from 2020 onward and not more than 15 minutes in the future."];
            }
            else
            {
                startedAtUtc = parsedStart;
            }
        }

        var resolvedUserId = await ResolveUserIdAsync(ctx, request.UserId, userCache, ct);
        if (!resolvedUserId.HasValue || resolvedUserId.Value <= 0)
        {
            errors["userId"] = ["UserId is required and must be greater than zero."];
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var userId = resolvedUserId!.Value;
        var effectiveStartUtc = startedAtUtc ?? DateTime.UtcNow;
        var source = AuditRequestContext.ResolveSource(ctx);

        await using var conn = db.CreateWriteConnection();
        await conn.OpenAsync(ct);

        var orderMeta = await FetchOrderMetaAsync(conn, entityType!, entityId, tx: null, db.CommandTimeoutSeconds, ct);
        if (orderMeta is null)
        {
            return NotFoundOrder(entityType!, entityId);
        }

        if (IsStartClockBlockedForJobOrder(entityType!, orderMeta, out var blockedStatus))
        {
            return Results.Json(
                new
                {
                    error = $"Cannot start work clock because Job Order {entityId} is already '{blockedStatus}'.",
                    code = "ORDER_STATUS_LOCKED",
                    orderStatus = blockedStatus
                },
                statusCode: StatusCodes.Status409Conflict);
        }

        var userMeta = await FetchUserMetaAsync(conn, userId, db.CommandTimeoutSeconds, ct);
        if (userMeta is null)
        {
            return NotFoundUser(userId);
        }

        if (userMeta.Active != true)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["userId"] = [$"User #{userId} is inactive."]
            });
        }

        var orderActor = await ResolveOrderModifiedByAsync(ctx, userMeta.Email ?? userId.ToString(CultureInfo.InvariantCulture), userCache, ct);

        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        WorkClockSessionDto? createdSession = null;

        try
        {
            var existingByUid = await FetchSessionByUidAsync(conn, sessionUid, tx, db.CommandTimeoutSeconds, ct);
            if (existingByUid is not null)
            {
                await tx.RollbackAsync(ct);
                if (!MatchesIdentity(existingByUid, entityType!, entityId, userId))
                {
                    return SessionUidConflictResult(sessionUid);
                }

                NormalizeSession(existingByUid, DateTime.UtcNow);
                return Results.Ok(existingByUid);
            }

            var existingActive = await FetchActiveSessionAsync(conn, entityType!, entityId, userId, tx, db.CommandTimeoutSeconds, ct);
            if (existingActive is not null)
            {
                await tx.RollbackAsync(ct);
                NormalizeSession(existingActive, DateTime.UtcNow);
                return AlreadyRunningConflictResult(existingActive);
            }

            const string insertSql = """
                INSERT INTO dbo.WorkClockSessions (
                    SessionUid, EntityType, EntityId, UserId, Status,
                    StartedAtUtc, StoppedAtUtc, DurationSeconds,
                    StartNotes, StopNotes, PauseReason,
                    [Source], CreatedAtUtc, ModifiedAtUtc
                )
                OUTPUT INSERTED.Id
                VALUES (
                    @SessionUid, @EntityType, @EntityId, @UserId, 'RUNNING',
                    @StartedAtUtc, NULL, NULL,
                    @StartNotes, NULL, NULL,
                    @Source, @NowUtc, @NowUtc
                );
                """;

            var nowUtc = DateTime.UtcNow;
            var p = new DynamicParameters();
            p.Add("SessionUid", sessionUid, DbType.String, size: MaxSessionUidLength);
            p.Add("EntityType", entityType!, DbType.AnsiString, size: 20);
            p.Add("EntityId", entityId, DbType.Int32);
            p.Add("UserId", userId, DbType.Int32);
            p.Add("StartedAtUtc", effectiveStartUtc, DbType.DateTime2);
            p.Add("StartNotes", startNotes, DbType.String, size: MaxNotesLength);
            p.Add("Source", source, DbType.AnsiString, size: 40);
            p.Add("NowUtc", nowUtc, DbType.DateTime2);

            var newId = await conn.ExecuteScalarAsync<long>(
                new CommandDefinition(insertSql, p, transaction: tx, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

            await SyncLegacyOrderTimingSummaryAsync(conn, tx, entityType!, entityId, orderActor, db.CommandTimeoutSeconds, ct);

            createdSession = await FetchSessionByIdAsync(conn, newId, tx, db.CommandTimeoutSeconds, ct);
            await tx.CommitAsync(ct);
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            await tx.RollbackAsync(ct);

            var existingByUid = await FetchSessionByUidAsync(conn, sessionUid, tx: null, db.CommandTimeoutSeconds, ct);
            if (existingByUid is not null)
            {
                if (!MatchesIdentity(existingByUid, entityType!, entityId, userId))
                {
                    return SessionUidConflictResult(sessionUid);
                }

                NormalizeSession(existingByUid, DateTime.UtcNow);
                return Results.Ok(existingByUid);
            }

            var active = await FetchActiveSessionAsync(conn, entityType!, entityId, userId, tx: null, db.CommandTimeoutSeconds, ct);
            if (active is not null)
            {
                NormalizeSession(active, DateTime.UtcNow);
                return AlreadyRunningConflictResult(active);
            }

            throw;
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }

        if (createdSession is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status500InternalServerError, title: "Failed to load created clock session.");
        }

        NormalizeSession(createdSession, DateTime.UtcNow);
        await EvictClockAndOrderCachesAsync(outputCacheStore, snapshotCache, entityType!, ct);
        await WriteClockAuditAsync(ctx, "CREATE", before: null, after: createdSession, auditWriter, userCache, ct);

        return Results.Created($"/api/v2/WorkClocks/{createdSession.Id}", createdSession);
    }

    private static async Task<IResult> HandleStopClockByBodyAsync(
        HttpContext ctx,
        StopWorkClockRequest request,
        string? routeEntityType,
        int? routeEntityId,
        SqlConnectionFactory db,
        IOutputCacheStore outputCacheStore,
        WatermarkSnapshotCache snapshotCache,
        AuditWriter auditWriter,
        AuditUserCache userCache,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(request.SessionUid))
        {
            return await HandleStopClockByIdentifierAsync(
                ctx, null, request.SessionUid.Trim(), request,
                db, outputCacheStore, snapshotCache, auditWriter, userCache, ct);
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var entityType = NormalizeEntityType(routeEntityType ?? request.EntityType);
        if (entityType is null)
        {
            errors["entityType"] = ["EntityType must be JOB_ORDER or SERVICE_ORDER."];
        }

        var entityId = routeEntityId ?? request.EntityId ?? 0;
        if (entityId <= 0)
        {
            errors["entityId"] = ["EntityId must be greater than zero."];
        }

        var resolvedUserId = await ResolveUserIdAsync(ctx, request.UserId, userCache, ct);
        if (!resolvedUserId.HasValue || resolvedUserId.Value <= 0)
        {
            errors["userId"] = ["UserId (or SessionUid) is required and must be greater than zero."];
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        await using var conn = db.CreateWriteConnection();
        await conn.OpenAsync(ct);

        var active = await FetchActiveSessionAsync(conn, entityType!, entityId, resolvedUserId!.Value, tx: null, db.CommandTimeoutSeconds, ct);
        if (active is null)
        {
            return Results.Json(
                new
                {
                    error = "No active running clock found for this user and order.",
                    code = "NO_ACTIVE_CLOCK",
                    entityType,
                    entityId,
                    userId = resolvedUserId.Value
                },
                statusCode: StatusCodes.Status404NotFound);
        }

        return await StopSessionCoreAsync(
            ctx, conn, active.Id, request,
            db, outputCacheStore, snapshotCache, auditWriter, userCache, ct);
    }

    private static async Task<IResult> HandleStopClockByIdentifierAsync(
        HttpContext ctx,
        long? id,
        string? sessionUid,
        StopWorkClockRequest request,
        SqlConnectionFactory db,
        IOutputCacheStore outputCacheStore,
        WatermarkSnapshotCache snapshotCache,
        AuditWriter auditWriter,
        AuditUserCache userCache,
        CancellationToken ct)
    {
        if (id is null && string.IsNullOrWhiteSpace(sessionUid))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["sessionUid"] = ["Session ID or SessionUid is required."]
            });
        }

        await using var conn = db.CreateWriteConnection();
        await conn.OpenAsync(ct);

        var existing = id.HasValue
            ? await FetchSessionByIdAsync(conn, id.Value, tx: null, db.CommandTimeoutSeconds, ct)
            : await FetchSessionByUidAsync(conn, sessionUid!.Trim(), tx: null, db.CommandTimeoutSeconds, ct);

        if (existing is null)
        {
            return NotFoundSession(id?.ToString(CultureInfo.InvariantCulture) ?? sessionUid!);
        }

        return await StopSessionCoreAsync(
            ctx, conn, existing.Id, request,
            db, outputCacheStore, snapshotCache, auditWriter, userCache, ct);
    }

    private static async Task<IResult> StopSessionCoreAsync(
        HttpContext ctx,
        SqlConnection conn,
        long sessionId,
        StopWorkClockRequest request,
        SqlConnectionFactory db,
        IOutputCacheStore outputCacheStore,
        WatermarkSnapshotCache snapshotCache,
        AuditWriter auditWriter,
        AuditUserCache userCache,
        CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var stopNotes = NormalizeOptionalNotes(request.StopNotes ?? request.Notes, MaxNotesLength, "stopNotes", errors);
        var pauseReason = NormalizeOptionalNotes(request.PauseReason, MaxPauseReasonLength, "pauseReason", errors);

        DateTime? stoppedAtUtc = null;
        if (!string.IsNullOrWhiteSpace(request.StoppedAtUtc))
        {
            if (!TryParseBoundedUtcTimestamp(request.StoppedAtUtc, out var parsedStop))
            {
                errors["stoppedAtUtc"] = ["StoppedAtUtc must be a valid ISO-8601 timestamp from 2020 onward and not more than 15 minutes in the future."];
            }
            else
            {
                stoppedAtUtc = parsedStop;
            }
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var headerActor = await ResolveOrderModifiedByAsync(ctx, null, userCache, ct);

        WorkClockSessionDto? before = null;
        WorkClockSessionDto? updated = null;
        var changed = false;

        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            before = await FetchSessionByIdAsync(conn, sessionId, tx, db.CommandTimeoutSeconds, ct);
            if (before is null)
            {
                await tx.RollbackAsync(ct);
                return NotFoundSession(sessionId.ToString(CultureInfo.InvariantCulture));
            }

            if (string.Equals(before.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
            {
                await tx.RollbackAsync(ct);
                return Results.Json(
                    new
                    {
                        error = "Cannot stop a cancelled clock session.",
                        code = "SESSION_CANCELLED"
                    },
                    statusCode: StatusCodes.Status409Conflict);
            }

            if (string.Equals(before.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase))
            {
                var nextStopNotes = string.IsNullOrWhiteSpace(before.StopNotes) && !string.IsNullOrWhiteSpace(stopNotes)
                    ? stopNotes
                    : before.StopNotes;
                var nextPauseReason = string.IsNullOrWhiteSpace(before.PauseReason) && !string.IsNullOrWhiteSpace(pauseReason)
                    ? pauseReason
                    : before.PauseReason;

                if (!string.Equals(nextStopNotes, before.StopNotes, StringComparison.Ordinal) ||
                    !string.Equals(nextPauseReason, before.PauseReason, StringComparison.Ordinal))
                {
                    const string fillNotesSql = """
                        UPDATE dbo.WorkClockSessions
                        SET
                            StopNotes = @StopNotes,
                            PauseReason = @PauseReason,
                            ModifiedAtUtc = @NowUtc
                        WHERE Id = @Id;
                        """;

                    var fillParams = new DynamicParameters();
                    fillParams.Add("Id", before.Id, DbType.Int64);
                    fillParams.Add("StopNotes", nextStopNotes, DbType.String, size: MaxNotesLength);
                    fillParams.Add("PauseReason", nextPauseReason, DbType.String, size: MaxPauseReasonLength);
                    fillParams.Add("NowUtc", DateTime.UtcNow, DbType.DateTime2);
                    await conn.ExecuteAsync(new CommandDefinition(
                        fillNotesSql, fillParams, transaction: tx, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

                    changed = true;
                    updated = await FetchSessionByIdAsync(conn, before.Id, tx, db.CommandTimeoutSeconds, ct);
                    await tx.CommitAsync(ct);
                }
                else
                {
                    await tx.RollbackAsync(ct);
                    NormalizeSession(before, DateTime.UtcNow);
                    return Results.Ok(before);
                }
            }
            else
            {
                var startedUtc = DateTime.SpecifyKind(before.StartedAtUtc, DateTimeKind.Utc);
                var rawStopUtc = stoppedAtUtc ?? DateTime.UtcNow;
                var effectiveStopUtc = rawStopUtc < startedUtc ? startedUtc : rawStopUtc;
                var durationSeconds = (int)Math.Max(0, Math.Floor((effectiveStopUtc - startedUtc).TotalSeconds));

                const string stopSql = """
                    UPDATE dbo.WorkClockSessions
                    SET
                        Status = 'COMPLETED',
                        StoppedAtUtc = @StoppedAtUtc,
                        DurationSeconds = @DurationSeconds,
                        StopNotes = COALESCE(@StopNotes, StopNotes),
                        PauseReason = COALESCE(@PauseReason, PauseReason),
                        ModifiedAtUtc = @NowUtc
                    WHERE Id = @Id;
                    """;

                var sp = new DynamicParameters();
                sp.Add("Id", before.Id, DbType.Int64);
                sp.Add("StoppedAtUtc", effectiveStopUtc, DbType.DateTime2);
                sp.Add("DurationSeconds", durationSeconds, DbType.Int32);
                sp.Add("StopNotes", stopNotes, DbType.String, size: MaxNotesLength);
                sp.Add("PauseReason", pauseReason, DbType.String, size: MaxPauseReasonLength);
                sp.Add("NowUtc", DateTime.UtcNow, DbType.DateTime2);

                await conn.ExecuteAsync(new CommandDefinition(
                    stopSql, sp, transaction: tx, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

                await SyncLegacyOrderTimingSummaryAsync(conn, tx, before.EntityType, before.EntityId, headerActor ?? before.UserEmail ?? before.Username, db.CommandTimeoutSeconds, ct);
                updated = await FetchSessionByIdAsync(conn, before.Id, tx, db.CommandTimeoutSeconds, ct);
                changed = true;
                await tx.CommitAsync(ct);
            }
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }

        if (updated is null)
        {
            return NotFoundSession(sessionId.ToString(CultureInfo.InvariantCulture));
        }

        NormalizeSession(before!, DateTime.UtcNow);
        NormalizeSession(updated, DateTime.UtcNow);

        if (changed)
        {
            await EvictClockAndOrderCachesAsync(outputCacheStore, snapshotCache, updated.EntityType, ct);
            await WriteClockAuditAsync(ctx, "UPDATE", before, updated, auditWriter, userCache, ct);
        }

        return Results.Ok(updated);
    }

    private static async Task<IResult> HandleSyncClockAsync(
        HttpContext ctx,
        SyncWorkClockRequest request,
        SqlConnectionFactory db,
        IOutputCacheStore outputCacheStore,
        WatermarkSnapshotCache snapshotCache,
        AuditWriter auditWriter,
        AuditUserCache userCache,
        CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);

        var sessionUid = NormalizeOptionalSessionUid(request.SessionUid, errors);
        if (sessionUid is null)
        {
            errors["sessionUid"] = ["SessionUid is required."];
        }

        var entityType = NormalizeEntityType(request.EntityType);
        if (entityType is null)
        {
            errors["entityType"] = ["EntityType must be JOB_ORDER or SERVICE_ORDER."];
        }

        if (request.EntityId <= 0)
        {
            errors["entityId"] = ["EntityId must be greater than zero."];
        }

        if (request.UserId <= 0)
        {
            errors["userId"] = ["UserId must be greater than zero."];
        }

        var targetStatus = string.IsNullOrWhiteSpace(request.Status)
            ? (string.IsNullOrWhiteSpace(request.StoppedAtUtc) ? "RUNNING" : "COMPLETED")
            : NormalizeClockStatus(request.Status);

        if (targetStatus is null)
        {
            errors["status"] = ["Status must be RUNNING, COMPLETED, or CANCELLED."];
        }

        if (string.Equals(targetStatus, "RUNNING", StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(request.StoppedAtUtc))
        {
            errors["stoppedAtUtc"] = ["StoppedAtUtc must be null when status is RUNNING."];
        }

        DateTime? startedAtUtc = null;
        if (!string.IsNullOrWhiteSpace(request.StartedAtUtc))
        {
            if (!TryParseBoundedUtcTimestamp(request.StartedAtUtc, out var parsedStart))
            {
                errors["startedAtUtc"] = ["StartedAtUtc must be a valid ISO-8601 timestamp from 2020 onward and not more than 15 minutes in the future."];
            }
            else
            {
                startedAtUtc = parsedStart;
            }
        }

        DateTime? stoppedAtUtc = null;
        if (!string.IsNullOrWhiteSpace(request.StoppedAtUtc))
        {
            if (!TryParseBoundedUtcTimestamp(request.StoppedAtUtc, out var parsedStop))
            {
                errors["stoppedAtUtc"] = ["StoppedAtUtc must be a valid ISO-8601 timestamp from 2020 onward and not more than 15 minutes in the future."];
            }
            else
            {
                stoppedAtUtc = parsedStop;
            }
        }

        var startNotes = NormalizeOptionalNotes(request.StartNotes, MaxNotesLength, "startNotes", errors);
        var stopNotes = NormalizeOptionalNotes(request.StopNotes, MaxNotesLength, "stopNotes", errors);
        var pauseReason = NormalizeOptionalNotes(request.PauseReason, MaxPauseReasonLength, "pauseReason", errors);

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        await using var conn = db.CreateWriteConnection();
        await conn.OpenAsync(ct);

        var orderMeta = await FetchOrderMetaAsync(conn, entityType!, request.EntityId, tx: null, db.CommandTimeoutSeconds, ct);
        if (orderMeta is null)
        {
            return NotFoundOrder(entityType!, request.EntityId);
        }

        var userMeta = await FetchUserMetaAsync(conn, request.UserId, db.CommandTimeoutSeconds, ct);
        if (userMeta is null)
        {
            return NotFoundUser(request.UserId);
        }

        if (userMeta.Active != true)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["userId"] = [$"User #{request.UserId} is inactive."]
            });
        }

        var source = AuditRequestContext.ResolveSource(ctx);
        if (string.Equals(source, "API_V2", StringComparison.Ordinal))
        {
            source = "MOBILE_TECH_APP";
        }

        var orderActor = await ResolveOrderModifiedByAsync(ctx, userMeta.Email ?? request.UserId.ToString(CultureInfo.InvariantCulture), userCache, ct);

        var wasInserted = false;
        var wasUpdated = false;
        WorkClockSessionDto? before = null;
        WorkClockSessionDto? resultSession = null;

        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            before = await FetchSessionByUidAsync(conn, sessionUid!, tx, db.CommandTimeoutSeconds, ct);
            if (before is null)
            {
                if (string.Equals(targetStatus, "RUNNING", StringComparison.Ordinal))
                {
                    var active = await FetchActiveSessionAsync(conn, entityType!, request.EntityId, request.UserId, tx, db.CommandTimeoutSeconds, ct);
                    if (active is not null)
                    {
                        await tx.RollbackAsync(ct);
                        NormalizeSession(active, DateTime.UtcNow);
                        return AlreadyRunningConflictResult(active);
                    }
                }

                var nowUtc = DateTime.UtcNow;
                var effectiveStartUtc = startedAtUtc ?? nowUtc;
                DateTime? effectiveStopUtc = null;
                int? durationSeconds = null;

                if (!string.Equals(targetStatus, "RUNNING", StringComparison.Ordinal))
                {
                    var rawStopUtc = stoppedAtUtc ?? nowUtc;
                    effectiveStopUtc = rawStopUtc < effectiveStartUtc ? effectiveStartUtc : rawStopUtc;
                    durationSeconds = string.Equals(targetStatus, "CANCELLED", StringComparison.Ordinal)
                        ? 0
                        : (int)Math.Max(0, Math.Floor((effectiveStopUtc.Value - effectiveStartUtc).TotalSeconds));
                }

                const string insertSql = """
                    INSERT INTO dbo.WorkClockSessions (
                        SessionUid, EntityType, EntityId, UserId, Status,
                        StartedAtUtc, StoppedAtUtc, DurationSeconds,
                        StartNotes, StopNotes, PauseReason,
                        [Source], CreatedAtUtc, ModifiedAtUtc
                    )
                    OUTPUT INSERTED.Id
                    VALUES (
                        @SessionUid, @EntityType, @EntityId, @UserId, @Status,
                        @StartedAtUtc, @StoppedAtUtc, @DurationSeconds,
                        @StartNotes, @StopNotes, @PauseReason,
                        @Source, @NowUtc, @NowUtc
                    );
                    """;

                var ip = new DynamicParameters();
                ip.Add("SessionUid", sessionUid!, DbType.String, size: MaxSessionUidLength);
                ip.Add("EntityType", entityType!, DbType.AnsiString, size: 20);
                ip.Add("EntityId", request.EntityId, DbType.Int32);
                ip.Add("UserId", request.UserId, DbType.Int32);
                ip.Add("Status", targetStatus!, DbType.AnsiString, size: 20);
                ip.Add("StartedAtUtc", effectiveStartUtc, DbType.DateTime2);
                ip.Add("StoppedAtUtc", effectiveStopUtc, DbType.DateTime2);
                ip.Add("DurationSeconds", durationSeconds, DbType.Int32);
                ip.Add("StartNotes", startNotes, DbType.String, size: MaxNotesLength);
                ip.Add("StopNotes", stopNotes, DbType.String, size: MaxNotesLength);
                ip.Add("PauseReason", pauseReason, DbType.String, size: MaxPauseReasonLength);
                ip.Add("Source", source, DbType.AnsiString, size: 40);
                ip.Add("NowUtc", nowUtc, DbType.DateTime2);

                var newId = await conn.ExecuteScalarAsync<long>(
                    new CommandDefinition(insertSql, ip, transaction: tx, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

                await SyncLegacyOrderTimingSummaryAsync(conn, tx, entityType!, request.EntityId, orderActor, db.CommandTimeoutSeconds, ct);
                resultSession = await FetchSessionByIdAsync(conn, newId, tx, db.CommandTimeoutSeconds, ct);
                wasInserted = true;
                await tx.CommitAsync(ct);
            }
            else
            {
                if (!MatchesIdentity(before, entityType!, request.EntityId, request.UserId))
                {
                    await tx.RollbackAsync(ct);
                    return SessionUidConflictResult(sessionUid!);
                }

                var nowUtc = DateTime.UtcNow;
                var currentStatus = before.Status.ToUpperInvariant();

                if (currentStatus == "CANCELLED")
                {
                    var nextStopNotes = !string.IsNullOrWhiteSpace(stopNotes) ? stopNotes : before.StopNotes;
                    var nextPauseReason = !string.IsNullOrWhiteSpace(pauseReason) ? pauseReason : before.PauseReason;
                    if (!string.Equals(nextStopNotes, before.StopNotes, StringComparison.Ordinal) ||
                        !string.Equals(nextPauseReason, before.PauseReason, StringComparison.Ordinal))
                    {
                        const string updateNotesSql = """
                            UPDATE dbo.WorkClockSessions
                            SET StopNotes = @StopNotes, PauseReason = @PauseReason, ModifiedAtUtc = @NowUtc
                            WHERE Id = @Id;
                            """;
                        await conn.ExecuteAsync(new CommandDefinition(
                            updateNotesSql,
                            new { Id = before.Id, StopNotes = nextStopNotes, PauseReason = nextPauseReason, NowUtc = nowUtc },
                            transaction: tx,
                            commandTimeout: db.CommandTimeoutSeconds,
                            cancellationToken: ct));

                        wasUpdated = true;
                        resultSession = await FetchSessionByIdAsync(conn, before.Id, tx, db.CommandTimeoutSeconds, ct);
                        await tx.CommitAsync(ct);
                    }
                    else
                    {
                        await tx.RollbackAsync(ct);
                        resultSession = before;
                    }
                }
                else if (currentStatus == "COMPLETED")
                {
                    // Monotonic: COMPLETED never reopens to RUNNING. Update non-empty metadata if provided.
                    var nextStartNotes = !string.IsNullOrWhiteSpace(startNotes) ? startNotes : before.StartNotes;
                    var nextStopNotes = !string.IsNullOrWhiteSpace(stopNotes) ? stopNotes : before.StopNotes;
                    var nextPauseReason = !string.IsNullOrWhiteSpace(pauseReason) ? pauseReason : before.PauseReason;

                    if (!string.Equals(nextStartNotes, before.StartNotes, StringComparison.Ordinal) ||
                        !string.Equals(nextStopNotes, before.StopNotes, StringComparison.Ordinal) ||
                        !string.Equals(nextPauseReason, before.PauseReason, StringComparison.Ordinal))
                    {
                        const string updateCompletedSql = """
                            UPDATE dbo.WorkClockSessions
                            SET
                                StartNotes = @StartNotes,
                                StopNotes = @StopNotes,
                                PauseReason = @PauseReason,
                                ModifiedAtUtc = @NowUtc
                            WHERE Id = @Id;
                            """;
                        await conn.ExecuteAsync(new CommandDefinition(
                            updateCompletedSql,
                            new
                            {
                                Id = before.Id,
                                StartNotes = nextStartNotes,
                                StopNotes = nextStopNotes,
                                PauseReason = nextPauseReason,
                                NowUtc = nowUtc
                            },
                            transaction: tx,
                            commandTimeout: db.CommandTimeoutSeconds,
                            cancellationToken: ct));

                        wasUpdated = true;
                        resultSession = await FetchSessionByIdAsync(conn, before.Id, tx, db.CommandTimeoutSeconds, ct);
                        await tx.CommitAsync(ct);
                    }
                    else
                    {
                        await tx.RollbackAsync(ct);
                        resultSession = before;
                    }
                }
                else
                {
                    // Current status is RUNNING
                    if (string.Equals(targetStatus, "RUNNING", StringComparison.Ordinal))
                    {
                        var nextStartNotes = !string.IsNullOrWhiteSpace(startNotes) ? startNotes : before.StartNotes;
                        if (!string.Equals(nextStartNotes, before.StartNotes, StringComparison.Ordinal))
                        {
                            const string updateRunningSql = """
                                UPDATE dbo.WorkClockSessions
                                SET StartNotes = @StartNotes, ModifiedAtUtc = @NowUtc
                                WHERE Id = @Id;
                                """;
                            await conn.ExecuteAsync(new CommandDefinition(
                                updateRunningSql,
                                new { Id = before.Id, StartNotes = nextStartNotes, NowUtc = nowUtc },
                                transaction: tx,
                                commandTimeout: db.CommandTimeoutSeconds,
                                cancellationToken: ct));

                            wasUpdated = true;
                            resultSession = await FetchSessionByIdAsync(conn, before.Id, tx, db.CommandTimeoutSeconds, ct);
                            await tx.CommitAsync(ct);
                        }
                        else
                        {
                            await tx.RollbackAsync(ct);
                            resultSession = before;
                        }
                    }
                    else
                    {
                        var startedUtc = DateTime.SpecifyKind(before.StartedAtUtc, DateTimeKind.Utc);
                        var rawStopUtc = stoppedAtUtc ?? nowUtc;
                        var effectiveStopUtc = rawStopUtc < startedUtc ? startedUtc : rawStopUtc;
                        var durationSeconds = string.Equals(targetStatus, "CANCELLED", StringComparison.Ordinal)
                            ? 0
                            : (int)Math.Max(0, Math.Floor((effectiveStopUtc - startedUtc).TotalSeconds));

                        const string closeSql = """
                            UPDATE dbo.WorkClockSessions
                            SET
                                Status = @Status,
                                StoppedAtUtc = @StoppedAtUtc,
                                DurationSeconds = @DurationSeconds,
                                StartNotes = COALESCE(@StartNotes, StartNotes),
                                StopNotes = COALESCE(@StopNotes, StopNotes),
                                PauseReason = COALESCE(@PauseReason, PauseReason),
                                ModifiedAtUtc = @NowUtc
                            WHERE Id = @Id;
                            """;

                        var up = new DynamicParameters();
                        up.Add("Id", before.Id, DbType.Int64);
                        up.Add("Status", targetStatus!, DbType.AnsiString, size: 20);
                        up.Add("StoppedAtUtc", effectiveStopUtc, DbType.DateTime2);
                        up.Add("DurationSeconds", durationSeconds, DbType.Int32);
                        up.Add("StartNotes", startNotes, DbType.String, size: MaxNotesLength);
                        up.Add("StopNotes", stopNotes, DbType.String, size: MaxNotesLength);
                        up.Add("PauseReason", pauseReason, DbType.String, size: MaxPauseReasonLength);
                        up.Add("NowUtc", nowUtc, DbType.DateTime2);

                        await conn.ExecuteAsync(new CommandDefinition(
                            closeSql, up, transaction: tx, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

                        await SyncLegacyOrderTimingSummaryAsync(conn, tx, before.EntityType, before.EntityId, orderActor ?? before.UserEmail ?? before.Username, db.CommandTimeoutSeconds, ct);
                        resultSession = await FetchSessionByIdAsync(conn, before.Id, tx, db.CommandTimeoutSeconds, ct);
                        wasUpdated = true;
                        await tx.CommitAsync(ct);
                    }
                }
            }
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            await tx.RollbackAsync(ct);

            var existingByUid = await FetchSessionByUidAsync(conn, sessionUid!, tx: null, db.CommandTimeoutSeconds, ct);
            if (existingByUid is not null)
            {
                if (!MatchesIdentity(existingByUid, entityType!, request.EntityId, request.UserId))
                {
                    return SessionUidConflictResult(sessionUid!);
                }

                NormalizeSession(existingByUid, DateTime.UtcNow);
                return Results.Ok(existingByUid);
            }

            var active = await FetchActiveSessionAsync(conn, entityType!, request.EntityId, request.UserId, tx: null, db.CommandTimeoutSeconds, ct);
            if (active is not null)
            {
                NormalizeSession(active, DateTime.UtcNow);
                return AlreadyRunningConflictResult(active);
            }

            throw;
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }

        if (resultSession is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status500InternalServerError, title: "Failed to sync work clock session.");
        }

        NormalizeSession(resultSession, DateTime.UtcNow);
        if (wasInserted || wasUpdated)
        {
            if (before is not null)
            {
                NormalizeSession(before, DateTime.UtcNow);
            }

            await EvictClockAndOrderCachesAsync(outputCacheStore, snapshotCache, resultSession.EntityType, ct);
            await WriteClockAuditAsync(
                ctx,
                wasInserted ? "CREATE" : "UPDATE",
                wasInserted ? null : before,
                resultSession,
                auditWriter,
                userCache,
                ct);
        }

        return wasInserted
            ? Results.Created($"/api/v2/WorkClocks/{resultSession.Id}", resultSession)
            : Results.Ok(resultSession);
    }

    private static async Task<IResult> HandleCancelClockAsync(
        HttpContext ctx,
        long? id,
        string? sessionUid,
        CancelWorkClockRequest request,
        SqlConnectionFactory db,
        IOutputCacheStore outputCacheStore,
        WatermarkSnapshotCache snapshotCache,
        AuditWriter auditWriter,
        AuditUserCache userCache,
        CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var stopNotes = NormalizeOptionalNotes(request.StopNotes ?? request.Notes, MaxNotesLength, "stopNotes", errors);
        var pauseReason = NormalizeOptionalNotes(request.PauseReason, MaxPauseReasonLength, "pauseReason", errors);
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        await using var conn = db.CreateWriteConnection();
        await conn.OpenAsync(ct);

        var headerActor = await ResolveOrderModifiedByAsync(ctx, null, userCache, ct);

        WorkClockSessionDto? before = null;
        WorkClockSessionDto? updated = null;
        var changed = false;

        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            before = id.HasValue
                ? await FetchSessionByIdAsync(conn, id.Value, tx, db.CommandTimeoutSeconds, ct)
                : await FetchSessionByUidAsync(conn, sessionUid!.Trim(), tx, db.CommandTimeoutSeconds, ct);

            if (before is null)
            {
                await tx.RollbackAsync(ct);
                return NotFoundSession(id?.ToString(CultureInfo.InvariantCulture) ?? sessionUid ?? string.Empty);
            }

            if (string.Equals(before.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
            {
                var nextStopNotes = string.IsNullOrWhiteSpace(before.StopNotes) && !string.IsNullOrWhiteSpace(stopNotes)
                    ? stopNotes
                    : before.StopNotes;
                var nextPauseReason = string.IsNullOrWhiteSpace(before.PauseReason) && !string.IsNullOrWhiteSpace(pauseReason)
                    ? pauseReason
                    : before.PauseReason;

                if (!string.Equals(nextStopNotes, before.StopNotes, StringComparison.Ordinal) ||
                    !string.Equals(nextPauseReason, before.PauseReason, StringComparison.Ordinal))
                {
                    const string fillSql = """
                        UPDATE dbo.WorkClockSessions
                        SET StopNotes = @StopNotes, PauseReason = @PauseReason, ModifiedAtUtc = @NowUtc
                        WHERE Id = @Id;
                        """;
                    await conn.ExecuteAsync(new CommandDefinition(
                        fillSql,
                        new { Id = before.Id, StopNotes = nextStopNotes, PauseReason = nextPauseReason, NowUtc = DateTime.UtcNow },
                        transaction: tx,
                        commandTimeout: db.CommandTimeoutSeconds,
                        cancellationToken: ct));

                    changed = true;
                    updated = await FetchSessionByIdAsync(conn, before.Id, tx, db.CommandTimeoutSeconds, ct);
                    await tx.CommitAsync(ct);
                }
                else
                {
                    await tx.RollbackAsync(ct);
                    NormalizeSession(before, DateTime.UtcNow);
                    return Results.Ok(before);
                }
            }
            else
            {
                var nowUtc = DateTime.UtcNow;
                var startedUtc = DateTime.SpecifyKind(before.StartedAtUtc, DateTimeKind.Utc);
                var existingStopUtc = before.StoppedAtUtc.HasValue
                    ? DateTime.SpecifyKind(before.StoppedAtUtc.Value, DateTimeKind.Utc)
                    : (DateTime?)null;
                var effectiveStopUtc = existingStopUtc ?? (nowUtc < startedUtc ? startedUtc : nowUtc);

                const string cancelSql = """
                    UPDATE dbo.WorkClockSessions
                    SET
                        Status = 'CANCELLED',
                        StoppedAtUtc = @StoppedAtUtc,
                        DurationSeconds = 0,
                        StopNotes = COALESCE(@StopNotes, StopNotes),
                        PauseReason = COALESCE(@PauseReason, PauseReason),
                        ModifiedAtUtc = @NowUtc
                    WHERE Id = @Id;
                    """;

                var cp = new DynamicParameters();
                cp.Add("Id", before.Id, DbType.Int64);
                cp.Add("StoppedAtUtc", effectiveStopUtc, DbType.DateTime2);
                cp.Add("StopNotes", stopNotes, DbType.String, size: MaxNotesLength);
                cp.Add("PauseReason", pauseReason, DbType.String, size: MaxPauseReasonLength);
                cp.Add("NowUtc", nowUtc, DbType.DateTime2);

                await conn.ExecuteAsync(new CommandDefinition(
                    cancelSql, cp, transaction: tx, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

                await SyncLegacyOrderTimingSummaryAsync(conn, tx, before.EntityType, before.EntityId, headerActor ?? before.UserEmail ?? before.Username, db.CommandTimeoutSeconds, ct);
                updated = await FetchSessionByIdAsync(conn, before.Id, tx, db.CommandTimeoutSeconds, ct);
                changed = true;
                await tx.CommitAsync(ct);
            }
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }

        if (updated is null)
        {
            return NotFoundSession(id?.ToString(CultureInfo.InvariantCulture) ?? sessionUid ?? string.Empty);
        }

        NormalizeSession(before!, DateTime.UtcNow);
        NormalizeSession(updated, DateTime.UtcNow);

        if (changed)
        {
            await EvictClockAndOrderCachesAsync(outputCacheStore, snapshotCache, updated.EntityType, ct);
            await WriteClockAuditAsync(ctx, "UPDATE", before, updated, auditWriter, userCache, ct);
        }

        return Results.Ok(updated);
    }

    private static async Task<IResult> HandlePatchNotesAsync(
        HttpContext ctx,
        long id,
        UpdateWorkClockNotesRequest request,
        SqlConnectionFactory db,
        IOutputCacheStore outputCacheStore,
        AuditWriter auditWriter,
        AuditUserCache userCache,
        CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var hasStartNotes = request.StartNotes is not null;
        var hasStopNotes = request.StopNotes is not null;
        var hasPauseReason = request.PauseReason is not null;

        if (!hasStartNotes && !hasStopNotes && !hasPauseReason)
        {
            errors["body"] = ["Provide at least one of startNotes, stopNotes, or pauseReason."];
        }

        var startNotes = NormalizeOptionalNotes(request.StartNotes, MaxNotesLength, "startNotes", errors);
        var stopNotes = NormalizeOptionalNotes(request.StopNotes, MaxNotesLength, "stopNotes", errors);
        var pauseReason = NormalizeOptionalNotes(request.PauseReason, MaxPauseReasonLength, "pauseReason", errors);

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        await using var conn = db.CreateWriteConnection();
        await conn.OpenAsync(ct);

        var before = await FetchSessionByIdAsync(conn, id, tx: null, db.CommandTimeoutSeconds, ct);
        if (before is null)
        {
            return NotFoundSession(id.ToString(CultureInfo.InvariantCulture));
        }

        var nextStartNotes = hasStartNotes ? startNotes : before.StartNotes;
        var nextStopNotes = hasStopNotes ? stopNotes : before.StopNotes;
        var nextPauseReason = hasPauseReason ? pauseReason : before.PauseReason;

        if (string.Equals(nextStartNotes, before.StartNotes, StringComparison.Ordinal) &&
            string.Equals(nextStopNotes, before.StopNotes, StringComparison.Ordinal) &&
            string.Equals(nextPauseReason, before.PauseReason, StringComparison.Ordinal))
        {
            NormalizeSession(before, DateTime.UtcNow);
            return Results.Ok(before);
        }

        const string updateSql = """
            UPDATE dbo.WorkClockSessions
            SET
                StartNotes = @StartNotes,
                StopNotes = @StopNotes,
                PauseReason = @PauseReason,
                ModifiedAtUtc = @NowUtc
            WHERE Id = @Id;
            """;

        var p = new DynamicParameters();
        p.Add("Id", id, DbType.Int64);
        p.Add("StartNotes", nextStartNotes, DbType.String, size: MaxNotesLength);
        p.Add("StopNotes", nextStopNotes, DbType.String, size: MaxNotesLength);
        p.Add("PauseReason", nextPauseReason, DbType.String, size: MaxPauseReasonLength);
        p.Add("NowUtc", DateTime.UtcNow, DbType.DateTime2);

        await conn.ExecuteAsync(new CommandDefinition(updateSql, p, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

        var updated = await FetchSessionByIdAsync(conn, id, tx: null, db.CommandTimeoutSeconds, ct);
        if (updated is null)
        {
            return NotFoundSession(id.ToString(CultureInfo.InvariantCulture));
        }

        NormalizeSession(before, DateTime.UtcNow);
        NormalizeSession(updated, DateTime.UtcNow);

        await outputCacheStore.EvictByTagAsync(WorkClocksCacheTag, ct);
        await WriteClockAuditAsync(ctx, "UPDATE", before, updated, auditWriter, userCache, ct);

        return Results.Ok(updated);
    }

    private static async Task<string?> ResolveOrderModifiedByAsync(
        HttpContext ctx,
        string? fallbackActor,
        AuditUserCache userCache,
        CancellationToken ct)
    {
        var actor = await AuditRequestContext.ResolveActorAsync(ctx, fallbackActor, userCache, ct);
        var label = !string.IsNullOrWhiteSpace(actor.ActorEmail)
            ? actor.ActorEmail.Trim()
            : (!string.IsNullOrWhiteSpace(actor.ActorName) ? actor.ActorName.Trim() : null);
        return string.IsNullOrWhiteSpace(label) ? null : label;
    }

    private static async Task SyncLegacyOrderTimingSummaryAsync(
        SqlConnection conn,
        SqlTransaction tx,
        string entityType,
        int entityId,
        string? actorDisplay,
        int commandTimeoutSeconds,
        CancellationToken ct)
    {
        const string aggSql = """
            SELECT
                COUNT(*) AS SessionCount,
                ISNULL(SUM(CASE WHEN Status = 'RUNNING' THEN 1 ELSE 0 END), 0) AS RunningCount,
                MIN(StartedAtUtc) AS FirstStartUtc,
                MAX(StoppedAtUtc) AS LatestStopUtc,
                ISNULL(SUM(CASE WHEN Status = 'COMPLETED' THEN CAST(ISNULL(DurationSeconds, 0) AS BIGINT) ELSE 0 END), 0) AS TotalCompletedSeconds
            FROM dbo.WorkClockSessions
            WHERE EntityType = @EntityType
              AND EntityId = @EntityId
              AND Status <> 'CANCELLED';
            """;

        var agg = await conn.QuerySingleAsync<OrderTimingAggRow>(
            new CommandDefinition(aggSql, new { EntityType = entityType, EntityId = entityId }, transaction: tx, commandTimeout: commandTimeoutSeconds, cancellationToken: ct));

        DateTime? startManila = agg.FirstStartUtc.HasValue
            ? ConvertUtcToManila(DateTime.SpecifyKind(agg.FirstStartUtc.Value, DateTimeKind.Utc))
            : null;

        DateTime? effectiveEndManila = agg.RunningCount == 0 && agg.LatestStopUtc.HasValue
            ? ConvertUtcToManila(DateTime.SpecifyKind(agg.LatestStopUtc.Value, DateTimeKind.Utc))
            : null;

        var manilaNow = ManilaTime.Now();
        var trimmedActor = string.IsNullOrWhiteSpace(actorDisplay) ? null : actorDisplay.Trim();

        if (string.Equals(entityType, "JOB_ORDER", StringComparison.Ordinal))
        {
            var totalSec = Math.Max(0L, agg.TotalCompletedSeconds);
            var durationText = agg.SessionCount == 0
                ? "0.0"
                : $"{totalSec / 3600:D2}:{(totalSec % 3600) / 60:D2}:{totalSec % 60:D2}";

            var joActor = trimmedActor is null ? null : (trimmedActor.Length <= 255 ? trimmedActor : trimmedActor[..255]);

            const string updateJoSql = """
                UPDATE dbo.JobOrder
                SET
                    StartTimeStamp = @StartManila,
                    EndTimeStamp = @EndManila,
                    Duration = @DurationText,
                    ModifiedDate = @ManilaNow,
                    ModifiedBy = COALESCE(NULLIF(@Actor, N''), ModifiedBy)
                WHERE Id = @EntityId;
                """;

            var p = new DynamicParameters();
            p.Add("EntityId", entityId, DbType.Int32);
            p.Add("StartManila", startManila, DbType.DateTime);
            p.Add("EndManila", effectiveEndManila, DbType.DateTime);
            p.Add("DurationText", durationText, DbType.String, size: 100);
            p.Add("ManilaNow", manilaNow, DbType.DateTime);
            p.Add("Actor", joActor, DbType.String, size: 255);

            await conn.ExecuteAsync(new CommandDefinition(
                updateJoSql, p, transaction: tx, commandTimeout: commandTimeoutSeconds, cancellationToken: ct));
        }
        else
        {
            // Never write to dbo.ServiceOrders.Duration because its legacy SQL column type is datetime.
            var soActor = trimmedActor is null ? null : (trimmedActor.Length <= 100 ? trimmedActor : trimmedActor[..100]);

            const string updateSoSql = """
                UPDATE dbo.ServiceOrders
                SET
                    StartTimeStamp = @StartManila,
                    StopTimeStamp = @EndManila,
                    ModifiedDate = @ManilaNow,
                    ModifiedBy = COALESCE(NULLIF(@Actor, N''), ModifiedBy)
                WHERE id = @EntityId;
                """;

            var p = new DynamicParameters();
            p.Add("EntityId", entityId, DbType.Int32);
            p.Add("StartManila", startManila, DbType.DateTime);
            p.Add("EndManila", effectiveEndManila, DbType.DateTime);
            p.Add("ManilaNow", manilaNow, DbType.DateTime);
            p.Add("Actor", soActor, DbType.String, size: 100);

            await conn.ExecuteAsync(new CommandDefinition(
                updateSoSql, p, transaction: tx, commandTimeout: commandTimeoutSeconds, cancellationToken: ct));
        }
    }

    private static Task<WorkClockSessionDto?> FetchSessionByIdAsync(
        SqlConnection conn,
        long id,
        SqlTransaction? tx,
        int timeoutSeconds,
        CancellationToken ct)
    {
        var sql = $"""
            SELECT TOP 1 {SessionSelectColumns}
            {SessionFromJoins}
            WHERE s.Id = @Id;
            """;
        return conn.QueryFirstOrDefaultAsync<WorkClockSessionDto>(
            new CommandDefinition(sql, new { Id = id }, transaction: tx, commandTimeout: timeoutSeconds, cancellationToken: ct));
    }

    private static Task<WorkClockSessionDto?> FetchSessionByUidAsync(
        SqlConnection conn,
        string sessionUid,
        SqlTransaction? tx,
        int timeoutSeconds,
        CancellationToken ct)
    {
        var sql = $"""
            SELECT TOP 1 {SessionSelectColumns}
            {SessionFromJoins}
            WHERE s.SessionUid = @SessionUid;
            """;
        return conn.QueryFirstOrDefaultAsync<WorkClockSessionDto>(
            new CommandDefinition(sql, new { SessionUid = sessionUid }, transaction: tx, commandTimeout: timeoutSeconds, cancellationToken: ct));
    }

    private static Task<WorkClockSessionDto?> FetchActiveSessionAsync(
        SqlConnection conn,
        string entityType,
        int entityId,
        int userId,
        SqlTransaction? tx,
        int timeoutSeconds,
        CancellationToken ct)
    {
        var sql = $"""
            SELECT TOP 1 {SessionSelectColumns}
            {SessionFromJoins}
            WHERE s.EntityType = @EntityType
              AND s.EntityId = @EntityId
              AND s.UserId = @UserId
              AND s.Status = 'RUNNING';
            """;
        return conn.QueryFirstOrDefaultAsync<WorkClockSessionDto>(
            new CommandDefinition(
                sql,
                new { EntityType = entityType, EntityId = entityId, UserId = userId },
                transaction: tx,
                commandTimeout: timeoutSeconds,
                cancellationToken: ct));
    }

    private static Task<OrderMetaRow?> FetchOrderMetaAsync(
        SqlConnection conn,
        string entityType,
        int entityId,
        SqlTransaction? tx,
        int timeoutSeconds,
        CancellationToken ct)
    {
        var sql = string.Equals(entityType, "JOB_ORDER", StringComparison.Ordinal)
            ? """
              SELECT TOP 1
                  Id AS EntityId,
                  COALESCE(NULLIF(AccountNo, N''), NULLIF(ApplicationId, N''), CAST(Id AS nvarchar(20))) AS OrderReference,
                  NULLIF(LTRIM(RTRIM(CONCAT(COALESCE(FirstName, N''), N' ', COALESCE(LastName, N'')))), N'') AS CustomerName,
                  COALESCE(NULLIF(OnsiteStatus, N''), NULLIF(Status, N'')) AS OrderStatus,
                  Status AS PrimaryStatus,
                  OnsiteStatus AS SecondaryStatus
              FROM dbo.JobOrder
              WHERE Id = @EntityId;
              """
            : """
              SELECT TOP 1
                  id AS EntityId,
                  COALESCE(NULLIF(accountNumber, N''), CAST(id AS nvarchar(20))) AS OrderReference,
                  NULLIF(LTRIM(RTRIM(FullName)), N'') AS CustomerName,
                  COALESCE(NULLIF(VisitStatus, N''), NULLIF(SupportStatus, N'')) AS OrderStatus,
                  SupportStatus AS PrimaryStatus,
                  VisitStatus AS SecondaryStatus
              FROM dbo.ServiceOrders
              WHERE id = @EntityId;
              """;

        return conn.QueryFirstOrDefaultAsync<OrderMetaRow>(
            new CommandDefinition(sql, new { EntityId = entityId }, transaction: tx, commandTimeout: timeoutSeconds, cancellationToken: ct));
    }

    private static bool IsStartClockBlockedForJobOrder(string entityType, OrderMetaRow orderMeta, out string blockedStatus)
    {
        blockedStatus = string.Empty;
        if (!string.Equals(entityType, "JOB_ORDER", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var raw in new[] { orderMeta.PrimaryStatus, orderMeta.SecondaryStatus })
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var trimmed = raw.Trim();
            if (string.Equals(trimmed, "Activated", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmed, "Completed", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmed, "Done", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmed, "Cancelled", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmed, "Canceled", StringComparison.OrdinalIgnoreCase))
            {
                blockedStatus = trimmed;
                return true;
            }
        }

        return false;
    }

    private static Task<UserMetaRow?> FetchUserMetaAsync(
        SqlConnection conn,
        int userId,
        int timeoutSeconds,
        CancellationToken ct)
    {
        const string sql = """
            SELECT TOP 1
                id AS Id,
                active AS Active,
                email AS Email
            FROM dbo.[User]
            WHERE id = @UserId;
            """;

        return conn.QueryFirstOrDefaultAsync<UserMetaRow>(
            new CommandDefinition(sql, new { UserId = userId }, commandTimeout: timeoutSeconds, cancellationToken: ct));
    }

    private static async Task<int?> ResolveUserIdAsync(
        HttpContext ctx,
        int? explicitUserId,
        AuditUserCache userCache,
        CancellationToken ct)
    {
        if (explicitUserId.HasValue)
        {
            return explicitUserId.Value;
        }

        var actor = await AuditRequestContext.ResolveActorAsync(ctx, null, userCache, ct);
        if (int.TryParse(actor.ActorId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
        {
            return parsed;
        }

        return null;
    }

    private static async Task EvictClockAndOrderCachesAsync(
        IOutputCacheStore outputCacheStore,
        WatermarkSnapshotCache snapshotCache,
        string entityType,
        CancellationToken ct)
    {
        await outputCacheStore.EvictByTagAsync(WorkClocksCacheTag, ct);

        if (string.Equals(entityType, "JOB_ORDER", StringComparison.Ordinal))
        {
            await outputCacheStore.EvictByTagAsync(JobOrdersEndpoints.JobOrdersCacheTag, ct);
            snapshotCache.Invalidate("JobOrders");
        }
        else
        {
            await outputCacheStore.EvictByTagAsync(ServiceOrdersEndpoints.ServiceOrdersCacheTag, ct);
            snapshotCache.Invalidate("ServiceOrders");
        }
    }

    private static async Task WriteClockAuditAsync(
        HttpContext ctx,
        string action,
        WorkClockSessionDto? before,
        WorkClockSessionDto after,
        AuditWriter auditWriter,
        AuditUserCache userCache,
        CancellationToken ct)
    {
        var beforeDict = before is null ? null : ToAuditDict(before);
        var afterDict = ToAuditDict(after);
        var diff = AuditWriter.BuildChangesJson(beforeDict, afterDict, action);

        if (diff.ChangedFieldNames.Count == 0)
        {
            return;
        }

        var actor = await AuditRequestContext.ResolveActorAsync(
            ctx,
            after.UserEmail ?? after.UserId.ToString(CultureInfo.InvariantCulture),
            userCache,
            ct);

        await auditWriter.WriteDirectAsync(
            new AuditLogInsert(
                EntityName: "WorkClockSessions",
                RecordId: after.Id.ToString(CultureInfo.InvariantCulture),
                RecordKey: after.SessionUid,
                SecondaryKey: $"{after.EntityType}:{after.EntityId}",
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

    private static Dictionary<string, object?> ToAuditDict(WorkClockSessionDto dto) => new(StringComparer.Ordinal)
    {
        ["SessionUid"] = dto.SessionUid,
        ["EntityType"] = dto.EntityType,
        ["EntityId"] = dto.EntityId,
        ["UserId"] = dto.UserId,
        ["Status"] = dto.Status,
        ["StartedAtUtc"] = dto.StartedAtUtc,
        ["StoppedAtUtc"] = dto.StoppedAtUtc,
        ["DurationSeconds"] = dto.DurationSeconds,
        ["StartNotes"] = dto.StartNotes,
        ["StopNotes"] = dto.StopNotes,
        ["PauseReason"] = dto.PauseReason,
        ["Source"] = dto.Source
    };

    private static void NormalizeSessions(List<WorkClockSessionDto> items, DateTime utcNow)
    {
        foreach (var item in items)
        {
            NormalizeSession(item, utcNow);
        }
    }

    private static void NormalizeSession(WorkClockSessionDto dto, DateTime utcNow)
    {
        dto.StartedAtUtc = DateTime.SpecifyKind(dto.StartedAtUtc, DateTimeKind.Utc);
        if (dto.StoppedAtUtc.HasValue)
        {
            dto.StoppedAtUtc = DateTime.SpecifyKind(dto.StoppedAtUtc.Value, DateTimeKind.Utc);
        }

        dto.CreatedAtUtc = DateTime.SpecifyKind(dto.CreatedAtUtc, DateTimeKind.Utc);
        dto.ModifiedAtUtc = DateTime.SpecifyKind(dto.ModifiedAtUtc, DateTimeKind.Utc);

        dto.ElapsedSeconds = string.Equals(dto.Status, "RUNNING", StringComparison.OrdinalIgnoreCase)
            ? (int)Math.Max(0, Math.Floor((utcNow - dto.StartedAtUtc).TotalSeconds))
            : (dto.DurationSeconds ?? 0);
    }

    private static string? NormalizeEntityType(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return raw.Trim().Replace("-", "_", StringComparison.Ordinal).ToUpperInvariant() switch
        {
            "JO" or "JOB_ORDER" or "JOBORDER" or "JOB_ORDERS" or "JOBORDERS" => "JOB_ORDER",
            "SO" or "SERVICE_ORDER" or "SERVICEORDER" or "SERVICE_ORDERS" or "SERVICEORDERS" => "SERVICE_ORDER",
            _ => null
        };
    }

    private static string? NormalizeClockStatus(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return raw.Trim().ToUpperInvariant() switch
        {
            "RUNNING" => "RUNNING",
            "COMPLETED" => "COMPLETED",
            "CANCELLED" or "CANCELED" => "CANCELLED",
            _ => null
        };
    }

    private static string? NormalizeOptionalSessionUid(string? raw, Dictionary<string, string[]> errors)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length > MaxSessionUidLength)
        {
            errors["sessionUid"] = [$"SessionUid must not exceed {MaxSessionUidLength} characters."];
            return null;
        }

        return trimmed;
    }

    private static string? NormalizeOptionalNotes(
        string? raw,
        int maxLength,
        string fieldName,
        Dictionary<string, string[]> errors)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length > maxLength)
        {
            errors[fieldName] = [$"{fieldName} must not exceed {maxLength} characters."];
            return null;
        }

        return trimmed;
    }

    private static bool TryParseUtcTimestamp(string raw, out DateTime? utcDateTime)
    {
        if (!DateTimeOffset.TryParse(
                raw.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal | DateTimeStyles.AllowWhiteSpaces,
                out var dto))
        {
            utcDateTime = null;
            return false;
        }

        utcDateTime = DateTime.SpecifyKind(dto.UtcDateTime, DateTimeKind.Utc);
        return true;
    }

    private static bool TryParseBoundedUtcTimestamp(string raw, out DateTime utcDateTime)
    {
        if (!TryParseUtcTimestamp(raw, out var parsed) || !parsed.HasValue)
        {
            utcDateTime = default;
            return false;
        }

        var maxAllowedUtc = DateTime.UtcNow.AddMinutes(15);
        if (parsed.Value < MinAllowedTimestampUtc || parsed.Value > maxAllowedUtc)
        {
            utcDateTime = default;
            return false;
        }

        utcDateTime = parsed.Value;
        return true;
    }

    private static DateTime ConvertUtcToManila(DateTime utcDateTime) =>
        ManilaTime.ConvertUtcToManila(utcDateTime);

    private static bool MatchesIdentity(WorkClockSessionDto existing, string entityType, int entityId, int userId) =>
        string.Equals(existing.EntityType, entityType, StringComparison.OrdinalIgnoreCase) &&
        existing.EntityId == entityId &&
        existing.UserId == userId;

    private static async Task<(T? Value, IResult? Error)> ReadOptionalJsonBodyAsync<T>(HttpContext ctx, CancellationToken ct)
        where T : class
    {
        if (ctx.Request.ContentLength is 0)
        {
            return (null, null);
        }

        using var reader = new StreamReader(ctx.Request.Body);
        var raw = await reader.ReadToEndAsync(ct);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (null, null);
        }

        try
        {
            var value = JsonSerializer.Deserialize<T>(raw, BodyJsonOptions);
            return (value, null);
        }
        catch (JsonException)
        {
            return (null, Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid JSON request body."));
        }
    }

    private static async Task<(T? Value, IResult? Error)> ReadRequiredJsonBodyAsync<T>(HttpContext ctx, CancellationToken ct)
        where T : class
    {
        var (value, error) = await ReadOptionalJsonBodyAsync<T>(ctx, ct);
        if (error is not null)
        {
            return (null, error);
        }

        if (value is null)
        {
            return (null, Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "JSON request body is required."));
        }

        return (value, null);
    }

    private static IResult AlreadyRunningConflictResult(WorkClockSessionDto activeSession) =>
        Results.Json(
            new
            {
                error = "A work clock session is already running for this user and order.",
                code = "ALREADY_RUNNING",
                activeSession
            },
            statusCode: StatusCodes.Status409Conflict);

    private static IResult SessionUidConflictResult(string sessionUid) =>
        Results.Json(
            new
            {
                error = $"SessionUid '{sessionUid}' already exists for a different order or user.",
                code = "SESSION_UID_CONFLICT"
            },
            statusCode: StatusCodes.Status409Conflict);

    private static IResult NotFoundOrder(string entityType, int entityId) =>
        Results.Problem(
            statusCode: StatusCodes.Status404NotFound,
            title: entityType == "JOB_ORDER" ? "Job Order not found" : "Service Order not found",
            detail: $"{(entityType == "JOB_ORDER" ? "JobOrder" : "ServiceOrder")} #{entityId} was not found.");

    private static IResult NotFoundUser(int userId) =>
        Results.Problem(
            statusCode: StatusCodes.Status404NotFound,
            title: "User not found",
            detail: $"User #{userId} was not found.");

    private static IResult NotFoundSession(string key) =>
        Results.Problem(
            statusCode: StatusCodes.Status404NotFound,
            title: "Work clock session not found",
            detail: $"Work clock session '{key}' was not found.");

    private sealed class HistoryCountsRow
    {
        public int TotalCount { get; set; }
        public long TotalDurationSeconds { get; set; }
    }

    private sealed class OrderTimingAggRow
    {
        public int SessionCount { get; set; }
        public int RunningCount { get; set; }
        public DateTime? FirstStartUtc { get; set; }
        public DateTime? LatestStopUtc { get; set; }
        public long TotalCompletedSeconds { get; set; }
    }

    private sealed class OrderMetaRow
    {
        public int EntityId { get; set; }
        public string? OrderReference { get; set; }
        public string? CustomerName { get; set; }
        public string? OrderStatus { get; set; }
        public string? PrimaryStatus { get; set; }
        public string? SecondaryStatus { get; set; }
    }

    private sealed class UserMetaRow
    {
        public int Id { get; set; }
        public bool? Active { get; set; }
        public string? Email { get; set; }
    }
}
