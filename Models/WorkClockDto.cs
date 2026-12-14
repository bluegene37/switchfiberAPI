namespace SwitchReadApi.Models;

public sealed class WorkClockSessionDto
{
    public long Id { get; set; }
    public string SessionUid { get; set; } = string.Empty;
    public string EntityType { get; set; } = string.Empty;
    public int EntityId { get; set; }
    public string? OrderReference { get; set; }
    public string? CustomerName { get; set; }
    public string? OrderStatus { get; set; }
    public int UserId { get; set; }
    public string? UserFullName { get; set; }
    public string? UserEmail { get; set; }
    public string? Username { get; set; }
    public string Status { get; set; } = "RUNNING";
    public DateTime StartedAtUtc { get; set; }
    public DateTime? StoppedAtUtc { get; set; }
    public int? DurationSeconds { get; set; }
    public int ElapsedSeconds { get; set; }
    public string? StartNotes { get; set; }
    public string? StopNotes { get; set; }
    public string? PauseReason { get; set; }
    public string Source { get; set; } = "API_V2";
    public DateTime CreatedAtUtc { get; set; }
    public DateTime ModifiedAtUtc { get; set; }
}

public sealed class StartWorkClockRequest
{
    public string? EntityType { get; set; }
    public int? EntityId { get; set; }
    public int? UserId { get; set; }
    public string? SessionUid { get; set; }
    public string? StartedAtUtc { get; set; }
    public string? StartNotes { get; set; }
    public string? Notes { get; set; }
}

public sealed class StopWorkClockRequest
{
    public string? EntityType { get; set; }
    public int? EntityId { get; set; }
    public int? UserId { get; set; }
    public string? SessionUid { get; set; }
    public string? StoppedAtUtc { get; set; }
    public string? StopNotes { get; set; }
    public string? Notes { get; set; }
    public string? PauseReason { get; set; }
}

public sealed class SyncWorkClockRequest
{
    public string SessionUid { get; set; } = string.Empty;
    public string EntityType { get; set; } = string.Empty;
    public int EntityId { get; set; }
    public int UserId { get; set; }
    public string? Status { get; set; }
    public string? StartedAtUtc { get; set; }
    public string? StoppedAtUtc { get; set; }
    public string? StartNotes { get; set; }
    public string? StopNotes { get; set; }
    public string? PauseReason { get; set; }
}

public sealed class CancelWorkClockRequest
{
    public string? StopNotes { get; set; }
    public string? Notes { get; set; }
    public string? PauseReason { get; set; }
}

public sealed class UpdateWorkClockNotesRequest
{
    public string? StartNotes { get; set; }
    public string? StopNotes { get; set; }
    public string? PauseReason { get; set; }
}

public sealed record WorkClockOrderSummaryResponse(
    string EntityType,
    int EntityId,
    string? OrderReference,
    string? CustomerName,
    string? OrderStatus,
    bool HasActiveClock,
    IReadOnlyList<WorkClockSessionDto> ActiveSessions,
    WorkClockSessionDto? MyActiveSession,
    long TotalCompletedSeconds,
    long TotalElapsedSeconds,
    int SessionCount,
    DateTime? FirstStartedAtUtc,
    DateTime? LatestStoppedAtUtc,
    IReadOnlyList<WorkClockSessionDto> Sessions);

public sealed record WorkClockActiveResponse(
    int ActiveCount,
    IReadOnlyList<WorkClockSessionDto> Items);

public sealed record WorkClockHistoryResponse(
    IReadOnlyList<WorkClockSessionDto> Items,
    int TotalCount,
    int PageNumber,
    int PageSize,
    int TotalPages,
    long TotalDurationSeconds);
