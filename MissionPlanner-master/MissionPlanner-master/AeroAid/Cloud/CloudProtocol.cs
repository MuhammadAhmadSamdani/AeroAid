using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace MissionPlanner.AeroAid.Cloud
{
    /// <summary>
    /// AeroAid Cloud Protocol v1 - the shared Firebase Realtime Database contract between this Ground Station and the
    /// AeroAid web app. Keep in sync with CLOUD_PROTOCOL.md and with src/lib/protocol.js + database.rules.json in the
    /// website repository.
    /// </summary>
    public static class CloudProtocol
    {
        public const int ProtocolVersion = 1;
        public const string Root = "aeroaid/v1/stations";
        public const string DefaultStationId = "aeroaid-01";

        /// <summary>Request lifetime the web app uses (the security rules accept at most 15 minutes).</summary>
        public const long RequestTtlMs = 10 * 60 * 1000;
        public const long MaxRequestTtlMs = 15 * 60 * 1000;
        /// <summary>Clock skew tolerated between the web app's createdAt (server time) and this station.</summary>
        public const long MaxClockSkewMs = 60 * 1000;
        /// <summary>The web app shows telemetry older than this as stale.</summary>
        public const long TelemetryStaleMs = 5000;
        /// <summary>The web app shows the station offline when lastSeen is older than this.</summary>
        public const long PresenceStaleMs = 30000;
        /// <summary>The rules only accept new requests while presence.lastSeen is younger than this.</summary>
        public const long PresenceAcceptMs = 60000;
        public const double AccuracyWarnM = 50;
        public const double AccuracyMaxM = 500;

        public static readonly Regex StationIdRe = new Regex("^[a-z0-9][a-z0-9-]{2,31}$", RegexOptions.CultureInvariant);
        public static readonly Regex RequestIdRe = new Regex("^[A-Za-z0-9_-]{8,40}$", RegexOptions.CultureInvariant);
        public static readonly Regex PairingCodeRe = new Regex("^[A-Z0-9]{8}$", RegexOptions.CultureInvariant);
        public static readonly Regex SimStationRe = new Regex("^sim-[a-z0-9-]{1,28}$", RegexOptions.CultureInvariant);

        public static bool IsValidStationId(string id) => !string.IsNullOrEmpty(id) && StationIdRe.IsMatch(id);
        public static bool IsSimulatorStation(string id) => !string.IsNullOrEmpty(id) && SimStationRe.IsMatch(id);

        public static string Station(string sid) => Root + "/" + sid;
        public static string Owner(string sid) => Station(sid) + "/owner";
        public static string Presence(string sid) => Station(sid) + "/presence";
        public static string Telemetry(string sid) => Station(sid) + "/telemetry";
        public static string Mission(string sid) => Station(sid) + "/mission";
        public static string Requests(string sid) => Station(sid) + "/requests";
        public static string Request(string sid, string rid) => Requests(sid) + "/" + rid;
        public static string Events(string sid) => Station(sid) + "/events";
        public static string Event(string sid, string eid) => Events(sid) + "/" + eid;
        public static string Clients(string sid) => Station(sid) + "/clients";
        public static string Client(string sid, string uid) => Clients(sid) + "/" + uid;
        public static string PairingCodes(string sid) => Station(sid) + "/pairingCodes";
        public static string BlockedClients(string sid) => Station(sid) + "/blockedClients";
    }

    /// <summary>Delivery request statuses (string values are the wire format).</summary>
    public static class RequestStatus
    {
        public const string Pending = "PENDING";
        public const string Validating = "VALIDATING";
        public const string AwaitingApproval = "AWAITING_APPROVAL";
        public const string Approved = "APPROVED";
        public const string Rejected = "REJECTED";
        public const string InProgress = "IN_PROGRESS";
        public const string Arrived = "ARRIVED";
        public const string Completed = "COMPLETED";
        public const string Failed = "FAILED";
        public const string Cancelled = "CANCELLED";
        public const string Expired = "EXPIRED";

        public static readonly string[] All =
        {
            Pending, Validating, AwaitingApproval, Approved, Rejected, InProgress, Arrived, Completed, Failed, Cancelled,
            Expired
        };

        private static readonly HashSet<string> Terminal = new HashSet<string> { Rejected, Completed, Failed, Cancelled, Expired };
        private static readonly HashSet<string> PreApproval = new HashSet<string> { Pending, Validating, AwaitingApproval };
        private static readonly HashSet<string> Flying = new HashSet<string> { InProgress, Arrived };

        public static bool IsKnown(string s) => Array.IndexOf(All, s) >= 0;
        public static bool IsTerminal(string s) => s != null && Terminal.Contains(s);

        /// <summary>Statuses the requester can still cancel and that expire at expiresAt.</summary>
        public static bool IsPreApproval(string s) => s != null && PreApproval.Contains(s);

        public static bool IsFlying(string s) => s != null && Flying.Contains(s);

        public static string Label(string s)
        {
            switch (s)
            {
                case Pending: return "Submitted";
                case Validating: return "Validating";
                case AwaitingApproval: return "Awaiting approval";
                case Approved: return "Approved";
                case Rejected: return "Rejected";
                case InProgress: return "En route";
                case Arrived: return "Arrived";
                case Completed: return "Completed";
                case Failed: return "Failed";
                case Cancelled: return "Cancelled";
                case Expired: return "Expired";
                default: return s ?? "--";
            }
        }
    }

    /// <summary>Value of telemetry.missionStatus (at most 32 characters).</summary>
    public static class MissionStatus
    {
        public const string Idle = "IDLE";
        public const string AwaitingApproval = "AWAITING_APPROVAL";
        public const string Approved = "APPROVED";
        public const string Takeoff = "TAKEOFF";
        public const string EnRoute = "EN_ROUTE";
        public const string Arrived = "ARRIVED";
        public const string Delivering = "DELIVERING";
        public const string Returning = "RETURNING";
        public const string Aborted = "ABORTED";
    }

    /// <summary>Firebase server-value placeholders.</summary>
    public static class ServerValue
    {
        public static Newtonsoft.Json.Linq.JObject Timestamp => new Newtonsoft.Json.Linq.JObject { [".sv"] = "timestamp" };
    }

    /// <summary>
    /// Firebase-compatible push IDs: 8 characters of millisecond time + 12 random characters, so keys sort
    /// chronologically (same algorithm as the JavaScript SDK's push()).
    /// </summary>
    public static class PushId
    {
        private const string Chars = "-0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ_abcdefghijklmnopqrstuvwxyz";
        private static readonly object sync = new object();
        private static readonly RandomNumberGenerator rng = RandomNumberGenerator.Create();
        private static long lastTime;
        private static readonly int[] lastRand = new int[12];

        public static string Next(long nowMs)
        {
            lock (sync)
            {
                var duplicate = nowMs == lastTime;
                lastTime = nowMs;
                var sb = new StringBuilder(20);
                var t = nowMs;
                var timeChars = new char[8];
                for (var i = 7; i >= 0; i--)
                {
                    timeChars[i] = Chars[(int)(t % 64)];
                    t /= 64;
                }

                sb.Append(timeChars);
                if (!duplicate)
                {
                    var bytes = new byte[12];
                    rng.GetBytes(bytes);
                    for (var i = 0; i < 12; i++)
                        lastRand[i] = bytes[i] % 64;
                }
                else
                {
                    // same millisecond: increment the random part so keys stay unique and ordered
                    int i;
                    for (i = 11; i >= 0 && lastRand[i] == 63; i--)
                        lastRand[i] = 0;
                    if (i >= 0) lastRand[i]++;
                }

                for (var i = 0; i < 12; i++)
                    sb.Append(Chars[lastRand[i]]);
                return sb.ToString();
            }
        }
    }

    /// <summary>One-time pairing codes shown on the Ground Station (no 0/O/1/I to avoid misreading).</summary>
    public static class PairingCode
    {
        public const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        public const long LifetimeMs = 10 * 60 * 1000;

        public static string New()
        {
            var bytes = new byte[8];
            using (var r = RandomNumberGenerator.Create())
                r.GetBytes(bytes);
            var sb = new StringBuilder(8);
            foreach (var b in bytes)
                sb.Append(Alphabet[b % Alphabet.Length]);
            return sb.ToString();
        }

        public static string Format(string code) =>
            code != null && code.Length == 8 ? code.Substring(0, 4) + "-" + code.Substring(4) : code;
    }

    public static class Geo
    {
        /// <summary>Great-circle distance in metres (same formula as the web app).</summary>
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

        public static double BearingDeg(double lat1, double lng1, double lat2, double lng2)
        {
            double ToRad(double d) => d * Math.PI / 180;
            var y = Math.Sin(ToRad(lng2 - lng1)) * Math.Cos(ToRad(lat2));
            var x = Math.Cos(ToRad(lat1)) * Math.Sin(ToRad(lat2)) -
                    Math.Sin(ToRad(lat1)) * Math.Cos(ToRad(lat2)) * Math.Cos(ToRad(lng2 - lng1));
            return (Math.Atan2(y, x) * 180 / Math.PI + 360) % 360;
        }

        /// <summary>Moves a point by <paramref name="distanceM"/> along <paramref name="bearingDeg"/>.</summary>
        public static void Offset(double lat, double lng, double bearingDeg, double distanceM, out double outLat, out double outLng)
        {
            const double R = 6371008.8;
            double ToRad(double x) => x * Math.PI / 180;
            var d = distanceM / R;
            var b = ToRad(bearingDeg);
            var la = ToRad(lat);
            var lo = ToRad(lng);
            var la2 = Math.Asin(Math.Sin(la) * Math.Cos(d) + Math.Cos(la) * Math.Sin(d) * Math.Cos(b));
            var lo2 = lo + Math.Atan2(Math.Sin(b) * Math.Sin(d) * Math.Cos(la), Math.Cos(d) - Math.Sin(la) * Math.Sin(la2));
            outLat = la2 * 180 / Math.PI;
            outLng = ((lo2 * 180 / Math.PI) + 540) % 360 - 180;
        }

        public static bool IsValidLatLng(double lat, double lng) =>
            !double.IsNaN(lat) && !double.IsNaN(lng) && !double.IsInfinity(lat) && !double.IsInfinity(lng) &&
            lat >= -90 && lat <= 90 && lng >= -180 && lng <= 180;
    }
}
