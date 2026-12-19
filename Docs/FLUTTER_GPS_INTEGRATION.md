# Flutter Technician GPS Tracking Integration Guide

> Target API: **SwitchReadApi v2** (`https://api.switchfiber.ph/api/v2/gps/*` in Prod, `https://staging-api.switchfiber.ph/api/v2/gps/*` in Staging).
> **Critical Rule:** Do **not** route GPS breadcrumbs through PowerSync (`ps_crud`). GPS uses a lightweight local SQLite queue (`gps_queue`) flushed directly to API v2 via **Tracelet (`^3.8.10`)** in foreground, background, headless (app-closed), reboot-surviving, and circular-geofence modes.

---

## 1. Headers & Authentication

Send these headers on every mobile GPS request:

```http
Authorization: Bearer <RS256 gateway token>
X-App-Source: MOBILE_TECH_APP
X-Actor-Email: tech@switchfiber.ph
X-Actor-Id: 42
```

- `SwitchReadApi` validates `Authorization: Bearer <token>` on `GET /api/v2/gps/config` and `POST /api/v2/gps/pings/batch` **before** OutputCache middleware runs.
- Tokens are verified against the local PowerSync Gateway JWKS endpoint (`http://127.0.0.1:8081/.well-known/jwks.json` in Prod, `:8083` in Staging) with fallback to `public.pem`, accepting audiences `"switch-api"` and `"powersync"`.
- Expired, invalid, malformed, or missing mobile Bearer tokens return **`401 Unauthorized`** with `WWW-Authenticate: Bearer error="invalid_token"`, allowing the Flutter Dio interceptor to refresh (`POST /api/Auth/refresh`) and retry once in both foreground and headless isolates.
- If the verification keys themselves are temporarily unavailable (neither JWKS nor PEM readable), the server returns **`503 Service Unavailable`** (never `401`) so mobile preserves tokens and queued rows.
- Valid tokens belonging to inactive users or mismatched `X-Actor-Id` headers return **`403 Forbidden`**.
- Admin portal reads (`GET /api/v2/gps/config` without `X-App-Source: MOBILE_TECH_APP` and without `Authorization`) continue to succeed (`200 OK`); `PUT /api/v2/gps/config` requires `X-Settings-Token`.

---

## 2. Fetch Tracking Policy on Login / App Resume / Background Flush

```http
GET /api/v2/gps/config
```

Response (`200 OK`, ISO-8601 UTC timestamps ending in `Z`):
```json
{
  "schemaReady": true,
  "trackingEnabled": true,
  "shiftOnly": true,
  "movingIntervalSeconds": 20,
  "minDistanceMeters": 35,
  "stationaryHeartbeatSeconds": 240,
  "maxAccuracyMeters": 100,
  "rawRetentionDays": 60,
  "liveStaleMinutes": 5,
  "maxBatchSize": 250,
  "updatedBy": "admin@example.com",
  "updatedAtUtc": "2026-12-19T04:00:00Z"
}
```

- If `trackingEnabled == false`, pause GPS collection.
- If `shiftOnly == true`, only record while the technician is on-duty / has an active shift or running Work Clock.

---

## 3. Adaptive Capture Strategy (Tracelet v3.8.10)

1. **OS Foreground Service (Android) / Always-When-In-Use Indicator (iOS):** Display a persistent `"SwitchFiber Field Tracking Active"` notification while on duty.
2. **Noise Gate:** Discard GPS fixes with `accuracyMeters > config.maxAccuracyMeters` or `(0, 0)` coordinates.
3. **Moving Filter:** While moving (`speedKmh >= 3` or distance from last recorded ping `>= config.minDistanceMeters`), enqueue a ping at most every `config.movingIntervalSeconds` (20s) or on heading change `> 25°`.
4. **Stationary Heartbeat:** When stationary, **do not** record duplicate breadcrumbs in `TechGpsPings`. Instead, every `config.stationaryHeartbeatSeconds` (240s), call `POST /api/v2/gps/pings/batch` with `"heartbeatOnly": true` and 1 latest ping to refresh battery/online/mock/charging status.
5. **Event Pins:** Force an immediate ping whenever the tech clocks in/out (`/api/v2/WorkClocks/start|stop`) or changes JO/SO onsite status.
6. **Mock GPS Flagging:** Keep `rejectMockLocations: false` and submit `isMocked: true` so the backend persists the flag in both `TechGpsPings` and `TechLiveLocation` for dispatch audit.

