# AeroAid Cloud Protocol — v1

The contract between the **AeroAid web app** (and any other client) and the **AeroAid Ground Control Station (GCS)**.
Both sides talk only to Firebase Realtime Database (project `aeroaid-6dce2`), so the phone and the Ground
Station can be on completely different networks. There is no relay server.

The source of truth for enforcement is `database.rules.json` in the web app repository, generated from
`scripts/build-rules.mjs`. If this document and the rules disagree, the rules win.

> **Implementations.** Web side: the AeroAid web app (`AeroAid-Website`, reference GCS simulator
> `simulator/ground-station-sim.mjs`). Ground Station side: `AeroAid/Cloud/*` in the AeroAid Mission Planner fork
> (this repository), see section 13. Keep this file identical in both repositories; section 13 describes the
> Ground Station implementation.

---

## 1. Conventions

| Item | Rule |
|---|---|
| Root | `/aeroaid/v1/stations/{stationId}` |
| Station ID | `^[a-z0-9][a-z0-9-]{2,31}$`. Default `aeroaid-01`. IDs starting with `sim-` are reserved for simulators/tests. The station ID is **not a secret** and grants nothing. |
| Timestamps | UTC Unix epoch **milliseconds** (number). Write `{".sv":"timestamp"}` (server timestamp) wherever the rules require `=== now`. |
| Unavailable values | Omit the field / write `null`. Clients display `--`. Never write placeholder numbers (e.g. `0` voltage) for unknown values. |
| IDs | Request/event IDs: Firebase push IDs, `^[A-Za-z0-9_-]{8,40}$`. |
| Protocol version | `presence.protocolVersion = 1` |

## 2. Paths

```
/aeroaid/v1/stations/{stationId}/
    owner                      string  uid of the Ground Station account (admin-provisioned only)
    presence                   GS → clients
    telemetry                  GS → clients
    mission                    GS → clients
    requests/{requestId}       client creates, GS processes
    events/{eventId}           GS audit log
    clients/{userId}           pairing record per user
    pairingCodes/{code}        GS-issued one-time codes (owner only)
    blockedClients/{userId}    owner only
```

## 3. Roles & authentication

| Role | Identity | Can |
|---|---|---|
| **Ground Station (owner)** | A normal Firebase Auth email/password account whose uid equals `/owner`. | Write presence, telemetry, mission, events, pairingCodes, blockedClients; read & update all requests; revoke clients. |
| **Paired client** | Signed-in user with `clients/{uid}.pairedAt` set, `revoked != true`, not in `blockedClients`. | Read presence/telemetry/mission; create one delivery request at a time; cancel own pre-approval request; read own requests/events. |
| **Signed-in, unpaired** | Any account | Pair using a valid code; read own (empty) client record; nothing else. |
| **Anonymous** | — | Nothing. |

`/owner` can **only** be written with project-admin credentials (Firebase console or
`npm run provision -- --station <id> --owner <uid>`, which uses the logged-in Firebase CLI session).
No service-account key or admin secret is ever shipped to a client or stored in `VITE_` variables.

**The Ground Station must authenticate as its owner account** (Firebase Auth REST
`accounts:signInWithPassword` → ID token, refreshed via `securetoken.googleapis.com`), then use the
RTDB REST/streaming API with `?auth=<idToken>`. It must not use database secrets or service accounts.

## 4. Pairing

1. GS generates an 8-character code from `A–Z 0–9` (simulator avoids `0 O 1 I`) and writes
   `pairingCodes/{CODE} = { createdAt: <server ts>, expiresAt: <ms, recommended now+10 min> }`.
   The code is shown to the operator, who gives it to the user.
2. The user enters station ID + code. The client writes
   `clients/{uid} = { userId: uid, pairingCode: CODE, pairedAt: <server ts>, email?, displayName? }`.
   Rules accept it only if the record does not exist yet, `pairingCodes/{CODE}.expiresAt > now`,
   and the user is not blocked.
3. Codes are multi-use until they expire. GS should delete or let them expire; rotate after use if desired.
4. **Revoke:** GS sets `clients/{uid}/revoked = true` (+ `revokedAt`). Access stops immediately.
   **Block permanently:** GS writes `blockedClients/{uid} = true`.
5. **Disconnect:** the client deletes `clients/{uid}` — allowed only when it has no unfinished request.

| `clients/{uid}` field | Type | Writer |
|---|---|---|
| `userId` | string (= key) | client (create) |
| `pairingCode` | string | client (create) |
| `pairedAt` | number (server ts) | client (create) |
| `email` | string ≤254 | client (create, optional) |
| `displayName` | string ≤80 | client (create, optional) |
| `activeRequestId` | string push ID | client (with request create) / owner |
| `revoked` | boolean | owner |
| `revokedAt` | number | owner |

