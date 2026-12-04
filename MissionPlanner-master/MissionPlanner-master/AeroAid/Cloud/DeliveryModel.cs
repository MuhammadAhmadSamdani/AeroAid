using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using MissionPlanner.AeroAid.Telemetry;
using Newtonsoft.Json.Linq;

namespace MissionPlanner.AeroAid.Cloud
{
    /// <summary>A delivery request as stored at /requests/{requestId}.</summary>
    public sealed class DeliveryRequest
    {
        public string Key;
        public string RequestId;
        public string UserId;
        public string Type;
        public double Latitude = double.NaN;
        public double Longitude = double.NaN;
        public double Accuracy = double.NaN;
        public string Status;
        public long CreatedAt;
        public long ExpiresAt;
        public long UpdatedAt;
        public string Message;
        /// <summary>The raw record (for conditional rewrites).</summary>
        public JObject Raw;
        /// <summary>Structural problems found while parsing (empty = well-formed).</summary>
        public List<string> SchemaErrors = new List<string>();

        public bool IsTerminal => RequestStatus.IsTerminal(Status);
        public string ShortId => string.IsNullOrEmpty(Key) ? "" : Key.Length <= 6 ? Key : Key.Substring(Key.Length - 6);

        public static DeliveryRequest Parse(string key, JToken token)
        {
            var r = new DeliveryRequest { Key = key };
            var o = token as JObject;
            if (o == null)
            {
                r.SchemaErrors.Add("record is not an object");
                return r;
            }

            r.Raw = (JObject)o.DeepClone();
            r.RequestId = Str(o, "requestId", r.SchemaErrors);
            r.UserId = Str(o, "userId", r.SchemaErrors);
            r.Type = Str(o, "type", r.SchemaErrors);
            r.Status = Str(o, "status", r.SchemaErrors);
            r.Latitude = Num(o, "latitude", r.SchemaErrors);
            r.Longitude = Num(o, "longitude", r.SchemaErrors);
            r.Accuracy = Num(o, "accuracy", r.SchemaErrors);
            r.CreatedAt = Long(o, "createdAt", r.SchemaErrors);
            r.ExpiresAt = Long(o, "expiresAt", r.SchemaErrors);
            r.UpdatedAt = Long(o, "updatedAt", r.SchemaErrors);
            r.Message = o["message"]?.Type == JTokenType.String ? (string)o["message"] : null;
            if (r.RequestId != null && r.RequestId != key) r.SchemaErrors.Add("requestId does not match its key");
            if (!CloudProtocol.RequestIdRe.IsMatch(key ?? "")) r.SchemaErrors.Add("malformed request id");
            if (r.Type != null && r.Type != "DELIVERY_REQUEST") r.SchemaErrors.Add("type is not DELIVERY_REQUEST");
            if (r.Status != null && !RequestStatus.IsKnown(r.Status)) r.SchemaErrors.Add("unknown status " + r.Status);
            return r;
        }

        private static string Str(JObject o, string k, List<string> errors)
        {
            var t = o[k];
            if (t == null || t.Type != JTokenType.String)
            {
                errors.Add(k + " missing or not a string");
                return null;
            }

            return (string)t;
        }

        private static double Num(JObject o, string k, List<string> errors)
        {
            var t = o[k];
            if (t == null || (t.Type != JTokenType.Float && t.Type != JTokenType.Integer))
            {
                errors.Add(k + " missing or not a number");
                return double.NaN;
            }

            return (double)t;
        }

        private static long Long(JObject o, string k, List<string> errors)
        {
            var d = Num(o, k, errors);
            return double.IsNaN(d) ? 0 : (long)d;
        }
    }

    public enum ValidationOutcome
    {
        Valid,
        Reject,
        Expire,
        /// <summary>Malformed beyond repair: the status cannot even be rewritten - ignore it locally.</summary>
        Ignore
    }

