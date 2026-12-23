# SwitchFiber Reusable iTexMo SMS API — Team Integration Guide

> **API:** SwitchFiber SMS v2 Gateway (`SwitchReadApi`, backed by iTexMo)  
> **Primary Send Endpoint:** `POST /api/v2/sms/send`  
> **Updated:** December 2026  
> **Secrets Notice:** Never commit, log, or embed real API keys or iTexMo credentials in client-side code. Replace `<YOUR_SMS_API_KEY>` with the key issued by the SwitchFiber backend team.

---

## 1. Overview — Why Use This Reusable API?

Instead of every service storing raw iTexMo `Email`, `Password`, and `ApiCode` credentials and reimplementing mobile normalization, rate limits, and logging, all internal and partner backend services send SMS through SwitchFiber's centralized **SMS v2 Gateway**:

- **Centralized, encrypted credentials:** iTexMo credentials live encrypted in Azure SQL / server configuration and are never shared with caller apps.
- **Reusable service-to-service auth:** Call with a single `X-Sms-Api-Key` (or `Authorization: Bearer <key>`) — no SwitchFiber `dbo.[User]` login required.
- **Flexible message modes:** Send plain text, inline `{{placeholder}}` text with `parameters`, or server-stored `templateCode` templates.
- **Safe testing (`dryRun: true`):** Preview rendered text, encoding (`GSM7` / `UCS2`), character count, and segment count without calling iTexMo or consuming credits.
- **Built-in PH mobile normalization:** Automatically accepts `09...`, `+639...`, `639...`, `9...`, and formatted numbers with spaces or dashes.
- **Safety guardrails & audit trail:** Every send is logged to `dbo.SmsLogs` and `dbo.AuditLogs` with duplicate prevention, per-recipient hourly caps, and daily global caps.

---

## 2. Environments & Base URLs

| Environment | Base URL | Interactive Docs (Scalar) | OpenAPI JSON |
| :--- | :--- | :--- | :--- |
| **Staging** | `https://staging-api.switchfiber.ph/api/v2/sms` | `https://staging-api.switchfiber.ph/scalar/v2` | `https://staging-api.switchfiber.ph/api/v2/openapi/v2.json` |
| **Production** | `https://api.switchfiber.ph/api/v2/sms` | `https://api.switchfiber.ph/scalar/v2` | `https://api.switchfiber.ph/api/v2/openapi/v2.json` |

> **Tip:** Always develop and test against **Staging** first using `"dryRun": true` before sending live carrier SMS.

---

## 3. Authentication & Request Headers

### Service-to-Service / Team App Callers (Recommended)

Send **one** of these API key headers on every `/api/v2/sms/*` request:

| Header | Required | Example | Purpose |
| :--- | :--- | :--- | :--- |
| `X-Sms-Api-Key` | Yes (or `Bearer`) | `<YOUR_SMS_API_KEY>` | Shared SMS Gateway API key (checked in constant time; takes precedence over `Authorization`). |
| `Authorization` | Alternative | `Bearer <YOUR_SMS_API_KEY>` | Standard Bearer alternative when `X-Sms-Api-Key` is not supplied. |
| `Content-Type` | Yes (`POST`) | `application/json` | JSON request body. |
| `X-Client-Name` | Recommended | `billing-service` | Identifies your app in `dbo.SmsLogs` / `dbo.AuditLogs` (`X-Service-Name` also accepted). Audit email becomes `service:<client-name>` when no `X-Actor-Email` is supplied. |
| `X-App-Source` | Optional | `EXTERNAL_API` | Audit source tag. Allowed: `EXTERNAL_API`, `API_V2`, `PUBLIC_WEB`, `MOBILE_TECH_APP`, `SYSTEM_JOB`, `ADMIN_PORTAL`. Defaults to `EXTERNAL_API` for API-key service calls. |
| `X-Actor-Email` | Optional (service) / **Required (Admin)** | `ops@example.com` | Optional attribution for API-key service callers; **required active SwitchFiber user** for Admin Portal calls (`X-App-Source: ADMIN_PORTAL` or `Origin` containing `admin`). |

