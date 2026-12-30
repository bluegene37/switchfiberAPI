using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SwitchReadApi.Audit;
using SwitchReadApi.Configuration;
using SwitchReadApi.Data;
using SwitchReadApi.Models;
using SwitchReadApi.Services;
using Xunit;

namespace SwitchReadApi.Tests;

public sealed class SettingsAdminAuthServiceTests
{
    [Fact]
    public void TokenValidation_AcceptsValidToken_AndRejectsTamperedExpiredWrongEnvAndRevoked()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero));
        var (service, _) = CreateService(clock, envName: "Staging");

        var exp = clock.GetUtcNow().AddMinutes(20);
        var token = service.IssueTokenForTesting(userId: 7, jti: "jti-123", expiresAtUtc: exp);

        Assert.True(service.ValidateTokenSignatureAndClaims(token, out var uid, out var jti, out var parsedExp));
        Assert.Equal(7, uid);
        Assert.Equal("jti-123", jti);
        Assert.Equal(exp, parsedExp);

        // Tampered payload
        var parts = token.Split('.');
        var tamperedPayload = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes("{\"Uid\":999,\"Env\":\"Staging\",\"Jti\":\"jti-123\",\"Exp\":1999999999}"));
        var tampered = $"{parts[0]}.{tamperedPayload}.{parts[2]}";
        Assert.False(service.ValidateTokenSignatureAndClaims(tampered, out _, out _, out _));

        // Tampered signature
        var badSig = $"{parts[0]}.{parts[1]}.{WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32))}";
        Assert.False(service.ValidateTokenSignatureAndClaims(badSig, out _, out _, out _));

        // Wrong environment
        var wrongEnvToken = service.IssueTokenForTesting(7, "jti-env", exp, environmentOverride: "Production");
        Assert.False(service.ValidateTokenSignatureAndClaims(wrongEnvToken, out _, out _, out _));

        // Revoked token
        service.RevokeToken("jti-123", exp);
        Assert.False(service.ValidateTokenSignatureAndClaims(token, out _, out _, out _));

        // Expired token
        var shortToken = service.IssueTokenForTesting(7, "jti-exp", clock.GetUtcNow().AddSeconds(30));
        Assert.True(service.ValidateTokenSignatureAndClaims(shortToken, out _, out _, out _));
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.False(service.ValidateTokenSignatureAndClaims(shortToken, out _, out _, out _));
    }

    [Fact]
    public async Task ValidateTokenAsync_RejectsMissingOrTamperedTokenWith401()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var (service, _) = CreateService(clock);

        var ctxMissing = new DefaultHttpContext();
        var resMissing = await service.ValidateTokenAsync(ctxMissing, CancellationToken.None);
        Assert.False(resMissing.Valid);
        Assert.Equal(StatusCodes.Status401Unauthorized, ((IStatusCodeHttpResult)resMissing.FailureResult!).StatusCode);

        var ctxBad = new DefaultHttpContext();
        ctxBad.Request.Headers[SettingsAdminAuthService.TokenHeaderName] = "v1.invalid.mac";
        var resBad = await service.ValidateTokenAsync(ctxBad, CancellationToken.None);
        Assert.False(resBad.Valid);
        Assert.Equal(StatusCodes.Status401Unauthorized, ((IStatusCodeHttpResult)resBad.FailureResult!).StatusCode);
    }

    [Theory]
    [InlineData("SA1", "Super Admin", true, "SA1")]
    [InlineData("SA", null, true, "SA1")]
    [InlineData("SUPERADMIN", null, true, "SA1")]
    [InlineData("ADM1", "Admin", true, "ADM1")]
    [InlineData("ADM", null, true, "ADM1")]
    [InlineData("ADMIN", null, true, "ADM1")]
    [InlineData("ADMINISTRATOR", null, true, "ADM1")]
    [InlineData(null, "Super Admin (SA1)", true, "SA1")]
    [InlineData(null, "[ADM1] - Branch Admin", true, "ADM1")]
    [InlineData(null, "Administrator", true, "ADM1")]
    [InlineData("TECH", "Field Technician", false, "TECH")]
    [InlineData("USR", "Standard User", false, "USR")]
    [InlineData("CSR", "Customer Support", false, "CSR")]
    [InlineData(null, null, false, "")]
    public void IsAllowedAdminRole_EnforcesStrictAdminAllowlist(
        string? rawCode,
        string? rawName,
        bool expectedAllowed,
        string expectedCanonicalCode)
    {
        var allowed = SettingsAdminAuthService.IsAllowedAdminRole(rawCode, rawName, out var resolvedCode, out _);
        Assert.Equal(expectedAllowed, allowed);
        Assert.Equal(expectedCanonicalCode, resolvedCode);
    }

    [Fact]
    public async Task RateLimitDictionaries_PruneExpiredAndRespectMaxCapacityCap()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 30, 8, 0, 0, TimeSpan.Zero));
        var (service, _) = CreateService(clock);

        // Record 300 distinct keys to trigger periodic pruning after window expiry
        for (var i = 0; i < 300; i++)
        {
            service.RecordFailure($"ip:198.51.100.{i}");
        }
        Assert.True(service.FailedAttemptBucketCount > 0);

        // Advance past 15-minute window and trigger prune cycle
        clock.Advance(TimeSpan.FromMinutes(16));
        for (var i = 0; i < 260; i++)
        {
            service.RecordFailure($"ip:fresh:{i}");
        }

        // Expired 300 entries must have been pruned, leaving only the 260 fresh entries
        Assert.Equal(260, service.FailedAttemptBucketCount);

        // Exceed max capacity cap (10,000) and verify bounded size
        for (var i = 0; i < SettingsAdminAuthService.MaxTrackedRateLimitBuckets + 500; i++)
        {
            service.RecordFailure($"ip:flood:{i}");
        }
        Assert.True(service.FailedAttemptBucketCount <= SettingsAdminAuthService.MaxTrackedRateLimitBuckets);

        // Also verify rate-limiting triggers 429 on repeated unlock attempts when IP exceeds 5 failures
        for (var f = 0; f < 5; f++)
        {
            service.RecordFailure("ip:203.0.113.50");
        }
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("203.0.113.50");
        var outcome = await service.UnlockAsync(ctx, "admin@switchfiber.ph", "wrong", CancellationToken.None);
        Assert.False(outcome.Succeeded);
        Assert.Equal(StatusCodes.Status429TooManyRequests, ((IStatusCodeHttpResult)outcome.FailureResult!).StatusCode);
        Assert.True(ctx.Response.Headers.ContainsKey("Retry-After"));
    }

    [Fact]
    public void PasswordLifecycleService_RateBuckets_PruneExpiredAndStayBounded()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 30, 8, 0, 0, TimeSpan.Zero));
        var pwdService = new PasswordLifecycleService(
            new NoOpPasswordRepo(),
            new NoOpEmailSender(),
            new NoOpTelemetrySink(),
            Options.Create(new PasswordAuthOptions()),
            new StubHostEnvironment("Staging"),
            NullLogger<PasswordLifecycleService>.Instance,
            clock);

        for (var i = 0; i < 300; i++)
        {
            pwdService.RecordHit($"forgot:ip:198.51.100.{i}", TimeSpan.FromMinutes(15));
        }

        clock.Advance(TimeSpan.FromHours(2));
        for (var i = 0; i < 260; i++)
        {
            pwdService.RecordHit($"forgot:ip:fresh:{i}", TimeSpan.FromMinutes(15));
        }

        Assert.Equal(260, pwdService.RateBucketCount);

        for (var i = 0; i < PasswordLifecycleService.MaxTrackedRateBuckets + 500; i++)
        {
            pwdService.RecordHit($"forgot:ip:flood:{i}", TimeSpan.FromMinutes(15));
        }

        Assert.True(pwdService.RateBucketCount <= PasswordLifecycleService.MaxTrackedRateBuckets);
    }

    private static (SettingsAdminAuthService Service, IntegrationSecretProtector Protector) CreateService(
        TimeProvider clock,
        string envName = "Staging")
    {
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] =
                    "Server=127.0.0.1,1433;Database=SWITCH_UnitTest;User Id=u;Password=p;TrustServerCertificate=True;Connect Timeout=1;"
            })
            .Build();

        var db = new SqlConnectionFactory(cfg, Options.Create(new DatabaseOptions { ConnectTimeoutSeconds = 1, MinPoolSize = 0, MaxPoolSize = 1 }));
        var masterKeyB64 = Convert.ToBase64String(SHA256.HashData("unit-test-master-key"u8));
        var secOpts = Options.Create(new SecurityOptions
        {
            ConfigEncryptionKey = masterKeyB64,
            SettingsSessionMinutes = 20
        });
        var protector = new IntegrationSecretProtector(secOpts, NullLogger<IntegrationSecretProtector>.Instance);
        var service = new SettingsAdminAuthService(
            db,
            protector,
            new StubHostEnvironment(envName),
            secOpts,
            NullLogger<SettingsAdminAuthService>.Instance,
            clock);
        return (service, protector);
    }

    private sealed class ManualTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _now = initialUtc;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "SwitchReadApi.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class NoOpPasswordRepo : IPasswordLifecycleRepository
    {
        public Task<PasswordUserRecord?> FindUserForResetAsync(int? userId, string? username, string? email, string? identifier, bool allowNumericId, CancellationToken ct) =>
            Task.FromResult<PasswordUserRecord?>(null);
        public Task<PasswordUserRecord?> FindActiveActorAsync(string rawActor, CancellationToken ct) =>
            Task.FromResult<PasswordUserRecord?>(null);
        public Task<DateTime?> GetLatestTokenCreatedAtUtcAsync(int userId, CancellationToken ct) =>
            Task.FromResult<DateTime?>(null);
        public Task<long> CreateResetTokenAsync(int userId, byte[] tokenHash, string purpose, string recipientEmail, int? requestedByUserId, string? requestedByEmail, string? requestIp, string? userAgent, DateTime createdAtUtc, DateTime expiresAtUtc, CancellationToken ct) =>
            Task.FromResult(1L);
        public Task RevokeTokenByIdAsync(long tokenId, string reason, CancellationToken ct) => Task.CompletedTask;
        public Task<ResetTokenRecord?> FindResetTokenByHashAsync(byte[] tokenHash, CancellationToken ct) =>
            Task.FromResult<ResetTokenRecord?>(null);
        public Task<bool> ConsumeResetTokenAndUpdatePasswordAsync(long tokenId, int userId, string newPasswordHash, string? usedIp, string changedBy, DateTime nowUtc, CancellationToken ct) =>
            Task.FromResult(false);
        public Task<bool> UpdatePasswordAndRevokeTokensAsync(int userId, string newPasswordHash, string changedBy, DateTime nowUtc, CancellationToken ct) =>
            Task.FromResult(false);
        public Task UpgradePasswordHashIfNeededAsync(int userId, string upgradedHash, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class NoOpEmailSender : IPasswordEmailSender
    {
        public bool IsEffectivelyEnabled => false;
        public bool AllowManualRecipientOverride => false;
        public string ResolveActiveProviderName() => "DryRun";
        public string? ResolveActiveFromEmail() => null;
        public string FormatEffectiveSubject(string subject) => subject;
        public Task<EmailNotificationResult> SendAsync(IReadOnlyList<string> toEmails, string subject, string html, string plainText, bool bypassAllowlist, CancellationToken ct) =>
            Task.FromResult(new EmailNotificationResult(false, false, null, "disabled", null, "DryRun", null, null, false));
    }

    private sealed class NoOpTelemetrySink : IPasswordTelemetrySink
    {
        public Task<long?> WriteEmailLogAsync(EmailLogInsert entry, CancellationToken ct) => Task.FromResult<long?>(null);
        public Task WriteAuditAsync(AuditLogInsert entry, CancellationToken ct) => Task.CompletedTask;
    }
}
