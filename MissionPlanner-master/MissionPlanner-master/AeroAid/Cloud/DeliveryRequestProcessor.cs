using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using MissionPlanner.AeroAid.Telemetry;
using MissionPlanner.AeroAid.Voice;
using Newtonsoft.Json.Linq;

namespace MissionPlanner.AeroAid.Cloud
{
    public enum TransitionKind
    {
        Committed,
        /// <summary>The request was no longer in an expected status (e.g. the requester cancelled it).</summary>
        StatusChanged,
        /// <summary>No connection to Firebase - retry later.</summary>
        Offline,
        Denied,
        Error
    }

    public sealed class TransitionOutcome
    {
        public TransitionKind Kind;
        public DeliveryRequest Current;
        public string Error;
        public bool Ok => Kind == TransitionKind.Committed;
    }

    /// <summary>The Firebase side of the delivery workflow (implemented by CloudConnectionManager; faked in tests).</summary>
    public interface ICloudLink
    {
        bool IsOnline { get; }

        /// <summary>Firebase server time in ms (local clock corrected by the measured offset).</summary>
        long ServerNowMs();

        /// <summary>
        /// Atomically (ETag-conditional) moves a request from one of <paramref name="from"/> to <paramref name="to"/>.
        /// Never changes a request that is in any other status.
        /// </summary>
        Task<TransitionOutcome> TransitionAsync(string requestId, string[] from, string to, string message);

        Task<JObject> GetClientAsync(string userId);

        Task<bool> IsBlockedAsync(string userId);

        /// <summary>Publishes /mission (null clears it).</summary>
        void PublishMission(JObject mission);

        /// <summary>Appends to /events (queued and retried while offline).</summary>
        void PublishEvent(string type, DeliveryRequest r, string message);
    }

    public sealed class DeliveryOptions
    {
        public double CruiseAltitude = 30;
        public double DropAltitude = 10;
        public int HoverSeconds = 20;
        public double MaxRangeM = 3000;
        public bool AreaFixedCentre;
        public double AreaCentreLat;
        public double AreaCentreLng;
        public double AreaRadiusM = 3000;
        public int MinSatellites = 6;
        public int MinBatteryPercent = 30;
        public int LaunchWindowMinutes = 10;
        public double ArrivedRadiusM = 10;

        public static DeliveryOptions FromSettingsSafe()
        {
            try
            {
                return FromSettings();
            }
            catch (Exception)
            {
                return new DeliveryOptions();
            }
        }

        public static DeliveryOptions FromSettings() => new DeliveryOptions
        {
            CruiseAltitude = CloudSettings.CruiseAltitude,
            DropAltitude = CloudSettings.DropAltitude,
            HoverSeconds = CloudSettings.HoverSeconds,
            MaxRangeM = CloudSettings.MaxRangeM,
            AreaFixedCentre = CloudSettings.AreaFixedCentre,
            AreaCentreLat = CloudSettings.AreaCentreLat,
            AreaCentreLng = CloudSettings.AreaCentreLng,
            AreaRadiusM = CloudSettings.AreaRadiusM,
            MinSatellites = AeroSettings.MinSatellites,
            MinBatteryPercent = AeroSettings.MinBatteryPercent,
            LaunchWindowMinutes = CloudSettings.LaunchWindowMinutes
        };
    }

    /// <summary>
    /// Ground Station workflow for delivery requests from the web app.
    /// <list type="bullet">
    /// <item>A request is validated automatically (schema, identity, timestamps, expiry, coordinates, duplicates,
    /// operating area) but NOTHING is done to the aircraft until the operator explicitly approves it here.</item>
    /// <item>Approval uploads a standard mission (nothing flies). Launch is a second explicit, confirmed operator
    /// action that arms through the normal ArduPilot pre-arm checks (never forced).</item>
    /// <item>Requests are never executed automatically - not when queued, not after a reconnection, not after a
    /// restart. An approved-but-not-launched request from a previous session is failed, never flown.</item>
    /// <item>One active delivery at a time.</item>
    /// </list>
    /// All members must be called on one thread (the UI thread in the application).
    /// </summary>
    public sealed class DeliveryRequestProcessor
    {
        private readonly IDeliveryVehicle vehicle;
        private readonly ICloudLink link;
        private readonly Dictionary<string, DeliveryRequest> requests = new Dictionary<string, DeliveryRequest>();
        private readonly HashSet<string> validating = new HashSet<string>();
        private readonly HashSet<string> ignored = new HashSet<string>();
        private readonly Dictionary<string, List<string>> notes = new Dictionary<string, List<string>>();
        private bool firstSnapshot = true;
        private bool tickBusy;

