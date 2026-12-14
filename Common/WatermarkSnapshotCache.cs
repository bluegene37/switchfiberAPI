using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using Microsoft.Data.SqlClient;
using SwitchReadApi.Data;

namespace SwitchReadApi.Common;

/// <summary>
/// Caches pre-compressed Brotli and Gzip JSON snapshots for unpaginated v1 reads,
/// validating table freshness against a lightweight SQL watermark on every request.
/// </summary>
public sealed class WatermarkSnapshotCache
{
    private static readonly TimeSpan MaxEntryAge = TimeSpan.FromHours(6);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private sealed record CacheEntry(
        string Watermark,
        string ETag,
        byte[] BrotliBytes,
        byte[] GzipBytes,
        int RowCount,
        DateTime CreatedUtc);

    private readonly ConcurrentDictionary<string, CacheEntry> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public void Invalidate(string cacheKey) => _entries.TryRemove(cacheKey, out _);

    public Task<IResult> ExecuteSnapshotAsync<T>(
        HttpContext httpContext,
        SqlConnectionFactory db,
        string cacheKey,
        string watermarkSql,
        string selectSql,
        bool forceFresh,
        Func<IReadOnlyList<T>, object>? wrapper = null,
        CancellationToken ct = default) =>
        ExecuteSnapshotAsync<T>(
            httpContext,
            db,
            cacheKey,
            watermarkSql,
            async (conn, token) => (await conn.QueryAsync<T>(
                new CommandDefinition(selectSql, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: token))).AsList(),
            forceFresh,
            wrapper,
            ct);

    public async Task<IResult> ExecuteSnapshotAsync<T>(
        HttpContext httpContext,
        SqlConnectionFactory db,
        string cacheKey,
        string watermarkSql,
        Func<SqlConnection, CancellationToken, Task<IReadOnlyList<T>>> queryLoader,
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
            return BuildHitResult(httpContext.Request, cached);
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
                return BuildHitResult(httpContext.Request, cached);
            }

            var items = await queryLoader(conn, ct);

