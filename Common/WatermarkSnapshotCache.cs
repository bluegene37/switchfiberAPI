using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using SwitchReadApi.Data;

namespace SwitchReadApi.Common;

/// <summary>
/// Caches pre-compressed gzip JSON snapshots for unpaginated v1 reads,
/// validating table freshness against a lightweight SQL watermark on every request.
/// </summary>
public sealed class WatermarkSnapshotCache
{
    private static readonly TimeSpan MaxEntryAge = TimeSpan.FromMinutes(5);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private sealed record CacheEntry(string Watermark, byte[] GzipBytes, int RowCount, DateTime CreatedUtc);

    private readonly ConcurrentDictionary<string, CacheEntry> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public async Task<IResult> ExecuteSnapshotAsync<T>(
        HttpContext httpContext,
        SqlConnectionFactory db,
        string cacheKey,
        string watermarkSql,
        string selectSql,
        bool forceFresh,
        Func<IReadOnlyList<T>, object>? wrapper = null,
        CancellationToken ct = default)
    {
        await using var conn = db.CreateConnection();
        await conn.OpenAsync(ct);

        var watermark = await conn.ExecuteScalarAsync<string>(
            new CommandDefinition(watermarkSql, commandTimeout: 15, cancellationToken: ct)) ?? string.Empty;

        var now = DateTime.UtcNow;
        if (!forceFresh &&
            _entries.TryGetValue(cacheKey, out var cached) &&
            string.Equals(cached.Watermark, watermark, StringComparison.Ordinal) &&
            (now - cached.CreatedUtc) < MaxEntryAge)
        {
            return new PrecompressedJsonResult(cached.GzipBytes, cached.RowCount, "WATERMARK-HIT");
        }

        var gate = _locks.GetOrAdd(cacheKey, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            now = DateTime.UtcNow;
            if (!forceFresh &&
                _entries.TryGetValue(cacheKey, out cached) &&
                string.Equals(cached.Watermark, watermark, StringComparison.Ordinal) &&
                (now - cached.CreatedUtc) < MaxEntryAge)
            {
                return new PrecompressedJsonResult(cached.GzipBytes, cached.RowCount, "WATERMARK-HIT");
            }

            var items = (await conn.QueryAsync<T>(
                new CommandDefinition(selectSql, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

            object payload = wrapper is not null ? wrapper(items) : items;

            byte[] gzipBytes;
            using (var ms = new MemoryStream())
            {
                await using (var gzip = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                {
                    await JsonSerializer.SerializeAsync(gzip, payload, payload.GetType(), JsonOptions, ct);
                }

                gzipBytes = ms.ToArray();
            }

            _entries[cacheKey] = new CacheEntry(watermark, gzipBytes, items.Count, DateTime.UtcNow);
            var status = forceFresh ? "FRESH-BYPASS" : "WATERMARK-MISS";
            return new PrecompressedJsonResult(gzipBytes, items.Count, status);
        }
        finally
        {
            gate.Release();
        }
    }

    private sealed class PrecompressedJsonResult : IResult
    {
        private readonly byte[] _gzipBytes;
        private readonly int _rowCount;
        private readonly string _cacheStatus;

        public PrecompressedJsonResult(byte[] gzipBytes, int rowCount, string cacheStatus)
        {
            _gzipBytes = gzipBytes;
            _rowCount = rowCount;
            _cacheStatus = cacheStatus;
        }

        public async Task ExecuteAsync(HttpContext httpContext)
        {
            var response = httpContext.Response;
            response.StatusCode = StatusCodes.Status200OK;
            response.ContentType = "application/json; charset=utf-8";
            response.Headers["X-Total-Count"] = _rowCount.ToString();
            response.Headers["X-Cache-Status"] = _cacheStatus;

            var existingVary = response.Headers.Vary.ToString();
            if (string.IsNullOrEmpty(existingVary))
            {
                response.Headers.Vary = "Accept-Encoding";
            }
            else if (!existingVary.Contains("Accept-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                response.Headers.Vary = $"{existingVary}, Accept-Encoding";
            }

            var acceptsGzip = httpContext.Request.Headers.AcceptEncoding.ToString()
                .Contains("gzip", StringComparison.OrdinalIgnoreCase);

            var isHead = HttpMethods.IsHead(httpContext.Request.Method);

            if (acceptsGzip)
            {
                response.Headers.ContentEncoding = "gzip";
                response.ContentLength = _gzipBytes.Length;
                if (!isHead)
                {
                    await response.Body.WriteAsync(_gzipBytes, httpContext.RequestAborted);
                }
            }
            else if (!isHead)
            {
                await using var ms = new MemoryStream(_gzipBytes, writable: false);
                await using var gunzip = new GZipStream(ms, CompressionMode.Decompress);
                await gunzip.CopyToAsync(response.Body, httpContext.RequestAborted);
            }
        }
    }
}
