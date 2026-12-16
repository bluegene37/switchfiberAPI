using System.Data;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;
using SwitchReadApi.Audit;
using SwitchReadApi.Data;

namespace SwitchReadApi.Services;

public sealed record EmailLogInsert(
    string EntityType,
    string? EntityId,
    string? AccountNumber,
    int? JobOrderId,
    string Category,
    string? RecipientName,
    string RecipientEmail,
    string? EffectiveRecipient,
    bool IsRedirected,
    string? FromEmail,
    string Subject,
    string? BodyPreview,
    string? BodyText,
    string? AttachmentName,
    string Provider,
    string? ProviderMessageId,
    string Status,
    string? ErrorMessage,
    string TriggerMode,
    string? SentByEmail,
    string? SentByName,
    string Source,
    string? ClientIp);

public sealed partial class EmailLogWriter
{
    private readonly SqlConnectionFactory _db;
    private readonly ILogger<EmailLogWriter> _logger;

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();

    public EmailLogWriter(SqlConnectionFactory db, ILogger<EmailLogWriter> logger)
    {
        _db = db;
        _logger = logger;
    }

    public async Task<long?> TryInsertAsync(EmailLogInsert entry, CancellationToken ct)
    {
        try
        {
            await using var conn = _db.CreateWriteConnection();
            await conn.OpenAsync(ct);

            const string sql = """
                INSERT INTO dbo.EmailLogs (
                    EntityType, EntityId, AccountNumber, JobOrderId, Category,
                    RecipientName, RecipientEmail, EffectiveRecipient, IsRedirected,
                    FromEmail, Subject, BodyPreview, BodyText, AttachmentName,
                    Provider, ProviderMessageId, Status, ErrorMessage, TriggerMode,
                    SentByEmail, SentByName, [Source], ClientIp
                )
                OUTPUT INSERTED.Id
                VALUES (
                    @EntityType, @EntityId, @AccountNumber, @JobOrderId, @Category,
                    @RecipientName, @RecipientEmail, @EffectiveRecipient, @IsRedirected,
                    @FromEmail, @Subject, @BodyPreview, @BodyText, @AttachmentName,
                    @Provider, @ProviderMessageId, @Status, @ErrorMessage, @TriggerMode,
                    @SentByEmail, @SentByName, @Source, @ClientIp
                );
                """;

            var p = BuildParameters(entry);
            return await conn.ExecuteScalarAsync<long?>(
                new CommandDefinition(sql, p, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
        }
        catch (SqlException ex) when (ex.Number == 208)
        {
            _logger.LogWarning("dbo.EmailLogs table is missing; skipping email log persistence. Apply Sql/009_email_logs.sql.");
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed persisting email log entry for {EntityType}/{EntityId}.", entry.EntityType, entry.EntityId);
            return null;
        }
    }

    public static string? BuildBodyPreview(string? text, int maxLength = 300)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var collapsed = WhitespaceRegex().Replace(text.Trim(), " ").Trim();
        return AuditWriter.Truncate(collapsed, Math.Clamp(maxLength, 1, 1000));
    }

    public static string MapStatus(EmailNotificationResult result) =>
        result.Sent ? "SENT" : result.Attempted ? "FAILED" : "SKIPPED";

    private static DynamicParameters BuildParameters(EmailLogInsert entry)
    {
        var entityType = NormalizeToken(entry.EntityType, "GENERAL", 30);
        if (entityType is not ("SUBSCRIBER" or "JOB_ORDER" or "SERVICE_ORDER" or "GENERAL"))
        {
            entityType = "GENERAL";
        }

        var status = NormalizeToken(entry.Status, "FAILED", 20);
        if (status is not ("SENT" or "FAILED" or "SKIPPED"))
        {
            status = "FAILED";
        }

        var category = NormalizeToken(entry.Category, "CUSTOMER", 40);
        var triggerMode = NormalizeToken(entry.TriggerMode, "MANUAL", 20);
        var source = NormalizeToken(entry.Source, "API_V2", 40);
        var provider = AuditWriter.Truncate(entry.Provider, 30) ?? "Smtp";
        var recipientEmail = AuditWriter.Truncate(entry.RecipientEmail, 255) ?? "(none)";
        var subject = AuditWriter.Truncate(entry.Subject, 300) ?? "(no subject)";
        var bodyText = string.IsNullOrWhiteSpace(entry.BodyText) ? null : entry.BodyText.Trim();
        var bodyPreview = AuditWriter.Truncate(entry.BodyPreview, 1000) ?? BuildBodyPreview(bodyText, 300);

        var p = new DynamicParameters();
        p.Add("EntityType", entityType, DbType.AnsiString, size: 30);
        p.Add("EntityId", AuditWriter.Truncate(entry.EntityId, 64), DbType.String, size: 64);
        p.Add("AccountNumber", AuditWriter.Truncate(entry.AccountNumber, 64), DbType.String, size: 64);
        p.Add("JobOrderId", entry.JobOrderId, DbType.Int32);
        p.Add("Category", category, DbType.AnsiString, size: 40);
        p.Add("RecipientName", AuditWriter.Truncate(entry.RecipientName, 200), DbType.String, size: 200);
        p.Add("RecipientEmail", recipientEmail, DbType.String, size: 255);
        p.Add("EffectiveRecipient", AuditWriter.Truncate(entry.EffectiveRecipient, 500), DbType.String, size: 500);
        p.Add("IsRedirected", entry.IsRedirected, DbType.Boolean);
        p.Add("FromEmail", AuditWriter.Truncate(entry.FromEmail, 255), DbType.String, size: 255);
        p.Add("Subject", subject, DbType.String, size: 300);
        p.Add("BodyPreview", bodyPreview, DbType.String, size: 1000);
        p.Add("BodyText", bodyText, DbType.String);
        p.Add("AttachmentName", AuditWriter.Truncate(entry.AttachmentName, 255), DbType.String, size: 255);
        p.Add("Provider", provider, DbType.AnsiString, size: 30);
        p.Add("ProviderMessageId", AuditWriter.Truncate(entry.ProviderMessageId, 200), DbType.String, size: 200);
        p.Add("Status", status, DbType.AnsiString, size: 20);
        p.Add("ErrorMessage", AuditWriter.Truncate(entry.ErrorMessage, 500), DbType.String, size: 500);
        p.Add("TriggerMode", triggerMode, DbType.AnsiString, size: 20);
        p.Add("SentByEmail", AuditWriter.Truncate(entry.SentByEmail, 150), DbType.String, size: 150);
        p.Add("SentByName", AuditWriter.Truncate(entry.SentByName, 150), DbType.String, size: 150);
        p.Add("Source", source, DbType.AnsiString, size: 40);
        p.Add("ClientIp", AuditWriter.Truncate(entry.ClientIp, 45), DbType.AnsiString, size: 45);
        return p;
    }

    private static string NormalizeToken(string? value, string fallback, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var upper = value.Trim().ToUpperInvariant();
        return upper.Length <= maxLen ? upper : upper[..maxLen];
    }
}
