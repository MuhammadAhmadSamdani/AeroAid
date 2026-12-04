using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MissionPlanner.AeroAid.Cloud;
using MissionPlanner.AeroAid.Telemetry;
using Newtonsoft.Json.Linq;

namespace MissionPlanner.AeroAid.Tests
{
    /// <summary>
    /// The delivery workflow against an in-memory Firebase and the SIMULATED aircraft (no MAVLink link exists in these
    /// tests). Covers validation, operator approval/rejection, launch, progress, failures, cancellation races,
    /// reconnection and restart behaviour.
    /// </summary>
    [TestClass]
    public class CloudDeliveryWorkflowTests
    {
        internal sealed class FakeLink : ICloudLink
        {
            public readonly Dictionary<string, JObject> Db = new Dictionary<string, JObject>();
            public readonly Dictionary<string, JObject> Clients = new Dictionary<string, JObject>();
            public readonly HashSet<string> BlockedUsers = new HashSet<string>();
            public readonly List<string> Events = new List<string>();
            public readonly List<string> History = new List<string>();
            public readonly List<JObject> Missions = new List<JObject>();
            public bool IsOnline { get; set; } = true;
            public long Offset;
            public long ServerNowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + Offset;

            public Task<TransitionOutcome> TransitionAsync(string id, string[] from, string to, string message)
            {
                if (!IsOnline) return Task.FromResult(new TransitionOutcome { Kind = TransitionKind.Offline, Error = "offline" });
                if (!Db.TryGetValue(id, out var cur)) return Task.FromResult(new TransitionOutcome { Kind = TransitionKind.StatusChanged });
                if (!from.Contains((string)cur["status"]))
                    return Task.FromResult(new TransitionOutcome { Kind = TransitionKind.StatusChanged, Current = DeliveryRequest.Parse(id, cur) });
                cur["status"] = to;
                cur["updatedAt"] = ServerNowMs();
                if (message != null) cur["message"] = message;
                History.Add(to);
                return Task.FromResult(new TransitionOutcome { Kind = TransitionKind.Committed, Current = DeliveryRequest.Parse(id, cur) });
            }

            public Task<JObject> GetClientAsync(string userId) => Task.FromResult(Clients.TryGetValue(userId, out var c) ? c : null);
            public Task<bool> IsBlockedAsync(string userId) => Task.FromResult(BlockedUsers.Contains(userId));
            public void PublishMission(JObject mission) => Missions.Add(mission);
            public void PublishEvent(string type, DeliveryRequest r, string message) => Events.Add(type);

            public JObject Snapshot() => new JObject(Db.Select(kv => new JProperty(kv.Key, kv.Value.DeepClone())));

            public string Submit(string uid, double lat, double lng, double acc = 8, long ttl = 600000)
            {
                var id = PushId.Next(ServerNowMs());
                var now = ServerNowMs();
                Db[id] = CloudProtocolTests.Request(id, uid, lat, lng, acc, "PENDING", now, now + ttl);
                Clients[uid] = new JObject { ["userId"] = uid, ["pairedAt"] = now - 60000, ["activeRequestId"] = id };
                return id;
            }

            public void Cancel(string id)
            {
                Db[id]["status"] = "CANCELLED";
                History.Add("CANCELLED(user)");
            }
        }

        private const double HomeLat = 31.5204, HomeLng = 74.3587;

        private static (DeliveryRequestProcessor p, FakeLink link, SimulatedDeliveryVehicle sim, List<string> dialogs) Make(bool confirm = true)
        {
            var link = new FakeLink();
            var dialogs = new List<string>();
            var sim = new SimulatedDeliveryVehicle(HomeLat, HomeLng, speedMs: 12, climbMs: 3, timeScale: 25)
            {
                ConfirmHandler = (title, text) =>
                {
                    dialogs.Add(title);
                    return confirm;
                }
            };
            var p = new DeliveryRequestProcessor(sim, link, new DeliveryOptions
            {
                CruiseAltitude = 20, DropAltitude = 8, HoverSeconds = 3, MaxRangeM = 3000, AreaRadiusM = 3000,
                MinSatellites = 6, MinBatteryPercent = 30, LaunchWindowMinutes = 10
            });
            return (p, link, sim, dialogs);
        }

        private static async Task Sync(DeliveryRequestProcessor p, FakeLink link, string id = null)
        {
            p.OnRequestsSnapshot(link.Snapshot());
            if (id != null) await p.ValidateAsync(id);
            p.OnRequestsSnapshot(link.Snapshot());
        }