    public sealed class ValidationResult
    {
        public ValidationOutcome Outcome = ValidationOutcome.Valid;
        public readonly List<string> Problems = new List<string>();
        public readonly List<string> Warnings = new List<string>();
        public string Message => Problems.Count > 0 ? string.Join(" ", Problems) : "";

        public void Fail(ValidationOutcome o, string why)
        {
            if (Outcome == ValidationOutcome.Valid || o == ValidationOutcome.Ignore) Outcome = o;
            Problems.Add(why);
        }
    }

    /// <summary>Everything the validator needs to know about the requester and the station state.</summary>
    public sealed class ValidationContext
    {
        public long ServerNowMs;
        /// <summary>/clients/{userId} (null = not paired).</summary>
        public JObject Client;
        public bool ClientBlocked;
        /// <summary>Other unfinished requests by the same user (excluding this one).</summary>
        public int OtherActiveRequestsBySameUser;
        public OperatingAreaCheck Area;
    }

    /// <summary>
    /// Pure validation of an incoming request: schema, identity (pairing, ownership), timestamps, expiry,
    /// coordinates, duplicates and the operating area.
    /// </summary>
    public static class RequestValidator
    {
        public static ValidationResult Validate(DeliveryRequest r, ValidationContext c)
        {
            var v = new ValidationResult();
            if (r.SchemaErrors.Count > 0)
            {
                // the security rules make this nearly impossible for website-created records
                var fatal = r.Raw == null || r.RequestId == null || r.UserId == null || r.Status == null ||
                            double.IsNaN(r.Latitude) || double.IsNaN(r.Longitude) || r.ExpiresAt == 0 || r.CreatedAt == 0;
                v.Fail(fatal ? ValidationOutcome.Ignore : ValidationOutcome.Reject,
                    "Malformed request (" + string.Join("; ", r.SchemaErrors) + ").");
                return v;
            }

            // ---- identity: paired, not revoked, not blocked, and the record belongs to this user
            if (c.Client == null)
                v.Fail(ValidationOutcome.Reject, "Requester is not paired with this Ground Station.");
            else
            {
                if (c.Client["revoked"]?.Type == JTokenType.Boolean && (bool)c.Client["revoked"])
                    v.Fail(ValidationOutcome.Reject, "Requester's pairing has been revoked.");
                if ((string)c.Client["userId"] != r.UserId)
                    v.Fail(ValidationOutcome.Reject, "Request owner does not match the paired account.");
                var active = c.Client["activeRequestId"]?.Type == JTokenType.String ? (string)c.Client["activeRequestId"] : null;
                if (active != null && active != r.RequestId)
                    v.Fail(ValidationOutcome.Reject, "Duplicate request: the requester already has another active request.");
            }

            if (c.ClientBlocked)
                v.Fail(ValidationOutcome.Reject, "Requester is blocked by the operator.");
            if (c.OtherActiveRequestsBySameUser > 0)
                v.Fail(ValidationOutcome.Reject, "Duplicate request: the requester already has an unfinished request.");

            // ---- timestamps (server time)
            if (r.CreatedAt > c.ServerNowMs + CloudProtocol.MaxClockSkewMs)
                v.Fail(ValidationOutcome.Reject, "Request timestamp is in the future.");
            if (r.ExpiresAt <= r.CreatedAt || r.ExpiresAt - r.CreatedAt > CloudProtocol.MaxRequestTtlMs + CloudProtocol.MaxClockSkewMs)
                v.Fail(ValidationOutcome.Reject, "Request expiry time is invalid.");
            else if (r.ExpiresAt <= c.ServerNowMs)
                v.Fail(ValidationOutcome.Expire, "Request expired before validation.");

            // ---- coordinates
            if (!Geo.IsValidLatLng(r.Latitude, r.Longitude))
                v.Fail(ValidationOutcome.Reject, "Destination coordinates are out of range.");
            else if (Math.Abs(r.Latitude) < 1e-6 && Math.Abs(r.Longitude) < 1e-6)
                v.Fail(ValidationOutcome.Reject, "Destination coordinates are invalid (0, 0).");
            if (double.IsNaN(r.Accuracy) || r.Accuracy < 0)
                v.Fail(ValidationOutcome.Reject, "Location accuracy is missing.");
            else if (r.Accuracy > CloudProtocol.AccuracyMaxM)
                v.Fail(ValidationOutcome.Reject,
                    string.Format(CultureInfo.InvariantCulture, "Location accuracy too low (±{0:0} m, maximum {1:0} m).", r.Accuracy, CloudProtocol.AccuracyMaxM));
            else if (r.Accuracy > CloudProtocol.AccuracyWarnM)
                v.Warnings.Add(string.Format(CultureInfo.InvariantCulture, "Low location accuracy (±{0:0} m).", r.Accuracy));

            // ---- operating area
            if (c.Area != null && Geo.IsValidLatLng(r.Latitude, r.Longitude))
            {
                if (c.Area.Known && !c.Area.Inside)
                    v.Fail(ValidationOutcome.Reject, c.Area.Message);
                else if (!c.Area.Known)
                    v.Warnings.Add(c.Area.Message);
            }

            return v;
        }
    }