        // active delivery state
        private DateTime approvedAtUtc;
        private DateTime launchedAtUtc;
        private bool launched;
        private bool adopted;
        private bool wasAirborne;
        private bool returnedEarly;
        private bool abortedByOperator;
        private string phase = MissionStatus.Idle;
        private DateTime lastMissionPublish = DateTime.MinValue;

        public DeliveryRequestProcessor(IDeliveryVehicle vehicle, ICloudLink link, DeliveryOptions options = null)
        {
            this.vehicle = vehicle;
            this.link = link;
            Options = options ?? new DeliveryOptions();
        }

        public DeliveryOptions Options { get; set; }
        public IDeliveryVehicle Vehicle => vehicle;

        /// <summary>Raised after any change of requests or the active delivery.</summary>
        public event Action Changed;

        /// <summary>A validated request now waits for the operator.</summary>
        public event Action<DeliveryRequest> AwaitingApproval;

        /// <summary>Diagnostics (level, message).</summary>
        public event Action<string, string> Log;

        public string ActiveId { get; private set; }
        public DeliveryRequest Active => Get(ActiveId);
        public bool HasLaunched => launched;

        public IReadOnlyList<DeliveryRequest> Requests =>
            requests.Values.OrderBy(r => r.IsTerminal).ThenByDescending(r => r.CreatedAt).ToList();

        public int AwaitingCount => requests.Values.Count(r => r.Status == RequestStatus.AwaitingApproval);

        public DeliveryRequest Get(string id) => id != null && requests.TryGetValue(id, out var r) ? r : null;

        public IReadOnlyList<string> NotesFor(string id) =>
            id != null && notes.TryGetValue(id, out var n) ? n : (IReadOnlyList<string>)Array.Empty<string>();

        /// <summary>Value for telemetry.missionStatus.</summary>
        public string MissionStatusText =>
            ActiveId != null ? phase : AwaitingCount > 0 ? MissionStatus.AwaitingApproval : MissionStatus.Idle;

        public bool IsExpired(DeliveryRequest r) => r.ExpiresAt > 0 && r.ExpiresAt <= link.ServerNowMs();

        private void Say(string level, string msg) => Log?.Invoke(level, msg);
        private void Raise() => Changed?.Invoke();

        private void Note(string id, string text)
        {
            if (!notes.TryGetValue(id, out var n)) notes[id] = n = new List<string>();
            n.Add(DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "  " + text);
            if (n.Count > 30) n.RemoveAt(0);
        }

        // ================================================================== Firebase → station

        /// <summary>Full /requests snapshot (after every stream event).</summary>
        public void OnRequestsSnapshot(JObject all)
        {
            var fresh = new Dictionary<string, DeliveryRequest>();
            if (all != null)
                foreach (var p in all.Properties())
                    fresh[p.Name] = DeliveryRequest.Parse(p.Name, p.Value);

            foreach (var id in requests.Keys.ToList())
                if (!fresh.ContainsKey(id) && id != ActiveId)
                    requests.Remove(id);

            foreach (var r in fresh.Values)
            {
                requests.TryGetValue(r.Key, out var old);
                requests[r.Key] = r;
                if (old != null && old.Status != r.Status)
                {
                    Note(r.Key, "Status " + old.Status + " → " + r.Status + (string.IsNullOrEmpty(r.Message) ? "" : " (" + r.Message + ")"));
                    if (r.Status == RequestStatus.Cancelled)
                    {
                        Say("info", "Request " + r.ShortId + " was cancelled by the requester.");
                        link.PublishEvent("REQUEST_CANCELLED", r, "Cancelled by the requester");
                    }
                }
            }

            if (firstSnapshot)
            {
                firstSnapshot = false;
                AdoptAfterRestart();
            }

            foreach (var r in requests.Values.Where(x => x.Status == RequestStatus.Pending).ToList())
                if (!validating.Contains(r.Key) && !ignored.Contains(r.Key))
                    BeginValidate(r.Key);

            // a cancelled / expired request that was never launched frees the station
            var a = Active;
            if (a != null && a.IsTerminal && !launched && !adopted)
            {
                ActiveId = null;
                phase = MissionStatus.Idle;
                link.PublishMission(null);
            }

            Raise();
        }

