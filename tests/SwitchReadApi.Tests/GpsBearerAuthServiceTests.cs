using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SwitchReadApi.Configuration;
using SwitchReadApi.Services;
using Xunit;

namespace SwitchReadApi.Tests;

public sealed class GpsBearerAuthServiceTests
{
    [Fact]
    public async Task ValidateToken_JwksFetchCachesAndRefreshesOnUnknownKid()
    {
        using var rsa1 = RSA.Create(2048);
        using var rsa2 = RSA.Create(2048);
        var activeKid = "kid-1";
        var activeRsa = rsa1;
        var fetchCount = 0;

        var handler = new StubHttpMessageHandler(_ =>
        {
            fetchCount++;
            var p = activeRsa.ExportParameters(includePrivateParameters: false);
            var jwksJson = JsonSerializer.Serialize(new
            {
                keys = new[]
                {
                    new
                    {
                        kty = "RSA",
                        use = "sig",
                        alg = "RS256",
                        kid = activeKid,
                        n = WebEncoders.Base64UrlEncode(p.Modulus!),
                        e = WebEncoders.Base64UrlEncode(p.Exponent!)
                    }
                }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(jwksJson, Encoding.UTF8, "application/json")
            };
        });

        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var service = CreateService(
            new GpsAuthOptions
            {
                JwksUrl = "http://127.0.0.1:18083/.well-known/jwks.json",
                PublicKeyPemPath = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.pem"),
                JwksCacheSeconds = 300
            },
            handler,
            clock);

        var tok1 = MintRs256(rsa1, "kid-1", clock.GetUtcNow().AddHours(1));
        Assert.True((await service.ValidateTokenAsync(tok1, CancellationToken.None)).Valid);
        Assert.True((await service.ValidateTokenAsync(tok1, CancellationToken.None)).Valid);
        Assert.Equal(1, fetchCount);

        // Rotate key and advance beyond 10s force-refresh throttle
        activeKid = "kid-2";
        activeRsa = rsa2;
        clock.Advance(TimeSpan.FromSeconds(15));

        var tok2 = MintRs256(rsa2, "kid-2", clock.GetUtcNow().AddHours(1));
        var res2 = await service.ValidateTokenAsync(tok2, CancellationToken.None);
        Assert.True(res2.Valid);
        Assert.Equal(2, fetchCount);
    }

    [Fact]
    public async Task ValidateToken_FallsBackToPemWhenJwksUnavailable()
    {
        using var rsa = RSA.Create(2048);
        var tempPem = Path.Combine(Path.GetTempPath(), $"gps-test-{Guid.NewGuid():N}.pem");
        await File.WriteAllTextAsync(tempPem, rsa.ExportSubjectPublicKeyInfoPem());

        try
        {
            var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway));
            var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
            var service = CreateService(
                new GpsAuthOptions
                {
                    JwksUrl = "http://127.0.0.1:18083/.well-known/jwks.json",
                    PublicKeyPemPath = tempPem
                },
                handler,
                clock);

            var token = MintRs256(rsa, "any-kid", clock.GetUtcNow().AddHours(1));
            var result = await service.ValidateTokenAsync(token, CancellationToken.None);
            Assert.True(result.Valid);
            Assert.Equal(42, result.Claims?.UserId);
        }
        finally
        {
            File.Delete(tempPem);
        }
    }

    [Fact]
    public async Task ValidateToken_Returns503WhenBothJwksAndPemUnavailable()
    {
        using var rsa = RSA.Create(2048);
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var service = CreateService(
            new GpsAuthOptions
            {
                JwksUrl = "http://127.0.0.1:18083/.well-known/jwks.json",
                PublicKeyPemPath = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.pem")
            },
            handler,
            clock);

        var token = MintRs256(rsa, "kid-1", clock.GetUtcNow().AddHours(1));
        var result = await service.ValidateTokenAsync(token, CancellationToken.None);
        Assert.False(result.Valid);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, result.FailureStatusCode);
    }

    [Fact]
    public async Task ValidateToken_Hs256OptionalFallbackWorks()
    {
        const string secret = "super-secret-signing-key-at-least-32-bytes-long";
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var service = CreateService(
            new GpsAuthOptions { Hs256SigningKey = secret },
            new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)),
            clock);

        var headerB64 = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new { alg = "HS256", typ = "JWT" }));
        var payloadB64 = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new
        {
            aud = "switch-api",
            sub = "42",
            email = "tech@switchfiber.ph",
            unique_name = "tech42",
            exp = clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds()
        }));
        var sig = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.ASCII.GetBytes($"{headerB64}.{payloadB64}"));
        var jwt = $"{headerB64}.{payloadB64}.{WebEncoders.Base64UrlEncode(sig)}";

        var result = await service.ValidateTokenAsync(jwt, CancellationToken.None);
        Assert.True(result.Valid);
        Assert.Equal(42, result.Claims?.UserId);
        Assert.Equal("tech@switchfiber.ph", result.Claims?.Email);

        // Missing or disallowed audience on HS256 must be rejected
        var badAudPayload = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new
        {
            aud = "other-service",
            sub = "42",
            exp = clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds()
        }));
        var badAudSig = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.ASCII.GetBytes($"{headerB64}.{badAudPayload}"));
        var badAudJwt = $"{headerB64}.{badAudPayload}.{WebEncoders.Base64UrlEncode(badAudSig)}";

        var badAudResult = await service.ValidateTokenAsync(badAudJwt, CancellationToken.None);
        Assert.False(badAudResult.Valid);
        Assert.Equal(StatusCodes.Status401Unauthorized, badAudResult.FailureStatusCode);
    }

    [Fact]
    public async Task ValidateToken_RejectsAlgNoneAndFutureNbfWith401()
    {
        using var rsa = RSA.Create(2048);
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var service = CreateService(
            new GpsAuthOptions { PublicKeyPem = rsa.ExportSubjectPublicKeyInfoPem() },
            new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)),
            clock);

        var algNoneHeader = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new { alg = "none", typ = "JWT" }));
        var algNonePayload = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new
        {
            sub = "tech@switchfiber.ph",
            aud = "switch-api",
            exp = clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds()
        }));
        var algNoneToken = $"{algNoneHeader}.{algNonePayload}.{WebEncoders.Base64UrlEncode("x"u8.ToArray())}";

        var algNoneRes = await service.ValidateTokenAsync(algNoneToken, CancellationToken.None);
        Assert.False(algNoneRes.Valid);
        Assert.Equal(StatusCodes.Status401Unauthorized, algNoneRes.FailureStatusCode);

        var futureNbfToken = MintRs256(
            rsa,
            "kid-1",
            clock.GetUtcNow().AddHours(1),
            notBeforeUtc: clock.GetUtcNow().AddMinutes(5));
        var nbfRes = await service.ValidateTokenAsync(futureNbfToken, CancellationToken.None);
        Assert.False(nbfRes.Valid);
        Assert.Equal(StatusCodes.Status401Unauthorized, nbfRes.FailureStatusCode);
    }

    private static GpsBearerAuthService CreateService(
        GpsAuthOptions options,
        HttpMessageHandler handler,
        TimeProvider clock)
    {
        return new GpsBearerAuthService(
            Options.Create(options),
            new StubHttpClientFactory(handler),
            new StubHostEnvironment("Staging"),
            NullLogger<GpsBearerAuthService>.Instance,
            clock);
    }

    private static string MintRs256(
        RSA rsa,
        string kid,
        DateTimeOffset exp,
        DateTimeOffset? notBeforeUtc = null)
    {
        var header = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "JWT", kid }));
        var payloadObj = new Dictionary<string, object?>
        {
            ["aud"] = "powersync",
            ["sub"] = "tech@switchfiber.ph",
            ["user_id"] = 42,
            ["email"] = "tech@switchfiber.ph",
            ["exp"] = exp.ToUnixTimeSeconds()
        };
        if (notBeforeUtc.HasValue)
        {
            payloadObj["nbf"] = notBeforeUtc.Value.ToUnixTimeSeconds();
        }

        var payload = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(payloadObj));
        var sig = rsa.SignData(Encoding.ASCII.GetBytes($"{header}.{payload}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{header}.{payload}.{WebEncoders.Base64UrlEncode(sig)}";
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_responder(request));
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;

        public StubHttpClientFactory(HttpMessageHandler handler)
        {
            _handler = handler;
        }

        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }

    private sealed class StubHostEnvironment : IHostEnvironment
    {
        public StubHostEnvironment(string environmentName)
        {
            EnvironmentName = environmentName;
        }

        public string EnvironmentName { get; set; }
        public string ApplicationName { get; set; } = "SwitchReadApi.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now;

        public ManualTimeProvider(DateTimeOffset initialUtc)
        {
            _now = initialUtc;
        }

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }
}
