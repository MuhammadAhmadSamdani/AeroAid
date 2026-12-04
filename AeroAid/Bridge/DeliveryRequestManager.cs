using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MissionPlanner.AeroAid.Telemetry;
using MissionPlanner.Utilities;
using Newtonsoft.Json.Linq;

namespace MissionPlanner.AeroAid.Bridge
{
    /// <summary>Vehicle side of a delivery: the existing AeroAid / Mission Planner flight-control workflow.</summary>
    public interface IDeliveryVehicle
    {
        TelemetrySnapshot Capture();

        /// <summary>Current mission item (MAV_MISSION_CURRENT seq).</summary>
        int CurrentMissionItem();

        /// <summary>Operator confirmation dialog (UI thread). Movement is stopped before it is shown.</summary>
        bool Confirm(string title, string text);

        void Notify(string title, string text);

        /// <summary>Uploads the mission; null on success, otherwise the error.</summary>
        Task<string> UploadMission(List<Locationwp> items);

        Task<bool> SetMode(string mode);

        /// <summary>Arms through the normal pre-arm checks (never forced).</summary>
        Task<bool> Arm();

        Task<bool> Disarm();

        /// <summary>MAV_CMD_MISSION_START; true when the vehicle ACKs.</summary>
        Task<bool> StartMission();

        Task<bool> ReturnToLaunch();

        string LastVehicleMessage();
    }

    public sealed class TransitionResult
    {
        public bool Ok;
        public string Code;
        public string Error;
        public DeliveryRequest Request;
    }

    /// <summary>Backend side: request status changes must be accepted by the server before anything flies.</summary>
    public interface IDeliveryLink
    {
        bool IsConnected { get; }

        /// <summary>Server clock (ms since epoch), so expiry checks do not depend on the PC clock.</summary>
        long ServerNowMs();

        Task<TransitionResult> Transition(string requestId, string status, string message, JObject progress);
    }

    /// <summary>
    /// Operator workflow for cloud delivery requests. Safety rules:
    /// <list type="bullet">
    /// <item>Nothing happens without an explicit operator action and confirmation at this ground station.</item>
    /// <item>Expired requests are refused locally AND by the backend; a request is never started automatically
    /// (also not after a reconnection).</item>
    /// <item>The backend must accept "launching" before the vehicle is armed.</item>
    /// <item>Arming uses the normal ArduPilot pre-arm checks (never forced); refusals are reported, not bypassed.</item>
    /// </list>
    /// All members are called on the UI thread.
    /// </summary>
    public sealed class DeliveryRequestManager
    {
        public const double MaxRangeM = 5000;
        public const double ArrivedRadiusM = 10;
        private static readonly string[] Progression = { "launching", "en_route", "arrived", "returning" };

        private readonly IDeliveryVehicle vehicle;
        private readonly IDeliveryLink link;
        private readonly Dictionary<string, DeliveryRequest> requests = new Dictionary<string, DeliveryRequest>();
        private bool transitionBusy;
        private bool wasAirborne;
        private bool abortedByOperator;
        private bool returnedEarly;
        private DateTime launchedAt;

        public DeliveryRequestManager(IDeliveryVehicle vehicle, IDeliveryLink link)
        {
            this.vehicle = vehicle;
            this.link = link;
        }

        public event Action Changed;
        public event Action<DeliveryRequest> NewRequest;

        public string ActiveId { get; private set; }
        public bool Accepting { get; set; } = true;
        public double CruiseAltitude { get; set; } = 30;
        public double DropAltitude { get; set; } = 10;
        public int HoverSeconds { get; set; } = 20;

        public DeliveryRequest Active => ActiveId != null && requests.TryGetValue(ActiveId, out var r) ? r : null;

        public IReadOnlyList<DeliveryRequest> Requests =>
            requests.Values.OrderBy(r => r.IsTerminal).ThenByDescending(r => r.CreatedAt).ToList();

        public int PendingCount => requests.Values.Count(r => r.Status == "pending");

        public DeliveryRequest Get(string id) => id != null && requests.TryGetValue(id, out var r) ? r : null;

        public bool IsExpired(DeliveryRequest r) => r.ExpiresAt.HasValue && r.ExpiresAt.Value <= link.ServerNowMs();

        public List<ReadinessReason> Readiness() =>
            BridgeReadiness.Evaluate(vehicle.Capture(), ActiveId != null, Accepting);

        // ------------------------------------------------------------------ backend events

