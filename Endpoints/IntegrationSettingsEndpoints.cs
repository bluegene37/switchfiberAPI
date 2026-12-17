using System.Diagnostics;
using System.Net.Mail;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using SwitchReadApi.Audit;
using SwitchReadApi.Common;
using SwitchReadApi.Data;
using SwitchReadApi.Models;
using SwitchReadApi.Services;

namespace SwitchReadApi.Endpoints;

public static class IntegrationSettingsEndpoints
{
    public static void MapIntegrationSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v2/settings").WithTags("Settings v2");

        group.MapPost("/auth/unlock", async (
            HttpContext ctx,
            [FromBody] SettingsUnlockRequest request,
            SettingsAdminAuthService authService,
            CancellationToken ct) =>
        {
            var outcome = await authService.UnlockAsync(ctx, request.Identifier, request.Password, ct);
            return outcome.Succeeded
                ? Results.Ok(outcome.Response)
                : outcome.FailureResult!;
        })
        .WithSummary("Verify Super Admin / Admin password and open a short-lived settings unlock session (v2)")
        .Produces<SettingsUnlockResponse>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status429TooManyRequests)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/auth/lock", async (
            HttpContext ctx,
            SettingsAdminAuthService authService,
            CancellationToken ct) =>
        {
            var auth = await authService.ValidateTokenAsync(ctx, ct);
            if (!auth.Valid)
            {
                return auth.FailureResult!;
            }

            authService.RevokeToken(auth.Actor!.Jti, auth.Actor.ExpiresAtUtc);
            return Results.Ok(new { locked = true });
        })
        .WithSummary("Immediately revoke the active settings unlock session token (v2)")
        .Produces(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status401Unauthorized);

        group.MapGet("/communications", async (
            HttpContext ctx,
            SettingsAdminAuthService authService,
            IntegrationConfigStore configStore,
            CancellationToken ct) =>
        {
            var auth = await authService.ValidateTokenAsync(ctx, ct);
            if (!auth.Valid)
            {
                return auth.FailureResult!;
            }

            var snapshot = await configStore.RefreshAsync(ct);
            return Results.Ok(configStore.BuildResponse(auth.Actor!, snapshot));
        })
        .WithSummary("Get environment-scoped Email and SMS settings, masked secret states, and provider health (v2)")
        .Produces<CommunicationSettingsResponse>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapPut("/communications", async (
            HttpContext ctx,
            [FromBody] UpdateCommunicationSettingsRequest request,
            SettingsAdminAuthService authService,
            IntegrationConfigStore configStore,
            SmsService smsService,
            CancellationToken ct) =>
        {
            var auth = await authService.ValidateTokenAsync(ctx, ct);
            if (!auth.Valid)
            {
                return auth.FailureResult!;
            }

            var source = AuditRequestContext.ResolveSource(ctx);
            var clientIp = AuditRequestContext.ResolveClientIp(ctx);
            var outcome = await configStore.SaveCommunicationsAsync(request, auth.Actor!, source, clientIp, ct);
            if (!outcome.Succeeded)
            {
                return outcome.FailureResult!;
            }

            if (request.Sms is not null)
            {
                smsService.InvalidateBalanceCache();
            }

            return Results.Ok(outcome.Response);
        })
        .WithSummary("Save Email and/or SMS settings and encrypted secrets for the current environment (v2)")
        .Produces<CommunicationSettingsResponse>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/communications/test", async (
            HttpContext ctx,
            [FromBody] TestIntegrationRequest request,
            SettingsAdminAuthService authService,
            IntegrationConfigStore configStore,
            TransactionalEmailService emailService,
            SmsService smsService,
            CancellationToken ct) =>
        {
            var auth = await authService.ValidateTokenAsync(ctx, ct);
            if (!auth.Valid)
            {
                return auth.FailureResult!;
            }

            if (!TryNormalizeTarget(request.Category, request.Provider, out var cat, out var prov, out var targetErrors))
            {
                return Results.ValidationProblem(targetErrors);
            }

            var (emailOpts, resendOpts, smsOpts, hasDraft) = configStore.BuildDraftOptions(
                cat,
                prov,
                request.DraftSettings,
                request.DraftSecrets,
                out var draftErrors);

            if (draftErrors.Count > 0)
            {
                return Results.ValidationProblem(draftErrors);
            }

            var sw = Stopwatch.StartNew();
            var (status, message, details) = cat == "EMAIL"
                ? await emailService.TestConnectionAsync(prov, emailOpts, resendOpts, ct)
                : await smsService.TestConnectionAsync(prov, smsOpts, ct);
            sw.Stop();
            var elapsedMs = (int)Math.Min(int.MaxValue, sw.ElapsedMilliseconds);

            var persisted = false;
            if (!hasDraft && prov != "DryRun")
            {
                await configStore.UpsertHealthCheckAsync(cat, prov, status, message, elapsedMs, auth.Actor!.Email, ct);
                persisted = true;
            }

            return Results.Ok(new TestIntegrationResponse(
                Category: cat,
                Provider: prov,
                Status: status,
                Message: message,
                LatencyMs: elapsedMs,
                Persisted: persisted,
                TestedAtUtc: DateTime.UtcNow,
                Details: details));
        })
        .WithSummary("Run a safe non-destructive connection test for an Email or SMS provider (v2)")
        .Produces<TestIntegrationResponse>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden);

        group.MapPost("/communications/send-test", async (
            HttpContext ctx,
            [FromBody] SendTestIntegrationRequest request,
            SqlConnectionFactory db,
            SettingsAdminAuthService authService,
            IntegrationConfigStore configStore,
            TransactionalEmailService emailService,
            EmailLogWriter emailLogWriter,
            SmsService smsService,
            CancellationToken ct) =>
        {
            var auth = await authService.ValidateTokenAsync(ctx, ct);
            if (!auth.Valid)
            {
                return auth.FailureResult!;
            }

            if (!TryNormalizeTarget(request.Category, request.Provider, out var cat, out var prov, out var errors))
            {
                return Results.ValidationProblem(errors);
            }

            var actor = auth.Actor!;
            var clientIp = AuditRequestContext.ResolveClientIp(ctx);
            var sw = Stopwatch.StartNew();

            if (cat == "EMAIL")
            {
                if (!TryValidateSingleEmail(request.Recipient, out var normalizedEmail, out var emailErr))
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["recipient"] = [emailErr ?? "Enter a valid recipient email address."]
                    });
                }

                var sendRes = await emailService.SendTestWithProviderAsync(prov, normalizedEmail, ct);
                sw.Stop();
                var elapsedMs = (int)Math.Min(int.MaxValue, sw.ElapsedMilliseconds);

                var statusToken = EmailLogWriter.MapStatus(sendRes);
                var testSubject = emailService.FormatEffectiveSubject($"SwitchFiber Email Test ({prov})");

                await emailLogWriter.TryInsertAsync(
                    new EmailLogInsert(
                        EntityType: "GENERAL",
                        EntityId: null,
                        AccountNumber: null,
                        JobOrderId: null,
                        Category: "GENERAL",
                        RecipientName: actor.Name,
                        RecipientEmail: normalizedEmail,
                        EffectiveRecipient: sendRes.EffectiveRecipient,
                        IsRedirected: sendRes.IsRedirected,
                        FromEmail: sendRes.FromEmail ?? emailService.ResolveActiveFromEmail(),
                        Subject: testSubject,
                        BodyPreview: $"Settings test email via {prov}",
                        BodyText: $"Administrative verification email via {prov} ({configStore.EnvironmentName}).",
                        AttachmentName: null,
                        Provider: sendRes.Provider ?? prov,
                        ProviderMessageId: sendRes.MessageId,
                        Status: statusToken,
                        ErrorMessage: sendRes.Error ?? sendRes.SkippedReason,
                        TriggerMode: "MANUAL",
                        SentByEmail: actor.Email,
                        SentByName: actor.Name,
                        Source: "SETTINGS_TEST",
                        ClientIp: clientIp),
                    ct);

                if (sendRes.Attempted)
                {
                    var healthStatus = sendRes.Sent ? "WORKING" : "FAILED";
                    var healthMsg = sendRes.Sent
                        ? $"Test email delivered to {sendRes.EffectiveRecipient ?? normalizedEmail} via {prov}."
                        : (sendRes.Error ?? "Test email send failed.");
                    await configStore.UpsertHealthCheckAsync("EMAIL", prov, healthStatus, healthMsg, elapsedMs, actor.Email, ct);
                }

                return Results.Ok(new SendTestIntegrationResponse(
                    Category: "EMAIL",
                    Provider: prov,
                    Sent: sendRes.Sent,
                    IsDryRun: false,
                    Status: statusToken,
                    MessageId: sendRes.MessageId,
                    EffectiveRecipient: sendRes.EffectiveRecipient,
                    Message: sendRes.Sent
                        ? (sendRes.IsRedirected && !string.IsNullOrWhiteSpace(sendRes.EffectiveRecipient)
                            ? $"Test email sent (redirected to {sendRes.EffectiveRecipient})."
                            : $"Test email sent to {sendRes.EffectiveRecipient ?? normalizedEmail} via {prov}.")
                        : (sendRes.SkippedReason ?? sendRes.Error ?? "Test email failed."),
                    Error: sendRes.Error ?? sendRes.SkippedReason,
                    LatencyMs: elapsedMs));
            }

            if (!SmsTextHelper.TryNormalizePhilippineMobile(request.Recipient, out var normalized09))
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["recipient"] = ["Enter a valid Philippine mobile number (e.g. 09171234567)."]
                });
            }

            var (smsRes, effective09, finalMsg, redirectErr) = await smsService.SendTestWithProviderAsync(prov, normalized09, ct);
            sw.Stop();
            var smsElapsedMs = (int)Math.Min(int.MaxValue, sw.ElapsedMilliseconds);

            if (redirectErr is not null)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["recipient"] = [redirectErr]
                });
            }

            var segments = SmsTextHelper.AnalyzeSegments(finalMsg);
            try
            {
                await using var conn = db.CreateWriteConnection();
                await conn.OpenAsync(ct);
                await SmsEndpoints.InsertSmsLogAsync(
                    conn,
                    db.CommandTimeoutSeconds,
                    entityType: "GENERAL",
                    entityId: null,
                    accountNumber: null,
                    recipientName: actor.Name,
                    recipient09: normalized09,
                    effective09: effective09,
                    templateCode: null,
                    finalMessage: finalMsg,
                    segments: segments,
                    sendRes: smsRes,
                    sentByEmail: actor.Email,
                    sentByName: actor.Name,
                    source: "SETTINGS_TEST",
                    clientIp: clientIp,
                    ct: ct);
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                // dbo.SmsLogs missing; skip logging
            }

            if (!smsRes.IsDryRun && prov != "DryRun")
            {
                var healthStatus = smsRes.Success ? "WORKING" : "FAILED";
                var healthMsg = smsRes.Success
                    ? $"Test SMS ({smsRes.Status}) sent to {effective09} via {prov}."
                    : (smsRes.Error ?? "Test SMS send failed.");
                await configStore.UpsertHealthCheckAsync("SMS", prov, healthStatus, healthMsg, smsElapsedMs, actor.Email, ct);
            }

            return Results.Ok(new SendTestIntegrationResponse(
                Category: "SMS",
                Provider: prov,
                Sent: smsRes.Success,
                IsDryRun: smsRes.IsDryRun,
                Status: smsRes.Status,
                MessageId: smsRes.ProviderMessageId,
                EffectiveRecipient: effective09,
                Message: smsRes.Success
                    ? (smsRes.IsDryRun
                        ? $"Dry-run test SMS logged for {effective09}."
                        : $"Test SMS ({smsRes.Status}) sent to {effective09} via {prov}.")
                    : (smsRes.Error ?? "Test SMS send failed."),
                Error: smsRes.Error,
                LatencyMs: smsElapsedMs));
        })
        .WithSummary("Send one live test Email or test SMS using saved configuration for a specific provider (v2)")
        .Produces<SendTestIntegrationResponse>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden);

        group.MapPost("/communications/import-from-server", async (
            HttpContext ctx,
            [FromBody] ImportServerConfigRequest? request,
            SettingsAdminAuthService authService,
            IntegrationConfigStore configStore,
            SmsService smsService,
            CancellationToken ct) =>
        {
            var auth = await authService.ValidateTokenAsync(ctx, ct);
            if (!auth.Valid)
            {
                return auth.FailureResult!;
            }

            var source = AuditRequestContext.ResolveSource(ctx);
            var clientIp = AuditRequestContext.ResolveClientIp(ctx);
            var outcome = await configStore.ImportFromServerAsync(
                request?.OverwriteExisting ?? false,
                auth.Actor!,
                source,
                clientIp,
                ct);

            if (!outcome.SchemaReady)
            {
                return outcome.Failure!;
            }

            smsService.InvalidateBalanceCache();
            return Results.Ok(outcome.Response);
        })
        .WithSummary("Import non-empty server appsettings values into encrypted database tables (v2)")
        .Produces<ImportServerConfigResponse>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }

    private static bool TryNormalizeTarget(
        string? rawCategory,
        string? rawProvider,
        out string category,
        out string provider,
        out Dictionary<string, string[]> errors)
    {
        errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        category = rawCategory?.Trim().ToUpperInvariant() ?? string.Empty;
        provider = string.Empty;

        if (category is not ("EMAIL" or "SMS"))
        {
            errors["category"] = ["Category must be EMAIL or SMS."];
            return false;
        }

        if (category == "EMAIL")
        {
            provider = IntegrationConfigStore.NormalizeEmailProvider(rawProvider);
            if (provider is not ("Smtp" or "AzureEmail" or "Resend"))
            {
                errors["provider"] = ["Email provider must be Smtp, AzureEmail, or Resend."];
                return false;
            }
        }
        else
        {
            provider = IntegrationConfigStore.NormalizeSmsProvider(rawProvider);
            if (provider is not ("Itexmo" or "Semaphore" or "M360" or "DryRun"))
            {
                errors["provider"] = ["SMS provider must be Itexmo, Semaphore, M360, or DryRun."];
                return false;
            }
        }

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
        if (trimmed.Length > 255 ||
            trimmed.Contains('\r') ||
            trimmed.Contains('\n') ||
            trimmed.Contains(',') ||
            trimmed.Contains(';'))
        {
            error = "Enter a single valid email address.";
            return false;
        }

        if (!MailAddress.TryCreate(trimmed, out var parsed) ||
            !string.Equals(parsed.Address, trimmed, StringComparison.OrdinalIgnoreCase) ||
            !parsed.Host.Contains('.'))
        {
            error = "Enter a valid email address (e.g. admin@example.com).";
            return false;
        }

        normalized = parsed.Address;
        error = null;
        return true;
    }
}
