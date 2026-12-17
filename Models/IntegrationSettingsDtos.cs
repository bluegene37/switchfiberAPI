namespace SwitchReadApi.Models;

public sealed class SettingsUnlockRequest
{
    public string? Identifier { get; set; }
    public string? Password { get; set; }
}

public sealed record SettingsActorDto(
    int Id,
    string Email,
    string Name,
    string RoleCode,
    string RoleName);

public sealed record SettingsUnlockResponse(
    string Token,
    DateTimeOffset ExpiresAtUtc,
    int TtlSeconds,
    SettingsActorDto Actor);

public sealed record SecretFieldStateDto(
    bool HasValue,
    string? MaskedHint,
    string Source,
    bool HasKeyError,
    DateTime? UpdatedAtUtc,
    string? UpdatedByEmail);

public sealed record ProviderHealthDto(
    string Status,
    string? Message,
    int? LatencyMs,
    string? TestedByEmail,
    DateTime? TestedAtUtc);

public sealed record ProviderStatusSummaryDto(
    string Provider,
    string Status,
    string Source,
    bool IsConfigured,
    IReadOnlyList<string> MissingFields,
    ProviderHealthDto? LastCheck,
    DateTime? LastUpdatedAtUtc);

public sealed record SmtpSettingsViewDto(
    string Host,
    int Port,
    bool UseSsl,
    string Username,
    SecretFieldStateDto Password);

public sealed record AzureEmailSettingsViewDto(
    string SenderAddress,
    bool WaitForCompletion,
    SecretFieldStateDto ConnectionString);

public sealed record ResendSettingsViewDto(
    string BaseUrl,
    string FromEmail,
    string FromName,
    int TimeoutSeconds,
    SecretFieldStateDto ApiKey);

public sealed record EmailSettingsViewDto(
    bool Enabled,
    string Provider,
    string FromEmail,
    string FromName,
    string ReplyToEmail,
    string RedirectAllTo,
    string AllowedRecipients,
    bool AllowManualRecipientOverride,
    string SubjectPrefix,
    bool RequireActiveActor,
    int TimeoutSeconds,
    SmtpSettingsViewDto Smtp,
    AzureEmailSettingsViewDto Azure,
    ResendSettingsViewDto Resend,
    IReadOnlyList<ProviderStatusSummaryDto> Providers);

public sealed record ItexmoSettingsViewDto(
    string BaseUrl,
    string Email,
    string SenderId,
    SecretFieldStateDto Password,
    SecretFieldStateDto ApiCode);

public sealed record SemaphoreSettingsViewDto(
    string BaseUrl,
    string SenderName,
    bool UsePriorityEndpoint,
    SecretFieldStateDto ApiKey);

public sealed record M360SettingsViewDto(
    string BaseUrl,
    string ShortcodeMask,
    bool IsIntl,
    SecretFieldStateDto AppKey,
    SecretFieldStateDto AppSecret);

public sealed record SmsSettingsViewDto(
    bool Enabled,
    string Provider,
    bool DryRun,
    string SenderName,
    string RedirectAllTo,
    string MessagePrefix,
    bool RequireActiveActor,
    int TimeoutSeconds,
    int MaxMessageLength,
    int DuplicateCooldownSeconds,
    int PerRecipientHourlyLimit,
    int DailyGlobalLimit,
    int BalanceCacheSeconds,
    SecretFieldStateDto InternalApiKey,
    SecretFieldStateDto M360WebhookSecret,
    ItexmoSettingsViewDto Itexmo,
    SemaphoreSettingsViewDto Semaphore,
    M360SettingsViewDto M360,
    IReadOnlyList<ProviderStatusSummaryDto> Providers);

public sealed record CommunicationSettingsResponse(
    string EnvironmentName,
    bool SchemaReady,
    bool EncryptionReady,
    DateTimeOffset SessionExpiresAtUtc,
    SettingsActorDto Actor,
    bool HasImportableServerConfig,
    EmailSettingsViewDto Email,
    SmsSettingsViewDto Sms);

public sealed class SecretUpdateInput
{
    public string? Value { get; set; }
    public bool Clear { get; set; }
}

public sealed class SmtpUpdatePatch
{
    public string? Host { get; set; }
    public int? Port { get; set; }
    public bool? UseSsl { get; set; }
    public string? Username { get; set; }
    public SecretUpdateInput? Password { get; set; }
}

