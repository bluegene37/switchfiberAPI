using System.Text.Json.Serialization;

namespace SwitchReadApi.Models;

public sealed class StatusDto
{
    public int Id { get; set; }
    public string? Code { get; set; }
    public string? Type { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public bool IsEnabled { get; set; }
    public string? Color { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime? CreatedDate { get; set; }
}

public sealed record StatusGroupDto(
    string? Key,
    int Count,
    int EnabledCount,
    int DisabledCount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<StatusDto>? Items);

public sealed record GroupedStatusResponse(
    string GroupBy,
    int TotalCount,
    int GroupCount,
    IReadOnlyList<StatusGroupDto> Groups);

public sealed class StatusTypeSummaryDto
{
    public string? Type { get; set; }
    public int Count { get; set; }
    public int EnabledCount { get; set; }
    public int DisabledCount { get; set; }
}

public sealed class CreateStatusRequest
{
    public string? Code { get; set; }
    public string? Type { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public bool? IsEnabled { get; set; }
    public string? Color { get; set; }
    public string? CreatedBy { get; set; }
}

public sealed class UpdateStatusRequest
{
    public string? Code { get; set; }
    public string? Type { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public bool? IsEnabled { get; set; }
    public string? Color { get; set; }
}

public sealed class PatchStatusRequest
{
    public string? Code { get; set; }
    public string? Type { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public bool? IsEnabled { get; set; }
    public string? Color { get; set; }
}
