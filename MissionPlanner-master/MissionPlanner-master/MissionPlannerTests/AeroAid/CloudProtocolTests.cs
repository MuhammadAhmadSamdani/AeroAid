using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MissionPlanner.AeroAid.Cloud;
using MissionPlanner.AeroAid.Telemetry;
using Newtonsoft.Json.Linq;

namespace MissionPlanner.AeroAid.Tests
{
    /// <summary>Offline tests of the shared cloud contract: request validation, telemetry mapping, push IDs, streams.</summary>
    [TestClass]
    public class CloudProtocolTests
    {
        private const long Now = 1_800_000_000_000;

        public static JObject Request(string id, string uid, double lat = 31.5214, double lng = 74.3590, double acc = 12,
            string status = "PENDING", long created = Now - 2000, long expires = Now + 600000)
        {
            return new JObject
            {
                ["requestId"] = id, ["userId"] = uid, ["type"] = "DELIVERY_REQUEST", ["latitude"] = lat, ["longitude"] = lng,
                ["accuracy"] = acc, ["status"] = status, ["createdAt"] = created, ["expiresAt"] = expires, ["updatedAt"] = created,
                ["message"] = "test"
            };
        }

        private static ValidationContext Ctx(string uid, string active = "-Nabcdefgh123", OperatingAreaCheck area = null) => new ValidationContext
        {
            ServerNowMs = Now,
            Client = new JObject { ["userId"] = uid, ["pairedAt"] = Now - 100000, ["activeRequestId"] = active },
            Area = area ?? new OperatingAreaCheck { Known = true, Inside = true, Message = "inside" }
        };

        private static ValidationResult V(JObject rec, ValidationContext c, string key = "-Nabcdefgh123") =>
            RequestValidator.Validate(DeliveryRequest.Parse(key, rec), c);

        [TestMethod]
        public void ValidRequestPasses()
        {
            var v = V(Request("-Nabcdefgh123", "u1"), Ctx("u1"));
            Assert.AreEqual(ValidationOutcome.Valid, v.Outcome, v.Message);
        }

        [TestMethod]
        public void IdentityChecks()
        {
            var c = Ctx("u1");
            c.Client = null;
            Assert.AreEqual(ValidationOutcome.Reject, V(Request("-Nabcdefgh123", "u1"), c).Outcome, "unpaired");

            c = Ctx("u1");
            c.Client["revoked"] = true;
            StringAssert.Contains(V(Request("-Nabcdefgh123", "u1"), c).Message, "revoked");

            c = Ctx("u1");
            c.ClientBlocked = true;
            StringAssert.Contains(V(Request("-Nabcdefgh123", "u1"), c).Message, "blocked");

            // request record claims another user than the paired account it was validated against
            StringAssert.Contains(V(Request("-Nabcdefgh123", "intruder"), Ctx("u1")).Message, "owner");
        }

        [TestMethod]
        public void DuplicatesAreRejected()
        {
            StringAssert.Contains(V(Request("-Nabcdefgh123", "u1"), Ctx("u1", "-Nzzzzzzzz999")).Message, "Duplicate");
            var c = Ctx("u1");
            c.OtherActiveRequestsBySameUser = 1;
            StringAssert.Contains(V(Request("-Nabcdefgh123", "u1"), c).Message, "Duplicate");
        }

        [TestMethod]
        public void TimestampsAndExpiry()
        {
            Assert.AreEqual(ValidationOutcome.Expire, V(Request("-Nabcdefgh123", "u1", created: Now - 700000, expires: Now - 100000), Ctx("u1")).Outcome);
            StringAssert.Contains(V(Request("-Nabcdefgh123", "u1", created: Now + 300000, expires: Now + 900000), Ctx("u1")).Message, "future");
            StringAssert.Contains(V(Request("-Nabcdefgh123", "u1", created: Now, expires: Now + 3600000), Ctx("u1")).Message, "expiry");
        }

        [TestMethod]
        public void InvalidCoordinatesAreRejected()
        {
            Assert.AreEqual(ValidationOutcome.Reject, V(Request("-Nabcdefgh123", "u1", lat: 95), Ctx("u1")).Outcome);
            Assert.AreEqual(ValidationOutcome.Reject, V(Request("-Nabcdefgh123", "u1", lng: -200), Ctx("u1")).Outcome);
            StringAssert.Contains(V(Request("-Nabcdefgh123", "u1", lat: 0, lng: 0), Ctx("u1")).Message, "(0, 0)");
            StringAssert.Contains(V(Request("-Nabcdefgh123", "u1", acc: 800), Ctx("u1")).Message, "accuracy");
            var warn = V(Request("-Nabcdefgh123", "u1", acc: 120), Ctx("u1"));
            Assert.AreEqual(ValidationOutcome.Valid, warn.Outcome);
            Assert.AreEqual(1, warn.Warnings.Count);
        }

