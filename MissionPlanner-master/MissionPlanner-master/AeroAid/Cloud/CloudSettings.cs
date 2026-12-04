using System;
using System.IO;
using System.Reflection;
using log4net;
using MissionPlanner.Utilities;
using Newtonsoft.Json.Linq;

namespace MissionPlanner.AeroAid.Cloud
{
    /// <summary>
    /// Cloud configuration, stored in the Mission Planner settings file under "aeroaid.cloud.*".
    /// <list type="bullet">
    /// <item>The Firebase Web API key / database URL are the public client configuration of project aeroaid-6dce2 (the
    /// same values the website ships in its JavaScript). They identify the project; they grant nothing by themselves -
    /// access is controlled by Firebase Authentication + the database security rules.</item>
    /// <item>The station account password is never stored. Only the Firebase refresh token is kept, encrypted with
    /// Windows DPAPI for the current Windows user.</item>
    /// <item>No service-account / admin key is used or accepted anywhere in the Ground Station.</item>
    /// </list>
    /// Values can also be provided by an <c>aeroaid-cloud.json</c> file (see tools/cloud/aeroaid-cloud.example.json)
    /// placed in the Mission Planner user-data folder or next to the executable; it is imported at start-up.
    /// </summary>
    public static class CloudSettings
    {
        private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);
        private const string P = "cloud.";

        public const string DefaultProjectId = "aeroaid-6dce2";
        public const string DefaultDatabaseUrl = "https://aeroaid-6dce2-default-rtdb.asia-southeast1.firebasedatabase.app";
        // public Firebase web client key (not a secret - see the class comment)
        public const string DefaultApiKey = "AIzaSyC74GSeGVESPzO1Yn8x5dJRdmFgSqbjq9Q";
        public const string ConfigFileName = "aeroaid-cloud.json";
        // production deployment of the AeroAid web app (Vercel)
        public const string DefaultWebsiteUrl = "https://aeroaid-webite.vercel.app";

        public static string ApiKey
        {
            get => AeroSettings.GetString(P + "api_key", DefaultApiKey).Trim();
            set => AeroSettings.SetString(P + "api_key", (value ?? "").Trim());
        }

        public static string DatabaseUrl
        {
            get => AeroSettings.GetString(P + "database_url", DefaultDatabaseUrl).Trim().TrimEnd('/');
            set => AeroSettings.SetString(P + "database_url", (value ?? "").Trim().TrimEnd('/'));
        }

        public static string ProjectId
        {
            get => AeroSettings.GetString(P + "project_id", DefaultProjectId).Trim();
            set => AeroSettings.SetString(P + "project_id", (value ?? "").Trim());
        }

        public static string StationId
        {
            get => AeroSettings.GetString(P + "station_id", CloudProtocol.DefaultStationId).Trim().ToLowerInvariant();
            set => AeroSettings.SetString(P + "station_id", (value ?? "").Trim().ToLowerInvariant());
        }

        public static string StationName
        {
            get => AeroSettings.GetString(P + "station_name", "AeroAid Ground Station");
            set => AeroSettings.SetString(P + "station_name", value);
        }

        /// <summary>Public URL of the AeroAid web app (Vercel), copied for requesters.</summary>
        public static string WebsiteUrl
        {
            get => AeroSettings.GetString(P + "website_url", DefaultWebsiteUrl).Trim();
            set => AeroSettings.SetString(P + "website_url", (value ?? "").Trim());
        }

        public static string Email
        {
            get => AeroSettings.GetString(P + "email", "").Trim();
            set => AeroSettings.SetString(P + "email", (value ?? "").Trim());
        }

        /// <summary>Firebase refresh token of the station account (DPAPI-encrypted at rest).</summary>
        public static string RefreshToken
        {
            get => AeroSettings.GetSecret(P + "refresh_token");
            set => AeroSettings.SetSecret(P + "refresh_token", value);
        }

        /// <summary>Connect to Firebase automatically at start-up when a saved sign-in exists.</summary>
        public static bool AutoConnect
        {
            get => AeroSettings.GetBool(P + "auto_connect", true);
            set => AeroSettings.SetBool(P + "auto_connect", value);
        }

        /// <summary>
        /// Simulation mode: a simulated aircraft replaces the MAVLink vehicle, nothing is ever sent to a real drone,
        /// and only "sim-*" station IDs are accepted (presence.simulated = true).
        /// </summary>
        public static bool SimulationMode
        {
            get => AeroSettings.GetBool(P + "simulation", false);
            set => AeroSettings.SetBool(P + "simulation", value);
        }

        public static double SimHomeLat
        {
            get => AeroSettings.GetDouble(P + "sim_home_lat", 31.5204, -90, 90);
            set => AeroSettings.SetDouble(P + "sim_home_lat", value);
        }

        public static double SimHomeLng
        {
            get => AeroSettings.GetDouble(P + "sim_home_lng", 74.3587, -180, 180);
            set => AeroSettings.SetDouble(P + "sim_home_lng", value);
        }

        // ---------------- operating area ----------------

