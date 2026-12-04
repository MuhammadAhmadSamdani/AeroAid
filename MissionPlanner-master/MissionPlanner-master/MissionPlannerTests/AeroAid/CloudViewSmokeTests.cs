using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MissionPlanner.AeroAid.Cloud;
using MissionPlanner.AeroAid.Views;
using Newtonsoft.Json.Linq;

namespace MissionPlanner.AeroAid.Tests
{
    /// <summary>
    /// Builds the Cloud Connection page off-screen (no network: the manager is configured but never connected),
    /// feeds it delivery requests and renders it. Set AEROAID_SCREENSHOTS to keep the images.
    /// </summary>
    [TestClass]
    public class CloudViewSmokeTests
    {
        private static void RunSta(Action a)
        {
            Exception error = null;
            var t = new Thread(() =>
            {
                try { a(); }
                catch (Exception ex) { error = ex; }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join();
            if (error != null) throw new AssertFailedException("UI smoke test failed: " + error, error);
        }

        private static JObject Req(string id, string uid, double lat, double lng, string status, long now)
        {
            return new JObject
            {
                ["requestId"] = id, ["userId"] = uid, ["type"] = "DELIVERY_REQUEST",
                ["latitude"] = lat, ["longitude"] = lng, ["accuracy"] = 9.0,
                ["status"] = status, ["createdAt"] = now - 20000, ["updatedAt"] = now - 15000, ["expiresAt"] = now + 600000,
                ["message"] = status == "REJECTED" ? "Location accuracy too low (±800 m, maximum 500 m)." : "Safety checks passed; waiting for operator approval."
            };
        }

        private static void Shot(Control view, string name)
        {
            var dir = Environment.GetEnvironmentVariable("AEROAID_SCREENSHOTS");
            if (string.IsNullOrEmpty(dir)) return;
            Directory.CreateDirectory(dir);
            using (var bmp = new Bitmap(view.Width, view.Height))
            {
                view.DrawToBitmap(bmp, new Rectangle(Point.Empty, view.Size));
                bmp.Save(Path.Combine(dir, name), ImageFormat.Png);
            }
        }

        [TestMethod]
        public void CloudPageBuildsWithoutAndWithAManager()
        {
            TestEnv.Init();
            var previous = CloudConnectionManager.Instance;
            RunSta(() =>
            {
                try
                {
                    // 1. no manager (cloud not installed yet) - must render, not throw
                    CloudConnectionManager.Instance = null;
                    using (var view = new CloudConnectionView { Size = new Size(1280, 1500) })
                    {
                        view.CreateControl();
                        view.RefreshAll();
                        Shot(view, "cloud_page_empty.png");
                    }

                    // 2. configured, offline, simulated vehicle with requests on record
                    using (var m = new CloudConnectionManager(null, c => new SimulatedDeliveryVehicle(31.5204, 74.3587)))
                    {
                        CloudConnectionManager.Instance = m;
                        var cfg = new CloudConfig
                        {
                            ApiKey = "test-key", DatabaseUrl = "https://example-rtdb.invalid", StationId = "aeroaid-01",
                            Simulation = true
                        };
                        typeof(CloudConnectionManager).GetMethod("Configure", BindingFlags.NonPublic | BindingFlags.Instance)
                            .Invoke(m, new object[] { cfg });
                        Assert.IsNotNull(m.Processor, "processor created by configuration");
                        Assert.IsTrue(m.Vehicle.IsSimulated);

                        var now = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
                        m.Processor.OnRequestsSnapshot(new JObject
                        {
                            ["-ReqAwaiting000001"] = Req("-ReqAwaiting000001", "userA", 31.5221, 74.3594, RequestStatus.AwaitingApproval, now),
                            ["-ReqRejected000002"] = Req("-ReqRejected000002", "userB", 31.5300, 74.3500, RequestStatus.Rejected, now)
                        });

                        using (var view = new CloudConnectionView { Size = new Size(1280, 1500) })
                        {
                            view.CreateControl();
                            view.RefreshAll();
                            var list = (ListView)typeof(CloudConnectionView).GetField("requestList", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(view);
                            Assert.AreEqual(2, list.Items.Count, "both requests are listed");
                            Shot(view, "cloud_page_requests.png");
                        }
                    }
                }
                finally
                {
                    CloudConnectionManager.Instance = previous;
                }
            });
        }
    }
}
