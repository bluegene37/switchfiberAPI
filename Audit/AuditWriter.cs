using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Data.SqlClient;
using SwitchReadApi.Data;

namespace SwitchReadApi.Audit;

public sealed record AuditLogInsert(
    string EntityName,
    string RecordId,
    string? RecordKey,
    string? SecondaryKey,
    string Action,
    string? ChangedFields,
    string? ChangesJson,
    string? ActorId,
    string? ActorEmail,
    string? ActorName,
    string Source,
    string? IpAddress,
    string? UserAgent,
    DateTime OccurredAtUtc,
    string CaptureMethod,
    byte[]? CdcLsn = null,
    byte[]? CdcSeqVal = null,
    bool DedupAgainstApiV2 = false);

public sealed record AuditDiffResult(
    string? ChangedFieldsCsv,
    string? ChangesJson,
    IReadOnlyList<string> ChangedFieldNames);

public sealed class AuditWriter
{
    public const string AuditCacheTag = "audit";
    private const int MaxValueDisplayLength = 500;
    private const int MaxChangedFieldsLength = 1000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        WriteIndented = false
    };

    private static readonly HashSet<string> IgnoredDiffColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        "RowVersion"
    };

    private readonly SqlConnectionFactory _db;
    private readonly IOutputCacheStore _outputCacheStore;
    private readonly ILogger<AuditWriter> _logger;
    private long _directWriteFailures;

    public long DirectWriteFailures => Interlocked.Read(ref _directWriteFailures);

    public AuditWriter(
        SqlConnectionFactory db,
        IOutputCacheStore outputCacheStore,
        ILogger<AuditWriter> logger)
    {
        _db = db;
        _outputCacheStore = outputCacheStore;
        _logger = logger;
    }

    public async Task WriteDirectAsync(AuditLogInsert entry, CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO dbo.AuditLogs (
                EntityName, RecordId, RecordKey, SecondaryKey, [Action],
                ChangedFields, ChangesJson, ActorId, ActorEmail, ActorName,
                [Source], IpAddress, UserAgent, OccurredAtUtc, CaptureMethod,
                CdcLsn, CdcSeqVal
            )
            VALUES (
                @EntityName, @RecordId, @RecordKey, @SecondaryKey, @Action,
                @ChangedFields, @ChangesJson, @ActorId, @ActorEmail, @ActorName,
                @Source, @IpAddress, @UserAgent, @OccurredAtUtc, @CaptureMethod,
                NULL, NULL
            );
            """;

        try
        {
            await using var conn = _db.CreateWriteConnection();
            await conn.OpenAsync(ct);

            var parameters = BuildInsertParameters(entry);
            await conn.ExecuteAsync(
                new CommandDefinition(sql, parameters, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

            await _outputCacheStore.EvictByTagAsync(AuditCacheTag, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Interlocked.Increment(ref _directWriteFailures);
            _logger.LogWarning(
                ex,
                "Failed to write direct audit event for {EntityName} {RecordId} ({Action}).",
                entry.EntityName,
                entry.RecordId,
                entry.Action);
        }
    }

    public async Task<int> WriteCdcBatchAndCheckpointAsync(
        SqlConnection conn,
        SqlTransaction tx,
        string captureInstance,
        string entityName,
        byte[] lastLsn,
        byte[] lastSeqVal,
        IReadOnlyList<AuditLogInsert> entries,
        bool dedupAgainstApiV2,
        CancellationToken ct = default)
    {
        var insertedCount = 0;
        if (entries.Count > 0)
        {
            const string batchInsertSql = """
                INSERT INTO dbo.AuditLogs (
                    EntityName, RecordId, RecordKey, SecondaryKey, [Action],
                    ChangedFields, ChangesJson, ActorId, ActorEmail, ActorName,
                    [Source], IpAddress, UserAgent, OccurredAtUtc, CaptureMethod,
                    CdcLsn, CdcSeqVal
                )
                SELECT
                    j.entityName,
                    j.recordId,
                    j.recordKey,
                    j.secondaryKey,
                    j.[action],
                    j.changedFields,
                    j.changesJson,
                    j.actorId,
                    j.actorEmail,
                    j.actorName,
                    j.[source],
                    j.ipAddress,
                    j.userAgent,
                    j.occurredAtUtc,
                    j.captureMethod,
                    CONVERT(VARBINARY(10), j.cdcLsnHex, 1),
                    CONVERT(VARBINARY(10), j.cdcSeqValHex, 1)
                FROM OPENJSON(@EntriesJson) WITH (
                    entityName NVARCHAR(64) '$.entityName',
                    recordId NVARCHAR(64) '$.recordId',
                    recordKey NVARCHAR(100) '$.recordKey',
                    secondaryKey NVARCHAR(100) '$.secondaryKey',
                    [action] VARCHAR(16) '$.action',
                    changedFields NVARCHAR(1000) '$.changedFields',
                    changesJson NVARCHAR(MAX) '$.changesJson',
                    actorId NVARCHAR(64) '$.actorId',
                    actorEmail NVARCHAR(150) '$.actorEmail',
                    actorName NVARCHAR(150) '$.actorName',
                    [source] VARCHAR(40) '$.source',
                    ipAddress VARCHAR(45) '$.ipAddress',
                    userAgent NVARCHAR(250) '$.userAgent',
                    occurredAtUtc DATETIME2 '$.occurredAtUtc',
                    captureMethod VARCHAR(16) '$.captureMethod',
                    cdcLsnHex VARCHAR(24) '$.cdcLsnHex',
                    cdcSeqValHex VARCHAR(24) '$.cdcSeqValHex',
                    dedupApiV2 BIT '$.dedupApiV2'
                ) j
                WHERE NOT EXISTS (
                    SELECT 1 FROM dbo.AuditLogs a
                    WHERE a.EntityName = j.entityName
                      AND a.CdcLsn = CONVERT(VARBINARY(10), j.cdcLsnHex, 1)
                      AND a.CdcSeqVal = CONVERT(VARBINARY(10), j.cdcSeqValHex, 1)
                )
                  AND (
                    j.dedupApiV2 = 0
                    OR NOT EXISTS (
                        SELECT 1 FROM dbo.AuditLogs a
                        WHERE a.EntityName = j.entityName
                          AND a.RecordId = j.recordId
                          AND a.[Action] = j.[action]
                          AND a.CaptureMethod = 'API_V2'
                          AND ABS(DATEDIFF(SECOND, a.OccurredAtUtc, j.occurredAtUtc)) <= 20
                    )
                );
                """;

            var payload = new List<CdcBatchRowPayload>(entries.Count);
            foreach (var entry in entries)
            {
                payload.Add(new CdcBatchRowPayload(
                    EntityName: TruncateRequired(entry.EntityName, 64),
                    RecordId: TruncateRequired(entry.RecordId, 64),
                    RecordKey: Truncate(entry.RecordKey, 100),
                    SecondaryKey: Truncate(entry.SecondaryKey, 100),
                    Action: TruncateRequired(entry.Action, 16),
                    ChangedFields: entry.ChangedFields,
                    ChangesJson: entry.ChangesJson,
                    ActorId: Truncate(entry.ActorId, 64),
                    ActorEmail: Truncate(entry.ActorEmail, 150),
                    ActorName: Truncate(entry.ActorName, 150),
                    Source: TruncateRequired(entry.Source, 40),
                    IpAddress: Truncate(entry.IpAddress, 45),
                    UserAgent: Truncate(entry.UserAgent, 250),
                    OccurredAtUtc: entry.OccurredAtUtc,
                    CaptureMethod: TruncateRequired(entry.CaptureMethod, 16),
                    CdcLsnHex: entry.CdcLsn is { Length: > 0 } ? $"0x{Convert.ToHexString(entry.CdcLsn)}" : null,
                    CdcSeqValHex: entry.CdcSeqVal is { Length: > 0 } ? $"0x{Convert.ToHexString(entry.CdcSeqVal)}" : null,
                    DedupApiV2: dedupAgainstApiV2 || entry.DedupAgainstApiV2));
            }

            var entriesJson = JsonSerializer.Serialize(payload, BatchJsonOptions);
            var batchParams = new DynamicParameters();
            batchParams.Add("EntriesJson", entriesJson, DbType.String, size: -1);

            insertedCount = await conn.ExecuteAsync(
                new CommandDefinition(
                    batchInsertSql,
                    batchParams,
                    transaction: tx,
                    commandTimeout: _db.CommandTimeoutSeconds,
                    cancellationToken: ct));
        }

        const string checkpointSql = """
            UPDATE dbo.AuditSyncCheckpoints
            SET
                LastLsn = @LastLsn,
                LastSeqVal = @LastSeqVal,
                TotalEvents = TotalEvents + @AddedCount,
                UpdatedAtUtc = SYSUTCDATETIME()
            WHERE CaptureInstance = @CaptureInstance;

            IF @@ROWCOUNT = 0
            BEGIN
                INSERT INTO dbo.AuditSyncCheckpoints (
                    CaptureInstance, EntityName, LastLsn, LastSeqVal, TotalEvents, UpdatedAtUtc
                )
                VALUES (
                    @CaptureInstance, @EntityName, @LastLsn, @LastSeqVal, @AddedCount, SYSUTCDATETIME()
                );
            END;
            """;

        var cpParams = new DynamicParameters();
        cpParams.Add("CaptureInstance", captureInstance, DbType.String, size: 128);
        cpParams.Add("EntityName", entityName, DbType.String, size: 64);
        cpParams.Add("LastLsn", lastLsn, DbType.Binary, size: 10);
        cpParams.Add("LastSeqVal", lastSeqVal, DbType.Binary, size: 10);
        cpParams.Add("AddedCount", insertedCount, DbType.Int64);

        await conn.ExecuteAsync(
            new CommandDefinition(checkpointSql, cpParams, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        return insertedCount;
    }

    public static AuditDiffResult BuildChangesJson(
        IReadOnlyDictionary<string, object?>? before,
        IReadOnlyDictionary<string, object?>? after,
        string action)
    {
        var changedNames = new List<string>();
        var diffMap = new Dictionary<string, AuditFieldDiff>(StringComparer.Ordinal);

        if (string.Equals(action, "UPDATE", StringComparison.Ordinal))
        {
            if (before is null || after is null)
            {
                return new AuditDiffResult(null, null, changedNames);
            }

            foreach (var kvp in after)
            {
                var col = kvp.Key;
                if (IsIgnoredColumn(col))
                {
                    continue;
                }

                before.TryGetValue(col, out var oldRaw);
                var newRaw = kvp.Value;

                if (oldRaw is byte[] || newRaw is byte[])
                {
                    continue;
                }

                if (ValuesEqual(oldRaw, newRaw))
                {
                    continue;
                }

                changedNames.Add(col);
                diffMap[col] = new AuditFieldDiff(NormalizeForDisplay(oldRaw), NormalizeForDisplay(newRaw));
            }
        }
        else if (string.Equals(action, "CREATE", StringComparison.Ordinal))
        {
            if (after is null)
            {
                return new AuditDiffResult(null, null, changedNames);
            }

            foreach (var kvp in after)
            {
                var col = kvp.Key;
                if (IsIgnoredColumn(col) || kvp.Value is null || kvp.Value is DBNull || kvp.Value is byte[])
                {
                    continue;
                }

                var newVal = NormalizeForDisplay(kvp.Value);
                if (newVal is string strVal && strVal.Length == 0)
                {
                    continue;
                }

                changedNames.Add(col);
                diffMap[col] = new AuditFieldDiff(null, newVal);
            }
        }
        else if (string.Equals(action, "DELETE", StringComparison.Ordinal))
        {
            if (before is null)
            {
                return new AuditDiffResult(null, null, changedNames);
            }

            foreach (var kvp in before)
            {
                var col = kvp.Key;
                if (IsIgnoredColumn(col) || kvp.Value is null || kvp.Value is DBNull || kvp.Value is byte[])
                {
                    continue;
                }

                var oldVal = NormalizeForDisplay(kvp.Value);
                if (oldVal is string strVal && strVal.Length == 0)
                {
                    continue;
                }

                changedNames.Add(col);
                diffMap[col] = new AuditFieldDiff(oldVal, null);
            }
        }

        if (changedNames.Count == 0)
        {
            return new AuditDiffResult(null, null, changedNames);
        }

        var csv = TruncateChangedFieldsCsv(changedNames);
        var json = JsonSerializer.Serialize(diffMap, JsonOptions);
        return new AuditDiffResult(csv, json, changedNames);
    }

    public static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    private static DynamicParameters BuildInsertParameters(AuditLogInsert entry)
    {
        var p = new DynamicParameters();
        p.Add("EntityName", entry.EntityName, DbType.String, size: 64);
        p.Add("RecordId", entry.RecordId, DbType.String, size: 64);
        p.Add("RecordKey", Truncate(entry.RecordKey, 100), DbType.String, size: 100);
        p.Add("SecondaryKey", Truncate(entry.SecondaryKey, 100), DbType.String, size: 100);
        p.Add("Action", entry.Action, DbType.AnsiString, size: 16);
        p.Add("ChangedFields", entry.ChangedFields, DbType.String, size: 1000);
        p.Add("ChangesJson", entry.ChangesJson, DbType.String);
        p.Add("ActorId", Truncate(entry.ActorId, 64), DbType.String, size: 64);
        p.Add("ActorEmail", Truncate(entry.ActorEmail, 150), DbType.String, size: 150);
        p.Add("ActorName", Truncate(entry.ActorName, 150), DbType.String, size: 150);
        p.Add("Source", entry.Source, DbType.AnsiString, size: 40);
        p.Add("IpAddress", Truncate(entry.IpAddress, 45), DbType.AnsiString, size: 45);
        p.Add("UserAgent", Truncate(entry.UserAgent, 250), DbType.String, size: 250);
        p.Add("OccurredAtUtc", entry.OccurredAtUtc, DbType.DateTime2);
        p.Add("CaptureMethod", entry.CaptureMethod, DbType.AnsiString, size: 16);
        p.Add("CdcLsn", entry.CdcLsn, DbType.Binary, size: 10);
        p.Add("CdcSeqVal", entry.CdcSeqVal, DbType.Binary, size: 10);
        return p;
    }

    private static bool IsIgnoredColumn(string columnName) =>
        columnName.StartsWith("__$", StringComparison.Ordinal) ||
        columnName.StartsWith("__commit", StringComparison.OrdinalIgnoreCase) ||
        IgnoredDiffColumns.Contains(columnName);

    private static bool ValuesEqual(object? a, object? b)
    {
        var aNull = a is null || a is DBNull;
        var bNull = b is null || b is DBNull;
        if (aNull && bNull)
        {
            return true;
        }

        if (aNull || bNull)
        {
            return false;
        }

        if (a is string sa && b is string sb)
        {
            return string.Equals(sa, sb, StringComparison.Ordinal);
        }

        if (a is DateTime da && b is DateTime db)
        {
            return da == db;
        }

        if (a is DateTimeOffset doa && b is DateTimeOffset dob)
        {
            return doa == dob;
        }

        return Equals(a, b);
    }

    private static object? NormalizeForDisplay(object? value)
    {
        if (value is null || value is DBNull)
        {
            return null;
        }

        return value switch
        {
            string s => s.Length > MaxValueDisplayLength
                ? string.Concat(s.AsSpan(0, MaxValueDisplayLength), "… [truncated]")
                : s,
            DateTime dt => dt.ToString("yyyy-MM-ddTHH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
            DateTimeOffset dto => dto.ToString("O", CultureInfo.InvariantCulture),
            bool or byte or short or int or long or float or double or decimal => value,
            _ => value.ToString()
        };
    }

    private static string TruncateChangedFieldsCsv(List<string> fieldNames)
    {
        var joined = string.Join(",", fieldNames);
        if (joined.Length <= MaxChangedFieldsLength)
        {
            return joined;
        }

        var cut = joined.LastIndexOf(',', MaxChangedFieldsLength - 5);
        return cut > 0 ? $"{joined[..cut]},..." : joined[..MaxChangedFieldsLength];
    }

    private static readonly JsonSerializerOptions BatchJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        WriteIndented = false
    };

    private static string TruncateRequired(string value, int maxLength)
    {
        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    private sealed record CdcBatchRowPayload(
        string EntityName,
        string RecordId,
        string? RecordKey,
        string? SecondaryKey,
        string Action,
        string? ChangedFields,
        string? ChangesJson,
        string? ActorId,
        string? ActorEmail,
        string? ActorName,
        string Source,
        string? IpAddress,
        string? UserAgent,
        DateTime OccurredAtUtc,
        string CaptureMethod,
        string? CdcLsnHex,
        string? CdcSeqValHex,
        bool DedupApiV2);

    private sealed record AuditFieldDiff(
        [property: JsonPropertyName("old")] object? Old,
        [property: JsonPropertyName("new")] object? New);
}