public sealed class AzureEmailUpdatePatch
{
    public string? SenderAddress { get; set; }
    public bool? WaitForCompletion { get; set; }
    public SecretUpdateInput? ConnectionString { get; set; }
}

public sealed class ResendUpdatePatch
{
    public string? BaseUrl { get; set; }
    public string? FromEmail { get; set; }
    public string? FromName { get; set; }
    public int? TimeoutSeconds { get; set; }
    public SecretUpdateInput? ApiKey { get; set; }
}

public sealed class EmailUpdatePatch
{
    public bool? Enabled { get; set; }
    public string? Provider { get; set; }
    public string? FromEmail { get; set; }
    public string? FromName { get; set; }
    public string? ReplyToEmail { get; set; }
    public string? RedirectAllTo { get; set; }
    public string? AllowedRecipients { get; set; }
    public bool? AllowManualRecipientOverride { get; set; }
    public string? SubjectPrefix { get; set; }
    public bool? RequireActiveActor { get; set; }
    public int? TimeoutSeconds { get; set; }
    public SmtpUpdatePatch? Smtp { get; set; }
    public AzureEmailUpdatePatch? Azure { get; set; }
    public ResendUpdatePatch? Resend { get; set; }
}

public sealed class ItexmoUpdatePatch
{
    public string? BaseUrl { get; set; }
    public string? Email { get; set; }
    public string? SenderId { get; set; }
    public SecretUpdateInput? Password { get; set; }
    public SecretUpdateInput? ApiCode { get; set; }
}

public sealed class SemaphoreUpdatePatch
{
    public string? BaseUrl { get; set; }
    public string? SenderName { get; set; }
    public bool? UsePriorityEndpoint { get; set; }
    public SecretUpdateInput? ApiKey { get; set; }
}

public sealed class M360UpdatePatch
{
    public string? BaseUrl { get; set; }
    public string? ShortcodeMask { get; set; }
    public bool? IsIntl { get; set; }
    public SecretUpdateInput? AppKey { get; set; }
    public SecretUpdateInput? AppSecret { get; set; }
}

public sealed class SmsUpdatePatch
{
    public bool? Enabled { get; set; }
    public string? Provider { get; set; }
    public bool? DryRun { get; set; }
    public string? SenderName { get; set; }
    public string? RedirectAllTo { get; set; }
    public string? MessagePrefix { get; set; }
    public bool? RequireActiveActor { get; set; }
    public int? TimeoutSeconds { get; set; }
    public int? MaxMessageLength { get; set; }
    public int? DuplicateCooldownSeconds { get; set; }
    public int? PerRecipientHourlyLimit { get; set; }
    public int? DailyGlobalLimit { get; set; }
    public int? BalanceCacheSeconds { get; set; }
    public SecretUpdateInput? InternalApiKey { get; set; }
    public SecretUpdateInput? M360WebhookSecret { get; set; }
    public ItexmoUpdatePatch? Itexmo { get; set; }
    public SemaphoreUpdatePatch? Semaphore { get; set; }
    public M360UpdatePatch? M360 { get; set; }
}

public sealed class UpdateCommunicationSettingsRequest
{
    public EmailUpdatePatch? Email { get; set; }
    public SmsUpdatePatch? Sms { get; set; }
}

public sealed class TestIntegrationRequest
{
    public string? Category { get; set; }
    public string? Provider { get; set; }
    public Dictionary<string, string?>? DraftSettings { get; set; }
    public Dictionary<string, string?>? DraftSecrets { get; set; }
}

public sealed record TestIntegrationResponse(
    string Category,
    string Provider,
    string Status,
    string Message,
    int LatencyMs,
    bool Persisted,
    DateTime TestedAtUtc,
    object? Details = null);

public sealed class SendTestIntegrationRequest
{
    public string? Category { get; set; }
    public string? Provider { get; set; }
    public string? Recipient { get; set; }
}

public sealed record SendTestIntegrationResponse(
    string Category,
    string Provider,
    bool Sent,
    bool IsDryRun,
    string Status,
    string? MessageId,
    string? EffectiveRecipient,
    string? Message,
    string? Error,
    int LatencyMs);

public sealed class ImportServerConfigRequest
{
    public bool OverwriteExisting { get; set; }
}

public sealed record ImportServerConfigResponse(
    int ImportedSettings,
    int ImportedSecrets,
    int SkippedExisting,
    CommunicationSettingsResponse State);
