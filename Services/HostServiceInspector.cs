using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using SwitchReadApi.Configuration;
using SwitchReadApi.Data;
using SwitchReadApi.Models;

namespace SwitchReadApi.Services;

public sealed record HttpProbeSnapshot(
    bool Reachable,
    int? StatusCode,
    string HealthStatus,
    string LiveStatus,
    string Message,
    DateTime CheckedAtUtc);

public sealed record WindowsServiceInspection(
    string ServiceName,
    string State,
    string StartMode,
    int? ProcessId,
    string? BinaryPathName,
    bool Installed);

public sealed partial class HostServiceInspector
{
    private static readonly TimeSpan ProbeCacheTtl = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TaskCacheTtl = TimeSpan.FromSeconds(30);

    private static readonly HashSet<string> AllowedConfigPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        @"C:\SwitchInvoicing\appsettings.json",
        @"C:\Services\appsettings.json"
    };

    private static readonly string[] AllowedScheduledTasks =
    [
        @"\PowerSync-Prod-Compaction",
        @"\SwitchFiber-SWITCH_Prod-DailyBackup"
    ];

    [GeneratedRegex(@"^[A-Za-z0-9_.\-]{1,100}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeWindowsServiceNameRegex();

    [GeneratedRegex(@"(password|passwd|pwd|secret|apikey|api_key|token|private|credential|clientsecret)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretKeyRegex();

    [GeneratedRegex(@"(connectionstring|defaultconnection)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConnectionStringKeyRegex();

    [GeneratedRegex(@"(?:Server|Data Source)\s*=\s*([^;]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SqlServerPartRegex();

    [GeneratedRegex(@"(?:Database|Initial Catalog)\s*=\s*([^;]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SqlDatabasePartRegex();

    [GeneratedRegex(@"(?:Trusted_Connection|Integrated Security)\s*=\s*(true|sspi)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SqlIntegratedAuthRegex();

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly SqlConnectionFactory _db;
    private readonly IOptions<DatabaseOptions> _dbOptions;
    private readonly IOptions<CachingOptions> _cachingOptions;
    private readonly IOptions<AuditOptions> _auditOptions;
    private readonly IOptions<SecurityOptions> _securityOptions;
    private readonly ILogger<HostServiceInspector> _logger;
    private readonly string _environmentName;

    private readonly ConcurrentDictionary<string, (DateTime ExpiresAtUtc, HttpProbeSnapshot Snapshot)> _probeCache = new(StringComparer.OrdinalIgnoreCase);
    private (DateTime ExpiresAtUtc, IReadOnlyList<ScheduledTaskItemDto> Items)? _taskCache;
    private readonly object _taskCacheLock = new();

    public HostServiceInspector(
        IHttpClientFactory httpClientFactory,
        SqlConnectionFactory db,
        IOptions<DatabaseOptions> dbOptions,
        IOptions<CachingOptions> cachingOptions,
        IOptions<AuditOptions> auditOptions,
        IOptions<SecurityOptions> securityOptions,
        IHostEnvironment hostEnvironment,
        ILogger<HostServiceInspector> logger)
    {
        _httpClientFactory = httpClientFactory;
        _db = db;
        _dbOptions = dbOptions;
        _cachingOptions = cachingOptions;
        _auditOptions = auditOptions;
        _securityOptions = securityOptions;
        _logger = logger;
        _environmentName = IntegrationConfigStore.NormalizeEnvironmentName(hostEnvironment.EnvironmentName);
    }

    public string EnvironmentName => _environmentName;

    public async Task<HttpProbeSnapshot> ProbeHttpAsync(string url, bool fresh, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (!fresh && _probeCache.TryGetValue(url, out var cached) && cached.ExpiresAtUtc > now)
        {
            return cached.Snapshot;
        }

        HttpProbeSnapshot snapshot;
        try
        {
            var client = _httpClientFactory.CreateClient("IntegrationHealth");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(2));

            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            var code = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                snapshot = new HttpProbeSnapshot(true, code, "HEALTHY", "RUNNING", $"HTTP {code} OK", now);
            }
            else if (code == StatusCodes.Status503ServiceUnavailable)
            {
                snapshot = new HttpProbeSnapshot(true, code, "UNHEALTHY", "DEGRADED", $"HTTP {code} Service Unavailable", now);
            }
            else
            {
                snapshot = new HttpProbeSnapshot(true, code, "WARNING", "DEGRADED", $"HTTP {code}", now);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            snapshot = new HttpProbeSnapshot(false, null, "OFFLINE", "STOPPED", "Probe timed out (2s)", now);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            snapshot = new HttpProbeSnapshot(false, null, "OFFLINE", "STOPPED", ex.Message, now);
        }

        _probeCache[url] = (now.Add(ProbeCacheTtl), snapshot);
        return snapshot;
    }

    public async Task<WindowsServiceInspection> InspectWindowsServiceAsync(string? serviceName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(serviceName) || !SafeWindowsServiceNameRegex().IsMatch(serviceName.Trim()))
        {
            return new WindowsServiceInspection(serviceName ?? string.Empty, "NOT_INSTALLED", "UNKNOWN", null, null, false);
        }

        if (!OperatingSystem.IsWindows())
        {
            return new WindowsServiceInspection(serviceName.Trim(), "UNKNOWN", "UNKNOWN", null, null, false);
        }

        var cleanName = serviceName.Trim();
        var queryOut = await RunCommandCaptureAsync("sc.exe", ["queryex", cleanName], ct);
        if (queryOut.ExitCode != 0 || string.IsNullOrWhiteSpace(queryOut.Stdout))
        {
            return new WindowsServiceInspection(cleanName, "NOT_INSTALLED", "UNKNOWN", null, null, false);
        }

        var state = "UNKNOWN";
        int? pid = null;
        foreach (var rawLine in queryOut.Stdout.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("STATE", StringComparison.OrdinalIgnoreCase))
            {
                if (line.Contains("RUNNING", StringComparison.OrdinalIgnoreCase)) state = "RUNNING";
                else if (line.Contains("STOPPED", StringComparison.OrdinalIgnoreCase)) state = "STOPPED";
                else if (line.Contains("PAUSED", StringComparison.OrdinalIgnoreCase)) state = "PAUSED";
                else if (line.Contains("START_PENDING", StringComparison.OrdinalIgnoreCase)) state = "STARTING";
                else if (line.Contains("STOP_PENDING", StringComparison.OrdinalIgnoreCase)) state = "STOPPING";
            }
            else if (line.StartsWith("PID", StringComparison.OrdinalIgnoreCase))
            {
                var colonIdx = line.IndexOf(':');
                if (colonIdx >= 0 && int.TryParse(line[(colonIdx + 1)..].Trim(), out var parsedPid) && parsedPid > 0)
                {
                    pid = parsedPid;
                }
            }
        }

        var qcOut = await RunCommandCaptureAsync("sc.exe", ["qc", cleanName], ct);
        var startMode = "UNKNOWN";
        string? binaryPath = null;
        if (qcOut.ExitCode == 0 && !string.IsNullOrWhiteSpace(qcOut.Stdout))
        {
            foreach (var rawLine in qcOut.Stdout.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.StartsWith("START_TYPE", StringComparison.OrdinalIgnoreCase))
                {
                    if (line.Contains("AUTO_START", StringComparison.OrdinalIgnoreCase)) startMode = "Automatic";
                    else if (line.Contains("DEMAND_START", StringComparison.OrdinalIgnoreCase)) startMode = "Manual";
                    else if (line.Contains("DISABLED", StringComparison.OrdinalIgnoreCase)) startMode = "Disabled";
                }
                else if (line.StartsWith("BINARY_PATH_NAME", StringComparison.OrdinalIgnoreCase))
                {
                    var colonIdx = line.IndexOf(':');
                    if (colonIdx >= 0)
                    {
                        binaryPath = line[(colonIdx + 1)..].Trim();
                    }
                }
            }
        }

        return new WindowsServiceInspection(cleanName, state, startMode, pid, binaryPath, true);
    }

    public async Task<IReadOnlyList<ScheduledTaskItemDto>> InspectScheduledTasksAsync(bool fresh, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        var now = DateTime.UtcNow;
        lock (_taskCacheLock)
        {
            if (!fresh && _taskCache is { } cached && cached.ExpiresAtUtc > now)
            {
                return cached.Items;
            }
        }

        var results = new List<ScheduledTaskItemDto>(AllowedScheduledTasks.Length);
        foreach (var taskName in AllowedScheduledTasks)
        {
            var output = await RunCommandCaptureAsync("schtasks.exe", ["/Query", "/TN", taskName, "/FO", "LIST", "/V"], ct);
            if (output.ExitCode != 0 || string.IsNullOrWhiteSpace(output.Stdout))
            {
                results.Add(new ScheduledTaskItemDto(taskName.TrimStart('\\'), "Not Found", null, null, null));
                continue;
            }

            string status = "Ready";
            string? lastRun = null;
            string? lastResult = null;
            string? nextRun = null;

            foreach (var rawLine in output.Stdout.Split('\n'))
            {
                var line = rawLine.Trim();
                var sep = line.IndexOf(':');
                if (sep <= 0) continue;
                var key = line[..sep].Trim();
                var val = line[(sep + 1)..].Trim();

                if (key.Equals("Status", StringComparison.OrdinalIgnoreCase)) status = val;
                else if (key.Equals("Last Run Time", StringComparison.OrdinalIgnoreCase)) lastRun = val;
                else if (key.Equals("Last Result", StringComparison.OrdinalIgnoreCase)) lastResult = val;
                else if (key.Equals("Next Run Time", StringComparison.OrdinalIgnoreCase)) nextRun = val;
            }

            results.Add(new ScheduledTaskItemDto(taskName.TrimStart('\\'), status, lastRun, lastResult, nextRun));
        }

        lock (_taskCacheLock)
        {
            _taskCache = (now.Add(TaskCacheTtl), results);
        }

        return results;
    }

    public object? ReadMaskedHostConfig(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        var trimmed = filePath.Trim();
        if (!AllowedConfigPaths.Contains(trimmed))
        {
            return new Dictionary<string, object?> { ["_status"] = "Config path not on inspect allowlist" };
        }

        if (!File.Exists(trimmed))
        {
            return new Dictionary<string, object?> { ["_status"] = "File not found on host" };
        }

        try
        {
            using var fs = new FileStream(trimmed, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var doc = JsonDocument.Parse(fs, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });

            return RedactJsonElement(doc.RootElement, keyName: string.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not parse host config at {Path}", trimmed);
            return new Dictionary<string, object?> { ["_status"] = $"Unable to read config ({ex.GetType().Name})" };
        }
    }

    public object BuildSwitchReadApiRuntimeConfig() => new Dictionary<string, object?>
    {
        ["Environment"] = _environmentName,
        ["Database"] = new Dictionary<string, object?>
        {
            ["DatabaseName"] = _db.GetSafeDatabaseName(),
            ["CommandTimeoutSeconds"] = _dbOptions.Value.CommandTimeoutSeconds,
            ["ConnectTimeoutSeconds"] = _dbOptions.Value.ConnectTimeoutSeconds,
            ["MinPoolSize"] = _dbOptions.Value.MinPoolSize,
            ["MaxPoolSize"] = _dbOptions.Value.MaxPoolSize
        },
        ["Caching"] = new Dictionary<string, object?>
        {
            ["SizeLimitMb"] = _cachingOptions.Value.SizeLimitMb,
            ["PagedTtlSeconds"] = _cachingOptions.Value.PagedTtlSeconds,
            ["SingleItemTtlSeconds"] = _cachingOptions.Value.SingleItemTtlSeconds
        },
        ["Audit"] = new Dictionary<string, object?>
        {
            ["Enabled"] = _auditOptions.Value.Enabled,
            ["PollIntervalSeconds"] = _auditOptions.Value.PollIntervalSeconds,
            ["BatchSize"] = _auditOptions.Value.BatchSize,
            ["CacheTtlSeconds"] = _auditOptions.Value.CacheTtlSeconds
        },
        ["Security"] = new Dictionary<string, object?>
        {
            ["SettingsSessionMinutes"] = _securityOptions.Value.SettingsSessionMinutes,
            ["AdminPasswordUnlockRequired"] = true
        }
    };

    public static bool ContainsForbiddenSecretKey(JsonElement element, out string? offendingKey)
    {
        offendingKey = null;
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in element.EnumerateObject())
            {
                if (SecretKeyRegex().IsMatch(prop.Name) || ConnectionStringKeyRegex().IsMatch(prop.Name))
                {
                    offendingKey = prop.Name;
                    return true;
                }

                if (ContainsForbiddenSecretKey(prop.Value, out offendingKey))
                {
                    return true;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (ContainsForbiddenSecretKey(item, out offendingKey))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static object? RedactJsonElement(JsonElement element, string keyName)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            var str = element.GetString() ?? string.Empty;
            if (ConnectionStringKeyRegex().IsMatch(keyName))
            {
                var srvMatch = SqlServerPartRegex().Match(str);
                var dbMatch = SqlDatabasePartRegex().Match(str);
                var srv = srvMatch.Success ? srvMatch.Groups[1].Value.Trim() : "?";
                var db = dbMatch.Success ? dbMatch.Groups[1].Value.Trim() : "?";
                var auth = SqlIntegratedAuthRegex().IsMatch(str) ? "IntegratedAuth" : "SqlAuth[REDACTED]";
                return $"Server={srv}; Database={db}; Auth={auth}";
            }

            if (SecretKeyRegex().IsMatch(keyName))
            {
                return string.IsNullOrEmpty(str) ? "(empty)" : "[REDACTED]";
            }

            return str;
        }

        return element.ValueKind switch
        {
            JsonValueKind.Object => element.EnumerateObject()
                .ToDictionary(p => p.Name, p => RedactJsonElement(p.Value, p.Name), StringComparer.Ordinal),
            JsonValueKind.Array => element.EnumerateArray()
                .Select(item => RedactJsonElement(item, keyName))
                .ToList(),
            JsonValueKind.Number => element.TryGetInt64(out var l) ? l : element.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    private static async Task<(int ExitCode, string Stdout)> RunCommandCaptureAsync(
        string fileName,
        IReadOnlyList<string> args,
        CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return (-1, string.Empty);
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);
            await proc.WaitForExitAsync(cts.Token);

            var stdout = await stdoutTask;
            _ = await stderrTask;
            return (proc.ExitCode, stdout);
        }
        catch
        {
            return (-1, string.Empty);
        }
    }
}