## 5. Presence

`/presence` — written by the GS only.

| Field | Type | Notes |
|---|---|---|
| `online` | boolean | `true` while the GS app runs. Register `onDisconnect` → `{online:false, droneConnected:false}`. |
| `droneConnected` | boolean | MAVLink heartbeat present. |
| `lastSeen` | number (server ts) | **Heartbeat every ≤ 10 s** (simulator: 5 s). |
| `protocolVersion` | number | `1` |
| `simulated` | boolean | `true` only for simulators. Clients label such data "Simulator". Real GS: omit or `false`. |
| `stationName` | string ≤64 | optional |

Clients treat the station as **offline** if `online != true` or `now − lastSeen > 30 s`.
The rules refuse new delivery requests when `online != true` or `lastSeen < now − 60 s`.

## 6. Telemetry

`/telemetry` — written by the GS only; recommended 1–2 Hz (simulator: 2 Hz). Overwrite the whole node
(`PUT`) so stale fields disappear; send `null` for anything unknown.

| Field | Type | Range / meaning |
|---|---|---|
| `connected` | boolean | Drone link up |
| `flightMode` | string ≤32 | ArduPilot mode name, e.g. `GUIDED`, `AUTO`, `RTL` |
| `voltage` | number | Battery volts, 0–100 |
| `batteryPercent` | number \| null | 0–100, `null` if the vehicle does not report it (TelemetrySnapshot `BatteryPercent = -1` → `null`) |
| `altitude` | number | Metres relative to home |
| `satellites` | number | 0–100 |
| `gpsFix` | number | MAVLink `GPS_FIX_TYPE` 0–8 (0 no GPS, 1 no fix, 2 2D, 3 3D, 4 DGPS, 5 RTK float, 6 RTK fixed) |
| `armed` | boolean | |
| `latitude` / `longitude` | number | WGS-84 degrees. Send `null` (not 0,0) without a fix. |
| `groundSpeed` | number | m/s, ≥ 0 |
| `heading` | number | degrees 0–360 |
| `missionStatus` | string ≤32 | e.g. `IDLE`, `TAKEOFF`, `EN_ROUTE`, `ARRIVED`, `DELIVERING`, `RTL` |
| `updatedAt` | number (server ts) | Clients mark telemetry **stale after 5 s** without an update. |

## 7. Delivery requests

`/requests/{requestId}`

| Field | Type | Set by | Rule |
|---|---|---|---|
| `requestId` | string | client | equals the key |
| `userId` | string | client | equals `auth.uid` |
| `type` | string | client | always `DELIVERY_REQUEST` |
| `latitude` | number | client | −90…90 |
| `longitude` | number | client | −180…180 |
| `accuracy` | number | client | metres, 0…1000 (web app blocks > 500, warns > 50) |
| `status` | string | client on create (`PENDING`), then GS | see §7.1 |
| `createdAt` | number | client | server timestamp (`=== now`) |
| `expiresAt` | number | client | `now < expiresAt ≤ now + 15 min` (web app: +10 min, server-corrected) |
| `updatedAt` | number | both | server timestamp on client writes |
| `message` | string ≤280 | both | Latest human-readable message. Client's optional note on create; GS overwrites with status text. |
| *other fields* | any | **GS only** | e.g. `operatorId`, `rejectReason`. Clients cannot add fields (so no hidden commands). |

**Creation is atomic with the duplicate guard.** A client must write, in one multi-path update at the
station root:

```json
{
  "requests/<id>": { ...request with status "PENDING"... },
  "clients/<uid>/activeRequestId": "<id>"
}
```

The rules accept this only if the user is paired, the station is online, and the previous
`activeRequestId` (if any) points to a **finished** request: status in
`REJECTED | COMPLETED | FAILED | CANCELLED | EXPIRED`, or a pre-approval status whose `expiresAt` has passed.

The web app performs this write via the RTDB **REST API**, not the SDK, so a request is never queued offline
and replayed later.

### 7.1 Status lifecycle

```
PENDING ──► VALIDATING ──► AWAITING_APPROVAL ──► APPROVED ──► IN_PROGRESS ──► ARRIVED ──► COMPLETED
   │             │                │                  │              │             │
   │             ├──► REJECTED    ├──► REJECTED      └──► FAILED ◄──┴─────────────┘
   ├──► CANCELLED (client, until approval)
   └──► EXPIRED   (client or GS, when expiresAt passed before approval)
```

