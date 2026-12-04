using System;
using System.Collections.Generic;
using System.Linq;
using MissionPlanner.AeroAid.Telemetry;
using Newtonsoft.Json.Linq;

namespace MissionPlanner.AeroAid.Bridge
{
    /// <summary>Persistent bridge configuration (AeroAid settings; the station secret is DPAPI-protected).</summary>
    public static class BridgeSettings
    {
        public const string Adapter = "aeroaid-gcs";

        /// <summary>Off by default: nothing leaves the ground station until an operator pairs and enables it.</summary>
        public static bool Enabled
        {
            get => AeroSettings.GetBool("bridge.enabled", false);
            set => AeroSettings.SetBool("bridge.enabled", value);
        }

        /// <summary>Production AeroAid backend (Railway). Operators can change it in Delivery Requests > Pair / server.</summary>
        public const string DefaultServerUrl = "https://athletic-surprise-production-40e85abc.up.railway.app";

        public static string ServerUrl
        {
            get => AeroSettings.GetString("bridge.serverUrl", DefaultServerUrl);
            set => AeroSettings.SetString("bridge.serverUrl", (value ?? "").Trim().TrimEnd('/'));
        }

        public static string StationName
        {
            get => AeroSettings.GetString("bridge.stationName", "AeroAid Ground Station");
            set => AeroSettings.SetString("bridge.stationName", value);
        }

        public static string StationId
        {
            get => AeroSettings.GetString("bridge.stationId", "");
            set => AeroSettings.SetString("bridge.stationId", value);
        }

        public static string StationSecret
        {
            get => AeroSettings.GetSecret("bridge.stationSecret");
            set => AeroSettings.SetSecret("bridge.stationSecret", value);
        }

        /// <summary>The station id belongs to this server URL (pairing is per server).</summary>
        public static string PairedServerUrl
        {
            get => AeroSettings.GetString("bridge.pairedServer", "");
            set => AeroSettings.SetString("bridge.pairedServer", value);
        }

        public static bool AcceptingRequests
        {
            get => AeroSettings.GetBool("bridge.accepting", true);
            set => AeroSettings.SetBool("bridge.accepting", value);
        }

        /// <summary>Mission profile (metres / seconds), clamped to the AeroAid flight limits.</summary>
        public static double CruiseAltitude
        {
            get => Math.Min(AeroSettings.MaxAltitude, AeroSettings.GetDouble("bridge.cruiseAlt", 30, 10, 120));
            set => AeroSettings.SetDouble("bridge.cruiseAlt", value);
        }

        public static double DropAltitude
        {
            get => Math.Min(CruiseAltitude, AeroSettings.GetDouble("bridge.dropAlt", 10, 3, 60));
            set => AeroSettings.SetDouble("bridge.dropAlt", value);
        }

        public static int HoverSeconds
        {
            get => AeroSettings.GetInt("bridge.hoverS", 20, 5, 120);
            set => AeroSettings.SetInt("bridge.hoverS", value);
        }

        public static bool IsPaired =>
            !string.IsNullOrEmpty(StationId) && !string.IsNullOrEmpty(StationSecret) &&
            string.Equals(PairedServerUrl, ServerUrl, StringComparison.OrdinalIgnoreCase);

        public static void ClearPairing()
        {
            StationId = "";
            StationSecret = "";
            PairedServerUrl = "";
            Enabled = false;
            AeroSettings.Save();
        }
    }

    /// <summary>A delivery request as the backend sends it to the ground station.</summary>
    public sealed class DeliveryRequest
    {
        public string Id;
        public string UserName;
        public string Status;
        public string StatusText;
        public string Message;
        public double Lat;
        public double Lng;
        public double AccuracyM;
        public string PayloadType;
        public string Notes;
        public long CreatedAt;
        public long? ExpiresAt;

        public bool IsTerminal =>
            Status == "completed" || Status == "rejected" || Status == "cancelled" || Status == "expired" ||
            Status == "aborted" || Status == "failed";

        public bool IsFlying => Status == "launching" || Status == "en_route" || Status == "arrived" || Status == "returning";

        public string PayloadLabel
        {
            get
            {
                switch (PayloadType)
                {
                    case "first_aid_kit": return "First-aid kit";
                    case "medication": return "Medication";
                    case "defibrillator": return "Defibrillator (AED)";
                    case "blood": return "Blood / plasma";
                    default: return "Other medical supplies";
                }
            }
        }

