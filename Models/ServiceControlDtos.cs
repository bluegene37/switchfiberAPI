namespace SwitchReadApi.Models;

public sealed record ManagedServiceItemDto(
    string ServiceKey,
    string DisplayName,
    string Category,
    string RuntimeKind,
    string EnvironmentName,
    string Description,
    string LiveStatus,
    string HealthStatus,
    bool IsEnabled,
    string DesiredState,
    string ControlMode,
    bool CanToggle,
    bool CanStart,
    bool CanStop,
    bool CanRestart,
    bool CanRunNow,
    bool CanEditConfig,
    string? WindowsServiceName,
    string? WindowsServiceState,
    string? WindowsStartMode,
    int? ProcessId,
    string? HostConfigPath,
    string? EndpointUrl,
    int? PollingIntervalSeconds,
    int? ScheduleDayOfMonth,
    DateTime? LastHeartbeatUtc,
    string? LastRunStatus,
    string? LastRunMessage,
    DateTime? RunNowRequestedUtc,
    DateTime? RestartRequestedUtc,
    string? UpdatedBy,
    DateTime? UpdatedAtUtc,
    IReadOnlyList<string> Warnings,
    object? MaskedHostConfig,
    string? ManagedConfigJson);

public sealed record ScheduledTaskItemDto(
    string TaskName,
    string State,
    string? LastRunTime,
    string? LastTaskResult,
    string? NextRunTime);

public sealed record ServicesOverviewSummaryDto(
    int TotalServices,
    int RunningCount,
    int PausedOrStoppedCount,
    int WarningCount);

public sealed record ServicesOverviewResponse(
    string EnvironmentName,
    string DatabaseName,
    bool SchemaReady,
    DateTime GeneratedAtUtc,
    ServicesOverviewSummaryDto Summary,
    IReadOnlyList<ManagedServiceItemDto> Services,
    IReadOnlyList<ScheduledTaskItemDto> ScheduledTasks);

public sealed class ToggleServiceRequest
{
    public bool IsEnabled { get; set; }
}

public sealed class ServiceActionRequest
{
    public string? Action { get; set; }
}

public sealed record ServiceActionResponse(
    string ServiceKey,
    string Action,
    bool Succeeded,
    string LiveStatus,
    string DesiredState,
    bool IsEnabled,
    string Message,
    DateTime TimestampUtc);

public sealed class UpdateServiceConfigRequest
{
    public int? PollingIntervalSeconds { get; set; }
    public int? ScheduleDayOfMonth { get; set; }
    public string? ConfigJson { get; set; }
}

public sealed class ServiceHeartbeatRequest
{
    public string? Status { get; set; }
    public string? Message { get; set; }
    public int? ProcessId { get; set; }
    public string? HostName { get; set; }
    public bool AcknowledgeCommands { get; set; }
}

public sealed record ServiceHeartbeatResponse(
    string ServiceKey,
    string EnvironmentName,
    bool IsEnabled,
    string DesiredState,
    int? PollingIntervalSeconds,
    int? ScheduleDayOfMonth,
    string? ConfigJson,
    DateTime? RunNowRequestedUtc,
    DateTime? RestartRequestedUtc,
    DateTime ServerTimeUtc);