        private static async Task<List<string>> FlyUntilIdle(DeliveryRequestProcessor p, FakeLink link, SimulatedDeliveryVehicle sim, int maxSeconds = 120)
        {
            var until = DateTime.UtcNow.AddSeconds(maxSeconds);
            while (p.ActiveId != null && DateTime.UtcNow < until)
            {
                await p.TickAsync();
                p.OnRequestsSnapshot(link.Snapshot());
                await Task.Delay(50);
            }

            Assert.IsNull(p.ActiveId, "delivery did not finish");
            return link.History;
        }

        [TestMethod]
        [Timeout(120000)]
        public async Task FullDeliveryIsSynchronisedStepByStep()
        {
            var (p, link, sim, dialogs) = Make();
            using (sim)
            {
                var id = link.Submit("user-1", HomeLat + 0.0018, HomeLng); // ~200 m north
                await Sync(p, link, id);
                Assert.AreEqual(RequestStatus.AwaitingApproval, (string)link.Db[id]["status"]);
                Assert.IsFalse(sim.Capture().Armed, "validation must never touch the aircraft");
                Assert.AreEqual(MissionStatus.AwaitingApproval, p.MissionStatusText);

                Assert.IsNull(await p.ApproveAsync(id));
                Assert.AreEqual(RequestStatus.Approved, (string)link.Db[id]["status"]);
                Assert.IsFalse(sim.Capture().Armed, "approval uploads the mission but must not arm");

                Assert.IsNull(await p.LaunchAsync(id));
                Assert.IsTrue(sim.Capture().Armed);
                var history = await FlyUntilIdle(p, link, sim);
                CollectionAssert.AreEqual(new[] { "VALIDATING", "AWAITING_APPROVAL", "APPROVED", "IN_PROGRESS", "ARRIVED", "COMPLETED" }, history.ToArray());
                CollectionAssert.AreEqual(new[] { "Approve delivery", "Launch delivery" }, dialogs.ToArray(), "every aircraft action was confirmed");
                Assert.IsTrue(link.Events.Contains("MISSION_LAUNCH") && link.Events.Contains("MISSION_LANDED"));
                Assert.IsNull(link.Missions.Last(), "mission cleared after landing");
                Assert.IsTrue(link.Missions.Any(m => m != null && m["etaSeconds"] != null && m["distanceRemaining"] != null));
                foreach (var m in link.Missions.Where(x => x != null))
                    foreach (var forbidden in new[] { "destination", "latitude", "longitude", "lat", "lng", "email" })
                        Assert.IsFalse(m.Descendants().OfType<JProperty>().Any(pr => pr.Name == forbidden), "mission (readable by every paired user) must not contain " + forbidden);
                var end = sim.Capture();
                Assert.IsFalse(end.Armed);
                Assert.IsTrue(end.DistToHome < 2, "landed at home");
                Assert.AreEqual(MissionStatus.Idle, p.MissionStatusText);
            }
        }

        [TestMethod]
        public async Task OperatorRejection()
        {
            var (p, link, sim, _) = Make();
            using (sim)
            {
                var id = link.Submit("user-1", HomeLat + 0.001, HomeLng);
                await Sync(p, link, id);
                Assert.IsNull(await p.RejectAsync(id, "Weather"));
                Assert.AreEqual(RequestStatus.Rejected, (string)link.Db[id]["status"]);
                Assert.AreEqual("Weather", (string)link.Db[id]["message"]);
                Assert.IsFalse(sim.Capture().Armed);
            }
        }

        [TestMethod]
        public async Task DeclinedApprovalDialogChangesNothing()
        {
            var (p, link, sim, _) = Make(confirm: false);
            using (sim)
            {
                var id = link.Submit("user-1", HomeLat + 0.001, HomeLng);
                await Sync(p, link, id);
                Assert.AreEqual("Not approved.", await p.ApproveAsync(id));
                Assert.AreEqual(RequestStatus.AwaitingApproval, (string)link.Db[id]["status"]);
                Assert.IsNull(p.ActiveId);
            }
        }