        /// <summary>
        /// Requests left in APPROVED/IN_PROGRESS/ARRIVED by a previous Ground Station session. Nothing is ever
        /// launched from here: a flying aircraft is only monitored; an approved-but-not-launched request is failed.
        /// </summary>
        private void AdoptAfterRestart()
        {
            var t = vehicle.Capture();
            var airborne = t.HasHeartbeat && VoiceSafety.IsAirborne(t);
            foreach (var r in requests.Values.Where(x => x.Status == RequestStatus.Approved || RequestStatus.IsFlying(x.Status)).ToList())
            {
                if (ActiveId == null && (RequestStatus.IsFlying(r.Status) || (r.Status == RequestStatus.Approved && airborne && t.Mode.ToUpperInvariant() == "AUTO")))
                {
                    ActiveId = r.Key;
                    adopted = true;
                    launched = true;
                    wasAirborne = RequestStatus.IsFlying(r.Status) || airborne;
                    launchedAtUtc = DateTime.UtcNow;
                    phase = r.Status == RequestStatus.Arrived ? MissionStatus.Arrived : MissionStatus.EnRoute;
                    Note(r.Key, "Resumed monitoring after a Ground Station restart (no commands are sent).");
                    Say("warn", "Resumed monitoring delivery " + r.ShortId + " (" + r.Status + ") after restart. Use Mark completed/failed if it has already finished.");
                    continue;
                }

                if (r.Status == RequestStatus.Approved)
                    _ = Transition(r, new[] { RequestStatus.Approved }, RequestStatus.Failed,
                        "The Ground Station restarted before launch. Nothing was flown - please submit a new request.");
            }
        }

        // ================================================================== validation (automatic, never flies)

        private async void BeginValidate(string id)
        {
            validating.Add(id);
            try
            {
                await ValidateAsync(id);
            }
            catch (Exception ex)
            {
                Say("error", "Validation of " + id + " failed: " + ex.Message);
            }
            finally
            {
                validating.Remove(id);
                Raise();
            }
        }

        /// <summary>PENDING → VALIDATING → AWAITING_APPROVAL | REJECTED | EXPIRED.</summary>
        public async Task ValidateAsync(string id)
        {
            var r = Get(id);
            if (r == null || r.Status != RequestStatus.Pending) return;
            if (!link.IsOnline) return; // validated once the link is back - still never executed automatically

            var parsedCheck = RequestValidator.Validate(r, new ValidationContext { ServerNowMs = link.ServerNowMs(), Client = new JObject { ["userId"] = r.UserId } });
            if (parsedCheck.Outcome == ValidationOutcome.Ignore)
            {
                ignored.Add(id);
                Note(id, "Ignored: " + parsedCheck.Message);
                Say("warn", "Ignoring malformed request " + id + ": " + parsedCheck.Message);
                link.PublishEvent("REQUEST_IGNORED_MALFORMED", r, parsedCheck.Message);
                return;
            }

            var res = await Transition(r, new[] { RequestStatus.Pending }, RequestStatus.Validating,
                "Ground Station received the request; running safety checks");
            if (!res.Ok) return;
            r = Get(id) ?? r;
            Note(id, "Received; validating.");

            var client = await link.GetClientAsync(r.UserId);
            var blocked = await link.IsBlockedAsync(r.UserId);
            var t = vehicle.Capture();
            var ctx = new ValidationContext
            {
                ServerNowMs = link.ServerNowMs(),
                Client = client,
                ClientBlocked = blocked,
                OtherActiveRequestsBySameUser = requests.Values.Count(x =>
                    x.Key != id && x.UserId == r.UserId && !x.IsTerminal &&
                    !(RequestStatus.IsPreApproval(x.Status) && x.ExpiresAt > 0 && x.ExpiresAt < link.ServerNowMs())),
                Area = OperatingAreaCheck.Evaluate(r.Latitude, r.Longitude, t, Options.AreaFixedCentre, Options.AreaCentreLat,
                    Options.AreaCentreLng, Options.AreaRadiusM)
            };
            var v = RequestValidator.Validate(r, ctx);
            foreach (var w in v.Warnings) Note(id, "Warning: " + w);
            if (ctx.Area.Known) Note(id, ctx.Area.Message);

            if (v.Outcome == ValidationOutcome.Expire)
            {
                await Transition(r, new[] { RequestStatus.Validating }, RequestStatus.Expired, v.Message);
                return;
            }

            if (v.Outcome != ValidationOutcome.Valid)
            {
                Note(id, "Rejected: " + v.Message);
                await Transition(r, new[] { RequestStatus.Validating }, RequestStatus.Rejected, Trunc(v.Message));
                return;
            }

            var msg = ActiveId != null
                ? "Safety checks passed. Queued: the aircraft is busy with another delivery."
                : "Safety checks passed; waiting for operator approval.";
            var ok = await Transition(r, new[] { RequestStatus.Validating }, RequestStatus.AwaitingApproval, msg);
            if (ok.Ok)
            {
                Say("info", $"New delivery request {r.ShortId} at {r.Latitude:0.000000}, {r.Longitude:0.000000} awaits approval.");
                AwaitingApproval?.Invoke(Get(id) ?? r);
            }
        }