> **Security Warning:** Never place `<YOUR_SMS_API_KEY>` in frontend JavaScript (`VITE_*`, React/Vue client bundles, or public HTML) or mobile APK/IPA binaries. Always call `/api/v2/sms/send` from a server-side backend, cron worker, or protected proxy.

---

## 4. Primary Endpoint: `POST /api/v2/sms/send`

Send an SMS message to 1–10 Philippine mobile numbers using plain text, inline `{{placeholders}}`, or a stored template code.

### 4.1 Request Parameters

| Field | Type | Required | Constraints / Default | Description |
| :--- | :--- | :--- | :--- | :--- |
| `recipientNumber` | `string` | One of `recipientNumber` / `recipients` | Valid PH mobile | Single recipient mobile number. Combined and deduplicated with `recipients`. |
| `recipients` | `string[]` | One of `recipientNumber` / `recipients` | Max **10** unique numbers per request | Array of PH mobile numbers. |
| `message` | `string` | Required unless `templateCode` is set | Default max `640` chars (absolute max `1600` including server prefix) | Plain SMS text or inline text containing `{{placeholder}}` tokens. |
| `templateCode` | `string` | Required unless `message` is set | Max `64` chars (case-insensitive lookup) | Stored template code from `dbo.SmsTemplates` (e.g., `SO_DISPATCHED`). Used to render text when `message` is omitted/blank; otherwise stored as metadata in `dbo.SmsLogs`. |
| `parameters` | `object` | Optional | Max **50** keys; key regex `^[A-Za-z0-9_]{1,64}$`; values: string, number, boolean, or `null` (max `500` chars each) | Key-value map replacing `{{key}}` placeholders case-insensitively. Nested objects/arrays are rejected with `400`. |
| `entityType` | `string` | Optional | `GENERAL` (default), `SERVICE_ORDER`, `SUBSCRIBER` | Categorizes the message in `dbo.SmsLogs`. |
| `entityId` | `string` | Optional | Max `64` chars | Linked record ID (e.g., Service Order ID). Auto-populates `{{serviceOrderId}}` when `entityType` is `SERVICE_ORDER`. |
| `accountNumber` | `string` | Optional | Max `64` chars | Subscriber account number. Auto-populates `{{accountNumber}}`. |
| `recipientName` | `string` | Optional | Max `200` chars | Recipient display name. Auto-populates `{{fullName}}`. |
| `allowDuplicate` | `boolean` | Optional | Default `false` | Set `true` to bypass the duplicate message cooldown window (default `300s`). |
| `dryRun` | `boolean` | Optional | Default `false` | Set `true` to validate, render, analyze segments, and log `DRY_RUN` without calling iTexMo or consuming credits. |

### 4.2 Accepted Philippine Mobile Formats

All accepted inputs are normalized automatically to 11-digit `09XXXXXXXXX`:

| Input Example | Normalized Result | Valid? |
| :--- | :--- | :--- |
| `09171234567` | `09171234567` | Yes |
| `+639171234567` | `09171234567` | Yes |
| `639171234567` | `09171234567` | Yes |
| `9171234567` | `09171234567` | Yes |
| `0917-123-4567` / `+63 917 123 4567` | `09171234567` | Yes |
| `08171234567` / `12345` | — | No (`400`) |

### 4.3 Placeholder Resolution Rules

When rendering a stored template (`templateCode` with no `message`) **or** inline parameterized text (`message` with non-empty `parameters`):

1. **Built-in fallback values** are populated first:
   - `{{hotline}}` → `09154077565 / 09154077555`
   - `{{fullName}}` → `recipientName` (if provided)
   - `{{accountNumber}}` → `accountNumber` (if provided)
   - `{{serviceOrderId}}` → `entityId` (if `entityType` is `SERVICE_ORDER` and `entityId` is provided)
2. **Explicit `parameters`** override any fallback value (case-insensitive key match, e.g., `Name` matches `{{name}}`).
3. **Missing placeholders fail fast** with `400 Bad Request` listing the exact missing keys — messages are never sent with raw `{{token}}` text.
4. **Intentional empty value:** Passing `""` or `null` for a key counts as supplied and replaces the placeholder with empty text.
5. **Spacing:** Stored templates collapse extra inline spaces per line while preserving line breaks; inline `message` mode preserves your exact inline spacing.

---

