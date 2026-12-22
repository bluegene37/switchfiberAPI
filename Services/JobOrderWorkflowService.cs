using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Data.SqlClient;
using SwitchReadApi.Audit;
using SwitchReadApi.Common;
using SwitchReadApi.Data;
using SwitchReadApi.Endpoints;
using SwitchReadApi.Infrastructure;

namespace SwitchReadApi.Services;

public sealed record ContractEmailTriggerResult(
    bool Found,
    bool Attempted,
    bool Sent,
    bool AlreadySent,
    string? RecipientEmail,
    string? MessageId,
    string? ContractLink,
    string? SkippedReason,
    string? Error,
    long? LogId = null,
    string? EffectiveRecipient = null,
    bool IsRedirected = false,
    string? AttachmentName = null,
    string? Provider = null)
{
    public string HeaderValue => Sent ? "sent" : Attempted ? "failed" : "skipped";
}

public sealed record ActivatedSubscriberSyncResult(
    bool Found,
    bool Synced,
    int JobOrderId,
    int? BillingDetailsId,
    string? AccountNo,
    string? Username,
    string? PlanName,
    bool BillingCreated,
    bool RadiusCreated,
    string? SkippedReason,
    string? Error);

public sealed record GeneratedContractPdfResult(
    bool Found,
    byte[]? PdfBytes,
    string? FileName,
    string? RecipientEmail,
    string? SubscriberName,
    string? AccountOrRef,
    string? PlanDisplay);

public sealed class JobOrderWorkflowService
{
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _joLocks = new();
    private readonly SqlConnectionFactory _db;
    private readonly JobOrderContractPdfService _pdfService;
    private readonly TransactionalEmailService _emailService;
    private readonly EmailLogWriter _emailLogWriter;
    private readonly WatermarkSnapshotCache _snapshotCache;
    private readonly IOutputCacheStore _outputCacheStore;
    private readonly AuditWriter _auditWriter;
    private readonly ILogger<JobOrderWorkflowService> _logger;

    public JobOrderWorkflowService(
        SqlConnectionFactory db,
        JobOrderContractPdfService pdfService,
        TransactionalEmailService emailService,
        EmailLogWriter emailLogWriter,
        WatermarkSnapshotCache snapshotCache,
        IOutputCacheStore outputCacheStore,
        AuditWriter auditWriter,
        ILogger<JobOrderWorkflowService> logger)
    {
        _db = db;
        _pdfService = pdfService;
        _emailService = emailService;
        _emailLogWriter = emailLogWriter;
        _snapshotCache = snapshotCache;
        _outputCacheStore = outputCacheStore;
        _auditWriter = auditWriter;
        _logger = logger;
    }

    public async Task<GeneratedContractPdfResult> GenerateContractPdfAsync(int jobOrderId, CancellationToken ct)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        var jo = await LoadJobOrderAsync(conn, jobOrderId, ct);
        if (jo is null)
        {
            return new GeneratedContractPdfResult(false, null, null, null, null, null, null);
        }

        var context = await BuildContractContextAsync(conn, jo, ct);
        var pdfBytes = _pdfService.GeneratePdf(context.ContractData);
        var fileName = JobOrderContractPdfService.BuildPdfFilename(context.ContractData);