        // ================================================================== operator actions (null = success)

        private OperatingAreaCheck AreaFor(DeliveryRequest r, TelemetrySnapshot t) =>
            OperatingAreaCheck.Evaluate(r.Latitude, r.Longitude, t, Options.AreaFixedCentre, Options.AreaCentreLat,
                Options.AreaCentreLng, Options.AreaRadiusM);

        /// <summary>Reasons the request cannot be approved right now (empty = can approve).</summary>
        public List<string> ApprovalBlockers(string id)
        {
            var b = new List<string>();
            var r = Get(id);
            if (r == null) { b.Add("Unknown request."); return b; }
            if (r.Status != RequestStatus.AwaitingApproval) { b.Add("The request is " + RequestStatus.Label(r.Status) + "."); return b; }
            if (IsExpired(r)) b.Add("The request has expired.");
            if (!link.IsOnline) b.Add("Not connected to Firebase.");
            if (ActiveId != null) b.Add("Another delivery is active (" + Active?.ShortId + ").");
            var t = vehicle.Capture();
            b.AddRange(DeliveryReadiness.Evaluate(t, false, Options.MinSatellites, Options.MinBatteryPercent));
            if (t.HasHeartbeat && t.HasPosition)
            {
                var dist = Geo.DistanceM(t.Lat, t.Lng, r.Latitude, r.Longitude);
                if (dist > Options.MaxRangeM) b.Add($"Destination is {dist:0} m from the drone (maximum {Options.MaxRangeM:0} m).");
                var area = AreaFor(r, t);
                if (area.Known && !area.Inside) b.Add(area.Message);
            }

            return b;
        }

        public async Task<string> ApproveAsync(string id)
        {
            var blockers = ApprovalBlockers(id);
            if (blockers.Count > 0) return string.Join(" ", blockers);
            var r = Get(id);
            var t = vehicle.Capture();
            var dist = Geo.DistanceM(t.Lat, t.Lng, r.Latitude, r.Longitude);
            var text =
                (vehicle.IsSimulated ? "SIMULATION - no real aircraft.\n\n" : "") +
                "Approve this medical delivery?\n\n" +
                $"Request: {r.Key}\n" +
                $"Destination: {r.Latitude:0.000000}, {r.Longitude:0.000000} (GPS accuracy ±{r.Accuracy:0} m)\n" +
                $"Distance from the drone: {dist:0} m\n" +
                (string.IsNullOrEmpty(r.Message) ? "" : $"Note: {r.Message}\n") +
                (t.BatteryPercent < 0 ? $"Battery: {t.BatteryVoltage:0.0} V (percentage not reported)\n" : $"Battery: {t.BatteryPercent}%\n") +
                $"\nMission: take off to {Options.CruiseAltitude:0} m, fly to the destination, descend to {Options.DropAltitude:0} m and " +
                $"hover {Options.HoverSeconds} s, climb, then return to launch (vehicle RTL settings).\n\n" +
                "The mission is uploaded now. The drone does NOT take off until you press Launch.\n" +
                "Check the destination, route, airspace and weather first.";
            if (!vehicle.Confirm("Approve delivery", text)) return "Not approved.";

            // the requester may have cancelled while the dialog was open
            r = Get(id);
            if (r == null || r.Status != RequestStatus.AwaitingApproval) return "The request changed while the dialog was open (" + r?.Status + ").";
            if (IsExpired(r)) return "The request expired while the dialog was open.";

            var items = DeliveryMission.Build(t.Lat, t.Lng, r.Latitude, r.Longitude, Options.CruiseAltitude, Options.DropAltitude, Options.HoverSeconds);
            var uploadError = await vehicle.UploadMission(items);
            if (uploadError != null)
            {
                Note(id, "Mission upload failed: " + uploadError);
                return "Mission upload failed: " + uploadError;
            }

            Note(id, "Delivery mission uploaded and verified (" + items.Count + " items).");
            var res = await Transition(r, new[] { RequestStatus.AwaitingApproval }, RequestStatus.Approved,
                "Approved by the Ground Station operator. Mission uploaded; preparing for launch.");
            if (!res.Ok) return "Firebase did not accept the approval: " + (res.Error ?? res.Kind.ToString()) + ". Nothing will fly.";

            ActiveId = id;
            approvedAtUtc = DateTime.UtcNow;
            launched = adopted = wasAirborne = returnedEarly = abortedByOperator = false;
            phase = MissionStatus.Approved;
            PublishMission(t, true);
            Raise();
            return null;
        }