## 5. JSON Request Patterns & Response Format

### Pattern A — Direct Plain Text

```json
{
  "recipientNumber": "09171234567",
  "message": "Your SwitchFiber OTP is 482910. Valid for 5 minutes. Do not share this code.",
  "entityType": "GENERAL"
}
```

### Pattern B — Inline Message with `{{parameters}}`

```json
{
  "recipientNumber": "+639171234567",
  "recipientName": "Juan Dela Cruz",
  "accountNumber": "SF-2026-00123",
  "message": "Hi {{fullName}}, your OTP for Acct {{accountNumber}} is {{otp}}. Expires in {{minutes}} min.",
  "parameters": {
    "otp": "482910",
    "minutes": 5
  },
  "entityType": "SUBSCRIBER"
}
```

### Pattern C — Server-Stored `templateCode` + `parameters`

```json
{
  "recipientNumber": "09171234567",
  "recipientName": "Juan Dela Cruz",
  "accountNumber": "SF-2026-00123",
  "entityType": "SERVICE_ORDER",
  "entityId": "1042",
  "templateCode": "SO_DISPATCHED",
  "parameters": {
    "visitBy": "Team Alpha",
    "barangay": "San Isidro"
  }
}
```

### Pattern D — Multi-Recipient Safe Test (`dryRun: true`)

```json
{
  "recipients": ["09171234567", "+639181234567"],
  "message": "SwitchFiber Advisory: Scheduled maintenance on {{date}} from {{window}}.",
  "parameters": {
    "date": "Dec 28, 2026",
    "window": "1:00 AM - 3:00 AM"
  },
  "entityType": "GENERAL",
  "dryRun": true
}
```

### Sample `200 OK` Response

Response header: `X-Sms-Notification: sent` (or `dry-run`, `partial`, `failed`)

```json
{
  "attemptedCount": 2,
  "sentCount": 2,
  "failedCount": 0,
  "dryRun": true,
  "provider": "Itexmo",
  "senderName": "",
  "results": [
    {
      "logId": 1084,
      "recipientNumber": "09171234567",
      "effectiveRecipient": "09171234567",
      "sent": true,
      "dryRun": true,
      "status": "DRY_RUN",
      "provider": "Itexmo",
      "providerMessageId": "dryrun-7d9a3e20b1f84f7b8e11026b4a1c3f90",
      "segmentCount": 1,
      "error": null,
      "warning": "Dry-run requested by caller (dryRun=true): message logged without calling an external carrier."
    },
    {
      "logId": 1085,
      "recipientNumber": "09181234567",
      "effectiveRecipient": "09181234567",
      "sent": true,
      "dryRun": true,
      "status": "DRY_RUN",
      "provider": "Itexmo",
      "providerMessageId": "dryrun-913ef6010ca34d559a6e08c0fd3210b2",
      "segmentCount": 1,
      "error": null,
      "warning": "Dry-run requested by caller (dryRun=true): message logged without calling an external carrier."
    }
  ],
  "renderedMessage": "SwitchFiber Advisory: Scheduled maintenance on Dec 28, 2026 from 1:00 AM - 3:00 AM.",
  "encoding": "GSM7",
  "characterCount": 82,
  "segmentCount": 1
}
```

> **Note:** Check `sentCount`, `failedCount`, and each item's `sent` / `error` inside `results[]`. Even when HTTP status is `200`, individual carrier rejections appear per recipient with `status: "FAILED"` and an `error` message.

---

## 6. Built-In Server Template Codes (`dbo.SmsTemplates`)

Use `GET /api/v2/sms/templates` for the live list. Default seeded templates:

