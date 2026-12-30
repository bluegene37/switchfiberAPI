using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SwitchReadApi.Common;
using SwitchReadApi.Configuration;
using SwitchReadApi.Services;
using Xunit;

namespace SwitchReadApi.Tests;

public sealed class IntegrationSecurityTests
{
    [Fact]
    public void IntegrationSecretProtector_EncryptsDecryptsWithAadAndMasksSecrets()
    {
        var keyB64 = Convert.ToBase64String(SHA256.HashData("protector-test-key"u8));
        var protector = new IntegrationSecretProtector(
            Options.Create(new SecurityOptions { ConfigEncryptionKey = keyB64 }),
            NullLogger<IntegrationSecretProtector>.Instance);

        Assert.True(protector.IsConfigured);

        var aad = IntegrationSecretProtector.BuildAad("Staging", "SMS", "M360", "AppSecret");
        var (ciphertext, nonce, tag) = protector.Encrypt("super-secret-value-1234", aad);

        var decrypted = protector.Decrypt(ciphertext, nonce, tag, aad);
        Assert.Equal("super-secret-value-1234", decrypted);

        var wrongAad = IntegrationSecretProtector.BuildAad("Production", "SMS", "M360", "AppSecret");
        Assert.ThrowsAny<CryptographicException>(() => protector.Decrypt(ciphertext, nonce, tag, wrongAad));

        var tamperedTag = (byte[])tag.Clone();
        tamperedTag[0] ^= 0xFF;
        Assert.ThrowsAny<CryptographicException>(() => protector.Decrypt(ciphertext, nonce, tamperedTag, aad));

        Assert.Equal("••••••••", IntegrationSecretProtector.MaskSecret("ApiKey", "short"));
        Assert.Equal("••••••••1234", IntegrationSecretProtector.MaskSecret("ApiKey", "my-secret-token-1234"));
        Assert.Equal(
            "endpoint=comm.example.net;accesskey=••••wxyz",
            IntegrationSecretProtector.MaskSecret("ConnectionString", "endpoint=https://comm.example.net/;accesskey=12345678wxyz"));
        Assert.Equal(
            "POST https://api.m360.com.ph/v3?[redacted] failed with [redacted]",
            IntegrationSecretProtector.SanitizeErrorText(
                "POST https://api.m360.com.ph/v3?secret=mysecret123 failed with superSecret99\nstack trace",
                ["superSecret99"]));
    }

