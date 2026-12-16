using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;
using MimeKit.Utils;
using SwitchReadApi.Configuration;
using SwitchReadApi.Models;

namespace SwitchReadApi.Services;

public sealed record EmailNotificationResult(
    bool Attempted,
    bool Sent,
    string? MessageId,
    string? SkippedReason,
    string? Error)
{
    public string HeaderValue => Sent ? "sent" : Attempted ? "failed" : "skipped";
}

public sealed record EmailAttachment(
    string Filename,
    byte[] Content,
    string ContentType = "application/octet-stream");

public sealed class TransactionalEmailService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly EmailOptions _emailOptions;
    private readonly ResendOptions _resendOptions;
    private readonly ILogger<TransactionalEmailService> _logger;

    public TransactionalEmailService(
        IHttpClientFactory httpClientFactory,
        IOptions<EmailOptions> emailOptions,
        IOptions<ResendOptions> resendOptions,
        ILogger<TransactionalEmailService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _emailOptions = emailOptions.Value;
        _resendOptions = resendOptions.Value;
        _logger = logger;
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

        return SendAsync(order.EmailAddress, subject, html, ct);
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

        return SendAsync(order.EmailAddress, subject, html, ct);
    }

    public Task<EmailNotificationResult> SendJobOrderContractAsync(
        string? toEmail,
        string subscriberName,
        string? accountOrAppRef,
        string? planDisplay,
        byte[] pdfBytes,
        string pdfFilename,
        CancellationToken ct)
    {
        var encodedName = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(subscriberName) ? "Valued Subscriber" : subscriberName.Trim());
        var encodedRef = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(accountOrAppRef) ? "N/A" : accountOrAppRef.Trim());
        var encodedPlan = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(planDisplay) ? "SwitchFiber Internet Plan" : planDisplay.Trim());

        var subject = string.IsNullOrWhiteSpace(accountOrAppRef)
            ? "Your SwitchFiber Subscription Agreement"
            : $"Your SwitchFiber Subscription Agreement ({accountOrAppRef.Trim()})";

        var html = $"""
            <p>Dear {encodedName},</p>
            <p>Thank you for choosing <strong>SwitchFiber</strong>! Your internet installation has been completed.</p>
            <p>Attached to this email is your official <strong>Subscription Agreement &amp; Terms and Conditions</strong> PDF copy for your records:</p>
            <ul>
              <li><strong>Reference / Account No.:</strong> {encodedRef}</li>
              <li><strong>Selected Plan:</strong> {encodedPlan}</li>
            </ul>
            <p>If you have any questions or concerns, please contact our customer service at <strong>09154077565 / 09154077555</strong> or visit <strong>www.switchfiber.ph</strong>.</p>
            <p>Regards,<br/>SwitchFiber Support</p>
            """;

        var attachments = new List<EmailAttachment>
        {
            new(pdfFilename, pdfBytes, "application/pdf")
        };

        return SendAsync(toEmail, subject, html, attachments, ct);
    }

    public Task<EmailNotificationResult> SendAsync(
        string? toEmail,
        string subject,
        string html,
        CancellationToken ct) =>
        SendAsync(toEmail, subject, html, attachments: null, ct);

    public async Task<EmailNotificationResult> SendAsync(
        string? toEmail,
        string subject,
        string html,
        IReadOnlyList<EmailAttachment>? attachments,
        CancellationToken ct)
    {
        var useEmailSection = _emailOptions.Enabled;
        var useResendLegacy = !useEmailSection &&
                              _resendOptions.Enabled &&
                              !string.IsNullOrWhiteSpace(_resendOptions.ApiKey);

        if (!useEmailSection && !useResendLegacy)
        {
            return new EmailNotificationResult(
                Attempted: false,
                Sent: false,
                MessageId: null,
                SkippedReason: "Email service not enabled or configured",
                Error: null);
        }

        var provider = string.IsNullOrWhiteSpace(_emailOptions.Provider)
            ? "Smtp"
            : _emailOptions.Provider.Trim();

        if (useEmailSection &&
            !string.Equals(provider, "Smtp", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(provider, "Resend", StringComparison.OrdinalIgnoreCase))
        {
            return new EmailNotificationResult(
                Attempted: false,
                Sent: false,
                MessageId: null,
                SkippedReason: $"Unsupported email provider '{_emailOptions.Provider}'",
                Error: null);
        }

        var trimmedTo = toEmail?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedTo) || !System.Net.Mail.MailAddress.TryCreate(trimmedTo, out _))
        {
            return new EmailNotificationResult(
                Attempted: false,
                Sent: false,
                MessageId: null,
                SkippedReason: "No valid recipient email",
                Error: null);
        }

        var effectiveSubject = useEmailSection && !string.IsNullOrWhiteSpace(_emailOptions.SubjectPrefix)
            ? $"{_emailOptions.SubjectPrefix}{subject}"
            : subject;

        IReadOnlyList<string> effectiveRecipients = [trimmedTo];
        var effectiveHtml = html;

        if (useEmailSection && !string.IsNullOrWhiteSpace(_emailOptions.RedirectAllTo))
        {
            if (!TryParseEmailList(_emailOptions.RedirectAllTo, out var redirectTargets))
            {
                return new EmailNotificationResult(
                    Attempted: false,
                    Sent: false,
                    MessageId: null,
                    SkippedReason: "Invalid Email RedirectAllTo configuration",
                    Error: null);
            }

            effectiveRecipients = redirectTargets;
            effectiveHtml = $"<p><em>[Redirected from intended recipient: {WebUtility.HtmlEncode(trimmedTo)}]</em></p>{html}";
        }

        if (useEmailSection && string.Equals(provider, "Smtp", StringComparison.OrdinalIgnoreCase))
        {
            return await SendViaSmtpAsync(effectiveRecipients, effectiveSubject, effectiveHtml, attachments, ct);
        }

        return await SendViaResendAsync(
            effectiveRecipients,
            effectiveSubject,
            effectiveHtml,
            attachments,
            fromEmailOverride: useEmailSection ? _emailOptions.FromEmail : null,
            fromNameOverride: useEmailSection ? _emailOptions.FromName : null,
            timeoutOverride: useEmailSection ? _emailOptions.TimeoutSeconds : null,
            ct);
    }

    private async Task<EmailNotificationResult> SendViaSmtpAsync(
        IReadOnlyList<string> toEmails,
        string subject,
        string html,
        IReadOnlyList<EmailAttachment>? attachments,
        CancellationToken ct)
    {
        var smtp = _emailOptions.Smtp;
        if (string.IsNullOrWhiteSpace(smtp.Host))
        {
            return new EmailNotificationResult(
                Attempted: false,
                Sent: false,
                MessageId: null,
                SkippedReason: "SMTP host not configured",
                Error: null);
        }

        var fromEmail = _emailOptions.FromEmail?.Trim();
        if (string.IsNullOrWhiteSpace(fromEmail) || !System.Net.Mail.MailAddress.TryCreate(fromEmail, out _))
        {
            return new EmailNotificationResult(
                Attempted: false,
                Sent: false,
                MessageId: null,
                SkippedReason: "Invalid Email FromEmail configuration",
                Error: null);
        }

        var fromName = string.IsNullOrWhiteSpace(_emailOptions.FromName)
            ? fromEmail
            : _emailOptions.FromName.Trim();

        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(fromName, fromEmail));
        foreach (var recipient in toEmails)
        {
            message.To.Add(MailboxAddress.Parse(recipient));
        }

        if (!string.IsNullOrWhiteSpace(_emailOptions.ReplyToEmail) &&
            System.Net.Mail.MailAddress.TryCreate(_emailOptions.ReplyToEmail.Trim(), out _))
        {
            message.ReplyTo.Add(MailboxAddress.Parse(_emailOptions.ReplyToEmail.Trim()));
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

        var timeoutSec = Math.Clamp(_emailOptions.TimeoutSeconds, 5, 60);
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
                Error: null);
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
                Error: error);
        }
    }

    private async Task<EmailNotificationResult> SendViaResendAsync(
        IReadOnlyList<string> toEmails,
        string subject,
        string html,
        IReadOnlyList<EmailAttachment>? attachments,
        string? fromEmailOverride,
        string? fromNameOverride,
        int? timeoutOverride,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_resendOptions.ApiKey))
        {
            return new EmailNotificationResult(
                Attempted: false,
                Sent: false,
                MessageId: null,
                SkippedReason: "Resend API key not configured",
                Error: null);
        }

        var rawFromEmail = !string.IsNullOrWhiteSpace(fromEmailOverride)
            ? fromEmailOverride.Trim()
            : _resendOptions.FromEmail?.Trim();

        if (string.IsNullOrWhiteSpace(rawFromEmail) || !System.Net.Mail.MailAddress.TryCreate(rawFromEmail, out _))
        {
            return new EmailNotificationResult(
                Attempted: false,
                Sent: false,
                MessageId: null,
                SkippedReason: "Invalid Resend FromEmail configuration",
                Error: null);
        }

        var rawFromName = !string.IsNullOrWhiteSpace(fromNameOverride)
            ? fromNameOverride.Trim()
            : _resendOptions.FromName?.Trim();

        var baseUrl = string.IsNullOrWhiteSpace(_resendOptions.BaseUrl)
            ? "https://api.resend.com"
            : _resendOptions.BaseUrl.Trim().TrimEnd('/');

        var fromDisplay = string.IsNullOrWhiteSpace(rawFromName)
            ? rawFromEmail
            : $"{rawFromName} <{rawFromEmail}>";

        var timeoutSec = Math.Clamp(timeoutOverride ?? _resendOptions.TimeoutSeconds, 2, 60);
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
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _resendOptions.ApiKey.Trim());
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
                    Error: null);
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
                Error: $"HTTP {(int)resp.StatusCode}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Resend email request failed for '{Subject}'.", subject);
            return new EmailNotificationResult(
                Attempted: true,
                Sent: false,
                MessageId: null,
                SkippedReason: null,
                Error: ex.GetType().Name);
        }
    }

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
