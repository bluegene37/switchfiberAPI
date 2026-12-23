# SwitchReadApi

Isolated, read-only **.NET 10 Minimal API + Dapper** companion service optimizing SwitchFiber's slowest SQL `GET` endpoints (`Payments`, `Invoice`/`Invoices`, `ServiceOrders`, `Discounts`, `BillingDetails`, `RadiusUser`, `JobOrders`, `Applications`).

## Architecture & Guarantees
- **Read-only isolation:** Connects with `ApplicationIntent=ReadOnly` and runs pure parameterized `SELECT` queries via Dapper. Never mutates existing tables or interferes with `C:\inetpub\wwwroot\SwitchService`.
- **Single-round-trip pagination:** Requests with `?page=`, `?pageNumber=`, `?pageSize=`, or `/paged` execute `COUNT(*)` + `OFFSET ... FETCH` in one `QueryMultipleAsync` round-trip.
- **Drop-in compatibility:** Unpaginated `GET /api/{Resource}` preserves the exact response shapes and JSON property casing of `App.Api.dll` (including `{ "billingDetails": [...] }` on unpaginated `GET /api/BillingDetails`).
- **Output Caching + Compression + Watermark Snapshots:**
  - `/api/v2/*` and paged routes use ASP.NET Core `OutputCache` (15s TTL, bypass with `?fresh=true` or `Cache-Control: no-cache`) and Brotli/Gzip compression.
  - Unpaginated v1 collection routes (`/api/Payments`, `/api/Invoice`, `/api/ServiceOrders`, `/api/Discounts`, `/api/BillingDetails`, `/api/RadiusUser`, `/api/JobOrders`, `/api/Applications`) use `WatermarkSnapshotCache`: pre-compressed gzip JSON validated on every request against a fast SQL watermark (`COUNT`, `MAX(Id)`, `MAX(ModifiedDate)`/totals), so any write immediately invalidates the snapshot while repeat reads stay fast (`X-Cache-Status: WATERMARK-HIT`).
- **IIS v1 Read Acceleration & Instant Rollback:**
  - Server-level `globalRules` (`SwitchApiV1_Staging_ReadAccel`, `SwitchApiV1_Prod_ReadAccel`) route ONLY `GET`/`HEAD` requests for those 8 exact v1 collection URLs to `SwitchReadApi`. All writes (`POST`/`PUT`/`PATCH`/`DELETE`), `OPTIONS` CORS preflights, sub-routes, and other endpoints remain on `App.Api.dll`.
  - To revert v1 back to `App.Api.dll` at any time without downtime: remove or disable `SwitchApiV1_Staging_ReadAccel` / `SwitchApiV1_Prod_ReadAccel` in IIS URL Rewrite (`applicationHost.config`).

## Live HTTPS Endpoints (`/api/v2/*` — Paged by Default)
Mounted via IIS server-level `globalRules` + ARR proxy on your existing HTTPS domains (no extra DNS or `SwitchService\web.config` edits needed):
- **Production Base URL:** `https://api.switchfiber.ph/api/v2` (`X-Api-Version: v2`)
- **Staging Base URL:** `https://staging-api.switchfiber.ph/api/v2` (`X-Api-Version: v2`)
- **Production Scalar v2 Docs:** `https://api.switchfiber.ph/scalar/v2` / `https://api.switchfiber.ph/api/v2/docs` (or `https://103.249.198.50:8090/scalar/v2`)
- **Staging Scalar v2 Docs:** `https://staging-api.switchfiber.ph/scalar/v2` / `https://staging-api.switchfiber.ph/api/v2/docs` (OpenAPI spec: `/api/v2/openapi/v1.json`)

Every `/api/v2/*` list/filter endpoint returns a paged envelope by default (`pageNumber=1`, `pageSize=50` unless overridden):
```json
{ "items": [], "pageNumber": 1, "pageSize": 50, "totalCount": 0, "totalPages": 0, "hasPreviousPage": false, "hasNextPage": false }
```

