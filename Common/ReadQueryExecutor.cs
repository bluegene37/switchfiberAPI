using Dapper;
using SwitchReadApi.Data;

namespace SwitchReadApi.Common;

public static class ReadQueryExecutor
{
    /// <summary>
    /// Executes either a single-round-trip COUNT + OFFSET/FETCH paged query or a full list query.
    /// </summary>
    public static async Task<IResult> ExecuteListAsync<T>(
        HttpContext httpContext,
        SqlConnectionFactory db,
        string selectColumnsSql,
        string tableNameSql,
        string whereSql,
        string orderBySql,
        DynamicParameters parameters,
        PaginationParams paging,
        bool forcePaged = false,
        Func<IReadOnlyList<T>, object>? unpagedWrapper = null,
        CancellationToken ct = default)
    {
        await using var conn = db.CreateConnection();
        await conn.OpenAsync(ct);

        if (forcePaged || paging.IsPagedRequested)
        {
            parameters.Add("Offset", paging.Offset);
            parameters.Add("PageSize", paging.PageSize);

            var sql = $"""
                SELECT COUNT(*) FROM {tableNameSql} {whereSql};
                SELECT {selectColumnsSql} FROM {tableNameSql} {whereSql} {orderBySql}
                OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY;
                """;

            using var multi = await conn.QueryMultipleAsync(
                new CommandDefinition(sql, parameters, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct));

            var totalCount = await multi.ReadSingleAsync<int>();
            var items = (await multi.ReadAsync<T>()).AsList();

            httpContext.Response.Headers["X-Total-Count"] = totalCount.ToString();
            return Results.Ok(PagedResult<T>.Create(items, paging.PageNumber, paging.PageSize, totalCount));
        }
        else
        {
            var sql = $"SELECT {selectColumnsSql} FROM {tableNameSql} {whereSql} {orderBySql};";
            var items = (await conn.QueryAsync<T>(
                new CommandDefinition(sql, parameters, commandTimeout: db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

            httpContext.Response.Headers["X-Total-Count"] = items.Count.ToString();
            return unpagedWrapper is not null
                ? Results.Ok(unpagedWrapper(items))
                : Results.Ok(items);
        }
    }
}