        [TestMethod]
        public void MalformedRequests()
        {
            var bad = Request("-Nabcdefgh123", "u1");
            bad["type"] = "ARM_NOW";
            Assert.AreEqual(ValidationOutcome.Reject, V(bad, Ctx("u1")).Outcome);
            var broken = new JObject { ["status"] = "PENDING", ["latitude"] = "north" };
            Assert.AreEqual(ValidationOutcome.Ignore, V(broken, Ctx("u1")).Outcome);
            Assert.AreEqual(ValidationOutcome.Ignore, RequestValidator.Validate(DeliveryRequest.Parse("bad/id", JValue.CreateString("x")), Ctx("u1")).Outcome);
            var mismatch = Request("-Nother000000", "u1");
            Assert.AreEqual(ValidationOutcome.Reject, V(mismatch, Ctx("u1")).Outcome, "requestId must equal its key");
        }

        [TestMethod]
        public void OperatingArea()
        {
            var drone = new TelemetrySnapshot { Connected = true, LinkAgeSeconds = 0.1, GpsFix = 3, Lat = 31.5204, Lng = 74.3587 };
            var near = OperatingAreaCheck.Evaluate(31.5250, 74.3587, drone, false, 0, 0, 1000);
            Assert.IsTrue(near.Known && near.Inside, near.Message);
            var far = OperatingAreaCheck.Evaluate(31.6204, 74.3587, drone, false, 0, 0, 1000);
            Assert.IsTrue(far.Known && !far.Inside, far.Message);
            Assert.AreEqual(ValidationOutcome.Reject, V(Request("-Nabcdefgh123", "u1", lat: 31.6204), Ctx("u1", area: far)).Outcome);
            var fixedArea = OperatingAreaCheck.Evaluate(31.6204, 74.3587, null, true, 31.62, 74.3587, 500);
            Assert.IsTrue(fixedArea.Known && fixedArea.Inside);
            var unknown = OperatingAreaCheck.Evaluate(31.6204, 74.3587, new TelemetrySnapshot(), false, 0, 0, 500);
            Assert.IsFalse(unknown.Known);
            Assert.AreEqual(ValidationOutcome.Valid, V(Request("-Nabcdefgh123", "u1"), Ctx("u1", area: unknown)).Outcome, "unknown area defers to approval");
        }

        [TestMethod]
        public void TelemetryUsesRealValuesAndNullsWhenUnavailable()
        {
            var t = new TelemetrySnapshot
            {
                Connected = true, LinkAgeSeconds = 0.3, Mode = "Loiter", Armed = true, BatteryVoltage = 24.71, BatteryPercent = 76,
                AltRelative = 12.345, Satellites = 14, GpsFix = 3, Lat = 31.52041234, Lng = 74.35871234, GroundSpeed = 4.26, Heading = 359.7
            };
            var j = TelemetryPayload.Build(t, MissionStatus.EnRoute);
            Assert.AreEqual(true, (bool)j["connected"]);
            Assert.AreEqual("LOITER", (string)j["flightMode"]);
            Assert.AreEqual(24.71, (double)j["voltage"], 1e-9);
            Assert.AreEqual(76, (int)j["batteryPercent"]);
            Assert.AreEqual(12.3, (double)j["altitude"], 1e-9);
            Assert.AreEqual(0, (int)j["heading"], "359.7 rounds to 360 which wraps to 0 (rules: 0..360)");
            Assert.AreEqual(31.5204123, (double)j["latitude"], 1e-9);
            Assert.AreEqual("EN_ROUTE", (string)j["missionStatus"]);
            Assert.AreEqual("timestamp", (string)j["updatedAt"][".sv"]);

            t.BatteryPercent = -1;
            t.GpsFix = 1;
            j = TelemetryPayload.Build(t, null);
            Assert.IsNull(j["batteryPercent"], "unknown percentage must be absent, not invented");
            Assert.IsNull(j["latitude"], "no position without a fix");
            Assert.AreEqual("IDLE", (string)j["missionStatus"]);

            // drone link lost: only the disconnected marker remains (old values are never shown as live)
            t.LinkAgeSeconds = 8;
            j = TelemetryPayload.Build(t, MissionStatus.EnRoute);
            CollectionAssert.AreEquivalent(new[] { "connected", "missionStatus", "updatedAt" }, j.Properties().Select(p => p.Name).ToArray());
            Assert.AreEqual(false, (bool)j["connected"]);
        }

