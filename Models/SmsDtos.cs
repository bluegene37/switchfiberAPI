using System.Text.Json;
using System.Text.Json.Serialization;

namespace SwitchReadApi.Models;

public sealed class SmsTemplateDto
{
    public int Id { get; set; }
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Scope { get; set; } = "SERVICE_ORDER";
    public string? MatchVisitStatus { get; set; }
    public string? MatchSupportStatus { get; set; }
    public string? MatchConcern { get; set; }
    public string BodyTemplate { get; set; } = string.Empty;
    public string? Description { get; set; }
    public bool IsActive { get; set; }
    public bool IsDefault { get; set; }
    public int SortOrder { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public string? ModifiedBy { get; set; }
    public DateTime ModifiedAtUtc { get; set; }
}

public sealed class UpsertSmsTemplateRequest
{
    public string? Code { get; set; }
    public string? Name { get; set; }
    public string? Scope { get; set; }
    public string? MatchVisitStatus { get; set; }
    public string? MatchSupportStatus { get; set; }
    public string? MatchConcern { get; set; }
    public string? BodyTemplate { get; set; }
    public string? Description { get; set; }
    public bool? IsActive { get; set; }
    public bool? IsDefault { get; set; }
    public int? SortOrder { get; set; }
}

public sealed class SendSmsRequest
{
    public string? EntityType { get; set; }
    public string? EntityId { get; set; }
    public string? AccountNumber { get; set; }
    public string? RecipientName { get; set; }
    public string? RecipientNumber { get; set; }
    public List<string>? Recipients { get; set; }
    public string? TemplateCode { get; set; }
    public string? Message { get; set; }
    public Dictionary<string, JsonElement>? Parameters { get; set; }
    public bool AllowDuplicate { get; set; }
    public bool? DryRun { get; set; }
}

public sealed record SendSmsRecipientResult(
    long? LogId,
    string RecipientNumber,
    string EffectiveRecipient,
    bool Sent,
    bool DryRun,
    string Status,
    string Provider,
    string? ProviderMessageId,
    int SegmentCount,
    string? Error,
    string? Warning);

public sealed record SendSmsResponse(
    int AttemptedCount,
    int SentCount,
    int FailedCount,
    bool DryRun,
    string Provider,
    string SenderName,
    IReadOnlyList<SendSmsRecipientResult> Results,
    string? RenderedMessage = null,
    string? Encoding = null,
    int? CharacterCount = null,
    int? SegmentCount = null);

public sealed class SmsLogDto
{
    public long Id { get; set; }
    public string EntityType { get; set; } = string.Empty;
    public string? EntityId { get; set; }
    public string? AccountNumber { get; set; }
    public string? RecipientName { get; set; }
    public string RecipientNumber { get; set; } = string.Empty;
    public string EffectiveRecipient { get; set; } = string.Empty;
    public string? TemplateCode { get; set; }
    public string MessageBody { get; set; } = string.Empty;
    public string Encoding { get; set; } = "GSM7";
    public int CharacterCount { get; set; }
    public int SegmentCount { get; set; }
    public string Provider { get; set; } = string.Empty;
    public string? SenderName { get; set; }
    public string? ProviderMessageId { get; set; }
    public string Status { get; set; } = string.Empty;
    public string? ErrorMessage { get; set; }
    public string? SentByEmail { get; set; }
    public string? SentByName { get; set; }
    public string Source { get; set; } = "API_V2";
    public DateTime SentAtUtc { get; set; }
    public DateTime? DeliveryUpdatedAtUtc { get; set; }
}

public sealed record SmsConfigStatusDto(
    bool Enabled,
    bool SchemaReady,
    string Provider,
    bool DryRun,
    string SenderName,
    bool HasRedirectOverride,
    bool HasMessagePrefix,
    bool RequireInternalApiKey,
    bool RequireActiveActor,
    int MaxMessageLength,
    int DuplicateCooldownSeconds,
    int PerRecipientHourlyLimit,
    int DailyGlobalLimit,
    int SentTodayCount,
    bool BalanceSupported);

public sealed record SmsBalanceDto(
    bool Supported,
    string Provider,
    string? AccountName,
    string? AccountStatus,
    decimal? CreditBalance,
    DateTimeOffset? CachedAtUtc,
    string? Message);

public sealed class M360DlrPayload
{
    [JsonPropertyName("transid")]
    public string? TransId { get; set; }

    [JsonPropertyName("transId")]
    public string? TransIdCamel { get; set; }

    [JsonPropertyName("message_id")]
    public string? MessageId { get; set; }

    [JsonPropertyName("status_code")]
    public int? StatusCode { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("dlr_status")]
    public string? DlrStatus { get; set; }

    [JsonPropertyName("msisdn")]
    public string? Msisdn { get; set; }

    [JsonPropertyName("timestamp")]
    public string? Timestamp { get; set; }
}
