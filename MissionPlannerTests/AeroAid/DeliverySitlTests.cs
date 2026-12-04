using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MissionPlanner.AeroAid.Bridge;
using MissionPlanner.AeroAid.Telemetry;
using MissionPlanner.Comms;
using MissionPlanner.Utilities;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;

namespace MissionPlanner.AeroAid.Tests
{
    /// <summary>
    /// Full delivery flown by ArduCopter SITL through the real bridge vehicle (MainV2.comPort, FlightControlManager,
    /// stock mission upload): authorise (upload) -> launch (GUIDED, arm with pre-arm checks, AUTO, MISSION_START)
    /// -> progress from the mission sequence -> landed. SITL ONLY: runs when AEROAID_SITL=host:port of a running
    /// ArduCopter SITL (e.g. 127.0.0.1:5760); skipped otherwise. Never point it at a real aircraft.
    /// </summary>
    [TestClass]
    public class DeliverySitlTests
    {
        private sealed class AutoConfirmVehicle : IDeliveryVehicle
        {
            private readonly MavlinkDeliveryVehicle real = new MavlinkDeliveryVehicle();
            public TelemetrySnapshot Capture() => real.Capture();
            public int CurrentMissionItem() => real.CurrentMissionItem();

            public bool Confirm(string title, string text)
            {
                Log("[confirm] " + title);
                return true;
            }

            public void Notify(string title, string text) => Log("[notify] " + title + ": " + text);
            public Task<string> UploadMission(List<Locationwp> items) => real.UploadMission(items);

            public async Task<bool> SetMode(string mode)
            {
                var ok = await real.SetMode(mode);
                Log($"mode {mode}: {ok}");
                return ok;
            }

            public async Task<bool> Arm()
            {
                var ok = await real.Arm();
                Log("arm: " + ok + " " + real.LastVehicleMessage());
                return ok;
            }

            public Task<bool> Disarm() => real.Disarm();

            public async Task<bool> StartMission()
            {
                var ok = await real.StartMission();
                Log("MISSION_START: " + ok);
                return ok;
            }

            public Task<bool> ReturnToLaunch() => real.ReturnToLaunch();
            public string LastVehicleMessage() => real.LastVehicleMessage();
        }

        private sealed class RecordingLink : IDeliveryLink
        {
            public readonly List<string> Sent = new List<string>();
            public bool IsConnected => true;
            public long ServerNowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            public Task<TransitionResult> Transition(string requestId, string status, string message, JObject progress)
            {
                Sent.Add(status);
                Log($"[backend] {status} {message} {progress?.ToString(Newtonsoft.Json.Formatting.None)}");
                return Task.FromResult(new TransitionResult
                {
                    Ok = true,
                    Request = new DeliveryRequest { Id = requestId, Status = status, ExpiresAt = ServerNowMs() + 600000 }
                });
            }
        }

        private static volatile bool reading;
        private static Thread reader;

        private static void Log(string s) => Console.WriteLine(DateTime.Now.ToString("HH:mm:ss.f") + " " + s);

        private static void Connect(string hostPort)
        {
            var parts = hostPort.Split(':');
            var port = MainV2.comPort;
            port.BaseStream = new TcpSerial { Host = parts[0], Port = parts.Length > 1 ? parts[1] : "5760" };
            port.Open(false, true, false);
            Assert.IsTrue(port.BaseStream.IsOpen, "could not open the SITL link");
            reading = true;
            reader = new Thread(() =>
            {
                var lastHb = DateTime.MinValue;
                var lastStreams = DateTime.MinValue;
                while (reading)
                {
                    try
                    {
                        if (DateTime.UtcNow - lastHb > TimeSpan.FromSeconds(1))
                        {
                            lastHb = DateTime.UtcNow;
                            port.sendPacket(new MAVLink.mavlink_heartbeat_t
                            {
                                type = (byte)MAVLink.MAV_TYPE.GCS, autopilot = (byte)MAVLink.MAV_AUTOPILOT.INVALID, mavlink_version = 3
                            }, port.sysidcurrent, port.compidcurrent);
                        }

                        if (port.MAV.sysid != 0 && DateTime.UtcNow - lastStreams > TimeSpan.FromSeconds(10))
                        {
                            lastStreams = DateTime.UtcNow;
                            foreach (var s in new[] { MAVLink.MAV_DATA_STREAM.EXTENDED_STATUS, MAVLink.MAV_DATA_STREAM.POSITION,
                                         MAVLink.MAV_DATA_STREAM.EXTRA1, MAVLink.MAV_DATA_STREAM.EXTRA2, MAVLink.MAV_DATA_STREAM.EXTRA3 })
                                port.requestDatastream(s, 4);
                        }

                        if (!port.giveComport && port.BaseStream.IsOpen && port.BaseStream.BytesToRead > 0)
                            port.readPacketAsync().Wait();
                        else
                            Thread.Sleep(5);
                        port.MAV.cs.UpdateCurrentSettings(null, false, port, port.MAV);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("reader: " + ex.Message);
                        Thread.Sleep(50);
                    }
                }
            }) { IsBackground = true, Name = "test MAVLink reader" };
            reader.Start();
        }

