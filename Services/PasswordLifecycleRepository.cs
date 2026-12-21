using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using SwitchReadApi.Data;

namespace SwitchReadApi.Services;

public sealed class PasswordSchemaNotReadyException : Exception
{
    public PasswordSchemaNotReadyException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

public sealed record PasswordUserRecord(
    int Id,
    string? Fname,
    string? Mname,
    string? Lname,
    string Username,
    string? Email,
    string? Password,
    bool Active,
    string? AccessLevelCode,
    string? AccessLevelName)
{
    public string DisplayName
    {
        get
        {
            var full = string.Join(' ', new[] { Fname, Mname, Lname }
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s!.Trim()));
            return string.IsNullOrWhiteSpace(full) ? Username : full;
        }
    }
}

public sealed record ResetTokenRecord(
    long Id,
    int UserId,
    byte[] TokenHash,
    string Purpose,
    string RecipientEmail,
    DateTime ExpiresAtUtc,
    DateTime? UsedAtUtc,
    DateTime? RevokedAtUtc,
    string? RevokedReason,
    string Username,
    string? Email,
    string? Fname,
    string? Lname,
    bool UserActive,
    string? CurrentPasswordHash);

public interface IPasswordLifecycleRepository
{
    Task<PasswordUserRecord?> FindUserForResetAsync(
        int? userId,
        string? username,
        string? email,
        string? identifier,
        bool allowNumericId,
        CancellationToken ct);

    Task<PasswordUserRecord?> FindActiveActorAsync(string rawActor, CancellationToken ct);

    Task<DateTime?> GetLatestTokenCreatedAtUtcAsync(int userId, CancellationToken ct);

    Task<long> CreateResetTokenAsync(
        int userId,
        byte[] tokenHash,
        string purpose,
        string recipientEmail,
        int? requestedByUserId,
        string? requestedByEmail,
        string? requestIp,
        string? userAgent,
        DateTime createdAtUtc,
        DateTime expiresAtUtc,
        CancellationToken ct);

    Task RevokeTokenByIdAsync(long tokenId, string reason, CancellationToken ct);

    Task<ResetTokenRecord?> FindResetTokenByHashAsync(byte[] tokenHash, CancellationToken ct);

    Task<bool> ConsumeResetTokenAndUpdatePasswordAsync(
        long tokenId,
        int userId,
        string newPasswordHash,
        string? usedIp,
        string changedBy,
        DateTime nowUtc,
        CancellationToken ct);

    Task<bool> UpdatePasswordAndRevokeTokensAsync(
        int userId,
        string newPasswordHash,
        string changedBy,
        DateTime nowUtc,
        CancellationToken ct);

    Task UpgradePasswordHashIfNeededAsync(int userId, string upgradedHash, CancellationToken ct);
}

public sealed class SqlPasswordLifecycleRepository : IPasswordLifecycleRepository
{
    private readonly SqlConnectionFactory _db;

    public SqlPasswordLifecycleRepository(SqlConnectionFactory db)
    {
        _db = db;
    }

