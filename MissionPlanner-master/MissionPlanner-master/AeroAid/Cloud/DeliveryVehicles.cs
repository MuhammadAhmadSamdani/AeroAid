using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using log4net;
using MissionPlanner.AeroAid.Branding;
using MissionPlanner.AeroAid.Flight;
using MissionPlanner.AeroAid.Telemetry;
using MissionPlanner.ArduPilot;
using MissionPlanner.Utilities;

namespace MissionPlanner.AeroAid.Cloud
{
    /// <summary>
    /// The aircraft side of a cloud delivery. Commands only ever come from explicit operator actions on this Ground
    /// Station; a website request can never reach these methods by itself.
    /// </summary>
    public interface IDeliveryVehicle
    {
        /// <summary>True for the simulated aircraft (nothing reaches a real drone).</summary>
        bool IsSimulated { get; }

        TelemetrySnapshot Capture();

        /// <summary>Current mission item (MISSION_CURRENT seq).</summary>
        int CurrentMissionItem();

        /// <summary>Operator confirmation dialog (UI thread). Movement is stopped before it is shown.</summary>
        bool Confirm(string title, string text);

        /// <summary>Uploads and verifies the mission; null on success, otherwise the error.</summary>
        Task<string> UploadMission(List<Locationwp> items);

        Task<bool> SetMode(string mode);

        /// <summary>Arms through the normal ArduPilot pre-arm checks (never forced).</summary>
        Task<bool> Arm();

        Task<bool> Disarm();

        /// <summary>MAV_CMD_MISSION_START; true when the vehicle accepts it.</summary>
        Task<bool> StartMission();

        Task<bool> ReturnToLaunch();

        string LastVehicleMessage();
    }

    /// <summary>
    /// The delivery mission uploaded to the flight controller. These are standard ArduPilot mission items, so the
    /// mission is visible and editable in the Mission Planner "Plan" screen like any other:
    ///   0 home (set by the vehicle)
    ///   1 TAKEOFF to cruise altitude
    ///   2 WAYPOINT over the destination at cruise altitude
    ///   3 WAYPOINT descend to the drop altitude and hover (hand-over)
    ///   4 WAYPOINT climb back to cruise altitude
    ///   5 RETURN_TO_LAUNCH (the vehicle's own RTL behaviour/parameters: RTL_ALT, landing, failsafes)
    /// </summary>
    public static class DeliveryMission
    {
        public const int SeqTakeoff = 1;
        public const int SeqOutbound = 2;
        public const int SeqDrop = 3;
        public const int SeqClimb = 4;
        public const int SeqRtl = 5;
        public const int Count = 6;

        private const byte FrameGlobal = (byte)MAVLink.MAV_FRAME.GLOBAL;
        private const byte FrameRelative = (byte)MAVLink.MAV_FRAME.GLOBAL_RELATIVE_ALT;

        public static List<Locationwp> Build(double homeLat, double homeLng, double targetLat, double targetLng,
            double cruiseAlt, double dropAlt, int hoverSeconds)
        {
            Locationwp Item(MAVLink.MAV_CMD cmd, double lat, double lng, double alt, float p1 = 0, byte frame = FrameRelative) =>
                new Locationwp { id = (ushort)cmd, lat = lat, lng = lng, alt = (float)alt, p1 = p1, frame = frame };

            return new List<Locationwp>
            {
                Item(MAVLink.MAV_CMD.WAYPOINT, homeLat, homeLng, 0, 0, FrameGlobal),
                Item(MAVLink.MAV_CMD.TAKEOFF, homeLat, homeLng, cruiseAlt),
                Item(MAVLink.MAV_CMD.WAYPOINT, targetLat, targetLng, cruiseAlt),
                Item(MAVLink.MAV_CMD.WAYPOINT, targetLat, targetLng, dropAlt, hoverSeconds),
                Item(MAVLink.MAV_CMD.WAYPOINT, targetLat, targetLng, cruiseAlt),
                Item(MAVLink.MAV_CMD.RETURN_TO_LAUNCH, 0, 0, 0),
            };
        }
    }

