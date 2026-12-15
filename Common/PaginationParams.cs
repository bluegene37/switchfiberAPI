namespace SwitchReadApi.Common;

public sealed record PaginationParams(
    bool IsPagedRequested,
    int PageNumber,
    int PageSize,
    string? SortBy,
    string? SortDir,
    string? Search,
    bool Fresh)
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 500;

    public int Offset => (PageNumber - 1) * PageSize;

    public static PaginationParams FromQuery(IQueryCollection query)
    {
        var hasPage = query.ContainsKey("page") || query.ContainsKey("pageNumber") || query.ContainsKey("pageSize");

        var rawPage = query.TryGetValue("pageNumber", out var pn) && !string.IsNullOrWhiteSpace(pn)
            ? pn.ToString()
            : query.TryGetValue("page", out var p) ? p.ToString() : null;

        var pageNumber = int.TryParse(rawPage, out var parsedPage) && parsedPage >= 1 ? parsedPage : 1;

        var rawSize = query.TryGetValue("pageSize", out var ps) ? ps.ToString() : null;
        var pageSize = int.TryParse(rawSize, out var parsedSize)
            ? Math.Clamp(parsedSize, 1, MaxPageSize)
            : DefaultPageSize;

        var sortBy = query.TryGetValue("sortBy", out var sb) ? sb.ToString().Trim() : null;
        var sortDir = query.TryGetValue("sortDir", out var sd) ? sd.ToString().Trim() : null;
        var search = query.TryGetValue("search", out var sq) ? sq.ToString().Trim() : null;
        var fresh = query.TryGetValue("fresh", out var fr) &&
            (string.Equals(fr.ToString(), "true", StringComparison.OrdinalIgnoreCase) || fr.ToString() == "1");

        return new PaginationParams(
            IsPagedRequested: hasPage,
            PageNumber: pageNumber,
            PageSize: pageSize,
            SortBy: string.IsNullOrEmpty(sortBy) ? null : sortBy,
            SortDir: string.IsNullOrEmpty(sortDir) ? null : sortDir,
            Search: string.IsNullOrEmpty(search) ? null : search,
            Fresh: fresh);
    }
}

public static class OrderByHelper
{
    /// <summary>
    /// Resolves a safe SQL ORDER BY clause exclusively from an allowlisted column map.
    /// </summary>
    public static string Resolve(
        string? sortBy,
        string? sortDir,
        IReadOnlyDictionary<string, string> allowlist,
        string defaultOrderSql,
        string? tieBreakerColumnSql = null)
    {
        if (string.IsNullOrWhiteSpace(sortBy) || !allowlist.TryGetValue(sortBy.Trim(), out var columnExpr))
        {
            return defaultOrderSql;
        }

        var direction = string.Equals(sortDir?.Trim(), "asc", StringComparison.OrdinalIgnoreCase)
            ? "ASC"
            : "DESC";

        if (!string.IsNullOrWhiteSpace(tieBreakerColumnSql) &&
            !string.Equals(columnExpr, tieBreakerColumnSql, StringComparison.OrdinalIgnoreCase))
        {
            return $"ORDER BY {columnExpr} {direction}, {tieBreakerColumnSql} {direction}";
        }

        return $"ORDER BY {columnExpr} {direction}";
    }

    public static string PrioritizeExactId(string orderBySql, string idColumnSql, bool hasSearchId)
    {
        if (!hasSearchId || string.IsNullOrWhiteSpace(idColumnSql))
        {
            return orderBySql;
        }

        var trimmed = orderBySql.TrimStart();
        const string prefix = "ORDER BY ";
        var rest = trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? trimmed[prefix.Length..]
            : trimmed;

        return string.IsNullOrWhiteSpace(rest)
            ? $"ORDER BY CASE WHEN {idColumnSql} = @SearchId THEN 0 ELSE 1 END"
            : $"ORDER BY CASE WHEN {idColumnSql} = @SearchId THEN 0 ELSE 1 END, {rest}";
    }
}
