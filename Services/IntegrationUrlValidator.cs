using System.Net;
using System.Net.Sockets;

namespace SwitchReadApi.Services;

public static class IntegrationUrlValidator
{
    public static bool TryValidateHttpsBaseUrl(string? rawUrl, out string normalized, out string? error)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            error = "Base URL is required.";
            return false;
        }

        var trimmed = rawUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(uri.Host))
        {
            error = "Base URL must be a valid https:// URL.";
            return false;
        }

        if (IsBlockedHostname(uri.Host))
        {
            error = $"Host '{uri.Host}' is not allowed.";
            return false;
        }

        if (IPAddress.TryParse(uri.Host, out var ip) && IsDisallowedIp(ip))
        {
            error = $"IP address '{uri.Host}' is not allowed.";
            return false;
        }

        normalized = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        error = null;
        return true;
    }

    public static bool TryValidateSmtpHost(string? rawHost, out string normalized, out string? error)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(rawHost))
        {
            error = "SMTP host is required.";
            return false;
        }

        var trimmed = rawHost.Trim();
        if (trimmed.Any(char.IsWhiteSpace) ||
            trimmed.Contains("://", StringComparison.Ordinal) ||
            trimmed.Contains('/', StringComparison.Ordinal) ||
            trimmed.Contains('?', StringComparison.Ordinal) ||
            trimmed.Contains('#', StringComparison.Ordinal))
        {
            error = "SMTP host must be a valid hostname (without scheme, port, or path).";
            return false;
        }

        if (IPAddress.TryParse(trimmed, out var ip))
        {
            if (IsDisallowedIp(ip))
            {
                error = $"SMTP host IP '{trimmed}' is not allowed.";
                return false;
            }

            normalized = trimmed;
            error = null;
            return true;
        }

        if (trimmed.Contains(':', StringComparison.Ordinal))
        {
            error = "SMTP host must not include a port number (use the Port field instead).";
            return false;
        }

        if (IsBlockedHostname(trimmed) || !trimmed.Contains('.', StringComparison.Ordinal))
        {
            error = $"SMTP host '{trimmed}' is not allowed.";
            return false;
        }

        normalized = trimmed;
        error = null;
        return true;
    }

    public static async Task<(bool Safe, string? Error)> IsHostSafeAsync(string host, CancellationToken ct)
    {
        var trimmed = host.Trim();
        if (IsBlockedHostname(trimmed))
        {
            return (false, $"Host '{trimmed}' is not allowed.");
        }

        if (IPAddress.TryParse(trimmed, out var literalIp))
        {
            return IsDisallowedIp(literalIp)
                ? (false, $"Host IP '{trimmed}' is not allowed.")
                : (true, null);
        }

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts.CancelAfter(TimeSpan.FromSeconds(5));
            var addresses = await Dns.GetHostAddressesAsync(trimmed, linkedCts.Token);
            if (addresses.Length == 0)
            {
                return (false, $"Unable to resolve DNS for '{trimmed}'.");
            }

            foreach (var addr in addresses)
            {
                if (IsDisallowedIp(addr))
                {
                    return (false, $"Host '{trimmed}' resolves to a disallowed private or loopback IP address.");
                }
            }

            return (true, null);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return (false, $"Unable to resolve host DNS for '{trimmed}'.");
        }
    }

    private static bool IsBlockedHostname(string host)
    {
        var lower = host.Trim().TrimEnd('.').ToLowerInvariant();
        return lower == "localhost" ||
               lower.EndsWith(".localhost", StringComparison.Ordinal) ||
               lower.EndsWith(".local", StringComparison.Ordinal) ||
               lower.EndsWith(".internal", StringComparison.Ordinal);
    }

    public static bool IsDisallowedIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (IPAddress.IsLoopback(ip) ||
            ip.Equals(IPAddress.Any) ||
            ip.Equals(IPAddress.IPv6Any) ||
            ip.Equals(IPAddress.None) ||
            ip.Equals(IPAddress.IPv6Loopback) ||
            ip.IsIPv6LinkLocal ||
            ip.IsIPv6SiteLocal ||
            ip.IsIPv6Multicast ||
            ip.IsIPv6UniqueLocal)
        {
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            if (b[0] == 0) return true; // 0.0.0.0/8
            if (b[0] == 10) return true; // 10.0.0.0/8
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return true; // 100.64.0.0/10 CGNAT
            if (b[0] == 127) return true; // 127.0.0.0/8 loopback
            if (b[0] == 169 && b[1] == 254) return true; // 169.254.0.0/16 link-local / metadata
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true; // 172.16.0.0/12
            if (b[0] == 192 && b[1] == 168) return true; // 192.168.0.0/16
            if (b[0] >= 224) return true; // multicast / reserved
        }

        return false;
    }
}
