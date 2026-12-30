using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using SwitchReadApi.Audit;
using SwitchReadApi.Common;
using SwitchReadApi.Configuration;
using SwitchReadApi.Data;
using SwitchReadApi.Models;

namespace SwitchReadApi.Services;

public sealed record SettingsAdminActor(
    int UserId,
    string Email,
    string Name,
    string RoleCode,
    string RoleName,
    string Jti,
    DateTimeOffset ExpiresAtUtc)
{
    public SettingsActorDto ToDto() => new(UserId, Email, Name, RoleCode, RoleName);
}

public sealed record SettingsUnlockOutcome(
    bool Succeeded,
    SettingsUnlockResponse? Response,
    IResult? FailureResult);

public sealed record SettingsTokenValidationResult(
    bool Valid,
    SettingsAdminActor? Actor,
    IResult? FailureResult);

public sealed partial class SettingsAdminAuthService
{
    public const string TokenHeaderName = "X-Settings-Token";
    private const int MaxFailuresPerWindow = 5;
    internal const int MaxTrackedRateLimitBuckets = 10_000;
    private const int PruneIntervalOperations = 256;
    private static readonly TimeSpan RateLimitWindow = TimeSpan.FromMinutes(15);

    private static readonly HashSet<string> AllowedRoleCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "SA1",
        "SA",
        "SUPERADMIN",
        "ADM1",
        "ADM",
        "ADMIN",
        "ADMINISTRATOR"
    };

    private static readonly HashSet<string> AllowedRoleNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "SUPERADMIN",
        "SUPERADMINISTRATOR",
        "ADMIN",
        "ADMINISTRATOR"
    };

    [GeneratedRegex(@"[\(\[\{<]\s*([A-Za-z0-9_.-]+)\s*[\)\]\}>]\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex TrailingTagRegex();

    [GeneratedRegex(@"^\s*[\(\[\{<]\s*([A-Za-z0-9_.-]+)\s*[\)\]\}>]\s*[-:|]?\s*", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingTagRegex();

    private readonly SqlConnectionFactory _db;
    private readonly IntegrationSecretProtector _protector;
    private readonly SecurityOptions _securityOptions;
    private readonly ILogger<SettingsAdminAuthService> _logger;
    private readonly string _environmentName;
    private readonly TimeProvider _timeProvider;
    private readonly PasswordHasher<object> _passwordHasher = new();
    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _failedAttempts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _revokedTokens = new(StringComparer.Ordinal);
    private int _rateLimitOpCounter;

    [ActivatorUtilitiesConstructor]
    public SettingsAdminAuthService(
        SqlConnectionFactory db,
        IntegrationSecretProtector protector,
        IHostEnvironment hostEnvironment,
        IOptions<SecurityOptions> securityOptions,
        ILogger<SettingsAdminAuthService> logger)
        : this(db, protector, hostEnvironment, securityOptions, logger, TimeProvider.System)
    {
    }

    public SettingsAdminAuthService(
        SqlConnectionFactory db,
        IntegrationSecretProtector protector,
        IHostEnvironment hostEnvironment,
        IOptions<SecurityOptions> securityOptions,
        ILogger<SettingsAdminAuthService> logger,
        TimeProvider timeProvider)
    {
        _db = db;
        _protector = protector;
        _securityOptions = securityOptions.Value;
        _logger = logger;
        _environmentName = IntegrationConfigStore.NormalizeEnvironmentName(hostEnvironment.EnvironmentName);
        _timeProvider = timeProvider;
    }

    internal int FailedAttemptBucketCount => _failedAttempts.Count;

    public async Task<SettingsUnlockOutcome> UnlockAsync(
        HttpContext ctx,
        string? identifier,
        string? password,
        CancellationToken ct)
    {
        if (!_protector.IsConfigured)
        {
            return new SettingsUnlockOutcome(false, null, EncryptionNotConfiguredProblem());
        }

        var clientIp = AuditRequestContext.ResolveClientIp(ctx) ?? "unknown";
        var trimmedId = identifier?.Trim() ?? string.Empty;
        var ipKey = $"ip:{clientIp}";
        var userKey = $"ipuser:{clientIp}|{trimmedId.ToLowerInvariant()}";

        if (IsRateLimited(ipKey) || (!string.IsNullOrEmpty(trimmedId) && IsRateLimited(userKey)))
        {
            ctx.Response.Headers["Retry-After"] = ((int)RateLimitWindow.TotalSeconds).ToString(CultureInfo.InvariantCulture);
            return new SettingsUnlockOutcome(
                false,
                null,
                Results.Problem(
                    statusCode: StatusCodes.Status429TooManyRequests,
                    title: "Too many unlock attempts",
                    detail: "Too many failed unlock attempts. Please wait 15 minutes and try again."));
        }

        if (string.IsNullOrWhiteSpace(trimmedId) || string.IsNullOrEmpty(password))
        {
            return new SettingsUnlockOutcome(
                false,
                null,
                Results.Problem(
                    statusCode: StatusCodes.Status401Unauthorized,
                    title: "Authentication required",
                    detail: "Invalid username/email or password."));
        }

        int? lookupId = int.TryParse(trimmedId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId)
            ? parsedId
            : null;

        const string sql = """
            SELECT
                u.id AS Id,
                u.fname AS Fname,
                u.mname AS Mname,
                u.lname AS Lname,
                u.username AS Username,
                u.email AS Email,
                u.password AS Password,
                ISNULL(u.active, 0) AS Active,
                al.Code AS AccessLevelCode,
                al.Name AS AccessLevelName
            FROM dbo.[User] u
            LEFT JOIN dbo.accesslevel al ON al.Id = u.accesslevel_id
            WHERE u.email = @LookupTrimmed
               OR u.username = @LookupTrimmed
               OR (@LookupId IS NOT NULL AND u.id = @LookupId)
            ORDER BY ISNULL(u.active, 0) DESC, u.id ASC;
            """;

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        var candidates = (await conn.QueryAsync<UserAuthRow>(
            new CommandDefinition(
                sql,
                new { LookupTrimmed = trimmedId, LookupId = lookupId },
                commandTimeout: 10,
                cancellationToken: ct)))
            .ToList();

        UserAuthRow? matchedActive = null;
        foreach (var candidate in candidates)
        {
            if (candidate.Active && VerifyPassword(candidate.Password, password))
            {
                matchedActive = candidate;
                break;
            }
        }

        if (matchedActive is null)
        {
            RecordFailure(ipKey);
            RecordFailure(userKey);
            _logger.LogWarning("Settings unlock failed for identifier from {ClientIp}.", clientIp);
            return new SettingsUnlockOutcome(
                false,
                null,
                Results.Problem(
                    statusCode: StatusCodes.Status401Unauthorized,
                    title: "Invalid credentials",
                    detail: "Invalid username/email or password."));
        }

        if (!IsAllowedAdminRole(matchedActive.AccessLevelCode, matchedActive.AccessLevelName, out var resolvedCode, out var resolvedName))
        {
            RecordFailure(ipKey);
            RecordFailure(userKey);
            _logger.LogWarning(
                "Settings unlock denied for user {UserId} with role '{RoleName}' ({RoleCode}).",
                matchedActive.Id,
                matchedActive.AccessLevelName,
                matchedActive.AccessLevelCode);
            return new SettingsUnlockOutcome(
                false,
                null,
                Results.Problem(
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "Admin privileges required",
                    detail: "Only Super Admin (SA1) or Admin (ADM1) users can manage integration settings."));
        }

        ClearFailures(ipKey);
        ClearFailures(userKey);

        var ttlMinutes = Math.Clamp(_securityOptions.SettingsSessionMinutes, 5, 120);
        var expiresAtUtc = _timeProvider.GetUtcNow().AddMinutes(ttlMinutes);
        var jti = Guid.NewGuid().ToString("N");
        var payload = new SettingsTokenPayload(
            matchedActive.Id,
            _environmentName,
            jti,
            expiresAtUtc.ToUnixTimeSeconds());

        var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        var payloadB64 = WebEncoders.Base64UrlEncode(payloadBytes);
        var macBytes = _protector.ComputeTokenMac(Encoding.ASCII.GetBytes(payloadB64));
        var macB64 = WebEncoders.Base64UrlEncode(macBytes);
        var token = $"v1.{payloadB64}.{macB64}";

        var actorDto = BuildActorDto(matchedActive, resolvedCode, resolvedName);
        return new SettingsUnlockOutcome(
            true,
            new SettingsUnlockResponse(token, expiresAtUtc, ttlMinutes * 60, actorDto),
            null);
    }

    public async Task<SettingsTokenValidationResult> ValidateTokenAsync(HttpContext ctx, CancellationToken ct)
    {
        if (!_protector.IsConfigured)
        {
            return new SettingsTokenValidationResult(false, null, EncryptionNotConfiguredProblem());
        }

        var rawToken = ctx.Request.Headers.TryGetValue(TokenHeaderName, out var hdr)
            ? hdr.ToString().Trim()
            : string.Empty;

        if (!TryParseAndVerifyToken(rawToken, out var payload))
        {
            return new SettingsTokenValidationResult(false, null, TokenUnauthorizedProblem());
        }

        const string sql = """
            SELECT TOP 1
                u.id AS Id,
                u.fname AS Fname,
                u.mname AS Mname,
                u.lname AS Lname,
                u.username AS Username,
                u.email AS Email,
                ISNULL(u.active, 0) AS Active,
                al.Code AS AccessLevelCode,
                al.Name AS AccessLevelName
            FROM dbo.[User] u
            LEFT JOIN dbo.accesslevel al ON al.Id = u.accesslevel_id
            WHERE u.id = @UserId
              AND ISNULL(u.active, 0) = 1;
            """;

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        var user = await conn.QuerySingleOrDefaultAsync<UserAuthRow>(
            new CommandDefinition(sql, new { UserId = payload.Uid }, commandTimeout: 10, cancellationToken: ct));

        if (user is null)
        {
            return new SettingsTokenValidationResult(false, null, TokenUnauthorizedProblem());
        }

        if (!IsAllowedAdminRole(user.AccessLevelCode, user.AccessLevelName, out var resolvedCode, out var resolvedName))
        {
            return new SettingsTokenValidationResult(
                false,
                null,
                Results.Problem(
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "Admin privileges required",
                    detail: "Only Super Admin (SA1) or Admin (ADM1) users can manage integration settings."));
        }

        var dto = BuildActorDto(user, resolvedCode, resolvedName);
        var actor = new SettingsAdminActor(
            dto.Id,
            dto.Email,
            dto.Name,
            dto.RoleCode,
            dto.RoleName,
            payload.Jti,
            DateTimeOffset.FromUnixTimeSeconds(payload.Exp));

        return new SettingsTokenValidationResult(true, actor, null);
    }

    public void RevokeToken(string jti, DateTimeOffset expiresAtUtc)
    {
        if (string.IsNullOrWhiteSpace(jti))
        {
            return;
        }

        _revokedTokens[jti] = expiresAtUtc;
        var now = _timeProvider.GetUtcNow();
        foreach (var kvp in _revokedTokens)
        {
            if (kvp.Value <= now)
            {
                _revokedTokens.TryRemove(kvp.Key, out _);
            }
        }
    }

    public static bool IsAllowedAdminRole(
        string? rawCode,
        string? rawName,
        out string resolvedCode,
        out string resolvedName)
    {
        var codeNorm = NormalizeRoleToken(rawCode);
        if (!string.IsNullOrEmpty(codeNorm) && AllowedRoleCodes.Contains(codeNorm))
        {
            resolvedCode = CanonicalCode(codeNorm);
            resolvedName = CanonicalName(resolvedCode, rawName);
            return true;
        }

        var nameStr = rawName?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(nameStr))
        {
            var trailing = TrailingTagRegex().Match(nameStr);
            if (trailing.Success)
            {
                var tagNorm = NormalizeRoleToken(trailing.Groups[1].Value);
                if (AllowedRoleCodes.Contains(tagNorm))
                {
                    resolvedCode = CanonicalCode(tagNorm);
                    resolvedName = CanonicalName(resolvedCode, nameStr);
                    return true;
                }
            }

            var leading = LeadingTagRegex().Match(nameStr);
            if (leading.Success)
            {
                var tagNorm = NormalizeRoleToken(leading.Groups[1].Value);
                if (AllowedRoleCodes.Contains(tagNorm))
                {
                    resolvedCode = CanonicalCode(tagNorm);
                    resolvedName = CanonicalName(resolvedCode, nameStr);
                    return true;
                }
            }

            var stripped = TrailingTagRegex().Replace(nameStr, string.Empty);
            stripped = LeadingTagRegex().Replace(stripped, string.Empty).Trim();
            var strippedNorm = NormalizeRoleToken(stripped);
            if (!string.IsNullOrEmpty(strippedNorm) && AllowedRoleNames.Contains(strippedNorm))
            {
                resolvedCode = strippedNorm.Contains("SUPER", StringComparison.Ordinal) ? "SA1" : "ADM1";
                resolvedName = CanonicalName(resolvedCode, stripped);
                return true;
            }
        }

        resolvedCode = rawCode?.Trim() ?? string.Empty;
        resolvedName = rawName?.Trim() ?? string.Empty;
        return false;
    }

    internal bool ValidateTokenSignatureAndClaims(
        string rawToken,
        out int userId,
        out string jti,
        out DateTimeOffset expiresAtUtc)
    {
        if (TryParseAndVerifyToken(rawToken, out var payload))
        {
            userId = payload.Uid;
            jti = payload.Jti;
            expiresAtUtc = DateTimeOffset.FromUnixTimeSeconds(payload.Exp);
            return true;
        }

        userId = 0;
        jti = string.Empty;
        expiresAtUtc = default;
        return false;
    }

    internal string IssueTokenForTesting(int userId, string jti, DateTimeOffset expiresAtUtc, string? environmentOverride = null)
    {
        var payload = new SettingsTokenPayload(
            userId,
            environmentOverride ?? _environmentName,
            jti,
            expiresAtUtc.ToUnixTimeSeconds());
        var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        var payloadB64 = WebEncoders.Base64UrlEncode(payloadBytes);
        var macBytes = _protector.ComputeTokenMac(Encoding.ASCII.GetBytes(payloadB64));
        var macB64 = WebEncoders.Base64UrlEncode(macBytes);
        return $"v1.{payloadB64}.{macB64}";
    }

    private bool TryParseAndVerifyToken(string rawToken, out SettingsTokenPayload payload)
    {
        payload = default!;
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return false;
        }

        var parts = rawToken.Split('.', 4);
        if (parts.Length != 3 || !string.Equals(parts[0], "v1", StringComparison.Ordinal))
        {
            return false;
        }

        byte[] providedMac;
        byte[] payloadBytes;
        try
        {
            providedMac = WebEncoders.Base64UrlDecode(parts[2]);
            payloadBytes = WebEncoders.Base64UrlDecode(parts[1]);
        }
        catch (FormatException)
        {
            return false;
        }

        if (!_protector.VerifyTokenMac(Encoding.ASCII.GetBytes(parts[1]), providedMac))
        {
            return false;
        }

        SettingsTokenPayload? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<SettingsTokenPayload>(payloadBytes);
        }
        catch (JsonException)
        {
            return false;
        }

        if (parsed is null ||
            parsed.Uid <= 0 ||
            string.IsNullOrWhiteSpace(parsed.Jti) ||
            !string.Equals(parsed.Env, _environmentName, StringComparison.Ordinal))
        {
            return false;
        }

        var nowUnix = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
        if (parsed.Exp <= nowUnix)
        {
            return false;
        }

        if (_revokedTokens.ContainsKey(parsed.Jti))
        {
            return false;
        }

        payload = parsed;
        return true;
    }

    private bool VerifyPassword(string? storedPassword, string providedPassword)
    {
        if (string.IsNullOrEmpty(storedPassword))
        {
            return false;
        }

        if (IsAspNetIdentityHash(storedPassword))
        {
            try
            {
                var verify = _passwordHasher.VerifyHashedPassword(null!, storedPassword, providedPassword);
                return verify != PasswordVerificationResult.Failed;
            }
            catch (FormatException)
            {
                // Fall back to legacy plaintext comparison
            }
        }

        var storedBytes = Encoding.UTF8.GetBytes(storedPassword);
        var providedBytes = Encoding.UTF8.GetBytes(providedPassword);
        return storedBytes.Length == providedBytes.Length &&
               CryptographicOperations.FixedTimeEquals(storedBytes, providedBytes);
    }

    private static bool IsAspNetIdentityHash(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        try
        {
            var decoded = Convert.FromBase64String(value);
            return decoded.Length >= 13 && (decoded[0] == 0x00 || decoded[0] == 0x01);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private bool IsRateLimited(string key)
    {
        if (!_failedAttempts.TryGetValue(key, out var queue))
        {
            return false;
        }

        var cutoff = _timeProvider.GetUtcNow() - RateLimitWindow;
        lock (queue)
        {
            while (queue.Count > 0 && queue.Peek() < cutoff)
            {
                queue.Dequeue();
            }

            if (queue.Count == 0)
            {
                _failedAttempts.TryRemove(new KeyValuePair<string, Queue<DateTimeOffset>>(key, queue));
                return false;
            }

            return queue.Count >= MaxFailuresPerWindow;
        }
    }

    internal void RecordFailure(string key)
    {
        var now = _timeProvider.GetUtcNow();
        MaybePruneFailedAttempts(now);

        if (!_failedAttempts.ContainsKey(key) && _failedAttempts.Count >= MaxTrackedRateLimitBuckets)
        {
            PruneFailedAttempts(now, enforceCapacityCap: true);
        }

        var queue = _failedAttempts.GetOrAdd(key, static _ => new Queue<DateTimeOffset>());
        var cutoff = now - RateLimitWindow;
        lock (queue)
        {
            while (queue.Count > 0 && queue.Peek() < cutoff)
            {
                queue.Dequeue();
            }

            queue.Enqueue(now);
        }
    }

    private void MaybePruneFailedAttempts(DateTimeOffset now)
    {
        var count = Interlocked.Increment(ref _rateLimitOpCounter);
        if ((count & (PruneIntervalOperations - 1)) == 0 || _failedAttempts.Count >= MaxTrackedRateLimitBuckets)
        {
            PruneFailedAttempts(now, enforceCapacityCap: _failedAttempts.Count >= MaxTrackedRateLimitBuckets);
        }
    }

    private void PruneFailedAttempts(DateTimeOffset now, bool enforceCapacityCap)
    {
        var cutoff = now - RateLimitWindow;
        foreach (var kvp in _failedAttempts)
        {
            bool empty;
            lock (kvp.Value)
            {
                while (kvp.Value.Count > 0 && kvp.Value.Peek() < cutoff)
                {
                    kvp.Value.Dequeue();
                }

                empty = kvp.Value.Count == 0;
            }

            if (empty)
            {
                _failedAttempts.TryRemove(kvp);
            }
        }

        if (!enforceCapacityCap || _failedAttempts.Count < MaxTrackedRateLimitBuckets)
        {
            return;
        }

        var toEvict = _failedAttempts.Count - MaxTrackedRateLimitBuckets + 1;
        foreach (var key in _failedAttempts.Keys)
        {
            if (toEvict <= 0)
            {
                break;
            }

            if (_failedAttempts.TryRemove(key, out _))
            {
                toEvict--;
            }
        }
    }

    private void ClearFailures(string key) => _failedAttempts.TryRemove(key, out _);

    private static string NormalizeRoleToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        Span<char> buf = stackalloc char[raw.Length];
        var idx = 0;
        foreach (var ch in raw)
        {
            if (char.IsLetterOrDigit(ch))
            {
                buf[idx++] = char.ToUpperInvariant(ch);
            }
        }

        return new string(buf[..idx]);
    }

    private static string CanonicalCode(string normalized) =>
        normalized is "SA1" or "SA" or "SUPERADMIN" ? "SA1" : "ADM1";

    private static string CanonicalName(string canonicalCode, string? rawName)
    {
        if (!string.IsNullOrWhiteSpace(rawName))
        {
            return rawName.Trim();
        }

        return canonicalCode == "SA1" ? "Super Admin (SA1)" : "Admin (ADM1)";
    }

    private static SettingsActorDto BuildActorDto(UserAuthRow row, string roleCode, string roleName)
    {
        var displayName = string.Join(' ', new[] { row.Fname, row.Mname, row.Lname }
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!.Trim()));
        var email = !string.IsNullOrWhiteSpace(row.Email)
            ? row.Email.Trim()
            : (!string.IsNullOrWhiteSpace(row.Username) ? row.Username.Trim() : row.Id.ToString(CultureInfo.InvariantCulture));
        if (string.IsNullOrWhiteSpace(displayName))
        {
            displayName = email;
        }

        return new SettingsActorDto(row.Id, email, displayName, roleCode, roleName);
    }

    private static IResult EncryptionNotConfiguredProblem() => Results.Problem(
        statusCode: StatusCodes.Status503ServiceUnavailable,
        title: "Settings encryption key not configured",
        detail: "Security:ConfigEncryptionKey must be configured on the server before integration settings can be accessed.");

    private static IResult TokenUnauthorizedProblem() => Results.Problem(
        statusCode: StatusCodes.Status401Unauthorized,
        title: "Settings session locked",
        detail: "Settings session locked or expired. Please confirm your password.");

    private sealed class UserAuthRow
    {
        public int Id { get; set; }
        public string? Fname { get; set; }
        public string? Mname { get; set; }
        public string? Lname { get; set; }
        public string? Username { get; set; }
        public string? Email { get; set; }
        public string? Password { get; set; }
        public bool Active { get; set; }
        public string? AccessLevelCode { get; set; }
        public string? AccessLevelName { get; set; }
    }

    private sealed record SettingsTokenPayload(int Uid, string Env, string Jti, long Exp);
}
