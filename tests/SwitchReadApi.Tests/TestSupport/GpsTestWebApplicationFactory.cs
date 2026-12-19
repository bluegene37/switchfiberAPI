using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using SwitchReadApi.Configuration;
using SwitchReadApi.Services;

namespace SwitchReadApi.Tests.TestSupport;

public sealed class GpsTestWebApplicationFactory : WebApplicationFactory<Program>
{
    public const string TestKid = "test-gps-rs256-1";

    private readonly RSA _rsa = RSA.Create(2048);
    private readonly RSA _wrongRsa = RSA.Create(2048);

    public InMemoryGpsRepository Repository { get; } = new();
    public string PublicKeyPem { get; }

    public GpsTestWebApplicationFactory()
    {
        PublicKeyPem = _rsa.ExportSubjectPublicKeyInfoPem();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Staging");

        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] =
                    "Server=127.0.0.1;Database=SWITCH_Test;User Id=test;Password=test;TrustServerCertificate=True;",
                ["GpsAuth:Enabled"] = "true",
                ["GpsAuth:RequireBearerForMobile"] = "true",
                ["GpsAuth:PublicKeyPem"] = PublicKeyPem,
                ["GpsAuth:AllowedAudiences:0"] = "switch-api",
                ["GpsAuth:AllowedAudiences:1"] = "powersync",
                ["GpsAuth:ClockSkewSeconds"] = "0"
            });
        });

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IHostedService>();
            services.Configure<GpsAuthOptions>(opts =>
            {
                opts.Enabled = true;
                opts.RequireBearerForMobile = true;
                opts.PublicKeyPem = PublicKeyPem;
                opts.AllowedAudiences = ["switch-api", "powersync"];
                opts.ClockSkewSeconds = 0;
            });
            services.RemoveAll<IGpsRepository>();
            services.AddSingleton<IGpsRepository>(Repository);
        });
    }

    public string MintRs256Token(
        int userId = 42,
        string email = "tech@switchfiber.ph",
        string audience = "switch-api",
        string kid = TestKid,
        DateTimeOffset? expiresAtUtc = null,
        DateTimeOffset? notBeforeUtc = null,
        bool signWithWrongKey = false,
        string alg = "RS256",
        string? subject = null)
    {
        var now = DateTimeOffset.UtcNow;
        var exp = (expiresAtUtc ?? now.AddHours(1)).ToUnixTimeSeconds();
        var nbf = notBeforeUtc?.ToUnixTimeSeconds();

        var header = new Dictionary<string, object?>
        {
            ["alg"] = alg,
            ["typ"] = "JWT",
            ["kid"] = kid
        };

        var payload = new Dictionary<string, object?>
        {
            ["aud"] = audience,
            ["sub"] = subject ?? email,
            ["uid"] = userId,
            ["email"] = email,
            ["username"] = $"tech{userId}",
            ["iat"] = now.AddMinutes(-5).ToUnixTimeSeconds(),
            ["exp"] = exp
        };
        if (nbf.HasValue)
        {
            payload["nbf"] = nbf.Value;
        }

        var headerB64 = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(header));
        var payloadB64 = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(payload));
        var signingInput = Encoding.ASCII.GetBytes($"{headerB64}.{payloadB64}");

        if (string.Equals(alg, "none", StringComparison.OrdinalIgnoreCase))
        {
            var fakeSig = WebEncoders.Base64UrlEncode("none"u8.ToArray());
            return $"{headerB64}.{payloadB64}.{fakeSig}";
        }

        var signer = signWithWrongKey ? _wrongRsa : _rsa;
        var signature = signer.SignData(signingInput, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{headerB64}.{payloadB64}.{WebEncoders.Base64UrlEncode(signature)}";
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            _rsa.Dispose();
            _wrongRsa.Dispose();
        }
    }
}
