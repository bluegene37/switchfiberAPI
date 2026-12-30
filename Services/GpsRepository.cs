using System.Data;
using System.Globalization;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using SwitchReadApi.Audit;
using SwitchReadApi.Common;
using SwitchReadApi.Data;
using SwitchReadApi.Models;

namespace SwitchReadApi.Services;

public sealed record GpsActorResolution(bool Allowed, int UserId, IResult? FailureResult);

public sealed record GpsIngestResult(int InsertedCount, int DbDuplicates, bool LiveUpdated);

public sealed record GpsConfigUpdateResult(
    bool SchemaReady,
    TechGpsConfigDto? Previous,
    TechGpsConfigDto? Updated);

public interface IGpsRepository
{
    Task<GpsActorResolution> ResolveActiveUserAsync(
        string? headerActor,
        int? headerActorId,
        GpsTokenClaims? tokenClaims,
        CancellationToken ct);

    Task<TechGpsConfigDto> ReadConfigAsync(CancellationToken ct);

    Task<GpsIngestResult> IngestBatchAsync(
        int userId,
        IReadOnlyList<NormalizedGpsPing> orderedPings,
        bool heartbeatOnly,
        CancellationToken ct);

    Task<GpsLiveResponse> GetLiveLocationsAsync(
        int? teamId,
        int? userId,
        string? status,
        string? search,
        string? bbox,
        CancellationToken ct);

    Task<TechGpsRouteResponse> GetRouteAsync(
        int userId,
        DateOnly routeDate,
        DateTime rangeStartUtc,
        DateTime rangeEndUtc,
        int maxPoints,
        bool simplify,
        CancellationToken ct);

    Task<IReadOnlyList<TechGpsDailySummaryDto>> GetDailySummaryAsync(
        DateOnly startDate,
        DateOnly endDate,
        int? teamId,
        int? userId,
        CancellationToken ct);

    Task<GpsConfigUpdateResult> UpdateConfigAsync(
        TechGpsConfigDto newConfig,
        string actorEmail,
        CancellationToken ct);
}

public sealed class SqlGpsRepository : IGpsRepository
{
    private const int MaxDeadlockRetries = 3;

    private static readonly JsonSerializerOptions CamelJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    internal const string UserAppLockSql = """
        DECLARE @LockResult INT;
        EXEC @LockResult = sp_getapplock
            @Resource = @LockResource,
            @LockMode = N'Exclusive',
            @LockOwner = N'Transaction',
            @LockTimeout = 10000;
        SELECT @LockResult;
        """;