        /// <summary>Full list after (re)connecting: forget what the server no longer considers actionable.</summary>
        public void Sync(IEnumerable<DeliveryRequest> list)
        {
            var fresh = list.Where(r => r != null && r.Id != null).ToDictionary(r => r.Id);
            foreach (var id in requests.Keys.ToList())
            {
                if (fresh.ContainsKey(id)) continue;
                if (id == ActiveId && Active != null && Active.IsFlying) continue; // keep tracking the aircraft
                if (!requests[id].IsTerminal) requests.Remove(id);
                if (id == ActiveId) ActiveId = null;
            }

            foreach (var r in fresh.Values)
            {
                if (requests.TryGetValue(r.Id, out var cur)) cur.Merge(r);
                else requests[r.Id] = r;
                if (ActiveId == null && (r.Status == "authorized" || r.IsFlying)) ActiveId = r.Id;
            }

            Changed?.Invoke();
        }

        public void OnRequest(DeliveryRequest r)
        {
            if (r?.Id == null) return;
            requests[r.Id] = r;
            NewRequest?.Invoke(r);
            Changed?.Invoke();
        }

        public void OnUpdate(DeliveryRequest u)
        {
            if (u?.Id == null) return;
            if (requests.TryGetValue(u.Id, out var cur)) cur.Merge(u);
            else requests[u.Id] = cur = u;
            // cancelled / expired / rejected before take-off: the prepared mission is simply never started
            if (u.Id == ActiveId && cur.IsTerminal && !vehicle.Capture().Armed)
                ActiveId = null;
            Changed?.Invoke();
        }

        // ------------------------------------------------------------------ operator actions (null = success)

        public async Task<string> AuthorizeAsync(string id)
        {
            var r = Get(id);
            if (r == null) return "Unknown request.";
            if (r.Status != "pending") return $"The request is {r.Status}.";
            if (IsExpired(r)) return "The request has expired.";
            if (!link.IsConnected) return "The cloud link is offline.";
            if (ActiveId != null) return "Another delivery is already in progress.";
            var t = vehicle.Capture();
            var reasons = BridgeReadiness.Evaluate(t, false, true);
            if (reasons.Count > 0) return "Aircraft not ready: " + BridgeReadiness.Summary(reasons);
            var dist = Geo.DistanceM(t.Lat, t.Lng, r.Lat, r.Lng);
            if (dist > MaxRangeM) return $"The destination is {dist:0} m away (maximum {MaxRangeM:0} m).";

            var text =
                $"Authorise this medical delivery?\n\n" +
                $"Requested by: {(string.IsNullOrEmpty(r.UserName) ? "app user" : r.UserName)}\n" +
                $"Payload: {r.PayloadLabel}\n" +
                (string.IsNullOrEmpty(r.Notes) ? "" : $"Notes: {r.Notes}\n") +
                $"Destination: {r.Lat:0.000000}, {r.Lng:0.000000} (GPS accuracy ±{r.AccuracyM:0} m)\n" +
                $"Distance from the drone: {dist:0} m\n\n" +
                $"Mission: take off to {CruiseAltitude:0} m, fly to the destination, descend to {DropAltitude:0} m and hover " +
                $"{HoverSeconds} s, then return to launch.\n\nThe mission is uploaded now. The drone does NOT take off until you " +
                "press Launch. Check the area and the route first.";
            if (!vehicle.Confirm("Authorise delivery", text)) return "Not authorised.";

            var items = DeliveryMission.Build(t.Lat, t.Lng, r.Lat, r.Lng, CruiseAltitude, DropAltitude, HoverSeconds);
            var uploadError = await vehicle.UploadMission(items);
            if (uploadError != null) return "Mission upload failed: " + uploadError;

            var res = await link.Transition(id, "authorized", "Authorised by the ground station operator. Mission uploaded.", null);
            if (!res.Ok) return res.Error ?? "The server refused the authorisation.";
            Apply(res);
            ActiveId = id;
            Changed?.Invoke();
            return null;
        }

