using System.Data;
using System.Diagnostics;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using SwitchReadApi.Common;
using SwitchReadApi.Data;
using SwitchReadApi.Models;

namespace SwitchReadApi.Services;

public sealed record GpsRollupTelemetry(
    bool IsPaused,
    int IntervalSeconds,
    DateTime? LastRunUtc,
    long LastDurationMs,
    int LastRoutesRolledUp,
    int LastPingsPruned,
    string? LastError);

public sealed class GpsRollupService : BackgroundService
{
    private const string AppLockResource = "SwitchReadApi_GpsRollup";
    private const int DefaultIntervalSeconds = 3600;
    private const int DefaultRetentionDays = 60;

    private readonly SqlConnectionFactory _db;
    private readonly ILogger<GpsRollupService> _logger;
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);
    private readonly object _telemetryLock = new();

    private volatile bool _paused;
    private volatile bool _runNowRequested;
    private int _intervalSeconds = DefaultIntervalSeconds;

    private DateTime? _lastRunUtc;
    private long _lastDurationMs;
    private int _lastRoutesRolledUp;
    private int _lastPingsPruned;
    private string? _lastError;

    public GpsRollupService(SqlConnectionFactory db, ILogger<GpsRollupService> logger)
    {
        _db = db;
        _logger = logger;
    }

    public bool IsPaused => _paused;
    public int EffectiveIntervalSeconds => Math.Clamp(Volatile.Read(ref _intervalSeconds), 30, 86_400);

    public void SetPaused(bool paused)
    {
        _paused = paused;
        if (!paused)
        {
            WakeLoop();
        }
    }

    public void TriggerNow()
    {
        _runNowRequested = true;
        WakeLoop();
    }

    public void UpdateIntervalSeconds(int seconds)
    {
        var clamped = Math.Clamp(seconds, 30, 86_400);
        Volatile.Write(ref _intervalSeconds, clamped);
        WakeLoop();
    }

    public GpsRollupTelemetry GetTelemetrySnapshot()
    {
        lock (_telemetryLock)
        {
            return new GpsRollupTelemetry(
                IsPaused: _paused,
                IntervalSeconds: EffectiveIntervalSeconds,
                LastRunUtc: _lastRunUtc,
                LastDurationMs: _lastDurationMs,
                LastRoutesRolledUp: _lastRoutesRolledUp,
                LastPingsPruned: _lastPingsPruned,
                LastError: _lastError);
        }
    }

    private void WakeLoop()
    {
        if (_wakeSignal.CurrentCount == 0)
        {
            try
            {
                _wakeSignal.Release();
            }
            catch (SemaphoreFullException)
            {
                // Already signaled
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var runNow = _runNowRequested;
            _runNowRequested = false;

            if (!_paused || runNow)
            {
                await RunTickAsync(stoppingToken);
            }

            try
            {
                await _wakeSignal.WaitAsync(TimeSpan.FromSeconds(EffectiveIntervalSeconds), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public async Task RunTickAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var rolledUp = 0;
        var pruned = 0;

        try
        {
            await using var conn = _db.CreateWriteConnection();
            await conn.OpenAsync(ct);

            var lockParams = new DynamicParameters();
            lockParams.Add("Resource", AppLockResource, DbType.String, size: 255);
            lockParams.Add("LockMode", "Exclusive", DbType.String, size: 32);
            lockParams.Add("LockOwner", "Session", DbType.String, size: 32);
            lockParams.Add("LockTimeout", 0, DbType.Int32);
            lockParams.Add("Result", dbType: DbType.Int32, direction: ParameterDirection.ReturnValue);

            await conn.ExecuteAsync(new CommandDefinition(
                "sp_getapplock",
                lockParams,
                commandType: CommandType.StoredProcedure,
                commandTimeout: 10,
                cancellationToken: ct));

            var lockCode = lockParams.Get<int>("Result");
            if (lockCode < 0)
            {
                return;
            }

            try
            {
                var retentionDays = await ReadRetentionDaysAsync(conn, ct);
                var manilaToday = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(8));
                var dates = new[] { manilaToday.AddDays(-1), manilaToday };

                foreach (var routeDate in dates)
                {
                    if (!GpsGeometryHelper.TryParseManilaDateRange(routeDate.ToString("yyyy-MM-dd"), out _, out var fromUtc, out var toUtc))
                    {
                        continue;
                    }

                    const string usersSql = """
                        SELECT DISTINCT UserId
                        FROM dbo.TechGpsPings
                        WHERE RecordedAtUtc >= @FromUtc
                          AND RecordedAtUtc < @ToUtc;
                        """;

                    var userIds = (await conn.QueryAsync<int>(new CommandDefinition(
                        usersSql,
                        new { FromUtc = fromUtc, ToUtc = toUtc },
                        commandTimeout: _db.CommandTimeoutSeconds,
                        cancellationToken: ct))).AsList();

                    foreach (var userId in userIds)
                    {
                        if (await RollupUserDayAsync(conn, userId, routeDate, fromUtc, toUtc, ct))
                        {
                            rolledUp++;
                        }
                    }
                }

                var cutoffUtc = DateTime.UtcNow.AddDays(-Math.Clamp(retentionDays, 7, 365));
                for (var batch = 0; batch < 20; batch++)
                {
                    var deleted = await conn.ExecuteAsync(new CommandDefinition(
                        "DELETE TOP (5000) FROM dbo.TechGpsPings WHERE RecordedAtUtc < @CutoffUtc;",
                        new { CutoffUtc = cutoffUtc },
                        commandTimeout: _db.CommandTimeoutSeconds,
                        cancellationToken: ct));

                    pruned += deleted;
                    if (deleted < 5000)
                    {
                        break;
                    }
                }

                UpdateTelemetry(sw.ElapsedMilliseconds, rolledUp, pruned, null);
            }
            finally
            {
                try
                {
                    await conn.ExecuteAsync(new CommandDefinition(
                        "EXEC sp_releaseapplock @Resource = @Resource, @LockOwner = N'Session';",
                        new { Resource = AppLockResource },
                        commandTimeout: 5,
                        cancellationToken: CancellationToken.None));
                }
                catch
                {
                    // Ignore release failures on closing connection
                }
            }
        }
        catch (SqlException ex) when (ex.Number == 208)
        {
            UpdateTelemetry(sw.ElapsedMilliseconds, 0, 0, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "GPS daily rollup tick failed.");
            UpdateTelemetry(sw.ElapsedMilliseconds, rolledUp, pruned, ex.Message);
        }
    }

    private async Task<int> ReadRetentionDaysAsync(SqlConnection conn, CancellationToken ct)
    {
        try
        {
            var days = await conn.ExecuteScalarAsync<int?>(new CommandDefinition(
                "SELECT TOP 1 RawRetentionDays FROM dbo.TechGpsConfig WHERE Id = 1;",
                commandTimeout: 10,
                cancellationToken: ct));
            return days is >= 7 and <= 365 ? days.Value : DefaultRetentionDays;
        }
        catch (SqlException ex) when (ex.Number == 208)
        {
            return DefaultRetentionDays;
        }
    }

    private async Task<bool> RollupUserDayAsync(
        SqlConnection conn,
        int userId,
        DateOnly routeDate,
        DateTime fromUtc,
        DateTime toUtc,
        CancellationToken ct)
    {
        const string selectSql = """
            SELECT
                RecordedAtUtc AS RecordedAtUtc,
                Latitude AS Latitude,
                Longitude AS Longitude,
                AccuracyMeters AS AccuracyMeters,
                SpeedKmh AS SpeedKmh,
                HeadingDeg AS HeadingDeg,
                BatteryPct AS BatteryPct,
                Flags AS Flags,
                TeamId AS TeamId,
                CASE EntityType WHEN 1 THEN 'JOB_ORDER' WHEN 2 THEN 'SERVICE_ORDER' ELSE NULL END AS EntityType,
                EntityId AS EntityId
            FROM dbo.TechGpsPings
            WHERE UserId = @UserId
              AND RecordedAtUtc >= @FromUtc
              AND RecordedAtUtc < @ToUtc
            ORDER BY RecordedAtUtc ASC, Id ASC;
            """;

        var rows = (await conn.QueryAsync<PingRollupRow>(new CommandDefinition(
            selectSql,
            new { UserId = userId, FromUtc = fromUtc, ToUtc = toUtc },
            commandTimeout: _db.CommandTimeoutSeconds,
            cancellationToken: ct))).AsList();

        if (rows.Count == 0)
        {
            return false;
        }

        var points = rows.Select(r => new GpsRoutePointDto
        {
            RecordedAtUtc = r.RecordedAtUtc,
            Latitude = r.Latitude,
            Longitude = r.Longitude,
            AccuracyMeters = r.AccuracyMeters,
            SpeedKmh = r.SpeedKmh,
            HeadingDeg = r.HeadingDeg,
            BatteryPct = r.BatteryPct,
            Flags = r.Flags,
            EntityType = r.EntityType,
            EntityId = r.EntityId
        }).ToList();

        var teamId = rows.LastOrDefault(r => r.TeamId.HasValue)?.TeamId;
        var latLngs = points.Select(p => ((double)p.Latitude, (double)p.Longitude)).ToList();
        var totalDistanceKm = GpsGeometryHelper.ComputeTotalDistanceKm(latLngs);
        var (movingMin, idleMin) = GpsGeometryHelper.ComputeMovingAndIdleMinutes(points);
        var stops = GpsGeometryHelper.DetectStops(points);
        var simplified = GpsGeometryHelper.SimplifyDouglasPeucker(
            points,
            p => (double)p.Latitude,
            p => (double)p.Longitude,
            toleranceMeters: 12.0,
            maxPoints: 1500);
        var encodedPolyline = GpsGeometryHelper.EncodePolyline(
            simplified.Select(p => ((double)p.Latitude, (double)p.Longitude)));
        var stopsJson = stops.Count > 0 ? JsonSerializer.Serialize(stops) : null;
        var mockCount = points.Count(p => (p.Flags & 2) != 0);

        const string mergeSql = """
            MERGE dbo.TechGpsDailyRoutes AS target
            USING (SELECT @RouteDate AS RouteDate, @UserId AS UserId) AS src
               ON target.RouteDate = src.RouteDate AND target.UserId = src.UserId
            WHEN MATCHED THEN
                UPDATE SET
                    TeamId = @TeamId,
                    TotalDistanceKm = @TotalDistanceKm,
                    MovingMinutes = @MovingMinutes,
                    IdleMinutes = @IdleMinutes,
                    StopsCount = @StopsCount,
                    RawPingCount = @RawPingCount,
                    MockFlaggedCount = @MockFlaggedCount,
                    EncodedPolyline = @EncodedPolyline,
                    StopsJson = @StopsJson,
                    FirstPingAtUtc = @FirstPingAtUtc,
                    LastPingAtUtc = @LastPingAtUtc,
                    ComputedAtUtc = SYSUTCDATETIME()
            WHEN NOT MATCHED THEN
                INSERT (
                    RouteDate, UserId, TeamId, TotalDistanceKm, MovingMinutes, IdleMinutes,
                    StopsCount, RawPingCount, MockFlaggedCount, EncodedPolyline, StopsJson,
                    FirstPingAtUtc, LastPingAtUtc, ComputedAtUtc
                )
                VALUES (
                    @RouteDate, @UserId, @TeamId, @TotalDistanceKm, @MovingMinutes, @IdleMinutes,
                    @StopsCount, @RawPingCount, @MockFlaggedCount, @EncodedPolyline, @StopsJson,
                    @FirstPingAtUtc, @LastPingAtUtc, SYSUTCDATETIME()
                );
            """;

        var p = new DynamicParameters();
        p.Add("RouteDate", routeDate.ToDateTime(TimeOnly.MinValue), DbType.Date);
        p.Add("UserId", userId, DbType.Int32);
        p.Add("TeamId", teamId, DbType.Int32);
        p.Add("TotalDistanceKm", (decimal)totalDistanceKm, DbType.Decimal);
        p.Add("MovingMinutes", (short)Math.Clamp(movingMin, 0, short.MaxValue), DbType.Int16);
        p.Add("IdleMinutes", (short)Math.Clamp(idleMin, 0, short.MaxValue), DbType.Int16);
        p.Add("StopsCount", (short)Math.Clamp(stops.Count, 0, short.MaxValue), DbType.Int16);
        p.Add("RawPingCount", points.Count, DbType.Int32);
        p.Add("MockFlaggedCount", mockCount, DbType.Int32);
        p.Add("EncodedPolyline", encodedPolyline, DbType.String);
        p.Add("StopsJson", stopsJson, DbType.String);
        p.Add("FirstPingAtUtc", points[0].RecordedAtUtc, DbType.DateTime2);
        p.Add("LastPingAtUtc", points[^1].RecordedAtUtc, DbType.DateTime2);

        await conn.ExecuteAsync(new CommandDefinition(
            mergeSql,
            p,
            commandTimeout: _db.CommandTimeoutSeconds,
            cancellationToken: ct));

        return true;
    }

    private void UpdateTelemetry(long durationMs, int rolledUp, int pruned, string? error)
    {
        lock (_telemetryLock)
        {
            _lastRunUtc = DateTime.UtcNow;
            _lastDurationMs = durationMs;
            _lastRoutesRolledUp = rolledUp;
            _lastPingsPruned = pruned;
            _lastError = error;
        }
    }

    private sealed class PingRollupRow
    {
        public DateTime RecordedAtUtc { get; set; }
        public decimal Latitude { get; set; }
        public decimal Longitude { get; set; }
        public short? AccuracyMeters { get; set; }
        public decimal? SpeedKmh { get; set; }
        public short? HeadingDeg { get; set; }
        public byte? BatteryPct { get; set; }
        public byte Flags { get; set; }
        public int? TeamId { get; set; }
        public string? EntityType { get; set; }
        public int? EntityId { get; set; }
    }
}