| Code | Scope | Placeholders Required (auto-filled marked `*`) |
| :--- | :--- | :--- |
| `SO_RECEIVED` | `SERVICE_ORDER` | `fullName`*, `serviceOrderId`*, `accountNumber`*, `concern` |
| `SO_SCHEDULED` | `SERVICE_ORDER` | `fullName`*, `serviceOrderId`*, `accountNumber`* |
| `SO_DISPATCHED` | `SERVICE_ORDER` | `fullName`*, `visitBy`, `serviceOrderId`*, `barangay` |
| `SO_IN_PROGRESS` | `SERVICE_ORDER` | `fullName`*, `serviceOrderId`*, `accountNumber`*, `concern` |
| `SO_RESCHEDULED` | `SERVICE_ORDER` | `fullName`*, `serviceOrderId`*, `accountNumber`*, `visitRemarks` |
| `SO_UNABLE_TO_REACH` | `SERVICE_ORDER` | `fullName`*, `serviceOrderId`*, `accountNumber`*, `visitRemarks` |
| `SO_COMPLETED` | `SERVICE_ORDER` | `fullName`*, `serviceOrderId`*, `accountNumber`* |
| `SUB_BILLING_REMINDER` | `SUBSCRIBER` | `fullName`*, `accountNumber`*, `plan`, `accountBalance` |
| `SUB_DISCONNECTION_WARNING` | `SUBSCRIBER` | `fullName`*, `accountNumber`*, `accountBalance` |
| `SUB_RECONNECTED` | `SUBSCRIBER` | `fullName`*, `accountNumber`*, `plan` |
| `SUB_OUTAGE_ADVISORY` | `SUBSCRIBER` | `fullName`*, `barangay`, `city`, `accountNumber`* |

---

## 7. Companion Endpoints

All companion endpoints accept the same `X-Sms-Api-Key` / `Authorization: Bearer <key>` authentication headers.

| Method & Route | Query Parameters | Description |
| :--- | :--- | :--- |
| `GET /api/v2/sms/status` | — | Active provider (`Itexmo` / `DryRun` / etc.), `enabled`, `dryRun`, limits, `sentTodayCount`, `balanceSupported`. |
| `GET /api/v2/sms/balance` | — | Cached iTexMo account credit balance (`creditBalance`, `accountStatus`, `cachedAtUtc`). |
| `GET /api/v2/sms/templates` | `scope`, `includeInactive`, `search` | Lists active templates (`SERVICE_ORDER`, `SUBSCRIBER`, `GENERAL`). |
| `GET /api/v2/sms/logs` | `entityType`, `entityId`, `accountNumber`, `recipientNumber`, `status`, `provider`, `fromDate`, `toDate`, `pageNumber`, `pageSize`, `search`, `sortBy`, `sortDir` | Paged outbound SMS delivery/audit log history (`items[]`, `totalCount`, etc.). |

---

## 8. Copy-Paste Code Snippets

### 8.1 cURL

```bash
curl -X POST "https://staging-api.switchfiber.ph/api/v2/sms/send" \
  -H "Content-Type: application/json" \
  -H "X-Sms-Api-Key: <YOUR_SMS_API_KEY>" \
  -H "X-Client-Name: my-team-service" \
  -d '{
    "recipientNumber": "09171234567",
    "message": "Hi {{name}}, your verification code is {{code}}.",
    "parameters": {
      "name": "Juan",
      "code": "482910"
    },
    "entityType": "GENERAL",
    "dryRun": true
  }'
```

### 8.2 PowerShell 5.1 (`Invoke-RestMethod`)

```powershell
$headers = @{
    "X-Sms-Api-Key" = "<YOUR_SMS_API_KEY>"
    "X-Client-Name" = "ops-script"
}

$body = @{
    recipientNumber = "09171234567"
    message         = "Hi {{name}}, your billing reminder for Acct {{acct}} is PHP {{amount}}."
    parameters      = @{
        name   = "Juan"
        acct   = "SF-2026-00123"
        amount = "1,500.00"
    }
    entityType      = "SUBSCRIBER"
    accountNumber   = "SF-2026-00123"
    dryRun          = $true
} | ConvertTo-Json -Depth 5

$response = Invoke-RestMethod `
    -Uri "https://staging-api.switchfiber.ph/api/v2/sms/send" `
    -Method Post `
    -Headers $headers `
    -ContentType "application/json" `
    -Body $body

