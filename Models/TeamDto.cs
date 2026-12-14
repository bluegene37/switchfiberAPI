using System.Text.Json.Serialization;

namespace SwitchReadApi.Models;

public sealed class TeamMemberDto
{
    public int UserId { get; set; }
    public string FullName { get; set; } = string.Empty;
    public string? Username { get; set; }
    public string? Email { get; set; }
    public string? AccessLevelName { get; set; }
    public string RoleInTeam { get; set; } = "MEMBER";
    public bool IsActive { get; set; }
    public DateTime JoinedDate { get; set; }
}

public sealed class TeamDto
{
    public int Id { get; set; }
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string TeamType { get; set; } = "FIELD_TECH";
    public string? Description { get; set; }
    public string? Email { get; set; }
    public int? LeaderUserId { get; set; }
    public string? LeaderName { get; set; }
    public string? LeaderEmail { get; set; }
    public string? Color { get; set; }
    public bool IsActive { get; set; }
    public int MemberCount { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedDate { get; set; }
    public string? ModifiedBy { get; set; }
    public DateTime? ModifiedDate { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TeamMemberDto>? Members { get; set; }
}

public sealed record TeamGroupDto(
    string? Key,
    int Count,
    int ActiveCount,
    int InactiveCount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<TeamDto>? Items);

public sealed record GroupedTeamsResponse(
    string GroupBy,
    int TotalCount,
    int GroupCount,
    IReadOnlyList<TeamGroupDto> Groups);

public sealed class TeamTypeSummaryDto
{
    public string? TeamType { get; set; }
    public int Count { get; set; }
    public int ActiveCount { get; set; }
    public int InactiveCount { get; set; }
}

public sealed class TeamMemberInput
{
    public int UserId { get; set; }
    public string? RoleInTeam { get; set; }
}

public sealed class CreateTeamRequest
{
    public string? Code { get; set; }
    public string? Name { get; set; }
    public string? TeamType { get; set; }
    public string? Description { get; set; }
    public string? Email { get; set; }
    public int? LeaderUserId { get; set; }
    public string? Color { get; set; }
    public bool? IsActive { get; set; }
    public string? CreatedBy { get; set; }
    public IReadOnlyList<TeamMemberInput>? Members { get; set; }
}

public sealed class UpdateTeamRequest
{
    public string? Code { get; set; }
    public string? Name { get; set; }
    public string? TeamType { get; set; }
    public string? Description { get; set; }
    public string? Email { get; set; }
    public int? LeaderUserId { get; set; }
    public string? Color { get; set; }
    public bool? IsActive { get; set; }
}

public sealed class PatchTeamRequest
{
    public string? Code { get; set; }
    public string? Name { get; set; }
    public string? TeamType { get; set; }
    public string? Description { get; set; }
    public string? Email { get; set; }
    public int? LeaderUserId { get; set; }
    public bool? ClearLeader { get; set; }
    public string? Color { get; set; }
    public bool? IsActive { get; set; }
}

public sealed class SyncTeamMembersRequest
{
    public IReadOnlyList<TeamMemberInput> Members { get; set; } = [];
}

public sealed class AssigneeInput
{
    public string Type { get; set; } = string.Empty;
    public int Id { get; set; }
    public bool? IsPrimary { get; set; }
}

public sealed class UpdateWorkAssignmentsRequest
{
    public IReadOnlyList<AssigneeInput> Assignees { get; set; } = [];
}

public sealed class WorkAssigneeDto
{
    public long AssignmentId { get; set; }
    public string AssigneeType { get; set; } = string.Empty;
    public int? UserId { get; set; }
    public int? TeamId { get; set; }
    public string? DisplayName { get; set; }
    public string? Email { get; set; }
    public string? TeamCode { get; set; }
    public string? TeamType { get; set; }
    public string? Color { get; set; }
    public bool IsPrimary { get; set; }
    public string? AssignedBy { get; set; }
    public DateTime AssignedAtUtc { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TeamMemberDto>? TeamMembers { get; set; }
}

public sealed record WorkAssignmentsResponse(
    string EntityType,
    int EntityId,
    string? AssignedEmail,
    int? AssignedTeamId,
    IReadOnlyList<WorkAssigneeDto> Assignees);

public sealed record UserTeamBadgeDto(
    int TeamId,
    string Code,
    string Name,
    string TeamType,
    string? Color,
    string RoleInTeam);

public sealed class AssignableUserDto
{
    public int Id { get; set; }
    public string FullName { get; set; } = string.Empty;
    public string? Username { get; set; }
    public string? Email { get; set; }
    public int? AccessLevelId { get; set; }
    public string? AccessLevelName { get; set; }
    public IReadOnlyList<UserTeamBadgeDto> Teams { get; set; } = [];
}

public sealed record AssignmentOptionsResponse(
    IReadOnlyList<TeamDto> Teams,
    IReadOnlyList<AssignableUserDto> Users);

public sealed class MyWorkItemDto
{
    public string EntityType { get; set; } = string.Empty;
    public int EntityId { get; set; }
    public string? ReferenceKey { get; set; }
    public string? CustomerName { get; set; }
    public string? Status { get; set; }
    public string? SecondaryStatus { get; set; }
    public string? AssignedEmail { get; set; }
    public int? AssignedTeamId { get; set; }
    public string? AssignedTeamName { get; set; }
    public string AssignmentSource { get; set; } = string.Empty;
    public DateTime? CreatedDate { get; set; }
    public DateTime? ModifiedDate { get; set; }
}

public sealed class WorkloadSummaryRow
{
    public int Id { get; set; }
    public string? Code { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Email { get; set; }
    public string? Color { get; set; }
    public int ActiveJobOrders { get; set; }
    public int ActiveServiceOrders { get; set; }
    public int TotalActive { get; set; }
}

public sealed record WorkloadResponse(
    IReadOnlyList<WorkloadSummaryRow> ByTeam,
    IReadOnlyList<WorkloadSummaryRow> ByUser);