## Endpoints
| Resource | v2 Routes (Paged Default) | v1 Drop-In Routes (Loopback / Optional Paging) | Filter Params |
| --- | --- | --- | --- |
| **Health** | `GET /api/v2/health`, `/api/v2/health/db` | `GET /health`, `/health/db` | — |
| **Payments** | `GET /api/v2/Payments`, `/paged`, `/search`, `/{id}` | `GET /api/Payments`, `/paged`, `/search`, `/{id}` | `accountNo`, `status`, `paymentMethod`, `fromDate`, `toDate`, `transactionID`, `fullName`, `contactNumber`, `search` |
| **Invoices** | `GET /api/v2/Invoice`, `/api/v2/Invoices`, `/paged`, `/{id}` | `GET /api/Invoice`, `/api/Invoices`, `/paged`, `/{id}` | `accountNo`, `invoiceNo`, `invoiceStatus`, `fromDate`, `toDate`, `search` |
| **ServiceOrders** | `GET /api/v2/ServiceOrders`, `/paged`, `/{id}`, `/{id}/assignments`, `PUT /api/v2/ServiceOrders/{id}/assignments` | `GET /api/ServiceOrders`, `/paged`, `/{id}` | `accountNumber`, `supportStatus`, `visitStatus`, `assignedEmail`, `assignedTeamId`, `assignedUserId`, `fromDate`, `toDate`, `search` |
| **Discounts** | `GET /api/v2/Discounts`, `/paged`, `/{id}` | `GET /api/Discounts`, `/paged`, `/{id}` | `accountNo`, `discountStatus`, `fromDate`, `toDate`, `search` |
| **BillingDetails** | `GET /api/v2/BillingDetails`, `/paged`, `/summary`, `/{id}` | `GET /api/BillingDetails`, `/paged`, `/{id}` | `accountNo`, `status`, `billingStatus`, `username`, `barangay`, `plan`, `city`, `lcpNap`, `connectionType`, `billingDay`, `fromDate`, `toDate`, `search` |
| **RadiusUser** | `GET /api/v2/RadiusUser`, `/paged`, `/summary`, `/{key}` | `GET /api/RadiusUser`, `/paged`, `/{key}` | `name`, `username`, `accountNo`, `group`, `disabled`, `status`, `billingStatus`, `barangay`, `city`, `plan`, `lcpNap`, `includeSecrets`, `search` |
| **JobOrders** | `GET /api/v2/JobOrders`, `/paged`, `/{id}`, `/status/{status}`, `/status-assigned`, `/status-date`, `/applicationid/{applicationId}`, `/{id}/assignments`, `PUT /api/v2/JobOrders/{id}/assignments` | `GET /api/JobOrders`, `/paged`, `/{id}`, `/status/{status}`, `/status-assigned`, `/status-date`, `/applicationid/{applicationId}` | `accountNo`, `applicationId`, `status`, `onsiteStatus`, `assignedEmail`, `assignedTeamId`, `assignedUserId`, `fromDate`, `toDate`, `dateFrom`, `dateTo`, `createdBy`, `search` |
| **Applications** | `GET /api/v2/Applications`, `/paged`, `/filter`, `/{id}` | `GET /api/Applications`, `/paged`, `/filter`, `/{id}` | `status`, `fromDate`, `toDate`, `barangay`, `city`, `search` |
| **Status** | `GET /api/v2/Status`, `/paged`, `/grouped`, `/types`, `/{idOrCode}`, `POST /api/v2/Status`, `PUT`/`PATCH /api/v2/Status/{idOrCode}` | — (owned by `App.Api.dll`) | `type`, `types`, `code`, `isEnabled`, `color`, `createdBy`, `groupBy` (`type`, `isEnabled`, `color`, `createdBy`), `includeItems`, `groupSortDir`, `search` |
| **AuditLogs** | `GET /api/v2/AuditLogs`, `/summary`, `/entities`, `/health`, `/timeline/{recordKey}`, `/{entity}/{recordId}` | — | `entity`, `entities`, `recordId`, `recordKey`, `action`, `actorEmail`, `source`, `field`, `fromDate`, `toDate`, `groupBy` (`entity`, `action`, `actorEmail`, `source`), `includeItems`, `includeOrigin`, `search` |
| **Teams** | `GET /api/v2/Teams`, `/types`, `/{idOrCode}`, `POST /api/v2/Teams`, `PUT`/`PATCH /api/v2/Teams/{idOrCode}`, `PUT`/`POST /api/v2/Teams/{idOrCode}/members`, `DELETE /api/v2/Teams/{idOrCode}/members/{userId}` | — | `teamType`, `teamTypes`, `isActive`, `includeMembers`, `leaderUserId`, `memberUserId`, `groupBy` (`teamType`, `isActive`, `color`), `includeItems`, `groupSortDir`, `search` |
| **Assignments** | `GET /api/v2/Assignments/options`, `/my-work`, `/workload`, `GET`/`PUT /api/v2/JobOrders/{id}/assignments`, `GET`/`PUT /api/v2/ServiceOrders/{id}/assignments` | — | `userId`, `email`, `teamId`, `entityType`, `onlyOpen`, `teamType`, `includeInactive`, `search` |
| **SMS v2** | `POST /api/v2/sms/send`, `GET /api/v2/sms/status`, `/balance`, `/templates`, `/logs` ([Docs/ITEXMO_SMS_API_INTEGRATION.md](Docs/ITEXMO_SMS_API_INTEGRATION.md)) | — | `scope`, `includeInactive`, `entityType`, `entityId`, `accountNumber`, `recipientNumber`, `status`, `provider`, `fromDate`, `toDate`, `search` |

