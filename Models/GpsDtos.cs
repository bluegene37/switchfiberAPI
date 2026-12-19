namespace SwitchReadApi.Models;

public sealed class GpsPingInput
{
    public DateTime? RecordedAtUtc { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public short? AccuracyMeters { get; set; }
    public decimal? SpeedKmh { get; set; }
    public short? HeadingDeg { get; set; }
    public byte? BatteryPct { get; set; }
    public bool? IsMoving { get; set; }
    public bool? IsMocked { get; set; }
    public bool? IsCharging { get; set; }
    public bool? IsOfflineBackfill { get; set; }
    public string? ActivityState { get; set; }
    public int? TeamId { get; set; }
    public long? WorkClockSessionId { get; set; }
    public string? EntityType { get; set; }
    public int? EntityId { get; set; }
}

public sealed class GpsBatchIngestRequest
{
    public List<GpsPingInput> Pings { get; set; } = [];
    public bool HeartbeatOnly { get; set; }
}

public sealed record GpsBatchIngestResponse(
    int Accepted,
    int SkippedDuplicates,
    int Rejected,
    bool LiveUpdated,
    DateTime ServerTimeUtc,
    int RecommendedIntervalSeconds,
    IReadOnlyList<string> RejectionReasons);

public sealed class TechLiveLocationDto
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
    public bool IsMocked { get; set; }
    public bool IsCharging { get; set; }
    public string ActivityState { get; set; } = "IDLE";
    public string ConnectionStatus { get; set; } = "OFFLINE";
    public string? ActiveEntityType { get; set; }
    public int? ActiveEntityId { get; set; }
    public long? ActiveWorkClockId { get; set; }
    public DateTime? ActiveClockStartedAtUtc { get; set; }
    public DateTime RecordedAtUtc { get; set; }
    public DateTime ReceivedAtUtc { get; set; }
    public int StaleSeconds { get; set; }
}

public sealed record GpsLiveResponse(
    bool SchemaReady,
    int LiveStaleMinutes,
    DateTime GeneratedAtUtc,
    IReadOnlyList<TechLiveLocationDto> Items);

public sealed class GpsRoutePointDto
{
    public DateTime RecordedAtUtc { get; set; }
    public decimal Latitude { get; set; }
    public decimal Longitude { get; set; }
    public short? AccuracyMeters { get; set; }
    public decimal? SpeedKmh { get; set; }
    public short? HeadingDeg { get; set; }
    public byte? BatteryPct { get; set; }
    public byte Flags { get; set; }
    public bool IsMocked => (Flags & 2) != 0;
    public bool IsOfflineBackfill => (Flags & 8) != 0;
    public string? EntityType { get; set; }
    public int? EntityId { get; set; }
}

public sealed record GpsRouteStopDto(
    double Latitude,
    double Longitude,
    DateTime StartedAtUtc,
    DateTime EndedAtUtc,
    int DurationMinutes,
    int PointCount);

public sealed record TechGpsRouteResponse(
    int UserId,
    string? FullName,
    string? TeamName,
    string RouteDate,
    DateTime FromUtc,
    DateTime ToUtc,
    string Source,
    int RawPointCount,
    int ReturnedPointCount,
    double TotalDistanceKm,
    int MovingMinutes,
    int IdleMinutes,
    int StopsCount,
    int MockFlaggedCount,
    string? EncodedPolyline,
    IReadOnlyList<GpsRoutePointDto> Points,
    IReadOnlyList<GpsRouteStopDto> Stops);

public sealed class TechGpsDailySummaryDto
{
    public DateTime RouteDate { get; set; }
    public int UserId { get; set; }
    public string FullName { get; set; } = string.Empty;
    public string? TeamName { get; set; }
    public decimal TotalDistanceKm { get; set; }
    public int MovingMinutes { get; set; }
    public int IdleMinutes { get; set; }
    public int StopsCount { get; set; }
    public int RawPingCount { get; set; }
    public int MockFlaggedCount { get; set; }
    public DateTime? FirstPingAtUtc { get; set; }
    public DateTime? LastPingAtUtc { get; set; }
}

public sealed record TechGpsConfigDto(
    bool SchemaReady,
    bool TrackingEnabled,
    bool ShiftOnly,
    int MovingIntervalSeconds,
    int MinDistanceMeters,
    int StationaryHeartbeatSeconds,
    int MaxAccuracyMeters,
    int RawRetentionDays,
    int LiveStaleMinutes,
    int MaxBatchSize,
    string? UpdatedBy,
    DateTime? UpdatedAtUtc);

public sealed class UpdateTechGpsConfigRequest
{
    public bool? TrackingEnabled { get; set; }
    public bool? ShiftOnly { get; set; }
    public int? MovingIntervalSeconds { get; set; }
    public int? MinDistanceMeters { get; set; }
    public int? StationaryHeartbeatSeconds { get; set; }
    public int? MaxAccuracyMeters { get; set; }
    public int? RawRetentionDays { get; set; }
    public int? LiveStaleMinutes { get; set; }
    public int? MaxBatchSize { get; set; }
}
