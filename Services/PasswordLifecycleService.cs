using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SwitchReadApi.Audit;
using SwitchReadApi.Common;
using SwitchReadApi.Configuration;
using SwitchReadApi.Models;

namespace SwitchReadApi.Services;

public interface IPasswordEmailSender
{
    bool IsEffectivelyEnabled { get; }
    bool AllowManualRecipientOverride { get; }
    string ResolveActiveProviderName();
    string? ResolveActiveFromEmail();
    string FormatEffectiveSubject(string subject);
    Task<EmailNotificationResult> SendAsync(
        IReadOnlyList<string> toEmails,
        string subject,
        string html,
        string plainText,
        bool bypassAllowlist,
        CancellationToken ct);
}

public sealed class TransactionalPasswordEmailSender : IPasswordEmailSender
{
    private readonly TransactionalEmailService _emailService;

    public TransactionalPasswordEmailSender(TransactionalEmailService emailService)
    {
        _emailService = emailService;
    }

    public bool IsEffectivelyEnabled => _emailService.IsEffectivelyEnabled();
    public bool AllowManualRecipientOverride =>
        _emailService.Options.Enabled && _emailService.Options.AllowManualRecipientOverride;
    public string ResolveActiveProviderName() => _emailService.ResolveActiveProviderName();
    public string? ResolveActiveFromEmail() => _emailService.ResolveActiveFromEmail();
    public string FormatEffectiveSubject(string subject) => _emailService.FormatEffectiveSubject(subject);

    public Task<EmailNotificationResult> SendAsync(
        IReadOnlyList<string> toEmails,
        string subject,
        string html,
        string plainText,
        bool bypassAllowlist,
        CancellationToken ct) =>
        _emailService.SendToRecipientsAsync(
            toEmails,
            subject,
            html,
            attachments: null,
            textBody: plainText,
            bypassAllowlist: bypassAllowlist,
            ct: ct);
}

public interface IPasswordTelemetrySink
{
    Task<long?> WriteEmailLogAsync(EmailLogInsert entry, CancellationToken ct);
    Task WriteAuditAsync(AuditLogInsert entry, CancellationToken ct);
}

public sealed class DefaultPasswordTelemetrySink : IPasswordTelemetrySink
{
    private readonly EmailLogWriter _emailLogWriter;
    private readonly AuditWriter _auditWriter;

    public DefaultPasswordTelemetrySink(EmailLogWriter emailLogWriter, AuditWriter auditWriter)
    {
        _emailLogWriter = emailLogWriter;
        _auditWriter = auditWriter;
    }

    public Task<long?> WriteEmailLogAsync(EmailLogInsert entry, CancellationToken ct) =>
        _emailLogWriter.TryInsertAsync(entry, ct);

    public Task WriteAuditAsync(AuditLogInsert entry, CancellationToken ct) =>
        _auditWriter.WriteDirectAsync(entry, ct);
}

public sealed record PasswordServiceOutcome<T>(
    bool Succeeded,
    T? Value,
    IResult? FailureResult);

public sealed class PasswordLifecycleService
{
    public const string PurposeForgotPassword = "FORGOT_PASSWORD";
    public const string PurposeAdminReset = "ADMIN_RESET";
    public const string PurposeNewAccountSetup = "NEW_ACCOUNT_SETUP";

    private const int ForgotMaxPerIp = 10;
    private static readonly TimeSpan ForgotIpWindow = TimeSpan.FromMinutes(15);
    private const int ForgotMaxPerIdentifier = 5;
    private static readonly TimeSpan ForgotIdentifierWindow = TimeSpan.FromHours(1);

    private const int ValidateMaxPerIp = 20;
    private static readonly TimeSpan ValidateWindow = TimeSpan.FromMinutes(15);

    private const int ResetMaxPerIp = 10;
    private static readonly TimeSpan ResetWindow = TimeSpan.FromMinutes(15);

    private const int AuthFailMaxPerWindow = 5;
    private static readonly TimeSpan AuthFailWindow = TimeSpan.FromMinutes(15);

    internal const int MaxTrackedRateBuckets = 10_000;
    private const int PruneIntervalOperations = 256;
    private static readonly TimeSpan MaxTrackedWindow = TimeSpan.FromHours(1);

    private readonly IPasswordLifecycleRepository _repo;
    private readonly IPasswordEmailSender _emailSender;
    private readonly IPasswordTelemetrySink _telemetry;
    private readonly PasswordAuthOptions _options;
    private readonly IHostEnvironment _hostEnvironment;
    private readonly ILogger<PasswordLifecycleService> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly PasswordHasher<object> _passwordHasher = new();

    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _rateBuckets = new(StringComparer.Ordinal);
    private int _rateBucketOpCounter;

    internal int RateBucketCount => _rateBuckets.Count;

    [ActivatorUtilitiesConstructor]
    public PasswordLifecycleService(
        IPasswordLifecycleRepository repo,
        IPasswordEmailSender emailSender,
        IPasswordTelemetrySink telemetry,
        IOptions<PasswordAuthOptions> options,
        IHostEnvironment hostEnvironment,
        ILogger<PasswordLifecycleService> logger)
        : this(repo, emailSender, telemetry, options, hostEnvironment, logger, TimeProvider.System)
    {
    }

    public PasswordLifecycleService(
        IPasswordLifecycleRepository repo,
        IPasswordEmailSender emailSender,
        IPasswordTelemetrySink telemetry,
        IOptions<PasswordAuthOptions> options,
        IHostEnvironment hostEnvironment,
        ILogger<PasswordLifecycleService> logger,
        TimeProvider timeProvider)
    {
        _repo = repo;
        _emailSender = emailSender;
        _telemetry = telemetry;
        _options = options.Value;
        _hostEnvironment = hostEnvironment;
        _logger = logger;
        _timeProvider = timeProvider;
    }

    public async Task<PasswordServiceOutcome<ForgotPasswordV2Response>> ForgotPasswordAsync(
        HttpContext ctx,
        ForgotPasswordV2Request request,
        CancellationToken ct)
    {
        var clientIp = AuditRequestContext.ResolveClientIp(ctx) ?? "unknown";
        var cooldownSeconds = Math.Clamp(_options.ResetCooldownSeconds, 15, 600);
        var ipBucketKey = $"forgot:ip:{clientIp}";
        if (IsOverLimit(ipBucketKey, ForgotMaxPerIp, ForgotIpWindow))
        {
            return RateLimited<ForgotPasswordV2Response>(ctx, ForgotIpWindow, "Too many password reset requests. Please try again later.");
        }

        var cleanUsername = request.Username?.Trim();
        var cleanEmail = request.Email?.Trim();
        var cleanIdentifier = request.Identifier?.Trim();
        if (string.IsNullOrWhiteSpace(cleanUsername) &&
            string.IsNullOrWhiteSpace(cleanEmail) &&
            string.IsNullOrWhiteSpace(cleanIdentifier))
        {
            return Fail<ForgotPasswordV2Response>(Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Identifier required",
                detail: "Enter your username or email address."));
        }

