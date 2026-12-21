using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SwitchReadApi.Audit;
using SwitchReadApi.Configuration;
using SwitchReadApi.Models;
using SwitchReadApi.Services;
using Xunit;

namespace SwitchReadApi.Tests;

public sealed class PasswordLifecycleTests
{
    [Fact]
    public void PasswordPolicyValidator_EnforcesAllRules_AndAcceptsCompliantPasswords()
    {
        Assert.False(PasswordPolicyValidator.Validate("").Valid);
        Assert.False(PasswordPolicyValidator.Validate("Ab1!xyz").Valid);
        Assert.False(PasswordPolicyValidator.Validate("Aa1!" + new string('x', 125)).Valid);
        Assert.False(PasswordPolicyValidator.Validate(" ValidPass1!").Valid);
        Assert.False(PasswordPolicyValidator.Validate("ValidPass1! ").Valid);
        Assert.False(PasswordPolicyValidator.Validate("lowercase1!").Valid);
        Assert.False(PasswordPolicyValidator.Validate("UPPERCASE1!").Valid);
        Assert.False(PasswordPolicyValidator.Validate("NoDigitsHere!").Valid);
        Assert.False(PasswordPolicyValidator.Validate("NoSpecial123").Valid);
        Assert.False(PasswordPolicyValidator.Validate("SwitchFiber123").Valid);
        Assert.False(PasswordPolicyValidator.Validate("password123").Valid);
        Assert.False(PasswordPolicyValidator.Validate("Jdelacruz!99", username: "jdelacruz").Valid);
        Assert.False(PasswordPolicyValidator.Validate("MyMaria!999", email: "maria@switchfiber.ph").Valid);
        Assert.False(PasswordPolicyValidator.Validate("Strong!Pass2026", matchesCurrentPassword: true).Valid);

        Assert.True(PasswordPolicyValidator.Validate("Fiber!Net2026#Secure", username: "jdoe", email: "john.doe@switchfiber.ph").Valid);
        Assert.Equal("j***e@switchfiber.ph", PasswordPolicyValidator.MaskEmail("john.doe@switchfiber.ph"));
        Assert.Equal("j***z", PasswordPolicyValidator.MaskUsername("jdelacruz"));
    }

    [Fact]
    public async Task TokenLifecycle_CreatesHashedToken_Validates_ConsumesOnce_AndHandlesSupersededAndExpired()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 21, 6, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryPasswordRepo();
        var hasher = new PasswordHasher<object>();
        var user = repo.SeedUser(1, "jdoe", "john.doe@switchfiber.ph", hasher.HashPassword(null!, "Old!Pass2026"), active: true, "USR", "Staff");
        var email = new StubPasswordEmailSender();
        var telemetry = new StubTelemetrySink();
        var service = CreateService(repo, email, telemetry, clock, "Staging");

        var forgotRes = await service.ForgotPasswordAsync(
            NewContext("10.0.0.1"),
            new ForgotPasswordV2Request("jdoe", null, null),
            CancellationToken.None);

        Assert.True(forgotRes.Succeeded);
        Assert.Single(email.Sent);
        var firstRawToken = ExtractTokenFromEmail(email.Sent[0].PlainText);
        Assert.False(string.IsNullOrWhiteSpace(firstRawToken));
        Assert.DoesNotContain(firstRawToken, telemetry.EmailLogs[0].BodyText ?? string.Empty);
        Assert.DoesNotContain(firstRawToken, telemetry.EmailLogs[0].BodyPreview ?? string.Empty);
        Assert.NotEqual(System.Text.Encoding.UTF8.GetBytes(firstRawToken), repo.Tokens[0].TokenHash);

        // Validate active token
        var validCheck = await service.ValidateResetTokenAsync(
            NewContext("10.0.0.2"),
            new ValidateResetTokenRequest(firstRawToken),
            CancellationToken.None);
        Assert.True(validCheck.Succeeded);
        Assert.True(validCheck.Value!.Valid);
        Assert.Equal("VALID", validCheck.Value.Status);
        Assert.Equal("j***e@switchfiber.ph", validCheck.Value.MaskedEmail);
        Assert.Equal("FORGOT_PASSWORD", validCheck.Value.Purpose);

