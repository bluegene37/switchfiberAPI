using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure;
using Azure.Communication.Email;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using MimeKit.Utils;
using SwitchReadApi.Configuration;
using SwitchReadApi.Models;
using AcsEmailAttachment = Azure.Communication.Email.EmailAttachment;

namespace SwitchReadApi.Services;

public sealed record EmailNotificationResult(
    bool Attempted,
    bool Sent,
    string? MessageId,
    string? SkippedReason,
    string? Error,
    string? Provider = null,
    string? FromEmail = null,
    string? EffectiveRecipient = null,
    bool IsRedirected = false)
{
    public string HeaderValue => Sent ? "sent" : Attempted ? "failed" : "skipped";
}

public sealed record EmailAttachment(
    string Filename,
    byte[] Content,
    string ContentType = "application/octet-stream");

public sealed class TransactionalEmailService
{
    public const string AzureProviderName = "AzureEmail";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IntegrationConfigStore _configStore;
    private readonly ILogger<TransactionalEmailService> _logger;
    private readonly object _azureClientLock = new();
    private EmailClient? _azureEmailClient;
    private string? _azureClientKeyHash;

    public TransactionalEmailService(
        IHttpClientFactory httpClientFactory,
        IntegrationConfigStore configStore,
        ILogger<TransactionalEmailService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _configStore = configStore;
        _logger = logger;
    }

    private EmailOptions _emailOptions => _configStore.GetEffectiveSnapshot().Email;
    private ResendOptions _resendOptions => _configStore.GetEffectiveSnapshot().Resend;

    public EmailOptions Options => _configStore.GetEffectiveSnapshot().Email;

