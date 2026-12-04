using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MissionPlanner.AeroAid.Bridge;
using MissionPlanner.AeroAid.Telemetry;
using MissionPlanner.Utilities;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;

namespace MissionPlanner.AeroAid.Tests
{
    /// <summary>Cloud bridge: readiness, mission layout and the operator delivery workflow (fake vehicle + backend).</summary>
    [TestClass]
    public class CloudBridgeTests
    {
        private const double HomeLat = 33.6844, HomeLng = 73.0479;
        private const double DestLat = 33.6880, DestLng = 73.0500;

        internal sealed class FakeVehicle : IDeliveryVehicle
        {
            public TelemetrySnapshot T = Ready();
            public int Seq;
            public bool ConfirmAnswer = true;
            public bool ArmResult = true;
            public string UploadError;
            public readonly List<string> Calls = new List<string>();
            public List<Locationwp> Uploaded;

            public TelemetrySnapshot Capture() => T;
            public int CurrentMissionItem() => Seq;

            public bool Confirm(string title, string text)
            {
                Calls.Add("confirm:" + title);
                return ConfirmAnswer;
            }

            public void Notify(string title, string text) => Calls.Add("notify");

            public Task<string> UploadMission(List<Locationwp> items)
            {
                Calls.Add("upload");
                Uploaded = items;
                return Task.FromResult(UploadError);
            }

            public Task<bool> SetMode(string mode)
            {
                Calls.Add("mode:" + mode);
                T.Mode = mode;
                return Task.FromResult(true);
            }

            public Task<bool> Arm()
            {
                Calls.Add("arm");
                if (ArmResult) T.Armed = true;
                return Task.FromResult(ArmResult);
            }

            public Task<bool> Disarm()
            {
                Calls.Add("disarm");
                T.Armed = false;
                return Task.FromResult(true);
            }

            public Task<bool> StartMission()
            {
                Calls.Add("start");
                return Task.FromResult(true);
            }

            public Task<bool> ReturnToLaunch()
            {
                Calls.Add("rtl");
                T.Mode = "RTL";
                return Task.FromResult(true);
            }

            public string LastVehicleMessage() => "PreArm: test";
        }

        internal sealed class FakeLink : IDeliveryLink
        {
            public bool IsConnected { get; set; } = true;
            public long Now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            public readonly HashSet<string> Refuse = new HashSet<string>();
            public readonly List<string> Sent = new List<string>();

            public long ServerNowMs() => Now;

            public Task<TransitionResult> Transition(string requestId, string status, string message, JObject progress)
            {
                if (!IsConnected)
                    return Task.FromResult(new TransitionResult { Ok = false, Code = "OFFLINE" });
                Sent.Add(status);
                if (Refuse.Contains(status))
                    return Task.FromResult(new TransitionResult { Ok = false, Code = "REFUSED", Error = "refused " + status });
                return Task.FromResult(new TransitionResult
                {
                    Ok = true,
                    Request = new DeliveryRequest { Id = requestId, Status = status, Lat = DestLat, Lng = DestLng, ExpiresAt = Now + 600000 }
                });
            }
        }

        private static TelemetrySnapshot Ready() => new TelemetrySnapshot
        {
            Connected = true, LinkAgeSeconds = 0.2, IsCopter = true, Mode = "Stabilize", Armed = false, Landed = true,
            PrearmOk = true, GpsFix = 3, Satellites = 14, BatteryPercent = 95, BatteryVoltage = 12.5,
            EkfVariance = 0.1, Lat = HomeLat, Lng = HomeLng
        };

        private static (DeliveryRequestManager m, FakeVehicle v, FakeLink l) Setup(long? expiresAt = null, double lat = DestLat)
        {
            var v = new FakeVehicle();
            var l = new FakeLink();
            var m = new DeliveryRequestManager(v, l);
            m.OnRequest(new DeliveryRequest
            {
                Id = "r1", Status = "pending", Lat = lat, Lng = DestLng, AccuracyM = 8, PayloadType = "first_aid_kit",
                UserName = "Test User", CreatedAt = l.Now, ExpiresAt = expiresAt ?? l.Now + 600000
            });
            return (m, v, l);
        }

        // ------------------------------------------------------------------ readiness / mission