| Status | Who sets it | Meaning |
|---|---|---|
| `PENDING` | client | Submitted, not yet seen by GS |
| `VALIDATING` | GS | GS received it and is running safety checks (range, geofence/no-fly, battery, weather, aircraft availability, accuracy) |
| `AWAITING_APPROVAL` | GS | Checks passed; a human operator must approve |
| `APPROVED` | GS (operator action) | Operator approved; flight may be prepared |
| `REJECTED` | GS | Validation failed or operator rejected (put the reason in `message`) |
| `IN_PROGRESS` | GS | Aircraft en route |
| `ARRIVED` | GS | Aircraft at the destination |
| `COMPLETED` | GS | Delivery done |
| `FAILED` | GS | Mission aborted / failed |
| `CANCELLED` | client (only from `PENDING`/`VALIDATING`/`AWAITING_APPROVAL`) | User cancelled |
| `EXPIRED` | client or GS | Not approved before `expiresAt` |

Client status changes may only modify `status`, `updatedAt` and `message`; all other fields must be unchanged.
After `APPROVED`, cancellation is the operator's responsibility (the app tells the user to contact the operator).

**GS must use transactions** (or conditional writes with ETag `if-match` on REST) for every transition, moving
only from the expected previous status, so a concurrent user cancellation is never overwritten.

The web tracker advances a stage **only** when it observes the corresponding status; it never infers progress.

## 8. Mission

`/mission` — GS only, readable by paired clients. The currently executing mission:

| Field | Type |
|---|---|
| `requestId` | string |
| `userId` | string |
| `status` | string (request status mirror) |
| `etaSeconds` | number (optional) |
| `distanceRemaining` | number metres (optional) |
| `updatedAt` | number (server ts) |

Because every paired client can read it, **`mission` must not contain destination coordinates or personal
data.** Clear it (`null`) when no mission is active.

## 9. Events

`/events/{eventId}` — GS-written audit log: `{ eventId, type, requestId, userId, message, createdAt }`.
`type` examples: `REQUEST_VALIDATING`, `REQUEST_APPROVED`, `REQUEST_REJECTED`, `PAIRING_REVOKED`.
Clients may read events where `userId == auth.uid` (query `orderByChild("userId").equalTo(uid)`).

## 10. Safety boundary

The web/mobile side can **only** submit a delivery *request*. There is no path, field or rule through which a
client can arm, take off, change mode, control motors or upload waypoints. All flight execution happens in the
Ground Station after validation and explicit operator approval.

## 11. Timing summary

| Constant | Value |
|---|---|
| Presence heartbeat | ≤ 10 s (rules reject requests if lastSeen > 60 s old) |
| Client "station offline" | lastSeen > 30 s |
| Telemetry rate | 1–2 Hz |
| Client "telemetry stale" | updatedAt > 5 s |
| Pairing code lifetime | recommended 10 min |
| Request lifetime before approval | ≤ 15 min (web app uses 10 min) |

## 12. Ground Station implementation checklist

- [x] Firebase Auth email/password sign-in; token refresh before expiry (1 h).
- [x] Provision the account's uid as `/owner` once (`tools/cloud/Setup-AeroAidCloud.ps1` in the GCS repository, or
      `npm run provision -- --station aeroaid-01 --owner <uid>` in the web app repository).
- [x] Presence via a short REST heartbeat (5 s); `simulated` is `true` only in simulation mode.
- [x] Map `TelemetrySnapshot` → §6 (`null` for `BatteryPercent < 0`, no-fix positions, disconnected link).
- [x] Stream `requests` (REST `text/event-stream`), plus a periodic re-read as a safety net.
- [x] Validate (schema, identity, expiry, coordinates, accuracy, operating area, aircraft readiness) → status
      transitions with ETag conditional writes.
- [x] Operator UI: approve / reject; only then upload the mission; launch is a second, separate confirmation.
- [x] Mission node + events; mission cleared at the end.
- [x] Pairing-code generator in the GCS UI, revoke/block controls for clients.

## 13. Ground Station implementation (AeroAid GCS)

Code: `MissionPlanner-master/MissionPlanner-master/AeroAid/Cloud/`. UI: sidebar → **Cloud Connection**
(`AeroAid/Views/CloudConnectionView.cs`).

| File | Responsibility |
|---|---|
| `CloudProtocol.cs` | Paths, status/mission constants, push IDs, pairing codes, geo helpers |
| `FirebaseClients.cs` | Firebase Auth REST (sign-in, refresh) and RTDB REST client: GET/PUT/PATCH/DELETE, ETag conditional PUT, SSE streaming |
| `CloudSettings.cs` | Settings (`aeroaid.cloud.*`), import of `aeroaid-cloud.json`, refresh token stored with Windows DPAPI |
| `CloudConnectionManager.cs` | Connection state machine, reconnection with back-off, heartbeat, telemetry, request stream, outbox, pairing, diagnostics |
| `DeliveryModel.cs` | Request parsing and validation, operating-area check, aircraft readiness, telemetry payload |
| `DeliveryRequestProcessor.cs` | Request lifecycle, operator approval / launch, mission tracking, status publication |
| `DeliveryVehicles.cs` | Real aircraft (MAVLink via `MainV2.comPort`) and the isolated simulator |
| `CloudLog.cs` | Diagnostics log (`aeroaid_cloud.log`, tokens scrubbed) |

