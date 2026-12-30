using System.Data;
using System.Globalization;
using System.Net.Mail;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Data.SqlClient;
using SwitchReadApi.Audit;
using SwitchReadApi.Common;
using SwitchReadApi.Configuration;
using SwitchReadApi.Data;
using SwitchReadApi.Models;
using SwitchReadApi.Services;

namespace SwitchReadApi.Endpoints;

public static partial class EmailEndpoints
{
    public const string EmailTemplatesCacheTag = "email-templates";
    private const int MaxSubjectLength = 250;
    private const int MaxMessageLength = 10_000;
    private const int MaxContractNoteLength = 1_000;
    private const int MaxManualRecipients = 10;

    private static readonly HashSet<string> AllowedEntityTypes =
        new(StringComparer.OrdinalIgnoreCase) { "SUBSCRIBER", "JOB_ORDER", "SERVICE_ORDER", "GENERAL" };

    private static readonly HashSet<string> AllowedTemplateScopes =
        new(StringComparer.OrdinalIgnoreCase) { "SUBSCRIBER", "JOB_ORDER", "SERVICE_ORDER", "GENERAL" };

    private static readonly HashSet<string> AllowedCategories =
        new(StringComparer.OrdinalIgnoreCase) { "CUSTOMER", "CONTRACT", "GENERAL" };

    private const string SelectTemplateColumns = """
        Id AS Id,
        Code AS Code,
        Name AS Name,
        Scope AS Scope,
        Category AS Category,
        SubjectTemplate AS SubjectTemplate,
        BodyTemplate AS BodyTemplate,
        Description AS Description,
        AttachContractDefault AS AttachContractDefault,
        IsActive AS IsActive,
        IsDefault AS IsDefault,
        SortOrder AS SortOrder,
        CreatedBy AS CreatedBy,
        CreatedAtUtc AS CreatedAtUtc,
        ModifiedBy AS ModifiedBy,
        ModifiedAtUtc AS ModifiedAtUtc
        """;