        public static DeliveryRequest FromJson(JToken j)
        {
            if (j == null || j.Type != JTokenType.Object) return null;
            var loc = j["location"] as JObject;
            return new DeliveryRequest
            {
                Id = (string)j["id"],
                UserName = (string)j["userName"] ?? "",
                Status = (string)j["status"] ?? "",
                StatusText = (string)j["statusText"] ?? "",
                Message = (string)j["message"] ?? "",
                Lat = loc?.Value<double?>("lat") ?? 0,
                Lng = loc?.Value<double?>("lng") ?? 0,
                AccuracyM = loc?.Value<double?>("accuracyM") ?? 0,
                PayloadType = (string)j["payloadType"] ?? "other",
                Notes = (string)j["notes"] ?? "",
                CreatedAt = j.Value<long?>("createdAt") ?? 0,
                ExpiresAt = j.Value<long?>("expiresAt"),
            };
        }

        /// <summary>Keeps local fields the update does not carry.</summary>
        public void Merge(DeliveryRequest u)
        {
            Status = u.Status;
            StatusText = u.StatusText;
            Message = u.Message;
            ExpiresAt = u.ExpiresAt;
            if (Math.Abs(u.Lat) > 1e-9 || Math.Abs(u.Lng) > 1e-9)
            {
                Lat = u.Lat;
                Lng = u.Lng;
                AccuracyM = u.AccuracyM;
            }
        }
    }

    public struct ReadinessReason
    {
        public string Code;
        public string Message;

        public ReadinessReason(string code, string message)
        {
            Code = code;
            Message = message;
        }
    }

    /// <summary>
    /// Pre-flight readiness from the AeroAid telemetry snapshot. Same codes as the backend
    /// (backend/src/domain/readiness.js). The backend re-evaluates this independently.
    /// </summary>
    public static class BridgeReadiness
    {
        public const int MinSatellites = 6;
        public const int MinBatteryPercent = 40;
        public const double MaxEkfVariance = 0.8;

        public static List<ReadinessReason> Evaluate(TelemetrySnapshot t, bool missionActive, bool accepting)
        {
            var r = new List<ReadinessReason>();
            if (!t.Connected)
            {
                r.Add(new ReadinessReason("DRONE_DISCONNECTED", "No drone is connected to the ground station."));
                return r;
            }

            if (!t.HasHeartbeat)
            {
                r.Add(new ReadinessReason("DRONE_NO_HEARTBEAT", "No heartbeat from the drone."));
                return r;
            }

            if (!t.IsCopter)
                r.Add(new ReadinessReason("UNSUPPORTED_VEHICLE", "Delivery missions need a multicopter (ArduCopter)."));
            if (t.Failsafe)
                r.Add(new ReadinessReason("FAILSAFE", "A failsafe is active on the drone."));
            if (t.PrearmOk == false && !t.Armed)
                r.Add(new ReadinessReason("PREARM_FAILED", "Pre-arm checks are failing" +
                                                           (string.IsNullOrEmpty(t.LastHighMessage) ? "." : ": " + t.LastHighMessage)));
            if (t.GpsFix < 3)
                r.Add(new ReadinessReason("GPS_NO_FIX", "The drone has no 3D GPS fix."));
            else if (t.Satellites < MinSatellites)
                r.Add(new ReadinessReason("GPS_LOW_SATS", $"Only {t.Satellites} GPS satellites (need {MinSatellites})."));
            if (t.BatteryPercent < 0)
                r.Add(new ReadinessReason("BATTERY_UNKNOWN", "Battery level is not reported."));
            else if (t.BatteryPercent < MinBatteryPercent)
                r.Add(new ReadinessReason("BATTERY_LOW", $"Battery at {t.BatteryPercent}% (need {MinBatteryPercent}%)."));
            if (t.EkfVariance > MaxEkfVariance)
                r.Add(new ReadinessReason("EKF_BAD", "Navigation (EKF) is unhealthy."));
            if (missionActive)
                r.Add(new ReadinessReason("MISSION_ACTIVE", "A delivery is already in progress."));
            else if (t.Armed)
                r.Add(new ReadinessReason("DRONE_ARMED", "The drone is armed or flying."));
            if (!accepting)
                r.Add(new ReadinessReason("NOT_ACCEPTING", "The operator is not accepting requests right now."));
            return r;
        }

