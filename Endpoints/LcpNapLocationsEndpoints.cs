using System.Globalization;
using System.Text;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using SwitchReadApi.Common;
using SwitchReadApi.Data;

namespace SwitchReadApi.Endpoints;

public static class LcpNapLocationsEndpoints
{
    private const int DefaultLimit = 5;
    private const int MinLimit = 1;
    private const int MaxLimit = 20;
    private const string SnapshotCacheKey = "SwitchReadApi:LcpNapLocations:Snapshot";
    private static readonly TimeSpan SnapshotCacheTtl = TimeSpan.FromSeconds(20);

    public static void MapLcpNapLocationsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v2/LCPNapLocations").WithTags("LCPNapLocations v2");

        group.MapGet("/nearest", async (
            [FromQuery] double? lat,
            [FromQuery] double? lng,
            [FromQuery] int? limit,
            [FromQuery] int? maxDistanceMeters,
            [FromQuery] bool? includeLcpOnly,
            [FromQuery] bool? fresh,
            SqlConnectionFactory db,
            IMemoryCache memoryCache,
            CancellationToken ct) =>
        {
            if (!lat.HasValue || !lng.HasValue || !IsValidCoordinates(lat.Value, lng.Value))
            {
                return Results.BadRequest(new
                {
                    message = "Valid finite 'lat' (-90..90) and 'lng' (-180..180) coordinates are required and cannot be (0, 0)."
                });
            }

            LcpNapSnapshot? snapshot = null;
            if (fresh != true)
            {
                memoryCache.TryGetValue(SnapshotCacheKey, out snapshot);
            }

            if (snapshot is null)
            {
                const string locationsSql = """
                    SELECT
                        id AS Id,
                        lcp AS Lcp,
                        nap AS Nap,
                        lcpnap AS LcpNap,
                        porttotal AS PortTotal,
                        coordinates AS Coordinates,
                        street AS Street,
                        barangay AS Barangay,
                        city AS City,
                        region AS Region
                    FROM dbo.LCPNapLocation;
                    """;

                const string usedPortsSql = """
                    SELECT
                        LTRIM(RTRIM(ISNULL(LCP, N''))) AS Lcp,
                        LTRIM(RTRIM(ISNULL(NAP, N''))) AS Nap,
                        LTRIM(RTRIM(ISNULL(LCPNAP, N''))) AS LcpNap,
                        LTRIM(RTRIM(ISNULL(PORT, N''))) AS Port,
                        LTRIM(RTRIM(ISNULL(LCPNAPPORT, N''))) AS LcpNapPort
                    FROM dbo.BILLING_DETAILS
                    WHERE ISNULL(BillingStatusCode, N'') <> N'BILL_PULL'
                      AND LOWER(LTRIM(RTRIM(ISNULL(BILLINGSTATUS, N'')))) NOT IN (N'pullout', N'disconnected', N'cancelled', N'canceled')
                      AND (
                          NULLIF(LTRIM(RTRIM(ISNULL(PORT, N''))), N'') IS NOT NULL
                          OR NULLIF(LTRIM(RTRIM(ISNULL(LCPNAPPORT, N''))), N'') IS NOT NULL
                      );
                    """;

                await using var conn = db.CreateConnection();
                await conn.OpenAsync(ct);

                using var multi = await conn.QueryMultipleAsync(
                    new CommandDefinition(
                        $"{locationsSql}\n{usedPortsSql}",
                        commandTimeout: db.CommandTimeoutSeconds,
                        cancellationToken: ct));

                var locations = (await multi.ReadAsync<LcpNapLocationRow>()).AsList();
                var usedPortRows = (await multi.ReadAsync<UsedPortRow>()).AsList();
                var portLookup = BuildUsedPortLookup(usedPortRows);
                snapshot = new LcpNapSnapshot(locations, portLookup);

                memoryCache.Set(SnapshotCacheKey, snapshot, SnapshotCacheTtl);
            }

            var response = FindNearestLocationsFromLookup(
                lat.Value,
                lng.Value,
                limit,
                maxDistanceMeters,
                snapshot.Locations,
                snapshot.PortLookup,
                includeLcpOnly ?? false);
            return Results.Ok(response);
        })
        .CacheOutput("SingleItem")
        .WithSummary("Find nearest indexed LCP/NAP locations with live port availability")
        .Produces<NearestLcpNapLocationsResponse>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest);
    }

    internal static bool IsValidCoordinates(double lat, double lng) =>
        double.IsFinite(lat) &&
        double.IsFinite(lng) &&
        lat is >= -90.0 and <= 90.0 &&
        lng is >= -180.0 and <= 180.0 &&
        !(Math.Abs(lat) < 1e-9 && Math.Abs(lng) < 1e-9);

    internal static bool TryParseCoordinates(string? raw, out double lat, out double lng)
    {
        lat = 0;
        lng = 0;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var parts = raw.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 2)
        {
            return false;
        }

        if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out lat) ||
            !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out lng))
        {
            lat = 0;
            lng = 0;
            return false;
        }

        if (!IsValidCoordinates(lat, lng))
        {
            lat = 0;
            lng = 0;
            return false;
        }

        return true;
    }

    internal static double CalculateDistanceMeters(double lat1, double lng1, double lat2, double lng2) =>
        GpsGeometryHelper.ComputeHaversineMeters(lat1, lng1, lat2, lng2);

    internal static bool IsConnectableNap(string? nap, string? lcpNap)
    {
        var trimmedNap = nap?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmedNap) ||
            trimmedNap.Equals("NONE", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var trimmedLcpNap = lcpNap?.Trim() ?? string.Empty;
        if (trimmedLcpNap.Equals("NONE", StringComparison.OrdinalIgnoreCase) ||
            trimmedLcpNap.EndsWith(" NONE", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    internal static NearestLcpNapLocationsResponse FindNearestLocations(
        double lat,
        double lng,
        int? limit,
        int? maxDistanceMeters,
        IReadOnlyList<LcpNapLocationRow> locations,
        IReadOnlyList<UsedPortRow> usedPortRows,
        bool includeLcpOnly = false)
    {
        var portLookup = BuildUsedPortLookup(usedPortRows);
        return FindNearestLocationsFromLookup(lat, lng, limit, maxDistanceMeters, locations, portLookup, includeLcpOnly);
    }

    private static NearestLcpNapLocationsResponse FindNearestLocationsFromLookup(
        double lat,
        double lng,
        int? limit,
        int? maxDistanceMeters,
        IReadOnlyList<LcpNapLocationRow> locations,
        UsedPortLookup portLookup,
        bool includeLcpOnly)
    {
        var effectiveLimit = Math.Clamp(limit ?? DefaultLimit, MinLimit, MaxLimit);
        var hasMaxDistance = maxDistanceMeters.HasValue && maxDistanceMeters.Value > 0;

        var indexedCandidates = new List<(LcpNapLocationRow Row, double Lat, double Lng, double DistanceMeters)>(locations.Count);
        foreach (var row in locations)
        {
            if (!includeLcpOnly && !IsConnectableNap(row.Nap, row.LcpNap))
            {
                continue;
            }

            if (!TryParseCoordinates(row.Coordinates, out var rowLat, out var rowLng))
            {
                continue;
            }

            var distance = CalculateDistanceMeters(lat, lng, rowLat, rowLng);
            indexedCandidates.Add((row, rowLat, rowLng, distance));
        }

        var totalIndexed = indexedCandidates.Count;

        var filtered = hasMaxDistance
            ? indexedCandidates.Where(c => c.DistanceMeters <= maxDistanceMeters!.Value)
            : indexedCandidates;

        var topMatches = filtered
            .OrderBy(c => c.DistanceMeters)
            .ThenBy(c => c.Row.Id)
            .Take(effectiveLimit)
            .ToList();

        var items = new List<NearestLcpNapLocationItemDto>(topMatches.Count);

        foreach (var match in topMatches)
        {
            var usedPorts = CountUsedPorts(match.Row, portLookup);
            var freePorts = match.Row.PortTotal.HasValue
                ? Math.Max(0, match.Row.PortTotal.Value - usedPorts)
                : (int?)null;

            items.Add(new NearestLcpNapLocationItemDto(
                Id: match.Row.Id,
                Lcp: match.Row.Lcp,
                Nap: match.Row.Nap,
                LcpNap: match.Row.LcpNap,
                Coordinates: match.Row.Coordinates,
                Latitude: match.Lat,
                Longitude: match.Lng,
                DistanceMeters: Math.Round(match.DistanceMeters, 2, MidpointRounding.AwayFromZero),
                Street: match.Row.Street,
                Barangay: match.Row.Barangay,
                City: match.Row.City,
                Region: match.Row.Region,
                PortTotal: match.Row.PortTotal,
                UsedPorts: usedPorts,
                FreePorts: freePorts));
        }

        return new NearestLcpNapLocationsResponse(lat, lng, totalIndexed, items);
    }

    private static UsedPortLookup BuildUsedPortLookup(IReadOnlyList<UsedPortRow> rows)
    {
        var byPair = new Dictionary<(string Lcp, string Nap), List<NormalizedUsedPortRow>>();
        var byLcpNap = new Dictionary<string, List<NormalizedUsedPortRow>>(StringComparer.Ordinal);

        foreach (var raw in rows)
        {
            var normPort = CollapseSpacesUpper(raw.Port);
            var normLcpNapPort = CollapseSpacesUpper(raw.LcpNapPort);
            if (string.IsNullOrEmpty(normPort) && string.IsNullOrEmpty(normLcpNapPort))
            {
                continue;
            }

            var normLcp = CollapseSpacesUpper(raw.Lcp);
            var normNap = CollapseSpacesUpper(raw.Nap);
            var normLcpNap = CollapseSpacesUpper(raw.LcpNap);
            var effectiveLcpNap = !string.IsNullOrEmpty(normLcpNap)
                ? normLcpNap
                : (!string.IsNullOrEmpty(normLcp) && !string.IsNullOrEmpty(normNap) ? $"{normLcp} {normNap}" : string.Empty);

            var entry = new NormalizedUsedPortRow(normPort, normLcpNapPort);

            if (!string.IsNullOrEmpty(normLcp) && !string.IsNullOrEmpty(normNap))
            {
                var key = (normLcp, normNap);
                if (!byPair.TryGetValue(key, out var list))
                {
                    list = [];
                    byPair[key] = list;
                }
                list.Add(entry);
            }

            if (!string.IsNullOrEmpty(effectiveLcpNap))
            {
                if (!byLcpNap.TryGetValue(effectiveLcpNap, out var list))
                {
                    list = [];
                    byLcpNap[effectiveLcpNap] = list;
                }
                list.Add(entry);
            }
        }

        return new UsedPortLookup(byPair, byLcpNap);
    }

    private static int CountUsedPorts(LcpNapLocationRow loc, UsedPortLookup lookup)
    {
        var normLcp = CollapseSpacesUpper(loc.Lcp);
        var normNap = CollapseSpacesUpper(loc.Nap);
        var normLcpNap = CollapseSpacesUpper(loc.LcpNap);
        var effectiveLcpNap = !string.IsNullOrEmpty(normLcpNap)
            ? normLcpNap
            : (!string.IsNullOrEmpty(normLcp) && !string.IsNullOrEmpty(normNap) ? $"{normLcp} {normNap}" : string.Empty);

        var distinctPorts = new HashSet<string>(StringComparer.Ordinal);

        if (!string.IsNullOrEmpty(normLcp) &&
            !string.IsNullOrEmpty(normNap) &&
            lookup.ByPair.TryGetValue((normLcp, normNap), out var pairMatches))
        {
            AddDistinctPorts(pairMatches, effectiveLcpNap, distinctPorts);
        }

        if (!string.IsNullOrEmpty(effectiveLcpNap) &&
            lookup.ByLcpNap.TryGetValue(effectiveLcpNap, out var nameMatches))
        {
            AddDistinctPorts(nameMatches, effectiveLcpNap, distinctPorts);
        }

        return Math.Max(0, distinctPorts.Count);
    }

    private static void AddDistinctPorts(
        List<NormalizedUsedPortRow> rows,
        string effectiveLcpNap,
        HashSet<string> distinctPorts)
    {
        foreach (var row in rows)
        {
            if (!string.IsNullOrEmpty(row.Port))
            {
                distinctPorts.Add(row.Port);
            }
            else if (!string.IsNullOrEmpty(row.LcpNapPort))
            {
                if (!string.IsNullOrEmpty(effectiveLcpNap) &&
                    row.LcpNapPort.StartsWith(effectiveLcpNap + " ", StringComparison.Ordinal))
                {
                    var suffix = row.LcpNapPort[(effectiveLcpNap.Length + 1)..].Trim();
                    if (!string.IsNullOrEmpty(suffix))
                    {
                        distinctPorts.Add(suffix);
                        continue;
                    }
                }

                distinctPorts.Add(row.LcpNapPort);
            }
        }
    }

    private static string CollapseSpacesUpper(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var trimmed = value.Trim();
        var sb = new StringBuilder(trimmed.Length);
        var inSpace = false;

        foreach (var ch in trimmed)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!inSpace)
                {
                    sb.Append(' ');
                    inSpace = true;
                }
            }
            else
            {
                sb.Append(char.ToUpperInvariant(ch));
                inSpace = false;
            }
        }

        return sb.ToString();
    }

    private sealed record LcpNapSnapshot(
        IReadOnlyList<LcpNapLocationRow> Locations,
        UsedPortLookup PortLookup);

    private sealed record NormalizedUsedPortRow(string Port, string LcpNapPort);

    private sealed record UsedPortLookup(
        Dictionary<(string Lcp, string Nap), List<NormalizedUsedPortRow>> ByPair,
        Dictionary<string, List<NormalizedUsedPortRow>> ByLcpNap);

    internal sealed class LcpNapLocationRow
    {
        public int Id { get; set; }
        public string? Lcp { get; set; }
        public string? Nap { get; set; }
        public string? LcpNap { get; set; }
        public int? PortTotal { get; set; }
        public string? Coordinates { get; set; }
        public string? Street { get; set; }
        public string? Barangay { get; set; }
        public string? City { get; set; }
        public string? Region { get; set; }
    }

    internal sealed class UsedPortRow
    {
        public string? Lcp { get; set; }
        public string? Nap { get; set; }
        public string? LcpNap { get; set; }
        public string? Port { get; set; }
        public string? LcpNapPort { get; set; }
    }
}

public sealed record NearestLcpNapLocationsResponse(
    double Latitude,
    double Longitude,
    int TotalIndexed,
    IReadOnlyList<NearestLcpNapLocationItemDto> Items);

public sealed record NearestLcpNapLocationItemDto(
    int Id,
    string? Lcp,
    string? Nap,
    string? LcpNap,
    string? Coordinates,
    double Latitude,
    double Longitude,
    double DistanceMeters,
    string? Street,
    string? Barangay,
    string? City,
    string? Region,
    int? PortTotal,
    int UsedPorts,
    int? FreePorts);