    public async Task<PasswordUserRecord?> FindUserForResetAsync(
        int? userId,
        string? username,
        string? email,
        string? identifier,
        bool allowNumericId,
        CancellationToken ct)
    {
        var cleanUsername = username?.Trim();
        var cleanEmail = email?.Trim();
        var cleanIdentifier = identifier?.Trim();

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        if (userId.HasValue && userId.Value > 0)
        {
            const string byIdSql = """
                SELECT TOP 1
                    u.id AS Id,
                    u.fname AS Fname,
                    u.mname AS Mname,
                    u.lname AS Lname,
                    ISNULL(u.username, N'') AS Username,
                    u.email AS Email,
                    u.password AS Password,
                    CAST(ISNULL(u.active, 0) AS BIT) AS Active,
                    al.Code AS AccessLevelCode,
                    al.Name AS AccessLevelName
                FROM dbo.[User] u
                LEFT JOIN dbo.accesslevel al ON al.Id = u.accesslevel_id
                WHERE u.id = @UserId;
                """;

            return await conn.QuerySingleOrDefaultAsync<PasswordUserRecord>(
                new CommandDefinition(byIdSql, new { UserId = userId.Value }, commandTimeout: 10, cancellationToken: ct));
        }

        if (!string.IsNullOrWhiteSpace(cleanUsername) && !string.IsNullOrWhiteSpace(cleanEmail))
        {
            const string bothSql = """
                SELECT TOP 1
                    u.id AS Id,
                    u.fname AS Fname,
                    u.mname AS Mname,
                    u.lname AS Lname,
                    ISNULL(u.username, N'') AS Username,
                    u.email AS Email,
                    u.password AS Password,
                    CAST(ISNULL(u.active, 0) AS BIT) AS Active,
                    al.Code AS AccessLevelCode,
                    al.Name AS AccessLevelName
                FROM dbo.[User] u
                LEFT JOIN dbo.accesslevel al ON al.Id = u.accesslevel_id
                WHERE (u.username IS NOT NULL AND LOWER(LTRIM(RTRIM(u.username))) = LOWER(@Username))
                   OR (u.email IS NOT NULL AND LOWER(LTRIM(RTRIM(u.email))) = LOWER(@Email))
                ORDER BY
                    CASE
                        WHEN u.username IS NOT NULL AND LOWER(LTRIM(RTRIM(u.username))) = LOWER(@Username)
                         AND u.email IS NOT NULL AND LOWER(LTRIM(RTRIM(u.email))) = LOWER(@Email) THEN 0
                        WHEN u.username IS NOT NULL AND LOWER(LTRIM(RTRIM(u.username))) = LOWER(@Username) THEN 1
                        ELSE 2
                    END ASC,
                    ISNULL(u.active, 0) DESC,
                    u.id ASC;
                """;

            return await conn.QuerySingleOrDefaultAsync<PasswordUserRecord>(
                new CommandDefinition(
                    bothSql,
                    new { Username = cleanUsername, Email = cleanEmail },
                    commandTimeout: 10,
                    cancellationToken: ct));
        }

        var lookup = FirstNonEmpty(cleanIdentifier, cleanUsername, cleanEmail);
        if (string.IsNullOrWhiteSpace(lookup))
        {
            return null;
        }

        var singleSql = allowNumericId
            ? """
              SELECT TOP 1
                  u.id AS Id,
                  u.fname AS Fname,
                  u.mname AS Mname,
                  u.lname AS Lname,
                  ISNULL(u.username, N'') AS Username,
                  u.email AS Email,
                  u.password AS Password,
                  CAST(ISNULL(u.active, 0) AS BIT) AS Active,
                  al.Code AS AccessLevelCode,
                  al.Name AS AccessLevelName
              FROM dbo.[User] u
              LEFT JOIN dbo.accesslevel al ON al.Id = u.accesslevel_id
              WHERE (u.email IS NOT NULL AND LOWER(LTRIM(RTRIM(u.email))) = LOWER(@Lookup))
                 OR (u.username IS NOT NULL AND LOWER(LTRIM(RTRIM(u.username))) = LOWER(@Lookup))
                 OR CAST(u.id AS NVARCHAR(32)) = @Lookup
              ORDER BY ISNULL(u.active, 0) DESC, u.id ASC;
              """
            : """
              SELECT TOP 1
                  u.id AS Id,
                  u.fname AS Fname,
                  u.mname AS Mname,
                  u.lname AS Lname,
                  ISNULL(u.username, N'') AS Username,
                  u.email AS Email,
                  u.password AS Password,
                  CAST(ISNULL(u.active, 0) AS BIT) AS Active,
                  al.Code AS AccessLevelCode,
                  al.Name AS AccessLevelName
              FROM dbo.[User] u
              LEFT JOIN dbo.accesslevel al ON al.Id = u.accesslevel_id
              WHERE (u.email IS NOT NULL AND LOWER(LTRIM(RTRIM(u.email))) = LOWER(@Lookup))
                 OR (u.username IS NOT NULL AND LOWER(LTRIM(RTRIM(u.username))) = LOWER(@Lookup))
              ORDER BY ISNULL(u.active, 0) DESC, u.id ASC;
              """;

        return await conn.QuerySingleOrDefaultAsync<PasswordUserRecord>(
            new CommandDefinition(singleSql, new { Lookup = lookup }, commandTimeout: 10, cancellationToken: ct));
    }