        public static string Summary(IEnumerable<ReadinessReason> reasons) =>
            string.Join(" ", reasons.Select(x => x.Message));
    }

    /// <summary>Maps the AeroAid telemetry snapshot to the canonical bridge telemetry (docs/PROTOCOL.md).</summary>
    public static class BridgeTelemetry
    {
        public static JObject Build(TelemetrySnapshot t, IList<ReadinessReason> reasons, JObject mission, long nowMs)
        {
            var hb = t.HasHeartbeat;
            var drone = new JObject
            {
                ["connected"] = t.Connected && hb,
                ["heartbeatAgeS"] = double.IsInfinity(t.LinkAgeSeconds) ? (JToken)null : Math.Round(t.LinkAgeSeconds, 1),
                ["linkQuality"] = t.LinkQualityPercent >= 0 ? (JToken)t.LinkQualityPercent : null,
                ["vehicleType"] = t.VehicleType ?? "",
                ["vehicleClass"] = t.IsCopter ? "copter" : t.IsPlane ? "plane" : "other",
                ["firmware"] = string.IsNullOrEmpty(t.FirmwareVersion) ? t.Firmware.ToString() : t.FirmwareVersion,
                ["mode"] = t.Mode ?? "",
                ["armed"] = t.Armed,
                ["landed"] = t.Landed,
                ["failsafe"] = t.Failsafe,
                ["prearmOk"] = t.PrearmOk.HasValue ? (JToken)t.PrearmOk.Value : null,
                ["ekfVariance"] = Math.Round(t.EkfVariance, 2),
                ["lastMessage"] = t.LastHighMessage ?? "",
                ["battery"] = new JObject
                {
                    ["voltage"] = Math.Round(t.BatteryVoltage, 2),
                    ["percent"] = t.BatteryPercent >= 0 ? (JToken)t.BatteryPercent : null,
                    ["current"] = Math.Round(t.BatteryCurrent, 1),
                },
                ["gps"] = new JObject
                {
                    ["fix"] = t.GpsFix,
                    ["satellites"] = t.Satellites,
                    ["hdop"] = Math.Round(t.Hdop, 1),
                },
                ["speed"] = new JObject
                {
                    ["ground"] = Math.Round(t.GroundSpeed, 1),
                    ["air"] = Math.Round(t.AirSpeed, 1),
                    ["climb"] = Math.Round(t.ClimbRate, 1),
                },
                ["attitude"] = new JObject
                {
                    ["roll"] = Math.Round(t.Roll, 1),
                    ["pitch"] = Math.Round(t.Pitch, 1),
                    ["yaw"] = Math.Round(t.Yaw, 1),
                },
                ["distToHome"] = Math.Round(t.DistToHome),
            };
            if (hb && t.HasPosition)
                drone["position"] = new JObject
                {
                    ["lat"] = t.Lat,
                    ["lng"] = t.Lng,
                    ["altRel"] = Math.Round(t.AltRelative, 1),
                    ["heading"] = Math.Round(t.Heading),
                };

            var reasonArr = new JArray(reasons.Select(x => new JObject { ["code"] = x.Code, ["message"] = x.Message }));
            return new JObject
            {
                ["ts"] = nowMs,
                ["drone"] = drone,
                ["readiness"] = new JObject { ["ready"] = reasons.Count == 0, ["reasons"] = reasonArr },
                ["mission"] = mission,
            };
        }
    }

    public static class Geo
    {
        /// <summary>Great-circle distance in metres (same formula as the backend).</summary>
        public static double DistanceM(double lat1, double lng1, double lat2, double lng2)
        {
            const double R = 6371008.8;
            double ToRad(double d) => d * Math.PI / 180;
            var dLat = ToRad(lat2 - lat1);
            var dLng = ToRad(lng2 - lng1);
            var a = Math.Pow(Math.Sin(dLat / 2), 2) +
                    Math.Cos(ToRad(lat1)) * Math.Cos(ToRad(lat2)) * Math.Pow(Math.Sin(dLng / 2), 2);
            return 2 * R * Math.Asin(Math.Min(1, Math.Sqrt(a)));
        }
    }
}
