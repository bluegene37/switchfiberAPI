using System.Globalization;
using Microsoft.AspNetCore.Http;
using SwitchReadApi.Common;
using SwitchReadApi.Models;
using SwitchReadApi.Services;

namespace SwitchReadApi.Tests.TestSupport;

public sealed record TestUserSeed(
    int Id,
    bool Active,
    string Email,
    string Username,
    string FullName,
    int? TeamId = null,
    long? ActiveWorkClockId = null,
    string? ActiveEntityType = null,
    int? ActiveEntityId = null);

public sealed class StoredPingRecord
{
    public int UserId { get; init; }
    public DateTime RecordedAtUtc { get; init; }
    public decimal Latitude { get; init; }
    public decimal Longitude { get; init; }
    public short? AccuracyMeters { get; init; }
    public decimal? SpeedKmh { get; init; }
    public short? HeadingDeg { get; init; }
    public byte? BatteryPct { get; init; }
    public byte Flags { get; init; }
    public string ActivityState { get; init; } = "IDLE";
    public int? TeamId { get; init; }
    public long? WorkClockSessionId { get; init; }
    public string? EntityType { get; init; }
    public int? EntityId { get; init; }
}

public sealed class StoredLiveRecord
{
    public int UserId { get; set; }
    public int? TeamId { get; set; }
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
    public DateTime RecordedAtUtc { get; set; }
    public DateTime ReceivedAtUtc { get; set; }
}

public sealed class InMemoryGpsRepository : IGpsRepository
{
    private readonly object _sync = new();
    private readonly Dictionary<int, TestUserSeed> _users = new();
    private readonly Dictionary<(int UserId, DateTime RecordedAtUtc), StoredPingRecord> _pings = new();
    private readonly Dictionary<int, StoredLiveRecord> _live = new();

    private TechGpsConfigDto _config = new(
        SchemaReady: true,
        TrackingEnabled: true,
        ShiftOnly: true,
        MovingIntervalSeconds: 20,
        MinDistanceMeters: 35,
        StationaryHeartbeatSeconds: 240,
        MaxAccuracyMeters: 100,
        RawRetentionDays: 60,
        LiveStaleMinutes: 5,
        MaxBatchSize: 250,
        UpdatedBy: "admin@switchfiber.ph",
        UpdatedAtUtc: new DateTime(2026, 12, 19, 4, 0, 0, DateTimeKind.Unspecified));

    public InMemoryGpsRepository()
    {
        SeedDefaultUsers();
    }

    public void Reset()
    {
        lock (_sync)
        {
            _users.Clear();
            _pings.Clear();
            _live.Clear();
            _config = new TechGpsConfigDto(
                SchemaReady: true,
                TrackingEnabled: true,
                ShiftOnly: true,
                MovingIntervalSeconds: 20,
                MinDistanceMeters: 35,
                StationaryHeartbeatSeconds: 240,
                MaxAccuracyMeters: 100,
                RawRetentionDays: 60,
                LiveStaleMinutes: 5,
                MaxBatchSize: 250,
                UpdatedBy: "admin@switchfiber.ph",
                UpdatedAtUtc: new DateTime(2026, 12, 19, 4, 0, 0, DateTimeKind.Unspecified));
            SeedDefaultUsers();
        }
    }

    public void SetConfig(TechGpsConfigDto config)
    {
        lock (_sync)
        {
            _config = config;
        }
    }

    public void SeedUser(TestUserSeed user)
    {
        lock (_sync)
        {
            _users[user.Id] = user;
        }
    }

    public IReadOnlyList<StoredPingRecord> GetStoredPings(int userId)
    {
        lock (_sync)
        {
            return _pings.Values
                .Where(p => p.UserId == userId)
                .OrderBy(p => p.RecordedAtUtc)
                .ToList();
        }
    }

