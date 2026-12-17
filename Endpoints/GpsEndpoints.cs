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
using SwitchReadApi.Models;
using SwitchReadApi.Services;

namespace SwitchReadApi.Endpoints;

public static class GpsEndpoints
{
    public const string GpsLiveCacheTag = "gps-live";
    public const string GpsConfigCacheTag = "gps-config";

    private static readonly JsonSerializerOptions CamelJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly HashSet<string> AllowedActivityStates =
        new(StringComparer.OrdinalIgnoreCase) { "MOVING", "IDLE", "ON_SITE", "OFF_DUTY" };

    public static void MapGpsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v2/gps").WithTags("GPS v2");

        group.MapPost("/pings/batch", async (
            HttpContext ctx,
            [FromBody] GpsBatchIngestRequest request,
            SqlConnectionFactory db,
            IOutputCacheStore outputCacheStore,
            CancellationToken ct) =>
        {
            var actor = await ResolveActiveUserAsync(ctx, db, ct);
            if (!actor.Allowed)
            {
                return actor.FailureResult!;
            }

            if (request.Pings is null || request.Pings.Count == 0)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["pings"] = ["At least 1 GPS ping is required."]
                });
            }

            TechGpsConfigDto config;
            try
            {
                await using var cfgConn = db.CreateConnection();
                await cfgConn.OpenAsync(ct);
                config = await ReadConfigAsync(cfgConn, ct);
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
            if (!config.TrackingEnabled)
            {
                return Results.Ok(new GpsBatchIngestResponse(
                    Accepted: 0,
                    SkippedDuplicates: 0,
                    Rejected: request.Pings.Count,
                    LiveUpdated: false,
                    ServerTimeUtc: utcNow,
                    RecommendedIntervalSeconds: config.StationaryHeartbeatSeconds,
                    RejectionReasons: ["GPS tracking is currently disabled by administrator."]));
            }

            var maxBatch = Math.Clamp(config.MaxBatchSize, 1, 250);
            if (request.Pings.Count > maxBatch)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["pings"] = [$"Batch size cannot exceed {maxBatch} pings per request."]
                });
            }

            var minTime = utcNow.AddDays(-30);
            var maxTime = utcNow.AddMinutes(10);
            var maxAccuracy = Math.Clamp(config.MaxAccuracyMeters, 10, 5000);

            var dedupedByTime = new Dictionary<DateTime, NormalizedPingRow>();
            var rejected = 0;
            var intraBatchDupes = 0;
            var reasons = new List<string>(5);

            void AddReason(string reason)
            {
                if (reasons.Count < 5 && !reasons.Contains(reason, StringComparer.Ordinal))
                {
                    reasons.Add(reason);
                }
            }

            foreach (var raw in request.Pings)
            {
                if (raw is null || !raw.RecordedAtUtc.HasValue)
                {
                    rejected++;
                    AddReason("Missing recordedAtUtc.");
                    continue;
                }

                var rawUtc = raw.RecordedAtUtc.Value.Kind == DateTimeKind.Unspecified
                    ? DateTime.SpecifyKind(raw.RecordedAtUtc.Value, DateTimeKind.Utc)
                    : raw.RecordedAtUtc.Value.ToUniversalTime();

                var recordedAtUtc = new DateTime(
                    rawUtc.Year,
                    rawUtc.Month,
                    rawUtc.Day,
                    rawUtc.Hour,
                    rawUtc.Minute,
                    rawUtc.Second,
                    DateTimeKind.Utc);

                if (recordedAtUtc < minTime || recordedAtUtc > maxTime)
                {
                    rejected++;
                    AddReason("recordedAtUtc outside allowed 30-day window.");
                    continue;
                }

                if (!raw.Latitude.HasValue || !raw.Longitude.HasValue ||
                    double.IsNaN(raw.Latitude.Value) || double.IsInfinity(raw.Latitude.Value) ||
                    double.IsNaN(raw.Longitude.Value) || double.IsInfinity(raw.Longitude.Value))
                {
                    rejected++;
                    AddReason("Invalid coordinates.");
                    continue;
                }

                var lat = raw.Latitude.Value;
                var lng = raw.Longitude.Value;
                if (lat is < -90 or > 90 || lng is < -180 or > 180 ||
                    (Math.Abs(lat) < 0.0001 && Math.Abs(lng) < 0.0001))
                {
                    rejected++;
                    AddReason("Coordinates out of valid bounds.");
                    continue;
                }

                if (raw.AccuracyMeters.HasValue && (raw.AccuracyMeters.Value < 0 || raw.AccuracyMeters.Value > maxAccuracy))
                {
                    rejected++;
                    AddReason($"Accuracy exceeded {maxAccuracy}m threshold.");
                    continue;
                }

                decimal? speedKmh = null;
                if (raw.SpeedKmh.HasValue)
                {
                    speedKmh = Math.Round(Math.Clamp(raw.SpeedKmh.Value, 0m, 350m), 1);
                }

                short? headingDeg = null;
                if (raw.HeadingDeg.HasValue)
                {
                    var h = raw.HeadingDeg.Value % 360;
                    if (h < 0) h = (short)(h + 360);
                    headingDeg = (short)h;
                }

                byte? batteryPct = raw.BatteryPct.HasValue ? (byte)Math.Clamp((int)raw.BatteryPct.Value, 0, 100) : null;

                var isMoving = raw.IsMoving ?? (speedKmh.HasValue && speedKmh.Value >= 3m);
                byte flags = 0;
                if (isMoving) flags |= 1;
                if (raw.IsMocked == true) flags |= 2;
                if (raw.IsCharging == true) flags |= 4;
                if (raw.IsOfflineBackfill == true || (utcNow - recordedAtUtc).TotalMinutes >= 3) flags |= 8;

                var activityState = !string.IsNullOrWhiteSpace(raw.ActivityState) &&
                                    AllowedActivityStates.Contains(raw.ActivityState.Trim())
                    ? raw.ActivityState.Trim().ToUpperInvariant()
                    : (isMoving ? "MOVING" : "IDLE");

                byte? entityTypeCode = null;
                string? entityTypeLabel = null;
                if (!string.IsNullOrWhiteSpace(raw.EntityType))
                {
                    var et = raw.EntityType.Trim().ToUpperInvariant();
                    if (et is "JOB_ORDER" or "JO")
                    {
                        entityTypeCode = 1;
                        entityTypeLabel = "JOB_ORDER";
                    }
                    else if (et is "SERVICE_ORDER" or "SO")
                    {
                        entityTypeCode = 2;
                        entityTypeLabel = "SERVICE_ORDER";
                    }
                }

                if (dedupedByTime.ContainsKey(recordedAtUtc))
                {
                    intraBatchDupes++;
                }

                dedupedByTime[recordedAtUtc] = new NormalizedPingRow
                {
                    RecordedAtUtc = recordedAtUtc,
                    Latitude = Math.Round((decimal)lat, 6),
                    Longitude = Math.Round((decimal)lng, 6),
                    AccuracyMeters = raw.AccuracyMeters,
                    SpeedKmh = speedKmh,
                    HeadingDeg = headingDeg,
                    BatteryPct = batteryPct,
                    Flags = flags,
                    ActivityState = activityState,
                    TeamId = raw.TeamId,
                    WorkClockSessionId = raw.WorkClockSessionId,
                    EntityTypeCode = entityTypeCode,
                    EntityTypeLabel = entityTypeLabel,
                    EntityId = raw.EntityId
                };
            }

            if (dedupedByTime.Count == 0)
            {
                return Results.Ok(new GpsBatchIngestResponse(
                    Accepted: 0,
                    SkippedDuplicates: intraBatchDupes,
                    Rejected: rejected,
                    LiveUpdated: false,
                    ServerTimeUtc: utcNow,
                    RecommendedIntervalSeconds: config.MovingIntervalSeconds,
                    RejectionReasons: reasons));
            }

            var orderedPings = dedupedByTime.Values.OrderBy(p => p.RecordedAtUtc).ToList();

            try
            {
                await using var conn = db.CreateWriteConnection();
                await conn.OpenAsync(ct);

                var defaults = await ResolveTechDefaultsAsync(conn, actor.UserId, ct);
                foreach (var ping in orderedPings)
                {
                    ping.TeamId ??= defaults.TeamId;
                    if (!ping.WorkClockSessionId.HasValue && defaults.ActiveWorkClockId.HasValue)
                    {
                        ping.WorkClockSessionId = defaults.ActiveWorkClockId;
                    }
                    if (!ping.EntityTypeCode.HasValue && defaults.ActiveEntityTypeCode.HasValue)
                    {
                        ping.EntityTypeCode = defaults.ActiveEntityTypeCode;
                        ping.EntityTypeLabel = defaults.ActiveEntityTypeLabel;
                        ping.EntityId = defaults.ActiveEntityId;
                    }
                }

                if (defaults.ActiveWorkClockId.HasValue && orderedPings[^1].ActivityState == "IDLE")
                {
                    orderedPings[^1].ActivityState = "ON_SITE";
                }

                await using var tx = await conn.BeginTransactionAsync(ct);
                var insertedCount = 0;

                try
                {
                    if (!request.HeartbeatOnly)
                    {
                        var pingsJson = JsonSerializer.Serialize(orderedPings, CamelJsonOptions);

                        const string insertPingsSql = """
                            INSERT INTO dbo.TechGpsPings (
                                UserId, RecordedAtUtc, Latitude, Longitude, AccuracyMeters, SpeedKmh,
                                HeadingDeg, BatteryPct, Flags, TeamId, WorkClockSessionId, EntityType, EntityId
                            )
                            SELECT
                                @UserId, j.recordedAtUtc, j.latitude, j.longitude, j.accuracyMeters, j.speedKmh,
                                j.headingDeg, j.batteryPct, j.flags, j.teamId, j.workClockSessionId, j.entityTypeCode, j.entityId
                            FROM OPENJSON(@PingsJson) WITH (
                                recordedAtUtc DATETIME2(0) '$.recordedAtUtc',
                                latitude DECIMAL(9,6) '$.latitude',
                                longitude DECIMAL(9,6) '$.longitude',
                                accuracyMeters SMALLINT '$.accuracyMeters',
                                speedKmh DECIMAL(5,1) '$.speedKmh',
                                headingDeg SMALLINT '$.headingDeg',
                                batteryPct TINYINT '$.batteryPct',
                                flags TINYINT '$.flags',
                                teamId INT '$.teamId',
                                workClockSessionId BIGINT '$.workClockSessionId',
                                entityTypeCode TINYINT '$.entityTypeCode',
                                entityId INT '$.entityId'
                            ) j
                            WHERE NOT EXISTS (
                                SELECT 1
                                FROM dbo.TechGpsPings existing
                                WHERE existing.UserId = @UserId
                                  AND existing.RecordedAtUtc = j.recordedAtUtc
                            );
                            SELECT @@ROWCOUNT;
                            """;

                        var ip = new DynamicParameters();
                        ip.Add("UserId", actor.UserId, DbType.Int32);
                        ip.Add("PingsJson", pingsJson, DbType.String);

                        insertedCount = await conn.ExecuteScalarAsync<int>(
                            new CommandDefinition(insertPingsSql, ip, transaction: tx, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));
                    }

                    var latest = orderedPings[^1];
                    const string mergeLiveSql = """
                        MERGE dbo.TechLiveLocation AS target
                        USING (SELECT @UserId AS UserId) AS src
                           ON target.UserId = src.UserId
                        WHEN MATCHED AND @RecordedAtUtc >= target.RecordedAtUtc THEN
                            UPDATE SET
                                TeamId = @TeamId,
                                Latitude = @Latitude,
                                Longitude = @Longitude,
                                AccuracyMeters = @AccuracyMeters,
                                SpeedKmh = @SpeedKmh,
                                HeadingDeg = @HeadingDeg,
                                BatteryPct = @BatteryPct,
                                Flags = @Flags,
                                ActivityState = @ActivityState,
                                ActiveEntityType = @ActiveEntityType,
                                ActiveEntityId = @ActiveEntityId,
                                ActiveWorkClockId = @ActiveWorkClockId,
                                RecordedAtUtc = @RecordedAtUtc,
                                ReceivedAtUtc = SYSUTCDATETIME()
                        WHEN MATCHED AND @RecordedAtUtc < target.RecordedAtUtc AND @HeartbeatOnly = 1 THEN
                            UPDATE SET
                                BatteryPct = COALESCE(@BatteryPct, target.BatteryPct),
                                ReceivedAtUtc = SYSUTCDATETIME()
                        WHEN NOT MATCHED THEN
                            INSERT (
                                UserId, TeamId, Latitude, Longitude, AccuracyMeters, SpeedKmh,
                                HeadingDeg, BatteryPct, Flags, ActivityState, ActiveEntityType,
                                ActiveEntityId, ActiveWorkClockId, RecordedAtUtc, ReceivedAtUtc
                            )
                            VALUES (
                                @UserId, @TeamId, @Latitude, @Longitude, @AccuracyMeters, @SpeedKmh,
                                @HeadingDeg, @BatteryPct, @Flags, @ActivityState, @ActiveEntityType,
                                @ActiveEntityId, @ActiveWorkClockId, @RecordedAtUtc, SYSUTCDATETIME()
                            );
                        """;

                    var mp = new DynamicParameters();
                    mp.Add("UserId", actor.UserId, DbType.Int32);
                    mp.Add("TeamId", latest.TeamId, DbType.Int32);
                    mp.Add("Latitude", latest.Latitude, DbType.Decimal);
                    mp.Add("Longitude", latest.Longitude, DbType.Decimal);
                    mp.Add("AccuracyMeters", latest.AccuracyMeters, DbType.Int16);
                    mp.Add("SpeedKmh", latest.SpeedKmh, DbType.Decimal);
                    mp.Add("HeadingDeg", latest.HeadingDeg, DbType.Int16);
                    mp.Add("BatteryPct", latest.BatteryPct, DbType.Byte);
                    mp.Add("Flags", latest.Flags, DbType.Byte);
                    mp.Add("ActivityState", latest.ActivityState, DbType.AnsiString, size: 16);
                    mp.Add("ActiveEntityType", latest.EntityTypeLabel, DbType.AnsiString, size: 20);
                    mp.Add("ActiveEntityId", latest.EntityId, DbType.Int32);
                    mp.Add("ActiveWorkClockId", latest.WorkClockSessionId, DbType.Int64);
                    mp.Add("RecordedAtUtc", latest.RecordedAtUtc, DbType.DateTime2);
                    mp.Add("HeartbeatOnly", request.HeartbeatOnly ? 1 : 0, DbType.Int32);

                    await conn.ExecuteAsync(new CommandDefinition(mergeLiveSql, mp, transaction: tx, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));
                    await tx.CommitAsync(ct);
                }
                catch
                {
                    await tx.RollbackAsync(ct);
                    throw;
                }

                await outputCacheStore.EvictByTagAsync(GpsLiveCacheTag, ct);

                var dbDupes = request.HeartbeatOnly ? 0 : Math.Max(0, orderedPings.Count - insertedCount);
                return Results.Ok(new GpsBatchIngestResponse(
                    Accepted: insertedCount,
                    SkippedDuplicates: intraBatchDupes + dbDupes,
                    Rejected: rejected,
                    LiveUpdated: true,
                    ServerTimeUtc: utcNow,
                    RecommendedIntervalSeconds: request.HeartbeatOnly
                        ? config.StationaryHeartbeatSeconds
                        : config.MovingIntervalSeconds,
                    RejectionReasons: reasons));
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return SchemaNotReadyProblem();
            }
        })
        .WithSummary("Batch-ingest technician GPS breadcrumbs and atomically update live fleet location (v2)")
        .Produces<GpsBatchIngestResponse>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status403Forbidden);

        group.MapGet("/live", async (
            SqlConnectionFactory db,
            [FromQuery] int? teamId,
            [FromQuery] int? userId,
            [FromQuery] string? status,
            [FromQuery] string? search,
            [FromQuery] string? bbox,
            CancellationToken ct) =>
        {
            var filter = new SqlFilterBuilder();
            filter.AddEqualsInt("l.TeamId", "TeamId", teamId);
            filter.AddEqualsInt("l.UserId", "UserId", userId);

            if (!string.IsNullOrWhiteSpace(bbox))
            {
                var parts = bbox.Split(',', StringSplitOptions.TrimEntries);
                if (parts.Length == 4 &&
                    decimal.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var minLat) &&
                    decimal.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var minLng) &&
                    decimal.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var maxLat) &&
                    decimal.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var maxLng))
                {
                    filter.AddRawCondition("l.Latitude BETWEEN @MinLat AND @MaxLat AND l.Longitude BETWEEN @MinLng AND @MaxLng");
                    filter.Parameters.Add("MinLat", Math.Min(minLat, maxLat));
                    filter.Parameters.Add("MaxLat", Math.Max(minLat, maxLat));
                    filter.Parameters.Add("MinLng", Math.Min(minLng, maxLng));
                    filter.Parameters.Add("MaxLng", Math.Max(minLng, maxLng));
                }
            }

            if (!string.IsNullOrWhiteSpace(search))
            {
                filter.AddSearch(search, "u.fname", "u.lname", "u.username", "u.email", "t.Name", "t.Code");
            }

            try
            {
                await using var conn = db.CreateConnection();
                await conn.OpenAsync(ct);

                var config = await ReadConfigAsync(conn, ct);
                if (!config.SchemaReady)
                {
                    return Results.Ok(new GpsLiveResponse(
                        SchemaReady: false,
                        LiveStaleMinutes: config.LiveStaleMinutes,
                        GeneratedAtUtc: DateTime.UtcNow,
                        Items: []));
                }

                var sql = $"""
                    SELECT
                        l.UserId AS UserId,
                        COALESCE(
                            NULLIF(LTRIM(RTRIM(CONCAT(COALESCE(u.fname, N''), N' ', COALESCE(u.lname, N'')))), N''),
                            u.username,
                            u.email,
                            CONCAT(N'User #', l.UserId)
                        ) AS FullName,
                        u.email AS Email,
                        u.username AS Username,
                        l.TeamId AS TeamId,
                        t.Code AS TeamCode,
                        t.Name AS TeamName,
                        t.Color AS TeamColor,
                        l.Latitude AS Latitude,
                        l.Longitude AS Longitude,
                        l.AccuracyMeters AS AccuracyMeters,
                        l.SpeedKmh AS SpeedKmh,
                        l.HeadingDeg AS HeadingDeg,
                        l.BatteryPct AS BatteryPct,
                        l.Flags AS Flags,
                        l.ActivityState AS ActivityState,
                        COALESCE(wc.EntityType, l.ActiveEntityType) AS ActiveEntityType,
                        COALESCE(wc.EntityId, l.ActiveEntityId) AS ActiveEntityId,
                        COALESCE(wc.Id, l.ActiveWorkClockId) AS ActiveWorkClockId,
                        wc.StartedAtUtc AS ActiveClockStartedAtUtc,
                        l.RecordedAtUtc AS RecordedAtUtc,
                        l.ReceivedAtUtc AS ReceivedAtUtc
                    FROM dbo.TechLiveLocation l
                    LEFT JOIN dbo.[User] u ON l.UserId = u.id
                    LEFT JOIN dbo.Teams t ON l.TeamId = t.Id
                    OUTER APPLY (
                        SELECT TOP 1 w.Id, w.EntityType, w.EntityId, w.StartedAtUtc
                        FROM dbo.WorkClockSessions w
                        WHERE w.UserId = l.UserId
                          AND w.Status = 'RUNNING'
                        ORDER BY w.StartedAtUtc DESC, w.Id DESC
                    ) wc
                    {filter.BuildWhere()}
                    ORDER BY l.ReceivedAtUtc DESC, l.UserId ASC;
                    """;

                var rows = (await conn.QueryAsync<LiveLocationRow>(
                    new CommandDefinition(sql, filter.Parameters, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

                var nowUtc = DateTime.UtcNow;
                var staleThresholdSeconds = Math.Max(60, config.LiveStaleMinutes * 60);
                var statusFilter = string.IsNullOrWhiteSpace(status) ? null : status.Trim().ToUpperInvariant();

                var items = new List<TechLiveLocationDto>(rows.Count);
                foreach (var r in rows)
                {
                    var latestTouch = r.ReceivedAtUtc > r.RecordedAtUtc ? r.ReceivedAtUtc : r.RecordedAtUtc;
                    var staleSeconds = Math.Max(0, (int)Math.Floor((nowUtc - latestTouch).TotalSeconds));
                    var isMoving = (r.Flags & 1) != 0 || (r.SpeedKmh.HasValue && r.SpeedKmh.Value >= 3m) ||
                                   string.Equals(r.ActivityState, "MOVING", StringComparison.OrdinalIgnoreCase);

                    string connectionStatus;
                    if (staleSeconds > staleThresholdSeconds ||
                        string.Equals(r.ActivityState, "OFF_DUTY", StringComparison.OrdinalIgnoreCase))
                    {
                        connectionStatus = "OFFLINE";
                    }
                    else if (r.ActiveWorkClockId.HasValue ||
                             string.Equals(r.ActivityState, "ON_SITE", StringComparison.OrdinalIgnoreCase))
                    {
                        connectionStatus = "ON_SITE";
                    }
                    else if (isMoving)
                    {
                        connectionStatus = "MOVING";
                    }
                    else
                    {
                        connectionStatus = "IDLE";
                    }

                    if (statusFilter is not null && !string.Equals(connectionStatus, statusFilter, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    items.Add(new TechLiveLocationDto
                    {
                        UserId = r.UserId,
                        FullName = r.FullName,
                        Email = r.Email,
                        Username = r.Username,
                        TeamId = r.TeamId,
                        TeamCode = r.TeamCode,
                        TeamName = r.TeamName,
                        TeamColor = r.TeamColor,
                        Latitude = r.Latitude,
                        Longitude = r.Longitude,
                        AccuracyMeters = r.AccuracyMeters,
                        SpeedKmh = r.SpeedKmh,
                        HeadingDeg = r.HeadingDeg,
                        BatteryPct = r.BatteryPct,
                        Flags = r.Flags,
                        IsMocked = (r.Flags & 2) != 0,
                        IsCharging = (r.Flags & 4) != 0,
                        ActivityState = r.ActivityState,
                        ConnectionStatus = connectionStatus,
                        ActiveEntityType = r.ActiveEntityType,
                        ActiveEntityId = r.ActiveEntityId,
                        ActiveWorkClockId = r.ActiveWorkClockId,
                        ActiveClockStartedAtUtc = r.ActiveClockStartedAtUtc,
                        RecordedAtUtc = r.RecordedAtUtc,
                        ReceivedAtUtc = r.ReceivedAtUtc,
                        StaleSeconds = staleSeconds
                    });
                }

                return Results.Ok(new GpsLiveResponse(
                    SchemaReady: true,
                    LiveStaleMinutes: config.LiveStaleMinutes,
                    GeneratedAtUtc: nowUtc,
                    Items: items));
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
            SqlConnectionFactory db,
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
                rangeStartUtc = fromUtc.Value.Kind == DateTimeKind.Unspecified
                    ? DateTime.SpecifyKind(fromUtc.Value, DateTimeKind.Utc)
                    : fromUtc.Value.ToUniversalTime();
            }
            if (toUtc.HasValue)
            {
                rangeEndUtc = toUtc.Value.Kind == DateTimeKind.Unspecified
                    ? DateTime.SpecifyKind(toUtc.Value, DateTimeKind.Utc)
                    : toUtc.Value.ToUniversalTime();
            }

            var targetMaxPoints = Math.Clamp(maxPoints ?? 1500, 50, 5000);
            var shouldSimplify = simplify ?? true;

            try
            {
                await using var conn = db.CreateConnection();
                await conn.OpenAsync(ct);

                var userMeta = await conn.QuerySingleOrDefaultAsync<(string? FullName, string? TeamName)>(new CommandDefinition("""
                    SELECT TOP 1
                        COALESCE(NULLIF(LTRIM(RTRIM(CONCAT(COALESCE(u.fname, N''), N' ', COALESCE(u.lname, N'')))), N''), u.username, u.email) AS FullName,
                        t.Name AS TeamName
                    FROM dbo.[User] u
                    OUTER APPLY (
                        SELECT TOP 1 tm.TeamId
                        FROM dbo.TeamMembers tm
                        WHERE tm.UserId = u.id AND tm.IsActive = 1
                        ORDER BY tm.Id ASC
                    ) m
                    LEFT JOIN dbo.Teams t ON m.TeamId = t.Id
                    WHERE u.id = @UserId;
                    """, new { UserId = userId }, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

                const string rawSql = """
                    SELECT
                        RecordedAtUtc AS RecordedAtUtc,
                        Latitude AS Latitude,
                        Longitude AS Longitude,
                        AccuracyMeters AS AccuracyMeters,
                        SpeedKmh AS SpeedKmh,
                        HeadingDeg AS HeadingDeg,
                        BatteryPct AS BatteryPct,
                        Flags AS Flags,
                        CASE EntityType WHEN 1 THEN 'JOB_ORDER' WHEN 2 THEN 'SERVICE_ORDER' ELSE NULL END AS EntityType,
                        EntityId AS EntityId
                    FROM dbo.TechGpsPings
                    WHERE UserId = @UserId
                      AND RecordedAtUtc >= @FromUtc
                      AND RecordedAtUtc < @ToUtc
                    ORDER BY RecordedAtUtc ASC, Id ASC;
                    """;

                var rawPoints = (await conn.QueryAsync<GpsRoutePointDto>(new CommandDefinition(
                    rawSql,
                    new { UserId = userId, FromUtc = rangeStartUtc, ToUtc = rangeEndUtc },
                    commandTimeout: db.CommandTimeoutSeconds,
                    cancellationToken: ct))).AsList();

                if (rawPoints.Count > 0)
                {
                    var latLngs = rawPoints.Select(p => ((double)p.Latitude, (double)p.Longitude)).ToList();
                    var totalKm = GpsGeometryHelper.ComputeTotalDistanceKm(latLngs);
                    var (movingMin, idleMin) = GpsGeometryHelper.ComputeMovingAndIdleMinutes(rawPoints);
                    var stops = GpsGeometryHelper.DetectStops(rawPoints);
                    var mockCount = rawPoints.Count(p => (p.Flags & 2) != 0);

                    var returnedPoints = shouldSimplify && rawPoints.Count > targetMaxPoints
                        ? GpsGeometryHelper.SimplifyDouglasPeucker(
                            rawPoints,
                            p => (double)p.Latitude,
                            p => (double)p.Longitude,
                            toleranceMeters: 8.0,
                            maxPoints: targetMaxPoints)
                        : rawPoints;

                    var encoded = GpsGeometryHelper.EncodePolyline(
                        returnedPoints.Select(p => ((double)p.Latitude, (double)p.Longitude)));

                    return Results.Ok(new TechGpsRouteResponse(
                        UserId: userId,
                        FullName: userMeta.FullName,
                        TeamName: userMeta.TeamName,
                        RouteDate: routeDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        FromUtc: rangeStartUtc,
                        ToUtc: rangeEndUtc,
                        Source: "RAW",
                        RawPointCount: rawPoints.Count,
                        ReturnedPointCount: returnedPoints.Count,
                        TotalDistanceKm: totalKm,
                        MovingMinutes: movingMin,
                        IdleMinutes: idleMin,
                        StopsCount: stops.Count,
                        MockFlaggedCount: mockCount,
                        EncodedPolyline: encoded,
                        Points: returnedPoints,
                        Stops: stops));
                }

                const string archiveSql = """
                    SELECT TOP 1
                        TotalDistanceKm AS TotalDistanceKm,
                        MovingMinutes AS MovingMinutes,
                        IdleMinutes AS IdleMinutes,
                        StopsCount AS StopsCount,
                        RawPingCount AS RawPingCount,
                        MockFlaggedCount AS MockFlaggedCount,
                        EncodedPolyline AS EncodedPolyline,
                        StopsJson AS StopsJson,
                        FirstPingAtUtc AS FirstPingAtUtc,
                        LastPingAtUtc AS LastPingAtUtc
                    FROM dbo.TechGpsDailyRoutes
                    WHERE RouteDate = @RouteDate
                      AND UserId = @UserId;
                    """;

                var archive = await conn.QuerySingleOrDefaultAsync<ArchiveRouteRow>(new CommandDefinition(
                    archiveSql,
                    new { RouteDate = routeDate.ToDateTime(TimeOnly.MinValue), UserId = userId },
                    commandTimeout: db.CommandTimeoutSeconds,
                    cancellationToken: ct));

                if (archive is not null)
                {
                    var decoded = GpsGeometryHelper.DecodePolyline(archive.EncodedPolyline);
                    var archivePoints = decoded.Select((pt, idx) =>
                    {
                        var stamp = archive.FirstPingAtUtc ?? rangeStartUtc;
                        if (decoded.Count > 1 && archive.FirstPingAtUtc.HasValue && archive.LastPingAtUtc.HasValue)
                        {
                            var span = archive.LastPingAtUtc.Value - archive.FirstPingAtUtc.Value;
                            stamp = archive.FirstPingAtUtc.Value.AddSeconds(span.TotalSeconds * idx / (decoded.Count - 1));
                        }
                        return new GpsRoutePointDto
                        {
                            RecordedAtUtc = stamp,
                            Latitude = (decimal)Math.Round(pt.Lat, 6),
                            Longitude = (decimal)Math.Round(pt.Lng, 6)
                        };
                    }).ToList();

                    var stops = !string.IsNullOrWhiteSpace(archive.StopsJson)
                        ? (JsonSerializer.Deserialize<List<GpsRouteStopDto>>(archive.StopsJson) ?? [])
                        : [];

                    return Results.Ok(new TechGpsRouteResponse(
                        UserId: userId,
                        FullName: userMeta.FullName,
                        TeamName: userMeta.TeamName,
                        RouteDate: routeDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        FromUtc: rangeStartUtc,
                        ToUtc: rangeEndUtc,
                        Source: "ARCHIVE",
                        RawPointCount: archive.RawPingCount,
                        ReturnedPointCount: archivePoints.Count,
                        TotalDistanceKm: (double)archive.TotalDistanceKm,
                        MovingMinutes: archive.MovingMinutes,
                        IdleMinutes: archive.IdleMinutes,
                        StopsCount: archive.StopsCount,
                        MockFlaggedCount: archive.MockFlaggedCount,
                        EncodedPolyline: archive.EncodedPolyline,
                        Points: archivePoints,
                        Stops: stops));
                }

                return Results.Ok(new TechGpsRouteResponse(
                    UserId: userId,
                    FullName: userMeta.FullName,
                    TeamName: userMeta.TeamName,
                    RouteDate: routeDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    FromUtc: rangeStartUtc,
                    ToUtc: rangeEndUtc,
                    Source: "RAW",
                    RawPointCount: 0,
                    ReturnedPointCount: 0,
                    TotalDistanceKm: 0,
                    MovingMinutes: 0,
                    IdleMinutes: 0,
                    StopsCount: 0,
                    MockFlaggedCount: 0,
                    EncodedPolyline: string.Empty,
                    Points: [],
                    Stops: []));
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
            SqlConnectionFactory db,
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
                await using var conn = db.CreateConnection();
                await conn.OpenAsync(ct);

                var filter = new SqlFilterBuilder();
                filter.AddRawCondition("r.RouteDate BETWEEN @StartDate AND @EndDate");
                filter.Parameters.Add("StartDate", startDate.ToDateTime(TimeOnly.MinValue), DbType.Date);
                filter.Parameters.Add("EndDate", endDate.ToDateTime(TimeOnly.MinValue), DbType.Date);
                filter.AddEqualsInt("r.TeamId", "TeamId", teamId);
                filter.AddEqualsInt("r.UserId", "UserId", userId);

                var sql = $"""
                    SELECT
                        r.RouteDate AS RouteDate,
                        r.UserId AS UserId,
                        COALESCE(
                            NULLIF(LTRIM(RTRIM(CONCAT(COALESCE(u.fname, N''), N' ', COALESCE(u.lname, N'')))), N''),
                            u.username,
                            u.email,
                            CONCAT(N'User #', r.UserId)
                        ) AS FullName,
                        t.Name AS TeamName,
                        r.TotalDistanceKm AS TotalDistanceKm,
                        CAST(r.MovingMinutes AS INT) AS MovingMinutes,
                        CAST(r.IdleMinutes AS INT) AS IdleMinutes,
                        CAST(r.StopsCount AS INT) AS StopsCount,
                        r.RawPingCount AS RawPingCount,
                        r.MockFlaggedCount AS MockFlaggedCount,
                        r.FirstPingAtUtc AS FirstPingAtUtc,
                        r.LastPingAtUtc AS LastPingAtUtc
                    FROM dbo.TechGpsDailyRoutes r
                    LEFT JOIN dbo.[User] u ON r.UserId = u.id
                    LEFT JOIN dbo.Teams t ON r.TeamId = t.Id
                    {filter.BuildWhere()}
                    ORDER BY r.RouteDate DESC, r.TotalDistanceKm DESC, r.UserId ASC;
                    """;

                var rows = (await conn.QueryAsync<TechGpsDailySummaryDto>(
                    new CommandDefinition(sql, filter.Parameters, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

                return Results.Ok(rows);
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return SchemaNotReadyProblem();
            }
        })
        .WithSummary("Get daily GPS distance, moving/idle duration, and stop summaries per technician (v2)")
        .Produces<IReadOnlyList<TechGpsDailySummaryDto>>(StatusCodes.Status200OK);

        group.MapGet("/config", async (SqlConnectionFactory db, CancellationToken ct) =>
        {
            try
            {
                await using var conn = db.CreateConnection();
                await conn.OpenAsync(ct);
                var config = await ReadConfigAsync(conn, ct);
                return Results.Ok(config);
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return Results.Ok(DefaultConfig(schemaReady: false));
            }
        })
        .CacheOutput("GpsConfig")
        .WithSummary("Get remote technician GPS tracking policy & thresholds (v2)")
        .Produces<TechGpsConfigDto>(StatusCodes.Status200OK);

        group.MapPut("/config", async (
            HttpContext ctx,
            [FromBody] UpdateTechGpsConfigRequest request,
            SqlConnectionFactory db,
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
                await using var conn = db.CreateWriteConnection();
                await conn.OpenAsync(ct);

                var current = await ReadConfigAsync(conn, ct);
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

                const string upsertSql = """
                    MERGE dbo.TechGpsConfig AS target
                    USING (SELECT 1 AS Id) AS src ON target.Id = src.Id
                    WHEN MATCHED THEN
                        UPDATE SET
                            TrackingEnabled = @TrackingEnabled,
                            ShiftOnly = @ShiftOnly,
                            MovingIntervalSeconds = @MovingIntervalSeconds,
                            MinDistanceMeters = @MinDistanceMeters,
                            StationaryHeartbeatSeconds = @StationaryHeartbeatSeconds,
                            MaxAccuracyMeters = @MaxAccuracyMeters,
                            RawRetentionDays = @RawRetentionDays,
                            LiveStaleMinutes = @LiveStaleMinutes,
                            MaxBatchSize = @MaxBatchSize,
                            UpdatedBy = @Actor,
                            UpdatedAtUtc = SYSUTCDATETIME()
                    WHEN NOT MATCHED THEN
                        INSERT (
                            Id, TrackingEnabled, ShiftOnly, MovingIntervalSeconds, MinDistanceMeters,
                            StationaryHeartbeatSeconds, MaxAccuracyMeters, RawRetentionDays, LiveStaleMinutes, MaxBatchSize, UpdatedBy
                        )
                        VALUES (
                            1, @TrackingEnabled, @ShiftOnly, @MovingIntervalSeconds, @MinDistanceMeters,
                            @StationaryHeartbeatSeconds, @MaxAccuracyMeters, @RawRetentionDays, @LiveStaleMinutes, @MaxBatchSize, @Actor
                        );
                    """;

                var actor = auth.Actor!;
                var p = new DynamicParameters();
                p.Add("TrackingEnabled", trackingEnabled, DbType.Boolean);
                p.Add("ShiftOnly", shiftOnly, DbType.Boolean);
                p.Add("MovingIntervalSeconds", movingInt, DbType.Int32);
                p.Add("MinDistanceMeters", minDist, DbType.Int32);
                p.Add("StationaryHeartbeatSeconds", heartbeat, DbType.Int32);
                p.Add("MaxAccuracyMeters", maxAcc, DbType.Int32);
                p.Add("RawRetentionDays", retention, DbType.Int32);
                p.Add("LiveStaleMinutes", staleMins, DbType.Int32);
                p.Add("MaxBatchSize", maxBatch, DbType.Int32);
                p.Add("Actor", AuditWriter.Truncate(actor.Email, 150), DbType.String, size: 150);

                await conn.ExecuteAsync(new CommandDefinition(upsertSql, p, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

                await outputCacheStore.EvictByTagAsync(GpsConfigCacheTag, ct);
                await outputCacheStore.EvictByTagAsync(GpsLiveCacheTag, ct);

                var updated = await ReadConfigAsync(conn, ct);
                var diff = AuditWriter.BuildChangesJson(ToConfigMap(current), ToConfigMap(updated), "UPDATE");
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

                return Results.Ok(updated);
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

    private static TechGpsConfigDto DefaultConfig(bool schemaReady) => new(
        SchemaReady: schemaReady,
        TrackingEnabled: true,
        ShiftOnly: true,
        MovingIntervalSeconds: 20,
        MinDistanceMeters: 35,
        StationaryHeartbeatSeconds: 240,
        MaxAccuracyMeters: 100,
        RawRetentionDays: 60,
        LiveStaleMinutes: 5,
        MaxBatchSize: 250,
        UpdatedBy: null,
        UpdatedAtUtc: null);

    private static async Task<TechGpsConfigDto> ReadConfigAsync(SqlConnection conn, CancellationToken ct)
    {
        const string sql = """
            SELECT
                CASE WHEN OBJECT_ID(N'dbo.TechLiveLocation', N'U') IS NOT NULL
                      AND OBJECT_ID(N'dbo.TechGpsPings', N'U') IS NOT NULL
                      AND OBJECT_ID(N'dbo.TechGpsDailyRoutes', N'U') IS NOT NULL
                      AND OBJECT_ID(N'dbo.TechGpsConfig', N'U') IS NOT NULL
                     THEN 1 ELSE 0 END AS SchemaReady;
            """;

        var schemaReady = await conn.ExecuteScalarAsync<int>(
            new CommandDefinition(sql, commandTimeout: 10, cancellationToken: ct)) == 1;

        if (!schemaReady)
        {
            return DefaultConfig(schemaReady: false);
        }

        var row = await conn.QuerySingleOrDefaultAsync<ConfigRow>(new CommandDefinition("""
            SELECT TOP 1
                TrackingEnabled, ShiftOnly, MovingIntervalSeconds, MinDistanceMeters,
                StationaryHeartbeatSeconds, MaxAccuracyMeters, RawRetentionDays, LiveStaleMinutes,
                MaxBatchSize, UpdatedBy, UpdatedAtUtc
            FROM dbo.TechGpsConfig
            WHERE Id = 1;
            """, commandTimeout: 10, cancellationToken: ct));

        return row is null
            ? DefaultConfig(schemaReady: true)
            : new TechGpsConfigDto(
                SchemaReady: true,
                TrackingEnabled: row.TrackingEnabled,
                ShiftOnly: row.ShiftOnly,
                MovingIntervalSeconds: row.MovingIntervalSeconds,
                MinDistanceMeters: row.MinDistanceMeters,
                StationaryHeartbeatSeconds: row.StationaryHeartbeatSeconds,
                MaxAccuracyMeters: row.MaxAccuracyMeters,
                RawRetentionDays: row.RawRetentionDays,
                LiveStaleMinutes: row.LiveStaleMinutes,
                MaxBatchSize: row.MaxBatchSize,
                UpdatedBy: row.UpdatedBy,
                UpdatedAtUtc: row.UpdatedAtUtc);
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

    private static async Task<TechDefaults> ResolveTechDefaultsAsync(SqlConnection conn, int userId, CancellationToken ct)
    {
        const string sql = """
            SELECT TOP 1
                (SELECT TOP 1 tm.TeamId FROM dbo.TeamMembers tm WHERE tm.UserId = @UserId AND tm.IsActive = 1 ORDER BY tm.Id ASC) AS TeamId,
                wc.Id AS ActiveWorkClockId,
                wc.EntityType AS ActiveEntityTypeLabel,
                wc.EntityId AS ActiveEntityId
            FROM (SELECT 1 AS Dummy) d
            OUTER APPLY (
                SELECT TOP 1 Id, EntityType, EntityId
                FROM dbo.WorkClockSessions
                WHERE UserId = @UserId AND Status = 'RUNNING'
                ORDER BY StartedAtUtc DESC, Id DESC
            ) wc;
            """;

        try
        {
            var row = await conn.QuerySingleOrDefaultAsync<TechDefaultsRow>(new CommandDefinition(
                sql, new { UserId = userId }, commandTimeout: 10, cancellationToken: ct));
            if (row is null)
            {
                return new TechDefaults(null, null, null, null, null);
            }

            byte? etCode = row.ActiveEntityTypeLabel?.ToUpperInvariant() switch
            {
                "JOB_ORDER" => 1,
                "SERVICE_ORDER" => 2,
                _ => null
            };
            return new TechDefaults(row.TeamId, row.ActiveWorkClockId, etCode, row.ActiveEntityTypeLabel, row.ActiveEntityId);
        }
        catch (SqlException ex) when (ex.Number == 208)
        {
            return new TechDefaults(null, null, null, null, null);
        }
    }

    private static async Task<ActorResolution> ResolveActiveUserAsync(
        HttpContext ctx,
        SqlConnectionFactory db,
        CancellationToken ct)
    {
        var rawActor = FirstNonEmpty(
            HeaderVal(ctx.Request.Headers, "X-Actor-Email"),
            HeaderVal(ctx.Request.Headers, "X-User-Email"),
            HeaderVal(ctx.Request.Headers, "X-Actor-Id"));

        if (string.IsNullOrWhiteSpace(rawActor))
        {
            return new ActorResolution(false, 0, Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Active technician user required",
                detail: "Missing X-Actor-Email or X-Actor-Id header for GPS upload."));
        }

        await using var conn = db.CreateConnection();
        await conn.OpenAsync(ct);

        const string sql = """
            SELECT TOP 1 id
            FROM dbo.[User]
            WHERE active = 1
              AND (
                  (email IS NOT NULL AND LOWER(LTRIM(RTRIM(email))) = LOWER(@RawActor))
                  OR (username IS NOT NULL AND LOWER(LTRIM(RTRIM(username))) = LOWER(@RawActor))
                  OR CAST(id AS NVARCHAR(32)) = @RawActor
              );
            """;

        var userId = await conn.QuerySingleOrDefaultAsync<int?>(
            new CommandDefinition(sql, new { RawActor = rawActor.Trim() }, commandTimeout: 10, cancellationToken: ct));

        if (!userId.HasValue || userId.Value <= 0)
        {
            return new ActorResolution(false, 0, Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Active technician user required",
                detail: $"User '{rawActor}' is not an active SwitchFiber user."));
        }

        return new ActorResolution(true, userId.Value, null);
    }

    private static IResult SchemaNotReadyProblem() => Results.Problem(
        statusCode: StatusCodes.Status503ServiceUnavailable,
        title: "GPS tracking schema not initialized",
        detail: "Apply Sql/012_gps_tracking.sql to create GPS tracking tables.");

    private static string? HeaderVal(IHeaderDictionary headers, string key) =>
        headers.TryGetValue(key, out var val) ? (string.IsNullOrWhiteSpace(val.ToString()) ? null : val.ToString().Trim()) : null;

    private static string? FirstNonEmpty(params string?[] candidates) =>
        candidates.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));

    private sealed record ActorResolution(bool Allowed, int UserId, IResult? FailureResult);

    private sealed record TechDefaults(
        int? TeamId,
        long? ActiveWorkClockId,
        byte? ActiveEntityTypeCode,
        string? ActiveEntityTypeLabel,
        int? ActiveEntityId);

    private sealed class TechDefaultsRow
    {
        public int? TeamId { get; set; }
        public long? ActiveWorkClockId { get; set; }
        public string? ActiveEntityTypeLabel { get; set; }
        public int? ActiveEntityId { get; set; }
    }

    private sealed class NormalizedPingRow
    {
        public DateTime RecordedAtUtc { get; set; }
        public decimal Latitude { get; set; }
        public decimal Longitude { get; set; }
        public short? AccuracyMeters { get; set; }
        public decimal? SpeedKmh { get; set; }
        public short? HeadingDeg { get; set; }
        public byte? BatteryPct { get; set; }
        public byte Flags { get; set; }
        public string ActivityState { get; set; } = "IDLE";
        public int? TeamId { get; set; }
        public long? WorkClockSessionId { get; set; }
        public byte? EntityTypeCode { get; set; }
        public string? EntityTypeLabel { get; set; }
        public int? EntityId { get; set; }
    }

    private sealed class LiveLocationRow
    {
        public int UserId { get; set; }
        public string FullName { get; set; } = string.Empty;
        public string? Email { get; set; }
        public string? Username { get; set; }
        public int? TeamId { get; set; }
        public string? TeamCode { get; set; }
        public string? TeamName { get; set; }
        public string? TeamColor { get; set; }
        public decimal Latitude { get; set; }
        public decimal Longitude { get; set; }
        public short? AccuracyMeters { get; set; }
        public decimal? SpeedKmh { get; set; }
        public short? HeadingDeg { get; set; }
        public byte? BatteryPct { get; set; }
        public byte Flags { get; set; }
        public string ActivityState { get; set; } = "IDLE";
        public string? ActiveEntityType { get; set; }
        public int? ActiveEntityId { get; set; }
        public long? ActiveWorkClockId { get; set; }
        public DateTime? ActiveClockStartedAtUtc { get; set; }
        public DateTime RecordedAtUtc { get; set; }
        public DateTime ReceivedAtUtc { get; set; }
    }

    private sealed class ArchiveRouteRow
    {
        public decimal TotalDistanceKm { get; set; }
        public short MovingMinutes { get; set; }
        public short IdleMinutes { get; set; }
        public short StopsCount { get; set; }
        public int RawPingCount { get; set; }
        public int MockFlaggedCount { get; set; }
        public string? EncodedPolyline { get; set; }
        public string? StopsJson { get; set; }
        public DateTime? FirstPingAtUtc { get; set; }
        public DateTime? LastPingAtUtc { get; set; }
    }

    private sealed class ConfigRow
    {
        public bool TrackingEnabled { get; set; }
        public bool ShiftOnly { get; set; }
        public int MovingIntervalSeconds { get; set; }
        public int MinDistanceMeters { get; set; }
        public int StationaryHeartbeatSeconds { get; set; }
        public int MaxAccuracyMeters { get; set; }
        public int RawRetentionDays { get; set; }
        public int LiveStaleMinutes { get; set; }
        public int MaxBatchSize { get; set; }
        public string? UpdatedBy { get; set; }
        public DateTime UpdatedAtUtc { get; set; }
    }
}