    private static bool IsAzureEmailProvider(string? provider)
    {
        if (string.IsNullOrWhiteSpace(provider))
        {
            return false;
        }

        var p = provider.Trim();
        return string.Equals(p, AzureProviderName, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(p, "Azure", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(p, "Acs", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(p, "AzureCommunicationServices", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeConfiguredProvider(string? provider)
    {
        var raw = string.IsNullOrWhiteSpace(provider) ? "Smtp" : provider.Trim();
        if (string.Equals(raw, "Smtp", StringComparison.OrdinalIgnoreCase))
        {
            return "Smtp";
        }

        if (string.Equals(raw, "Resend", StringComparison.OrdinalIgnoreCase))
        {
            return "Resend";
        }

        if (IsAzureEmailProvider(raw))
        {
            return AzureProviderName;
        }

        return raw;
    }

    public bool IsEffectivelyEnabled() =>
        _emailOptions.Enabled ||
        (_resendOptions.Enabled && !string.IsNullOrWhiteSpace(_resendOptions.ApiKey));

    public string ResolveActiveProviderName() =>
        ResolveProviderName(_emailOptions, _resendOptions);

    public string ResolveBaseProviderName()
    {
        var (email, resend) = _configStore.GetBaseEmailOptions();
        return ResolveProviderName(email, resend);
    }

    public string? ResolveActiveFromEmail() =>
        ResolveFromEmail(_emailOptions, _resendOptions);

    public string? ResolveBaseFromEmail()
    {
        var (email, resend) = _configStore.GetBaseEmailOptions();
        return ResolveFromEmail(email, resend);
    }

    public string? ResolveActiveFromName()
    {
        if (_emailOptions.Enabled)
        {
            return string.IsNullOrWhiteSpace(_emailOptions.FromName) ? null : _emailOptions.FromName.Trim();
        }

        if (_resendOptions.Enabled && !string.IsNullOrWhiteSpace(_resendOptions.ApiKey))
        {
            return string.IsNullOrWhiteSpace(_resendOptions.FromName) ? null : _resendOptions.FromName.Trim();
        }

        return string.IsNullOrWhiteSpace(_emailOptions.FromName) ? null : _emailOptions.FromName.Trim();
    }

    public string FormatEffectiveSubject(string subject) =>
        FormatSubject(_emailOptions, subject);

    public string FormatBaseEffectiveSubject(string subject)
    {
        var (email, _) = _configStore.GetBaseEmailOptions();
        return FormatSubject(email, subject);
    }

    private static string ResolveProviderName(EmailOptions email, ResendOptions resend)
    {
        if (email.Enabled)
        {
            return NormalizeConfiguredProvider(email.Provider);
        }

        if (resend.Enabled && !string.IsNullOrWhiteSpace(resend.ApiKey))
        {
            return "Resend";
        }

        return NormalizeConfiguredProvider(email.Provider);
    }

    private static string? ResolveFromEmail(EmailOptions email, ResendOptions resend)
    {
        if (email.Enabled)
        {
            if (IsAzureEmailProvider(email.Provider) &&
                !string.IsNullOrWhiteSpace(email.Azure.SenderAddress))
            {
                return email.Azure.SenderAddress.Trim();
            }

            return string.IsNullOrWhiteSpace(email.FromEmail) ? null : email.FromEmail.Trim();
        }

        if (resend.Enabled && !string.IsNullOrWhiteSpace(resend.ApiKey))
        {
            return string.IsNullOrWhiteSpace(resend.FromEmail) ? null : resend.FromEmail.Trim();
        }

        return string.IsNullOrWhiteSpace(email.FromEmail) ? null : email.FromEmail.Trim();
    }

    private static string FormatSubject(EmailOptions email, string subject) =>
        email.Enabled && !string.IsNullOrWhiteSpace(email.SubjectPrefix)
            ? $"{email.SubjectPrefix}{subject}"
            : subject;

    public bool HasRecipientAllowlistConfigured() =>
        _emailOptions.Enabled && !string.IsNullOrWhiteSpace(_emailOptions.AllowedRecipients);

    public IReadOnlyList<string> GetAllowedRecipients()
    {
        if (!HasRecipientAllowlistConfigured())
        {
            return [];
        }

        return TryParseEmailList(_emailOptions.AllowedRecipients!, out var parsed)
            ? parsed
            : [];
    }

    public static string BuildContractSubject(string? accountOrAppRef) =>
        string.IsNullOrWhiteSpace(accountOrAppRef)
            ? "Your SwitchFiber Subscription Agreement"
            : $"Your SwitchFiber Subscription Agreement ({accountOrAppRef.Trim()})";

    public static string BuildContractPlainText(
        string subscriberName,
        string? accountOrAppRef,
        string? planDisplay,
        string? customNote = null)
    {
        var displayName = string.IsNullOrWhiteSpace(subscriberName) ? "Valued Subscriber" : subscriberName.Trim();
        var displayRef = string.IsNullOrWhiteSpace(accountOrAppRef) ? "N/A" : accountOrAppRef.Trim();
        var displayPlan = string.IsNullOrWhiteSpace(planDisplay) ? "SwitchFiber Internet Plan" : planDisplay.Trim();
        var noteBlock = !string.IsNullOrWhiteSpace(customNote)
            ? $"\nNote from SwitchFiber:\n{customNote.Trim()}\n"
            : string.Empty;

        return $"""
            Dear {displayName},
            {noteBlock}
            Thank you for choosing SwitchFiber! Your internet installation has been completed.

            Attached to this email is your official Subscription Agreement & Terms and Conditions PDF copy for your records:
            - Reference / Account No.: {displayRef}
            - Selected Plan: {displayPlan}

            If you have any questions or concerns, please contact our customer service at 09154077565 / 09154077555 or visit www.switchfiber.ph.

            Regards,
            SwitchFiber Support
            """;
    }

    public Task<EmailNotificationResult> SendServiceOrderCreatedAsync(ServiceOrderDto order, CancellationToken ct)
    {
        var fullName = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(order.FullName) ? "Customer" : order.FullName.Trim());
        var accountNo = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(order.AccountNumber) ? "N/A" : order.AccountNumber.Trim());
        var concern = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(order.Concern) ? "Support Request" : order.Concern.Trim());
        var priority = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(order.PriorityLevel) ? "Standard" : order.PriorityLevel.Trim());
        var idStr = order.Id.ToString(CultureInfo.InvariantCulture);

        var subject = $"Your Service Order (#{idStr}) has been received";
        var html = $"""
            <p>Dear {fullName},</p>
            <p>Thank you for submitting your Service Order. We have received your request and our team will contact you soon.</p>
            <ul>
              <li><strong>Service Order ID:</strong> #{idStr}</li>
              <li><strong>Account Number:</strong> {accountNo}</li>
              <li><strong>Concern:</strong> {concern}</li>
              <li><strong>Priority:</strong> {priority}</li>
            </ul>
            <p>Regards,<br/>SwitchFiber Support</p>
            """;

        return SendWithBaseServerConfigAsync(order.EmailAddress, subject, html, ct);
    }

    public Task<EmailNotificationResult> SendServiceOrderRescheduledAsync(ServiceOrderDto order, CancellationToken ct)
    {
        var fullName = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(order.FullName) ? "Customer" : order.FullName.Trim());
        var accountNo = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(order.AccountNumber) ? "N/A" : order.AccountNumber.Trim());
        var concern = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(order.Concern) ? "Support Request" : order.Concern.Trim());
        var idStr = order.Id.ToString(CultureInfo.InvariantCulture);

        var subject = $"Service Order (#{idStr}) — Reschedule Request Received";
        var html = $"""
            <p>Dear {fullName},</p>
            <p>We have updated your Service Order for rescheduling. Our field team will coordinate with you shortly.</p>
            <ul>
              <li><strong>Service Order ID:</strong> #{idStr}</li>
              <li><strong>Account Number:</strong> {accountNo}</li>
              <li><strong>Concern:</strong> {concern}</li>
            </ul>
            <p>Regards,<br/>SwitchFiber Support</p>
            """;

        return SendWithBaseServerConfigAsync(order.EmailAddress, subject, html, ct);
    }

    public Task<EmailNotificationResult> SendJobOrderContractAsync(
        string? toEmail,
        string subscriberName,
        string? accountOrAppRef,
        string? planDisplay,
        byte[] pdfBytes,
        string pdfFilename,
        CancellationToken ct,
        string? customNote = null)
    {
        var msg = BuildJobOrderContractMessage(subscriberName, accountOrAppRef, planDisplay, customNote);
        var attachments = new List<EmailAttachment>
        {
            new(pdfFilename, pdfBytes, "application/pdf")
        };

        return SendAsync(toEmail, msg.Subject, msg.Html, attachments, msg.PlainText, ct);
    }

    public Task<EmailNotificationResult> SendJobOrderContractAsync(
        IReadOnlyList<string> toEmails,
        string subscriberName,
        string? accountOrAppRef,
        string? planDisplay,
        byte[] pdfBytes,
        string pdfFilename,
        CancellationToken ct,
        string? customNote = null,
        bool bypassAllowlist = false)
    {
        var msg = BuildJobOrderContractMessage(subscriberName, accountOrAppRef, planDisplay, customNote);
        var attachments = new List<EmailAttachment>
        {
            new(pdfFilename, pdfBytes, "application/pdf")
        };

        return SendToRecipientsAsync(toEmails, msg.Subject, msg.Html, attachments, msg.PlainText, bypassAllowlist, ct);
    }

    public Task<EmailNotificationResult> SendCustomerEmailAsync(
        string? toEmail,
        string? recipientName,
        string? accountNumber,
        string subject,
        string plainTextMessage,
        IReadOnlyList<EmailAttachment>? attachments,
        CancellationToken ct)
    {
        var html = BuildCustomerEmailHtml(accountNumber, plainTextMessage);
        return SendAsync(toEmail, subject, html, attachments, plainTextMessage, ct);
    }

    public Task<EmailNotificationResult> SendCustomerEmailAsync(
        IReadOnlyList<string> toEmails,
        string? recipientName,
        string? accountNumber,
        string subject,
        string plainTextMessage,
        IReadOnlyList<EmailAttachment>? attachments,
        CancellationToken ct,
        bool bypassAllowlist = false)
    {
        var html = BuildCustomerEmailHtml(accountNumber, plainTextMessage);
        return SendToRecipientsAsync(toEmails, subject, html, attachments, plainTextMessage, bypassAllowlist, ct);
    }

    private static (string Subject, string Html, string PlainText) BuildJobOrderContractMessage(
        string subscriberName,
        string? accountOrAppRef,
        string? planDisplay,
        string? customNote)
    {
        var encodedName = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(subscriberName) ? "Valued Subscriber" : subscriberName.Trim());
        var encodedRef = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(accountOrAppRef) ? "N/A" : accountOrAppRef.Trim());
        var encodedPlan = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(planDisplay) ? "SwitchFiber Internet Plan" : planDisplay.Trim());

        var subject = BuildContractSubject(accountOrAppRef);
        var noteHtml = !string.IsNullOrWhiteSpace(customNote)
            ? $"""
               <div style="margin:12px 0;padding:12px 14px;border-left:4px solid #D32F2F;background-color:#F9FAFB;color:#1F2937;">
                 <div style="font-size:12px;font-weight:700;text-transform:uppercase;letter-spacing:0.4px;color:#D32F2F;margin-bottom:4px;">Message from SwitchFiber</div>
                 <div>{FormatInlineLineBreaksHtml(customNote.Trim())}</div>
               </div>
               """
            : string.Empty;

        var html = $"""
            <p>Dear {encodedName},</p>
            {noteHtml}
            <p>Thank you for choosing <strong>SwitchFiber</strong>! Your internet installation has been completed.</p>
            <p>Attached to this email is your official <strong>Subscription Agreement &amp; Terms and Conditions</strong> PDF copy for your records:</p>
            <ul>
              <li><strong>Reference / Account No.:</strong> {encodedRef}</li>
              <li><strong>Selected Plan:</strong> {encodedPlan}</li>
            </ul>
            <p>If you have any questions or concerns, please contact our customer service at <strong>09154077565 / 09154077555</strong> or visit <strong>www.switchfiber.ph</strong>.</p>
            <p>Regards,<br/>SwitchFiber Support</p>
            """;

        var plainText = BuildContractPlainText(subscriberName, accountOrAppRef, planDisplay, customNote);
        return (subject, html, plainText);
    }

    private static string BuildCustomerEmailHtml(string? accountNumber, string plainTextMessage)
    {
        var bodyParagraphs = BuildPlainTextParagraphsHtml(plainTextMessage);
        var accountRefHtml = !string.IsNullOrWhiteSpace(accountNumber)
            ? $"<p style=\"margin:0 0 8px;font-size:12px;color:#4B5563;\"><strong>Account No.:</strong> {WebUtility.HtmlEncode(accountNumber.Trim())}</p>"
            : string.Empty;

        return $"""
            <div style="font-family:Arial,Helvetica,sans-serif;max-width:640px;margin:0 auto;color:#1F2937;line-height:1.55;font-size:14px;">
              <div style="border-bottom:3px solid #D32F2F;padding-bottom:10px;margin-bottom:16px;">
                <span style="font-size:18px;font-weight:700;color:#D32F2F;letter-spacing:0.3px;">SwitchFiber</span>
                <span style="font-size:12px;color:#6B7280;margin-left:8px;">Customer Support</span>
              </div>
              {bodyParagraphs}
              <hr style="border:none;border-top:1px solid #E5E7EB;margin:20px 0 12px;" />
              {accountRefHtml}
              <p style="margin:0;font-size:12px;color:#6B7280;">
                SwitchFiber Support &bull; 09154077565 / 09154077555 &bull; www.switchfiber.ph
              </p>
            </div>
            """;
    }

    public Task<EmailNotificationResult> SendAsync(
        string? toEmail,
        string subject,
        string html,
        CancellationToken ct) =>
        SendAsync(toEmail, subject, html, attachments: null, textBody: null, ct);

    public Task<EmailNotificationResult> SendAsync(
        string? toEmail,
        string subject,
        string html,
        IReadOnlyList<EmailAttachment>? attachments,
        CancellationToken ct) =>
        SendAsync(toEmail, subject, html, attachments, textBody: null, ct);

    public Task<EmailNotificationResult> SendAsync(
        string? toEmail,
        string subject,
        string html,
        IReadOnlyList<EmailAttachment>? attachments,
        string? textBody,
        CancellationToken ct) =>
        SendToRecipientsAsync(
            string.IsNullOrWhiteSpace(toEmail) ? [] : [toEmail.Trim()],
            subject,
            html,
            attachments,
            textBody,
            bypassAllowlist: false,
            ct);

    public Task<EmailNotificationResult> SendToRecipientsAsync(
        IReadOnlyList<string> toEmails,
        string subject,
        string html,
        IReadOnlyList<EmailAttachment>? attachments,
        string? textBody,
        bool bypassAllowlist,
        CancellationToken ct)
    {
        var snapshot = _configStore.GetEffectiveSnapshot();
        return SendCoreAsync(
            snapshot.Email,
            snapshot.Resend,
            toEmails,
            subject,
            html,
            attachments,
            textBody,
            bypassAllowlist,
            ct);
    }

    private Task<EmailNotificationResult> SendWithBaseServerConfigAsync(
        string? toEmail,
        string subject,
        string html,
        CancellationToken ct)
    {
        var (baseEmail, baseResend) = _configStore.GetBaseEmailOptions();
        return SendCoreAsync(
            baseEmail,
            baseResend,
            string.IsNullOrWhiteSpace(toEmail) ? [] : [toEmail.Trim()],
            subject,
            html,
            attachments: null,
            textBody: null,
            bypassAllowlist: false,
            ct);
    }

    public Task<EmailNotificationResult> SendTestWithProviderAsync(
        string providerOverride,
        string toEmail,
        CancellationToken ct)
    {
        var snapshot = _configStore.GetEffectiveSnapshot();
        var emailOpts = IntegrationConfigStore.CloneEmailOptions(snapshot.Email);
        var resendOpts = IntegrationConfigStore.CloneResendOptions(snapshot.Resend);
        emailOpts.Enabled = true;
        emailOpts.Provider = IntegrationConfigStore.NormalizeEmailProvider(providerOverride);

        var envLabel = WebUtility.HtmlEncode(_configStore.EnvironmentName);
        var provLabel = WebUtility.HtmlEncode(emailOpts.Provider);
        var timestamp = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

        var subject = $"SwitchFiber Email Test ({emailOpts.Provider})";
        var html = $"""
            <p>Hello,</p>
            <p>This is an administrative verification email from <strong>SwitchFiber Settings</strong>.</p>
            <ul>
              <li><strong>Environment:</strong> {envLabel}</li>
              <li><strong>Provider:</strong> {provLabel}</li>
              <li><strong>Sent At:</strong> {timestamp}</li>
            </ul>
            <p>If you received this message, your email provider configuration is working end to end.</p>
            """;
        var plain = $"""
            Hello,

            This is an administrative verification email from SwitchFiber Settings.
            - Environment: {_configStore.EnvironmentName}
            - Provider: {emailOpts.Provider}
            - Sent At: {timestamp}

            If you received this message, your email provider configuration is working end to end.
            """;

        return SendCoreAsync(
            emailOpts,
            resendOpts,
            [toEmail],
            subject,
            html,
            attachments: null,
            plain,
            bypassAllowlist: emailOpts.AllowManualRecipientOverride,
            ct);
    }

    public async Task<(string Status, string Message, object? Details)> TestConnectionAsync(
        string provider,
        EmailOptions emailOpts,
        ResendOptions resendOpts,
        CancellationToken ct)
    {
        var normalized = IntegrationConfigStore.NormalizeEmailProvider(provider);
        var missing = IntegrationConfigStore.GetMissingFields("EMAIL", normalized, emailOpts, resendOpts, new SmsOptions());
        if (missing.Count > 0)
        {
            return ("NOT_CONFIGURED", $"Missing required fields: {string.Join(", ", missing)}.", null);
        }

        if (string.Equals(normalized, "Smtp", StringComparison.OrdinalIgnoreCase))
        {
            var host = emailOpts.Smtp.Host.Trim();
            if (!IntegrationUrlValidator.TryValidateSmtpHost(host, out var normHost, out var hostErr))
            {
                return ("FAILED", hostErr ?? "Invalid SMTP host.", null);
            }

            var (safe, safeErr) = await IntegrationUrlValidator.IsHostSafeAsync(normHost, ct);
            if (!safe)
            {
                return ("FAILED", safeErr ?? "SMTP host failed safety check.", null);
            }

            var secureSocketOptions = !emailOpts.Smtp.UseSsl
                ? SecureSocketOptions.None
                : emailOpts.Smtp.Port == 465
                    ? SecureSocketOptions.SslOnConnect
                    : SecureSocketOptions.StartTls;

            var timeoutSec = Math.Clamp(emailOpts.TimeoutSeconds, 5, 60);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

            try
            {
                using var client = new SmtpClient();
                client.Timeout = timeoutSec * 1000;
                await client.ConnectAsync(normHost, emailOpts.Smtp.Port, secureSocketOptions, linkedCts.Token);
                await client.AuthenticateAsync(emailOpts.Smtp.Username.Trim(), emailOpts.Smtp.Password, linkedCts.Token);
                await client.DisconnectAsync(true, linkedCts.Token);
                return ("WORKING", $"Connected and authenticated to {normHost}:{emailOpts.Smtp.Port} successfully.", new { host = normHost, port = emailOpts.Smtp.Port });
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                var safeMsg = IntegrationSecretProtector.SanitizeErrorText($"{ex.GetType().Name}: {ex.Message}", [emailOpts.Smtp.Password]);
                return ("FAILED", safeMsg, null);
            }
        }

        if (string.Equals(normalized, AzureProviderName, StringComparison.OrdinalIgnoreCase))
        {
            var connStr = emailOpts.Azure.ConnectionString.Trim();
            var endpointStr = TryExtractConnectionEndpoint(connStr);
            string? urlErr = null;
            if (string.IsNullOrWhiteSpace(endpointStr) ||
                !IntegrationUrlValidator.TryValidateHttpsBaseUrl(endpointStr, out var normEndpoint, out urlErr) ||
                !Uri.TryCreate(normEndpoint, UriKind.Absolute, out var endpointUri))
            {
                return ("FAILED", urlErr ?? "Azure Email ConnectionString must contain a valid https:// endpoint.", null);
            }

            if (!TryGetOrCreateAzureClient(connStr, out _, out var clientErr))
            {
                return ("FAILED", clientErr ?? "Invalid Azure Email ConnectionString format.", null);
            }

            var (safe, safeErr) = await IntegrationUrlValidator.IsHostSafeAsync(endpointUri.Host, ct);
            if (!safe)
            {
                return ("FAILED", safeErr ?? "Azure endpoint failed safety check.", null);
            }

            try
            {
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                linkedCts.CancelAfter(TimeSpan.FromSeconds(10));
                var http = _httpClientFactory.CreateClient("IntegrationHealth");
                using var req = new HttpRequestMessage(HttpMethod.Head, endpointUri);
                using var resp = await http.SendAsync(req, linkedCts.Token);
                var senderAddr = !string.IsNullOrWhiteSpace(emailOpts.Azure.SenderAddress)
                    ? emailOpts.Azure.SenderAddress.Trim()
                    : emailOpts.FromEmail.Trim();
                return (
                    "WORKING",
                    $"Connection string valid and {endpointUri.Host} endpoint reachable (HTTP {(int)resp.StatusCode}). Use 'Send Test Email' to verify domain linking and delivery.",
                    new { endpointHost = endpointUri.Host, senderAddress = senderAddr });
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                var safeMsg = IntegrationSecretProtector.SanitizeErrorText($"{ex.GetType().Name}: {ex.Message}", [connStr]);
                return ("FAILED", safeMsg, null);
            }
        }

        if (string.Equals(normalized, "Resend", StringComparison.OrdinalIgnoreCase))
        {
            var rawBase = string.IsNullOrWhiteSpace(resendOpts.BaseUrl) ? "https://api.resend.com" : resendOpts.BaseUrl.Trim();
            if (!IntegrationUrlValidator.TryValidateHttpsBaseUrl(rawBase, out var normBase, out var urlErr) ||
                !Uri.TryCreate(normBase, UriKind.Absolute, out var baseUri))
            {
                return ("FAILED", urlErr ?? "Invalid Resend Base URL.", null);
            }

            var (safe, safeErr) = await IntegrationUrlValidator.IsHostSafeAsync(baseUri.Host, ct);
            if (!safe)
            {
                return ("FAILED", safeErr ?? "Resend host failed safety check.", null);
            }

            var timeoutSec = Math.Clamp(resendOpts.TimeoutSeconds, 2, 60);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

            try
            {
                var http = _httpClientFactory.CreateClient("Resend");
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{normBase}/domains");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", resendOpts.ApiKey.Trim());
                using var resp = await http.SendAsync(req, linkedCts.Token);
                if (resp.IsSuccessStatusCode)
                {
                    int? domainCount = null;
                    try
                    {
                        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(linkedCts.Token), cancellationToken: linkedCts.Token);
                        if (doc.RootElement.TryGetProperty("data", out var dataProp) && dataProp.ValueKind == JsonValueKind.Array)
                        {
                            domainCount = dataProp.GetArrayLength();
                        }
                    }
                    catch
                    {
                        // Ignore domain count parse failure
                    }

                    return ("WORKING", "Resend API key verified.", new { domainCount });
                }

                return ("FAILED", $"Resend API returned HTTP {(int)resp.StatusCode}.", null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                var safeMsg = IntegrationSecretProtector.SanitizeErrorText($"{ex.GetType().Name}: {ex.Message}", [resendOpts.ApiKey]);
                return ("FAILED", safeMsg, null);
            }
        }

        return ("FAILED", $"Unsupported email provider '{provider}'.", null);
    }

    private static string? TryExtractConnectionEndpoint(string connectionString)
    {
        foreach (var part in connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=');
            if (eq > 0 && string.Equals(part[..eq].Trim(), "endpoint", StringComparison.OrdinalIgnoreCase))
            {
                return part[(eq + 1)..].Trim();
            }
        }

        return null;
    }

    private async Task<EmailNotificationResult> SendCoreAsync(
        EmailOptions emailOpts,
        ResendOptions resendOpts,
        IReadOnlyList<string> toEmails,
        string subject,
        string html,
        IReadOnlyList<EmailAttachment>? attachments,
        string? textBody,
        bool bypassAllowlist,
        CancellationToken ct)
    {
        var useEmailSection = emailOpts.Enabled;
        var useResendLegacy = !useEmailSection &&
                              resendOpts.Enabled &&
                              !string.IsNullOrWhiteSpace(resendOpts.ApiKey);
        var activeProvider = useEmailSection
            ? NormalizeConfiguredProvider(emailOpts.Provider)
            : (useResendLegacy ? "Resend" : NormalizeConfiguredProvider(emailOpts.Provider));
        var activeFromEmail = useEmailSection
            ? (IsAzureEmailProvider(emailOpts.Provider) && !string.IsNullOrWhiteSpace(emailOpts.Azure.SenderAddress)
                ? emailOpts.Azure.SenderAddress.Trim()
                : (string.IsNullOrWhiteSpace(emailOpts.FromEmail) ? null : emailOpts.FromEmail.Trim()))
            : (useResendLegacy
                ? (string.IsNullOrWhiteSpace(resendOpts.FromEmail) ? null : resendOpts.FromEmail.Trim())
                : (string.IsNullOrWhiteSpace(emailOpts.FromEmail) ? null : emailOpts.FromEmail.Trim()));

        if (!useEmailSection && !useResendLegacy)
        {
            return new EmailNotificationResult(
                Attempted: false,
                Sent: false,
                MessageId: null,
                SkippedReason: "Email service not enabled or configured",
                Error: null,
                Provider: activeProvider,
                FromEmail: activeFromEmail);
        }

        var provider = NormalizeConfiguredProvider(emailOpts.Provider);

        if (useEmailSection &&
            !string.Equals(provider, "Smtp", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(provider, "Resend", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(provider, AzureProviderName, StringComparison.OrdinalIgnoreCase))
        {
            return new EmailNotificationResult(
                Attempted: false,
                Sent: false,
                MessageId: null,
                SkippedReason: $"Unsupported email provider '{emailOpts.Provider}'",
                Error: null,
                Provider: provider,
                FromEmail: activeFromEmail);
        }

        var normalizedRecipients = new List<string>();
        var seenRecipients = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (toEmails is { Count: > 0 })
        {
            foreach (var rawRecipient in toEmails)
            {
                var trimmed = rawRecipient?.Trim();
                if (string.IsNullOrWhiteSpace(trimmed) ||
                    !System.Net.Mail.MailAddress.TryCreate(trimmed, out var parsed) ||
                    !string.Equals(parsed.Address, trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    normalizedRecipients.Clear();
                    break;
                }

                if (seenRecipients.Add(parsed.Address))
                {
                    normalizedRecipients.Add(parsed.Address);
                }
            }
        }

        if (normalizedRecipients.Count == 0)
        {
            return new EmailNotificationResult(
                Attempted: false,
                Sent: false,
                MessageId: null,
                SkippedReason: "No valid recipient email",
                Error: null,
                Provider: activeProvider,
                FromEmail: activeFromEmail);
        }

        var effectiveSubject = emailOpts.Enabled && !string.IsNullOrWhiteSpace(emailOpts.SubjectPrefix)
            ? $"{emailOpts.SubjectPrefix}{subject}"
            : subject;

        IReadOnlyList<string> effectiveRecipients = normalizedRecipients;
        var intendedCsv = string.Join(", ", normalizedRecipients);
        var isRedirected = false;
        var effectiveHtml = html;
        var effectiveText = textBody;

        var effectiveBypass = useEmailSection && bypassAllowlist && emailOpts.AllowManualRecipientOverride;
        if (!effectiveBypass)
        {
            var hasAllowlist = useEmailSection && !string.IsNullOrWhiteSpace(emailOpts.AllowedRecipients);
            var allAllowed = false;
            if (hasAllowlist)
            {
                if (!TryParseEmailList(emailOpts.AllowedRecipients!, out var allowedTargets))
                {
                    return new EmailNotificationResult(
                        Attempted: false,
                        Sent: false,
                        MessageId: null,
                        SkippedReason: "Invalid Email AllowedRecipients configuration",
                        Error: null,
                        Provider: activeProvider,
                        FromEmail: activeFromEmail);
                }

                var blocked = normalizedRecipients
                    .Where(r => !allowedTargets.Any(a => string.Equals(a, r, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
                allAllowed = blocked.Count == 0;

                if (!allAllowed && string.IsNullOrWhiteSpace(emailOpts.RedirectAllTo))
                {
                    return new EmailNotificationResult(
                        Attempted: false,
                        Sent: false,
                        MessageId: null,
                        SkippedReason: $"Recipient '{string.Join(", ", blocked)}' is blocked: only allowed test email(s) can receive emails in this environment ({string.Join(", ", allowedTargets)}).",
                        Error: null,
                        Provider: activeProvider,
                        FromEmail: activeFromEmail,
                        EffectiveRecipient: null,
                        IsRedirected: false);
                }
            }

            if (useEmailSection && !allAllowed && !string.IsNullOrWhiteSpace(emailOpts.RedirectAllTo))
            {
                if (!TryParseEmailList(emailOpts.RedirectAllTo, out var redirectTargets))
                {
                    return new EmailNotificationResult(
                        Attempted: false,
                        Sent: false,
                        MessageId: null,
                        SkippedReason: "Invalid Email RedirectAllTo configuration",
                        Error: null,
                        Provider: activeProvider,
                        FromEmail: activeFromEmail);
                }

                effectiveRecipients = redirectTargets;
                isRedirected = effectiveRecipients.Count != normalizedRecipients.Count ||
                               !effectiveRecipients.All(r => normalizedRecipients.Any(n => string.Equals(n, r, StringComparison.OrdinalIgnoreCase)));
                effectiveHtml = $"<p><em>[Redirected from intended recipient: {WebUtility.HtmlEncode(intendedCsv)}]</em></p>{html}";
                if (!string.IsNullOrWhiteSpace(effectiveText))
                {
                    effectiveText = $"[Redirected from intended recipient: {intendedCsv}]\n\n{effectiveText}";
                }
            }
        }

        if (useEmailSection && string.Equals(provider, "Smtp", StringComparison.OrdinalIgnoreCase))
        {
            return await SendViaSmtpAsync(emailOpts, effectiveRecipients, effectiveSubject, effectiveHtml, effectiveText, attachments, isRedirected, ct);
        }

        if (useEmailSection && string.Equals(provider, AzureProviderName, StringComparison.OrdinalIgnoreCase))
        {
            return await SendViaAzureAsync(emailOpts, effectiveRecipients, effectiveSubject, effectiveHtml, effectiveText, attachments, isRedirected, ct);
        }

        return await SendViaResendAsync(
            resendOpts,
            effectiveRecipients,
            effectiveSubject,
            effectiveHtml,
            attachments,
            fromEmailOverride: useEmailSection ? emailOpts.FromEmail : null,
            fromNameOverride: useEmailSection ? emailOpts.FromName : null,
            timeoutOverride: useEmailSection ? emailOpts.TimeoutSeconds : null,
            isRedirected: isRedirected,
            ct: ct);
    }

    private async Task<EmailNotificationResult> SendViaSmtpAsync(
        EmailOptions emailOpts,
        IReadOnlyList<string> toEmails,
        string subject,
        string html,
        string? textBody,
        IReadOnlyList<EmailAttachment>? attachments,
        bool isRedirected,
        CancellationToken ct)
    {
        var effectiveRecipientsCsv = string.Join(", ", toEmails);
        var smtp = emailOpts.Smtp;
        if (string.IsNullOrWhiteSpace(smtp.Host))
        {
            return new EmailNotificationResult(
                Attempted: false,
                Sent: false,
                MessageId: null,
                SkippedReason: "SMTP host not configured",
                Error: null,
                Provider: "Smtp",
                FromEmail: string.IsNullOrWhiteSpace(emailOpts.FromEmail) ? null : emailOpts.FromEmail.Trim(),
                EffectiveRecipient: effectiveRecipientsCsv,
                IsRedirected: isRedirected);
        }

        var fromEmail = emailOpts.FromEmail?.Trim();
        if (string.IsNullOrWhiteSpace(fromEmail) || !System.Net.Mail.MailAddress.TryCreate(fromEmail, out _))
        {
            return new EmailNotificationResult(
                Attempted: false,
                Sent: false,
                MessageId: null,
                SkippedReason: "Invalid Email FromEmail configuration",
                Error: null,
                Provider: "Smtp",
                FromEmail: fromEmail,
                EffectiveRecipient: effectiveRecipientsCsv,
                IsRedirected: isRedirected);
        }

        var fromName = string.IsNullOrWhiteSpace(emailOpts.FromName)
            ? fromEmail
            : emailOpts.FromName.Trim();

        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(fromName, fromEmail));
        foreach (var recipient in toEmails)
        {
            message.To.Add(MailboxAddress.Parse(recipient));
        }

        if (!string.IsNullOrWhiteSpace(emailOpts.ReplyToEmail) &&
            System.Net.Mail.MailAddress.TryCreate(emailOpts.ReplyToEmail.Trim(), out _))
        {
            message.ReplyTo.Add(MailboxAddress.Parse(emailOpts.ReplyToEmail.Trim()));
        }

        if (string.IsNullOrWhiteSpace(message.MessageId))
        {
            message.MessageId = MimeUtils.GenerateMessageId();
        }

        message.Subject = subject;

        var bodyBuilder = new BodyBuilder
        {
            HtmlBody = html
        };

        if (!string.IsNullOrWhiteSpace(textBody))
        {
            bodyBuilder.TextBody = textBody;
        }

        if (attachments is { Count: > 0 })
        {
            foreach (var attachment in attachments)
            {
                bodyBuilder.Attachments.Add(
                    attachment.Filename,
                    attachment.Content,
                    ParseContentType(attachment.ContentType));
            }
        }

        message.Body = bodyBuilder.ToMessageBody();

        var secureSocketOptions = !smtp.UseSsl
            ? SecureSocketOptions.None
            : smtp.Port == 465
                ? SecureSocketOptions.SslOnConnect
                : SecureSocketOptions.StartTls;

        var timeoutSec = Math.Clamp(emailOpts.TimeoutSeconds, 5, 60);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

        try
        {
            using var client = new SmtpClient();
            client.Timeout = timeoutSec * 1000;
            await client.ConnectAsync(smtp.Host.Trim(), smtp.Port, secureSocketOptions, linkedCts.Token);

            if (!string.IsNullOrWhiteSpace(smtp.Username) && !string.IsNullOrWhiteSpace(smtp.Password))
            {
                await client.AuthenticateAsync(smtp.Username.Trim(), smtp.Password, linkedCts.Token);
            }

            await client.SendAsync(message, linkedCts.Token);
            await client.DisconnectAsync(true, linkedCts.Token);

            return new EmailNotificationResult(
                Attempted: true,
                Sent: true,
                MessageId: message.MessageId,
                SkippedReason: null,
                Error: null,
                Provider: "Smtp",
                FromEmail: fromEmail,
                EffectiveRecipient: effectiveRecipientsCsv,
                IsRedirected: isRedirected);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(
                ex,
                "SMTP email send failed for '{Subject}' via {Host}:{Port}.",
                subject,
                smtp.Host,
                smtp.Port);

            var rawError = $"{ex.GetType().Name}: {ex.Message}";
            var error = rawError.Length > 200 ? rawError[..200] : rawError;
            return new EmailNotificationResult(
                Attempted: true,
                Sent: false,
                MessageId: null,
                SkippedReason: null,
                Error: error,
                Provider: "Smtp",
                FromEmail: fromEmail,
                EffectiveRecipient: effectiveRecipientsCsv,
                IsRedirected: isRedirected);
        }
    }

    private async Task<EmailNotificationResult> SendViaResendAsync(
        ResendOptions resendOpts,
        IReadOnlyList<string> toEmails,
        string subject,
        string html,
        IReadOnlyList<EmailAttachment>? attachments,
        string? fromEmailOverride,
        string? fromNameOverride,
        int? timeoutOverride,
        bool isRedirected,
        CancellationToken ct)
    {
        var effectiveRecipientsCsv = string.Join(", ", toEmails);
        if (string.IsNullOrWhiteSpace(resendOpts.ApiKey))
        {
            return new EmailNotificationResult(
                Attempted: false,
                Sent: false,
                MessageId: null,
                SkippedReason: "Resend API key not configured",
                Error: null,
                Provider: "Resend",
                FromEmail: fromEmailOverride ?? resendOpts.FromEmail,
                EffectiveRecipient: effectiveRecipientsCsv,
                IsRedirected: isRedirected);
        }

        var rawFromEmail = !string.IsNullOrWhiteSpace(fromEmailOverride)
            ? fromEmailOverride.Trim()
            : resendOpts.FromEmail?.Trim();

        if (string.IsNullOrWhiteSpace(rawFromEmail) || !System.Net.Mail.MailAddress.TryCreate(rawFromEmail, out _))
        {
            return new EmailNotificationResult(
                Attempted: false,
                Sent: false,
                MessageId: null,
                SkippedReason: "Invalid Resend FromEmail configuration",
                Error: null,
                Provider: "Resend",
                FromEmail: rawFromEmail,
                EffectiveRecipient: effectiveRecipientsCsv,
                IsRedirected: isRedirected);
        }

        var rawFromName = !string.IsNullOrWhiteSpace(fromNameOverride)
            ? fromNameOverride.Trim()
            : resendOpts.FromName?.Trim();

        var baseUrl = string.IsNullOrWhiteSpace(resendOpts.BaseUrl)
            ? "https://api.resend.com"
            : resendOpts.BaseUrl.Trim().TrimEnd('/');

        var fromDisplay = string.IsNullOrWhiteSpace(rawFromName)
            ? rawFromEmail
            : $"{rawFromName} <{rawFromEmail}>";

        var timeoutSec = Math.Clamp(timeoutOverride ?? resendOpts.TimeoutSeconds, 2, 60);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

        IReadOnlyList<ResendEmailAttachment>? resendAttachments = attachments is { Count: > 0 }
            ? attachments
                .Select(static a => new ResendEmailAttachment(a.Filename, Convert.ToBase64String(a.Content)))
                .ToList()
            : null;

        try
        {
            var httpClient = _httpClientFactory.CreateClient("Resend");
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/emails");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", resendOpts.ApiKey.Trim());
            req.Content = JsonContent.Create(new ResendSendRequest(
                From: fromDisplay,
                To: [.. toEmails],
                Subject: subject,
                Html: html,
                Attachments: resendAttachments));

            using var resp = await httpClient.SendAsync(req, linkedCts.Token);
            if (resp.IsSuccessStatusCode)
            {
                ResendSendResponse? parsed = null;
                try
                {
                    parsed = await resp.Content.ReadFromJsonAsync<ResendSendResponse>(linkedCts.Token);
                }
                catch
                {
                    // Ignore JSON parse failure when 2xx was received
                }

                return new EmailNotificationResult(
                    Attempted: true,
                    Sent: true,
                    MessageId: parsed?.Id,
                    SkippedReason: null,
                    Error: null,
                    Provider: "Resend",
                    FromEmail: rawFromEmail,
                    EffectiveRecipient: effectiveRecipientsCsv,
                    IsRedirected: isRedirected);
            }

            var errBody = await resp.Content.ReadAsStringAsync(linkedCts.Token);
            var trimmedErr = errBody.Length > 300 ? errBody[..300] : errBody;
            _logger.LogWarning(
                "Resend API returned HTTP {StatusCode} when sending '{Subject}': {ErrorBody}",
                (int)resp.StatusCode,
                subject,
                trimmedErr);

            return new EmailNotificationResult(
                Attempted: true,
                Sent: false,
                MessageId: null,
                SkippedReason: null,
                Error: $"HTTP {(int)resp.StatusCode}",
                Provider: "Resend",
                FromEmail: rawFromEmail,
                EffectiveRecipient: effectiveRecipientsCsv,
                IsRedirected: isRedirected);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Resend email request failed for '{Subject}'.", subject);
            return new EmailNotificationResult(
                Attempted: true,
                Sent: false,
                MessageId: null,
                SkippedReason: null,
                Error: ex.GetType().Name,
                Provider: "Resend",
                FromEmail: rawFromEmail,
                EffectiveRecipient: effectiveRecipientsCsv,
                IsRedirected: isRedirected);
        }
    }

    private bool TryGetOrCreateAzureClient(string connectionString, out EmailClient? client, out string? error)
    {
        var keyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(connectionString)));
        lock (_azureClientLock)
        {
            if (_azureEmailClient is not null &&
                string.Equals(_azureClientKeyHash, keyHash, StringComparison.Ordinal))
            {
                client = _azureEmailClient;
                error = null;
                return true;
            }

            try
            {
                _azureEmailClient = new EmailClient(connectionString);
                _azureClientKeyHash = keyHash;
                client = _azureEmailClient;
                error = null;
                return true;
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException)
            {
                _logger.LogWarning("Invalid Azure Email ConnectionString configuration.");
                client = null;
                error = "Invalid Azure Email ConnectionString configuration";
                return false;
            }
        }
    }

    private async Task<EmailNotificationResult> SendViaAzureAsync(
        EmailOptions emailOpts,
        IReadOnlyList<string> toEmails,
        string subject,
        string html,
        string? textBody,
        IReadOnlyList<EmailAttachment>? attachments,
        bool isRedirected,
        CancellationToken ct)
    {
        var azure = emailOpts.Azure;
        var effectiveRecipientsCsv = string.Join(", ", toEmails);
        var fromEmail = !string.IsNullOrWhiteSpace(azure.SenderAddress)
            ? azure.SenderAddress.Trim()
            : emailOpts.FromEmail?.Trim();

        if (string.IsNullOrWhiteSpace(azure.ConnectionString))
        {
            return new EmailNotificationResult(
                Attempted: false,
                Sent: false,
                MessageId: null,
                SkippedReason: "Azure Email connection string not configured",
                Error: null,
                Provider: AzureProviderName,
                FromEmail: fromEmail,
                EffectiveRecipient: effectiveRecipientsCsv,
                IsRedirected: isRedirected);
        }

        if (string.IsNullOrWhiteSpace(fromEmail) ||
            !System.Net.Mail.MailAddress.TryCreate(fromEmail, out var parsedFrom) ||
            !string.Equals(parsedFrom.Address, fromEmail, StringComparison.OrdinalIgnoreCase))
        {
            return new EmailNotificationResult(
                Attempted: false,
                Sent: false,
                MessageId: null,
                SkippedReason: "Invalid Azure Email SenderAddress/FromEmail configuration",
                Error: null,
                Provider: AzureProviderName,
                FromEmail: fromEmail,
                EffectiveRecipient: effectiveRecipientsCsv,
                IsRedirected: isRedirected);
        }

        if (!TryGetOrCreateAzureClient(azure.ConnectionString.Trim(), out var client, out var clientErr) ||
            client is null)
        {
            return new EmailNotificationResult(
                Attempted: false,
                Sent: false,
                MessageId: null,
                SkippedReason: clientErr ?? "Invalid Azure Email ConnectionString configuration",
                Error: null,
                Provider: AzureProviderName,
                FromEmail: parsedFrom.Address,
                EffectiveRecipient: effectiveRecipientsCsv,
                IsRedirected: isRedirected);
        }

        var content = new EmailContent(subject)
        {
            Html = html
        };
        if (!string.IsNullOrWhiteSpace(textBody))
        {
            content.PlainText = textBody;
        }

        var recipients = new EmailRecipients(toEmails.Select(static addr => new EmailAddress(addr)).ToList());
        var message = new EmailMessage(parsedFrom.Address, recipients, content);

        if (!string.IsNullOrWhiteSpace(emailOpts.ReplyToEmail) &&
            System.Net.Mail.MailAddress.TryCreate(emailOpts.ReplyToEmail.Trim(), out var parsedReplyTo))
        {
            var replyToDisplay = string.IsNullOrWhiteSpace(emailOpts.FromName)
                ? null
                : emailOpts.FromName.Trim();
            message.ReplyTo.Add(string.IsNullOrWhiteSpace(replyToDisplay)
                ? new EmailAddress(parsedReplyTo.Address)
                : new EmailAddress(parsedReplyTo.Address, replyToDisplay));
        }

        if (attachments is { Count: > 0 })
        {
            foreach (var attachment in attachments)
            {
                var contentType = string.IsNullOrWhiteSpace(attachment.ContentType)
                    ? "application/octet-stream"
                    : attachment.ContentType.Trim();
                message.Attachments.Add(new AcsEmailAttachment(
                    attachment.Filename,
                    contentType,
                    BinaryData.FromBytes(attachment.Content)));
            }
        }

        var timeoutSec = Math.Clamp(emailOpts.TimeoutSeconds, 5, 120);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

        try
        {
            var operation = await client.SendAsync(WaitUntil.Started, message, linkedCts.Token);
            var operationId = string.IsNullOrWhiteSpace(operation.Id) ? null : operation.Id;
            if (!azure.WaitForCompletion)
            {
                return new EmailNotificationResult(
                    Attempted: true,
                    Sent: true,
                    MessageId: operationId,
                    SkippedReason: null,
                    Error: null,
                    Provider: AzureProviderName,
                    FromEmail: parsedFrom.Address,
                    EffectiveRecipient: effectiveRecipientsCsv,
                    IsRedirected: isRedirected);
            }

            Response<EmailSendResult> completed;
            try
            {
                completed = await operation.WaitForCompletionAsync(linkedCts.Token);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(
                    ex,
                    "Timed out waiting for Azure Email completion for '{Subject}' (operationId={OperationId}).",
                    subject,
                    operationId);
                var timeoutErr = operationId is null
                    ? "Timed out waiting for Azure Email completion"
                    : $"Timed out waiting for Azure Email completion (accepted; operationId={operationId})";
                return new EmailNotificationResult(
                    Attempted: true,
                    Sent: false,
                    MessageId: operationId,
                    SkippedReason: null,
                    Error: TruncateError(timeoutErr),
                    Provider: AzureProviderName,
                    FromEmail: parsedFrom.Address,
                    EffectiveRecipient: effectiveRecipientsCsv,
                    IsRedirected: isRedirected);
            }

            var status = completed.Value.Status;
            if (status == EmailSendStatus.Succeeded)
            {
                return new EmailNotificationResult(
                    Attempted: true,
                    Sent: true,
                    MessageId: operationId,
                    SkippedReason: null,
                    Error: null,
                    Provider: AzureProviderName,
                    FromEmail: parsedFrom.Address,
                    EffectiveRecipient: effectiveRecipientsCsv,
                    IsRedirected: isRedirected);
            }

            _logger.LogWarning(
                "Azure Email send did not succeed for '{Subject}' (operationId={OperationId}, status={Status}).",
                subject,
                operationId,
                status);
            return new EmailNotificationResult(
                Attempted: true,
                Sent: false,
                MessageId: operationId,
                SkippedReason: null,
                Error: TruncateError($"Azure Email status: {status}"),
                Provider: AzureProviderName,
                FromEmail: parsedFrom.Address,
                EffectiveRecipient: effectiveRecipientsCsv,
                IsRedirected: isRedirected);
        }
        catch (RequestFailedException ex)
        {
            var firstLine = (ex.Message ?? string.Empty)
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault()?.Trim() ?? "Request failed";
            var code = string.IsNullOrWhiteSpace(ex.ErrorCode) ? "RequestFailed" : ex.ErrorCode.Trim();
            _logger.LogWarning(
                ex,
                "Azure Email send failed for '{Subject}' (status={Status}, code={ErrorCode}).",
                subject,
                ex.Status,
                code);
            return new EmailNotificationResult(
                Attempted: true,
                Sent: false,
                MessageId: null,
                SkippedReason: null,
                Error: TruncateError($"{code} (HTTP {ex.Status}): {firstLine}"),
                Provider: AzureProviderName,
                FromEmail: parsedFrom.Address,
                EffectiveRecipient: effectiveRecipientsCsv,
                IsRedirected: isRedirected);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Azure Email request failed for '{Subject}'.", subject);
            return new EmailNotificationResult(
                Attempted: true,
                Sent: false,
                MessageId: null,
                SkippedReason: null,
                Error: TruncateError($"{ex.GetType().Name}: {ex.Message}"),
                Provider: AzureProviderName,
                FromEmail: parsedFrom.Address,
                EffectiveRecipient: effectiveRecipientsCsv,
                IsRedirected: isRedirected);
        }
    }

    private static string TruncateError(string raw) =>
        raw.Length > 200 ? raw[..200] : raw;

    private static string BuildPlainTextParagraphsHtml(string plainText)
    {
        var normalized = (plainText ?? string.Empty).Replace("\r\n", "\n").Replace("\r", "\n").Trim();
        if (string.IsNullOrEmpty(normalized))
        {
            return string.Empty;
        }

        var paragraphs = normalized.Split(["\n\n"], StringSplitOptions.RemoveEmptyEntries);
        return string.Join(
            Environment.NewLine,
            paragraphs.Select(p => $"<p style=\"margin:0 0 12px;\">{FormatInlineLineBreaksHtml(p.Trim())}</p>"));
    }

    private static string FormatInlineLineBreaksHtml(string text) =>
        WebUtility.HtmlEncode(text).Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "<br/>");

    private static bool TryParseEmailList(string raw, out List<string> addresses)
    {
        addresses = [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var part in raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = part.Trim();
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                continue;
            }

            if (!System.Net.Mail.MailAddress.TryCreate(trimmed, out _))
            {
                addresses.Clear();
                return false;
            }

            if (seen.Add(trimmed))
            {
                addresses.Add(trimmed);
            }
        }

        return addresses.Count > 0;
    }

    private static ContentType ParseContentType(string? contentType)
    {
        if (!string.IsNullOrWhiteSpace(contentType) &&
            ContentType.TryParse(contentType, out var parsed) &&
            parsed is not null)
        {
            return parsed;
        }

        return ContentType.Parse("application/octet-stream");
    }

    private sealed record ResendEmailAttachment(
        [property: JsonPropertyName("filename")] string Filename,
        [property: JsonPropertyName("content")] string Content);

    private sealed record ResendSendRequest(
        [property: JsonPropertyName("from")] string From,
        [property: JsonPropertyName("to")] string[] To,
        [property: JsonPropertyName("subject")] string Subject,
        [property: JsonPropertyName("html")] string Html,
        [property: JsonPropertyName("attachments"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ResendEmailAttachment>? Attachments = null);

    private sealed record ResendSendResponse(
        [property: JsonPropertyName("id")] string? Id);
}