$response | ConvertTo-Json -Depth 5
```

### 8.3 Node.js / JavaScript (`fetch` Reusable Helper)

```javascript
export async function sendSwitchFiberSms({
  baseUrl = 'https://staging-api.switchfiber.ph/api/v2/sms',
  apiKey = process.env.SMS_API_KEY,
  clientName = 'team-backend',
  recipientNumber,
  recipients,
  message,
  templateCode,
  parameters,
  entityType = 'GENERAL',
  entityId,
  accountNumber,
  recipientName,
  allowDuplicate = false,
  dryRun = false
}) {
  if (!apiKey) throw new Error('Missing SMS_API_KEY environment variable.')

  const res = await fetch(`${baseUrl.replace(/\/$/, '')}/send`, {
    method: 'POST',
    headers: {
      'Content-Type': 'application/json',
      'X-Sms-Api-Key': apiKey,
      'X-Client-Name': clientName
    },
    body: JSON.stringify({
      recipientNumber,
      recipients,
      message,
      templateCode,
      parameters,
      entityType,
      entityId,
      accountNumber,
      recipientName,
      allowDuplicate,
      dryRun
    })
  })

  const data = await res.json().catch(() => null)
  if (!res.ok) {
    throw new Error(`SMS API HTTP ${res.status}: ${JSON.stringify(data)}`)
  }
  return data
}
```

### 8.4 C# / .NET (`HttpClient`)

```csharp
using System.Net.Http.Json;

public sealed class SwitchFiberSmsClient(HttpClient httpClient, string apiKey, string clientName)
{
    public async Task<string> SendAsync(object payload, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "send")
        {
            Content = JsonContent.Create(payload)
        };
        req.Headers.Add("X-Sms-Api-Key", apiKey);
        req.Headers.Add("X-Client-Name", clientName);

        using var resp = await httpClient.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"SMS API HTTP {(int)resp.StatusCode}: {body}");
        }

        return body;
    }
}

// Usage:
// http.BaseAddress = new Uri("https://staging-api.switchfiber.ph/api/v2/sms/");
// var client = new SwitchFiberSmsClient(http, Environment.GetEnvironmentVariable("SMS_API_KEY")!, "billing-api");
// await client.SendAsync(new { recipientNumber = "09171234567", templateCode = "SO_SCHEDULED",
//     entityType = "SERVICE_ORDER", entityId = "1042", accountNumber = "SF-2026-00123",
//     recipientName = "Juan Dela Cruz", dryRun = true });
```

### 8.5 Python (`requests`)

```python
import os
import requests

def send_switchfiber_sms(
    recipient_number=None,
    recipients=None,
    message=None,
    template_code=None,
    parameters=None,
    entity_type="GENERAL",
    dry_run=False,
    base_url="https://staging-api.switchfiber.ph/api/v2/sms",
    client_name="python-worker",
):
    payload = {
        "entityType": entity_type,
        "dryRun": dry_run,
    }
    if recipient_number:
        payload["recipientNumber"] = recipient_number
    if recipients:
        payload["recipients"] = recipients
    if message:
        payload["message"] = message
    if template_code:
        payload["templateCode"] = template_code
    if parameters:
        payload["parameters"] = parameters

    resp = requests.post(
        f"{base_url.rstrip('/')}/send",
        headers={
            "Content-Type": "application/json",
            "X-Sms-Api-Key": os.environ["SMS_API_KEY"],
            "X-Client-Name": client_name,
        },
        json=payload,
        timeout=30,
    )
    resp.raise_for_status()
    return resp.json()
```

---

## 9. GSM-7 vs UCS-2 Encoding & Credit Tips

Carriers bill **per SMS segment** (check `encoding`, `characterCount`, and `segmentCount` in the API response):

| Encoding | Single SMS Limit | Multi-Part Segment Size | Triggered By |
| :--- | :--- | :--- | :--- |
| **GSM-7** | 160 septets | 153 septets / segment | Standard ASCII letters/digits/basic punctuation. Extension chars `^{}\[~]\|€` count as **2 septets** each. |
| **UCS-2** | 70 chars | 67 chars / segment | **Any single** non-GSM-7 char such as `₱`, curly quotes `“ ” ‘ ’`, em-dash `—`, ellipsis `…`, or emojis. |

**Best practices to save SMS credits:**
- Write `PHP 1,500.00` instead of `₱1,500.00`.
- Use straight quotes `'` / `"` and ASCII hyphen `-` instead of curly quotes or em-dashes.
- Avoid emojis in automated alerts.
- Test messages with `"dryRun": true` first to verify `"encoding": "GSM7"` and `"segmentCount": 1`.

---