        // Advance past cooldown and issue a second token -> supersedes first
        clock.Advance(TimeSpan.FromSeconds(65));
        var forgotRes2 = await service.ForgotPasswordAsync(
            NewContext("10.0.0.1"),
            new ForgotPasswordV2Request(null, "john.doe@switchfiber.ph", null),
            CancellationToken.None);
        Assert.True(forgotRes2.Succeeded);
        Assert.Equal(2, email.Sent.Count);
        var secondRawToken = ExtractTokenFromEmail(email.Sent[1].PlainText);

        var revokedCheck = await service.ValidateResetTokenAsync(
            NewContext("10.0.0.2"),
            new ValidateResetTokenRequest(firstRawToken),
            CancellationToken.None);
        Assert.False(revokedCheck.Value!.Valid);
        Assert.Equal("REVOKED", revokedCheck.Value.Status);

        // Consume second token once
        var resetOk = await service.ResetPasswordAsync(
            NewContext("10.0.0.2"),
            new ResetPasswordV2Request(secondRawToken, "BrandNew!Pass2027"),
            CancellationToken.None);
        Assert.True(resetOk.Succeeded);
        Assert.NotEqual(
            PasswordVerificationResult.Failed,
            hasher.VerifyHashedPassword(null!, repo.GetUser(user.Id)!.Password!, "BrandNew!Pass2027"));

        // Second validate -> USED, second reset -> 410
        var usedCheck = await service.ValidateResetTokenAsync(
            NewContext("10.0.0.2"),
            new ValidateResetTokenRequest(secondRawToken),
            CancellationToken.None);
        Assert.False(usedCheck.Value!.Valid);
        Assert.Equal("USED", usedCheck.Value.Status);

        var resetAgain = await service.ResetPasswordAsync(
            NewContext("10.0.0.2"),
            new ResetPasswordV2Request(secondRawToken, "AnotherNew!Pass2028"),
            CancellationToken.None);
        Assert.False(resetAgain.Succeeded);
        Assert.Equal(StatusCodes.Status410Gone, GetStatusCode(resetAgain.FailureResult!));

        // Issue third token and expire it (email.Sent[2] is the password-changed confirmation)
        Assert.Contains("Was Changed", email.Sent[2].Subject);
        clock.Advance(TimeSpan.FromSeconds(65));
        await service.ForgotPasswordAsync(
            NewContext("10.0.0.1"),
            new ForgotPasswordV2Request("jdoe", null, null),
            CancellationToken.None);
        var thirdRawToken = ExtractTokenFromEmail(email.Sent[^1].PlainText);
        clock.Advance(TimeSpan.FromMinutes(31));

