using System.Diagnostics.CodeAnalysis;

namespace SwitchReadApi.Audit;

public sealed record AuditEntitySpec(
    string EntityName,
    string SqlTableName,
    string CaptureInstance,
    string PkColumn,
    string? RecordKeyColumn,
    string? SecondaryKeyColumn,
    string[] Aliases,
    string[] CreateActorColumns,
    string[] UpdateActorColumns,
    string OriginSelectColumnsSql,
    bool HasDirectApiV2Writes = false)
{
    public string OriginByIdSql =>
        $"SELECT TOP 1 {OriginSelectColumnsSql} FROM {SqlTableName} WHERE {PkColumn} = @NumericId;";

    public string? OriginByKeySql =>
        RecordKeyColumn is not null
            ? $"SELECT TOP 1 {OriginSelectColumnsSql} FROM {SqlTableName} WHERE {RecordKeyColumn} = @LookupKey;"
            : null;

    public string? OriginBySecondaryKeySql =>
        SecondaryKeyColumn is not null
            ? $"SELECT TOP 1 {OriginSelectColumnsSql} FROM {SqlTableName} WHERE {SecondaryKeyColumn} = @LookupKey;"
            : null;
}

public static class AuditEntityRegistry
{
    private static readonly HashSet<string> JobOrderTechColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        "OnsiteStatus", "OnsiteRemarks", "StartTimeStamp", "EndTimeStamp",
        "SetupImage", "SpeedtestImage", "ClientSignature", "SignedContractImage",
        "BoxReadingImage", "RouterReadingImage", "PortLabelImage", "HouseFront"
    };

    private static readonly HashSet<string> ServiceOrderTechColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        "techModifiedDate", "VisitStatus", "VisitBy", "VisitWith", "VisitRemarks",
        "StartTimeStamp", "StopTimeStamp", "ClientSignature", "Image1", "Image2", "Image3", "Image4",
        "PulloutRouterModel", "PulloutRouterModelSN", "PulloutCPESN"
    };

    public static IReadOnlyList<AuditEntitySpec> All { get; } =
    [
        new(
            EntityName: "Application",
            SqlTableName: "dbo.Application",
            CaptureInstance: "dbo_Application",
            PkColumn: "Id",
            RecordKeyColumn: "applicationid",
            SecondaryKeyColumn: null,
            Aliases: ["Application", "Applications", "app"],
            CreateActorColumns: ["UserEmail", "ModifiedBy"],
            UpdateActorColumns: ["ModifiedBy", "UserEmail"],
            OriginSelectColumnsSql: """
                CAST(Id AS nvarchar(64)) AS RecordId,
                applicationid AS RecordKey,
                CAST(NULL AS nvarchar(100)) AS SecondaryKey,
                NULLIF([Timestamp], N'') AS CreatedAt,
                COALESCE(NULLIF(UserEmail, N''), NULLIF(ModifiedBy, N'')) AS CreatedByRaw,
                NULLIF(ModifiedDate, N'') AS LastModifiedAt,
                COALESCE(NULLIF(ModifiedBy, N''), NULLIF(UserEmail, N'')) AS LastModifiedByRaw,
                CAST(NULL AS nvarchar(150)) AS AssignedByRaw,
                CAST(NULL AS nvarchar(50)) AS AssignedAt
                """),
        new(
            EntityName: "JobOrder",
            SqlTableName: "dbo.JobOrder",
            CaptureInstance: "dbo_JobOrder",
            PkColumn: "Id",
            RecordKeyColumn: "ApplicationId",
            SecondaryKeyColumn: "AccountNo",
            Aliases: ["JobOrder", "JobOrders", "jo"],
            CreateActorColumns: ["ModifiedBy", "VerifiedBy", "Verified_By", "createdBy"],
            UpdateActorColumns: ["ModifiedBy", "AssignedEmail", "VerifiedBy"],
            OriginSelectColumnsSql: """
                CAST(Id AS nvarchar(64)) AS RecordId,
                ApplicationId AS RecordKey,
                AccountNo AS SecondaryKey,
                CONVERT(nvarchar(30), COALESCE(createdDate, TRY_CONVERT(datetime2, LEFT([Timestamp], 19))), 126) AS CreatedAt,
                COALESCE(NULLIF(VerifiedBy, N''), NULLIF(ModifiedBy, N''), CAST(createdBy AS nvarchar(64))) AS CreatedByRaw,
                CONVERT(nvarchar(30), ModifiedDate, 126) AS LastModifiedAt,
                NULLIF(ModifiedBy, N'') AS LastModifiedByRaw,
                NULLIF(AssignedEmail, N'') AS AssignedByRaw,
                CAST(NULL AS nvarchar(50)) AS AssignedAt
                """),
        new(
            EntityName: "ServiceOrders",
            SqlTableName: "dbo.ServiceOrders",
            CaptureInstance: "dbo_ServiceOrders",
            PkColumn: "id",
            RecordKeyColumn: "accountNumber",
            SecondaryKeyColumn: null,
            Aliases: ["ServiceOrders", "ServiceOrder", "so"],
            CreateActorColumns: ["Requestedby", "UserEmail", "ModifiedBy"],
            UpdateActorColumns: ["ModifiedBy", "UserEmail", "assignedBy", "Requestedby"],
            OriginSelectColumnsSql: """
                CAST(id AS nvarchar(64)) AS RecordId,
                accountNumber AS RecordKey,
                CAST(NULL AS nvarchar(100)) AS SecondaryKey,
                CONVERT(nvarchar(30), createdDate, 126) AS CreatedAt,
                COALESCE(NULLIF(Requestedby, N''), NULLIF(UserEmail, N'')) AS CreatedByRaw,
                CONVERT(nvarchar(30), COALESCE(ModifiedDate, techModifiedDate), 126) AS LastModifiedAt,
                COALESCE(NULLIF(ModifiedBy, N''), NULLIF(UserEmail, N'')) AS LastModifiedByRaw,
                NULLIF(assignedBy, N'') AS AssignedByRaw,
                CONVERT(nvarchar(30), assignedDate, 126) AS AssignedAt
                """,
            HasDirectApiV2Writes: true),
        new(
            EntityName: "BillingDetails",
            SqlTableName: "dbo.BILLING_DETAILS",
            CaptureInstance: "dbo_BILLING_DETAILS",
            PkColumn: "ID",
            RecordKeyColumn: "ACCOUNTNO",
            SecondaryKeyColumn: null,
            Aliases: ["BillingDetails", "BILLING_DETAILS", "billing"],
            CreateActorColumns: ["CreatedBy", "MODIFIEDBY", "USEREMAIL"],
            UpdateActorColumns: ["LastModifiedBy", "MODIFIEDBY", "USEREMAIL"],
            OriginSelectColumnsSql: """
                CAST(ID AS nvarchar(64)) AS RecordId,
                ACCOUNTNO AS RecordKey,
                CAST(NULL AS nvarchar(100)) AS SecondaryKey,
                CONVERT(nvarchar(30), DATEINSTALLED, 126) AS CreatedAt,
                COALESCE(NULLIF(CreatedBy, N''), NULLIF(MODIFIEDBY, N''), NULLIF(USEREMAIL, N'')) AS CreatedByRaw,
                CONVERT(nvarchar(30), COALESCE(LastModified, MODIFIEDDATE), 126) AS LastModifiedAt,
                COALESCE(NULLIF(LastModifiedBy, N''), NULLIF(MODIFIEDBY, N''), NULLIF(USEREMAIL, N'')) AS LastModifiedByRaw,
                CAST(NULL AS nvarchar(150)) AS AssignedByRaw,
                CAST(NULL AS nvarchar(50)) AS AssignedAt
                """),
        new(
            EntityName: "Payments",
            SqlTableName: "dbo.Payments",
            CaptureInstance: "dbo_Payments",
            PkColumn: "id",
            RecordKeyColumn: "AccountNo",
            SecondaryKeyColumn: "TransactionID",
            Aliases: ["Payments", "Payment"],
            CreateActorColumns: ["ProcessedBy", "UserEmail", "ModifiedBy"],
            UpdateActorColumns: ["ModifiedBy", "UserEmail", "ProcessedBy"],
            OriginSelectColumnsSql: """
                CAST(id AS nvarchar(64)) AS RecordId,
                AccountNo AS RecordKey,
                TransactionID AS SecondaryKey,
                CONVERT(nvarchar(30), COALESCE(DateProcessed, CAST(PaymentDate AS datetime2)), 126) AS CreatedAt,
                COALESCE(NULLIF(ProcessedBy, N''), NULLIF(UserEmail, N''), NULLIF(ModifiedBy, N'')) AS CreatedByRaw,
                CONVERT(nvarchar(30), ModifiedDate, 126) AS LastModifiedAt,
                COALESCE(NULLIF(ModifiedBy, N''), NULLIF(UserEmail, N'')) AS LastModifiedByRaw,
                CAST(NULL AS nvarchar(150)) AS AssignedByRaw,
                CAST(NULL AS nvarchar(50)) AS AssignedAt
                """),
        new(
            EntityName: "Invoices",
            SqlTableName: "dbo.Invoices",
            CaptureInstance: "dbo_Invoices",
            PkColumn: "Id",
            RecordKeyColumn: "AccountNo",
            SecondaryKeyColumn: "InvoiceNo",
            Aliases: ["Invoices", "Invoice"],
            CreateActorColumns: ["ProcessedBy", "UserEmail", "ModifiedBy"],
            UpdateActorColumns: ["ModifiedBy", "UserEmail", "ProcessedBy"],
            OriginSelectColumnsSql: """
                CAST(Id AS nvarchar(64)) AS RecordId,
                AccountNo AS RecordKey,
                InvoiceNo AS SecondaryKey,
                CONVERT(nvarchar(30), COALESCE(InvoiceDate, DateProcessed), 126) AS CreatedAt,
                COALESCE(NULLIF(ProcessedBy, N''), NULLIF(UserEmail, N''), NULLIF(ModifiedBy, N'')) AS CreatedByRaw,
                CONVERT(nvarchar(30), ModifiedDate, 126) AS LastModifiedAt,
                COALESCE(NULLIF(ModifiedBy, N''), NULLIF(UserEmail, N'')) AS LastModifiedByRaw,
                CAST(NULL AS nvarchar(150)) AS AssignedByRaw,
                CAST(NULL AS nvarchar(50)) AS AssignedAt
                """),
        new(
            EntityName: "Discounts",
            SqlTableName: "dbo.Discounts",
            CaptureInstance: "dbo_Discounts",
            PkColumn: "id",
            RecordKeyColumn: "AccountNo",
            SecondaryKeyColumn: "DiscountID",
            Aliases: ["Discounts", "Discount"],
            CreateActorColumns: ["createdby", "ProcessedBy", "UserEmail", "ModifiedBy"],
            UpdateActorColumns: ["ModifiedBy", "ApprovedBy", "UserEmail", "ProcessedBy"],
            OriginSelectColumnsSql: """
                CAST(id AS nvarchar(64)) AS RecordId,
                AccountNo AS RecordKey,
                DiscountID AS SecondaryKey,
                CONVERT(nvarchar(30), createddate, 126) AS CreatedAt,
                COALESCE(NULLIF(createdby, N''), NULLIF(ProcessedBy, N''), NULLIF(UserEmail, N'')) AS CreatedByRaw,
                CONVERT(nvarchar(30), ModifiedDate, 126) AS LastModifiedAt,
                COALESCE(NULLIF(ModifiedBy, N''), NULLIF(UserEmail, N'')) AS LastModifiedByRaw,
                CAST(NULL AS nvarchar(150)) AS AssignedByRaw,
                CAST(NULL AS nvarchar(50)) AS AssignedAt
                """),
        new(
            EntityName: "Status",
            SqlTableName: "dbo.Status",
            CaptureInstance: "dbo_Status",
            PkColumn: "id",
            RecordKeyColumn: "code",
            SecondaryKeyColumn: null,
            Aliases: ["Status", "Statuses"],
            CreateActorColumns: ["createdby"],
            UpdateActorColumns: ["createdby"],
            OriginSelectColumnsSql: """
                CAST(id AS nvarchar(64)) AS RecordId,
                code AS RecordKey,
                CAST(NULL AS nvarchar(100)) AS SecondaryKey,
                CONVERT(nvarchar(30), createddate, 126) AS CreatedAt,
                NULLIF(createdby, N'') AS CreatedByRaw,
                CAST(NULL AS nvarchar(30)) AS LastModifiedAt,
                CAST(NULL AS nvarchar(150)) AS LastModifiedByRaw,
                CAST(NULL AS nvarchar(150)) AS AssignedByRaw,
                CAST(NULL AS nvarchar(50)) AS AssignedAt
                """,
            HasDirectApiV2Writes: true),
        new(
            EntityName: "LCPNapLocation",
            SqlTableName: "dbo.LCPNapLocation",
            CaptureInstance: "dbo_LCPNapLocation",
            PkColumn: "id",
            RecordKeyColumn: "lcpnap",
            SecondaryKeyColumn: null,
            Aliases: ["LCPNapLocation", "LCPNapLocations"],
            CreateActorColumns: ["modifiedBy", "userEmail"],
            UpdateActorColumns: ["modifiedBy", "userEmail"],
            OriginSelectColumnsSql: """
                CAST(id AS nvarchar(64)) AS RecordId,
                CAST(lcpnap AS nvarchar(100)) AS RecordKey,
                CAST(NULL AS nvarchar(100)) AS SecondaryKey,
                CONVERT(nvarchar(30), modifiedDate, 126) AS CreatedAt,
                COALESCE(NULLIF(modifiedBy, ''), NULLIF(userEmail, '')) AS CreatedByRaw,
                CONVERT(nvarchar(30), modifiedDate, 126) AS LastModifiedAt,
                COALESCE(NULLIF(modifiedBy, ''), NULLIF(userEmail, '')) AS LastModifiedByRaw,
                CAST(NULL AS nvarchar(150)) AS AssignedByRaw,
                CAST(NULL AS nvarchar(50)) AS AssignedAt
                """),
        new(
            EntityName: "Teams",
            SqlTableName: "dbo.Teams",
            CaptureInstance: "dbo_Teams",
            PkColumn: "Id",
            RecordKeyColumn: "Code",
            SecondaryKeyColumn: null,
            Aliases: ["Teams", "Team"],
            CreateActorColumns: ["CreatedBy"],
            UpdateActorColumns: ["ModifiedBy", "CreatedBy"],
            OriginSelectColumnsSql: """
                CAST(Id AS nvarchar(64)) AS RecordId,
                Code AS RecordKey,
                CAST(NULL AS nvarchar(100)) AS SecondaryKey,
                CONVERT(nvarchar(30), CreatedDate, 126) AS CreatedAt,
                NULLIF(CreatedBy, N'') AS CreatedByRaw,
                CONVERT(nvarchar(30), ModifiedDate, 126) AS LastModifiedAt,
                COALESCE(NULLIF(ModifiedBy, N''), NULLIF(CreatedBy, N'')) AS LastModifiedByRaw,
                CAST(NULL AS nvarchar(150)) AS AssignedByRaw,
                CAST(NULL AS nvarchar(50)) AS AssignedAt
                """,
            HasDirectApiV2Writes: true),
        new(
            EntityName: "WorkClockSessions",
            SqlTableName: "dbo.WorkClockSessions",
            CaptureInstance: "dbo_WorkClockSessions",
            PkColumn: "Id",
            RecordKeyColumn: "SessionUid",
            SecondaryKeyColumn: null,
            Aliases: ["WorkClockSessions", "WorkClockSession", "WorkClocks", "WorkClock", "clocks"],
            CreateActorColumns: ["UserId"],
            UpdateActorColumns: ["UserId"],
            OriginSelectColumnsSql: """
                CAST(Id AS nvarchar(64)) AS RecordId,
                SessionUid AS RecordKey,
                CONCAT(EntityType, N':', CAST(EntityId AS nvarchar(20))) AS SecondaryKey,
                CONVERT(nvarchar(30), CreatedAtUtc, 126) AS CreatedAt,
                CAST(UserId AS nvarchar(64)) AS CreatedByRaw,
                CONVERT(nvarchar(30), ModifiedAtUtc, 126) AS LastModifiedAt,
                CAST(UserId AS nvarchar(64)) AS LastModifiedByRaw,
                CAST(NULL AS nvarchar(150)) AS AssignedByRaw,
                CAST(NULL AS nvarchar(50)) AS AssignedAt
                """,
            HasDirectApiV2Writes: true)
    ];

    private static readonly Dictionary<string, AuditEntitySpec> ByName = BuildAliasLookup();

    private static Dictionary<string, AuditEntitySpec> BuildAliasLookup()
    {
        var map = new Dictionary<string, AuditEntitySpec>(StringComparer.OrdinalIgnoreCase);
        foreach (var spec in All)
        {
            map[spec.EntityName] = spec;
            map[spec.CaptureInstance] = spec;
            foreach (var alias in spec.Aliases)
            {
                map[alias] = spec;
            }
        }

        return map;
    }

    public static bool TryResolveEntity(string? rawName, [NotNullWhen(true)] out AuditEntitySpec? spec)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            spec = null;
            return false;
        }

        return ByName.TryGetValue(rawName.Trim(), out spec);
    }

    public static string? ExtractRawActor(
        AuditEntitySpec spec,
        string action,
        IReadOnlyDictionary<string, object?> row,
        IReadOnlyList<string> changedFields)
    {
        if (string.Equals(action, "DELETE", StringComparison.Ordinal))
        {
            return null;
        }

        if (string.Equals(spec.EntityName, "ServiceOrders", StringComparison.Ordinal) &&
            string.Equals(action, "UPDATE", StringComparison.Ordinal) &&
            changedFields.Any(f => string.Equals(f, "AssignedEmail", StringComparison.OrdinalIgnoreCase)) &&
            TryGetNonEmptyString(row, "assignedBy", out var assignedBy))
        {
            return assignedBy;
        }

        var candidates = string.Equals(action, "CREATE", StringComparison.Ordinal)
            ? spec.CreateActorColumns
            : spec.UpdateActorColumns;

        foreach (var col in candidates)
        {
            if (TryGetNonEmptyString(row, col, out var val))
            {
                return val;
            }
        }

        return null;
    }

    public static string ClassifySource(
        AuditEntitySpec spec,
        string action,
        IReadOnlyDictionary<string, object?> row,
        IReadOnlyList<string> changedFields,
        string? resolvedActorEmail)
    {
        if (string.Equals(action, "DELETE", StringComparison.Ordinal))
        {
            return "DATABASE_CDC";
        }

        if (string.Equals(spec.EntityName, "Application", StringComparison.Ordinal))
        {
            if (string.Equals(action, "CREATE", StringComparison.Ordinal) &&
                !TryGetNonEmptyString(row, "ModifiedBy", out _) &&
                !TryGetNonEmptyString(row, "UserEmail", out _))
            {
                return "PUBLIC_WEB";
            }

            return "ADMIN_PORTAL";
        }

        if (string.Equals(spec.EntityName, "JobOrder", StringComparison.Ordinal))
        {
            if (string.Equals(action, "UPDATE", StringComparison.Ordinal) &&
                (changedFields.Any(f => JobOrderTechColumns.Contains(f)) || IsTechActor(resolvedActorEmail)))
            {
                return "MOBILE_TECH_APP";
            }

            return "ADMIN_PORTAL";
        }

        if (string.Equals(spec.EntityName, "ServiceOrders", StringComparison.Ordinal))
        {
            if (string.Equals(action, "UPDATE", StringComparison.Ordinal) &&
                (changedFields.Any(f => string.Equals(f, "techModifiedDate", StringComparison.OrdinalIgnoreCase)) ||
                 (changedFields.Any(f => ServiceOrderTechColumns.Contains(f)) && IsTechActor(resolvedActorEmail))))
            {
                return "MOBILE_TECH_APP";
            }

            return "ADMIN_PORTAL";
        }

        if (string.Equals(spec.EntityName, "LCPNapLocation", StringComparison.Ordinal))
        {
            return IsTechActor(resolvedActorEmail) ? "MOBILE_TECH_APP" : "ADMIN_PORTAL";
        }

        if (string.IsNullOrWhiteSpace(resolvedActorEmail))
        {
            var rawActor = ExtractRawActor(spec, action, row, changedFields);
            if (string.IsNullOrWhiteSpace(rawActor) ||
                rawActor.Equals("system", StringComparison.OrdinalIgnoreCase) ||
                rawActor.Equals("migration", StringComparison.OrdinalIgnoreCase) ||
                rawActor.Equals("auto", StringComparison.OrdinalIgnoreCase))
            {
                return "SYSTEM_JOB";
            }
        }

        return "ADMIN_PORTAL";
    }

    public static bool TryGetNonEmptyString(IReadOnlyDictionary<string, object?> row, string columnName, [NotNullWhen(true)] out string? value)
    {
        if (row.TryGetValue(columnName, out var raw) && raw is not null && raw is not DBNull)
        {
            var s = raw.ToString()?.Trim();
            if (!string.IsNullOrEmpty(s))
            {
                value = s;
                return true;
            }
        }

        value = null;
        return false;
    }

    private static bool IsTechActor(string? actorEmail) =>
        !string.IsNullOrWhiteSpace(actorEmail) &&
        actorEmail.StartsWith("tech", StringComparison.OrdinalIgnoreCase);
}