## 10. Guardrails, HTTP Status Codes & iTexMo Error Codes

### 10.1 Default Safety Guardrails (Live Sends Only)

| Guardrail | Default | Notes |
| :--- | :--- | :--- |
| Max recipients per call | `10` | Combined unique count of `recipientNumber` + `recipients`. |
| Max message length | `640` chars | Configurable up to `1600` (prefix included). |
| Duplicate cooldown | `300` sec (5 min) | Blocks identical recipient + message body unless `allowDuplicate: true`. |
| Per-recipient hourly limit | `5` SMS / hour | Counts `QUEUED`, `SENT`, `DELIVERED`. |
| Daily global limit | `500` SMS / day | Counts Manila calendar day (`UTC+8`). |

*(Guardrails are bypassed when `dryRun: true` or server Dry-Run mode is active.)*

### 10.2 HTTP Status Codes

| Status | Meaning | Common Cause & Fix |
| :--- | :--- | :--- |
| `200 OK` | Request processed | Check `sentCount`, `failedCount`, and `results[].status` / `error`. |
| `400 Bad Request` | Validation error | Missing `message` and `templateCode`, invalid PH mobile, >10 recipients, unknown/inactive `templateCode`, missing `{{placeholder}}`, invalid `parameters` type/key, or message too long. |
| `401 Unauthorized` | Invalid/missing API key | Supply valid `X-Sms-Api-Key` or `Authorization: Bearer <key>`. |
| `403 Forbidden` | Active Admin user required | Sent `X-App-Source: ADMIN_PORTAL` (or `Origin` containing `admin`) without active `X-Actor-Email`/`X-Actor-Id`, or server `InternalApiKey` is not configured. |
| `409 Conflict` | Duplicate SMS blocked | Same recipient & body sent within cooldown window. Pass `"allowDuplicate": true` only if intentional. |
| `429 Too Many Requests` | Rate limit reached | Per-recipient hourly cap or daily global cap exceeded. Retry later or ask admin to adjust limits. |
| `503 Service Unavailable` | Schema not initialized | `dbo.SmsTemplates` / `dbo.SmsLogs` missing; apply `Sql/008_sms_messaging.sql`. |

### 10.3 iTexMo Carrier Error Codes

| Code | Meaning | Code | Meaning |
| :--- | :--- | :--- | :--- |
| `1` | Invalid mobile number format | `8` | iTexMo server error |
| `2` | Number prefix is not supported | `9` | Invalid function parameters |
| `3` | Invalid ApiCode | `10` | Recipient blocked due to flooding |
| `4` | Maximum messages per day reached | `11` | Recipient temporarily blocked (hard sending) |
| `5` | Maximum allowed characters reached | `12` | Invalid request for this ApiCode |
| `6` | iTexMo system offline | `13` | Invalid or unregistered custom Sender ID |
| `7` | Expired ApiCode | | |

---

## 11. SwitchFiber Admin Setup & Go-Live Checklist

Before issuing `<YOUR_SMS_API_KEY>` to calling teams:

1. **Admin Settings → Communications → SMS** (Staging first, then Production):
   - Select provider **iTexMo**, enter Account Email, Password, and API Code (leave Sender ID blank unless approved by iTexMo).
   - Enable SMS Service (`Enabled = true`).
   - Run **Test Connection** to confirm iTexMo credentials & credit balance.
2. **Set Internal Proxy API Key (`Sms.InternalApiKey`):**
   - Generate a strong random secret (e.g., 32+ chars) and save it in **Internal Proxy API Key** in Admin Settings.
   - **Important:** Before saving, also configure the **exact same value** as the `SMS_INTERNAL_API_KEY` App Service environment variable on `switchfiber-admin-staging` (for Staging) / `switchfiber-admin` (for Production) so the Admin Portal proxy continues authenticating seamlessly.
3. **Verify Dry-Run & Live Send:**
   - Call `POST /api/v2/sms/send` with `"dryRun": true` and confirm `200 OK` + `"encoding": "GSM7"`.
   - Disable global Dry-Run only when ready for live carrier delivery, then test one real message to an internal number.
4. **Share `<YOUR_SMS_API_KEY>` securely** (e.g., password manager / Key Vault / secret share — never in plain chat or Git repos).
