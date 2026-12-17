using System.Data;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using SwitchReadApi.Audit;
using SwitchReadApi.Common;
using SwitchReadApi.Configuration;
using SwitchReadApi.Data;
using SwitchReadApi.Models;

namespace SwitchReadApi.Services;

public sealed record EffectiveIntegrationSnapshot(
    EmailOptions Email,
    ResendOptions Resend,
    SmsOptions Sms,
    bool SchemaReady,
    DateTimeOffset LoadedAtUtc,
    IReadOnlyDictionary<string, string> SettingSources,
    IReadOnlyDictionary<string, SecretFieldStateDto> SecretStates,
    IReadOnlySet<string> ProviderKeyErrors,
    IReadOnlyDictionary<string, DateTime> ProviderUpdatedAtUtc,
    IReadOnlyDictionary<string, ProviderHealthDto> HealthChecks);

public sealed record SaveCommunicationsOutcome(
    bool Succeeded,
    CommunicationSettingsResponse? Response,
    IResult? FailureResult);

public sealed class IntegrationConfigStore : IHostedService
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(30);

    private readonly EmailOptions _baseEmail;
    private readonly ResendOptions _baseResend;
    private readonly SmsOptions _baseSms;
    private readonly SqlConnectionFactory _db;
    private readonly IntegrationSecretProtector _protector;
    private readonly AuditWriter _auditWriter;
    private readonly ILogger<IntegrationConfigStore> _logger;
    private readonly string _environmentName;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    private EffectiveIntegrationSnapshot _snapshot;
    private int _bgRefreshRunning;

    public IntegrationConfigStore(
        IOptions<EmailOptions> baseEmail,
        IOptions<ResendOptions> baseResend,
        IOptions<SmsOptions> baseSms,
        SqlConnectionFactory db,
        IntegrationSecretProtector protector,
        AuditWriter auditWriter,
        IHostEnvironment hostEnvironment,
        ILogger<IntegrationConfigStore> logger)
    {
        _baseEmail = CloneEmailOptions(baseEmail.Value);
        _baseResend = CloneResendOptions(baseResend.Value);
        _baseSms = CloneSmsOptions(baseSms.Value);
        _db = db;
        _protector = protector;
        _auditWriter = auditWriter;
        _logger = logger;
        _environmentName = NormalizeEnvironmentName(hostEnvironment.EnvironmentName);
        _snapshot = BuildBaselineSnapshot(schemaReady: false, DateTimeOffset.MinValue);
    }

    public string EnvironmentName => _environmentName;

    public static string NormalizeEnvironmentName(string? raw)
    {
        var trimmed = raw?.Trim();
        if (string.Equals(trimmed, "Staging", StringComparison.OrdinalIgnoreCase))
        {
            return "Staging";
        }

        if (string.Equals(trimmed, "Development", StringComparison.OrdinalIgnoreCase))
        {
            return "Development";
        }

        return "Production";
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await RefreshAsync(cts.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Initial integration config load failed; using startup appsettings fallback.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public EffectiveIntegrationSnapshot GetEffectiveSnapshot()
    {
        var current = Volatile.Read(ref _snapshot);
        if (DateTimeOffset.UtcNow - current.LoadedAtUtc > CacheTtl &&
            Interlocked.CompareExchange(ref _bgRefreshRunning, 1, 0) == 0)
        {
            _ = RefreshInBackgroundAsync();
        }

        return current;
    }

    public (EmailOptions Email, ResendOptions Resend) GetBaseEmailOptions() =>
        (CloneEmailOptions(_baseEmail), CloneResendOptions(_baseResend));

    private async Task RefreshInBackgroundAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await RefreshAsync(cts.Token);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Background integration config refresh failed.");
        }
        finally
        {
            Interlocked.Exchange(ref _bgRefreshRunning, 0);
        }
    }

    public async Task<EffectiveIntegrationSnapshot> RefreshAsync(CancellationToken ct)
    {
        await _refreshGate.WaitAsync(ct);
        try
        {
            var email = CloneEmailOptions(_baseEmail);
            var resend = CloneResendOptions(_baseResend);
            var sms = CloneSmsOptions(_baseSms);

            var settingSources = BuildInitialSettingSources();
            var secretStates = BuildInitialSecretStates(email, resend, sms);
            var keyErrors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var providerUpdated = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
            var healthChecks = new Dictionary<string, ProviderHealthDto>(StringComparer.OrdinalIgnoreCase);

            await using var conn = _db.CreateConnection();
            await conn.OpenAsync(ct);

            const string sql = """
                SELECT Category, Provider, SettingKey, SettingValue, UpdatedAtUtc
                FROM dbo.IntegrationSettings
                WHERE EnvironmentName = @Env;

                SELECT Category, Provider, SecretKey, Ciphertext, Nonce, AuthTag, MaskedHint, UpdatedAtUtc, UpdatedByEmail
                FROM dbo.IntegrationSecrets
                WHERE EnvironmentName = @Env;

                SELECT Category, Provider, Status, Message, LatencyMs, TestedByEmail, TestedAtUtc
                FROM dbo.IntegrationHealthChecks
                WHERE EnvironmentName = @Env;
                """;

            var p = new DynamicParameters();
            p.Add("Env", _environmentName, DbType.AnsiString, size: 30);

            using var multi = await conn.QueryMultipleAsync(
                new CommandDefinition(sql, p, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));

            var settingRows = (await multi.ReadAsync<SettingRow>()).ToList();
            var secretRows = (await multi.ReadAsync<SecretRow>()).ToList();
            var healthRows = (await multi.ReadAsync<HealthRow>()).ToList();

            foreach (var row in settingRows)
            {
                var cat = NormalizeToken(row.Category);
                var prov = NormalizeProviderToken(cat, row.Provider);
                var key = row.SettingKey?.Trim() ?? string.Empty;
                if (ApplySettingValue(cat, prov, key, row.SettingValue, email, resend, sms))
                {
                    settingSources[$"{cat}|{prov}|{key}"] = "Database";
                    RecordLatestUpdate(providerUpdated, $"{cat}|{prov}", row.UpdatedAtUtc);
                }
            }

            foreach (var row in secretRows)
            {
                var cat = NormalizeToken(row.Category);
                var prov = NormalizeProviderToken(cat, row.Provider);
                var key = row.SecretKey?.Trim() ?? string.Empty;
                var dictKey = $"{cat}|{prov}|{key}";
                if (!IsKnownSecretKey(cat, prov, key))
                {
                    continue;
                }

                RecordLatestUpdate(providerUpdated, $"{cat}|{prov}", row.UpdatedAtUtc);

                if (!_protector.IsConfigured)
                {
                    SetSecretValue(cat, prov, key, string.Empty, email, resend, sms);
                    keyErrors.Add($"{cat}|{prov}");
                    secretStates[dictKey] = new SecretFieldStateDto(
                        HasValue: true,
                        MaskedHint: row.MaskedHint,
                        Source: "Database",
                        HasKeyError: true,
                        UpdatedAtUtc: row.UpdatedAtUtc,
                        UpdatedByEmail: row.UpdatedByEmail);
                    continue;
                }

                try
                {
                    var aad = IntegrationSecretProtector.BuildAad(_environmentName, cat, prov, key);
                    var plaintext = _protector.Decrypt(row.Ciphertext, row.Nonce, row.AuthTag, aad);
                    SetSecretValue(cat, prov, key, plaintext, email, resend, sms);
                    secretStates[dictKey] = new SecretFieldStateDto(
                        HasValue: !string.IsNullOrEmpty(plaintext),
                        MaskedHint: row.MaskedHint,
                        Source: "Database",
                        HasKeyError: false,
                        UpdatedAtUtc: row.UpdatedAtUtc,
                        UpdatedByEmail: row.UpdatedByEmail);
                }
                catch (CryptographicException ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Failed to decrypt integration secret {Category}/{Provider}/{SecretKey} for environment {Env}.",
                        cat,
                        prov,
                        key,
                        _environmentName);
                    SetSecretValue(cat, prov, key, string.Empty, email, resend, sms);
                    keyErrors.Add($"{cat}|{prov}");
                    secretStates[dictKey] = new SecretFieldStateDto(
                        HasValue: true,
                        MaskedHint: row.MaskedHint,
                        Source: "Database",
                        HasKeyError: true,
                        UpdatedAtUtc: row.UpdatedAtUtc,
                        UpdatedByEmail: row.UpdatedByEmail);
                }
            }

            foreach (var h in healthRows)
            {
                var cat = NormalizeToken(h.Category);
                var prov = NormalizeProviderToken(cat, h.Provider);
                healthChecks[$"{cat}|{prov}"] = new ProviderHealthDto(
                    h.Status,
                    h.Message,
                    h.LatencyMs,
                    h.TestedByEmail,
                    h.TestedAtUtc);
            }

            var next = new EffectiveIntegrationSnapshot(
                email,
                resend,
                sms,
                SchemaReady: true,
                LoadedAtUtc: DateTimeOffset.UtcNow,
                settingSources,
                secretStates,
                keyErrors,
                providerUpdated,
                healthChecks);

            Volatile.Write(ref _snapshot, next);
            return next;
        }
        catch (SqlException ex) when (ex.Number == 208)
        {
            var fallback = BuildBaselineSnapshot(schemaReady: false, DateTimeOffset.UtcNow);
            Volatile.Write(ref _snapshot, fallback);
            return fallback;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public CommunicationSettingsResponse BuildResponse(SettingsAdminActor actor, EffectiveIntegrationSnapshot? snap = null)
    {
        var s = snap ?? GetEffectiveSnapshot();
        var email = s.Email;
        var resend = s.Resend;
        var sms = s.Sms;

        var emailProviders = new[]
        {
            BuildProviderSummary("EMAIL", "Smtp", s),
            BuildProviderSummary("EMAIL", "AzureEmail", s),
            BuildProviderSummary("EMAIL", "Resend", s)
        };

        var smsProviders = new[]
        {
            BuildProviderSummary("SMS", "Itexmo", s),
            BuildProviderSummary("SMS", "Semaphore", s),
            BuildProviderSummary("SMS", "M360", s),
            BuildProviderSummary("SMS", "DryRun", s)
        };

        var emailView = new EmailSettingsViewDto(
            Enabled: email.Enabled,
            Provider: NormalizeEmailProvider(email.Provider),
            FromEmail: email.FromEmail ?? string.Empty,
            FromName: email.FromName ?? string.Empty,
            ReplyToEmail: email.ReplyToEmail ?? string.Empty,
            RedirectAllTo: email.RedirectAllTo ?? string.Empty,
            AllowedRecipients: email.AllowedRecipients ?? string.Empty,
            AllowManualRecipientOverride: email.AllowManualRecipientOverride,
            SubjectPrefix: email.SubjectPrefix ?? string.Empty,
            RequireActiveActor: email.RequireActiveActor,
            TimeoutSeconds: Math.Clamp(email.TimeoutSeconds, 5, 120),
            Smtp: new SmtpSettingsViewDto(
                Host: email.Smtp.Host ?? string.Empty,
                Port: email.Smtp.Port,
                UseSsl: email.Smtp.UseSsl,
                Username: email.Smtp.Username ?? string.Empty,
                Password: GetSecretState(s, "EMAIL", "Smtp", "Password")),
            Azure: new AzureEmailSettingsViewDto(
                SenderAddress: email.Azure.SenderAddress ?? string.Empty,
                WaitForCompletion: email.Azure.WaitForCompletion,
                ConnectionString: GetSecretState(s, "EMAIL", "AzureEmail", "ConnectionString")),
            Resend: new ResendSettingsViewDto(
                BaseUrl: resend.BaseUrl ?? "https://api.resend.com",
                FromEmail: resend.FromEmail ?? string.Empty,
                FromName: resend.FromName ?? string.Empty,
                TimeoutSeconds: Math.Clamp(resend.TimeoutSeconds, 2, 60),
                ApiKey: GetSecretState(s, "EMAIL", "Resend", "ApiKey")),
            Providers: emailProviders);

        var smsView = new SmsSettingsViewDto(
            Enabled: sms.Enabled,
            Provider: NormalizeSmsProvider(sms.Provider),
            DryRun: sms.DryRun,
            SenderName: sms.SenderName ?? string.Empty,
            RedirectAllTo: sms.RedirectAllTo ?? string.Empty,
            MessagePrefix: sms.MessagePrefix ?? string.Empty,
            RequireActiveActor: sms.RequireActiveActor,
            TimeoutSeconds: Math.Clamp(sms.TimeoutSeconds, 5, 60),
            MaxMessageLength: Math.Clamp(sms.MaxMessageLength, 160, 1600),
            DuplicateCooldownSeconds: Math.Max(0, sms.DuplicateCooldownSeconds),
            PerRecipientHourlyLimit: Math.Max(0, sms.PerRecipientHourlyLimit),
            DailyGlobalLimit: Math.Max(0, sms.DailyGlobalLimit),
            BalanceCacheSeconds: Math.Clamp(sms.BalanceCacheSeconds, 30, 3600),
            InternalApiKey: GetSecretState(s, "SMS", "General", "InternalApiKey"),
            M360WebhookSecret: GetSecretState(s, "SMS", "General", "M360WebhookSecret"),
            Itexmo: new ItexmoSettingsViewDto(
                BaseUrl: sms.Itexmo.BaseUrl ?? "https://api.itexmo.com/api",
                Email: sms.Itexmo.Email ?? string.Empty,
                SenderId: sms.Itexmo.SenderId ?? string.Empty,
                Password: GetSecretState(s, "SMS", "Itexmo", "Password"),
                ApiCode: GetSecretState(s, "SMS", "Itexmo", "ApiCode")),
            Semaphore: new SemaphoreSettingsViewDto(
                BaseUrl: sms.Semaphore.BaseUrl ?? "https://api.semaphore.co/api/v4",
                SenderName: sms.Semaphore.SenderName ?? string.Empty,
                UsePriorityEndpoint: sms.Semaphore.UsePriorityEndpoint,
                ApiKey: GetSecretState(s, "SMS", "Semaphore", "ApiKey")),
            M360: new M360SettingsViewDto(
                BaseUrl: sms.M360.BaseUrl ?? "https://api.m360.com.ph/v3/api",
                ShortcodeMask: sms.M360.ShortcodeMask ?? string.Empty,
                IsIntl: sms.M360.IsIntl,
                AppKey: GetSecretState(s, "SMS", "M360", "AppKey"),
                AppSecret: GetSecretState(s, "SMS", "M360", "AppSecret")),
            Providers: smsProviders);

        var hasImportable = s.SchemaReady && ComputeHasImportableServerConfig(s);

        return new CommunicationSettingsResponse(
            EnvironmentName: _environmentName,
            SchemaReady: s.SchemaReady,
            EncryptionReady: _protector.IsConfigured,
            SessionExpiresAtUtc: actor.ExpiresAtUtc,
            Actor: actor.ToDto(),
            HasImportableServerConfig: hasImportable,
            Email: emailView,
            Sms: smsView);
    }

    public async Task<SaveCommunicationsOutcome> SaveCommunicationsAsync(
        UpdateCommunicationSettingsRequest request,
        SettingsAdminActor actor,
        string? source,
        string? clientIp,
        CancellationToken ct)
    {
        if (!_protector.IsConfigured)
        {
            return new SaveCommunicationsOutcome(false, null, Results.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Settings encryption key not configured",
                detail: "Security:ConfigEncryptionKey must be configured on the server."));
        }

        var current = await RefreshAsync(ct);
        if (!current.SchemaReady)
        {
            return new SaveCommunicationsOutcome(false, null, SchemaNotReadyProblem());
        }

        var email = CloneEmailOptions(current.Email);
        var resend = CloneResendOptions(current.Resend);
        var sms = CloneSmsOptions(current.Sms);
        var keyErrors = new HashSet<string>(current.ProviderKeyErrors, StringComparer.OrdinalIgnoreCase);

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var settingWrites = new List<PendingSettingWrite>();
        var secretWrites = new List<PendingSecretWrite>();
        var changedSettingNames = new List<string>();
        var updatedSecretNames = new List<string>();
        var clearedSecretNames = new List<string>();

        if (request.Email is not null)
        {
            CollectAndValidateEmailPatch(
                request.Email,
                email,
                resend,
                keyErrors,
                errors,
                settingWrites,
                secretWrites,
                changedSettingNames,
                updatedSecretNames,
                clearedSecretNames);
        }

        if (request.Sms is not null)
        {
            CollectAndValidateSmsPatch(
                request.Sms,
                sms,
                keyErrors,
                errors,
                settingWrites,
                secretWrites,
                changedSettingNames,
                updatedSecretNames,
                clearedSecretNames);
        }

        if (email.Enabled)
        {
            var activeEmailProv = NormalizeEmailProvider(email.Provider);
            if (keyErrors.Contains($"EMAIL|{activeEmailProv}"))
            {
                errors["email.provider"] = [$"Cannot activate '{activeEmailProv}': an encrypted secret has a key error and must be re-entered."];
            }
            else
            {
                var missing = GetMissingFields("EMAIL", activeEmailProv, email, resend, sms);
                if (missing.Count > 0)
                {
                    errors["email.provider"] = [$"Cannot switch active Email provider to '{activeEmailProv}': missing {string.Join(", ", missing)}."];
                }
            }
        }

        if (sms.Enabled && !sms.DryRun)
        {
            var activeSmsProv = NormalizeSmsProvider(sms.Provider);
            if (!string.Equals(activeSmsProv, "DryRun", StringComparison.OrdinalIgnoreCase))
            {
                if (keyErrors.Contains($"SMS|{activeSmsProv}"))
                {
                    errors["sms.provider"] = [$"Cannot activate '{activeSmsProv}': an encrypted secret has a key error and must be re-entered."];
                }
                else
                {
                    var missing = GetMissingFields("SMS", activeSmsProv, email, resend, sms);
                    if (missing.Count > 0)
                    {
                        errors["sms.provider"] = [$"Cannot switch active SMS provider to '{activeSmsProv}': missing {string.Join(", ", missing)}."];
                    }
                }
            }
        }

        if (errors.Count > 0)
        {
            return new SaveCommunicationsOutcome(false, null, Results.ValidationProblem(errors));
        }

        await using var conn = _db.CreateWriteConnection();
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        try
        {
            foreach (var sw in settingWrites)
            {
                await UpsertSettingAsync(conn, tx, sw, actor, ct);
            }

            foreach (var sec in secretWrites)
            {
                if (sec.Clear)
                {
                    await DeleteSecretAsync(conn, tx, sec.Category, sec.Provider, sec.Key, ct);
                }
                else if (sec.Plaintext is not null)
                {
                    await UpsertSecretAsync(conn, tx, sec.Category, sec.Provider, sec.Key, sec.Plaintext, actor, ct);
                }
            }

            await tx.CommitAsync(ct);
        }
        catch (SqlException ex) when (ex.Number == 208)
        {
            return new SaveCommunicationsOutcome(false, null, SchemaNotReadyProblem());
        }

        if (changedSettingNames.Count > 0 || updatedSecretNames.Count > 0 || clearedSecretNames.Count > 0)
        {
            var allChanged = changedSettingNames
                .Concat(updatedSecretNames)
                .Concat(clearedSecretNames)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            await _auditWriter.WriteDirectAsync(
                new AuditLogInsert(
                    EntityName: "IntegrationSettings",
                    RecordId: _environmentName,
                    RecordKey: "COMMUNICATIONS",
                    SecondaryKey: null,
                    Action: "UPDATE",
                    ChangedFields: AuditWriter.Truncate(string.Join(", ", allChanged), 1000),
                    ChangesJson: JsonSerializer.Serialize(new
                    {
                        Environment = _environmentName,
                        ChangedSettings = changedSettingNames,
                        UpdatedSecrets = updatedSecretNames,
                        ClearedSecrets = clearedSecretNames
                    }),
                    ActorId: actor.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ActorEmail: actor.Email,
                    ActorName: actor.Name,
                    Source: string.IsNullOrWhiteSpace(source) ? "ADMIN_PORTAL" : source,
                    IpAddress: clientIp,
                    UserAgent: null,
                    OccurredAtUtc: DateTime.UtcNow,
                    CaptureMethod: "API_V2"),
                ct);
        }

        var refreshed = await RefreshAsync(ct);
        return new SaveCommunicationsOutcome(true, BuildResponse(actor, refreshed), null);
    }

    public async Task<(bool SchemaReady, ImportServerConfigResponse? Response, IResult? Failure)> ImportFromServerAsync(
        bool overwriteExisting,
        SettingsAdminActor actor,
        string? source,
        string? clientIp,
        CancellationToken ct)
    {
        if (!_protector.IsConfigured)
        {
            return (false, null, Results.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Settings encryption key not configured",
                detail: "Security:ConfigEncryptionKey must be configured on the server."));
        }

        var current = await RefreshAsync(ct);
        if (!current.SchemaReady)
        {
            return (false, null, SchemaNotReadyProblem());
        }

        var allBaseSettings = EnumerateServerSettings(_baseEmail, _baseResend, _baseSms);
        var allBaseSecrets = EnumerateServerSecrets(_baseEmail, _baseResend, _baseSms);

        var importedSettings = 0;
        var importedSecrets = 0;
        var skippedExisting = 0;
        var importedSettingKeys = new List<string>();
        var importedSecretKeys = new List<string>();

        await using var conn = _db.CreateWriteConnection();
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        foreach (var item in allBaseSettings)
        {
            var dictKey = $"{item.Category}|{item.Provider}|{item.Key}";
            var alreadyDb = current.SettingSources.TryGetValue(dictKey, out var src) && src == "Database";
            if (alreadyDb && !overwriteExisting)
            {
                skippedExisting++;
                continue;
            }

            await UpsertSettingAsync(conn, tx, item, actor, ct);
            importedSettings++;
            importedSettingKeys.Add($"{item.Category}.{item.Provider}.{item.Key}");
        }

        foreach (var sec in allBaseSecrets)
        {
            if (string.IsNullOrWhiteSpace(sec.Plaintext))
            {
                continue;
            }

            var dictKey = $"{sec.Category}|{sec.Provider}|{sec.Key}";
            var alreadyDb = current.SecretStates.TryGetValue(dictKey, out var st) && st.Source == "Database";
            if (alreadyDb && !overwriteExisting)
            {
                skippedExisting++;
                continue;
            }

            await UpsertSecretAsync(conn, tx, sec.Category, sec.Provider, sec.Key, sec.Plaintext, actor, ct);
            importedSecrets++;
            importedSecretKeys.Add($"{sec.Category}.{sec.Provider}.{sec.Key}");
        }

        await tx.CommitAsync(ct);

        if (importedSettings > 0 || importedSecrets > 0)
        {
            await _auditWriter.WriteDirectAsync(
                new AuditLogInsert(
                    EntityName: "IntegrationSettings",
                    RecordId: _environmentName,
                    RecordKey: "COMMUNICATIONS",
                    SecondaryKey: null,
                    Action: "IMPORT",
                    ChangedFields: AuditWriter.Truncate(string.Join(", ", importedSettingKeys.Concat(importedSecretKeys)), 1000),
                    ChangesJson: JsonSerializer.Serialize(new
                    {
                        Environment = _environmentName,
                        OverwriteExisting = overwriteExisting,
                        ImportedSettings = importedSettings,
                        ImportedSecrets = importedSecrets,
                        ImportedSecretKeys = importedSecretKeys
                    }),
                    ActorId: actor.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ActorEmail: actor.Email,
                    ActorName: actor.Name,
                    Source: string.IsNullOrWhiteSpace(source) ? "ADMIN_PORTAL" : source,
                    IpAddress: clientIp,
                    UserAgent: null,
                    OccurredAtUtc: DateTime.UtcNow,
                    CaptureMethod: "API_V2"),
                ct);
        }

        var refreshed = await RefreshAsync(ct);
        return (true, new ImportServerConfigResponse(importedSettings, importedSecrets, skippedExisting, BuildResponse(actor, refreshed)), null);
    }

    public async Task UpsertHealthCheckAsync(
        string category,
        string provider,
        string status,
        string? message,
        int latencyMs,
        string actorEmail,
        CancellationToken ct)
    {
        var cat = NormalizeToken(category);
        var prov = NormalizeProviderToken(cat, provider);
        var cleanStatus = status is "WORKING" or "FAILED" or "NOT_CONFIGURED" or "KEY_ERROR"
            ? status
            : "FAILED";
        var cleanMsg = IntegrationSecretProtector.SanitizeErrorText(message);
        if (cleanMsg.Length > 500)
        {
            cleanMsg = cleanMsg[..500];
        }

        try
        {
            await using var conn = _db.CreateWriteConnection();
            await conn.OpenAsync(ct);

            const string sql = """
                UPDATE dbo.IntegrationHealthChecks
                SET Status = @Status,
                    Message = @Message,
                    LatencyMs = @LatencyMs,
                    TestedByEmail = @TestedByEmail,
                    TestedAtUtc = SYSUTCDATETIME()
                WHERE EnvironmentName = @Env
                  AND Category = @Category
                  AND Provider = @Provider;

                IF @@ROWCOUNT = 0
                BEGIN
                    INSERT INTO dbo.IntegrationHealthChecks (
                        EnvironmentName, Category, Provider, Status, Message, LatencyMs, TestedByEmail, TestedAtUtc
                    )
                    VALUES (
                        @Env, @Category, @Provider, @Status, @Message, @LatencyMs, @TestedByEmail, SYSUTCDATETIME()
                    );
                END;
                """;

            var p = new DynamicParameters();
            p.Add("Env", _environmentName, DbType.AnsiString, size: 30);
            p.Add("Category", cat, DbType.AnsiString, size: 30);
            p.Add("Provider", prov, DbType.AnsiString, size: 40);
            p.Add("Status", cleanStatus, DbType.AnsiString, size: 24);
            p.Add("Message", cleanMsg, DbType.String, size: 500);
            p.Add("LatencyMs", latencyMs, DbType.Int32);
            p.Add("TestedByEmail", AuditWriter.Truncate(actorEmail, 150), DbType.String, size: 150);

            await conn.ExecuteAsync(new CommandDefinition(sql, p, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
            await RefreshAsync(ct);
        }
        catch (SqlException ex) when (ex.Number == 208)
        {
            // Schema not initialized; skip persisting health check
        }
    }

    public (EmailOptions Email, ResendOptions Resend, SmsOptions Sms, bool HasDraftOverrides) BuildDraftOptions(
        string category,
        string provider,
        Dictionary<string, string?>? draftSettings,
        Dictionary<string, string?>? draftSecrets,
        out Dictionary<string, string[]> errors)
    {
        errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var snap = GetEffectiveSnapshot();
        var email = CloneEmailOptions(snap.Email);
        var resend = CloneResendOptions(snap.Resend);
        var sms = CloneSmsOptions(snap.Sms);
        var hasDraft = false;

        var cat = NormalizeToken(category);
        var prov = NormalizeProviderToken(cat, provider);

        if (draftSettings is { Count: > 0 })
        {
            foreach (var kvp in draftSettings)
            {
                var key = kvp.Key?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(key))
                {
                    continue;
                }

                var val = kvp.Value;
                if (cat == "EMAIL" && string.Equals(key, "FromEmail", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(val) && !IsValidSingleEmail(val))
                    {
                        errors["draftSettings.FromEmail"] = ["Invalid From Email address."];
                    }
                    else if (prov == "Resend" && !draftSettings.ContainsKey("ResendFromEmail"))
                    {
                        email.FromEmail = val?.Trim() ?? string.Empty;
                    }
                    else
                    {
                        email.FromEmail = val?.Trim() ?? string.Empty;
                    }
                    hasDraft = true;
                    continue;
                }

                if (cat == "EMAIL" && string.Equals(key, "TimeoutSeconds", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(val, out var t))
                    {
                        email.TimeoutSeconds = Math.Clamp(t, 2, 120);
                        if (prov == "Resend")
                        {
                            resend.TimeoutSeconds = Math.Clamp(t, 2, 60);
                        }
                        hasDraft = true;
                    }
                    continue;
                }

                if (cat == "EMAIL" && prov == "Smtp" && string.Equals(key, "Host", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(val) && !IntegrationUrlValidator.TryValidateSmtpHost(val, out var hostNorm, out var hostErr))
                    {
                        errors["draftSettings.Host"] = [hostErr ?? "Invalid SMTP host."];
                    }
                    else
                    {
                        email.Smtp.Host = val?.Trim() ?? string.Empty;
                    }
                    hasDraft = true;
                    continue;
                }

                if (cat == "EMAIL" && prov == "Resend" && string.Equals(key, "BaseUrl", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(val) && !IntegrationUrlValidator.TryValidateHttpsBaseUrl(val, out var urlNorm, out var urlErr))
                    {
                        errors["draftSettings.BaseUrl"] = [urlErr ?? "Invalid Resend Base URL."];
                    }
                    else
                    {
                        resend.BaseUrl = val?.Trim() ?? string.Empty;
                    }
                    hasDraft = true;
                    continue;
                }

                if (cat == "EMAIL" && prov == "AzureEmail" && string.Equals(key, "SenderAddress", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(val) && !IsValidSingleEmail(val))
                    {
                        errors["draftSettings.SenderAddress"] = ["Invalid Azure Sender Address."];
                    }
                    else
                    {
                        email.Azure.SenderAddress = val?.Trim() ?? string.Empty;
                    }
                    hasDraft = true;
                    continue;
                }

                if (cat == "SMS" && prov == "Itexmo" && string.Equals(key, "BaseUrl", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(val) && !IntegrationUrlValidator.TryValidateHttpsBaseUrl(val, out _, out var urlErr))
                    {
                        errors["draftSettings.BaseUrl"] = [urlErr ?? "Invalid iTexMo Base URL."];
                    }
                    else
                    {
                        sms.Itexmo.BaseUrl = val?.Trim() ?? string.Empty;
                    }
                    hasDraft = true;
                    continue;
                }

                if (cat == "SMS" && prov == "Itexmo" && string.Equals(key, "Email", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(val) && !IsValidSingleEmail(val))
                    {
                        errors["draftSettings.Email"] = ["Invalid iTexMo Account Email address."];
                    }
                    else
                    {
                        sms.Itexmo.Email = val?.Trim() ?? string.Empty;
                    }
                    hasDraft = true;
                    continue;
                }

                if (cat == "SMS" && prov == "Itexmo" && string.Equals(key, "SenderId", StringComparison.OrdinalIgnoreCase))
                {
                    var trimmedSender = val?.Trim() ?? string.Empty;
                    if (!string.IsNullOrEmpty(trimmedSender) && (trimmedSender.Length > 11 || trimmedSender.Contains('\r') || trimmedSender.Contains('\n')))
                    {
                        errors["draftSettings.SenderId"] = ["iTexMo Sender ID must be a single line of at most 11 characters."];
                    }
                    else
                    {
                        sms.Itexmo.SenderId = trimmedSender;
                    }
                    hasDraft = true;
                    continue;
                }

                if (cat == "SMS" && prov == "Semaphore" && string.Equals(key, "BaseUrl", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(val) && !IntegrationUrlValidator.TryValidateHttpsBaseUrl(val, out _, out var urlErr))
                    {
                        errors["draftSettings.BaseUrl"] = [urlErr ?? "Invalid Semaphore Base URL."];
                    }
                    else
                    {
                        sms.Semaphore.BaseUrl = val?.Trim() ?? string.Empty;
                    }
                    hasDraft = true;
                    continue;
                }

                if (cat == "SMS" && prov == "M360" && string.Equals(key, "BaseUrl", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(val) && !IntegrationUrlValidator.TryValidateHttpsBaseUrl(val, out _, out var urlErr))
                    {
                        errors["draftSettings.BaseUrl"] = [urlErr ?? "Invalid M360 Base URL."];
                    }
                    else
                    {
                        sms.M360.BaseUrl = val?.Trim() ?? string.Empty;
                    }
                    hasDraft = true;
                    continue;
                }

                if (ApplySettingValue(cat, prov, key, val, email, resend, sms))
                {
                    hasDraft = true;
                }
            }
        }

        if (draftSecrets is { Count: > 0 })
        {
            foreach (var kvp in draftSecrets)
            {
                var key = kvp.Key?.Trim() ?? string.Empty;
                var val = kvp.Value?.Trim();
                if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(val))
                {
                    continue;
                }

                if (IsKnownSecretKey(cat, prov, key))
                {
                    SetSecretValue(cat, prov, key, val, email, resend, sms);
                    hasDraft = true;
                }
            }
        }

        return (email, resend, sms, hasDraft);
    }

    public static IReadOnlyList<string> GetMissingFields(
        string category,
        string provider,
        EmailOptions email,
        ResendOptions resend,
        SmsOptions sms)
    {
        var cat = NormalizeToken(category);
        var prov = NormalizeProviderToken(cat, provider);
        var missing = new List<string>();

        if (cat == "EMAIL")
        {
            if (prov == "Smtp")
            {
                if (string.IsNullOrWhiteSpace(email.Smtp.Host)) missing.Add("SMTP Host");
                if (email.Smtp.Port is < 1 or > 65535) missing.Add("SMTP Port");
                if (string.IsNullOrWhiteSpace(email.FromEmail) || !IsValidSingleEmail(email.FromEmail)) missing.Add("From Email");
                if (string.IsNullOrWhiteSpace(email.Smtp.Username)) missing.Add("SMTP Username");
                if (string.IsNullOrWhiteSpace(email.Smtp.Password)) missing.Add("SMTP Password");
            }
            else if (prov == "AzureEmail")
            {
                if (string.IsNullOrWhiteSpace(email.Azure.ConnectionString)) missing.Add("Connection String");
                var effectiveFrom = !string.IsNullOrWhiteSpace(email.Azure.SenderAddress)
                    ? email.Azure.SenderAddress
                    : email.FromEmail;
                if (string.IsNullOrWhiteSpace(effectiveFrom) || !IsValidSingleEmail(effectiveFrom))
                {
                    missing.Add("Sender Address");
                }
            }
            else if (prov == "Resend")
            {
                if (string.IsNullOrWhiteSpace(resend.ApiKey)) missing.Add("API Key");
                var effectiveFrom = !string.IsNullOrWhiteSpace(resend.FromEmail)
                    ? resend.FromEmail
                    : email.FromEmail;
                if (string.IsNullOrWhiteSpace(effectiveFrom) || !IsValidSingleEmail(effectiveFrom))
                {
                    missing.Add("From Email");
                }
            }
        }
        else if (cat == "SMS")
        {
            if (prov == "Itexmo")
            {
                if (string.IsNullOrWhiteSpace(sms.Itexmo.Email) || !IsValidSingleEmail(sms.Itexmo.Email)) missing.Add("Account Email");
                if (string.IsNullOrWhiteSpace(sms.Itexmo.Password)) missing.Add("Account Password");
                if (string.IsNullOrWhiteSpace(sms.Itexmo.ApiCode)) missing.Add("API Code");
            }
            else if (prov == "Semaphore")
            {
                if (string.IsNullOrWhiteSpace(sms.Semaphore.ApiKey)) missing.Add("API Key");
            }
            else if (prov == "M360")
            {
                if (string.IsNullOrWhiteSpace(sms.M360.AppKey)) missing.Add("App Key");
                if (string.IsNullOrWhiteSpace(sms.M360.AppSecret)) missing.Add("App Secret");
                var effectiveSender = !string.IsNullOrWhiteSpace(sms.M360.ShortcodeMask)
                    ? sms.M360.ShortcodeMask
                    : sms.SenderName;
                if (string.IsNullOrWhiteSpace(effectiveSender)) missing.Add("Shortcode Mask / Sender Name");
            }
        }

        return missing;
    }

    public static string NormalizeEmailProvider(string? provider)
    {
        var raw = provider?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(raw) || string.Equals(raw, "Smtp", StringComparison.OrdinalIgnoreCase))
        {
            return "Smtp";
        }

        if (string.Equals(raw, "Resend", StringComparison.OrdinalIgnoreCase))
        {
            return "Resend";
        }

        if (string.Equals(raw, "AzureEmail", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(raw, "Azure", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(raw, "Acs", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(raw, "AzureCommunicationServices", StringComparison.OrdinalIgnoreCase))
        {
            return "AzureEmail";
        }

        return raw;
    }

    public static string NormalizeSmsProvider(string? provider)
    {
        var raw = provider?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(raw) || string.Equals(raw, "DryRun", StringComparison.OrdinalIgnoreCase))
        {
            return "DryRun";
        }

        if (string.Equals(raw, "Itexmo", StringComparison.OrdinalIgnoreCase))
        {
            return "Itexmo";
        }

        if (string.Equals(raw, "Semaphore", StringComparison.OrdinalIgnoreCase))
        {
            return "Semaphore";
        }

        if (string.Equals(raw, "M360", StringComparison.OrdinalIgnoreCase))
        {
            return "M360";
        }

        return raw;
    }

    private ProviderStatusSummaryDto BuildProviderSummary(string category, string provider, EffectiveIntegrationSnapshot s)
    {
        var hasKeyError = s.ProviderKeyErrors.Contains($"{category}|{provider}");
        var missing = GetMissingFields(category, provider, s.Email, s.Resend, s.Sms);
        var source = ComputeProviderSource(category, provider, s);
        s.HealthChecks.TryGetValue($"{category}|{provider}", out var lastCheck);
        s.ProviderUpdatedAtUtc.TryGetValue($"{category}|{provider}", out var updatedAt);
        var effectiveUpdated = updatedAt == default ? (DateTime?)null : updatedAt;

        if (category == "EMAIL" && s.ProviderUpdatedAtUtc.TryGetValue("EMAIL|General", out var generalUpdated))
        {
            if (effectiveUpdated is null || generalUpdated > effectiveUpdated.Value)
            {
                effectiveUpdated = generalUpdated;
            }
        }
        else if (category == "SMS" && s.ProviderUpdatedAtUtc.TryGetValue("SMS|General", out var smsGeneralUpdated))
        {
            if (effectiveUpdated is null || smsGeneralUpdated > effectiveUpdated.Value)
            {
                effectiveUpdated = smsGeneralUpdated;
            }
        }

        string status;
        if (hasKeyError)
        {
            status = "KEY_ERROR";
        }
        else if (missing.Count > 0)
        {
            status = "NOT_CONFIGURED";
        }
        else if (category == "SMS" && provider == "DryRun")
        {
            status = "READY";
        }
        else if (lastCheck is not null)
        {
            status = effectiveUpdated.HasValue && effectiveUpdated.Value > lastCheck.TestedAtUtc
                ? "CONFIGURED_UNTESTED"
                : lastCheck.Status;
        }
        else
        {
            status = "CONFIGURED_UNTESTED";
        }

        return new ProviderStatusSummaryDto(
            Provider: provider,
            Status: status,
            Source: source,
            IsConfigured: !hasKeyError && missing.Count == 0,
            MissingFields: missing,
            LastCheck: lastCheck,
            LastUpdatedAtUtc: effectiveUpdated);
    }

    private static string ComputeProviderSource(string category, string provider, EffectiveIntegrationSnapshot s)
    {
        if (category == "SMS" && provider == "DryRun")
        {
            return s.SettingSources.TryGetValue("SMS|General|DryRun", out var src) ? src : "ServerConfig";
        }

        var prefix = $"{category}|{provider}|";
        var seenDb = false;
        var seenServer = false;

        foreach (var kvp in s.SettingSources)
        {
            if (kvp.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                if (kvp.Value == "Database") seenDb = true;
                else if (kvp.Value == "ServerConfig") seenServer = true;
            }
        }

        foreach (var kvp in s.SecretStates)
        {
            if (kvp.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && kvp.Value.HasValue)
            {
                if (kvp.Value.Source == "Database") seenDb = true;
                else if (kvp.Value.Source == "ServerConfig") seenServer = true;
            }
        }

        if (seenDb && seenServer) return "Mixed";
        if (seenDb) return "Database";
        if (seenServer) return "ServerConfig";
        return "NotConfigured";
    }

    private bool ComputeHasImportableServerConfig(EffectiveIntegrationSnapshot s)
    {
        foreach (var item in EnumerateServerSettings(_baseEmail, _baseResend, _baseSms))
        {
            if (string.IsNullOrWhiteSpace(item.Value))
            {
                continue;
            }

            var key = $"{item.Category}|{item.Provider}|{item.Key}";
            if (!s.SettingSources.TryGetValue(key, out var src) || src != "Database")
            {
                return true;
            }
        }

        foreach (var sec in EnumerateServerSecrets(_baseEmail, _baseResend, _baseSms))
        {
            if (string.IsNullOrWhiteSpace(sec.Plaintext))
            {
                continue;
            }

            var key = $"{sec.Category}|{sec.Provider}|{sec.Key}";
            if (!s.SecretStates.TryGetValue(key, out var st) || st.Source != "Database")
            {
                return true;
            }
        }

        return false;
    }

    private EffectiveIntegrationSnapshot BuildBaselineSnapshot(bool schemaReady, DateTimeOffset loadedAtUtc)
    {
        var email = CloneEmailOptions(_baseEmail);
        var resend = CloneResendOptions(_baseResend);
        var sms = CloneSmsOptions(_baseSms);

        return new EffectiveIntegrationSnapshot(
            email,
            resend,
            sms,
            schemaReady,
            loadedAtUtc,
            BuildInitialSettingSources(),
            BuildInitialSecretStates(email, resend, sms),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, ProviderHealthDto>(StringComparer.OrdinalIgnoreCase));
    }

    private Dictionary<string, string> BuildInitialSettingSources()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in EnumerateServerSettings(_baseEmail, _baseResend, _baseSms))
        {
            map[$"{item.Category}|{item.Provider}|{item.Key}"] = "ServerConfig";
        }
        return map;
    }

    private static Dictionary<string, SecretFieldStateDto> BuildInitialSecretStates(
        EmailOptions email,
        ResendOptions resend,
        SmsOptions sms)
    {
        var map = new Dictionary<string, SecretFieldStateDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var sec in EnumerateServerSecrets(email, resend, sms))
        {
            var hasValue = !string.IsNullOrWhiteSpace(sec.Plaintext);
            map[$"{sec.Category}|{sec.Provider}|{sec.Key}"] = new SecretFieldStateDto(
                HasValue: hasValue,
                MaskedHint: hasValue ? IntegrationSecretProtector.MaskSecret(sec.Key, sec.Plaintext) : null,
                Source: hasValue ? "ServerConfig" : "NotConfigured",
                HasKeyError: false,
                UpdatedAtUtc: null,
                UpdatedByEmail: null);
        }
        return map;
    }

    private static SecretFieldStateDto GetSecretState(
        EffectiveIntegrationSnapshot s,
        string category,
        string provider,
        string key) =>
        s.SecretStates.TryGetValue($"{category}|{provider}|{key}", out var st)
            ? st
            : new SecretFieldStateDto(false, null, "NotConfigured", false, null, null);

    private void CollectAndValidateEmailPatch(
        EmailUpdatePatch patch,
        EmailOptions email,
        ResendOptions resend,
        HashSet<string> keyErrors,
        Dictionary<string, string[]> errors,
        List<PendingSettingWrite> settingWrites,
        List<PendingSecretWrite> secretWrites,
        List<string> changedSettingNames,
        List<string> updatedSecretNames,
        List<string> clearedSecretNames)
    {
        if (patch.Enabled.HasValue)
        {
            email.Enabled = patch.Enabled.Value;
            AddSetting(settingWrites, changedSettingNames, "EMAIL", "General", "Enabled", BoolStr(email.Enabled), "BOOL");
        }

        if (patch.Provider is not null)
        {
            var norm = NormalizeEmailProvider(patch.Provider);
            if (norm is not ("Smtp" or "AzureEmail" or "Resend"))
            {
                errors["email.provider"] = ["Email provider must be Smtp, AzureEmail, or Resend."];
            }
            else
            {
                email.Provider = norm;
                AddSetting(settingWrites, changedSettingNames, "EMAIL", "General", "Provider", norm, "STRING");
            }
        }

        if (patch.FromEmail is not null)
        {
            var trimmed = patch.FromEmail.Trim();
            if (!string.IsNullOrEmpty(trimmed) && !IsValidSingleEmail(trimmed))
            {
                errors["email.fromEmail"] = ["Enter a valid From Email address."];
            }
            else
            {
                email.FromEmail = trimmed;
                AddSetting(settingWrites, changedSettingNames, "EMAIL", "General", "FromEmail", trimmed, "EMAIL");
            }
        }

        if (patch.FromName is not null)
        {
            var trimmed = patch.FromName.Trim();
            if (trimmed.Length > 200)
            {
                errors["email.fromName"] = ["From Name must not exceed 200 characters."];
            }
            else
            {
                email.FromName = trimmed;
                AddSetting(settingWrites, changedSettingNames, "EMAIL", "General", "FromName", trimmed, "STRING");
            }
        }

        if (patch.ReplyToEmail is not null)
        {
            var trimmed = patch.ReplyToEmail.Trim();
            if (!string.IsNullOrEmpty(trimmed) && !IsValidSingleEmail(trimmed))
            {
                errors["email.replyToEmail"] = ["Enter a valid Reply-To email address or leave blank."];
            }
            else
            {
                email.ReplyToEmail = trimmed;
                AddSetting(settingWrites, changedSettingNames, "EMAIL", "General", "ReplyToEmail", trimmed, "EMAIL");
            }
        }

        if (patch.RedirectAllTo is not null)
        {
            var trimmed = patch.RedirectAllTo.Trim();
            if (!string.IsNullOrEmpty(trimmed) && !TryValidateEmailList(trimmed, out _))
            {
                errors["email.redirectAllTo"] = ["Redirect All To must contain valid comma-separated email addresses."];
            }
            else
            {
                var val = string.IsNullOrEmpty(trimmed) ? string.Empty : TryNormalizeEmailList(trimmed);
                email.RedirectAllTo = val;
                AddSetting(settingWrites, changedSettingNames, "EMAIL", "General", "RedirectAllTo", val, "EMAIL_LIST");
            }
        }

        if (patch.AllowedRecipients is not null)
        {
            var trimmed = patch.AllowedRecipients.Trim();
            if (!string.IsNullOrEmpty(trimmed) && !TryValidateEmailList(trimmed, out _))
            {
                errors["email.allowedRecipients"] = ["Allowed Recipients must contain valid comma-separated email addresses."];
            }
            else
            {
                var val = string.IsNullOrEmpty(trimmed) ? string.Empty : TryNormalizeEmailList(trimmed);
                email.AllowedRecipients = val;
                AddSetting(settingWrites, changedSettingNames, "EMAIL", "General", "AllowedRecipients", val, "EMAIL_LIST");
            }
        }

        if (patch.AllowManualRecipientOverride.HasValue)
        {
            email.AllowManualRecipientOverride = patch.AllowManualRecipientOverride.Value;
            AddSetting(settingWrites, changedSettingNames, "EMAIL", "General", "AllowManualRecipientOverride", BoolStr(email.AllowManualRecipientOverride), "BOOL");
        }

        if (patch.SubjectPrefix is not null)
        {
            if (patch.SubjectPrefix.Length > 100 || patch.SubjectPrefix.Contains('\r') || patch.SubjectPrefix.Contains('\n'))
            {
                errors["email.subjectPrefix"] = ["Subject Prefix must be a single line under 100 characters."];
            }
            else
            {
                email.SubjectPrefix = patch.SubjectPrefix;
                AddSetting(settingWrites, changedSettingNames, "EMAIL", "General", "SubjectPrefix", patch.SubjectPrefix, "STRING");
            }
        }

        if (patch.RequireActiveActor.HasValue)
        {
            email.RequireActiveActor = patch.RequireActiveActor.Value;
            AddSetting(settingWrites, changedSettingNames, "EMAIL", "General", "RequireActiveActor", BoolStr(email.RequireActiveActor), "BOOL");
        }

        if (patch.TimeoutSeconds.HasValue)
        {
            if (patch.TimeoutSeconds.Value is < 5 or > 120)
            {
                errors["email.timeoutSeconds"] = ["Email timeout must be between 5 and 120 seconds."];
            }
            else
            {
                email.TimeoutSeconds = patch.TimeoutSeconds.Value;
                AddSetting(settingWrites, changedSettingNames, "EMAIL", "General", "TimeoutSeconds", email.TimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture), "INT");
            }
        }

        if (patch.Smtp is not null)
        {
            if (patch.Smtp.Host is not null)
            {
                var trimmed = patch.Smtp.Host.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                {
                    if (!IntegrationUrlValidator.TryValidateSmtpHost(trimmed, out var normalizedHost, out var hostErr))
                    {
                        errors["email.smtp.host"] = [hostErr ?? "Invalid SMTP host."];
                    }
                    else
                    {
                        email.Smtp.Host = normalizedHost;
                        AddSetting(settingWrites, changedSettingNames, "EMAIL", "Smtp", "Host", normalizedHost, "STRING");
                    }
                }
                else
                {
                    email.Smtp.Host = string.Empty;
                    AddSetting(settingWrites, changedSettingNames, "EMAIL", "Smtp", "Host", string.Empty, "STRING");
                }
            }

            if (patch.Smtp.Port.HasValue)
            {
                if (patch.Smtp.Port.Value is < 1 or > 65535)
                {
                    errors["email.smtp.port"] = ["SMTP port must be between 1 and 65535."];
                }
                else
                {
                    email.Smtp.Port = patch.Smtp.Port.Value;
                    AddSetting(settingWrites, changedSettingNames, "EMAIL", "Smtp", "Port", email.Smtp.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), "INT");
                }
            }

            if (patch.Smtp.UseSsl.HasValue)
            {
                email.Smtp.UseSsl = patch.Smtp.UseSsl.Value;
                AddSetting(settingWrites, changedSettingNames, "EMAIL", "Smtp", "UseSsl", BoolStr(email.Smtp.UseSsl), "BOOL");
            }

            if (patch.Smtp.Username is not null)
            {
                var trimmed = patch.Smtp.Username.Trim();
                email.Smtp.Username = trimmed;
                AddSetting(settingWrites, changedSettingNames, "EMAIL", "Smtp", "Username", trimmed, "STRING");
            }

            HandleSecretPatch(
                patch.Smtp.Password,
                "EMAIL",
                "Smtp",
                "Password",
                val => email.Smtp.Password = val,
                keyErrors,
                secretWrites,
                updatedSecretNames,
                clearedSecretNames);
        }

        if (patch.Azure is not null)
        {
            if (patch.Azure.SenderAddress is not null)
            {
                var trimmed = patch.Azure.SenderAddress.Trim();
                if (!string.IsNullOrEmpty(trimmed) && !IsValidSingleEmail(trimmed))
                {
                    errors["email.azure.senderAddress"] = ["Enter a valid Azure Sender Address or leave blank."];
                }
                else
                {
                    email.Azure.SenderAddress = trimmed;
                    AddSetting(settingWrites, changedSettingNames, "EMAIL", "AzureEmail", "SenderAddress", trimmed, "EMAIL");
                }
            }

            if (patch.Azure.WaitForCompletion.HasValue)
            {
                email.Azure.WaitForCompletion = patch.Azure.WaitForCompletion.Value;
                AddSetting(settingWrites, changedSettingNames, "EMAIL", "AzureEmail", "WaitForCompletion", BoolStr(email.Azure.WaitForCompletion), "BOOL");
            }

            HandleSecretPatch(
                patch.Azure.ConnectionString,
                "EMAIL",
                "AzureEmail",
                "ConnectionString",
                val => email.Azure.ConnectionString = val,
                keyErrors,
                secretWrites,
                updatedSecretNames,
                clearedSecretNames);
        }

        if (patch.Resend is not null)
        {
            if (patch.Resend.BaseUrl is not null)
            {
                var trimmed = patch.Resend.BaseUrl.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                {
                    if (!IntegrationUrlValidator.TryValidateHttpsBaseUrl(trimmed, out var normUrl, out var urlErr))
                    {
                        errors["email.resend.baseUrl"] = [urlErr ?? "Invalid Resend Base URL."];
                    }
                    else
                    {
                        resend.BaseUrl = normUrl;
                        AddSetting(settingWrites, changedSettingNames, "EMAIL", "Resend", "BaseUrl", normUrl, "URL");
                    }
                }
                else
                {
                    resend.BaseUrl = "https://api.resend.com";
                    AddSetting(settingWrites, changedSettingNames, "EMAIL", "Resend", "BaseUrl", resend.BaseUrl, "URL");
                }
            }

            if (patch.Resend.FromEmail is not null)
            {
                var trimmed = patch.Resend.FromEmail.Trim();
                if (!string.IsNullOrEmpty(trimmed) && !IsValidSingleEmail(trimmed))
                {
                    errors["email.resend.fromEmail"] = ["Enter a valid Resend From Email address or leave blank."];
                }
                else
                {
                    resend.FromEmail = trimmed;
                    AddSetting(settingWrites, changedSettingNames, "EMAIL", "Resend", "FromEmail", trimmed, "EMAIL");
                }
            }

            if (patch.Resend.FromName is not null)
            {
                var trimmed = patch.Resend.FromName.Trim();
                resend.FromName = trimmed;
                AddSetting(settingWrites, changedSettingNames, "EMAIL", "Resend", "FromName", trimmed, "STRING");
            }

            if (patch.Resend.TimeoutSeconds.HasValue)
            {
                if (patch.Resend.TimeoutSeconds.Value is < 2 or > 60)
                {
                    errors["email.resend.timeoutSeconds"] = ["Resend timeout must be between 2 and 60 seconds."];
                }
                else
                {
                    resend.TimeoutSeconds = patch.Resend.TimeoutSeconds.Value;
                    AddSetting(settingWrites, changedSettingNames, "EMAIL", "Resend", "TimeoutSeconds", resend.TimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture), "INT");
                }
            }

            HandleSecretPatch(
                patch.Resend.ApiKey,
                "EMAIL",
                "Resend",
                "ApiKey",
                val => resend.ApiKey = val,
                keyErrors,
                secretWrites,
                updatedSecretNames,
                clearedSecretNames);
        }
    }

    private void CollectAndValidateSmsPatch(
        SmsUpdatePatch patch,
        SmsOptions sms,
        HashSet<string> keyErrors,
        Dictionary<string, string[]> errors,
        List<PendingSettingWrite> settingWrites,
        List<PendingSecretWrite> secretWrites,
        List<string> changedSettingNames,
        List<string> updatedSecretNames,
        List<string> clearedSecretNames)
    {
        if (patch.Enabled.HasValue)
        {
            sms.Enabled = patch.Enabled.Value;
            AddSetting(settingWrites, changedSettingNames, "SMS", "General", "Enabled", BoolStr(sms.Enabled), "BOOL");
        }

        if (patch.Provider is not null)
        {
            var norm = NormalizeSmsProvider(patch.Provider);
            if (norm is not ("DryRun" or "Itexmo" or "Semaphore" or "M360"))
            {
                errors["sms.provider"] = ["SMS provider must be DryRun, Itexmo, Semaphore, or M360."];
            }
            else
            {
                sms.Provider = norm;
                AddSetting(settingWrites, changedSettingNames, "SMS", "General", "Provider", norm, "STRING");
            }
        }

        if (patch.DryRun.HasValue)
        {
            sms.DryRun = patch.DryRun.Value;
            AddSetting(settingWrites, changedSettingNames, "SMS", "General", "DryRun", BoolStr(sms.DryRun), "BOOL");
        }

        if (patch.SenderName is not null)
        {
            var trimmed = patch.SenderName.Trim();
            if (trimmed.Length > 32)
            {
                errors["sms.senderName"] = ["Default Sender Name must not exceed 32 characters."];
            }
            else
            {
                sms.SenderName = trimmed;
                AddSetting(settingWrites, changedSettingNames, "SMS", "General", "SenderName", trimmed, "STRING");
            }
        }

        if (patch.RedirectAllTo is not null)
        {
            var trimmed = patch.RedirectAllTo.Trim();
            if (!string.IsNullOrEmpty(trimmed))
            {
                var first = trimmed.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
                if (!SmsTextHelper.TryNormalizePhilippineMobile(first, out _))
                {
                    errors["sms.redirectAllTo"] = ["SMS Redirect All To must be a valid Philippine mobile number (e.g. 09171234567)."];
                }
                else
                {
                    sms.RedirectAllTo = trimmed;
                    AddSetting(settingWrites, changedSettingNames, "SMS", "General", "RedirectAllTo", trimmed, "STRING");
                }
            }
            else
            {
                sms.RedirectAllTo = string.Empty;
                AddSetting(settingWrites, changedSettingNames, "SMS", "General", "RedirectAllTo", string.Empty, "STRING");
            }
        }

        if (patch.MessagePrefix is not null)
        {
            if (patch.MessagePrefix.Length > 100 || patch.MessagePrefix.Contains('\r') || patch.MessagePrefix.Contains('\n'))
            {
                errors["sms.messagePrefix"] = ["SMS Message Prefix must be a single line under 100 characters."];
            }
            else
            {
                sms.MessagePrefix = patch.MessagePrefix;
                AddSetting(settingWrites, changedSettingNames, "SMS", "General", "MessagePrefix", patch.MessagePrefix, "STRING");
            }
        }

        if (patch.RequireActiveActor.HasValue)
        {
            sms.RequireActiveActor = patch.RequireActiveActor.Value;
            AddSetting(settingWrites, changedSettingNames, "SMS", "General", "RequireActiveActor", BoolStr(sms.RequireActiveActor), "BOOL");
        }

        if (patch.TimeoutSeconds.HasValue)
        {
            if (patch.TimeoutSeconds.Value is < 5 or > 60)
            {
                errors["sms.timeoutSeconds"] = ["SMS timeout must be between 5 and 60 seconds."];
            }
            else
            {
                sms.TimeoutSeconds = patch.TimeoutSeconds.Value;
                AddSetting(settingWrites, changedSettingNames, "SMS", "General", "TimeoutSeconds", sms.TimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture), "INT");
            }
        }

        if (patch.MaxMessageLength.HasValue)
        {
            if (patch.MaxMessageLength.Value is < 160 or > 1600)
            {
                errors["sms.maxMessageLength"] = ["Max Message Length must be between 160 and 1600 characters."];
            }
            else
            {
                sms.MaxMessageLength = patch.MaxMessageLength.Value;
                AddSetting(settingWrites, changedSettingNames, "SMS", "General", "MaxMessageLength", sms.MaxMessageLength.ToString(System.Globalization.CultureInfo.InvariantCulture), "INT");
            }
        }

        if (patch.DuplicateCooldownSeconds.HasValue)
        {
            if (patch.DuplicateCooldownSeconds.Value is < 0 or > 86400)
            {
                errors["sms.duplicateCooldownSeconds"] = ["Duplicate Cooldown must be between 0 and 86400 seconds."];
            }
            else
            {
                sms.DuplicateCooldownSeconds = patch.DuplicateCooldownSeconds.Value;
                AddSetting(settingWrites, changedSettingNames, "SMS", "General", "DuplicateCooldownSeconds", sms.DuplicateCooldownSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture), "INT");
            }
        }

        if (patch.PerRecipientHourlyLimit.HasValue)
        {
            if (patch.PerRecipientHourlyLimit.Value is < 0 or > 1000)
            {
                errors["sms.perRecipientHourlyLimit"] = ["Per-Recipient Hourly Limit must be between 0 and 1000."];
            }
            else
            {
                sms.PerRecipientHourlyLimit = patch.PerRecipientHourlyLimit.Value;
                AddSetting(settingWrites, changedSettingNames, "SMS", "General", "PerRecipientHourlyLimit", sms.PerRecipientHourlyLimit.ToString(System.Globalization.CultureInfo.InvariantCulture), "INT");
            }
        }

        if (patch.DailyGlobalLimit.HasValue)
        {
            if (patch.DailyGlobalLimit.Value is < 0 or > 100000)
            {
                errors["sms.dailyGlobalLimit"] = ["Daily Global Limit must be between 0 and 100000."];
            }
            else
            {
                sms.DailyGlobalLimit = patch.DailyGlobalLimit.Value;
                AddSetting(settingWrites, changedSettingNames, "SMS", "General", "DailyGlobalLimit", sms.DailyGlobalLimit.ToString(System.Globalization.CultureInfo.InvariantCulture), "INT");
            }
        }

        if (patch.BalanceCacheSeconds.HasValue)
        {
            if (patch.BalanceCacheSeconds.Value is < 30 or > 3600)
            {
                errors["sms.balanceCacheSeconds"] = ["Balance Cache TTL must be between 30 and 3600 seconds."];
            }
            else
            {
                sms.BalanceCacheSeconds = patch.BalanceCacheSeconds.Value;
                AddSetting(settingWrites, changedSettingNames, "SMS", "General", "BalanceCacheSeconds", sms.BalanceCacheSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture), "INT");
            }
        }

        HandleSecretPatch(
            patch.InternalApiKey,
            "SMS",
            "General",
            "InternalApiKey",
            val => sms.InternalApiKey = val,
            keyErrors,
            secretWrites,
            updatedSecretNames,
            clearedSecretNames);

        HandleSecretPatch(
            patch.M360WebhookSecret,
            "SMS",
            "General",
            "M360WebhookSecret",
            val => sms.M360WebhookSecret = val,
            keyErrors,
            secretWrites,
            updatedSecretNames,
            clearedSecretNames);

        if (patch.Itexmo is not null)
        {
            if (patch.Itexmo.BaseUrl is not null)
            {
                var trimmed = patch.Itexmo.BaseUrl.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                {
                    if (!IntegrationUrlValidator.TryValidateHttpsBaseUrl(trimmed, out var normUrl, out var urlErr))
                    {
                        errors["sms.itexmo.baseUrl"] = [urlErr ?? "Invalid iTexMo Base URL."];
                    }
                    else
                    {
                        sms.Itexmo.BaseUrl = normUrl;
                        AddSetting(settingWrites, changedSettingNames, "SMS", "Itexmo", "BaseUrl", normUrl, "URL");
                    }
                }
                else
                {
                    sms.Itexmo.BaseUrl = "https://api.itexmo.com/api";
                    AddSetting(settingWrites, changedSettingNames, "SMS", "Itexmo", "BaseUrl", sms.Itexmo.BaseUrl, "URL");
                }
            }

            if (patch.Itexmo.Email is not null)
            {
                var trimmed = patch.Itexmo.Email.Trim();
                if (!string.IsNullOrEmpty(trimmed) && !IsValidSingleEmail(trimmed))
                {
                    errors["sms.itexmo.email"] = ["Enter a valid iTexMo Account Email address."];
                }
                else
                {
                    sms.Itexmo.Email = trimmed;
                    AddSetting(settingWrites, changedSettingNames, "SMS", "Itexmo", "Email", trimmed, "EMAIL");
                }
            }

            if (patch.Itexmo.SenderId is not null)
            {
                var trimmed = patch.Itexmo.SenderId.Trim();
                if (trimmed.Length > 11 || trimmed.Contains('\r') || trimmed.Contains('\n'))
                {
                    errors["sms.itexmo.senderId"] = ["iTexMo Sender ID must be a single line of at most 11 characters."];
                }
                else
                {
                    sms.Itexmo.SenderId = trimmed;
                    AddSetting(settingWrites, changedSettingNames, "SMS", "Itexmo", "SenderId", trimmed, "STRING");
                }
            }

            HandleSecretPatch(
                patch.Itexmo.Password,
                "SMS",
                "Itexmo",
                "Password",
                val => sms.Itexmo.Password = val,
                keyErrors,
                secretWrites,
                updatedSecretNames,
                clearedSecretNames);

            HandleSecretPatch(
                patch.Itexmo.ApiCode,
                "SMS",
                "Itexmo",
                "ApiCode",
                val => sms.Itexmo.ApiCode = val,
                keyErrors,
                secretWrites,
                updatedSecretNames,
                clearedSecretNames);
        }

        if (patch.Semaphore is not null)
        {
            if (patch.Semaphore.BaseUrl is not null)
            {
                var trimmed = patch.Semaphore.BaseUrl.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                {
                    if (!IntegrationUrlValidator.TryValidateHttpsBaseUrl(trimmed, out var normUrl, out var urlErr))
                    {
                        errors["sms.semaphore.baseUrl"] = [urlErr ?? "Invalid Semaphore Base URL."];
                    }
                    else
                    {
                        sms.Semaphore.BaseUrl = normUrl;
                        AddSetting(settingWrites, changedSettingNames, "SMS", "Semaphore", "BaseUrl", normUrl, "URL");
                    }
                }
                else
                {
                    sms.Semaphore.BaseUrl = "https://api.semaphore.co/api/v4";
                    AddSetting(settingWrites, changedSettingNames, "SMS", "Semaphore", "BaseUrl", sms.Semaphore.BaseUrl, "URL");
                }
            }

            if (patch.Semaphore.SenderName is not null)
            {
                var trimmed = patch.Semaphore.SenderName.Trim();
                if (trimmed.Length > 32)
                {
                    errors["sms.semaphore.senderName"] = ["Semaphore Sender Name must not exceed 32 characters."];
                }
                else
                {
                    sms.Semaphore.SenderName = trimmed;
                    AddSetting(settingWrites, changedSettingNames, "SMS", "Semaphore", "SenderName", trimmed, "STRING");
                }
            }

            if (patch.Semaphore.UsePriorityEndpoint.HasValue)
            {
                sms.Semaphore.UsePriorityEndpoint = patch.Semaphore.UsePriorityEndpoint.Value;
                AddSetting(settingWrites, changedSettingNames, "SMS", "Semaphore", "UsePriorityEndpoint", BoolStr(sms.Semaphore.UsePriorityEndpoint), "BOOL");
            }

            HandleSecretPatch(
                patch.Semaphore.ApiKey,
                "SMS",
                "Semaphore",
                "ApiKey",
                val => sms.Semaphore.ApiKey = val,
                keyErrors,
                secretWrites,
                updatedSecretNames,
                clearedSecretNames);
        }

        if (patch.M360 is not null)
        {
            if (patch.M360.BaseUrl is not null)
            {
                var trimmed = patch.M360.BaseUrl.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                {
                    if (!IntegrationUrlValidator.TryValidateHttpsBaseUrl(trimmed, out var normUrl, out var urlErr))
                    {
                        errors["sms.m360.baseUrl"] = [urlErr ?? "Invalid M360 Base URL."];
                    }
                    else
                    {
                        sms.M360.BaseUrl = normUrl;
                        AddSetting(settingWrites, changedSettingNames, "SMS", "M360", "BaseUrl", normUrl, "URL");
                    }
                }
                else
                {
                    sms.M360.BaseUrl = "https://api.m360.com.ph/v3/api";
                    AddSetting(settingWrites, changedSettingNames, "SMS", "M360", "BaseUrl", sms.M360.BaseUrl, "URL");
                }
            }

            if (patch.M360.ShortcodeMask is not null)
            {
                var trimmed = patch.M360.ShortcodeMask.Trim();
                if (trimmed.Length > 32)
                {
                    errors["sms.m360.shortcodeMask"] = ["M360 Shortcode Mask must not exceed 32 characters."];
                }
                else
                {
                    sms.M360.ShortcodeMask = trimmed;
                    AddSetting(settingWrites, changedSettingNames, "SMS", "M360", "ShortcodeMask", trimmed, "STRING");
                }
            }

            if (patch.M360.IsIntl.HasValue)
            {
                sms.M360.IsIntl = patch.M360.IsIntl.Value;
                AddSetting(settingWrites, changedSettingNames, "SMS", "M360", "IsIntl", BoolStr(sms.M360.IsIntl), "BOOL");
            }

            HandleSecretPatch(
                patch.M360.AppKey,
                "SMS",
                "M360",
                "AppKey",
                val => sms.M360.AppKey = val,
                keyErrors,
                secretWrites,
                updatedSecretNames,
                clearedSecretNames);

            HandleSecretPatch(
                patch.M360.AppSecret,
                "SMS",
                "M360",
                "AppSecret",
                val => sms.M360.AppSecret = val,
                keyErrors,
                secretWrites,
                updatedSecretNames,
                clearedSecretNames);
        }
    }

    private static void HandleSecretPatch(
        SecretUpdateInput? input,
        string category,
        string provider,
        string key,
        Action<string> applyInMemory,
        HashSet<string> keyErrors,
        List<PendingSecretWrite> secretWrites,
        List<string> updatedNames,
        List<string> clearedNames)
    {
        if (input is null)
        {
            return;
        }

        if (input.Clear)
        {
            applyInMemory(string.Empty);
            keyErrors.Remove($"{category}|{provider}");
            secretWrites.Add(new PendingSecretWrite(category, provider, key, null, Clear: true));
            clearedNames.Add($"{category}.{provider}.{key}");
            return;
        }

        var trimmed = input.Value?.Trim();
        if (!string.IsNullOrEmpty(trimmed))
        {
            applyInMemory(trimmed);
            keyErrors.Remove($"{category}|{provider}");
            secretWrites.Add(new PendingSecretWrite(category, provider, key, trimmed, Clear: false));
            updatedNames.Add($"{category}.{provider}.{key}");
        }
    }

    private static void AddSetting(
        List<PendingSettingWrite> writes,
        List<string> changedNames,
        string category,
        string provider,
        string key,
        string value,
        string valueType)
    {
        writes.Add(new PendingSettingWrite(category, provider, key, value, valueType));
        changedNames.Add($"{category}.{provider}.{key}");
    }

    private async Task UpsertSettingAsync(
        SqlConnection conn,
        System.Data.Common.DbTransaction tx,
        PendingSettingWrite item,
        SettingsAdminActor actor,
        CancellationToken ct)
    {
        const string sql = """
            UPDATE dbo.IntegrationSettings
            SET SettingValue = @Value,
                ValueType = @ValueType,
                UpdatedByEmail = @ByEmail,
                UpdatedByName = @ByName,
                UpdatedAtUtc = SYSUTCDATETIME()
            WHERE EnvironmentName = @Env
              AND Category = @Category
              AND Provider = @Provider
              AND SettingKey = @Key;

            IF @@ROWCOUNT = 0
            BEGIN
                INSERT INTO dbo.IntegrationSettings (
                    EnvironmentName, Category, Provider, SettingKey, SettingValue, ValueType,
                    UpdatedByEmail, UpdatedByName, UpdatedAtUtc
                )
                VALUES (
                    @Env, @Category, @Provider, @Key, @Value, @ValueType,
                    @ByEmail, @ByName, SYSUTCDATETIME()
                );
            END;
            """;

        var p = new DynamicParameters();
        p.Add("Env", _environmentName, DbType.AnsiString, size: 30);
        p.Add("Category", item.Category, DbType.AnsiString, size: 30);
        p.Add("Provider", item.Provider, DbType.AnsiString, size: 40);
        p.Add("Key", item.Key, DbType.AnsiString, size: 80);
        p.Add("Value", AuditWriter.Truncate(item.Value, 2000) ?? string.Empty, DbType.String, size: 2000);
        p.Add("ValueType", item.ValueType, DbType.AnsiString, size: 20);
        p.Add("ByEmail", AuditWriter.Truncate(actor.Email, 150), DbType.String, size: 150);
        p.Add("ByName", AuditWriter.Truncate(actor.Name, 150), DbType.String, size: 150);

        await conn.ExecuteAsync(new CommandDefinition(sql, p, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
    }

    private async Task UpsertSecretAsync(
        SqlConnection conn,
        System.Data.Common.DbTransaction tx,
        string category,
        string provider,
        string key,
        string plaintext,
        SettingsAdminActor actor,
        CancellationToken ct)
    {
        var aad = IntegrationSecretProtector.BuildAad(_environmentName, category, provider, key);
        var (ciphertext, nonce, tag) = _protector.Encrypt(plaintext, aad);
        var maskedHint = IntegrationSecretProtector.MaskSecret(key, plaintext);

        const string sql = """
            UPDATE dbo.IntegrationSecrets
            SET Ciphertext = @Ciphertext,
                Nonce = @Nonce,
                AuthTag = @AuthTag,
                KeyVersion = 1,
                MaskedHint = @MaskedHint,
                UpdatedByEmail = @ByEmail,
                UpdatedByName = @ByName,
                UpdatedAtUtc = SYSUTCDATETIME()
            WHERE EnvironmentName = @Env
              AND Category = @Category
              AND Provider = @Provider
              AND SecretKey = @Key;

            IF @@ROWCOUNT = 0
            BEGIN
                INSERT INTO dbo.IntegrationSecrets (
                    EnvironmentName, Category, Provider, SecretKey,
                    Ciphertext, Nonce, AuthTag, KeyVersion, MaskedHint,
                    UpdatedByEmail, UpdatedByName, UpdatedAtUtc
                )
                VALUES (
                    @Env, @Category, @Provider, @Key,
                    @Ciphertext, @Nonce, @AuthTag, 1, @MaskedHint,
                    @ByEmail, @ByName, SYSUTCDATETIME()
                );
            END;
            """;

        var p = new DynamicParameters();
        p.Add("Env", _environmentName, DbType.AnsiString, size: 30);
        p.Add("Category", category, DbType.AnsiString, size: 30);
        p.Add("Provider", provider, DbType.AnsiString, size: 40);
        p.Add("Key", key, DbType.AnsiString, size: 80);
        p.Add("Ciphertext", ciphertext, DbType.Binary);
        p.Add("Nonce", nonce, DbType.Binary, size: 12);
        p.Add("AuthTag", tag, DbType.Binary, size: 16);
        p.Add("MaskedHint", AuditWriter.Truncate(maskedHint, 64) ?? "••••••••", DbType.String, size: 64);
        p.Add("ByEmail", AuditWriter.Truncate(actor.Email, 150), DbType.String, size: 150);
        p.Add("ByName", AuditWriter.Truncate(actor.Name, 150), DbType.String, size: 150);

        await conn.ExecuteAsync(new CommandDefinition(sql, p, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
    }

    private async Task DeleteSecretAsync(
        SqlConnection conn,
        System.Data.Common.DbTransaction tx,
        string category,
        string provider,
        string key,
        CancellationToken ct)
    {
        const string sql = """
            DELETE FROM dbo.IntegrationSecrets
            WHERE EnvironmentName = @Env
              AND Category = @Category
              AND Provider = @Provider
              AND SecretKey = @Key;
            """;

        var p = new DynamicParameters();
        p.Add("Env", _environmentName, DbType.AnsiString, size: 30);
        p.Add("Category", category, DbType.AnsiString, size: 30);
        p.Add("Provider", provider, DbType.AnsiString, size: 40);
        p.Add("Key", key, DbType.AnsiString, size: 80);

        await conn.ExecuteAsync(new CommandDefinition(sql, p, transaction: tx, commandTimeout: _db.CommandTimeoutSeconds, cancellationToken: ct));
    }

    private static List<PendingSettingWrite> EnumerateServerSettings(EmailOptions email, ResendOptions resend, SmsOptions sms) =>
    [
        new("EMAIL", "General", "Enabled", BoolStr(email.Enabled), "BOOL"),
        new("EMAIL", "General", "Provider", NormalizeEmailProvider(email.Provider), "STRING"),
        new("EMAIL", "General", "FromEmail", email.FromEmail ?? string.Empty, "EMAIL"),
        new("EMAIL", "General", "FromName", email.FromName ?? string.Empty, "STRING"),
        new("EMAIL", "General", "ReplyToEmail", email.ReplyToEmail ?? string.Empty, "EMAIL"),
        new("EMAIL", "General", "RedirectAllTo", email.RedirectAllTo ?? string.Empty, "EMAIL_LIST"),
        new("EMAIL", "General", "AllowedRecipients", email.AllowedRecipients ?? string.Empty, "EMAIL_LIST"),
        new("EMAIL", "General", "AllowManualRecipientOverride", BoolStr(email.AllowManualRecipientOverride), "BOOL"),
        new("EMAIL", "General", "SubjectPrefix", email.SubjectPrefix ?? string.Empty, "STRING"),
        new("EMAIL", "General", "RequireActiveActor", BoolStr(email.RequireActiveActor), "BOOL"),
        new("EMAIL", "General", "TimeoutSeconds", email.TimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture), "INT"),

        new("EMAIL", "Smtp", "Host", email.Smtp.Host ?? string.Empty, "STRING"),
        new("EMAIL", "Smtp", "Port", email.Smtp.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), "INT"),
        new("EMAIL", "Smtp", "UseSsl", BoolStr(email.Smtp.UseSsl), "BOOL"),
        new("EMAIL", "Smtp", "Username", email.Smtp.Username ?? string.Empty, "STRING"),

        new("EMAIL", "AzureEmail", "SenderAddress", email.Azure.SenderAddress ?? string.Empty, "EMAIL"),
        new("EMAIL", "AzureEmail", "WaitForCompletion", BoolStr(email.Azure.WaitForCompletion), "BOOL"),

        new("EMAIL", "Resend", "BaseUrl", resend.BaseUrl ?? "https://api.resend.com", "URL"),
        new("EMAIL", "Resend", "FromEmail", resend.FromEmail ?? string.Empty, "EMAIL"),
        new("EMAIL", "Resend", "FromName", resend.FromName ?? string.Empty, "STRING"),
        new("EMAIL", "Resend", "TimeoutSeconds", resend.TimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture), "INT"),

        new("SMS", "General", "Enabled", BoolStr(sms.Enabled), "BOOL"),
        new("SMS", "General", "Provider", NormalizeSmsProvider(sms.Provider), "STRING"),
        new("SMS", "General", "DryRun", BoolStr(sms.DryRun), "BOOL"),
        new("SMS", "General", "SenderName", sms.SenderName ?? string.Empty, "STRING"),
        new("SMS", "General", "RedirectAllTo", sms.RedirectAllTo ?? string.Empty, "STRING"),
        new("SMS", "General", "MessagePrefix", sms.MessagePrefix ?? string.Empty, "STRING"),
        new("SMS", "General", "RequireActiveActor", BoolStr(sms.RequireActiveActor), "BOOL"),
        new("SMS", "General", "TimeoutSeconds", sms.TimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture), "INT"),
        new("SMS", "General", "MaxMessageLength", sms.MaxMessageLength.ToString(System.Globalization.CultureInfo.InvariantCulture), "INT"),
        new("SMS", "General", "DuplicateCooldownSeconds", sms.DuplicateCooldownSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture), "INT"),
        new("SMS", "General", "PerRecipientHourlyLimit", sms.PerRecipientHourlyLimit.ToString(System.Globalization.CultureInfo.InvariantCulture), "INT"),
        new("SMS", "General", "DailyGlobalLimit", sms.DailyGlobalLimit.ToString(System.Globalization.CultureInfo.InvariantCulture), "INT"),
        new("SMS", "General", "BalanceCacheSeconds", sms.BalanceCacheSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture), "INT"),

        new("SMS", "Itexmo", "BaseUrl", sms.Itexmo.BaseUrl ?? "https://api.itexmo.com/api", "URL"),
        new("SMS", "Itexmo", "Email", sms.Itexmo.Email ?? string.Empty, "EMAIL"),
        new("SMS", "Itexmo", "SenderId", sms.Itexmo.SenderId ?? string.Empty, "STRING"),

        new("SMS", "Semaphore", "BaseUrl", sms.Semaphore.BaseUrl ?? "https://api.semaphore.co/api/v4", "URL"),
        new("SMS", "Semaphore", "SenderName", sms.Semaphore.SenderName ?? string.Empty, "STRING"),
        new("SMS", "Semaphore", "UsePriorityEndpoint", BoolStr(sms.Semaphore.UsePriorityEndpoint), "BOOL"),

        new("SMS", "M360", "BaseUrl", sms.M360.BaseUrl ?? "https://api.m360.com.ph/v3/api", "URL"),
        new("SMS", "M360", "ShortcodeMask", sms.M360.ShortcodeMask ?? string.Empty, "STRING"),
        new("SMS", "M360", "IsIntl", BoolStr(sms.M360.IsIntl), "BOOL")
    ];

    private static List<PendingSecretWrite> EnumerateServerSecrets(EmailOptions email, ResendOptions resend, SmsOptions sms) =>
    [
        new("EMAIL", "Smtp", "Password", email.Smtp.Password, Clear: false),
        new("EMAIL", "AzureEmail", "ConnectionString", email.Azure.ConnectionString, Clear: false),
        new("EMAIL", "Resend", "ApiKey", resend.ApiKey, Clear: false),
        new("SMS", "General", "InternalApiKey", sms.InternalApiKey, Clear: false),
        new("SMS", "General", "M360WebhookSecret", sms.M360WebhookSecret, Clear: false),
        new("SMS", "Itexmo", "Password", sms.Itexmo.Password, Clear: false),
        new("SMS", "Itexmo", "ApiCode", sms.Itexmo.ApiCode, Clear: false),
        new("SMS", "Semaphore", "ApiKey", sms.Semaphore.ApiKey, Clear: false),
        new("SMS", "M360", "AppKey", sms.M360.AppKey, Clear: false),
        new("SMS", "M360", "AppSecret", sms.M360.AppSecret, Clear: false)
    ];

    private static bool ApplySettingValue(
        string cat,
        string prov,
        string key,
        string? rawValue,
        EmailOptions email,
        ResendOptions resend,
        SmsOptions sms)
    {
        var val = rawValue ?? string.Empty;
        switch ($"{cat}|{prov}|{key}".ToUpperInvariant())
        {
            case "EMAIL|GENERAL|ENABLED":
                if (TryParseBool(val, out var emailEnabled)) { email.Enabled = emailEnabled; return true; }
                return false;
            case "EMAIL|GENERAL|PROVIDER":
                email.Provider = NormalizeEmailProvider(val);
                return true;
            case "EMAIL|GENERAL|FROMEMAIL":
                email.FromEmail = val.Trim();
                return true;
            case "EMAIL|GENERAL|FROMNAME":
                email.FromName = val.Trim();
                return true;
            case "EMAIL|GENERAL|REPLYTOEMAIL":
                email.ReplyToEmail = val.Trim();
                return true;
            case "EMAIL|GENERAL|REDIRECTALLTO":
                email.RedirectAllTo = val.Trim();
                return true;
            case "EMAIL|GENERAL|ALLOWEDRECIPIENTS":
                email.AllowedRecipients = val.Trim();
                return true;
            case "EMAIL|GENERAL|ALLOWMANUALRECIPIENTOVERRIDE":
                if (TryParseBool(val, out var allowOverride)) { email.AllowManualRecipientOverride = allowOverride; return true; }
                return false;
            case "EMAIL|GENERAL|SUBJECTPREFIX":
                email.SubjectPrefix = val;
                return true;
            case "EMAIL|GENERAL|REQUIREACTIVEACTOR":
                if (TryParseBool(val, out var reqActor)) { email.RequireActiveActor = reqActor; return true; }
                return false;
            case "EMAIL|GENERAL|TIMEOUTSECONDS":
                if (int.TryParse(val, out var emailTimeout)) { email.TimeoutSeconds = Math.Clamp(emailTimeout, 5, 120); return true; }
                return false;

            case "EMAIL|SMTP|HOST":
                email.Smtp.Host = val.Trim();
                return true;
            case "EMAIL|SMTP|PORT":
                if (int.TryParse(val, out var port)) { email.Smtp.Port = Math.Clamp(port, 1, 65535); return true; }
                return false;
            case "EMAIL|SMTP|USESSL":
                if (TryParseBool(val, out var useSsl)) { email.Smtp.UseSsl = useSsl; return true; }
                return false;
            case "EMAIL|SMTP|USERNAME":
                email.Smtp.Username = val.Trim();
                return true;

            case "EMAIL|AZUREEMAIL|SENDERADDRESS":
                email.Azure.SenderAddress = val.Trim();
                return true;
            case "EMAIL|AZUREEMAIL|WAITFORCOMPLETION":
                if (TryParseBool(val, out var waitComp)) { email.Azure.WaitForCompletion = waitComp; return true; }
                return false;

            case "EMAIL|RESEND|BASEURL":
                resend.BaseUrl = string.IsNullOrWhiteSpace(val) ? "https://api.resend.com" : val.Trim();
                return true;
            case "EMAIL|RESEND|FROMEMAIL":
                resend.FromEmail = val.Trim();
                return true;
            case "EMAIL|RESEND|FROMNAME":
                resend.FromName = val.Trim();
                return true;
            case "EMAIL|RESEND|TIMEOUTSECONDS":
                if (int.TryParse(val, out var rTimeout)) { resend.TimeoutSeconds = Math.Clamp(rTimeout, 2, 60); return true; }
                return false;

            case "SMS|GENERAL|ENABLED":
                if (TryParseBool(val, out var smsEnabled)) { sms.Enabled = smsEnabled; return true; }
                return false;
            case "SMS|GENERAL|PROVIDER":
                sms.Provider = NormalizeSmsProvider(val);
                return true;
            case "SMS|GENERAL|DRYRUN":
                if (TryParseBool(val, out var dryRun)) { sms.DryRun = dryRun; return true; }
                return false;
            case "SMS|GENERAL|SENDERNAME":
                sms.SenderName = val.Trim();
                return true;
            case "SMS|GENERAL|REDIRECTALLTO":
                sms.RedirectAllTo = val.Trim();
                return true;
            case "SMS|GENERAL|MESSAGEPREFIX":
                sms.MessagePrefix = val;
                return true;
            case "SMS|GENERAL|REQUIREACTIVEACTOR":
                if (TryParseBool(val, out var smsReqActor)) { sms.RequireActiveActor = smsReqActor; return true; }
                return false;
            case "SMS|GENERAL|TIMEOUTSECONDS":
                if (int.TryParse(val, out var smsTimeout)) { sms.TimeoutSeconds = Math.Clamp(smsTimeout, 5, 60); return true; }
                return false;
            case "SMS|GENERAL|MAXMESSAGELENGTH":
                if (int.TryParse(val, out var maxLen)) { sms.MaxMessageLength = Math.Clamp(maxLen, 160, 1600); return true; }
                return false;
            case "SMS|GENERAL|DUPLICATECOOLDOWNSECONDS":
                if (int.TryParse(val, out var dupCooldown)) { sms.DuplicateCooldownSeconds = Math.Max(0, dupCooldown); return true; }
                return false;
            case "SMS|GENERAL|PERRECIPIENTHOURLYLIMIT":
                if (int.TryParse(val, out var hourly)) { sms.PerRecipientHourlyLimit = Math.Max(0, hourly); return true; }
                return false;
            case "SMS|GENERAL|DAILYGLOBALLIMIT":
                if (int.TryParse(val, out var daily)) { sms.DailyGlobalLimit = Math.Max(0, daily); return true; }
                return false;
            case "SMS|GENERAL|BALANCECACHESECONDS":
                if (int.TryParse(val, out var balCache)) { sms.BalanceCacheSeconds = Math.Clamp(balCache, 30, 3600); return true; }
                return false;

            case "SMS|ITEXMO|BASEURL":
                sms.Itexmo.BaseUrl = string.IsNullOrWhiteSpace(val) ? "https://api.itexmo.com/api" : val.Trim();
                return true;
            case "SMS|ITEXMO|EMAIL":
                sms.Itexmo.Email = val.Trim();
                return true;
            case "SMS|ITEXMO|SENDERID":
                sms.Itexmo.SenderId = val.Trim();
                return true;

            case "SMS|SEMAPHORE|BASEURL":
                sms.Semaphore.BaseUrl = string.IsNullOrWhiteSpace(val) ? "https://api.semaphore.co/api/v4" : val.Trim();
                return true;
            case "SMS|SEMAPHORE|SENDERNAME":
                sms.Semaphore.SenderName = val.Trim();
                return true;
            case "SMS|SEMAPHORE|USEPRIORITYENDPOINT":
                if (TryParseBool(val, out var usePrio)) { sms.Semaphore.UsePriorityEndpoint = usePrio; return true; }
                return false;

            case "SMS|M360|BASEURL":
                sms.M360.BaseUrl = string.IsNullOrWhiteSpace(val) ? "https://api.m360.com.ph/v3/api" : val.Trim();
                return true;
            case "SMS|M360|SHORTCODEMASK":
                sms.M360.ShortcodeMask = val.Trim();
                return true;
            case "SMS|M360|ISINTL":
                if (TryParseBool(val, out var isIntl)) { sms.M360.IsIntl = isIntl; return true; }
                return false;

            default:
                return false;
        }
    }

    private static bool IsKnownSecretKey(string cat, string prov, string key) =>
        $"{cat}|{prov}|{key}".ToUpperInvariant() is
            "EMAIL|SMTP|PASSWORD" or
            "EMAIL|AZUREEMAIL|CONNECTIONSTRING" or
            "EMAIL|RESEND|APIKEY" or
            "SMS|GENERAL|INTERNALAPIKEY" or
            "SMS|GENERAL|M360WEBHOOKSECRET" or
            "SMS|ITEXMO|PASSWORD" or
            "SMS|ITEXMO|APICODE" or
            "SMS|SEMAPHORE|APIKEY" or
            "SMS|M360|APPKEY" or
            "SMS|M360|APPSECRET";

    private static void SetSecretValue(
        string cat,
        string prov,
        string key,
        string value,
        EmailOptions email,
        ResendOptions resend,
        SmsOptions sms)
    {
        switch ($"{cat}|{prov}|{key}".ToUpperInvariant())
        {
            case "EMAIL|SMTP|PASSWORD":
                email.Smtp.Password = value;
                break;
            case "EMAIL|AZUREEMAIL|CONNECTIONSTRING":
                email.Azure.ConnectionString = value;
                break;
            case "EMAIL|RESEND|APIKEY":
                resend.ApiKey = value;
                break;
            case "SMS|GENERAL|INTERNALAPIKEY":
                sms.InternalApiKey = value;
                break;
            case "SMS|GENERAL|M360WEBHOOKSECRET":
                sms.M360WebhookSecret = value;
                break;
            case "SMS|ITEXMO|PASSWORD":
                sms.Itexmo.Password = value;
                break;
            case "SMS|ITEXMO|APICODE":
                sms.Itexmo.ApiCode = value;
                break;
            case "SMS|SEMAPHORE|APIKEY":
                sms.Semaphore.ApiKey = value;
                break;
            case "SMS|M360|APPKEY":
                sms.M360.AppKey = value;
                break;
            case "SMS|M360|APPSECRET":
                sms.M360.AppSecret = value;
                break;
        }
    }

    public static EmailOptions CloneEmailOptions(EmailOptions src) => new()
    {
        Enabled = src.Enabled,
        Provider = src.Provider,
        FromEmail = src.FromEmail,
        FromName = src.FromName,
        ReplyToEmail = src.ReplyToEmail,
        RedirectAllTo = src.RedirectAllTo,
        AllowedRecipients = src.AllowedRecipients,
        AllowManualRecipientOverride = src.AllowManualRecipientOverride,
        SubjectPrefix = src.SubjectPrefix,
        RequireActiveActor = src.RequireActiveActor,
        TimeoutSeconds = src.TimeoutSeconds,
        Smtp = new SmtpEmailOptions
        {
            Host = src.Smtp.Host,
            Port = src.Smtp.Port,
            UseSsl = src.Smtp.UseSsl,
            Username = src.Smtp.Username,
            Password = src.Smtp.Password
        },
        Azure = new AzureEmailOptions
        {
            ConnectionString = src.Azure.ConnectionString,
            SenderAddress = src.Azure.SenderAddress,
            WaitForCompletion = src.Azure.WaitForCompletion
        }
    };

    public static ResendOptions CloneResendOptions(ResendOptions src) => new()
    {
        Enabled = src.Enabled,
        ApiKey = src.ApiKey,
        BaseUrl = src.BaseUrl,
        FromEmail = src.FromEmail,
        FromName = src.FromName,
        TimeoutSeconds = src.TimeoutSeconds
    };

    public static SmsOptions CloneSmsOptions(SmsOptions src) => new()
    {
        Enabled = src.Enabled,
        Provider = src.Provider,
        DryRun = src.DryRun,
        SenderName = src.SenderName,
        RedirectAllTo = src.RedirectAllTo,
        MessagePrefix = src.MessagePrefix,
        InternalApiKey = src.InternalApiKey,
        RequireActiveActor = src.RequireActiveActor,
        TimeoutSeconds = src.TimeoutSeconds,
        MaxMessageLength = src.MaxMessageLength,
        DuplicateCooldownSeconds = src.DuplicateCooldownSeconds,
        PerRecipientHourlyLimit = src.PerRecipientHourlyLimit,
        DailyGlobalLimit = src.DailyGlobalLimit,
        BalanceCacheSeconds = src.BalanceCacheSeconds,
        M360WebhookSecret = src.M360WebhookSecret,
        Itexmo = new ItexmoSmsOptions
        {
            Email = src.Itexmo.Email,
            Password = src.Itexmo.Password,
            ApiCode = src.Itexmo.ApiCode,
            BaseUrl = src.Itexmo.BaseUrl,
            SenderId = src.Itexmo.SenderId
        },
        Semaphore = new SemaphoreSmsOptions
        {
            ApiKey = src.Semaphore.ApiKey,
            BaseUrl = src.Semaphore.BaseUrl,
            SenderName = src.Semaphore.SenderName,
            UsePriorityEndpoint = src.Semaphore.UsePriorityEndpoint
        },
        M360 = new M360SmsOptions
        {
            AppKey = src.M360.AppKey,
            AppSecret = src.M360.AppSecret,
            BaseUrl = src.M360.BaseUrl,
            ShortcodeMask = src.M360.ShortcodeMask,
            IsIntl = src.M360.IsIntl
        }
    };

    private static string NormalizeToken(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? string.Empty : raw.Trim().ToUpperInvariant();

    private static string NormalizeProviderToken(string cat, string? provider)
    {
        var raw = provider?.Trim() ?? string.Empty;
        if (string.Equals(raw, "General", StringComparison.OrdinalIgnoreCase))
        {
            return "General";
        }

        return cat == "EMAIL"
            ? NormalizeEmailProvider(raw)
            : cat == "SMS"
                ? NormalizeSmsProvider(raw)
                : raw;
    }

    private static void RecordLatestUpdate(Dictionary<string, DateTime> map, string key, DateTime dt)
    {
        if (!map.TryGetValue(key, out var existing) || dt > existing)
        {
            map[key] = dt;
        }
    }

    private static bool TryParseBool(string raw, out bool val)
    {
        if (bool.TryParse(raw.Trim(), out val))
        {
            return true;
        }

        if (raw.Trim() == "1") { val = true; return true; }
        if (raw.Trim() == "0") { val = false; return true; }
        return false;
    }

    private static string BoolStr(bool val) => val ? "true" : "false";

    private static bool IsValidSingleEmail(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length > 255 ||
            trimmed.Contains('\r') ||
            trimmed.Contains('\n') ||
            trimmed.Contains(',') ||
            trimmed.Contains(';'))
        {
            return false;
        }

        return MailAddress.TryCreate(trimmed, out var parsed) &&
               string.Equals(parsed.Address, trimmed, StringComparison.OrdinalIgnoreCase) &&
               parsed.Host.Contains('.');
    }

    private static bool TryValidateEmailList(string raw, out List<string> list)
    {
        list = [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!IsValidSingleEmail(part))
            {
                list.Clear();
                return false;
            }

            if (seen.Add(part))
            {
                list.Add(part);
            }
        }

        return list.Count > 0;
    }

    private static string TryNormalizeEmailList(string raw) =>
        TryValidateEmailList(raw, out var list) ? string.Join(", ", list) : raw.Trim();

    private static IResult SchemaNotReadyProblem() => Results.Problem(
        statusCode: StatusCodes.Status503ServiceUnavailable,
        title: "Integration settings schema not initialized",
        detail: "Apply Sql/010_integration_settings.sql to create dbo.IntegrationSettings, dbo.IntegrationSecrets, and dbo.IntegrationHealthChecks.");

    private sealed record PendingSettingWrite(string Category, string Provider, string Key, string Value, string ValueType);
    private sealed record PendingSecretWrite(string Category, string Provider, string Key, string? Plaintext, bool Clear);

    private sealed class SettingRow
    {
        public string Category { get; set; } = string.Empty;
        public string Provider { get; set; } = string.Empty;
        public string SettingKey { get; set; } = string.Empty;
        public string? SettingValue { get; set; }
        public DateTime UpdatedAtUtc { get; set; }
    }

    private sealed class SecretRow
    {
        public string Category { get; set; } = string.Empty;
        public string Provider { get; set; } = string.Empty;
        public string SecretKey { get; set; } = string.Empty;
        public byte[] Ciphertext { get; set; } = [];
        public byte[] Nonce { get; set; } = [];
        public byte[] AuthTag { get; set; } = [];
        public string MaskedHint { get; set; } = string.Empty;
        public DateTime UpdatedAtUtc { get; set; }
        public string? UpdatedByEmail { get; set; }
    }

    private sealed class HealthRow
    {
        public string Category { get; set; } = string.Empty;
        public string Provider { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public string? Message { get; set; }
        public int? LatencyMs { get; set; }
        public string? TestedByEmail { get; set; }
        public DateTime TestedAtUtc { get; set; }
    }
}