    public StoredLiveRecord? GetStoredLive(int userId)
    {
        lock (_sync)
        {
            if (!_live.TryGetValue(userId, out var r))
            {
                return null;
            }

            return new StoredLiveRecord
            {
                UserId = r.UserId,
                TeamId = r.TeamId,
                Latitude = r.Latitude,
                Longitude = r.Longitude,
                AccuracyMeters = r.AccuracyMeters,
                SpeedKmh = r.SpeedKmh,
                HeadingDeg = r.HeadingDeg,
                BatteryPct = r.BatteryPct,
                Flags = r.Flags,
                ActivityState = r.ActivityState,
                ActiveEntityType = r.ActiveEntityType,
                ActiveEntityId = r.ActiveEntityId,
                ActiveWorkClockId = r.ActiveWorkClockId,
                RecordedAtUtc = r.RecordedAtUtc,
                ReceivedAtUtc = r.ReceivedAtUtc
            };
        }
    }

    public Task<GpsActorResolution> ResolveActiveUserAsync(
        string? headerActor,
        int? headerActorId,
        GpsTokenClaims? tokenClaims,
        CancellationToken ct)
    {
        lock (_sync)
        {
            if (tokenClaims is not null)
            {
                if (headerActorId.HasValue &&
                    headerActorId.Value > 0 &&
                    tokenClaims.UserId.HasValue &&
                    tokenClaims.UserId.Value > 0 &&
                    headerActorId.Value != tokenClaims.UserId.Value)
                {
                    return Task.FromResult(new GpsActorResolution(false, 0, Results.Problem(
                        statusCode: StatusCodes.Status403Forbidden,
                        title: "Actor identity mismatch",
                        detail: "X-Actor-Id does not match the authenticated Bearer token.")));
                }

                TestUserSeed? matched;
                if (tokenClaims.UserId.HasValue && tokenClaims.UserId.Value > 0)
                {
                    matched = _users.Values.FirstOrDefault(u => u.Active && u.Id == tokenClaims.UserId.Value);
                }
                else
                {
                    var identity = !string.IsNullOrWhiteSpace(tokenClaims.Email)
                        ? tokenClaims.Email.Trim()
                        : (!string.IsNullOrWhiteSpace(tokenClaims.Username) ? tokenClaims.Username.Trim() : tokenClaims.Subject.Trim());
                    matched = FindActiveUser(identity);
                }

                if (matched is null)
                {
                    return Task.FromResult(new GpsActorResolution(false, 0, Results.Problem(
                        statusCode: StatusCodes.Status403Forbidden,
                        title: "Active technician user required",
                        detail: "Authenticated user is not an active SwitchFiber user.")));
                }

                return Task.FromResult(new GpsActorResolution(true, matched.Id, null));
            }

            if (string.IsNullOrWhiteSpace(headerActor))
            {
                return Task.FromResult(new GpsActorResolution(false, 0, Results.Problem(
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "Active technician user required",
                    detail: "Missing X-Actor-Email or X-Actor-Id header for GPS upload.")));
            }

            var headerUser = FindActiveUser(headerActor.Trim());
            if (headerUser is null)
            {
                return Task.FromResult(new GpsActorResolution(false, 0, Results.Problem(
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "Active technician user required",
                    detail: $"User '{headerActor}' is not an active SwitchFiber user.")));
            }

            return Task.FromResult(new GpsActorResolution(true, headerUser.Id, null));
        }
    }

    public Task<TechGpsConfigDto> ReadConfigAsync(CancellationToken ct)
    {
        lock (_sync)
        {
            return Task.FromResult(_config with
            {
                UpdatedAtUtc = SqlGpsRepository.EnsureUtc(_config.UpdatedAtUtc)
            });
        }
    }