        return new GeneratedContractPdfResult(
            Found: true,
            PdfBytes: pdfBytes,
            FileName: fileName,
            RecipientEmail: context.ContractData.EmailAddress,
            SubscriberName: JobOrderContractPdfService.BuildPrintedFullName(
                context.ContractData.FirstName,
                context.ContractData.MiddleName,
                context.ContractData.LastName),
            AccountOrRef: !string.IsNullOrWhiteSpace(context.ContractData.AccountNo)
                ? context.ContractData.AccountNo
                : context.ContractData.ApplicationId,
            PlanDisplay: context.PlanDisplay);
    }

    public async Task<ContractEmailTriggerResult> SendContractEmailAsync(
        int jobOrderId,
        bool force,
        ResolvedAuditActor actor,
        string source,
        CancellationToken ct,
        string? recipientEmailOverride = null,
        string? customNote = null,
        string? accountNumberFallback = null,
        string? clientIp = null,
        string? triggerMode = null,
        IReadOnlyList<string>? recipientEmailsOverride = null,
        bool bypassRecipientAllowlist = false)
    {
        var gate = _joLocks.GetOrAdd(jobOrderId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await using var conn = _db.CreateWriteConnection();
            await conn.OpenAsync(ct);

            var jo = await LoadJobOrderAsync(conn, jobOrderId, ct);
            if (jo is null)
            {
                return new ContractEmailTriggerResult(
                    Found: false, Attempted: false, Sent: false, AlreadySent: false,
                    RecipientEmail: null, MessageId: null, ContractLink: null,
                    SkippedReason: $"Job Order {jobOrderId} not found.", Error: null);
            }

            if (!force && !IsContractEligibleStatus(jo.Status))
            {
                return new ContractEmailTriggerResult(
                    Found: true, Attempted: false, Sent: false, AlreadySent: false,
                    RecipientEmail: null, MessageId: null, ContractLink: jo.ContractLink,
                    SkippedReason: "Job Order status is not Activated.", Error: null);
            }

            if (!force &&
                ((!string.IsNullOrWhiteSpace(jo.ContractLink) &&
                  jo.ContractLink.Trim().StartsWith("emailed:", StringComparison.OrdinalIgnoreCase)) ||
                 await HasSentContractEmailLogAsync(conn, jo.Id, ct)))
            {
                return new ContractEmailTriggerResult(
                    Found: true, Attempted: false, Sent: false, AlreadySent: true,
                    RecipientEmail: FirstNonEmpty(jo.ApplicantEmailAddress, IsInternalSwitchFiberEmail(jo.EmailAddress) ? null : jo.EmailAddress),
                    MessageId: null,
                    ContractLink: jo.ContractLink,
                    SkippedReason: "Contract email already sent.",
                    Error: null);
            }

            var context = await BuildContractContextAsync(conn, jo, ct);
            var existingBilling = await FindExistingBillingAsync(
                conn,
                jo.Username,
                FirstNonEmpty(jo.AccountNo, accountNumberFallback),
                ct);

            var hasExplicitList = recipientEmailsOverride is { Count: > 0 };
            var resolvedAccountNo = FirstNonEmpty(jo.AccountNo, accountNumberFallback, existingBilling?.AccountNo);
            var fallbackJoEmail = IsInternalSwitchFiberEmail(jo.EmailAddress) ? null : jo.EmailAddress;
            var recipient = hasExplicitList
                ? string.Join(", ", recipientEmailsOverride!)
                : FirstNonEmpty(
                    recipientEmailOverride,
                    jo.ApplicantEmailAddress,
                    context.AppEmail,
                    existingBilling?.EmailAddress,
                    fallbackJoEmail);

            var effectiveTriggerMode = !string.IsNullOrWhiteSpace(triggerMode)
                ? triggerMode.Trim().ToUpperInvariant()
                : (string.Equals(source, "SYSTEM_JOB", StringComparison.OrdinalIgnoreCase)
                    ? "AUTO"
                    : (force ? "MANUAL" : "AUTO"));

            var subscriberName = JobOrderContractPdfService.BuildPrintedFullName(
                context.ContractData.FirstName,
                context.ContractData.MiddleName,
                context.ContractData.LastName);
            var accountOrRef = FirstNonEmpty(resolvedAccountNo, context.ContractData.ApplicationId, $"JO-{jo.Id}");
            var effectiveSubject = _emailService.FormatEffectiveSubject(
                TransactionalEmailService.BuildContractSubject(accountOrRef));
            var plainBody = TransactionalEmailService.BuildContractPlainText(
                subscriberName,
                accountOrRef,
                context.PlanDisplay,
                customNote);

            if (string.IsNullOrWhiteSpace(recipient))
            {
                const string missingReason = "No subscriber email address on Job Order.";
                var skippedLogId = await _emailLogWriter.TryInsertAsync(
                    new EmailLogInsert(
                        EntityType: "JOB_ORDER",
                        EntityId: jo.Id.ToString(CultureInfo.InvariantCulture),
                        AccountNumber: resolvedAccountNo,
                        JobOrderId: jo.Id,
                        Category: "CONTRACT",
                        RecipientName: subscriberName,
                        RecipientEmail: "(none)",
                        EffectiveRecipient: null,
                        IsRedirected: false,
                        FromEmail: _emailService.ResolveActiveFromEmail(),
                        Subject: effectiveSubject,
                        BodyPreview: EmailLogWriter.BuildBodyPreview(plainBody),
                        BodyText: plainBody,
                        AttachmentName: null,
                        Provider: _emailService.ResolveActiveProviderName(),
                        ProviderMessageId: null,
                        Status: "SKIPPED",
                        ErrorMessage: missingReason,
                        TriggerMode: effectiveTriggerMode,
                        SentByEmail: actor.ActorEmail,
                        SentByName: actor.ActorName,
                        Source: source,
                        ClientIp: clientIp),
                    ct);

                return new ContractEmailTriggerResult(
                    Found: true, Attempted: false, Sent: false, AlreadySent: false,
                    RecipientEmail: null, MessageId: null, ContractLink: jo.ContractLink,
                    SkippedReason: missingReason, Error: null,
                    LogId: skippedLogId,
                    Provider: _emailService.ResolveActiveProviderName());
            }

            var pdfBytes = _pdfService.GeneratePdf(context.ContractData);
            var fileName = JobOrderContractPdfService.BuildPdfFilename(context.ContractData);

            var sendResult = hasExplicitList
                ? await _emailService.SendJobOrderContractAsync(
                    recipientEmailsOverride!,
                    subscriberName,
                    accountOrRef,
                    context.PlanDisplay,
                    pdfBytes,
                    fileName,
                    ct,
                    customNote,
                    bypassAllowlist: bypassRecipientAllowlist)
                : await _emailService.SendJobOrderContractAsync(
                    recipient,
                    subscriberName,
                    accountOrRef,
                    context.PlanDisplay,
                    pdfBytes,
                    fileName,
                    ct,
                    customNote);

            string? updatedLink = jo.ContractLink;
            if (sendResult.Sent)
            {
                var rawMarker = $"emailed:{DateTime.UtcNow:O}|{sendResult.MessageId ?? "ok"}";
                updatedLink = rawMarker.Length > 255 ? rawMarker[..255] : rawMarker;

                const string updateSql = "UPDATE dbo.JobOrder SET ContractLink = @ContractLink WHERE Id = @Id;";
                await conn.ExecuteAsync(new CommandDefinition(
                    updateSql,
                    new { Id = jo.Id, ContractLink = updatedLink },
                    commandTimeout: _db.CommandTimeoutSeconds,
                    cancellationToken: ct));

                await InvalidateCachesAsync(evictJobOrders: true, evictSubscribers: false, ct);

                await _auditWriter.WriteDirectAsync(
                    new AuditLogInsert(
                        EntityName: "JobOrder",
                        RecordId: jo.Id.ToString(CultureInfo.InvariantCulture),
                        RecordKey: jo.ApplicationId,
                        SecondaryKey: resolvedAccountNo,
                        Action: "CONTRACT_EMAILED",
                        ChangedFields: "ContractLink",
                        ChangesJson: JsonSerializer.Serialize(new Dictionary<string, object?>
                        {
                            ["ContractLink"] = new { old = jo.ContractLink, @new = updatedLink },
                            ["RecipientEmail"] = new { old = (string?)null, @new = recipient }
                        }),
                        ActorId: actor.ActorId,
                        ActorEmail: actor.ActorEmail,
                        ActorName: actor.ActorName,
                        Source: source,
                        IpAddress: clientIp,
                        UserAgent: null,
                        OccurredAtUtc: DateTime.UtcNow,
                        CaptureMethod: "API_V2"),
                    ct);
            }

            var logId = await _emailLogWriter.TryInsertAsync(
                new EmailLogInsert(
                    EntityType: "JOB_ORDER",
                    EntityId: jo.Id.ToString(CultureInfo.InvariantCulture),
                    AccountNumber: resolvedAccountNo,
                    JobOrderId: jo.Id,
                    Category: "CONTRACT",
                    RecipientName: subscriberName,
                    RecipientEmail: recipient,
                    EffectiveRecipient: sendResult.EffectiveRecipient,
                    IsRedirected: sendResult.IsRedirected,
                    FromEmail: sendResult.FromEmail ?? _emailService.ResolveActiveFromEmail(),
                    Subject: effectiveSubject,
                    BodyPreview: EmailLogWriter.BuildBodyPreview(plainBody),
                    BodyText: plainBody,
                    AttachmentName: fileName,
                    Provider: sendResult.Provider ?? _emailService.ResolveActiveProviderName(),
                    ProviderMessageId: sendResult.MessageId,
                    Status: EmailLogWriter.MapStatus(sendResult),
                    ErrorMessage: sendResult.Error ?? sendResult.SkippedReason,
                    TriggerMode: effectiveTriggerMode,
                    SentByEmail: actor.ActorEmail,
                    SentByName: actor.ActorName,
                    Source: source,
                    ClientIp: clientIp),
                ct);

            return new ContractEmailTriggerResult(
                Found: true,
                Attempted: sendResult.Attempted,
                Sent: sendResult.Sent,
                AlreadySent: false,
                RecipientEmail: recipient,
                MessageId: sendResult.MessageId,
                ContractLink: updatedLink,
                SkippedReason: sendResult.SkippedReason,
                Error: sendResult.Error,
                LogId: logId,
                EffectiveRecipient: sendResult.EffectiveRecipient,
                IsRedirected: sendResult.IsRedirected,
                AttachmentName: fileName,
                Provider: sendResult.Provider ?? _emailService.ResolveActiveProviderName());
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<ActivatedSubscriberSyncResult> EnsureSubscriberForActivatedJobOrderAsync(
        int jobOrderId,
        ResolvedAuditActor actor,
        string source,
        CancellationToken ct)
    {
        var gate = _joLocks.GetOrAdd(jobOrderId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await using var conn = _db.CreateWriteConnection();
            await conn.OpenAsync(ct);

            var jo = await LoadJobOrderAsync(conn, jobOrderId, ct);
            if (jo is null)
            {
                return new ActivatedSubscriberSyncResult(
                    Found: false, Synced: false, JobOrderId: jobOrderId,
                    BillingDetailsId: null, AccountNo: null, Username: null, PlanName: null,
                    BillingCreated: false, RadiusCreated: false,
                    SkippedReason: $"Job Order {jobOrderId} not found.", Error: null);
            }

            if (!string.Equals(jo.Status?.Trim(), "Activated", StringComparison.OrdinalIgnoreCase))
            {
                return new ActivatedSubscriberSyncResult(
                    Found: true, Synced: false, JobOrderId: jo.Id,
                    BillingDetailsId: null, AccountNo: jo.AccountNo, Username: jo.Username, PlanName: null,
                    BillingCreated: false, RadiusCreated: false,
                    SkippedReason: "Job Order status is not Activated.", Error: null);
            }

            var plans = await LoadPlansAsync(conn, ct);
            var resolvedPlan = ResolvePlan(jo.PlanId, jo.ChoosePlan, plans);

            var joUpdated = false;
            var resolvedPlanIdStr = resolvedPlan is not null
                ? resolvedPlan.Id.ToString(CultureInfo.InvariantCulture)
                : jo.PlanId;
            var planNeedsUpdate = resolvedPlan is not null &&
                !string.Equals(jo.PlanId?.Trim(), resolvedPlanIdStr, StringComparison.Ordinal);

            var username = Truncate(jo.Username, 200);
            var rawAcctNo = jo.AccountNo?.Trim();
            var existingBilling = await FindExistingBillingAsync(conn, username, rawAcctNo, ct);

            var manilaNow = ManilaTime.Now();
            var today = manilaNow.Date;
            var resolvedDateInstalled = jo.DateInstalled ?? jo.InstallationDate ?? today;
            var dateInstalledNeedsUpdate = !jo.DateInstalled.HasValue;
            var actorForUpdate = Truncate(FirstNonEmpty(actor.ActorEmail, actor.ActorName), 255);

            var billingCreated = false;
            var billingUpdated = false;
            var billingId = existingBilling?.Id;
            var billingAcctNo = existingBilling?.AccountNo?.Trim();
            string effectiveAccountNo;
            if (IsValidNumericAccountNo(billingAcctNo))
            {
                effectiveAccountNo = billingAcctNo!;
            }
            else if (IsValidNumericAccountNo(rawAcctNo))
            {
                effectiveAccountNo = rawAcctNo!;
            }
            else
            {
                effectiveAccountNo = await AllocateNextAccountNoAsync(conn, ct);
            }

            var planDisplayName = resolvedPlan?.Name ?? FirstNonEmpty(jo.ChoosePlan, jo.PlanId);
            var derivedGroup = DeriveRadiusGroup(planDisplayName);
            var accountNoNeedsUpdate = !string.Equals(jo.AccountNo?.Trim(), effectiveAccountNo, StringComparison.Ordinal);

            if (planNeedsUpdate || dateInstalledNeedsUpdate || accountNoNeedsUpdate)
            {
                var setClauses = new List<string>(6);
                var joParams = new DynamicParameters();
                joParams.Add("Id", jo.Id, DbType.Int32);
                joParams.Add("Now", manilaNow, DbType.DateTime);
                joParams.Add("Actor", actorForUpdate, DbType.String, size: 255);

                if (planNeedsUpdate)
                {
                    setClauses.Add("PlanId = @PlanId");
                    joParams.Add("PlanId", resolvedPlanIdStr, DbType.String, size: 100);
                }

                if (dateInstalledNeedsUpdate)
                {
                    setClauses.Add("DateInstalled = @DateInstalled");
                    setClauses.Add("installationdate = COALESCE(installationdate, @DateInstalled)");
                    joParams.Add("DateInstalled", resolvedDateInstalled, DbType.DateTime);
                }

                if (accountNoNeedsUpdate)
                {
                    setClauses.Add("AccountNo = @AccountNo");
                    joParams.Add("AccountNo", effectiveAccountNo, DbType.String, size: 50);
                }

                setClauses.Add("ModifiedDate = @Now");
                setClauses.Add("ModifiedBy = COALESCE(NULLIF(@Actor, N''), ModifiedBy)");

                var updateJoSql = $"UPDATE dbo.JobOrder SET {string.Join(", ", setClauses)} WHERE Id = @Id;";
                await conn.ExecuteAsync(new CommandDefinition(
                    updateJoSql,
                    joParams,
                    commandTimeout: _db.CommandTimeoutSeconds,
                    cancellationToken: ct));
                joUpdated = true;
            }

            if (existingBilling is not null &&
                !IsValidNumericAccountNo(existingBilling.AccountNo) &&
                IsValidNumericAccountNo(effectiveAccountNo))
            {
                const string healBillingSql = """
                    UPDATE dbo.BILLING_DETAILS
                    SET ACCOUNTNO = @AccountNo,
                        MODIFIEDDATE = @Now,
                        MODIFIEDBY = COALESCE(NULLIF(@Actor, N''), MODIFIEDBY),
                        LastModified = @Now,
                        LastModifiedBy = COALESCE(NULLIF(@Actor, N''), LastModifiedBy)
                    WHERE ID = @Id;
                    """;
                await conn.ExecuteAsync(new CommandDefinition(
                    healBillingSql,
                    new
                    {
                        Id = existingBilling.Id,
                        AccountNo = effectiveAccountNo,
                        Now = manilaNow,
                        Actor = actorForUpdate
                    },
                    commandTimeout: _db.CommandTimeoutSeconds,
                    cancellationToken: ct));
                billingUpdated = true;
            }

            if (existingBilling is null)
            {
                var initialBalance = ParseInstallationFee(jo.InstallationFee);

                var fullName = JobOrderContractPdfService.BuildPrintedFullName(
                    jo.FirstName,
                    jo.MiddleInitial,
                    jo.LastName);
                var email = FirstNonEmpty(jo.ApplicantEmailAddress, jo.EmailAddress);
                var actorName = FirstNonEmpty(actor.ActorEmail, actor.ActorName, jo.ModifiedBy, "System");
                var dateInstalled = resolvedDateInstalled;
                int? billingDay = int.TryParse(jo.BillingDay?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedDay)
                    ? parsedDay
                    : null;

                const string insertBillingSql = """
                    INSERT INTO dbo.BILLING_DETAILS (
                        ACCOUNTNO, DATEINSTALLED, FULLNAME, CONTACTNUMBER, EMAIL_ADDRESS,
                        ADDRESS, LOCATION, [PLAN], PROVIDER, ACCOUNTBALANCE, BALANCEUPDATEDATE,
                        USERNAME, CONNECTIONTYPE, [ROUTER/MODEMSN], IP, LCP, NAP, PORT, VLAN,
                        LCPNAP, STATUS, [GROUP], MODIFIEDBY, MODIFIEDDATE, BILLINGDAY,
                        BILLINGSTATUS, DELIVERYSTATUS, ROUTERMODEL, BARANGAY, CITY, REGION,
                        LCPNAPPORT, USAGETYPE, RENTER, REFERREDBY, SECONDCONTACTNUMBER,
                        ADDRESSCOORDINATES, REFERRERSACCOUNTNUMBER, Created, CreatedBy,
                        LastModified, LastModifiedBy
                    )
                    OUTPUT INSERTED.ID
                    VALUES (
                        @AccountNo, @DateInstalled, @FullName, @ContactNumber, @EmailAddress,
                        @Address, @Location, @Plan, @Provider, @AccountBalance, @BalanceUpdateDate,
                        @Username, @ConnectionType, @RouterModemSn, @Ip, @Lcp, @Nap, @Port, @Vlan,
                        @LcpNap, @Status, @Group, @ModifiedBy, @ModifiedDate, @BillingDay,
                        @BillingStatus, @DeliveryStatus, @RouterModel, @Barangay, @City, @Region,
                        @LcpNapPort, @UsageType, @Renter, @ReferredBy, @SecondContactNumber,
                        @AddressCoordinates, @ReferrersAccountNumber, @Created, @CreatedBy,
                        @LastModified, @LastModifiedBy
                    );
                    """;

                billingId = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                    insertBillingSql,
                    new
                    {
                        AccountNo = string.IsNullOrWhiteSpace(effectiveAccountNo) ? null : effectiveAccountNo,
                        DateInstalled = dateInstalled,
                        FullName = Truncate(fullName, 500),
                        ContactNumber = Truncate(jo.ContactNumber, 100),
                        EmailAddress = Truncate(email, 255),
                        Address = Truncate(jo.Address, 1000),
                        Location = Truncate(jo.Location, 500),
                        Plan = Truncate(planDisplayName, 200),
                        Provider = Truncate(FirstNonEmpty(jo.Provider, "SWITCH"), 200),
                        AccountBalance = initialBalance,
                        BalanceUpdateDate = manilaNow,
                        Username = username,
                        ConnectionType = Truncate(jo.ConnectionType, 100),
                        RouterModemSn = Truncate(jo.ModemRouterSN, 255),
                        Ip = Truncate(jo.Ip, 50),
                        Lcp = Truncate(FirstNonEmpty(jo.LcpId, jo.Lcp), 255),
                        Nap = Truncate(FirstNonEmpty(jo.NapId, jo.Nap), 255),
                        Port = Truncate(FirstNonEmpty(jo.PortId, jo.Port), 100),
                        Vlan = Truncate(FirstNonEmpty(jo.VlanId, jo.Vlan), 100),
                        LcpNap = Truncate(FirstNonEmpty(jo.LcpnapId, jo.Lcnap), 500),
                        Status = "Online",
                        Group = Truncate(derivedGroup, 200),
                        ModifiedBy = Truncate(actorName, 255),
                        ModifiedDate = manilaNow,
                        BillingDay = billingDay,
                        BillingStatus = Truncate(FirstNonEmpty(jo.BillingStatus, "Active"), 100),
                        DeliveryStatus = "Pending",
                        RouterModel = Truncate(jo.RouterModel, 255),
                        Barangay = Truncate(jo.Barangay, 255),
                        City = Truncate(jo.City, 255),
                        Region = Truncate(jo.Region, 255),
                        LcpNapPort = Truncate(FirstNonEmpty(jo.LcpnapportId, jo.Lcpnapport), 500),
                        UsageType = Truncate(jo.UsageType, 100),
                        Renter = Truncate(jo.Renter, 500),
                        ReferredBy = Truncate(jo.ReferredBy, 500),
                        SecondContactNumber = Truncate(jo.SecondContactNumber, 100),
                        AddressCoordinates = Truncate(jo.AddressCoordinates, 255),
                        ReferrersAccountNumber = Truncate(jo.ReferrersAccountNumber, 100),
                        Created = manilaNow,
                        CreatedBy = Truncate(actorName, 255),
                        LastModified = manilaNow,
                        LastModifiedBy = Truncate(actorName, 255)
                    },
                    commandTimeout: _db.CommandTimeoutSeconds,
                    cancellationToken: ct));

                billingCreated = true;
            }

            var radiusCreated = false;
            if (!string.IsNullOrWhiteSpace(username))
            {
                var existingRadiusId = await conn.QueryFirstOrDefaultAsync<string?>(new CommandDefinition(
                    "SELECT TOP 1 id FROM dbo.RadiusUser WHERE name = @Username;",
                    new { Username = username },
                    commandTimeout: 15,
                    cancellationToken: ct));

                if (existingRadiusId is null)
                {
                    var radiusId = await AllocateRadiusIdAsync(conn, jo.Id, effectiveAccountNo, ct);
                    var radiusNow = GetManilaNow();
                    var actorName = Truncate(FirstNonEmpty(actor.ActorEmail, actor.ActorName, jo.ModifiedBy, "System"), 200) ?? "System";

                    const string insertRadiusSql = """
                        INSERT INTO dbo.RadiusUser (
                            id, attributes, disabled, [group], name, otp_secret, password,
                            shared_users, DateCreated, DateModified, ModifiedBy
                        )
                        VALUES (
                            @Id, N'', 0, @Group, @Name, N'', N'',
                            1, @Now, @Now, @ModifiedBy
                        );
                        """;

                    await conn.ExecuteAsync(new CommandDefinition(
                        insertRadiusSql,
                        new
                        {
                            Id = radiusId,
                            Group = Truncate(derivedGroup, 200) ?? string.Empty,
                            Name = Truncate(username, 100) ?? string.Empty,
                            Now = radiusNow,
                            ModifiedBy = actorName
                        },
                        commandTimeout: _db.CommandTimeoutSeconds,
                        cancellationToken: ct));

                    radiusCreated = true;
                }
            }

            if (billingCreated || billingUpdated || radiusCreated || joUpdated)
            {
                await InvalidateCachesAsync(evictJobOrders: true, evictSubscribers: true, ct);
                await _auditWriter.WriteDirectAsync(
                    new AuditLogInsert(
                        EntityName: "JobOrder",
                        RecordId: jo.Id.ToString(CultureInfo.InvariantCulture),
                        RecordKey: jo.ApplicationId,
                        SecondaryKey: effectiveAccountNo,
                        Action: "SUBSCRIBER_SYNCED",
                        ChangedFields: "BillingDetails,RadiusUser",
                        ChangesJson: JsonSerializer.Serialize(new
                        {
                            JoUpdated = joUpdated,
                            BillingCreated = billingCreated,
                            BillingUpdated = billingUpdated,
                            RadiusCreated = radiusCreated
                        }),
                        ActorId: actor.ActorId,
                        ActorEmail: actor.ActorEmail,
                        ActorName: actor.ActorName,
                        Source: source,
                        IpAddress: null,
                        UserAgent: null,
                        OccurredAtUtc: DateTime.UtcNow,
                        CaptureMethod: "API_V2"),
                    ct);
            }

            return new ActivatedSubscriberSyncResult(
                Found: true,
                Synced: true,
                JobOrderId: jo.Id,
                BillingDetailsId: billingId,
                AccountNo: effectiveAccountNo,
                Username: username,
                PlanName: planDisplayName,
                BillingCreated: billingCreated,
                RadiusCreated: radiusCreated,
                SkippedReason: null,
                Error: null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed syncing subscriber for activated JobOrder {JobOrderId}.", jobOrderId);
            return new ActivatedSubscriberSyncResult(
                Found: true,
                Synced: false,
                JobOrderId: jobOrderId,
                BillingDetailsId: null,
                AccountNo: null,
                Username: null,
                PlanName: null,
                BillingCreated: false,
                RadiusCreated: false,
                SkippedReason: null,
                Error: $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<ContractBuildContext> BuildContractContextAsync(SqlConnection conn, JobOrderContractRow jo, CancellationToken ct)
    {
        string? appMiddleName = null;
        string? appEmail = null;

        if (!string.IsNullOrWhiteSpace(jo.ApplicationId))
        {
            const string appSql = """
                SELECT TOP 1
                    MiddleName AS MiddleName,
                    EmailAddress AS EmailAddress
                FROM dbo.Application
                WHERE applicationid = @AppId
                   OR (TRY_CAST(@AppId AS INT) IS NOT NULL AND Id = TRY_CAST(@AppId AS INT));
                """;

            var appRow = await conn.QueryFirstOrDefaultAsync<ApplicationMinimalRow>(new CommandDefinition(
                appSql,
                new { AppId = jo.ApplicationId.Trim() },
                commandTimeout: 10,
                cancellationToken: ct));

            appMiddleName = appRow?.MiddleName;
            appEmail = appRow?.EmailAddress;
        }

        var plans = await LoadPlansAsync(conn, ct);
        var plan = ResolvePlan(jo.PlanId, jo.ChoosePlan, plans);
        var middleName = FirstNonEmpty(appMiddleName, jo.MiddleInitial);
        var email = FirstNonEmpty(
            jo.ApplicantEmailAddress,
            appEmail,
            IsInternalSwitchFiberEmail(jo.EmailAddress) ? null : jo.EmailAddress);
        var signatureBytes = _pdfService.TryLoadSignatureBytes(jo.ClientSignature, jo.Id);
        var planDisplay = plan?.Name ?? FirstNonEmpty(jo.ChoosePlan, jo.PlanId);

        var data = new JobOrderContractData(
            JobOrderId: jo.Id,
            AccountNo: jo.AccountNo,
            ApplicationId: jo.ApplicationId,
            FirstName: jo.FirstName,
            MiddleName: middleName,
            LastName: jo.LastName,
            ContactNumber: jo.ContactNumber,
            SecondContactNumber: jo.SecondContactNumber,
            EmailAddress: email,
            Address: jo.Address,
            Barangay: jo.Barangay,
            City: jo.City,
            Province: jo.Region,
            PlanName: plan?.Name,
            PlanAmount: plan?.Amount,
            ChoosePlan: FirstNonEmpty(jo.ChoosePlan, jo.PlanId),
            DateInstalled: jo.DateInstalled,
            InstallationDate: jo.InstallationDate,
            EndTimeStamp: jo.EndTimeStamp,
            ClientSignatureBytes: signatureBytes);

        return new ContractBuildContext(data, planDisplay, appEmail);
    }

    private static Task<JobOrderContractRow?> LoadJobOrderAsync(SqlConnection conn, int jobOrderId, CancellationToken ct)
    {
        const string sql = """
            SELECT TOP 1
                Id, ApplicationId, AccountNo, FirstName, MiddleInitial, LastName,
                ContactNumber, SecondContactNumber, EmailAddress, ApplicantEmailAddress,
                Address, Location, Barangay, City, Region, PlanId, Choose_Plan AS ChoosePlan,
                Status, ContractLink, ClientSignature, DateInstalled,
                installationdate AS InstallationDate, EndTimeStamp,
                Username, Provider, ConnectionType, ModemRouterSN, Ip,
                LcpId, NapId, PortId, VlanId, LcpnapId, LcpnapportId,
                Lcp, Nap, Port, Vlan, Lcnap, LCPNAPPORT AS Lcpnapport,
                RouterModel, BillingDay, BillingStatus, InstallationFee, UsageType, Renter,
                ReferredBy, ReferrersAccountNumber, AddressCoordinates, ModifiedBy
            FROM dbo.JobOrder
            WHERE Id = @Id;
            """;

        return conn.QueryFirstOrDefaultAsync<JobOrderContractRow>(new CommandDefinition(
            sql,
            new { Id = jobOrderId },
            commandTimeout: 15,
            cancellationToken: ct));
    }

    private static async Task<IReadOnlyList<PlanRow>> LoadPlansAsync(SqlConnection conn, CancellationToken ct)
    {
        const string sql = "SELECT Id, Name, Amount FROM dbo.Plans;";
        var rows = await conn.QueryAsync<PlanRow>(new CommandDefinition(sql, commandTimeout: 10, cancellationToken: ct));
        return rows.AsList();
    }

    private static async Task<ExistingBillingRow?> FindExistingBillingAsync(
        SqlConnection conn,
        string? username,
        string? accountNo,
        CancellationToken ct)
    {
        var hasUser = !string.IsNullOrWhiteSpace(username);
        var hasAcct = !string.IsNullOrWhiteSpace(accountNo);
        if (!hasUser && !hasAcct)
        {
            return null;
        }

        const string sql = """
            SELECT TOP 1
                ID AS Id,
                CAST(ACCOUNTNO AS NVARCHAR(100)) AS AccountNo,
                EMAIL_ADDRESS AS EmailAddress
            FROM dbo.BILLING_DETAILS
            WHERE (@HasUser = 1 AND USERNAME = @Username)
               OR (@HasAcct = 1 AND CAST(ACCOUNTNO AS NVARCHAR(100)) = @AccountNo)
            ORDER BY ID DESC;
            """;

        return await conn.QueryFirstOrDefaultAsync<ExistingBillingRow>(new CommandDefinition(
            sql,
            new
            {
                HasUser = hasUser ? 1 : 0,
                Username = username?.Trim() ?? string.Empty,
                HasAcct = hasAcct ? 1 : 0,
                AccountNo = accountNo?.Trim() ?? string.Empty
            },
            commandTimeout: 15,
            cancellationToken: ct));
    }

    internal static bool IsValidNumericAccountNo(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (trimmed.Length < 9)
        {
            return false;
        }

        foreach (var ch in trimmed)
        {
            if (ch is < '0' or > '9')
            {
                return false;
            }
        }

        return long.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0;
    }

    private static async Task<string> AllocateNextAccountNoAsync(SqlConnection conn, CancellationToken ct)
    {
        const string acquireLockSql = """
            DECLARE @rc INT;
            EXEC @rc = sp_getapplock
                @Resource = N'SwitchFiber:AllocateAccountNo',
                @LockMode = N'Exclusive',
                @LockOwner = N'Session',
                @LockTimeout = 10000;
            SELECT @rc;
            """;

        const string releaseLockSql = """
            IF APPLOCK_MODE(N'public', N'SwitchFiber:AllocateAccountNo', N'Session') <> N'NoLock'
            BEGIN
                EXEC sp_releaseapplock
                    @Resource = N'SwitchFiber:AllocateAccountNo',
                    @LockOwner = N'Session';
            END
            """;

        const string sql = """
            SELECT CASE
                WHEN MAX(v) IS NULL OR MAX(v) < 202300000 THEN 202300000
                ELSE MAX(v)
            END + 1
            FROM (
                SELECT TRY_CAST(ACCOUNTNO AS BIGINT) AS v FROM dbo.BILLING_DETAILS
                UNION ALL
                SELECT TRY_CAST(AccountNo AS BIGINT) AS v FROM dbo.JobOrder
            ) t;
            """;

        var lockAcquired = false;
        try
        {
            var lockResult = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                acquireLockSql,
                commandTimeout: 15,
                cancellationToken: ct));

            if (lockResult < 0)
            {
                throw new InvalidOperationException($"Failed to acquire AccountNo allocation lock (sp_getapplock returned {lockResult}).");
            }

            lockAcquired = true;

            var nextAcct = await conn.ExecuteScalarAsync<long>(new CommandDefinition(
                sql,
                commandTimeout: 15,
                cancellationToken: ct));
            return nextAcct.ToString(CultureInfo.InvariantCulture);
        }
        finally
        {
            if (lockAcquired && conn.State == ConnectionState.Open)
            {
                try
                {
                    await conn.ExecuteAsync(new CommandDefinition(
                        releaseLockSql,
                        commandTimeout: 10,
                        cancellationToken: CancellationToken.None));
                }
                catch
                {
                    // Best-effort release; session lock is cleared when connection resets/closes.
                }
            }
        }
    }

    private static decimal ParseInstallationFee(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return 0m;
        }

        var cleaned = raw
            .Replace("₱", string.Empty, StringComparison.Ordinal)
            .Replace("PHP", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace(",", string.Empty, StringComparison.Ordinal)
            .Trim();

        if (!decimal.TryParse(cleaned, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed) || parsed <= 0m)
        {
            return 0m;
        }

        return decimal.Round(parsed, 2);
    }

    private static async Task<string> AllocateRadiusIdAsync(
        SqlConnection conn,
        int jobOrderId,
        string? effectiveAccountNo,
        CancellationToken ct)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(effectiveAccountNo))
        {
            candidates.Add(Truncate(effectiveAccountNo, 100)!);
        }

        candidates.Add($"jo-{jobOrderId}");
        candidates.Add($"jo-{jobOrderId}-{Guid.NewGuid():N}"[..Math.Min(40, 12 + 32)]);

        foreach (var candidate in candidates)
        {
            var exists = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(1) FROM dbo.RadiusUser WHERE id = @Id;",
                new { Id = candidate },
                commandTimeout: 10,
                cancellationToken: ct));

            if (exists == 0)
            {
                return candidate;
            }
        }

        return Guid.NewGuid().ToString("N");
    }

    private async Task InvalidateCachesAsync(bool evictJobOrders, bool evictSubscribers, CancellationToken ct)
    {
        if (evictJobOrders)
        {
            _snapshotCache.Invalidate("JobOrders");
            await _outputCacheStore.EvictByTagAsync(JobOrdersEndpoints.JobOrdersCacheTag, ct);
        }

        if (evictSubscribers)
        {
            _snapshotCache.Invalidate("BillingDetails");
            _snapshotCache.Invalidate("RadiusUser");
            await _outputCacheStore.EvictByTagAsync(BillingDetailsEndpoints.BillingDetailsCacheTag, ct);
            await _outputCacheStore.EvictByTagAsync(RadiusUserEndpoints.RadiusUserCacheTag, ct);
        }
    }

    public static bool IsInternalSwitchFiberEmail(string? email) =>
        !string.IsNullOrWhiteSpace(email) &&
        email.Trim().EndsWith("@switchfiber.ph", StringComparison.OrdinalIgnoreCase);

    private async Task<bool> HasSentContractEmailLogAsync(SqlConnection conn, int jobOrderId, CancellationToken ct)
    {
        const string sql = """
            SELECT TOP 1 1
            FROM dbo.EmailLogs
            WHERE Category = 'CONTRACT'
              AND Status = 'SENT'
              AND (JobOrderId = @JobOrderId OR (EntityType = 'JOB_ORDER' AND EntityId = @EntityId));
            """;

        try
        {
            var found = await conn.QueryFirstOrDefaultAsync<int?>(
                new CommandDefinition(
                    sql,
                    new
                    {
                        JobOrderId = jobOrderId,
                        EntityId = jobOrderId.ToString(CultureInfo.InvariantCulture)
                    },
                    commandTimeout: _db.CommandTimeoutSeconds,
                    cancellationToken: ct));
            return found.HasValue;
        }
        catch (SqlException ex) when (ex.Number == 208)
        {
            _logger.LogWarning(ex, "dbo.EmailLogs table is unavailable during contract duplicate-send check for JobOrder {JobOrderId}.", jobOrderId);
            return false;
        }
    }

    public static bool IsContractEligibleStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return false;
        }

        return string.Equals(status.Trim(), "Activated", StringComparison.OrdinalIgnoreCase);
    }

    public static PlanRow? ResolvePlan(string? rawPlanId, string? choosePlan, IReadOnlyList<PlanRow> plans)
    {
        if (plans.Count == 0)
        {
            return null;
        }

        var candidates = new[] { rawPlanId, choosePlan }
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v!.Trim());

        foreach (var raw in candidates)
        {
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numericId))
            {
                var byId = plans.FirstOrDefault(p => p.Id == numericId);
                if (byId is not null)
                {
                    return byId;
                }
            }

            var byExact = plans.FirstOrDefault(p => string.Equals(p.Name?.Trim(), raw, StringComparison.OrdinalIgnoreCase));
            if (byExact is not null)
            {
                return byExact;
            }

            var targetCompact = CompactPlanKey(raw);
            if (!string.IsNullOrEmpty(targetCompact))
            {
                foreach (var p in plans)
                {
                    var nameCompact = CompactPlanKey(p.Name);
                    var amountInt = decimal.Round(p.Amount, 0).ToString(CultureInfo.InvariantCulture);
                    if (nameCompact == targetCompact || $"{nameCompact}{amountInt}" == targetCompact)
                    {
                        return p;
                    }
                }
            }

            var digitMatches = Regex.Matches(raw, @"\d+");
            if (digitMatches.Count == 1 && decimal.TryParse(digitMatches[0].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPrice))
            {
                var alphaPrefix = Regex.Replace(targetCompact, @"\d+", string.Empty);
                if (alphaPrefix.Length >= 3)
                {
                    var priceMatch = plans.FirstOrDefault(p =>
                    {
                        if (decimal.Round(p.Amount, 0) != parsedPrice) return false;
                        var planAlpha = Regex.Replace(CompactPlanKey(p.Name), @"\d+", string.Empty);
                        return !string.IsNullOrEmpty(planAlpha) &&
                               (planAlpha.Contains(alphaPrefix, StringComparison.Ordinal) ||
                                alphaPrefix.Contains(planAlpha, StringComparison.Ordinal));
                    });

                    if (priceMatch is not null)
                    {
                        return priceMatch;
                    }
                }
            }
        }

        return null;
    }

    public static string DeriveRadiusGroup(string? planName)
    {
        if (string.IsNullOrWhiteSpace(planName))
        {
            return string.Empty;
        }

        var trimmed = planName.Trim();
        var dashIdx = trimmed.IndexOf('-');
        if (dashIdx > 0)
        {
            return trimmed[..dashIdx].Trim();
        }

        var planIdx = trimmed.IndexOf("Plan", StringComparison.OrdinalIgnoreCase);
        if (planIdx > 0)
        {
            return trimmed[..planIdx].Trim();
        }

        return trimmed;
    }

    private static string CompactPlanKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var lower = value.ToLowerInvariant().Replace("₱", string.Empty).Replace("php", string.Empty);
        lower = Regex.Replace(lower, @"\bplan\b", string.Empty);
        lower = Regex.Replace(lower, @"\bp(?=\d)", string.Empty);
        return Regex.Replace(lower, @"[^a-z0-9]", string.Empty);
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
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    private static DateTime GetManilaNow() => ManilaTime.Now();

    public sealed class PlanRow
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public decimal Amount { get; set; }
    }

    private sealed class ApplicationMinimalRow
    {
        public string? MiddleName { get; set; }
        public string? EmailAddress { get; set; }
    }

    private sealed class ExistingBillingRow
    {
        public int Id { get; set; }
        public string? AccountNo { get; set; }
        public string? EmailAddress { get; set; }
    }

    private sealed record ContractBuildContext(JobOrderContractData ContractData, string? PlanDisplay, string? AppEmail);

    private sealed class JobOrderContractRow
    {
        public int Id { get; set; }
        public string? ApplicationId { get; set; }
        public string? AccountNo { get; set; }
        public string? FirstName { get; set; }
        public string? MiddleInitial { get; set; }
        public string? LastName { get; set; }
        public string? ContactNumber { get; set; }
        public string? SecondContactNumber { get; set; }
        public string? EmailAddress { get; set; }
        public string? ApplicantEmailAddress { get; set; }
        public string? Address { get; set; }
        public string? Location { get; set; }
        public string? Barangay { get; set; }
        public string? City { get; set; }
        public string? Region { get; set; }
        public string? PlanId { get; set; }
        public string? ChoosePlan { get; set; }
        public string? Status { get; set; }
        public string? ContractLink { get; set; }
        public string? ClientSignature { get; set; }
        public DateTime? DateInstalled { get; set; }
        public DateTime? InstallationDate { get; set; }
        public DateTime? EndTimeStamp { get; set; }
        public string? Username { get; set; }
        public string? Provider { get; set; }
        public string? ConnectionType { get; set; }
        public string? ModemRouterSN { get; set; }
        public string? Ip { get; set; }
        public string? LcpId { get; set; }
        public string? NapId { get; set; }
        public string? PortId { get; set; }
        public string? VlanId { get; set; }
        public string? LcpnapId { get; set; }
        public string? LcpnapportId { get; set; }
        public string? Lcp { get; set; }
        public string? Nap { get; set; }
        public string? Port { get; set; }
        public string? Vlan { get; set; }
        public string? Lcnap { get; set; }
        public string? Lcpnapport { get; set; }
        public string? RouterModel { get; set; }
        public string? BillingDay { get; set; }
        public string? BillingStatus { get; set; }
        public string? InstallationFee { get; set; }
        public string? UsageType { get; set; }
        public string? Renter { get; set; }
        public string? ReferredBy { get; set; }
        public string? ReferrersAccountNumber { get; set; }
        public string? AddressCoordinates { get; set; }
        public string? ModifiedBy { get; set; }
    }
}
