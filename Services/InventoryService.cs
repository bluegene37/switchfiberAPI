using System.Data;
using System.Globalization;
using System.Text;
using Dapper;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Data.SqlClient;
using SwitchReadApi.Audit;
using SwitchReadApi.Common;
using SwitchReadApi.Data;
using SwitchReadApi.Endpoints;
using SwitchReadApi.Infrastructure;
using SwitchReadApi.Models;

namespace SwitchReadApi.Services;

public sealed class InventoryOperationException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }

    public InventoryOperationException(int statusCode, string code, string message)
        : base(message)
    {
        StatusCode = statusCode;
        Code = code;
    }
}

public sealed record InventoryActorContext(
    int? UserId,
    string? Email,
    string? FullName,
    string Source,
    string? IpAddress,
    string? UserAgent);

public sealed class InventoryService
{
    public const string InventoryCacheTag = "inventory";

    private static readonly HashSet<string> AllowedTrackingModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "CONSUMABLE", "SERIALIZED_CPE", "BORROWABLE_TOOL", "ADMIN_INFRA"
    };

    private static readonly HashSet<string> AllowedFieldScopes = new(StringComparer.OrdinalIgnoreCase)
    {
        "FTTH", "OSP", "BOTH", "ADMIN_ONLY"
    };

    private static readonly HashSet<string> AllowedKitTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "FTTH_INSTALL", "MODEM_SWAP", "DAILY_TEAM_RESTOCK", "OSP_BUILD", "CUSTOM"
    };

    private static readonly HashSet<string> AllowedDefectiveDispositions = new(StringComparer.OrdinalIgnoreCase)
    {
        "PENDING_INSPECTION", "QUARANTINE", "SENT_RMA", "REPAIRED_RESTOCKED", "SCRAPPED"
    };

    private static readonly HashSet<string> AllowedReturnConditions = new(StringComparer.OrdinalIgnoreCase)
    {
        "GOOD", "DAMAGED", "LOST"
    };

    private static readonly HashSet<string> AllowedTransferTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ISSUE_TO_TEAM", "SITE_OUT", "RETURN_TO_WAREHOUSE"
    };

    private readonly SqlConnectionFactory _db;
    private readonly IOutputCacheStore _outputCacheStore;
    private readonly WatermarkSnapshotCache _snapshotCache;
    private readonly AuditWriter _auditWriter;
    private readonly AuditUserCache _userCache;
    private readonly ILogger<InventoryService> _logger;

    public InventoryService(
        SqlConnectionFactory db,
        IOutputCacheStore outputCacheStore,
        WatermarkSnapshotCache snapshotCache,
        AuditWriter auditWriter,
        AuditUserCache userCache,
        ILogger<InventoryService> logger)
    {
        _db = db;
        _outputCacheStore = outputCacheStore;
        _snapshotCache = snapshotCache;
        _auditWriter = auditWriter;
        _userCache = userCache;
        _logger = logger;
    }

    public async Task<InventoryActorContext> ResolveActorAsync(HttpContext ctx, CancellationToken ct)
    {
        var resolved = await AuditRequestContext.ResolveActorAsync(ctx, null, _userCache, ct);
        int? actorUserId = int.TryParse(resolved.ActorId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId) && parsedId > 0
            ? parsedId
            : null;
        return new InventoryActorContext(
            UserId: actorUserId,
            Email: resolved.ActorEmail,
            FullName: resolved.ActorName,
            Source: AuditRequestContext.ResolveSource(ctx),
            IpAddress: AuditRequestContext.ResolveClientIp(ctx),
            UserAgent: AuditRequestContext.ResolveUserAgent(ctx));
    }

    // -------------------------------------------------------------------------
    // Dashboard & Catalog Queries
    // -------------------------------------------------------------------------

    public async Task<InvDashboardDto> GetDashboardAsync(CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        const string summarySql = """
            ;WITH ItemBalances AS (
                SELECT
                    i.Id,
                    i.ReorderLevelBase,
                    ISNULL(SUM(b.QtyOnHandBase), 0) AS TotalAvailableBase
                FROM dbo.InvItems i
                LEFT JOIN dbo.InvStockBalances b ON b.ItemId = i.Id
                WHERE i.IsActive = 1
                GROUP BY i.Id, i.ReorderLevelBase
            )
            SELECT
                (SELECT COUNT(*) FROM ItemBalances) AS TotalActiveItems,
                (SELECT COUNT(*) FROM ItemBalances WHERE ReorderLevelBase > 0 AND TotalAvailableBase <= ReorderLevelBase) AS LowStockCount,
                (SELECT COUNT(*) FROM ItemBalances WHERE TotalAvailableBase <= 0) AS OutOfStockCount,
                (SELECT ISNULL(SUM(QuantityBase), 0)
                 FROM dbo.InvOrderMaterials
                 WHERE Status <> 'REVERSED' AND ActionType IN ('CONSUMED', 'INSTALLED')
                   AND RecordedAtUtc >= DATEADD(DAY, -30, SYSUTCDATETIME())) AS Consumed30dBase,
                (SELECT ISNULL(SUM(m.QuantityBase), 0)
                 FROM dbo.InvOrderMaterials m
                 INNER JOIN dbo.InvItems i ON m.ItemId = i.Id
                 WHERE m.Status <> 'REVERSED' AND m.ActionType IN ('CONSUMED', 'INSTALLED')
                   AND i.ConsumeUnit = 'METER' AND i.SkuCode = N'FOC-1C-1KM'
                   AND m.RecordedAtUtc >= DATEADD(DAY, -30, SYSUTCDATETIME())) AS DropCable30dMeters,
                (SELECT COUNT(*)
                 FROM dbo.InvStockMovements
                 WHERE HasVariance = 1
                   AND OccurredAtUtc >= DATEADD(DAY, -30, SYSUTCDATETIME())) AS UnreconciledVarianceCount,
                (SELECT COUNT(*) FROM dbo.InvSerializedUnits WHERE Status = 'PULLED_OUT_IN_TRANSIT') AS PendingPulloutsCount,
                (SELECT COUNT(*)
                 FROM dbo.InvBorrowedLogs
                 WHERE Status IN ('BORROWED', 'PARTIAL_RETURN', 'OVERDUE')
                   AND ExpectedReturnDate IS NOT NULL
                   AND ExpectedReturnDate < CAST(SYSUTCDATETIME() AS DATE)) AS OverdueBorrowedCount,
                (SELECT COUNT(*)
                 FROM dbo.InvDefectiveLogs
                 WHERE Disposition IN ('PENDING_INSPECTION', 'QUARANTINE')) AS PendingDefectiveCount,
                (SELECT COUNT(*)
                 FROM dbo.InvTransferForms
                 WHERE Status = 'PENDING_RECEIPT') AS PendingTransferFormsCount;
            """;

        const string dailySql = """
            SELECT
                CONVERT(VARCHAR(10), DATEADD(HOUR, 8, m.RecordedAtUtc), 23) AS [Day],
                ISNULL(SUM(m.QuantityBase), 0) AS TotalQuantityBase,
                ISNULL(SUM(CASE WHEN i.SkuCode = N'FOC-1C-1KM' THEN m.QuantityBase ELSE 0 END), 0) AS DropCableMeters,
                COUNT(DISTINCT CONCAT(m.EntityType, ':', m.EntityId)) AS OrderCount
            FROM dbo.InvOrderMaterials m
            INNER JOIN dbo.InvItems i ON m.ItemId = i.Id
            WHERE m.Status <> 'REVERSED'
              AND m.ActionType IN ('CONSUMED', 'INSTALLED')
              AND m.RecordedAtUtc >= DATEADD(DAY, -14, SYSUTCDATETIME())
            GROUP BY CONVERT(VARCHAR(10), DATEADD(HOUR, 8, m.RecordedAtUtc), 23)
            ORDER BY [Day] ASC;
            """;

        const string teamSql = """
            SELECT
                t.Id AS TeamId,
                t.Code AS TeamCode,
                t.Name AS TeamName,
                t.Color AS TeamColor,
                ISNULL(SUM(CASE WHEN m.Status <> 'REVERSED' AND m.ActionType IN ('CONSUMED', 'INSTALLED') THEN m.QuantityBase ELSE 0 END), 0) AS TotalConsumedBase,
                ISNULL(SUM(CASE WHEN m.Status <> 'REVERSED' AND i.SkuCode = N'FOC-1C-1KM' THEN m.QuantityBase ELSE 0 END), 0) AS DropCableMeters,
                COUNT(DISTINCT CASE WHEN m.Status <> 'REVERSED' THEN CONCAT(m.EntityType, ':', m.EntityId) END) AS OrdersWithMaterials,
                SUM(CASE WHEN m.HasVariance = 1 AND m.Status <> 'REVERSED' THEN 1 ELSE 0 END) AS VarianceCount
            FROM dbo.Teams t
            LEFT JOIN dbo.InvOrderMaterials m
                ON m.TeamId = t.Id
               AND m.RecordedAtUtc >= DATEADD(DAY, -30, SYSUTCDATETIME())
            LEFT JOIN dbo.InvItems i ON m.ItemId = i.Id
            WHERE t.IsActive = 1 AND t.TeamType = N'FIELD_TECH'
            GROUP BY t.Id, t.Code, t.Name, t.Color
            ORDER BY t.Name ASC;
            """;

        const string topItemsSql = """
            SELECT TOP 10
                i.Id AS ItemId,
                i.SkuCode AS SkuCode,
                i.DisplayName AS DisplayName,
                i.ConsumeUnit AS ConsumeUnit,
                ISNULL(SUM(m.QuantityBase), 0) AS TotalConsumedBase,
                COUNT(DISTINCT CONCAT(m.EntityType, ':', m.EntityId)) AS OrderCount
            FROM dbo.InvOrderMaterials m
            INNER JOIN dbo.InvItems i ON m.ItemId = i.Id
            WHERE m.Status <> 'REVERSED'
              AND m.ActionType IN ('CONSUMED', 'INSTALLED')
              AND m.RecordedAtUtc >= DATEADD(DAY, -30, SYSUTCDATETIME())
            GROUP BY i.Id, i.SkuCode, i.DisplayName, i.ConsumeUnit
            ORDER BY TotalConsumedBase DESC, OrderCount DESC;
            """;

        var summary = await conn.QuerySingleAsync<InvDashboardDto>(
            new CommandDefinition(summarySql, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        var daily = (await conn.QueryAsync<InvDailyConsumptionDto>(
            new CommandDefinition(dailySql, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

        var teams = (await conn.QueryAsync<InvTeamConsumptionDto>(
            new CommandDefinition(teamSql, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

        var topItems = (await conn.QueryAsync<InvTopConsumedItemDto>(
            new CommandDefinition(topItemsSql, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

        var lowStock = await ListItemsCoreAsync(
            conn,
            search: null,
            categoryId: null,
            trackingMode: null,
            fieldScope: null,
            lowStockOnly: true,
            includeInactive: false,
            limit: 20,
            ct);

        var recentVariances = await ListMovementsCoreAsync(
            conn,
            itemId: null,
            locationId: null,
            movementType: null,
            hasVarianceOnly: true,
            fromUtc: DateTime.UtcNow.AddDays(-30),
            toUtc: null,
            search: null,
            limit: 15,
            ct);

        summary.DailyConsumption14d = daily;
        summary.TeamConsumption30d = teams;
        summary.TopConsumed30d = topItems;
        summary.LowStockItems = lowStock;
        summary.RecentVariances = recentVariances;
        return summary;
    }

    public async Task<IReadOnlyList<InvCategoryDto>> ListCategoriesAsync(bool includeInactive, CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        var sql = $"""
            SELECT
                c.Id, c.Code, c.Name, c.Description, c.DefaultTrackingMode, c.DefaultFieldScope,
                c.SortOrder, c.IsActive,
                (SELECT COUNT(*) FROM dbo.InvItems i WHERE i.CategoryId = c.Id AND i.IsActive = 1) AS ItemCount,
                c.CreatedBy, c.CreatedAtUtc, c.ModifiedBy, c.ModifiedAtUtc
            FROM dbo.InvCategories c
            {(includeInactive ? string.Empty : "WHERE c.IsActive = 1")}
            ORDER BY c.SortOrder ASC, c.Name ASC;
            """;

        return (await conn.QueryAsync<InvCategoryDto>(
            new CommandDefinition(sql, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();
    }

    public async Task<InvCategoryDto> SaveCategoryAsync(int? id, SaveInvCategoryRequest req, InventoryActorContext actor, CancellationToken ct)
    {
        var code = req.Code?.Trim().ToUpperInvariant() ?? string.Empty;
        var name = req.Name?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(name))
        {
            throw new InventoryOperationException(400, "INVALID_CATEGORY", "Category code and name are required.");
        }

        var trackingMode = NormalizeAllowed(req.DefaultTrackingMode, AllowedTrackingModes, "CONSUMABLE", "DefaultTrackingMode");
        var fieldScope = NormalizeAllowed(req.DefaultFieldScope, AllowedFieldScopes, "BOTH", "DefaultFieldScope");

        await using var conn = _db.CreateWriteConnection();
        await conn.OpenAsync(ct);

        int savedId;
        if (id is null)
        {
            const string insertSql = """
                INSERT INTO dbo.InvCategories (Code, Name, Description, DefaultTrackingMode, DefaultFieldScope, SortOrder, IsActive, CreatedBy)
                OUTPUT INSERTED.Id
                VALUES (@Code, @Name, @Description, @DefaultTrackingMode, @DefaultFieldScope, @SortOrder, @IsActive, @Actor);
                """;
            try
            {
                savedId = await conn.ExecuteScalarAsync<int>(new CommandDefinition(insertSql, new
                {
                    Code = code,
                    Name = name,
                    Description = TrimOrNull(req.Description, 500),
                    DefaultTrackingMode = trackingMode,
                    DefaultFieldScope = fieldScope,
                    req.SortOrder,
                    req.IsActive,
                    Actor = actor.Email ?? actor.FullName ?? "admin"
                }, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627)
            {
                throw new InventoryOperationException(409, "DUPLICATE_CATEGORY", "Category code or name already exists.");
            }
        }
        else
        {
            const string updateSql = """
                UPDATE dbo.InvCategories
                SET Code = @Code, Name = @Name, Description = @Description,
                    DefaultTrackingMode = @DefaultTrackingMode, DefaultFieldScope = @DefaultFieldScope,
                    SortOrder = @SortOrder, IsActive = @IsActive,
                    ModifiedBy = @Actor, ModifiedAtUtc = SYSUTCDATETIME()
                WHERE Id = @Id;
                """;
            try
            {
                var rows = await conn.ExecuteAsync(new CommandDefinition(updateSql, new
                {
                    Id = id.Value,
                    Code = code,
                    Name = name,
                    Description = TrimOrNull(req.Description, 500),
                    DefaultTrackingMode = trackingMode,
                    DefaultFieldScope = fieldScope,
                    req.SortOrder,
                    req.IsActive,
                    Actor = actor.Email ?? actor.FullName ?? "admin"
                }, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
                if (rows == 0)
                {
                    throw new InventoryOperationException(404, "CATEGORY_NOT_FOUND", $"Category #{id.Value} not found.");
                }
                savedId = id.Value;
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627)
            {
                throw new InventoryOperationException(409, "DUPLICATE_CATEGORY", "Category code or name already exists.");
            }
        }

        await EvictCachesAsync(evictJobOrders: false, evictServiceOrders: false, ct);
        await WriteAuditAsync("InvCategories", savedId.ToString(CultureInfo.InvariantCulture), code, id is null ? "CREATE" : "UPDATE", actor, new { code, name }, ct);
        return (await ListCategoriesAsync(includeInactive: true, ct)).First(c => c.Id == savedId);
    }

    public async Task<IReadOnlyList<InvSupplierDto>> ListSuppliersAsync(bool includeInactive, CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        var sql = $"""
            SELECT
                s.Id, s.Name, s.ContactPerson, s.Phone, s.Email, s.Address, s.Notes, s.IsActive,
                (SELECT COUNT(*) FROM dbo.InvItems i WHERE i.DefaultSupplierId = s.Id AND i.IsActive = 1) AS LinkedItemCount,
                s.CreatedBy, s.CreatedAtUtc, s.ModifiedBy, s.ModifiedAtUtc
            FROM dbo.InvSuppliers s
            {(includeInactive ? string.Empty : "WHERE s.IsActive = 1")}
            ORDER BY s.Name ASC;
            """;

        return (await conn.QueryAsync<InvSupplierDto>(
            new CommandDefinition(sql, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();
    }

    public async Task<InvSupplierDto> SaveSupplierAsync(int? id, SaveInvSupplierRequest req, InventoryActorContext actor, CancellationToken ct)
    {
        var name = req.Name?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new InventoryOperationException(400, "INVALID_SUPPLIER", "Supplier name is required.");
        }

        await using var conn = _db.CreateWriteConnection();
        await conn.OpenAsync(ct);

        int savedId;
        if (id is null)
        {
            const string insertSql = """
                INSERT INTO dbo.InvSuppliers (Name, ContactPerson, Phone, Email, Address, Notes, IsActive, CreatedBy)
                OUTPUT INSERTED.Id
                VALUES (@Name, @ContactPerson, @Phone, @Email, @Address, @Notes, @IsActive, @Actor);
                """;
            try
            {
                savedId = await conn.ExecuteScalarAsync<int>(new CommandDefinition(insertSql, new
                {
                    Name = name,
                    ContactPerson = TrimOrNull(req.ContactPerson, 150),
                    Phone = TrimOrNull(req.Phone, 60),
                    Email = TrimOrNull(req.Email, 150),
                    Address = TrimOrNull(req.Address, 500),
                    Notes = TrimOrNull(req.Notes, 1000),
                    req.IsActive,
                    Actor = actor.Email ?? actor.FullName ?? "admin"
                }, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627)
            {
                throw new InventoryOperationException(409, "DUPLICATE_SUPPLIER", $"Supplier '{name}' already exists.");
            }
        }
        else
        {
            const string updateSql = """
                UPDATE dbo.InvSuppliers
                SET Name = @Name, ContactPerson = @ContactPerson, Phone = @Phone, Email = @Email,
                    Address = @Address, Notes = @Notes, IsActive = @IsActive,
                    ModifiedBy = @Actor, ModifiedAtUtc = SYSUTCDATETIME()
                WHERE Id = @Id;
                """;
            try
            {
                var rows = await conn.ExecuteAsync(new CommandDefinition(updateSql, new
                {
                    Id = id.Value,
                    Name = name,
                    ContactPerson = TrimOrNull(req.ContactPerson, 150),
                    Phone = TrimOrNull(req.Phone, 60),
                    Email = TrimOrNull(req.Email, 150),
                    Address = TrimOrNull(req.Address, 500),
                    Notes = TrimOrNull(req.Notes, 1000),
                    req.IsActive,
                    Actor = actor.Email ?? actor.FullName ?? "admin"
                }, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
                if (rows == 0)
                {
                    throw new InventoryOperationException(404, "SUPPLIER_NOT_FOUND", $"Supplier #{id.Value} not found.");
                }
                savedId = id.Value;
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627)
            {
                throw new InventoryOperationException(409, "DUPLICATE_SUPPLIER", $"Supplier '{name}' already exists.");
            }
        }

        await EvictCachesAsync(evictJobOrders: false, evictServiceOrders: false, ct);
        await WriteAuditAsync("InvSuppliers", savedId.ToString(CultureInfo.InvariantCulture), name, id is null ? "CREATE" : "UPDATE", actor, new { name }, ct);
        return (await ListSuppliersAsync(includeInactive: true, ct)).First(s => s.Id == savedId);
    }

    public async Task<IReadOnlyList<InvLocationDto>> ListLocationsAsync(CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        const string sql = """
            SELECT
                l.Id, l.Code, l.Name, l.LocationType, l.TeamId,
                t.Code AS TeamCode, t.Name AS TeamName, t.Color AS TeamColor,
                l.AllowNegativeOnFieldUsage, l.IsActive
            FROM dbo.InvLocations l
            LEFT JOIN dbo.Teams t ON l.TeamId = t.Id
            ORDER BY CASE l.LocationType WHEN 'WAREHOUSE' THEN 0 WHEN 'TEAM_VAN' THEN 1 WHEN 'QUARANTINE' THEN 2 WHEN 'RMA_VENDOR' THEN 3 ELSE 4 END, l.Name ASC;
            """;

        return (await conn.QueryAsync<InvLocationDto>(
            new CommandDefinition(sql, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();
    }

    public async Task<IReadOnlyList<InvKitDto>> ListKitsAsync(bool includeInactive, CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        var kitsSql = $"""
            SELECT Id, Code, Name, KitType, Description, IsActive
            FROM dbo.InvMaterialKits
            {(includeInactive ? string.Empty : "WHERE IsActive = 1")}
            ORDER BY Name ASC;
            """;

        var kits = (await conn.QueryAsync<InvKitDto>(
            new CommandDefinition(kitsSql, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

        if (kits.Count == 0)
        {
            return kits;
        }

        const string itemsSql = """
            SELECT
                ki.Id, ki.KitId, ki.ItemId,
                i.SkuCode, i.DisplayName, i.StockUnit, i.ConsumeUnit, i.ConversionFactor,
                ki.DefaultQuantity, ki.Unit, ki.SortOrder
            FROM dbo.InvMaterialKitItems ki
            INNER JOIN dbo.InvItems i ON ki.ItemId = i.Id
            ORDER BY ki.KitId ASC, ki.SortOrder ASC, ki.Id ASC;
            """;

        var itemsByKit = (await conn.QueryAsync<InvKitItemDto>(
                new CommandDefinition(itemsSql, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct)))
            .GroupBy(x => x.KitId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<InvKitItemDto>)g.ToList());

        foreach (var kit in kits)
        {
            if (itemsByKit.TryGetValue(kit.Id, out var lines))
            {
                kit.Items = lines;
            }
        }

        return kits;
    }

    public async Task<InvKitDto> SaveKitAsync(int? id, SaveInvKitRequest req, InventoryActorContext actor, CancellationToken ct)
    {
        var code = req.Code?.Trim().ToUpperInvariant() ?? string.Empty;
        var name = req.Name?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(name))
        {
            throw new InventoryOperationException(400, "INVALID_KIT", "Kit code and name are required.");
        }

        var kitType = NormalizeAllowed(req.KitType, AllowedKitTypes, "CUSTOM", "KitType");

        await using var conn = _db.CreateWriteConnection();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        int kitId;
        if (id is null)
        {
            const string insertKitSql = """
                INSERT INTO dbo.InvMaterialKits (Code, Name, KitType, Description, IsActive)
                OUTPUT INSERTED.Id
                VALUES (@Code, @Name, @KitType, @Description, @IsActive);
                """;
            try
            {
                kitId = await conn.ExecuteScalarAsync<int>(new CommandDefinition(insertKitSql, new
                {
                    Code = code,
                    Name = name,
                    KitType = kitType,
                    Description = TrimOrNull(req.Description, 500),
                    req.IsActive
                }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627)
            {
                throw new InventoryOperationException(409, "DUPLICATE_KIT", $"Kit code '{code}' already exists.");
            }
        }
        else
        {
            const string updateKitSql = """
                UPDATE dbo.InvMaterialKits
                SET Code = @Code, Name = @Name, KitType = @KitType, Description = @Description,
                    IsActive = @IsActive, ModifiedAtUtc = SYSUTCDATETIME()
                WHERE Id = @Id;
                """;
            try
            {
                var rows = await conn.ExecuteAsync(new CommandDefinition(updateKitSql, new
                {
                    Id = id.Value,
                    Code = code,
                    Name = name,
                    KitType = kitType,
                    Description = TrimOrNull(req.Description, 500),
                    req.IsActive
                }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
                if (rows == 0)
                {
                    throw new InventoryOperationException(404, "KIT_NOT_FOUND", $"Kit #{id.Value} not found.");
                }
                kitId = id.Value;
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627)
            {
                throw new InventoryOperationException(409, "DUPLICATE_KIT", $"Kit code '{code}' already exists.");
            }

            await conn.ExecuteAsync(new CommandDefinition(
                "DELETE FROM dbo.InvMaterialKitItems WHERE KitId = @KitId;",
                new { KitId = kitId }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
        }

        var sortIndex = 10;
        foreach (var line in req.Items.Where(l => l.ItemId > 0 && l.DefaultQuantity > 0).DistinctBy(l => l.ItemId))
        {
            var item = await LoadItemMetaLockedAsync(conn, tx, line.ItemId, ct)
                ?? throw new InventoryOperationException(400, "ITEM_NOT_FOUND", $"Item #{line.ItemId} not found.");
            var unit = NormalizeUnit(line.Unit, item.ConsumeUnit);
            _ = ToBaseQuantity(line.DefaultQuantity, unit, item);

            const string insertLineSql = """
                INSERT INTO dbo.InvMaterialKitItems (KitId, ItemId, DefaultQuantity, Unit, SortOrder)
                VALUES (@KitId, @ItemId, @DefaultQuantity, @Unit, @SortOrder);
                """;
            await conn.ExecuteAsync(new CommandDefinition(insertLineSql, new
            {
                KitId = kitId,
                line.ItemId,
                line.DefaultQuantity,
                Unit = unit,
                SortOrder = line.SortOrder > 0 ? line.SortOrder : sortIndex
            }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
            sortIndex += 10;
        }

        await tx.CommitAsync(ct);
        await EvictCachesAsync(evictJobOrders: false, evictServiceOrders: false, ct);
        await WriteAuditAsync("InvMaterialKits", kitId.ToString(CultureInfo.InvariantCulture), code, id is null ? "CREATE" : "UPDATE", actor, new { code, name, lineCount = req.Items.Count }, ct);
        return (await ListKitsAsync(includeInactive: true, ct)).First(k => k.Id == kitId);
    }

    public async Task<IReadOnlyList<InvItemDto>> ListItemsAsync(
        string? search,
        int? categoryId,
        string? trackingMode,
        string? fieldScope,
        bool lowStockOnly,
        bool includeInactive,
        int? limit,
        CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        return await ListItemsCoreAsync(conn, search, categoryId, trackingMode, fieldScope, lowStockOnly, includeInactive, limit, ct);
    }

    public async Task<InvItemDetailDto?> GetItemDetailAsync(int itemId, CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        var items = await ListItemsCoreAsync(conn, null, null, null, null, false, true, null, ct, itemId);
        var item = items.FirstOrDefault();
        if (item is null)
        {
            return null;
        }

        const string balancesSql = """
            SELECT
                b.Id AS BalanceId,
                l.Id AS LocationId,
                l.Code AS LocationCode,
                l.Name AS LocationName,
                l.LocationType AS LocationType,
                l.TeamId AS TeamId,
                t.Name AS TeamName,
                t.Color AS TeamColor,
                b.QtyOnHandBase AS QtyOnHandBase,
                CAST(ROUND(b.QtyOnHandBase / NULLIF(i.ConversionFactor, 0), 3) AS DECIMAL(14,3)) AS QtyOnHandStockUnits,
                b.QtyReservedBase AS QtyReservedBase,
                b.TotalStockInBase AS TotalStockInBase,
                b.LastMovementAtUtc AS LastMovementAtUtc
            FROM dbo.InvStockBalances b
            INNER JOIN dbo.InvLocations l ON b.LocationId = l.Id
            INNER JOIN dbo.InvItems i ON b.ItemId = i.Id
            LEFT JOIN dbo.Teams t ON l.TeamId = t.Id
            WHERE b.ItemId = @ItemId
            ORDER BY CASE l.LocationType WHEN 'WAREHOUSE' THEN 0 WHEN 'TEAM_VAN' THEN 1 ELSE 2 END, l.Name ASC;
            """;

        var balances = (await conn.QueryAsync<InvLocationBalanceDto>(
            new CommandDefinition(balancesSql, new { ItemId = itemId }, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

        var movements = await ListMovementsCoreAsync(conn, itemId, null, null, false, null, null, null, 50, ct);
        var orderUsages = await ListOrderMaterialsCoreAsync(conn, null, null, itemId, 50, ct);
        var serials = await ListSerializedUnitsCoreAsync(conn, itemId, null, null, null, 100, ct);
        var borrowed = await ListBorrowedLogsCoreAsync(conn, itemId, null, null, false, 50, ct);
        var defective = await ListDefectiveLogsCoreAsync(conn, itemId, null, 50, ct);

        return new InvItemDetailDto
        {
            Item = item,
            BalancesByLocation = balances,
            RecentMovements = movements,
            RecentOrderUsages = orderUsages,
            SerializedUnits = serials,
            BorrowedLogs = borrowed,
            DefectiveLogs = defective
        };
    }

    public async Task<InvItemDto> SaveItemAsync(int? id, SaveInvItemRequest req, InventoryActorContext actor, CancellationToken ct)
    {
        var itemName = req.ItemName?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(itemName))
        {
            throw new InventoryOperationException(400, "INVALID_ITEM_NAME", "ItemName is required.");
        }

        if (req.CategoryId <= 0)
        {
            throw new InventoryOperationException(400, "INVALID_CATEGORY", "CategoryId is required.");
        }

        if (req.ConversionFactor <= 0)
        {
            throw new InventoryOperationException(400, "INVALID_CONVERSION", "ConversionFactor must be greater than 0.");
        }

        if (req.ReorderLevelBase < 0)
        {
            throw new InventoryOperationException(400, "INVALID_REORDER", "ReorderLevelBase cannot be negative.");
        }

        var trackingMode = NormalizeAllowed(req.TrackingMode, AllowedTrackingModes, "CONSUMABLE", "TrackingMode");
        var fieldScope = NormalizeAllowed(req.FieldScope, AllowedFieldScopes, "BOTH", "FieldScope");
        var stockUnit = NormalizeUnit(req.StockUnit, "PCS");
        var consumeUnit = NormalizeUnit(req.ConsumeUnit, "PCS");
        var desc = TrimOrNull(req.ItemDescription, 300);
        var displayName = !string.IsNullOrWhiteSpace(req.DisplayName)
            ? req.DisplayName.Trim()
            : (!string.IsNullOrWhiteSpace(desc) && !string.Equals(desc, itemName, StringComparison.OrdinalIgnoreCase)
                ? $"{itemName} — {desc}"
                : itemName);
        var skuCode = !string.IsNullOrWhiteSpace(req.SkuCode)
            ? req.SkuCode.Trim().ToUpperInvariant()
            : $"INV-{DateTime.UtcNow:yyyyMMddHHmmss}";

        await using var conn = _db.CreateWriteConnection();
        await conn.OpenAsync(ct);

        int savedId;
        if (id is null)
        {
            const string insertSql = """
                INSERT INTO dbo.InvItems (
                    SkuCode, LegacyAppSheetRowId, CategoryId, ItemName, ItemDescription, DisplayName,
                    TrackingMode, FieldScope, StockUnit, ConsumeUnit, ConversionFactor,
                    ReorderLevelBase, MaxPerOrderThreshold, DefaultSupplierId, RouterId,
                    UnitCost, ImageUrl, Notes, IsActive, CreatedBy
                )
                OUTPUT INSERTED.Id
                VALUES (
                    @SkuCode, @LegacyAppSheetRowId, @CategoryId, @ItemName, @ItemDescription, @DisplayName,
                    @TrackingMode, @FieldScope, @StockUnit, @ConsumeUnit, @ConversionFactor,
                    @ReorderLevelBase, @MaxPerOrderThreshold, @DefaultSupplierId, @RouterId,
                    @UnitCost, @ImageUrl, @Notes, @IsActive, @Actor
                );
                """;
            try
            {
                savedId = await conn.ExecuteScalarAsync<int>(new CommandDefinition(insertSql, new
                {
                    SkuCode = skuCode,
                    LegacyAppSheetRowId = TrimOrNull(req.LegacyAppSheetRowId, 64),
                    req.CategoryId,
                    ItemName = itemName,
                    ItemDescription = desc,
                    DisplayName = displayName,
                    TrackingMode = trackingMode,
                    FieldScope = fieldScope,
                    StockUnit = stockUnit,
                    ConsumeUnit = consumeUnit,
                    req.ConversionFactor,
                    req.ReorderLevelBase,
                    req.MaxPerOrderThreshold,
                    req.DefaultSupplierId,
                    req.RouterId,
                    req.UnitCost,
                    ImageUrl = TrimOrNull(req.ImageUrl, 500),
                    Notes = TrimOrNull(req.Notes, 1000),
                    req.IsActive,
                    Actor = actor.Email ?? actor.FullName ?? "admin"
                }, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627)
            {
                throw new InventoryOperationException(409, "DUPLICATE_ITEM", "SKU code, DisplayName, or LegacyRowId already exists.");
            }
            catch (SqlException ex) when (ex.Number == 547)
            {
                throw new InventoryOperationException(400, "INVALID_REFERENCE", "Invalid CategoryId, DefaultSupplierId, or RouterId.");
            }
        }
        else
        {
            const string updateSql = """
                UPDATE dbo.InvItems
                SET SkuCode = @SkuCode,
                    CategoryId = @CategoryId,
                    ItemName = @ItemName,
                    ItemDescription = @ItemDescription,
                    DisplayName = @DisplayName,
                    TrackingMode = @TrackingMode,
                    FieldScope = @FieldScope,
                    StockUnit = @StockUnit,
                    ConsumeUnit = @ConsumeUnit,
                    ConversionFactor = @ConversionFactor,
                    ReorderLevelBase = @ReorderLevelBase,
                    MaxPerOrderThreshold = @MaxPerOrderThreshold,
                    DefaultSupplierId = @DefaultSupplierId,
                    RouterId = @RouterId,
                    UnitCost = @UnitCost,
                    ImageUrl = @ImageUrl,
                    Notes = @Notes,
                    IsActive = @IsActive,
                    ModifiedBy = @Actor,
                    ModifiedAtUtc = SYSUTCDATETIME()
                WHERE Id = @Id;
                """;
            try
            {
                var rows = await conn.ExecuteAsync(new CommandDefinition(updateSql, new
                {
                    Id = id.Value,
                    SkuCode = skuCode,
                    req.CategoryId,
                    ItemName = itemName,
                    ItemDescription = desc,
                    DisplayName = displayName,
                    TrackingMode = trackingMode,
                    FieldScope = fieldScope,
                    StockUnit = stockUnit,
                    ConsumeUnit = consumeUnit,
                    req.ConversionFactor,
                    req.ReorderLevelBase,
                    req.MaxPerOrderThreshold,
                    req.DefaultSupplierId,
                    req.RouterId,
                    req.UnitCost,
                    ImageUrl = TrimOrNull(req.ImageUrl, 500),
                    Notes = TrimOrNull(req.Notes, 1000),
                    req.IsActive,
                    Actor = actor.Email ?? actor.FullName ?? "admin"
                }, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

                if (rows == 0)
                {
                    throw new InventoryOperationException(404, "ITEM_NOT_FOUND", $"Item #{id.Value} not found.");
                }
                savedId = id.Value;
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627)
            {
                throw new InventoryOperationException(409, "DUPLICATE_ITEM", "SKU code or DisplayName already exists.");
            }
            catch (SqlException ex) when (ex.Number == 547)
            {
                throw new InventoryOperationException(400, "INVALID_REFERENCE", "Invalid CategoryId, DefaultSupplierId, or RouterId.");
            }
        }

        await EvictCachesAsync(evictJobOrders: false, evictServiceOrders: false, ct);
        await WriteAuditAsync("InvItems", savedId.ToString(CultureInfo.InvariantCulture), skuCode, id is null ? "CREATE" : "UPDATE", actor, new { skuCode, displayName, trackingMode, fieldScope }, ct);
        return (await ListItemsCoreAsync(conn, null, null, null, null, false, true, null, ct, savedId)).First();
    }

    // -------------------------------------------------------------------------
    // Warehouse Stock IN, Team Issuance, Returns, Cycle Count & Adjustments
    // -------------------------------------------------------------------------

    public async Task<BatchOperationResultDto> StockInAsync(StockInRequest req, InventoryActorContext actor, CancellationToken ct)
    {
        if (req.Lines is null || req.Lines.Count == 0)
        {
            throw new InventoryOperationException(400, "EMPTY_LINES", "At least one stock-in line is required.");
        }

        var refNo = !string.IsNullOrWhiteSpace(req.DeliveryReference)
            ? req.DeliveryReference.Trim()
            : $"SIN-{DateTime.UtcNow:yyyyMMddHHmmss}";

        await using var conn = _db.CreateWriteConnection();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        var destLoc = req.DestinationLocationId.HasValue
            ? await LoadLocationAsync(conn, tx, req.DestinationLocationId.Value, ct)
            : await LoadLocationByCodeAsync(conn, tx, "MAIN_WAREHOUSE", ct);

        if (destLoc is null)
        {
            throw new InventoryOperationException(404, "LOCATION_NOT_FOUND", "Destination warehouse location not found.");
        }

        var movementIds = new List<long>();
        var totalSerials = 0;

        foreach (var line in req.Lines)
        {
            var item = await LoadItemMetaLockedAsync(conn, tx, line.ItemId, ct)
                ?? throw new InventoryOperationException(404, "ITEM_NOT_FOUND", $"Item #{line.ItemId} not found.");

            var serials = NormalizeSerialList(line.SerialNumbers);
            var effectiveQty = line.Quantity > 0 ? line.Quantity : serials.Count;
            if (effectiveQty <= 0)
            {
                throw new InventoryOperationException(400, "INVALID_QTY", $"Quantity must be positive for {item.DisplayName}.");
            }

            if (serials.Count > 0)
            {
                var unitCheck = NormalizeUnit(line.Unit, item.ConsumeUnit);
                var qtyBaseForSerials = ToBaseQuantity(effectiveQty, unitCheck, item);
                if (serials.Count != (int)qtyBaseForSerials)
                {
                    throw new InventoryOperationException(400, "SERIAL_COUNT_MISMATCH",
                        $"Provided {serials.Count} serial numbers for {item.DisplayName}, expected {qtyBaseForSerials}.");
                }
            }

            var unit = NormalizeUnit(line.Unit, item.StockUnit);
            var qtyBase = ToBaseQuantity(effectiveQty, unit, item);

            var bal = await EnsureBalanceRowLockedAsync(conn, tx, destLoc.Id, destLoc.TeamId, item.Id, ct);
            var newOnHand = bal.QtyOnHandBase + qtyBase;
            var newTotalIn = bal.TotalStockInBase + qtyBase;

            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.InvStockBalances
                SET QtyOnHandBase = @NewOnHand, TotalStockInBase = @NewTotalIn,
                    LastMovementAtUtc = SYSUTCDATETIME(), ModifiedAtUtc = SYSUTCDATETIME()
                WHERE Id = @Id;
                """, new { bal.Id, NewOnHand = newOnHand, NewTotalIn = newTotalIn },
                transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

            if (serials.Count > 0)
            {
                var runningBal = bal.QtyOnHandBase;
                foreach (var sn in serials)
                {
                    await RegisterOrReceiveSerialInTxAsync(conn, tx, item.Id, sn, destLoc.Id, destLoc.TeamId, req.SupplierId, refNo, actor, ct);
                    runningBal += 1m;
                    var mId = await InsertMovementTxAsync(
                        conn, tx, "STOCK_IN", item.Id, null, destLoc.Id,
                        1m, 1m, "PCS", "PURCHASE", refNo, req.SupplierId, sn,
                        hasVariance: false, varianceReason: null,
                        remarks: line.Remarks ?? req.Remarks, actor, ct,
                        balanceAfterFromBase: null, balanceAfterToBase: runningBal);
                    movementIds.Add(mId);
                    totalSerials++;
                }
            }
            else
            {
                var mId = await InsertMovementTxAsync(
                    conn, tx, "STOCK_IN", item.Id, null, destLoc.Id,
                    qtyBase, effectiveQty, unit, "PURCHASE", refNo, req.SupplierId, null,
                    hasVariance: false, varianceReason: null,
                    remarks: line.Remarks ?? req.Remarks, actor, ct,
                    balanceAfterFromBase: null, balanceAfterToBase: newOnHand);
                movementIds.Add(mId);
            }
        }

        await tx.CommitAsync(ct);
        await EvictCachesAsync(evictJobOrders: false, evictServiceOrders: false, ct);
        await WriteAuditAsync("InvStockMovements", refNo, destLoc.Code, "STOCK_IN", actor, new { refNo, lines = req.Lines.Count, totalSerials }, ct);

        var movements = await LoadMovementsByIdsAsync(conn, movementIds, ct);
        return new BatchOperationResultDto
        {
            ProcessedLines = req.Lines.Count,
            SerializedCount = totalSerials,
            ReferenceNo = refNo,
            Movements = movements
        };
    }

    public async Task<BatchOperationResultDto> IssueToTeamAsync(IssueToTeamRequest req, InventoryActorContext actor, CancellationToken ct)
    {
        if (req.TeamId <= 0)
        {
            throw new InventoryOperationException(400, "INVALID_TEAM", "TeamId is required.");
        }
        if (req.Lines is null || req.Lines.Count == 0)
        {
            throw new InventoryOperationException(400, "EMPTY_LINES", "At least one item line is required.");
        }

        var refNo = !string.IsNullOrWhiteSpace(req.ReferenceNo)
            ? req.ReferenceNo.Trim()
            : $"ISS-T{req.TeamId}-{DateTime.UtcNow:yyyyMMddHHmmss}";

        await using var conn = _db.CreateWriteConnection();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        var sourceLoc = req.SourceLocationId.HasValue
            ? await LoadLocationAsync(conn, tx, req.SourceLocationId.Value, ct)
            : await LoadLocationByCodeAsync(conn, tx, "MAIN_WAREHOUSE", ct);

        if (sourceLoc is null)
        {
            throw new InventoryOperationException(404, "LOCATION_NOT_FOUND", "Source warehouse location not found.");
        }

        var vanLoc = await EnsureTeamVanLocationTxAsync(conn, tx, req.TeamId, ct);
        var movementIds = new List<long>();
        var totalSerials = 0;

        foreach (var line in req.Lines)
        {
            var item = await LoadItemMetaLockedAsync(conn, tx, line.ItemId, ct)
                ?? throw new InventoryOperationException(404, "ITEM_NOT_FOUND", $"Item #{line.ItemId} not found.");

            var serials = NormalizeSerialList(line.SerialNumbers);
            var effectiveQty = line.Quantity > 0 ? line.Quantity : serials.Count;
            if (effectiveQty <= 0)
            {
                throw new InventoryOperationException(400, "INVALID_QTY", $"Quantity must be positive for {item.DisplayName}.");
            }

            var unit = NormalizeUnit(line.Unit, item.ConsumeUnit);
            var qtyBase = ToBaseQuantity(effectiveQty, unit, item);

            if (serials.Count > 0 && serials.Count != (int)qtyBase)
            {
                throw new InventoryOperationException(400, "SERIAL_COUNT_MISMATCH",
                    $"Provided {serials.Count} serial numbers for {item.DisplayName}, expected {qtyBase}.");
            }

            var srcBal = await EnsureBalanceRowLockedAsync(conn, tx, sourceLoc.Id, sourceLoc.TeamId, item.Id, ct);
            if (srcBal.QtyOnHandBase < qtyBase)
            {
                throw new InventoryOperationException(409, "INSUFFICIENT_WAREHOUSE_STOCK",
                    $"Insufficient stock in {sourceLoc.Name} for {item.DisplayName}: available {srcBal.QtyOnHandBase} {item.ConsumeUnit}, requested {qtyBase} {item.ConsumeUnit}.");
            }

            var dstBal = await EnsureBalanceRowLockedAsync(conn, tx, vanLoc.Id, vanLoc.TeamId, item.Id, ct);

            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.InvStockBalances
                SET QtyOnHandBase = QtyOnHandBase - @QtyBase, LastMovementAtUtc = SYSUTCDATETIME(), ModifiedAtUtc = SYSUTCDATETIME()
                WHERE Id = @Id;
                """, new { srcBal.Id, QtyBase = qtyBase },
                transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.InvStockBalances
                SET QtyOnHandBase = QtyOnHandBase + @QtyBase, TotalStockInBase = TotalStockInBase + @QtyBase,
                    TeamId = @TeamId, LastMovementAtUtc = SYSUTCDATETIME(), ModifiedAtUtc = SYSUTCDATETIME()
                WHERE Id = @Id;
                """, new { dstBal.Id, QtyBase = qtyBase, TeamId = vanLoc.TeamId },
                transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

            if (serials.Count > 0)
            {
                var runningSrc = srcBal.QtyOnHandBase;
                var runningDst = dstBal.QtyOnHandBase;
                foreach (var sn in serials)
                {
                    await IssueSerialToTeamTxAsync(conn, tx, item.Id, sn, sourceLoc.Id, vanLoc.Id, req.TeamId, actor, ct);
                    runningSrc -= 1m;
                    runningDst += 1m;
                    var mId = await InsertMovementTxAsync(
                        conn, tx, "ISSUE_TO_TEAM", item.Id, sourceLoc.Id, vanLoc.Id,
                        1m, 1m, "PCS", "TEAM_ISSUE", refNo, null, sn,
                        hasVariance: false, varianceReason: null,
                        remarks: line.Remarks ?? req.Remarks, actor, ct,
                        balanceAfterFromBase: runningSrc, balanceAfterToBase: runningDst);
                    movementIds.Add(mId);
                    totalSerials++;
                }
            }
            else
            {
                var mId = await InsertMovementTxAsync(
                    conn, tx, "ISSUE_TO_TEAM", item.Id, sourceLoc.Id, vanLoc.Id,
                    qtyBase, effectiveQty, unit, "TEAM_ISSUE", refNo, null, null,
                    hasVariance: false, varianceReason: null,
                    remarks: line.Remarks ?? req.Remarks, actor, ct,
                    balanceAfterFromBase: srcBal.QtyOnHandBase - qtyBase,
                    balanceAfterToBase: dstBal.QtyOnHandBase + qtyBase);
                movementIds.Add(mId);
            }
        }

        await tx.CommitAsync(ct);
        await EvictCachesAsync(evictJobOrders: false, evictServiceOrders: false, ct);
        await WriteAuditAsync("InvStockMovements", refNo, vanLoc.Code, "ISSUE_TO_TEAM", actor, new { refNo, teamId = req.TeamId, lines = req.Lines.Count, totalSerials }, ct);

        var movements = await LoadMovementsByIdsAsync(conn, movementIds, ct);
        return new BatchOperationResultDto
        {
            ProcessedLines = req.Lines.Count,
            SerializedCount = totalSerials,
            ReferenceNo = refNo,
            Movements = movements
        };
    }

    public async Task<BatchOperationResultDto> ReturnToWarehouseAsync(ReturnToWarehouseRequest req, InventoryActorContext actor, CancellationToken ct)
    {
        if (req.TeamId <= 0)
        {
            throw new InventoryOperationException(400, "INVALID_TEAM", "TeamId is required.");
        }
        if (req.Lines is null || req.Lines.Count == 0)
        {
            throw new InventoryOperationException(400, "EMPTY_LINES", "At least one return line is required.");
        }

        var refNo = !string.IsNullOrWhiteSpace(req.ReferenceNo)
            ? req.ReferenceNo.Trim()
            : $"RET-T{req.TeamId}-{DateTime.UtcNow:yyyyMMddHHmmss}";

        await using var conn = _db.CreateWriteConnection();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        var vanLoc = await EnsureTeamVanLocationTxAsync(conn, tx, req.TeamId, ct);
        var destLoc = req.DestinationLocationId.HasValue
            ? await LoadLocationAsync(conn, tx, req.DestinationLocationId.Value, ct)
            : await LoadLocationByCodeAsync(conn, tx, "MAIN_WAREHOUSE", ct);

        if (destLoc is null)
        {
            throw new InventoryOperationException(404, "LOCATION_NOT_FOUND", "Destination warehouse location not found.");
        }

        var movementIds = new List<long>();
        var totalSerials = 0;

        foreach (var line in req.Lines)
        {
            var item = await LoadItemMetaLockedAsync(conn, tx, line.ItemId, ct)
                ?? throw new InventoryOperationException(404, "ITEM_NOT_FOUND", $"Item #{line.ItemId} not found.");

            var serials = NormalizeSerialList(line.SerialNumbers);
            var effectiveQty = line.Quantity > 0 ? line.Quantity : serials.Count;
            if (effectiveQty <= 0)
            {
                throw new InventoryOperationException(400, "INVALID_QTY", $"Quantity must be positive for {item.DisplayName}.");
            }

            var unit = NormalizeUnit(line.Unit, item.ConsumeUnit);
            var qtyBase = ToBaseQuantity(effectiveQty, unit, item);

            var vanBal = await EnsureBalanceRowLockedAsync(conn, tx, vanLoc.Id, vanLoc.TeamId, item.Id, ct);
            var whBal = await EnsureBalanceRowLockedAsync(conn, tx, destLoc.Id, destLoc.TeamId, item.Id, ct);

            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.InvStockBalances
                SET QtyOnHandBase = QtyOnHandBase - @QtyBase, LastMovementAtUtc = SYSUTCDATETIME(), ModifiedAtUtc = SYSUTCDATETIME()
                WHERE Id = @Id;
                """, new { vanBal.Id, QtyBase = qtyBase },
                transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.InvStockBalances
                SET QtyOnHandBase = QtyOnHandBase + @QtyBase, LastMovementAtUtc = SYSUTCDATETIME(), ModifiedAtUtc = SYSUTCDATETIME()
                WHERE Id = @Id;
                """, new { whBal.Id, QtyBase = qtyBase },
                transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

            if (serials.Count > 0)
            {
                var runningVan = vanBal.QtyOnHandBase;
                var runningWh = whBal.QtyOnHandBase;
                foreach (var sn in serials)
                {
                    await ReturnSerialToWarehouseTxAsync(conn, tx, item.Id, sn, destLoc.Id, actor, ct);
                    runningVan -= 1m;
                    runningWh += 1m;
                    var mId = await InsertMovementTxAsync(
                        conn, tx, "RETURN_TO_WAREHOUSE", item.Id, vanLoc.Id, destLoc.Id,
                        1m, 1m, "PCS", "TEAM_RETURN", refNo, null, sn,
                        hasVariance: false, varianceReason: null,
                        remarks: line.Remarks ?? req.Remarks, actor, ct,
                        balanceAfterFromBase: runningVan, balanceAfterToBase: runningWh);
                    movementIds.Add(mId);
                    totalSerials++;
                }
            }
            else
            {
                var mId = await InsertMovementTxAsync(
                    conn, tx, "RETURN_TO_WAREHOUSE", item.Id, vanLoc.Id, destLoc.Id,
                    qtyBase, effectiveQty, unit, "TEAM_RETURN", refNo, null, null,
                    hasVariance: false, varianceReason: null,
                    remarks: line.Remarks ?? req.Remarks, actor, ct,
                    balanceAfterFromBase: vanBal.QtyOnHandBase - qtyBase,
                    balanceAfterToBase: whBal.QtyOnHandBase + qtyBase);
                movementIds.Add(mId);
            }
        }

        await tx.CommitAsync(ct);
        await EvictCachesAsync(evictJobOrders: false, evictServiceOrders: false, ct);
        await WriteAuditAsync("InvStockMovements", refNo, vanLoc.Code, "RETURN_TO_WAREHOUSE", actor, new { refNo, teamId = req.TeamId, lines = req.Lines.Count }, ct);

        var movements = await LoadMovementsByIdsAsync(conn, movementIds, ct);
        return new BatchOperationResultDto
        {
            ProcessedLines = req.Lines.Count,
            SerializedCount = totalSerials,
            ReferenceNo = refNo,
            Movements = movements
        };
    }

    public async Task<InvStockMovementDto> AdjustStockAsync(StockAdjustmentRequest req, InventoryActorContext actor, CancellationToken ct)
    {
        if (req.QuantityDelta == 0)
        {
            throw new InventoryOperationException(400, "ZERO_DELTA", "QuantityDelta cannot be zero.");
        }
        if (string.IsNullOrWhiteSpace(req.Reason))
        {
            throw new InventoryOperationException(400, "REASON_REQUIRED", "Reason is required for stock adjustments.");
        }

        var moveType = string.Equals(req.MovementType?.Trim(), "SITE_OUT", StringComparison.OrdinalIgnoreCase)
            ? "SITE_OUT"
            : "STOCK_ADJUSTMENT";

        await using var conn = _db.CreateWriteConnection();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        var loc = await LoadLocationAsync(conn, tx, req.LocationId, ct)
            ?? throw new InventoryOperationException(404, "LOCATION_NOT_FOUND", $"Location #{req.LocationId} not found.");
        var item = await LoadItemMetaLockedAsync(conn, tx, req.ItemId, ct)
            ?? throw new InventoryOperationException(404, "ITEM_NOT_FOUND", $"Item #{req.ItemId} not found.");

        var unit = NormalizeUnit(req.Unit, item.ConsumeUnit);
        var absBase = ToBaseQuantity(Math.Abs(req.QuantityDelta), unit, item);
        var signedDelta = req.QuantityDelta > 0 ? absBase : -absBase;

        if (moveType == "SITE_OUT" && signedDelta > 0)
        {
            signedDelta = -signedDelta;
        }

        var bal = await EnsureBalanceRowLockedAsync(conn, tx, loc.Id, loc.TeamId, item.Id, ct);
        var newBalance = bal.QtyOnHandBase + signedDelta;

        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE dbo.InvStockBalances
            SET QtyOnHandBase = @NewBalance, LastMovementAtUtc = SYSUTCDATETIME(), ModifiedAtUtc = SYSUTCDATETIME()
            WHERE Id = @Id;
            """, new { bal.Id, NewBalance = newBalance },
            transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        var refId = TrimOrNull(req.ReferenceId, 64) ?? $"ADJ-{DateTime.UtcNow:yyyyMMddHHmmss}";
        var mId = await InsertMovementTxAsync(
            conn, tx, moveType, item.Id,
            fromLocationId: signedDelta < 0 ? loc.Id : null,
            toLocationId: signedDelta > 0 ? loc.Id : null,
            quantityBase: absBase,
            quantityInput: Math.Abs(req.QuantityDelta),
            inputUnit: unit,
            referenceType: moveType == "SITE_OUT" ? "SITE_DEPLOY" : "ADJUSTMENT",
            referenceId: refId,
            supplierId: null,
            serialNumber: null,
            hasVariance: newBalance < 0,
            varianceReason: newBalance < 0 ? "Negative balance after adjustment" : null,
            remarks: req.Reason.Trim(),
            actor,
            ct,
            balanceAfterFromBase: signedDelta < 0 ? newBalance : null,
            balanceAfterToBase: signedDelta > 0 ? newBalance : null);

        await tx.CommitAsync(ct);
        await EvictCachesAsync(evictJobOrders: false, evictServiceOrders: false, ct);
        await WriteAuditAsync("InvStockMovements", mId.ToString(CultureInfo.InvariantCulture), item.SkuCode, moveType, actor, new { location = loc.Code, signedDelta, reason = req.Reason }, ct);

        return (await LoadMovementsByIdsAsync(conn, [mId], ct)).First();
    }

    public async Task<BatchOperationResultDto> SubmitCycleCountAsync(CycleCountRequest req, InventoryActorContext actor, CancellationToken ct)
    {
        if (req.Lines is null || req.Lines.Count == 0)
        {
            throw new InventoryOperationException(400, "EMPTY_LINES", "At least one counted item line is required.");
        }

        var refNo = !string.IsNullOrWhiteSpace(req.ReferenceNo)
            ? req.ReferenceNo.Trim()
            : $"CC-{DateTime.UtcNow:yyyyMMddHHmmss}";

        await using var conn = _db.CreateWriteConnection();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        var loc = await LoadLocationAsync(conn, tx, req.LocationId, ct)
            ?? throw new InventoryOperationException(404, "LOCATION_NOT_FOUND", $"Location #{req.LocationId} not found.");

        var movementIds = new List<long>();
        foreach (var line in req.Lines)
        {
            if (line.CountedQuantity < 0)
            {
                throw new InventoryOperationException(400, "NEGATIVE_COUNT", "Counted quantity cannot be negative.");
            }

            var item = await LoadItemMetaLockedAsync(conn, tx, line.ItemId, ct)
                ?? throw new InventoryOperationException(404, "ITEM_NOT_FOUND", $"Item #{line.ItemId} not found.");

            var unit = NormalizeUnit(line.Unit, item.ConsumeUnit);
            var countedBase = ToBaseQuantity(line.CountedQuantity, unit, item);
            var bal = await EnsureBalanceRowLockedAsync(conn, tx, loc.Id, loc.TeamId, item.Id, ct);
            var diff = countedBase - bal.QtyOnHandBase;

            if (diff == 0)
            {
                continue;
            }

            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.InvStockBalances
                SET QtyOnHandBase = @CountedBase, LastMovementAtUtc = SYSUTCDATETIME(), ModifiedAtUtc = SYSUTCDATETIME()
                WHERE Id = @Id;
                """, new { bal.Id, CountedBase = countedBase },
                transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

            var reason = $"Cycle count variance: system {bal.QtyOnHandBase} -> counted {countedBase} {item.ConsumeUnit}";
            var mId = await InsertMovementTxAsync(
                conn, tx, "CYCLE_COUNT_ADJUSTMENT", item.Id,
                fromLocationId: diff < 0 ? loc.Id : null,
                toLocationId: diff > 0 ? loc.Id : null,
                quantityBase: Math.Abs(diff),
                quantityInput: Math.Abs(diff),
                inputUnit: item.ConsumeUnit,
                referenceType: "CYCLE_COUNT",
                referenceId: refNo,
                supplierId: null,
                serialNumber: null,
                hasVariance: true,
                varianceReason: reason,
                remarks: line.Remarks ?? req.Remarks ?? reason,
                actor,
                ct,
                balanceAfterFromBase: diff < 0 ? countedBase : null,
                balanceAfterToBase: diff > 0 ? countedBase : null);
            movementIds.Add(mId);
        }

        await tx.CommitAsync(ct);
        await EvictCachesAsync(evictJobOrders: false, evictServiceOrders: false, ct);
        await WriteAuditAsync("InvStockMovements", refNo, loc.Code, "CYCLE_COUNT", actor, new { refNo, adjustedLines = movementIds.Count }, ct);

        var movements = movementIds.Count > 0 ? await LoadMovementsByIdsAsync(conn, movementIds, ct) : [];
        return new BatchOperationResultDto
        {
            ProcessedLines = req.Lines.Count,
            SerializedCount = 0,
            ReferenceNo = refNo,
            Movements = movements
        };
    }

    // -------------------------------------------------------------------------
    // Materials Transfer Forms (MTF) — Admin Release, Print, Tech Sign-Off & Cancel
    // -------------------------------------------------------------------------

    public async Task<IReadOnlyList<InvTransferFormDto>> ListTransferFormsAsync(
        string? status,
        string? transferType,
        int? teamId,
        DateTime? fromDate,
        DateTime? toDate,
        string? search,
        int? limit,
        CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        var take = Math.Clamp(limit ?? 200, 1, 1000);
        var trimmedSearch = string.IsNullOrWhiteSpace(search) ? null : search.Trim();

        var sql = $"""
            SELECT TOP ({take})
                f.Id, f.TransferUid, f.ReferenceNo, f.TransferType, f.Status,
                f.FromLocationId, f.FromLocationName, f.ToLocationId, f.ToLocationName,
                f.TeamId, f.TeamName, f.DestinationLabel, f.TransferDate,
                f.ReleasedByUserId, f.ReleasedByName, f.ReleasedAtUtc,
                f.ReceivedByUserId, f.ReceivedByName,
                CAST(CASE WHEN f.ReceivedBySignature IS NOT NULL THEN 1 ELSE 0 END AS BIT) AS HasReceivedSignature,
                f.ReceivedAtUtc, f.Remarks, f.ReceiptRemarks,
                f.CancelledAtUtc, f.CancelledBy, f.CancelReason,
                f.CreatedBy, f.CreatedAtUtc, f.ModifiedAtUtc,
                (SELECT COUNT(*) FROM dbo.InvTransferFormItems li WHERE li.TransferFormId = f.Id) AS LineCount,
                (SELECT ISNULL(SUM(li.ActualIssuedBase), 0) FROM dbo.InvTransferFormItems li WHERE li.TransferFormId = f.Id) AS TotalActualIssuedBase
            FROM dbo.InvTransferForms f
            WHERE (@Status IS NULL OR f.Status = @Status)
              AND (@TransferType IS NULL OR f.TransferType = @TransferType)
              AND (@TeamId IS NULL OR f.TeamId = @TeamId)
              AND (@FromDate IS NULL OR f.TransferDate >= @FromDate)
              AND (@ToDate IS NULL OR f.TransferDate <= @ToDate)
              AND (
                  @Search IS NULL
                  OR f.ReferenceNo LIKE @SearchLike
                  OR f.DestinationLabel LIKE @SearchLike
                  OR ISNULL(f.TeamName, N'') LIKE @SearchLike
                  OR f.ReleasedByName LIKE @SearchLike
                  OR ISNULL(f.ReceivedByName, N'') LIKE @SearchLike
                  OR ISNULL(f.Remarks, N'') LIKE @SearchLike
              )
            ORDER BY CASE f.Status WHEN 'PENDING_RECEIPT' THEN 0 WHEN 'RECEIVED' THEN 1 ELSE 2 END,
                     f.TransferDate DESC, f.Id DESC;
            """;

        return (await conn.QueryAsync<InvTransferFormDto>(new CommandDefinition(sql, new
        {
            Status = string.IsNullOrWhiteSpace(status) ? null : status.Trim().ToUpperInvariant(),
            TransferType = string.IsNullOrWhiteSpace(transferType) ? null : transferType.Trim().ToUpperInvariant(),
            TeamId = teamId,
            FromDate = fromDate?.Date,
            ToDate = toDate?.Date,
            Search = trimmedSearch,
            SearchLike = trimmedSearch is null ? null : $"%{trimmedSearch}%"
        }, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();
    }

    public async Task<InvTransferFormDto?> GetTransferFormAsync(string idOrUid, CancellationToken ct)
    {
        var clean = idOrUid?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(clean))
        {
            return null;
        }

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        var numericId = long.TryParse(clean, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : (long?)null;

        const string headerSql = """
            SELECT
                f.Id, f.TransferUid, f.ReferenceNo, f.TransferType, f.Status,
                f.FromLocationId, f.FromLocationName, f.ToLocationId, f.ToLocationName,
                f.TeamId, f.TeamName, f.DestinationLabel, f.TransferDate,
                f.ReleasedByUserId, f.ReleasedByName, f.ReleasedBySignature, f.ReleasedAtUtc,
                f.ReceivedByUserId, f.ReceivedByName, f.ReceivedBySignature,
                CAST(CASE WHEN f.ReceivedBySignature IS NOT NULL THEN 1 ELSE 0 END AS BIT) AS HasReceivedSignature,
                f.ReceivedAtUtc, f.Remarks, f.ReceiptRemarks,
                f.CancelledAtUtc, f.CancelledBy, f.CancelReason,
                f.CreatedBy, f.CreatedAtUtc, f.ModifiedAtUtc
            FROM dbo.InvTransferForms f
            WHERE (@NumId IS NOT NULL AND f.Id = @NumId)
               OR f.TransferUid = @Key
               OR UPPER(f.ReferenceNo) = UPPER(@Key);
            """;

        var header = await conn.QueryFirstOrDefaultAsync<InvTransferFormDto>(new CommandDefinition(headerSql, new
        {
            NumId = numericId,
            Key = clean
        }, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        if (header is null)
        {
            return null;
        }

        const string itemsSql = """
            SELECT
                li.Id, li.TransferFormId, li.TransferUid, li.TeamId, li.[LineNo],
                li.ItemId, li.ItemSkuCode, li.ItemDisplayName, li.Uom, i.ConsumeUnit,
                li.RequestedQty, li.ActualIssuedQty, li.ActualIssuedBase,
                li.SerialNumbersJson, li.Remarks
            FROM dbo.InvTransferFormItems li
            INNER JOIN dbo.InvItems i ON li.ItemId = i.Id
            WHERE li.TransferFormId = @FormId
            ORDER BY li.[LineNo] ASC, li.Id ASC;
            """;

        var rawRows = (await conn.QueryAsync<(
            long Id, long TransferFormId, string TransferUid, int? TeamId, int LineNo,
            int ItemId, string ItemSkuCode, string ItemDisplayName, string Uom, string ConsumeUnit,
            decimal RequestedQty, decimal ActualIssuedQty, decimal ActualIssuedBase,
            string? SerialNumbersJson, string? Remarks)>(
            new CommandDefinition(itemsSql, new { FormId = header.Id }, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

        var items = new List<InvTransferFormItemDto>(rawRows.Count);
        foreach (var r in rawRows)
        {
            items.Add(new InvTransferFormItemDto
            {
                Id = r.Id,
                TransferFormId = r.TransferFormId,
                TransferUid = r.TransferUid,
                TeamId = r.TeamId,
                LineNo = r.LineNo,
                ItemId = r.ItemId,
                ItemSkuCode = r.ItemSkuCode,
                ItemDisplayName = r.ItemDisplayName,
                Uom = r.Uom,
                ConsumeUnit = r.ConsumeUnit,
                RequestedQty = r.RequestedQty,
                ActualIssuedQty = r.ActualIssuedQty,
                ActualIssuedBase = r.ActualIssuedBase,
                SerialNumbers = ParseSerialJson(r.SerialNumbersJson),
                Remarks = r.Remarks
            });
        }

        header.Items = items;
        header.LineCount = items.Count;
        header.TotalActualIssuedBase = items.Sum(x => x.ActualIssuedBase);
        return header;
    }

    public async Task<InvTransferFormDto> CreateTransferFormAsync(CreateTransferFormRequest req, InventoryActorContext actor, CancellationToken ct)
    {
        if (req.Lines is null || req.Lines.Count == 0)
        {
            throw new InventoryOperationException(400, "EMPTY_LINES", "At least one material line is required.");
        }

        var transferType = NormalizeAllowed(req.TransferType, AllowedTransferTypes, "ISSUE_TO_TEAM", "TransferType");
        if (transferType is "ISSUE_TO_TEAM" or "RETURN_TO_WAREHOUSE" && (!req.TeamId.HasValue || req.TeamId.Value <= 0))
        {
            throw new InventoryOperationException(400, "INVALID_TEAM", "TeamId is required for team transfers and returns.");
        }
        if (transferType == "SITE_OUT" && string.IsNullOrWhiteSpace(req.DestinationLabel))
        {
            throw new InventoryOperationException(400, "DESTINATION_REQUIRED", "DestinationLabel (Project / Site) is required for Site Out transfers.");
        }

        var hasIssuedPositive = false;
        foreach (var l in req.Lines)
        {
            if (l.ItemId <= 0)
            {
                throw new InventoryOperationException(400, "INVALID_ITEM", "Every transfer line requires a valid ItemId.");
            }
            var serials = NormalizeSerialList(l.SerialNumbers);
            var reqQty = l.RequestedQty;
            var actualQty = l.ActualIssuedQty ?? (l.RequestedQty > 0 ? l.RequestedQty : serials.Count);
            if (reqQty < 0 || actualQty < 0)
            {
                throw new InventoryOperationException(400, "NEGATIVE_QTY", "Requested and Actual Issued quantities cannot be negative.");
            }
            if (actualQty > 0)
            {
                hasIssuedPositive = true;
            }
        }
        if (!hasIssuedPositive)
        {
            throw new InventoryOperationException(400, "ZERO_ISSUED", "At least one line must have ActualIssuedQty greater than zero.");
        }

        var manilaNow = DateTime.UtcNow.AddHours(8);
        var transferDate = (req.TransferDate?.Date ?? manilaNow.Date);
        var releasedByName = TrimOrNull(req.ReleasedByName, 150) ?? actor.FullName ?? actor.Email ?? "Warehouse";
        var transferUid = Guid.NewGuid().ToString("D");

        await using var conn = _db.CreateWriteConnection();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        await AcquireTransferSeqLockAsync(conn, tx, ct);

        LocationRow fromLoc;
        LocationRow? toLoc = null;
        int? teamId = null;
        string? teamName = null;

        if (transferType == "ISSUE_TO_TEAM")
        {
            fromLoc = (req.SourceLocationId.HasValue
                ? await LoadLocationAsync(conn, tx, req.SourceLocationId.Value, ct)
                : await LoadLocationByCodeAsync(conn, tx, "MAIN_WAREHOUSE", ct))
                ?? throw new InventoryOperationException(404, "LOCATION_NOT_FOUND", "Source warehouse location not found.");
            toLoc = await EnsureTeamVanLocationTxAsync(conn, tx, req.TeamId!.Value, ct);
            teamId = req.TeamId!.Value;
            teamName = await LoadTeamNameAsync(conn, tx, teamId.Value, ct);
        }
        else if (transferType == "RETURN_TO_WAREHOUSE")
        {
            fromLoc = await EnsureTeamVanLocationTxAsync(conn, tx, req.TeamId!.Value, ct);
            toLoc = (req.DestinationLocationId.HasValue
                ? await LoadLocationAsync(conn, tx, req.DestinationLocationId.Value, ct)
                : await LoadLocationByCodeAsync(conn, tx, "MAIN_WAREHOUSE", ct))
                ?? throw new InventoryOperationException(404, "LOCATION_NOT_FOUND", "Destination warehouse location not found.");
            teamId = req.TeamId!.Value;
            teamName = await LoadTeamNameAsync(conn, tx, teamId.Value, ct);
        }
        else // SITE_OUT
        {
            fromLoc = (req.SourceLocationId.HasValue
                ? await LoadLocationAsync(conn, tx, req.SourceLocationId.Value, ct)
                : await LoadLocationByCodeAsync(conn, tx, "MAIN_WAREHOUSE", ct))
                ?? throw new InventoryOperationException(404, "LOCATION_NOT_FOUND", "Source warehouse location not found.");
        }

        var destinationLabel = TrimOrNull(req.DestinationLabel, 200) ?? toLoc?.Name ?? "Field Site";
        var refNo = !string.IsNullOrWhiteSpace(req.ReferenceNo)
            ? TrimOrNull(req.ReferenceNo, 32)!
            : await GenerateNextMtfReferenceNoAsync(conn, tx, transferDate.Year, ct);

        var immediateReceipt = req.ImmediateReceipt || transferType != "ISSUE_TO_TEAM";
        var initialStatus = immediateReceipt ? "RECEIVED" : "PENDING_RECEIPT";
        var receivedByName = immediateReceipt
            ? (TrimOrNull(req.ReceivedByName, 150) ?? (transferType == "RETURN_TO_WAREHOUSE" ? releasedByName : null))
            : null;
        var receivedBySig = immediateReceipt ? TrimOrNull(req.ReceivedBySignature, 700000) : null;
        DateTime? receivedAtUtc = immediateReceipt ? DateTime.UtcNow : null;

        long formId;
        try
        {
            formId = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                INSERT INTO dbo.InvTransferForms (
                    TransferUid, ReferenceNo, TransferType, Status,
                    FromLocationId, FromLocationName, ToLocationId, ToLocationName,
                    TeamId, TeamName, DestinationLabel, TransferDate,
                    ReleasedByUserId, ReleasedByName, ReleasedBySignature,
                    ReceivedByUserId, ReceivedByName, ReceivedBySignature, ReceivedAtUtc,
                    Remarks, CreatedBy
                )
                OUTPUT INSERTED.Id
                VALUES (
                    @TransferUid, @ReferenceNo, @TransferType, @Status,
                    @FromLocationId, @FromLocationName, @ToLocationId, @ToLocationName,
                    @TeamId, @TeamName, @DestinationLabel, @TransferDate,
                    @ReleasedByUserId, @ReleasedByName, @ReleasedBySignature,
                    @ReceivedByUserId, @ReceivedByName, @ReceivedBySignature, @ReceivedAtUtc,
                    @Remarks, @CreatedBy
                );
                """, new
            {
                TransferUid = transferUid,
                ReferenceNo = refNo,
                TransferType = transferType,
                Status = initialStatus,
                FromLocationId = fromLoc.Id,
                FromLocationName = fromLoc.Name,
                ToLocationId = toLoc?.Id,
                ToLocationName = toLoc?.Name,
                TeamId = teamId,
                TeamName = teamName,
                DestinationLabel = destinationLabel,
                TransferDate = transferDate,
                ReleasedByUserId = actor.UserId,
                ReleasedByName = releasedByName,
                ReleasedBySignature = TrimOrNull(req.ReleasedBySignature, 700000),
                ReceivedByUserId = immediateReceipt && transferType == "RETURN_TO_WAREHOUSE" ? actor.UserId : (int?)null,
                ReceivedByName = receivedByName,
                ReceivedBySignature = receivedBySig,
                ReceivedAtUtc = receivedAtUtc,
                Remarks = TrimOrNull(req.Remarks, 500),
                CreatedBy = actor.Email ?? actor.FullName ?? "admin"
            }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            throw new InventoryOperationException(409, "DUPLICATE_TRANSFER_REF", $"Transfer reference '{refNo}' already exists.");
        }

        var lineNo = 1;
        var totalSerials = 0;
        foreach (var line in req.Lines)
        {
            var item = await LoadItemMetaLockedAsync(conn, tx, line.ItemId, ct)
                ?? throw new InventoryOperationException(404, "ITEM_NOT_FOUND", $"Item #{line.ItemId} not found.");

            var serials = NormalizeSerialList(line.SerialNumbers);
            var uom = NormalizeUnit(line.Unit, item.ConsumeUnit);
            var actualIssuedQty = line.ActualIssuedQty ?? (line.RequestedQty > 0 ? line.RequestedQty : serials.Count);
            var requestedQty = line.RequestedQty > 0 ? line.RequestedQty : actualIssuedQty;
            var actualIssuedBase = ToBaseQuantity(actualIssuedQty, uom, item);

            if (serials.Count > 0 && actualIssuedBase != serials.Count)
            {
                throw new InventoryOperationException(400, "SERIAL_COUNT_MISMATCH",
                    $"Provided {serials.Count} serial numbers for {item.DisplayName}, expected {actualIssuedBase}.");
            }

            if (actualIssuedBase > 0)
            {
                var srcBal = await EnsureBalanceRowLockedAsync(conn, tx, fromLoc.Id, fromLoc.TeamId, item.Id, ct);
                if (transferType is "ISSUE_TO_TEAM" or "SITE_OUT" && srcBal.QtyOnHandBase < actualIssuedBase)
                {
                    throw new InventoryOperationException(409, "INSUFFICIENT_WAREHOUSE_STOCK",
                        $"Insufficient stock in {fromLoc.Name} for {item.DisplayName}: available {srcBal.QtyOnHandBase} {item.ConsumeUnit}, requested {actualIssuedBase} {item.ConsumeUnit}.");
                }

                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.InvStockBalances
                    SET QtyOnHandBase = QtyOnHandBase - @QtyBase, LastMovementAtUtc = SYSUTCDATETIME(), ModifiedAtUtc = SYSUTCDATETIME()
                    WHERE Id = @Id;
                    """, new { srcBal.Id, QtyBase = actualIssuedBase },
                    transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

                BalanceRow? dstBal = null;
                if (toLoc is not null)
                {
                    dstBal = await EnsureBalanceRowLockedAsync(conn, tx, toLoc.Id, toLoc.TeamId, item.Id, ct);
                    await conn.ExecuteAsync(new CommandDefinition("""
                        UPDATE dbo.InvStockBalances
                        SET QtyOnHandBase = QtyOnHandBase + @QtyBase,
                            TotalStockInBase = TotalStockInBase + CASE WHEN @IsTeamIssue = 1 THEN @QtyBase ELSE 0 END,
                            TeamId = COALESCE(TeamId, @TeamId),
                            LastMovementAtUtc = SYSUTCDATETIME(),
                            ModifiedAtUtc = SYSUTCDATETIME()
                        WHERE Id = @Id;
                        """, new
                    {
                        dstBal.Id,
                        QtyBase = actualIssuedBase,
                        IsTeamIssue = transferType == "ISSUE_TO_TEAM" ? 1 : 0,
                        TeamId = toLoc.TeamId
                    }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
                }

                var moveRemarks = BuildTransferMoveRemarks(line.Remarks, req.Remarks, destinationLabel, serials);
                if (serials.Count > 0)
                {
                    var runningFrom = srcBal.QtyOnHandBase;
                    var runningTo = dstBal?.QtyOnHandBase ?? 0m;
                    foreach (var sn in serials)
                    {
                        if (transferType == "ISSUE_TO_TEAM")
                        {
                            await IssueSerialToTeamTxAsync(conn, tx, item.Id, sn, fromLoc.Id, toLoc!.Id, teamId!.Value, actor, ct);
                        }
                        else if (transferType == "RETURN_TO_WAREHOUSE")
                        {
                            await ReturnSerialToWarehouseTxAsync(conn, tx, item.Id, sn, toLoc!.Id, actor, ct);
                        }
                        runningFrom -= 1m;
                        runningTo += 1m;
                        await InsertMovementTxAsync(
                            conn, tx, transferType, item.Id, fromLoc.Id, toLoc?.Id,
                            1m, 1m, "PCS", "MTF", refNo, null, sn,
                            hasVariance: runningFrom < 0 && transferType == "RETURN_TO_WAREHOUSE",
                            varianceReason: runningFrom < 0 && transferType == "RETURN_TO_WAREHOUSE" ? "Negative team van balance after return" : null,
                            remarks: moveRemarks, actor, ct,
                            balanceAfterFromBase: runningFrom,
                            balanceAfterToBase: toLoc is not null ? runningTo : null);
                        totalSerials++;
                    }
                }
                else
                {
                    var afterFrom = srcBal.QtyOnHandBase - actualIssuedBase;
                    var afterTo = dstBal is not null ? dstBal.QtyOnHandBase + actualIssuedBase : (decimal?)null;
                    await InsertMovementTxAsync(
                        conn, tx, transferType, item.Id, fromLoc.Id, toLoc?.Id,
                        actualIssuedBase, actualIssuedQty, uom, "MTF", refNo, null, null,
                        hasVariance: afterFrom < 0 && transferType == "RETURN_TO_WAREHOUSE",
                        varianceReason: afterFrom < 0 && transferType == "RETURN_TO_WAREHOUSE" ? "Negative team van balance after return" : null,
                        remarks: moveRemarks, actor, ct,
                        balanceAfterFromBase: afterFrom,
                        balanceAfterToBase: afterTo);
                }
            }

            var serialsJson = serials.Count > 0 ? System.Text.Json.JsonSerializer.Serialize(serials) : null;
            await conn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO dbo.InvTransferFormItems (
                    TransferFormId, TransferUid, TeamId, [LineNo],
                    ItemId, ItemSkuCode, ItemDisplayName, Uom,
                    RequestedQty, ActualIssuedQty, ActualIssuedBase, SerialNumbersJson, Remarks
                )
                VALUES (
                    @TransferFormId, @TransferUid, @TeamId, @LineNo,
                    @ItemId, @ItemSkuCode, @ItemDisplayName, @Uom,
                    @RequestedQty, @ActualIssuedQty, @ActualIssuedBase, @SerialNumbersJson, @Remarks
                );
                """, new
            {
                TransferFormId = formId,
                TransferUid = transferUid,
                TeamId = teamId,
                LineNo = lineNo,
                ItemId = item.Id,
                ItemSkuCode = item.SkuCode,
                ItemDisplayName = item.DisplayName,
                Uom = uom,
                RequestedQty = requestedQty,
                ActualIssuedQty = actualIssuedQty,
                ActualIssuedBase = actualIssuedBase,
                SerialNumbersJson = serialsJson,
                Remarks = TrimOrNull(line.Remarks, 300)
            }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

            lineNo++;
        }

        await tx.CommitAsync(ct);
        await EvictCachesAsync(evictJobOrders: false, evictServiceOrders: false, ct);
        await WriteAuditAsync("InvTransferForms", refNo, destinationLabel, transferType, actor, new { formId, refNo, transferType, lines = req.Lines.Count, totalSerials }, ct);

        return (await GetTransferFormAsync(transferUid, ct))!;
    }

    public async Task<InvTransferFormDto> AcknowledgeTransferFormAsync(
        string idOrUid,
        AcknowledgeTransferFormRequest req,
        InventoryActorContext actor,
        CancellationToken ct)
    {
        var clean = idOrUid?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(clean))
        {
            throw new InventoryOperationException(400, "INVALID_TRANSFER_ID", "Transfer ID or UID is required.");
        }

        await using var conn = _db.CreateWriteConnection();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        var numericId = long.TryParse(clean, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : (long?)null;

        var existing = await conn.QueryFirstOrDefaultAsync<(long Id, string TransferUid, string ReferenceNo, string Status, int? TeamId)>(new CommandDefinition("""
            SELECT TOP 1 Id, TransferUid, ReferenceNo, Status, TeamId
            FROM dbo.InvTransferForms WITH (UPDLOCK, HOLDLOCK)
            WHERE (@NumId IS NOT NULL AND Id = @NumId)
               OR TransferUid = @Key
               OR UPPER(ReferenceNo) = UPPER(@Key);
            """, new { NumId = numericId, Key = clean }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        if (existing == default)
        {
            throw new InventoryOperationException(404, "TRANSFER_NOT_FOUND", $"Transfer form '{clean}' not found.");
        }

        if (existing.Status == "CANCELLED")
        {
            throw new InventoryOperationException(409, "TRANSFER_CANCELLED", $"Transfer form {existing.ReferenceNo} has been cancelled and cannot be signed.");
        }

        if (existing.Status == "RECEIVED")
        {
            await tx.CommitAsync(ct);
            return (await GetTransferFormAsync(existing.TransferUid, ct))!;
        }

        var receivedByName = TrimOrNull(req.ReceivedByName, 150) ?? actor.FullName ?? actor.Email ?? "Technician";
        var receivedByUserId = req.ReceivedByUserId ?? actor.UserId;
        var signature = TrimOrNull(req.ReceivedBySignature, 700000);
        var remarks = TrimOrNull(req.Remarks, 500);

        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE dbo.InvTransferForms
            SET Status = 'RECEIVED',
                ReceivedByUserId = COALESCE(@ReceivedByUserId, ReceivedByUserId),
                ReceivedByName = @ReceivedByName,
                ReceivedBySignature = COALESCE(@ReceivedBySignature, ReceivedBySignature),
                ReceivedAtUtc = SYSUTCDATETIME(),
                ReceiptRemarks = COALESCE(@ReceiptRemarks, ReceiptRemarks),
                ModifiedAtUtc = SYSUTCDATETIME()
            WHERE Id = @Id;
            """, new
        {
            existing.Id,
            ReceivedByUserId = receivedByUserId,
            ReceivedByName = receivedByName,
            ReceivedBySignature = signature,
            ReceiptRemarks = remarks
        }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        await tx.CommitAsync(ct);
        await EvictCachesAsync(evictJobOrders: false, evictServiceOrders: false, ct);
        await WriteAuditAsync("InvTransferForms", existing.ReferenceNo, existing.TransferUid, "ACKNOWLEDGE", actor, new { receivedByName, hasSignature = !string.IsNullOrWhiteSpace(signature) }, ct);

        return (await GetTransferFormAsync(existing.TransferUid, ct))!;
    }

    public async Task<InvTransferFormDto> CancelTransferFormAsync(
        long id,
        CancelTransferFormRequest? req,
        InventoryActorContext actor,
        CancellationToken ct)
    {
        await using var conn = _db.CreateWriteConnection();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        var form = await conn.QueryFirstOrDefaultAsync<(
            long Id, string TransferUid, string ReferenceNo, string TransferType, string Status,
            int FromLocationId, int? ToLocationId, int? TeamId)>(new CommandDefinition("""
            SELECT Id, TransferUid, ReferenceNo, TransferType, Status, FromLocationId, ToLocationId, TeamId
            FROM dbo.InvTransferForms WITH (UPDLOCK, HOLDLOCK)
            WHERE Id = @Id;
            """, new { Id = id }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        if (form == default)
        {
            throw new InventoryOperationException(404, "TRANSFER_NOT_FOUND", $"Transfer form #{id} not found.");
        }

        if (form.Status == "CANCELLED")
        {
            throw new InventoryOperationException(409, "ALREADY_CANCELLED", $"Transfer form {form.ReferenceNo} is already cancelled.");
        }

        var lines = (await conn.QueryAsync<(int ItemId, string Uom, decimal ActualIssuedQty, decimal ActualIssuedBase, string? SerialNumbersJson)>(new CommandDefinition("""
            SELECT ItemId, Uom, ActualIssuedQty, ActualIssuedBase, SerialNumbersJson
            FROM dbo.InvTransferFormItems WITH (UPDLOCK, HOLDLOCK)
            WHERE TransferFormId = @FormId AND ActualIssuedBase > 0
            ORDER BY [LineNo] ASC, Id ASC;
            """, new { FormId = id }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

        var reason = TrimOrNull(req?.Reason, 500) ?? $"Cancelled {form.ReferenceNo}";

        foreach (var line in lines)
        {
            var serials = ParseSerialJson(line.SerialNumbersJson);
            if (form.TransferType == "ISSUE_TO_TEAM")
            {
                var vanBal = await EnsureBalanceRowLockedAsync(conn, tx, form.ToLocationId!.Value, form.TeamId, line.ItemId, ct);
                var whBal = await EnsureBalanceRowLockedAsync(conn, tx, form.FromLocationId, null, line.ItemId, ct);
                var newVan = vanBal.QtyOnHandBase - line.ActualIssuedBase;
                var newWh = whBal.QtyOnHandBase + line.ActualIssuedBase;

                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.InvStockBalances SET QtyOnHandBase = @NewVan, LastMovementAtUtc = SYSUTCDATETIME(), ModifiedAtUtc = SYSUTCDATETIME() WHERE Id = @VanId;
                    UPDATE dbo.InvStockBalances SET QtyOnHandBase = @NewWh, LastMovementAtUtc = SYSUTCDATETIME(), ModifiedAtUtc = SYSUTCDATETIME() WHERE Id = @WhId;
                    """, new { VanId = vanBal.Id, NewVan = newVan, WhId = whBal.Id, NewWh = newWh },
                    transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

                if (serials.Count > 0)
                {
                    var rVan = vanBal.QtyOnHandBase;
                    var rWh = whBal.QtyOnHandBase;
                    foreach (var sn in serials)
                    {
                        await RevertCancelledIssuedSerialTxAsync(conn, tx, sn, form.ReferenceNo, form.FromLocationId, actor, ct);
                        rVan -= 1m;
                        rWh += 1m;
                        await InsertMovementTxAsync(
                            conn, tx, "TRANSFER_REVERSAL", line.ItemId, form.ToLocationId, form.FromLocationId,
                            1m, 1m, "PCS", "MTF_CANCEL", form.ReferenceNo, null, sn,
                            hasVariance: rVan < 0, varianceReason: rVan < 0 ? "Negative van balance after MTF cancellation" : null,
                            remarks: reason, actor, ct,
                            balanceAfterFromBase: rVan, balanceAfterToBase: rWh);
                    }
                }
                else
                {
                    await InsertMovementTxAsync(
                        conn, tx, "TRANSFER_REVERSAL", line.ItemId, form.ToLocationId, form.FromLocationId,
                        line.ActualIssuedBase, line.ActualIssuedQty, line.Uom, "MTF_CANCEL", form.ReferenceNo, null, null,
                        hasVariance: newVan < 0, varianceReason: newVan < 0 ? "Negative van balance after MTF cancellation" : null,
                        remarks: reason, actor, ct,
                        balanceAfterFromBase: newVan, balanceAfterToBase: newWh);
                }
            }
            else if (form.TransferType == "SITE_OUT")
            {
                var whBal = await EnsureBalanceRowLockedAsync(conn, tx, form.FromLocationId, null, line.ItemId, ct);
                var newWh = whBal.QtyOnHandBase + line.ActualIssuedBase;
                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.InvStockBalances SET QtyOnHandBase = @NewWh, LastMovementAtUtc = SYSUTCDATETIME(), ModifiedAtUtc = SYSUTCDATETIME() WHERE Id = @WhId;
                    """, new { WhId = whBal.Id, NewWh = newWh },
                    transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

                await InsertMovementTxAsync(
                    conn, tx, "TRANSFER_REVERSAL", line.ItemId, null, form.FromLocationId,
                    line.ActualIssuedBase, line.ActualIssuedQty, line.Uom, "MTF_CANCEL", form.ReferenceNo, null, null,
                    hasVariance: false, varianceReason: null, remarks: reason, actor, ct,
                    balanceAfterFromBase: null, balanceAfterToBase: newWh);
            }
            else // RETURN_TO_WAREHOUSE reversal
            {
                var whBal = await EnsureBalanceRowLockedAsync(conn, tx, form.ToLocationId!.Value, null, line.ItemId, ct);
                var vanBal = await EnsureBalanceRowLockedAsync(conn, tx, form.FromLocationId, form.TeamId, line.ItemId, ct);
                var newWh = whBal.QtyOnHandBase - line.ActualIssuedBase;
                var newVan = vanBal.QtyOnHandBase + line.ActualIssuedBase;

                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.InvStockBalances SET QtyOnHandBase = @NewWh, LastMovementAtUtc = SYSUTCDATETIME(), ModifiedAtUtc = SYSUTCDATETIME() WHERE Id = @WhId;
                    UPDATE dbo.InvStockBalances SET QtyOnHandBase = @NewVan, LastMovementAtUtc = SYSUTCDATETIME(), ModifiedAtUtc = SYSUTCDATETIME() WHERE Id = @VanId;
                    """, new { WhId = whBal.Id, NewWh = newWh, VanId = vanBal.Id, NewVan = newVan },
                    transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

                if (serials.Count > 0 && form.TeamId.HasValue)
                {
                    var rWh = whBal.QtyOnHandBase;
                    var rVan = vanBal.QtyOnHandBase;
                    foreach (var sn in serials)
                    {
                        await IssueSerialToTeamTxAsync(conn, tx, line.ItemId, sn, form.ToLocationId.Value, form.FromLocationId, form.TeamId.Value, actor, ct);
                        rWh -= 1m;
                        rVan += 1m;
                        await InsertMovementTxAsync(
                            conn, tx, "TRANSFER_REVERSAL", line.ItemId, form.ToLocationId, form.FromLocationId,
                            1m, 1m, "PCS", "MTF_CANCEL", form.ReferenceNo, null, sn,
                            hasVariance: newWh < 0, varianceReason: newWh < 0 ? "Negative warehouse balance after return reversal" : null,
                            remarks: reason, actor, ct,
                            balanceAfterFromBase: rWh, balanceAfterToBase: rVan);
                    }
                }
                else
                {
                    await InsertMovementTxAsync(
                        conn, tx, "TRANSFER_REVERSAL", line.ItemId, form.ToLocationId, form.FromLocationId,
                        line.ActualIssuedBase, line.ActualIssuedQty, line.Uom, "MTF_CANCEL", form.ReferenceNo, null, null,
                        hasVariance: newWh < 0, varianceReason: newWh < 0 ? "Negative warehouse balance after return reversal" : null,
                        remarks: reason, actor, ct,
                        balanceAfterFromBase: newWh, balanceAfterToBase: newVan);
                }
            }
        }

        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE dbo.InvTransferForms
            SET Status = 'CANCELLED',
                CancelledAtUtc = SYSUTCDATETIME(),
                CancelledBy = @Actor,
                CancelReason = @Reason,
                ModifiedAtUtc = SYSUTCDATETIME()
            WHERE Id = @Id;
            """, new { Id = id, Actor = actor.Email ?? actor.FullName ?? "admin", Reason = reason },
            transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        await tx.CommitAsync(ct);
        await EvictCachesAsync(evictJobOrders: false, evictServiceOrders: false, ct);
        await WriteAuditAsync("InvTransferForms", form.ReferenceNo, form.TransferUid, "CANCEL", actor, new { reason }, ct);

        return (await GetTransferFormAsync(form.TransferUid, ct))!;
    }

    // -------------------------------------------------------------------------
    // Serialized Units & Pullout Inspection
    // -------------------------------------------------------------------------

    public async Task<IReadOnlyList<InvSerializedUnitDto>> ListSerializedUnitsAsync(
        int? itemId,
        string? status,
        int? teamId,
        string? search,
        int? limit,
        CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        return await ListSerializedUnitsCoreAsync(conn, itemId, status, teamId, search, limit, ct);
    }

    public async Task<InvSerializedTimelineDto?> LookupSerialTimelineAsync(string serialNumber, CancellationToken ct)
    {
        var sn = serialNumber?.Trim();
        if (string.IsNullOrWhiteSpace(sn))
        {
            return null;
        }

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        const string unitSql = """
            SELECT
                u.Id, u.ItemId, i.SkuCode, i.DisplayName AS ItemDisplayName,
                u.SerialNumber, u.MacAddress, u.Status, u.CurrentLocationId,
                l.Name AS CurrentLocationName, u.CurrentTeamId, t.Name AS CurrentTeamName,
                u.AccountNo, u.LastOrderType, u.LastOrderId, u.SupplierId,
                sup.Name AS SupplierName, u.DeliveryReference,
                u.ReceivedAtUtc, u.IssuedAtUtc, u.InstalledAtUtc, u.PulledOutAtUtc,
                u.Notes, u.ModifiedBy, u.ModifiedAtUtc
            FROM dbo.InvSerializedUnits u
            INNER JOIN dbo.InvItems i ON u.ItemId = i.Id
            LEFT JOIN dbo.InvLocations l ON u.CurrentLocationId = l.Id
            LEFT JOIN dbo.Teams t ON u.CurrentTeamId = t.Id
            LEFT JOIN dbo.InvSuppliers sup ON u.SupplierId = sup.Id
            WHERE UPPER(u.SerialNumber) = UPPER(@SerialNumber);
            """;

        var unit = await conn.QueryFirstOrDefaultAsync<InvSerializedUnitDto>(
            new CommandDefinition(unitSql, new { SerialNumber = sn }, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        if (unit is null)
        {
            return null;
        }

        var movements = (await conn.QueryAsync<InvStockMovementDto>(new CommandDefinition("""
            SELECT
                m.Id, m.MovementUid, m.MovementType, m.ItemId, i.SkuCode, i.DisplayName AS ItemDisplayName, i.ConsumeUnit,
                m.FromLocationId, fl.Name AS FromLocationName, m.ToLocationId, tl.Name AS ToLocationName,
                m.QuantityBase, m.QuantityInput, m.InputUnit, m.ReferenceType, m.ReferenceId,
                m.SupplierId, sup.Name AS SupplierName, m.SerialNumber, m.HasVariance, m.VarianceReason,
                m.Remarks, m.ActorUserId, m.ActorEmail, m.[Source], m.OccurredAtUtc,
                m.BalanceAfterFromBase, m.BalanceAfterToBase,
                CASE WHEN m.FromLocationId IS NULL AND m.ToLocationId IS NOT NULL THEN m.QuantityBase
                     WHEN m.MovementType IN ('RETURN_TO_WAREHOUSE', 'TRANSFER_REVERSAL') THEN m.QuantityBase
                     ELSE 0 END AS InQtyBase,
                CASE WHEN m.FromLocationId IS NOT NULL AND m.ToLocationId IS NULL THEN m.QuantityBase
                     WHEN m.MovementType IN ('ISSUE_TO_TEAM', 'DEFECTIVE_WRITE_OFF') THEN m.QuantityBase
                     ELSE 0 END AS OutQtyBase,
                CASE WHEN m.FromLocationId IS NOT NULL AND m.ToLocationId IS NULL THEN m.BalanceAfterFromBase
                     WHEN m.FromLocationId IS NULL AND m.ToLocationId IS NOT NULL THEN m.BalanceAfterToBase
                     WHEN m.MovementType IN ('ISSUE_TO_TEAM', 'DEFECTIVE_WRITE_OFF') THEN m.BalanceAfterFromBase
                     ELSE m.BalanceAfterToBase END AS RunningBalanceBase,
                tf.Id AS TransferFormId
            FROM dbo.InvStockMovements m
            INNER JOIN dbo.InvItems i ON m.ItemId = i.Id
            LEFT JOIN dbo.InvLocations fl ON m.FromLocationId = fl.Id
            LEFT JOIN dbo.InvLocations tl ON m.ToLocationId = tl.Id
            LEFT JOIN dbo.InvSuppliers sup ON m.SupplierId = sup.Id
            LEFT JOIN dbo.InvTransferForms tf ON m.ReferenceType IN ('MTF', 'MTF_CANCEL') AND m.ReferenceId = tf.ReferenceNo
            WHERE UPPER(m.SerialNumber) = UPPER(@SerialNumber)
            ORDER BY m.OccurredAtUtc DESC, m.Id DESC;
            """, new { SerialNumber = sn }, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

        var defectives = (await conn.QueryAsync<InvDefectiveLogDto>(new CommandDefinition("""
            SELECT
                d.Id, d.ItemId, i.SkuCode, i.DisplayName AS ItemDisplayName, i.ConsumeUnit,
                d.SerializedUnitId, d.SerialNumber, d.QuantityBase, d.SourceType, d.SourceOrderType, d.SourceOrderId,
                d.ReportedByUserId, d.ReportedByEmail, d.Reason, d.Disposition, d.RmaReference,
                d.PhotoUrl, d.ResolutionNotes, d.CreatedAtUtc, d.ResolvedAtUtc, d.ResolvedByEmail
            FROM dbo.InvDefectiveLogs d
            INNER JOIN dbo.InvItems i ON d.ItemId = i.Id
            WHERE d.SerializedUnitId = @UnitId OR UPPER(d.SerialNumber) = UPPER(@SerialNumber)
            ORDER BY d.CreatedAtUtc DESC;
            """, new { UnitId = unit.Id, SerialNumber = sn }, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

        var usages = (await conn.QueryAsync<InvOrderMaterialDto>(new CommandDefinition("""
            SELECT
                om.Id, om.UsageUid, om.EntityType, om.EntityId,
                CASE WHEN om.EntityType = 'JOB_ORDER' THEN COALESCE(jo.AccountNo, jo.ApplicationId, CAST(om.EntityId AS NVARCHAR(20)))
                     ELSE COALESCE(so.accountNumber, CAST(om.EntityId AS NVARCHAR(20))) END AS OrderReference,
                CASE WHEN om.EntityType = 'JOB_ORDER' THEN NULLIF(LTRIM(RTRIM(CONCAT(COALESCE(jo.FirstName, N''), N' ', COALESCE(jo.LastName, N'')))), N'')
                     ELSE so.FullName END AS CustomerName,
                om.ItemId, i.SkuCode, i.DisplayName AS ItemDisplayName, i.TrackingMode, i.ConsumeUnit,
                om.LocationId, l.Name AS LocationName, om.TeamId, t.Name AS TeamName,
                om.QuantityBase, om.QuantityInput, om.InputUnit, om.PostedQuantityBase, om.SerialNumber,
                om.ActionType, om.Status, om.HasVariance, om.IsAnomaly, om.AnomalyReason, om.Remarks,
                om.RecordedByUserId, om.RecordedByEmail, om.LockedByEmail, om.LockedAtUtc,
                om.[Source], om.RecordedAtUtc, om.ModifiedAtUtc
            FROM dbo.InvOrderMaterials om
            INNER JOIN dbo.InvItems i ON om.ItemId = i.Id
            INNER JOIN dbo.InvLocations l ON om.LocationId = l.Id
            LEFT JOIN dbo.Teams t ON om.TeamId = t.Id
            LEFT JOIN dbo.JobOrder jo ON om.EntityType = 'JOB_ORDER' AND om.EntityId = jo.Id
            LEFT JOIN dbo.ServiceOrders so ON om.EntityType = 'SERVICE_ORDER' AND om.EntityId = so.id
            WHERE UPPER(om.SerialNumber) = UPPER(@SerialNumber)
            ORDER BY om.RecordedAtUtc DESC;
            """, new { SerialNumber = sn }, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

        return new InvSerializedTimelineDto
        {
            Unit = unit,
            Movements = movements,
            DefectiveLogs = defectives,
            OrderUsages = usages
        };
    }

    public async Task<IReadOnlyList<InvSerializedUnitDto>> RegisterSerializedUnitsAsync(
        RegisterSerializedUnitsRequest req,
        InventoryActorContext actor,
        CancellationToken ct)
    {
        var serials = NormalizeSerialList(req.SerialNumbers);
        if (serials.Count == 0)
        {
            throw new InventoryOperationException(400, "EMPTY_SERIALS", "At least one serial number is required.");
        }

        await using var conn = _db.CreateWriteConnection();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        var item = await LoadItemMetaLockedAsync(conn, tx, req.ItemId, ct)
            ?? throw new InventoryOperationException(404, "ITEM_NOT_FOUND", $"Item #{req.ItemId} not found.");

        var loc = req.LocationId.HasValue
            ? await LoadLocationAsync(conn, tx, req.LocationId.Value, ct)
            : (req.TeamId.HasValue
                ? await EnsureTeamVanLocationTxAsync(conn, tx, req.TeamId.Value, ct)
                : await LoadLocationByCodeAsync(conn, tx, "MAIN_WAREHOUSE", ct));

        if (loc is null)
        {
            throw new InventoryOperationException(404, "LOCATION_NOT_FOUND", "Target location not found.");
        }

        var status = loc.LocationType == "TEAM_VAN" ? "ISSUED_TO_TEAM" : "IN_WAREHOUSE";
        foreach (var sn in serials)
        {
            await RegisterOrReceiveSerialInTxAsync(conn, tx, item.Id, sn, loc.Id, loc.TeamId, req.SupplierId, req.DeliveryReference, actor, ct, status);
        }

        await tx.CommitAsync(ct);
        await EvictCachesAsync(evictJobOrders: false, evictServiceOrders: false, ct);
        await WriteAuditAsync("InvSerializedUnits", item.SkuCode, $"{serials.Count} SNs", "REGISTER_SERIALS", actor, new { itemId = item.Id, serials }, ct);

        return await ListSerializedUnitsCoreAsync(conn, item.Id, null, null, null, 200, ct);
    }

    public async Task<InvSerializedUnitDto> InspectPulloutAsync(
        long unitId,
        InspectPulloutRequest req,
        InventoryActorContext actor,
        CancellationToken ct)
    {
        var outcome = req.Outcome?.Trim().ToUpperInvariant() ?? "RESTOCK_GOOD";
        if (outcome is not ("RESTOCK_GOOD" or "MARK_DEFECTIVE"))
        {
            throw new InventoryOperationException(400, "INVALID_OUTCOME", "Outcome must be RESTOCK_GOOD or MARK_DEFECTIVE.");
        }

        await using var conn = _db.CreateWriteConnection();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        var unit = await conn.QueryFirstOrDefaultAsync<InvSerializedUnitDto>(new CommandDefinition("""
            SELECT u.Id, u.ItemId, i.SkuCode, i.DisplayName AS ItemDisplayName, u.SerialNumber, u.Status,
                   u.CurrentLocationId, u.CurrentTeamId, u.LastOrderType, u.LastOrderId
            FROM dbo.InvSerializedUnits u WITH (UPDLOCK, HOLDLOCK)
            INNER JOIN dbo.InvItems i ON u.ItemId = i.Id
            WHERE u.Id = @Id;
            """, new { Id = unitId }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))
            ?? throw new InventoryOperationException(404, "SERIAL_NOT_FOUND", $"Serialized unit #{unitId} not found.");

        if (unit.Status != "PULLED_OUT_IN_TRANSIT" && unit.Status != "INSTALLED")
        {
            throw new InventoryOperationException(409, "INVALID_STATE", $"Serialized unit {unit.SerialNumber} is currently '{unit.Status}', not pending pullout inspection.");
        }

        if (outcome == "RESTOCK_GOOD")
        {
            var wh = await LoadLocationByCodeAsync(conn, tx, "MAIN_WAREHOUSE", ct)
                ?? throw new InventoryOperationException(500, "MISSING_WAREHOUSE", "MAIN_WAREHOUSE location missing.");

            var bal = await EnsureBalanceRowLockedAsync(conn, tx, wh.Id, null, unit.ItemId, ct);
            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.InvStockBalances
                SET QtyOnHandBase = QtyOnHandBase + 1, LastMovementAtUtc = SYSUTCDATETIME(), ModifiedAtUtc = SYSUTCDATETIME()
                WHERE Id = @Id;
                """, new { bal.Id }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.InvSerializedUnits
                SET Status = 'IN_WAREHOUSE', CurrentLocationId = @WhId, CurrentTeamId = NULL,
                    Notes = COALESCE(@Notes, Notes), ModifiedBy = @Actor, ModifiedAtUtc = SYSUTCDATETIME()
                WHERE Id = @Id;
                """, new { Id = unitId, WhId = wh.Id, Notes = TrimOrNull(req.Notes, 500), Actor = actor.Email ?? "admin" },
                transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

            await InsertMovementTxAsync(
                conn, tx, "RETURN_TO_WAREHOUSE", unit.ItemId, unit.CurrentLocationId, wh.Id,
                1m, 1m, "PCS", "PULLOUT_INSPECT", unit.LastOrderId?.ToString(CultureInfo.InvariantCulture) ?? unit.SerialNumber,
                null, unit.SerialNumber, false, null, req.Notes ?? "Pullout inspected GOOD -> restocked to Main Warehouse", actor, ct,
                balanceAfterFromBase: null, balanceAfterToBase: bal.QtyOnHandBase + 1m);
        }
        else
        {
            var quarantine = await LoadLocationByCodeAsync(conn, tx, "DEFECTIVE_QUARANTINE", ct)
                ?? throw new InventoryOperationException(500, "MISSING_QUARANTINE", "DEFECTIVE_QUARANTINE location missing.");

            var disposition = NormalizeAllowed(req.Disposition, AllowedDefectiveDispositions, "QUARANTINE", "Disposition");
            var newUnitStatus = disposition == "SENT_RMA" ? "RMA" : "DEFECTIVE";

            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.InvSerializedUnits
                SET Status = @Status, CurrentLocationId = @QId, CurrentTeamId = NULL,
                    Notes = COALESCE(@Notes, Notes), ModifiedBy = @Actor, ModifiedAtUtc = SYSUTCDATETIME()
                WHERE Id = @Id;
                """, new { Id = unitId, Status = newUnitStatus, QId = quarantine.Id, Notes = TrimOrNull(req.Notes ?? req.Reason, 500), Actor = actor.Email ?? "admin" },
                transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

            var defBal = await EnsureBalanceRowLockedAsync(conn, tx, quarantine.Id, null, unit.ItemId, ct);
            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.InvStockBalances
                SET QtyOnHandBase = QtyOnHandBase + 1, LastMovementAtUtc = SYSUTCDATETIME(), ModifiedAtUtc = SYSUTCDATETIME()
                WHERE Id = @Id;
                """, new { defBal.Id }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

            await conn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO dbo.InvDefectiveLogs (
                    ItemId, SerializedUnitId, SerialNumber, QuantityBase, SourceType, SourceOrderType, SourceOrderId,
                    ReportedByUserId, ReportedByEmail, Reason, Disposition, RmaReference, ResolutionNotes
                )
                VALUES (
                    @ItemId, @UnitId, @SerialNumber, 1, 'SERVICE_ORDER_PULLOUT', @OrderType, @OrderId,
                    @ActorId, @ActorEmail, @Reason, @Disposition, @RmaReference, @Notes
                );
                """, new
            {
                unit.ItemId,
                UnitId = unit.Id,
                unit.SerialNumber,
                OrderType = unit.LastOrderType,
                OrderId = unit.LastOrderId,
                ActorId = actor.UserId,
                ActorEmail = actor.Email ?? actor.FullName,
                Reason = TrimOrNull(req.Reason, 500) ?? "Pullout modem failed inspection",
                Disposition = disposition,
                RmaReference = TrimOrNull(req.RmaReference, 100),
                Notes = TrimOrNull(req.Notes, 500)
            }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

            await InsertMovementTxAsync(
                conn, tx, "DEFECTIVE_WRITE_OFF", unit.ItemId, unit.CurrentLocationId, quarantine.Id,
                1m, 1m, "PCS", "PULLOUT_INSPECT", unit.LastOrderId?.ToString(CultureInfo.InvariantCulture) ?? unit.SerialNumber,
                null, unit.SerialNumber, false, null, req.Reason ?? "Pullout marked defective", actor, ct,
                balanceAfterFromBase: null, balanceAfterToBase: defBal.QtyOnHandBase + 1m);
        }

        await tx.CommitAsync(ct);
        await EvictCachesAsync(evictJobOrders: false, evictServiceOrders: false, ct);
        await WriteAuditAsync("InvSerializedUnits", unit.Id.ToString(CultureInfo.InvariantCulture), unit.SerialNumber, outcome, actor, new { outcome, req.Reason }, ct);

        return (await ListSerializedUnitsCoreAsync(conn, null, null, null, unit.SerialNumber, 10, ct)).First(u => u.Id == unitId);
    }

    // -------------------------------------------------------------------------
    // Borrowed Tools & Defective Logs
    // -------------------------------------------------------------------------

    public async Task<IReadOnlyList<InvBorrowedLogDto>> ListBorrowedLogsAsync(
        int? itemId,
        string? status,
        int? teamId,
        bool overdueOnly,
        int? limit,
        CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        return await ListBorrowedLogsCoreAsync(conn, itemId, status, teamId, overdueOnly, limit, ct);
    }

    public async Task<InvBorrowedLogDto> CheckoutBorrowedToolAsync(CheckoutBorrowedRequest req, InventoryActorContext actor, CancellationToken ct)
    {
        if (req.Quantity <= 0)
        {
            throw new InventoryOperationException(400, "INVALID_QTY", "Quantity must be greater than zero.");
        }
        if (!req.BorrowerTeamId.HasValue && !req.BorrowerUserId.HasValue)
        {
            throw new InventoryOperationException(400, "BORROWER_REQUIRED", "Specify BorrowerTeamId or BorrowerUserId.");
        }

        await using var conn = _db.CreateWriteConnection();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        var item = await LoadItemMetaLockedAsync(conn, tx, req.ItemId, ct)
            ?? throw new InventoryOperationException(404, "ITEM_NOT_FOUND", $"Item #{req.ItemId} not found.");
        var wh = await LoadLocationByCodeAsync(conn, tx, "MAIN_WAREHOUSE", ct)
            ?? throw new InventoryOperationException(500, "MISSING_WAREHOUSE", "MAIN_WAREHOUSE location missing.");

        var bal = await EnsureBalanceRowLockedAsync(conn, tx, wh.Id, null, item.Id, ct);
        if (bal.QtyOnHandBase < req.Quantity)
        {
            throw new InventoryOperationException(409, "INSUFFICIENT_TOOL_STOCK",
                $"Only {bal.QtyOnHandBase} {item.ConsumeUnit} available in Main Warehouse for {item.DisplayName}.");
        }

        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE dbo.InvStockBalances
            SET QtyOnHandBase = QtyOnHandBase - @Qty, QtyReservedBase = QtyReservedBase + @Qty,
                LastMovementAtUtc = SYSUTCDATETIME(), ModifiedAtUtc = SYSUTCDATETIME()
            WHERE Id = @Id;
            """, new { bal.Id, Qty = req.Quantity }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        var borrowedId = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
            INSERT INTO dbo.InvBorrowedLogs (
                ItemId, AssetTagOrSerial, Quantity, ReturnedQuantity, BorrowerTeamId, BorrowerUserId,
                IssuedByUserId, IssuedByEmail, ExpectedReturnDate, Status, Remarks
            )
            OUTPUT INSERTED.Id
            VALUES (
                @ItemId, @AssetTag, @Quantity, 0, @TeamId, @UserId,
                @IssuedByUserId, @IssuedByEmail, @ExpectedReturnDate, 'BORROWED', @Remarks
            );
            """, new
        {
            item.Id,
            ItemId = item.Id,
            AssetTag = TrimOrNull(req.AssetTagOrSerial, 128),
            req.Quantity,
            TeamId = req.BorrowerTeamId,
            UserId = req.BorrowerUserId,
            IssuedByUserId = actor.UserId,
            IssuedByEmail = actor.Email ?? actor.FullName,
            ExpectedReturnDate = req.ExpectedReturnDate?.Date,
            Remarks = TrimOrNull(req.Remarks, 500)
        }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        await tx.CommitAsync(ct);
        await EvictCachesAsync(evictJobOrders: false, evictServiceOrders: false, ct);
        await WriteAuditAsync("InvBorrowedLogs", borrowedId.ToString(CultureInfo.InvariantCulture), item.SkuCode, "CHECKOUT", actor, new { item.Id, req.Quantity, req.BorrowerTeamId, req.BorrowerUserId }, ct);

        return (await ListBorrowedLogsCoreAsync(conn, null, null, null, false, 100, ct)).First(b => b.Id == borrowedId);
    }

    public async Task<InvBorrowedLogDto> ReturnBorrowedToolAsync(long borrowedId, ReturnBorrowedRequest req, InventoryActorContext actor, CancellationToken ct)
    {
        var condition = NormalizeAllowed(req.ReturnedCondition, AllowedReturnConditions, "GOOD", "ReturnedCondition");

        await using var conn = _db.CreateWriteConnection();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        var row = await conn.QueryFirstOrDefaultAsync<InvBorrowedLogDto>(new CommandDefinition("""
            SELECT Id, ItemId, AssetTagOrSerial, Quantity, ReturnedQuantity, BorrowerTeamId, BorrowerUserId, Status
            FROM dbo.InvBorrowedLogs WITH (UPDLOCK, HOLDLOCK)
            WHERE Id = @Id;
            """, new { Id = borrowedId }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))
            ?? throw new InventoryOperationException(404, "BORROWED_NOT_FOUND", $"Borrowed log #{borrowedId} not found.");

        var remaining = row.Quantity - row.ReturnedQuantity;
        if (remaining <= 0)
        {
            throw new InventoryOperationException(409, "ALREADY_RETURNED", "Borrowed log is already fully returned.");
        }

        var returnQty = req.ReturnedQuantity ?? remaining;
        if (returnQty <= 0 || returnQty > remaining)
        {
            throw new InventoryOperationException(400, "INVALID_RETURN_QTY", $"Return quantity must be between 1 and {remaining}.");
        }

        var wh = await LoadLocationByCodeAsync(conn, tx, "MAIN_WAREHOUSE", ct)
            ?? throw new InventoryOperationException(500, "MISSING_WAREHOUSE", "MAIN_WAREHOUSE missing.");
        var whBal = await EnsureBalanceRowLockedAsync(conn, tx, wh.Id, null, row.ItemId, ct);

        var newReturnedTotal = row.ReturnedQuantity + returnQty;
        var newStatus = condition == "LOST" && newReturnedTotal >= row.Quantity
            ? "LOST"
            : (newReturnedTotal >= row.Quantity ? "RETURNED" : "PARTIAL_RETURN");

        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE dbo.InvBorrowedLogs
            SET ReturnedQuantity = @NewReturnedTotal,
                ReturnedAtUtc = CASE WHEN @NewReturnedTotal >= Quantity THEN SYSUTCDATETIME() ELSE ReturnedAtUtc END,
                ReturnedCondition = @Condition,
                Status = @Status,
                Remarks = COALESCE(@Remarks, Remarks),
                ModifiedAtUtc = SYSUTCDATETIME()
            WHERE Id = @Id;
            """, new
        {
            Id = borrowedId,
            NewReturnedTotal = newReturnedTotal,
            Condition = condition,
            Status = newStatus,
            Remarks = TrimOrNull(req.Remarks, 500)
        }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        if (condition == "GOOD")
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.InvStockBalances
                SET QtyOnHandBase = QtyOnHandBase + @Qty,
                    QtyReservedBase = CASE WHEN QtyReservedBase >= @Qty THEN QtyReservedBase - @Qty ELSE 0 END,
                    LastMovementAtUtc = SYSUTCDATETIME(),
                    ModifiedAtUtc = SYSUTCDATETIME()
                WHERE Id = @Id;
                """, new { whBal.Id, Qty = returnQty }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
        }
        else
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.InvStockBalances
                SET QtyReservedBase = CASE WHEN QtyReservedBase >= @Qty THEN QtyReservedBase - @Qty ELSE 0 END,
                    LastMovementAtUtc = SYSUTCDATETIME(),
                    ModifiedAtUtc = SYSUTCDATETIME()
                WHERE Id = @Id;
                """, new { whBal.Id, Qty = returnQty }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

            var quarantine = await LoadLocationByCodeAsync(conn, tx, "DEFECTIVE_QUARANTINE", ct);
            if (condition == "DAMAGED" && quarantine is not null)
            {
                var qBal = await EnsureBalanceRowLockedAsync(conn, tx, quarantine.Id, null, row.ItemId, ct);
                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.InvStockBalances
                    SET QtyOnHandBase = QtyOnHandBase + @Qty, LastMovementAtUtc = SYSUTCDATETIME(), ModifiedAtUtc = SYSUTCDATETIME()
                    WHERE Id = @Id;
                    """, new { qBal.Id, Qty = returnQty }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
            }

            await conn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO dbo.InvDefectiveLogs (
                    ItemId, SerialNumber, QuantityBase, SourceType, ReportedByUserId, ReportedByEmail, Reason, Disposition
                )
                VALUES (
                    @ItemId, @Serial, @Qty, 'BORROWED_TOOL', @ActorId, @ActorEmail, @Reason, @Disposition
                );
                """, new
            {
                row.ItemId,
                Serial = row.AssetTagOrSerial,
                Qty = (decimal)returnQty,
                ActorId = actor.UserId,
                ActorEmail = actor.Email ?? actor.FullName,
                Reason = TrimOrNull(req.Remarks, 500) ?? $"Borrowed tool returned as {condition}",
                Disposition = condition == "LOST" ? "SCRAPPED" : "PENDING_INSPECTION"
            }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
        }

        await tx.CommitAsync(ct);
        await EvictCachesAsync(evictJobOrders: false, evictServiceOrders: false, ct);
        await WriteAuditAsync("InvBorrowedLogs", borrowedId.ToString(CultureInfo.InvariantCulture), condition, "RETURN", actor, new { returnQty, condition, newStatus }, ct);

        return (await ListBorrowedLogsCoreAsync(conn, null, null, null, false, 100, ct)).First(b => b.Id == borrowedId);
    }

    public async Task<IReadOnlyList<InvDefectiveLogDto>> ListDefectiveLogsAsync(int? itemId, string? disposition, int? limit, CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        return await ListDefectiveLogsCoreAsync(conn, itemId, disposition, limit, ct);
    }

    public async Task<InvDefectiveLogDto> CreateDefectiveLogAsync(CreateDefectiveLogRequest req, InventoryActorContext actor, CancellationToken ct)
    {
        if (req.Quantity <= 0)
        {
            throw new InventoryOperationException(400, "INVALID_QTY", "Quantity must be positive.");
        }
        if (string.IsNullOrWhiteSpace(req.Reason))
        {
            throw new InventoryOperationException(400, "REASON_REQUIRED", "Reason is required.");
        }

        await using var conn = _db.CreateWriteConnection();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        var item = await LoadItemMetaLockedAsync(conn, tx, req.ItemId, ct)
            ?? throw new InventoryOperationException(404, "ITEM_NOT_FOUND", $"Item #{req.ItemId} not found.");
        var unit = NormalizeUnit(req.Unit, item.ConsumeUnit);
        var qtyBase = ToBaseQuantity(req.Quantity, unit, item);

        var sourceLoc = req.LocationId.HasValue
            ? await LoadLocationAsync(conn, tx, req.LocationId.Value, ct)
            : await LoadLocationByCodeAsync(conn, tx, "MAIN_WAREHOUSE", ct);
        var quarantine = await LoadLocationByCodeAsync(conn, tx, "DEFECTIVE_QUARANTINE", ct);

        long? unitId = null;
        var sn = TrimOrNull(req.SerialNumber, 128);
        if (!string.IsNullOrWhiteSpace(sn))
        {
            var serialRow = await conn.QueryFirstOrDefaultAsync<InvSerializedUnitDto>(new CommandDefinition("""
                SELECT Id, ItemId, Status FROM dbo.InvSerializedUnits WITH (UPDLOCK, HOLDLOCK) WHERE UPPER(SerialNumber) = UPPER(@Sn);
                """, new { Sn = sn }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
            if (serialRow is not null)
            {
                unitId = serialRow.Id;
                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.InvSerializedUnits
                    SET Status = 'DEFECTIVE', CurrentLocationId = @QId, CurrentTeamId = NULL,
                        ModifiedBy = @Actor, ModifiedAtUtc = SYSUTCDATETIME()
                    WHERE Id = @Id;
                    """, new { Id = serialRow.Id, QId = quarantine?.Id, Actor = actor.Email ?? "admin" },
                    transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
            }
        }

        decimal? srcAfter = null;
        if (sourceLoc is not null)
        {
            var srcBal = await EnsureBalanceRowLockedAsync(conn, tx, sourceLoc.Id, sourceLoc.TeamId, item.Id, ct);
            srcAfter = srcBal.QtyOnHandBase - qtyBase;
            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.InvStockBalances
                SET QtyOnHandBase = QtyOnHandBase - @QtyBase, LastMovementAtUtc = SYSUTCDATETIME(), ModifiedAtUtc = SYSUTCDATETIME()
                WHERE Id = @Id;
                """, new { srcBal.Id, QtyBase = qtyBase }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
        }

        decimal? qAfter = null;
        if (quarantine is not null)
        {
            var qBal = await EnsureBalanceRowLockedAsync(conn, tx, quarantine.Id, null, item.Id, ct);
            qAfter = qBal.QtyOnHandBase + qtyBase;
            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.InvStockBalances
                SET QtyOnHandBase = QtyOnHandBase + @QtyBase, LastMovementAtUtc = SYSUTCDATETIME(), ModifiedAtUtc = SYSUTCDATETIME()
                WHERE Id = @Id;
                """, new { qBal.Id, QtyBase = qtyBase }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
        }

        var logId = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
            INSERT INTO dbo.InvDefectiveLogs (
                ItemId, SerializedUnitId, SerialNumber, QuantityBase, SourceType, SourceOrderType, SourceOrderId,
                ReportedByUserId, ReportedByEmail, Reason, Disposition, PhotoUrl
            )
            OUTPUT INSERTED.Id
            VALUES (
                @ItemId, @UnitId, @Sn, @QtyBase, @SourceType, @SourceOrderType, @SourceOrderId,
                @ActorId, @ActorEmail, @Reason, 'PENDING_INSPECTION', @PhotoUrl
            );
            """, new
        {
            ItemId = item.Id,
            UnitId = unitId,
            Sn = sn,
            QtyBase = qtyBase,
            SourceType = string.IsNullOrWhiteSpace(req.SourceType) ? "WAREHOUSE" : req.SourceType.Trim().ToUpperInvariant(),
            SourceOrderType = NormalizeEntityType(req.SourceOrderType),
            req.SourceOrderId,
            ActorId = actor.UserId,
            ActorEmail = actor.Email ?? actor.FullName,
            Reason = req.Reason.Trim(),
            PhotoUrl = TrimOrNull(req.PhotoUrl, 500)
        }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        await InsertMovementTxAsync(
            conn, tx, "DEFECTIVE_WRITE_OFF", item.Id, sourceLoc?.Id, quarantine?.Id,
            qtyBase, req.Quantity, unit, "DEFECTIVE", logId.ToString(CultureInfo.InvariantCulture),
            null, sn, false, null, req.Reason.Trim(), actor, ct,
            balanceAfterFromBase: srcAfter, balanceAfterToBase: qAfter);

        await tx.CommitAsync(ct);
        await EvictCachesAsync(evictJobOrders: false, evictServiceOrders: false, ct);
        await WriteAuditAsync("InvDefectiveLogs", logId.ToString(CultureInfo.InvariantCulture), item.SkuCode, "CREATE", actor, new { qtyBase, sn, req.Reason }, ct);

        return (await ListDefectiveLogsCoreAsync(conn, null, null, 100, ct)).First(d => d.Id == logId);
    }

    public async Task<InvDefectiveLogDto> UpdateDefectiveDispositionAsync(
        long logId,
        UpdateDefectiveDispositionRequest req,
        InventoryActorContext actor,
        CancellationToken ct)
    {
        var disposition = NormalizeAllowed(req.Disposition, AllowedDefectiveDispositions, null, "Disposition");

        await using var conn = _db.CreateWriteConnection();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        var current = await conn.QueryFirstOrDefaultAsync<InvDefectiveLogDto>(new CommandDefinition("""
            SELECT Id, ItemId, SerializedUnitId, SerialNumber, QuantityBase, Disposition
            FROM dbo.InvDefectiveLogs WITH (UPDLOCK, HOLDLOCK)
            WHERE Id = @Id;
            """, new { Id = logId }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))
            ?? throw new InventoryOperationException(404, "DEFECTIVE_NOT_FOUND", $"Defective log #{logId} not found.");

        var isResolved = disposition is "REPAIRED_RESTOCKED" or "SCRAPPED";
        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE dbo.InvDefectiveLogs
            SET Disposition = @Disposition,
                RmaReference = COALESCE(@RmaReference, RmaReference),
                ResolutionNotes = COALESCE(@Notes, ResolutionNotes),
                ResolvedAtUtc = CASE WHEN @IsResolved = 1 THEN COALESCE(ResolvedAtUtc, SYSUTCDATETIME()) ELSE NULL END,
                ResolvedByEmail = CASE WHEN @IsResolved = 1 THEN @Actor ELSE ResolvedByEmail END
            WHERE Id = @Id;
            """, new
        {
            Id = logId,
            Disposition = disposition,
            RmaReference = TrimOrNull(req.RmaReference, 100),
            Notes = TrimOrNull(req.ResolutionNotes, 500),
            IsResolved = isResolved ? 1 : 0,
            Actor = actor.Email ?? actor.FullName ?? "admin"
        }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        if (!string.Equals(current.Disposition, disposition, StringComparison.OrdinalIgnoreCase))
        {
            var quarantine = await LoadLocationByCodeAsync(conn, tx, "DEFECTIVE_QUARANTINE", ct);
            var wh = await LoadLocationByCodeAsync(conn, tx, "MAIN_WAREHOUSE", ct);
            var rma = await LoadLocationByCodeAsync(conn, tx, "RMA_VENDOR", ct);

            if (disposition == "REPAIRED_RESTOCKED" && quarantine is not null && wh is not null)
            {
                var qBal = await EnsureBalanceRowLockedAsync(conn, tx, quarantine.Id, null, current.ItemId, ct);
                var wBal = await EnsureBalanceRowLockedAsync(conn, tx, wh.Id, null, current.ItemId, ct);
                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.InvStockBalances SET QtyOnHandBase = QtyOnHandBase - @Q, ModifiedAtUtc = SYSUTCDATETIME() WHERE Id = @Id;
                    UPDATE dbo.InvStockBalances SET QtyOnHandBase = QtyOnHandBase + @Q, LastMovementAtUtc = SYSUTCDATETIME(), ModifiedAtUtc = SYSUTCDATETIME() WHERE Id = @WId;
                    """, new { Q = current.QuantityBase, qBal.Id, WId = wBal.Id },
                    transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

                await InsertMovementTxAsync(
                    conn, tx, "STOCK_ADJUSTMENT", current.ItemId, quarantine.Id, wh.Id,
                    current.QuantityBase, current.QuantityBase, "PCS", "DEFECTIVE_RMA", logId.ToString(CultureInfo.InvariantCulture),
                    null, current.SerialNumber, false, null,
                    TrimOrNull(req.ResolutionNotes, 500) ?? "Repaired defective restocked to Main Warehouse", actor, ct,
                    balanceAfterFromBase: qBal.QtyOnHandBase - current.QuantityBase,
                    balanceAfterToBase: wBal.QtyOnHandBase + current.QuantityBase);

                if (current.SerializedUnitId.HasValue)
                {
                    await conn.ExecuteAsync(new CommandDefinition("""
                        UPDATE dbo.InvSerializedUnits
                        SET Status = 'IN_WAREHOUSE', CurrentLocationId = @WhId, CurrentTeamId = NULL,
                            ModifiedBy = @Actor, ModifiedAtUtc = SYSUTCDATETIME()
                        WHERE Id = @UnitId;
                        """, new { UnitId = current.SerializedUnitId.Value, WhId = wh.Id, Actor = actor.Email ?? "admin" },
                        transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
                }
            }
            else if (disposition == "SENT_RMA" && quarantine is not null && rma is not null)
            {
                var qBal = await EnsureBalanceRowLockedAsync(conn, tx, quarantine.Id, null, current.ItemId, ct);
                var rBal = await EnsureBalanceRowLockedAsync(conn, tx, rma.Id, null, current.ItemId, ct);
                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.InvStockBalances SET QtyOnHandBase = QtyOnHandBase - @Q, ModifiedAtUtc = SYSUTCDATETIME() WHERE Id = @Id;
                    UPDATE dbo.InvStockBalances SET QtyOnHandBase = QtyOnHandBase + @Q, LastMovementAtUtc = SYSUTCDATETIME(), ModifiedAtUtc = SYSUTCDATETIME() WHERE Id = @RId;
                    """, new { Q = current.QuantityBase, qBal.Id, RId = rBal.Id },
                    transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

                await InsertMovementTxAsync(
                    conn, tx, "STOCK_ADJUSTMENT", current.ItemId, quarantine.Id, rma.Id,
                    current.QuantityBase, current.QuantityBase, "PCS", "DEFECTIVE_RMA", logId.ToString(CultureInfo.InvariantCulture),
                    null, current.SerialNumber, false, null,
                    TrimOrNull(req.ResolutionNotes, 500) ?? "Sent defective item to vendor RMA", actor, ct,
                    balanceAfterFromBase: qBal.QtyOnHandBase - current.QuantityBase,
                    balanceAfterToBase: rBal.QtyOnHandBase + current.QuantityBase);

                if (current.SerializedUnitId.HasValue)
                {
                    await conn.ExecuteAsync(new CommandDefinition("""
                        UPDATE dbo.InvSerializedUnits
                        SET Status = 'RMA', CurrentLocationId = @RmaId, CurrentTeamId = NULL,
                            ModifiedBy = @Actor, ModifiedAtUtc = SYSUTCDATETIME()
                        WHERE Id = @UnitId;
                        """, new { UnitId = current.SerializedUnitId.Value, RmaId = rma.Id, Actor = actor.Email ?? "admin" },
                        transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
                }
            }
            else if (disposition == "SCRAPPED" && current.SerializedUnitId.HasValue)
            {
                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.InvSerializedUnits
                    SET Status = 'RETIRED', CurrentLocationId = NULL, CurrentTeamId = NULL,
                        ModifiedBy = @Actor, ModifiedAtUtc = SYSUTCDATETIME()
                    WHERE Id = @UnitId;
                    """, new { UnitId = current.SerializedUnitId.Value, Actor = actor.Email ?? "admin" },
                    transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
            }
        }

        await tx.CommitAsync(ct);
        await EvictCachesAsync(evictJobOrders: false, evictServiceOrders: false, ct);
        await WriteAuditAsync("InvDefectiveLogs", logId.ToString(CultureInfo.InvariantCulture), disposition, "DISPOSITION", actor, new { disposition, req.RmaReference }, ct);

        return (await ListDefectiveLogsCoreAsync(conn, null, null, 100, ct)).First(d => d.Id == logId);
    }

    // -------------------------------------------------------------------------
    // Order Material Usage (Idempotent Delta Engine + Legacy Mirror)
    // -------------------------------------------------------------------------

    public async Task<OrderMaterialsResponseDto?> GetOrderMaterialsAsync(string entityTypeRaw, int entityId, CancellationToken ct)
    {
        var entityType = NormalizeEntityType(entityTypeRaw)
            ?? throw new InventoryOperationException(400, "INVALID_ENTITY_TYPE", "EntityType must be JOB_ORDER or SERVICE_ORDER.");

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        var orderInfo = await LoadOrderHeaderAsync(conn, null, entityType, entityId, ct);
        if (orderInfo is null)
        {
            return null;
        }

        var lines = await ListOrderMaterialsCoreAsync(conn, entityType, entityId, null, null, ct);
        return new OrderMaterialsResponseDto
        {
            EntityType = entityType,
            EntityId = entityId,
            OrderReference = orderInfo.OrderReference,
            CustomerName = orderInfo.CustomerName,
            AssignedTeamId = orderInfo.AssignedTeamId,
            AssignedTeamName = orderInfo.AssignedTeamName,
            IsLocked = lines.Any(l => l.Status == "LOCKED"),
            Items = lines
        };
    }

    public async Task<InvOrderMaterialDto> SyncSingleOrderMaterialAsync(
        SyncOrderMaterialRequest req,
        InventoryActorContext actor,
        CancellationToken ct)
    {
        var entityType = NormalizeEntityType(req.EntityType)
            ?? throw new InventoryOperationException(400, "INVALID_ENTITY_TYPE", "EntityType must be JOB_ORDER or SERVICE_ORDER.");

        if (req.EntityId <= 0 || req.ItemId <= 0)
        {
            throw new InventoryOperationException(400, "INVALID_ORDER_OR_ITEM", "Valid EntityId and ItemId are required.");
        }

        var usageUid = !string.IsNullOrWhiteSpace(req.UsageUid)
            ? req.UsageUid.Trim()
            : Guid.NewGuid().ToString("D");

        await using var conn = _db.CreateWriteConnection();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        await AcquireOrderAppLockAsync(conn, tx, entityType, req.EntityId, ct);

        var orderInfo = await LoadOrderHeaderAsync(conn, tx, entityType, req.EntityId, ct)
            ?? throw new InventoryOperationException(404, "ORDER_NOT_FOUND", $"{entityType} #{req.EntityId} not found.");

        var isAdminOverride = req.AdminOverride == true;
        await EnsureOrderNotLockedTxAsync(conn, tx, entityType, req.EntityId, isAdminOverride, ct);

        var effectiveUserId = req.RecordedByUserId ?? actor.UserId;
        var (resolvedTeamId, resolvedLoc, teamFallback) = await ResolveOrderTeamAndLocationTxAsync(
            conn, tx, entityType, req.EntityId, req.TeamId ?? orderInfo.AssignedTeamId, effectiveUserId, ct);

        var savedId = await UpsertOrderMaterialLineTxAsync(
            conn, tx, usageUid, entityType, req.EntityId, orderInfo.OrderReference,
            req.ItemId, req.LocationId ?? resolvedLoc.Id, resolvedTeamId, teamFallback,
            req.QuantityInput, req.InputUnit, req.SerialNumber, req.ActionType, req.Status,
            req.Remarks, effectiveUserId, actor, ct);

        await MirrorOrderMaterialsToLegacyColumnsTxAsync(conn, tx, entityType, req.EntityId, actor, ct);
        await tx.CommitAsync(ct);

        await EvictCachesAsync(entityType == "JOB_ORDER", entityType == "SERVICE_ORDER", ct);
        await WriteAuditAsync("InvOrderMaterials", usageUid, $"{entityType}:{req.EntityId}", "SYNC_MATERIAL", actor, new { req.ItemId, req.QuantityInput, req.SerialNumber }, ct);

        return (await ListOrderMaterialsCoreAsync(conn, entityType, req.EntityId, null, null, ct)).First(x => x.Id == savedId);
    }

    public async Task<OrderMaterialsResponseDto> ReplaceOrderMaterialsAsync(
        string entityTypeRaw,
        int entityId,
        ReplaceOrderMaterialsRequest req,
        InventoryActorContext actor,
        CancellationToken ct)
    {
        var entityType = NormalizeEntityType(entityTypeRaw)
            ?? throw new InventoryOperationException(400, "INVALID_ENTITY_TYPE", "EntityType must be JOB_ORDER or SERVICE_ORDER.");

        await using var conn = _db.CreateWriteConnection();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        await AcquireOrderAppLockAsync(conn, tx, entityType, entityId, ct);

        var orderInfo = await LoadOrderHeaderAsync(conn, tx, entityType, entityId, ct)
            ?? throw new InventoryOperationException(404, "ORDER_NOT_FOUND", $"{entityType} #{entityId} not found.");

        var isAdminOverride = req.AdminOverride == true;
        await EnsureOrderNotLockedTxAsync(conn, tx, entityType, entityId, isAdminOverride, ct);

        var (resolvedTeamId, resolvedLoc, teamFallback) = await ResolveOrderTeamAndLocationTxAsync(
            conn, tx, entityType, entityId, req.TeamId ?? orderInfo.AssignedTeamId, actor.UserId, ct);

        var existingLines = (await conn.QueryAsync<(long Id, string UsageUid, int ItemId, int LocationId, string ActionType, string Status)>(new CommandDefinition("""
            SELECT Id, UsageUid, ItemId, LocationId, ActionType, Status
            FROM dbo.InvOrderMaterials WITH (UPDLOCK, HOLDLOCK)
            WHERE EntityType = @EntityType AND EntityId = @EntityId AND Status <> 'REVERSED';
            """, new { EntityType = entityType, EntityId = entityId },
            transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

        var incomingUids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var line in req.Lines)
        {
            var uid = !string.IsNullOrWhiteSpace(line.UsageUid)
                ? line.UsageUid.Trim()
                : Guid.NewGuid().ToString("D");
            incomingUids.Add(uid);

            await UpsertOrderMaterialLineTxAsync(
                conn, tx, uid, entityType, entityId, orderInfo.OrderReference,
                line.ItemId, resolvedLoc.Id, resolvedTeamId, teamFallback,
                line.QuantityInput, line.InputUnit, line.SerialNumber, line.ActionType,
                requestedStatus: null, line.Remarks, actor.UserId, actor, ct);
        }

        // Any previously posted line omitted from replacement list gets cleanly delta-reversed to 0
        foreach (var old in existingLines)
        {
            if (!incomingUids.Contains(old.UsageUid))
            {
                await UpsertOrderMaterialLineTxAsync(
                    conn, tx, old.UsageUid, entityType, entityId, orderInfo.OrderReference,
                    old.ItemId, old.LocationId, resolvedTeamId, teamFallback,
                    quantityInput: 0m, inputUnit: null, serialNumber: null, actionType: old.ActionType,
                    requestedStatus: "REVERSED", remarks: "Removed on order material update",
                    actor.UserId, actor, ct);
            }
        }

        await MirrorOrderMaterialsToLegacyColumnsTxAsync(conn, tx, entityType, entityId, actor, ct);
        await tx.CommitAsync(ct);

        await EvictCachesAsync(entityType == "JOB_ORDER", entityType == "SERVICE_ORDER", ct);
        await WriteAuditAsync("InvOrderMaterials", $"{entityType}:{entityId}", orderInfo.OrderReference, "REPLACE_MATERIALS", actor, new { lineCount = req.Lines.Count }, ct);

        return (await GetOrderMaterialsAsync(entityType, entityId, ct))!;
    }

    public async Task<OrderMaterialsResponseDto> ReverseOrderMaterialsAsync(
        string entityTypeRaw,
        int entityId,
        string? reason,
        InventoryActorContext actor,
        CancellationToken ct)
    {
        var entityType = NormalizeEntityType(entityTypeRaw)
            ?? throw new InventoryOperationException(400, "INVALID_ENTITY_TYPE", "EntityType must be JOB_ORDER or SERVICE_ORDER.");

        await using var conn = _db.CreateWriteConnection();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        await AcquireOrderAppLockAsync(conn, tx, entityType, entityId, ct);

        var orderInfo = await LoadOrderHeaderAsync(conn, tx, entityType, entityId, ct)
            ?? throw new InventoryOperationException(404, "ORDER_NOT_FOUND", $"{entityType} #{entityId} not found.");

        var activeLines = (await conn.QueryAsync<(string UsageUid, int ItemId, int LocationId, int? TeamId, string ActionType)>(new CommandDefinition("""
            SELECT UsageUid, ItemId, LocationId, TeamId, ActionType
            FROM dbo.InvOrderMaterials WITH (UPDLOCK, HOLDLOCK)
            WHERE EntityType = @EntityType AND EntityId = @EntityId AND Status <> 'REVERSED';
            """, new { EntityType = entityType, EntityId = entityId },
            transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

        foreach (var line in activeLines)
        {
            await UpsertOrderMaterialLineTxAsync(
                conn, tx, line.UsageUid, entityType, entityId, orderInfo.OrderReference,
                line.ItemId, line.LocationId, line.TeamId, teamFallback: false,
                quantityInput: 0m, inputUnit: null, serialNumber: null, actionType: line.ActionType,
                requestedStatus: "REVERSED", remarks: TrimOrNull(reason, 500) ?? "Order cancelled/reversed",
                actor.UserId, actor, ct);
        }

        await MirrorOrderMaterialsToLegacyColumnsTxAsync(conn, tx, entityType, entityId, actor, ct);
        await tx.CommitAsync(ct);

        await EvictCachesAsync(entityType == "JOB_ORDER", entityType == "SERVICE_ORDER", ct);
        await WriteAuditAsync("InvOrderMaterials", $"{entityType}:{entityId}", orderInfo.OrderReference, "REVERSE_ALL", actor, new { reason, reversedLines = activeLines.Count }, ct);

        return (await GetOrderMaterialsAsync(entityType, entityId, ct))!;
    }

    public async Task<OrderMaterialsResponseDto> SetOrderMaterialsLockAsync(
        string entityTypeRaw,
        int entityId,
        bool locked,
        InventoryActorContext actor,
        CancellationToken ct)
    {
        var entityType = NormalizeEntityType(entityTypeRaw)
            ?? throw new InventoryOperationException(400, "INVALID_ENTITY_TYPE", "EntityType must be JOB_ORDER or SERVICE_ORDER.");

        await using var conn = _db.CreateWriteConnection();
        await conn.OpenAsync(ct);

        var orderInfo = await LoadOrderHeaderAsync(conn, null, entityType, entityId, ct)
            ?? throw new InventoryOperationException(404, "ORDER_NOT_FOUND", $"{entityType} #{entityId} not found.");

        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE dbo.InvOrderMaterials
            SET Status = CASE WHEN @Locked = 1 THEN 'LOCKED' ELSE 'POSTED' END,
                LockedByEmail = CASE WHEN @Locked = 1 THEN @Actor ELSE NULL END,
                LockedAtUtc = CASE WHEN @Locked = 1 THEN SYSUTCDATETIME() ELSE NULL END,
                ModifiedAtUtc = SYSUTCDATETIME()
            WHERE EntityType = @EntityType AND EntityId = @EntityId AND Status <> 'REVERSED';
            """, new
        {
            Locked = locked ? 1 : 0,
            Actor = actor.Email ?? actor.FullName ?? "admin",
            EntityType = entityType,
            EntityId = entityId
        }, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        await EvictCachesAsync(evictJobOrders: false, evictServiceOrders: false, ct);
        await WriteAuditAsync("InvOrderMaterials", $"{entityType}:{entityId}", orderInfo.OrderReference, locked ? "LOCK" : "UNLOCK", actor, new { locked }, ct);
        return (await GetOrderMaterialsAsync(entityType, entityId, ct))!;
    }

    // -------------------------------------------------------------------------
    // Monitoring, Variance & Anomaly Reports
    // -------------------------------------------------------------------------

    public async Task<InvStockSummaryResponseDto> GetStockSummaryAsync(
        int? locationId,
        DateTime? fromUtc,
        DateTime? toUtc,
        int? categoryId,
        string? search,
        bool includeZero,
        CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        var targetLoc = locationId.HasValue
            ? await conn.QueryFirstOrDefaultAsync<(int Id, string Code, string Name, string LocationType)>(
                new CommandDefinition("SELECT Id, Code, Name, LocationType FROM dbo.InvLocations WHERE Id = @Id;", new { Id = locationId.Value },
                    commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))
            : await conn.QueryFirstOrDefaultAsync<(int Id, string Code, string Name, string LocationType)>(
                new CommandDefinition("SELECT Id, Code, Name, LocationType FROM dbo.InvLocations WHERE Code = 'MAIN_WAREHOUSE';",
                    commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        if (targetLoc == default)
        {
            throw new InventoryOperationException(404, "LOCATION_NOT_FOUND", "Target location not found.");
        }

        var trimmedSearch = string.IsNullOrWhiteSpace(search) ? null : search.Trim();

        const string sql = """
            ;WITH LiveBal AS (
                SELECT ItemId, QtyOnHandBase
                FROM dbo.InvStockBalances
                WHERE LocationId = @LocId
            ),
            AfterTo AS (
                SELECT
                    ItemId,
                    SUM(CASE WHEN ToLocationId = @LocId THEN QuantityBase ELSE 0 END)
                    - SUM(CASE WHEN FromLocationId = @LocId THEN QuantityBase ELSE 0 END) AS NetAfterTo
                FROM dbo.InvStockMovements
                WHERE @ToUtc IS NOT NULL
                  AND OccurredAtUtc > @ToUtc
                  AND (FromLocationId = @LocId OR ToLocationId = @LocId)
                GROUP BY ItemId
            ),
            RangeAgg AS (
                SELECT
                    ItemId,
                    SUM(CASE WHEN ToLocationId = @LocId AND MovementType IN ('STOCK_IN', 'ISSUE_TO_TEAM') THEN QuantityBase ELSE 0 END) AS TotalStockIn,
                    SUM(CASE WHEN FromLocationId = @LocId AND MovementType IN ('ISSUE_TO_TEAM', 'SITE_OUT', 'ORDER_USAGE', 'DEFECTIVE_WRITE_OFF', 'RETURN_TO_WAREHOUSE') THEN QuantityBase ELSE 0 END) AS TotalTransferOut,
                    SUM(CASE WHEN ToLocationId = @LocId AND MovementType IN ('RETURN_TO_WAREHOUSE', 'ORDER_USAGE_REVERSAL', 'PULLOUT_RECOVERY', 'TRANSFER_REVERSAL') THEN QuantityBase ELSE 0 END) AS TotalReturnIn,
                    SUM(CASE WHEN ToLocationId = @LocId AND MovementType IN ('STOCK_ADJUSTMENT', 'CYCLE_COUNT_ADJUSTMENT', 'DEFECTIVE_WRITE_OFF') THEN QuantityBase ELSE 0 END)
                    - SUM(CASE WHEN FromLocationId = @LocId AND MovementType IN ('STOCK_ADJUSTMENT', 'CYCLE_COUNT_ADJUSTMENT', 'TRANSFER_REVERSAL') THEN QuantityBase ELSE 0 END) AS OtherAdjustments
                FROM dbo.InvStockMovements
                WHERE (FromLocationId = @LocId OR ToLocationId = @LocId)
                  AND MovementType <> 'OPENING_BALANCE'
                  AND (@FromUtc IS NULL OR OccurredAtUtc >= @FromUtc)
                  AND (@ToUtc IS NULL OR OccurredAtUtc <= @ToUtc)
                GROUP BY ItemId
            ),
            Calc AS (
                SELECT
                    i.Id AS ItemId,
                    i.SkuCode,
                    i.ItemName,
                    i.ItemDescription,
                    i.DisplayName,
                    i.CategoryId,
                    c.Name AS CategoryName,
                    i.ConsumeUnit AS Uom,
                    i.StockUnit,
                    i.ConversionFactor,
                    ISNULL(ra.TotalStockIn, 0) AS TotalStockIn,
                    ISNULL(ra.TotalTransferOut, 0) AS TotalTransferOut,
                    ISNULL(ra.TotalReturnIn, 0) AS TotalReturnIn,
                    ISNULL(ra.OtherAdjustments, 0) AS OtherAdjustments,
                    (ISNULL(lb.QtyOnHandBase, 0) - ISNULL(at.NetAfterTo, 0)) AS CurrentBalance,
                    i.ReorderLevelBase
                FROM dbo.InvItems i
                INNER JOIN dbo.InvCategories c ON i.CategoryId = c.Id
                LEFT JOIN LiveBal lb ON lb.ItemId = i.Id
                LEFT JOIN AfterTo at ON at.ItemId = i.Id
                LEFT JOIN RangeAgg ra ON ra.ItemId = i.Id
                WHERE i.IsActive = 1
                  AND (@CategoryId IS NULL OR i.CategoryId = @CategoryId)
                  AND (
                      @Search IS NULL
                      OR i.SkuCode LIKE @SearchLike
                      OR i.ItemName LIKE @SearchLike
                      OR i.DisplayName LIKE @SearchLike
                      OR ISNULL(i.ItemDescription, N'') LIKE @SearchLike
                  )
            )
            SELECT
                ItemId, SkuCode, ItemName, ItemDescription, DisplayName,
                CategoryId, CategoryName, Uom, StockUnit, ConversionFactor,
                (CurrentBalance - TotalStockIn + TotalTransferOut - TotalReturnIn - OtherAdjustments) AS BeginningBalance,
                TotalStockIn,
                TotalTransferOut,
                TotalReturnIn,
                OtherAdjustments,
                CurrentBalance,
                ReorderLevelBase,
                CAST(CASE WHEN ReorderLevelBase > 0 AND CurrentBalance <= ReorderLevelBase THEN 1 ELSE 0 END AS BIT) AS IsLowStock,
                CAST(CASE WHEN CurrentBalance <= 0 THEN 1 ELSE 0 END AS BIT) AS IsOutOfStock
            FROM Calc
            WHERE (@IncludeZero = 1 OR CurrentBalance <> 0 OR TotalStockIn <> 0 OR TotalTransferOut <> 0 OR TotalReturnIn <> 0 OR OtherAdjustments <> 0)
            ORDER BY CategoryName ASC, DisplayName ASC;
            """;

        var rows = (await conn.QueryAsync<InvStockSummaryRowDto>(new CommandDefinition(sql, new
        {
            LocId = targetLoc.Id,
            FromUtc = fromUtc,
            ToUtc = toUtc,
            CategoryId = categoryId,
            Search = trimmedSearch,
            SearchLike = trimmedSearch is null ? null : $"%{trimmedSearch}%",
            IncludeZero = includeZero ? 1 : 0
        }, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

        return new InvStockSummaryResponseDto
        {
            LocationId = targetLoc.Id,
            LocationCode = targetLoc.Code,
            LocationName = targetLoc.Name,
            LocationType = targetLoc.LocationType,
            FromUtc = fromUtc,
            ToUtc = toUtc,
            Rows = rows
        };
    }

    public async Task<IReadOnlyList<InvStockMovementDto>> ListMovementsAsync(
        int? itemId,
        int? locationId,
        string? movementType,
        bool hasVarianceOnly,
        DateTime? fromUtc,
        DateTime? toUtc,
        string? search,
        int? limit,
        CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        return await ListMovementsCoreAsync(conn, itemId, locationId, movementType, hasVarianceOnly, fromUtc, toUtc, search, limit, ct);
    }

    public async Task<IReadOnlyList<InvTeamVarianceRowDto>> GetTeamVarianceReportAsync(
        int? teamId,
        DateTime? fromUtc,
        DateTime? toUtc,
        CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        const string sql = """
            ;WITH TeamVanMap AS (
                SELECT t.Id AS TeamId, t.Code AS TeamCode, t.Name AS TeamName, t.Color AS TeamColor, l.Id AS LocationId
                FROM dbo.Teams t
                INNER JOIN dbo.InvLocations l ON l.TeamId = t.Id AND l.LocationType = 'TEAM_VAN'
                WHERE t.IsActive = 1 AND t.TeamType = N'FIELD_TECH'
                  AND (@TeamId IS NULL OR t.Id = @TeamId)
            ),
            MovementAgg AS (
                SELECT
                    tv.TeamId,
                    tv.LocationId,
                    m.ItemId,
                    SUM(CASE WHEN m.MovementType = 'ISSUE_TO_TEAM' AND m.ToLocationId = tv.LocationId THEN m.QuantityBase ELSE 0 END) AS IssuedBase,
                    SUM(CASE WHEN m.MovementType = 'ORDER_USAGE' AND m.FromLocationId = tv.LocationId THEN m.QuantityBase
                             WHEN m.MovementType = 'ORDER_USAGE_REVERSAL' AND m.ToLocationId = tv.LocationId THEN -m.QuantityBase
                             ELSE 0 END) AS OrderUsageBase,
                    SUM(CASE WHEN m.MovementType = 'RETURN_TO_WAREHOUSE' AND m.FromLocationId = tv.LocationId THEN m.QuantityBase ELSE 0 END) AS ReturnedBase,
                    SUM(CASE WHEN m.MovementType IN ('STOCK_ADJUSTMENT', 'CYCLE_COUNT_ADJUSTMENT') AND m.ToLocationId = tv.LocationId THEN m.QuantityBase
                             WHEN m.MovementType IN ('STOCK_ADJUSTMENT', 'CYCLE_COUNT_ADJUSTMENT') AND m.FromLocationId = tv.LocationId THEN -m.QuantityBase
                             ELSE 0 END) AS AdjustmentsBase,
                    SUM(CASE WHEN m.HasVariance = 1 THEN 1 ELSE 0 END) AS VarianceEvents
                FROM TeamVanMap tv
                INNER JOIN dbo.InvStockMovements m ON (m.FromLocationId = tv.LocationId OR m.ToLocationId = tv.LocationId)
                WHERE (@FromUtc IS NULL OR m.OccurredAtUtc >= @FromUtc)
                  AND (@ToUtc IS NULL OR m.OccurredAtUtc <= @ToUtc)
                GROUP BY tv.TeamId, tv.LocationId, m.ItemId
            ),
            CombinedKeys AS (
                SELECT LocationId, TeamId, ItemId FROM MovementAgg
                UNION
                SELECT b.LocationId, tv.TeamId, b.ItemId
                FROM dbo.InvStockBalances b
                INNER JOIN TeamVanMap tv ON b.LocationId = tv.LocationId
                WHERE b.QtyOnHandBase <> 0
            )
            SELECT
                tv.TeamId,
                tv.TeamCode,
                tv.TeamName,
                tv.TeamColor,
                tv.LocationId,
                i.Id AS ItemId,
                i.SkuCode,
                i.DisplayName,
                i.ConsumeUnit,
                ISNULL(ma.IssuedBase, 0) AS IssuedBase,
                ISNULL(ma.OrderUsageBase, 0) AS OrderUsageBase,
                ISNULL(ma.ReturnedBase, 0) AS ReturnedBase,
                ISNULL(ma.AdjustmentsBase, 0) AS AdjustmentsBase,
                (ISNULL(ma.IssuedBase, 0) - ISNULL(ma.OrderUsageBase, 0) - ISNULL(ma.ReturnedBase, 0) + ISNULL(ma.AdjustmentsBase, 0)) AS ExpectedOnHandBase,
                ISNULL(b.QtyOnHandBase, 0) AS CurrentOnHandBase,
                (ISNULL(b.QtyOnHandBase, 0) - (ISNULL(ma.IssuedBase, 0) - ISNULL(ma.OrderUsageBase, 0) - ISNULL(ma.ReturnedBase, 0) + ISNULL(ma.AdjustmentsBase, 0))) AS DiscrepancyBase,
                CAST(CASE WHEN ISNULL(b.QtyOnHandBase, 0) < 0 THEN 1 ELSE 0 END AS BIT) AS IsNegative,
                ISNULL(ma.VarianceEvents, 0) AS VarianceEvents
            FROM CombinedKeys ck
            INNER JOIN TeamVanMap tv ON ck.LocationId = tv.LocationId
            INNER JOIN dbo.InvItems i ON ck.ItemId = i.Id
            LEFT JOIN MovementAgg ma ON ma.LocationId = ck.LocationId AND ma.ItemId = ck.ItemId
            LEFT JOIN dbo.InvStockBalances b ON b.LocationId = ck.LocationId AND b.ItemId = ck.ItemId
            ORDER BY tv.TeamName ASC, IsNegative DESC, i.DisplayName ASC;
            """;

        return (await conn.QueryAsync<InvTeamVarianceRowDto>(new CommandDefinition(sql, new
        {
            TeamId = teamId,
            FromUtc = fromUtc,
            ToUtc = toUtc
        }, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();
    }

    public async Task<IReadOnlyList<InvAnomalyDto>> GetAnomaliesAsync(CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        const string sql = """
            SELECT
                'NEGATIVE_VAN_STOCK' AS AnomalyType,
                'HIGH' AS Severity,
                CONCAT(t.Name, N': Negative van stock for ', i.DisplayName) AS Title,
                CONCAT(N'Balance is ', CAST(b.QtyOnHandBase AS NVARCHAR(30)), N' ', i.ConsumeUnit, N' (used without prior warehouse issue).') AS Details,
                t.Id AS TeamId,
                t.Name AS TeamName,
                i.Id AS ItemId,
                i.DisplayName AS ItemDisplayName,
                CAST(NULL AS VARCHAR(32)) AS ReferenceType,
                CAST(NULL AS NVARCHAR(64)) AS ReferenceId,
                CAST(NULL AS NVARCHAR(128)) AS SerialNumber,
                b.ModifiedAtUtc AS OccurredAtUtc
            FROM dbo.InvStockBalances b
            INNER JOIN dbo.InvItems i ON b.ItemId = i.Id
            INNER JOIN dbo.InvLocations l ON b.LocationId = l.Id
            LEFT JOIN dbo.Teams t ON l.TeamId = t.Id
            WHERE b.QtyOnHandBase < 0

            UNION ALL

            SELECT
                'EXCESSIVE_USAGE' AS AnomalyType,
                'WARN' AS Severity,
                CONCAT(om.EntityType, N' #', om.EntityId, N': ', i.DisplayName, N' exceeds threshold') AS Title,
                COALESCE(om.AnomalyReason, CONCAT(N'Logged ', CAST(om.QuantityBase AS NVARCHAR(30)), N' ', i.ConsumeUnit)) AS Details,
                om.TeamId,
                t.Name AS TeamName,
                i.Id AS ItemId,
                i.DisplayName AS ItemDisplayName,
                om.EntityType AS ReferenceType,
                CAST(om.EntityId AS NVARCHAR(64)) AS ReferenceId,
                om.SerialNumber,
                om.RecordedAtUtc AS OccurredAtUtc
            FROM dbo.InvOrderMaterials om
            INNER JOIN dbo.InvItems i ON om.ItemId = i.Id
            LEFT JOIN dbo.Teams t ON om.TeamId = t.Id
            WHERE om.IsAnomaly = 1 AND om.Status <> 'REVERSED'
              AND om.RecordedAtUtc >= DATEADD(DAY, -30, SYSUTCDATETIME())

            UNION ALL

            SELECT
                'PENDING_PULLOUT_AGING' AS AnomalyType,
                'WARN' AS Severity,
                CONCAT(N'Unreturned pullout modem: ', u.SerialNumber) AS Title,
                CONCAT(i.DisplayName, N' pulled out > 3 days ago; pending warehouse inspection.') AS Details,
                u.CurrentTeamId AS TeamId,
                t.Name AS TeamName,
                i.Id AS ItemId,
                i.DisplayName AS ItemDisplayName,
                u.LastOrderType AS ReferenceType,
                CAST(u.LastOrderId AS NVARCHAR(64)) AS ReferenceId,
                u.SerialNumber,
                COALESCE(u.PulledOutAtUtc, u.ModifiedAtUtc) AS OccurredAtUtc
            FROM dbo.InvSerializedUnits u
            INNER JOIN dbo.InvItems i ON u.ItemId = i.Id
            LEFT JOIN dbo.Teams t ON u.CurrentTeamId = t.Id
            WHERE u.Status = 'PULLED_OUT_IN_TRANSIT'
              AND COALESCE(u.PulledOutAtUtc, u.ModifiedAtUtc) < DATEADD(DAY, -3, SYSUTCDATETIME())

            UNION ALL

            SELECT
                'OVERDUE_BORROWED_TOOL' AS AnomalyType,
                'HIGH' AS Severity,
                CONCAT(N'Overdue tool: ', i.DisplayName) AS Title,
                CONCAT(N'Expected return ', CONVERT(VARCHAR(10), bl.ExpectedReturnDate, 23), N' (Qty ', bl.Quantity - bl.ReturnedQuantity, N' remaining).') AS Details,
                bl.BorrowerTeamId AS TeamId,
                t.Name AS TeamName,
                i.Id AS ItemId,
                i.DisplayName AS ItemDisplayName,
                'BORROW' AS ReferenceType,
                CAST(bl.Id AS NVARCHAR(64)) AS ReferenceId,
                bl.AssetTagOrSerial AS SerialNumber,
                bl.IssuedAtUtc AS OccurredAtUtc
            FROM dbo.InvBorrowedLogs bl
            INNER JOIN dbo.InvItems i ON bl.ItemId = i.Id
            LEFT JOIN dbo.Teams t ON bl.BorrowerTeamId = t.Id
            WHERE bl.Status IN ('BORROWED', 'PARTIAL_RETURN', 'OVERDUE')
              AND bl.ExpectedReturnDate IS NOT NULL
              AND bl.ExpectedReturnDate < CAST(SYSUTCDATETIME() AS DATE)

            ORDER BY OccurredAtUtc DESC;
            """;

        return (await conn.QueryAsync<InvAnomalyDto>(
            new CommandDefinition(sql, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();
    }

    // -------------------------------------------------------------------------
    // Internal Query & Transaction Helpers
    // -------------------------------------------------------------------------

    private async Task<IReadOnlyList<InvItemDto>> ListItemsCoreAsync(
        SqlConnection conn,
        string? search,
        int? categoryId,
        string? trackingMode,
        string? fieldScope,
        bool lowStockOnly,
        bool includeInactive,
        int? limit,
        CancellationToken ct,
        int? exactItemId = null)
    {
        var topClause = limit is > 0 ? $"TOP ({Math.Min(limit.Value, 1000)}) " : string.Empty;
        var sql = $"""
            ;WITH BalAgg AS (
                SELECT
                    b.ItemId,
                    ISNULL(SUM(CASE WHEN l.LocationType = 'WAREHOUSE' THEN b.QtyOnHandBase ELSE 0 END), 0) AS WarehouseQtyBase,
                    ISNULL(SUM(CASE WHEN l.LocationType = 'TEAM_VAN' THEN b.QtyOnHandBase ELSE 0 END), 0) AS TeamVansQtyBase,
                    ISNULL(SUM(CASE WHEN l.LocationType IN ('WAREHOUSE', 'TEAM_VAN') THEN b.QtyOnHandBase ELSE 0 END), 0) AS TotalAvailableBase,
                    ISNULL(SUM(CASE WHEN l.LocationType = 'WAREHOUSE' THEN b.TotalStockInBase ELSE 0 END), 0) AS TotalStockInBase
                FROM dbo.InvStockBalances b
                INNER JOIN dbo.InvLocations l ON b.LocationId = l.Id
                GROUP BY b.ItemId
            )
            SELECT {topClause}
                i.Id, i.SkuCode, i.LegacyAppSheetRowId, i.CategoryId,
                c.Code AS CategoryCode, c.Name AS CategoryName,
                i.ItemName, i.ItemDescription, i.DisplayName,
                i.TrackingMode, i.FieldScope, i.StockUnit, i.ConsumeUnit, i.ConversionFactor,
                i.ReorderLevelBase, i.MaxPerOrderThreshold,
                i.DefaultSupplierId, sup.Name AS DefaultSupplierName,
                i.RouterId, r.name AS RouterName,
                i.UnitCost, i.ImageUrl, i.Notes, i.IsActive,
                ISNULL(ba.WarehouseQtyBase, 0) AS WarehouseQtyBase,
                ISNULL(ba.TeamVansQtyBase, 0) AS TeamVansQtyBase,
                ISNULL(ba.TotalAvailableBase, 0) AS TotalAvailableBase,
                CAST(ROUND(ISNULL(ba.TotalAvailableBase, 0) / NULLIF(i.ConversionFactor, 0), 3) AS DECIMAL(14,3)) AS QtyOnHandStockUnits,
                ISNULL(ba.TotalStockInBase, 0) AS TotalStockInBase,
                CAST(CASE WHEN i.ReorderLevelBase > 0 AND ISNULL(ba.TotalAvailableBase, 0) <= i.ReorderLevelBase THEN 1 ELSE 0 END AS BIT) AS IsLowStock,
                CAST(CASE WHEN ISNULL(ba.TotalAvailableBase, 0) <= 0 THEN 1 ELSE 0 END AS BIT) AS IsOutOfStock,
                i.CreatedBy, i.CreatedAtUtc, i.ModifiedBy, i.ModifiedAtUtc
            FROM dbo.InvItems i
            INNER JOIN dbo.InvCategories c ON i.CategoryId = c.Id
            LEFT JOIN dbo.InvSuppliers sup ON i.DefaultSupplierId = sup.Id
            LEFT JOIN dbo.ROUTER r ON i.RouterId = r.id
            LEFT JOIN BalAgg ba ON ba.ItemId = i.Id
            WHERE (@ExactId IS NULL OR i.Id = @ExactId)
              AND (@IncludeInactive = 1 OR i.IsActive = 1)
              AND (@CategoryId IS NULL OR i.CategoryId = @CategoryId)
              AND (@TrackingMode IS NULL OR i.TrackingMode = @TrackingMode)
              AND (@FieldScope IS NULL OR i.FieldScope = @FieldScope)
              AND (@LowStockOnly = 0 OR (i.ReorderLevelBase > 0 AND ISNULL(ba.TotalAvailableBase, 0) <= i.ReorderLevelBase))
              AND (
                  @Search IS NULL
                  OR i.SkuCode LIKE @SearchLike
                  OR i.ItemName LIKE @SearchLike
                  OR i.DisplayName LIKE @SearchLike
                  OR ISNULL(i.ItemDescription, N'') LIKE @SearchLike
                  OR ISNULL(i.LegacyAppSheetRowId, N'') LIKE @SearchLike
              )
            ORDER BY c.SortOrder ASC, i.DisplayName ASC;
            """;

        var trimmedSearch = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        return (await conn.QueryAsync<InvItemDto>(new CommandDefinition(sql, new
        {
            ExactId = exactItemId,
            IncludeInactive = includeInactive ? 1 : 0,
            CategoryId = categoryId,
            TrackingMode = string.IsNullOrWhiteSpace(trackingMode) ? null : trackingMode.Trim().ToUpperInvariant(),
            FieldScope = string.IsNullOrWhiteSpace(fieldScope) ? null : fieldScope.Trim().ToUpperInvariant(),
            LowStockOnly = lowStockOnly ? 1 : 0,
            Search = trimmedSearch,
            SearchLike = trimmedSearch is null ? null : $"%{trimmedSearch}%"
        }, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();
    }

    private async Task<IReadOnlyList<InvStockMovementDto>> ListMovementsCoreAsync(
        SqlConnection conn,
        int? itemId,
        int? locationId,
        string? movementType,
        bool hasVarianceOnly,
        DateTime? fromUtc,
        DateTime? toUtc,
        string? search,
        int? limit,
        CancellationToken ct)
    {
        var take = Math.Clamp(limit ?? 200, 1, 1000);
        var trimmedSearch = string.IsNullOrWhiteSpace(search) ? null : search.Trim();

        var sql = $"""
            SELECT TOP ({take})
                m.Id, m.MovementUid, m.MovementType, m.ItemId, i.SkuCode, i.DisplayName AS ItemDisplayName, i.ConsumeUnit,
                m.FromLocationId, fl.Name AS FromLocationName, m.ToLocationId, tl.Name AS ToLocationName,
                m.QuantityBase, m.QuantityInput, m.InputUnit, m.ReferenceType, m.ReferenceId,
                CASE
                    WHEN m.ReferenceType = 'JOB_ORDER' AND TRY_CAST(m.ReferenceId AS INT) IS NOT NULL
                        THEN COALESCE(jo.AccountNo, jo.ApplicationId, m.ReferenceId)
                    WHEN m.ReferenceType = 'SERVICE_ORDER' AND TRY_CAST(m.ReferenceId AS INT) IS NOT NULL
                        THEN COALESCE(so.accountNumber, m.ReferenceId)
                    ELSE m.ReferenceId
                END AS OrderAccountNo,
                CASE
                    WHEN m.ReferenceType = 'JOB_ORDER' AND TRY_CAST(m.ReferenceId AS INT) IS NOT NULL
                        THEN NULLIF(LTRIM(RTRIM(CONCAT(COALESCE(jo.FirstName, N''), N' ', COALESCE(jo.LastName, N'')))), N'')
                    WHEN m.ReferenceType = 'SERVICE_ORDER' AND TRY_CAST(m.ReferenceId AS INT) IS NOT NULL
                        THEN so.FullName
                    ELSE NULL
                END AS OrderCustomerName,
                m.SupplierId, sup.Name AS SupplierName, m.SerialNumber, m.HasVariance, m.VarianceReason,
                m.Remarks, m.ActorUserId, m.ActorEmail, m.[Source], m.OccurredAtUtc,
                m.BalanceAfterFromBase, m.BalanceAfterToBase,
                CASE
                    WHEN @LocationId IS NOT NULL THEN CASE WHEN m.ToLocationId = @LocationId THEN m.QuantityBase ELSE 0 END
                    ELSE CASE WHEN (m.FromLocationId IS NULL AND m.ToLocationId IS NOT NULL) OR m.MovementType IN ('RETURN_TO_WAREHOUSE', 'TRANSFER_REVERSAL') THEN m.QuantityBase ELSE 0 END
                END AS InQtyBase,
                CASE
                    WHEN @LocationId IS NOT NULL THEN CASE WHEN m.FromLocationId = @LocationId THEN m.QuantityBase ELSE 0 END
                    ELSE CASE WHEN (m.FromLocationId IS NOT NULL AND m.ToLocationId IS NULL) OR m.MovementType IN ('ISSUE_TO_TEAM', 'DEFECTIVE_WRITE_OFF') THEN m.QuantityBase ELSE 0 END
                END AS OutQtyBase,
                CASE
                    WHEN @LocationId IS NOT NULL THEN CASE WHEN m.ToLocationId = @LocationId THEN m.BalanceAfterToBase WHEN m.FromLocationId = @LocationId THEN m.BalanceAfterFromBase ELSE NULL END
                    WHEN m.FromLocationId IS NOT NULL AND m.ToLocationId IS NULL THEN m.BalanceAfterFromBase
                    WHEN m.FromLocationId IS NULL AND m.ToLocationId IS NOT NULL THEN m.BalanceAfterToBase
                    WHEN m.MovementType IN ('ISSUE_TO_TEAM', 'DEFECTIVE_WRITE_OFF') THEN m.BalanceAfterFromBase
                    ELSE m.BalanceAfterToBase
                END AS RunningBalanceBase,
                tf.Id AS TransferFormId
            FROM dbo.InvStockMovements m
            INNER JOIN dbo.InvItems i ON m.ItemId = i.Id
            LEFT JOIN dbo.InvLocations fl ON m.FromLocationId = fl.Id
            LEFT JOIN dbo.InvLocations tl ON m.ToLocationId = tl.Id
            LEFT JOIN dbo.InvSuppliers sup ON m.SupplierId = sup.Id
            LEFT JOIN dbo.InvTransferForms tf ON m.ReferenceType IN ('MTF', 'MTF_CANCEL') AND m.ReferenceId = tf.ReferenceNo
            LEFT JOIN dbo.JobOrder jo ON m.ReferenceType = 'JOB_ORDER' AND TRY_CAST(m.ReferenceId AS INT) = jo.Id
            LEFT JOIN dbo.ServiceOrders so ON m.ReferenceType = 'SERVICE_ORDER' AND TRY_CAST(m.ReferenceId AS INT) = so.id
            WHERE (@ItemId IS NULL OR m.ItemId = @ItemId)
              AND (@LocationId IS NULL OR m.FromLocationId = @LocationId OR m.ToLocationId = @LocationId)
              AND (@MovementType IS NULL OR m.MovementType = @MovementType)
              AND (@HasVarianceOnly = 0 OR m.HasVariance = 1)
              AND (@FromUtc IS NULL OR m.OccurredAtUtc >= @FromUtc)
              AND (@ToUtc IS NULL OR m.OccurredAtUtc <= @ToUtc)
              AND (
                  @Search IS NULL
                  OR i.SkuCode LIKE @SearchLike
                  OR i.DisplayName LIKE @SearchLike
                  OR ISNULL(m.SerialNumber, N'') LIKE @SearchLike
                  OR ISNULL(m.ReferenceId, N'') LIKE @SearchLike
                  OR ISNULL(m.ActorEmail, N'') LIKE @SearchLike
                  OR ISNULL(m.Remarks, N'') LIKE @SearchLike
              )
            ORDER BY m.OccurredAtUtc DESC, m.Id DESC;
            """;

        return (await conn.QueryAsync<InvStockMovementDto>(new CommandDefinition(sql, new
        {
            ItemId = itemId,
            LocationId = locationId,
            MovementType = string.IsNullOrWhiteSpace(movementType) ? null : movementType.Trim().ToUpperInvariant(),
            HasVarianceOnly = hasVarianceOnly ? 1 : 0,
            FromUtc = fromUtc,
            ToUtc = toUtc,
            Search = trimmedSearch,
            SearchLike = trimmedSearch is null ? null : $"%{trimmedSearch}%"
        }, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();
    }

    private async Task<IReadOnlyList<InvOrderMaterialDto>> ListOrderMaterialsCoreAsync(
        SqlConnection conn,
        string? entityType,
        int? entityId,
        int? itemId,
        int? limit,
        CancellationToken ct)
    {
        var topClause = limit is > 0 ? $"TOP ({Math.Min(limit.Value, 500)}) " : string.Empty;
        var sql = $"""
            SELECT {topClause}
                om.Id, om.UsageUid, om.EntityType, om.EntityId,
                CASE WHEN om.EntityType = 'JOB_ORDER' THEN COALESCE(jo.AccountNo, jo.ApplicationId, CAST(om.EntityId AS NVARCHAR(20)))
                     ELSE COALESCE(so.accountNumber, CAST(om.EntityId AS NVARCHAR(20))) END AS OrderReference,
                CASE WHEN om.EntityType = 'JOB_ORDER' THEN NULLIF(LTRIM(RTRIM(CONCAT(COALESCE(jo.FirstName, N''), N' ', COALESCE(jo.LastName, N'')))), N'')
                     ELSE so.FullName END AS CustomerName,
                om.ItemId, i.SkuCode, i.DisplayName AS ItemDisplayName, i.TrackingMode, i.ConsumeUnit,
                om.LocationId, l.Name AS LocationName, om.TeamId, t.Name AS TeamName,
                om.QuantityBase, om.QuantityInput, om.InputUnit, om.PostedQuantityBase, om.SerialNumber,
                om.ActionType, om.Status, om.HasVariance, om.IsAnomaly, om.AnomalyReason, om.Remarks,
                om.RecordedByUserId, om.RecordedByEmail, om.LockedByEmail, om.LockedAtUtc,
                om.[Source], om.RecordedAtUtc, om.ModifiedAtUtc
            FROM dbo.InvOrderMaterials om
            INNER JOIN dbo.InvItems i ON om.ItemId = i.Id
            INNER JOIN dbo.InvLocations l ON om.LocationId = l.Id
            LEFT JOIN dbo.Teams t ON om.TeamId = t.Id
            LEFT JOIN dbo.JobOrder jo ON om.EntityType = 'JOB_ORDER' AND om.EntityId = jo.Id
            LEFT JOIN dbo.ServiceOrders so ON om.EntityType = 'SERVICE_ORDER' AND om.EntityId = so.id
            WHERE (@EntityType IS NULL OR om.EntityType = @EntityType)
              AND (@EntityId IS NULL OR om.EntityId = @EntityId)
              AND (@ItemId IS NULL OR om.ItemId = @ItemId)
            ORDER BY CASE om.Status WHEN 'LOCKED' THEN 0 WHEN 'POSTED' THEN 1 ELSE 2 END, om.RecordedAtUtc DESC, om.Id ASC;
            """;

        return (await conn.QueryAsync<InvOrderMaterialDto>(new CommandDefinition(sql, new
        {
            EntityType = entityType,
            EntityId = entityId,
            ItemId = itemId
        }, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();
    }

    private async Task<IReadOnlyList<InvSerializedUnitDto>> ListSerializedUnitsCoreAsync(
        SqlConnection conn,
        int? itemId,
        string? status,
        int? teamId,
        string? search,
        int? limit,
        CancellationToken ct)
    {
        var take = Math.Clamp(limit ?? 200, 1, 1000);
        var trimmedSearch = string.IsNullOrWhiteSpace(search) ? null : search.Trim();

        var sql = $"""
            SELECT TOP ({take})
                u.Id, u.ItemId, i.SkuCode, i.DisplayName AS ItemDisplayName,
                u.SerialNumber, u.MacAddress, u.Status, u.CurrentLocationId,
                l.Name AS CurrentLocationName, u.CurrentTeamId, t.Name AS CurrentTeamName,
                u.AccountNo, u.LastOrderType, u.LastOrderId, u.SupplierId,
                sup.Name AS SupplierName, u.DeliveryReference,
                u.ReceivedAtUtc, u.IssuedAtUtc, u.InstalledAtUtc, u.PulledOutAtUtc,
                u.Notes, u.ModifiedBy, u.ModifiedAtUtc
            FROM dbo.InvSerializedUnits u
            INNER JOIN dbo.InvItems i ON u.ItemId = i.Id
            LEFT JOIN dbo.InvLocations l ON u.CurrentLocationId = l.Id
            LEFT JOIN dbo.Teams t ON u.CurrentTeamId = t.Id
            LEFT JOIN dbo.InvSuppliers sup ON u.SupplierId = sup.Id
            WHERE (@ItemId IS NULL OR u.ItemId = @ItemId)
              AND (@Status IS NULL OR u.Status = @Status)
              AND (@TeamId IS NULL OR u.CurrentTeamId = @TeamId)
              AND (
                  @Search IS NULL
                  OR u.SerialNumber LIKE @SearchLike
                  OR ISNULL(u.AccountNo, N'') LIKE @SearchLike
                  OR i.SkuCode LIKE @SearchLike
                  OR i.DisplayName LIKE @SearchLike
              )
            ORDER BY u.ModifiedAtUtc DESC, u.Id DESC;
            """;

        return (await conn.QueryAsync<InvSerializedUnitDto>(new CommandDefinition(sql, new
        {
            ItemId = itemId,
            Status = string.IsNullOrWhiteSpace(status) ? null : status.Trim().ToUpperInvariant(),
            TeamId = teamId,
            Search = trimmedSearch,
            SearchLike = trimmedSearch is null ? null : $"%{trimmedSearch}%"
        }, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();
    }

    private async Task<IReadOnlyList<InvBorrowedLogDto>> ListBorrowedLogsCoreAsync(
        SqlConnection conn,
        int? itemId,
        string? status,
        int? teamId,
        bool overdueOnly,
        int? limit,
        CancellationToken ct)
    {
        var take = Math.Clamp(limit ?? 200, 1, 500);
        var sql = $"""
            SELECT TOP ({take})
                bl.Id, bl.ItemId, i.SkuCode, i.DisplayName AS ItemDisplayName, c.Name AS CategoryName,
                bl.AssetTagOrSerial, bl.Quantity, bl.ReturnedQuantity,
                bl.BorrowerTeamId, t.Name AS BorrowerTeamName,
                bl.BorrowerUserId,
                NULLIF(LTRIM(RTRIM(CONCAT(COALESCE(u.fname, N''), N' ', COALESCE(u.lname, N'')))), N'') AS BorrowerUserName,
                bl.IssuedByUserId, bl.IssuedByEmail, bl.IssuedAtUtc, bl.ExpectedReturnDate,
                bl.ReturnedAtUtc, bl.ReturnedCondition, bl.Status,
                CAST(CASE WHEN bl.Status IN ('BORROWED', 'PARTIAL_RETURN', 'OVERDUE')
                           AND bl.ExpectedReturnDate IS NOT NULL
                           AND bl.ExpectedReturnDate < CAST(SYSUTCDATETIME() AS DATE) THEN 1 ELSE 0 END AS BIT) AS IsOverdue,
                bl.Remarks, bl.ModifiedAtUtc
            FROM dbo.InvBorrowedLogs bl
            INNER JOIN dbo.InvItems i ON bl.ItemId = i.Id
            INNER JOIN dbo.InvCategories c ON i.CategoryId = c.Id
            LEFT JOIN dbo.Teams t ON bl.BorrowerTeamId = t.Id
            LEFT JOIN dbo.[User] u ON bl.BorrowerUserId = u.id
            WHERE (@ItemId IS NULL OR bl.ItemId = @ItemId)
              AND (@Status IS NULL OR bl.Status = @Status)
              AND (@TeamId IS NULL OR bl.BorrowerTeamId = @TeamId)
              AND (@OverdueOnly = 0 OR (
                  bl.Status IN ('BORROWED', 'PARTIAL_RETURN', 'OVERDUE')
                  AND bl.ExpectedReturnDate IS NOT NULL
                  AND bl.ExpectedReturnDate < CAST(SYSUTCDATETIME() AS DATE)
              ))
            ORDER BY IsOverdue DESC, bl.IssuedAtUtc DESC, bl.Id DESC;
            """;

        return (await conn.QueryAsync<InvBorrowedLogDto>(new CommandDefinition(sql, new
        {
            ItemId = itemId,
            Status = string.IsNullOrWhiteSpace(status) ? null : status.Trim().ToUpperInvariant(),
            TeamId = teamId,
            OverdueOnly = overdueOnly ? 1 : 0
        }, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();
    }

    private async Task<IReadOnlyList<InvDefectiveLogDto>> ListDefectiveLogsCoreAsync(
        SqlConnection conn,
        int? itemId,
        string? disposition,
        int? limit,
        CancellationToken ct)
    {
        var take = Math.Clamp(limit ?? 200, 1, 500);
        var sql = $"""
            SELECT TOP ({take})
                d.Id, d.ItemId, i.SkuCode, i.DisplayName AS ItemDisplayName, i.ConsumeUnit,
                d.SerializedUnitId, d.SerialNumber, d.QuantityBase, d.SourceType, d.SourceOrderType, d.SourceOrderId,
                d.ReportedByUserId, d.ReportedByEmail, d.Reason, d.Disposition, d.RmaReference,
                d.PhotoUrl, d.ResolutionNotes, d.CreatedAtUtc, d.ResolvedAtUtc, d.ResolvedByEmail
            FROM dbo.InvDefectiveLogs d
            INNER JOIN dbo.InvItems i ON d.ItemId = i.Id
            WHERE (@ItemId IS NULL OR d.ItemId = @ItemId)
              AND (@Disposition IS NULL OR d.Disposition = @Disposition)
            ORDER BY CASE d.Disposition WHEN 'PENDING_INSPECTION' THEN 0 WHEN 'QUARANTINE' THEN 1 WHEN 'SENT_RMA' THEN 2 ELSE 3 END, d.CreatedAtUtc DESC, d.Id DESC;
            """;

        return (await conn.QueryAsync<InvDefectiveLogDto>(new CommandDefinition(sql, new
        {
            ItemId = itemId,
            Disposition = string.IsNullOrWhiteSpace(disposition) ? null : disposition.Trim().ToUpperInvariant()
        }, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();
    }

    private async Task<long> UpsertOrderMaterialLineTxAsync(
        SqlConnection conn,
        SqlTransaction tx,
        string usageUid,
        string entityType,
        int entityId,
        string? accountNo,
        int itemId,
        int locationId,
        int? teamId,
        bool teamFallback,
        decimal quantityInput,
        string? inputUnit,
        string? serialNumber,
        string? actionType,
        string? requestedStatus,
        string? remarks,
        int? effectiveUserId,
        InventoryActorContext actor,
        CancellationToken ct)
    {
        var existing = await conn.QueryFirstOrDefaultAsync<ExistingOrderLineRow>(new CommandDefinition("""
            SELECT Id, UsageUid, ItemId, LocationId, TeamId, QuantityBase, PostedQuantityBase, SerialNumber, ActionType, Status, HasVariance
            FROM dbo.InvOrderMaterials WITH (UPDLOCK, HOLDLOCK)
            WHERE UsageUid = @UsageUid;
            """, new { UsageUid = usageUid }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        if (existing is not null && itemId > 0 && existing.ItemId != itemId && existing.PostedQuantityBase > 0)
        {
            throw new InventoryOperationException(400, "ITEM_CHANGE_NOT_SUPPORTED",
                "Cannot change ItemId on an existing posted UsageUid; reverse and create a new line.");
        }

        var effectiveItemId = itemId > 0 ? itemId : existing?.ItemId ?? 0;
        var item = await LoadItemMetaLockedAsync(conn, tx, effectiveItemId, ct)
            ?? throw new InventoryOperationException(404, "ITEM_NOT_FOUND", $"Item #{effectiveItemId} not found.");

        var normalizedAction = NormalizeActionType(actionType ?? existing?.ActionType ?? (item.TrackingMode == "SERIALIZED_CPE" ? "INSTALLED" : "CONSUMED"));
        var normalizedUnit = NormalizeUnit(inputUnit, item.ConsumeUnit);
        var requestedReversed = string.Equals(requestedStatus?.Trim(), "REVERSED", StringComparison.OrdinalIgnoreCase);

        if (quantityInput < 0)
        {
            throw new InventoryOperationException(400, "NEGATIVE_QTY", "Quantity cannot be negative.");
        }

        var cleanSn = TrimOrNull(serialNumber, 128) ?? existing?.SerialNumber;
        var effectiveQtyInput = requestedReversed ? 0m : quantityInput;
        var newQtyBase = ToBaseQuantity(effectiveQtyInput, normalizedUnit, item);

        var effectiveLocationId = existing?.LocationId ?? locationId;
        var effectiveTeamId = existing?.TeamId ?? teamId;

        if (normalizedAction == "PULLED_OUT")
        {
            var statusOut = (requestedReversed || newQtyBase <= 0) ? "REVERSED" : "POSTED";
            if (!string.IsNullOrWhiteSpace(cleanSn) && statusOut == "POSTED")
            {
                await RecordPulloutSerialTxAsync(conn, tx, item.Id, cleanSn, effectiveLocationId, effectiveTeamId, accountNo, entityType, entityId, actor, ct);
                var existingRecovery = await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
                    SELECT COUNT(1) FROM dbo.InvStockMovements
                    WHERE MovementType = 'PULLOUT_RECOVERY' AND ReferenceType = @EntityType AND ReferenceId = @RefId AND UPPER(SerialNumber) = UPPER(@Sn);
                    """, new { EntityType = entityType, RefId = entityId.ToString(CultureInfo.InvariantCulture), Sn = cleanSn },
                    transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

                if (existingRecovery == 0)
                {
                    await InsertMovementTxAsync(
                        conn, tx, "PULLOUT_RECOVERY", item.Id, null, effectiveLocationId,
                        1m, 1m, "PCS", entityType, entityId.ToString(CultureInfo.InvariantCulture),
                        null, cleanSn, false, null, TrimOrNull(remarks, 500) ?? "Modem pulled out on Service Order", actor, ct);
                }
            }

            return await SaveOrderMaterialRowTxAsync(
                conn, tx, existing?.Id, usageUid, entityType, entityId, item.Id,
                effectiveLocationId, effectiveTeamId, newQtyBase, effectiveQtyInput, normalizedUnit,
                postedQtyBase: 0m, cleanSn, normalizedAction, statusOut,
                hasVariance: false, isAnomaly: false, anomalyReason: null,
                TrimOrNull(remarks, 500), effectiveUserId, actor, ct);
        }

        // CONSUMED or INSTALLED -> delta adjustment on InvStockBalances
        var previousPosted = existing?.PostedQuantityBase ?? 0m;
        var delta = newQtyBase - previousPosted;
        var hasVariance = (delta == 0 && existing is not null) ? existing.HasVariance : teamFallback;

        if (delta != 0)
        {
            var bal = await EnsureBalanceRowLockedAsync(conn, tx, effectiveLocationId, effectiveTeamId, item.Id, ct);
            var newBalance = bal.QtyOnHandBase - delta;
            if (newBalance < 0)
            {
                hasVariance = true;
            }

            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.InvStockBalances
                SET QtyOnHandBase = @NewBalance, LastMovementAtUtc = SYSUTCDATETIME(), ModifiedAtUtc = SYSUTCDATETIME()
                WHERE Id = @Id;
                """, new { bal.Id, NewBalance = newBalance }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

            var moveType = delta > 0 ? "ORDER_USAGE" : "ORDER_USAGE_REVERSAL";
            string? varReason = newBalance < 0
                ? $"Team van stock negative ({newBalance} {item.ConsumeUnit}) after {entityType} #{entityId}"
                : (teamFallback ? "Order has no assigned team; deducted from Main Warehouse" : null);

            await InsertMovementTxAsync(
                conn, tx, moveType, item.Id,
                fromLocationId: delta > 0 ? effectiveLocationId : null,
                toLocationId: delta < 0 ? effectiveLocationId : null,
                quantityBase: Math.Abs(delta),
                quantityInput: Math.Abs(delta),
                inputUnit: item.ConsumeUnit,
                referenceType: entityType,
                referenceId: entityId.ToString(CultureInfo.InvariantCulture),
                supplierId: null,
                serialNumber: cleanSn,
                hasVariance: hasVariance,
                varianceReason: varReason,
                remarks: TrimOrNull(remarks, 500),
                actor,
                ct,
                balanceAfterFromBase: delta > 0 ? newBalance : null,
                balanceAfterToBase: delta < 0 ? newBalance : null);
        }

        if (!string.IsNullOrWhiteSpace(cleanSn))
        {
            if (newQtyBase > 0 && !requestedReversed)
            {
                var snVariance = await InstallSerialFromOrderTxAsync(conn, tx, item.Id, cleanSn, effectiveTeamId, accountNo, entityType, entityId, actor, ct);
                if (snVariance)
                {
                    hasVariance = true;
                }
            }
            else if (delta < 0 && newQtyBase == 0)
            {
                await RevertSerialOnOrderReversalTxAsync(conn, tx, cleanSn, effectiveLocationId, effectiveTeamId, entityType, entityId, actor, ct);
            }
        }

        var isAnomaly = false;
        string? anomalyReason = null;
        if (!requestedReversed && item.MaxPerOrderThreshold.HasValue && newQtyBase > item.MaxPerOrderThreshold.Value)
        {
            isAnomaly = true;
            anomalyReason = $"Logged {newQtyBase} {item.ConsumeUnit} exceeds threshold {item.MaxPerOrderThreshold.Value} {item.ConsumeUnit}";
        }

        var finalStatus = (requestedReversed || newQtyBase <= 0) ? "REVERSED" : "POSTED";
        return await SaveOrderMaterialRowTxAsync(
            conn, tx, existing?.Id, usageUid, entityType, entityId, item.Id,
            effectiveLocationId, effectiveTeamId, newQtyBase, effectiveQtyInput, normalizedUnit,
            postedQtyBase: newQtyBase, cleanSn, normalizedAction, finalStatus,
            hasVariance, isAnomaly, anomalyReason, TrimOrNull(remarks, 500), effectiveUserId, actor, ct);
    }

    private async Task<long> SaveOrderMaterialRowTxAsync(
        SqlConnection conn,
        SqlTransaction tx,
        long? existingId,
        string usageUid,
        string entityType,
        int entityId,
        int itemId,
        int locationId,
        int? teamId,
        decimal quantityBase,
        decimal quantityInput,
        string inputUnit,
        decimal postedQtyBase,
        string? serialNumber,
        string actionType,
        string status,
        bool hasVariance,
        bool isAnomaly,
        string? anomalyReason,
        string? remarks,
        int? recordedByUserId,
        InventoryActorContext actor,
        CancellationToken ct)
    {
        if (existingId.HasValue)
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.InvOrderMaterials
                SET ItemId = @ItemId, LocationId = @LocationId, TeamId = @TeamId,
                    QuantityBase = @QtyBase, QuantityInput = @QtyInput, InputUnit = @InputUnit,
                    PostedQuantityBase = @PostedQtyBase, SerialNumber = @SerialNumber,
                    ActionType = @ActionType, Status = @Status,
                    HasVariance = @HasVariance, IsAnomaly = @IsAnomaly, AnomalyReason = @AnomalyReason,
                    Remarks = COALESCE(@Remarks, Remarks),
                    ModifiedAtUtc = SYSUTCDATETIME()
                WHERE Id = @Id;
                """, new
            {
                Id = existingId.Value,
                ItemId = itemId,
                LocationId = locationId,
                TeamId = teamId,
                QtyBase = quantityBase,
                QtyInput = quantityInput,
                InputUnit = inputUnit,
                PostedQtyBase = postedQtyBase,
                SerialNumber = serialNumber,
                ActionType = actionType,
                Status = status,
                HasVariance = hasVariance ? 1 : 0,
                IsAnomaly = isAnomaly ? 1 : 0,
                AnomalyReason = anomalyReason,
                Remarks = remarks
            }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

            return existingId.Value;
        }

        return await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
            INSERT INTO dbo.InvOrderMaterials (
                UsageUid, EntityType, EntityId, ItemId, LocationId, TeamId,
                QuantityBase, QuantityInput, InputUnit, PostedQuantityBase,
                SerialNumber, ActionType, Status, HasVariance, IsAnomaly, AnomalyReason,
                Remarks, RecordedByUserId, RecordedByEmail, [Source]
            )
            OUTPUT INSERTED.Id
            VALUES (
                @UsageUid, @EntityType, @EntityId, @ItemId, @LocationId, @TeamId,
                @QtyBase, @QtyInput, @InputUnit, @PostedQtyBase,
                @SerialNumber, @ActionType, @Status, @HasVariance, @IsAnomaly, @AnomalyReason,
                @Remarks, @UserId, @UserEmail, @Source
            );
            """, new
        {
            UsageUid = usageUid,
            EntityType = entityType,
            EntityId = entityId,
            ItemId = itemId,
            LocationId = locationId,
            TeamId = teamId,
            QtyBase = quantityBase,
            QtyInput = quantityInput,
            InputUnit = inputUnit,
            PostedQtyBase = postedQtyBase,
            SerialNumber = serialNumber,
            ActionType = actionType,
            Status = status,
            HasVariance = hasVariance ? 1 : 0,
            IsAnomaly = isAnomaly ? 1 : 0,
            AnomalyReason = anomalyReason,
            Remarks = remarks,
            UserId = recordedByUserId,
            UserEmail = actor.Email ?? actor.FullName,
            actor.Source
        }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
    }

    private async Task MirrorOrderMaterialsToLegacyColumnsTxAsync(
        SqlConnection conn,
        SqlTransaction tx,
        string entityType,
        int entityId,
        InventoryActorContext actor,
        CancellationToken ct)
    {
        var topLines = (await conn.QueryAsync<(string DisplayName, decimal QuantityBase)>(new CommandDefinition("""
            SELECT TOP 10 i.DisplayName, om.QuantityBase
            FROM dbo.InvOrderMaterials om
            INNER JOIN dbo.InvItems i ON om.ItemId = i.Id
            WHERE om.EntityType = @EntityType
              AND om.EntityId = @EntityId
              AND om.Status <> 'REVERSED'
              AND om.ActionType IN ('CONSUMED', 'INSTALLED')
              AND om.QuantityBase > 0
            ORDER BY om.Id ASC;
            """, new { EntityType = entityType, EntityId = entityId },
            transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();

        var p = new DynamicParameters();
        p.Add("EntityId", entityId);

        for (var slot = 1; slot <= 10; slot++)
        {
            if (slot <= topLines.Count)
            {
                var line = topLines[slot - 1];
                p.Add($"Name{slot}", Truncate(line.DisplayName, 255));
                if (entityType == "JOB_ORDER")
                {
                    p.Add($"Qty{slot}", FormatCompactDecimal(line.QuantityBase));
                }
                else
                {
                    p.Add($"Qty{slot}", Convert.ToInt32(Math.Round(line.QuantityBase, MidpointRounding.AwayFromZero)));
                }
            }
            else
            {
                p.Add($"Name{slot}", null, DbType.String);
                p.Add($"Qty{slot}", null, entityType == "JOB_ORDER" ? DbType.String : DbType.Int32);
            }
        }

        var manilaNow = ManilaTime.Now();
        var actorLabel = !string.IsNullOrWhiteSpace(actor.Email)
            ? actor.Email.Trim()
            : (!string.IsNullOrWhiteSpace(actor.FullName) ? actor.FullName.Trim() : null);
        p.Add("ManilaNow", manilaNow, DbType.DateTime);

        if (entityType == "JOB_ORDER")
        {
            p.Add("Actor", TrimOrNull(actorLabel, 255), DbType.String, size: 255);
            const string joUpdateSql = """
                UPDATE dbo.JobOrder
                SET ItemName1 = @Name1, ItemQuantity1 = @Qty1,
                    ItemName2 = @Name2, ItemQuantity2 = @Qty2,
                    ItemName3 = @Name3, ItemQuantity3 = @Qty3,
                    ItemName4 = @Name4, ItemQuantity4 = @Qty4,
                    ItemName5 = @Name5, ItemQuantity5 = @Qty5,
                    ItemName6 = @Name6, ItemQuantity6 = @Qty6,
                    ItemName7 = @Name7, ItemQuantity7 = @Qty7,
                    ItemName8 = @Name8, ItemQuantity8 = @Qty8,
                    ItemName9 = @Name9, ItemQuantity9 = @Qty9,
                    ItemName10 = @Name10, ItemQuantity10 = @Qty10,
                    ModifiedDate = @ManilaNow,
                    ModifiedBy = COALESCE(NULLIF(@Actor, N''), ModifiedBy)
                WHERE Id = @EntityId;
                """;
            await conn.ExecuteAsync(new CommandDefinition(joUpdateSql, p, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
        }
        else
        {
            p.Add("Actor", TrimOrNull(actorLabel, 100), DbType.String, size: 100);
            const string soUpdateSql = """
                UPDATE dbo.ServiceOrders
                SET ItemName1 = @Name1, ItemQuantity1 = @Qty1,
                    ItemName2 = @Name2, ItemQuantity2 = @Qty2,
                    ItemName3 = @Name3, ItemQuantity3 = @Qty3,
                    ItemName4 = @Name4, ItemQuantity4 = @Qty4,
                    ItemName5 = @Name5, ItemQuantity5 = @Qty5,
                    ItemName6 = @Name6, ItemQuantity6 = @Qty6,
                    ItemName7 = @Name7, ItemQuantity7 = @Qty7,
                    ItemName8 = @Name8, ItemQuantity8 = @Qty8,
                    ItemName9 = @Name9, ItemQuantity9 = @Qty9,
                    ItemName10 = @Name10, ItemQuantity10 = @Qty10,
                    ModifiedDate = @ManilaNow,
                    ModifiedBy = COALESCE(NULLIF(@Actor, N''), ModifiedBy)
                WHERE id = @EntityId;
                """;
            await conn.ExecuteAsync(new CommandDefinition(soUpdateSql, p, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
        }
    }

    // -------------------------------------------------------------------------
    // Serialized Lifecycle Helpers inside SQL Transactions
    // -------------------------------------------------------------------------

    private async Task RegisterOrReceiveSerialInTxAsync(
        SqlConnection conn,
        SqlTransaction tx,
        int itemId,
        string serialNumber,
        int locationId,
        int? teamId,
        int? supplierId,
        string? deliveryRef,
        InventoryActorContext actor,
        CancellationToken ct,
        string targetStatus = "IN_WAREHOUSE")
    {
        var existing = await conn.QueryFirstOrDefaultAsync<(long Id, int ItemId, string Status)>(new CommandDefinition("""
            SELECT Id, ItemId, Status FROM dbo.InvSerializedUnits WITH (UPDLOCK, HOLDLOCK)
            WHERE UPPER(SerialNumber) = UPPER(@Sn);
            """, new { Sn = serialNumber }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        if (existing != default)
        {
            if (existing.Status is "IN_WAREHOUSE" or "ISSUED_TO_TEAM" or "INSTALLED")
            {
                throw new InventoryOperationException(409, "DUPLICATE_SERIAL", $"Serial number '{serialNumber}' is already active in status '{existing.Status}'.");
            }

            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.InvSerializedUnits
                SET ItemId = @ItemId, Status = @Status, CurrentLocationId = @LocId, CurrentTeamId = @TeamId,
                    SupplierId = COALESCE(@SupplierId, SupplierId), DeliveryReference = COALESCE(@DeliveryRef, DeliveryReference),
                    ReceivedAtUtc = SYSUTCDATETIME(), IssuedAtUtc = CASE WHEN @Status = 'ISSUED_TO_TEAM' THEN SYSUTCDATETIME() ELSE IssuedAtUtc END,
                    ModifiedBy = @Actor, ModifiedAtUtc = SYSUTCDATETIME()
                WHERE Id = @Id;
                """, new
            {
                existing.Id,
                ItemId = itemId,
                Status = targetStatus,
                LocId = locationId,
                TeamId = teamId,
                SupplierId = supplierId,
                DeliveryRef = TrimOrNull(deliveryRef, 100),
                Actor = actor.Email ?? "admin"
            }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
            return;
        }

        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO dbo.InvSerializedUnits (
                ItemId, SerialNumber, Status, CurrentLocationId, CurrentTeamId,
                SupplierId, DeliveryReference, IssuedAtUtc, ModifiedBy
            )
            VALUES (
                @ItemId, @Sn, @Status, @LocId, @TeamId,
                @SupplierId, @DeliveryRef,
                CASE WHEN @Status = 'ISSUED_TO_TEAM' THEN SYSUTCDATETIME() ELSE NULL END,
                @Actor
            );
            """, new
        {
            ItemId = itemId,
            Sn = serialNumber,
            Status = targetStatus,
            LocId = locationId,
            TeamId = teamId,
            SupplierId = supplierId,
            DeliveryRef = TrimOrNull(deliveryRef, 100),
            Actor = actor.Email ?? "admin"
        }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
    }

    private async Task IssueSerialToTeamTxAsync(
        SqlConnection conn,
        SqlTransaction tx,
        int itemId,
        string serialNumber,
        int sourceLocationId,
        int vanLocationId,
        int teamId,
        InventoryActorContext actor,
        CancellationToken ct)
    {
        var existing = await conn.QueryFirstOrDefaultAsync<(long Id, int ItemId, string Status, int? CurrentLocationId)>(new CommandDefinition("""
            SELECT Id, ItemId, Status, CurrentLocationId
            FROM dbo.InvSerializedUnits WITH (UPDLOCK, HOLDLOCK)
            WHERE UPPER(SerialNumber) = UPPER(@Sn);
            """, new { Sn = serialNumber }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        if (existing == default)
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO dbo.InvSerializedUnits (ItemId, SerialNumber, Status, CurrentLocationId, CurrentTeamId, IssuedAtUtc, ModifiedBy)
                VALUES (@ItemId, @Sn, 'ISSUED_TO_TEAM', @VanLocId, @TeamId, SYSUTCDATETIME(), @Actor);
                """, new { ItemId = itemId, Sn = serialNumber, VanLocId = vanLocationId, TeamId = teamId, Actor = actor.Email ?? "admin" },
                transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
            return;
        }

        if (existing.ItemId != itemId)
        {
            throw new InventoryOperationException(409, "SERIAL_ITEM_MISMATCH", $"Serial '{serialNumber}' belongs to a different item.");
        }

        if (existing.Status != "IN_WAREHOUSE")
        {
            throw new InventoryOperationException(409, "SERIAL_NOT_AVAILABLE", $"Serial '{serialNumber}' is in status '{existing.Status}' and cannot be issued.");
        }

        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE dbo.InvSerializedUnits
            SET Status = 'ISSUED_TO_TEAM', CurrentLocationId = @VanLocId, CurrentTeamId = @TeamId,
                IssuedAtUtc = SYSUTCDATETIME(), ModifiedBy = @Actor, ModifiedAtUtc = SYSUTCDATETIME()
            WHERE Id = @Id;
            """, new { existing.Id, VanLocId = vanLocationId, TeamId = teamId, Actor = actor.Email ?? "admin" },
            transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
    }

    private async Task ReturnSerialToWarehouseTxAsync(
        SqlConnection conn,
        SqlTransaction tx,
        int itemId,
        string serialNumber,
        int warehouseLocationId,
        InventoryActorContext actor,
        CancellationToken ct)
    {
        var existing = await conn.QueryFirstOrDefaultAsync<(long Id, int ItemId, string Status)>(new CommandDefinition("""
            SELECT Id, ItemId, Status FROM dbo.InvSerializedUnits WITH (UPDLOCK, HOLDLOCK)
            WHERE UPPER(SerialNumber) = UPPER(@Sn);
            """, new { Sn = serialNumber }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        if (existing == default)
        {
            return;
        }

        if (existing.ItemId != itemId)
        {
            throw new InventoryOperationException(409, "SERIAL_ITEM_MISMATCH", $"Serial '{serialNumber}' belongs to a different item.");
        }

        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE dbo.InvSerializedUnits
            SET Status = 'IN_WAREHOUSE', CurrentLocationId = @WhId, CurrentTeamId = NULL,
                ModifiedBy = @Actor, ModifiedAtUtc = SYSUTCDATETIME()
            WHERE Id = @Id;
            """, new { existing.Id, WhId = warehouseLocationId, Actor = actor.Email ?? "admin" },
            transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
    }

    private async Task<bool> InstallSerialFromOrderTxAsync(
        SqlConnection conn,
        SqlTransaction tx,
        int itemId,
        string serialNumber,
        int? teamId,
        string? accountNo,
        string entityType,
        int entityId,
        InventoryActorContext actor,
        CancellationToken ct)
    {
        var existing = await conn.QueryFirstOrDefaultAsync<(long Id, int ItemId, string Status, int? CurrentTeamId, string? LastOrderType, int? LastOrderId)>(new CommandDefinition("""
            SELECT Id, ItemId, Status, CurrentTeamId, LastOrderType, LastOrderId
            FROM dbo.InvSerializedUnits WITH (UPDLOCK, HOLDLOCK)
            WHERE UPPER(SerialNumber) = UPPER(@Sn);
            """, new { Sn = serialNumber }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        if (existing == default)
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO dbo.InvSerializedUnits (
                    ItemId, SerialNumber, Status, CurrentLocationId, CurrentTeamId,
                    AccountNo, LastOrderType, LastOrderId, InstalledAtUtc, Notes, ModifiedBy
                )
                VALUES (
                    @ItemId, @Sn, 'INSTALLED', NULL, NULL,
                    @AccountNo, @OrderType, @OrderId, SYSUTCDATETIME(), N'Auto-registered upon field installation', @Actor
                );
                """, new
            {
                ItemId = itemId,
                Sn = serialNumber,
                AccountNo = TrimOrNull(accountNo, 100),
                OrderType = entityType,
                OrderId = entityId,
                Actor = actor.Email ?? actor.FullName ?? "tech"
            }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
            return true;
        }

        if (existing.Status == "INSTALLED" &&
            string.Equals(existing.LastOrderType, entityType, StringComparison.OrdinalIgnoreCase) &&
            existing.LastOrderId == entityId)
        {
            return false;
        }

        var hadVariance = existing.Status != "ISSUED_TO_TEAM" || (teamId.HasValue && existing.CurrentTeamId != teamId);
        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE dbo.InvSerializedUnits
            SET Status = 'INSTALLED', CurrentLocationId = NULL, CurrentTeamId = NULL,
                AccountNo = COALESCE(@AccountNo, AccountNo), LastOrderType = @OrderType, LastOrderId = @OrderId,
                InstalledAtUtc = SYSUTCDATETIME(), ModifiedBy = @Actor, ModifiedAtUtc = SYSUTCDATETIME()
            WHERE Id = @Id;
            """, new
        {
            existing.Id,
            AccountNo = TrimOrNull(accountNo, 100),
            OrderType = entityType,
            OrderId = entityId,
            Actor = actor.Email ?? actor.FullName ?? "tech"
        }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        return hadVariance;
    }

    private async Task RevertSerialOnOrderReversalTxAsync(
        SqlConnection conn,
        SqlTransaction tx,
        string serialNumber,
        int locationId,
        int? teamId,
        string entityType,
        int entityId,
        InventoryActorContext actor,
        CancellationToken ct)
    {
        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE dbo.InvSerializedUnits
            SET Status = CASE WHEN @TeamId IS NOT NULL THEN 'ISSUED_TO_TEAM' ELSE 'IN_WAREHOUSE' END,
                CurrentLocationId = @LocId,
                CurrentTeamId = @TeamId,
                AccountNo = NULL,
                InstalledAtUtc = NULL,
                ModifiedBy = @Actor,
                ModifiedAtUtc = SYSUTCDATETIME()
            WHERE UPPER(SerialNumber) = UPPER(@Sn)
              AND Status = 'INSTALLED'
              AND LastOrderType = @OrderType
              AND LastOrderId = @OrderId;
            """, new
        {
            Sn = serialNumber,
            LocId = locationId,
            TeamId = teamId,
            OrderType = entityType,
            OrderId = entityId,
            Actor = actor.Email ?? "system"
        }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
    }

    private async Task RecordPulloutSerialTxAsync(
        SqlConnection conn,
        SqlTransaction tx,
        int itemId,
        string serialNumber,
        int locationId,
        int? teamId,
        string? accountNo,
        string entityType,
        int entityId,
        InventoryActorContext actor,
        CancellationToken ct)
    {
        var existing = await conn.QueryFirstOrDefaultAsync<long?>(new CommandDefinition("""
            SELECT Id FROM dbo.InvSerializedUnits WITH (UPDLOCK, HOLDLOCK)
            WHERE UPPER(SerialNumber) = UPPER(@Sn);
            """, new { Sn = serialNumber }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        if (existing.HasValue)
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.InvSerializedUnits
                SET Status = 'PULLED_OUT_IN_TRANSIT',
                    CurrentLocationId = @LocId,
                    CurrentTeamId = @TeamId,
                    LastOrderType = @OrderType,
                    LastOrderId = @OrderId,
                    PulledOutAtUtc = SYSUTCDATETIME(),
                    ModifiedBy = @Actor,
                    ModifiedAtUtc = SYSUTCDATETIME()
                WHERE Id = @Id;
                """, new
            {
                Id = existing.Value,
                LocId = locationId,
                TeamId = teamId,
                OrderType = entityType,
                OrderId = entityId,
                Actor = actor.Email ?? "tech"
            }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
        }
        else
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO dbo.InvSerializedUnits (
                    ItemId, SerialNumber, Status, CurrentLocationId, CurrentTeamId,
                    AccountNo, LastOrderType, LastOrderId, PulledOutAtUtc, Notes, ModifiedBy
                )
                VALUES (
                    @ItemId, @Sn, 'PULLED_OUT_IN_TRANSIT', @LocId, @TeamId,
                    @AccountNo, @OrderType, @OrderId, SYSUTCDATETIME(), N'Captured on Service Order pullout', @Actor
                );
                """, new
            {
                ItemId = itemId,
                Sn = serialNumber,
                LocId = locationId,
                TeamId = teamId,
                AccountNo = TrimOrNull(accountNo, 100),
                OrderType = entityType,
                OrderId = entityId,
                Actor = actor.Email ?? "tech"
            }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
        }
    }

    // -------------------------------------------------------------------------
    // Low-Level DB Helpers
    // -------------------------------------------------------------------------

    private sealed record ItemMetaRow(
        int Id,
        string SkuCode,
        string DisplayName,
        string TrackingMode,
        string StockUnit,
        string ConsumeUnit,
        decimal ConversionFactor,
        decimal? MaxPerOrderThreshold);

    private sealed record LocationRow(int Id, string Code, string Name, string LocationType, int? TeamId);
    private sealed record BalanceRow(long Id, decimal QtyOnHandBase, decimal TotalStockInBase);
    private sealed record OrderHeaderRow(string? OrderReference, string? CustomerName, int? AssignedTeamId, string? AssignedTeamName);
    private sealed record ExistingOrderLineRow(
        long Id,
        string UsageUid,
        int ItemId,
        int LocationId,
        int? TeamId,
        decimal QuantityBase,
        decimal PostedQuantityBase,
        string? SerialNumber,
        string ActionType,
        string Status,
        bool HasVariance);

    private async Task<ItemMetaRow?> LoadItemMetaLockedAsync(SqlConnection conn, SqlTransaction tx, int itemId, CancellationToken ct) =>
        await conn.QueryFirstOrDefaultAsync<ItemMetaRow>(new CommandDefinition("""
            SELECT Id, SkuCode, DisplayName, TrackingMode, StockUnit, ConsumeUnit, ConversionFactor, MaxPerOrderThreshold
            FROM dbo.InvItems
            WHERE Id = @ItemId;
            """, new { ItemId = itemId }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

    private async Task<LocationRow?> LoadLocationAsync(SqlConnection conn, SqlTransaction tx, int locationId, CancellationToken ct) =>
        await conn.QueryFirstOrDefaultAsync<LocationRow>(new CommandDefinition("""
            SELECT Id, Code, Name, LocationType, TeamId FROM dbo.InvLocations WHERE Id = @LocationId;
            """, new { LocationId = locationId }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

    private async Task<LocationRow?> LoadLocationByCodeAsync(SqlConnection conn, SqlTransaction tx, string code, CancellationToken ct) =>
        await conn.QueryFirstOrDefaultAsync<LocationRow>(new CommandDefinition("""
            SELECT Id, Code, Name, LocationType, TeamId FROM dbo.InvLocations WHERE Code = @Code;
            """, new { Code = code }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

    private async Task<LocationRow> EnsureTeamVanLocationTxAsync(SqlConnection conn, SqlTransaction tx, int teamId, CancellationToken ct)
    {
        var existing = await conn.QueryFirstOrDefaultAsync<LocationRow>(new CommandDefinition("""
            SELECT Id, Code, Name, LocationType, TeamId FROM dbo.InvLocations WHERE TeamId = @TeamId;
            """, new { TeamId = teamId }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        if (existing is not null)
        {
            return existing;
        }

        var team = await conn.QueryFirstOrDefaultAsync<(int Id, string Code, string Name, bool IsActive)>(new CommandDefinition("""
            SELECT Id, Code, Name, IsActive FROM dbo.Teams WHERE Id = @TeamId;
            """, new { TeamId = teamId }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        if (team == default)
        {
            throw new InventoryOperationException(404, "TEAM_NOT_FOUND", $"Team #{teamId} not found.");
        }

        var locId = await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
            INSERT INTO dbo.InvLocations (Code, Name, LocationType, TeamId, AllowNegativeOnFieldUsage, IsActive)
            OUTPUT INSERTED.Id
            VALUES (@Code, @Name, 'TEAM_VAN', @TeamId, 1, @IsActive);
            """, new { Code = $"VAN_{team.Code}", Name = $"{team.Name} Van", TeamId = team.Id, team.IsActive },
            transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        return new LocationRow(locId, $"VAN_{team.Code}", $"{team.Name} Van", "TEAM_VAN", team.Id);
    }

    private async Task<BalanceRow> EnsureBalanceRowLockedAsync(
        SqlConnection conn,
        SqlTransaction tx,
        int locationId,
        int? teamId,
        int itemId,
        CancellationToken ct)
    {
        var row = await conn.QueryFirstOrDefaultAsync<BalanceRow>(new CommandDefinition("""
            SELECT Id, QtyOnHandBase, TotalStockInBase
            FROM dbo.InvStockBalances WITH (UPDLOCK, HOLDLOCK)
            WHERE LocationId = @LocationId AND ItemId = @ItemId;
            """, new { LocationId = locationId, ItemId = itemId },
            transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        if (row is not null)
        {
            return row;
        }

        var newId = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
            INSERT INTO dbo.InvStockBalances (LocationId, TeamId, ItemId, QtyOnHandBase, QtyReservedBase, TotalStockInBase)
            OUTPUT INSERTED.Id
            VALUES (@LocationId, @TeamId, @ItemId, 0, 0, 0);
            """, new { LocationId = locationId, TeamId = teamId, ItemId = itemId },
            transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        return new BalanceRow(newId, 0m, 0m);
    }

    private async Task<long> InsertMovementTxAsync(
        SqlConnection conn,
        SqlTransaction tx,
        string movementType,
        int itemId,
        int? fromLocationId,
        int? toLocationId,
        decimal quantityBase,
        decimal quantityInput,
        string inputUnit,
        string? referenceType,
        string? referenceId,
        int? supplierId,
        string? serialNumber,
        bool hasVariance,
        string? varianceReason,
        string? remarks,
        InventoryActorContext actor,
        CancellationToken ct,
        decimal? balanceAfterFromBase = null,
        decimal? balanceAfterToBase = null)
    {
        var movementUid = Guid.NewGuid().ToString("D");
        return await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
            INSERT INTO dbo.InvStockMovements (
                MovementUid, MovementType, ItemId, FromLocationId, ToLocationId,
                QuantityBase, QuantityInput, InputUnit, ReferenceType, ReferenceId,
                SupplierId, SerialNumber, HasVariance, VarianceReason, Remarks,
                ActorUserId, ActorEmail, [Source], BalanceAfterFromBase, BalanceAfterToBase
            )
            OUTPUT INSERTED.Id
            VALUES (
                @MovementUid, @MovementType, @ItemId, @FromLocationId, @ToLocationId,
                @QuantityBase, @QuantityInput, @InputUnit, @ReferenceType, @ReferenceId,
                @SupplierId, @SerialNumber, @HasVariance, @VarianceReason, @Remarks,
                @ActorUserId, @ActorEmail, @Source, @BalanceAfterFromBase, @BalanceAfterToBase
            );
            """, new
        {
            MovementUid = movementUid,
            MovementType = movementType,
            ItemId = itemId,
            FromLocationId = fromLocationId,
            ToLocationId = toLocationId,
            QuantityBase = quantityBase,
            QuantityInput = quantityInput,
            InputUnit = inputUnit,
            ReferenceType = referenceType,
            ReferenceId = TrimOrNull(referenceId, 64),
            SupplierId = supplierId,
            SerialNumber = TrimOrNull(serialNumber, 128),
            HasVariance = hasVariance ? 1 : 0,
            VarianceReason = TrimOrNull(varianceReason, 250),
            Remarks = TrimOrNull(remarks, 500),
            ActorUserId = actor.UserId,
            ActorEmail = actor.Email ?? actor.FullName,
            actor.Source,
            BalanceAfterFromBase = balanceAfterFromBase,
            BalanceAfterToBase = balanceAfterToBase
        }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
    }

    private async Task<IReadOnlyList<InvStockMovementDto>> LoadMovementsByIdsAsync(SqlConnection conn, IReadOnlyList<long> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        return (await conn.QueryAsync<InvStockMovementDto>(new CommandDefinition("""
            SELECT
                m.Id, m.MovementUid, m.MovementType, m.ItemId, i.SkuCode, i.DisplayName AS ItemDisplayName, i.ConsumeUnit,
                m.FromLocationId, fl.Name AS FromLocationName, m.ToLocationId, tl.Name AS ToLocationName,
                m.QuantityBase, m.QuantityInput, m.InputUnit, m.ReferenceType, m.ReferenceId,
                m.SupplierId, sup.Name AS SupplierName, m.SerialNumber, m.HasVariance, m.VarianceReason,
                m.Remarks, m.ActorUserId, m.ActorEmail, m.[Source], m.OccurredAtUtc,
                m.BalanceAfterFromBase, m.BalanceAfterToBase,
                CASE WHEN (m.FromLocationId IS NULL AND m.ToLocationId IS NOT NULL) OR m.MovementType IN ('RETURN_TO_WAREHOUSE', 'TRANSFER_REVERSAL') THEN m.QuantityBase ELSE 0 END AS InQtyBase,
                CASE WHEN (m.FromLocationId IS NOT NULL AND m.ToLocationId IS NULL) OR m.MovementType IN ('ISSUE_TO_TEAM', 'DEFECTIVE_WRITE_OFF') THEN m.QuantityBase ELSE 0 END AS OutQtyBase,
                CASE WHEN m.FromLocationId IS NOT NULL AND m.ToLocationId IS NULL THEN m.BalanceAfterFromBase
                     WHEN m.FromLocationId IS NULL AND m.ToLocationId IS NOT NULL THEN m.BalanceAfterToBase
                     WHEN m.MovementType IN ('ISSUE_TO_TEAM', 'DEFECTIVE_WRITE_OFF') THEN m.BalanceAfterFromBase
                     ELSE m.BalanceAfterToBase END AS RunningBalanceBase,
                tf.Id AS TransferFormId
            FROM dbo.InvStockMovements m
            INNER JOIN dbo.InvItems i ON m.ItemId = i.Id
            LEFT JOIN dbo.InvLocations fl ON m.FromLocationId = fl.Id
            LEFT JOIN dbo.InvLocations tl ON m.ToLocationId = tl.Id
            LEFT JOIN dbo.InvSuppliers sup ON m.SupplierId = sup.Id
            LEFT JOIN dbo.InvTransferForms tf ON m.ReferenceType IN ('MTF', 'MTF_CANCEL') AND m.ReferenceId = tf.ReferenceNo
            WHERE m.Id IN @Ids
            ORDER BY m.Id ASC;
            """, new { Ids = ids }, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct))).AsList();
    }

    private async Task AcquireTransferSeqLockAsync(SqlConnection conn, SqlTransaction tx, CancellationToken ct)
    {
        var rc = await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
            DECLARE @rc INT;
            EXEC @rc = sp_getapplock @Resource = N'InvTransferForm_Seq', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 10000;
            SELECT @rc;
            """, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        if (rc < 0)
        {
            throw new InventoryOperationException(409, "TRANSFER_SEQ_BUSY", "Transfer form sequence is busy; please retry.");
        }
    }

    private async Task<string> GenerateNextMtfReferenceNoAsync(SqlConnection conn, SqlTransaction tx, int year, CancellationToken ct)
    {
        var prefix = $"MTF-{year}-";
        var latest = await conn.QueryFirstOrDefaultAsync<string?>(new CommandDefinition("""
            SELECT TOP 1 ReferenceNo
            FROM dbo.InvTransferForms WITH (UPDLOCK, HOLDLOCK)
            WHERE ReferenceNo LIKE @PrefixLike
            ORDER BY TRY_CAST(SUBSTRING(ReferenceNo, LEN(@Prefix) + 1, 20) AS INT) DESC, Id DESC;
            """, new { Prefix = prefix, PrefixLike = prefix + "%" }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        var next = 1;
        if (!string.IsNullOrWhiteSpace(latest) && latest.Length > prefix.Length)
        {
            if (int.TryParse(latest[prefix.Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var prev) && prev >= 1)
            {
                next = prev + 1;
            }
        }
        return $"{prefix}{next:D4}";
    }

    private async Task<string?> LoadTeamNameAsync(SqlConnection conn, SqlTransaction tx, int teamId, CancellationToken ct) =>
        await conn.QueryFirstOrDefaultAsync<string?>(new CommandDefinition(
            "SELECT Name FROM dbo.Teams WHERE Id = @TeamId;",
            new { TeamId = teamId }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

    private async Task RevertCancelledIssuedSerialTxAsync(
        SqlConnection conn,
        SqlTransaction tx,
        string serialNumber,
        string referenceNo,
        int warehouseLocId,
        InventoryActorContext actor,
        CancellationToken ct)
    {
        var existing = await conn.QueryFirstOrDefaultAsync<(long Id, string Status)>(new CommandDefinition("""
            SELECT Id, Status
            FROM dbo.InvSerializedUnits WITH (UPDLOCK, HOLDLOCK)
            WHERE UPPER(SerialNumber) = UPPER(@Sn);
            """, new { Sn = serialNumber }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        if (existing == default)
        {
            return;
        }

        if (existing.Status == "INSTALLED")
        {
            throw new InventoryOperationException(409, "SERIAL_ALREADY_INSTALLED",
                $"Cannot cancel {referenceNo}: serial '{serialNumber}' has already been installed on a customer order.");
        }

        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE dbo.InvSerializedUnits
            SET Status = 'IN_WAREHOUSE',
                CurrentLocationId = @WhId,
                CurrentTeamId = NULL,
                IssuedAtUtc = NULL,
                ModifiedBy = @Actor,
                ModifiedAtUtc = SYSUTCDATETIME()
            WHERE Id = @Id;
            """, new { existing.Id, WhId = warehouseLocId, Actor = actor.Email ?? "admin" },
            transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
    }

    private static string? BuildTransferMoveRemarks(string? lineRemarks, string? formRemarks, string destinationLabel, List<string> serials)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(destinationLabel))
        {
            parts.Add($"Dest: {destinationLabel.Trim()}");
        }
        if (!string.IsNullOrWhiteSpace(lineRemarks))
        {
            parts.Add(lineRemarks.Trim());
        }
        else if (!string.IsNullOrWhiteSpace(formRemarks))
        {
            parts.Add(formRemarks.Trim());
        }
        if (serials.Count > 1)
        {
            parts.Add($"SNs: {string.Join(", ", serials)}");
        }
        var combined = string.Join(" | ", parts);
        return TrimOrNull(combined, 500);
    }

    private static List<string> ParseSerialJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private async Task<OrderHeaderRow?> LoadOrderHeaderAsync(SqlConnection conn, SqlTransaction? tx, string entityType, int entityId, CancellationToken ct)
    {
        var sql = entityType == "JOB_ORDER"
            ? """
              SELECT
                  COALESCE(NULLIF(jo.AccountNo, N''), NULLIF(jo.ApplicationId, N''), CAST(jo.Id AS NVARCHAR(20))) AS OrderReference,
                  NULLIF(LTRIM(RTRIM(CONCAT(COALESCE(jo.FirstName, N''), N' ', COALESCE(jo.LastName, N'')))), N'') AS CustomerName,
                  jo.AssignedTeamId,
                  t.Name AS AssignedTeamName
              FROM dbo.JobOrder jo
              LEFT JOIN dbo.Teams t ON jo.AssignedTeamId = t.Id
              WHERE jo.Id = @EntityId;
              """
            : """
              SELECT
                  COALESCE(NULLIF(so.accountNumber, N''), CAST(so.id AS NVARCHAR(20))) AS OrderReference,
                  so.FullName AS CustomerName,
                  so.AssignedTeamId,
                  t.Name AS AssignedTeamName
              FROM dbo.ServiceOrders so
              LEFT JOIN dbo.Teams t ON so.AssignedTeamId = t.Id
              WHERE so.id = @EntityId;
              """;

        return await conn.QueryFirstOrDefaultAsync<OrderHeaderRow>(
            new CommandDefinition(sql, new { EntityId = entityId }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
    }

    private async Task AcquireOrderAppLockAsync(SqlConnection conn, SqlTransaction tx, string entityType, int entityId, CancellationToken ct)
    {
        var resource = $"InvOrder_{entityType}_{entityId}";
        var lockResult = await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
            DECLARE @rc INT;
            EXEC @rc = sp_getapplock @Resource = @Resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 10000;
            SELECT @rc;
            """, new { Resource = resource }, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        if (lockResult < 0)
        {
            throw new InventoryOperationException(409, "ORDER_LOCK_TIMEOUT", "Order materials update is busy; please retry.");
        }
    }

    private async Task EnsureOrderNotLockedTxAsync(SqlConnection conn, SqlTransaction tx, string entityType, int entityId, bool isAdminOverride, CancellationToken ct)
    {
        if (isAdminOverride)
        {
            return;
        }

        var lockedCount = await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(1)
            FROM dbo.InvOrderMaterials WITH (UPDLOCK, HOLDLOCK)
            WHERE EntityType = @EntityType AND EntityId = @EntityId AND Status = 'LOCKED';
            """, new { EntityType = entityType, EntityId = entityId },
            transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

        if (lockedCount > 0)
        {
            throw new InventoryOperationException(409, "ORDER_MATERIALS_LOCKED", $"Materials for {entityType} #{entityId} have been locked by Admin.");
        }
    }

    private async Task<(int? TeamId, LocationRow Location, bool TeamFallback)> ResolveOrderTeamAndLocationTxAsync(
        SqlConnection conn,
        SqlTransaction tx,
        string entityType,
        int entityId,
        int? preferredTeamId,
        int? actorUserId,
        CancellationToken ct)
    {
        int? teamId = preferredTeamId;

        if (!teamId.HasValue || teamId.Value <= 0)
        {
            teamId = await conn.QueryFirstOrDefaultAsync<int?>(new CommandDefinition("""
                SELECT TOP 1 wa.TeamId
                FROM dbo.WorkAssignments wa
                INNER JOIN dbo.Teams t ON wa.TeamId = t.Id
                WHERE wa.EntityType = @EntityType AND wa.EntityId = @EntityId
                  AND wa.IsActive = 1 AND wa.AssigneeType = 'TEAM' AND t.IsActive = 1
                ORDER BY wa.IsPrimary DESC, wa.Id ASC;
                """, new { EntityType = entityType, EntityId = entityId },
                transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
        }

        if ((!teamId.HasValue || teamId.Value <= 0) && actorUserId.HasValue && actorUserId.Value > 0)
        {
            teamId = await conn.QueryFirstOrDefaultAsync<int?>(new CommandDefinition("""
                SELECT TOP 1 tm.TeamId
                FROM dbo.TeamMembers tm
                INNER JOIN dbo.Teams t ON tm.TeamId = t.Id
                WHERE tm.UserId = @UserId AND tm.IsActive = 1 AND t.IsActive = 1
                ORDER BY CASE tm.RoleInTeam WHEN N'LEAD' THEN 0 WHEN N'LEADER' THEN 0 ELSE 1 END, tm.TeamId ASC;
                """, new { UserId = actorUserId.Value },
                transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
        }

        if (teamId is > 0)
        {
            var van = await EnsureTeamVanLocationTxAsync(conn, tx, teamId.Value, ct);
            return (teamId.Value, van, false);
        }

        var wh = await LoadLocationByCodeAsync(conn, tx, "MAIN_WAREHOUSE", ct)
            ?? throw new InventoryOperationException(500, "MISSING_WAREHOUSE", "MAIN_WAREHOUSE location missing.");
        return (null, wh, true);
    }

    private static decimal ToBaseQuantity(decimal inputQty, string unit, ItemMetaRow item)
    {
        if (string.Equals(unit, item.ConsumeUnit, StringComparison.OrdinalIgnoreCase))
        {
            return Math.Round(inputQty, 3, MidpointRounding.AwayFromZero);
        }

        if (string.Equals(unit, item.StockUnit, StringComparison.OrdinalIgnoreCase))
        {
            return Math.Round(inputQty * item.ConversionFactor, 3, MidpointRounding.AwayFromZero);
        }

        throw new InventoryOperationException(400, "INVALID_UNIT",
            $"Unit '{unit}' is invalid for {item.DisplayName}. Allowed units: {item.StockUnit}, {item.ConsumeUnit}.");
    }

    private static string? NormalizeEntityType(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        return raw.Trim().Replace('-', '_').ToUpperInvariant() switch
        {
            "JO" or "JOB_ORDER" or "JOBORDER" or "JOB_ORDERS" or "JOBORDERS" => "JOB_ORDER",
            "SO" or "SERVICE_ORDER" or "SERVICEORDER" or "SERVICE_ORDERS" or "SERVICEORDERS" => "SERVICE_ORDER",
            _ => null
        };
    }

    private static string NormalizeActionType(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "CONSUMED";
        }
        return raw.Trim().ToUpperInvariant() switch
        {
            "CONSUMED" => "CONSUMED",
            "INSTALLED" => "INSTALLED",
            "PULLED_OUT" or "PULLEDOUT" => "PULLED_OUT",
            _ => throw new InventoryOperationException(400, "INVALID_ACTION_TYPE", $"Unsupported ActionType '{raw}'.")
        };
    }

    private static string NormalizeUnit(string? raw, string fallback) =>
        string.IsNullOrWhiteSpace(raw) ? fallback : raw.Trim().ToUpperInvariant();

    private static string NormalizeAllowed(string? raw, HashSet<string> allowed, string? fallback, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            if (fallback is not null)
            {
                return fallback;
            }
            throw new InventoryOperationException(400, "INVALID_FIELD", $"{fieldName} is required.");
        }

        var upper = raw.Trim().ToUpperInvariant();
        if (!allowed.Contains(upper))
        {
            throw new InventoryOperationException(400, "INVALID_FIELD", $"Invalid {fieldName}: '{raw}'.");
        }
        return upper;
    }

    private static List<string> NormalizeSerialList(IEnumerable<string>? raw)
    {
        if (raw is null)
        {
            return [];
        }
        return raw
            .Select(s => s?.Trim() ?? string.Empty)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string? TrimOrNull(string? raw, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        var trimmed = raw.Trim();
        return trimmed.Length <= maxLen ? trimmed : trimmed[..maxLen];
    }

    private static string Truncate(string raw, int maxLen) =>
        raw.Length <= maxLen ? raw : raw[..maxLen];

    private static string FormatCompactDecimal(decimal value)
    {
        var rounded = Math.Round(value, 3, MidpointRounding.AwayFromZero);
        return rounded == decimal.Truncate(rounded)
            ? decimal.Truncate(rounded).ToString(CultureInfo.InvariantCulture)
            : rounded.ToString("0.###", CultureInfo.InvariantCulture);
    }

    private async Task EvictCachesAsync(bool evictJobOrders, bool evictServiceOrders, CancellationToken ct)
    {
        await _outputCacheStore.EvictByTagAsync(InventoryCacheTag, ct);
        if (evictJobOrders)
        {
            _snapshotCache.Invalidate("JobOrders");
            await _outputCacheStore.EvictByTagAsync(JobOrdersEndpoints.JobOrdersCacheTag, ct);
        }
        if (evictServiceOrders)
        {
            _snapshotCache.Invalidate("ServiceOrders");
            await _outputCacheStore.EvictByTagAsync(ServiceOrdersEndpoints.ServiceOrdersCacheTag, ct);
        }
    }

    private async Task WriteAuditAsync(
        string entityName,
        string recordId,
        string? recordKey,
        string action,
        InventoryActorContext actor,
        object? payload,
        CancellationToken ct)
    {
        try
        {
            var json = payload is null ? null : System.Text.Json.JsonSerializer.Serialize(payload);
            await _auditWriter.WriteDirectAsync(new AuditLogInsert(
                EntityName: entityName,
                RecordId: recordId,
                RecordKey: recordKey,
                SecondaryKey: null,
                Action: action,
                ChangedFields: null,
                ChangesJson: json,
                ActorId: actor.UserId?.ToString(CultureInfo.InvariantCulture),
                ActorEmail: actor.Email,
                ActorName: actor.FullName,
                Source: actor.Source,
                IpAddress: actor.IpAddress,
                UserAgent: actor.UserAgent,
                OccurredAtUtc: DateTime.UtcNow,
                CaptureMethod: "API_V2"), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Inventory audit write failed for {EntityName} {RecordId}", entityName, recordId);
        }
    }
}
