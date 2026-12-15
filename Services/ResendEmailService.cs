using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Mail;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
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

public sealed record ResendEmailAttachment(
    [property: JsonPropertyName("filename")] string Filename,
    [property: JsonPropertyName("content")] string Content);

public sealed class ResendEmailService
{
    private readonly HttpClient _httpClient;
    private readonly ResendOptions _options;
    private readonly ILogger<ResendEmailService> _logger;

    public ResendEmailService(
        HttpClient httpClient,
        IOptions<ResendOptions> options,
        ILogger<ResendEmailService> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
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

        return SendAsync(order.EmailAddress, subject, html, ct: ct);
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

        var attachments = new List<ResendEmailAttachment>
        {
            new(pdfFilename, Convert.ToBase64String(pdfBytes))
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
        IReadOnlyList<ResendEmailAttachment>? attachments,
        CancellationToken ct)
    {
        if (!_options.Enabled || string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            return new EmailNotificationResult(
                Attempted: false,
                Sent: false,
                MessageId: null,
                SkippedReason: "Resend not enabled or API key not configured",
                Error: null);
        }

        var trimmedTo = toEmail?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedTo) || !MailAddress.TryCreate(trimmedTo, out _))
        {
            return new EmailNotificationResult(
                Attempted: false,
                Sent: false,
                MessageId: null,
                SkippedReason: "No valid recipient email",
                Error: null);
        }

        if (string.IsNullOrWhiteSpace(_options.FromEmail) || !MailAddress.TryCreate(_options.FromEmail.Trim(), out _))
        {
            return new EmailNotificationResult(
                Attempted: false,
                Sent: false,
                MessageId: null,
                SkippedReason: "Invalid Resend FromEmail configuration",
                Error: null);
        }

        var baseUrl = string.IsNullOrWhiteSpace(_options.BaseUrl)
            ? "https://api.resend.com"
            : _options.BaseUrl.Trim().TrimEnd('/');

        var fromDisplay = string.IsNullOrWhiteSpace(_options.FromName)
            ? _options.FromEmail.Trim()
            : $"{_options.FromName.Trim()} <{_options.FromEmail.Trim()}>";

        var timeoutSec = Math.Clamp(_options.TimeoutSeconds, 2, 60);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/emails");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey.Trim());
            req.Content = JsonContent.Create(new ResendSendRequest(
                From: fromDisplay,
                To: [trimmedTo],
                Subject: subject,
                Html: html,
                Attachments: attachments is { Count: > 0 } ? attachments : null));

            using var resp = await _httpClient.SendAsync(req, linkedCts.Token);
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

    private sealed record ResendSendRequest(
        [property: JsonPropertyName("from")] string From,
        [property: JsonPropertyName("to")] string[] To,
        [property: JsonPropertyName("subject")] string Subject,
        [property: JsonPropertyName("html")] string Html,
        [property: JsonPropertyName("attachments"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ResendEmailAttachment>? Attachments = null);

    private sealed record ResendSendResponse(
        [property: JsonPropertyName("id")] string? Id);
}
