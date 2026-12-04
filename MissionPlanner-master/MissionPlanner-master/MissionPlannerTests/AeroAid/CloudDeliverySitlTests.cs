using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MissionPlanner.AeroAid.Cloud;

namespace MissionPlanner.AeroAid.Tests
{
    /// <summary>
    /// A complete cloud delivery flown by ArduCopter SITL through the real MAVLink path
    /// (MavlinkDeliveryVehicle → MainV2.comPort / FlightControlManager / mav_mission), with the cloud side faked.
    /// Only the two operator confirmations are answered automatically (and recorded).
    ///
    /// SITL ONLY: runs only when AEROAID_SITL=host:port of a running ArduCopter SITL is set; otherwise Inconclusive.
    /// Start a hexacopter SITL (parameters with FRAME_CLASS 2 - a quad parameter file on the hexa model reports
    /// "Potential Thrust Loss") at the AeroAid home, e.g.
    ///   ArduCopter.exe -M hexa -O 31.5204,74.3587,215,0 -s1 --serial0 tcp:0 --defaults copter-hexa.parm -w
    /// Never point this at a real vehicle.
    /// </summary>
    [TestClass]
    public class CloudDeliverySitlTests
    {
        [TestMethod]
        [Timeout(600000)]
        public async Task CloudDeliveryFlownBySitl()
        {
            var sitl = Environment.GetEnvironmentVariable("AEROAID_SITL");
            if (string.IsNullOrEmpty(sitl))
                Assert.Inconclusive("Set AEROAID_SITL=host:port of a running ArduCopter SITL to run this test.");

            TestEnv.Init();
            VoiceSitlTests.Connect(sitl);
            var dialogs = new List<string>();
            var vehicle = new MavlinkDeliveryVehicle
            {
                ConfirmHandler = (title, text) =>
                {
                    dialogs.Add(title);
                    Console.WriteLine("    [dialog auto-confirmed] " + title);
                    return true;
                }
            };
            var link = new CloudDeliveryWorkflowTests.FakeLink();
            var p = new DeliveryRequestProcessor(vehicle, link, new DeliveryOptions
            {
                CruiseAltitude = 20, DropAltitude = 8, HoverSeconds = 3, MaxRangeM = 3000, AreaRadiusM = 3000,
                MinSatellites = 6, MinBatteryPercent = 30, LaunchWindowMinutes = 10
            });
            p.Log += (l, m) => Console.WriteLine(DateTime.Now.ToString("HH:mm:ss.f") + " " + l.ToUpperInvariant() + " " + m);

            try
            {
                Assert.IsTrue(VoiceSitlTests.WaitFor(t => t.HasHeartbeat && t.IsCopter, 30, "heartbeat"), "no SITL heartbeat");
                Assert.IsTrue(VoiceSitlTests.WaitFor(t => t.GpsFix >= 3 && t.EkfLevel == UI.StatusLevel.Ok && t.PrearmOk == true && t.BatteryPercent > 0, 240,
                    "GPS/EKF/pre-arm ready"), "SITL never became ready");
                // ArduCopter refuses to arm in GUIDED/AUTO until the EKF has an absolute horizontal position
                // (EKF_STATUS_REPORT: ESTIMATOR_POS_HORIZ_ABS set, ESTIMATOR_CONST_POS_MODE clear)
                Assert.IsTrue(VoiceSitlTests.WaitFor(t => (MainV2.comPort.MAV.cs.ekfflags & 16) != 0 && (MainV2.comPort.MAV.cs.ekfflags & 128) == 0, 240,
                    "EKF absolute position"), "EKF never reported an absolute position");
                await Task.Delay(5000);
                var home = vehicle.Capture();
                Assert.IsFalse(home.Armed);

                // a request ~130 m north of the aircraft
                var id = link.Submit("sitl-user", home.Lat + 0.0012, home.Lng);
                p.OnRequestsSnapshot(link.Snapshot());
                await p.ValidateAsync(id);
                p.OnRequestsSnapshot(link.Snapshot());
                Assert.AreEqual(RequestStatus.AwaitingApproval, (string)link.Db[id]["status"], (string)link.Db[id]["message"]);
                Assert.IsFalse(vehicle.Capture().Armed, "validation never touches the aircraft");

                Assert.IsNull(await p.ApproveAsync(id));
                Assert.AreEqual(RequestStatus.Approved, (string)link.Db[id]["status"]);
                Assert.IsFalse(vehicle.Capture().Armed, "approval uploads the mission but does not arm");

                Assert.IsNull(await p.LaunchAsync(id));
                Assert.IsTrue(VoiceSitlTests.WaitFor(t => t.Armed, 10, "armed"), "SITL did not arm");

                var until = DateTime.UtcNow.AddMinutes(6);
                var maxAlt = 0.0;
                while (p.ActiveId != null && DateTime.UtcNow < until)
                {
                    await p.TickAsync();
                    p.OnRequestsSnapshot(link.Snapshot());
                    maxAlt = Math.Max(maxAlt, vehicle.Capture().AltRelative);
                    await Task.Delay(250);
                }

                Assert.IsNull(p.ActiveId, "delivery did not finish: " + string.Join(",", link.History) + " / " + vehicle.LastVehicleMessage());
                CollectionAssert.AreEqual(new[] { "VALIDATING", "AWAITING_APPROVAL", "APPROVED", "IN_PROGRESS", "ARRIVED", "COMPLETED" },
                    link.History.ToArray(), string.Join(",", link.History));
                CollectionAssert.AreEqual(new[] { "Approve delivery", "Launch delivery" }, dialogs.ToArray());
                Assert.IsTrue(link.Events.Contains("MISSION_LAUNCH") && link.Events.Contains("MISSION_LANDED"));
                var end = vehicle.Capture();
                Assert.IsFalse(end.Armed, "landed and disarmed");
                Assert.IsTrue(maxAlt > 15, "climbed to cruise altitude (max " + maxAlt.ToString("0.0") + " m)");
                Assert.IsTrue(end.DistToHome < 10, "returned home (" + end.DistToHome.ToString("0.0") + " m)");
                Console.WriteLine($"SITL delivery OK: {string.Join(" → ", link.History)}; max alt {maxAlt:0.0} m; landed {end.DistToHome:0.0} m from home");
            }
            finally
            {
                VoiceSitlTests.reading = false;
                VoiceSitlTests.reader?.Join(2000);
                try { MainV2.comPort.Close(); } catch { }
            }
        }
    }
}
