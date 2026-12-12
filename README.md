# SwitchReadApi

Isolated, read-only **.NET 10 Minimal API + Dapper** companion service optimizing SwitchFiber's slowest SQL `GET` endpoints (`Payments`, `Invoice`/`Invoices`, `ServiceOrders`, `Discounts`, `BillingDetails`, `JobOrders`, `Applications`).

## Architecture & Guarantees
- **Read-only isolation:** Connects with `ApplicationIntent=ReadOnly` and runs pure parameterized `SELECT` queries via Dapper. Never mutates existing tables or interferes with `C:\inetpub\wwwroot\SwitchService`.
- **Single-round-trip pagination:** Requests with `?page=`, `?pageNumber=`, `?pageSize=`, or `/paged` execute `COUNT(*)` + `OFFSET ... FETCH` in one `QueryMultipleAsync` round-trip.
- **Drop-in compatibility:** Unpaginated `GET /api/{Resource}` preserves the exact response shapes and JSON property casing of `App.Api.dll` (including `{ "billingDetails": [...] }` on unpaginated `GET /api/BillingDetails`).
- **Output Caching + Compression:** Uses ASP.NET Core `OutputCache` (30s unpaged / 15s paged / 15s single item; bypass with `?fresh=true` or `Cache-Control: no-cache`) and Brotli/Gzip compression.

## Endpoints
| Resource | Routes | Filter Params |
| --- | --- | --- |
| **Health** | `GET /health`, `GET /health/db` | — |
| **Payments** | `GET /api/Payments`, `/paged`, `/search`, `/{id}` | `accountNo`, `status`, `paymentMethod`, `fromDate`, `toDate`, `transactionID`, `fullName`, `contactNumber`, `search` |
| **Invoices** | `GET /api/Invoice`, `/api/Invoices`, `/paged`, `/{id}` | `accountNo`, `invoiceNo`, `invoiceStatus`, `fromDate`, `toDate`, `search` |
| **ServiceOrders** | `GET /api/ServiceOrders`, `/paged`, `/{id}` | `accountNumber`, `supportStatus`, `visitStatus`, `assignedEmail`, `fromDate`, `toDate`, `search` |
| **Discounts** | `GET /api/Discounts`, `/paged`, `/{id}` | `accountNo`, `discountStatus`, `fromDate`, `toDate`, `search` |
| **BillingDetails** | `GET /api/BillingDetails`, `/paged`, `/{id}` | `accountNo`, `status`, `billingStatus`, `username`, `barangay`, `plan`, `search` |
| **JobOrders** | `GET /api/JobOrders`, `/paged`, `/{id}`, `/status/{status}`, `/status-assigned`, `/status-date`, `/applicationid/{applicationId}` | `accountNo`, `applicationId`, `status`, `onsiteStatus`, `assignedEmail`, `fromDate`, `toDate`, `dateFrom`, `dateTo`, `createdBy`, `search` |
| **Applications** | `GET /api/Applications`, `/paged`, `/filter`, `/{id}` | `status`, `fromDate`, `toDate`, `barangay`, `city`, `search` |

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
