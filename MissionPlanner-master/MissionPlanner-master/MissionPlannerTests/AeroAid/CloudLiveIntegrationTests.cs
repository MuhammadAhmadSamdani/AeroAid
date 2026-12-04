using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MissionPlanner.AeroAid.Cloud;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MissionPlanner.AeroAid.Tests
{
    /// <summary>
    /// LIVE end-to-end test against the real Firebase project (aeroaid-6dce2) and its deployed security rules.
    ///
    /// The real CloudConnectionManager runs in SIMULATION mode (simulated aircraft; no MAVLink link exists) on a
    /// temporary "sim-gcs-*" station. A second and third temporary account act as the website user and an attacker,
    /// using exactly the REST calls the web app makes (src/lib/api.js). Everything is deleted at the end.
    ///
    /// Runs only with AEROAID_LIVE=1 and a logged-in Firebase CLI (used solely to provision/remove the temporary
    /// station owner - the Ground Station itself never uses admin credentials). Otherwise Inconclusive.
    /// </summary>
    [TestClass]
    public class CloudLiveIntegrationTests
    {
        private const double HomeLat = 31.5204, HomeLng = 74.3587;

        // ------------------------------------------------------------------ fault injection (network interruption)

        private sealed class FaultHandler : DelegatingHandler
        {
            public volatile bool Offline;

            public FaultHandler() : base(new HttpClientHandler()) { }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                if (Offline) throw new HttpRequestException("SIMULATED NETWORK OUTAGE");
                var res = await base.SendAsync(request, ct).ConfigureAwait(false);
                if (res.Content?.Headers.ContentType?.MediaType == "text/event-stream")
                {
                    var inner = await res.Content.ReadAsStreamAsync().ConfigureAwait(false);
                    var wrapped = new StreamContent(new FaultStream(inner, this));
                    foreach (var h in res.Content.Headers) wrapped.Headers.TryAddWithoutValidation(h.Key, h.Value);
                    res.Content = wrapped;
                }

                return res;
            }
        }

        private sealed class FaultStream : Stream
        {
            private readonly Stream inner;
            private readonly FaultHandler h;
            public FaultStream(Stream inner, FaultHandler h) { this.inner = inner; this.h = h; }

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            {
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    var read = inner.ReadAsync(buffer, offset, count, cts.Token);
                    while (!read.IsCompleted)
                    {
                        if (h.Offline) throw new IOException("SIMULATED NETWORK OUTAGE (stream)");
                        await Task.WhenAny(read, Task.Delay(200)).ConfigureAwait(false);
                    }

                    if (h.Offline) throw new IOException("SIMULATED NETWORK OUTAGE (stream)");
                    return await read.ConfigureAwait(false);
                }
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                // the inner read blocks; an outage abandons it and the caller then disposes this stream (and inner)
                var read = Task.Factory.StartNew(() => inner.Read(buffer, offset, count), TaskCreationOptions.LongRunning);
                while (!read.Wait(200))
                    if (h.Offline) throw new IOException("SIMULATED NETWORK OUTAGE (stream)");
                if (h.Offline) throw new IOException("SIMULATED NETWORK OUTAGE (stream)");
                return read.GetAwaiter().GetResult();
            }
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
            public override void SetLength(long v) => throw new NotSupportedException();
            public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
            protected override void Dispose(bool d) { if (d) inner.Dispose(); base.Dispose(d); }
        }

        // ------------------------------------------------------------------ helpers

        private static readonly HttpClient http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        private readonly List<JObject> results = new List<JObject>();
        private string dbUrl;

        private static string AdminToken()
        {
            try
            {
                var psi = new ProcessStartInfo("cmd.exe", "/c firebase projects:list --json") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                using (var p = Process.Start(psi)) { p.StandardOutput.ReadToEnd(); p.WaitForExit(60000); }
            }
            catch (Exception)
            {
            }

            var f = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "configstore", "firebase-tools.json");
            if (!File.Exists(f)) return null;
            var t = JObject.Parse(File.ReadAllText(f))["tokens"];
            return (string)t?["access_token"];
        }

        private async Task<(int status, JToken body)> Rest(string method, string path, JToken body, string idToken = null, string admin = null, string query = null)
        {
            var url = dbUrl + "/" + path + ".json";
            var q = new List<string>();
            if (idToken != null) q.Add("auth=" + Uri.EscapeDataString(idToken));
            if (admin != null) q.Add("access_token=" + Uri.EscapeDataString(admin));
            if (query != null) q.Add(query);
            if (q.Count > 0) url += "?" + string.Join("&", q);
            // idempotent calls are retried once on a transport failure so a real internet blip does not fail the run
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    using (var req = new HttpRequestMessage(new HttpMethod(method), url))
                    {
                        if (body != null) req.Content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json");
                        using (var res = await http.SendAsync(req))
                        {
                            var text = await res.Content.ReadAsStringAsync();
                            JToken j = null;
                            try { j = string.IsNullOrEmpty(text) ? null : JToken.Parse(text); } catch (JsonException) { }
                            return ((int)res.StatusCode, j);
                        }
                    }
                }
                catch (HttpRequestException) when (attempt < 3 && method != "POST")
                {
                    await Task.Delay(1000);
                }
            }
        }

        private static JObject Sv => new JObject { [".sv"] = "timestamp" };

        private async Task Step(string name, Func<Task<string>> body)
        {
            var sw = Stopwatch.StartNew();
            string note = null, error = null;
            try
            {
                note = await body();
            }
            catch (Exception ex)
            {
                error = ex is AssertFailedException ? ex.Message : ex.GetType().Name + ": " + ex.Message;
            }

            results.Add(new JObject { ["name"] = name, ["ok"] = error == null, ["ms"] = sw.ElapsedMilliseconds, ["note"] = note ?? error });
            Console.WriteLine((error == null ? "PASS " : "FAIL ") + name + " (" + sw.ElapsedMilliseconds + " ms)" + (note != null ? " - " + note : "") + (error != null ? " - " + error : ""));
        }

        private static async Task<T> Until<T>(Func<Task<T>> f, Func<T, bool> ok, int timeoutMs, string what)
        {
            var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            T last = default(T);
            while (DateTime.UtcNow < until)
            {
                last = await f();
                if (ok(last)) return last;
                await Task.Delay(300);
            }

            throw new AssertFailedException("Timed out waiting for " + what + " (last: " + (last == null ? "null" : last.ToString()) + ")");
        }

        private static string NewEmail(string label) =>
            "aeroaid-gcs-ci-" + label + "-" + Guid.NewGuid().ToString("N").Substring(0, 8) + "@example.com";

        private static string NewPassword()
        {
            var b = new byte[18];
            using (var r = RandomNumberGenerator.Create()) r.GetBytes(b);
            return Convert.ToBase64String(b);
        }

        // ------------------------------------------------------------------ the test

        [TestMethod]
        [Timeout(600000)]
        public async Task LiveFirebaseEndToEnd()
        {
            if (Environment.GetEnvironmentVariable("AEROAID_LIVE") != "1")
                Assert.Inconclusive("Set AEROAID_LIVE=1 (and log in with the Firebase CLI) to run the live Firebase test.");
            TestEnv.Init();
            var admin = AdminToken();
            if (admin == null) Assert.Inconclusive("Firebase CLI is not logged in.");

            dbUrl = CloudSettings.DefaultDatabaseUrl;
            var apiKey = CloudSettings.DefaultApiKey;
            var station = "sim-gcs-" + Guid.NewGuid().ToString("N").Substring(0, 6);
            var authClient = new FirebaseAuthClient(http, apiKey);
            var accounts = new List<FirebaseSession>();
            FirebaseSession owner = null, user = null, attacker = null;
            string ownerPw = NewPassword();
            var fault = new FaultHandler();
            var ctx = new SerialSynchronizationContext("live-test ui");
            CloudConnectionManager m = null;
            var dialogs = new ConcurrentQueue<string>();
            var cfg = new CloudConfig
            {
                ApiKey = apiKey, DatabaseUrl = dbUrl, StationId = station, StationName = "AeroAid GCS CI", Simulation = true,
                TelemetryIntervalMs = 1000, HeartbeatIntervalMs = 3000, WebsiteUrl = CloudSettings.DefaultWebsiteUrl
            };
            string R(string p) => CloudProtocol.Station(station) + p;

            try
            {
                await Step("Firebase authentication: station, website user and attacker accounts", async () =>
                {
                    owner = await authClient.SignUpAsync(NewEmail("station"), ownerPw);
                    user = await authClient.SignUpAsync(NewEmail("user"), NewPassword());
                    attacker = await authClient.SignUpAsync(NewEmail("attacker"), NewPassword());
                    accounts.AddRange(new[] { owner, user, attacker });
                    var refreshed = await authClient.RefreshAsync(owner.RefreshToken, owner.Email);
                    Assert.AreEqual(owner.Uid, refreshed.Uid, "refresh token works");
                    try
                    {
                        await authClient.SignInAsync(owner.Email, "wrong-password");
                        Assert.Fail("wrong password accepted");
                    }
                    catch (FirebaseException ex) when (ex.Kind == FirebaseErrorKind.InvalidCredentials) { }

                    return "3 temporary accounts; token refresh OK; wrong password refused";
                });

                await Step("Not-owner account cannot bring the station online", async () =>
                {
                    var probe = new CloudConnectionManager(null, c => new SimulatedDeliveryVehicle(HomeLat, HomeLng), null);
                    Assert.IsNull(await probe.SignInAsync(cfg, owner.Email, ownerPw));
                    probe.Connect(cfg);
                    await Until(() => Task.FromResult(probe.State), s => s == CloudState.NotOwner, 20000, "NotOwner");
                    await probe.DisconnectAsync();
                    return "state NotOwner before provisioning: " + probe.StateDetail.Substring(0, Math.Min(60, probe.StateDetail.Length)) + "...";
                });

                await Step("Provision station owner (Firebase CLI admin token, outside the GCS)", async () =>
                {
                    var r = await Rest("PUT", R("/owner"), owner.Uid, admin: admin);
                    Assert.AreEqual(200, r.status, r.body?.ToString());
                    return station;
                });

                await Step("Ground Station connects: presence online (outbound HTTPS only)", async () =>
                {
                    m = new CloudConnectionManager(ctx, c =>
                    {
                        var sim = new SimulatedDeliveryVehicle(HomeLat, HomeLng, 12, 3, 10);
                        sim.ConfirmHandler = (title, text) => { dialogs.Enqueue(title); return true; };
                        return sim;
                    }, fault);
                    Assert.IsNull(await m.SignInAsync(cfg, owner.Email, ownerPw));
                    m.Connect(cfg);
                    await Until(() => Task.FromResult(m.State), s => s == CloudState.Online, 30000, "Online");
                    var p = await Until(() => Rest("GET", R("/presence"), null, admin: admin), x => x.body?["online"]?.Value<bool>() == true, 10000, "presence");
                    Assert.AreEqual(1, (int)p.body["protocolVersion"]);
                    Assert.AreEqual(true, (bool)p.body["simulated"]);
                    var age = m.ServerNowMs() - (long)p.body["lastSeen"];
                    Assert.IsTrue(Math.Abs(age) < 15000, "lastSeen is server time: age " + age);
                    await m.CheckWebsiteAsync();
                    Assert.AreEqual(true, m.WebsiteReachable, "website status: " + m.WebsiteDetail);
                    return $"online; latency {m.LatencyMs} ms; clock offset {m.ServerOffsetMs} ms; website {cfg.WebsiteUrl} {m.WebsiteDetail}";
                });

                await Step("Telemetry publishing ~1 Hz with server timestamps", async () =>
                {
                    var a = await Until(() => Rest("GET", R("/telemetry"), null, admin: admin), x => x.body?["updatedAt"] != null, 10000, "telemetry");
                    await Task.Delay(3200);
                    var b = await Rest("GET", R("/telemetry"), null, admin: admin);
                    var dt = (long)b.body["updatedAt"] - (long)a.body["updatedAt"];
                    Assert.IsTrue(dt >= 2000 && dt <= 5000, "3.2 s apart but updatedAt moved " + dt + " ms");
                    Assert.AreEqual(true, (bool)b.body["connected"]);
                    foreach (var k in new[] { "flightMode", "voltage", "batteryPercent", "altitude", "satellites", "gpsFix", "armed", "latitude", "longitude", "groundSpeed", "heading", "missionStatus" })
                        Assert.IsNotNull(b.body[k], k);
                    return "updatedAt advanced " + dt + " ms over 3.2 s; all 14 fields present";
                });

                string code = null;
                await Step("Authenticated pairing: wrong code refused, valid code accepted", async () =>
                {
                    code = await ctx.Run(() => m.GeneratePairingCodeAsync());
                    var bad = await Rest("PUT", R("/clients/" + attacker.Uid), new JObject { ["userId"] = attacker.Uid, ["pairingCode"] = "ZZZZ9999", ["pairedAt"] = Sv }, attacker.IdToken);
                    Assert.AreNotEqual(200, bad.status, "wrong code accepted");
                    var noCode = await Rest("GET", R("/telemetry"), null, user.IdToken);
                    Assert.AreNotEqual(200, noCode.status, "station ID alone must not give access");
                    var ok = await Rest("PUT", R("/clients/" + user.Uid), new JObject { ["userId"] = user.Uid, ["pairingCode"] = code, ["pairedAt"] = Sv, ["email"] = user.Email }, user.IdToken);
                    Assert.AreEqual(200, ok.status, ok.body?.ToString());
                    return "code " + PairingCode.Format(code) + "; wrong code → HTTP " + bad.status;
                });

                await Step("Website telemetry reception (paired user, live and fresh)", async () =>
                {
                    var t = await Rest("GET", R("/telemetry"), null, user.IdToken);
                    Assert.AreEqual(200, t.status);
                    var age = m.ServerNowMs() - (long)t.body["updatedAt"];
                    Assert.IsTrue(age < 5000, "telemetry age " + age + " ms (website stale threshold 5000)");
                    var p = await Rest("GET", R("/presence"), null, user.IdToken);
                    Assert.AreEqual(true, (bool)p.body["online"]);
                    // streaming like the SDK: one update arrives within a few seconds
                    var stream = new FirebaseRestClient(http, dbUrl, _ => Task.FromResult(user.IdToken));
                    var got = 0;
                    using (var cts = new CancellationTokenSource(8000))
                    {
                        try { await stream.ListenAsync(R("/telemetry/updatedAt"), e => { if (++got >= 2) cts.Cancel(); }, cts.Token); }
                        catch (OperationCanceledException) { }
                    }

                    Assert.IsTrue(got >= 2, "streamed updates: " + got);
                    return $"age {age} ms; {got} streamed updates";
                });

                await Step("Unauthorized access is rejected by the rules", async () =>
                {
                    var checks = new List<string>();
                    async Task Denied(string what, Task<(int status, JToken body)> call)
                    {
                        var r = await call;
                        Assert.IsTrue(r.status == 401 || r.status == 403, what + " was allowed (HTTP " + r.status + ")");
                        checks.Add(what);
                    }

                    await Denied("anonymous read telemetry", Rest("GET", R("/telemetry"), null));
                    await Denied("unpaired read telemetry", Rest("GET", R("/telemetry"), null, attacker.IdToken));
                    await Denied("unpaired submit request", Rest("PATCH", R(""), new JObject
                    {
                        ["requests/-Nattack00001"] = CloudProtocolTests.Request("-Nattack00001", attacker.Uid), ["clients/" + attacker.Uid + "/activeRequestId"] = "-Nattack00001"
                    }, attacker.IdToken));
                    await Denied("website writes telemetry", Rest("PATCH", R("/telemetry"), new JObject { ["armed"] = true }, user.IdToken));
                    await Denied("website writes presence (impersonation)", Rest("PATCH", R("/presence"), new JObject { ["online"] = true }, user.IdToken));
                    await Denied("website writes mission", Rest("PUT", R("/mission"), new JObject { ["status"] = "APPROVED" }, user.IdToken));
                    await Denied("website takes ownership", Rest("PUT", R("/owner"), user.Uid, user.IdToken));
                    await Denied("website creates pairing code", Rest("PUT", R("/pairingCodes/ABCD2345"), new JObject { ["expiresAt"] = 9999999999999 }, user.IdToken));
                    await Denied("website writes events", Rest("PUT", R("/events/x"), new JObject { ["type"] = "FAKE" }, user.IdToken));
                    return checks.Count + " denials: " + string.Join(", ", checks);
                });

                async Task<string> Submit(double lat, double lng, double acc, long ttlMs, string msg = "CI delivery request")
                {
                    var id = PushId.Next(m.ServerNowMs());
                    var payload = new JObject
                    {
                        ["requestId"] = id, ["userId"] = user.Uid, ["type"] = "DELIVERY_REQUEST", ["latitude"] = Math.Round(lat, 7),
                        ["longitude"] = Math.Round(lng, 7), ["accuracy"] = acc, ["status"] = "PENDING", ["createdAt"] = Sv, ["updatedAt"] = Sv,
                        ["expiresAt"] = m.ServerNowMs() + ttlMs, ["message"] = msg
                    };
                    var r = await Rest("PATCH", R(""), new JObject { ["requests/" + id] = payload, ["clients/" + user.Uid + "/activeRequestId"] = id }, user.IdToken);
                    if (r.status != 200) throw new AssertFailedException("submit refused: HTTP " + r.status + " " + r.body);
                    return id;
                }

                async Task<JObject> Req(string id) => (await Rest("GET", R("/requests/" + id), null, user.IdToken)).body as JObject;
                Task<JObject> WaitStatus(string id, string status, int ms = 20000) =>
                    Until(() => Req(id), x => (string)x?["status"] == status, ms, id + " → " + status);

                string first = null;
                await Step("Delivery request reception and automatic validation", async () =>
                {
                    first = await Submit(HomeLat + 0.002, HomeLng, 9, CloudProtocol.RequestTtlMs);
                    var r = await WaitStatus(first, "AWAITING_APPROVAL");
                    var proc = m.Processor;
                    var local = await ctx.Run(() => Task.FromResult(proc.Get(first)?.Status));
                    Assert.AreEqual("AWAITING_APPROVAL", local);
                    Assert.IsFalse(m.Vehicle.Capture().Armed, "validation never arms");
                    return (string)r["message"];
                });

                await Step("Duplicate request while one is active is refused", async () =>
                {
                    try
                    {
                        await Submit(HomeLat + 0.001, HomeLng, 5, CloudProtocol.RequestTtlMs);
                        Assert.Fail("second concurrent request accepted");
                    }
                    catch (AssertFailedException ex) when (ex.Message.StartsWith("submit refused")) { }

                    return "rules refused the second request (one unfinished request per user)";
                });

                await Step("Website cannot approve its own request", async () =>
                {
                    var r = await Rest("PATCH", R("/requests/" + first), new JObject { ["status"] = "APPROVED", ["updatedAt"] = Sv }, user.IdToken);
                    Assert.IsTrue(r.status == 401 || r.status == 403, "HTTP " + r.status);
                    Assert.AreEqual("AWAITING_APPROVAL", (string)(await Req(first))["status"]);
                    return "HTTP " + r.status;
                });

                await Step("Operator rejection reaches the website", async () =>
                {
                    var err = await ctx.Run(() => m.Processor.RejectAsync(first, "CI: rejected by operator"));
                    Assert.IsNull(err, err);
                    var r = await WaitStatus(first, "REJECTED");
                    Assert.AreEqual("CI: rejected by operator", (string)r["message"]);
                    return "REJECTED with message";
                });

                await Step("Invalid destination (accuracy ±800 m) is rejected by the Ground Station", async () =>
                {
                    var bad = await Submit(HomeLat + 0.001, HomeLng, 800, CloudProtocol.RequestTtlMs);
                    var r = await WaitStatus(bad, "REJECTED");
                    StringAssert.Contains((string)r["message"], "accuracy");
                    var outOfRange = await Rest("PATCH", R(""), new JObject
                    {
                        ["requests/-Nrange000001"] = CloudProtocolTests.Request("-Nrange000001", user.Uid, lat: 95), ["clients/" + user.Uid + "/activeRequestId"] = "-Nrange000001"
                    }, user.IdToken);
                    Assert.AreNotEqual(200, outOfRange.status, "latitude 95 accepted by the rules");
                    return "GCS: " + (string)r["message"] + " | rules refused latitude 95";
                });

                await Step("Destination outside the operating area is rejected", async () =>
                {
                    var far = await Submit(HomeLat + 0.1, HomeLng, 10, CloudProtocol.RequestTtlMs); // ~11 km
                    var r = await WaitStatus(far, "REJECTED");
                    StringAssert.Contains((string)r["message"], "operating area");
                    return (string)r["message"];
                });

                await Step("Expired request (waiting for approval) is expired by the Ground Station", async () =>
                {
                    var id = await Submit(HomeLat + 0.001, HomeLng, 10, 5000);
                    await WaitStatus(id, "AWAITING_APPROVAL");
                    var r = await WaitStatus(id, "EXPIRED", 20000);
                    var err = await ctx.Run(() => m.Processor.ApproveAsync(id));
                    Assert.IsNotNull(err, "expired request approved");
                    return (string)r["message"];
                });

                string queued = null;
                await Step("Network disconnection: offline detected, request queued, nothing executed", async () =>
                {
                    var reconnectsBefore = m.ReconnectCount;
                    long age;
                    fault.Offline = true;
                    try
                    {
                    await Until(() => Task.FromResult(m.State), s => s == CloudState.Reconnecting, 20000, "Reconnecting");
                    var lastSeen1 = (long)(await Rest("GET", R("/presence/lastSeen"), null, user.IdToken)).body;
                    queued = await Submit(HomeLat + 0.0015, HomeLng, 7, CloudProtocol.RequestTtlMs, "submitted while the GCS is offline");
                    await Task.Delay(6000);
                    var lastSeen2 = (long)(await Rest("GET", R("/presence/lastSeen"), null, user.IdToken)).body;
                    Assert.AreEqual(lastSeen1, lastSeen2, "heartbeat must stop while offline (website shows stale)");
                    Assert.AreEqual("PENDING", (string)(await Req(queued))["status"]);
                    var tel = (await Rest("GET", R("/telemetry/updatedAt"), null, user.IdToken)).body;
                    age = m.ServerNowMs() - (long)tel;
                    Assert.IsTrue(age > 5000, "telemetry must look stale to the website: age " + age);

                    }
                    finally
                    {
                        fault.Offline = false;
                    }

                    await Until(() => Task.FromResult(m.State), s => s == CloudState.Online, 60000, "Online again");
                    var r = await WaitStatus(queued, "AWAITING_APPROVAL", 30000);
                    Assert.IsTrue(m.ReconnectCount > reconnectsBefore);
                    await Task.Delay(2000);
                    Assert.AreEqual("AWAITING_APPROVAL", (string)(await Req(queued))["status"], "never approved automatically");
                    Assert.IsFalse(m.Vehicle.Capture().Armed, "never executed automatically after reconnection");
                    Assert.AreEqual(0, dialogs.Count, "no operator dialog was triggered");
                    return $"telemetry stale {age} ms while offline; reconnected; queued request validated only";
                });

                await Step("Approval → launch → mission status synchronised to the website", async () =>
                {
                    var seen = new ConcurrentQueue<string>();
                    var stream = new FirebaseRestClient(http, dbUrl, _ => Task.FromResult(user.IdToken));
                    var cts = new CancellationTokenSource();
                    var listen = stream.ListenAsync(R("/requests/" + queued + "/status"), e =>
                    {
                        var s = e.Data?.Type == JTokenType.String ? (string)e.Data : null;
                        if (s != null && (seen.Count == 0 || seen.Last() != s)) seen.Enqueue(s);
                    }, cts.Token);
                    // the website must be listening (initial snapshot received) before the operator acts
                    await Until(() => Task.FromResult(seen.Count), c => c > 0, 20000, "website status stream open");

                    Assert.IsNull(await ctx.Run(() => m.Processor.ApproveAsync(queued)));
                    await WaitStatus(queued, "APPROVED");
                    Assert.IsFalse(m.Vehicle.Capture().Armed, "approval does not arm");
                    Assert.IsNull(await ctx.Run(() => m.Processor.LaunchAsync(queued)));
                    var mission = await Until(() => Rest("GET", R("/mission"), null, user.IdToken), x => x.body?["etaSeconds"] != null, 30000, "mission eta");
                    await WaitStatus(queued, "COMPLETED", 120000);
                    await Until(() => Task.FromResult(m.Processor.ActiveId), a => a == null, 120000, "landed");
                    await Until(() => Rest("GET", R("/mission"), null, user.IdToken), x => x.body == null || x.body.Type == JTokenType.Null, 15000, "mission cleared");
                    cts.Cancel();
                    try { await listen; } catch (Exception) { }

                    var seq = seen.ToArray();
                    foreach (var s in new[] { "AWAITING_APPROVAL", "APPROVED", "IN_PROGRESS", "ARRIVED", "COMPLETED" })
                        CollectionAssert.Contains(seq, s, "website status sequence: " + string.Join(",", seq));
                    CollectionAssert.AreEqual(new[] { "Approve delivery", "Launch delivery" }, dialogs.ToArray());
                    var expectedEvents = new[] { "REQUEST_APPROVED", "MISSION_LAUNCH", "REQUEST_IN_PROGRESS", "REQUEST_ARRIVED", "REQUEST_COMPLETED", "MISSION_LANDED" };
                    List<string> types = null;
                    // history events go through the GCS outbox; give the last one a moment to flush
                    await Until(async () =>
                    {
                        var ev = await Rest("GET", R("/events"), null, user.IdToken, query: "orderBy=%22userId%22&equalTo=%22" + user.Uid + "%22");
                        Assert.AreEqual(200, ev.status, ev.body?.ToString());
                        types = (ev.body as JObject)?.Properties().Select(p => (string)p.Value["type"]).ToList() ?? new List<string>();
                        return types;
                    }, ts => expectedEvents.All(ts.Contains), 15000, "history events");
                    foreach (var t in expectedEvents)
                        CollectionAssert.Contains(types, t, "history events: " + string.Join(",", types));
                    return "website saw " + string.Join(" → ", seq) + "; mission eta " + mission.body["etaSeconds"] + " s; " + types.Count + " history events";
                });

                await Step("Revoked user loses access", async () =>
                {
                    await ctx.Run(async () => { await m.RevokeClientAsync(user.Uid, false); return 0; });
                    var t = await Rest("GET", R("/telemetry"), null, user.IdToken);
                    Assert.AreNotEqual(200, t.status);
                    return "telemetry read after revoke → HTTP " + t.status;
                });

                await Step("Ground Station offline status", async () =>
                {
                    await m.DisconnectAsync();
                    var p = await Rest("GET", R("/presence"), null, admin: admin);
                    Assert.AreEqual(false, (bool)p.body["online"]);
                    var t = await Rest("GET", R("/telemetry"), null, admin: admin);
                    Assert.AreEqual(false, (bool)t.body["connected"]);
                    Assert.IsNull(t.body["latitude"], "no stale position left as live");
                    return "presence.online=false; telemetry.connected=false";
                });
            }
            finally
            {
                fault.Offline = false;
                if (m != null)
                {
                    Console.WriteLine("---- Ground Station cloud log ----");
                    foreach (var e in m.Log.Entries) Console.WriteLine("GCSLOG " + e);
                }

                try { if (m != null) await m.DisconnectAsync(); } catch { }
                var del = await Rest("DELETE", CloudProtocol.Station(station), null, admin: admin);
                Console.WriteLine("cleanup station " + station + ": HTTP " + del.status);
                foreach (var a in accounts)
                    try { await authClient.DeleteAccountAsync((await authClient.RefreshAsync(a.RefreshToken, a.Email)).IdToken); }
                    catch (Exception ex) { Console.WriteLine("could not delete " + a.Email + ": " + ex.Message); }
                Console.WriteLine("cleanup: " + accounts.Count + " temporary accounts deleted");
                var outDir = Environment.GetEnvironmentVariable("AEROAID_REPORT_DIR") ?? Path.GetDirectoryName(typeof(CloudLiveIntegrationTests).Assembly.Location);
                File.WriteAllText(Path.Combine(outDir, "cloud-live-results.json"),
                    new JObject { ["station"] = station, ["at"] = DateTime.UtcNow.ToString("o"), ["results"] = new JArray(results) }.ToString());
                ctx.Dispose();
            }

            var failed = results.Where(r => !(bool)r["ok"]).Select(r => (string)r["name"] + ": " + (string)r["note"]).ToList();
            Assert.AreEqual(0, failed.Count, string.Join("\n", failed));
        }
    }
}
