# AeroAid Ground Station — Cloud Integration Test Report

**Date:** 2026-12-05 · **Branch:** `feature/firebase-cloud` · **Firebase project:** `aeroaid-6dce2`
**Build:** .NET SDK 8.0.426 (`dotnet build`, Release, net472) · **Test runner:** vstest.console (VS 2022), x64

**Safety:** no physical aircraft was armed, flown or connected during testing. Flight tests used the built-in
simulated vehicle or ArduCopter SITL. Every live Firebase run used a throwaway `sim-gcs-*` station and
temporary `@example.com` accounts, all deleted at the end of the run (verified: no stations left in the database).
Station `aeroaid-01` was never written.

## 1. Summary

| Suite | What it exercises | Result |
|---|---|---|
| `CloudProtocolTests` (14) | Validation rules, telemetry mapping and nulls, push IDs, pairing codes, SSE parser, config guards, log scrubbing, mission shape | **14 / 14 passed** |
| `CloudDeliveryWorkflowTests` (13) | Full request lifecycle with a mocked cloud link and the simulated aircraft | **13 / 13 passed** |
| `CloudViewSmokeTests` (1) | Cloud Connection page builds and renders, with and without a manager | **1 / 1 passed** |
| `CloudLiveIntegrationTests` (1 test, 19 steps) | Real Firebase Auth + RTDB with the deployed security rules, fault-injected network outage | **19 / 19 steps passed** (5 consecutive full passes after the fixes in §5) |
| `CloudDeliverySitlTests` (1) | Delivery flown by ArduCopter SITL (hexa) through the real MAVLink path | **Passed** |
| `Setup-AeroAidCloud.ps1` | Create account, provision, idempotent re-run, refuse foreign owner, `-Force` | **4 / 4 scenarios passed** |
| Full existing suite (381 tests) | Regression check | 361 passed, 12 skipped (hardware/live/SITL-gated), **8 failed: unrelated to this work** (§6) |
| Main application build | `MissionPlanner.csproj`, Release | **Builds, 0 errors** |

## 2. Requirement coverage

| Requirement | Evidence | Result |
|---|---|---|
| Firebase authentication | Live 1–2: sign-in, token refresh, wrong password refused; an account that is not `/owner` stays **Not owner** and writes nothing | Pass |
| Ground Station online / offline status | Live 4 (presence online, server `lastSeen`), Live 19 (`online:false`, `telemetry.connected:false` after disconnect) | Pass |
| Real-time telemetry publishing | Live 5: `updatedAt` advances ~1 Hz, all 14 fields present; unit: nulls (never invented values) when the link or a value is missing | Pass |
| Website receives telemetry | Live 7: a paired website user streams telemetry, age ≈ 1 s | Pass |
| Website status | Live 4: `https://aeroaid-webite.vercel.app` → HTTP 200 | Pass |
| Authenticated pairing | Live 6: wrong code → 401; valid code accepted; station ID alone grants nothing (Live 8) | Pass |
| Request reception and validation | Live 9: `PENDING → VALIDATING → AWAITING_APPROVAL`; workflow tests | Pass |
| Operator approval required / reject | Live 11 (website cannot approve: 401), Live 12 (rejection with reason reaches the website); workflow: declined dialog changes nothing | Pass |
| Invalid coordinates | Live 13 (accuracy ±800 m rejected by the GCS; latitude 95 refused by the rules); unit: range, `(0,0)`, NaN | Pass |
| Outside operating area | Live 14: 11 120 m rejected (limit 3000 m) | Pass |
| Expired request | Live 15; unit: expiry, future timestamps | Pass |
| Duplicate request | Live 10 (rules); workflow (GCS `activeRequestId` check) | Pass |
| One active delivery | Workflow `OneActiveDeliveryAtATime` | Pass |
| Network disconnection and reconnection | Live 16: outage injected, telemetry goes stale (~9.7 s), automatic reconnection, queued request **validated only, never executed** | Pass |
| No automatic execution after reconnection / restart | Live 16; workflow `OfflineRequestsAreOnlyValidatedAfterReconnect`, `RestartNeverLaunchesApprovedRequests` | Pass |
| Mission status sync | Live 17: website observed `AWAITING_APPROVAL → APPROVED → IN_PROGRESS → ARRIVED → COMPLETED`, mission ETA, 19 history events | Pass |
| Mission execution through existing autonomy | SITL: mission uploaded and verified, GUIDED → arm → AUTO, 20 m cruise, drop, RTL, landed 0.0 m from home | Pass |
| ArduPilot safety checks respected | SITL (before the EKF had a position): ArduPilot refused to arm ("PreArm: Need Position Estimate") → request `FAILED`, nothing forced | Pass |
| Failsafe handling | Workflow `FailsafeBeforeArrivalIsReportedAsFailed` | Pass |
| Unauthorized access | Live 8: 9 denials (anonymous, unpaired, website writing telemetry/presence/mission/events, taking ownership, creating pairing codes); Live 18 (revoked user → 401) | Pass |
| Simulation isolation | Workflow `SimulatedVehicleIsIsolatedFromMavlink`; presence/mission carry `simulated:true` | Pass |
| No personal data in `/mission` | Workflow `FullDeliveryIsSynchronisedStepByStep` asserts no coordinates/e-mail in any mission update | Pass |
| No secrets stored | Unit `ConfigurationGuards` (config file with `privateKey`/`password`/`refreshToken` rejected), `SecretsAreScrubbedFromDiagnostics` | Pass |
| UI (mustard/black theme) | Smoke test render reviewed: status tiles, requests list, six action buttons, map, account, pairing, configuration, diagnostics | Pass |