            object payload = wrapper is not null ? wrapper(items) : items;
            var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload, payload.GetType(), JsonOptions);

            var brTask = Task.Run(() => CompressBrotli(jsonBytes), ct);
            var gzTask = Task.Run(() => CompressGzip(jsonBytes), ct);
            await Task.WhenAll(brTask, gzTask);

            var brBytes = await brTask;
            var gzipBytes = await gzTask;
            var etag = BuildETag(cacheKey, watermark);

            var entry = new CacheEntry(watermark, etag, brBytes, gzipBytes, items.Count, DateTime.UtcNow);
            _entries[cacheKey] = entry;

            if (!forceFresh && MatchesIfNoneMatch(httpContext.Request, etag))
            {
                return new NotModifiedSnapshotResult(etag, items.Count);
            }

            var status = forceFresh ? "FRESH-BYPASS" : "WATERMARK-MISS";
            return new PrecompressedJsonResult(brBytes, gzipBytes, etag, items.Count, status);
        }
        finally
        {
            gate.Release();
        }
    }

    private static IResult BuildHitResult(HttpRequest request, CacheEntry cached) =>
        MatchesIfNoneMatch(request, cached.ETag)
            ? new NotModifiedSnapshotResult(cached.ETag, cached.RowCount)
            : new PrecompressedJsonResult(cached.BrotliBytes, cached.GzipBytes, cached.ETag, cached.RowCount, "WATERMARK-HIT");

    private static byte[] CompressBrotli(byte[] jsonBytes)
    {
        using var ms = new MemoryStream();
        using (var brotli = new BrotliStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            brotli.Write(jsonBytes);
        }

        return ms.ToArray();
    }

    private static byte[] CompressGzip(byte[] jsonBytes)
    {
        using var ms = new MemoryStream();
        using (var gzip = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(jsonBytes);
        }

        return ms.ToArray();
    }

    private static string BuildETag(string cacheKey, string watermark)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{cacheKey}|{watermark}"));
        return $"W/\"{Convert.ToHexString(hash)[..16]}\"";
    }

    private static bool MatchesIfNoneMatch(HttpRequest request, string etag)
    {
        var headerValues = request.Headers.IfNoneMatch;
        if (headerValues.Count == 0)
        {
            return false;
        }

        var normalizedEtag = StripWeakPrefix(etag);

        foreach (var rawHeader in headerValues)
        {
            if (string.IsNullOrWhiteSpace(rawHeader))
            {
                continue;
            }

            foreach (var part in rawHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (part == "*" ||
                    string.Equals(part, etag, StringComparison.Ordinal) ||
                    string.Equals(StripWeakPrefix(part), normalizedEtag, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string StripWeakPrefix(string tag) =>
        tag.StartsWith("W/", StringComparison.OrdinalIgnoreCase) ? tag[2..].Trim() : tag;

    private static void AppendVaryAcceptEncoding(IHeaderDictionary headers)
    {
        var existingVary = headers.Vary.ToString();
        if (string.IsNullOrEmpty(existingVary))
        {
            headers.Vary = "Accept-Encoding";
        }
        else if (!existingVary.Contains("Accept-Encoding", StringComparison.OrdinalIgnoreCase))
        {
            headers.Vary = $"{existingVary}, Accept-Encoding";
        }
    }

    private static bool AcceptsEncoding(string acceptEncodingHeader, string target)
    {
        if (string.IsNullOrWhiteSpace(acceptEncodingHeader))
        {
            return false;
        }

        foreach (var rawToken in acceptEncodingHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var segments = rawToken.Split(';', StringSplitOptions.TrimEntries);
            if (segments.Length == 0 || !string.Equals(segments[0], target, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var rejected = false;
            for (var i = 1; i < segments.Length; i++)
            {
                var param = segments[i];
                if (param.StartsWith("q=", StringComparison.OrdinalIgnoreCase) &&
                    double.TryParse(param[2..].Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var q) &&
                    q <= 0.0)
                {
                    rejected = true;
                    break;
                }
            }

            if (!rejected)
            {
                return true;
            }
        }

        return false;
    }

    private sealed class NotModifiedSnapshotResult : IResult
    {
        private readonly string _etag;
        private readonly int _rowCount;

        public NotModifiedSnapshotResult(string etag, int rowCount)
        {
            _etag = etag;
            _rowCount = rowCount;
        }

        public Task ExecuteAsync(HttpContext httpContext)
        {
            var response = httpContext.Response;
            response.StatusCode = StatusCodes.Status304NotModified;
            response.Headers.ETag = _etag;
            response.Headers.CacheControl = "private, no-cache";
            response.Headers["X-Total-Count"] = _rowCount.ToString();
            response.Headers["X-Cache-Status"] = "WATERMARK-304";
            AppendVaryAcceptEncoding(response.Headers);
            return Task.CompletedTask;
        }
    }

    private sealed class PrecompressedJsonResult : IResult
    {
        private readonly byte[] _brotliBytes;
        private readonly byte[] _gzipBytes;
        private readonly string _etag;
        private readonly int _rowCount;
        private readonly string _cacheStatus;

        public PrecompressedJsonResult(
            byte[] brotliBytes,
            byte[] gzipBytes,
            string etag,
            int rowCount,
            string cacheStatus)
        {
            _brotliBytes = brotliBytes;
            _gzipBytes = gzipBytes;
            _etag = etag;
            _rowCount = rowCount;
            _cacheStatus = cacheStatus;
        }

        public async Task ExecuteAsync(HttpContext httpContext)
        {
            var response = httpContext.Response;
            response.StatusCode = StatusCodes.Status200OK;
            response.ContentType = "application/json; charset=utf-8";
            response.Headers.ETag = _etag;
            response.Headers.CacheControl = "private, no-cache";
            response.Headers["X-Total-Count"] = _rowCount.ToString();
            response.Headers["X-Cache-Status"] = _cacheStatus;
            AppendVaryAcceptEncoding(response.Headers);

            var acceptEncoding = httpContext.Request.Headers.AcceptEncoding.ToString();
            var isHead = HttpMethods.IsHead(httpContext.Request.Method);

            if (AcceptsEncoding(acceptEncoding, "br"))
            {
                response.Headers.ContentEncoding = "br";
                response.ContentLength = _brotliBytes.Length;
                if (!isHead)
                {
                    await response.Body.WriteAsync(_brotliBytes, httpContext.RequestAborted);
                }
            }
            else if (AcceptsEncoding(acceptEncoding, "gzip"))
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