        public async Task<string> LaunchAsync(string id)
        {
            var r = Get(id);
            if (r == null || r.Status != "authorized" || ActiveId != id) return "Authorise the request first.";
            if (IsExpired(r)) return "The request has expired - it will not be launched.";
            if (!link.IsConnected) return "The cloud link is offline.";
            var t = vehicle.Capture();
            var reasons = BridgeReadiness.Evaluate(t, false, true);
            if (reasons.Count > 0) return "Aircraft not ready: " + BridgeReadiness.Summary(reasons);
            if (!vehicle.Confirm("Launch delivery",
                    "LAUNCH the delivery now?\n\nThe drone will ARM (normal pre-arm checks apply), switch to AUTO and take off " +
                    $"to {CruiseAltitude:0} m.\nMake sure people and objects are clear of the vehicle and the route is safe."))
                return "Launch cancelled.";

            // The server must agree first: it refuses requests that expired or were cancelled meanwhile.
            var res = await link.Transition(id, "launching", "Arming and taking off", null);
            if (!res.Ok)
            {
                if (res.Request != null) Apply(res);
                ActiveId = null;
                Changed?.Invoke();
                return res.Error ?? "The server refused the launch.";
            }

            Apply(res);
            wasAirborne = false;
            abortedByOperator = false;
            returnedEarly = false;
            launchedAt = DateTime.UtcNow;
            Changed?.Invoke();

            string failure = null;
            if (!await vehicle.SetMode("Guided")) failure = "The vehicle did not switch to GUIDED.";
            else if (!await vehicle.Arm()) failure = "Arming refused by the flight controller.";
            else if (!await vehicle.SetMode("Auto")) failure = "The vehicle did not switch to AUTO.";
            else if (!await vehicle.StartMission()) failure = "The vehicle did not accept MISSION_START.";

            if (failure == null) return null;
            var why = vehicle.LastVehicleMessage();
            if (!string.IsNullOrEmpty(why)) failure += " " + why;
            if (vehicle.Capture().Armed && !IsAirborne(vehicle.Capture())) await vehicle.Disarm();
            await TransitionAsync(id, "failed", failure, null);
            ActiveId = null;
            Changed?.Invoke();
            return failure;
        }

        public async Task<string> RejectAsync(string id, string reason)
        {
            var r = Get(id);
            if (r == null) return "Unknown request.";
            if (r.IsFlying) return "The drone is flying - use Abort.";
            if (r.Status != "pending" && r.Status != "authorized") return $"The request is {r.Status}.";
            var res = await link.Transition(id, "rejected", string.IsNullOrWhiteSpace(reason) ? "Rejected by the ground station operator" : reason, null);
            if (!res.Ok) return res.Error;
            Apply(res);
            if (ActiveId == id) ActiveId = null;
            Changed?.Invoke();
            return null;
        }

        /// <summary>Before launch: withdraws the authorisation. In flight: return to launch (confirmed).</summary>
        public async Task<string> AbortAsync(string id)
        {
            var r = Get(id);
            if (r == null || ActiveId != id) return "Not the active delivery.";
            if (r.Status == "authorized")
            {
                var w = await link.Transition(id, "failed", "Authorisation withdrawn by the operator before launch", null);
                if (w.Ok) Apply(w);
                ActiveId = null;
                Changed?.Invoke();
                return w.Ok ? null : w.Error;
            }

            var t = vehicle.Capture();
            if (!IsAirborne(t))
            {
                if (t.Armed) await vehicle.Disarm();
                var g = await link.Transition(id, "aborted", "Aborted by the operator before take-off", null);
                if (g.Ok) Apply(g);
                ActiveId = null;
                Changed?.Invoke();
                return g.Ok ? null : g.Error;
            }

            if (!vehicle.Confirm("Abort delivery",
                    $"ABORT the delivery and return to launch now?\nDistance to home: {t.DistToHome:0} m."))
                return "Abort cancelled.";
            if (!await vehicle.ReturnToLaunch())
                return "The vehicle did not switch to RTL. " + vehicle.LastVehicleMessage();
            abortedByOperator = true;
            var res = await link.Transition(id, "aborted", "Aborted by the operator - returning to launch", null);
            if (res.Ok) Apply(res);
            Changed?.Invoke();
            return null; // keep tracking until the drone has landed
        }

        // ------------------------------------------------------------------ mission tracking (5 Hz)