    public async Task<PasswordUserRecord?> FindActiveActorAsync(string rawActor, CancellationToken ct)
    {
        var lookup = rawActor.Trim();
        if (lookup.Length == 0)
        {
            return null;
        }

        const string sql = """
            SELECT TOP 1
                u.id AS Id,
                u.fname AS Fname,
                u.mname AS Mname,
                u.lname AS Lname,
                ISNULL(u.username, N'') AS Username,
                u.email AS Email,
                CAST(NULL AS NVARCHAR(1024)) AS Password,
                CAST(ISNULL(u.active, 0) AS BIT) AS Active,
                al.Code AS AccessLevelCode,
                al.Name AS AccessLevelName
            FROM dbo.[User] u
            LEFT JOIN dbo.accesslevel al ON al.Id = u.accesslevel_id
            WHERE ISNULL(u.active, 0) = 1
              AND (
                  (u.email IS NOT NULL AND LOWER(LTRIM(RTRIM(u.email))) = LOWER(@RawActor))
                  OR (u.username IS NOT NULL AND LOWER(LTRIM(RTRIM(u.username))) = LOWER(@RawActor))
                  OR CAST(u.id AS NVARCHAR(32)) = @RawActor
              )
            ORDER BY u.id ASC;
            """;

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        return await conn.QuerySingleOrDefaultAsync<PasswordUserRecord>(
            new CommandDefinition(sql, new { RawActor = lookup }, commandTimeout: 10, cancellationToken: ct));
    }

    public async Task<DateTime?> GetLatestTokenCreatedAtUtcAsync(int userId, CancellationToken ct)
    {
        const string sql = """
            SELECT TOP 1 CreatedAtUtc
            FROM dbo.UserPasswordResetTokens
            WHERE UserId = @UserId
            ORDER BY CreatedAtUtc DESC, Id DESC;
            """;

        try
        {
            await using var conn = _db.CreateConnection();
            await conn.OpenAsync(ct);
            return await conn.QuerySingleOrDefaultAsync<DateTime?>(
                new CommandDefinition(sql, new { UserId = userId }, commandTimeout: 10, cancellationToken: ct));
        }
        catch (SqlException ex) when (ex.Number == 208)
        {
            throw new PasswordSchemaNotReadyException(
                "Password reset tables are missing. Apply Sql/017_password_lifecycle.sql.", ex);
        }
    }

