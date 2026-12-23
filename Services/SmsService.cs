using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using SwitchReadApi.Common;
using SwitchReadApi.Configuration;
using SwitchReadApi.Models;

namespace SwitchReadApi.Services;

public sealed record SmsProviderSendResult(
    bool Success,
    bool IsDryRun,
    string Provider,
    string SenderName,
    string Status,
    string? ProviderMessageId,
    string? Error,
    string? RawResponseJson,
    string? Warning);

public sealed class SmsService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IntegrationConfigStore _configStore;
    private readonly ILogger<SmsService> _logger;
    private readonly SemaphoreSlim _balanceGate = new(1, 1);
    private readonly object _balanceCacheLock = new();

    private static readonly JsonSerializerOptions ItexmoJsonOptions = new()
    {
        PropertyNamingPolicy = null
    };

    private SmsBalanceDto? _cachedBalance;
    private string? _cachedBalanceProvider;
    private DateTimeOffset _balanceExpiresAt = DateTimeOffset.MinValue;

    public SmsService(
        IHttpClientFactory httpClientFactory,
        IntegrationConfigStore configStore,
        ILogger<SmsService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _configStore = configStore;
        _logger = logger;
    }

    private SmsOptions _options => _configStore.GetEffectiveSnapshot().Sms;

    public SmsOptions Options => _configStore.GetEffectiveSnapshot().Sms;

    public void InvalidateBalanceCache()
    {
        lock (_balanceCacheLock)
        {
            _cachedBalance = null;
            _cachedBalanceProvider = null;
            _balanceExpiresAt = DateTimeOffset.MinValue;
        }
    }

    public string ResolveProviderName() => ResolveProviderName(_options);

    public static string ResolveProviderName(SmsOptions opts)
    {
        var raw = (opts.Provider ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(raw))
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

        if (string.Equals(raw, "DryRun", StringComparison.OrdinalIgnoreCase))
        {
            return "DryRun";
        }

        return raw;
    }

    public string ResolveSenderName(string provider) => ResolveSenderName(provider, _options);

    public static string ResolveSenderName(string provider, SmsOptions opts)
    {
        if (string.Equals(provider, "Itexmo", StringComparison.OrdinalIgnoreCase))
        {
            return string.IsNullOrWhiteSpace(opts.Itexmo.SenderId)
                ? string.Empty
                : opts.Itexmo.SenderId.Trim();
        }

        if (string.Equals(provider, "Semaphore", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(opts.Semaphore.SenderName))
        {
            return opts.Semaphore.SenderName.Trim();
        }

        if (string.Equals(provider, "M360", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(opts.M360.ShortcodeMask))
        {
            return opts.M360.ShortcodeMask.Trim();
        }

        return string.IsNullOrWhiteSpace(opts.SenderName)
            ? string.Empty
            : opts.SenderName.Trim();
    }

    public bool IsEffectiveDryRun(string? provider = null) =>
        IsEffectiveDryRun(_options, provider);

    public static bool IsEffectiveDryRun(SmsOptions opts, string? provider = null)
    {
        var activeProvider = provider ?? ResolveProviderName(opts);
        return opts.DryRun || string.Equals(activeProvider, "DryRun", StringComparison.OrdinalIgnoreCase);
    }

    public bool TryResolveEffectiveRecipient(string normalizedRecipient09, out string effective09, out string? error)
    {
        var opts = _options;
        if (string.IsNullOrWhiteSpace(opts.RedirectAllTo))
        {
            effective09 = normalizedRecipient09;
            error = null;
            return true;
        }

        var firstCandidate = opts.RedirectAllTo
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();

        if (!SmsTextHelper.TryNormalizePhilippineMobile(firstCandidate, out effective09))
        {
            effective09 = string.Empty;
            error = "Invalid Sms:RedirectAllTo configuration.";
            return false;
        }

        error = null;
        return true;
    }

    public string BuildFinalMessage(string rawMessage) => BuildFinalMessage(_options, rawMessage);

    public static string BuildFinalMessage(SmsOptions opts, string rawMessage)
    {
        var trimmed = rawMessage.Trim();
        var prefix = opts.MessagePrefix;
        return string.IsNullOrWhiteSpace(prefix)
            ? trimmed
            : string.Concat(prefix, trimmed);
    }

    public async Task<SmsProviderSendResult> SendSingleAsync(
        string effectiveRecipient09,
        string finalMessage,
        CancellationToken ct,
        bool forceDryRun = false)
    {
        var opts = _options;
        if (!forceDryRun || IsEffectiveDryRun(opts))
        {
            return await SendSingleWithOptionsAsync(opts, effectiveRecipient09, finalMessage, ct);
        }

        var cloned = IntegrationConfigStore.CloneSmsOptions(opts);
        cloned.DryRun = true;
        var res = await SendSingleWithOptionsAsync(cloned, effectiveRecipient09, finalMessage, ct);
        return res.IsDryRun
            ? res with { Warning = "Dry-run requested by caller (dryRun=true): message logged without calling an external carrier." }
            : res;
    }

    public async Task<SmsProviderSendResult> SendSingleWithOptionsAsync(
        SmsOptions opts,
        string effectiveRecipient09,
        string finalMessage,
        CancellationToken ct)
    {
        var provider = ResolveProviderName(opts);
        var senderName = ResolveSenderName(provider, opts);

        if (!opts.Enabled)
        {
            return new SmsProviderSendResult(
                Success: false,
                IsDryRun: false,
                Provider: provider,
                SenderName: senderName,
                Status: "FAILED",
                ProviderMessageId: null,
                Error: "SMS service is disabled in server configuration.",
                RawResponseJson: null,
                Warning: null);
        }

        if (IsEffectiveDryRun(opts, provider))
        {
            var dryId = $"dryrun-{Guid.NewGuid():N}";
            return new SmsProviderSendResult(
                Success: true,
                IsDryRun: true,
                Provider: provider,
                SenderName: senderName,
                Status: "DRY_RUN",
                ProviderMessageId: dryId,
                Error: null,
                RawResponseJson: SmsTextHelper.Truncate(
                    JsonSerializer.Serialize(new { dryRun = true, provider, senderName, to = effectiveRecipient09 }),
                    2000),
                Warning: "Dry-run mode active: message logged without calling an external carrier.");
        }

        if (string.Equals(provider, "Itexmo", StringComparison.OrdinalIgnoreCase))
        {
            return await SendViaItexmoAsync(opts, effectiveRecipient09, finalMessage, senderName, ct);
        }

        if (string.Equals(provider, "Semaphore", StringComparison.OrdinalIgnoreCase))
        {
            return await SendViaSemaphoreAsync(opts, effectiveRecipient09, finalMessage, senderName, ct);
        }

        if (string.Equals(provider, "M360", StringComparison.OrdinalIgnoreCase))
        {
            return await SendViaM360Async(opts, effectiveRecipient09, finalMessage, senderName, ct);
        }

        return new SmsProviderSendResult(
            Success: false,
            IsDryRun: false,
            Provider: provider,
            SenderName: senderName,
            Status: "FAILED",
            ProviderMessageId: null,
            Error: $"Unsupported SMS provider '{provider}'.",
            RawResponseJson: null,
            Warning: null);
    }

    public async Task<(SmsProviderSendResult Result, string EffectiveRecipient09, string FinalMessage, string? RedirectError)> SendTestWithProviderAsync(
        string providerOverride,
        string normalizedRecipient09,
        CancellationToken ct)
    {
        var baseOpts = IntegrationConfigStore.CloneSmsOptions(_configStore.GetEffectiveSnapshot().Sms);
        baseOpts.Enabled = true;
        baseOpts.Provider = IntegrationConfigStore.NormalizeSmsProvider(providerOverride);
        if (string.Equals(baseOpts.Provider, "DryRun", StringComparison.OrdinalIgnoreCase))
        {
            baseOpts.DryRun = true;
        }

        var effective09 = normalizedRecipient09;
        if (!string.IsNullOrWhiteSpace(baseOpts.RedirectAllTo))
        {
            var firstCandidate = baseOpts.RedirectAllTo
                .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();

            if (!SmsTextHelper.TryNormalizePhilippineMobile(firstCandidate, out effective09))
            {
                return (
                    new SmsProviderSendResult(false, false, baseOpts.Provider, ResolveSenderName(baseOpts.Provider, baseOpts), "FAILED", null, "Invalid Sms:RedirectAllTo configuration.", null, null),
                    normalizedRecipient09,
                    string.Empty,
                    "Invalid Sms:RedirectAllTo configuration.");
            }
        }

        // Must never start with "TEST" because Semaphore silently drops messages starting with "TEST".
        var finalMessage = BuildFinalMessage(
            baseOpts,
            $"SwitchFiber verification SMS ({baseOpts.Provider}) sent from Settings at {DateTime.UtcNow:HH:mm:ss} UTC.");

        var res = await SendSingleWithOptionsAsync(baseOpts, effective09, finalMessage, ct);
        return (res, effective09, finalMessage, null);
    }

    public async Task<(string Status, string Message, object? Details)> TestConnectionAsync(
        string provider,
        SmsOptions smsOpts,
        CancellationToken ct)
    {
        var normalized = IntegrationConfigStore.NormalizeSmsProvider(provider);
        if (string.Equals(normalized, "DryRun", StringComparison.OrdinalIgnoreCase))
        {
            return ("WORKING", "Dry-Run mode is active; outbound SMS messages are logged locally without sending to a carrier.", new { dryRun = true });
        }

        var missing = IntegrationConfigStore.GetMissingFields("SMS", normalized, new EmailOptions(), new ResendOptions(), smsOpts);
        if (missing.Count > 0)
        {
            return ("NOT_CONFIGURED", $"Missing required fields: {string.Join(", ", missing)}.", null);
        }

        if (string.Equals(normalized, "Itexmo", StringComparison.OrdinalIgnoreCase))
        {
            var queryResult = await QueryItexmoAccountAsync(smsOpts, ct);
            if (!queryResult.Success)
            {
                return ("FAILED", queryResult.Error ?? "iTexMo connection test failed.", null);
            }

            var creditText = queryResult.Credits.HasValue
                ? $", credits: {queryResult.Credits.Value.ToString("0.##", CultureInfo.InvariantCulture)}"
                : string.Empty;
            var emailLabel = smsOpts.Itexmo.Email.Trim();
            return (
                "WORKING",
                $"iTexMo account '{emailLabel}' connected (ApiCode verified{creditText}).",
                new { email = emailLabel, accountStatus = queryResult.AccountStatus, creditBalance = queryResult.Credits });
        }

        if (string.Equals(normalized, "Semaphore", StringComparison.OrdinalIgnoreCase))
        {
            var rawBase = string.IsNullOrWhiteSpace(smsOpts.Semaphore.BaseUrl)
                ? "https://api.semaphore.co/api/v4"
                : smsOpts.Semaphore.BaseUrl.Trim();
            if (!IntegrationUrlValidator.TryValidateHttpsBaseUrl(rawBase, out var normBase, out var urlErr) ||
                !Uri.TryCreate(normBase, UriKind.Absolute, out var baseUri))
            {
                return ("FAILED", urlErr ?? "Invalid Semaphore Base URL.", null);
            }

            var (safe, safeErr) = await IntegrationUrlValidator.IsHostSafeAsync(baseUri.Host, ct);
            if (!safe)
            {
                return ("FAILED", safeErr ?? "Semaphore host failed safety check.", null);
            }

            var apiKey = smsOpts.Semaphore.ApiKey.Trim();
            var requestUrl = $"{normBase}/account?apikey={Uri.EscapeDataString(apiKey)}";
            var timeoutSec = Math.Clamp(smsOpts.TimeoutSeconds, 5, 60);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

            try
            {
                var client = _httpClientFactory.CreateClient("Semaphore");
                using var response = await client.GetAsync(requestUrl, linkedCts.Token);
                var body = await response.Content.ReadAsStringAsync(linkedCts.Token);
                if (!response.IsSuccessStatusCode)
                {
                    return ("FAILED", $"Semaphore account query returned HTTP {(int)response.StatusCode}.", null);
                }

                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                var accountName = TryReadString(root, "account_name");
                var status = TryReadString(root, "status");
                var credits = TryReadDecimal(root, "credit_balance");
                var creditText = credits.HasValue ? credits.Value.ToString("0.##", CultureInfo.InvariantCulture) : "N/A";
                return (
                    "WORKING",
                    $"Semaphore account '{accountName ?? "Active"}' connected (status: {status ?? "Active"}, credits: {creditText}).",
                    new { accountName, accountStatus = status, creditBalance = credits });
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                var safeMsg = IntegrationSecretProtector.SanitizeErrorText($"{ex.GetType().Name}: {ex.Message}", [apiKey]);
                return ("FAILED", safeMsg, null);
            }
        }

        if (string.Equals(normalized, "M360", StringComparison.OrdinalIgnoreCase))
        {
            var rawBase = string.IsNullOrWhiteSpace(smsOpts.M360.BaseUrl)
                ? "https://api.m360.com.ph/v3/api"
                : smsOpts.M360.BaseUrl.Trim();
            if (!IntegrationUrlValidator.TryValidateHttpsBaseUrl(rawBase, out var normBase, out var urlErr) ||
                !Uri.TryCreate(normBase, UriKind.Absolute, out var baseUri))
            {
                return ("FAILED", urlErr ?? "Invalid M360 Base URL.", null);
            }

            var (safe, safeErr) = await IntegrationUrlValidator.IsHostSafeAsync(baseUri.Host, ct);
            if (!safe)
            {
                return ("FAILED", safeErr ?? "M360 host failed safety check.", null);
            }

            try
            {
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                linkedCts.CancelAfter(TimeSpan.FromSeconds(10));
                var http = _httpClientFactory.CreateClient("IntegrationHealth");
                using var req = new HttpRequestMessage(HttpMethod.Head, baseUri);
                using var resp = await http.SendAsync(req, linkedCts.Token);
                var effectiveMask = ResolveSenderName("M360", smsOpts);
                return (
                    "WORKING",
                    $"M360 credentials formatted and {baseUri.Host} endpoint reachable (HTTP {(int)resp.StatusCode}). Use 'Send Test SMS' to verify live delivery.",
                    new { endpointHost = baseUri.Host, shortcodeMask = effectiveMask });
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                var safeMsg = IntegrationSecretProtector.SanitizeErrorText($"{ex.GetType().Name}: {ex.Message}", [smsOpts.M360.AppKey, smsOpts.M360.AppSecret]);
                return ("FAILED", safeMsg, null);
            }
        }

        return ("FAILED", $"Unsupported SMS provider '{provider}'.", null);
    }

    public async Task<SmsBalanceDto> GetBalanceAsync(CancellationToken ct)
    {
        var opts = _options;
        var provider = ResolveProviderName(opts);
        if (!opts.Enabled || string.Equals(provider, "DryRun", StringComparison.OrdinalIgnoreCase))
        {
            return new SmsBalanceDto(
                Supported: false,
                Provider: provider,
                AccountName: null,
                AccountStatus: opts.Enabled ? "DryRun" : "Disabled",
                CreditBalance: null,
                CachedAtUtc: DateTimeOffset.UtcNow,
                Message: opts.Enabled
                    ? "Running in Dry-Run provider mode; no live carrier credits are consumed."
                    : "SMS service is disabled.");
        }

        var isSemaphore = string.Equals(provider, "Semaphore", StringComparison.OrdinalIgnoreCase);
        var isItexmo = string.Equals(provider, "Itexmo", StringComparison.OrdinalIgnoreCase);

        if (!isSemaphore && !isItexmo)
        {
            return new SmsBalanceDto(
                Supported: false,
                Provider: provider,
                AccountName: null,
                AccountStatus: "Active",
                CreditBalance: null,
                CachedAtUtc: DateTimeOffset.UtcNow,
                Message: $"Live credit balance API lookup is not available for {provider}; check the provider portal.");
        }

        if (isSemaphore && string.IsNullOrWhiteSpace(opts.Semaphore.ApiKey))
        {
            return new SmsBalanceDto(
                Supported: false,
                Provider: provider,
                AccountName: null,
                AccountStatus: "Unconfigured",
                CreditBalance: null,
                CachedAtUtc: DateTimeOffset.UtcNow,
                Message: "Semaphore API key is not configured.");
        }

        if (isItexmo &&
            (string.IsNullOrWhiteSpace(opts.Itexmo.Email) ||
             string.IsNullOrWhiteSpace(opts.Itexmo.Password) ||
             string.IsNullOrWhiteSpace(opts.Itexmo.ApiCode)))
        {
            return new SmsBalanceDto(
                Supported: false,
                Provider: provider,
                AccountName: null,
                AccountStatus: "Unconfigured",
                CreditBalance: null,
                CachedAtUtc: DateTimeOffset.UtcNow,
                Message: "iTexMo Email, Password, and API Code must all be configured.");
        }

        var now = DateTimeOffset.UtcNow;
        lock (_balanceCacheLock)
        {
            if (_cachedBalance is not null &&
                now < _balanceExpiresAt &&
                string.Equals(_cachedBalanceProvider, provider, StringComparison.OrdinalIgnoreCase))
            {
                return _cachedBalance;
            }
        }

        await _balanceGate.WaitAsync(ct);
        try
        {
            now = DateTimeOffset.UtcNow;
            lock (_balanceCacheLock)
            {
                if (_cachedBalance is not null &&
                    now < _balanceExpiresAt &&
                    string.Equals(_cachedBalanceProvider, provider, StringComparison.OrdinalIgnoreCase))
                {
                    return _cachedBalance;
                }
            }

            opts = _options;
            SmsBalanceDto dto;
            if (isItexmo)
            {
                var queryResult = await QueryItexmoAccountAsync(opts, ct);
                if (!queryResult.Success)
                {
                    return new SmsBalanceDto(
                        Supported: true,
                        Provider: provider,
                        AccountName: opts.Itexmo.Email.Trim(),
                        AccountStatus: "Error",
                        CreditBalance: null,
                        CachedAtUtc: now,
                        Message: SmsTextHelper.Truncate(queryResult.Error ?? "iTexMo balance query failed.", 250));
                }

                var balMsg = opts.DryRun
                    ? "Dry-Run mode active (no credits will be deducted on send)."
                    : (queryResult.Credits.HasValue ? null : "iTexMo API code verified; check dashboard if package uses bundle credits.");

                dto = new SmsBalanceDto(
                    Supported: true,
                    Provider: provider,
                    AccountName: opts.Itexmo.Email.Trim(),
                    AccountStatus: queryResult.AccountStatus ?? "Active",
                    CreditBalance: queryResult.Credits,
                    CachedAtUtc: now,
                    Message: balMsg);
            }
            else
            {
                var apiKey = opts.Semaphore.ApiKey.Trim();
                var baseUrl = NormalizeBaseUrl(opts.Semaphore.BaseUrl, "https://api.semaphore.co/api/v4");
                var requestUrl = $"{baseUrl}/account?apikey={Uri.EscapeDataString(apiKey)}";
                var timeoutSec = Math.Clamp(opts.TimeoutSeconds, 5, 60);
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                linkedCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

                var client = _httpClientFactory.CreateClient("Semaphore");
                using var response = await client.GetAsync(requestUrl, linkedCts.Token);
                var body = await response.Content.ReadAsStringAsync(linkedCts.Token);

                if (!response.IsSuccessStatusCode)
                {
                    return new SmsBalanceDto(
                        Supported: true,
                        Provider: provider,
                        AccountName: null,
                        AccountStatus: "Error",
                        CreditBalance: null,
                        CachedAtUtc: now,
                        Message: $"Semaphore account query returned HTTP {(int)response.StatusCode}.");
                }

                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                string? accountName = TryReadString(root, "account_name");
                string? status = TryReadString(root, "status");
                decimal? credits = TryReadDecimal(root, "credit_balance");

                string? balanceMessage = null;
                if (!string.IsNullOrWhiteSpace(status) &&
                    !string.Equals(status, "Active", StringComparison.OrdinalIgnoreCase))
                {
                    balanceMessage = opts.DryRun
                        ? $"Semaphore account status is '{status}' (Dry-Run active)."
                        : $"Semaphore account status is '{status}'.";
                }
                else if (opts.DryRun)
                {
                    balanceMessage = "Dry-Run mode active (no credits will be deducted on send).";
                }

                dto = new SmsBalanceDto(
                    Supported: true,
                    Provider: provider,
                    AccountName: accountName,
                    AccountStatus: status,
                    CreditBalance: credits,
                    CachedAtUtc: now,
                    Message: balanceMessage);
            }

            var ttl = Math.Clamp(opts.BalanceCacheSeconds, 30, 3600);
            lock (_balanceCacheLock)
            {
                _cachedBalance = dto;
                _cachedBalanceProvider = provider;
                _balanceExpiresAt = now.AddSeconds(ttl);
            }
            return dto;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var safeMsg = IntegrationSecretProtector.SanitizeErrorText(
                $"{ex.GetType().Name}: {ex.Message}",
                [opts.Semaphore.ApiKey, opts.Itexmo.Password, opts.Itexmo.ApiCode]);
            _logger.LogWarning("{Provider} balance lookup failed: {ErrorMessage}", provider, safeMsg);
            return new SmsBalanceDto(
                Supported: true,
                Provider: provider,
                AccountName: null,
                AccountStatus: "Error",
                CreditBalance: null,
                CachedAtUtc: DateTimeOffset.UtcNow,
                Message: SmsTextHelper.Truncate(safeMsg, 250));
        }
        finally
        {
            _balanceGate.Release();
        }
    }

    public static string? MapM360DlrStatus(int? statusCode, string? rawStatus = null)
    {
        if (statusCode.HasValue)
        {
            return statusCode.Value switch
            {
                1 => "DELIVERED",
                2 => "FAILED",
                8 => "SENT",
                16 => "REJECTED",
                34 => "EXPIRED",
                _ => null
            };
        }

        if (string.IsNullOrWhiteSpace(rawStatus))
        {
            return null;
        }

        if (int.TryParse(rawStatus.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCode))
        {
            return MapM360DlrStatus(parsedCode, null);
        }

        return rawStatus.Trim().ToUpperInvariant() switch
        {
            "DELIVERED" or "DELIVRD" => "DELIVERED",
            "EXPIRED" or "EXPIRE" => "EXPIRED",
            "REJECTED" or "REJECTD" => "REJECTED",
            "UNDELIVERED" or "UNDELIV" or "FAILED" => "FAILED",
            "SENT" or "ACKNOWLEDGED" or "ACKED" => "SENT",
            _ => null
        };
    }

    private sealed record ItexmoQueryResult(bool Success, string? AccountStatus, decimal? Credits, string? Error);

    private async Task<ItexmoQueryResult> QueryItexmoAccountAsync(SmsOptions opts, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(opts.Itexmo.Email) ||
            string.IsNullOrWhiteSpace(opts.Itexmo.Password) ||
            string.IsNullOrWhiteSpace(opts.Itexmo.ApiCode))
        {
            return new ItexmoQueryResult(false, null, null, "iTexMo Account Email, Password, and API Code are required.");
        }

        var normalizedBase = NormalizeItexmoBaseUrl(opts.Itexmo.BaseUrl);
        if (!IntegrationUrlValidator.TryValidateHttpsBaseUrl(normalizedBase, out var safeBase, out var urlErr) ||
            !Uri.TryCreate(safeBase, UriKind.Absolute, out var baseUri))
        {
            return new ItexmoQueryResult(false, null, null, urlErr ?? "Invalid iTexMo Base URL.");
        }

        var (safe, safeErr) = await IntegrationUrlValidator.IsHostSafeAsync(baseUri.Host, ct);
        if (!safe)
        {
            return new ItexmoQueryResult(false, null, null, safeErr ?? "iTexMo host failed safety check.");
        }

        var email = opts.Itexmo.Email.Trim();
        var password = opts.Itexmo.Password.Trim();
        var apiCode = opts.Itexmo.ApiCode.Trim();
        var url = $"{safeBase}/query";
        var payload = new Dictionary<string, string>
        {
            ["Email"] = email,
            ["Password"] = password,
            ["ApiCode"] = apiCode
        };

        var timeoutSec = Math.Clamp(opts.TimeoutSeconds, 5, 60);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

        try
        {
            var client = _httpClientFactory.CreateClient("Itexmo");
            using var response = await client.PostAsJsonAsync(url, payload, ItexmoJsonOptions, linkedCts.Token);
            var rawBody = await response.Content.ReadAsStringAsync(linkedCts.Token);
            var scrubbedSecrets = new[] { password, apiCode };

            if (!response.IsSuccessStatusCode)
            {
                var errMsg = ExtractProviderError(rawBody) ?? $"iTexMo query returned HTTP {(int)response.StatusCode}.";
                var safeErrMsg = IntegrationSecretProtector.SanitizeErrorText(errMsg, scrubbedSecrets);
                return new ItexmoQueryResult(false, null, null, safeErrMsg);
            }

            var trimmedBody = rawBody.Trim();
            if (int.TryParse(trimmedBody, NumberStyles.Integer, CultureInfo.InvariantCulture, out var legacyCode))
            {
                return legacyCode == 0
                    ? new ItexmoQueryResult(true, "Active", null, null)
                    : new ItexmoQueryResult(false, null, null, MapItexmoStatusCode(legacyCode));
            }

            using var doc = JsonDocument.Parse(trimmedBody);
            var target = doc.RootElement;
            if (target.ValueKind == JsonValueKind.Array && target.GetArrayLength() > 0)
            {
                target = target[0];
            }

            if (target.ValueKind != JsonValueKind.Object)
            {
                return new ItexmoQueryResult(false, null, null, "Unexpected response format from iTexMo query endpoint.");
            }

            if (TryReadBoolIgnoreCase(target, "Error") == true)
            {
                var apiMsg = TryReadStringIgnoreCase(target, "Message") ?? "iTexMo rejected the query request.";
                return new ItexmoQueryResult(false, null, null, IntegrationSecretProtector.SanitizeErrorText(apiMsg, scrubbedSecrets));
            }

            var dataObj = TryGetPropertyIgnoreCase(target, "Result", out var resEl) && resEl.ValueKind == JsonValueKind.Object
                ? resEl
                : target;

            var credits = TryReadDecimalIgnoreCase(dataObj, "Credits")
                ?? TryReadDecimalIgnoreCase(dataObj, "Balance")
                ?? TryReadDecimalIgnoreCase(dataObj, "MessagesLeft")
                ?? TryReadDecimalIgnoreCase(dataObj, "RemainingCredits")
                ?? TryReadDecimalIgnoreCase(dataObj, "CreditBalance")
                ?? TryReadDecimalIgnoreCase(target, "Credits")
                ?? TryReadDecimalIgnoreCase(target, "Balance")
                ?? TryReadDecimalIgnoreCase(target, "MessagesLeft")
                ?? TryReadDecimalIgnoreCase(target, "RemainingCredits")
                ?? TryReadDecimalIgnoreCase(target, "CreditBalance");

            var accountStatus = TryReadStringIgnoreCase(dataObj, "Status")
                ?? TryReadStringIgnoreCase(dataObj, "AccountStatus")
                ?? TryReadStringIgnoreCase(dataObj, "ApiCodeStatus")
                ?? TryReadStringIgnoreCase(target, "Status")
                ?? TryReadStringIgnoreCase(target, "AccountStatus")
                ?? "Active";

            return new ItexmoQueryResult(true, accountStatus, credits, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var safeMsg = IntegrationSecretProtector.SanitizeErrorText($"{ex.GetType().Name}: {ex.Message}", [password, apiCode]);
            return new ItexmoQueryResult(false, null, null, safeMsg);
        }
    }

    private async Task<SmsProviderSendResult> SendViaItexmoAsync(
        SmsOptions opts,
        string recipient09,
        string messageBody,
        string senderName,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(opts.Itexmo.Email) ||
            string.IsNullOrWhiteSpace(opts.Itexmo.Password) ||
            string.IsNullOrWhiteSpace(opts.Itexmo.ApiCode))
        {
            return new SmsProviderSendResult(
                Success: false,
                IsDryRun: false,
                Provider: "Itexmo",
                SenderName: senderName,
                Status: "FAILED",
                ProviderMessageId: null,
                Error: "iTexMo Email, Password, and API Code are not configured.",
                RawResponseJson: null,
                Warning: null);
        }

        var normalizedBase = NormalizeItexmoBaseUrl(opts.Itexmo.BaseUrl);
        if (!IntegrationUrlValidator.TryValidateHttpsBaseUrl(normalizedBase, out var safeBase, out var urlErr) ||
            !Uri.TryCreate(safeBase, UriKind.Absolute, out var baseUri))
        {
            return new SmsProviderSendResult(
                Success: false,
                IsDryRun: false,
                Provider: "Itexmo",
                SenderName: senderName,
                Status: "FAILED",
                ProviderMessageId: null,
                Error: urlErr ?? "Invalid iTexMo Base URL.",
                RawResponseJson: null,
                Warning: null);
        }

        var (safe, safeErr) = await IntegrationUrlValidator.IsHostSafeAsync(baseUri.Host, ct);
        if (!safe)
        {
            return new SmsProviderSendResult(
                Success: false,
                IsDryRun: false,
                Provider: "Itexmo",
                SenderName: senderName,
                Status: "FAILED",
                ProviderMessageId: null,
                Error: safeErr ?? "iTexMo host failed safety check.",
                RawResponseJson: null,
                Warning: null);
        }

        var password = opts.Itexmo.Password.Trim();
        var apiCode = opts.Itexmo.ApiCode.Trim();
        var scrubbedSecrets = new[] { password, apiCode };
        var url = $"{safeBase}/broadcast";

        var payload = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["Email"] = opts.Itexmo.Email.Trim(),
            ["Password"] = password,
            ["ApiCode"] = apiCode,
            ["Recipients"] = new[] { recipient09 },
            ["Message"] = messageBody
        };
        if (!string.IsNullOrWhiteSpace(senderName))
        {
            payload["SenderId"] = senderName;
        }

        var timeoutSec = Math.Clamp(opts.TimeoutSeconds, 5, 60);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

        try
        {
            var client = _httpClientFactory.CreateClient("Itexmo");
            using var response = await client.PostAsJsonAsync(url, payload, ItexmoJsonOptions, linkedCts.Token);
            var rawBody = await response.Content.ReadAsStringAsync(linkedCts.Token);
            var safeRaw = SmsTextHelper.Truncate(IntegrationSecretProtector.SanitizeErrorText(rawBody, scrubbedSecrets), 2000);

            if (!response.IsSuccessStatusCode)
            {
                var errMsg = ExtractProviderError(rawBody) ?? $"iTexMo HTTP {(int)response.StatusCode}";
                var safeErrMsg = IntegrationSecretProtector.SanitizeErrorText(errMsg, scrubbedSecrets);
                return new SmsProviderSendResult(
                    Success: false,
                    IsDryRun: false,
                    Provider: "Itexmo",
                    SenderName: senderName,
                    Status: "FAILED",
                    ProviderMessageId: null,
                    Error: SmsTextHelper.Truncate(safeErrMsg, 500),
                    RawResponseJson: safeRaw,
                    Warning: null);
            }

            var trimmedBody = rawBody.Trim();
            if (int.TryParse(trimmedBody, NumberStyles.Integer, CultureInfo.InvariantCulture, out var legacyCode))
            {
                var okLegacy = legacyCode == 0;
                return new SmsProviderSendResult(
                    Success: okLegacy,
                    IsDryRun: false,
                    Provider: "Itexmo",
                    SenderName: senderName,
                    Status: okLegacy ? "QUEUED" : "FAILED",
                    ProviderMessageId: null,
                    Error: okLegacy ? null : MapItexmoStatusCode(legacyCode),
                    RawResponseJson: safeRaw,
                    Warning: null);
            }

            using var doc = JsonDocument.Parse(trimmedBody);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                var hasError = TryReadBoolIgnoreCase(root, "Error") == true;
                var apiMsg = TryReadStringIgnoreCase(root, "Message");
                var refId = TryReadStringIgnoreCase(root, "ReferenceId");
                var accepted = TryReadIntIgnoreCase(root, "Accepted");
                var failed = TryReadIntIgnoreCase(root, "Failed");

                if (hasError)
                {
                    var safeMsg = IntegrationSecretProtector.SanitizeErrorText(apiMsg ?? "iTexMo rejected the SMS request.", scrubbedSecrets);
                    return new SmsProviderSendResult(
                        Success: false,
                        IsDryRun: false,
                        Provider: "Itexmo",
                        SenderName: senderName,
                        Status: "FAILED",
                        ProviderMessageId: refId,
                        Error: SmsTextHelper.Truncate(safeMsg, 500),
                        RawResponseJson: safeRaw,
                        Warning: null);
                }

                if (accepted == 0 && failed > 0)
                {
                    var safeMsg = IntegrationSecretProtector.SanitizeErrorText(apiMsg ?? "iTexMo rejected the recipient.", scrubbedSecrets);
                    return new SmsProviderSendResult(
                        Success: false,
                        IsDryRun: false,
                        Provider: "Itexmo",
                        SenderName: senderName,
                        Status: "FAILED",
                        ProviderMessageId: refId,
                        Error: SmsTextHelper.Truncate(safeMsg, 500),
                        RawResponseJson: safeRaw,
                        Warning: null);
                }

                return new SmsProviderSendResult(
                    Success: true,
                    IsDryRun: false,
                    Provider: "Itexmo",
                    SenderName: senderName,
                    Status: "QUEUED",
                    ProviderMessageId: refId,
                    Error: null,
                    RawResponseJson: safeRaw,
                    Warning: null);
            }

            return new SmsProviderSendResult(
                Success: false,
                IsDryRun: false,
                Provider: "Itexmo",
                SenderName: senderName,
                Status: "FAILED",
                ProviderMessageId: null,
                Error: "Unexpected response format from iTexMo.",
                RawResponseJson: safeRaw,
                Warning: null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var safeMsg = IntegrationSecretProtector.SanitizeErrorText($"{ex.GetType().Name}: {ex.Message}", scrubbedSecrets);
            _logger.LogWarning("iTexMo SMS send failed for {Recipient}: {ErrorMessage}", recipient09, safeMsg);
            return new SmsProviderSendResult(
                Success: false,
                IsDryRun: false,
                Provider: "Itexmo",
                SenderName: senderName,
                Status: "FAILED",
                ProviderMessageId: null,
                Error: SmsTextHelper.Truncate(safeMsg, 500),
                RawResponseJson: null,
                Warning: null);
        }
    }

    private static string NormalizeItexmoBaseUrl(string? raw)
    {
        var norm = NormalizeBaseUrl(raw, "https://api.itexmo.com/api");
        if (norm.EndsWith("/broadcast", StringComparison.OrdinalIgnoreCase))
        {
            norm = norm[..^"/broadcast".Length].TrimEnd('/');
        }
        else if (norm.EndsWith("/query", StringComparison.OrdinalIgnoreCase))
        {
            norm = norm[..^"/query".Length].TrimEnd('/');
        }

        return string.IsNullOrWhiteSpace(norm) ? "https://api.itexmo.com/api" : norm;
    }

    private static string MapItexmoStatusCode(int code) => code switch
    {
        1 => "iTexMo error 1: Invalid mobile number format.",
        2 => "iTexMo error 2: Number prefix is not supported.",
        3 => "iTexMo error 3: Invalid ApiCode.",
        4 => "iTexMo error 4: Maximum messages per day reached.",
        5 => "iTexMo error 5: Maximum allowed characters reached.",
        6 => "iTexMo error 6: iTexMo system offline.",
        7 => "iTexMo error 7: Expired ApiCode.",
        8 => "iTexMo error 8: iTexMo server error.",
        9 => "iTexMo error 9: Invalid function parameters.",
        10 => "iTexMo error 10: Recipient number blocked due to flooding.",
        11 => "iTexMo error 11: Recipient number blocked temporarily due to hard sending.",
        12 => "iTexMo error 12: Invalid request for this ApiCode.",
        13 => "iTexMo error 13: Invalid or unregistered custom Sender ID.",
        _ => $"iTexMo returned status code {code.ToString(CultureInfo.InvariantCulture)}."
    };

    private async Task<SmsProviderSendResult> SendViaSemaphoreAsync(
        SmsOptions opts,
        string recipient09,
        string messageBody,
        string senderName,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(opts.Semaphore.ApiKey))
        {
            return new SmsProviderSendResult(
                Success: false,
                IsDryRun: false,
                Provider: "Semaphore",
                SenderName: senderName,
                Status: "FAILED",
                ProviderMessageId: null,
                Error: "Semaphore API key is not configured.",
                RawResponseJson: null,
                Warning: null);
        }

        if (messageBody.TrimStart().StartsWith("TEST", StringComparison.OrdinalIgnoreCase))
        {
            return new SmsProviderSendResult(
                Success: false,
                IsDryRun: false,
                Provider: "Semaphore",
                SenderName: senderName,
                Status: "FAILED",
                ProviderMessageId: null,
                Error: "Semaphore silently ignores messages starting with the word 'TEST'. Adjust the message wording and retry.",
                RawResponseJson: null,
                Warning: null);
        }

        var baseUrl = NormalizeBaseUrl(opts.Semaphore.BaseUrl, "https://api.semaphore.co/api/v4");
        var path = opts.Semaphore.UsePriorityEndpoint ? "/priority" : "/messages";
        var url = $"{baseUrl}{path}";

        var formFields = new List<KeyValuePair<string, string>>
        {
            new("apikey", opts.Semaphore.ApiKey.Trim()),
            new("number", recipient09),
            new("message", messageBody)
        };
        if (!string.IsNullOrWhiteSpace(senderName))
        {
            formFields.Add(new("sendername", senderName));
        }

        var timeoutSec = Math.Clamp(opts.TimeoutSeconds, 5, 60);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

        try
        {
            var client = _httpClientFactory.CreateClient("Semaphore");
            using var content = new FormUrlEncodedContent(formFields);
            using var response = await client.PostAsync(url, content, linkedCts.Token);
            var rawBody = await response.Content.ReadAsStringAsync(linkedCts.Token);
            var truncatedRaw = SmsTextHelper.Truncate(rawBody, 2000);

            if (!response.IsSuccessStatusCode)
            {
                var errMsg = ExtractProviderError(rawBody) ?? $"Semaphore HTTP {(int)response.StatusCode}";
                return new SmsProviderSendResult(
                    Success: false,
                    IsDryRun: false,
                    Provider: "Semaphore",
                    SenderName: senderName,
                    Status: "FAILED",
                    ProviderMessageId: null,
                    Error: SmsTextHelper.Truncate(errMsg, 500),
                    RawResponseJson: truncatedRaw,
                    Warning: null);
            }

            using var doc = JsonDocument.Parse(rawBody);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
            {
                var first = root[0];
                var msgId = TryReadString(first, "message_id");
                var rawStatus = TryReadString(first, "status");
                var mappedStatus = MapSemaphoreStatus(rawStatus);
                var ok = mappedStatus is "QUEUED" or "SENT";

                return new SmsProviderSendResult(
                    Success: ok,
                    IsDryRun: false,
                    Provider: "Semaphore",
                    SenderName: TryReadString(first, "sender_name") ?? senderName,
                    Status: mappedStatus,
                    ProviderMessageId: msgId,
                    Error: ok ? null : SmsTextHelper.Truncate($"Semaphore returned status '{rawStatus ?? "Failed"}'.", 500),
                    RawResponseJson: truncatedRaw,
                    Warning: null);
            }

            var objError = ExtractProviderError(rawBody) ?? "Unexpected response format from Semaphore.";
            return new SmsProviderSendResult(
                Success: false,
                IsDryRun: false,
                Provider: "Semaphore",
                SenderName: senderName,
                Status: "FAILED",
                ProviderMessageId: null,
                Error: SmsTextHelper.Truncate(objError, 500),
                RawResponseJson: truncatedRaw,
                Warning: null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var safeMsg = IntegrationSecretProtector.SanitizeErrorText($"{ex.GetType().Name}: {ex.Message}", [opts.Semaphore.ApiKey]);
            _logger.LogWarning("Semaphore SMS send failed for {Recipient}: {ErrorMessage}", recipient09, safeMsg);
            return new SmsProviderSendResult(
                Success: false,
                IsDryRun: false,
                Provider: "Semaphore",
                SenderName: senderName,
                Status: "FAILED",
                ProviderMessageId: null,
                Error: SmsTextHelper.Truncate(safeMsg, 500),
                RawResponseJson: null,
                Warning: null);
        }
    }

    private async Task<SmsProviderSendResult> SendViaM360Async(
        SmsOptions opts,
        string recipient09,
        string messageBody,
        string senderName,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(opts.M360.AppKey) ||
            string.IsNullOrWhiteSpace(opts.M360.AppSecret))
        {
            return new SmsProviderSendResult(
                Success: false,
                IsDryRun: false,
                Provider: "M360",
                SenderName: senderName,
                Status: "FAILED",
                ProviderMessageId: null,
                Error: "M360 AppKey and AppSecret are not configured.",
                RawResponseJson: null,
                Warning: null);
        }

        if (string.IsNullOrWhiteSpace(senderName))
        {
            return new SmsProviderSendResult(
                Success: false,
                IsDryRun: false,
                Provider: "M360",
                SenderName: senderName,
                Status: "FAILED",
                ProviderMessageId: null,
                Error: "M360 ShortcodeMask / SenderName is not configured.",
                RawResponseJson: null,
                Warning: null);
        }

        var baseUrl = NormalizeBaseUrl(opts.M360.BaseUrl, "https://api.m360.com.ph/v3/api");
        var url = $"{baseUrl}/broadcast";
        var msisdn = SmsTextHelper.ToInternational63(recipient09);

        var payload = new
        {
            app_key = opts.M360.AppKey.Trim(),
            app_secret = opts.M360.AppSecret.Trim(),
            msisdn,
            content = messageBody,
            shortcode_mask = senderName,
            is_intl = opts.M360.IsIntl
        };

        var timeoutSec = Math.Clamp(opts.TimeoutSeconds, 5, 60);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

        try
        {
            var client = _httpClientFactory.CreateClient("M360");
            using var response = await client.PostAsJsonAsync(url, payload, linkedCts.Token);
            var rawBody = await response.Content.ReadAsStringAsync(linkedCts.Token);
            var truncatedRaw = SmsTextHelper.Truncate(rawBody, 2000);

            if (!response.IsSuccessStatusCode)
            {
                var errMsg = ExtractProviderError(rawBody) ?? $"M360 HTTP {(int)response.StatusCode}";
                return new SmsProviderSendResult(
                    Success: false,
                    IsDryRun: false,
                    Provider: "M360",
                    SenderName: senderName,
                    Status: "FAILED",
                    ProviderMessageId: null,
                    Error: SmsTextHelper.Truncate(errMsg, 500),
                    RawResponseJson: truncatedRaw,
                    Warning: null);
            }

            using var doc = JsonDocument.Parse(rawBody);
            var root = doc.RootElement;
            var code = TryReadInt(root, "code");
            var transId = TryReadString(root, "transid") ?? TryReadString(root, "transId");
            var apiMessage = TryReadString(root, "message");
            var ok = code is 200 or 201;

            return new SmsProviderSendResult(
                Success: ok,
                IsDryRun: false,
                Provider: "M360",
                SenderName: senderName,
                Status: ok ? "QUEUED" : "FAILED",
                ProviderMessageId: transId,
                Error: ok ? null : SmsTextHelper.Truncate(apiMessage ?? $"M360 returned code {code?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}.", 500),
                RawResponseJson: truncatedRaw,
                Warning: null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "M360 SMS send failed for {Recipient}.", recipient09);
            return new SmsProviderSendResult(
                Success: false,
                IsDryRun: false,
                Provider: "M360",
                SenderName: senderName,
                Status: "FAILED",
                ProviderMessageId: null,
                Error: SmsTextHelper.Truncate($"{ex.GetType().Name}: {ex.Message}", 500),
                RawResponseJson: null,
                Warning: null);
        }
    }

    private static string MapSemaphoreStatus(string? rawStatus)
    {
        var normalized = (rawStatus ?? string.Empty).Trim().ToUpperInvariant();
        return normalized switch
        {
            "SENT" or "SUCCESS" => "SENT",
            "FAILED" or "REFUNDED" or "REJECTED" => "FAILED",
            _ => "QUEUED"
        };
    }

    private static string NormalizeBaseUrl(string? raw, string fallback)
    {
        var trimmed = string.IsNullOrWhiteSpace(raw) ? fallback : raw.Trim();
        return trimmed.TrimEnd('/');
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string propName, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            if (obj.TryGetProperty(propName, out value))
            {
                return true;
            }

            foreach (var prop in obj.EnumerateObject())
            {
                if (string.Equals(prop.Name, propName, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string? TryReadStringIgnoreCase(JsonElement obj, string propName)
    {
        if (!TryGetPropertyIgnoreCase(obj, propName, out var prop))
        {
            return null;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString(),
            JsonValueKind.Number => prop.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    private static bool? TryReadBoolIgnoreCase(JsonElement obj, string propName)
    {
        if (!TryGetPropertyIgnoreCase(obj, propName, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.True) return true;
        if (prop.ValueKind == JsonValueKind.False) return false;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var num)) return num != 0;
        if (prop.ValueKind == JsonValueKind.String && bool.TryParse(prop.GetString(), out var b)) return b;
        return null;
    }

    private static int? TryReadIntIgnoreCase(JsonElement obj, string propName)
    {
        if (!TryGetPropertyIgnoreCase(obj, propName, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var num))
        {
            return num;
        }

        if (prop.ValueKind == JsonValueKind.String &&
            int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static decimal? TryReadDecimalIgnoreCase(JsonElement obj, string propName)
    {
        if (!TryGetPropertyIgnoreCase(obj, propName, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDecimal(out var num))
        {
            return num;
        }

        if (prop.ValueKind == JsonValueKind.String &&
            decimal.TryParse(prop.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static string? TryReadString(JsonElement obj, string propName)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(propName, out var prop))
        {
            return null;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString(),
            JsonValueKind.Number => prop.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    private static int? TryReadInt(JsonElement obj, string propName)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(propName, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var num))
        {
            return num;
        }

        if (prop.ValueKind == JsonValueKind.String &&
            int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static decimal? TryReadDecimal(JsonElement obj, string propName)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(propName, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDecimal(out var num))
        {
            return num;
        }

        if (prop.ValueKind == JsonValueKind.String &&
            decimal.TryParse(prop.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static string? ExtractProviderError(string rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (TryReadStringIgnoreCase(root, "message") is { Length: > 0 } msg)
                {
                    return msg;
                }

                if (TryReadStringIgnoreCase(root, "error") is { Length: > 0 } err)
                {
                    return err;
                }

                foreach (var prop in root.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Array && prop.Value.GetArrayLength() > 0)
                    {
                        var first = prop.Value[0].GetString();
                        if (!string.IsNullOrWhiteSpace(first))
                        {
                            return $"{prop.Name}: {first}";
                        }
                    }
                    else if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        var val = prop.Value.GetString();
                        if (!string.IsNullOrWhiteSpace(val))
                        {
                            return $"{prop.Name}: {val}";
                        }
                    }
                }
            }
        }
        catch
        {
            // Non-JSON error body; fall back to raw body below
        }

        return SmsTextHelper.Truncate(rawBody, 400);
    }
}
