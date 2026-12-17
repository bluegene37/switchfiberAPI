namespace SwitchReadApi.Models;

public sealed class SendEmailRequest
{
    public string? EntityType { get; set; }
    public string? EntityId { get; set; }
    public string? AccountNumber { get; set; }
    public int? JobOrderId { get; set; }
    public string? RecipientName { get; set; }
    public string? ToEmail { get; set; }
    public string? Subject { get; set; }
    public string? Message { get; set; }
    public bool AttachContract { get; set; }
    public string? Category { get; set; }
}

public sealed class SendContractEmailRequest
{
    public int JobOrderId { get; set; }
    public string? ToEmail { get; set; }
    public string? AccountNumber { get; set; }
    public string? EntityId { get; set; }
    public string? Note { get; set; }
    public bool Force { get; set; } = true;
}

public sealed record SendEmailResponse(
    long? LogId,
    bool Attempted,
    bool Sent,
    string RecipientEmail,
    string? EffectiveRecipient,
    bool IsRedirected,
    string Subject,
    string Provider,
    string? FromEmail,
    string? MessageId,
    string? AttachmentName,
    string? SkippedReason,
    string? Error);

public sealed class EmailLogDto
{
    public long Id { get; set; }
    public string EntityType { get; set; } = string.Empty;
    public string? EntityId { get; set; }
    public string? AccountNumber { get; set; }
    public int? JobOrderId { get; set; }
    public string Category { get; set; } = "CUSTOMER";
    public string? RecipientName { get; set; }
    public string RecipientEmail { get; set; } = string.Empty;
    public string? EffectiveRecipient { get; set; }
    public bool IsRedirected { get; set; }
    public string? FromEmail { get; set; }
    public string Subject { get; set; } = string.Empty;
    public string? BodyPreview { get; set; }
    public string? BodyText { get; set; }
    public string? AttachmentName { get; set; }
    public string Provider { get; set; } = string.Empty;
    public string? ProviderMessageId { get; set; }
    public string Status { get; set; } = string.Empty;
    public string? ErrorMessage { get; set; }
    public string TriggerMode { get; set; } = "MANUAL";
    public string? SentByEmail { get; set; }
    public string? SentByName { get; set; }
    public string Source { get; set; } = "API_V2";
    public DateTime SentAtUtc { get; set; }
}

public sealed record EmailConfigStatusDto(
    bool Enabled,
    bool SchemaReady,
    string Provider,
    string? FromEmail,
    string? FromName,
    bool HasReplyTo,
    bool HasRedirectOverride,
    bool HasSubjectPrefix,
    bool RequireActiveActor,
    int SentTodayCount,
    bool HasRecipientAllowlist = false,
    IReadOnlyList<string>? AllowedRecipients = null,
    bool AllowManualRecipientOverride = false,
    int MaxManualRecipients = 1,
    bool TemplatesSchemaReady = false);

public sealed class EmailTemplateDto
{
    public int Id { get; set; }
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Scope { get; set; } = "SUBSCRIBER";
    public string Category { get; set; } = "CUSTOMER";
    public string SubjectTemplate { get; set; } = string.Empty;
    public string BodyTemplate { get; set; } = string.Empty;
    public string? Description { get; set; }
    public bool AttachContractDefault { get; set; }
    public bool IsActive { get; set; }
    public bool IsDefault { get; set; }
    public int SortOrder { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public string? ModifiedBy { get; set; }
    public DateTime ModifiedAtUtc { get; set; }
}

public sealed class UpsertEmailTemplateRequest
{
    public string? Code { get; set; }
    public string? Name { get; set; }
    public string? Scope { get; set; }
    public string? Category { get; set; }
    public string? SubjectTemplate { get; set; }
    public string? BodyTemplate { get; set; }
    public string? Description { get; set; }
    public bool? AttachContractDefault { get; set; }
    public bool? IsActive { get; set; }
    public bool? IsDefault { get; set; }
    public int? SortOrder { get; set; }
}