        public async Task<string> RejectAsync(string id, string reason)
        {
            var r = Get(id);
            if (r == null) return "Unknown request.";
            if (id == ActiveId && launched) return "The drone has been launched - use Abort (return to launch).";
            if (!RequestStatus.IsPreApproval(r.Status) && r.Status != RequestStatus.Approved)
                return "The request is " + RequestStatus.Label(r.Status) + ".";
            var res = await Transition(r, new[] { RequestStatus.Pending, RequestStatus.Validating, RequestStatus.AwaitingApproval, RequestStatus.Approved },
                RequestStatus.Rejected, string.IsNullOrWhiteSpace(reason) ? "Rejected by the Ground Station operator" : Trunc(reason));
            if (!res.Ok) return res.Error ?? res.Kind.ToString();
            if (ActiveId == id) Finish();
            Raise();
            return null;
        }

        public List<string> LaunchBlockers(string id)
        {
            var b = new List<string>();
            var r = Get(id);
            if (r == null || ActiveId != id || r.Status != RequestStatus.Approved) { b.Add("Approve the request first."); return b; }
            if (launched) { b.Add("Already launched."); return b; }
            if (!link.IsOnline) b.Add("Not connected to Firebase (the requester could not follow the delivery).");
            if (DateTime.UtcNow - approvedAtUtc > TimeSpan.FromMinutes(Options.LaunchWindowMinutes))
                b.Add("The launch window (" + Options.LaunchWindowMinutes + " min after approval) has passed.");
            var t = vehicle.Capture();
            b.AddRange(DeliveryReadiness.Evaluate(t, true, Options.MinSatellites, Options.MinBatteryPercent));
            return b;
        }

        public async Task<string> LaunchAsync(string id)
        {
            var blockers = LaunchBlockers(id);
            if (blockers.Count > 0)
            {
                var r0 = Get(id);
                if (r0 != null && r0.Status == RequestStatus.Approved && !launched &&
                    DateTime.UtcNow - approvedAtUtc > TimeSpan.FromMinutes(Options.LaunchWindowMinutes))
                {
                    await Transition(r0, new[] { RequestStatus.Approved }, RequestStatus.Failed, "Not launched within the launch window. Nothing was flown.");
                    Finish();
                }

                return string.Join(" ", blockers);
            }

            var r = Get(id);
            if (!vehicle.Confirm("Launch delivery",
                    (vehicle.IsSimulated ? "SIMULATION - no real aircraft.\n\n" : "") +
                    "LAUNCH the delivery now?\n\nThe drone will ARM (normal ArduPilot pre-arm checks apply - never forced), switch to " +
                    $"AUTO and take off to {Options.CruiseAltitude:0} m.\n\nMake sure people and objects are clear of the drone, " +
                    "the route is safe and the RC transmitter is ready for manual override."))
                return "Launch cancelled.";

            launched = true;
            launchedAtUtc = DateTime.UtcNow;
            wasAirborne = false;
            phase = MissionStatus.Takeoff;
            Note(id, "Launch confirmed by the operator.");
            link.PublishEvent("MISSION_LAUNCH", r, "Operator launched the delivery");
            Raise();

            string failure = null;
            if (!await vehicle.SetMode("Guided")) failure = "The drone did not switch to GUIDED.";
            else if (!await vehicle.Arm()) failure = "Arming was refused by the flight controller.";
            else if (!await vehicle.SetMode("Auto")) failure = "The drone did not switch to AUTO.";
            else if (!await vehicle.StartMission()) failure = "The drone did not accept MISSION_START.";
            if (failure == null)
            {
                PublishMission(vehicle.Capture(), true);
                return null;
            }

            var why = vehicle.LastVehicleMessage();
            if (!string.IsNullOrEmpty(why)) failure += " " + why;
            var t = vehicle.Capture();
            if (t.Armed && !VoiceSafety.IsAirborne(t)) await vehicle.Disarm();
            await Transition(r, new[] { RequestStatus.Approved }, RequestStatus.Failed, Trunc("Launch failed: " + failure));
            Finish();
            return failure;
        }