Common query parameters on list endpoints:
- `page` or `pageNumber` (min `1`), `pageSize` (`1`–`500`, default `50`)
- `sortBy` (allowlisted camelCase field name), `sortDir` (`asc` / `desc`)
- `search` (case-insensitive substring match on key columns)
- `fresh=true` (bypass OutputCache for immediate DB read)
- `/api/v2/Status` also supports `groupBy` (`type`, `isEnabled`, `color`, `createdBy`), `includeItems` (`true`/`false`), `groupSortDir` (`asc`/`desc`), `isEnabled` (`bool`), and `color` (hex, CSS color function, or token)

## Hybrid Zero-Trigger Audit Trail (`dbo.AuditLogs`)
- **Zero write overhead / zero SQL triggers:** `Sql/003_audit_logs_and_cdc.sql` uses Azure SQL Change Data Capture (`@supports_net_changes = 0`) across `Application`, `JobOrder`, `ServiceOrders`, `BILLING_DETAILS`, `Payments`, `Invoices`, `Discounts`, `Status`, and `LCPNapLocation` without adding triggers (keeping EF Core 10 `OUTPUT INSERTED.*` in `App.Api.dll` and existing PowerSync sync unaffected).
- **Low-impact CDC collector (`CdcAuditCollectorService`):** Polls `MAX(__$start_lsn)` every 15s (idle fast-path opens no write connections), processes bounded `TOP (200)` `(LSN, seqval)` batches under `sp_getapplock`, computes compact JSON field diffs in memory, resolves actors via cached `dbo.[User]`, and writes atomically to `dbo.AuditLogs` + `dbo.AuditSyncCheckpoints`.
- **Direct real-time auditing on v2 writes:** `POST`/`PUT`/`PATCH /api/v2/Status` log immediately via `OUTPUT DELETED.*, INSERTED.*` (`CaptureMethod = API_V2`) with CDC dedup.

## Teams & Work Assignments (`dbo.Teams`, `dbo.TeamMembers`, `dbo.WorkAssignments`)
- **Normalized separation (`Sql/004_teams_and_work_assignments.sql`):** Keeps `dbo.[User]` untouched for individual logins while adding reusable `dbo.Teams` (`FIELD_TECH`, `DISPATCH`, `SUPPORT`, `NOC`, etc.), many-to-many `dbo.TeamMembers`, and `dbo.WorkAssignments` (supporting single user, team, or multiple assignees on `JobOrder` & `ServiceOrders`).
- **Backwards-compatible bridge:** Assigning via `PUT /api/v2/JobOrders/{id}/assignments` or `PUT /api/v2/ServiceOrders/{id}/assignments` automatically syncs `AssignedEmail` and nullable `AssignedTeamId` on `dbo.JobOrder` / `dbo.ServiceOrders`, logs an `API_V2` audit diff (deduped against CDC), and powers `?assignedUserId=` / `?assignedTeamId=` filtering and `/api/v2/Assignments/my-work`.

- **Production SQL index & maintenance script (`Sql/005_billing_details_and_radius_indexes.sql`):** Ensures `PK_RadiusUser` clustered key, adds covering indexes for `BILLING_DETAILS` (`/summary`, watermark, filters) and `RadiusUser` (`disabled`, `group`, `name`, `DateModified`), and reorganizes fragmented indexes online.

## Local IIS Deployment
- **Staging:** `C:\inetpub\wwwroot\SwitchReadApiStaging` (`SwitchReadAPIStagingService`, `staging-read-api.switchfiber.ph:80`, loopback `http://127.0.0.1:8092`)
- **Production:** `C:\inetpub\wwwroot\SwitchReadApi` (`SwitchReadAPIService`, `read-api.switchfiber.ph:80`, loopback `http://127.0.0.1:8091`)

Deploy updates via PowerShell:
```powershell
.\publish.ps1 -Environment Staging
.\publish.ps1 -Environment Production
```

### Enabling Public HTTPS (`read-api.switchfiber.ph` / `staging-read-api.switchfiber.ph`)
1. Point DNS `A` records for `read-api.switchfiber.ph` and `staging-read-api.switchfiber.ph` to `103.249.198.50`.
2. Issue SSL certificates (e.g., via ACME / win-acme) and add `https *:443` bindings to `SwitchReadAPIService` and `SwitchReadAPIStagingService`.

## Azure Deployment (Southeast Asia)
This project runs unchanged on **Azure App Service** or **Azure Container Apps** in **Southeast Asia** (co-located with `switchfiber.database.windows.net`):
- Build image with `docker build -t switch-read-api .` (listens on port `8080`).
- Configure environment variables:
  - `ASPNETCORE_ENVIRONMENT=Production`
  - `ConnectionStrings__DefaultConnection=<Azure SQL connection string>`
  - `Cors__AllowedOrigins__0=https://admin.switchfiber.ph` (etc.)
