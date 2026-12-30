using System.Data;
using System.Diagnostics;
using System.Globalization;
using Dapper;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using SwitchReadApi.Configuration;
using SwitchReadApi.Data;
using SwitchReadApi.Models;
using SwitchReadApi.Services;

namespace SwitchReadApi.Audit;

/// <summary>
/// Asynchronous, trigger-free CDC collector that polls SQL Server change tables with an ultra-cheap MAX(LSN)
/// fast-path and materializes compact JSON field diffs into dbo.AuditLogs.
/// </summary>
public sealed class CdcAuditCollectorService : BackgroundService
{
    private const string AppLockResource = "SwitchReadApi_CdcAuditCollector";
    private static readonly byte[] ZeroBinary10 = new byte[10];
    private static readonly HashSet<string> AssignmentBridgeColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        "AssignedEmail", "AssignedTeamId", "ModifiedBy", "ModifiedDate", "assignedBy", "assignedDate"
    };

    private readonly SqlConnectionFactory _db;
    private readonly AuditWriter _writer;
    private readonly AuditUserCache _userCache;
    private readonly IOutputCacheStore _outputCacheStore;
    private readonly JobOrderWorkflowService _jobOrderWorkflow;
    private readonly AuditOptions _options;
    private readonly ILogger<CdcAuditCollectorService> _logger;

    private readonly object _telemetryLock = new();
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);
    private volatile bool _paused;
    private volatile bool _runNowRequested;
    private int _overridePollIntervalSeconds;
    private DateTime? _lastPollUtc;
    private long _lastPollDurationMs;
    private long _totalCapturedSinceStart;
    private int _trackedEntitiesCount = AuditEntityRegistry.All.Count;
    private string? _lastError;

    private IReadOnlyList<AuditEntitySpec>? _activeEntities;
    private DateTimeOffset _activeEntitiesLoadedAtUtc = DateTimeOffset.MinValue;
    private static readonly TimeSpan ActiveEntitiesRefreshInterval = TimeSpan.FromMinutes(10);
    private Dictionary<string, CheckpointState> _cachedCheckpoints = new(StringComparer.OrdinalIgnoreCase);

    public CdcAuditCollectorService(
        SqlConnectionFactory db,
        AuditWriter writer,
        AuditUserCache userCache,
        IOutputCacheStore outputCacheStore,
        JobOrderWorkflowService jobOrderWorkflow,
        IOptions<AuditOptions> options,
        ILogger<CdcAuditCollectorService> logger)
    {
        _db = db;
        _writer = writer;
        _userCache = userCache;
        _outputCacheStore = outputCacheStore;
        _jobOrderWorkflow = jobOrderWorkflow;
        _options = options.Value;
        _logger = logger;
    }

    public bool IsPaused => _paused;
    public int EffectivePollIntervalSeconds =>
        _overridePollIntervalSeconds > 0
            ? Math.Clamp(_overridePollIntervalSeconds, 5, 300)
            : Math.Clamp(_options.PollIntervalSeconds, 5, 300);

    public void SetPaused(bool paused)
    {
        _paused = paused;
        if (!paused)
        {
            WakeLoop();
        }
    }

    public void TriggerNow()
    {
        _runNowRequested = true;
        WakeLoop();
    }

    public void UpdatePollIntervalSeconds(int seconds)
    {
        Volatile.Write(ref _overridePollIntervalSeconds, Math.Clamp(seconds, 5, 300));
        WakeLoop();
    }

    private void WakeLoop()
    {
        if (_wakeSignal.CurrentCount == 0)
        {
            try
            {
                _wakeSignal.Release();
            }
            catch (SemaphoreFullException)
            {
                // Already signaled
            }
        }
    }

    public AuditHealthDto GetHealthSnapshot()
    {
        lock (_telemetryLock)
        {
            return new AuditHealthDto(
                Enabled: _options.Enabled && !_paused,
                PollIntervalSeconds: EffectivePollIntervalSeconds,
                BatchSize: Math.Clamp(_options.BatchSize, 10, 1000),
                LastPollUtc: _lastPollUtc,
                LastPollDurationMs: _lastPollDurationMs,
                TotalCapturedSinceStart: _totalCapturedSinceStart,
                TrackedEntitiesCount: _trackedEntitiesCount,
                LastError: _lastError);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation("CdcAuditCollectorService is disabled via Audit:Enabled=false.");
            return;
        }

        // Let the web host start and answer health checks immediately before the first poll.
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var runNow = _runNowRequested;
            _runNowRequested = false;

            if (!_paused || runNow)
            {
                await RunPollTickAsync(stoppingToken);
            }

            try
            {
                await _wakeSignal.WaitAsync(TimeSpan.FromSeconds(EffectivePollIntervalSeconds), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task RunPollTickAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        long capturedInTick = 0;

        try
        {
            var entities = await EnsureActiveEntitiesAsync(ct);
            if (entities.Count == 0)
            {
                UpdateTelemetry(sw.ElapsedMilliseconds, 0, null, 0);
                return;
            }

            if (_cachedCheckpoints.Count == 0)
            {
                await using var cpConn = _db.CreateConnection();
                await cpConn.OpenAsync(ct);
                _cachedCheckpoints = await LoadCheckpointsAsync(cpConn, ct);
            }

            // 1-query idle fast-path: latest (__$start_lsn, __$seqval) per capture table (backward clustered index seek).
            var maxPositions = await QueryMaxPositionsAsync(entities, ct);
            var hasPendingWork = false;
            foreach (var entity in entities)
            {
                if (!maxPositions.TryGetValue(entity.CaptureInstance, out var maxPos) ||
                    maxPos.MaxLsn is null ||
                    maxPos.MaxSeqVal is null)
                {
                    continue;
                }

                if (!_cachedCheckpoints.TryGetValue(entity.CaptureInstance, out var cp) ||
                    ComparePosition(maxPos.MaxLsn, maxPos.MaxSeqVal, cp.LastLsn, cp.LastSeqVal) > 0)
                {
                    hasPendingWork = true;
                    break;
                }
            }

            if (!hasPendingWork)
            {
                UpdateTelemetry(sw.ElapsedMilliseconds, 0, null, entities.Count);
                return;
            }

            await using var writeConn = _db.CreateWriteConnection();
            await writeConn.OpenAsync(ct);

            if (!await TryAcquireAppLockAsync(writeConn, ct))
            {
                UpdateTelemetry(sw.ElapsedMilliseconds, 0, null, entities.Count);
                return;
            }

            try
            {
                _cachedCheckpoints = await LoadCheckpointsAsync(writeConn, ct);

                var batchSize = Math.Clamp(_options.BatchSize, 10, 1000);
                var maxBatches = Math.Clamp(_options.MaxBatchesPerTablePerTick, 1, 50);
                var yieldMs = Math.Clamp(_options.BatchYieldMs, 0, 5000);

                foreach (var entity in entities)
                {
                    if (!maxPositions.TryGetValue(entity.CaptureInstance, out var maxPos) ||
                        maxPos.MaxLsn is null ||
                        maxPos.MaxSeqVal is null)
                    {
                        continue;
                    }

                    var cp = _cachedCheckpoints.TryGetValue(entity.CaptureInstance, out var existingCp)
                        ? existingCp
                        : new CheckpointState(ZeroBinary10, ZeroBinary10);

                    if (ComparePosition(maxPos.MaxLsn, maxPos.MaxSeqVal, cp.LastLsn, cp.LastSeqVal) <= 0)
                    {
                        continue;
                    }

                    for (var batchNum = 0; batchNum < maxBatches; batchNum++)
                    {
                        var batchResult = await ProcessNextBatchAsync(writeConn, entity, cp, batchSize, ct);
                        if (!batchResult.HadEvents)
                        {
                            break;
                        }

                        cp = new CheckpointState(batchResult.MaxLsn, batchResult.MaxSeqVal);
                        _cachedCheckpoints[entity.CaptureInstance] = cp;
                        capturedInTick += batchResult.InsertedCount;

                        if (!batchResult.MayHaveMore)
                        {
                            break;
                        }

                        if (yieldMs > 0)
                        {
                            await Task.Delay(yieldMs, ct);
                        }
                    }
                }
            }
            finally
            {
                await ReleaseAppLockSafeAsync(writeConn);
            }

            if (capturedInTick > 0)
            {
                await _outputCacheStore.EvictByTagAsync(AuditWriter.AuditCacheTag, ct);
            }

            UpdateTelemetry(sw.ElapsedMilliseconds, capturedInTick, null, entities.Count);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CdcAuditCollectorService poll tick failed after {ElapsedMs} ms.", sw.ElapsedMilliseconds);
            UpdateTelemetry(sw.ElapsedMilliseconds, capturedInTick, $"{ex.GetType().Name}: {ex.Message}", _activeEntities?.Count ?? AuditEntityRegistry.All.Count);
        }
    }

    private async Task<IReadOnlyList<AuditEntitySpec>> EnsureActiveEntitiesAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (_activeEntities is not null &&
            _activeEntities.Count > 0 &&
            (now - _activeEntitiesLoadedAtUtc) < ActiveEntitiesRefreshInterval)
        {
            return _activeEntities;
        }

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        const string sql = "SELECT capture_instance FROM cdc.change_tables;";
        var activeSet = new HashSet<string>(
            await conn.QueryAsync<string>(new CommandDefinition(sql, commandTimeout: 15, cancellationToken: ct)),
            StringComparer.OrdinalIgnoreCase);

        var matched = AuditEntityRegistry.All
            .Where(spec => activeSet.Contains(spec.CaptureInstance))
            .ToList();

        _activeEntities = matched;
        _activeEntitiesLoadedAtUtc = now;
        return matched;
    }

    private async Task<Dictionary<string, CheckpointState>> LoadCheckpointsAsync(SqlConnection conn, CancellationToken ct)
    {
        const string sql = "SELECT CaptureInstance, LastLsn, LastSeqVal FROM dbo.AuditSyncCheckpoints;";
        var rows = await conn.QueryAsync<CheckpointRow>(
            new CommandDefinition(sql, commandTimeout: 15, cancellationToken: ct));

        var map = new Dictionary<string, CheckpointState>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            if (!string.IsNullOrWhiteSpace(row.CaptureInstance) &&
                row.LastLsn is { Length: 10 } &&
                row.LastSeqVal is { Length: 10 })
            {
                map[row.CaptureInstance] = new CheckpointState(row.LastLsn, row.LastSeqVal);
            }
        }

        return map;
    }

    private async Task<Dictionary<string, MaxPositionRow>> QueryMaxPositionsAsync(
        IReadOnlyList<AuditEntitySpec> entities,
        CancellationToken ct)
    {
        var unionParts = entities.Select((e, i) =>
            $"SELECT CaptureInstance, MaxLsn, MaxSeqVal FROM (SELECT TOP (1) N'{e.CaptureInstance}' AS CaptureInstance, __$start_lsn AS MaxLsn, __$seqval AS MaxSeqVal FROM cdc.[{e.CaptureInstance}_CT] ORDER BY __$start_lsn DESC, __$seqval DESC) AS q{i}");
        var sql = string.Join("\nUNION ALL\n", unionParts) + ";";

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        var rows = await conn.QueryAsync<MaxPositionRow>(
            new CommandDefinition(sql, commandTimeout: 20, cancellationToken: ct));

        var result = new Dictionary<string, MaxPositionRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            result[row.CaptureInstance] = row;
        }

        return result;
    }

    private async Task<BatchProcessResult> ProcessNextBatchAsync(
        SqlConnection writeConn,
        AuditEntitySpec spec,
        CheckpointState cp,
        int batchSize,
        CancellationToken ct)
    {
        var ctTable = $"cdc.[{spec.CaptureInstance}_CT]";
        var fetchSql = $"""
            WITH NextEvents AS (
                SELECT DISTINCT TOP (@BatchSize) __$start_lsn, __$seqval
                FROM {ctTable}
                WHERE __$start_lsn > @LastLsn
                   OR (__$start_lsn = @LastLsn AND __$seqval > @LastSeqVal)
                ORDER BY __$start_lsn ASC, __$seqval ASC
            )
            SELECT
                ct.*,
                COALESCE(sys.fn_cdc_map_lsn_to_time(ct.__$start_lsn), SYSUTCDATETIME()) AS __commit_time_utc
            FROM {ctTable} ct
            INNER JOIN NextEvents ne
                ON ct.__$start_lsn = ne.__$start_lsn
               AND ct.__$seqval = ne.__$seqval
            ORDER BY ct.__$start_lsn ASC, ct.__$seqval ASC, ct.__$operation ASC;
            """;

        var parameters = new DynamicParameters();
        parameters.Add("BatchSize", batchSize, DbType.Int32);
        parameters.Add("LastLsn", cp.LastLsn, DbType.Binary, size: 10);
        parameters.Add("LastSeqVal", cp.LastSeqVal, DbType.Binary, size: 10);

        var dynamicRows = (await writeConn.QueryAsync(
            new CommandDefinition(fetchSql, parameters, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

        if (dynamicRows.Count == 0)
        {
            return new BatchProcessResult(false, false, 0, cp.LastLsn, cp.LastSeqVal);
        }

        // Group row snapshots in chronological CDC event order by (__$start_lsn, __$seqval).
        var events = new List<CdcEventGroup>();
        CdcEventGroup? currentGroup = null;

        foreach (var dyn in dynamicRows)
        {
            var dict = ToCaseInsensitiveDict((IDictionary<string, object?>)dyn);
            if (dict["__$start_lsn"] is not byte[] lsn || dict["__$seqval"] is not byte[] seqVal)
            {
                continue;
            }

            var op = Convert.ToInt32(dict["__$operation"]);
            var commitUtc = dict.TryGetValue("__commit_time_utc", out var tsObj) && tsObj is DateTime dt
                ? DateTime.SpecifyKind(dt, DateTimeKind.Utc)
                : DateTime.UtcNow;

            if (currentGroup is null ||
                CompareBinary(currentGroup.StartLsn, lsn) != 0 ||
                CompareBinary(currentGroup.SeqVal, seqVal) != 0)
            {
                currentGroup = new CdcEventGroup(lsn, seqVal, commitUtc);
                events.Add(currentGroup);
            }

            switch (op)
            {
                case 1:
                    currentGroup.Deletes.Add(dict);
                    break;
                case 2:
                    currentGroup.Inserts.Add(dict);
                    break;
                case 3:
                    currentGroup.BeforeUpdate = dict;
                    break;
                case 4:
                    currentGroup.AfterUpdate = dict;
                    break;
            }
        }

        if (events.Count == 0)
        {
            return new BatchProcessResult(false, false, 0, cp.LastLsn, cp.LastSeqVal);
        }

        var isJobOrderEntity = string.Equals(spec.EntityName, "JobOrder", StringComparison.OrdinalIgnoreCase);
        var subscriberSyncIds = isJobOrderEntity ? new HashSet<int>() : null;
        var contractTriggerIds = isJobOrderEntity ? new HashSet<int>() : null;

        var inserts = new List<AuditLogInsert>(events.Count);
        foreach (var ev in events)
        {
            if (ev.BeforeUpdate is not null && ev.AfterUpdate is not null)
            {
                var diff = AuditWriter.BuildChangesJson(ev.BeforeUpdate, ev.AfterUpdate, "UPDATE");
                if (diff.ChangedFieldNames.Count > 0)
                {
                    inserts.Add(await BuildAuditInsertAsync(spec, "UPDATE", ev.AfterUpdate, ev, diff, ct));
                }

                if (isJobOrderEntity)
                {
                    CollectJobOrderTriggers(spec.PkColumn, ev.BeforeUpdate, ev.AfterUpdate, subscriberSyncIds!, contractTriggerIds!);
                }
            }

            foreach (var insRow in ev.Inserts)
            {
                var diff = AuditWriter.BuildChangesJson(null, insRow, "CREATE");
                inserts.Add(await BuildAuditInsertAsync(spec, "CREATE", insRow, ev, diff, ct));

                if (isJobOrderEntity)
                {
                    CollectJobOrderTriggers(spec.PkColumn, beforeRow: null, afterRow: insRow, subscriberSyncIds!, contractTriggerIds!);
                }
            }

            foreach (var delRow in ev.Deletes)
            {
                var diff = AuditWriter.BuildChangesJson(delRow, null, "DELETE");
                inserts.Add(await BuildAuditInsertAsync(spec, "DELETE", delRow, ev, diff, ct));
            }
        }

        var lastEv = events[^1];
        await using var tx = (SqlTransaction)await writeConn.BeginTransactionAsync(ct);
        var insertedCount = await _writer.WriteCdcBatchAndCheckpointAsync(
            writeConn,
            tx,
            spec.CaptureInstance,
            spec.EntityName,
            lastEv.StartLsn,
            lastEv.SeqVal,
            inserts,
            dedupAgainstApiV2: spec.HasDirectApiV2Writes,
            ct);
        await tx.CommitAsync(ct);

        if (isJobOrderEntity)
        {
            await RunJobOrderPostCommitWorkflowsAsync(subscriberSyncIds!, contractTriggerIds!, ct);
        }

        return new BatchProcessResult(
            HadEvents: true,
            MayHaveMore: events.Count >= batchSize,
            InsertedCount: insertedCount,
            MaxLsn: lastEv.StartLsn,
            MaxSeqVal: lastEv.SeqVal);
    }

    private static void CollectJobOrderTriggers(
        string pkColumn,
        IReadOnlyDictionary<string, object?>? beforeRow,
        IReadOnlyDictionary<string, object?> afterRow,
        HashSet<int> subscriberSyncIds,
        HashSet<int> contractTriggerIds)
    {
        if (!AuditEntityRegistry.TryGetNonEmptyString(afterRow, pkColumn, out var pkStr) ||
            !int.TryParse(pkStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var joId) ||
            joId <= 0)
        {
            return;
        }

        var beforeStatus = beforeRow is not null && AuditEntityRegistry.TryGetNonEmptyString(beforeRow, "Status", out var bs)
            ? bs
            : null;
        var afterStatus = AuditEntityRegistry.TryGetNonEmptyString(afterRow, "Status", out var asVal)
            ? asVal
            : null;

        if (string.IsNullOrWhiteSpace(afterStatus) ||
            string.Equals(beforeStatus?.Trim(), afterStatus.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (string.Equals(afterStatus.Trim(), "Activated", StringComparison.OrdinalIgnoreCase))
        {
            subscriberSyncIds.Add(joId);
        }

        if (JobOrderWorkflowService.IsContractEligibleStatus(afterStatus))
        {
            contractTriggerIds.Add(joId);
        }
    }

    private async Task RunJobOrderPostCommitWorkflowsAsync(
        HashSet<int> subscriberSyncIds,
        HashSet<int> contractTriggerIds,
        CancellationToken ct)
    {
        var systemActor = new ResolvedAuditActor(null, null, "CDC Workflow");

        foreach (var joId in subscriberSyncIds)
        {
            try
            {
                await _jobOrderWorkflow.EnsureSubscriberForActivatedJobOrderAsync(joId, systemActor, "SYSTEM_JOB", ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "CDC post-commit subscriber sync failed for JobOrder {JobOrderId}.", joId);
            }
        }

        foreach (var joId in contractTriggerIds)
        {
            try
            {
                await _jobOrderWorkflow.SendContractEmailAsync(joId, force: false, systemActor, "SYSTEM_JOB", ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "CDC post-commit contract email failed for JobOrder {JobOrderId}.", joId);
            }
        }
    }

    private async Task<AuditLogInsert> BuildAuditInsertAsync(
        AuditEntitySpec spec,
        string action,
        IReadOnlyDictionary<string, object?> row,
        CdcEventGroup ev,
        AuditDiffResult diff,
        CancellationToken ct)
    {
        var recordId = AuditEntityRegistry.TryGetNonEmptyString(row, spec.PkColumn, out var pkVal)
            ? pkVal
            : "0";

        string? recordKey = null;
        if (spec.RecordKeyColumn is not null &&
            AuditEntityRegistry.TryGetNonEmptyString(row, spec.RecordKeyColumn, out var rkVal))
        {
            recordKey = rkVal;
        }

        string? secondaryKey = null;
        if (spec.SecondaryKeyColumn is not null &&
            AuditEntityRegistry.TryGetNonEmptyString(row, spec.SecondaryKeyColumn, out var skVal))
        {
            secondaryKey = skVal;
        }

        var rawActor = AuditEntityRegistry.ExtractRawActor(spec, action, row, diff.ChangedFieldNames);
        var actor = await _userCache.ResolveAsync(rawActor, ct);
        var source = AuditEntityRegistry.ClassifySource(spec, action, row, diff.ChangedFieldNames, actor.ActorEmail);

        var dedupApiV2 = spec.HasDirectApiV2Writes ||
            ((spec.EntityName is "JobOrder" or "ServiceOrders") &&
             string.Equals(action, "UPDATE", StringComparison.Ordinal) &&
             diff.ChangedFieldNames.Count > 0 &&
             diff.ChangedFieldNames.All(f => AssignmentBridgeColumns.Contains(f)));

        return new AuditLogInsert(
            EntityName: spec.EntityName,
            RecordId: recordId,
            RecordKey: recordKey,
            SecondaryKey: secondaryKey,
            Action: action,
            ChangedFields: diff.ChangedFieldsCsv,
            ChangesJson: diff.ChangesJson,
            ActorId: actor.ActorId,
            ActorEmail: actor.ActorEmail,
            ActorName: actor.ActorName,
            Source: source,
            IpAddress: null,
            UserAgent: null,
            OccurredAtUtc: ev.CommitTimeUtc,
            CaptureMethod: "CDC",
            CdcLsn: ev.StartLsn,
            CdcSeqVal: ev.SeqVal,
            DedupAgainstApiV2: dedupApiV2);
    }

    private static async Task<bool> TryAcquireAppLockAsync(SqlConnection conn, CancellationToken ct)
    {
        const string sql = """
            DECLARE @rc INT;
            EXEC @rc = sp_getapplock
                @Resource = @Resource,
                @LockMode = N'Exclusive',
                @LockOwner = N'Session',
                @LockTimeout = 0;
            SELECT @rc;
            """;

        var rc = await conn.ExecuteScalarAsync<int>(
            new CommandDefinition(sql, new { Resource = AppLockResource }, commandTimeout: 10, cancellationToken: ct));
        return rc >= 0;
    }

    private static async Task ReleaseAppLockSafeAsync(SqlConnection conn)
    {
        try
        {
            if (conn.State == ConnectionState.Open)
            {
                const string sql = "EXEC sp_releaseapplock @Resource = @Resource, @LockOwner = N'Session';";
                await conn.ExecuteAsync(new CommandDefinition(sql, new { Resource = AppLockResource }, commandTimeout: 5));
            }
        }
        catch
        {
            // Closing the connection automatically releases session-scoped applocks.
        }
    }

    private void UpdateTelemetry(long durationMs, long addedEvents, string? error, int trackedCount)
    {
        lock (_telemetryLock)
        {
            _lastPollUtc = DateTime.UtcNow;
            _lastPollDurationMs = durationMs;
            _totalCapturedSinceStart += addedEvents;
            _trackedEntitiesCount = trackedCount;
            _lastError = error;
        }
    }

    private static Dictionary<string, object?> ToCaseInsensitiveDict(IDictionary<string, object?> source)
    {
        var dict = new Dictionary<string, object?>(source.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in source)
        {
            dict[kvp.Key] = kvp.Value;
        }

        return dict;
    }

    internal static int ComparePosition(byte[] lsnA, byte[] seqA, byte[] lsnB, byte[] seqB)
    {
        var lsnCmp = CompareBinary(lsnA, lsnB);
        return lsnCmp != 0 ? lsnCmp : CompareBinary(seqA, seqB);
    }

    private static int CompareBinary(byte[] a, byte[] b)
    {
        var len = Math.Min(a.Length, b.Length);
        for (var i = 0; i < len; i++)
        {
            var cmp = a[i].CompareTo(b[i]);
            if (cmp != 0)
            {
                return cmp;
            }
        }

        return a.Length.CompareTo(b.Length);
    }

    private sealed record CheckpointState(byte[] LastLsn, byte[] LastSeqVal);

    private sealed class CheckpointRow
    {
        public string CaptureInstance { get; set; } = string.Empty;
        public byte[]? LastLsn { get; set; }
        public byte[]? LastSeqVal { get; set; }
    }

    private sealed class MaxPositionRow
    {
        public string CaptureInstance { get; set; } = string.Empty;
        public byte[]? MaxLsn { get; set; }
        public byte[]? MaxSeqVal { get; set; }
    }

    private sealed class CdcEventGroup(byte[] startLsn, byte[] seqVal, DateTime commitTimeUtc)
    {
        public byte[] StartLsn { get; } = startLsn;
        public byte[] SeqVal { get; } = seqVal;
        public DateTime CommitTimeUtc { get; } = commitTimeUtc;
        public Dictionary<string, object?>? BeforeUpdate { get; set; }
        public Dictionary<string, object?>? AfterUpdate { get; set; }
        public List<Dictionary<string, object?>> Inserts { get; } = [];
        public List<Dictionary<string, object?>> Deletes { get; } = [];
    }

    private sealed record BatchProcessResult(
        bool HadEvents,
        bool MayHaveMore,
        int InsertedCount,
        byte[] MaxLsn,
        byte[] MaxSeqVal);
}