---

## 4. Separate Local SQLite Buffer (`gps_queue`)

Keep this table in a separate local SQLite DB (not inside PowerSync):

```sql
CREATE TABLE IF NOT EXISTS gps_queue (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  account_scope TEXT NOT NULL,
  recorded_at_utc TEXT NOT NULL,
  latitude REAL NOT NULL,
  longitude REAL NOT NULL,
  accuracy_meters INTEGER,
  speed_kmh REAL,
  heading_deg INTEGER,
  battery_pct INTEGER,
  is_moving INTEGER NOT NULL DEFAULT 0,
  is_mocked INTEGER NOT NULL DEFAULT 0,
  is_charging INTEGER NOT NULL DEFAULT 0,
  activity_state TEXT NOT NULL DEFAULT 'IDLE',
  team_id INTEGER,
  work_clock_session_id INTEGER,
  entity_type TEXT,
  entity_id INTEGER,
  created_at_utc TEXT NOT NULL,
  UNIQUE(account_scope, recorded_at_utc)
);
```

- Flush up to `config.maxBatchSize` (max `250`) rows every 20 seconds when online (or immediately when queued rows reach 25), up to 20 rapid rounds (5,000 pings) on signal recovery.
- Delete local rows only after HTTP `200 OK` (or permanent `400` poison-batch rejection) from `/api/v2/gps/pings/batch`.

---

## 5. Batch Upload Endpoint

```http
POST /api/v2/gps/pings/batch
Content-Type: application/json
Authorization: Bearer <RS256 gateway token>
X-App-Source: MOBILE_TECH_APP
X-Actor-Email: tech@switchfiber.ph
X-Actor-Id: 42
```

Request body (optional fields may be omitted when null/unavailable, e.g. during headless wakes):
```json
{
  "heartbeatOnly": false,
  "pings": [
    {
      "recordedAtUtc": "2026-12-19T13:00:00.000Z",
      "latitude": 14.469586,
      "longitude": 121.195615,
      "accuracyMeters": 12,
      "speedKmh": 18.0,
      "headingDeg": 90,
      "batteryPct": 72,
      "isMoving": true,
      "isMocked": false,
      "isCharging": false,
      "isOfflineBackfill": false,
      "activityState": "MOVING",
      "teamId": 4,
      "workClockSessionId": 99,
      "entityType": "JOB_ORDER",
      "entityId": 888
    }
  ]
}
```

Response (`200 OK`):
```json
{
  "accepted": 1,
  "skippedDuplicates": 0,
  "rejected": 0,
  "liveUpdated": true,
  "serverTimeUtc": "2026-12-19T13:00:05Z",
  "recommendedIntervalSeconds": 20,
  "rejectionReasons": []
}
```

### Server Guarantees
- **Partial-invalid resilience (no needless `400`):** HTTP `400` is reserved for malformed root JSON, missing/empty `pings`, or `pings.length > 250`. Individual bad pings (out-of-bounds coordinates, accuracy over threshold, float/out-of-range sensor values, `-1` Android battery/speed sentinels, invalid timestamps) never abort valid sibling pings — they are counted in `rejected` + `rejectionReasons` with HTTP `200 OK`.
- **Idempotent deduplication:** Per-user transaction app lock (`sp_getapplock`) + `WHERE NOT EXISTS` + `UX_TechGpsPings_User_Recorded (IGNORE_DUP_KEY = ON)` + `MERGE WITH (HOLDLOCK)` safely absorb overlapping foreground/WorkManager/headless flushes without 500s.
- **Out-of-order offline backfill protection:** Older pings (`isOfflineBackfill: true` or age `>= 3 min`) are persisted in `TechGpsPings` without regressing `TechLiveLocation` (`liveUpdated: false` when older) and without stamping the technician's current active Work Clock or entity onto historical breadcrumbs.
- **Headless optional fields:** Omitted `batteryPct` and `teamId` preserve previously known values on `TechLiveLocation` via `COALESCE`.
- **Admin kill-switch:** When `trackingEnabled == false`, returns `200 OK` with `accepted: 0`, `rejected: pings.length`, `liveUpdated: false`, and `"GPS tracking is currently disabled by administrator."` in `rejectionReasons`.
- **UTC ISO-8601 timestamps:** All `*Utc` timestamps across `/config`, `/live`, `/routes/{userId}`, `/summary`, and `/pings/batch` serialize with UTC `Z`.
