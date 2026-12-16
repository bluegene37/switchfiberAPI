using System.Globalization;
using System.Net.Mail;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using SwitchReadApi.Audit;
using SwitchReadApi.Common;
using SwitchReadApi.Configuration;
using SwitchReadApi.Data;
using SwitchReadApi.Models;
using SwitchReadApi.Services;

namespace SwitchReadApi.Endpoints;

public static class EmailEndpoints
{
    private const int MaxSubjectLength = 250;
    private const int MaxMessageLength = 10_000;
    private const int MaxContractNoteLength = 1_000;
    private const int MaxManualRecipients = 10;

    private static readonly HashSet<string> AllowedEntityTypes =
        new(StringComparer.OrdinalIgnoreCase) { "SUBSCRIBER", "JOB_ORDER", "SERVICE_ORDER", "GENERAL" };

    private static readonly HashSet<string> AllowedCategories =
        new(StringComparer.OrdinalIgnoreCase) { "CUSTOMER", "CONTRACT", "GENERAL" };

    private const string SelectLogColumns = """
        Id AS Id,
        EntityType AS EntityType,
        EntityId AS EntityId,
        AccountNumber AS AccountNumber,
        JobOrderId AS JobOrderId,
        Category AS Category,
        RecipientName AS RecipientName,
        RecipientEmail AS RecipientEmail,
        EffectiveRecipient AS EffectiveRecipient,
        IsRedirected AS IsRedirected,
        FromEmail AS FromEmail,
        Subject AS Subject,
        BodyPreview AS BodyPreview,
        BodyText AS BodyText,
        AttachmentName AS AttachmentName,
        Provider AS Provider,
        ProviderMessageId AS ProviderMessageId,
        Status AS Status,
        ErrorMessage AS ErrorMessage,
        TriggerMode AS TriggerMode,
        SentByEmail AS SentByEmail,
        SentByName AS SentByName,
        [Source] AS [Source],
        SentAtUtc AS SentAtUtc
        """;