## 3. Live Firebase end-to-end run (final)

Command: `set AEROAID_LIVE=1` then `vstest.console.exe MissionPlannerTests.dll /Tests:CloudLiveIntegrationTests /Platform:x64`
(raw results: `cloud-live-results.json` next to the test DLL).

| # | Step | Result | Time | Detail |
|---|---|---|---|---|
| 1 | Firebase authentication: station, website user and attacker accounts | Pass | 4.2 s | 3 temporary accounts; token refresh OK; wrong password refused |
| 2 | Not-owner account cannot bring the station online | Pass | 2.6 s | state **Not owner**, nothing written |
| 3 | Provision station owner (Firebase CLI admin token, outside the GCS) | Pass | 1.4 s | sim-gcs-b88ec9 |
| 4 | Ground Station connects: presence online (outbound HTTPS only) | Pass | 4.2 s | online; latency 820 ms; clock offset 1079 ms; website https://aeroaid-webite.vercel.app HTTP 200 |
| 5 | Telemetry publishing ~1 Hz with server timestamps | Pass | 4.1 s | updatedAt advanced 4344 ms over 3.2 s; all 14 fields present |
| 6 | Authenticated pairing: wrong code refused, valid code accepted | Pass | 2.9 s | code TFGD-S569; wrong code → HTTP 401 |
| 7 | Website telemetry reception (paired user, live and fresh) | Pass | 1.8 s | age 1058 ms; 2 streamed updates |
| 8 | Unauthorized access is rejected by the rules | Pass | 7.6 s | 9 denials: anonymous read telemetry, unpaired read telemetry, unpaired submit request, website writes telemetry, website writes presence (impersonation), website writes mission, website takes ownership, website creates pairing code, website writes events |
| 9 | Delivery request reception and automatic validation | Pass | 5.1 s | Safety checks passed; waiting for operator approval. |
| 10 | Duplicate request while one is active is refused | Pass | 0.8 s | rules refused the second request (one unfinished request per user) |
| 11 | Website cannot approve its own request | Pass | 1.3 s | HTTP 401 |
| 12 | Operator rejection reaches the website | Pass | 1.7 s | REJECTED with message |
| 13 | Invalid destination (accuracy ±800 m) is rejected by the Ground Station | Pass | 5.3 s | GCS: Location accuracy too low (±800 m, maximum 500 m). / rules refused latitude 95 |
| 14 | Destination outside the operating area is rejected | Pass | 4.3 s | Destination is outside the operating area: 11120 m from the drone (limit 3000 m). |
| 15 | Expired request (waiting for approval) is expired by the Ground Station | Pass | 7.3 s | Request expired before the operator approved it. |
| 16 | Network disconnection: offline detected, request queued, nothing executed | Pass | 24.5 s | telemetry stale 9687 ms while offline; reconnected; queued request validated only |
| 17 | Approval → launch → mission status synchronised to the website | Pass | 12.9 s | website saw AWAITING_APPROVAL → APPROVED → IN_PROGRESS → ARRIVED → COMPLETED; mission eta 6 s; 19 history events |
| 18 | Revoked user loses access | Pass | 1.7 s | telemetry read after revoke → HTTP 401 |
| 19 | Ground Station offline status | Pass | 3.3 s | presence.online=false; telemetry.connected=false |