        /// <summary>Before launch: withdraws the approval. In flight: return to launch (confirmed).</summary>
        public async Task<string> AbortAsync(string id)
        {
            var r = Get(id);
            if (r == null || ActiveId != id) return "Not the active delivery.";
            if (!launched)
            {
                var w = await Transition(r, new[] { RequestStatus.Approved }, RequestStatus.Failed, "Approval withdrawn by the operator before launch. Nothing was flown.");
                Finish();
                return w.Ok ? null : w.Error;
            }

            var t = vehicle.Capture();
            if (!VoiceSafety.IsAirborne(t))
            {
                if (t.Armed) await vehicle.Disarm();
                await Transition(r, new[] { RequestStatus.Approved, RequestStatus.InProgress }, RequestStatus.Failed, "Aborted by the operator before take-off.");
                Finish();
                return null;
            }

            if (!vehicle.Confirm("Abort delivery", $"ABORT the delivery and RETURN TO LAUNCH now?\nDistance to home: {t.DistToHome:0} m."))
                return "Abort cancelled.";
            if (!await vehicle.ReturnToLaunch())
                return "The drone did not switch to RTL. " + vehicle.LastVehicleMessage();
            abortedByOperator = true;
            phase = MissionStatus.Aborted;
            if (!RequestStatus.IsTerminal(r.Status))
                await Transition(r, new[] { RequestStatus.Approved, RequestStatus.InProgress, RequestStatus.Arrived }, RequestStatus.Failed,
                    "Aborted by the Ground Station operator - the drone is returning to base.");
            Raise();
            return null; // keep tracking until the drone has landed
        }

        /// <summary>Operator closes the active delivery manually (e.g. it finished while the station was offline).</summary>
        public async Task<string> MarkFinishedAsync(string id, bool completed, string note)
        {
            var r = Get(id);
            if (r == null) return "Unknown request.";
            var t = vehicle.Capture();
            if (id == ActiveId && t.HasHeartbeat && t.Armed) return "The drone is still armed - wait until it has landed.";
            if (completed && r.Status != RequestStatus.Arrived && r.Status != RequestStatus.InProgress)
                return "Only a delivery that is en route or arrived can be marked completed.";
            if (!vehicle.Confirm(completed ? "Mark delivered" : "Mark failed",
                    $"Mark request {r.Key} as {(completed ? "COMPLETED" : "FAILED")}?\nThe requester will see this status."))
                return "Cancelled.";
            var res = await Transition(r, new[] { RequestStatus.Approved, RequestStatus.InProgress, RequestStatus.Arrived },
                completed ? RequestStatus.Completed : RequestStatus.Failed,
                Trunc(string.IsNullOrWhiteSpace(note) ? (completed ? "Delivery confirmed by the operator" : "Closed by the operator") : note));
            if (!res.Ok) return res.Error ?? res.Kind.ToString();
            if (id == ActiveId) Finish();
            return null;
        }

        // ================================================================== tracking (≈1-5 Hz)

        public async Task TickAsync()
        {
            if (tickBusy) return;
            tickBusy = true;
            try
            {
                // requests that arrived while the link was down are validated now (validation never flies anything)
                if (link.IsOnline)
                    foreach (var r in requests.Values.Where(x => x.Status == RequestStatus.Pending).ToList())
                        if (!validating.Contains(r.Key) && !ignored.Contains(r.Key))
                            BeginValidate(r.Key);
                await ExpireStale();
                await Track(vehicle.Capture());
            }
            finally
            {
                tickBusy = false;
            }
        }