        [TestMethod]
        [Timeout(600000)]
        public async Task DeliveryMissionFliesOnSitl()
        {
            var sitl = Environment.GetEnvironmentVariable("AEROAID_SITL");
            if (string.IsNullOrEmpty(sitl))
                Assert.Inconclusive("Set AEROAID_SITL=127.0.0.1:5760 with ArduCopter SITL running.");
            TestEnv.Init();
            Connect(sitl);
            try
            {
                var vehicle = new AutoConfirmVehicle();
                var link = new RecordingLink();
                var m = new DeliveryRequestManager(vehicle, link) { CruiseAltitude = 20, DropAltitude = 8, HoverSeconds = 5 };

                // wait until the simulated copter is ready (GPS, EKF, pre-arm)
                var until = DateTime.UtcNow.AddSeconds(180);
                List<ReadinessReason> reasons = null;
                while (DateTime.UtcNow < until)
                {
                    reasons = BridgeReadiness.Evaluate(vehicle.Capture(), false, true);
                    if (reasons.Count == 0) break;
                    await Task.Delay(1000);
                }

                Assert.AreEqual(0, reasons.Count, "SITL not ready: " + BridgeReadiness.Summary(reasons));
                var home = vehicle.Capture();
                Log($"SITL ready at {home.Lat:0.000000},{home.Lng:0.000000} mode={home.Mode}");

                // a request ~120 m north of the drone
                m.OnRequest(new DeliveryRequest
                {
                    Id = "sitl-1", Status = "pending", Lat = home.Lat + 0.00108, Lng = home.Lng, AccuracyM = 5,
                    PayloadType = "first_aid_kit", UserName = "SITL", CreatedAt = link.ServerNowMs(),
                    ExpiresAt = link.ServerNowMs() + 600000
                });

                Assert.IsNull(await m.AuthorizeAsync("sitl-1"), "authorise");
                Assert.IsFalse(vehicle.Capture().Armed, "authorising must not arm");
                Assert.IsNull(await m.LaunchAsync("sitl-1"), "launch");

                var deadline = DateTime.UtcNow.AddSeconds(420);
                var lastLog = DateTime.MinValue;
                while (m.ActiveId != null && DateTime.UtcNow < deadline)
                {
                    var t = vehicle.Capture();
                    await m.TickAsync(t);
                    if (DateTime.UtcNow - lastLog > TimeSpan.FromSeconds(5))
                    {
                        lastLog = DateTime.UtcNow;
                        Log($"seq={vehicle.CurrentMissionItem()} mode={t.Mode} armed={t.Armed} alt={t.AltRelative:0.0} " +
                            $"dist={Geo.DistanceM(t.Lat, t.Lng, home.Lat + 0.00108, home.Lng):0} m status={m.Get("sitl-1")?.Status}");
                    }

                    await Task.Delay(200);
                }

                Log("statuses: " + string.Join(" > ", link.Sent));
                CollectionAssert.AreEqual(new[] { "authorized", "launching", "en_route", "arrived", "returning", "completed" },
                    link.Sent);
                var end = vehicle.Capture();
                Assert.IsFalse(end.Armed);
                Assert.IsTrue(end.DistToHome < 10, "landed near home: " + end.DistToHome);
            }
            finally
            {
                reading = false;
                reader?.Join(2000);
                try { MainV2.comPort.BaseStream.Close(); } catch { }
            }
        }
    }
}
