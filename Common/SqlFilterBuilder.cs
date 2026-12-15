using System.Globalization;
using Dapper;

namespace SwitchReadApi.Common;

public sealed class SqlFilterBuilder
{
    private readonly List<string> _conditions = [];
    public DynamicParameters Parameters { get; } = new();

    public void AddEquals(string columnSql, string paramName, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        _conditions.Add($"{columnSql} = @{paramName}");
        Parameters.Add(paramName, value.Trim());
    }

    public void AddEqualsInt(string columnSql, string paramName, int? value)
    {
        if (!value.HasValue)
        {
            return;
        }

        _conditions.Add($"{columnSql} = @{paramName}");
        Parameters.Add(paramName, value.Value);
    }

    public void AddEqualsBool(string columnSql, string paramName, bool? value)
    {
        if (!value.HasValue)
        {
            return;
        }

        _conditions.Add($"{columnSql} = @{paramName}");
        Parameters.Add(paramName, value.Value);
    }

    public void AddIn(string columnSql, string paramPrefix, IReadOnlyList<string> values)
    {
        if (values.Count == 0)
        {
            return;
        }

        var deduped = new List<string>(values.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in values)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var trimmed = raw.Trim();
            if (seen.Add(trimmed))
            {
                deduped.Add(trimmed);
            }
        }

        if (deduped.Count == 0)
        {
            return;
        }

        var paramNames = new string[deduped.Count];
        for (var i = 0; i < deduped.Count; i++)
        {
            var paramName = $"{paramPrefix}{i}";
            paramNames[i] = $"@{paramName}";
            Parameters.Add(paramName, deduped[i]);
        }

        _conditions.Add($"{columnSql} IN ({string.Join(", ", paramNames)})");
    }

    public void AddDateRange(string columnSql, DateTime? fromDate, DateTime? toDate, bool dateOnlyColumn = false)
    {
        if (fromDate.HasValue)
        {
            var fromVal = dateOnlyColumn ? fromDate.Value.Date : fromDate.Value;
            _conditions.Add($"{columnSql} >= @FromDate");
            Parameters.Add("FromDate", fromVal);
        }

        if (toDate.HasValue)
        {
            if (dateOnlyColumn)
            {
                _conditions.Add($"{columnSql} <= @ToDate");
                Parameters.Add("ToDate", toDate.Value.Date);
            }
            else
            {
                var toExclusive = toDate.Value.TimeOfDay == TimeSpan.Zero
                    ? toDate.Value.Date.AddDays(1)
                    : toDate.Value;
                _conditions.Add($"{columnSql} < @ToDateExclusive");
                Parameters.Add("ToDateExclusive", toExclusive);
            }
        }
    }

    public void AddLike(string columnSql, string paramName, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var escaped = EscapeLike(value.Trim());
        _conditions.Add($"{columnSql} LIKE @{paramName} ESCAPE '\\'");
        Parameters.Add(paramName, $"%{escaped}%");
    }

    public void AddSearch(string? search, params string[] columnsSql)
    {
        if (string.IsNullOrWhiteSpace(search) || columnsSql.Length == 0)
        {
            return;
        }

        var escaped = EscapeLike(search.Trim());
        var clauses = string.Join(" OR ", columnsSql.Select(c => $"{c} LIKE @Search ESCAPE '\\'"));
        _conditions.Add($"({clauses})");
        Parameters.Add("Search", $"%{escaped}%");
    }

    public static bool TryParseSearchId(string? search, out int id)
    {
        id = 0;
        if (string.IsNullOrWhiteSpace(search))
        {
            return false;
        }

        var trimmed = search.Trim();
        if (trimmed.StartsWith('#'))
        {
            trimmed = trimmed[1..].Trim();
        }

        return int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;
    }

    public bool AddDateRangeAndSearchWithId(
        string? dateColumnSql,
        DateTime? fromDate,
        DateTime? toDate,
        string? search,
        string idColumnSql,
        string[] searchColumnsSql,
        bool dateOnlyColumn = false)
    {
        var hasDateCol = !string.IsNullOrWhiteSpace(dateColumnSql) && (fromDate.HasValue || toDate.HasValue);

        if (!TryParseSearchId(search, out var searchId))
        {
            if (hasDateCol)
            {
                AddDateRange(dateColumnSql!, fromDate, toDate, dateOnlyColumn);
            }

            AddSearch(search, searchColumnsSql);
            return false;
        }

        Parameters.Add("SearchId", searchId);

        string? likeGroup = null;
        if (searchColumnsSql.Length > 0)
        {
            var trimmed = search!.Trim();
            var likeText = trimmed.StartsWith('#') ? trimmed[1..].Trim() : trimmed;
            if (!string.IsNullOrEmpty(likeText))
            {
                var escaped = EscapeLike(likeText);
                likeGroup = "(" + string.Join(" OR ", searchColumnsSql.Select(c => $"{c} LIKE @Search ESCAPE '\\'")) + ")";
                Parameters.Add("Search", $"%{escaped}%");
            }
        }

        if (!hasDateCol)
        {
            _conditions.Add(likeGroup is not null
                ? $"({idColumnSql} = @SearchId OR {likeGroup})"
                : $"{idColumnSql} = @SearchId");
            return true;
        }

        var dateConditions = new List<string>(2);
        if (fromDate.HasValue)
        {
            var fromVal = dateOnlyColumn ? fromDate.Value.Date : fromDate.Value;
            dateConditions.Add($"{dateColumnSql} >= @FromDate");
            Parameters.Add("FromDate", fromVal);
        }

        if (toDate.HasValue)
        {
            if (dateOnlyColumn)
            {
                dateConditions.Add($"{dateColumnSql} <= @ToDate");
                Parameters.Add("ToDate", toDate.Value.Date);
            }
            else
            {
                var toExclusive = toDate.Value.TimeOfDay == TimeSpan.Zero
                    ? toDate.Value.Date.AddDays(1)
                    : toDate.Value;
                dateConditions.Add($"{dateColumnSql} < @ToDateExclusive");
                Parameters.Add("ToDateExclusive", toExclusive);
            }
        }

        var dateExpr = dateConditions.Count == 1
            ? dateConditions[0]
            : $"({string.Join(" AND ", dateConditions)})";

        if (likeGroup is not null)
        {
            _conditions.Add($"({idColumnSql} = @SearchId OR ({dateExpr} AND {likeGroup}))");
        }
        else
        {
            _conditions.Add($"{idColumnSql} = @SearchId");
        }

        return true;
    }

    public void AddRawCondition(string sqlCondition)
    {
        if (!string.IsNullOrWhiteSpace(sqlCondition))
        {
            _conditions.Add(sqlCondition);
        }
    }

    public string BuildWhere() =>
        _conditions.Count == 0
            ? string.Empty
            : "WHERE " + string.Join(" AND ", _conditions);

    private static string EscapeLike(string input) =>
        input.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("[", "\\[");
}
