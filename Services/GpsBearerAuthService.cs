using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SwitchReadApi.Configuration;

namespace SwitchReadApi.Services;

public sealed record GpsTokenClaims(
    int? UserId,
    string? Email,
    string? Username,
    string Subject,
    long ExpiresAtUnix);

public sealed record GpsBearerValidationResult(
    bool Valid,
    bool WasProvided,
    GpsTokenClaims? Claims,
    int FailureStatusCode,
    string? FailureTitle,
    string? FailureDetail);

public sealed class GpsBearerAuthService
{
    public const string ClaimsItemKey = "SwitchReadApi.GpsTokenClaims";
    public const string JwksHttpClientName = "GpsAuthJwks";

    private const string ProdDefaultJwksUrl = "http://127.0.0.1:8081/.well-known/jwks.json";
    private const string ProdDefaultPublicKeyPemPath = @"C:\powersync\keys\public.pem";
    private const string StagingDefaultJwksUrl = "http://127.0.0.1:8083/.well-known/jwks.json";
    private const string StagingDefaultPublicKeyPemPath = @"C:\powersync-staging\keys\public.pem";
    private const int ForceRefreshThrottleSeconds = 10;
    private const int FallbackCacheSeconds = 15;
    private const int MaxNbfFutureSkewSeconds = 30;

    private static readonly string[] DefaultAllowedAudiences = ["switch-api", "powersync"];

    private readonly GpsAuthOptions _options;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<GpsBearerAuthService> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly string _jwksUrl;
    private readonly string _publicKeyPemPath;
    private readonly HashSet<string> _allowedAudiences;
    private readonly byte[]? _hs256KeyBytes;
    private readonly RsaVerificationKey? _inlinePemKey;

    private readonly SemaphoreSlim _jwksLock = new(1, 1);
    private IReadOnlyList<RsaVerificationKey> _cachedJwksKeys = [];
    private DateTimeOffset _cacheExpiresAtUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastForceRefreshUtc = DateTimeOffset.MinValue;

    [ActivatorUtilitiesConstructor]
    public GpsBearerAuthService(
        IOptions<GpsAuthOptions> options,
        IHttpClientFactory httpClientFactory,
        IHostEnvironment hostEnvironment,
        ILogger<GpsBearerAuthService> logger)
        : this(options, httpClientFactory, hostEnvironment, logger, TimeProvider.System)
    {
    }

    public GpsBearerAuthService(
        IOptions<GpsAuthOptions> options,
        IHttpClientFactory httpClientFactory,
        IHostEnvironment hostEnvironment,
        ILogger<GpsBearerAuthService> logger,
        TimeProvider timeProvider)
    {
        _options = options.Value;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _timeProvider = timeProvider;

        var isProduction = hostEnvironment.IsProduction();
        _jwksUrl = !string.IsNullOrWhiteSpace(_options.JwksUrl)
            ? _options.JwksUrl.Trim()
            : (isProduction ? ProdDefaultJwksUrl : StagingDefaultJwksUrl);
        _publicKeyPemPath = !string.IsNullOrWhiteSpace(_options.PublicKeyPemPath)
            ? _options.PublicKeyPemPath.Trim()
            : (isProduction ? ProdDefaultPublicKeyPemPath : StagingDefaultPublicKeyPemPath);

        var audiences = _options.AllowedAudiences
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => a.Trim())
            .ToArray();
        _allowedAudiences = new HashSet<string>(
            audiences.Length > 0 ? audiences : DefaultAllowedAudiences,
            StringComparer.Ordinal);

        if (!string.IsNullOrWhiteSpace(_options.Hs256SigningKey))
        {
            var keyBytes = Encoding.UTF8.GetBytes(_options.Hs256SigningKey);
            if (keyBytes.Length >= 32)
            {
                _hs256KeyBytes = keyBytes;
            }
        }

