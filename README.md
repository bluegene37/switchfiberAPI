# SwitchReadApi

Isolated, read-only **.NET 10 Minimal API + Dapper** companion service optimizing SwitchFiber's slowest SQL `GET` endpoints (`Payments`, `Invoice`/`Invoices`, `ServiceOrders`, `Discounts`, `BillingDetails`, `JobOrders`, `Applications`).

## Architecture & Guarantees
- **Read-only isolation:** Connects with `ApplicationIntent=ReadOnly` and runs pure parameterized `SELECT` queries via Dapper. Never mutates existing tables or interferes with `C:\inetpub\wwwroot\SwitchService`.
- **Single-round-trip pagination:** Requests with `?page=`, `?pageNumber=`, `?pageSize=`, or `/paged` execute `COUNT(*)` + `OFFSET ... FETCH` in one `QueryMultipleAsync` round-trip.
- **Drop-in compatibility:** Unpaginated `GET /api/{Resource}` preserves the exact response shapes and JSON property casing of `App.Api.dll` (including `{ "billingDetails": [...] }` on unpaginated `GET /api/BillingDetails`).
- **Output Caching + Compression + Watermark Snapshots:**
  - `/api/v2/*` and paged routes use ASP.NET Core `OutputCache` (15s TTL, bypass with `?fresh=true` or `Cache-Control: no-cache`) and Brotli/Gzip compression.
  - Unpaginated v1 collection routes (`/api/Payments`, `/api/Invoice`, `/api/ServiceOrders`, `/api/Discounts`, `/api/BillingDetails`, `/api/JobOrders`, `/api/Applications`) use `WatermarkSnapshotCache`: pre-compressed gzip JSON validated on every request against a fast SQL watermark (`COUNT`, `MAX(Id)`, `MAX(ModifiedDate)`/totals), so any write immediately invalidates the snapshot while repeat reads stay fast (`X-Cache-Status: WATERMARK-HIT`).
- **IIS v1 Read Acceleration & Instant Rollback:**
  - Server-level `globalRules` (`SwitchApiV1_Staging_ReadAccel`, `SwitchApiV1_Prod_ReadAccel`) route ONLY `GET`/`HEAD` requests for those 7 exact v1 collection URLs to `SwitchReadApi`. All writes (`POST`/`PUT`/`PATCH`/`DELETE`), `OPTIONS` CORS preflights, sub-routes, and other endpoints remain on `App.Api.dll`.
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
| **ServiceOrders** | `GET /api/v2/ServiceOrders`, `/paged`, `/{id}` | `GET /api/ServiceOrders`, `/paged`, `/{id}` | `accountNumber`, `supportStatus`, `visitStatus`, `assignedEmail`, `fromDate`, `toDate`, `search` |
| **Discounts** | `GET /api/v2/Discounts`, `/paged`, `/{id}` | `GET /api/Discounts`, `/paged`, `/{id}` | `accountNo`, `discountStatus`, `fromDate`, `toDate`, `search` |
| **BillingDetails** | `GET /api/v2/BillingDetails`, `/paged`, `/{id}` | `GET /api/BillingDetails`, `/paged`, `/{id}` | `accountNo`, `status`, `billingStatus`, `username`, `barangay`, `plan`, `search` |
| **JobOrders** | `GET /api/v2/JobOrders`, `/paged`, `/{id}`, `/status/{status}`, `/status-assigned`, `/status-date`, `/applicationid/{applicationId}` | `GET /api/JobOrders`, `/paged`, `/{id}`, `/status/{status}`, `/status-assigned`, `/status-date`, `/applicationid/{applicationId}` | `accountNo`, `applicationId`, `status`, `onsiteStatus`, `assignedEmail`, `fromDate`, `toDate`, `dateFrom`, `dateTo`, `createdBy`, `search` |
| **Applications** | `GET /api/v2/Applications`, `/paged`, `/filter`, `/{id}` | `GET /api/Applications`, `/paged`, `/filter`, `/{id}` | `status`, `fromDate`, `toDate`, `barangay`, `city`, `search` |

Common query parameters on list endpoints:
- `page` or `pageNumber` (min `1`), `pageSize` (`1`–`500`, default `50`)
- `sortBy` (allowlisted camelCase field name), `sortDir` (`asc` / `desc`)
- `search` (case-insensitive substring match on key columns)
- `fresh=true` (bypass OutputCache for immediate DB read)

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
