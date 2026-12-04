using System;
using System.Net.Http;
using System.Threading.Tasks;
using MissionPlanner.AeroAid.Bridge;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;

namespace MissionPlanner.AeroAid.Tests
{
    /// <summary>
    /// Read-only checks against the deployed backend over HTTPS/WSS. Opt-in: set
    /// AEROAID_PROD_SERVER=https://...up.railway.app. Creates nothing and never pairs or flies.
    /// </summary>
    [TestClass]
    public class CloudBridgeProductionTests
    {
        private static string server;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            TestEnv.Init();
            server = Environment.GetEnvironmentVariable("AEROAID_PROD_SERVER");
        }

        private static void RequireServer()
        {
            if (string.IsNullOrEmpty(server)) Assert.Inconclusive("Set AEROAID_PROD_SERVER to run the production checks.");
        }

        [TestMethod]
        public async Task Production_HealthIsReady()
        {
            RequireServer();
            using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) })
            {
                var res = await http.GetAsync(server.TrimEnd('/') + "/health");
                var body = JObject.Parse(await res.Content.ReadAsStringAsync());
                Assert.AreEqual(200, (int)res.StatusCode, body.ToString());
                Assert.AreEqual("ok", (string)body["status"]);
            }
        }

        [TestMethod]
        public async Task Production_SecureSocketRejectsUnknownStation()
        {
            RequireServer();
            Assert.AreEqual("wss", SocketIoClient.BuildEndpoint(server).Scheme);
            var auth = new JObject
            {
                ["protocol"] = 1, ["adapter"] = "aeroaid-gcs", ["stationId"] = "stn_not_paired",
                ["secret"] = "not-a-secret", ["version"] = "test", ["capabilities"] = new JArray("telemetry"),
            };
            using (var s = new SocketIoClient(server, "/gcs", auth))
            {
                // TLS + Engine.IO handshake succeed; the server then refuses the unpaired station.
                var ex = await Assert.ThrowsExceptionAsync<UnauthorizedAccessException>(() => s.ConnectAsync(TimeSpan.FromSeconds(20)));
                StringAssert.Contains(ex.Message, "UNAUTHORIZED_STATION");
            }
        }
    }
}
