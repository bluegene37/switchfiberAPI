using Microsoft.AspNetCore.OutputCaching;

namespace SwitchReadApi.Common;

public sealed class ReadOutputCachePolicy : IOutputCachePolicy
{
    private readonly TimeSpan _defaultTtl;
    private readonly TimeSpan? _pagedOverrideTtl;
    private readonly bool _skipWhenNoQueryParams;
    private readonly string? _tag;

    public ReadOutputCachePolicy(
        TimeSpan defaultTtl,
        TimeSpan? pagedOverrideTtl = null,
        bool skipWhenNoQueryParams = false,
        string? tag = null)
    {
        _defaultTtl = defaultTtl;
        _pagedOverrideTtl = pagedOverrideTtl;
        _skipWhenNoQueryParams = skipWhenNoQueryParams;
        _tag = tag;
    }

    public ValueTask CacheRequestAsync(OutputCacheContext context, CancellationToken cancellation)
    {
        var request = context.HttpContext.Request;
        var isCacheableMethod = HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method);

        if (!isCacheableMethod || ShouldBypassCache(request) || (_skipWhenNoQueryParams && request.Query.Count == 0))
        {
            context.EnableOutputCaching = false;
            context.AllowCacheLookup = false;
            context.AllowCacheStorage = false;
            return ValueTask.CompletedTask;
        }

        var isPaged = request.Query.ContainsKey("page") ||
                      request.Query.ContainsKey("pageNumber") ||
                      request.Query.ContainsKey("pageSize");

        context.EnableOutputCaching = true;
        context.AllowCacheLookup = true;
        context.AllowCacheStorage = true;
        context.AllowLocking = true;
        context.ResponseExpirationTimeSpan = isPaged && _pagedOverrideTtl.HasValue
            ? _pagedOverrideTtl.Value
            : _defaultTtl;
        context.CacheVaryByRules.QueryKeys = "*";

        if (!string.IsNullOrEmpty(_tag))
        {
            context.Tags.Add(_tag);
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask ServeFromCacheAsync(OutputCacheContext context, CancellationToken cancellation)
    {
        return ValueTask.CompletedTask;
    }

    public ValueTask ServeResponseAsync(OutputCacheContext context, CancellationToken cancellation)
    {
        var response = context.HttpContext.Response;
        if (response.StatusCode != StatusCodes.Status200OK || !string.IsNullOrEmpty(response.Headers.SetCookie))
        {
            context.AllowCacheStorage = false;
        }

        return ValueTask.CompletedTask;
    }

    private static bool ShouldBypassCache(HttpRequest request)
    {
        if (request.Query.TryGetValue("fresh", out var freshVal))
        {
            var raw = freshVal.ToString();
            if (string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase) || raw == "1")
            {
                return true;
            }
        }

        var cacheControl = request.Headers.CacheControl.ToString();
        return cacheControl.Contains("no-cache", StringComparison.OrdinalIgnoreCase) ||
               cacheControl.Contains("no-store", StringComparison.OrdinalIgnoreCase);
    }
}