    private static readonly IReadOnlyDictionary<string, string> LogSortAllowlist =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["id"] = "Id",
            ["sentAtUtc"] = "SentAtUtc",
            ["status"] = "Status",
            ["category"] = "Category",
            ["provider"] = "Provider",
            ["recipientEmail"] = "RecipientEmail",
            ["accountNumber"] = "AccountNumber"
        };

    public static void MapEmailEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v2/email").WithTags("Email v2");

        group.MapGet("/status", async (
            SqlConnectionFactory db,
            TransactionalEmailService emailService,
            CancellationToken ct) =>
        {
            var options = emailService.Options;
            var enabled = emailService.IsEffectivelyEnabled();
            var provider = emailService.ResolveActiveProviderName();
            var fromEmail = emailService.ResolveActiveFromEmail();
            var fromName = emailService.ResolveActiveFromName();

            var schemaReady = true;
            var sentTodayCount = 0;

            try
            {
                await using var conn = db.CreateConnection();
                await conn.OpenAsync(ct);

                var manilaTodayStartUtc = DateTime.UtcNow.AddHours(8).Date.AddHours(-8);
                const string statusSql = """
                    SELECT
                        CASE WHEN OBJECT_ID(N'dbo.EmailLogs', N'U') IS NOT NULL THEN 1 ELSE 0 END AS SchemaReady,
                        CASE WHEN OBJECT_ID(N'dbo.EmailLogs', N'U') IS NOT NULL
                             THEN (
                                 SELECT COUNT(*)
                                 FROM dbo.EmailLogs
                                 WHERE SentAtUtc >= @TodayStartUtc
                                   AND Status = 'SENT'
                             )
                             ELSE 0 END AS SentTodayCount;
                    """;

                var row = await conn.QuerySingleAsync<(int SchemaReady, int SentTodayCount)>(
                    new CommandDefinition(
                        statusSql,
                        new { TodayStartUtc = manilaTodayStartUtc },
                        commandTimeout: db.CommandTimeoutSeconds,
                        cancellationToken: ct));

                schemaReady = row.SchemaReady == 1;
                sentTodayCount = row.SentTodayCount;
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                schemaReady = false;
            }

            var allowManualOverride = options.Enabled && options.AllowManualRecipientOverride;
            return Results.Ok(new EmailConfigStatusDto(
                Enabled: enabled,
                SchemaReady: schemaReady,
                Provider: provider,
                FromEmail: fromEmail,
                FromName: fromName,
                HasReplyTo: !string.IsNullOrWhiteSpace(options.ReplyToEmail),
                HasRedirectOverride: options.Enabled && !string.IsNullOrWhiteSpace(options.RedirectAllTo),
                HasSubjectPrefix: options.Enabled && !string.IsNullOrWhiteSpace(options.SubjectPrefix),
                RequireActiveActor: options.RequireActiveActor,
                SentTodayCount: sentTodayCount,
                HasRecipientAllowlist: emailService.HasRecipientAllowlistConfigured(),
                AllowedRecipients: emailService.GetAllowedRecipients(),
                AllowManualRecipientOverride: allowManualOverride,
                MaxManualRecipients: allowManualOverride ? MaxManualRecipients : 1));
        })
        .WithSummary("Get email gateway configuration status and schema readiness (v2)")
        .Produces<EmailConfigStatusDto>(StatusCodes.Status200OK);

        group.MapGet("/logs", async (
            HttpContext ctx,
            SqlConnectionFactory db,
            [FromQuery] string? entityType,
            [FromQuery] string? entityId,
            [FromQuery] string? accountNumber,
            [FromQuery] int? jobOrderId,
            [FromQuery] string? category,
            [FromQuery] string? recipientEmail,
            [FromQuery] string? status,
            [FromQuery] string? provider,
            [FromQuery] string? matchMode,
            [FromQuery] DateTime? fromDate,
            [FromQuery] DateTime? toDate,
            CancellationToken ct) =>
        {
            var paging = PaginationParams.FromQuery(ctx.Request.Query);
            var filter = new SqlFilterBuilder();

            var useAnyMode = string.Equals(matchMode?.Trim(), "any", StringComparison.OrdinalIgnoreCase);
            if (useAnyMode)
            {
                var orClauses = new List<string>(3);

                if (!string.IsNullOrWhiteSpace(accountNumber))
                {
                    orClauses.Add("AccountNumber = @AnyAccountNumber");
                    filter.Parameters.Add("AnyAccountNumber", accountNumber.Trim());
                }

                if (jobOrderId.HasValue)
                {
                    orClauses.Add("JobOrderId = @AnyJobOrderId");
                    filter.Parameters.Add("AnyJobOrderId", jobOrderId.Value);
                }

                var hasType = !string.IsNullOrWhiteSpace(entityType);
                var hasEntityId = !string.IsNullOrWhiteSpace(entityId);
                if (hasType && hasEntityId)
                {
                    orClauses.Add("(EntityType = @AnyEntityType AND EntityId = @AnyEntityId)");
                    filter.Parameters.Add("AnyEntityType", entityType!.Trim().ToUpperInvariant());
                    filter.Parameters.Add("AnyEntityId", entityId!.Trim());
                }
                else if (hasEntityId)
                {
                    orClauses.Add("EntityId = @AnyEntityId");
                    filter.Parameters.Add("AnyEntityId", entityId!.Trim());
                }
                else if (hasType && orClauses.Count == 0)
                {
                    orClauses.Add("EntityType = @AnyEntityType");
                    filter.Parameters.Add("AnyEntityType", entityType!.Trim().ToUpperInvariant());
                }

                if (orClauses.Count > 0)
                {
                    filter.AddRawCondition($"({string.Join(" OR ", orClauses)})");
                }
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(entityType))
                {
                    filter.AddEquals("EntityType", "EntityType", entityType.Trim().ToUpperInvariant());
                }

                filter.AddEquals("EntityId", "EntityId", entityId);
                filter.AddEquals("AccountNumber", "AccountNumber", accountNumber);
                filter.AddEqualsInt("JobOrderId", "JobOrderId", jobOrderId);
            }

            if (!string.IsNullOrWhiteSpace(category))
            {
                filter.AddEquals("Category", "Category", category.Trim().ToUpperInvariant());
            }

            filter.AddEquals("RecipientEmail", "RecipientEmail", recipientEmail);

            if (!string.IsNullOrWhiteSpace(status))
            {
                filter.AddEquals("Status", "Status", status.Trim().ToUpperInvariant());
            }

            filter.AddEquals("Provider", "Provider", provider);
            filter.AddDateRange("SentAtUtc", fromDate, toDate);
            filter.AddSearch(
                paging.Search,
                "RecipientEmail",
                "EffectiveRecipient",
                "RecipientName",
                "AccountNumber",
                "Subject",
                "BodyPreview",
                "AttachmentName",
                "SentByEmail");

            var orderBy = OrderByHelper.Resolve(
                paging.SortBy,
                paging.SortDir,
                LogSortAllowlist,
                "ORDER BY SentAtUtc DESC, Id DESC",
                "Id");

            try
            {
                return await ReadQueryExecutor.ExecuteListAsync<EmailLogDto>(
                    ctx,
                    db,
                    SelectLogColumns,
                    "dbo.EmailLogs",
                    filter.BuildWhere(),
                    orderBy,
                    filter.Parameters,
                    paging,
                    forcePaged: true,
                    keyColumnSql: "Id",
                    ct: ct);
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return SchemaNotReadyProblem();
            }
        })
        .WithSummary("Query paged email history logs (v2)")
        .Produces<PagedResult<EmailLogDto>>(StatusCodes.Status200OK);

        group.MapPost("/send", async (
            HttpContext ctx,
            [FromBody] SendEmailRequest request,
            SqlConnectionFactory db,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            TransactionalEmailService emailService,
            JobOrderWorkflowService workflowService,
            EmailLogWriter emailLogWriter,
            CancellationToken ct) =>
        {
            var access = await ValidateEmailActorAsync(ctx, db, userCache, emailService.Options, ct);
            if (!access.Allowed)
            {
                return access.FailureResult!;
            }

            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);

            var entityType = string.IsNullOrWhiteSpace(request.EntityType)
                ? "SUBSCRIBER"
                : request.EntityType.Trim().ToUpperInvariant();
            if (!AllowedEntityTypes.Contains(entityType))
            {
                errors["entityType"] = ["EntityType must be SUBSCRIBER, JOB_ORDER, SERVICE_ORDER, or GENERAL."];
            }

            var category = string.IsNullOrWhiteSpace(request.Category)
                ? "CUSTOMER"
                : request.Category.Trim().ToUpperInvariant();
            if (!AllowedCategories.Contains(category))
            {
                errors["category"] = ["Category must be CUSTOMER, CONTRACT, or GENERAL."];
            }

            var allowManualOverride = emailService.Options.Enabled && emailService.Options.AllowManualRecipientOverride;
            if (!TryValidateRecipients(request.ToEmail, allowManualOverride, out var normalizedRecipients, out var emailErr))
            {
                errors["toEmail"] = [emailErr ?? "Valid recipient email address is required."];
            }

            var rawSubject = (request.Subject ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(rawSubject))
            {
                errors["subject"] = ["Email subject is required."];
            }
            else if (rawSubject.Length > MaxSubjectLength)
            {
                errors["subject"] = [$"Subject must not exceed {MaxSubjectLength} characters."];
            }
            else if (rawSubject.Contains('\r') || rawSubject.Contains('\n'))
            {
                errors["subject"] = ["Subject cannot contain line breaks."];
            }

            var rawMessage = (request.Message ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(rawMessage))
            {
                errors["message"] = ["Email message body is required."];
            }
            else if (rawMessage.Length > MaxMessageLength)
            {
                errors["message"] = [$"Message must not exceed {MaxMessageLength} characters."];
            }

            if (request.AttachContract && (!request.JobOrderId.HasValue || request.JobOrderId.Value <= 0))
            {
                errors["jobOrderId"] = ["A valid linked Job Order ID is required to attach the Subscription Agreement PDF."];
            }

            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            IReadOnlyList<EmailAttachment>? attachments = null;
            string? attachmentName = null;
            if (request.AttachContract && request.JobOrderId.HasValue)
            {
                var generated = await workflowService.GenerateContractPdfAsync(request.JobOrderId.Value, ct);
                if (!generated.Found || generated.PdfBytes is null)
                {
                    return Results.NotFound(new { message = $"Job Order {request.JobOrderId.Value} not found." });
                }

                attachmentName = generated.FileName ?? $"SwitchFiber-Subscription-Agreement-JO-{request.JobOrderId.Value}.pdf";
                attachments = [new EmailAttachment(attachmentName, generated.PdfBytes, "application/pdf")];
            }

            var recipientDisplay = string.Join(", ", normalizedRecipients);
            var sendResult = await emailService.SendCustomerEmailAsync(
                normalizedRecipients,
                request.RecipientName,
                request.AccountNumber,
                rawSubject,
                rawMessage,
                attachments,
                ct,
                bypassAllowlist: allowManualOverride);

            var actor = access.Actor;
            var source = AuditRequestContext.ResolveSource(ctx);
            var clientIp = AuditRequestContext.ResolveClientIp(ctx);
            var effectiveSubject = emailService.FormatEffectiveSubject(rawSubject);
            var activeProvider = sendResult.Provider ?? emailService.ResolveActiveProviderName();
            var activeFromEmail = sendResult.FromEmail ?? emailService.ResolveActiveFromEmail();

            var logId = await emailLogWriter.TryInsertAsync(
                new EmailLogInsert(
                    EntityType: entityType,
                    EntityId: request.EntityId,
                    AccountNumber: request.AccountNumber,
                    JobOrderId: request.JobOrderId,
                    Category: category,
                    RecipientName: request.RecipientName,
                    RecipientEmail: recipientDisplay,
                    EffectiveRecipient: sendResult.EffectiveRecipient,
                    IsRedirected: sendResult.IsRedirected,
                    FromEmail: activeFromEmail,
                    Subject: effectiveSubject,
                    BodyPreview: EmailLogWriter.BuildBodyPreview(rawMessage),
                    BodyText: rawMessage,
                    AttachmentName: attachmentName,
                    Provider: activeProvider,
                    ProviderMessageId: sendResult.MessageId,
                    Status: EmailLogWriter.MapStatus(sendResult),
                    ErrorMessage: sendResult.Error ?? sendResult.SkippedReason,
                    TriggerMode: "MANUAL",
                    SentByEmail: actor.ActorEmail,
                    SentByName: actor.ActorName,
                    Source: source,
                    ClientIp: clientIp),
                ct);

            await auditWriter.WriteDirectAsync(
                new AuditLogInsert(
                    EntityName: "EmailLog",
                    RecordId: (logId ?? 0).ToString(CultureInfo.InvariantCulture),
                    RecordKey: AuditWriter.Truncate(request.AccountNumber, 100),
                    SecondaryKey: AuditWriter.Truncate(recipientDisplay, 100),
                    Action: "CREATE",
                    ChangedFields: "Status,RecipientEmail,Subject",
                    ChangesJson: JsonSerializer.Serialize(new
                    {
                        Category = category,
                        Status = EmailLogWriter.MapStatus(sendResult),
                        Provider = activeProvider,
                        AttachmentName = attachmentName,
                        IsRedirected = sendResult.IsRedirected
                    }),
                    ActorId: actor.ActorId,
                    ActorEmail: actor.ActorEmail,
                    ActorName: actor.ActorName,
                    Source: source,
                    IpAddress: clientIp,
                    UserAgent: AuditRequestContext.ResolveUserAgent(ctx),
                    OccurredAtUtc: DateTime.UtcNow,
                    CaptureMethod: "API_V2"),
                ct);

            ctx.Response.Headers["X-Email-Notification"] = sendResult.HeaderValue;

            return Results.Ok(new SendEmailResponse(
                LogId: logId,
                Attempted: sendResult.Attempted,
                Sent: sendResult.Sent,
                RecipientEmail: recipientDisplay,
                EffectiveRecipient: sendResult.EffectiveRecipient,
                IsRedirected: sendResult.IsRedirected,
                Subject: effectiveSubject,
                Provider: activeProvider,
                FromEmail: activeFromEmail,
                MessageId: sendResult.MessageId,
                AttachmentName: attachmentName,
                SkippedReason: sendResult.SkippedReason,
                Error: sendResult.Error));
        })
        .WithSummary("Send a manual customer email with optional Subscription Agreement PDF attachment (v2)")
        .Produces<SendEmailResponse>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/contract/send", async (
            HttpContext ctx,
            [FromBody] SendContractEmailRequest request,
            SqlConnectionFactory db,
            AuditUserCache userCache,
            TransactionalEmailService emailService,
            JobOrderWorkflowService workflowService,
            CancellationToken ct) =>
        {
            var access = await ValidateEmailActorAsync(ctx, db, userCache, emailService.Options, ct);
            if (!access.Allowed)
            {
                return access.FailureResult!;
            }

            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
            if (request.JobOrderId <= 0)
            {
                errors["jobOrderId"] = ["A valid Job Order ID is required."];
            }

            var allowManualOverride = emailService.Options.Enabled && emailService.Options.AllowManualRecipientOverride;
            IReadOnlyList<string>? normalizedOverrides = null;
            if (!string.IsNullOrWhiteSpace(request.ToEmail))
            {
                if (!TryValidateRecipients(request.ToEmail, allowManualOverride, out var parsedOverrides, out var emailErr))
                {
                    errors["toEmail"] = [emailErr ?? "Enter a valid recipient email address."];
                }
                else
                {
                    normalizedOverrides = parsedOverrides;
                }
            }

            var trimmedNote = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
            if (trimmedNote is not null && trimmedNote.Length > MaxContractNoteLength)
            {
                errors["note"] = [$"Optional note must not exceed {MaxContractNoteLength} characters."];
            }

            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            var source = AuditRequestContext.ResolveSource(ctx);
            var clientIp = AuditRequestContext.ResolveClientIp(ctx);
            var bypassAllowlist = normalizedOverrides is { Count: > 0 } && allowManualOverride;
            var result = await workflowService.SendContractEmailAsync(
                request.JobOrderId,
                force: request.Force,
                access.Actor,
                source,
                ct,
                recipientEmailOverride: null,
                customNote: trimmedNote,
                accountNumberFallback: request.AccountNumber,
                clientIp: clientIp,
                triggerMode: "MANUAL",
                recipientEmailsOverride: normalizedOverrides,
                bypassRecipientAllowlist: bypassAllowlist);

            ctx.Response.Headers["X-Email-Notification"] = result.HeaderValue;

            if (!result.Found)
            {
                return Results.NotFound(new { message = result.SkippedReason ?? $"Job Order {request.JobOrderId} not found." });
            }

            return Results.Ok(result);
        })
        .WithSummary("Manually send or resend a Job Order Subscription Agreement PDF to an email address (v2)")
        .Produces<ContractEmailTriggerResult>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private sealed record EmailAccessCheck(bool Allowed, ResolvedAuditActor Actor, IResult? FailureResult);

    private static async Task<EmailAccessCheck> ValidateEmailActorAsync(
        HttpContext ctx,
        SqlConnectionFactory db,
        AuditUserCache userCache,
        EmailOptions options,
        CancellationToken ct)
    {
        var actor = await AuditRequestContext.ResolveActorAsync(ctx, fallbackActor: null, userCache, ct);
        if (!options.RequireActiveActor)
        {
            return new EmailAccessCheck(true, actor, null);
        }

        var rawActor = FirstNonEmpty(
            HeaderVal(ctx.Request.Headers, "X-Actor-Email"),
            HeaderVal(ctx.Request.Headers, "X-User-Email"),
            HeaderVal(ctx.Request.Headers, "X-Actor-Id"));

        if (string.IsNullOrWhiteSpace(rawActor))
        {
            return new EmailAccessCheck(
                Allowed: false,
                Actor: actor,
                FailureResult: Results.Problem(
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "Active admin user required",
                    detail: "Missing X-Actor-Email or X-Actor-Id header for email operation."));
        }

        await using var conn = db.CreateConnection();
        await conn.OpenAsync(ct);

        const string activeUserSql = """
            SELECT TOP 1
                id AS Id,
                fname AS Fname,
                mname AS Mname,
                lname AS Lname,
                username AS Username,
                email AS Email
            FROM dbo.[User]
            WHERE active = 1
              AND (
                  (email IS NOT NULL AND LOWER(LTRIM(RTRIM(email))) = LOWER(@RawActor))
                  OR (username IS NOT NULL AND LOWER(LTRIM(RTRIM(username))) = LOWER(@RawActor))
                  OR CAST(id AS NVARCHAR(32)) = @RawActor
              );
            """;

        var userRow = await conn.QuerySingleOrDefaultAsync<ActiveUserRow>(
            new CommandDefinition(activeUserSql, new { RawActor = rawActor.Trim() }, commandTimeout: 10, cancellationToken: ct));

        if (userRow is null)
        {
            return new EmailAccessCheck(
                Allowed: false,
                Actor: actor,
                FailureResult: Results.Problem(
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "Active admin user required",
                    detail: $"User '{rawActor}' is not an active SwitchFiber user."));
        }

        var displayName = string.Join(' ', new[] { userRow.Fname, userRow.Mname, userRow.Lname }
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!.Trim()));
        var resolvedEmail = !string.IsNullOrWhiteSpace(userRow.Email)
            ? userRow.Email.Trim()
            : (!string.IsNullOrWhiteSpace(userRow.Username) ? userRow.Username.Trim() : rawActor);

        var verifiedActor = new ResolvedAuditActor(
            userRow.Id.ToString(CultureInfo.InvariantCulture),
            resolvedEmail,
            string.IsNullOrWhiteSpace(displayName) ? resolvedEmail : displayName);

        return new EmailAccessCheck(true, verifiedActor, null);
    }

    private static bool TryValidateRecipients(
        string? rawEmail,
        bool allowMultiple,
        out List<string> normalizedRecipients,
        out string? error)
    {
        normalizedRecipients = [];
        if (!allowMultiple)
        {
            if (!TryValidateSingleEmail(rawEmail, out var single, out error))
            {
                return false;
            }

            normalizedRecipients.Add(single);
            return true;
        }

        if (string.IsNullOrWhiteSpace(rawEmail))
        {
            error = "Recipient email address is required.";
            return false;
        }

        if (rawEmail.Contains('\r') || rawEmail.Contains('\n') || rawEmail.Contains(';'))
        {
            error = "Separate multiple email addresses with commas only (no semicolons or line breaks).";
            return false;
        }

        var parts = rawEmail.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            error = "Recipient email address is required.";
            return false;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in parts)
        {
            if (!TryValidateSingleEmail(part, out var parsed, out _))
            {
                error = $"Invalid email address '{part}'. Separate multiple addresses with commas (e.g. a@example.com, b@example.com).";
                normalizedRecipients.Clear();
                return false;
            }

            if (seen.Add(parsed))
            {
                normalizedRecipients.Add(parsed);
            }
        }

        if (normalizedRecipients.Count > MaxManualRecipients)
        {
            error = $"Enter at most {MaxManualRecipients} comma-separated recipient email addresses at once.";
            normalizedRecipients.Clear();
            return false;
        }

        error = null;
        return true;
    }

    private static bool TryValidateSingleEmail(string? rawEmail, out string normalized, out string? error)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(rawEmail))
        {
            error = "Recipient email address is required.";
            return false;
        }

        var trimmed = rawEmail.Trim();
        if (trimmed.Length > 255)
        {
            error = "Email address must not exceed 255 characters.";
            return false;
        }

        if (trimmed.Contains('\r') || trimmed.Contains('\n') || trimmed.Contains(',') || trimmed.Contains(';'))
        {
            error = "Enter a single valid email address without commas or line breaks.";
            return false;
        }

        if (!MailAddress.TryCreate(trimmed, out var parsed) ||
            !string.Equals(parsed.Address, trimmed, StringComparison.OrdinalIgnoreCase) ||
            !parsed.Host.Contains('.'))
        {
            error = "Enter a valid email address (e.g. customer@example.com).";
            return false;
        }

        normalized = parsed.Address;
        error = null;
        return true;
    }

    private static IResult SchemaNotReadyProblem() => Results.Problem(
        statusCode: StatusCodes.Status503ServiceUnavailable,
        title: "Email history schema not initialized",
        detail: "Apply Sql/009_email_logs.sql to create dbo.EmailLogs.");

    private static string? HeaderVal(IHeaderDictionary headers, string key) =>
        headers.TryGetValue(key, out var val) ? (string.IsNullOrWhiteSpace(val.ToString()) ? null : val.ToString().Trim()) : null;

    private static string? FirstNonEmpty(params string?[] candidates) =>
        candidates.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));

    private sealed class ActiveUserRow
    {
        public int Id { get; set; }
        public string? Fname { get; set; }
        public string? Mname { get; set; }
        public string? Lname { get; set; }
        public string? Username { get; set; }
        public string? Email { get; set; }
    }
}
