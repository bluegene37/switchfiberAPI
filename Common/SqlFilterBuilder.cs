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