    internal const string InsertPingsSql = """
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

    internal const string MergeLiveSql = """
        MERGE dbo.TechLiveLocation WITH (HOLDLOCK) AS target
        USING (SELECT @UserId AS UserId) AS src
           ON target.UserId = src.UserId
        WHEN MATCHED AND @RecordedAtUtc >= target.RecordedAtUtc THEN
            UPDATE SET
                TeamId = COALESCE(@TeamId, target.TeamId),
                Latitude = @Latitude,
                Longitude = @Longitude,
                AccuracyMeters = @AccuracyMeters,
                SpeedKmh = @SpeedKmh,
                HeadingDeg = @HeadingDeg,
                BatteryPct = COALESCE(@BatteryPct, target.BatteryPct),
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
                Flags = CAST(((CAST(target.Flags AS INT) & 249) | (CAST(@Flags AS INT) & 6)) AS TINYINT),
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
        SELECT @@ROWCOUNT;
        """;

    private readonly SqlConnectionFactory _db;

    public SqlGpsRepository(SqlConnectionFactory db)
    {
        _db = db;
    }

    public static DateTime EnsureUtc(DateTime dt) =>
        dt.Kind == DateTimeKind.Utc
            ? dt
            : (dt.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : dt.ToUniversalTime());

    public static DateTime? EnsureUtc(DateTime? dt) =>
        dt.HasValue ? EnsureUtc(dt.Value) : null;

    public static TechGpsConfigDto DefaultConfig(bool schemaReady) => new(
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

    public async Task<GpsActorResolution> ResolveActiveUserAsync(
        string? headerActor,
        int? headerActorId,
        GpsTokenClaims? tokenClaims,
        CancellationToken ct)
    {
        if (tokenClaims is not null)
        {
            if (headerActorId.HasValue &&
                headerActorId.Value > 0 &&
                tokenClaims.UserId.HasValue &&
                tokenClaims.UserId.Value > 0 &&
                headerActorId.Value != tokenClaims.UserId.Value)
            {
                return new GpsActorResolution(false, 0, Results.Problem(
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "Actor identity mismatch",
                    detail: "X-Actor-Id does not match the authenticated Bearer token."));
            }

            await using var conn = _db.CreateConnection();
            await conn.OpenAsync(ct);

            int? matchedUserId;
            if (tokenClaims.UserId.HasValue && tokenClaims.UserId.Value > 0)
            {
                const string byIdSql = """
                    SELECT TOP 1 id
                    FROM dbo.[User]
                    WHERE active = 1
                      AND id = @UserId;
                    """;
                matchedUserId = await conn.QuerySingleOrDefaultAsync<int?>(
                    new CommandDefinition(byIdSql, new { UserId = tokenClaims.UserId.Value }, commandTimeout: 10, cancellationToken: ct));
            }
            else
            {
                var identity = !string.IsNullOrWhiteSpace(tokenClaims.Email)
                    ? tokenClaims.Email.Trim()
                    : (!string.IsNullOrWhiteSpace(tokenClaims.Username) ? tokenClaims.Username.Trim() : tokenClaims.Subject.Trim());

                matchedUserId = await QueryActiveUserByIdentifierAsync(conn, identity, ct);
            }

            if (!matchedUserId.HasValue || matchedUserId.Value <= 0)
            {
                return new GpsActorResolution(false, 0, Results.Problem(
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "Active technician user required",
                    detail: "Authenticated user is not an active SwitchFiber user."));
            }

            return new GpsActorResolution(true, matchedUserId.Value, null);
        }

        if (string.IsNullOrWhiteSpace(headerActor))
        {
            return new GpsActorResolution(false, 0, Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Active technician user required",
                detail: "Missing X-Actor-Email or X-Actor-Id header for GPS upload."));
        }

        await using var headerConn = _db.CreateConnection();
        await headerConn.OpenAsync(ct);
        var userId = await QueryActiveUserByIdentifierAsync(headerConn, headerActor.Trim(), ct);

        if (!userId.HasValue || userId.Value <= 0)
        {
            return new GpsActorResolution(false, 0, Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Active technician user required",
                detail: $"User '{headerActor}' is not an active SwitchFiber user."));
        }

        return new GpsActorResolution(true, userId.Value, null);
    }

    public async Task<TechGpsConfigDto> ReadConfigAsync(CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        return await ReadConfigFromConnectionAsync(conn, ct);
    }

    public async Task<GpsIngestResult> IngestBatchAsync(
        int userId,
        IReadOnlyList<NormalizedGpsPing> orderedPings,
        bool heartbeatOnly,
        CancellationToken ct)
    {
        await using var conn = _db.CreateWriteConnection();
        await conn.OpenAsync(ct);

        var defaults = await ResolveTechDefaultsAsync(conn, userId, ct);
        foreach (var ping in orderedPings)
        {
            ping.TeamId ??= defaults.TeamId;
            var isBackfill = (ping.Flags & 8) != 0;
            if (!isBackfill)
            {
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
        }

        var latest = orderedPings[^1];
        if (defaults.ActiveWorkClockId.HasValue &&
            (latest.Flags & 8) == 0 &&
            string.Equals(latest.ActivityState, "IDLE", StringComparison.Ordinal))
        {
            latest.ActivityState = "ON_SITE";
        }

        var lockResource = $"SwitchReadApi_GpsUser_{userId}";
        var pingsJson = heartbeatOnly ? null : JsonSerializer.Serialize(orderedPings, CamelJsonOptions);

        for (var attempt = 0; attempt < MaxDeadlockRetries; attempt++)
        {
            await using var tx = await conn.BeginTransactionAsync(ct);
            try
            {
                var lockResult = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                    UserAppLockSql,
                    new { LockResource = lockResource },
                    transaction: tx,
                    commandTimeout: 15,
                    cancellationToken: ct));

                if (lockResult < 0)
                {
                    throw new InvalidOperationException($"Failed to acquire GPS user app lock ({lockResult}) for user {userId}.");
                }

                var insertedCount = 0;
                if (!heartbeatOnly)
                {
                    var ip = new DynamicParameters();
                    ip.Add("UserId", userId, DbType.Int32);
                    ip.Add("PingsJson", pingsJson, DbType.String, size: -1);

                    insertedCount = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                        InsertPingsSql,
                        ip,
                        transaction: tx,
                        commandTimeout: _db.CommandTimeoutSeconds,
                        cancellationToken: ct));
                }

                var mp = new DynamicParameters();
                mp.Add("UserId", userId, DbType.Int32);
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
                mp.Add("HeartbeatOnly", heartbeatOnly ? 1 : 0, DbType.Int32);

                var liveRowsAffected = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                    MergeLiveSql,
                    mp,
                    transaction: tx,
                    commandTimeout: _db.CommandTimeoutSeconds,
                    cancellationToken: ct));

                await tx.CommitAsync(ct);

                var dbDupes = heartbeatOnly ? 0 : Math.Max(0, orderedPings.Count - insertedCount);
                return new GpsIngestResult(insertedCount, dbDupes, liveRowsAffected > 0);
            }
            catch (SqlException ex) when (ex.Number == 1205 && attempt < MaxDeadlockRetries - 1)
            {
                await tx.RollbackAsync(CancellationToken.None);
                await Task.Delay(25 * (attempt + 1), ct);
            }
            catch
            {
                await tx.RollbackAsync(CancellationToken.None);
                throw;
            }
        }

        throw new InvalidOperationException("Exceeded maximum deadlock retries during GPS batch ingest.");
    }

    public async Task<GpsLiveResponse> GetLiveLocationsAsync(
        int? teamId,
        int? userId,
        string? status,
        string? search,
        string? bbox,
        CancellationToken ct)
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

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        var config = await ReadConfigFromConnectionAsync(conn, ct);
        if (!config.SchemaReady)
        {
            return new GpsLiveResponse(
                SchemaReady: false,
                LiveStaleMinutes: config.LiveStaleMinutes,
                GeneratedAtUtc: DateTime.UtcNow,
                Items: []);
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
            new CommandDefinition(sql, filter.Parameters, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

        var nowUtc = DateTime.UtcNow;
        var staleThresholdSeconds = Math.Max(60, config.LiveStaleMinutes * 60);
        var statusFilter = string.IsNullOrWhiteSpace(status) ? null : status.Trim().ToUpperInvariant();

        var items = new List<TechLiveLocationDto>(rows.Count);
        foreach (var r in rows)
        {
            var recordedUtc = EnsureUtc(r.RecordedAtUtc);
            var receivedUtc = EnsureUtc(r.ReceivedAtUtc);
            var latestTouch = receivedUtc > recordedUtc ? receivedUtc : recordedUtc;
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
                ActiveClockStartedAtUtc = EnsureUtc(r.ActiveClockStartedAtUtc),
                RecordedAtUtc = recordedUtc,
                ReceivedAtUtc = receivedUtc,
                StaleSeconds = staleSeconds
            });
        }

        return new GpsLiveResponse(
            SchemaReady: true,
            LiveStaleMinutes: config.LiveStaleMinutes,
            GeneratedAtUtc: nowUtc,
            Items: items);
    }

    public async Task<TechGpsRouteResponse> GetRouteAsync(
        int userId,
        DateOnly routeDate,
        DateTime rangeStartUtc,
        DateTime rangeEndUtc,
        int maxPoints,
        bool simplify,
        CancellationToken ct)
    {
        var fromUtc = EnsureUtc(rangeStartUtc);
        var toUtc = EnsureUtc(rangeEndUtc);

        await using var conn = _db.CreateConnection();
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
            """, new { UserId = userId }, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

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
            new { UserId = userId, FromUtc = fromUtc, ToUtc = toUtc },
            commandTimeout: _db.CommandTimeoutSeconds,
            cancellationToken: ct))).AsList();

        foreach (var pt in rawPoints)
        {
            pt.RecordedAtUtc = EnsureUtc(pt.RecordedAtUtc);
        }

        if (rawPoints.Count > 0)
        {
            var latLngs = rawPoints.Select(p => ((double)p.Latitude, (double)p.Longitude)).ToList();
            var totalKm = GpsGeometryHelper.ComputeTotalDistanceKm(latLngs);
            var (movingMin, idleMin) = GpsGeometryHelper.ComputeMovingAndIdleMinutes(rawPoints);
            var stops = GpsGeometryHelper.DetectStops(rawPoints);
            var mockCount = rawPoints.Count(p => (p.Flags & 2) != 0);

            var returnedPoints = simplify && rawPoints.Count > maxPoints
                ? GpsGeometryHelper.SimplifyDouglasPeucker(
                    rawPoints,
                    p => (double)p.Latitude,
                    p => (double)p.Longitude,
                    toleranceMeters: 8.0,
                    maxPoints: maxPoints)
                : rawPoints;

            var encoded = GpsGeometryHelper.EncodePolyline(
                returnedPoints.Select(p => ((double)p.Latitude, (double)p.Longitude)));

            return new TechGpsRouteResponse(
                UserId: userId,
                FullName: userMeta.FullName,
                TeamName: userMeta.TeamName,
                RouteDate: routeDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                FromUtc: fromUtc,
                ToUtc: toUtc,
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
                Stops: stops);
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
            commandTimeout: _db.CommandTimeoutSeconds,
            cancellationToken: ct));

        if (archive is not null)
        {
            var firstPingUtc = EnsureUtc(archive.FirstPingAtUtc);
            var lastPingUtc = EnsureUtc(archive.LastPingAtUtc);
            var decoded = GpsGeometryHelper.DecodePolyline(archive.EncodedPolyline);
            var archivePoints = decoded.Select((pt, idx) =>
            {
                var stamp = firstPingUtc ?? fromUtc;
                if (decoded.Count > 1 && firstPingUtc.HasValue && lastPingUtc.HasValue)
                {
                    var span = lastPingUtc.Value - firstPingUtc.Value;
                    stamp = firstPingUtc.Value.AddSeconds(span.TotalSeconds * idx / (decoded.Count - 1));
                }

                return new GpsRoutePointDto
                {
                    RecordedAtUtc = EnsureUtc(stamp),
                    Latitude = (decimal)Math.Round(pt.Lat, 6),
                    Longitude = (decimal)Math.Round(pt.Lng, 6)
                };
            }).ToList();

            var rawStops = !string.IsNullOrWhiteSpace(archive.StopsJson)
                ? (JsonSerializer.Deserialize<List<GpsRouteStopDto>>(archive.StopsJson) ?? [])
                : [];
            var stops = rawStops
                .Select(s => s with
                {
                    StartedAtUtc = EnsureUtc(s.StartedAtUtc),
                    EndedAtUtc = EnsureUtc(s.EndedAtUtc)
                })
                .ToList();

            return new TechGpsRouteResponse(
                UserId: userId,
                FullName: userMeta.FullName,
                TeamName: userMeta.TeamName,
                RouteDate: routeDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                FromUtc: fromUtc,
                ToUtc: toUtc,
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
                Stops: stops);
        }

        return new TechGpsRouteResponse(
            UserId: userId,
            FullName: userMeta.FullName,
            TeamName: userMeta.TeamName,
            RouteDate: routeDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            FromUtc: fromUtc,
            ToUtc: toUtc,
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
            Stops: []);
    }

    public async Task<IReadOnlyList<TechGpsDailySummaryDto>> GetDailySummaryAsync(
        DateOnly startDate,
        DateOnly endDate,
        int? teamId,
        int? userId,
        CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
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
            new CommandDefinition(sql, filter.Parameters, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

        foreach (var row in rows)
        {
            row.FirstPingAtUtc = EnsureUtc(row.FirstPingAtUtc);
            row.LastPingAtUtc = EnsureUtc(row.LastPingAtUtc);
        }

        return rows;
    }

    public async Task<GpsConfigUpdateResult> UpdateConfigAsync(
        TechGpsConfigDto newConfig,
        string actorEmail,
        CancellationToken ct)
    {
        await using var conn = _db.CreateWriteConnection();
        await conn.OpenAsync(ct);

        var current = await ReadConfigFromConnectionAsync(conn, ct);
        if (!current.SchemaReady)
        {
            return new GpsConfigUpdateResult(false, null, null);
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

        var p = new DynamicParameters();
        p.Add("TrackingEnabled", newConfig.TrackingEnabled, DbType.Boolean);
        p.Add("ShiftOnly", newConfig.ShiftOnly, DbType.Boolean);
        p.Add("MovingIntervalSeconds", newConfig.MovingIntervalSeconds, DbType.Int32);
        p.Add("MinDistanceMeters", newConfig.MinDistanceMeters, DbType.Int32);
        p.Add("StationaryHeartbeatSeconds", newConfig.StationaryHeartbeatSeconds, DbType.Int32);
        p.Add("MaxAccuracyMeters", newConfig.MaxAccuracyMeters, DbType.Int32);
        p.Add("RawRetentionDays", newConfig.RawRetentionDays, DbType.Int32);
        p.Add("LiveStaleMinutes", newConfig.LiveStaleMinutes, DbType.Int32);
        p.Add("MaxBatchSize", newConfig.MaxBatchSize, DbType.Int32);
        p.Add("Actor", AuditWriter.Truncate(actorEmail, 150), DbType.String, size: 150);

        await conn.ExecuteAsync(new CommandDefinition(upsertSql, p, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        var updated = await ReadConfigFromConnectionAsync(conn, ct);
        return new GpsConfigUpdateResult(true, current, updated);
    }

    private static async Task<TechGpsConfigDto> ReadConfigFromConnectionAsync(SqlConnection conn, CancellationToken ct)
    {
        const string sql = """
            DECLARE @Ready INT = CASE
                WHEN OBJECT_ID(N'dbo.TechLiveLocation', N'U') IS NOT NULL
                 AND OBJECT_ID(N'dbo.TechGpsPings', N'U') IS NOT NULL
                 AND OBJECT_ID(N'dbo.TechGpsDailyRoutes', N'U') IS NOT NULL
                 AND OBJECT_ID(N'dbo.TechGpsConfig', N'U') IS NOT NULL
                THEN 1 ELSE 0 END;

            SELECT @Ready AS SchemaReady;

            IF @Ready = 1
            BEGIN
                SELECT TOP 1
                    TrackingEnabled, ShiftOnly, MovingIntervalSeconds, MinDistanceMeters,
                    StationaryHeartbeatSeconds, MaxAccuracyMeters, RawRetentionDays, LiveStaleMinutes,
                    MaxBatchSize, UpdatedBy, UpdatedAtUtc
                FROM dbo.TechGpsConfig
                WHERE Id = 1;
            END
            """;

        using var multi = await conn.QueryMultipleAsync(
            new CommandDefinition(sql, commandTimeout: 10, cancellationToken: ct));

        var schemaReady = await multi.ReadSingleAsync<int>() == 1;
        if (!schemaReady)
        {
            return DefaultConfig(schemaReady: false);
        }

        var row = await multi.ReadSingleOrDefaultAsync<ConfigRow>();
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
                UpdatedAtUtc: EnsureUtc(row.UpdatedAtUtc));
    }

    private static Task<int?> QueryActiveUserByIdentifierAsync(SqlConnection conn, string identifier, CancellationToken ct)
    {
        var lookupTrimmed = identifier.Trim();
        int? lookupId = int.TryParse(lookupTrimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId)
            ? parsedId
            : null;

        const string sql = """
            SELECT TOP 1 id
            FROM dbo.[User]
            WHERE active = 1
              AND (
                  email = @LookupTrimmed
                  OR username = @LookupTrimmed
                  OR (@LookupId IS NOT NULL AND id = @LookupId)
              );
            """;

        return conn.QuerySingleOrDefaultAsync<int?>(
            new CommandDefinition(
                sql,
                new { LookupTrimmed = lookupTrimmed, LookupId = lookupId },
                commandTimeout: 10,
                cancellationToken: ct));
    }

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