    /// <summary>
    /// The real aircraft: the existing MainV2.comPort link through the AeroAid FlightControlManager (never forces
    /// arming, verifies mode changes from the heartbeat) and the stock Mission Planner mission upload/download.
    /// </summary>
    public sealed class MavlinkDeliveryVehicle : IDeliveryVehicle
    {
        private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);
        private static FlightControlManager Fc => FlightControlManager.Instance;

        public bool IsSimulated => false;

        public TelemetrySnapshot Capture() => TelemetryManager.Capture();

        public int CurrentMissionItem()
        {
            try
            {
                return (int)MainV2.comPort.MAV.cs.wpno;
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>Operator confirmation; defaults to the app's dialog. Replaced only by SITL tests.</summary>
        public Func<string, string, bool> ConfirmHandler { get; set; }

        public bool Confirm(string title, string text) => ConfirmHandler != null ? ConfirmHandler(title, text) : FlightActions.Confirm(title, text);

        public async Task<string> UploadMission(List<Locationwp> items)
        {
            try
            {
                var port = MainV2.comPort;
                var t = TelemetryManager.Capture();
                if (!t.HasHeartbeat) return "no vehicle connected";
                await mav_mission.upload(port, (byte)t.SysId, t.CompId, MAVLink.MAV_MISSION_TYPE.MISSION, items).ConfigureAwait(true);
                // read back so a partially accepted mission is never flown
                var back = await mav_mission.download(port, (byte)t.SysId, t.CompId, MAVLink.MAV_MISSION_TYPE.MISSION).ConfigureAwait(true);
                if (back == null || back.Count != items.Count)
                    return $"the vehicle reports {back?.Count ?? 0} mission items instead of {items.Count}";
                for (var i = 1; i < items.Count; i++)
                {
                    if (back[i].id != items[i].id)
                        return $"mission item {i} was stored as command {back[i].id} instead of {items[i].id}";
                    if (items[i].id == (ushort)MAVLink.MAV_CMD.WAYPOINT &&
                        (Math.Abs(back[i].lat - items[i].lat) > 1e-5 || Math.Abs(back[i].lng - items[i].lng) > 1e-5))
                        return $"mission item {i} position does not match after upload";
                }

                return null;
            }
            catch (Exception ex)
            {
                log.Warn("Delivery mission upload failed", ex);
                return ex.Message;
            }
        }

        public Task<bool> SetMode(string mode) => Fc.SetModeAsync(mode);

        public Task<bool> Arm() => Fc.ArmAsync();

        public Task<bool> Disarm() => Fc.DisarmAsync();

        public async Task<bool> StartMission()
        {
            var t = TelemetryManager.Capture();
            if (!t.HasHeartbeat) return false;
            try
            {
                return await MainV2.comPort.doCommandAsync((byte)t.SysId, t.CompId, MAVLink.MAV_CMD.MISSION_START,
                    0, 0, 0, 0, 0, 0, 0).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                log.Warn("MISSION_START failed", ex);
                return false;
            }
        }

        public Task<bool> ReturnToLaunch() => Fc.ReturnToLaunchAsync();

        public string LastVehicleMessage()
        {
            var t = TelemetryManager.Capture();
            var m = t.Messages?.OrderByDescending(x => x.time).FirstOrDefault().message;
            return string.IsNullOrEmpty(t.LastHighMessage) ? (m ?? "") : t.LastHighMessage;
        }
    }

    /// <summary>
    /// SIMULATION ONLY - an in-memory hexacopter that flies the uploaded delivery mission kinematically. It has no
    /// reference to MainV2.comPort or any MAVLink link, so nothing it does can reach a physical aircraft.
    /// </summary>
    public sealed class SimulatedDeliveryVehicle : IDeliveryVehicle, IDisposable
    {
        private readonly object sync = new object();
        private readonly Timer timer;
        private readonly double homeLat, homeLng;
        private List<Locationwp> mission;
        private double lat, lng, alt, heading, speed, climb;
        private double voltage = 25.2; // 6S
        private bool armed;
        private string mode = "LOITER";
        private int seq;
        private double hoverLeft;
        private bool connected = true;
        private string lastMessage = "";
        private DateTime lastTick = DateTime.UtcNow;

        public SimulatedDeliveryVehicle(double homeLat, double homeLng, double speedMs = 12, double climbMs = 3, double timeScale = 1)
        {
            this.homeLat = lat = homeLat;
            this.homeLng = lng = homeLng;
            SpeedMs = speedMs;
            ClimbMs = climbMs;
            TimeScale = timeScale;
            timer = new Timer(_ => Step(), null, 100, 100);
        }

        public double SpeedMs { get; set; }
        public double ClimbMs { get; set; }
        /// <summary>Speeds up simulated time (automated tests).</summary>
        public double TimeScale { get; set; }
        /// <summary>Simulated confirmation answer (tests); the app shows a real dialog.</summary>
        public Func<string, string, bool> ConfirmHandler { get; set; }
        public bool IsSimulated => true;

        /// <summary>Simulates losing / regaining the telemetry link to the aircraft.</summary>
        public bool LinkConnected
        {
            get { lock (sync) return connected; }
            set { lock (sync) connected = value; }
        }

        /// <summary>Forces a failsafe-style RTL (tests the "returned before delivery" path).</summary>
        public void TriggerFailsafeRtl()
        {
            lock (sync)
            {
                mode = "RTL";
                lastMessage = "SIM: battery failsafe";
            }
        }

        public TelemetrySnapshot Capture()
        {
            lock (sync)
            {
                var t = new TelemetrySnapshot
                {
                    Connected = connected,
                    LinkAgeSeconds = connected ? 0.2 : double.PositiveInfinity,
                    LinkQualityPercent = connected ? 100 : -1,
                    SysId = 1,
                    CompId = 1,
                    PortName = "SIMULATOR",
                    VehicleType = "Hexarotor (simulated)",
                    Firmware = Firmwares.ArduCopter2,
                    IsCopter = true,
                    Mode = mode,
                    Armed = armed,
                    Landed = !armed && alt < 0.2,
                    LandedState = armed ? (alt > 0.2 ? 2 : 1) : 1,
                    BatteryVoltage = voltage,
                    BatteryPercent = (int)Math.Max(0, Math.Min(100, Math.Round((voltage - 19.8) / (25.2 - 19.8) * 100))),
                    GpsFix = 3,
                    Satellites = 14,
                    Hdop = 0.8,
                    Lat = lat,
                    Lng = lng,
                    AltRelative = alt,
                    GroundSpeed = speed,
                    Heading = heading,
                    Yaw = heading,
                    ClimbRate = climb,
                    DistToHome = Geo.DistanceM(lat, lng, homeLat, homeLng),
                    EkfVariance = 0.05,
                    PrearmOk = true,
                    LastHighMessage = lastMessage,
                    FirmwareVersion = "ArduCopter SIM"
                };
                return t;
            }
        }

        public int CurrentMissionItem()
        {
            lock (sync) return seq;
        }

        public bool Confirm(string title, string text) =>
            ConfirmHandler != null ? ConfirmHandler(title, text) : FlightActions.Confirm(title, "[SIMULATION]\n\n" + text);

        public Task<string> UploadMission(List<Locationwp> items)
        {
            lock (sync)
            {
                if (!connected) return Task.FromResult("no vehicle connected (simulator link off)");
                mission = items.Select(i => i).ToList();
                seq = 0;
            }

            return Task.FromResult<string>(null);
        }

        public Task<bool> SetMode(string m)
        {
            lock (sync)
            {
                if (!connected) return Task.FromResult(false);
                mode = m.ToUpperInvariant();
                return Task.FromResult(true);
            }
        }

        public Task<bool> Arm()
        {
            lock (sync)
            {
                if (!connected) return Task.FromResult(false);
                armed = true;
                return Task.FromResult(true);
            }
        }

        public Task<bool> Disarm()
        {
            lock (sync)
            {
                if (alt > 0.5) return Task.FromResult(false);
                armed = false;
                return Task.FromResult(true);
            }
        }

        public Task<bool> StartMission()
        {
            lock (sync)
            {
                if (!connected || !armed || mission == null || mode != "AUTO") return Task.FromResult(false);
                seq = DeliveryMission.SeqTakeoff;
                hoverLeft = mission[DeliveryMission.SeqDrop].p1;
                return Task.FromResult(true);
            }
        }

        public Task<bool> ReturnToLaunch() => SetMode("RTL");

        public string LastVehicleMessage()
        {
            lock (sync) return lastMessage;
        }

        private void Step()
        {
            lock (sync)
            {
                var nowT = DateTime.UtcNow;
                var dt = Math.Min(1.0, (nowT - lastTick).TotalSeconds) * TimeScale;
                lastTick = nowT;
                climb = 0;
                speed = 0;
                if (!armed) return;
                voltage = Math.Max(19.8, voltage - 0.002 * dt);

                if (mode == "RTL" || mode == "LAND")
                {
                    var target = mode == "RTL" ? Tuple.Create(homeLat, homeLng) : Tuple.Create(lat, lng);
                    if (mode == "RTL" && Geo.DistanceM(lat, lng, homeLat, homeLng) > 1)
                    {
                        if (alt < 15) Climb(15, dt);
                        else Fly(target.Item1, target.Item2, dt);
                    }
                    else if (Climb(0, dt))
                    {
                        armed = false;
                        mode = "LAND".Equals(mode) ? "LAND" : "RTL";
                        lastMessage = "SIM: landed, disarmed";
                    }

                    return;
                }

                if (mode != "AUTO" || mission == null || seq == 0) return;
                var item = mission[Math.Min(seq, mission.Count - 1)];
                switch (seq)
                {
                    case DeliveryMission.SeqTakeoff:
                        if (Climb(item.alt, dt)) seq++;
                        break;
                    case DeliveryMission.SeqOutbound:
                    case DeliveryMission.SeqClimb:
                        if (Climb(item.alt, dt) && Fly(item.lat, item.lng, dt)) seq++;
                        break;
                    case DeliveryMission.SeqDrop:
                        if (Fly(item.lat, item.lng, dt) && Climb(item.alt, dt))
                        {
                            hoverLeft -= dt;
                            if (hoverLeft <= 0) seq++;
                        }

                        break;
                    default:
                        mode = "RTL";
                        lastMessage = "SIM: mission complete, RTL";
                        break;
                }
            }
        }

        private bool Climb(double target, double dt)
        {
            var d = target - alt;
            var step = ClimbMs * dt;
            if (Math.Abs(d) <= step)
            {
                alt = target;
                return true;
            }

            alt += Math.Sign(d) * step;
            climb = Math.Sign(d) * ClimbMs;
            return false;
        }

        private bool Fly(double tlat, double tlng, double dt)
        {
            var d = Geo.DistanceM(lat, lng, tlat, tlng);
            var step = SpeedMs * dt;
            if (d <= Math.Max(step, 0.5))
            {
                lat = tlat;
                lng = tlng;
                return true;
            }

            heading = Geo.BearingDeg(lat, lng, tlat, tlng);
            Geo.Offset(lat, lng, heading, step, out lat, out lng);
            speed = SpeedMs;
            return false;
        }

        public void Dispose() => timer.Dispose();
    }

    /// <summary>Tells operators which aircraft a cloud delivery would use.</summary>
    public static class VehicleDescription
    {
        public static string Of(IDeliveryVehicle v) =>
            v == null ? "none" : v.IsSimulated ? "Simulated hexacopter (no real aircraft)" : "Connected MAVLink vehicle (" + BrandingManager.AppName + ")";
    }
}
