using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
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

public static partial class SmsEndpoints
{
    public const string SmsTemplatesCacheTag = "sms-templates";
    private const int MaxRecipientsPerRequest = 10;

    private static readonly HashSet<string> AllowedScopes =
        new(StringComparer.OrdinalIgnoreCase) { "SERVICE_ORDER", "SUBSCRIBER", "GENERAL" };

    private const string SelectTemplateColumns = """
        Id AS Id,
        Code AS Code,
        Name AS Name,
        Scope AS Scope,
        MatchVisitStatus AS MatchVisitStatus,
        MatchSupportStatus AS MatchSupportStatus,
        MatchConcern AS MatchConcern,
        BodyTemplate AS BodyTemplate,
        Description AS Description,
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
        INSERTED.MatchVisitStatus AS MatchVisitStatus,
        INSERTED.MatchSupportStatus AS MatchSupportStatus,
        INSERTED.MatchConcern AS MatchConcern,
        INSERTED.BodyTemplate AS BodyTemplate,
        INSERTED.Description AS Description,
        INSERTED.IsActive AS IsActive,
        INSERTED.IsDefault AS IsDefault,
        INSERTED.SortOrder AS SortOrder,
        INSERTED.CreatedBy AS CreatedBy,
        INSERTED.CreatedAtUtc AS CreatedAtUtc,
        INSERTED.ModifiedBy AS ModifiedBy,
        INSERTED.ModifiedAtUtc AS ModifiedAtUtc
        """;

    private const string SelectLogColumns = """
        Id AS Id,
        EntityType AS EntityType,
        EntityId AS EntityId,
        AccountNumber AS AccountNumber,
        RecipientName AS RecipientName,
        RecipientNumber AS RecipientNumber,
        EffectiveRecipient AS EffectiveRecipient,
        TemplateCode AS TemplateCode,
        MessageBody AS MessageBody,
        Encoding AS Encoding,
        CharacterCount AS CharacterCount,
        SegmentCount AS SegmentCount,
        Provider AS Provider,
        SenderName AS SenderName,
        ProviderMessageId AS ProviderMessageId,
        Status AS Status,
        ErrorMessage AS ErrorMessage,
        SentByEmail AS SentByEmail,
        SentByName AS SentByName,
        [Source] AS [Source],
        SentAtUtc AS SentAtUtc,
        DeliveryUpdatedAtUtc AS DeliveryUpdatedAtUtc
        """;