        [TestMethod]
        public async Task InvalidRequestsAreRejectedAutomatically()
        {
            var (p, link, sim, _) = Make();
            using (sim)
            {
                var far = link.Submit("user-far", HomeLat + 0.2, HomeLng); // ~22 km
                var inaccurate = link.Submit("user-acc", HomeLat + 0.001, HomeLng, acc: 900);
                var zero = link.Submit("user-zero", 0, 0);
                var unpaired = link.Submit("user-x", HomeLat + 0.001, HomeLng);
                link.Clients.Remove("user-x");
                var blocked = link.Submit("user-b", HomeLat + 0.001, HomeLng);
                link.BlockedUsers.Add("user-b");
                var expired = link.Submit("user-e", HomeLat + 0.001, HomeLng, ttl: 1000);
                await Task.Delay(1200);
                p.OnRequestsSnapshot(link.Snapshot());
                foreach (var id in new[] { far, inaccurate, zero, unpaired, blocked, expired }) await p.ValidateAsync(id);
                Assert.AreEqual("REJECTED", (string)link.Db[far]["status"]);
                StringAssert.Contains((string)link.Db[far]["message"], "operating area");
                Assert.AreEqual("REJECTED", (string)link.Db[inaccurate]["status"]);
                Assert.AreEqual("REJECTED", (string)link.Db[zero]["status"]);
                Assert.AreEqual("REJECTED", (string)link.Db[unpaired]["status"]);
                Assert.AreEqual("REJECTED", (string)link.Db[blocked]["status"]);
                Assert.AreEqual("EXPIRED", (string)link.Db[expired]["status"]);
                Assert.IsFalse(sim.Capture().Armed);
            }
        }

        [TestMethod]
        public async Task DuplicateRequestFromSameUserIsRejected()
        {
            var (p, link, sim, _) = Make();
            using (sim)
            {
                var first = link.Submit("user-1", HomeLat + 0.001, HomeLng);
                await Sync(p, link, first);
                // a second unfinished request from the same user (e.g. replayed write): never accepted
                var second = PushId.Next(link.ServerNowMs());
                var now = link.ServerNowMs();
                link.Db[second] = CloudProtocolTests.Request(second, "user-1", HomeLat + 0.002, HomeLng, 5, "PENDING", now, now + 600000);
                await Sync(p, link, second);
                Assert.AreEqual("AWAITING_APPROVAL", (string)link.Db[first]["status"]);
                Assert.AreEqual("REJECTED", (string)link.Db[second]["status"]);
                StringAssert.Contains((string)link.Db[second]["message"], "Duplicate");
                // the same request delivered twice by the stream is validated once
                var before = link.History.Count;
                await Sync(p, link, first);
                Assert.AreEqual(before, link.History.Count);
            }
        }

        [TestMethod]
        public async Task OneActiveDeliveryAtATime()
        {
            var (p, link, sim, _) = Make();
            using (sim)
            {
                var a = link.Submit("user-a", HomeLat + 0.001, HomeLng);
                var b = link.Submit("user-b", HomeLat - 0.001, HomeLng);
                await Sync(p, link, a);
                await p.ValidateAsync(b);
                p.OnRequestsSnapshot(link.Snapshot());
                Assert.IsNull(await p.ApproveAsync(a));
                var err = await p.ApproveAsync(b);
                StringAssert.Contains(err, "Another delivery is active");
                Assert.AreEqual("AWAITING_APPROVAL", (string)link.Db[b]["status"], "queued, never executed automatically");
                Assert.IsNull(await p.AbortAsync(a), "withdraw before launch");
                Assert.AreEqual("FAILED", (string)link.Db[a]["status"]);
                Assert.IsFalse(sim.Capture().Armed);
                Assert.IsNull(p.ActiveId);
                Assert.AreEqual("AWAITING_APPROVAL", (string)link.Db[b]["status"], "the queued request still waits for the operator");
            }
        }

        [TestMethod]
        public async Task PreflightChecksBlockApproval()
        {
            var (p, link, sim, _) = Make();
            using (sim)
            {
                var id = link.Submit("user-1", HomeLat + 0.001, HomeLng);
                await Sync(p, link, id);
                sim.LinkConnected = false;
                var err = await p.ApproveAsync(id);
                StringAssert.Contains(err, "drone");
                sim.LinkConnected = true;
                p.Options.MinBatteryPercent = 101; // battery below requirement
                StringAssert.Contains(await p.ApproveAsync(id), "Battery");
                p.Options.MinBatteryPercent = 30;
                p.Options.MaxRangeM = 50;
                StringAssert.Contains(await p.ApproveAsync(id), "maximum");
                Assert.AreEqual("AWAITING_APPROVAL", (string)link.Db[id]["status"]);
                link.IsOnline = false;
                p.Options.MaxRangeM = 3000;
                StringAssert.Contains(await p.ApproveAsync(id), "Firebase");
            }
        }

        [TestMethod]
        public async Task RequesterCancelsDuringApprovalDialog()
        {
            var link = new FakeLink();
            string id = null;
            var sim = new SimulatedDeliveryVehicle(HomeLat, HomeLng);
            sim.ConfirmHandler = (t, x) =>
            {
                link.Cancel(id); // user cancels on the website while the operator reads the dialog
                return true;
            };
            using (sim)
            {
                var p = new DeliveryRequestProcessor(sim, link, new DeliveryOptions());
                id = link.Submit("user-1", HomeLat + 0.001, HomeLng);
                await Sync(p, link, id);
                var err = await p.ApproveAsync(id);
                Assert.IsNotNull(err);
                Assert.AreEqual("CANCELLED", (string)link.Db[id]["status"], "a cancelled request is never overwritten");
                Assert.IsNull(p.ActiveId);
                Assert.IsFalse(sim.Capture().Armed);
            }
        }