        [TestMethod]
        public void Readiness_ReportsEachFailingCheck()
        {
            Assert.AreEqual(0, BridgeReadiness.Evaluate(Ready(), false, true).Count);

            var t = Ready();
            t.Satellites = 4;
            t.BatteryPercent = 20;
            t.PrearmOk = false;
            t.Failsafe = true;
            var codes = BridgeReadiness.Evaluate(t, true, false).Select(r => r.Code).ToList();
            CollectionAssert.AreEquivalent(new[] { "GPS_LOW_SATS", "BATTERY_LOW", "PREARM_FAILED", "FAILSAFE", "MISSION_ACTIVE", "NOT_ACCEPTING" }, codes);

            Assert.AreEqual("DRONE_DISCONNECTED", BridgeReadiness.Evaluate(new TelemetrySnapshot(), false, true).Single().Code);
            var stale = Ready();
            stale.LinkAgeSeconds = 10;
            Assert.AreEqual("DRONE_NO_HEARTBEAT", BridgeReadiness.Evaluate(stale, false, true).Single().Code);
            var plane = Ready();
            plane.IsCopter = false;
            Assert.IsTrue(BridgeReadiness.Evaluate(plane, false, true).Any(r => r.Code == "UNSUPPORTED_VEHICLE"));
        }

        [TestMethod]
        public void Telemetry_HasCanonicalShape()
        {
            var j = BridgeTelemetry.Build(Ready(), new List<ReadinessReason>(), null, 123);
            Assert.AreEqual(123L, (long)j["ts"]);
            Assert.AreEqual(true, (bool)j["drone"]["connected"]);
            Assert.AreEqual(95, (int)j["drone"]["battery"]["percent"]);
            Assert.AreEqual(14, (int)j["drone"]["gps"]["satellites"]);
            Assert.AreEqual(HomeLat, (double)j["drone"]["position"]["lat"], 1e-9);
            Assert.AreEqual(true, (bool)j["readiness"]["ready"]);
        }

        [TestMethod]
        public void Mission_TakeoffHoverAndReturnToLaunch()
        {
            var items = DeliveryMission.Build(HomeLat, HomeLng, DestLat, DestLng, 30, 10, 20);
            Assert.AreEqual(DeliveryMission.Count, items.Count);
            Assert.AreEqual((ushort)MAVLink.MAV_CMD.TAKEOFF, items[DeliveryMission.SeqTakeoff].id);
            Assert.AreEqual(30f, items[DeliveryMission.SeqTakeoff].alt);
            Assert.AreEqual(DestLat, items[DeliveryMission.SeqOutbound].lat, 1e-9);
            Assert.AreEqual(10f, items[DeliveryMission.SeqDrop].alt);
            Assert.AreEqual(20f, items[DeliveryMission.SeqDrop].p1); // hover time
            Assert.AreEqual((ushort)MAVLink.MAV_CMD.RETURN_TO_LAUNCH, items.Last().id);
            Assert.IsTrue(items.Skip(1).All(i => i.frame == (byte)MAVLink.MAV_FRAME.GLOBAL_RELATIVE_ALT));
        }

        [TestMethod]
        public void SocketEndpoint_UsesWebSocketScheme()
        {
            Assert.AreEqual("wss://api.example.com/socket.io/?EIO=4&transport=websocket",
                SocketIoClient.BuildEndpoint("https://api.example.com/").ToString());
            Assert.AreEqual("ws://localhost:8080/socket.io/?EIO=4&transport=websocket",
                SocketIoClient.BuildEndpoint("http://localhost:8080").ToString());
            Assert.ThrowsException<ArgumentException>(() => SocketIoClient.BuildEndpoint("ftp://x"));
            // the production default is HTTPS, so the bridge always uses TLS (wss) unless an operator changes it
            StringAssert.StartsWith(BridgeSettings.DefaultServerUrl, "https://");
            Assert.AreEqual("wss", SocketIoClient.BuildEndpoint(BridgeSettings.DefaultServerUrl).Scheme);
        }

        // ------------------------------------------------------------------ operator workflow

        [TestMethod]
        public async Task Authorize_RefusesExpiredRequests()
        {
            var (m, v, l) = Setup(expiresAt: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 1);
            StringAssert.Contains(await m.AuthorizeAsync("r1"), "expired");
            Assert.AreEqual(0, v.Calls.Count);
            Assert.AreEqual(0, l.Sent.Count);
        }