## 4. SITL run

```
ArduCopter.exe -M hexa -O 31.5204,74.3587,215,0 -s1 --serial0 tcp:0 --defaults copter-hexa.parm -w   (FRAME_CLASS 2)
set AEROAID_SITL=127.0.0.1:5760
vstest.console.exe MissionPlannerTests.dll /Tests:CloudDeliveryFlownBySitl /Platform:x64
```

```
Request fmMcNt: PENDING → VALIDATING → AWAITING_APPROVAL      (destination ~130 m north)
[dialog auto-confirmed] Approve delivery   → mission uploaded and verified → APPROVED (not armed)
[dialog auto-confirmed] Launch delivery
APPROVED → IN_PROGRESS (+14 s) → ARRIVED (+34 s) → COMPLETED (+46 s)
SITL delivery OK; max alt 20.0 m; landed 0.0 m from home         Passed [2 m 38 s]
```

## 5. Defects found and fixed during testing

| Defect | Found by | Fix |
|---|---|---|
| Requests stuck in `PENDING`, "Stream connection timed out" | Live test | .NET Framework allows only 2 connections per host; raised `ServicePointManager.DefaultConnectionLimit` to 32 |
| Request stream delivered no data for 10–60 s after (re)connecting | Live test (2 of 3 runs) | Root cause isolated with curl vs. .NET: `ReadAsync` on .NET Framework's close-delimited HTTP body withholds received bytes, while the synchronous `Read` returns them. The SSE reader now reads synchronously on a dedicated thread (cancellation and a 75 s silence watchdog end a blocked read by disposing the stream). Also added a 10 s "no initial snapshot" watchdog and a periodic re-read as a safety net. |
| `/mission` published the destination coordinates to every paired user | Contract review | Field removed; regression assertion added |
| Cloud page: action buttons truncated, "Mark failed" hidden, horizontal scrollbar | UI smoke-test screenshot | Layout widths corrected |
| Setup script: Firebase CLI stderr aborted the script; node exit crash (0xC0000409) misread as failure; JSON `null` owner read as the string `"null"` | Script test | CLI run through `cmd`, success judged by the JSON, raw JSON parsing |
| Test-only: the website listener could open after approval and miss `AWAITING_APPROVAL`; a real internet blip failed the run | Live test | Wait for the listener's first snapshot; idempotent test HTTP calls retried |

## 6. Failures in the existing suite (not related to the cloud integration)

None of these tests touch `AeroAid/Cloud`, and none of their source files were changed:

| Test | Reason |
|---|---|
| `DetectBoardTest3/4/5/6/8`, `DetectBoardTestMany` | `CustomMessageBox.Show` → "ShowEvent Not Set" (needs the UI message-box hook / hardware) |
| `getFilefromNetTest` | external download |
| `CentralLogoIsAeroaidPngAndLoads` | the old placeholder `Assets/Branding/logo.png` is still present in the repository |

`MicrophoneLossStopsListening` failed once in a full run and passes on its own and in the next full run (timing-dependent).

## 7. Not tested / limitations

- **Real aircraft:** not connected or flown. This is deliberate. The MAVLink path was exercised with SITL only.
- **The web app's browser UI against this GCS:** website-side behaviour was verified through the same REST and
  streaming API the web app uses, signed in as a paired website user. The web app's own E2E suite uses its
  simulator, not this GCS.
- **Production station `aeroaid-01`:** not provisioned. It needs the station-owner account credentials (see
  CLOUD_INTEGRATION.md §1).
- `Setup-AeroAidCloud.ps1 -WriteConfig` was not run, because it would have overwritten the operator's real
  `Documents\Mission Planner\aeroaid-cloud.json`. Import of that file is covered by unit tests.
- With the currently deployed rules, the owner cannot list `/clients` as a whole, so the GCS reads paired users
  one by one. An optional additive rule change is described in CLOUD_INTEGRATION.md §8.
