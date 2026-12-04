using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using MissionPlanner.AeroAid.Bridge;
using MissionPlanner.AeroAid.Telemetry;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;

namespace MissionPlanner.AeroAid.Tests
{
    /// <summary>
    /// Wire-protocol test of the C# Socket.IO bridge against the real AeroAid backend. Opt-in: start the backend
    /// test harness (AeroAid-App: node backend/scripts/test-harness.js 8096) and set
    /// AEROAID_BRIDGE_SERVER=http://127.0.0.1:8096. Skipped (inconclusive) otherwise.
    /// </summary>
    [TestClass]
    public class CloudBridgeLiveTests
    {
        private static readonly HttpClient http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        private static string server;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            TestEnv.Init();
            server = Environment.GetEnvironmentVariable("AEROAID_BRIDGE_SERVER");
        }

        private static async Task<(int status, JObject body)> Api(string method, string path, JObject body = null, string token = null)
        {
            var req = new HttpRequestMessage(new HttpMethod(method), server.TrimEnd('/') + path);
            if (token != null) req.Headers.Add("Authorization", "Bearer " + token);
            if (body != null) req.Content = new StringContent(body.ToString(), Encoding.UTF8, "application/json");
            using (var res = await http.SendAsync(req))
            {
                var text = await res.Content.ReadAsStringAsync();
                JObject j;
                try { j = JObject.Parse(text); } catch { j = new JObject(); }
                return ((int)res.StatusCode, j);
            }
        }

