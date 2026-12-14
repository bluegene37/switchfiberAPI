using System.Text.Json;
using System.Text.Json.Serialization;

namespace SwitchReadApi.Models;

public sealed record AuditLogDto(
    long Id,
    string EntityName,
    string RecordId,
    string? RecordKey,
    string? SecondaryKey,
    string Action,
    IReadOnlyList<string> ChangedFields,
    JsonElement? Changes,
    string? ActorId,
    string? ActorEmail,
    string? ActorName,
    string Source,
    string? IpAddress,
    string? UserAgent,
    DateTime OccurredAtUtc,
    string CaptureMethod);

public sealed record RecordOriginDto(
    string? CreatedAt,
    string? CreatedBy,
    string? CreatedByName,
    string Source,
    string? LastModifiedAt,
    string? LastModifiedBy,
    string? LastModifiedByName,
    string? AssignedBy,
    string? AssignedAt,
    bool FromLegacyColumns);

public sealed record RecordAuditHistoryResponse(
    string EntityName,
    string RecordId,
    string? RecordKey,
    RecordOriginDto? Origin,
    IReadOnlyList<AuditLogDto> Items,
    int PageNumber,
    int PageSize,
    int TotalCount,
    int TotalPages,
    bool HasPreviousPage,
    bool HasNextPage)
{
    public static RecordAuditHistoryResponse Create(
        string entityName,
        string recordId,
        string? recordKey,
        RecordOriginDto? origin,
        IReadOnlyList<AuditLogDto> items,
        int pageNumber,
        int pageSize,
        int totalCount)
    {
        var totalPages = totalCount <= 0 ? 0 : (int)Math.Ceiling(totalCount / (double)pageSize);
        return new RecordAuditHistoryResponse(
            EntityName: entityName,
            RecordId: recordId,
            RecordKey: recordKey,
            Origin: origin,
            Items: items,
            PageNumber: pageNumber,
            PageSize: pageSize,
            TotalCount: totalCount,
            TotalPages: totalPages,
            HasPreviousPage: pageNumber > 1,
            HasNextPage: pageNumber < totalPages);
    }
}

public sealed record AuditGroupDto(
    string? Key,
    int Count,
    int CreateCount,
    int UpdateCount,
    int DeleteCount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<AuditLogDto>? Items);

public sealed record AuditGroupedResponse(
    string GroupBy,
    int TotalCount,
    int GroupCount,
    IReadOnlyList<AuditGroupDto> Groups);

public sealed class AuditSummaryItemDto
{
    public string? Key { get; set; }
    public int Count { get; set; }
    public int CreateCount { get; set; }
    public int UpdateCount { get; set; }
    public int DeleteCount { get; set; }
}

public sealed record AuditEntityStatusDto(
    string EntityName,
    string TableName,
    string CaptureInstance,
    string[] Aliases,
    long TotalEvents,
    DateTime? LastSyncedAtUtc,
    bool CheckpointInitialized);

public sealed record AuditHealthDto(
    bool Enabled,
    int PollIntervalSeconds,
    int BatchSize,
    DateTime? LastPollUtc,
    long LastPollDurationMs,
    long TotalCapturedSinceStart,
    int TrackedEntitiesCount,
    string? LastError);