        if (!string.IsNullOrWhiteSpace(_options.PublicKeyPem))
        {
            _inlinePemKey = TryParsePemKey(_options.PublicKeyPem, _logger);
        }
    }

    public async Task<GpsBearerValidationResult> ValidateHttpContextAsync(HttpContext ctx, CancellationToken ct)
    {
        var authValues = ctx.Request.Headers.Authorization;
        var rawAuthHeader = authValues.ToString().Trim();

        if (string.IsNullOrEmpty(rawAuthHeader))
        {
            var appSource = ctx.Request.Headers["X-App-Source"].ToString().Trim();
            if (_options.Enabled &&
                _options.RequireBearerForMobile &&
                string.Equals(appSource, "MOBILE_TECH_APP", StringComparison.OrdinalIgnoreCase))
            {
                return Unauthorized("Authorization required", "Missing Bearer token for mobile GPS request.");
            }

            return new GpsBearerValidationResult(true, false, null, StatusCodes.Status200OK, null, null);
        }

        if (authValues.Count > 1)
        {
            return Unauthorized("Invalid Authorization header", "Multiple Authorization headers are not permitted.");
        }

        var spaceIndex = rawAuthHeader.IndexOf(' ');
        if (spaceIndex <= 0)
        {
            return Unauthorized("Invalid Authorization header", "Authorization header must use Bearer scheme.");
        }

        var scheme = rawAuthHeader[..spaceIndex];
        var token = rawAuthHeader[(spaceIndex + 1)..].Trim();
        if (!string.Equals(scheme, "Bearer", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrEmpty(token) ||
            token.Any(char.IsWhiteSpace))
        {
            return Unauthorized("Invalid Authorization header", "Authorization header must use Bearer scheme.");
        }

        return await ValidateTokenAsync(token, ct);
    }

    public async Task<GpsBearerValidationResult> ValidateTokenAsync(string token, CancellationToken ct)
    {
        var parts = token.Split('.');
        if (parts.Length != 3 || parts.Any(static p => p.Length == 0))
        {
            return Unauthorized("Invalid token", "Bearer token is malformed.");
        }

        var headerB64 = parts[0];
        var payloadB64 = parts[1];
        var signatureB64 = parts[2];

        byte[] headerBytes;
        byte[] payloadBytes;
        byte[] signatureBytes;
        try
        {
            headerBytes = WebEncoders.Base64UrlDecode(headerB64);
            payloadBytes = WebEncoders.Base64UrlDecode(payloadB64);
            signatureBytes = WebEncoders.Base64UrlDecode(signatureB64);
        }
        catch (FormatException)
        {
            return Unauthorized("Invalid token", "Bearer token contains invalid base64url encoding.");
        }

        if (signatureBytes.Length == 0)
        {
            return Unauthorized("Invalid token", "Bearer token signature is empty.");
        }

        JsonDocument headerDoc;
        JsonDocument payloadDoc;
        try
        {
            headerDoc = JsonDocument.Parse(headerBytes);
            payloadDoc = JsonDocument.Parse(payloadBytes);
        }
        catch (JsonException)
        {
            return Unauthorized("Invalid token", "Bearer token JSON is invalid.");
        }

        using (headerDoc)
        using (payloadDoc)
        {
            var header = headerDoc.RootElement;
            var payload = payloadDoc.RootElement;

            if (header.ValueKind != JsonValueKind.Object || payload.ValueKind != JsonValueKind.Object)
            {
                return Unauthorized("Invalid token", "Bearer token header or payload must be a JSON object.");
            }

            if (!TryGetNonEmptyString(header, "alg", out var alg) ||
                string.Equals(alg, "none", StringComparison.OrdinalIgnoreCase))
            {
                return Unauthorized("Invalid token", "Bearer token algorithm is missing or not allowed.");
            }

            string? kid = null;
            if (header.TryGetProperty("kid", out var kidProp))
            {
                if (kidProp.ValueKind == JsonValueKind.String)
                {
                    var rawKid = kidProp.GetString();
                    kid = string.IsNullOrWhiteSpace(rawKid) ? null : rawKid.Trim();
                }
                else if (kidProp.ValueKind != JsonValueKind.Null)
                {
                    return Unauthorized("Invalid token", "Bearer token kid header must be a string.");
                }
            }

            if (!TryGetNonEmptyString(payload, "sub", out var subject))
            {
                return Unauthorized("Invalid token", "Bearer token subject claim is missing.");
            }

            if (!TryGetUnixSeconds(payload, "exp", out var expUnix))
            {
                return Unauthorized("Invalid token", "Bearer token expiration claim is missing or invalid.");
            }

            var nowUnix = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
            var clockSkew = Math.Max(0, _options.ClockSkewSeconds);
            if (expUnix + clockSkew <= nowUnix)
            {
                return Unauthorized("Token expired", "Bearer token has expired.");
            }

            if (payload.TryGetProperty("nbf", out var nbfProp) && nbfProp.ValueKind != JsonValueKind.Null)
            {
                if (!TryReadUnixSecondsValue(nbfProp, out var nbfUnix))
                {
                    return Unauthorized("Invalid token", "Bearer token nbf claim is invalid.");
                }

                if (nbfUnix > nowUnix + MaxNbfFutureSkewSeconds)
                {
                    return Unauthorized("Token not yet valid", "Bearer token is not yet valid.");
                }
            }

            var signingInputBytes = Encoding.ASCII.GetBytes($"{headerB64}.{payloadB64}");

            if (string.Equals(alg, "RS256", StringComparison.Ordinal))
            {
                if (!HasAllowedAudience(payload, _allowedAudiences))
                {
                    return Unauthorized("Invalid token audience", "Bearer token audience is not accepted for GPS API.");
                }

                var keys = await GetRsaVerificationKeysAsync(kid, ct);
                if (keys.Count == 0)
                {
                    return new GpsBearerValidationResult(
                        Valid: false,
                        WasProvided: true,
                        Claims: null,
                        FailureStatusCode: StatusCodes.Status503ServiceUnavailable,
                        FailureTitle: "Token verification keys unavailable",
                        FailureDetail: "Unable to load RSA verification keys from JWKS or public key PEM.");
                }

                var matchedAnyKey = false;
                foreach (var candidate in keys)
                {
                    if (!string.IsNullOrEmpty(kid) &&
                        !string.IsNullOrEmpty(candidate.Kid) &&
                        !string.Equals(candidate.Kid, kid, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    matchedAnyKey = true;
                    using var rsa = RSA.Create();
                    rsa.ImportParameters(candidate.Parameters);
                    if (rsa.VerifyData(signingInputBytes, signatureBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                    {
                        var claims = ExtractClaims(payload, subject, expUnix, allowSubjectAsUserId: false);
                        return new GpsBearerValidationResult(true, true, claims, StatusCodes.Status200OK, null, null);
                    }
                }

                return Unauthorized(
                    "Invalid token",
                    matchedAnyKey ? "Bearer token signature verification failed." : "No matching signing key found for token kid.");
            }

            if (string.Equals(alg, "HS256", StringComparison.Ordinal) && _hs256KeyBytes is not null)
            {
                if (!HasAllowedAudience(payload, _allowedAudiences))
                {
                    return Unauthorized("Invalid token audience", "Bearer token audience is not accepted for GPS API.");
                }

                var expectedMac = HMACSHA256.HashData(_hs256KeyBytes, signingInputBytes);
                if (!CryptographicOperations.FixedTimeEquals(expectedMac, signatureBytes))
                {
                    return Unauthorized("Invalid token", "Bearer token signature verification failed.");
                }

                var claims = ExtractClaims(payload, subject, expUnix, allowSubjectAsUserId: true);
                return new GpsBearerValidationResult(true, true, claims, StatusCodes.Status200OK, null, null);
            }

            return Unauthorized("Unsupported token algorithm", $"Bearer token algorithm '{alg}' is not supported.");
        }
    }

    public static Task WriteFailureAsync(HttpContext ctx, GpsBearerValidationResult result)
    {
        if (result.FailureStatusCode == StatusCodes.Status401Unauthorized)
        {
            ctx.Response.Headers.WWWAuthenticate = "Bearer error=\"invalid_token\"";
        }

        return Results.Problem(
            statusCode: result.FailureStatusCode,
            title: result.FailureTitle ?? "Unauthorized",
            detail: result.FailureDetail ?? "Bearer token validation failed.").ExecuteAsync(ctx);
    }

    private async Task<IReadOnlyList<RsaVerificationKey>> GetRsaVerificationKeysAsync(string? kid, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_options.PublicKeyPem))
        {
            return _inlinePemKey is not null ? [_inlinePemKey] : [];
        }

        var now = _timeProvider.GetUtcNow();
        var cached = Volatile.Read(ref _cachedJwksKeys);
        var cacheValid = cached.Count > 0 && now < _cacheExpiresAtUtc;
        var missingKid = !string.IsNullOrEmpty(kid) &&
                         cached.Count > 0 &&
                         cached.All(k => !string.IsNullOrEmpty(k.Kid) && !string.Equals(k.Kid, kid, StringComparison.Ordinal));

        if (cacheValid && !missingKid)
        {
            return cached;
        }

        if (cacheValid && missingKid && (now - _lastForceRefreshUtc) < TimeSpan.FromSeconds(ForceRefreshThrottleSeconds))
        {
            return cached;
        }

        await _jwksLock.WaitAsync(ct);
        try
        {
            now = _timeProvider.GetUtcNow();
            cached = _cachedJwksKeys;
            cacheValid = cached.Count > 0 && now < _cacheExpiresAtUtc;
            missingKid = !string.IsNullOrEmpty(kid) &&
                         cached.Count > 0 &&
                         cached.All(k => !string.IsNullOrEmpty(k.Kid) && !string.Equals(k.Kid, kid, StringComparison.Ordinal));

            if (cacheValid && !missingKid)
            {
                return cached;
            }

            if (cacheValid && missingKid && (now - _lastForceRefreshUtc) < TimeSpan.FromSeconds(ForceRefreshThrottleSeconds))
            {
                return cached;
            }

            if (missingKid)
            {
                _lastForceRefreshUtc = now;
            }

            var jwksKeys = await TryFetchJwksAsync(ct);
            if (jwksKeys.Count > 0)
            {
                var ttlSeconds = Math.Clamp(_options.JwksCacheSeconds, 10, 86_400);
                Volatile.Write(ref _cachedJwksKeys, jwksKeys);
                _cacheExpiresAtUtc = now.AddSeconds(ttlSeconds);
                return jwksKeys;
            }

            var pemFallback = TryLoadPemFile(_publicKeyPemPath, _logger);
            if (pemFallback is not null)
            {
                IReadOnlyList<RsaVerificationKey> fallbackList = [pemFallback];
                Volatile.Write(ref _cachedJwksKeys, fallbackList);
                _cacheExpiresAtUtc = now.AddSeconds(FallbackCacheSeconds);
                return fallbackList;
            }

            Volatile.Write(ref _cachedJwksKeys, []);
            _cacheExpiresAtUtc = now.AddSeconds(FallbackCacheSeconds);
            _logger.LogWarning(
                "Could not load GPS JWT verification keys from JWKS '{JwksUrl}' or PEM '{PemPath}'.",
                _jwksUrl,
                _publicKeyPemPath);
            return [];
        }
        finally
        {
            _jwksLock.Release();
        }
    }

    private async Task<IReadOnlyList<RsaVerificationKey>> TryFetchJwksAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_jwksUrl))
        {
            return [];
        }

        try
        {
            var client = _httpClientFactory.CreateClient(JwksHttpClientName);
            using var response = await client.GetAsync(_jwksUrl, ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "JWKS endpoint '{JwksUrl}' returned HTTP {StatusCode}.",
                    _jwksUrl,
                    (int)response.StatusCode);
                return [];
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("keys", out var keysElement) ||
                keysElement.ValueKind != JsonValueKind.Array)
            {
                _logger.LogWarning("JWKS response from '{JwksUrl}' did not contain a valid 'keys' array.", _jwksUrl);
                return [];
            }

            var result = new List<RsaVerificationKey>();
            foreach (var keyObj in keysElement.EnumerateArray())
            {
                if (keyObj.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (!TryGetNonEmptyString(keyObj, "kty", out var kty) ||
                    !string.Equals(kty, "RSA", StringComparison.Ordinal))
                {
                    continue;
                }

                if (!TryGetNonEmptyString(keyObj, "n", out var nB64) ||
                    !TryGetNonEmptyString(keyObj, "e", out var eB64))
                {
                    continue;
                }

                try
                {
                    var parameters = new RSAParameters
                    {
                        Modulus = WebEncoders.Base64UrlDecode(nB64),
                        Exponent = WebEncoders.Base64UrlDecode(eB64)
                    };

                    var keyKid = keyObj.TryGetProperty("kid", out var kidProp) && kidProp.ValueKind == JsonValueKind.String
                        ? kidProp.GetString()?.Trim()
                        : null;
                    result.Add(new RsaVerificationKey(
                        string.IsNullOrWhiteSpace(keyKid) ? null : keyKid,
                        parameters));
                }
                catch (FormatException)
                {
                    // Skip malformed JWK entry
                }
            }

            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Failed to fetch JWKS from '{JwksUrl}'.", _jwksUrl);
            return [];
        }
    }

    private static RsaVerificationKey? TryLoadPemFile(string pemPath, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(pemPath))
        {
            return null;
        }

        try
        {
            if (!File.Exists(pemPath))
            {
                return null;
            }

            var pemText = File.ReadAllText(pemPath);
            return TryParsePemKey(pemText, logger);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to read RSA public key PEM from '{PemPath}'.", pemPath);
            return null;
        }
    }

    private static RsaVerificationKey? TryParsePemKey(string pemText, ILogger logger)
    {
        try
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(pemText);
            return new RsaVerificationKey(null, rsa.ExportParameters(includePrivateParameters: false));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to parse RSA public key PEM.");
            return null;
        }
    }

    private static GpsTokenClaims ExtractClaims(
        JsonElement payload,
        string subject,
        long expUnix,
        bool allowSubjectAsUserId)
    {
        int? userId = TryReadPositiveInt(payload, "uid") ?? TryReadPositiveInt(payload, "user_id");
        if (!userId.HasValue && allowSubjectAsUserId && int.TryParse(subject, out var parsedSub) && parsedSub > 0)
        {
            userId = parsedSub;
        }

        string? email = TryGetNonEmptyString(payload, "email", out var rawEmail) ? rawEmail.Trim() : null;
        string? username = TryGetNonEmptyString(payload, "username", out var rawUsername)
            ? rawUsername.Trim()
            : (TryGetNonEmptyString(payload, "unique_name", out var rawUnique) ? rawUnique.Trim() : null);

        return new GpsTokenClaims(userId, email, username, subject.Trim(), expUnix);
    }

    private static bool HasAllowedAudience(JsonElement payload, HashSet<string> allowed)
    {
        if (!payload.TryGetProperty("aud", out var audProp))
        {
            return false;
        }

        if (audProp.ValueKind == JsonValueKind.String)
        {
            var single = audProp.GetString();
            return !string.IsNullOrWhiteSpace(single) && allowed.Contains(single.Trim());
        }

        if (audProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in audProp.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var val = item.GetString();
                    if (!string.IsNullOrWhiteSpace(val) && allowed.Contains(val.Trim()))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static int? TryReadPositiveInt(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var intVal) && intVal > 0)
        {
            return intVal;
        }

        if (prop.ValueKind == JsonValueKind.String &&
            int.TryParse(prop.GetString()?.Trim(), out var parsed) &&
            parsed > 0)
        {
            return parsed;
        }

        return null;
    }

    private static bool TryGetNonEmptyString(JsonElement obj, string propertyName, out string value)
    {
        value = string.Empty;
        if (!obj.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var raw = prop.GetString();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        value = raw;
        return true;
    }

    private static bool TryGetUnixSeconds(JsonElement obj, string propertyName, out long seconds)
    {
        seconds = 0;
        return obj.TryGetProperty(propertyName, out var prop) && TryReadUnixSecondsValue(prop, out seconds);
    }

    private static bool TryReadUnixSecondsValue(JsonElement prop, out long seconds)
    {
        seconds = 0;
        if (prop.ValueKind != JsonValueKind.Number)
        {
            return false;
        }

        if (prop.TryGetInt64(out seconds))
        {
            return true;
        }

        if (prop.TryGetDouble(out var dbl) &&
            double.IsFinite(dbl) &&
            dbl >= long.MinValue &&
            dbl <= long.MaxValue)
        {
            seconds = (long)Math.Floor(dbl);
            return true;
        }

        return false;
    }

    private static GpsBearerValidationResult Unauthorized(string title, string detail) =>
        new(false, true, null, StatusCodes.Status401Unauthorized, title, detail);

    private sealed record RsaVerificationKey(string? Kid, RSAParameters Parameters);
}