        private async Task ExpireStale()
        {
            if (!link.IsOnline) return;
            foreach (var r in requests.Values.Where(x => RequestStatus.IsPreApproval(x.Status) && x.Key != ActiveId && IsExpired(x)).ToList())
            {
                if (validating.Contains(r.Key) || ignored.Contains(r.Key)) continue;
                await Transition(r, new[] { RequestStatus.Pending, RequestStatus.Validating, RequestStatus.AwaitingApproval }, RequestStatus.Expired,
                    "Request expired before the operator approved it.");
            }
        }

        private static int Rank(string s)
        {
            switch (s)
            {
                case RequestStatus.Approved: return 0;
                case RequestStatus.InProgress: return 1;
                case RequestStatus.Arrived: return 2;
                case RequestStatus.Completed: return 3;
                default: return -1;
            }
        }

        private async Task Track(TelemetrySnapshot t)
        {
            var r = Active;
            if (r == null) return;

            if (!launched)
            {
                if (r.Status == RequestStatus.Approved && DateTime.UtcNow - approvedAtUtc > TimeSpan.FromMinutes(Options.LaunchWindowMinutes))
                {
                    await Transition(r, new[] { RequestStatus.Approved }, RequestStatus.Failed, "Not launched within the launch window. Nothing was flown.");
                    Finish();
                }

                PublishMission(t, false);
                return;
            }

            if (!t.HasHeartbeat)
            {
                // never conclude anything from a lost link - the aircraft keeps following its mission / failsafes
                PublishMission(t, false);
                return;
            }

            var airborne = VoiceSafety.IsAirborne(t);
            if (airborne) wasAirborne = true;
            var seq = vehicle.CurrentMissionItem();
            var mode = (t.Mode ?? "").ToUpperInvariant();
            var dist = Geo.DistanceM(t.Lat, t.Lng, r.Latitude, r.Longitude);

            // ---- landed and disarmed: the delivery flight is over
            if (!t.Armed && (wasAirborne || DateTime.UtcNow - launchedAtUtc > TimeSpan.FromSeconds(30)))
            {
                if (!RequestStatus.IsTerminal(r.Status))
                {
                    TransitionOutcome res;
                    if (!wasAirborne)
                        res = await Transition(r, new[] { RequestStatus.Approved }, RequestStatus.Failed,
                            Trunc("The drone did not take off. " + vehicle.LastVehicleMessage()));
                    else if (Rank(r.Status) >= Rank(RequestStatus.Arrived) && !returnedEarly)
                        res = await Transition(r, new[] { RequestStatus.Arrived }, RequestStatus.Completed, "Package delivered; the drone has landed at base.");
                    else
                        res = await Transition(r, new[] { RequestStatus.Approved, RequestStatus.InProgress }, RequestStatus.Failed,
                            Trunc("The drone landed before reaching the destination. " + vehicle.LastVehicleMessage()));
                    if (!res.Ok && res.Kind == TransitionKind.Offline) return; // retried next tick
                }

                link.PublishEvent("MISSION_LANDED", r, "The drone has landed and disarmed");
                Finish();
                return;
            }

            if (RequestStatus.IsTerminal(r.Status) || abortedByOperator)
            {
                // completed / failed / aborted while still flying: keep monitoring the return to base
                phase = abortedByOperator ? MissionStatus.Aborted : r.Status == RequestStatus.Completed ? MissionStatus.Returning : MissionStatus.Returning;
                PublishMission(t, false);
                return;
            }

            var leftMission = mode == "RTL" || mode == "LAND" || mode == "SMART_RTL" || mode == "BRAKE" || t.Failsafe;
            string target = null;
            string message = null;
            if (leftMission && Rank(r.Status) < Rank(RequestStatus.Arrived))
            {
                returnedEarly = true;
                phase = MissionStatus.Returning;
                var why = t.Failsafe ? "failsafe" : "mode " + mode;
                await Transition(r, new[] { RequestStatus.Approved, RequestStatus.InProgress }, RequestStatus.Failed,
                    Trunc("The drone is returning before delivery (" + why + "). " + t.LastHighMessage));
                link.PublishEvent("MISSION_RETURNING", r, "Returning before delivery: " + why);
                PublishMission(t, true);
                return;
            }

            if (seq >= DeliveryMission.SeqClimb || (leftMission && Rank(r.Status) >= Rank(RequestStatus.Arrived)))
            {
                target = RequestStatus.Completed;
                message = "Package delivered; the drone is returning to base.";
                phase = MissionStatus.Returning;
            }
            else if (seq == DeliveryMission.SeqDrop && dist <= Options.ArrivedRadiusM)
            {
                target = RequestStatus.Arrived;
                message = "The drone has arrived at your location.";
                phase = MissionStatus.Delivering;
            }
            else if (seq >= DeliveryMission.SeqOutbound && airborne)
            {
                target = RequestStatus.InProgress;
                message = "The drone is on its way.";
                phase = MissionStatus.EnRoute;
            }
            else
            {
                phase = MissionStatus.Takeoff;
            }

            if (target != null && Rank(target) > Rank(r.Status))
            {
                // never skip a stage: the requester sees en route → arrived → completed in order
                if (Rank(target) > Rank(r.Status) + 1)
                {
                    target = Rank(r.Status) + 1 == Rank(RequestStatus.InProgress) ? RequestStatus.InProgress : RequestStatus.Arrived;
                    message = target == RequestStatus.InProgress ? "The drone is on its way." : "The drone has arrived at your location.";
                }

                var from = new[] { RequestStatus.Approved, RequestStatus.InProgress, RequestStatus.Arrived }.Where(s => Rank(s) < Rank(target)).ToArray();
                var res = await Transition(r, from, target, message);
                if (res.Ok && target == RequestStatus.Completed)
                    link.PublishEvent("MISSION_RETURNING", r, "Delivery done; returning to base");
                PublishMission(t, true);
                return;
            }

            PublishMission(t, false);
        }