        var idKeySource = FirstNonEmpty(cleanEmail, cleanUsername, cleanIdentifier)!.ToLowerInvariant();
        var idBucketKey = $"forgot:id:{idKeySource}";
        if (IsOverLimit(idBucketKey, ForgotMaxPerIdentifier, ForgotIdentifierWindow))
        {
            return RateLimited<ForgotPasswordV2Response>(ctx, ForgotIdentifierWindow, "Too many reset requests for this account. Please try again later.");
        }

        RecordHit(ipBucketKey, ForgotIpWindow);
        RecordHit(idBucketKey, ForgotIdentifierWindow);

        if (!_emailSender.IsEffectivelyEnabled)
        {
            return Fail<ForgotPasswordV2Response>(Results.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Email service unavailable",
                detail: "Password reset email delivery is not configured right now."));
        }

        var neutralResponse = new ForgotPasswordV2Response(
            "If an account matches those details, password reset instructions have been sent to the email address on file.",
            cooldownSeconds);

        try
        {
            var user = await _repo.FindUserForResetAsync(
                userId: null,
                username: cleanUsername,
                email: cleanEmail,
                identifier: cleanIdentifier,
                allowNumericId: false,
                ct: ct);

            if (user is null || !user.Active || !TryNormalizeEmail(user.Email, out var recipientEmail))
            {
                return Ok(neutralResponse);
            }

            var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
            var latestCreated = await _repo.GetLatestTokenCreatedAtUtcAsync(user.Id, ct);
            if (latestCreated.HasValue && (nowUtc - latestCreated.Value).TotalSeconds < cooldownSeconds)
            {
                return Ok(neutralResponse);
            }

            var ttlMinutes = Math.Clamp(_options.ForgotPasswordTtlMinutes, 5, 240);
            var expiresAtUtc = nowUtc.AddMinutes(ttlMinutes);
            var (rawToken, tokenHash) = GenerateOpaqueToken();

            var tokenId = await _repo.CreateResetTokenAsync(
                userId: user.Id,
                tokenHash: tokenHash,
                purpose: PurposeForgotPassword,
                recipientEmail: recipientEmail,
                requestedByUserId: null,
                requestedByEmail: null,
                requestIp: clientIp,
                userAgent: AuditRequestContext.ResolveUserAgent(ctx),
                createdAtUtc: nowUtc,
                expiresAtUtc: expiresAtUtc,
                ct: ct);

            var resetUrl = BuildResetUrl(rawToken);
            var message = BuildResetEmailMessage(
                purpose: PurposeForgotPassword,
                recipientName: user.DisplayName,
                username: user.Username,
                resetUrl: resetUrl,
                rawToken: rawToken,
                expiresAtUtc: expiresAtUtc,
                ttlLabel: $"{ttlMinutes} minutes");

            var sendRes = await _emailSender.SendAsync(
                [recipientEmail],
                message.Subject,
                message.Html,
                message.PlainText,
                bypassAllowlist: false,
                ct: ct);

            if (!sendRes.Sent)
            {
                await _repo.RevokeTokenByIdAsync(tokenId, "EMAIL_FAILED", ct);
            }

            var source = AuditRequestContext.ResolveSource(ctx);
            await LogPasswordEmailAsync(
                user: user,
                recipientEmail: recipientEmail,
                subject: message.Subject,
                purpose: PurposeForgotPassword,
                expiresAtUtc: expiresAtUtc,
                sendRes: sendRes,
                triggerMode: "AUTO",
                sentByEmail: null,
                sentByName: "Self-Service",
                source: source,
                clientIp: clientIp,
                ct: ct);

            await _telemetry.WriteAuditAsync(
                new AuditLogInsert(
                    EntityName: "User",
                    RecordId: user.Id.ToString(CultureInfo.InvariantCulture),
                    RecordKey: AuditWriter.Truncate(user.Username, 100),
                    SecondaryKey: AuditWriter.Truncate(recipientEmail, 100),
                    Action: "RESET_REQUEST",
                    ChangedFields: "PasswordResetToken",
                    ChangesJson: JsonSerializer.Serialize(new
                    {
                        Purpose = PurposeForgotPassword,
                        EmailStatus = EmailLogWriter.MapStatus(sendRes),
                        Provider = sendRes.Provider ?? _emailSender.ResolveActiveProviderName(),
                        IsRedirected = sendRes.IsRedirected,
                        ExpiresAtUtc = expiresAtUtc
                    }),
                    ActorId: user.Id.ToString(CultureInfo.InvariantCulture),
                    ActorEmail: recipientEmail,
                    ActorName: user.DisplayName,
                    Source: source,
                    IpAddress: clientIp,
                    UserAgent: AuditRequestContext.ResolveUserAgent(ctx),
                    OccurredAtUtc: nowUtc,
                    CaptureMethod: "API_V2"),
                ct);

            return Ok(neutralResponse);
        }
        catch (PasswordSchemaNotReadyException ex)
        {
            _logger.LogWarning(ex, "Password lifecycle schema missing during forgot-password.");
            return Fail<ForgotPasswordV2Response>(SchemaNotReadyProblem());
        }
    }

    public async Task<PasswordServiceOutcome<AdminSendPasswordResetResponse>> AdminSendPasswordResetAsync(
        HttpContext ctx,
        AdminSendPasswordResetRequest request,
        CancellationToken ct)
    {
        var rawActor = FirstNonEmpty(
            ctx.Request.Headers["X-Actor-Email"].ToString(),
            ctx.Request.Headers["X-User-Email"].ToString(),
            ctx.Request.Headers["X-Actor-Id"].ToString());

        if (string.IsNullOrWhiteSpace(rawActor))
        {
            return Fail<AdminSendPasswordResetResponse>(Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Active admin user required",
                detail: "Missing X-Actor-Email or X-Actor-Id header."));
        }

        var actor = await _repo.FindActiveActorAsync(rawActor, ct);
        if (actor is null)
        {
            return Fail<AdminSendPasswordResetResponse>(Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Active admin user required",
                detail: $"User '{rawActor}' is not an active SwitchFiber user."));
        }

        if (!_emailSender.IsEffectivelyEnabled)
        {
            return Fail<AdminSendPasswordResetResponse>(Results.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Email service unavailable",
                detail: "Email delivery is not configured for this environment."));
        }

        var purpose = NormalizePurpose(request.Purpose, defaultPurpose: PurposeAdminReset);
        if (purpose == PurposeForgotPassword)
        {
            purpose = PurposeAdminReset;
        }

        try
        {
            var target = await _repo.FindUserForResetAsync(
                userId: request.UserId,
                username: request.Username,
                email: request.Email,
                identifier: null,
                allowNumericId: true,
                ct: ct);

            if (target is null)
            {
                return Fail<AdminSendPasswordResetResponse>(Results.Problem(
                    statusCode: StatusCodes.Status404NotFound,
                    title: "User not found",
                    detail: "The specified user account could not be found."));
            }

            if (!target.Active)
            {
                return Fail<AdminSendPasswordResetResponse>(Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Account inactive",
                    detail: "This account is inactive. Reactivate the account before sending a password reset email."));
            }

            if (!TryNormalizeEmail(target.Email, out var recipientEmail))
            {
                return Fail<AdminSendPasswordResetResponse>(Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Email address required",
                    detail: "This user does not have a valid email address on file."));
            }

            var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
            var cooldownSeconds = Math.Clamp(_options.ResetCooldownSeconds, 15, 600);
            var latestCreated = await _repo.GetLatestTokenCreatedAtUtcAsync(target.Id, ct);
            var skipCooldown = purpose == PurposeNewAccountSetup && !latestCreated.HasValue;
            if (!skipCooldown && latestCreated.HasValue)
            {
                var elapsed = (nowUtc - latestCreated.Value).TotalSeconds;
                if (elapsed < cooldownSeconds)
                {
                    var retryAfter = Math.Max(1, (int)Math.Ceiling(cooldownSeconds - elapsed));
                    ctx.Response.Headers["Retry-After"] = retryAfter.ToString(CultureInfo.InvariantCulture);
                    return Fail<AdminSendPasswordResetResponse>(Results.Problem(
                        statusCode: StatusCodes.Status429TooManyRequests,
                        title: "Reset recently sent",
                        detail: $"A password reset email was recently requested. Please wait {retryAfter} seconds before resending."));
                }
            }

            var (expiresAtUtc, ttlLabel) = purpose == PurposeNewAccountSetup
                ? (nowUtc.AddHours(Math.Clamp(_options.NewAccountSetupTtlHours, 1, 168)),
                    $"{Math.Clamp(_options.NewAccountSetupTtlHours, 1, 168)} hours")
                : (nowUtc.AddMinutes(Math.Clamp(_options.AdminResetTtlMinutes, 5, 240)),
                    $"{Math.Clamp(_options.AdminResetTtlMinutes, 5, 240)} minutes");

            var (rawToken, tokenHash) = GenerateOpaqueToken();
            var clientIp = AuditRequestContext.ResolveClientIp(ctx);
            var actorEmail = !string.IsNullOrWhiteSpace(actor.Email) ? actor.Email.Trim() : actor.Username;

            var tokenId = await _repo.CreateResetTokenAsync(
                userId: target.Id,
                tokenHash: tokenHash,
                purpose: purpose,
                recipientEmail: recipientEmail,
                requestedByUserId: actor.Id,
                requestedByEmail: actorEmail,
                requestIp: clientIp,
                userAgent: AuditRequestContext.ResolveUserAgent(ctx),
                createdAtUtc: nowUtc,
                expiresAtUtc: expiresAtUtc,
                ct: ct);

            var resetUrl = BuildResetUrl(rawToken);
            var message = BuildResetEmailMessage(
                purpose: purpose,
                recipientName: target.DisplayName,
                username: target.Username,
                resetUrl: resetUrl,
                rawToken: rawToken,
                expiresAtUtc: expiresAtUtc,
                ttlLabel: ttlLabel);

            var sendRes = await _emailSender.SendAsync(
                [recipientEmail],
                message.Subject,
                message.Html,
                message.PlainText,
                bypassAllowlist: _emailSender.AllowManualRecipientOverride,
                ct: ct);

            if (!sendRes.Sent)
            {
                await _repo.RevokeTokenByIdAsync(tokenId, "EMAIL_FAILED", ct);
            }

            var source = AuditRequestContext.ResolveSource(ctx);
            var emailLogId = await LogPasswordEmailAsync(
                user: target,
                recipientEmail: recipientEmail,
                subject: message.Subject,
                purpose: purpose,
                expiresAtUtc: expiresAtUtc,
                sendRes: sendRes,
                triggerMode: "MANUAL",
                sentByEmail: actorEmail,
                sentByName: actor.DisplayName,
                source: source,
                clientIp: clientIp,
                ct: ct);

            await _telemetry.WriteAuditAsync(
                new AuditLogInsert(
                    EntityName: "User",
                    RecordId: target.Id.ToString(CultureInfo.InvariantCulture),
                    RecordKey: AuditWriter.Truncate(target.Username, 100),
                    SecondaryKey: AuditWriter.Truncate(recipientEmail, 100),
                    Action: "RESET_REQUEST",
                    ChangedFields: "PasswordResetToken",
                    ChangesJson: JsonSerializer.Serialize(new
                    {
                        Purpose = purpose,
                        EmailStatus = EmailLogWriter.MapStatus(sendRes),
                        Provider = sendRes.Provider ?? _emailSender.ResolveActiveProviderName(),
                        IsRedirected = sendRes.IsRedirected,
                        EffectiveRecipient = sendRes.EffectiveRecipient,
                        ExpiresAtUtc = expiresAtUtc
                    }),
                    ActorId: actor.Id.ToString(CultureInfo.InvariantCulture),
                    ActorEmail: actorEmail,
                    ActorName: actor.DisplayName,
                    Source: source,
                    IpAddress: clientIp,
                    UserAgent: AuditRequestContext.ResolveUserAgent(ctx),
                    OccurredAtUtc: nowUtc,
                    CaptureMethod: "API_V2"),
                ct);

            ctx.Response.Headers["X-Email-Notification"] = sendRes.HeaderValue;

            return Ok(new AdminSendPasswordResetResponse(
                Sent: sendRes.Sent,
                Attempted: sendRes.Attempted,
                UserId: target.Id,
                Username: target.Username,
                RecipientEmail: recipientEmail,
                EffectiveRecipient: sendRes.EffectiveRecipient,
                IsRedirected: sendRes.IsRedirected,
                Purpose: purpose,
                ExpiresAtUtc: expiresAtUtc,
                Provider: sendRes.Provider ?? _emailSender.ResolveActiveProviderName(),
                EmailLogId: emailLogId,
                SkippedReason: sendRes.SkippedReason,
                Error: sendRes.Error,
                CooldownSeconds: cooldownSeconds));
        }
        catch (PasswordSchemaNotReadyException ex)
        {
            _logger.LogWarning(ex, "Password lifecycle schema missing during admin reset send.");
            return Fail<AdminSendPasswordResetResponse>(SchemaNotReadyProblem());
        }
    }

    public async Task<PasswordServiceOutcome<ValidateResetTokenResponse>> ValidateResetTokenAsync(
        HttpContext ctx,
        ValidateResetTokenRequest request,
        CancellationToken ct)
    {
        var clientIp = AuditRequestContext.ResolveClientIp(ctx) ?? "unknown";
        var bucketKey = $"validate:ip:{clientIp}";
        if (IsOverLimit(bucketKey, ValidateMaxPerIp, ValidateWindow))
        {
            return RateLimited<ValidateResetTokenResponse>(ctx, ValidateWindow, "Too many token validation attempts. Please wait and try again.");
        }

        RecordHit(bucketKey, ValidateWindow);

        var rawToken = request.Token?.Trim() ?? string.Empty;
        if (rawToken.Length < 16 || rawToken.Length > 256)
        {
            return Ok(InvalidTokenResponse("INVALID", "This reset link or token is invalid."));
        }

        try
        {
            var tokenHash = HashToken(rawToken);
            var record = await _repo.FindResetTokenByHashAsync(tokenHash, ct);
            if (record is null)
            {
                return Ok(InvalidTokenResponse("INVALID", "This reset link or token is invalid or has expired."));
            }

            var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
            var status = EvaluateTokenStatus(record, nowUtc);
            if (status != "VALID")
            {
                return Ok(new ValidateResetTokenResponse(
                    Valid: false,
                    Status: status,
                    Message: TokenStatusMessage(status),
                    Purpose: record.Purpose,
                    ExpiresAtUtc: record.ExpiresAtUtc,
                    MaskedEmail: PasswordPolicyValidator.MaskEmail(record.RecipientEmail),
                    MaskedUsername: PasswordPolicyValidator.MaskUsername(record.Username)));
            }

            return Ok(new ValidateResetTokenResponse(
                Valid: true,
                Status: "VALID",
                Message: null,
                Purpose: record.Purpose,
                ExpiresAtUtc: record.ExpiresAtUtc,
                MaskedEmail: PasswordPolicyValidator.MaskEmail(record.RecipientEmail),
                MaskedUsername: PasswordPolicyValidator.MaskUsername(record.Username)));
        }
        catch (PasswordSchemaNotReadyException ex)
        {
            _logger.LogWarning(ex, "Password lifecycle schema missing during token validation.");
            return Fail<ValidateResetTokenResponse>(SchemaNotReadyProblem());
        }
    }

    public async Task<PasswordServiceOutcome<ResetPasswordV2Response>> ResetPasswordAsync(
        HttpContext ctx,
        ResetPasswordV2Request request,
        CancellationToken ct)
    {
        var clientIp = AuditRequestContext.ResolveClientIp(ctx) ?? "unknown";
        var bucketKey = $"reset:ip:{clientIp}";
        if (IsOverLimit(bucketKey, ResetMaxPerIp, ResetWindow))
        {
            return RateLimited<ResetPasswordV2Response>(ctx, ResetWindow, "Too many reset attempts. Please wait and try again.");
        }

        RecordHit(bucketKey, ResetWindow);

        var rawToken = request.Token?.Trim() ?? string.Empty;
        var newPassword = request.NewPassword ?? string.Empty;
        if (rawToken.Length == 0 || newPassword.Length == 0)
        {
            return Fail<ResetPasswordV2Response>(Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid request",
                detail: "Reset token and new password are required."));
        }

        try
        {
            var tokenHash = HashToken(rawToken);
            var record = await _repo.FindResetTokenByHashAsync(tokenHash, ct);
            if (record is null)
            {
                return Fail<ResetPasswordV2Response>(Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Invalid reset token",
                    detail: "This reset link or token is invalid or has expired."));
            }

            var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
            var status = EvaluateTokenStatus(record, nowUtc);
            if (status != "VALID")
            {
                var statusCode = status is "USED" or "EXPIRED" or "REVOKED"
                    ? StatusCodes.Status410Gone
                    : StatusCodes.Status400BadRequest;
                return Fail<ResetPasswordV2Response>(Results.Problem(
                    statusCode: statusCode,
                    title: "Reset token unavailable",
                    detail: TokenStatusMessage(status)));
            }

            var matchesCurrent = PasswordPolicyValidator.VerifyPassword(
                _passwordHasher,
                record.CurrentPasswordHash,
                newPassword,
                out _);
            var (policyValid, policyError) = PasswordPolicyValidator.Validate(
                newPassword,
                record.Username,
                record.Email ?? record.RecipientEmail,
                matchesCurrentPassword: matchesCurrent);
            if (!policyValid)
            {
                return Fail<ResetPasswordV2Response>(Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Password policy error",
                    detail: policyError));
            }

            var newHash = _passwordHasher.HashPassword(null!, newPassword);
            var changedBy = !string.IsNullOrWhiteSpace(record.Email) ? record.Email.Trim() : record.Username;
            var consumed = await _repo.ConsumeResetTokenAndUpdatePasswordAsync(
                tokenId: record.Id,
                userId: record.UserId,
                newPasswordHash: newHash,
                usedIp: clientIp,
                changedBy: changedBy,
                nowUtc: nowUtc,
                ct: ct);

            if (!consumed)
            {
                return Fail<ResetPasswordV2Response>(Results.Problem(
                    statusCode: StatusCodes.Status410Gone,
                    title: "Reset token unavailable",
                    detail: "This reset link has already been used or has expired."));
            }

            var source = AuditRequestContext.ResolveSource(ctx);
            await _telemetry.WriteAuditAsync(
                new AuditLogInsert(
                    EntityName: "User",
                    RecordId: record.UserId.ToString(CultureInfo.InvariantCulture),
                    RecordKey: AuditWriter.Truncate(record.Username, 100),
                    SecondaryKey: AuditWriter.Truncate(record.Email ?? record.RecipientEmail, 100),
                    Action: "PASSWORD_RESET",
                    ChangedFields: "password",
                    ChangesJson: JsonSerializer.Serialize(new
                    {
                        Purpose = record.Purpose,
                        ChangedBy = changedBy
                    }),
                    ActorId: record.UserId.ToString(CultureInfo.InvariantCulture),
                    ActorEmail: record.Email ?? record.RecipientEmail,
                    ActorName: BuildShortName(record.Fname, record.Lname, record.Username),
                    Source: source,
                    IpAddress: clientIp,
                    UserAgent: AuditRequestContext.ResolveUserAgent(ctx),
                    OccurredAtUtc: nowUtc,
                    CaptureMethod: "API_V2"),
                ct);

            await TrySendPasswordChangedEmailAsync(
                userId: record.UserId,
                recipientEmail: record.Email ?? record.RecipientEmail,
                recipientName: BuildShortName(record.Fname, record.Lname, record.Username),
                username: record.Username,
                changedAtUtc: nowUtc,
                source: source,
                clientIp: clientIp,
                ct: ct);

            return Ok(new ResetPasswordV2Response("Your password has been updated. You can now sign in with your new password."));
        }
        catch (PasswordSchemaNotReadyException ex)
        {
            _logger.LogWarning(ex, "Password lifecycle schema missing during password reset.");
            return Fail<ResetPasswordV2Response>(SchemaNotReadyProblem());
        }
    }

    public async Task<PasswordServiceOutcome<ChangePasswordV2Response>> ChangePasswordAsync(
        HttpContext ctx,
        ChangePasswordV2Request request,
        CancellationToken ct)
    {
        var clientIp = AuditRequestContext.ResolveClientIp(ctx) ?? "unknown";
        var idKey = request.UserId.HasValue && request.UserId.Value > 0
            ? request.UserId.Value.ToString(CultureInfo.InvariantCulture)
            : (request.Identifier?.Trim().ToLowerInvariant() ?? string.Empty);

        var ipKey = $"chgfail:ip:{clientIp}";
        var userKey = $"chgfail:ipuser:{clientIp}|{idKey}";
        if (IsOverLimit(ipKey, AuthFailMaxPerWindow, AuthFailWindow) ||
            (!string.IsNullOrEmpty(idKey) && IsOverLimit(userKey, AuthFailMaxPerWindow, AuthFailWindow)))
        {
            return RateLimited<ChangePasswordV2Response>(ctx, AuthFailWindow, "Too many failed password attempts. Please wait 15 minutes and try again.");
        }

        if (string.IsNullOrEmpty(request.CurrentPassword) || string.IsNullOrEmpty(request.NewPassword))
        {
            return Fail<ChangePasswordV2Response>(Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Passwords required",
                detail: "Current password and new password are required."));
        }

        var user = await _repo.FindUserForResetAsync(
            userId: request.UserId,
            username: null,
            email: null,
            identifier: request.Identifier,
            allowNumericId: true,
            ct: ct);

        if (user is null)
        {
            RecordHit(ipKey, AuthFailWindow);
            if (!string.IsNullOrEmpty(idKey)) RecordHit(userKey, AuthFailWindow);
            return Fail<ChangePasswordV2Response>(Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "User not found",
                detail: "Account not found."));
        }

        if (!user.Active)
        {
            return Fail<ChangePasswordV2Response>(Results.Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                title: "Account inactive",
                detail: "User account is inactive."));
        }

        var currentValid = PasswordPolicyValidator.VerifyPassword(
            _passwordHasher,
            user.Password,
            request.CurrentPassword,
            out _);

        if (!currentValid)
        {
            RecordHit(ipKey, AuthFailWindow);
            if (!string.IsNullOrEmpty(idKey)) RecordHit(userKey, AuthFailWindow);
            return Fail<ChangePasswordV2Response>(Results.Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                title: "Incorrect password",
                detail: "Current password is incorrect."));
        }

        var matchesCurrent = string.Equals(request.CurrentPassword, request.NewPassword, StringComparison.Ordinal);
        var (policyValid, policyError) = PasswordPolicyValidator.Validate(
            request.NewPassword,
            user.Username,
            user.Email,
            matchesCurrentPassword: matchesCurrent);
        if (!policyValid)
        {
            return Fail<ChangePasswordV2Response>(Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Password policy error",
                detail: policyError));
        }

        ClearBucket(ipKey);
        ClearBucket(userKey);

        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var newHash = _passwordHasher.HashPassword(null!, request.NewPassword);
        var changedBy = !string.IsNullOrWhiteSpace(user.Email) ? user.Email.Trim() : user.Username;

        var updated = await _repo.UpdatePasswordAndRevokeTokensAsync(user.Id, newHash, changedBy, nowUtc, ct);
        if (!updated)
        {
            return Fail<ChangePasswordV2Response>(Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Account unavailable",
                detail: "Unable to update password for this account."));
        }

        var source = AuditRequestContext.ResolveSource(ctx);
        await _telemetry.WriteAuditAsync(
            new AuditLogInsert(
                EntityName: "User",
                RecordId: user.Id.ToString(CultureInfo.InvariantCulture),
                RecordKey: AuditWriter.Truncate(user.Username, 100),
                SecondaryKey: AuditWriter.Truncate(user.Email, 100),
                Action: "PASSWORD_CHANGE",
                ChangedFields: "password",
                ChangesJson: JsonSerializer.Serialize(new { ChangedBy = changedBy }),
                ActorId: user.Id.ToString(CultureInfo.InvariantCulture),
                ActorEmail: changedBy,
                ActorName: user.DisplayName,
                Source: source,
                IpAddress: clientIp,
                UserAgent: AuditRequestContext.ResolveUserAgent(ctx),
                OccurredAtUtc: nowUtc,
                CaptureMethod: "API_V2"),
            ct);

        await TrySendPasswordChangedEmailAsync(
            userId: user.Id,
            recipientEmail: user.Email,
            recipientName: user.DisplayName,
            username: user.Username,
            changedAtUtc: nowUtc,
            source: source,
            clientIp: clientIp,
            ct: ct);

        return Ok(new ChangePasswordV2Response("Password updated successfully.", nowUtc));
    }

    public async Task<PasswordServiceOutcome<VerifyPasswordV2Response>> VerifyPasswordAsync(
        HttpContext ctx,
        VerifyPasswordV2Request request,
        CancellationToken ct)
    {
        var clientIp = AuditRequestContext.ResolveClientIp(ctx) ?? "unknown";
        var trimmedId = request.Identifier?.Trim() ?? string.Empty;
        var ipKey = $"verifyfail:ip:{clientIp}";
        var userKey = $"verifyfail:ipuser:{clientIp}|{trimmedId.ToLowerInvariant()}";

        if (IsOverLimit(ipKey, AuthFailMaxPerWindow, AuthFailWindow) ||
            (!string.IsNullOrEmpty(trimmedId) && IsOverLimit(userKey, AuthFailMaxPerWindow, AuthFailWindow)))
        {
            return RateLimited<VerifyPasswordV2Response>(ctx, AuthFailWindow, "Too many failed verification attempts. Please wait 15 minutes and try again.");
        }

        if (string.IsNullOrWhiteSpace(trimmedId) || string.IsNullOrEmpty(request.Password))
        {
            return Fail<VerifyPasswordV2Response>(Results.Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                title: "Authentication required",
                detail: "Invalid username/email or password."));
        }

        var user = await _repo.FindUserForResetAsync(
            userId: null,
            username: null,
            email: null,
            identifier: trimmedId,
            allowNumericId: true,
            ct: ct);

        if (user is null || !user.Active ||
            !PasswordPolicyValidator.VerifyPassword(_passwordHasher, user.Password, request.Password, out var needsRehash))
        {
            RecordHit(ipKey, AuthFailWindow);
            RecordHit(userKey, AuthFailWindow);
            return Fail<VerifyPasswordV2Response>(Results.Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                title: "Invalid credentials",
                detail: "Incorrect password. Please try again."));
        }

        var resolvedCode = user.AccessLevelCode?.Trim() ?? string.Empty;
        var resolvedName = user.AccessLevelName?.Trim() ?? string.Empty;
        if (request.RequireAdminRole &&
            !SettingsAdminAuthService.IsAllowedAdminRole(user.AccessLevelCode, user.AccessLevelName, out resolvedCode, out resolvedName))
        {
            RecordHit(ipKey, AuthFailWindow);
            RecordHit(userKey, AuthFailWindow);
            return Fail<VerifyPasswordV2Response>(Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Admin privileges required",
                detail: "Admin or Super Admin privileges are required for this action."));
        }

        ClearBucket(ipKey);
        ClearBucket(userKey);

        if (needsRehash)
        {
            try
            {
                var upgradedHash = _passwordHasher.HashPassword(null!, request.Password);
                await _repo.UpgradePasswordHashIfNeededAsync(user.Id, upgradedHash, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Transparent password rehash skipped for user {UserId}.", user.Id);
            }
        }

        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var actorEmail = !string.IsNullOrWhiteSpace(user.Email) ? user.Email.Trim() : user.Username;
        await _telemetry.WriteAuditAsync(
            new AuditLogInsert(
                EntityName: "User",
                RecordId: user.Id.ToString(CultureInfo.InvariantCulture),
                RecordKey: AuditWriter.Truncate(user.Username, 100),
                SecondaryKey: AuditWriter.Truncate(user.Email, 100),
                Action: "PWD_VERIFY",
                ChangedFields: null,
                ChangesJson: JsonSerializer.Serialize(new
                {
                    Purpose = AuditWriter.Truncate(request.Purpose ?? "REAUTH", 60),
                    RequireAdminRole = request.RequireAdminRole
                }),
                ActorId: user.Id.ToString(CultureInfo.InvariantCulture),
                ActorEmail: actorEmail,
                ActorName: user.DisplayName,
                Source: AuditRequestContext.ResolveSource(ctx),
                IpAddress: clientIp,
                UserAgent: AuditRequestContext.ResolveUserAgent(ctx),
                OccurredAtUtc: nowUtc,
                CaptureMethod: "API_V2"),
            ct);

        return Ok(new VerifyPasswordV2Response(
            Verified: true,
            User: new VerifyPasswordV2UserDto(
                Id: user.Id,
                Username: user.Username,
                Email: user.Email,
                FirstName: user.Fname,
                LastName: user.Lname,
                RoleCode: string.IsNullOrWhiteSpace(resolvedCode) ? null : resolvedCode,
                RoleName: string.IsNullOrWhiteSpace(resolvedName) ? null : resolvedName)));
    }

    public string BuildResetUrl(string rawToken)
    {
        var baseUrl = ResolveResetBaseUrl();
        var sep = baseUrl.Contains('?') ? "&" : "?";
        return $"{baseUrl}{sep}token={Uri.EscapeDataString(rawToken)}";
    }

    private string ResolveResetBaseUrl()
    {
        var configured = _options.ResetBaseUrl?.Trim();
        if (!string.IsNullOrWhiteSpace(configured) &&
            Uri.TryCreate(configured, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return configured.TrimEnd('/');
        }

        if (_hostEnvironment.IsProduction())
        {
            return "https://admin.switchfiber.ph/reset-password";
        }

        if (_hostEnvironment.IsStaging())
        {
            return "https://staging-admin.switchfiber.ph/reset-password";
        }

        return "http://localhost:5173/switchfiberadmin/reset-password";
    }

    private async Task TrySendPasswordChangedEmailAsync(
        int userId,
        string? recipientEmail,
        string recipientName,
        string username,
        DateTime changedAtUtc,
        string source,
        string? clientIp,
        CancellationToken ct)
    {
        if (!_options.SendPasswordChangedConfirmationEmail ||
            !_emailSender.IsEffectivelyEnabled ||
            !TryNormalizeEmail(recipientEmail, out var validEmail))
        {
            return;
        }

        try
        {
            var manilaTime = changedAtUtc.AddHours(8).ToString("MMMM dd, yyyy h:mm tt 'PHT'", CultureInfo.InvariantCulture);
            var encName = WebUtility.HtmlEncode(recipientName);
            var encUsername = WebUtility.HtmlEncode(username);
            var encTime = WebUtility.HtmlEncode(manilaTime);

            const string subject = "Your SwitchFiber Password Was Changed";
            var html = $"""
                <div style="font-family:Arial,Helvetica,sans-serif;max-width:600px;margin:0 auto;color:#1F2937;line-height:1.55;font-size:14px;">
                  <div style="border-bottom:3px solid #D32F2F;padding-bottom:10px;margin-bottom:18px;">
                    <span style="font-size:18px;font-weight:700;color:#D32F2F;">SwitchFiber</span>
                    <span style="font-size:12px;color:#6B7280;margin-left:8px;">Account Security</span>
                  </div>
                  <p>Hi {encName},</p>
                  <p>The password for your SwitchFiber account (<strong>@{encUsername}</strong>) was updated on <strong>{encTime}</strong>.</p>
                  <p>If you made this change, no further action is needed.</p>
                  <p style="padding:12px 14px;border-left:4px solid #D32F2F;background:#FEF2F2;color:#7F1D1D;">
                    If you did <strong>not</strong> make this change, please contact your SwitchFiber administrator immediately to secure your account.
                  </p>
                  <p style="margin-top:20px;font-size:12px;color:#6B7280;">SwitchFiber Security Notification</p>
                </div>
                """;
            var plain = $"""
                Hi {recipientName},

                The password for your SwitchFiber account (@{username}) was updated on {manilaTime}.

                If you made this change, no further action is needed.
                If you did NOT make this change, contact your SwitchFiber administrator immediately.

                SwitchFiber Security Notification
                """;

            var sendRes = await _emailSender.SendAsync(
                [validEmail],
                subject,
                html,
                plain,
                bypassAllowlist: false,
                ct: ct);

            await _telemetry.WriteEmailLogAsync(
                new EmailLogInsert(
                    EntityType: "GENERAL",
                    EntityId: userId.ToString(CultureInfo.InvariantCulture),
                    AccountNumber: null,
                    JobOrderId: null,
                    Category: "SECURITY",
                    RecipientName: recipientName,
                    RecipientEmail: validEmail,
                    EffectiveRecipient: sendRes.EffectiveRecipient,
                    IsRedirected: sendRes.IsRedirected,
                    FromEmail: sendRes.FromEmail ?? _emailSender.ResolveActiveFromEmail(),
                    Subject: _emailSender.FormatEffectiveSubject(subject),
                    BodyPreview: "Password changed security confirmation email.",
                    BodyText: $"Password changed confirmation sent for @{username} at {manilaTime}.",
                    AttachmentName: null,
                    Provider: sendRes.Provider ?? _emailSender.ResolveActiveProviderName(),
                    ProviderMessageId: sendRes.MessageId,
                    Status: EmailLogWriter.MapStatus(sendRes),
                    ErrorMessage: sendRes.Error ?? sendRes.SkippedReason,
                    TriggerMode: "AUTO",
                    SentByEmail: validEmail,
                    SentByName: recipientName,
                    Source: source,
                    ClientIp: clientIp),
                ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Password changed confirmation email failed for user {UserId}.", userId);
        }
    }

    private Task<long?> LogPasswordEmailAsync(
        PasswordUserRecord user,
        string recipientEmail,
        string subject,
        string purpose,
        DateTime expiresAtUtc,
        EmailNotificationResult sendRes,
        string triggerMode,
        string? sentByEmail,
        string? sentByName,
        string source,
        string? clientIp,
        CancellationToken ct)
    {
        var expLabel = expiresAtUtc.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
        return _telemetry.WriteEmailLogAsync(
            new EmailLogInsert(
                EntityType: "GENERAL",
                EntityId: user.Id.ToString(CultureInfo.InvariantCulture),
                AccountNumber: null,
                JobOrderId: null,
                Category: "SECURITY",
                RecipientName: user.DisplayName,
                RecipientEmail: recipientEmail,
                EffectiveRecipient: sendRes.EffectiveRecipient,
                IsRedirected: sendRes.IsRedirected,
                FromEmail: sendRes.FromEmail ?? _emailSender.ResolveActiveFromEmail(),
                Subject: _emailSender.FormatEffectiveSubject(subject),
                BodyPreview: $"Password email ({purpose}); expires {expLabel}. [Token redacted]",
                BodyText: $"Password reset/setup email (purpose: {purpose}; expires {expLabel}). Raw token and link redacted for security.",
                AttachmentName: null,
                Provider: sendRes.Provider ?? _emailSender.ResolveActiveProviderName(),
                ProviderMessageId: sendRes.MessageId,
                Status: EmailLogWriter.MapStatus(sendRes),
                ErrorMessage: sendRes.Error ?? sendRes.SkippedReason,
                TriggerMode: triggerMode,
                SentByEmail: sentByEmail,
                SentByName: sentByName,
                Source: source,
                ClientIp: clientIp),
            ct);
    }

    private static (string Subject, string Html, string PlainText) BuildResetEmailMessage(
        string purpose,
        string recipientName,
        string username,
        string resetUrl,
        string rawToken,
        DateTime expiresAtUtc,
        string ttlLabel)
    {
        var encName = WebUtility.HtmlEncode(recipientName);
        var encUsername = WebUtility.HtmlEncode(username);
        var encUrl = WebUtility.HtmlEncode(resetUrl);
        var encToken = WebUtility.HtmlEncode(rawToken);
        var manilaExp = expiresAtUtc.AddHours(8).ToString("MMMM dd, yyyy h:mm tt 'PHT'", CultureInfo.InvariantCulture);
        var encExp = WebUtility.HtmlEncode(manilaExp);

        string subject;
        string heading;
        string introHtml;
        string introPlain;
        string ctaLabel;
        string footerNote;

        if (purpose == PurposeNewAccountSetup)
        {
            subject = "Welcome to SwitchFiber — Set Up Your Account Password";
            heading = "Set Up Your Password";
            introHtml = $"Your SwitchFiber account (<strong>@{encUsername}</strong>) has been created. Choose a strong password below to activate your access.";
            introPlain = $"Your SwitchFiber account (@{username}) has been created. Open the link below to set your password.";
            ctaLabel = "Set Up My Password";
            footerNote = "If you were not expecting an account, please ignore this email or contact your administrator.";
        }
        else if (purpose == PurposeAdminReset)
        {
            subject = "SwitchFiber Password Reset";
            heading = "Reset Your Password";
            introHtml = $"An administrator sent a password reset link for your SwitchFiber account (<strong>@{encUsername}</strong>).";
            introPlain = $"An administrator sent a password reset link for your SwitchFiber account (@{username}).";
            ctaLabel = "Reset My Password";
            footerNote = "If you did not expect this reset email, you can ignore it or contact your administrator.";
        }
        else
        {
            subject = "SwitchFiber Password Reset Request";
            heading = "Password Reset Request";
            introHtml = $"We received a request to reset the password for your SwitchFiber account (<strong>@{encUsername}</strong>).";
            introPlain = $"We received a request to reset the password for your SwitchFiber account (@{username}).";
            ctaLabel = "Reset Password";
            footerNote = "If you did not request this, you can safely ignore this email. Your password will remain unchanged.";
        }

        var html = $"""
            <div style="font-family:Arial,Helvetica,sans-serif;max-width:600px;margin:0 auto;color:#1F2937;line-height:1.55;font-size:14px;">
              <div style="border-bottom:3px solid #D32F2F;padding-bottom:10px;margin-bottom:18px;">
                <span style="font-size:18px;font-weight:700;color:#D32F2F;">SwitchFiber</span>
                <span style="font-size:12px;color:#6B7280;margin-left:8px;">Account Security</span>
              </div>
              <h2 style="font-size:20px;margin:0 0 12px;color:#111827;">{heading}</h2>
              <p>Hi {encName},</p>
              <p>{introHtml}</p>
              <div style="margin:22px 0;text-align:left;">
                <a href="{encUrl}" style="display:inline-block;padding:11px 22px;background:#D32F2F;color:#FFFFFF;text-decoration:none;border-radius:8px;font-weight:700;">{ctaLabel}</a>
              </div>
              <p style="font-size:13px;color:#4B5563;">This link expires in <strong>{WebUtility.HtmlEncode(ttlLabel)}</strong> ({encExp}) and can only be used once.</p>
              <div style="margin:18px 0;padding:12px 14px;background:#F9FAFB;border:1px solid #E5E7EB;border-radius:8px;font-size:12px;color:#374151;">
                <div style="font-weight:700;margin-bottom:6px;">If the button does not work, copy this link or paste the token manually:</div>
                <div style="word-break:break-all;margin-bottom:8px;"><a href="{encUrl}" style="color:#D32F2F;">{encUrl}</a></div>
                <div style="font-family:Consolas,monospace;background:#FFFFFF;border:1px solid #D1D5DB;padding:6px 8px;border-radius:4px;word-break:break-all;">{encToken}</div>
              </div>
              <p style="font-size:12px;color:#6B7280;">{footerNote}</p>
            </div>
            """;

        var plain = $"""
            Hi {recipientName},

            {introPlain}

            {ctaLabel}: {resetUrl}

            Manual reset token: {rawToken}

            This link expires in {ttlLabel} ({manilaExp}) and can only be used once.

            {footerNote}
            """;

        return (subject, html, plain);
    }

    private static (string RawToken, byte[] TokenHash) GenerateOpaqueToken()
    {
        var rawBytes = RandomNumberGenerator.GetBytes(32);
        var rawToken = WebEncoders.Base64UrlEncode(rawBytes);
        return (rawToken, HashToken(rawToken));
    }

    public static byte[] HashToken(string rawToken) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(rawToken));

    private static string EvaluateTokenStatus(ResetTokenRecord record, DateTime nowUtc)
    {
        if (record.UsedAtUtc.HasValue)
        {
            return "USED";
        }

        if (record.RevokedAtUtc.HasValue)
        {
            return "REVOKED";
        }

        if (record.ExpiresAtUtc <= nowUtc)
        {
            return "EXPIRED";
        }

        if (!record.UserActive)
        {
            return "INACTIVE_USER";
        }

        return "VALID";
    }

    private static string TokenStatusMessage(string status) => status switch
    {
        "USED" => "This reset link has already been used. Request a new link if you still need to change your password.",
        "REVOKED" => "This reset link is no longer valid because a newer link was sent or your password was already changed.",
        "EXPIRED" => "This reset link has expired. Request a new link to continue.",
        "INACTIVE_USER" => "This account is currently inactive. Contact your administrator to reactivate it.",
        _ => "This reset link or token is invalid or has expired."
    };

    private static ValidateResetTokenResponse InvalidTokenResponse(string status, string message) =>
        new(false, status, message, null, null, null, null);

    private static string NormalizePurpose(string? raw, string defaultPurpose)
    {
        var upper = raw?.Trim().ToUpperInvariant() ?? string.Empty;
        return upper switch
        {
            PurposeNewAccountSetup => PurposeNewAccountSetup,
            PurposeAdminReset => PurposeAdminReset,
            PurposeForgotPassword => PurposeForgotPassword,
            _ => defaultPurpose
        };
    }

    private static bool TryNormalizeEmail(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (MailAddress.TryCreate(trimmed, out var parsed) &&
            string.Equals(parsed.Address, trimmed, StringComparison.OrdinalIgnoreCase) &&
            parsed.Host.Contains('.'))
        {
            normalized = parsed.Address;
            return true;
        }

        return false;
    }

    private static string BuildShortName(string? fname, string? lname, string fallback)
    {
        var full = string.Join(' ', new[] { fname, lname }
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!.Trim()));
        return string.IsNullOrWhiteSpace(full) ? fallback : full;
    }

    private bool IsOverLimit(string key, int maxCount, TimeSpan window)
    {
        if (!_rateBuckets.TryGetValue(key, out var queue))
        {
            return false;
        }

        var cutoff = _timeProvider.GetUtcNow() - window;
        lock (queue)
        {
            while (queue.Count > 0 && queue.Peek() < cutoff)
            {
                queue.Dequeue();
            }

            if (queue.Count == 0)
            {
                _rateBuckets.TryRemove(new KeyValuePair<string, Queue<DateTimeOffset>>(key, queue));
                return false;
            }

            return queue.Count >= maxCount;
        }
    }

    internal void RecordHit(string key, TimeSpan window)
    {
        var now = _timeProvider.GetUtcNow();
        var op = Interlocked.Increment(ref _rateBucketOpCounter);
        if ((op & (PruneIntervalOperations - 1)) == 0 || _rateBuckets.Count >= MaxTrackedRateBuckets)
        {
            PruneRateBuckets(now, enforceCapacityCap: _rateBuckets.Count >= MaxTrackedRateBuckets);
        }

        if (!_rateBuckets.ContainsKey(key) && _rateBuckets.Count >= MaxTrackedRateBuckets)
        {
            PruneRateBuckets(now, enforceCapacityCap: true);
        }

        var queue = _rateBuckets.GetOrAdd(key, static _ => new Queue<DateTimeOffset>());
        var cutoff = now - window;
        lock (queue)
        {
            while (queue.Count > 0 && queue.Peek() < cutoff)
            {
                queue.Dequeue();
            }

            queue.Enqueue(now);
        }
    }

    private void PruneRateBuckets(DateTimeOffset now, bool enforceCapacityCap)
    {
        var globalCutoff = now - MaxTrackedWindow;
        foreach (var kvp in _rateBuckets)
        {
            bool empty;
            lock (kvp.Value)
            {
                while (kvp.Value.Count > 0 && kvp.Value.Peek() < globalCutoff)
                {
                    kvp.Value.Dequeue();
                }

                empty = kvp.Value.Count == 0;
            }

            if (empty)
            {
                _rateBuckets.TryRemove(kvp);
            }
        }

        if (!enforceCapacityCap || _rateBuckets.Count < MaxTrackedRateBuckets)
        {
            return;
        }

        var toEvict = _rateBuckets.Count - MaxTrackedRateBuckets + 1;
        foreach (var key in _rateBuckets.Keys)
        {
            if (toEvict <= 0)
            {
                break;
            }

            if (_rateBuckets.TryRemove(key, out _))
            {
                toEvict--;
            }
        }
    }

    private void ClearBucket(string key) => _rateBuckets.TryRemove(key, out _);

    private static PasswordServiceOutcome<T> Ok<T>(T value) => new(true, value, null);
    private static PasswordServiceOutcome<T> Fail<T>(IResult result) => new(false, default, result);

    private static PasswordServiceOutcome<T> RateLimited<T>(HttpContext ctx, TimeSpan window, string detail)
    {
        ctx.Response.Headers["Retry-After"] = ((int)window.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        return Fail<T>(Results.Problem(
            statusCode: StatusCodes.Status429TooManyRequests,
            title: "Too many requests",
            detail: detail));
    }

    private static IResult SchemaNotReadyProblem() => Results.Problem(
        statusCode: StatusCodes.Status503ServiceUnavailable,
        title: "Password reset schema not initialized",
        detail: "Apply Sql/017_password_lifecycle.sql before using password reset endpoints.");

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var v in values)
        {
            if (!string.IsNullOrWhiteSpace(v))
            {
                return v.Trim();
            }
        }

        return null;
    }
}
