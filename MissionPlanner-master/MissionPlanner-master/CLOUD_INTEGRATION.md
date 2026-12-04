# AeroAid Ground Station — Cloud Integration Guide

The Ground Station (GCS) connects to the AeroAid web app through **Firebase** (project `aeroaid-6dce2`,
Realtime Database + Authentication). A user requests a delivery on the website; the request appears in the GCS,
is checked automatically and waits for the operator. Live telemetry and mission progress flow back to the
website. The GCS only makes **outbound HTTPS** connections, so it works from any internet connection: no
shared Wi-Fi, relay server, port forwarding or public IP is needed.

The data contract is in [CLOUD_PROTOCOL.md](CLOUD_PROTOCOL.md). Test results are in [TEST_REPORT.md](TEST_REPORT.md).

---

## 1. One-time setup

You need: the Firebase CLI logged in as a project admin (`npm install -g firebase-tools`, then `firebase login`),
and an e-mail/password account for the Ground Station (it can be new).

```powershell
cd MissionPlanner-master\MissionPlanner-master\tools\cloud
.\Setup-AeroAidCloud.ps1 -Email station@your-domain.org -CreateAccount -WriteConfig
```

The script:

1. signs in to the account (or creates it with `-CreateAccount`). The password is prompted for, used once,
   and never written to disk;
2. makes the account the **owner** of station `aeroaid-01` (`-StationId` to change). This uses your Firebase CLI
   admin login, not a service-account key. If the station already has a different owner, the script stops,
   unless you pass `-Force`;
3. checks that the account can read itself as owner;
4. with `-WriteConfig`, writes `Documents\Mission Planner\aeroaid-cloud.json` (station ID, database URL,
   website URL, e-mail; no password or token). The GCS imports it at start-up. Template:
   [tools/cloud/aeroaid-cloud.example.json](tools/cloud/aeroaid-cloud.example.json).

Then start the GCS → sidebar **Cloud Connection** → **Station account**: sign in with the same e-mail and
password → **Connect**. The GCS keeps a refresh token encrypted with Windows DPAPI (for the current Windows user
only), so later starts connect automatically. Use **Sign out** to remove it.

## 2. Pairing a website user

The station ID alone grants nothing. To give a person access:

1. **Website pairing → New pairing code**: an 8-character code, valid 10 minutes.
2. The user enters the station ID (`aeroaid-01`) and the code in the web app.
3. They appear in the users list. **Revoke** stops their access immediately; **Block** stops them pairing again.

## 3. Handling a delivery request

| What you see | What happened | What you do |
|---|---|---|
| Sidebar badge + sound, row **Awaiting approval** | The request passed the automatic checks (identity, duplicates, expiry, coordinates, accuracy ≤ 500 m, operating area / range) | Select it. The destination is shown on the map; the detail panel lists any pre-flight blockers. |
| — | — | **Approve**: after confirmation, checks the aircraft, uploads the mission and verifies it by reading it back. The aircraft is **not** armed. |
| Row **Approved** | Mission is on the aircraft | **Launch** (second confirmation, within 10 min): GUIDED → arm (normal ArduPilot checks) → AUTO → start. |
| In progress → Arrived → Completed | Tracked from the aircraft's mission progress | Monitor. **Abort / RTL** at any time. |
| **Rejected** / **Expired** | Failed a check, or not approved in time | Nothing; the user sees the reason. |

**Reject** asks for a reason, which is shown to the user. **Mark delivered** / **Mark failed** close a delivery
manually (e.g. after a restart). Only one delivery can be active at a time.

The aircraft's own safety systems are never bypassed: pre-arm checks, geofence, failsafes and RC override stay in
force, and the website has no way to arm, launch or steer the aircraft.

## 4. Status and diagnostics

The tiles at the top show: **Firebase** (Online / Connecting / Reconnecting / Sign in / Not owner / Disconnected),
**Drone**, **Website** (reachability of the configured URL and number of paired users), **Station ID**,
**Last sync** (telemetry), **Mission**, **Awaiting approval** and **Mode** (Live aircraft / SIMULATION).

- **Test Connection** checks the configuration, internet/Firebase reachability, authentication, station
  ownership, a write with the server clock offset, reading delivery requests, the drone link and website
  reachability.
- **Copy Website URL** copies the configured web app URL.
- **Connection diagnostics** shows the log; **Copy diagnostics** copies it together with the connection state, station, account,
  latency and clock offset (tokens are removed from all log lines).
  The same log is written to `Documents\Mission Planner\aeroaid_cloud.log`.

If the internet drops, the GCS shows **Reconnecting** and retries after 1, 2, 4, 8, 15 and 30 s. The website marks
telemetry stale after 5 s and the station offline after 30 s. Requests that arrive while the GCS is offline are
validated after it reconnects, but **nothing is ever approved or flown automatically**.

