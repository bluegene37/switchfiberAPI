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

    public string BuildWhere() =>
        _conditions.Count == 0
            ? string.Empty
            : "WHERE " + string.Join(" AND ", _conditions);

    private static string EscapeLike(string input) =>
        input.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("[", "\\[");
}