    public Task<GpsIngestResult> IngestBatchAsync(
        int userId,
        IReadOnlyList<NormalizedGpsPing> orderedPings,
        bool heartbeatOnly,
        CancellationToken ct)
    {
        lock (_sync)
        {
            _users.TryGetValue(userId, out var user);
            var working = orderedPings.Select(p => new NormalizedGpsPing
            {
                RecordedAtUtc = p.RecordedAtUtc,
                Latitude = p.Latitude,
                Longitude = p.Longitude,
                AccuracyMeters = p.AccuracyMeters,
                SpeedKmh = p.SpeedKmh,
                HeadingDeg = p.HeadingDeg,
                BatteryPct = p.BatteryPct,
                Flags = p.Flags,
                ActivityState = p.ActivityState,
                TeamId = p.TeamId ?? user?.TeamId,
                WorkClockSessionId = p.WorkClockSessionId,
                EntityTypeCode = p.EntityTypeCode,
                EntityTypeLabel = p.EntityTypeLabel,
                EntityId = p.EntityId
            }).ToList();

            byte? defaultEntityCode = user?.ActiveEntityType?.ToUpperInvariant() switch
            {
                "JOB_ORDER" => 1,
                "SERVICE_ORDER" => 2,
                _ => null
            };

            foreach (var ping in working)
            {
                var isBackfill = (ping.Flags & 8) != 0;
                if (!isBackfill && user is not null)
                {
                    if (!ping.WorkClockSessionId.HasValue && user.ActiveWorkClockId.HasValue)
                    {
                        ping.WorkClockSessionId = user.ActiveWorkClockId;
                    }

                    if (!ping.EntityTypeCode.HasValue && defaultEntityCode.HasValue)
                    {
                        ping.EntityTypeCode = defaultEntityCode;
                        ping.EntityTypeLabel = user.ActiveEntityType;
                        ping.EntityId = user.ActiveEntityId;
                    }
                }
            }

            var latest = working[^1];
            if (user?.ActiveWorkClockId.HasValue == true &&
                (latest.Flags & 8) == 0 &&
                string.Equals(latest.ActivityState, "IDLE", StringComparison.Ordinal))
            {
                latest.ActivityState = "ON_SITE";
            }

            var insertedCount = 0;
            if (!heartbeatOnly)
            {
                foreach (var ping in working)
                {
                    var key = (userId, ping.RecordedAtUtc);
                    if (_pings.ContainsKey(key))
                    {
                        continue;
                    }

                    _pings[key] = new StoredPingRecord
                    {
                        UserId = userId,
                        RecordedAtUtc = ping.RecordedAtUtc,
                        Latitude = ping.Latitude,
                        Longitude = ping.Longitude,
                        AccuracyMeters = ping.AccuracyMeters,
                        SpeedKmh = ping.SpeedKmh,
                        HeadingDeg = ping.HeadingDeg,
                        BatteryPct = ping.BatteryPct,
                        Flags = ping.Flags,
                        ActivityState = ping.ActivityState,
                        TeamId = ping.TeamId,
                        WorkClockSessionId = ping.WorkClockSessionId,
                        EntityType = ping.EntityTypeLabel,
                        EntityId = ping.EntityId
                    };
                    insertedCount++;
                }
            }

            var liveUpdated = false;
            var nowUtc = DateTime.UtcNow;
            if (!_live.TryGetValue(userId, out var currentLive))
            {
                _live[userId] = new StoredLiveRecord
                {
                    UserId = userId,
                    TeamId = latest.TeamId,
                    Latitude = latest.Latitude,
                    Longitude = latest.Longitude,
                    AccuracyMeters = latest.AccuracyMeters,
                    SpeedKmh = latest.SpeedKmh,
                    HeadingDeg = latest.HeadingDeg,
                    BatteryPct = latest.BatteryPct,
                    Flags = latest.Flags,
                    ActivityState = latest.ActivityState,
                    ActiveEntityType = latest.EntityTypeLabel,
                    ActiveEntityId = latest.EntityId,
                    ActiveWorkClockId = latest.WorkClockSessionId,
                    RecordedAtUtc = latest.RecordedAtUtc,
                    ReceivedAtUtc = nowUtc
                };
                liveUpdated = true;
            }
            else if (latest.RecordedAtUtc >= currentLive.RecordedAtUtc)
            {
                currentLive.TeamId = latest.TeamId ?? currentLive.TeamId;
                currentLive.Latitude = latest.Latitude;
                currentLive.Longitude = latest.Longitude;
                currentLive.AccuracyMeters = latest.AccuracyMeters;
                currentLive.SpeedKmh = latest.SpeedKmh;
                currentLive.HeadingDeg = latest.HeadingDeg;
                currentLive.BatteryPct = latest.BatteryPct ?? currentLive.BatteryPct;
                currentLive.Flags = latest.Flags;
                currentLive.ActivityState = latest.ActivityState;
                currentLive.ActiveEntityType = latest.EntityTypeLabel;
                currentLive.ActiveEntityId = latest.EntityId;
                currentLive.ActiveWorkClockId = latest.WorkClockSessionId;
                currentLive.RecordedAtUtc = latest.RecordedAtUtc;
                currentLive.ReceivedAtUtc = nowUtc;
                liveUpdated = true;
            }
            else if (heartbeatOnly)
            {
                currentLive.BatteryPct = latest.BatteryPct ?? currentLive.BatteryPct;
                currentLive.Flags = (byte)((currentLive.Flags & 249) | (latest.Flags & 6));
                currentLive.ReceivedAtUtc = nowUtc;
                liveUpdated = true;
            }

            var dbDupes = heartbeatOnly ? 0 : Math.Max(0, working.Count - insertedCount);
            return Task.FromResult(new GpsIngestResult(insertedCount, dbDupes, liveUpdated));
        }
    }

