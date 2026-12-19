using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Data.SqlClient;
using SwitchReadApi.Audit;
using SwitchReadApi.Common;
using SwitchReadApi.Models;
using SwitchReadApi.Services;

namespace SwitchReadApi.Endpoints;

public static class GpsEndpoints
{
    public const string GpsLiveCacheTag = "gps-live";
    public const string GpsConfigCacheTag = "gps-config";

    public static bool RequiresBearerAuthCheck(HttpRequest req)
    {
        var path = req.Path.Value;
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        var normalized = path.Length > 1 ? path.TrimEnd('/') : path;
        if (string.Equals(normalized, "/api/v2/gps/config", StringComparison.OrdinalIgnoreCase))
        {
            return HttpMethods.IsGet(req.Method) || HttpMethods.IsHead(req.Method);
        }

        if (string.Equals(normalized, "/api/v2/gps/pings/batch", StringComparison.OrdinalIgnoreCase))
        {
            return HttpMethods.IsPost(req.Method);
        }

        return false;
    }

    public static void MapGpsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v2/gps").WithTags("GPS v2");

        group.MapPost("/pings/batch", async (
            HttpContext ctx,
            IGpsRepository repo,
            IOutputCacheStore outputCacheStore,
            CancellationToken ct) =>
        {
            var tokenClaims = ctx.Items.TryGetValue(GpsBearerAuthService.ClaimsItemKey, out var rawClaims)
                ? rawClaims as GpsTokenClaims
                : null;

            var headerActor = FirstNonEmpty(
                HeaderVal(ctx.Request.Headers, "X-Actor-Email"),
                HeaderVal(ctx.Request.Headers, "X-User-Email"),
                HeaderVal(ctx.Request.Headers, "X-Actor-Id"));

            int? headerActorId = null;
            var rawActorIdHeader = HeaderVal(ctx.Request.Headers, "X-Actor-Id");
            if (!string.IsNullOrWhiteSpace(rawActorIdHeader) &&
                int.TryParse(rawActorIdHeader, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedActorId) &&
                parsedActorId > 0)
            {
                headerActorId = parsedActorId;
            }

            GpsActorResolution actor;
            try
            {
                actor = await repo.ResolveActiveUserAsync(headerActor, headerActorId, tokenClaims, ct);
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return SchemaNotReadyProblem();
            }

            if (!actor.Allowed)
            {
                return actor.FailureResult!;
            }

            var parseResult = await GpsBatchParser.ParseEnvelopeAsync(ctx.Request, ct);
            if (!parseResult.Succeeded || parseResult.Envelope is null)
            {
                return parseResult.ErrorResult!;
            }

            using var envelope = parseResult.Envelope;

            TechGpsConfigDto config;
            try
            {
                config = await repo.ReadConfigAsync(ct);
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return SchemaNotReadyProblem();
            }

            if (!config.SchemaReady)
            {
                return SchemaNotReadyProblem();
            }

            var utcNow = DateTime.UtcNow;
            var pingCount = envelope.PingsElement.GetArrayLength();
            if (!config.TrackingEnabled)
            {
                return Results.Ok(new GpsBatchIngestResponse(
                    Accepted: 0,
                    SkippedDuplicates: 0,
                    Rejected: pingCount,
                    LiveUpdated: false,
                    ServerTimeUtc: utcNow,
                    RecommendedIntervalSeconds: config.StationaryHeartbeatSeconds,
                    RejectionReasons: ["GPS tracking is currently disabled by administrator."]));
            }

            var normalized = GpsBatchParser.NormalizeBatch(envelope.PingsElement, config, utcNow);
            if (normalized.ExceedsMaxBatch)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["pings"] = [$"Batch size cannot exceed {GpsBatchParser.MaxHardBatchSize} pings per request."]
                });
            }

            if (normalized.OrderedPings.Count == 0)
            {
                return Results.Ok(new GpsBatchIngestResponse(
                    Accepted: 0,
                    SkippedDuplicates: normalized.IntraBatchDuplicates,
                    Rejected: normalized.RejectedCount,
                    LiveUpdated: false,
                    ServerTimeUtc: utcNow,
                    RecommendedIntervalSeconds: config.MovingIntervalSeconds,
                    RejectionReasons: normalized.RejectionReasons));
            }

            try
            {
                var ingest = await repo.IngestBatchAsync(
                    actor.UserId,
                    normalized.OrderedPings,
                    envelope.HeartbeatOnly,
                    ct);

                if (ingest.LiveUpdated)
                {
                    await outputCacheStore.EvictByTagAsync(GpsLiveCacheTag, ct);
                }

                return Results.Ok(new GpsBatchIngestResponse(
                    Accepted: ingest.InsertedCount,
                    SkippedDuplicates: normalized.IntraBatchDuplicates + ingest.DbDuplicates,
                    Rejected: normalized.RejectedCount,
                    LiveUpdated: ingest.LiveUpdated,
                    ServerTimeUtc: utcNow,
                    RecommendedIntervalSeconds: envelope.HeartbeatOnly
                        ? config.StationaryHeartbeatSeconds
                        : config.MovingIntervalSeconds,
                    RejectionReasons: normalized.RejectionReasons));
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return SchemaNotReadyProblem();
            }
        })
        .Accepts<GpsBatchIngestRequest>("application/json")
        .WithSummary("Batch-ingest technician GPS breadcrumbs and atomically update live fleet location (v2)")
        .Produces<GpsBatchIngestResponse>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden);

        group.MapGet("/live", async (
            IGpsRepository repo,
            [FromQuery] int? teamId,
            [FromQuery] int? userId,
            [FromQuery] string? status,
            [FromQuery] string? search,
            [FromQuery] string? bbox,
            CancellationToken ct) =>
        {
            try
            {
                var response = await repo.GetLiveLocationsAsync(teamId, userId, status, search, bbox, ct);
                return Results.Ok(response);
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return Results.Ok(new GpsLiveResponse(
                    SchemaReady: false,
                    LiveStaleMinutes: 5,
                    GeneratedAtUtc: DateTime.UtcNow,
                    Items: []));
            }
        })
        .CacheOutput("GpsLiveList")
        .WithSummary("Get live fleet GPS locations joined with user, team, and active Work Clock info (v2)")
        .Produces<GpsLiveResponse>(StatusCodes.Status200OK);

        group.MapGet("/routes/{userId:int}", async (
            int userId,
            IGpsRepository repo,
            [FromQuery] string? date,
            [FromQuery] DateTime? fromUtc,
            [FromQuery] DateTime? toUtc,
            [FromQuery] int? maxPoints,
            [FromQuery] bool? simplify,
            CancellationToken ct) =>
        {
            if (userId <= 0)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["userId"] = ["Valid technician user ID is required."]
                });
            }

            if (!GpsGeometryHelper.TryParseManilaDateRange(date, out var routeDate, out var rangeStartUtc, out var rangeEndUtc))
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["date"] = ["Date must use YYYY-MM-DD format."]
                });
            }

            if (fromUtc.HasValue)
            {
                rangeStartUtc = SqlGpsRepository.EnsureUtc(fromUtc.Value);
            }

            if (toUtc.HasValue)
            {
                rangeEndUtc = SqlGpsRepository.EnsureUtc(toUtc.Value);
            }

            var targetMaxPoints = Math.Clamp(maxPoints ?? 1500, 50, 5000);
            var shouldSimplify = simplify ?? true;

            try
            {
                var route = await repo.GetRouteAsync(
                    userId,
                    routeDate,
                    rangeStartUtc,
                    rangeEndUtc,
                    targetMaxPoints,
                    shouldSimplify,
                    ct);
                return Results.Ok(route);
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return SchemaNotReadyProblem();
            }
        })
        .WithSummary("Get simplified route replay points, stops, and polyline for a technician on a date (v2)")
        .Produces<TechGpsRouteResponse>(StatusCodes.Status200OK)
        .ProducesValidationProblem();

        group.MapGet("/summary", async (
            IGpsRepository repo,
            [FromQuery] string? fromDate,
            [FromQuery] string? toDate,
            [FromQuery] int? teamId,
            [FromQuery] int? userId,
            CancellationToken ct) =>
        {
            var manilaToday = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(8));
            var startDate = manilaToday.AddDays(-7);
            var endDate = manilaToday;

            if (!string.IsNullOrWhiteSpace(fromDate) &&
                DateOnly.TryParseExact(fromDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedFrom))
            {
                startDate = parsedFrom;
            }

            if (!string.IsNullOrWhiteSpace(toDate) &&
                DateOnly.TryParseExact(toDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedTo))
            {
                endDate = parsedTo;
            }

            if (endDate < startDate)
            {
                (startDate, endDate) = (endDate, startDate);
            }

            try
            {
                var rows = await repo.GetDailySummaryAsync(startDate, endDate, teamId, userId, ct);
                return Results.Ok(rows);
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return SchemaNotReadyProblem();
            }
        })
        .WithSummary("Get daily GPS distance, moving/idle duration, and stop summaries per technician (v2)")
        .Produces<IReadOnlyList<TechGpsDailySummaryDto>>(StatusCodes.Status200OK);

        group.MapGet("/config", async (IGpsRepository repo, CancellationToken ct) =>
        {
            try
            {
                var config = await repo.ReadConfigAsync(ct);
                return Results.Ok(config);
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return Results.Ok(SqlGpsRepository.DefaultConfig(schemaReady: false));
            }
        })
        .CacheOutput("GpsConfig")
        .WithSummary("Get remote technician GPS tracking policy & thresholds (v2)")
        .Produces<TechGpsConfigDto>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status401Unauthorized);

        group.MapPut("/config", async (
            HttpContext ctx,
            [FromBody] UpdateTechGpsConfigRequest request,
            IGpsRepository repo,
            SettingsAdminAuthService authService,
            IOutputCacheStore outputCacheStore,
            AuditWriter auditWriter,
            CancellationToken ct) =>
        {
            var auth = await authService.ValidateTokenAsync(ctx, ct);
            if (!auth.Valid)
            {
                return auth.FailureResult!;
            }

            try
            {
                var current = await repo.ReadConfigAsync(ct);
                if (!current.SchemaReady)
                {
                    return SchemaNotReadyProblem();
                }

                var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
                var trackingEnabled = request.TrackingEnabled ?? current.TrackingEnabled;
                var shiftOnly = request.ShiftOnly ?? current.ShiftOnly;
                var movingInt = request.MovingIntervalSeconds ?? current.MovingIntervalSeconds;
                var minDist = request.MinDistanceMeters ?? current.MinDistanceMeters;
                var heartbeat = request.StationaryHeartbeatSeconds ?? current.StationaryHeartbeatSeconds;
                var maxAcc = request.MaxAccuracyMeters ?? current.MaxAccuracyMeters;
                var retention = request.RawRetentionDays ?? current.RawRetentionDays;
                var staleMins = request.LiveStaleMinutes ?? current.LiveStaleMinutes;
                var maxBatch = request.MaxBatchSize ?? current.MaxBatchSize;

                if (movingInt is < 5 or > 300) errors["movingIntervalSeconds"] = ["Moving interval must be between 5 and 300 seconds."];
                if (minDist is < 5 or > 500) errors["minDistanceMeters"] = ["Minimum distance must be between 5 and 500 meters."];
                if (heartbeat is < 30 or > 3600) errors["stationaryHeartbeatSeconds"] = ["Stationary heartbeat must be between 30 and 3600 seconds."];
                if (maxAcc is < 10 or > 1000) errors["maxAccuracyMeters"] = ["Max accuracy filter must be between 10 and 1000 meters."];
                if (retention is < 7 or > 365) errors["rawRetentionDays"] = ["Raw ping retention must be between 7 and 365 days."];
                if (staleMins is < 1 or > 120) errors["liveStaleMinutes"] = ["Live stale threshold must be between 1 and 120 minutes."];
                if (maxBatch is < 10 or > 250) errors["maxBatchSize"] = ["Max batch size must be between 10 and 250."];

                if (errors.Count > 0)
                {
                    return Results.ValidationProblem(errors);
                }

                var actor = auth.Actor!;
                var candidate = current with
                {
                    TrackingEnabled = trackingEnabled,
                    ShiftOnly = shiftOnly,
                    MovingIntervalSeconds = movingInt,
                    MinDistanceMeters = minDist,
                    StationaryHeartbeatSeconds = heartbeat,
                    MaxAccuracyMeters = maxAcc,
                    RawRetentionDays = retention,
                    LiveStaleMinutes = staleMins,
                    MaxBatchSize = maxBatch
                };

                var updateResult = await repo.UpdateConfigAsync(candidate, actor.Email, ct);
                if (!updateResult.SchemaReady || updateResult.Previous is null || updateResult.Updated is null)
                {
                    return SchemaNotReadyProblem();
                }

                await outputCacheStore.EvictByTagAsync(GpsConfigCacheTag, ct);
                await outputCacheStore.EvictByTagAsync(GpsLiveCacheTag, ct);

                var diff = AuditWriter.BuildChangesJson(
                    ToConfigMap(updateResult.Previous),
                    ToConfigMap(updateResult.Updated),
                    "UPDATE");
                if (diff.ChangedFieldNames.Count > 0)
                {
                    await auditWriter.WriteDirectAsync(new AuditLogInsert(
                        EntityName: "TechGpsConfig",
                        RecordId: "1",
                        RecordKey: "GPS_CONFIG",
                        SecondaryKey: null,
                        Action: "UPDATE",
                        ChangedFields: diff.ChangedFieldsCsv,
                        ChangesJson: diff.ChangesJson,
                        ActorId: actor.UserId.ToString(CultureInfo.InvariantCulture),
                        ActorEmail: actor.Email,
                        ActorName: actor.Name,
                        Source: AuditRequestContext.ResolveSource(ctx),
                        IpAddress: AuditRequestContext.ResolveClientIp(ctx),
                        UserAgent: AuditRequestContext.ResolveUserAgent(ctx),
                        OccurredAtUtc: DateTime.UtcNow,
                        CaptureMethod: "API_V2"), ct);
                }

                return Results.Ok(updateResult.Updated);
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return SchemaNotReadyProblem();
            }
        })
        .WithSummary("Update remote technician GPS tracking policy (Admin Sudo Unlock required) (v2)")
        .Produces<TechGpsConfigDto>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden);
    }

    private static Dictionary<string, object?> ToConfigMap(TechGpsConfigDto dto) =>
        new(StringComparer.Ordinal)
        {
            ["TrackingEnabled"] = dto.TrackingEnabled,
            ["ShiftOnly"] = dto.ShiftOnly,
            ["MovingIntervalSeconds"] = dto.MovingIntervalSeconds,
            ["MinDistanceMeters"] = dto.MinDistanceMeters,
            ["StationaryHeartbeatSeconds"] = dto.StationaryHeartbeatSeconds,
            ["MaxAccuracyMeters"] = dto.MaxAccuracyMeters,
            ["RawRetentionDays"] = dto.RawRetentionDays,
            ["LiveStaleMinutes"] = dto.LiveStaleMinutes,
            ["MaxBatchSize"] = dto.MaxBatchSize
        };

    private static IResult SchemaNotReadyProblem() => Results.Problem(
        statusCode: StatusCodes.Status503ServiceUnavailable,
        title: "GPS tracking schema not initialized",
        detail: "Apply Sql/012_gps_tracking.sql to create GPS tracking tables.");

    private static string? HeaderVal(IHeaderDictionary headers, string key) =>
        headers.TryGetValue(key, out var val) ? (string.IsNullOrWhiteSpace(val.ToString()) ? null : val.ToString().Trim()) : null;

    private static string? FirstNonEmpty(params string?[] candidates) =>
        candidates.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
}