        var expiredCheck = await service.ValidateResetTokenAsync(
            NewContext("10.0.0.2"),
            new ValidateResetTokenRequest(thirdRawToken),
            CancellationToken.None);
        Assert.False(expiredCheck.Value!.Valid);
        Assert.Equal("EXPIRED", expiredCheck.Value.Status);
    }

    [Fact]
    public async Task ForgotPassword_IsNeutralForUnknownInactiveAndNoEmail_AndRateLimits()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 21, 6, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryPasswordRepo();
        repo.SeedUser(2, "inactive_u", "inactive@switchfiber.ph", "hash", active: false, "USR", "Staff");
        repo.SeedUser(3, "noemail_u", "", "hash", active: true, "USR", "Staff");
        var email = new StubPasswordEmailSender();
        var telemetry = new StubTelemetrySink();
        var service = CreateService(repo, email, telemetry, clock, "Production");

        foreach (var id in new[] { "unknown_user", "inactive_u", "noemail_u" })
        {
            var res = await service.ForgotPasswordAsync(
                NewContext("10.1.0.1"),
                new ForgotPasswordV2Request(null, null, id),
                CancellationToken.None);
            Assert.True(res.Succeeded);
            Assert.Contains("If an account matches", res.Value!.Message);
        }

        Assert.Empty(email.Sent);

        // Hit identifier limit (5 per hour)
        for (var i = 0; i < 5; i++)
        {
            var okRes = await service.ForgotPasswordAsync(
                NewContext($"10.2.0.{i}"),
                new ForgotPasswordV2Request(null, null, "spamtarget"),
                CancellationToken.None);
            Assert.True(okRes.Succeeded);
        }

        var throttled = await service.ForgotPasswordAsync(
            NewContext("10.2.0.99"),
            new ForgotPasswordV2Request(null, null, "spamtarget"),
            CancellationToken.None);
        Assert.False(throttled.Succeeded);
        Assert.Equal(StatusCodes.Status429TooManyRequests, GetStatusCode(throttled.FailureResult!));
    }

    [Fact]
    public async Task AdminSendPasswordReset_GuardsActorAndInactive_Uses24hSetupTtl_AndRevokesOnEmailFailure()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 21, 6, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryPasswordRepo();
        repo.SeedUser(10, "admin1", "admin1@switchfiber.ph", "hash", active: true, "ADM1", "Admin");
        repo.SeedUser(11, "newtech", "newtech@switchfiber.ph", "tempHash", active: true, "TECH", "Technician");
        repo.SeedUser(12, "disabled", "disabled@switchfiber.ph", "hash", active: false, "TECH", "Technician");
        var email = new StubPasswordEmailSender();
        var telemetry = new StubTelemetrySink();
        var service = CreateService(repo, email, telemetry, clock, "Staging");

        // Missing actor -> 403
        var noActor = await service.AdminSendPasswordResetAsync(
            NewContext("10.0.0.5"),
            new AdminSendPasswordResetRequest(11, null, null, "NEW_ACCOUNT_SETUP"),
            CancellationToken.None);
        Assert.False(noActor.Succeeded);
        Assert.Equal(StatusCodes.Status403Forbidden, GetStatusCode(noActor.FailureResult!));

        // Inactive target -> 400
        var inactiveTarget = await service.AdminSendPasswordResetAsync(
            NewContext("10.0.0.5", "admin1@switchfiber.ph"),
            new AdminSendPasswordResetRequest(12, null, null, "ADMIN_RESET"),
            CancellationToken.None);
        Assert.False(inactiveTarget.Succeeded);
        Assert.Equal(StatusCodes.Status400BadRequest, GetStatusCode(inactiveTarget.FailureResult!));

        // NEW_ACCOUNT_SETUP -> 24h TTL
        var setupOk = await service.AdminSendPasswordResetAsync(
            NewContext("10.0.0.5", "admin1@switchfiber.ph"),
            new AdminSendPasswordResetRequest(11, "newtech", "newtech@switchfiber.ph", "NEW_ACCOUNT_SETUP"),
            CancellationToken.None);
        Assert.True(setupOk.Succeeded);
        Assert.True(setupOk.Value!.Sent);
        Assert.Equal("NEW_ACCOUNT_SETUP", setupOk.Value.Purpose);
        Assert.Equal(clock.GetUtcNow().UtcDateTime.AddHours(24), setupOk.Value.ExpiresAtUtc);
        Assert.Contains("Welcome to SwitchFiber", email.Sent[0].Subject);

        // Cooldown enforced on immediate retry
        var cooled = await service.AdminSendPasswordResetAsync(
            NewContext("10.0.0.5", "admin1@switchfiber.ph"),
            new AdminSendPasswordResetRequest(11, null, null, "ADMIN_RESET"),
            CancellationToken.None);
        Assert.False(cooled.Succeeded);
        Assert.Equal(StatusCodes.Status429TooManyRequests, GetStatusCode(cooled.FailureResult!));

        // Email failure -> honest Sent=false and token revoked
        clock.Advance(TimeSpan.FromSeconds(65));
        email.NextResult = new EmailNotificationResult(
            Attempted: false,
            Sent: false,
            MessageId: null,
            SkippedReason: "Blocked by allowlist",
            Error: null,
            Provider: "AzureEmail");

        var failSend = await service.AdminSendPasswordResetAsync(
            NewContext("10.0.0.5", "admin1@switchfiber.ph"),
            new AdminSendPasswordResetRequest(11, null, null, "ADMIN_RESET"),
            CancellationToken.None);
        Assert.True(failSend.Succeeded);
        Assert.False(failSend.Value!.Sent);
        Assert.Equal("Blocked by allowlist", failSend.Value.SkippedReason);
        Assert.Equal("EMAIL_FAILED", repo.Tokens[^1].RevokedReason);
        Assert.NotNull(repo.Tokens[^1].RevokedAtUtc);
    }

    [Fact]
    public async Task ChangePassword_ValidatesCurrent_EnforcesPolicy_RevokesTokens_AndRateLimits()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 21, 6, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryPasswordRepo();
        var hasher = new PasswordHasher<object>();
        repo.SeedUser(20, "alice", "alice@switchfiber.ph", hasher.HashPassword(null!, "Init!Pass2026"), active: true, "USR", "Staff");
        var email = new StubPasswordEmailSender();
        var telemetry = new StubTelemetrySink();
        var service = CreateService(repo, email, telemetry, clock, "Production");

        await repo.CreateResetTokenAsync(20, PasswordLifecycleService.HashToken("tok-1234567890123456"), "FORGOT_PASSWORD", "alice@switchfiber.ph", null, null, null, null, clock.GetUtcNow().UtcDateTime, clock.GetUtcNow().UtcDateTime.AddMinutes(30), CancellationToken.None);

        var badPolicy = await service.ChangePasswordAsync(
            NewContext("10.3.0.1"),
            new ChangePasswordV2Request(20, "alice", "Init!Pass2026", "weak"),
            CancellationToken.None);
        Assert.False(badPolicy.Succeeded);
        Assert.Equal(StatusCodes.Status400BadRequest, GetStatusCode(badPolicy.FailureResult!));

        var reuseSame = await service.ChangePasswordAsync(
            NewContext("10.3.0.1"),
            new ChangePasswordV2Request(20, "alice", "Init!Pass2026", "Init!Pass2026"),
            CancellationToken.None);
        Assert.False(reuseSame.Succeeded);
        Assert.Equal(StatusCodes.Status400BadRequest, GetStatusCode(reuseSame.FailureResult!));

        var ok = await service.ChangePasswordAsync(
            NewContext("10.3.0.1"),
            new ChangePasswordV2Request(20, "alice", "Init!Pass2026", "Rotated!Pass2027"),
            CancellationToken.None);
        Assert.True(ok.Succeeded);
        Assert.Equal("PASSWORD_CHANGED", repo.Tokens[0].RevokedReason);
        Assert.Single(email.Sent);
        Assert.Contains("Was Changed", email.Sent[0].Subject);

        // 5 wrong attempts -> 429
        for (var i = 0; i < 5; i++)
        {
            var wrong = await service.ChangePasswordAsync(
                NewContext("10.3.0.2"),
                new ChangePasswordV2Request(20, "alice", "WrongPass!", "Other!Pass2028"),
                CancellationToken.None);
            Assert.False(wrong.Succeeded);
            Assert.Equal(StatusCodes.Status401Unauthorized, GetStatusCode(wrong.FailureResult!));
        }

        var limited = await service.ChangePasswordAsync(
            NewContext("10.3.0.2"),
            new ChangePasswordV2Request(20, "alice", "WrongPass!", "Other!Pass2028"),
            CancellationToken.None);
        Assert.False(limited.Succeeded);
        Assert.Equal(StatusCodes.Status429TooManyRequests, GetStatusCode(limited.FailureResult!));
    }

    [Fact]
    public async Task VerifyPassword_UpgradesLegacyPlaintext_EnforcesAdminRole_AndRateLimits()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 21, 6, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryPasswordRepo();
        repo.SeedUser(30, "adm", "adm@switchfiber.ph", "LegacyPlain!99", active: true, "ADM1", "Admin (ADM1)");
        repo.SeedUser(31, "staff", "staff@switchfiber.ph", "Staff!Pass99", active: true, "USR", "Staff");
        var email = new StubPasswordEmailSender();
        var telemetry = new StubTelemetrySink();
        var service = CreateService(repo, email, telemetry, clock, "Staging");

        // Admin verifies with legacy plaintext -> upgraded transparently to PBKDF2
        var admOk = await service.VerifyPasswordAsync(
            NewContext("10.4.0.1"),
            new VerifyPasswordV2Request("adm@switchfiber.ph", "LegacyPlain!99", RequireAdminRole: true, Purpose: "PASSWORD_REVEAL"),
            CancellationToken.None);
        Assert.True(admOk.Succeeded);
        Assert.True(admOk.Value!.Verified);
        Assert.Equal("ADM1", admOk.Value.User.RoleCode);
        Assert.True(PasswordPolicyValidator.IsAspNetIdentityHash(repo.GetUser(30)!.Password));
        Assert.Equal("PWD_VERIFY", telemetry.AuditLogs[0].Action);

        // Non-admin rejected with 403 when RequireAdminRole=true
        var staffDenied = await service.VerifyPasswordAsync(
            NewContext("10.4.0.2"),
            new VerifyPasswordV2Request("staff", "Staff!Pass99", RequireAdminRole: true, Purpose: "PASSWORD_REVEAL"),
            CancellationToken.None);
        Assert.False(staffDenied.Succeeded);
        Assert.Equal(StatusCodes.Status403Forbidden, GetStatusCode(staffDenied.FailureResult!));

        // 5 failures -> 429
        for (var i = 0; i < 4; i++)
        {
            await service.VerifyPasswordAsync(
                NewContext("10.4.0.2"),
                new VerifyPasswordV2Request("staff", "bad", RequireAdminRole: true),
                CancellationToken.None);
        }

        var locked = await service.VerifyPasswordAsync(
            NewContext("10.4.0.2"),
            new VerifyPasswordV2Request("staff", "bad", RequireAdminRole: true),
            CancellationToken.None);
        Assert.False(locked.Succeeded);
        Assert.Equal(StatusCodes.Status429TooManyRequests, GetStatusCode(locked.FailureResult!));
    }

    [Fact]
    public void BuildResetUrl_UsesEnvironmentAndConfiguredBase_NeverRequestOrigin()
    {
        var stagingSvc = CreateService(new InMemoryPasswordRepo(), new StubPasswordEmailSender(), new StubTelemetrySink(), new MutableTimeProvider(DateTimeOffset.UtcNow), "Staging");
        var prodSvc = CreateService(new InMemoryPasswordRepo(), new StubPasswordEmailSender(), new StubTelemetrySink(), new MutableTimeProvider(DateTimeOffset.UtcNow), "Production");
        var customSvc = CreateService(new InMemoryPasswordRepo(), new StubPasswordEmailSender(), new StubTelemetrySink(), new MutableTimeProvider(DateTimeOffset.UtcNow), "Staging", "https://custom.switchfiber.ph/update-password/");

        Assert.Equal("https://staging-admin.switchfiber.ph/reset-password?token=abc%2B123", stagingSvc.BuildResetUrl("abc+123"));
        Assert.Equal("https://admin.switchfiber.ph/reset-password?token=abc%2B123", prodSvc.BuildResetUrl("abc+123"));
        Assert.Equal("https://custom.switchfiber.ph/update-password?token=abc%2B123", customSvc.BuildResetUrl("abc+123"));
    }

    private static PasswordLifecycleService CreateService(
        IPasswordLifecycleRepository repo,
        IPasswordEmailSender email,
        IPasswordTelemetrySink telemetry,
        TimeProvider timeProvider,
        string envName,
        string resetBaseUrl = "")
    {
        return new PasswordLifecycleService(
            repo,
            email,
            telemetry,
            Options.Create(new PasswordAuthOptions
            {
                ResetBaseUrl = resetBaseUrl,
                ForgotPasswordTtlMinutes = 30,
                AdminResetTtlMinutes = 60,
                NewAccountSetupTtlHours = 24,
                ResetCooldownSeconds = 60,
                SendPasswordChangedConfirmationEmail = true
            }),
            new StubHostEnvironment(envName),
            NullLogger<PasswordLifecycleService>.Instance,
            timeProvider);
    }

    private static DefaultHttpContext NewContext(string ip, string? actorEmail = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = System.Net.IPAddress.Parse(ip);
        ctx.Request.Headers["X-App-Source"] = "ADMIN_PORTAL";
        if (!string.IsNullOrEmpty(actorEmail))
        {
            ctx.Request.Headers["X-Actor-Email"] = actorEmail;
        }

        return ctx;
    }

    private static int GetStatusCode(IResult result) =>
        result is IStatusCodeHttpResult sc && sc.StatusCode.HasValue ? sc.StatusCode.Value : 0;

    private static string ExtractTokenFromEmail(string plainText)
    {
        const string marker = "Manual reset token: ";
        var idx = plainText.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(idx >= 0, "Expected manual reset token in plain-text email.");
        var rest = plainText[(idx + marker.Length)..];
        var lineEnd = rest.IndexOfAny(['\r', '\n']);
        return (lineEnd >= 0 ? rest[..lineEnd] : rest).Trim();
    }

    private sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "SwitchReadApi";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed record SentEmail(string To, string Subject, string Html, string PlainText, bool BypassAllowlist);

    private sealed class StubPasswordEmailSender : IPasswordEmailSender
    {
        public List<SentEmail> Sent { get; } = [];
        public bool IsEffectivelyEnabled { get; set; } = true;
        public bool AllowManualRecipientOverride { get; set; } = true;
        public EmailNotificationResult? NextResult { get; set; }

        public string ResolveActiveProviderName() => "AzureEmail";
        public string? ResolveActiveFromEmail() => "noreply@switchfiber.ph";
        public string FormatEffectiveSubject(string subject) => subject;

        public Task<EmailNotificationResult> SendAsync(
            IReadOnlyList<string> toEmails,
            string subject,
            string html,
            string plainText,
            bool bypassAllowlist,
            CancellationToken ct)
        {
            Sent.Add(new SentEmail(string.Join(", ", toEmails), subject, html, plainText, bypassAllowlist));
            var result = NextResult ?? new EmailNotificationResult(
                Attempted: true,
                Sent: true,
                MessageId: $"msg-{Sent.Count}",
                SkippedReason: null,
                Error: null,
                Provider: "AzureEmail",
                FromEmail: "noreply@switchfiber.ph",
                EffectiveRecipient: string.Join(", ", toEmails),
                IsRedirected: false);
            return Task.FromResult(result);
        }
    }

    private sealed class StubTelemetrySink : IPasswordTelemetrySink
    {
        public List<EmailLogInsert> EmailLogs { get; } = [];
        public List<AuditLogInsert> AuditLogs { get; } = [];

        public Task<long?> WriteEmailLogAsync(EmailLogInsert entry, CancellationToken ct)
        {
            EmailLogs.Add(entry);
            return Task.FromResult<long?>(EmailLogs.Count);
        }

        public Task WriteAuditAsync(AuditLogInsert entry, CancellationToken ct)
        {
            AuditLogs.Add(entry);
            return Task.CompletedTask;
        }
    }

    private sealed class InMemoryPasswordRepo : IPasswordLifecycleRepository
    {
        private readonly Dictionary<int, PasswordUserRecord> _users = [];
        public List<ResetTokenRecord> Tokens { get; } = [];
        private long _nextTokenId = 1;

        public PasswordUserRecord SeedUser(int id, string username, string? email, string password, bool active, string roleCode, string roleName)
        {
            var u = new PasswordUserRecord(id, "Test", null, username, username, email, password, active, roleCode, roleName);
            _users[id] = u;
            return u;
        }

        public PasswordUserRecord? GetUser(int id) => _users.GetValueOrDefault(id);

        public Task<PasswordUserRecord?> FindUserForResetAsync(int? userId, string? username, string? email, string? identifier, bool allowNumericId, CancellationToken ct)
        {
            if (userId.HasValue && userId.Value > 0)
            {
                return Task.FromResult(_users.GetValueOrDefault(userId.Value));
            }

            var lookup = (identifier ?? username ?? email)?.Trim();
            if (string.IsNullOrWhiteSpace(lookup))
            {
                return Task.FromResult<PasswordUserRecord?>(null);
            }

            var match = _users.Values
                .Where(u =>
                    string.Equals(u.Username, lookup, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrWhiteSpace(u.Email) && string.Equals(u.Email, lookup, StringComparison.OrdinalIgnoreCase)) ||
                    (allowNumericId && u.Id.ToString() == lookup))
                .OrderByDescending(u => u.Active)
                .ThenBy(u => u.Id)
                .FirstOrDefault();
            return Task.FromResult(match);
        }

        public Task<PasswordUserRecord?> FindActiveActorAsync(string rawActor, CancellationToken ct)
        {
            var match = _users.Values.FirstOrDefault(u =>
                u.Active &&
                (string.Equals(u.Email, rawActor, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(u.Username, rawActor, StringComparison.OrdinalIgnoreCase) ||
                 u.Id.ToString() == rawActor));
            return Task.FromResult(match);
        }

        public Task<DateTime?> GetLatestTokenCreatedAtUtcAsync(int userId, CancellationToken ct)
        {
            var latest = Tokens
                .Where(t => t.UserId == userId)
                .OrderByDescending(t => t.Id)
                .Select(t => (DateTime?)t.ExpiresAtUtc.AddMinutes(-30))
                .FirstOrDefault();
            return Task.FromResult(_createdByTokenId.TryGetValue(Tokens.Where(t => t.UserId == userId).Select(t => t.Id).LastOrDefault(), out var dt) ? dt : latest);
        }

        private readonly Dictionary<long, DateTime> _createdByTokenId = [];

        public Task<long> CreateResetTokenAsync(
            int userId, byte[] tokenHash, string purpose, string recipientEmail,
            int? requestedByUserId, string? requestedByEmail, string? requestIp, string? userAgent,
            DateTime createdAtUtc, DateTime expiresAtUtc, CancellationToken ct)
        {
            for (var i = 0; i < Tokens.Count; i++)
            {
                var t = Tokens[i];
                if (t.UserId == userId && !t.UsedAtUtc.HasValue && !t.RevokedAtUtc.HasValue)
                {
                    Tokens[i] = t with { RevokedAtUtc = createdAtUtc, RevokedReason = "SUPERSEDED" };
                }
            }

            var user = _users[userId];
            var id = _nextTokenId++;
            _createdByTokenId[id] = createdAtUtc;
            Tokens.Add(new ResetTokenRecord(
                id, userId, tokenHash, purpose, recipientEmail, expiresAtUtc,
                null, null, null, user.Username, user.Email, user.Fname, user.Lname, user.Active, user.Password));
            return Task.FromResult(id);
        }

        public Task RevokeTokenByIdAsync(long tokenId, string reason, CancellationToken ct)
        {
            for (var i = 0; i < Tokens.Count; i++)
            {
                if (Tokens[i].Id == tokenId && !Tokens[i].UsedAtUtc.HasValue && !Tokens[i].RevokedAtUtc.HasValue)
                {
                    Tokens[i] = Tokens[i] with { RevokedAtUtc = DateTime.UtcNow, RevokedReason = reason };
                }
            }

            return Task.CompletedTask;
        }

        public Task<ResetTokenRecord?> FindResetTokenByHashAsync(byte[] tokenHash, CancellationToken ct)
        {
            var found = Tokens.FirstOrDefault(t => t.TokenHash.AsSpan().SequenceEqual(tokenHash));
            return Task.FromResult(found);
        }

        public Task<bool> ConsumeResetTokenAndUpdatePasswordAsync(
            long tokenId, int userId, string newPasswordHash, string? usedIp, string changedBy, DateTime nowUtc, CancellationToken ct)
        {
            var idx = Tokens.FindIndex(t => t.Id == tokenId && t.UserId == userId);
            if (idx < 0) return Task.FromResult(false);
            var t = Tokens[idx];
            if (t.UsedAtUtc.HasValue || t.RevokedAtUtc.HasValue || t.ExpiresAtUtc <= nowUtc) return Task.FromResult(false);
            if (!_users.TryGetValue(userId, out var u) || !u.Active) return Task.FromResult(false);

            Tokens[idx] = t with { UsedAtUtc = nowUtc };
            for (var i = 0; i < Tokens.Count; i++)
            {
                if (Tokens[i].UserId == userId && Tokens[i].Id != tokenId && !Tokens[i].UsedAtUtc.HasValue && !Tokens[i].RevokedAtUtc.HasValue)
                {
                    Tokens[i] = Tokens[i] with { RevokedAtUtc = nowUtc, RevokedReason = "PASSWORD_CHANGED" };
                }
            }

            _users[userId] = u with { Password = newPasswordHash };
            return Task.FromResult(true);
        }

        public Task<bool> UpdatePasswordAndRevokeTokensAsync(int userId, string newPasswordHash, string changedBy, DateTime nowUtc, CancellationToken ct)
        {
            if (!_users.TryGetValue(userId, out var u) || !u.Active) return Task.FromResult(false);
            _users[userId] = u with { Password = newPasswordHash };
            for (var i = 0; i < Tokens.Count; i++)
            {
                if (Tokens[i].UserId == userId && !Tokens[i].UsedAtUtc.HasValue && !Tokens[i].RevokedAtUtc.HasValue)
                {
                    Tokens[i] = Tokens[i] with { RevokedAtUtc = nowUtc, RevokedReason = "PASSWORD_CHANGED" };
                }
            }

            return Task.FromResult(true);
        }

        public Task UpgradePasswordHashIfNeededAsync(int userId, string upgradedHash, CancellationToken ct)
        {
            if (_users.TryGetValue(userId, out var u))
            {
                _users[userId] = u with { Password = upgradedHash };
            }

            return Task.CompletedTask;
        }
    }
}