        /// <summary>Use a fixed operating-area centre (otherwise the drone's current position is the centre).</summary>
        public static bool AreaFixedCentre
        {
            get => AeroSettings.GetBool(P + "area_fixed", false);
            set => AeroSettings.SetBool(P + "area_fixed", value);
        }

        public static double AreaCentreLat
        {
            get => AeroSettings.GetDouble(P + "area_lat", 0, -90, 90);
            set => AeroSettings.SetDouble(P + "area_lat", value);
        }

        public static double AreaCentreLng
        {
            get => AeroSettings.GetDouble(P + "area_lng", 0, -180, 180);
            set => AeroSettings.SetDouble(P + "area_lng", value);
        }

        /// <summary>Destinations farther than this from the area centre are rejected.</summary>
        public static double AreaRadiusM
        {
            get => AeroSettings.GetDouble(P + "area_radius_m", 3000, 50, 20000);
            set => AeroSettings.SetDouble(P + "area_radius_m", value);
        }

        /// <summary>Hard limit on the distance between the drone and the destination (checked again at approval).</summary>
        public static double MaxRangeM
        {
            get => AeroSettings.GetDouble(P + "max_range_m", 3000, 50, 20000);
            set => AeroSettings.SetDouble(P + "max_range_m", value);
        }

        // ---------------- delivery mission ----------------

        public static double CruiseAltitude
        {
            get => Math.Min(AeroSettings.GetDouble(P + "cruise_alt", 30, 5, 120), AeroSettings.HardMaxAltitude);
            set => AeroSettings.SetDouble(P + "cruise_alt", value);
        }

        public static double DropAltitude
        {
            get => AeroSettings.GetDouble(P + "drop_alt", 10, 2, 60);
            set => AeroSettings.SetDouble(P + "drop_alt", value);
        }

        public static int HoverSeconds
        {
            get => AeroSettings.GetInt(P + "hover_s", 20, 0, 300);
            set => AeroSettings.SetInt(P + "hover_s", value);
        }

        /// <summary>An approved delivery must be launched within this time, otherwise it is failed (never started late).</summary>
        public static int LaunchWindowMinutes
        {
            get => AeroSettings.GetInt(P + "launch_window_min", 10, 1, 60);
            set => AeroSettings.SetInt(P + "launch_window_min", value);
        }

        public static int TelemetryIntervalMs
        {
            get => AeroSettings.GetInt(P + "telemetry_ms", 1000, 500, 10000);
            set => AeroSettings.SetInt(P + "telemetry_ms", value);
        }

        public static int HeartbeatIntervalMs
        {
            get => AeroSettings.GetInt(P + "heartbeat_ms", 5000, 2000, 20000);
            set => AeroSettings.SetInt(P + "heartbeat_ms", value);
        }

        /// <summary>Returns a problem with the configuration, or null when it can be used.</summary>
        public static string Validate()
        {
            if (string.IsNullOrEmpty(ApiKey)) return "Firebase Web API key is not set.";
            if (!Uri.TryCreate(DatabaseUrl, UriKind.Absolute, out var u) || u.Scheme != "https")
                return "Firebase database URL must be an https:// URL.";
            if (!CloudProtocol.IsValidStationId(StationId))
                return "Station ID must be 3-32 lower-case letters, digits or '-' (e.g. aeroaid-01).";
            if (SimulationMode && !CloudProtocol.IsSimulatorStation(StationId))
                return "Simulation mode only runs on a simulator station ID starting with \"sim-\" (e.g. sim-01), never on " +
                       StationId + ".";
            if (DropAltitude >= CruiseAltitude) return "Drop altitude must be below the cruise altitude.";
            return null;
        }

        /// <summary>Imports aeroaid-cloud.json (user-data folder first, then the executable folder) if present.</summary>
        public static void ImportConfigFile()
        {
            foreach (var dir in new[] { Settings.GetUserDataDirectory(), Settings.GetRunningDirectory() })
            {
                try
                {
                    var f = Path.Combine(dir ?? "", ConfigFileName);
                    if (!File.Exists(f)) continue;
                    var j = JObject.Parse(File.ReadAllText(f));
                    ApplyJson(j);
                    log.Info("Imported cloud configuration from " + f);
                    return;
                }
                catch (Exception ex)
                {
                    log.Warn("Could not import " + ConfigFileName + " from " + dir, ex);
                }
            }
        }

        public static void ApplyJson(JObject j)
        {
            if (j == null) return;
            foreach (var secretName in new[] { "privateKey", "private_key", "serviceAccount", "password", "refreshToken" })
                if (j[secretName] != null)
                    throw new InvalidOperationException("The cloud configuration file must not contain '" + secretName +
                                                        "'. Sign in from the Cloud Connection page instead.");
            string S(string k) => j[k]?.Type == JTokenType.String ? (string)j[k] : null;
            if (S("apiKey") != null) ApiKey = S("apiKey");
            if (S("databaseURL") != null) DatabaseUrl = S("databaseURL");
            if (S("projectId") != null) ProjectId = S("projectId");
            if (S("stationId") != null) StationId = S("stationId");
            if (S("stationName") != null) StationName = S("stationName");
            if (S("websiteUrl") != null) WebsiteUrl = S("websiteUrl");
            if (S("email") != null) Email = S("email");
        }
    }
}