    public Task<GpsLiveResponse> GetLiveLocationsAsync(
        int? teamId,
        int? userId,
        string? status,
        string? search,
        string? bbox,
        CancellationToken ct)
    {
        lock (_sync)
        {
            var nowUtc = DateTime.UtcNow;
            var items = _live.Values
                .Where(r => !teamId.HasValue || r.TeamId == teamId.Value)
                .Where(r => !userId.HasValue || r.UserId == userId.Value)
                .Select(r =>
                {
                    _users.TryGetValue(r.UserId, out var user);
                    var recordedUtc = SqlGpsRepository.EnsureUtc(r.RecordedAtUtc);
                    var receivedUtc = SqlGpsRepository.EnsureUtc(r.ReceivedAtUtc);
                    var latestTouch = receivedUtc > recordedUtc ? receivedUtc : recordedUtc;
                    var staleSeconds = Math.Max(0, (int)Math.Floor((nowUtc - latestTouch).TotalSeconds));
                    var isMoving = (r.Flags & 1) != 0 || (r.SpeedKmh.HasValue && r.SpeedKmh.Value >= 3m) ||
                                   string.Equals(r.ActivityState, "MOVING", StringComparison.OrdinalIgnoreCase);

                    var connectionStatus = staleSeconds > Math.Max(60, _config.LiveStaleMinutes * 60) ||
                                           string.Equals(r.ActivityState, "OFF_DUTY", StringComparison.OrdinalIgnoreCase)
                        ? "OFFLINE"
                        : (r.ActiveWorkClockId.HasValue || string.Equals(r.ActivityState, "ON_SITE", StringComparison.OrdinalIgnoreCase)
                            ? "ON_SITE"
                            : (isMoving ? "MOVING" : "IDLE"));

                    return new TechLiveLocationDto
                    {
                        UserId = r.UserId,
                        FullName = user?.FullName ?? $"User #{r.UserId}",
                        Email = user?.Email,
                        Username = user?.Username,
                        TeamId = r.TeamId,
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
                        RecordedAtUtc = recordedUtc,
                        ReceivedAtUtc = receivedUtc,
                        StaleSeconds = staleSeconds
                    };
                })
                .Where(dto => string.IsNullOrWhiteSpace(status) ||
                              string.Equals(dto.ConnectionStatus, status.Trim(), StringComparison.OrdinalIgnoreCase))
                .ToList();

            return Task.FromResult(new GpsLiveResponse(
                SchemaReady: _config.SchemaReady,
                LiveStaleMinutes: _config.LiveStaleMinutes,
                GeneratedAtUtc: nowUtc,
                Items: items));
        }
    }