    private static readonly IReadOnlyDictionary<string, string> LogSortAllowlist =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["id"] = "Id",
            ["sentAtUtc"] = "SentAtUtc",
            ["status"] = "Status",
            ["provider"] = "Provider",
            ["entityType"] = "EntityType",
            ["recipientNumber"] = "RecipientNumber",
            ["accountNumber"] = "AccountNumber",
            ["segmentCount"] = "SegmentCount"
        };

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_\-\.]{1,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex TemplateCodeRegex();

    public static void MapSmsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v2/sms").WithTags("SMS v2");

        group.MapGet("/status", async (
            HttpContext ctx,
            SqlConnectionFactory db,
            AuditUserCache userCache,
            SmsService smsService,
            CancellationToken ct) =>
        {
            var access = await ValidateSmsAccessAsync(ctx, db, userCache, smsService.Options, requireActiveActor: false, ct);
            if (!access.Allowed)
            {
                return access.FailureResult!;
            }

            var options = smsService.Options;
            var provider = smsService.ResolveProviderName();
            var senderName = smsService.ResolveSenderName(provider);
            var isDryRun = smsService.IsEffectiveDryRun(provider);

            var schemaReady = true;
            var sentTodayCount = 0;

            try
            {
                await using var conn = db.CreateConnection();
                await conn.OpenAsync(ct);

                var manilaTodayStartUtc = DateTime.UtcNow.AddHours(8).Date.AddHours(-8);
                const string countSql = """
                    SELECT
                        CASE WHEN OBJECT_ID(N'dbo.SmsTemplates', N'U') IS NOT NULL
                              AND OBJECT_ID(N'dbo.SmsLogs', N'U') IS NOT NULL
                             THEN 1 ELSE 0 END AS SchemaReady,
                        CASE WHEN OBJECT_ID(N'dbo.SmsLogs', N'U') IS NOT NULL
                             THEN (
                                 SELECT COUNT(*)
                                 FROM dbo.SmsLogs
                                 WHERE SentAtUtc >= @TodayStartUtc
                                   AND Status IN ('QUEUED', 'SENT', 'DELIVERED')
                             )
                             ELSE 0 END AS SentTodayCount;
                    """;

                var row = await conn.QuerySingleAsync<(int SchemaReady, int SentTodayCount)>(
                    new CommandDefinition(
                        countSql,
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

            var balanceSupported = options.Enabled &&
                                   ((string.Equals(provider, "Semaphore", StringComparison.OrdinalIgnoreCase) &&
                                     !string.IsNullOrWhiteSpace(options.Semaphore.ApiKey)) ||
                                    (string.Equals(provider, "Itexmo", StringComparison.OrdinalIgnoreCase) &&
                                     !string.IsNullOrWhiteSpace(options.Itexmo.Email) &&
                                     !string.IsNullOrWhiteSpace(options.Itexmo.Password) &&
                                     !string.IsNullOrWhiteSpace(options.Itexmo.ApiCode)));

            return Results.Ok(new SmsConfigStatusDto(
                Enabled: options.Enabled,
                SchemaReady: schemaReady,
                Provider: provider,
                DryRun: isDryRun,
                SenderName: senderName,
                HasRedirectOverride: !string.IsNullOrWhiteSpace(options.RedirectAllTo),
                HasMessagePrefix: !string.IsNullOrWhiteSpace(options.MessagePrefix),
                RequireInternalApiKey: !string.IsNullOrWhiteSpace(options.InternalApiKey),
                RequireActiveActor: options.RequireActiveActor,
                MaxMessageLength: Math.Clamp(options.MaxMessageLength, 160, 1600),
                DuplicateCooldownSeconds: Math.Max(0, options.DuplicateCooldownSeconds),
                PerRecipientHourlyLimit: Math.Max(0, options.PerRecipientHourlyLimit),
                DailyGlobalLimit: Math.Max(0, options.DailyGlobalLimit),
                SentTodayCount: sentTodayCount,
                BalanceSupported: balanceSupported));
        })
        .WithSummary("Get SMS gateway status, active provider mode, and safety guardrails (v2)")
        .Produces<SmsConfigStatusDto>(StatusCodes.Status200OK);

        group.MapGet("/balance", async (
            HttpContext ctx,
            SqlConnectionFactory db,
            AuditUserCache userCache,
            SmsService smsService,
            CancellationToken ct) =>
        {
            var access = await ValidateSmsAccessAsync(ctx, db, userCache, smsService.Options, requireActiveActor: false, ct);
            if (!access.Allowed)
            {
                return access.FailureResult!;
            }

            var balance = await smsService.GetBalanceAsync(ct);
            return Results.Ok(balance);
        })
        .WithSummary("Get cached SMS provider credit balance (v2)")
        .Produces<SmsBalanceDto>(StatusCodes.Status200OK);

        group.MapGet("/templates", async (
            HttpContext ctx,
            SqlConnectionFactory db,
            AuditUserCache userCache,
            SmsService smsService,
            [FromQuery] string? scope,
            [FromQuery] bool? includeInactive,
            [FromQuery] string? search,
            CancellationToken ct) =>
        {
            var access = await ValidateSmsAccessAsync(ctx, db, userCache, smsService.Options, requireActiveActor: false, ct);
            if (!access.Allowed)
            {
                return access.FailureResult!;
            }

            var filter = new SqlFilterBuilder();
            if (!string.IsNullOrWhiteSpace(scope))
            {
                var normalizedScope = scope.Trim().ToUpperInvariant();
                if (!AllowedScopes.Contains(normalizedScope))
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["scope"] = ["Scope must be SERVICE_ORDER, SUBSCRIBER, or GENERAL."]
                    });
                }

                filter.AddEquals("Scope", "Scope", normalizedScope);
            }

            if (includeInactive != true)
            {
                filter.AddEqualsBool("IsActive", "IsActive", true);
            }

            filter.AddSearch(search, "Code", "Name", "BodyTemplate", "MatchVisitStatus", "MatchSupportStatus", "MatchConcern");

            var sql = $"""
                SELECT {SelectTemplateColumns}
                FROM dbo.SmsTemplates
                {filter.BuildWhere()}
                ORDER BY Scope ASC, SortOrder ASC, Id ASC;
                """;

            try
            {
                await using var conn = db.CreateConnection();
                await conn.OpenAsync(ct);

                var rows = (await conn.QueryAsync<SmsTemplateDto>(
                    new CommandDefinition(sql, filter.Parameters, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

                return Results.Ok(rows);
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return SchemaNotReadyProblem();
            }
        })
        .CacheOutput("SmsTemplatesList")
        .WithSummary("List SMS templates filtered by scope, active status, or search text (v2)")
        .Produces<IReadOnlyList<SmsTemplateDto>>(StatusCodes.Status200OK)
        .ProducesValidationProblem();

        group.MapPost("/templates", async (
            HttpContext ctx,
            [FromBody] UpsertSmsTemplateRequest request,
            SqlConnectionFactory db,
            IOutputCacheStore outputCacheStore,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            SmsService smsService,
            CancellationToken ct) =>
        {
            var access = await ValidateSmsAccessAsync(ctx, db, userCache, smsService.Options, requireActiveActor: true, ct);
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

                SmsTemplateDto created;
                try
                {
                    if (validated.IsDefault)
                    {
                        await conn.ExecuteAsync(new CommandDefinition(
                            "UPDATE dbo.SmsTemplates SET IsDefault = 0 WHERE Scope = @Scope AND IsDefault = 1;",
                            new { validated.Scope },
                            transaction: tx,
                            commandTimeout: db.CommandTimeoutSeconds,
                            cancellationToken: ct));
                    }

                    const string insertSql = $"""
                        INSERT INTO dbo.SmsTemplates (
                            Code, Name, Scope, MatchVisitStatus, MatchSupportStatus, MatchConcern,
                            BodyTemplate, Description, IsActive, IsDefault, SortOrder,
                            CreatedBy, CreatedAtUtc, ModifiedBy, ModifiedAtUtc
                        )
                        OUTPUT {OutputInsertedTemplateColumns}
                        VALUES (
                            @Code, @Name, @Scope, @MatchVisitStatus, @MatchSupportStatus, @MatchConcern,
                            @BodyTemplate, @Description, @IsActive, @IsDefault, @SortOrder,
                            @Actor, SYSUTCDATETIME(), @Actor, SYSUTCDATETIME()
                        );
                        """;

                    var p = new DynamicParameters();
                    p.Add("Code", validated.Code, DbType.String, size: 64);
                    p.Add("Name", validated.Name, DbType.String, size: 120);
                    p.Add("Scope", validated.Scope, DbType.AnsiString, size: 30);
                    p.Add("MatchVisitStatus", validated.MatchVisitStatus, DbType.String, size: 60);
                    p.Add("MatchSupportStatus", validated.MatchSupportStatus, DbType.String, size: 60);
                    p.Add("MatchConcern", validated.MatchConcern, DbType.String, size: 120);
                    p.Add("BodyTemplate", validated.BodyTemplate, DbType.String, size: 1000);
                    p.Add("Description", validated.Description, DbType.String, size: 300);
                    p.Add("IsActive", validated.IsActive, DbType.Boolean);
                    p.Add("IsDefault", validated.IsDefault, DbType.Boolean);
                    p.Add("SortOrder", validated.SortOrder, DbType.Int32);
                    p.Add("Actor", actorIdentity, DbType.String, size: 150);

                    created = await conn.QuerySingleAsync<SmsTemplateDto>(
                        new CommandDefinition(insertSql, p, transaction: tx, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

                    await tx.CommitAsync(ct);
                }
                catch
                {
                    await tx.RollbackAsync(ct);
                    throw;
                }

                await outputCacheStore.EvictByTagAsync(SmsTemplatesCacheTag, ct);
                await WriteTemplateAuditAsync(ctx, "CREATE", created, null, ToTemplateAuditMap(created), auditWriter, actor, ct);

                return Results.Created($"/api/v2/sms/templates/{created.Id}", created);
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627)
            {
                return DuplicateTemplateCodeConflict(validated.Code ?? string.Empty);
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return SchemaNotReadyProblem();
            }
        })
        .WithSummary("Create an SMS template (v2)")
        .Produces<SmsTemplateDto>(StatusCodes.Status201Created)
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPut("/templates/{id:int}", async (
            HttpContext ctx,
            int id,
            [FromBody] UpsertSmsTemplateRequest request,
            SqlConnectionFactory db,
            IOutputCacheStore outputCacheStore,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            SmsService smsService,
            CancellationToken ct) =>
        {
            var access = await ValidateSmsAccessAsync(ctx, db, userCache, smsService.Options, requireActiveActor: true, ct);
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

                var existing = await conn.QuerySingleOrDefaultAsync<SmsTemplateDto>(
                    new CommandDefinition(
                        $"SELECT {SelectTemplateColumns} FROM dbo.SmsTemplates WHERE Id = @Id;",
                        new { Id = id },
                        commandTimeout: db.CommandTimeoutSeconds,
                        cancellationToken: ct));

                if (existing is null)
                {
                    return TemplateNotFound(id);
                }

                var effectiveCode = string.IsNullOrWhiteSpace(validated.Code) ? existing.Code : validated.Code;
                SmsTemplateDto updated;

                await using var tx = await conn.BeginTransactionAsync(ct);
                try
                {
                    if (validated.IsDefault)
                    {
                        await conn.ExecuteAsync(new CommandDefinition(
                            "UPDATE dbo.SmsTemplates SET IsDefault = 0 WHERE Scope = @Scope AND Id <> @Id AND IsDefault = 1;",
                            new { validated.Scope, Id = id },
                            transaction: tx,
                            commandTimeout: db.CommandTimeoutSeconds,
                            cancellationToken: ct));
                    }

                    const string updateSql = $"""
                        UPDATE dbo.SmsTemplates
                        SET
                            Code = @Code,
                            Name = @Name,
                            Scope = @Scope,
                            MatchVisitStatus = @MatchVisitStatus,
                            MatchSupportStatus = @MatchSupportStatus,
                            MatchConcern = @MatchConcern,
                            BodyTemplate = @BodyTemplate,
                            Description = @Description,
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
                    p.Add("MatchVisitStatus", validated.MatchVisitStatus, DbType.String, size: 60);
                    p.Add("MatchSupportStatus", validated.MatchSupportStatus, DbType.String, size: 60);
                    p.Add("MatchConcern", validated.MatchConcern, DbType.String, size: 120);
                    p.Add("BodyTemplate", validated.BodyTemplate, DbType.String, size: 1000);
                    p.Add("Description", validated.Description, DbType.String, size: 300);
                    p.Add("IsActive", validated.IsActive, DbType.Boolean);
                    p.Add("IsDefault", validated.IsDefault, DbType.Boolean);
                    p.Add("SortOrder", validated.SortOrder, DbType.Int32);
                    p.Add("Actor", actorIdentity, DbType.String, size: 150);

                    updated = await conn.QuerySingleAsync<SmsTemplateDto>(
                        new CommandDefinition(updateSql, p, transaction: tx, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

                    await tx.CommitAsync(ct);
                }
                catch
                {
                    await tx.RollbackAsync(ct);
                    throw;
                }

                await outputCacheStore.EvictByTagAsync(SmsTemplatesCacheTag, ct);
                await WriteTemplateAuditAsync(ctx, "UPDATE", updated, ToTemplateAuditMap(existing), ToTemplateAuditMap(updated), auditWriter, actor, ct);

                return Results.Ok(updated);
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627)
            {
                return DuplicateTemplateCodeConflict(validated.Code ?? string.Empty);
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return SchemaNotReadyProblem();
            }
        })
        .WithSummary("Update an SMS template (v2)")
        .Produces<SmsTemplateDto>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapDelete("/templates/{id:int}", async (
            HttpContext ctx,
            int id,
            SqlConnectionFactory db,
            IOutputCacheStore outputCacheStore,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            SmsService smsService,
            CancellationToken ct) =>
        {
            var access = await ValidateSmsAccessAsync(ctx, db, userCache, smsService.Options, requireActiveActor: true, ct);
            if (!access.Allowed)
            {
                return access.FailureResult!;
            }

            try
            {
                await using var conn = db.CreateWriteConnection();
                await conn.OpenAsync(ct);

                var existing = await conn.QuerySingleOrDefaultAsync<SmsTemplateDto>(
                    new CommandDefinition(
                        $"SELECT {SelectTemplateColumns} FROM dbo.SmsTemplates WHERE Id = @Id;",
                        new { Id = id },
                        commandTimeout: db.CommandTimeoutSeconds,
                        cancellationToken: ct));

                if (existing is null)
                {
                    return TemplateNotFound(id);
                }

                await conn.ExecuteAsync(new CommandDefinition(
                    "DELETE FROM dbo.SmsTemplates WHERE Id = @Id;",
                    new { Id = id },
                    commandTimeout: db.CommandTimeoutSeconds,
                    cancellationToken: ct));

                await outputCacheStore.EvictByTagAsync(SmsTemplatesCacheTag, ct);
                await WriteTemplateAuditAsync(ctx, "DELETE", existing, ToTemplateAuditMap(existing), null, auditWriter, access.Actor, ct);

                return Results.NoContent();
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return SchemaNotReadyProblem();
            }
        })
        .WithSummary("Delete an SMS template (v2)")
        .Produces(StatusCodes.Status204NoContent)
        .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/logs", async (
            HttpContext ctx,
            SqlConnectionFactory db,
            AuditUserCache userCache,
            SmsService smsService,
            [FromQuery] string? entityType,
            [FromQuery] string? entityId,
            [FromQuery] string? accountNumber,
            [FromQuery] string? recipientNumber,
            [FromQuery] string? status,
            [FromQuery] string? provider,
            [FromQuery] DateTime? fromDate,
            [FromQuery] DateTime? toDate,
            CancellationToken ct) =>
        {
            var access = await ValidateSmsAccessAsync(ctx, db, userCache, smsService.Options, requireActiveActor: false, ct);
            if (!access.Allowed)
            {
                return access.FailureResult!;
            }

            var paging = PaginationParams.FromQuery(ctx.Request.Query);
            var filter = new SqlFilterBuilder();

            if (!string.IsNullOrWhiteSpace(entityType))
            {
                filter.AddEquals("EntityType", "EntityType", entityType.Trim().ToUpperInvariant());
            }

            filter.AddEquals("EntityId", "EntityId", entityId);
            filter.AddEquals("AccountNumber", "AccountNumber", accountNumber);

            if (!string.IsNullOrWhiteSpace(recipientNumber))
            {
                if (SmsTextHelper.TryNormalizePhilippineMobile(recipientNumber, out var normRecip))
                {
                    filter.AddEquals("RecipientNumber", "RecipientNumber", normRecip);
                }
                else
                {
                    filter.AddLike("RecipientNumber", "RecipientNumber", recipientNumber);
                }
            }

            if (!string.IsNullOrWhiteSpace(status))
            {
                filter.AddEquals("Status", "Status", status.Trim().ToUpperInvariant());
            }

            filter.AddEquals("Provider", "Provider", provider);
            filter.AddDateRange("SentAtUtc", fromDate, toDate);
            filter.AddSearch(
                paging.Search,
                "RecipientNumber",
                "EffectiveRecipient",
                "RecipientName",
                "AccountNumber",
                "EntityId",
                "TemplateCode",
                "MessageBody",
                "SentByEmail");

            var orderBy = OrderByHelper.Resolve(
                paging.SortBy,
                paging.SortDir,
                LogSortAllowlist,
                "ORDER BY SentAtUtc DESC, Id DESC",
                "Id");

            try
            {
                return await ReadQueryExecutor.ExecuteListAsync<SmsLogDto>(
                    ctx,
                    db,
                    SelectLogColumns,
                    "dbo.SmsLogs",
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
        .WithSummary("Query paged outbound SMS history logs (v2)")
        .Produces<PagedResult<SmsLogDto>>(StatusCodes.Status200OK);

        group.MapPost("/send", async (
            HttpContext ctx,
            [FromBody] SendSmsRequest request,
            SqlConnectionFactory db,
            AuditWriter auditWriter,
            AuditUserCache userCache,
            SmsService smsService,
            CancellationToken ct) =>
        {
            var access = await ValidateSmsAccessAsync(ctx, db, userCache, smsService.Options, requireActiveActor: true, ct);
            if (!access.Allowed)
            {
                return access.FailureResult!;
            }

            var options = smsService.Options;
            var maxMessageLength = Math.Clamp(options.MaxMessageLength, 160, 1600);
            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);

            var entityType = string.IsNullOrWhiteSpace(request.EntityType)
                ? "GENERAL"
                : request.EntityType.Trim().ToUpperInvariant();
            if (!AllowedScopes.Contains(entityType))
            {
                errors["entityType"] = ["EntityType must be SERVICE_ORDER, SUBSCRIBER, or GENERAL."];
            }

            var rawMessage = (request.Message ?? string.Empty).Trim();
            var templateCode = SmsTextHelper.Truncate(request.TemplateCode, 64);

            if (!SmsTextHelper.TryExtractTemplateParameters(request.Parameters, out var normalizedParams, out var paramErrors))
            {
                foreach (var (k, v) in paramErrors)
                {
                    errors[k] = v;
                }
            }

            if (string.IsNullOrEmpty(rawMessage) && string.IsNullOrEmpty(templateCode))
            {
                errors["message"] = ["Either 'message' or 'templateCode' is required."];
            }

            var candidateNumbers = new List<string>();
            if (request.Recipients is { Count: > 0 })
            {
                candidateNumbers.AddRange(request.Recipients);
            }

            if (!string.IsNullOrWhiteSpace(request.RecipientNumber))
            {
                candidateNumbers.Add(request.RecipientNumber);
            }

            var normalizedRecipients = new List<string>();
            var seenRecipients = new HashSet<string>(StringComparer.Ordinal);
            var invalidInputs = new List<string>();

            foreach (var raw in candidateNumbers)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                if (SmsTextHelper.TryNormalizePhilippineMobile(raw, out var norm))
                {
                    if (seenRecipients.Add(norm))
                    {
                        normalizedRecipients.Add(norm);
                    }
                }
                else
                {
                    invalidInputs.Add(raw.Trim());
                }
            }

            if (invalidInputs.Count > 0)
            {
                errors["recipientNumber"] = [$"Invalid Philippine mobile number(s): {string.Join(", ", invalidInputs)}. Expected 09XXXXXXXXX or +639XXXXXXXXX."];
            }
            else if (normalizedRecipients.Count == 0)
            {
                errors["recipientNumber"] = ["At least one valid Philippine mobile number is required."];
            }
            else if (normalizedRecipients.Count > MaxRecipientsPerRequest)
            {
                errors["recipients"] = [$"A single request can target at most {MaxRecipientsPerRequest} recipients."];
            }

            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            var recipientTargets = new List<(string Original09, string Effective09)>(normalizedRecipients.Count);
            foreach (var norm in normalizedRecipients)
            {
                if (!smsService.TryResolveEffectiveRecipient(norm, out var effective09, out var redirectErr))
                {
                    return Results.Problem(
                        statusCode: StatusCodes.Status500InternalServerError,
                        title: "Invalid SMS redirect configuration",
                        detail: redirectErr);
                }

                recipientTargets.Add((norm, effective09));
            }

            var entityId = SmsTextHelper.Truncate(request.EntityId, 64);
            var accountNumber = SmsTextHelper.Truncate(request.AccountNumber, 64);
            var recipientName = SmsTextHelper.Truncate(request.RecipientName, 200);
            var actor = access.Actor;
            var sentByEmail = AuditWriter.Truncate(actor.ActorEmail ?? actor.ActorName, 150);
            var sentByName = AuditWriter.Truncate(actor.ActorName, 150);
            var source = access.AuthenticatedViaApiKey &&
                         !IsAdminPortalRequest(ctx) &&
                         string.IsNullOrWhiteSpace(HeaderVal(ctx.Request.Headers, "X-App-Source"))
                ? "EXTERNAL_API"
                : AuditRequestContext.ResolveSource(ctx);
            var clientIp = AuditRequestContext.ResolveClientIp(ctx);

            try
            {
                await using var conn = db.CreateWriteConnection();
                await conn.OpenAsync(ct);

                if (string.IsNullOrEmpty(rawMessage) || normalizedParams.Count > 0)
                {
                    var effectiveParams = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["hotline"] = SmsTextHelper.DefaultHotline
                    };

                    if (!string.IsNullOrWhiteSpace(recipientName))
                    {
                        effectiveParams["fullName"] = recipientName;
                    }

                    if (!string.IsNullOrWhiteSpace(accountNumber))
                    {
                        effectiveParams["accountNumber"] = accountNumber;
                    }

                    if (entityType == "SERVICE_ORDER" && !string.IsNullOrWhiteSpace(entityId))
                    {
                        effectiveParams["serviceOrderId"] = entityId;
                    }

                    foreach (var (k, v) in normalizedParams)
                    {
                        effectiveParams[k] = v;
                    }

                    if (string.IsNullOrEmpty(rawMessage) && !string.IsNullOrEmpty(templateCode))
                    {
                        var tpl = await conn.QuerySingleOrDefaultAsync<TemplateLookupRow>(new CommandDefinition(
                            "SELECT TOP 1 Code, BodyTemplate, IsActive FROM dbo.SmsTemplates WHERE Code = @Code;",
                            new { Code = templateCode.ToUpperInvariant() },
                            commandTimeout: db.CommandTimeoutSeconds,
                            cancellationToken: ct));

                        if (tpl is null)
                        {
                            return Results.ValidationProblem(new Dictionary<string, string[]>
                            {
                                ["templateCode"] = [$"SMS template '{templateCode}' was not found."]
                            });
                        }

                        if (!tpl.IsActive)
                        {
                            return Results.ValidationProblem(new Dictionary<string, string[]>
                            {
                                ["templateCode"] = [$"SMS template '{tpl.Code}' is inactive."]
                            });
                        }

                        var render = SmsTextHelper.RenderTemplate(tpl.BodyTemplate, effectiveParams, collapseInlineSpaces: true);
                        if (render.MissingPlaceholders.Count > 0)
                        {
                            return Results.ValidationProblem(new Dictionary<string, string[]>
                            {
                                ["parameters"] = [$"Missing required template parameter(s) for '{tpl.Code}': {string.Join(", ", render.MissingPlaceholders)}."]
                            });
                        }

                        rawMessage = render.RenderedText;
                        templateCode = tpl.Code;
                    }
                    else if (!string.IsNullOrEmpty(rawMessage) && normalizedParams.Count > 0)
                    {
                        var render = SmsTextHelper.RenderTemplate(rawMessage, effectiveParams, collapseInlineSpaces: false);
                        if (render.MissingPlaceholders.Count > 0)
                        {
                            return Results.ValidationProblem(new Dictionary<string, string[]>
                            {
                                ["parameters"] = [$"Missing required message parameter(s): {string.Join(", ", render.MissingPlaceholders)}."]
                            });
                        }

                        rawMessage = render.RenderedText;
                    }
                }

                if (string.IsNullOrWhiteSpace(rawMessage))
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["message"] = ["Rendered SMS message text cannot be empty."]
                    });
                }

                if (rawMessage.Length > maxMessageLength)
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["message"] = [$"SMS message must not exceed {maxMessageLength} characters (got {rawMessage.Length})."]
                    });
                }

                var finalMessage = smsService.BuildFinalMessage(rawMessage);
                if (finalMessage.Length > 1600)
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["message"] = ["Final SMS message (including server prefix) exceeds 1600 characters."]
                    });
                }

                var segments = SmsTextHelper.AnalyzeSegments(finalMessage);
                var provider = smsService.ResolveProviderName();
                var requestDryRun = request.DryRun == true;
                var isDryRun = smsService.IsEffectiveDryRun(provider) || requestDryRun;

                // Guardrails apply to live carrier traffic (dry-run remains unrestricted for staging verification)
                if (!isDryRun && options.Enabled)
                {
                    if (options.DailyGlobalLimit > 0)
                    {
                        var manilaTodayStartUtc = DateTime.UtcNow.AddHours(8).Date.AddHours(-8);
                        var todayCount = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                            """
                            SELECT COUNT(*)
                            FROM dbo.SmsLogs
                            WHERE SentAtUtc >= @TodayStartUtc
                              AND Status IN ('QUEUED', 'SENT', 'DELIVERED');
                            """,
                            new { TodayStartUtc = manilaTodayStartUtc },
                            commandTimeout: db.CommandTimeoutSeconds,
                            cancellationToken: ct));

                        if (todayCount + recipientTargets.Count > options.DailyGlobalLimit)
                        {
                            return Results.Problem(
                                statusCode: StatusCodes.Status429TooManyRequests,
                                title: "Daily SMS limit reached",
                                detail: $"Daily live SMS cap ({options.DailyGlobalLimit}) has been reached ({todayCount} sent today).");
                        }
                    }

                    foreach (var (original09, _) in recipientTargets)
                    {
                        if (options.PerRecipientHourlyLimit > 0)
                        {
                            var hourAgoUtc = DateTime.UtcNow.AddHours(-1);
                            var hourlyCount = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                                """
                                SELECT COUNT(*)
                                FROM dbo.SmsLogs
                                WHERE RecipientNumber = @RecipientNumber
                                  AND SentAtUtc >= @HourAgoUtc
                                  AND Status IN ('QUEUED', 'SENT', 'DELIVERED');
                                """,
                                new { RecipientNumber = original09, HourAgoUtc = hourAgoUtc },
                                commandTimeout: db.CommandTimeoutSeconds,
                                cancellationToken: ct));

                            if (hourlyCount >= options.PerRecipientHourlyLimit)
                            {
                                return Results.Problem(
                                    statusCode: StatusCodes.Status429TooManyRequests,
                                    title: "Per-recipient SMS rate limit reached",
                                    detail: $"Recipient {original09} has already received {hourlyCount} SMS message(s) in the last hour.");
                            }
                        }

                        if (!request.AllowDuplicate && options.DuplicateCooldownSeconds > 0)
                        {
                            var cooldownCutoffUtc = DateTime.UtcNow.AddSeconds(-options.DuplicateCooldownSeconds);
                            var hasRecentDuplicate = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                                """
                                SELECT CASE WHEN EXISTS (
                                    SELECT 1
                                    FROM dbo.SmsLogs
                                    WHERE RecipientNumber = @RecipientNumber
                                      AND MessageBody = @MessageBody
                                      AND SentAtUtc >= @CooldownCutoffUtc
                                      AND Status IN ('QUEUED', 'SENT', 'DELIVERED')
                                ) THEN 1 ELSE 0 END;
                                """,
                                new
                                {
                                    RecipientNumber = original09,
                                    MessageBody = finalMessage,
                                    CooldownCutoffUtc = cooldownCutoffUtc
                                },
                                commandTimeout: db.CommandTimeoutSeconds,
                                cancellationToken: ct));

                            if (hasRecentDuplicate == 1)
                            {
                                return Results.Problem(
                                    statusCode: StatusCodes.Status409Conflict,
                                    title: "Duplicate SMS prevented",
                                    detail: $"An identical SMS was already sent to {original09} within the last {options.DuplicateCooldownSeconds} seconds. Enable 'Allow duplicate resend' if intentional.");
                            }
                        }
                    }
                }

                var results = new List<SendSmsRecipientResult>(recipientTargets.Count);
                foreach (var (original09, effective09) in recipientTargets)
                {
                    var sendRes = await smsService.SendSingleAsync(effective09, finalMessage, ct, forceDryRun: requestDryRun);
                    var warning = sendRes.Warning;
                    if (!string.Equals(original09, effective09, StringComparison.Ordinal))
                    {
                        var redirectNotice = $"Redirected from {original09} to {effective09} via Sms:RedirectAllTo.";
                        warning = string.IsNullOrWhiteSpace(warning) ? redirectNotice : $"{warning} {redirectNotice}";
                    }

                    var logId = await InsertSmsLogAsync(
                        conn,
                        db.CommandTimeoutSeconds,
                        entityType,
                        entityId,
                        accountNumber,
                        recipientName,
                        original09,
                        effective09,
                        templateCode,
                        finalMessage,
                        segments,
                        sendRes,
                        sentByEmail,
                        sentByName,
                        source,
                        clientIp,
                        ct);

                    results.Add(new SendSmsRecipientResult(
                        LogId: logId,
                        RecipientNumber: original09,
                        EffectiveRecipient: effective09,
                        Sent: sendRes.Success,
                        DryRun: sendRes.IsDryRun,
                        Status: sendRes.Status,
                        Provider: sendRes.Provider,
                        ProviderMessageId: sendRes.ProviderMessageId,
                        SegmentCount: Math.Max(1, segments.SegmentCount),
                        Error: sendRes.Error,
                        Warning: warning));
                }

                var sentCount = results.Count(r => r.Sent);
                var failedCount = results.Count - sentCount;
                var senderUsed = results.FirstOrDefault()?.Provider is { Length: > 0 }
                    ? smsService.ResolveSenderName(provider)
                    : smsService.ResolveSenderName(provider);

                var headerStatus = isDryRun && sentCount > 0
                    ? "dry-run"
                    : sentCount == results.Count
                        ? "sent"
                        : sentCount > 0
                            ? "partial"
                            : "failed";
                ctx.Response.Headers["X-Sms-Notification"] = headerStatus;

                var primaryLogId = results.FirstOrDefault()?.LogId?.ToString(CultureInfo.InvariantCulture) ?? "0";
                var auditSnapshot = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["EntityType"] = entityType,
                    ["EntityId"] = entityId,
                    ["AccountNumber"] = accountNumber,
                    ["TemplateCode"] = templateCode,
                    ["Recipients"] = string.Join(", ", results.Select(r => r.RecipientNumber)),
                    ["Provider"] = provider,
                    ["DryRun"] = isDryRun,
                    ["SentCount"] = sentCount,
                    ["FailedCount"] = failedCount,
                    ["SegmentCount"] = Math.Max(1, segments.SegmentCount),
                    ["Status"] = headerStatus
                };
                var diff = AuditWriter.BuildChangesJson(null, auditSnapshot, "CREATE");
                await auditWriter.WriteDirectAsync(new AuditLogInsert(
                    EntityName: "SmsLog",
                    RecordId: primaryLogId,
                    RecordKey: accountNumber ?? entityId ?? results.FirstOrDefault()?.RecipientNumber,
                    SecondaryKey: entityId,
                    Action: "CREATE",
                    ChangedFields: diff.ChangedFieldsCsv,
                    ChangesJson: diff.ChangesJson,
                    ActorId: actor.ActorId,
                    ActorEmail: actor.ActorEmail,
                    ActorName: actor.ActorName,
                    Source: source,
                    IpAddress: clientIp,
                    UserAgent: AuditRequestContext.ResolveUserAgent(ctx),
                    OccurredAtUtc: DateTime.UtcNow,
                    CaptureMethod: "API_V2"), ct);

                return Results.Ok(new SendSmsResponse(
                    AttemptedCount: results.Count,
                    SentCount: sentCount,
                    FailedCount: failedCount,
                    DryRun: isDryRun,
                    Provider: provider,
                    SenderName: senderUsed,
                    Results: results,
                    RenderedMessage: finalMessage,
                    Encoding: segments.Encoding,
                    CharacterCount: segments.CharacterCount,
                    SegmentCount: Math.Max(1, segments.SegmentCount)));
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return SchemaNotReadyProblem();
            }
        })
        .WithSummary("Send an SMS message (plain text, parameterized {{placeholders}}, or stored templateCode) and persist audit logs (v2)")
        .WithDescription("Supports Admin Portal users (X-Actor-Email / X-Actor-Id) and reusable service-to-service API key auth (X-Sms-Api-Key or Authorization: Bearer <key>). Optional fields: parameters for {{placeholder}} rendering, templateCode for stored templates in dbo.SmsTemplates, and dryRun=true to test safely without calling the carrier. Up to 10 recipients per request.")
        .Produces<SendSmsResponse>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);

        group.MapPost("/webhooks/m360", async (
            HttpContext ctx,
            SqlConnectionFactory db,
            SmsService smsService,
            CancellationToken ct) =>
        {
            var secret = smsService.Options.M360WebhookSecret;
            if (!string.IsNullOrWhiteSpace(secret))
            {
                var suppliedSecret = ctx.Request.Headers.TryGetValue("X-Webhook-Secret", out var hdr)
                    ? hdr.ToString().Trim()
                    : ctx.Request.Query.TryGetValue("secret", out var qry)
                        ? qry.ToString().Trim()
                        : string.Empty;

                if (!FixedTimeStringEquals(suppliedSecret, secret.Trim()))
                {
                    return Results.Problem(
                        statusCode: StatusCodes.Status401Unauthorized,
                        title: "Invalid webhook secret");
                }
            }

            M360DlrPayload? bodyPayload = null;
            if (ctx.Request.ContentLength is > 0 ||
                ctx.Request.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
            {
                try
                {
                    bodyPayload = await JsonSerializer.DeserializeAsync<M360DlrPayload>(
                        ctx.Request.Body,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true },
                        ct);
                }
                catch
                {
                    bodyPayload = null;
                }
            }

            var transId = FirstNonEmpty(
                bodyPayload?.TransId,
                bodyPayload?.TransIdCamel,
                bodyPayload?.MessageId,
                QueryStringVal(ctx.Request.Query, "transid"),
                QueryStringVal(ctx.Request.Query, "transId"),
                QueryStringVal(ctx.Request.Query, "message_id"));

            var rawStatus = FirstNonEmpty(
                bodyPayload?.Status,
                bodyPayload?.DlrStatus,
                QueryStringVal(ctx.Request.Query, "status"),
                QueryStringVal(ctx.Request.Query, "dlr_status"));

            int? statusCode = bodyPayload?.StatusCode;
            if (!statusCode.HasValue &&
                int.TryParse(QueryStringVal(ctx.Request.Query, "status_code"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedQueryCode))
            {
                statusCode = parsedQueryCode;
            }

            var mappedStatus = SmsService.MapM360DlrStatus(statusCode, rawStatus);
            if (string.IsNullOrWhiteSpace(transId) || string.IsNullOrWhiteSpace(mappedStatus))
            {
                return Results.Ok(new { updated = false, ignored = true });
            }

            try
            {
                await using var conn = db.CreateWriteConnection();
                await conn.OpenAsync(ct);

                var rowsUpdated = await conn.ExecuteAsync(new CommandDefinition(
                    """
                    UPDATE dbo.SmsLogs
                    SET
                        Status = @Status,
                        DeliveryUpdatedAtUtc = SYSUTCDATETIME()
                    WHERE Provider = 'M360'
                      AND ProviderMessageId = @TransId;
                    """,
                    new { Status = mappedStatus, TransId = transId.Trim() },
                    commandTimeout: db.CommandTimeoutSeconds,
                    cancellationToken: ct));

                return Results.Ok(new { updated = rowsUpdated > 0, rowsUpdated, status = mappedStatus });
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return SchemaNotReadyProblem();
            }
        })
        .WithSummary("Receive M360 delivery receipt (DLR) webhooks (v2)")
        .Produces(StatusCodes.Status200OK);
    }

    internal sealed record SmsAccessCheck(bool Allowed, ResolvedAuditActor Actor, IResult? FailureResult, bool AuthenticatedViaApiKey = false);

    internal static bool TryExtractSmsApiKey(IHeaderDictionary headers, out string apiKey)
    {
        if (headers.TryGetValue("X-Sms-Api-Key", out var keyVal))
        {
            var trimmed = keyVal.ToString().Trim();
            if (!string.IsNullOrEmpty(trimmed))
            {
                apiKey = trimmed;
                return true;
            }
        }

        if (headers.TryGetValue("Authorization", out var authVal))
        {
            var authStr = authVal.ToString().Trim();
            if (authStr.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                var token = authStr["Bearer ".Length..].Trim();
                if (!string.IsNullOrEmpty(token))
                {
                    apiKey = token;
                    return true;
                }
            }
        }

        apiKey = string.Empty;
        return false;
    }

    internal static bool IsAdminPortalRequest(HttpContext ctx)
    {
        var appSource = HeaderVal(ctx.Request.Headers, "X-App-Source");
        if (string.Equals(appSource, "ADMIN_PORTAL", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var origin = ctx.Request.Headers.Origin.ToString();
        return origin.Contains("admin", StringComparison.OrdinalIgnoreCase);
    }

    internal static ResolvedAuditActor BuildServiceCallerActor(string? clientName, string? rawActor)
    {
        static string? CleanSingleLine(string? value, int maxLen)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            var cleaned = new string(value.Where(c => c is not '\r' and not '\n').ToArray()).Trim();
            return AuditWriter.Truncate(cleaned, maxLen);
        }

        var client = CleanSingleLine(clientName, 100);
        var actorVal = CleanSingleLine(rawActor, 150);

        var actorEmail = !string.IsNullOrWhiteSpace(actorVal)
            ? actorVal
            : (!string.IsNullOrWhiteSpace(client) ? AuditWriter.Truncate($"service:{client}", 150) : "api-key@system");

        var actorName = !string.IsNullOrWhiteSpace(client)
            ? client
            : (!string.IsNullOrWhiteSpace(actorVal) ? actorVal : "API Key Client");

        return new ResolvedAuditActor(null, actorEmail, actorName);
    }

    internal static bool RequiresPreCacheApiKeyCheck(HttpRequest request)
    {
        if (HttpMethods.IsOptions(request.Method))
        {
            return false;
        }

        if (!request.Path.StartsWithSegments("/api/v2/sms", StringComparison.OrdinalIgnoreCase, out var remaining))
        {
            return false;
        }

        return !remaining.StartsWithSegments("/webhooks", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsValidApiKeyIfConfigured(IHeaderDictionary headers, SmsOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.InternalApiKey))
        {
            return true;
        }

        return TryExtractSmsApiKey(headers, out var suppliedKey) &&
               FixedTimeStringEquals(suppliedKey, options.InternalApiKey.Trim());
    }

    internal static async Task<SmsAccessCheck> ValidateSmsAccessAsync(
        HttpContext ctx,
        SqlConnectionFactory db,
        AuditUserCache userCache,
        SmsOptions options,
        bool requireActiveActor,
        CancellationToken ct)
    {
        var hasConfiguredApiKey = !string.IsNullOrWhiteSpace(options.InternalApiKey);
        var authenticatedViaApiKey = false;

        if (hasConfiguredApiKey)
        {
            if (!IsValidApiKeyIfConfigured(ctx.Request.Headers, options))
            {
                return new SmsAccessCheck(
                    Allowed: false,
                    Actor: new ResolvedAuditActor(null, null, null),
                    FailureResult: Results.Problem(
                        statusCode: StatusCodes.Status401Unauthorized,
                        title: "Unauthorized SMS gateway request",
                        detail: "Missing or invalid SMS API key. Provide X-Sms-Api-Key or Authorization: Bearer <key>."));
            }

            authenticatedViaApiKey = true;
        }

        var actor = await AuditRequestContext.ResolveActorAsync(ctx, null, userCache, ct);
        var clientName = FirstNonEmpty(
            HeaderVal(ctx.Request.Headers, "X-Client-Name"),
            HeaderVal(ctx.Request.Headers, "X-Service-Name"));
        var rawActor = FirstNonEmpty(
            HeaderVal(ctx.Request.Headers, "X-Actor-Email"),
            HeaderVal(ctx.Request.Headers, "X-User-Email"),
            HeaderVal(ctx.Request.Headers, "X-Actor-Id"));

        if (!requireActiveActor || !options.RequireActiveActor)
        {
            if (authenticatedViaApiKey &&
                string.IsNullOrWhiteSpace(actor.ActorEmail) &&
                string.IsNullOrWhiteSpace(actor.ActorName))
            {
                return new SmsAccessCheck(
                    true,
                    BuildServiceCallerActor(clientName, rawActor),
                    null,
                    AuthenticatedViaApiKey: true);
            }

            return new SmsAccessCheck(true, actor, null, AuthenticatedViaApiKey: authenticatedViaApiKey);
        }

        if (authenticatedViaApiKey && !IsAdminPortalRequest(ctx))
        {
            ResolvedAuditActor resolvedServiceActor;
            if (actor.ActorId is not null)
            {
                var safeClientName = !string.IsNullOrWhiteSpace(clientName)
                    ? AuditWriter.Truncate(new string(clientName.Where(c => c is not '\r' and not '\n').ToArray()).Trim(), 100)
                    : null;
                resolvedServiceActor = string.IsNullOrWhiteSpace(actor.ActorName) && !string.IsNullOrWhiteSpace(safeClientName)
                    ? actor with { ActorName = safeClientName }
                    : actor;
            }
            else
            {
                resolvedServiceActor = BuildServiceCallerActor(clientName, rawActor);
            }

            return new SmsAccessCheck(true, resolvedServiceActor, null, AuthenticatedViaApiKey: true);
        }

        if (string.IsNullOrWhiteSpace(rawActor))
        {
            var missingDetail = !hasConfiguredApiKey
                ? "Missing X-Actor-Email or X-Actor-Id header for SMS operation. For service-to-service API key calls without a SwitchFiber user, configure Sms:InternalApiKey and send X-Sms-Api-Key."
                : "Missing X-Actor-Email or X-Actor-Id header for SMS operation.";

            return new SmsAccessCheck(
                Allowed: false,
                Actor: actor,
                FailureResult: Results.Problem(
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "Active admin user required",
                    detail: missingDetail),
                AuthenticatedViaApiKey: authenticatedViaApiKey);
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
            return new SmsAccessCheck(
                Allowed: false,
                Actor: actor,
                FailureResult: Results.Problem(
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "Active admin user required",
                    detail: $"User '{rawActor}' is not an active SwitchFiber user."),
                AuthenticatedViaApiKey: authenticatedViaApiKey);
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

        return new SmsAccessCheck(true, verifiedActor, null, AuthenticatedViaApiKey: authenticatedViaApiKey);
    }

    private sealed record ValidatedTemplateInput(
        Dictionary<string, string[]> Errors,
        string? Code,
        string Name,
        string Scope,
        string? MatchVisitStatus,
        string? MatchSupportStatus,
        string? MatchConcern,
        string BodyTemplate,
        string? Description,
        bool IsActive,
        bool IsDefault,
        int SortOrder);

    private static ValidatedTemplateInput ValidateTemplateRequest(UpsertSmsTemplateRequest request, bool requireCode)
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

        var scope = string.IsNullOrWhiteSpace(request.Scope) ? "SERVICE_ORDER" : request.Scope.Trim().ToUpperInvariant();
        if (!AllowedScopes.Contains(scope))
        {
            errors["scope"] = ["Scope must be SERVICE_ORDER, SUBSCRIBER, or GENERAL."];
        }

        var body = (request.BodyTemplate ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(body))
        {
            errors["bodyTemplate"] = ["Message template text is required."];
        }
        else if (body.Length > 1000)
        {
            errors["bodyTemplate"] = ["Message template text must not exceed 1000 characters."];
        }

        var matchVisit = TrimMax(request.MatchVisitStatus, 60, "matchVisitStatus", "Visit status filter", errors);
        var matchSupport = TrimMax(request.MatchSupportStatus, 60, "matchSupportStatus", "Support status filter", errors);
        var matchConcern = TrimMax(request.MatchConcern, 120, "matchConcern", "Concern filter", errors);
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
            MatchVisitStatus: matchVisit,
            MatchSupportStatus: matchSupport,
            MatchConcern: matchConcern,
            BodyTemplate: body,
            Description: description,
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
        SmsTemplateDto template,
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
            EntityName: "SmsTemplate",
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

    private static Dictionary<string, object?> ToTemplateAuditMap(SmsTemplateDto dto) =>
        new(StringComparer.Ordinal)
        {
            ["Id"] = dto.Id,
            ["Code"] = dto.Code,
            ["Name"] = dto.Name,
            ["Scope"] = dto.Scope,
            ["MatchVisitStatus"] = dto.MatchVisitStatus,
            ["MatchSupportStatus"] = dto.MatchSupportStatus,
            ["MatchConcern"] = dto.MatchConcern,
            ["BodyTemplate"] = dto.BodyTemplate,
            ["Description"] = dto.Description,
            ["IsActive"] = dto.IsActive,
            ["IsDefault"] = dto.IsDefault,
            ["SortOrder"] = dto.SortOrder
        };

    internal static async Task<long?> InsertSmsLogAsync(
        SqlConnection conn,
        int commandTimeoutSeconds,
        string entityType,
        string? entityId,
        string? accountNumber,
        string? recipientName,
        string recipient09,
        string effective09,
        string? templateCode,
        string finalMessage,
        SmsSegmentAnalysis segments,
        SmsProviderSendResult sendRes,
        string? sentByEmail,
        string? sentByName,
        string source,
        string? clientIp,
        CancellationToken ct)
    {
        const string insertLogSql = """
            INSERT INTO dbo.SmsLogs (
                EntityType, EntityId, AccountNumber, RecipientName, RecipientNumber,
                EffectiveRecipient, TemplateCode, MessageBody, Encoding, CharacterCount,
                SegmentCount, Provider, SenderName, ProviderMessageId, Status,
                ErrorMessage, ProviderResponseJson, SentByEmail, SentByName, [Source],
                ClientIp, SentAtUtc
            )
            OUTPUT INSERTED.Id
            VALUES (
                @EntityType, @EntityId, @AccountNumber, @RecipientName, @RecipientNumber,
                @EffectiveRecipient, @TemplateCode, @MessageBody, @Encoding, @CharacterCount,
                @SegmentCount, @Provider, @SenderName, @ProviderMessageId, @Status,
                @ErrorMessage, @ProviderResponseJson, @SentByEmail, @SentByName, @Source,
                @ClientIp, SYSUTCDATETIME()
            );
            """;

        var lp = new DynamicParameters();
        lp.Add("EntityType", entityType, DbType.AnsiString, size: 30);
        lp.Add("EntityId", entityId, DbType.String, size: 64);
        lp.Add("AccountNumber", accountNumber, DbType.String, size: 64);
        lp.Add("RecipientName", recipientName, DbType.String, size: 200);
        lp.Add("RecipientNumber", recipient09, DbType.AnsiString, size: 20);
        lp.Add("EffectiveRecipient", effective09, DbType.AnsiString, size: 20);
        lp.Add("TemplateCode", templateCode, DbType.String, size: 64);
        lp.Add("MessageBody", SmsTextHelper.Truncate(finalMessage, 1600) ?? finalMessage, DbType.String, size: 1600);
        lp.Add("Encoding", segments.Encoding, DbType.AnsiString, size: 16);
        lp.Add("CharacterCount", segments.CharacterCount, DbType.Int32);
        lp.Add("SegmentCount", Math.Max(1, segments.SegmentCount), DbType.Int32);
        lp.Add("Provider", sendRes.Provider, DbType.AnsiString, size: 30);
        lp.Add("SenderName", SmsTextHelper.Truncate(sendRes.SenderName, 32), DbType.String, size: 32);
        lp.Add("ProviderMessageId", SmsTextHelper.Truncate(sendRes.ProviderMessageId, 120), DbType.String, size: 120);
        lp.Add("Status", sendRes.Status, DbType.AnsiString, size: 30);
        lp.Add("ErrorMessage", SmsTextHelper.Truncate(sendRes.Error, 500), DbType.String, size: 500);
        lp.Add("ProviderResponseJson", SmsTextHelper.Truncate(sendRes.RawResponseJson, 2000), DbType.String, size: 2000);
        lp.Add("SentByEmail", sentByEmail, DbType.String, size: 150);
        lp.Add("SentByName", sentByName, DbType.String, size: 150);
        lp.Add("Source", source, DbType.AnsiString, size: 40);
        lp.Add("ClientIp", clientIp, DbType.AnsiString, size: 45);

        return await conn.QuerySingleAsync<long>(
            new CommandDefinition(insertLogSql, lp, commandTimeout: commandTimeoutSeconds, cancellationToken: ct));
    }

    private static IResult SchemaNotReadyProblem() => Results.Problem(
        statusCode: StatusCodes.Status503ServiceUnavailable,
        title: "SMS database schema not initialized",
        detail: "Apply Sql/008_sms_messaging.sql to create dbo.SmsTemplates and dbo.SmsLogs.");

    private static IResult TemplateNotFound(int id) => Results.Problem(
        statusCode: StatusCodes.Status404NotFound,
        title: "SMS template not found",
        detail: $"SMS template ID {id} was not found.");

    private static IResult DuplicateTemplateCodeConflict(string code) => Results.Problem(
        statusCode: StatusCodes.Status409Conflict,
        title: "Duplicate template code",
        detail: $"An SMS template with code '{code}' already exists.");

    private static bool FixedTimeStringEquals(string left, string right)
    {
        var leftHash = SHA256.HashData(Encoding.UTF8.GetBytes(left));
        var rightHash = SHA256.HashData(Encoding.UTF8.GetBytes(right));
        return CryptographicOperations.FixedTimeEquals(leftHash, rightHash);
    }

    private static string? HeaderVal(IHeaderDictionary headers, string key) =>
        headers.TryGetValue(key, out var val) ? (string.IsNullOrWhiteSpace(val.ToString()) ? null : val.ToString().Trim()) : null;

    private static string? QueryStringVal(IQueryCollection query, string key) =>
        query.TryGetValue(key, out var val) ? (string.IsNullOrWhiteSpace(val.ToString()) ? null : val.ToString().Trim()) : null;

    private static string? FirstNonEmpty(params string?[] candidates) =>
        candidates.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));

    private sealed class TemplateLookupRow
    {
        public string Code { get; set; } = string.Empty;
        public string BodyTemplate { get; set; } = string.Empty;
        public bool IsActive { get; set; }
    }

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
