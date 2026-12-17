# Flutter Technician GPS Tracking Integration Guide

> Target API: **SwitchReadApi v2** (`https://api.switchfiber.ph/api/v2/gps/*` in Prod, `https://staging-api.switchfiber.ph/api/v2/gps/*` in Staging).
> **Critical Rule:** Do **not** route GPS breadcrumbs through PowerSync (`ps_crud`). GPS uses a lightweight local SQLite queue (`gps_queue`) flushed directly to API v2.

---

## 1. Fetch Tracking Policy on Login / App Resume

```http
GET /api/v2/gps/config
```

Response:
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
  "maxBatchSize": 250
}
```

- If `trackingEnabled == false`, pause GPS collection.
- If `shiftOnly == true`, only record while the technician is on-duty / has an active shift or running Work Clock.

---

## 2. Adaptive Capture Strategy (Battery & Bandwidth Efficient)

1. **OS Foreground Service (Android) / Always-When-In-Use Indicator (iOS):** Display a persistent `"SwitchFiber Field Tracking Active"` notification while on duty.
2. **Noise Gate:** Discard GPS fixes with `accuracyMeters > config.maxAccuracyMeters` or `(0, 0)` coordinates.
3. **Moving Filter:** While moving (`speedKmh >= 3` or distance from last recorded ping `>= config.minDistanceMeters`), enqueue a ping at most every `config.movingIntervalSeconds` (20s) or on heading change `> 25°`.
4. **Stationary Heartbeat:** When stationary, **do not** record duplicate breadcrumbs in `TechGpsPings`. Instead, every `config.stationaryHeartbeatSeconds` (240s), call `POST /api/v2/gps/pings/batch` with `"heartbeatOnly": true` and 1 latest ping to refresh battery/online status.
5. **Event Pins:** Force an immediate ping whenever the tech clocks in/out (`/api/v2/WorkClocks/start|stop`) or changes JO/SO onsite status.

---

## 3. Separate Local SQLite Buffer (`gps_queue`)

Keep this table in a separate local SQLite DB (not inside PowerSync):

```sql
CREATE TABLE IF NOT EXISTS gps_queue (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  recorded_at_utc TEXT NOT NULL UNIQUE,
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
  work_clock_session_id INTEGER,
  entity_type TEXT,
  entity_id INTEGER,
  created_at_utc TEXT NOT NULL
);
```

- Flush up to `config.maxBatchSize` (250) rows every 15–30 seconds when online (or immediately when queued rows reach 25).
- Delete local rows only after HTTP `200 OK` from `/api/v2/gps/pings/batch`.

---

## 4. Batch Upload Endpoint

```http
POST /api/v2/gps/pings/batch
Content-Type: application/json
X-App-Source: MOBILE_TECH_APP
X-Actor-Email: tech@switchfiber.ph
X-Actor-Id: 42
```

Request body:
```json
{
  "heartbeatOnly": false,
  "pings": [
    {
      "recordedAtUtc": "2026-12-17T03:50:12Z",
      "latitude": 14.465512,
      "longitude": 121.192234,
      "accuracyMeters": 12,
      "speedKmh": 28.4,
      "headingDeg": 145,
      "batteryPct": 82,
      "isMoving": true,
      "isMocked": false,
      "isCharging": false,
      "isOfflineBackfill": false,
      "activityState": "MOVING",
      "workClockSessionId": 108,
      "entityType": "JOB_ORDER",
      "entityId": 5251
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
  "serverTimeUtc": "2026-12-17T03:50:15Z",
  "recommendedIntervalSeconds": 20,
  "rejectionReasons": []
}
```

- Server automatically binds `UserId` from `X-Actor-Email` / `X-Actor-Id`, deduplicates `(UserId, RecordedAtUtc)` at second precision, and updates `dbo.TechLiveLocation` only if `recordedAtUtc` is newer than the current live row.