        private void PublishMission(TelemetrySnapshot t, bool force)
        {
            var r = Active;
            if (r == null) return;
            if (!force && DateTime.UtcNow - lastMissionPublish < TimeSpan.FromSeconds(1)) return;
            lastMissionPublish = DateTime.UtcNow;
            var towardsHome = phase == MissionStatus.Returning || phase == MissionStatus.Aborted;
            var hasPos = t.HasHeartbeat && t.HasPosition;
            var dist = !hasPos ? double.NaN : towardsHome ? t.DistToHome : Geo.DistanceM(t.Lat, t.Lng, r.Latitude, r.Longitude);
            // every paired user can read /mission: never put the requester's coordinates or personal data in it
            var m = new JObject
            {
                ["requestId"] = r.Key,
                ["userId"] = r.UserId,
                ["status"] = r.Status,
                ["phase"] = phase,
                ["simulated"] = vehicle.IsSimulated,
                ["droneConnected"] = t.HasHeartbeat,
                ["wpIndex"] = launched && t.HasHeartbeat ? vehicle.CurrentMissionItem() : 0,
                ["wpCount"] = DeliveryMission.Count,
                ["updatedAt"] = ServerValue.Timestamp
            };
            if (!double.IsNaN(dist))
            {
                m["distanceRemaining"] = Math.Round(dist);
                if (t.GroundSpeed > 0.5) m["etaSeconds"] = Math.Round(dist / t.GroundSpeed);
                else if (!launched) { }
                else if (dist < Options.ArrivedRadiusM) m["etaSeconds"] = 0;
            }

            link.PublishMission(m);
        }

        private void Finish()
        {
            ActiveId = null;
            launched = adopted = wasAirborne = returnedEarly = abortedByOperator = false;
            phase = MissionStatus.Idle;
            link.PublishMission(null);
            Raise();
        }

        private async Task<TransitionOutcome> Transition(DeliveryRequest r, string[] from, string to, string message)
        {
            var res = await link.TransitionAsync(r.Key, from, to, message);
            if (res.Current != null)
                requests[r.Key] = res.Current;
            if (res.Ok)
            {
                Note(r.Key, RequestStatus.Label(to) + (string.IsNullOrEmpty(message) ? "" : ": " + message));
                Say("info", $"Request {r.ShortId}: {string.Join("/", from)} → {to}" + (string.IsNullOrEmpty(message) ? "" : " (" + message + ")"));
                link.PublishEvent("REQUEST_" + to, res.Current ?? r, message);
            }
            else if (res.Kind == TransitionKind.StatusChanged)
            {
                Say("info", $"Request {r.ShortId}: not moved to {to} - it is now {res.Current?.Status ?? "gone"}.");
            }
            else
            {
                Say(res.Kind == TransitionKind.Offline ? "warn" : "error", $"Request {r.ShortId}: could not set {to}: {res.Error ?? res.Kind.ToString()}");
            }

            Raise();
            return res;
        }

        private static string Trunc(string s) => s == null ? null : s.Length <= 280 ? s : s.Substring(0, 277) + "...";
    }
}
