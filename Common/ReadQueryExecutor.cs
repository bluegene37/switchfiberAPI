using Dapper;
using SwitchReadApi.Data;

namespace SwitchReadApi.Common;

public static class ReadQueryExecutor
{
    /// <summary>
    /// Executes a paged query, a filtered query, or a watermark-validated snapshot read.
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
        WatermarkSnapshotCache? snapshotCache = null,
        string? cacheKey = null,
        string? watermarkSql = null,
        string? keyColumnSql = null,
        CancellationToken ct = default)
    {
        if (!forcePaged &&
            !paging.IsPagedRequested &&
            string.IsNullOrEmpty(whereSql) &&
            paging.SortBy is null &&
            snapshotCache is not null &&
            cacheKey is not null &&
            watermarkSql is not null)
        {
            var fullSql = $"SELECT {selectColumnsSql} FROM {tableNameSql} {orderBySql};";
            return await snapshotCache.ExecuteSnapshotAsync<T>(
                httpContext, db, cacheKey, watermarkSql, fullSql, paging.Fresh, unpagedWrapper, ct);
        }

        await using var conn = db.CreateConnection();
        await conn.OpenAsync(ct);

        if (forcePaged || paging.IsPagedRequested)
        {
            parameters.Add("Offset", paging.Offset);
            parameters.Add("PageSize", paging.PageSize);

            var sql = !string.IsNullOrWhiteSpace(keyColumnSql)
                ? $"""
                    SELECT COUNT(*) FROM {tableNameSql} {whereSql};
                    WITH PageIds AS (
                        SELECT {keyColumnSql}
                        FROM {tableNameSql}
                        {whereSql}
                        {orderBySql}
                        OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY
                    )
                    SELECT {selectColumnsSql}
                    FROM {tableNameSql}
                    WHERE {keyColumnSql} IN (SELECT {keyColumnSql} FROM PageIds)
                    {orderBySql};
                    """
                : $"""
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