    public Task<TechGpsRouteResponse> GetRouteAsync(
        int userId,
        DateOnly routeDate,
        DateTime rangeStartUtc,
        DateTime rangeEndUtc,
        int maxPoints,
        bool simplify,
        CancellationToken ct)
    {
        lock (_sync)
        {
            var fromUtc = SqlGpsRepository.EnsureUtc(rangeStartUtc);
            var toUtc = SqlGpsRepository.EnsureUtc(rangeEndUtc);
            _users.TryGetValue(userId, out var user);

            var rawPoints = _pings.Values
                .Where(p => p.UserId == userId && p.RecordedAtUtc >= fromUtc && p.RecordedAtUtc < toUtc)
                .OrderBy(p => p.RecordedAtUtc)
                .Select(p => new GpsRoutePointDto
                {
                    RecordedAtUtc = SqlGpsRepository.EnsureUtc(p.RecordedAtUtc),
                    Latitude = p.Latitude,
                    Longitude = p.Longitude,
                    AccuracyMeters = p.AccuracyMeters,
                    SpeedKmh = p.SpeedKmh,
                    HeadingDeg = p.HeadingDeg,
                    BatteryPct = p.BatteryPct,
                    Flags = p.Flags,
                    EntityType = p.EntityType,
                    EntityId = p.EntityId
                })
                .ToList();

            var mockCount = rawPoints.Count(p => p.IsMocked);
            var stops = GpsGeometryHelper.DetectStops(rawPoints);
            var (movingMin, idleMin) = GpsGeometryHelper.ComputeMovingAndIdleMinutes(rawPoints);
            var totalKm = GpsGeometryHelper.ComputeTotalDistanceKm(
                rawPoints.Select(p => ((double)p.Latitude, (double)p.Longitude)).ToList());
            var encoded = GpsGeometryHelper.EncodePolyline(
                rawPoints.Select(p => ((double)p.Latitude, (double)p.Longitude)));

            return Task.FromResult(new TechGpsRouteResponse(
                UserId: userId,
                FullName: user?.FullName,
                TeamName: null,
                RouteDate: routeDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                FromUtc: fromUtc,
                ToUtc: toUtc,
                Source: "RAW",
                RawPointCount: rawPoints.Count,
                ReturnedPointCount: rawPoints.Count,
                TotalDistanceKm: totalKm,
                MovingMinutes: movingMin,
                IdleMinutes: idleMin,
                StopsCount: stops.Count,
                MockFlaggedCount: mockCount,
                EncodedPolyline: encoded,
                Points: rawPoints,
                Stops: stops));
        }
    }

    public Task<IReadOnlyList<TechGpsDailySummaryDto>> GetDailySummaryAsync(
        DateOnly startDate,
        DateOnly endDate,
        int? teamId,
        int? userId,
        CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<TechGpsDailySummaryDto>>([]);

    public Task<GpsConfigUpdateResult> UpdateConfigAsync(
        TechGpsConfigDto newConfig,
        string actorEmail,
        CancellationToken ct)
    {
        lock (_sync)
        {
            if (!_config.SchemaReady)
            {
                return Task.FromResult(new GpsConfigUpdateResult(false, null, null));
            }

            var prev = _config;
            _config = newConfig with
            {
                SchemaReady = true,
                UpdatedBy = actorEmail,
                UpdatedAtUtc = DateTime.UtcNow
            };
            return Task.FromResult(new GpsConfigUpdateResult(true, prev, _config));
        }
    }

    private TestUserSeed? FindActiveUser(string identifier) =>
        _users.Values.FirstOrDefault(u =>
            u.Active &&
            (string.Equals(u.Email, identifier, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(u.Username, identifier, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(u.Id.ToString(CultureInfo.InvariantCulture), identifier, StringComparison.Ordinal)));

    private void SeedDefaultUsers()
    {
        _users[42] = new TestUserSeed(
            Id: 42,
            Active: true,
            Email: "tech@switchfiber.ph",
            Username: "tech42",
            FullName: "Juan Tech",
            TeamId: 4,
            ActiveWorkClockId: 99,
            ActiveEntityType: "JOB_ORDER",
            ActiveEntityId: 888);

        _users[99] = new TestUserSeed(
            Id: 99,
            Active: false,
            Email: "inactive@switchfiber.ph",
            Username: "inactive99",
            FullName: "Inactive Tech");
    }
}