        [TestMethod]
        public async Task Authorize_RefusesWhenNotReadyOrOutOfRange()
        {
            var (m, v, l) = Setup();
            v.T.PrearmOk = false;
            StringAssert.Contains(await m.AuthorizeAsync("r1"), "not ready");
            var (far, fv, fl) = Setup(lat: HomeLat + 0.2);
            StringAssert.Contains(await far.AuthorizeAsync("r1"), "maximum");
            Assert.AreEqual(0, l.Sent.Count + fl.Sent.Count);
            Assert.IsFalse(v.Calls.Contains("upload") || fv.Calls.Contains("upload"));
        }

        [TestMethod]
        public async Task Authorize_NeedsOperatorConfirmation()
        {
            var (m, v, l) = Setup();
            v.ConfirmAnswer = false;
            Assert.IsNotNull(await m.AuthorizeAsync("r1"));
            Assert.IsFalse(v.Calls.Contains("upload"));
            Assert.AreEqual(0, l.Sent.Count);
            Assert.IsNull(m.ActiveId);
        }

        [TestMethod]
        public async Task Authorize_UploadsMissionThenReportsAuthorized()
        {
            var (m, v, l) = Setup();
            Assert.IsNull(await m.AuthorizeAsync("r1"));
            CollectionAssert.AreEqual(new[] { "confirm:Authorise delivery", "upload" }, v.Calls);
            CollectionAssert.AreEqual(new[] { "authorized" }, l.Sent);
            Assert.AreEqual("r1", m.ActiveId);
            Assert.IsFalse(v.T.Armed, "authorising never arms");
        }

        [TestMethod]
        public async Task Launch_DoesNotArmWhenTheServerRefuses()
        {
            var (m, v, l) = Setup();
            await m.AuthorizeAsync("r1");
            l.Refuse.Add("launching");
            StringAssert.Contains(await m.LaunchAsync("r1"), "refused");
            Assert.IsFalse(v.Calls.Contains("arm"));
            Assert.IsNull(m.ActiveId);
        }

        [TestMethod]
        public async Task Launch_RefusesLocallyExpiredAuthorisation()
        {
            var (m, v, l) = Setup();
            await m.AuthorizeAsync("r1");
            l.Now += 700000; // authorised request expired before launch (e.g. after a reconnection)
            StringAssert.Contains(await m.LaunchAsync("r1"), "expired");
            CollectionAssert.AreEqual(new[] { "authorized" }, l.Sent);
            Assert.IsFalse(v.Calls.Contains("arm"));
        }

        [TestMethod]
        public async Task Launch_ArmRefusalIsReportedNotBypassed()
        {
            var (m, v, l) = Setup();
            await m.AuthorizeAsync("r1");
            v.ArmResult = false;
            var err = await m.LaunchAsync("r1");
            StringAssert.Contains(err, "Arming refused");
            CollectionAssert.AreEqual(new[] { "authorized", "launching", "failed" }, l.Sent);
            Assert.AreEqual(1, v.Calls.Count(c => c == "arm"), "arming is tried once, never forced or repeated");
            Assert.IsFalse(v.Calls.Contains("start"));
            Assert.IsNull(m.ActiveId);
        }

        [TestMethod]
        public async Task Launch_GuidedArmAutoMissionStartInOrder()
        {
            var (m, v, l) = Setup();
            await m.AuthorizeAsync("r1");
            Assert.IsNull(await m.LaunchAsync("r1"));
            var flight = v.Calls.SkipWhile(c => c != "confirm:Launch delivery").Skip(1).ToList();
            CollectionAssert.AreEqual(new[] { "mode:Guided", "arm", "mode:Auto", "start" }, flight);
            CollectionAssert.AreEqual(new[] { "authorized", "launching" }, l.Sent);
        }