        [TestMethod]
        [Timeout(60000)]
        public async Task Bridge_PairsConnectsStreamsAndHandlesRequests()
        {
            if (string.IsNullOrEmpty(server))
                Assert.Inconclusive("Set AEROAID_BRIDGE_SERVER to run (see class summary).");
            var run = Guid.NewGuid().ToString("N").Substring(0, 8);
            var op = "tok:op" + run;
            var user = "tok:user" + run;

            // pairing exactly like CloudBridge.PairLoop
            Assert.AreEqual(200, (await Api("POST", "/api/me/register",
                new JObject { ["displayName"] = "Operator", ["role"] = "operator", ["operatorInviteCode"] = "OP-INVITE-123" }, op)).status);
            var start = await Api("POST", "/api/pairing", new JObject { ["stationName"] = "C# bridge test", ["adapter"] = BridgeSettings.Adapter });
            Assert.AreEqual(201, start.status);
            Assert.AreEqual(201, (await Api("POST", "/api/pairing/claim", new JObject { ["code"] = start.body["code"] }, op)).status);
            var poll = await Api("POST", "/api/pairing/" + start.body["pairingId"] + "/poll", new JObject { ["pollToken"] = start.body["pollToken"] });
            Assert.AreEqual("claimed", (string)poll.body["status"]);
            var stationId = (string)poll.body["stationId"];
            var secret = (string)poll.body["stationSecret"];

            // wrong secret is refused at the handshake
            var bad = new SocketIoClient(server, "/gcs", Auth(stationId, "wrong-secret"));
            var refused = await Assert.ThrowsExceptionAsync<UnauthorizedAccessException>(() => bad.ConnectAsync(TimeSpan.FromSeconds(5)));
            Assert.AreEqual("UNAUTHORIZED_STATION", refused.Message);
            bad.Dispose();

            var events = new BlockingCollection<(string name, JToken data)>();
            using (var s = new SocketIoClient(server, "/gcs", Auth(stationId, secret)))
            {
                s.EventReceived += (name, data, ack) =>
                {
                    if (name == "request:new") ack?.Invoke(new JObject { ["received"] = true });
                    events.Add((name, data));
                };
                await s.ConnectAsync(TimeSpan.FromSeconds(5));
                Assert.IsTrue(s.IsConnected);
                var hello = Next(events, "server:hello");
                Assert.AreEqual(stationId, (string)hello["stationId"]);
                Assert.AreEqual(1, (int)hello["protocol"]);
                Assert.AreEqual(JTokenType.Array, Next(events, "requests:sync").Type);

                // telemetry from the C# mapping makes the station "ready" for the app
                var t = new TelemetrySnapshot
                {
                    Connected = true, LinkAgeSeconds = 0.2, IsCopter = true, Mode = "Stabilize", Landed = true, PrearmOk = true,
                    GpsFix = 3, Satellites = 14, BatteryPercent = 95, BatteryVoltage = 12.5, EkfVariance = 0.1,
                    Lat = 33.6844, Lng = 73.0479, VehicleType = "Quadrotor"
                };
                await s.EmitAsync("telemetry", BridgeTelemetry.Build(t, BridgeReadiness.Evaluate(t, false, true), null,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                JObject status = null;
                for (var i = 0; i < 40; i++)
                {
                    status = (await Api("GET", "/api/stations/" + stationId + "/status", null, op)).body;
                    if (status["readiness"]?.Value<bool>("ready") == true) break;
                    await Task.Delay(100);
                }

                Assert.AreEqual(true, status?["readiness"]?.Value<bool>("ready"), status?.ToString());

                // an app user requests a delivery; the GCS receives it (and must ack it for the request to be created)
                Assert.AreEqual(200, (await Api("POST", "/api/me/register", new JObject { ["displayName"] = "App User" }, user)).status);
                Assert.AreEqual(200, (await Api("PUT", "/api/me/station", new JObject { ["stationId"] = stationId }, user)).status);
                var created = await Api("POST", "/api/requests", new JObject
                {
                    ["stationId"] = stationId,
                    ["location"] = new JObject { ["lat"] = 33.6890, ["lng"] = 73.0510, ["accuracyM"] = 8 },
                    ["payloadType"] = "medication",
                    ["confirmed"] = true,
                }, user);
                Assert.AreEqual(201, created.status, created.body.ToString());
                var incoming = DeliveryRequest.FromJson(Next(events, "request:new"));
                Assert.AreEqual((string)created.body["request"]["id"], incoming.Id);
                Assert.AreEqual("pending", incoming.Status);
                Assert.AreEqual("medication", incoming.PayloadType);
                Assert.IsTrue(incoming.ExpiresAt > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

                // operator authorises at the GCS: transition with acknowledgement
                var authAck = await s.EmitWithAckAsync("request:transition",
                    new JObject { ["requestId"] = incoming.Id, ["status"] = "authorized", ["message"] = "test" }, TimeSpan.FromSeconds(5));
                Assert.AreEqual(true, authAck.Value<bool>("ok"), authAck.ToString());
                Assert.AreEqual("authorized", (string)authAck["request"]["status"]);

                // an invalid jump is refused by the server state machine
                var badJump = await s.EmitWithAckAsync("request:transition",
                    new JObject { ["requestId"] = incoming.Id, ["status"] = "completed" }, TimeSpan.FromSeconds(5));
                Assert.AreEqual(false, badJump.Value<bool>("ok"));

                // the user cancels before launch -> the GCS is told
                Assert.AreEqual(200, (await Api("POST", "/api/requests/" + incoming.Id + "/cancel", new JObject(), user)).status);
                var upd = DeliveryRequest.FromJson(Next(events, "request:update", r => (string)r["status"] == "cancelled"));
                Assert.AreEqual("cancelled", upd.Status);

                // the station cannot launch a cancelled request
                var late = await s.EmitWithAckAsync("request:transition",
                    new JObject { ["requestId"] = incoming.Id, ["status"] = "launching" }, TimeSpan.FromSeconds(5));
                Assert.AreEqual(false, late.Value<bool>("ok"));
            }
        }

        private static JObject Auth(string stationId, string secret) => new JObject
        {
            ["protocol"] = CloudBridge.ProtocolVersion,
            ["adapter"] = BridgeSettings.Adapter,
            ["stationId"] = stationId,
            ["secret"] = secret,
            ["version"] = "test",
            ["capabilities"] = new JArray("telemetry", "delivery.missions", "operator.approval"),
            ["acceptingRequests"] = true,
        };

        private static JToken Next(BlockingCollection<(string name, JToken data)> events, string name, Func<JToken, bool> where = null)
        {
            var until = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < until)
            {
                if (events.TryTake(out var e, TimeSpan.FromMilliseconds(200)) && e.name == name && (where == null || where(e.data)))
                    return e.data;
            }

            Assert.Fail("Timed out waiting for " + name);
            return null;
        }
    }
}