        [TestMethod]
        public async Task OfflineRequestsAreOnlyValidatedAfterReconnect()
        {
            var (p, link, sim, dialogs) = Make();
            using (sim)
            {
                link.IsOnline = false;
                var id = link.Submit("user-1", HomeLat + 0.001, HomeLng);
                p.OnRequestsSnapshot(link.Snapshot());
                await p.TickAsync();
                Assert.AreEqual("PENDING", (string)link.Db[id]["status"]);
                link.IsOnline = true;
                p.OnRequestsSnapshot(link.Snapshot());
                for (var i = 0; i < 20 && (string)link.Db[id]["status"] != "AWAITING_APPROVAL"; i++)
                {
                    await p.TickAsync();
                    await Task.Delay(20);
                }

                Assert.AreEqual("AWAITING_APPROVAL", (string)link.Db[id]["status"]);
                Assert.AreEqual(0, dialogs.Count, "no operator action was triggered automatically");
                Assert.IsFalse(sim.Capture().Armed, "nothing executed after reconnection");
            }
        }

        [TestMethod]
        public async Task RestartNeverLaunchesApprovedRequests()
        {
            var (p, link, sim, dialogs) = Make();
            using (sim)
            {
                var id = link.Submit("user-1", HomeLat + 0.001, HomeLng);
                link.Db[id]["status"] = "APPROVED"; // approved by a previous Ground Station session
                p.OnRequestsSnapshot(link.Snapshot());
                await Task.Delay(50);
                Assert.AreEqual("FAILED", (string)link.Db[id]["status"]);
                StringAssert.Contains((string)link.Db[id]["message"], "Nothing was flown");
                Assert.IsFalse(sim.Capture().Armed);
                Assert.AreEqual(0, dialogs.Count);
            }
        }

        [TestMethod]
        [Timeout(120000)]
        public async Task FailsafeBeforeArrivalIsReportedAsFailed()
        {
            var (p, link, sim, _) = Make();
            using (sim)
            {
                var id = link.Submit("user-1", HomeLat + 0.004, HomeLng);
                await Sync(p, link, id);
                Assert.IsNull(await p.ApproveAsync(id));
                Assert.IsNull(await p.LaunchAsync(id));
                var until = DateTime.UtcNow.AddSeconds(60);
                while ((string)link.Db[id]["status"] != "IN_PROGRESS" && DateTime.UtcNow < until)
                {
                    await p.TickAsync();
                    p.OnRequestsSnapshot(link.Snapshot());
                    await Task.Delay(50);
                }

                sim.TriggerFailsafeRtl();
                var history = await FlyUntilIdle(p, link, sim);
                Assert.AreEqual("FAILED", (string)link.Db[id]["status"]);
                StringAssert.Contains((string)link.Db[id]["message"], "returning before delivery");
                CollectionAssert.DoesNotContain(history, "COMPLETED");
                Assert.IsFalse(sim.Capture().Armed);
            }
        }

        [TestMethod]
        public async Task ExpiredWhileAwaitingApproval()
        {
            var (p, link, sim, _) = Make();
            using (sim)
            {
                var id = link.Submit("user-1", HomeLat + 0.001, HomeLng, ttl: 1500);
                await Sync(p, link, id);
                Assert.AreEqual("AWAITING_APPROVAL", (string)link.Db[id]["status"]);
                await Task.Delay(1700);
                await p.TickAsync();
                Assert.AreEqual("EXPIRED", (string)link.Db[id]["status"]);
                StringAssert.Contains(await p.ApproveAsync(id), "Expired");
            }
        }

        [TestMethod]
        public void SimulatedVehicleIsIsolatedFromMavlink()
        {
            // the simulator type has no dependency on the MAVLink link: no field of type MAVLinkInterface
            var fields = typeof(SimulatedDeliveryVehicle).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            Assert.IsFalse(fields.Any(f => typeof(MAVLinkInterface).IsAssignableFrom(f.FieldType)));
            using (var sim = new SimulatedDeliveryVehicle(HomeLat, HomeLng))
            {
                Assert.IsTrue(sim.IsSimulated);
                Assert.AreEqual("SIMULATOR", sim.Capture().PortName);
            }
        }
    }
}