        [TestMethod]
        public async Task Flight_ReportsProgressInOrderAndCompletes()
        {
            var (m, v, l) = Setup();
            await m.AuthorizeAsync("r1");
            await m.LaunchAsync("r1");

            async Task Step(int seq, double alt, double lat, double lng, bool armed = true, string mode = "Auto")
            {
                v.Seq = seq;
                v.T.AltRelative = alt;
                v.T.Landed = alt < 0.5;
                v.T.Lat = lat;
                v.T.Lng = lng;
                v.T.Armed = armed;
                v.T.Mode = mode;
                await m.TickAsync(v.T);
            }

            await Step(1, 5, HomeLat, HomeLng); // climbing: still launching
            await Step(2, 30, HomeLat + 0.001, HomeLng); // outbound
            await Step(3, 20, DestLat, DestLng); // over the destination, descending
            await Step(4, 15, DestLat, DestLng); // climbing back
            await Step(5, 30, HomeLat + 0.001, HomeLng, true, "RTL"); // returning
            await Step(5, 0, HomeLat, HomeLng, false, "RTL"); // landed + disarmed
            CollectionAssert.AreEqual(new[] { "authorized", "launching", "en_route", "arrived", "returning", "completed" }, l.Sent);
            Assert.IsNull(m.ActiveId);
        }

        [TestMethod]
        public async Task Flight_EarlyReturnIsReportedAsFailedNotCompleted()
        {
            var (m, v, l) = Setup();
            await m.AuthorizeAsync("r1");
            await m.LaunchAsync("r1");
            v.Seq = 2;
            v.T.AltRelative = 30;
            v.T.Landed = false;
            await m.TickAsync(v.T);
            v.T.Mode = "RTL"; // battery failsafe on the way
            v.T.Failsafe = true;
            await m.TickAsync(v.T);
            v.T.Armed = false;
            v.T.AltRelative = 0;
            v.T.Landed = true;
            await m.TickAsync(v.T);
            CollectionAssert.AreEqual(new[] { "authorized", "launching", "en_route", "returning", "failed" }, l.Sent);
        }

        [TestMethod]
        public async Task Abort_InFlightUsesRtlAndNeverReportsCompletion()
        {
            var (m, v, l) = Setup();
            await m.AuthorizeAsync("r1");
            await m.LaunchAsync("r1");
            v.Seq = 2;
            v.T.AltRelative = 30;
            v.T.Landed = false;
            await m.TickAsync(v.T);
            Assert.IsNull(await m.AbortAsync("r1"));
            Assert.IsTrue(v.Calls.Contains("confirm:Abort delivery"));
            Assert.IsTrue(v.Calls.Contains("rtl"));
            v.T.Armed = false;
            v.T.AltRelative = 0;
            v.T.Landed = true;
            await m.TickAsync(v.T);
            CollectionAssert.AreEqual(new[] { "authorized", "launching", "en_route", "aborted" }, l.Sent);
            Assert.IsNull(m.ActiveId);
        }

        [TestMethod]
        public async Task Completion_IsRetriedAfterTheCloudLinkReturns()
        {
            var (m, v, l) = Setup();
            await m.AuthorizeAsync("r1");
            await m.LaunchAsync("r1");
            v.Seq = 4;
            v.T.AltRelative = 15;
            v.T.Landed = false;
            await m.TickAsync(v.T); // arrived
            l.IsConnected = false;
            v.T.Armed = false;
            v.T.AltRelative = 0;
            v.T.Landed = true;
            await m.TickAsync(v.T);
            Assert.AreEqual("r1", m.ActiveId, "the delivery stays tracked while offline");
            l.IsConnected = true;
            await m.TickAsync(v.T);
            Assert.AreEqual("completed", l.Sent.Last());
            Assert.IsNull(m.ActiveId);
        }

        [TestMethod]
        public void Sync_DropsRequestsTheServerNoLongerLists()
        {
            var (m, v, l) = Setup();
            m.Sync(new List<DeliveryRequest>());
            Assert.IsNull(m.Get("r1"));
            Assert.AreEqual(0, m.PendingCount);
        }

        [TestMethod]
        public async Task Cancellation_BeforeLaunchReleasesTheStation()
        {
            var (m, v, l) = Setup();
            await m.AuthorizeAsync("r1");
            m.OnUpdate(new DeliveryRequest { Id = "r1", Status = "cancelled" });
            Assert.IsNull(m.ActiveId);
            StringAssert.Contains(await m.LaunchAsync("r1"), "Authorise");
            Assert.IsFalse(v.Calls.Contains("arm"));
        }
    }
}
