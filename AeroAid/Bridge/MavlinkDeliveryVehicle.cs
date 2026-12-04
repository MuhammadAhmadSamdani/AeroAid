using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using log4net;
using MissionPlanner.AeroAid.Branding;
using MissionPlanner.AeroAid.Flight;
using MissionPlanner.AeroAid.Telemetry;
using MissionPlanner.ArduPilot;
using MissionPlanner.Utilities;

namespace MissionPlanner.AeroAid.Bridge
{
    /// <summary>
    /// The real vehicle: the existing MainV2.comPort link through the AeroAid FlightControlManager (which never
    /// forces arming and verifies every mode change from the heartbeat) and the stock Mission Planner mission upload.
    /// </summary>
    public sealed class MavlinkDeliveryVehicle : IDeliveryVehicle
    {
        private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);
        private static FlightControlManager Fc => FlightControlManager.Instance;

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

        public bool Confirm(string title, string text) => FlightActions.Confirm(title, text);

        public void Notify(string title, string text) =>
            CustomMessageBox.Show(text, BrandingManager.AppName + " - " + title);

        public async Task<string> UploadMission(List<Locationwp> items)
        {
            try
            {
                var port = MainV2.comPort;
                var t = TelemetryManager.Capture();
                if (!t.HasHeartbeat) return "no vehicle connected";
                await mav_mission.upload(port, t.SysId, t.CompId, MAVLink.MAV_MISSION_TYPE.MISSION, items).ConfigureAwait(true);
                // read back the count so a partially accepted mission is never flown
                var back = await mav_mission.download(port, t.SysId, t.CompId, MAVLink.MAV_MISSION_TYPE.MISSION).ConfigureAwait(true);
                if (back == null || back.Count != items.Count)
                    return $"the vehicle reports {back?.Count ?? 0} mission items instead of {items.Count}";
                var last = back.Last();
                if (last.id != (ushort)MAVLink.MAV_CMD.RETURN_TO_LAUNCH)
                    return "the uploaded mission does not end with RETURN_TO_LAUNCH";
                // the Plan screen shows the uploaded mission after its next refresh/download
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
                return await MainV2.comPort.doCommandAsync(t.SysId, t.CompId, MAVLink.MAV_CMD.MISSION_START,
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
}