        /// <summary>Follows the flying mission and reports progress; called with every telemetry snapshot.</summary>
        public async Task TickAsync(TelemetrySnapshot t)
        {
            var r = Active;
            if (r == null) return;
            if (r.Status == "authorized")
            {
                // never launched in time: the server expires it; drop the local reservation
                if (IsExpired(r)) { ActiveId = null; Changed?.Invoke(); }
                return;
            }

            if (!r.IsFlying && !(r.Status == "aborted" && abortedByOperator)) return;
            if (transitionBusy) return;

            var airborne = IsAirborne(t);
            if (airborne) wasAirborne = true;

            // landed and disarmed: the delivery is over
            if (!t.Armed && (wasAirborne || (DateTime.UtcNow - launchedAt).TotalSeconds > 20))
            {
                if (r.Status == "aborted") { Finish(); return; }
                bool settled;
                if (!wasAirborne)
                    settled = await TransitionAsync(r.Id, "failed", "The drone did not take off (disarmed on the ground). " + vehicle.LastVehicleMessage(), Progress(t));
                else if (Index(r.Status) >= Index("arrived") && !returnedEarly)
                    settled = await TransitionAsync(r.Id, "completed", "Drone landed at base", Progress(t));
                else
                    settled = await TransitionAsync(r.Id, "failed", "The drone returned before reaching the destination (" + t.Mode + "). " + vehicle.LastVehicleMessage(), Progress(t));
                if (settled) Finish(); // otherwise retried on the next tick (cloud link offline)
                return;
            }

            if (r.Status == "aborted") return;

            var seq = vehicle.CurrentMissionItem();
            var mode = (t.Mode ?? "").ToLowerInvariant();
            var leftMission = mode == "rtl" || mode == "land" || mode == "smart_rtl";
            var distTarget = Geo.DistanceM(t.Lat, t.Lng, r.Lat, r.Lng);
            string target = null;
            string message = null;
            if (leftMission && airborne)
            {
                target = "returning";
                if (Index(r.Status) < Index("arrived"))
                {
                    returnedEarly = true;
                    message = "Returning before delivery: " + (t.Failsafe ? "failsafe" : "mode " + t.Mode.ToUpperInvariant()) + ". " + t.LastHighMessage;
                }
            }
            else if (seq >= DeliveryMission.SeqRtl) target = "returning";
            else if (seq >= DeliveryMission.SeqClimb || (seq == DeliveryMission.SeqDrop && distTarget <= ArrivedRadiusM)) target = "arrived";
            else if (seq >= DeliveryMission.SeqOutbound && airborne) target = "en_route";

            if (target != null && Index(target) > Index(r.Status))
                await TransitionAsync(r.Id, target, message, Progress(t));
        }

        /// <summary>Mission block of the bridge telemetry (null when idle).</summary>
        public JObject MissionTelemetry(TelemetrySnapshot t)
        {
            var r = Active;
            if (r == null) return null;
            var towardsHome = r.Status == "returning" || r.Status == "aborted";
            var dist = towardsHome ? t.DistToHome : Geo.DistanceM(t.Lat, t.Lng, r.Lat, r.Lng);
            return new JObject
            {
                ["requestId"] = r.Id,
                ["wpIndex"] = r.Status == "authorized" ? 0 : vehicle.CurrentMissionItem(),
                ["wpCount"] = DeliveryMission.Count,
                ["distToTargetM"] = Math.Round(dist),
                ["etaS"] = t.GroundSpeed > 0.5 ? (JToken)Math.Round(dist / t.GroundSpeed) : null,
            };
        }

        // ------------------------------------------------------------------ helpers

        private JObject Progress(TelemetrySnapshot t)
        {
            var m = MissionTelemetry(t);
            if (m == null) return null;
            m.Remove("requestId");
            if (m["etaS"] == null || m["etaS"].Type == JTokenType.Null) m.Remove("etaS");
            m["phase"] = t.Mode ?? "";
            return m;
        }

        /// <summary>True when the server answered (accepted or definitively refused); false when offline.</summary>
        private async Task<bool> TransitionAsync(string id, string status, string message, JObject progress)
        {
            if (!link.IsConnected) return false; // retried on the next tick once the link is back
            transitionBusy = true;
            try
            {
                var res = await link.Transition(id, status, message, progress);
                if (res.Ok) Apply(res);
                Changed?.Invoke();
                return res.Ok || res.Code != "OFFLINE";
            }
            finally
            {
                transitionBusy = false;
            }
        }

        private void Apply(TransitionResult res)
        {
            if (res.Request?.Id == null) return;
            if (requests.TryGetValue(res.Request.Id, out var cur)) cur.Merge(res.Request);
            else requests[res.Request.Id] = res.Request;
        }

        private void Finish()
        {
            ActiveId = null;
            wasAirborne = false;
            abortedByOperator = false;
            returnedEarly = false;
            Changed?.Invoke();
        }

        private static int Index(string status) => Array.IndexOf(Progression, status);

        private static bool IsAirborne(TelemetrySnapshot t) => t.Armed && !t.Landed && t.AltRelative > 1.0;
    }
}