        [TestMethod]
        public void PushIdsAreUniqueAndOrdered()
        {
            var ids = new List<string>();
            for (var i = 0; i < 2000; i++) ids.Add(PushId.Next(Now + i / 100));
            Assert.AreEqual(ids.Count, ids.Distinct().Count());
            CollectionAssert.AreEqual(ids, ids.OrderBy(x => x, StringComparer.Ordinal).ToList());
            Assert.IsTrue(ids.All(x => x.Length == 20 && CloudProtocol.RequestIdRe.IsMatch(x)));
        }

        [TestMethod]
        public void PairingCodesMatchTheWebsiteFormat()
        {
            for (var i = 0; i < 200; i++)
            {
                var c = PairingCode.New();
                Assert.IsTrue(CloudProtocol.PairingCodeRe.IsMatch(c), c);
                Assert.IsFalse(c.IndexOfAny("01OI".ToCharArray()) >= 0);
            }

            Assert.AreEqual("ABCD-2345", PairingCode.Format("ABCD2345"));
        }

        [TestMethod]
        public void StreamParserAndMirror()
        {
            var p = new SseParser();
            var events = new List<StreamEvent>();
            foreach (var line in new[]
                     {
                         "event: put", "data: {\"path\":\"/\",\"data\":{\"r1\":{\"status\":\"PENDING\",\"latitude\":1}}}", "",
                         "event: keep-alive", "data: null", "",
                         "event: patch", "data: {\"path\":\"/r1\",\"data\":{\"status\":\"VALIDATING\",\"message\":\"m\"}}", "",
                         "event: put", "data: {\"path\":\"/r2\",\"data\":{\"status\":\"PENDING\"}}", "",
                         "event: put", "data: {\"path\":\"/r1/latitude\",\"data\":null}", "",
                         "event: put", "data: {\"path\":\"/r2\",\"data\":null}", ""
                     })
            {
                var e = p.Feed(line);
                if (e != null) events.Add(e);
            }

            Assert.AreEqual(6, events.Count);
            var m = new JsonMirror();
            foreach (var e in events) m.Apply(e);
            Assert.AreEqual("VALIDATING", (string)m.Root["r1"]["status"]);
            Assert.AreEqual("m", (string)m.Root["r1"]["message"]);
            Assert.IsNull(m.Root["r1"]["latitude"]);
            Assert.IsNull(m.Root["r2"]);
        }

        [TestMethod]
        public void ConfigurationGuards()
        {
            var c = new CloudConfig { ApiKey = "k", DatabaseUrl = "https://x.firebasedatabase.app", StationId = "aeroaid-01" };
            Assert.IsNull(CloudConnectionManager.Validate(c));
            c.Simulation = true;
            StringAssert.Contains(CloudConnectionManager.Validate(c), "sim-", "simulation must never publish for the real station");
            c.StationId = "sim-01";
            Assert.IsNull(CloudConnectionManager.Validate(c));
            c.DatabaseUrl = "http://insecure";
            Assert.IsNotNull(CloudConnectionManager.Validate(c));
            c.DatabaseUrl = "https://x";
            c.StationId = "Bad Station";
            Assert.IsNotNull(CloudConnectionManager.Validate(c));
            Assert.ThrowsException<InvalidOperationException>(() => CloudSettings.ApplyJson(new JObject { ["private_key"] = "-----BEGIN" }));
        }

        [TestMethod]
        public void SecretsAreScrubbedFromDiagnostics()
        {
            var s = CloudLog.Scrub("GET https://x/a.json?auth=eyJhbGciOi.abc&shallow=true key=AIzaXYZ refresh_token=1//abc");
            Assert.IsFalse(s.Contains("eyJhbGciOi"));
            Assert.IsFalse(s.Contains("AIzaXYZ"));
            Assert.IsFalse(s.Contains("1//abc"));
        }

        [TestMethod]
        public void DeliveryMissionShape()
        {
            var items = DeliveryMission.Build(31.5, 74.3, 31.51, 74.31, 30, 10, 20);
            Assert.AreEqual(DeliveryMission.Count, items.Count);
            Assert.AreEqual((ushort)MAVLink.MAV_CMD.TAKEOFF, items[DeliveryMission.SeqTakeoff].id);
            Assert.AreEqual(10f, items[DeliveryMission.SeqDrop].alt);
            Assert.AreEqual(20f, items[DeliveryMission.SeqDrop].p1);
            Assert.AreEqual((ushort)MAVLink.MAV_CMD.RETURN_TO_LAUNCH, items.Last().id, "every delivery ends with the vehicle's RTL");
        }
    }
}