    [Theory]
    [InlineData("https://127.0.0.1/api", false)]
    [InlineData("https://169.254.169.254/latest/meta-data", false)]
    [InlineData("https://10.0.0.5/api", false)]
    [InlineData("https://172.16.5.4/api", false)]
    [InlineData("https://192.168.1.10/api", false)]
    [InlineData("https://100.64.0.1/api", false)]
    [InlineData("https://[::1]/api", false)]
    [InlineData("https://localhost/api", false)]
    [InlineData("https://sub.localhost/api", false)]
    [InlineData("https://service.internal/api", false)]
    [InlineData("https://printer.local/api", false)]
    [InlineData("http://api.example.com/v1", false)]
    [InlineData("https://api.resend.com/", true)]
    public void IntegrationUrlValidator_BlocksSsrfTargetsAndAllowsPublicHttps(string url, bool expectedValid)
    {
        var ok = IntegrationUrlValidator.TryValidateHttpsBaseUrl(url, out var normalized, out var error);
        Assert.Equal(expectedValid, ok);
        if (expectedValid)
        {
            Assert.Null(error);
            Assert.StartsWith("https://", normalized, StringComparison.Ordinal);
        }
        else
        {
            Assert.NotNull(error);
        }
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("10.20.30.40", true)]
    [InlineData("172.31.255.254", true)]
    [InlineData("192.168.0.1", true)]
    [InlineData("100.127.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fc00::1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("1.1.1.1", false)]
    public void IntegrationUrlValidator_IsDisallowedIp_BlocksLoopbackLinkLocalAndPrivateCidrs(string ipStr, bool expectedDisallowed)
    {
        var ip = IPAddress.Parse(ipStr);
        Assert.Equal(expectedDisallowed, IntegrationUrlValidator.IsDisallowedIp(ip));
    }

    [Fact]
    public void ServiceOrderImageStorage_ValidateFile_EnforcesMagicBytesAndRejectsSpoofedFiles()
    {
        var storage = new ServiceOrderImageStorage(
            Options.Create(new ImagesOptions { ServiceOrderRootFolder = Path.GetTempPath(), MaxFileSizeBytes = 1024 * 1024 }),
            NullLogger<ServiceOrderImageStorage>.Instance);

        static IFormFile MakeFile(string fileName, string contentType, byte[] bytes)
        {
            var ms = new MemoryStream(bytes);
            return new FormFile(ms, 0, bytes.Length, "file", fileName)
            {
                Headers = new HeaderDictionary(),
                ContentType = contentType
            };
        }

        // Valid JPEG, PNG, WEBP, GIF, HEIC, HEIF, PDF
        Assert.Null(storage.ValidateFile(MakeFile("a.jpg", "image/jpeg", [0xFF, 0xD8, 0xFF, 0xE0, 0x00]), "image1", out _));
        Assert.Null(storage.ValidateFile(MakeFile("a.png", "image/png", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00]), "image1", out _));
        Assert.Null(storage.ValidateFile(MakeFile("a.webp", "image/webp", [.. "RIFF"u8, 0x24, 0, 0, 0, .. "WEBP"u8]), "image1", out _));
        Assert.Null(storage.ValidateFile(MakeFile("a.gif", "image/gif", [.. "GIF89a"u8, 0x01, 0x00]), "image1", out _));
        Assert.Null(storage.ValidateFile(MakeFile("a.heic", "image/heic", [0, 0, 0, 0x18, .. "ftypheic"u8]), "image1", out _));
        Assert.Null(storage.ValidateFile(MakeFile("a.heif", "image/heif", [0, 0, 0, 0x18, .. "ftypmif1"u8]), "image1", out _));
        Assert.Null(storage.ValidateFile(MakeFile("doc.pdf", "application/pdf", [.. "%PDF-1.7"u8]), "image1", out _));

        // Spoofed PNG containing executable MZ bytes or plain text
        var spoofedPng = storage.ValidateFile(MakeFile("evil.png", "image/png", [0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00]), "image1", out _);
        Assert.NotNull(spoofedPng);
        Assert.Contains("signature", spoofedPng, StringComparison.OrdinalIgnoreCase);

        // Spoofed WEBP (RIFF WAVE instead of RIFF WEBP)
        var spoofedWebp = storage.ValidateFile(MakeFile("audio.webp", "image/webp", [.. "RIFF"u8, 0x24, 0, 0, 0, .. "WAVE"u8]), "image1", out _);
        Assert.NotNull(spoofedWebp);

        // Spoofed HEIC with non-HEIF brand
        var spoofedHeic = storage.ValidateFile(MakeFile("fake.heic", "image/heic", [0, 0, 0, 0x18, .. "ftypmp42"u8]), "image1", out _);
        Assert.NotNull(spoofedHeic);

        // Disallowed MIME type
        var badMime = storage.ValidateFile(MakeFile("ok.png", "text/html", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]), "image1", out _);
        Assert.NotNull(badMime);
    }

    [Fact]
    public void AuditRequestContext_ResolveClientIp_IgnoresXForwardedForFromExternalRemoteIp()
    {
        // External remote IP attempting to spoof X-Forwarded-For must be ignored
        var externalCtx = new DefaultHttpContext();
        externalCtx.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.99");
        externalCtx.Request.Headers["X-Forwarded-For"] = "198.51.100.1, 10.0.0.1";
        Assert.Equal("203.0.113.99", AuditRequestContext.ResolveClientIp(externalCtx));

        // Loopback IPv4 proxy (IIS ARR) -> trusts first X-Forwarded-For IP
        var loopbackCtx = new DefaultHttpContext();
        loopbackCtx.Connection.RemoteIpAddress = IPAddress.Loopback;
        loopbackCtx.Request.Headers["X-Forwarded-For"] = "198.51.100.42, 127.0.0.1";
        Assert.Equal("198.51.100.42", AuditRequestContext.ResolveClientIp(loopbackCtx));

        // Loopback IPv6 proxy -> trusts first X-Forwarded-For IP
        var loopbackV6Ctx = new DefaultHttpContext();
        loopbackV6Ctx.Connection.RemoteIpAddress = IPAddress.IPv6Loopback;
        loopbackV6Ctx.Request.Headers["X-Forwarded-For"] = "198.51.100.77";
        Assert.Equal("198.51.100.77", AuditRequestContext.ResolveClientIp(loopbackV6Ctx));

        // Null RemoteIpAddress (unit tests) -> trusts X-Forwarded-For if supplied
        var nullRemoteCtx = new DefaultHttpContext();
        nullRemoteCtx.Request.Headers["X-Forwarded-For"] = "192.0.2.5";
        Assert.Equal("192.0.2.5", AuditRequestContext.ResolveClientIp(nullRemoteCtx));
    }
}