    public async Task<long> CreateResetTokenAsync(
        int userId,
        byte[] tokenHash,
        string purpose,
        string recipientEmail,
        int? requestedByUserId,
        string? requestedByEmail,
        string? requestIp,
        string? userAgent,
        DateTime createdAtUtc,
        DateTime expiresAtUtc,
        CancellationToken ct)
    {
        try
        {
            await using var conn = _db.CreateWriteConnection();
            await conn.OpenAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(ct);

            try
            {
                const string revokePriorSql = """
                    UPDATE dbo.UserPasswordResetTokens
                    SET RevokedAtUtc = @NowUtc,
                        RevokedReason = 'SUPERSEDED'
                    WHERE UserId = @UserId
                      AND UsedAtUtc IS NULL
                      AND RevokedAtUtc IS NULL;
                    """;

                await conn.ExecuteAsync(new CommandDefinition(
                    revokePriorSql,
                    new { UserId = userId, NowUtc = createdAtUtc },
                    transaction: tx,
                    commandTimeout: 15,
                    cancellationToken: ct));

                const string insertSql = """
                    INSERT INTO dbo.UserPasswordResetTokens (
                        UserId, TokenHash, Purpose, RecipientEmail,
                        RequestedByUserId, RequestedByEmail, RequestIp, UserAgent,
                        CreatedAtUtc, ExpiresAtUtc
                    )
                    OUTPUT INSERTED.Id
                    VALUES (
                        @UserId, @TokenHash, @Purpose, @RecipientEmail,
                        @RequestedByUserId, @RequestedByEmail, @RequestIp, @UserAgent,
                        @CreatedAtUtc, @ExpiresAtUtc
                    );
                    """;

                var p = new DynamicParameters();
                p.Add("UserId", userId, DbType.Int32);
                p.Add("TokenHash", tokenHash, DbType.Binary, size: 32);
                p.Add("Purpose", purpose, DbType.AnsiString, size: 30);
                p.Add("RecipientEmail", recipientEmail, DbType.String, size: 255);
                p.Add("RequestedByUserId", requestedByUserId, DbType.Int32);
                p.Add("RequestedByEmail", Truncate(requestedByEmail, 150), DbType.String, size: 150);
                p.Add("RequestIp", Truncate(requestIp, 45), DbType.AnsiString, size: 45);
                p.Add("UserAgent", Truncate(userAgent, 300), DbType.String, size: 300);
                p.Add("CreatedAtUtc", createdAtUtc, DbType.DateTime2);
                p.Add("ExpiresAtUtc", expiresAtUtc, DbType.DateTime2);

                var tokenId = await conn.ExecuteScalarAsync<long>(new CommandDefinition(
                    insertSql, p, transaction: tx, commandTimeout: 15, cancellationToken: ct));

                const string upsertSecuritySql = """
                    UPDATE dbo.UserPasswordSecurity
                    SET LastResetRequestedAtUtc = @NowUtc,
                        MustChangePassword = CASE WHEN @MustChange = 1 THEN 1 ELSE MustChangePassword END,
                        UpdatedAtUtc = @NowUtc
                    WHERE UserId = @UserId;

                    IF @@ROWCOUNT = 0
                    BEGIN
                        INSERT INTO dbo.UserPasswordSecurity (
                            UserId, MustChangePassword, LastResetRequestedAtUtc, UpdatedAtUtc
                        )
                        VALUES (
                            @UserId, @MustChange, @NowUtc, @NowUtc
                        );
                    END;
                    """;

                var mustChange = string.Equals(purpose, "NEW_ACCOUNT_SETUP", StringComparison.OrdinalIgnoreCase);
                await conn.ExecuteAsync(new CommandDefinition(
                    upsertSecuritySql,
                    new { UserId = userId, NowUtc = createdAtUtc, MustChange = mustChange },
                    transaction: tx,
                    commandTimeout: 15,
                    cancellationToken: ct));

                await tx.CommitAsync(ct);
                return tokenId;
            }
            catch
            {
                await tx.RollbackAsync(ct);
                throw;
            }
        }
        catch (SqlException ex) when (ex.Number == 208)
        {
            throw new PasswordSchemaNotReadyException(
                "Password reset tables are missing. Apply Sql/017_password_lifecycle.sql.", ex);
        }
    }

    public async Task RevokeTokenByIdAsync(long tokenId, string reason, CancellationToken ct)
    {
        const string sql = """
            UPDATE dbo.UserPasswordResetTokens
            SET RevokedAtUtc = SYSUTCDATETIME(),
                RevokedReason = @Reason
            WHERE Id = @TokenId
              AND UsedAtUtc IS NULL
              AND RevokedAtUtc IS NULL;
            """;

        try
        {
            await using var conn = _db.CreateWriteConnection();
            await conn.OpenAsync(ct);
            await conn.ExecuteAsync(new CommandDefinition(
                sql,
                new { TokenId = tokenId, Reason = Truncate(reason, 50) ?? "REVOKED" },
                commandTimeout: 10,
                cancellationToken: ct));
        }
        catch (SqlException ex) when (ex.Number == 208)
        {
            // Ignore when schema is absent
        }
    }

