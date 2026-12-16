using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using SwitchReadApi.Configuration;

namespace SwitchReadApi.Services;

public sealed partial class IntegrationSecretProtector
{
    private const int ExpectedKeyBytes = 32;
    private const int TagByteLength = 16;
    private const int NonceByteLength = 12;

    private readonly byte[]? _encryptionKey;
    private readonly byte[]? _tokenSigningKey;

    [GeneratedRegex(@"\?[^ \t\r\n""']+", RegexOptions.CultureInvariant)]
    private static partial Regex QueryStringRegex();

    public IntegrationSecretProtector(
        IOptions<SecurityOptions> options,
        ILogger<IntegrationSecretProtector> logger)
    {
        var rawKey = options.Value.ConfigEncryptionKey?.Trim();
        if (string.IsNullOrWhiteSpace(rawKey))
        {
            logger.LogWarning("Security:ConfigEncryptionKey is not configured. Admin integration settings endpoints will return 503 until configured.");
            return;
        }

        byte[]? masterBytes = null;
        try
        {
            masterBytes = Convert.FromBase64String(rawKey);
            if (masterBytes.Length != ExpectedKeyBytes)
            {
                logger.LogWarning(
                    "Security:ConfigEncryptionKey must decode to {ExpectedBytes} bytes (got {ActualBytes}). Admin integration settings endpoints will return 503.",
                    ExpectedKeyBytes,
                    masterBytes.Length);
                return;
            }

            _encryptionKey = new byte[ExpectedKeyBytes];
            HKDF.DeriveKey(
                HashAlgorithmName.SHA256,
                masterBytes,
                _encryptionKey,
                salt: default,
                info: "switchfiber-integration-secrets-v1"u8);

            _tokenSigningKey = new byte[ExpectedKeyBytes];
            HKDF.DeriveKey(
                HashAlgorithmName.SHA256,
                masterBytes,
                _tokenSigningKey,
                salt: default,
                info: "switchfiber-settings-token-v1"u8);
        }
        catch (FormatException)
        {
            logger.LogWarning("Security:ConfigEncryptionKey is not valid Base64. Admin integration settings endpoints will return 503.");
        }
        finally
        {
            if (masterBytes is not null)
            {
                CryptographicOperations.ZeroMemory(masterBytes);
            }
        }
    }

    public bool IsConfigured => _encryptionKey is not null && _tokenSigningKey is not null;

    public static string BuildAad(string environmentName, string category, string provider, string secretKey) =>
        $"{environmentName}|{category}|{provider}|{secretKey}";

    public (byte[] Ciphertext, byte[] Nonce, byte[] AuthTag) Encrypt(string plaintext, string aad)
    {
        if (_encryptionKey is null)
        {
            throw new InvalidOperationException("Security:ConfigEncryptionKey is not configured.");
        }

        var plainBytes = Encoding.UTF8.GetBytes(plaintext);
        var nonce = new byte[NonceByteLength];
        RandomNumberGenerator.Fill(nonce);

        var ciphertext = new byte[plainBytes.Length];
        var tag = new byte[TagByteLength];
        var aadBytes = Encoding.UTF8.GetBytes(aad);

        try
        {
            using var aes = new AesGcm(_encryptionKey, TagByteLength);
            aes.Encrypt(nonce, plainBytes, ciphertext, tag, aadBytes);
            return (ciphertext, nonce, tag);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    public string Decrypt(byte[] ciphertext, byte[] nonce, byte[] authTag, string aad)
    {
        if (_encryptionKey is null)
        {
            throw new InvalidOperationException("Security:ConfigEncryptionKey is not configured.");
        }

        if (nonce.Length != NonceByteLength || authTag.Length != TagByteLength)
        {
            throw new CryptographicException("Invalid nonce or authentication tag length.");
        }

        var plainBytes = new byte[ciphertext.Length];
        var aadBytes = Encoding.UTF8.GetBytes(aad);
        try
        {
            using var aes = new AesGcm(_encryptionKey, TagByteLength);
            aes.Decrypt(nonce, ciphertext, authTag, plainBytes, aadBytes);
            return Encoding.UTF8.GetString(plainBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    public byte[] ComputeTokenMac(ReadOnlySpan<byte> data)
    {
        if (_tokenSigningKey is null)
        {
            throw new InvalidOperationException("Security:ConfigEncryptionKey is not configured.");
        }

        return HMACSHA256.HashData(_tokenSigningKey, data);
    }

    public bool VerifyTokenMac(ReadOnlySpan<byte> data, ReadOnlySpan<byte> providedMac)
    {
        if (_tokenSigningKey is null)
        {
            return false;
        }

        var expected = HMACSHA256.HashData(_tokenSigningKey, data);
        return CryptographicOperations.FixedTimeEquals(expected, providedMac);
    }

    public static string MaskSecret(string secretKey, string? value)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed))
        {
            return string.Empty;
        }

        if (string.Equals(secretKey, "ConnectionString", StringComparison.OrdinalIgnoreCase))
        {
            string? host = null;
            string? keyTail = null;

            foreach (var segment in trimmed.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var eq = segment.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                var k = segment[..eq].Trim();
                var v = segment[(eq + 1)..].Trim();
                if (string.Equals(k, "endpoint", StringComparison.OrdinalIgnoreCase) &&
                    Uri.TryCreate(v, UriKind.Absolute, out var uri) &&
                    !string.IsNullOrWhiteSpace(uri.Host))
                {
                    host = uri.Host;
                }
                else if (string.Equals(k, "accesskey", StringComparison.OrdinalIgnoreCase) && v.Length >= 8)
                {
                    keyTail = v[^4..];
                }
            }

            if (!string.IsNullOrWhiteSpace(host))
            {
                var masked = keyTail is not null
                    ? $"endpoint={host};accesskey=••••{keyTail}"
                    : $"endpoint={host};accesskey=••••";
                return masked.Length <= 64 ? masked : masked[..64];
            }
        }

        if (trimmed.Length < 8)
        {
            return "••••••••";
        }

        var result = $"••••••••{trimmed[^4..]}";
        return result.Length <= 64 ? result : result[..64];
    }

    public static string SanitizeErrorText(string? raw, IEnumerable<string?>? secretsToScrub = null)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "Request failed.";
        }

        var firstLine = raw
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault()?.Trim() ?? "Request failed.";

        var scrubbed = QueryStringRegex().Replace(firstLine, "?[redacted]");

        if (secretsToScrub is not null)
        {
            foreach (var secret in secretsToScrub)
            {
                var trimmed = secret?.Trim();
                if (!string.IsNullOrEmpty(trimmed) && trimmed.Length >= 6)
                {
                    scrubbed = scrubbed.Replace(trimmed, "[redacted]", StringComparison.Ordinal);
                }
            }
        }

        return scrubbed.Length <= 400 ? scrubbed : scrubbed[..400];
    }
}