    public sealed class OperatingAreaCheck
    {
        public bool Known;
        public bool Inside;
        public double DistanceM = double.NaN;
        public string Message = "";

        /// <summary>
        /// Checks a destination against the operating area: a fixed centre + radius when configured, otherwise the
        /// drone's current position + radius. Unknown when neither a fixed centre nor a drone position is available.
        /// </summary>
        public static OperatingAreaCheck Evaluate(double lat, double lng, TelemetrySnapshot drone, bool fixedCentre,
            double centreLat, double centreLng, double radiusM)
        {
            var c = new OperatingAreaCheck();
            double cl, cg;
            string what;
            if (fixedCentre && Geo.IsValidLatLng(centreLat, centreLng) && !(centreLat == 0 && centreLng == 0))
            {
                cl = centreLat;
                cg = centreLng;
                what = "the operating-area centre";
            }
            else if (drone != null && drone.HasHeartbeat && drone.HasPosition)
            {
                cl = drone.Lat;
                cg = drone.Lng;
                what = "the drone";
            }
            else
            {
                c.Message = "Operating area not verified yet: no drone position (checked again at approval).";
                return c;
            }

            c.Known = true;
            c.DistanceM = Geo.DistanceM(cl, cg, lat, lng);
            c.Inside = c.DistanceM <= radiusM;
            c.Message = c.Inside
                ? string.Format(CultureInfo.InvariantCulture, "Destination {0:0} m from {1} (limit {2:0} m).", c.DistanceM, what, radiusM)
                : string.Format(CultureInfo.InvariantCulture, "Destination is outside the operating area: {0:0} m from {1} (limit {2:0} m).",
                    c.DistanceM, what, radiusM);
            return c;
        }
    }

    /// <summary>Pre-flight readiness for a cloud delivery. Adds to - never replaces - ArduPilot's own pre-arm checks.</summary>
    public static class DeliveryReadiness
    {
        public const double MaxEkfVariance = 0.8;