    public async Task<ResetTokenRecord?> FindResetTokenByHashAsync(byte[] tokenHash, CancellationToken ct)
    {
        const string sql = """
            SELECT TOP 1
                t.Id AS Id,
                t.UserId AS UserId,
                t.TokenHash AS TokenHash,
                t.Purpose AS Purpose,
                t.RecipientEmail AS RecipientEmail,
                t.ExpiresAtUtc AS ExpiresAtUtc,
                t.UsedAtUtc AS UsedAtUtc,
                t.RevokedAtUtc AS RevokedAtUtc,
                t.RevokedReason AS RevokedReason,
                ISNULL(u.username, N'') AS Username,
                u.email AS Email,
                u.fname AS Fname,
                u.lname AS Lname,
                CAST(ISNULL(u.active, 0) AS BIT) AS UserActive,
                u.password AS CurrentPasswordHash
            FROM dbo.UserPasswordResetTokens t
            INNER JOIN dbo.[User] u ON u.id = t.UserId
            WHERE t.TokenHash = @TokenHash;
            """;

        try
        {
            await using var conn = _db.CreateConnection();
            await conn.OpenAsync(ct);
            var p = new DynamicParameters();
            p.Add("TokenHash", tokenHash, DbType.Binary, size: 32);
            return await conn.QuerySingleOrDefaultAsync<ResetTokenRecord>(
                new CommandDefinition(sql, p, commandTimeout: 10, cancellationToken: ct));
        }
        catch (SqlException ex) when (ex.Number == 208)
        {
            throw new PasswordSchemaNotReadyException(
                "Password reset tables are missing. Apply Sql/017_password_lifecycle.sql.", ex);
        }
    }

    public async Task<bool> ConsumeResetTokenAndUpdatePasswordAsync(
        long tokenId,
        int userId,
        string newPasswordHash,
        string? usedIp,
        string changedBy,
        DateTime nowUtc,
        CancellationToken ct)
    {
        try
        {
            await using var conn = _db.CreateWriteConnection();
            await conn.OpenAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(ct);

            try
            {
                const string consumeSql = """
                    UPDATE dbo.UserPasswordResetTokens
                    SET UsedAtUtc = @NowUtc,
                        UsedIp = @UsedIp
                    WHERE Id = @TokenId
                      AND UserId = @UserId
                      AND UsedAtUtc IS NULL
                      AND RevokedAtUtc IS NULL
                      AND ExpiresAtUtc > @NowUtc;
                    """;

                var consumed = await conn.ExecuteAsync(new CommandDefinition(
                    consumeSql,
                    new { TokenId = tokenId, UserId = userId, UsedIp = Truncate(usedIp, 45), NowUtc = nowUtc },
                    transaction: tx,
                    commandTimeout: 15,
                    cancellationToken: ct));

                if (consumed != 1)
                {
                    await tx.RollbackAsync(ct);
                    return false;
                }

                const string revokeOthersSql = """
                    UPDATE dbo.UserPasswordResetTokens
                    SET RevokedAtUtc = @NowUtc,
                        RevokedReason = 'PASSWORD_CHANGED'
                    WHERE UserId = @UserId
                      AND Id <> @TokenId
                      AND UsedAtUtc IS NULL
                      AND RevokedAtUtc IS NULL;
                    """;

                await conn.ExecuteAsync(new CommandDefinition(
                    revokeOthersSql,
                    new { UserId = userId, TokenId = tokenId, NowUtc = nowUtc },
                    transaction: tx,
                    commandTimeout: 15,
                    cancellationToken: ct));

                const string updatePwdSql = """
                    UPDATE dbo.[User]
                    SET password = @NewHash
                    WHERE id = @UserId
                      AND ISNULL(active, 0) = 1;
                    """;

                var updatedUser = await conn.ExecuteAsync(new CommandDefinition(
                    updatePwdSql,
                    new { UserId = userId, NewHash = newPasswordHash },
                    transaction: tx,
                    commandTimeout: 15,
                    cancellationToken: ct));

                if (updatedUser != 1)
                {
                    await tx.RollbackAsync(ct);
                    return false;
                }

                const string upsertSecuritySql = """
                    UPDATE dbo.UserPasswordSecurity
                    SET MustChangePassword = 0,
                        PasswordChangedAtUtc = @NowUtc,
                        PasswordChangedBy = @ChangedBy,
                        UpdatedAtUtc = @NowUtc
                    WHERE UserId = @UserId;

                    IF @@ROWCOUNT = 0
                    BEGIN
                        INSERT INTO dbo.UserPasswordSecurity (
                            UserId, MustChangePassword, PasswordChangedAtUtc, PasswordChangedBy, UpdatedAtUtc
                        )
                        VALUES (
                            @UserId, 0, @NowUtc, @ChangedBy, @NowUtc
                        );
                    END;
                    """;

                await conn.ExecuteAsync(new CommandDefinition(
                    upsertSecuritySql,
                    new { UserId = userId, NowUtc = nowUtc, ChangedBy = Truncate(changedBy, 150) },
                    transaction: tx,
                    commandTimeout: 15,
                    cancellationToken: ct));

                await tx.CommitAsync(ct);
                return true;
            }
            catch
            {
                await tx.RollbackAsync(ct);
                throw;
            }
        }
        catch (SqlException ex) when (ex.Number == 208)
        {
            throw new PasswordSchemaNotReadyException(
                "Password reset tables are missing. Apply Sql/017_password_lifecycle.sql.", ex);
        }
    }

