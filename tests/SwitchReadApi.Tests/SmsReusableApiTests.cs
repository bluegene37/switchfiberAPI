using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SwitchReadApi.Audit;
using SwitchReadApi.Common;
using SwitchReadApi.Configuration;
using SwitchReadApi.Data;
using SwitchReadApi.Endpoints;
using SwitchReadApi.Services;
using Xunit;

namespace SwitchReadApi.Tests;

public sealed class SmsReusableApiTests
{
    [Theory]
    [InlineData("09171234567", true, "09171234567")]
    [InlineData("+639171234567", true, "09171234567")]
    [InlineData("639171234567", true, "09171234567")]
    [InlineData("9171234567", true, "09171234567")]
    [InlineData("0917-123-4567", true, "09171234567")]
    [InlineData("+63 917 123 4567", true, "09171234567")]
    [InlineData("", false, "")]
    [InlineData(null, false, "")]
    [InlineData("08171234567", false, "")]
    [InlineData("12345", false, "")]
    [InlineData("091712345678", false, "")]
    public void TryNormalizePhilippineMobile_HandlesValidAndInvalidInputs(string? input, bool expectedOk, string expectedNormalized)
    {
        var ok = SmsTextHelper.TryNormalizePhilippineMobile(input, out var normalized);
        Assert.Equal(expectedOk, ok);
        if (expectedOk)
        {
            Assert.Equal(expectedNormalized, normalized);
        }
    }

    [Fact]
    public void TryExtractTemplateParameters_ConvertsScalarsAndNull()
    {
        using var doc = JsonDocument.Parse("""
            {
              "name": "Juan",
              "count": 3,
              "amount": 1250.50,
              "active": true,
              "disabled": false,
              "emptyNote": null
            }
            """);

        var raw = doc.RootElement.EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value);

        var ok = SmsTextHelper.TryExtractTemplateParameters(raw, out var normalized, out var errors);

