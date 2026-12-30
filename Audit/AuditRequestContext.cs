using System.Net;
using System.Text.RegularExpressions;
using SwitchReadApi.Audit;

namespace SwitchReadApi.Common;

public static partial class InputValidationHelper
{
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_\-\.]*$", RegexOptions.CultureInvariant)]
    private static partial Regex CodeRegex();

    [GeneratedRegex(@"^#(?:[0-9a-fA-F]{3}|[0-9a-fA-F]{4}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$", RegexOptions.CultureInvariant)]
    private static partial Regex HexColorRegex();

    [GeneratedRegex(@"^(?:rgb|rgba|hsl|hsla)\([0-9.,%\s/]+\)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CssFuncColorRegex();

    [GeneratedRegex(@"^[a-zA-Z][a-zA-Z0-9-]{0,49}$", RegexOptions.CultureInvariant)]
    private static partial Regex TokenColorRegex();

    public static void ValidateCode(
        string trimmedCode,
        IReadOnlySet<string> reservedCodes,
        Dictionary<string, string[]> errors)
    {
        if (trimmedCode.Length > 50)
        {
            errors["code"] = ["Code must not exceed 50 characters."];
        }
        else if (!CodeRegex().IsMatch(trimmedCode))
        {
            errors["code"] = ["Code must start with a letter or digit and contain only letters, digits, underscores, hyphens, or dots."];
        }
        else if (trimmedCode.All(char.IsDigit))
        {
            errors["code"] = ["Code cannot consist solely of digits."];
        }
        else if (reservedCodes.Contains(trimmedCode))
        {
            errors["code"] = [$"Code '{trimmedCode}' is a reserved route name."];
        }
    }

    public static void ValidateColor(string? rawColor, Dictionary<string, string[]> errors, out string? normalizedColor)
    {
        if (string.IsNullOrWhiteSpace(rawColor))
        {
            normalizedColor = null;
            return;
        }

        var trimmed = rawColor.Trim();
        if (trimmed.Length > 50)
        {
            errors["color"] = ["Color must not exceed 50 characters."];
            normalizedColor = null;
            return;
        }

        if (!HexColorRegex().IsMatch(trimmed) &&
            !CssFuncColorRegex().IsMatch(trimmed) &&
            !TokenColorRegex().IsMatch(trimmed))
        {
            errors["color"] = ["Color must be a valid hex code (e.g. #22C55E), CSS color function (rgb/rgba/hsl/hsla), or named token (e.g. emerald, red-500)."];
            normalizedColor = null;
            return;
        }

        normalizedColor = trimmed;
    }
}

public static class AuditRequestContext
{
    public static Task<ResolvedAuditActor> ResolveActorAsync(
        HttpContext ctx,
        string? fallbackActor,
        AuditUserCache userCache,
        CancellationToken ct)
    {
        var rawActor =
            FirstNonEmptyHeader(ctx.Request.Headers, "X-Actor-Email") ??
            FirstNonEmptyHeader(ctx.Request.Headers, "X-User-Email") ??
            FirstNonEmptyHeader(ctx.Request.Headers, "X-Actor-Id") ??
            fallbackActor;

        return userCache.ResolveAsync(rawActor, ct);
    }

    public static string ResolveSource(HttpContext ctx)
    {
        var explicitSource = FirstNonEmptyHeader(ctx.Request.Headers, "X-App-Source");
        if (explicitSource is not null)
        {
            var upper = explicitSource.ToUpperInvariant();
            if (upper is "ADMIN_PORTAL" or "PUBLIC_WEB" or "MOBILE_TECH_APP" or "API_V2" or "SYSTEM_JOB" or "EXTERNAL_API")
            {
                return upper;
            }
        }

        var origin = ctx.Request.Headers.Origin.ToString();
        if (origin.Contains("admin", StringComparison.OrdinalIgnoreCase))
        {
            return "ADMIN_PORTAL";
        }

        if (origin.Contains("switchfiber.ph", StringComparison.OrdinalIgnoreCase))
        {
            return "PUBLIC_WEB";
        }

        return "API_V2";
    }

    public static string? ResolveClientIp(HttpContext ctx)
    {
        var remoteIp = ctx.Connection.RemoteIpAddress;
        if (remoteIp is null || IPAddress.IsLoopback(remoteIp))
        {
            var forwarded = FirstNonEmptyHeader(ctx.Request.Headers, "X-Forwarded-For");
            if (forwarded is not null)
            {
                var commaIdx = forwarded.IndexOf(',');
                var firstIp = (commaIdx >= 0 ? forwarded[..commaIdx] : forwarded).Trim();
                if (!string.IsNullOrEmpty(firstIp))
                {
                    return AuditWriter.Truncate(firstIp, 45);
                }
            }
        }

        return AuditWriter.Truncate(remoteIp?.ToString(), 45);
    }

    public static string? ResolveUserAgent(HttpContext ctx) =>
        AuditWriter.Truncate(ctx.Request.Headers.UserAgent.ToString(), 250);

    private static string? FirstNonEmptyHeader(IHeaderDictionary headers, string key)
    {
        if (!headers.TryGetValue(key, out var val))
        {
            return null;
        }

        var s = val.ToString().Trim();
        return string.IsNullOrEmpty(s) ? null : s;
    }
}