    public async Task<bool> UpdatePasswordAndRevokeTokensAsync(
        int userId,
        string newPasswordHash,
        string changedBy,
        DateTime nowUtc,
        CancellationToken ct)
    {
        await using var conn = _db.CreateWriteConnection();
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        try
        {
            const string updatePwdSql = """
                UPDATE dbo.[User]
                SET password = @NewHash
                WHERE id = @UserId
                  AND ISNULL(active, 0) = 1;
                """;

            var updated = await conn.ExecuteAsync(new CommandDefinition(
                updatePwdSql,
                new { UserId = userId, NewHash = newPasswordHash },
                transaction: tx,
                commandTimeout: 15,
                cancellationToken: ct));

            if (updated != 1)
            {
                await tx.RollbackAsync(ct);
                return false;
            }

            try
            {
                const string revokeSql = """
                    UPDATE dbo.UserPasswordResetTokens
                    SET RevokedAtUtc = @NowUtc,
                        RevokedReason = 'PASSWORD_CHANGED'
                    WHERE UserId = @UserId
                      AND UsedAtUtc IS NULL
                      AND RevokedAtUtc IS NULL;

                    UPDATE dbo.UserPasswordSecurity
                    SET MustChangePassword = 0,
                        PasswordChangedAtUtc = @NowUtc,
                        PasswordChangedBy = @ChangedBy,
                        UpdatedAtUtc = @NowUtc
                    WHERE UserId = @UserId;

                    IF @@ROWCOUNT = 0
                    BEGIN
                        INSERT INTO dbo.UserPasswordSecurity (
                            UserId, MustChangePassword, PasswordChangedAtUtc, PasswordChangedBy, UpdatedAtUtc
                        )
                        VALUES (
                            @UserId, 0, @NowUtc, @ChangedBy, @NowUtc
                        );
                    END;
                    """;

                await conn.ExecuteAsync(new CommandDefinition(
                    revokeSql,
                    new { UserId = userId, NowUtc = nowUtc, ChangedBy = Truncate(changedBy, 150) },
                    transaction: tx,
                    commandTimeout: 15,
                    cancellationToken: ct));
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                // Tolerate missing 017 tables so password changes still succeed before migration
            }

            await tx.CommitAsync(ct);
            return true;
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    public async Task UpgradePasswordHashIfNeededAsync(int userId, string upgradedHash, CancellationToken ct)
    {
        const string sql = """
            UPDATE dbo.[User]
            SET password = @NewHash
            WHERE id = @UserId
              AND ISNULL(active, 0) = 1;
            """;

        await using var conn = _db.CreateWriteConnection();
        await conn.OpenAsync(ct);
        await conn.ExecuteAsync(new CommandDefinition(
            sql,
            new { UserId = userId, NewHash = upgradedHash },
            commandTimeout: 10,
            cancellationToken: ct));
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var v in values)
        {
            if (!string.IsNullOrWhiteSpace(v))
            {
                return v.Trim();
            }
        }

        return null;
    }

    private static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        return value.Length <= maxLength ? value : value[..maxLength];
    }
}