        Assert.True(ok);
        Assert.Empty(errors);
        Assert.Equal("Juan", normalized["name"]);
        Assert.Equal("Juan", normalized["NAME"]);
        Assert.Equal("3", normalized["count"]);
        Assert.Equal("1250.50", normalized["amount"]);
        Assert.Equal("true", normalized["active"]);
        Assert.Equal("false", normalized["disabled"]);
        Assert.Equal(string.Empty, normalized["emptyNote"]);
    }

    [Fact]
    public void TryExtractTemplateParameters_RejectsObjectsArraysInvalidKeysAndOverflow()
    {
        using var objDoc = JsonDocument.Parse("""
            {
              "nestedObj": { "a": 1 },
              "nestedArr": [1, 2],
              "bad key!": "value",
              "tooLong": "__PLACEHOLDER__"
            }
            """.Replace("__PLACEHOLDER__", new string('x', 501)));

        var raw = objDoc.RootElement.EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value);

        var ok = SmsTextHelper.TryExtractTemplateParameters(raw, out _, out var errors);

        Assert.False(ok);
        Assert.True(errors.ContainsKey("parameters.nestedObj"));
        Assert.True(errors.ContainsKey("parameters.nestedArr"));
        Assert.True(errors.ContainsKey("parameters"));
        Assert.True(errors.ContainsKey("parameters.tooLong"));

        using var scalarDoc = JsonDocument.Parse("\"v\"");
        var tooMany = Enumerable.Range(1, 51)
            .ToDictionary(i => $"k{i}", _ => scalarDoc.RootElement.Clone());

        var okTooMany = SmsTextHelper.TryExtractTemplateParameters(tooMany, out _, out var manyErrors);
        Assert.False(okTooMany);
        Assert.True(manyErrors.ContainsKey("parameters"));
    }

    [Fact]
    public void RenderTemplate_ReplacesCaseInsensitivelyReportsMissingAndRespectsSpacing()
    {
        var parameters = new Dictionary<string, string>
        {
            ["Name"] = "Maria",
            ["OTP"] = "482910",
            ["note"] = string.Empty
        };

        var result = SmsTextHelper.RenderTemplate(
            "Hi {{name}}, code {{ otp }}. Note: {{note}}. {{missingA}} / {{MissingA}} / {{missingB}}",
            parameters,
            collapseInlineSpaces: true);

        Assert.Equal("Hi Maria, code 482910. Note: . {{missingA}} / {{MissingA}} / {{missingB}}", result.RenderedText);
        Assert.Equal(3, result.ReplacedCount);
        Assert.Equal(["missingA", "missingB"], result.MissingPlaceholders);

        var collapsedLines = SmsTextHelper.RenderTemplate(
            "Line1   {{name}}  !\r\n  Line2   {{otp}}   ",
            parameters,
            collapseInlineSpaces: true);
        Assert.Equal("Line1 Maria !\nLine2 482910", collapsedLines.RenderedText);

        var preservedSpacing = SmsTextHelper.RenderTemplate(
            "Hi  {{name}},   code:  {{otp}}",
            parameters,
            collapseInlineSpaces: false);
        Assert.Equal("Hi  Maria,   code:  482910", preservedSpacing.RenderedText);
        Assert.Empty(preservedSpacing.MissingPlaceholders);
    }

    [Fact]
    public void AnalyzeSegments_DistinguishesGsm7ExtensionAndUcs2()
    {
        var gsmSingle = SmsTextHelper.AnalyzeSegments(new string('A', 160));
        Assert.Equal("GSM7", gsmSingle.Encoding);
        Assert.Equal(1, gsmSingle.SegmentCount);
        Assert.False(gsmSingle.HasNonGsm7);

        var gsmMulti = SmsTextHelper.AnalyzeSegments(new string('A', 161));
        Assert.Equal("GSM7", gsmMulti.Encoding);
        Assert.Equal(2, gsmMulti.SegmentCount);
        Assert.Equal(153, gsmMulti.MaxPerSegment);

        // Extension chars like '[' and ']' count as 2 septets each in GSM-7.
        var gsmExt = SmsTextHelper.AnalyzeSegments(new string('A', 159) + "[]");
        Assert.Equal("GSM7", gsmExt.Encoding);
        Assert.Equal(163, gsmExt.SeptetCount);
        Assert.Equal(2, gsmExt.SegmentCount);

        var ucsPeso = SmsTextHelper.AnalyzeSegments("Balance due: ₱1,500.00");
        Assert.Equal("UCS2", ucsPeso.Encoding);
        Assert.True(ucsPeso.HasNonGsm7);
        Assert.Equal(1, ucsPeso.SegmentCount);

        var ucsSmartQuote = SmsTextHelper.AnalyzeSegments("Hello \u201Cworld\u201D " + new string('a', 60));
        Assert.Equal("UCS2", ucsSmartQuote.Encoding);
        Assert.Equal(2, ucsSmartQuote.SegmentCount);

        var ucsEmoji = SmsTextHelper.AnalyzeSegments("Thanks \uD83D\uDE0A");
        Assert.Equal("UCS2", ucsEmoji.Encoding);
        Assert.True(ucsEmoji.HasNonGsm7);
    }

    [Fact]
    public void AuthHelpers_ExtractApiKeyDetectAdminAndBuildServiceActor()
    {
        var ctxBoth = new DefaultHttpContext();
        ctxBoth.Request.Headers["X-Sms-Api-Key"] = "  key-header  ";
        ctxBoth.Request.Headers["Authorization"] = "Bearer key-bearer";
        Assert.True(SmsEndpoints.TryExtractSmsApiKey(ctxBoth.Request.Headers, out var extracted));
        Assert.Equal("key-header", extracted);

        var ctxBearer = new DefaultHttpContext();
        ctxBearer.Request.Headers["Authorization"] = "bearer my-secret-token";
        Assert.True(SmsEndpoints.TryExtractSmsApiKey(ctxBearer.Request.Headers, out var bearerKey));
        Assert.Equal("my-secret-token", bearerKey);

        var ctxNone = new DefaultHttpContext();
        ctxNone.Request.Headers["Authorization"] = "Basic abc123";
        Assert.False(SmsEndpoints.TryExtractSmsApiKey(ctxNone.Request.Headers, out _));

        var adminBySource = new DefaultHttpContext();
        adminBySource.Request.Headers["X-App-Source"] = "ADMIN_PORTAL";
        Assert.True(SmsEndpoints.IsAdminPortalRequest(adminBySource));

        var adminByOrigin = new DefaultHttpContext();
        adminByOrigin.Request.Headers["Origin"] = "https://admin.switchfiber.ph";
        Assert.True(SmsEndpoints.IsAdminPortalRequest(adminByOrigin));

        var external = new DefaultHttpContext();
        external.Request.Headers["X-App-Source"] = "EXTERNAL_API";
        external.Request.Headers["Origin"] = "https://billing.internal";
        Assert.False(SmsEndpoints.IsAdminPortalRequest(external));

        var actorClientOnly = SmsEndpoints.BuildServiceCallerActor("billing-app\r\n", null);
        Assert.Null(actorClientOnly.ActorId);
        Assert.Equal("service:billing-app", actorClientOnly.ActorEmail);
        Assert.Equal("billing-app", actorClientOnly.ActorName);

        var actorWithEmail = SmsEndpoints.BuildServiceCallerActor("billing-app", "ops@example.com");
        Assert.Equal("ops@example.com", actorWithEmail.ActorEmail);
        Assert.Equal("billing-app", actorWithEmail.ActorName);

        var actorDefault = SmsEndpoints.BuildServiceCallerActor(null, null);
        Assert.Equal("api-key@system", actorDefault.ActorEmail);
        Assert.Equal("API Key Client", actorDefault.ActorName);
    }

    [Fact]
    public void PreCacheApiKeyHelpers_GateSmsRoutesAndSkipWebhooksAndOptions()
    {
        static DefaultHttpContext MakeCtx(string method, string path, string? smsKey = null, string? auth = null)
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Method = method;
            ctx.Request.Path = path;
            if (smsKey is not null) ctx.Request.Headers["X-Sms-Api-Key"] = smsKey;
            if (auth is not null) ctx.Request.Headers["Authorization"] = auth;
            return ctx;
        }

        Assert.True(SmsEndpoints.RequiresPreCacheApiKeyCheck(MakeCtx("GET", "/api/v2/sms/templates").Request));
        Assert.True(SmsEndpoints.RequiresPreCacheApiKeyCheck(MakeCtx("POST", "/api/v2/sms/send").Request));
        Assert.False(SmsEndpoints.RequiresPreCacheApiKeyCheck(MakeCtx("OPTIONS", "/api/v2/sms/templates").Request));
        Assert.False(SmsEndpoints.RequiresPreCacheApiKeyCheck(MakeCtx("POST", "/api/v2/sms/webhooks/m360").Request));
        Assert.False(SmsEndpoints.RequiresPreCacheApiKeyCheck(MakeCtx("GET", "/api/v2/health").Request));

        var blankOpts = new SmsOptions { InternalApiKey = string.Empty };
        Assert.True(SmsEndpoints.IsValidApiKeyIfConfigured(MakeCtx("GET", "/api/v2/sms/templates").Request.Headers, blankOpts));

        var keyOpts = new SmsOptions { InternalApiKey = "unit-test-sms-key" };
        Assert.True(SmsEndpoints.IsValidApiKeyIfConfigured(MakeCtx("GET", "/api/v2/sms/templates", smsKey: "unit-test-sms-key").Request.Headers, keyOpts));
        Assert.True(SmsEndpoints.IsValidApiKeyIfConfigured(MakeCtx("GET", "/api/v2/sms/templates", auth: "Bearer unit-test-sms-key").Request.Headers, keyOpts));
        Assert.False(SmsEndpoints.IsValidApiKeyIfConfigured(MakeCtx("GET", "/api/v2/sms/templates").Request.Headers, keyOpts));
        Assert.False(SmsEndpoints.IsValidApiKeyIfConfigured(MakeCtx("GET", "/api/v2/sms/templates", smsKey: "wrong-key").Request.Headers, keyOpts));
    }

    [Fact]
    public async Task ValidateSmsAccessAsync_EnforcesApiKeyAndAdminPortalRules()
    {
        var db = CreateDummySqlFactory();
        var userCache = new AuditUserCache(
            db,
            Options.Create(new AuditOptions { UserCacheMinutes = 5 }),
            NullLogger<AuditUserCache>.Instance);

        var optsWithKey = new SmsOptions
        {
            InternalApiKey = "super-secret-sms-key",
            RequireActiveActor = true
        };

        // 1. Valid X-Sms-Api-Key without actor header => allowed service caller
        var ctxService = new DefaultHttpContext();
        ctxService.Request.Headers["X-Sms-Api-Key"] = "super-secret-sms-key";
        ctxService.Request.Headers["X-Client-Name"] = "billing-app";
        var resService = await SmsEndpoints.ValidateSmsAccessAsync(ctxService, db, userCache, optsWithKey, requireActiveActor: true, CancellationToken.None);
        Assert.True(resService.Allowed);
        Assert.True(resService.AuthenticatedViaApiKey);
        Assert.Equal("service:billing-app", resService.Actor.ActorEmail);
        Assert.Equal("billing-app", resService.Actor.ActorName);

        // 2. Valid Authorization: Bearer <key> without actor header => allowed service caller
        var ctxBearer = new DefaultHttpContext();
        ctxBearer.Request.Headers["Authorization"] = "Bearer super-secret-sms-key";
        var resBearer = await SmsEndpoints.ValidateSmsAccessAsync(ctxBearer, db, userCache, optsWithKey, requireActiveActor: true, CancellationToken.None);
        Assert.True(resBearer.Allowed);
        Assert.True(resBearer.AuthenticatedViaApiKey);
        Assert.Equal("api-key@system", resBearer.Actor.ActorEmail);

        // 3. Invalid or missing key when InternalApiKey configured => 401
        var ctxWrongKey = new DefaultHttpContext();
        ctxWrongKey.Request.Headers["X-Sms-Api-Key"] = "wrong-key";
        var resWrong = await SmsEndpoints.ValidateSmsAccessAsync(ctxWrongKey, db, userCache, optsWithKey, requireActiveActor: true, CancellationToken.None);
        Assert.False(resWrong.Allowed);
        Assert.Equal(StatusCodes.Status401Unauthorized, ((IStatusCodeHttpResult)resWrong.FailureResult!).StatusCode);

        var ctxMissingKey = new DefaultHttpContext();
        var resMissingKey = await SmsEndpoints.ValidateSmsAccessAsync(ctxMissingKey, db, userCache, optsWithKey, requireActiveActor: true, CancellationToken.None);
        Assert.False(resMissingKey.Allowed);
        Assert.Equal(StatusCodes.Status401Unauthorized, ((IStatusCodeHttpResult)resMissingKey.FailureResult!).StatusCode);

        // 4. Valid key + ADMIN_PORTAL + missing actor header => 403
        var ctxAdmin = new DefaultHttpContext();
        ctxAdmin.Request.Headers["X-Sms-Api-Key"] = "super-secret-sms-key";
        ctxAdmin.Request.Headers["X-App-Source"] = "ADMIN_PORTAL";
        var resAdmin = await SmsEndpoints.ValidateSmsAccessAsync(ctxAdmin, db, userCache, optsWithKey, requireActiveActor: true, CancellationToken.None);
        Assert.False(resAdmin.Allowed);
        Assert.Equal(StatusCodes.Status403Forbidden, ((IStatusCodeHttpResult)resAdmin.FailureResult!).StatusCode);

        // 5. Blank InternalApiKey + missing actor header => 403
        var optsNoKey = new SmsOptions
        {
            InternalApiKey = string.Empty,
            RequireActiveActor = true
        };
        var ctxNoKey = new DefaultHttpContext();
        var resNoKey = await SmsEndpoints.ValidateSmsAccessAsync(ctxNoKey, db, userCache, optsNoKey, requireActiveActor: true, CancellationToken.None);
        Assert.False(resNoKey.Allowed);
        Assert.Equal(StatusCodes.Status403Forbidden, ((IStatusCodeHttpResult)resNoKey.FailureResult!).StatusCode);
    }

    [Fact]
    public async Task SendSingleAsync_ForceDryRun_LogsWithoutCallingHttpClient()
    {
        var db = CreateDummySqlFactory();
        var protector = new IntegrationSecretProtector(
            Options.Create(new SecurityOptions()),
            NullLogger<IntegrationSecretProtector>.Instance);
        var auditWriter = new AuditWriter(
            db,
            new NoOpOutputCacheStore(),
            NullLogger<AuditWriter>.Instance);
        var smsOptions = new SmsOptions
        {
            Enabled = true,
            Provider = "Itexmo",
            DryRun = false,
            Itexmo = new ItexmoSmsOptions
            {
                Email = "itexmo@example.com",
                Password = "secret",
                ApiCode = "PR-TEST-123"
            }
        };
        var configStore = new IntegrationConfigStore(
            Options.Create(new EmailOptions()),
            Options.Create(new ResendOptions()),
            Options.Create(smsOptions),
            db,
            protector,
            auditWriter,
            new HostingEnvironment { EnvironmentName = "Staging" },
            NullLogger<IntegrationConfigStore>.Instance);

        var smsService = new SmsService(
            new ThrowingHttpClientFactory(),
            configStore,
            NullLogger<SmsService>.Instance);

        var result = await smsService.SendSingleAsync("09171234567", "Test safe dry run", CancellationToken.None, forceDryRun: true);

        Assert.True(result.Success);
        Assert.True(result.IsDryRun);
        Assert.Equal("DRY_RUN", result.Status);
        Assert.Equal("Itexmo", result.Provider);
        Assert.Contains("dryRun=true", result.Warning, StringComparison.OrdinalIgnoreCase);
    }

    private static SqlConnectionFactory CreateDummySqlFactory()
    {
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] =
                    "Server=127.0.0.1,1433;Database=SWITCH_UnitTest;User Id=u;Password=p;TrustServerCertificate=True;Connect Timeout=1;"
            })
            .Build();

        return new SqlConnectionFactory(cfg, Options.Create(new DatabaseOptions { ConnectTimeoutSeconds = 1, MinPoolSize = 0, MaxPoolSize = 1 }));
    }

    private sealed class ThrowingHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            throw new InvalidOperationException($"HTTP client '{name}' must not be invoked during dryRun=true.");
    }

    private sealed class NoOpOutputCacheStore : IOutputCacheStore
    {
        public ValueTask EvictByTagAsync(string tag, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken) => ValueTask.FromResult<byte[]?>(null);
        public ValueTask SetAsync(string key, byte[] value, string[]? tags, TimeSpan validFor, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }
}