    private const string OutputInsertedTemplateColumns = """
        INSERTED.Id AS Id,
        INSERTED.Code AS Code,
        INSERTED.Name AS Name,
        INSERTED.Scope AS Scope,
        INSERTED.Category AS Category,
        INSERTED.SubjectTemplate AS SubjectTemplate,
        INSERTED.BodyTemplate AS BodyTemplate,
        INSERTED.Description AS Description,
        INSERTED.AttachContractDefault AS AttachContractDefault,
        INSERTED.IsActive AS IsActive,
        INSERTED.IsDefault AS IsDefault,
        INSERTED.SortOrder AS SortOrder,
        INSERTED.CreatedBy AS CreatedBy,
        INSERTED.CreatedAtUtc AS CreatedAtUtc,
        INSERTED.ModifiedBy AS ModifiedBy,
        INSERTED.ModifiedAtUtc AS ModifiedAtUtc
        """;

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_\-\.]{1,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex TemplateCodeRegex();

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
            var templatesSchemaReady = false;
            var sentTodayCount = 0;

            try
            {
                await using var conn = db.CreateConnection();
                await conn.OpenAsync(ct);

                var manilaTodayStartUtc = DateTime.UtcNow.AddHours(8).Date.AddHours(-8);
                const string statusSql = """
                    SELECT
                        CASE WHEN OBJECT_ID(N'dbo.EmailLogs', N'U') IS NOT NULL THEN 1 ELSE 0 END AS SchemaReady,
                        CASE WHEN OBJECT_ID(N'dbo.EmailTemplates', N'U') IS NOT NULL THEN 1 ELSE 0 END AS TemplatesSchemaReady,
                        CASE WHEN OBJECT_ID(N'dbo.EmailLogs', N'U') IS NOT NULL
                             THEN (
                                 SELECT COUNT(*)
                                 FROM dbo.EmailLogs
                                 WHERE SentAtUtc >= @TodayStartUtc
                                   AND Status = 'SENT'
                             )
                             ELSE 0 END AS SentTodayCount;
                    """;

                var row = await conn.QuerySingleAsync<(int SchemaReady, int TemplatesSchemaReady, int SentTodayCount)>(
                    new CommandDefinition(
                        statusSql,
                        new { TodayStartUtc = manilaTodayStartUtc },
                        commandTimeout: db.CommandTimeoutSeconds,
                        cancellationToken: ct));

                schemaReady = row.SchemaReady == 1;
                templatesSchemaReady = row.TemplatesSchemaReady == 1;
                sentTodayCount = row.SentTodayCount;
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                schemaReady = false;
                templatesSchemaReady = false;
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
                MaxManualRecipients: allowManualOverride ? MaxManualRecipients : 1,
                TemplatesSchemaReady: templatesSchemaReady));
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

        group.MapGet("/templates", async (
            SqlConnectionFactory db,
            [FromQuery] string? scope,
            [FromQuery] string? category,
            [FromQuery] bool? includeInactive,
            [FromQuery] string? search,
            CancellationToken ct) =>
        {
            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
            var filter = new SqlFilterBuilder();

            if (!string.IsNullOrWhiteSpace(scope))
            {
                var normalizedScope = scope.Trim().ToUpperInvariant();
                if (!AllowedTemplateScopes.Contains(normalizedScope))
                {
                    errors["scope"] = ["Scope must be SUBSCRIBER, JOB_ORDER, SERVICE_ORDER, or GENERAL."];
                }
                else
                {
                    filter.AddEquals("Scope", "Scope", normalizedScope);
                }
            }

            if (!string.IsNullOrWhiteSpace(category))
            {
                var normalizedCategory = category.Trim().ToUpperInvariant();
                if (!AllowedCategories.Contains(normalizedCategory))
                {
                    errors["category"] = ["Category must be CUSTOMER, CONTRACT, or GENERAL."];
                }
                else
                {
                    filter.AddEquals("Category", "Category", normalizedCategory);
                }
            }

            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            if (includeInactive != true)
            {
                filter.AddEqualsBool("IsActive", "IsActive", true);
            }

            filter.AddSearch(search, "Code", "Name", "SubjectTemplate", "BodyTemplate", "Description");

            var sql = $"""
                SELECT {SelectTemplateColumns}
                FROM dbo.EmailTemplates
                {filter.BuildWhere()}
                ORDER BY Scope ASC, SortOrder ASC, Id ASC;
                """;

            try
            {
                await using var conn = db.CreateConnection();
                await conn.OpenAsync(ct);

                var rows = (await conn.QueryAsync<EmailTemplateDto>(
                    new CommandDefinition(sql, filter.Parameters, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

                return Results.Ok(rows);
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return TemplatesSchemaNotReadyProblem();
            }
        })
        .CacheOutput("EmailTemplatesList")
        .WithSummary("List reusable email templates filtered by scope, category, active status, or search text (v2)")
        .Produces<IReadOnlyList<EmailTemplateDto>>(StatusCodes.Status200OK)
        .ProducesValidationProblem();

        group.MapPost("/templates", async (
            HttpContext ctx,
            [FromBody] UpsertEmailTemplateRequest request,
            SqlConnectionFactory db,
            IOutputCacheStore outputCacheStore,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            TransactionalEmailService emailService,
            CancellationToken ct) =>
        {
            var access = await ValidateEmailActorAsync(ctx, db, userCache, emailService.Options, ct);
            if (!access.Allowed)
            {
                return access.FailureResult!;
            }

            var validated = ValidateTemplateRequest(request, requireCode: true);
            if (validated.Errors.Count > 0)
            {
                return Results.ValidationProblem(validated.Errors);
            }

            var actor = access.Actor;
            var actorIdentity = AuditWriter.Truncate(actor.ActorEmail ?? actor.ActorName ?? "system", 150);

            try
            {
                await using var conn = db.CreateWriteConnection();
                await conn.OpenAsync(ct);
                await using var tx = await conn.BeginTransactionAsync(ct);

                EmailTemplateDto created;
                try
                {
                    if (validated.IsDefault)
                    {
                        await conn.ExecuteAsync(new CommandDefinition(
                            "UPDATE dbo.EmailTemplates SET IsDefault = 0 WHERE Scope = @Scope AND IsDefault = 1;",
                            new { validated.Scope },
                            transaction: tx,
                            commandTimeout: db.CommandTimeoutSeconds,
                            cancellationToken: ct));
                    }

                    const string insertSql = $"""
                        INSERT INTO dbo.EmailTemplates (
                            Code, Name, Scope, Category, SubjectTemplate, BodyTemplate, Description,
                            AttachContractDefault, IsActive, IsDefault, SortOrder,
                            CreatedBy, CreatedAtUtc, ModifiedBy, ModifiedAtUtc
                        )
                        OUTPUT {OutputInsertedTemplateColumns}
                        VALUES (
                            @Code, @Name, @Scope, @Category, @SubjectTemplate, @BodyTemplate, @Description,
                            @AttachContractDefault, @IsActive, @IsDefault, @SortOrder,
                            @Actor, SYSUTCDATETIME(), @Actor, SYSUTCDATETIME()
                        );
                        """;

                    var p = new DynamicParameters();
                    p.Add("Code", validated.Code, DbType.String, size: 64);
                    p.Add("Name", validated.Name, DbType.String, size: 120);
                    p.Add("Scope", validated.Scope, DbType.AnsiString, size: 30);
                    p.Add("Category", validated.Category, DbType.AnsiString, size: 40);
                    p.Add("SubjectTemplate", validated.SubjectTemplate, DbType.String, size: MaxSubjectLength);
                    p.Add("BodyTemplate", validated.BodyTemplate, DbType.String);
                    p.Add("Description", validated.Description, DbType.String, size: 300);
                    p.Add("AttachContractDefault", validated.AttachContractDefault, DbType.Boolean);
                    p.Add("IsActive", validated.IsActive, DbType.Boolean);
                    p.Add("IsDefault", validated.IsDefault, DbType.Boolean);
                    p.Add("SortOrder", validated.SortOrder, DbType.Int32);
                    p.Add("Actor", actorIdentity, DbType.String, size: 150);

                    created = await conn.QuerySingleAsync<EmailTemplateDto>(
                        new CommandDefinition(insertSql, p, transaction: tx, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

                    await tx.CommitAsync(ct);
                }
                catch
                {
                    await tx.RollbackAsync(ct);
                    throw;
                }

                await outputCacheStore.EvictByTagAsync(EmailTemplatesCacheTag, ct);
                await WriteTemplateAuditAsync(ctx, "CREATE", created, null, ToTemplateAuditMap(created), auditWriter, actor, ct);

                return Results.Created($"/api/v2/email/templates/{created.Id}", created);
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627)
            {
                return DuplicateTemplateCodeConflict(validated.Code ?? string.Empty);
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return TemplatesSchemaNotReadyProblem();
            }
        })
        .WithSummary("Create an email template (v2)")
        .Produces<EmailTemplateDto>(StatusCodes.Status201Created)
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPut("/templates/{id:int}", async (
            HttpContext ctx,
            int id,
            [FromBody] UpsertEmailTemplateRequest request,
            SqlConnectionFactory db,
            IOutputCacheStore outputCacheStore,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            TransactionalEmailService emailService,
            CancellationToken ct) =>
        {
            var access = await ValidateEmailActorAsync(ctx, db, userCache, emailService.Options, ct);
            if (!access.Allowed)
            {
                return access.FailureResult!;
            }

            var validated = ValidateTemplateRequest(request, requireCode: false);
            if (validated.Errors.Count > 0)
            {
                return Results.ValidationProblem(validated.Errors);
            }

            var actor = access.Actor;
            var actorIdentity = AuditWriter.Truncate(actor.ActorEmail ?? actor.ActorName ?? "system", 150);

            try
            {
                await using var conn = db.CreateWriteConnection();
                await conn.OpenAsync(ct);

                var existing = await conn.QuerySingleOrDefaultAsync<EmailTemplateDto>(
                    new CommandDefinition(
                        $"SELECT {SelectTemplateColumns} FROM dbo.EmailTemplates WHERE Id = @Id;",
                        new { Id = id },
                        commandTimeout: db.CommandTimeoutSeconds,
                        cancellationToken: ct));

                if (existing is null)
                {
                    return TemplateNotFound(id);
                }

                var effectiveCode = string.IsNullOrWhiteSpace(validated.Code) ? existing.Code : validated.Code;
                EmailTemplateDto updated;

                await using var tx = await conn.BeginTransactionAsync(ct);
                try
                {
                    if (validated.IsDefault)
                    {
                        await conn.ExecuteAsync(new CommandDefinition(
                            "UPDATE dbo.EmailTemplates SET IsDefault = 0 WHERE Scope = @Scope AND Id <> @Id AND IsDefault = 1;",
                            new { validated.Scope, Id = id },
                            transaction: tx,
                            commandTimeout: db.CommandTimeoutSeconds,
                            cancellationToken: ct));
                    }

                    const string updateSql = $"""
                        UPDATE dbo.EmailTemplates
                        SET
                            Code = @Code,
                            Name = @Name,
                            Scope = @Scope,
                            Category = @Category,
                            SubjectTemplate = @SubjectTemplate,
                            BodyTemplate = @BodyTemplate,
                            Description = @Description,
                            AttachContractDefault = @AttachContractDefault,
                            IsActive = @IsActive,
                            IsDefault = @IsDefault,
                            SortOrder = @SortOrder,
                            ModifiedBy = @Actor,
                            ModifiedAtUtc = SYSUTCDATETIME()
                        OUTPUT {OutputInsertedTemplateColumns}
                        WHERE Id = @Id;
                        """;

                    var p = new DynamicParameters();
                    p.Add("Id", id, DbType.Int32);
                    p.Add("Code", effectiveCode, DbType.String, size: 64);
                    p.Add("Name", validated.Name, DbType.String, size: 120);
                    p.Add("Scope", validated.Scope, DbType.AnsiString, size: 30);
                    p.Add("Category", validated.Category, DbType.AnsiString, size: 40);
                    p.Add("SubjectTemplate", validated.SubjectTemplate, DbType.String, size: MaxSubjectLength);
                    p.Add("BodyTemplate", validated.BodyTemplate, DbType.String);
                    p.Add("Description", validated.Description, DbType.String, size: 300);
                    p.Add("AttachContractDefault", validated.AttachContractDefault, DbType.Boolean);
                    p.Add("IsActive", validated.IsActive, DbType.Boolean);
                    p.Add("IsDefault", validated.IsDefault, DbType.Boolean);
                    p.Add("SortOrder", validated.SortOrder, DbType.Int32);
                    p.Add("Actor", actorIdentity, DbType.String, size: 150);

                    updated = await conn.QuerySingleAsync<EmailTemplateDto>(
                        new CommandDefinition(updateSql, p, transaction: tx, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

                    await tx.CommitAsync(ct);
                }
                catch
                {
                    await tx.RollbackAsync(ct);
                    throw;
                }

                await outputCacheStore.EvictByTagAsync(EmailTemplatesCacheTag, ct);
                await WriteTemplateAuditAsync(ctx, "UPDATE", updated, ToTemplateAuditMap(existing), ToTemplateAuditMap(updated), auditWriter, actor, ct);

                return Results.Ok(updated);
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627)
            {
                return DuplicateTemplateCodeConflict(validated.Code ?? string.Empty);
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return TemplatesSchemaNotReadyProblem();
            }
        })
        .WithSummary("Update an email template (v2)")
        .Produces<EmailTemplateDto>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapDelete("/templates/{id:int}", async (
            HttpContext ctx,
            int id,
            SqlConnectionFactory db,
            IOutputCacheStore outputCacheStore,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            TransactionalEmailService emailService,
            CancellationToken ct) =>
        {
            var access = await ValidateEmailActorAsync(ctx, db, userCache, emailService.Options, ct);
            if (!access.Allowed)
            {
                return access.FailureResult!;
            }

            try
            {
                await using var conn = db.CreateWriteConnection();
                await conn.OpenAsync(ct);

                var existing = await conn.QuerySingleOrDefaultAsync<EmailTemplateDto>(
                    new CommandDefinition(
                        $"SELECT {SelectTemplateColumns} FROM dbo.EmailTemplates WHERE Id = @Id;",
                        new { Id = id },
                        commandTimeout: db.CommandTimeoutSeconds,
                        cancellationToken: ct));

                if (existing is null)
                {
                    return TemplateNotFound(id);
                }

                await conn.ExecuteAsync(new CommandDefinition(
                    "DELETE FROM dbo.EmailTemplates WHERE Id = @Id;",
                    new { Id = id },
                    commandTimeout: db.CommandTimeoutSeconds,
                    cancellationToken: ct));

                await outputCacheStore.EvictByTagAsync(EmailTemplatesCacheTag, ct);
                await WriteTemplateAuditAsync(ctx, "DELETE", existing, ToTemplateAuditMap(existing), null, auditWriter, access.Actor, ct);

                return Results.NoContent();
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return TemplatesSchemaNotReadyProblem();
            }
        })
        .WithSummary("Delete an email template (v2)")
        .Produces(StatusCodes.Status204NoContent)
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

        var lookupTrimmed = rawActor.Trim();
        int? lookupId = int.TryParse(lookupTrimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId)
            ? parsedId
            : null;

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
                  email = @LookupTrimmed
                  OR username = @LookupTrimmed
                  OR (@LookupId IS NOT NULL AND id = @LookupId)
              );
            """;

        var userRow = await conn.QuerySingleOrDefaultAsync<ActiveUserRow>(
            new CommandDefinition(
                activeUserSql,
                new { LookupTrimmed = lookupTrimmed, LookupId = lookupId },
                commandTimeout: 10,
                cancellationToken: ct));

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

    private sealed record ValidatedTemplateInput(
        Dictionary<string, string[]> Errors,
        string? Code,
        string Name,
        string Scope,
        string Category,
        string SubjectTemplate,
        string BodyTemplate,
        string? Description,
        bool AttachContractDefault,
        bool IsActive,
        bool IsDefault,
        int SortOrder);

    private static ValidatedTemplateInput ValidateTemplateRequest(UpsertEmailTemplateRequest request, bool requireCode)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);

        string? code = string.IsNullOrWhiteSpace(request.Code) ? null : request.Code.Trim().ToUpperInvariant();
        if (requireCode && code is null)
        {
            errors["code"] = ["Template code is required."];
        }
        else if (code is not null)
        {
            if (code.Length > 64)
            {
                errors["code"] = ["Template code must not exceed 64 characters."];
            }
            else if (!TemplateCodeRegex().IsMatch(code))
            {
                errors["code"] = ["Template code must start with a letter or digit and contain only letters, digits, underscores, hyphens, or dots (2-64 chars)."];
            }
        }

        var name = (request.Name ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(name))
        {
            errors["name"] = ["Template name is required."];
        }
        else if (name.Length > 120)
        {
            errors["name"] = ["Template name must not exceed 120 characters."];
        }

        var scope = string.IsNullOrWhiteSpace(request.Scope) ? "SUBSCRIBER" : request.Scope.Trim().ToUpperInvariant();
        if (!AllowedTemplateScopes.Contains(scope))
        {
            errors["scope"] = ["Scope must be SUBSCRIBER, JOB_ORDER, SERVICE_ORDER, or GENERAL."];
        }

        var category = string.IsNullOrWhiteSpace(request.Category) ? "CUSTOMER" : request.Category.Trim().ToUpperInvariant();
        if (!AllowedCategories.Contains(category))
        {
            errors["category"] = ["Category must be CUSTOMER, CONTRACT, or GENERAL."];
        }

        var subject = (request.SubjectTemplate ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(subject))
        {
            errors["subjectTemplate"] = ["Subject template is required."];
        }
        else if (subject.Length > MaxSubjectLength)
        {
            errors["subjectTemplate"] = [$"Subject template must not exceed {MaxSubjectLength} characters."];
        }
        else if (subject.Contains('\r') || subject.Contains('\n'))
        {
            errors["subjectTemplate"] = ["Subject template cannot contain line breaks."];
        }

        var body = (request.BodyTemplate ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(body))
        {
            errors["bodyTemplate"] = ["Email body template is required."];
        }
        else if (body.Length > MaxMessageLength)
        {
            errors["bodyTemplate"] = [$"Body template must not exceed {MaxMessageLength} characters."];
        }

        var description = TrimMax(request.Description, 300, "description", "Description", errors);

        var sortOrder = request.SortOrder ?? 100;
        if (sortOrder is < 0 or > 9999)
        {
            errors["sortOrder"] = ["Sort order must be between 0 and 9999."];
        }

        return new ValidatedTemplateInput(
            Errors: errors,
            Code: code,
            Name: name,
            Scope: scope,
            Category: category,
            SubjectTemplate: subject,
            BodyTemplate: body,
            Description: description,
            AttachContractDefault: request.AttachContractDefault ?? false,
            IsActive: request.IsActive ?? true,
            IsDefault: request.IsDefault ?? false,
            SortOrder: sortOrder);
    }

    private static string? TrimMax(
        string? raw,
        int maxLen,
        string fieldKey,
        string label,
        Dictionary<string, string[]> errors)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length > maxLen)
        {
            errors[fieldKey] = [$"{label} must not exceed {maxLen} characters."];
        }

        return trimmed;
    }

    private static async Task WriteTemplateAuditAsync(
        HttpContext ctx,
        string action,
        EmailTemplateDto template,
        IReadOnlyDictionary<string, object?>? before,
        IReadOnlyDictionary<string, object?>? after,
        AuditWriter auditWriter,
        ResolvedAuditActor actor,
        CancellationToken ct)
    {
        var diff = AuditWriter.BuildChangesJson(before, after, action);
        if (action == "UPDATE" && diff.ChangedFieldNames.Count == 0)
        {
            return;
        }

        await auditWriter.WriteDirectAsync(new AuditLogInsert(
            EntityName: "EmailTemplate",
            RecordId: template.Id.ToString(CultureInfo.InvariantCulture),
            RecordKey: template.Code,
            SecondaryKey: template.Scope,
            Action: action,
            ChangedFields: diff.ChangedFieldsCsv,
            ChangesJson: diff.ChangesJson,
            ActorId: actor.ActorId,
            ActorEmail: actor.ActorEmail,
            ActorName: actor.ActorName,
            Source: AuditRequestContext.ResolveSource(ctx),
            IpAddress: AuditRequestContext.ResolveClientIp(ctx),
            UserAgent: AuditRequestContext.ResolveUserAgent(ctx),
            OccurredAtUtc: DateTime.UtcNow,
            CaptureMethod: "API_V2"), ct);
    }

    private static Dictionary<string, object?> ToTemplateAuditMap(EmailTemplateDto dto) =>
        new(StringComparer.Ordinal)
        {
            ["Id"] = dto.Id,
            ["Code"] = dto.Code,
            ["Name"] = dto.Name,
            ["Scope"] = dto.Scope,
            ["Category"] = dto.Category,
            ["SubjectTemplate"] = dto.SubjectTemplate,
            ["BodyTemplate"] = dto.BodyTemplate,
            ["Description"] = dto.Description,
            ["AttachContractDefault"] = dto.AttachContractDefault,
            ["IsActive"] = dto.IsActive,
            ["IsDefault"] = dto.IsDefault,
            ["SortOrder"] = dto.SortOrder
        };

    private static IResult SchemaNotReadyProblem() => Results.Problem(
        statusCode: StatusCodes.Status503ServiceUnavailable,
        title: "Email history schema not initialized",
        detail: "Apply Sql/009_email_logs.sql to create dbo.EmailLogs.");

    private static IResult TemplatesSchemaNotReadyProblem() => Results.Problem(
        statusCode: StatusCodes.Status503ServiceUnavailable,
        title: "Email templates schema not initialized",
        detail: "Apply Sql/011_email_templates.sql to create dbo.EmailTemplates.");

    private static IResult TemplateNotFound(int id) => Results.Problem(
        statusCode: StatusCodes.Status404NotFound,
        title: "Email template not found",
        detail: $"Email template ID {id} was not found.");

    private static IResult DuplicateTemplateCodeConflict(string code) => Results.Problem(
        statusCode: StatusCodes.Status409Conflict,
        title: "Duplicate template code",
        detail: $"An email template with code '{code}' already exists.");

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