## 5. Configuration (Cloud Connection → Configuration)

| Setting | Default | Notes |
|---|---|---|
| Station ID | `aeroaid-01` | `^[a-z0-9][a-z0-9-]{2,31}$`; `sim-*` is reserved for tests |
| Station name | AeroAid Ground Station | shown on the website |
| Website URL | `https://aeroaid-webite.vercel.app` | production web app; used by Copy Website URL and the reachability check |
| Database URL | `https://aeroaid-6dce2-default-rtdb.asia-southeast1.firebasedatabase.app` | |
| Web API key | the project's public web key | not a secret; identifies the Firebase project |
| Operating-area radius | 3000 m | around the aircraft, or around a fixed centre if set |
| Maximum range | 3000 m | aircraft → destination |
| Cruise / drop altitude | 30 m / 10 m | relative to home |
| Hover time | 20 s | at the drop altitude |
| Launch window | 10 min | an approved delivery not launched in time fails (nothing flown) |
| Telemetry / heartbeat interval | 1000 ms / 5000 ms | |
| Auto-connect | on | only when a saved sign-in exists |
| Simulation mode | off | see §6 |

Minimum satellites and minimum battery come from the existing AeroAid flight settings.

## 6. Simulation mode

With **Simulation mode** on, deliveries are flown by an internal simulated aircraft
(`SimulatedDeliveryVehicle`), which has no connection to MAVLink. The real aircraft can never receive a
command in this mode. Presence and mission are marked `simulated: true`, so the website labels them
"Simulator". You cannot switch modes while a delivery is active. Use a separate station ID (e.g. `sim-lab`) for
demonstrations.

## 7. Tests

Build: `dotnet build MissionPlannerTests\MissionPlannerTests.csproj -c Release` (SDK-style projects; the
Visual Studio MSBuild also works). Run with `vstest.console.exe MissionPlannerTests\bin\Release\net472\MissionPlannerTests.dll /Platform:x64`:

| Tests | Needs | Command filter |
|---|---|---|
| Protocol, validation, workflow (mocked cloud + simulated aircraft), UI smoke | nothing | `/Tests:CloudProtocolTests,CloudDeliveryWorkflowTests,CloudViewSmokeTests` |
| Live Firebase end-to-end (19 steps, temporary `sim-gcs-*` station and `@example.com` accounts, all deleted afterwards) | `AEROAID_LIVE=1`, Firebase CLI logged in | `/Tests:CloudLiveIntegrationTests` |
| Delivery flown by ArduCopter SITL through the real MAVLink path | `AEROAID_SITL=127.0.0.1:5760` and a running SITL | `/Tests:CloudDeliveryFlownBySitl` |

SITL (hexacopter, home at the AeroAid test site):

```
ArduCopter.exe -M hexa -O 31.5204,74.3587,215,0 -s1 --serial0 tcp:0 --defaults copter-hexa.parm -w
```

`copter-hexa.parm` must set `FRAME_CLASS 2`. A quad parameter file on the hexa model reports
"Potential Thrust Loss". Never point the SITL test at a real aircraft.

## 8. Troubleshooting

| Symptom | Cause / fix |
|---|---|
| **Not owner** | The signed-in account is not `/owner` of the station. Run `Setup-AeroAidCloud.ps1` for this station and account. |
| **Sign in** required | The saved token was revoked or expired (password change, account disabled). Sign in again. |
| Website shows the station offline | Check the Firebase tile; check the PC's internet connection; see diagnostics. |
| Website cannot submit a request | The user is not paired, was revoked, or already has an unfinished request; or the station is offline (the rules refuse requests when `lastSeen` is older than 60 s). |
| "Listing clients is not permitted by the rules" | Expected with the current rules: paired users are read one by one when they make a request. To list all paired users in the GCS, add `".read": "<owner check>"` on `clients` in the web app's rules (additive change). |
| Launch refused: "PreArm: …" | ArduPilot refused to arm. Fix the reported pre-arm problem; the request is marked failed and nothing flew. |

## 9. Security summary

- No service-account key, database secret or password is stored. Refresh token: DPAPI, current Windows user.
  `aeroaid-cloud.json` is rejected if it contains `privateKey`, `serviceAccount`, `password` or `refreshToken`.
- Access is enforced by the Firebase rules (owner / paired client / unpaired / anonymous). The live test checks
  that clients cannot write telemetry, presence, mission or events, cannot approve requests and cannot take
  ownership.
- Every status change is a conditional (ETag) write from the expected previous status.
- Tokens and keys are removed from all logs.
