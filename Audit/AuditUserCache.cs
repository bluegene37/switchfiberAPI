using Dapper;
using Microsoft.Extensions.Options;
using SwitchReadApi.Configuration;
using SwitchReadApi.Data;

namespace SwitchReadApi.Audit;

public sealed record ResolvedAuditActor(string? ActorId, string? ActorEmail, string? ActorName);

/// <summary>
/// Lightweight in-memory lookup cache for dbo.[User] so CDC and API audit resolution requires zero SQL joins.
/// </summary>
public sealed class AuditUserCache
{
    private readonly SqlConnectionFactory _db;
    private readonly ILogger<AuditUserCache> _logger;
    private readonly TimeSpan _refreshInterval;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private volatile UserSnapshot _snapshot = UserSnapshot.Empty;

    public AuditUserCache(
        SqlConnectionFactory db,
        IOptions<AuditOptions> auditOptions,
        ILogger<AuditUserCache> logger)
    {
        _db = db;
        _logger = logger;
        var minutes = Math.Clamp(auditOptions.Value.UserCacheMinutes, 1, 60);
        _refreshInterval = TimeSpan.FromMinutes(minutes);
    }

    public async Task<ResolvedAuditActor> ResolveAsync(string? rawActor, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawActor))
        {
            return new ResolvedAuditActor(null, null, null);
        }

        var trimmed = rawActor.Trim();
        var snapshot = await EnsureSnapshotAsync(ct);

        if (snapshot.ByKey.TryGetValue(trimmed, out var matched))
        {
            return matched;
        }

        if (trimmed.Contains('@'))
        {
            return new ResolvedAuditActor(null, trimmed, null);
        }

        return new ResolvedAuditActor(null, null, trimmed);
    }

    private async Task<UserSnapshot> EnsureSnapshotAsync(CancellationToken ct)
    {
        var current = _snapshot;
        if (DateTime.UtcNow - current.LoadedAtUtc < _refreshInterval && current.HasLoaded)
        {
            return current;
        }

        await _gate.WaitAsync(ct);
        try
        {
            current = _snapshot;
            if (DateTime.UtcNow - current.LoadedAtUtc < _refreshInterval && current.HasLoaded)
            {
                return current;
            }

            await using var conn = _db.CreateConnection();
            await conn.OpenAsync(ct);

            const string sql = """
                SELECT
                    id AS Id,
                    fname AS Fname,
                    mname AS Mname,
                    lname AS Lname,
                    username AS Username,
                    email AS Email
                FROM dbo.[User];
                """;

            var rows = await conn.QueryAsync<UserRow>(
                new CommandDefinition(sql, commandTimeout: 10, cancellationToken: ct));

            var map = new Dictionary<string, ResolvedAuditActor>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
            {
                var idStr = row.Id.ToString();
                var email = string.IsNullOrWhiteSpace(row.Email) ? null : row.Email.Trim();
                var fullName = BuildFullName(row.Fname, row.Mname, row.Lname);
                var shortName = BuildFullName(row.Fname, null, row.Lname);
                var displayName = fullName ?? (string.IsNullOrWhiteSpace(row.Username) ? email : row.Username.Trim());

                var actor = new ResolvedAuditActor(idStr, email, displayName);

                map[idStr] = actor;
                if (!string.IsNullOrEmpty(email))
                {
                    map[email] = actor;
                }

                if (!string.IsNullOrWhiteSpace(row.Username))
                {
                    map[row.Username.Trim()] = actor;
                }

                if (!string.IsNullOrEmpty(fullName))
                {
                    map[fullName] = actor;
                }

                if (!string.IsNullOrEmpty(shortName))
                {
                    map[shortName] = actor;
                }
            }

            var updated = new UserSnapshot(true, DateTime.UtcNow, map);
            _snapshot = updated;
            return updated;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to refresh AuditUserCache; continuing with cached user map.");
            return _snapshot;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string? BuildFullName(string? first, string? middle, string? last)
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(first))
        {
            parts.Add(first.Trim());
        }

        if (!string.IsNullOrWhiteSpace(middle))
        {
            parts.Add(middle.Trim());
        }

        if (!string.IsNullOrWhiteSpace(last))
        {
            parts.Add(last.Trim());
        }

        return parts.Count == 0 ? null : string.Join(' ', parts);
    }

    private sealed record UserSnapshot(
        bool HasLoaded,
        DateTime LoadedAtUtc,
        Dictionary<string, ResolvedAuditActor> ByKey)
    {
        public static readonly UserSnapshot Empty = new(false, DateTime.MinValue, new(StringComparer.OrdinalIgnoreCase));
    }

    private sealed class UserRow
    {
        public int Id { get; set; }
        public string? Fname { get; set; }
        public string? Mname { get; set; }
        public string? Lname { get; set; }
        public string? Username { get; set; }
        public string? Email { get; set; }
    }
}