### 13.1 Connection

* Outbound HTTPS only (port 443) to `identitytoolkit.googleapis.com`, `securetoken.googleapis.com` and the
  RTDB host. No inbound port, public IP, port forwarding, shared Wi-Fi or relay server is needed.
* On connect: sign in (or refresh the saved token) → verify `/owner` equals the account uid (otherwise state
  **Not owner**, nothing is written) → write presence → load blocked users → stream `requests` and (if the rules
  allow) `clients`.
* Heartbeat: presence `PATCH` every 5 s (`lastSeen` = server timestamp). REST has no `onDisconnect`, so a crash
  is detected by clients through `lastSeen` (offline after 30 s, requests refused by the rules after 60 s).
  A normal disconnect / application exit writes `online:false` and `telemetry.connected:false`.
* Telemetry: full `PUT` every 1 s with `updatedAt` = server timestamp; unknown values are omitted (= `null`).
* Any failure → state **Reconnecting**, back-off 1, 2, 4, 8, 15, 30 s; every loop restarts cleanly.
  A request stream that opens but delivers no initial snapshot within 10 s is restarted.
* Server clock offset is measured from the resolved `lastSeen` and used for all expiry decisions.

### 13.2 Request handling

1. A new `PENDING` request (stream event) is validated **only while online**:
   `PENDING → VALIDATING` (conditional write), then checks:
   schema; requester paired, not revoked, not blocked, `activeRequestId` matches (duplicates rejected);
   `createdAt` not in the future; not expired; coordinates valid and not `(0,0)`; accuracy ≤ 500 m;
   destination inside the operating area (circle around the aircraft or a fixed centre, default 3000 m) and
   within the maximum range.
2. Valid → `AWAITING_APPROVAL` and an alert on the Cloud Connection page (sidebar badge + sound). Invalid →
   `REJECTED` with the reason in `message`; expired → `EXPIRED`.
3. **Approve** (operator, confirmation dialog): pre-flight readiness (heartbeat, ArduCopter, disarmed, no
   failsafe, ArduPilot pre-arm healthy, 3D fix and minimum satellites, battery, EKF healthy, not in
   AUTO/RTL/LAND, no other active delivery) → mission built and uploaded **and read back for
   verification** → `APPROVED`. The aircraft is not armed.
4. **Launch** (operator, second confirmation, within the launch window, default 10 min): readiness re-checked →
   `GUIDED` → arm (normal arming checks, never forced) → `AUTO` → mission start. ArduPilot pre-arm checks,
   geofence, failsafes and RC override stay fully in force.
5. Tracking: `IN_PROGRESS` once airborne on the outbound leg, `ARRIVED` at the drop waypoint within the arrival
   radius, `COMPLETED` when the climb-out waypoint is reached; stages are never skipped. Mode change to
   RTL/LAND/BRAKE or a failsafe before arrival → `FAILED`. Landed + disarmed → mission cleared, `MISSION_LANDED`.
6. Operator can **Reject**, **Abort/RTL**, **Mark delivered** or **Mark failed** at any time.

Mission items: `0` home, `1` TAKEOFF (cruise alt), `2` WAYPOINT destination (cruise alt), `3` WAYPOINT
destination (drop alt, hover time), `4` WAYPOINT destination (cruise alt), `5` RETURN_TO_LAUNCH.

### 13.3 Guarantees

* Only one active delivery. Each transition is a conditional write from the expected previous status, so a
  concurrent user cancellation always wins.
* **Nothing is ever executed automatically.** Requests that arrive while offline are only validated after
  reconnection. After a restart, an `APPROVED` request that was never launched becomes `FAILED`
  ("The Ground Station restarted before launch. Nothing was flown"); an aircraft that is already flying is only
  monitored, no commands are sent.
* The web side can only create a request. It cannot write telemetry, presence, mission, events or ownership,
  approve requests, or impersonate the Ground Station (enforced by the rules, verified by the live test).
* `/mission` never contains destination coordinates or personal data.
* Simulation mode uses `SimulatedDeliveryVehicle`, which has no reference to MAVLink; presence and mission
  carry `simulated: true`. Switching mode is refused while a delivery is active.
* No service-account key, database secret or password is stored. The refresh token is encrypted with DPAPI
  for the current Windows user. The public web API key is not a secret.