        public static List<string> Evaluate(TelemetrySnapshot t, bool forLaunch, int minSatellites, int minBatteryPercent)
        {
            var r = new List<string>();
            if (t == null || !t.Connected) { r.Add("No drone is connected."); return r; }
            if (!t.HasHeartbeat) { r.Add("No heartbeat from the drone (link lost)."); return r; }
            if (!t.IsCopter) r.Add("Delivery missions need ArduCopter (connected: " + t.Firmware + ").");
            if (t.Armed) r.Add("The drone is already armed / flying.");
            if (t.Failsafe) r.Add("A failsafe is active on the drone.");
            if (t.PrearmOk == false) r.Add("ArduPilot pre-arm checks are failing" + (string.IsNullOrEmpty(t.LastHighMessage) ? "." : ": " + t.LastHighMessage));
            if (t.GpsFix < 3) r.Add("The drone has no 3D GPS fix.");
            else if (t.Satellites < minSatellites) r.Add($"Only {t.Satellites} GPS satellites (need {minSatellites}).");
            if (!t.HasPosition) r.Add("The drone position is unknown.");
            if (t.BatteryPercent >= 0 && t.BatteryPercent < minBatteryPercent)
                r.Add($"Battery at {t.BatteryPercent}% (need {minBatteryPercent}%).");
            if (t.BatteryPercent < 0 && t.BatteryVoltage <= 0)
                r.Add("Battery state is not reported.");
            if (t.EkfVariance > MaxEkfVariance) r.Add("Navigation (EKF) is unhealthy.");
            var mode = (t.Mode ?? "").ToUpperInvariant();
            if (mode == "AUTO" || mode == "RTL" || mode == "LAND" || mode == "SMART_RTL")
                r.Add("The drone is in " + mode + " mode - switch it to LOITER/GUIDED/STABILIZE first.");
            return r;
        }
    }

    /// <summary>Maps the live vehicle snapshot to /telemetry. Unavailable values are null (never invented).</summary>
    public static class TelemetryPayload
    {
        public static JObject Build(TelemetrySnapshot t, string missionStatus, bool serverTimestamp = true)
        {
            var live = t != null && t.HasHeartbeat;
            JToken N(double? v) => v.HasValue ? (JToken)v.Value : JValue.CreateNull();
            JToken I(int? v) => v.HasValue ? (JToken)v.Value : JValue.CreateNull();
            var o = new JObject
            {
                ["connected"] = live,
                ["flightMode"] = live && !string.IsNullOrEmpty(t.Mode) ? (JToken)Trunc(t.Mode.ToUpperInvariant(), 32) : JValue.CreateNull(),
                ["voltage"] = N(live && t.BatteryVoltage > 0 && t.BatteryVoltage <= 100 ? Math.Round(t.BatteryVoltage, 2) : (double?)null),
                ["batteryPercent"] = I(live && t.BatteryPercent >= 0 && t.BatteryPercent <= 100 ? t.BatteryPercent : (int?)null),
                ["altitude"] = N(live && !double.IsNaN(t.AltRelative) ? Math.Round(t.AltRelative, 1) : (double?)null),
                ["satellites"] = I(live ? Math.Max(0, Math.Min(100, t.Satellites)) : (int?)null),
                ["gpsFix"] = I(live ? Math.Max(0, Math.Min(8, t.GpsFix)) : (int?)null),
                ["armed"] = live ? (JToken)t.Armed : JValue.CreateNull(),
                ["latitude"] = N(live && t.HasPosition ? Math.Round(t.Lat, 7) : (double?)null),
                ["longitude"] = N(live && t.HasPosition ? Math.Round(t.Lng, 7) : (double?)null),
                ["groundSpeed"] = N(live && !double.IsNaN(t.GroundSpeed) ? Math.Max(0, Math.Round(t.GroundSpeed, 1)) : (double?)null),
                ["heading"] = I(live && !double.IsNaN(t.Heading) ? (int)Math.Round((t.Heading % 360 + 360) % 360) % 360 : (int?)null),
                ["missionStatus"] = Trunc(string.IsNullOrEmpty(missionStatus) ? MissionStatus.Idle : missionStatus, 32),
                ["updatedAt"] = serverTimestamp
                    ? (JToken)ServerValue.Timestamp
                    : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
            // Firebase stores null as "absent"; drop them so the PUT replaces stale values with nothing.
            foreach (var p in o.Properties().Where(p => p.Value.Type == JTokenType.Null).ToList())
                p.Remove();
            return o;
        }

        private static string Trunc(string s, int n) => s.Length <= n ? s : s.Substring(0, n);
    }
}
