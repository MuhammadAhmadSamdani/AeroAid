using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace MissionPlanner.AeroAid.Cloud
{
    public enum CloudState
    {
        Disconnected,
        Connecting,
        Online,
        /// <summary>Internet / Firebase interruption - retrying automatically with back-off.</summary>
        Reconnecting,
        /// <summary>No saved sign-in or it was revoked - the operator must sign in.</summary>
        SignInRequired,
        /// <summary>Signed in, but the account does not own this station (needs provisioning).</summary>
        NotOwner,
        ConfigError
    }

    /// <summary>Settings used for one connection (taken from CloudSettings, or built directly by tests).</summary>
    public sealed class CloudConfig
    {
        public string ApiKey;
        public string DatabaseUrl;
        public string StationId;
        public string StationName = "AeroAid Ground Station";
        public bool Simulation;
        public int TelemetryIntervalMs = 1000;
        public int HeartbeatIntervalMs = 5000;
        public string WebsiteUrl;

        public static CloudConfig FromSettings() => new CloudConfig
        {
            ApiKey = CloudSettings.ApiKey,
            DatabaseUrl = CloudSettings.DatabaseUrl,
            StationId = CloudSettings.StationId,
            StationName = CloudSettings.StationName,
            Simulation = CloudSettings.SimulationMode,
            TelemetryIntervalMs = CloudSettings.TelemetryIntervalMs,
            HeartbeatIntervalMs = CloudSettings.HeartbeatIntervalMs,
            WebsiteUrl = CloudSettings.WebsiteUrl
        };
    }

    public sealed class CheckResult
    {
        public string Name;
        public bool Ok;
        public string Detail;
        public override string ToString() => (Ok ? "PASS  " : "FAIL  ") + Name + (string.IsNullOrEmpty(Detail) ? "" : " - " + Detail);
    }

    /// <summary>
    /// Outbound-only, authenticated link between this Ground Station and Firebase (Auth + Realtime Database).
    /// No inbound ports, port forwarding, public IP, shared Wi-Fi or relay server is needed: every connection is an
    /// HTTPS request or HTTPS event stream opened by this PC. Network work runs on background tasks; the delivery
    /// workflow runs on the UI synchronization context, so the UI never blocks on the network.
    /// </summary>
    public sealed class CloudConnectionManager : ICloudLink, IDisposable
    {
        public static readonly TimeSpan[] Backoff =
            { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30) };

        private readonly SynchronizationContext ui;
        private readonly HttpClient http;
        private readonly SemaphoreSlim tokenLock = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim missionLock = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim eventLock = new SemaphoreSlim(1, 1);
        private readonly ConcurrentQueue<Tuple<string, JObject>> outbox = new ConcurrentQueue<Tuple<string, JObject>>();
        private readonly Func<CloudConfig, IDeliveryVehicle> vehicleFactory;
        private CloudConfig config;
        private FirebaseAuthClient auth;
        private FirebaseRestClient db;
        private FirebaseSession session;
        private CancellationTokenSource runCts;
        private Task runTask;
        private Timer tickTimer;
        private long serverOffsetMs;
        private volatile bool online;
        private JObject pendingMission;
        private bool missionDirty;
        private bool lastDroneConnected;
        private int consecutiveFailures;

        public CloudConnectionManager(SynchronizationContext ui, Func<CloudConfig, IDeliveryVehicle> vehicleFactory,
            HttpMessageHandler handler = null, CloudLog log = null)
        {
            this.ui = ui;
            this.vehicleFactory = vehicleFactory;
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            // .NET Framework allows 2 connections per host by default; the two long-lived event streams would
            // otherwise starve telemetry, heartbeats and request updates.
            if (ServicePointManager.DefaultConnectionLimit < 32)
                ServicePointManager.DefaultConnectionLimit = 32;
            http = handler != null ? new HttpClient(handler, false) : new HttpClient();
            http.Timeout = Timeout.InfiniteTimeSpan; // per-request timeouts; streams stay open
            http.DefaultRequestHeaders.UserAgent.ParseAdd("AeroAid-GCS/1.0");
            Log = log ?? new CloudLog();
        }

        // ------------------------------------------------------------------ public state

        public static CloudConnectionManager Instance { get; set; }

        public CloudLog Log { get; }
        public CloudState State { get; private set; } = CloudState.Disconnected;
        public string StateDetail { get; private set; } = "Not connected";
        public CloudConfig Config => config;
        public DeliveryRequestProcessor Processor { get; private set; }
        public IDeliveryVehicle Vehicle => Processor?.Vehicle;
        public string Uid => session?.Uid;
        public string Email => session?.Email;
        public bool IsOnline => online;
        public bool IsRunning => runTask != null && !runTask.IsCompleted;
        public DateTime? LastTelemetrySyncUtc { get; private set; }
        public DateTime? LastHeartbeatUtc { get; private set; }
        public DateTime? ConnectedSinceUtc { get; private set; }
        public DateTime? LastRequestEventUtc { get; private set; }
        public long LatencyMs { get; private set; } = -1;
        public long ServerOffsetMs => Interlocked.Read(ref serverOffsetMs);
        public int ReconnectCount { get; private set; }
        public string LastError { get; private set; }
        public int PendingEvents => outbox.Count;
        public string PairingCodeValue { get; private set; }
        public long PairingCodeExpiresAt { get; private set; }
        public bool? WebsiteReachable { get; private set; }
        public string WebsiteDetail { get; private set; } = "Not checked";
        /// <summary>Known requester accounts (uid → client record); from the clients stream or per-uid reads.</summary>
        public IReadOnlyDictionary<string, JObject> Clients => clients;
        public IReadOnlyCollection<string> Blocked => blocked.Keys.ToList();

        private readonly ConcurrentDictionary<string, JObject> clients = new ConcurrentDictionary<string, JObject>();
        private readonly ConcurrentDictionary<string, bool> blocked = new ConcurrentDictionary<string, bool>();

        /// <summary>Raised on the UI context when connection state / counters change.</summary>
        public event Action Updated;

        /// <summary>Called (UI context) when the sign-in changes so it can be persisted (email, refresh token).</summary>
        public Action<string, string> PersistSignIn { get; set; }

        public long ServerNowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + ServerOffsetMs;

        private void Post(Action a)
        {
            if (ui == null) a();
            else ui.Post(_ => a(), null);
        }

        private void Notify() => Post(() => Updated?.Invoke());

        private void SetState(CloudState s, string detail)
        {
            var changed = s != State || detail != StateDetail;
            State = s;
            StateDetail = detail;
            online = s == CloudState.Online;
            if (changed)
                Log.Add(s == CloudState.Online ? "info" : s == CloudState.Reconnecting || s == CloudState.Connecting ? "warn" : s == CloudState.Disconnected ? "info" : "error",
                    "Cloud: " + s + " - " + detail);
            Notify();
        }

        // ------------------------------------------------------------------ configuration / sign-in

        private void Configure(CloudConfig c)
        {
            config = c;
            auth = new FirebaseAuthClient(http, c.ApiKey);
            db = new FirebaseRestClient(http, c.DatabaseUrl, GetTokenAsync);
            if (Processor == null || Processor.Vehicle.IsSimulated != c.Simulation)
            {
                if (Processor != null && Processor.ActiveId != null)
                    throw new InvalidOperationException("A delivery is active - finish it before switching between simulation and the real aircraft.");
                (Processor?.Vehicle as IDisposable)?.Dispose();
                var vehicle = vehicleFactory(c);
                if (c.Simulation && !vehicle.IsSimulated)
                    throw new InvalidOperationException("Simulation mode requires the simulated vehicle.");
                Processor = new DeliveryRequestProcessor(vehicle, this, DeliveryOptions.FromSettingsSafe());
                Processor.Log += (lvl, m) => Log.Add(lvl, m);
                Processor.Changed += () => Updated?.Invoke();
            }
        }

        /// <summary>Signs in with e-mail + password. The password is used once and not stored.</summary>
        public async Task<string> SignInAsync(CloudConfig c, string email, string password)
        {
            try
            {
                Configure(c);
                var s = await auth.SignInAsync(email, password).ConfigureAwait(false);
                session = s;
                Log.Add("info", "Signed in to Firebase as " + s.Email + " (uid " + s.Uid + ")");
                Post(() => PersistSignIn?.Invoke(s.Email, s.RefreshToken));
                Notify();
                return null;
            }
            catch (FirebaseException ex)
            {
                Log.Add("error", "Sign-in failed: " + ex.Message);
                return ex.Message;
            }
            catch (Exception ex)
            {
                Log.Add("error", "Sign-in failed: " + ex.Message);
                return ex.Message;
            }
        }

        /// <summary>Uses a saved refresh token (DPAPI-protected in the settings).</summary>
        public void UseSavedSignIn(string email, string refreshToken)
        {
            if (string.IsNullOrEmpty(refreshToken)) return;
            session = new FirebaseSession { Email = email, RefreshToken = refreshToken, ExpiresUtc = DateTime.MinValue };
        }

        public bool HasSignIn => session != null && !string.IsNullOrEmpty(session.RefreshToken);

        public async Task SignOutAsync()
        {
            await DisconnectAsync().ConfigureAwait(false);
            session = null;
            Post(() => PersistSignIn?.Invoke("", ""));
            SetState(CloudState.SignInRequired, "Signed out");
        }

        private async Task<string> GetTokenAsync(CancellationToken ct)
        {
            var s = session;
            if (s == null) throw new FirebaseException(FirebaseErrorKind.Unauthenticated, "Not signed in");
            if (!s.NeedsRefresh) return s.IdToken;
            await tokenLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                s = session;
                if (s == null) throw new FirebaseException(FirebaseErrorKind.Unauthenticated, "Not signed in");
                if (!s.NeedsRefresh) return s.IdToken;
                var fresh = await auth.RefreshAsync(s.RefreshToken, s.Email, ct).ConfigureAwait(false);
                session = fresh;
                if (fresh.RefreshToken != s.RefreshToken)
                    Post(() => PersistSignIn?.Invoke(fresh.Email, fresh.RefreshToken));
                return fresh.IdToken;
            }
            finally
            {
                tokenLock.Release();
            }
        }

        // ------------------------------------------------------------------ connect / disconnect

        /// <summary>Starts the connection loop (returns immediately; reconnects automatically).</summary>
        public void Connect(CloudConfig c)
        {
            if (IsRunning) return;
            var problem = Validate(c);
            if (problem != null)
            {
                SetState(CloudState.ConfigError, problem);
                return;
            }

            try
            {
                Configure(c);
            }
            catch (Exception ex)
            {
                SetState(CloudState.ConfigError, ex.Message);
                return;
            }

            if (!HasSignIn)
            {
                SetState(CloudState.SignInRequired, "Sign in with the station account to connect");
                return;
            }

            runCts = new CancellationTokenSource();
            var ct = runCts.Token;
            runTask = Task.Run(() => RunAsync(ct));
            tickTimer = new Timer(_ => Post(async () =>
            {
                try
                {
                    if (Processor != null) await Processor.TickAsync();
                }
                catch (Exception ex)
                {
                    Log.Add("error", "Delivery tracking failed: " + ex.Message);
                }
            }), null, 1000, 1000);
        }

        public static string Validate(CloudConfig c)
        {
            if (c == null) return "No configuration";
            if (string.IsNullOrEmpty(c.ApiKey)) return "Firebase Web API key is not set.";
            if (!Uri.TryCreate(c.DatabaseUrl, UriKind.Absolute, out var u) || u.Scheme != "https") return "Firebase database URL must be https://...";
            if (!CloudProtocol.IsValidStationId(c.StationId)) return "Invalid station ID.";
            if (c.Simulation && !CloudProtocol.IsSimulatorStation(c.StationId))
                return "Simulation mode only runs on a station ID starting with \"sim-\" (never on " + c.StationId + ").";
            return null;
        }

        /// <summary>Stops the loop and marks the station offline (best effort, ≤ 5 s).</summary>
        public async Task DisconnectAsync()
        {
            var cts = runCts;
            runCts = null;
            tickTimer?.Dispose();
            tickTimer = null;
            if (cts != null)
            {
                cts.Cancel();
                try
                {
                    if (runTask != null) await Task.WhenAny(runTask, Task.Delay(3000)).ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            }

            var wasOnline = online || LastHeartbeatUtc.HasValue;
            online = false;
            if (db != null && session != null && config != null && wasOnline)
            {
                using (var t = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                {
                    try
                    {
                        await db.PatchAsync(CloudProtocol.Presence(config.StationId), new JObject
                        {
                            ["online"] = false, ["droneConnected"] = false, ["lastSeen"] = ServerValue.Timestamp
                        }, t.Token).ConfigureAwait(false);
                        await db.PutAsync(CloudProtocol.Telemetry(config.StationId), new JObject
                        {
                            ["connected"] = false,
                            ["missionStatus"] = Processor?.MissionStatusText ?? MissionStatus.Idle,
                            ["updatedAt"] = ServerValue.Timestamp
                        }, t.Token).ConfigureAwait(false);
                        Log.Add("info", "Station marked offline in Firebase");
                    }
                    catch (Exception ex)
                    {
                        Log.Add("warn", "Could not mark the station offline: " + ex.Message);
                    }
                }
            }

            ConnectedSinceUtc = null;
            if (State != CloudState.SignInRequired && State != CloudState.NotOwner && State != CloudState.ConfigError)
                SetState(CloudState.Disconnected, "Disconnected by the operator");
        }

        private async Task RunAsync(CancellationToken ct)
        {
            var attempt = 0;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    SetState(attempt == 0 ? CloudState.Connecting : CloudState.Reconnecting,
                        attempt == 0 ? "Connecting to Firebase" : "Reconnecting (attempt " + (attempt + 1) + ")");
                    await GetTokenAsync(ct).ConfigureAwait(false);
                    await VerifyOwnerAsync(ct).ConfigureAwait(false);
                    await PublishPresenceAsync(ct).ConfigureAwait(false);
                    await LoadBlockedAsync(ct).ConfigureAwait(false);
                    if (attempt > 0) ReconnectCount++;
                    attempt = 0;
                    consecutiveFailures = 0;
                    ConnectedSinceUtc = DateTime.UtcNow;
                    SetState(CloudState.Online, "Connected as " + session.Email + " · station " + config.StationId +
                                                (config.Simulation ? " (SIMULATION)" : ""));
                    missionDirty = true; // re-assert /mission after any interruption
                    using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        var tasks = new List<Task>
                        {
                            HeartbeatLoop(linked.Token),
                            TelemetryLoop(linked.Token),
                            StreamRequests(linked.Token),
                            ReconcileRequests(linked.Token),
                            StreamOptional(CloudProtocol.Clients(config.StationId), clients, linked.Token),
                        };
                        var first = await Task.WhenAny(tasks).ConfigureAwait(false);
                        linked.Cancel();
                        await first.ConfigureAwait(false); // rethrows the failure
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (FirebaseException ex) when (ex.Kind == FirebaseErrorKind.InvalidCredentials ||
                                                   (ex.Kind == FirebaseErrorKind.Unauthenticated && session?.IdToken == null))
                {
                    LastError = ex.Message;
                    SetState(CloudState.SignInRequired, ex.Message);
                    break;
                }
                catch (NotOwnerException ex)
                {
                    LastError = ex.Message;
                    SetState(CloudState.NotOwner, ex.Message);
                    break;
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    if (ex is FirebaseException fe && fe.Kind == FirebaseErrorKind.Unauthenticated && session != null)
                        session.ExpiresUtc = DateTime.MinValue; // refresh the ID token on the next attempt
                    online = false;
                    var delay = Backoff[Math.Min(attempt, Backoff.Length - 1)];
                    attempt++;
                    SetState(CloudState.Reconnecting, ex.Message + " - retrying in " + delay.TotalSeconds + " s");
                    try
                    {
                        await Task.Delay(delay, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }

            online = false;
        }

        private sealed class NotOwnerException : Exception
        {
            public NotOwnerException(string m) : base(m)
            {
            }
        }

        private async Task VerifyOwnerAsync(CancellationToken ct)
        {
            JToken owner;
            try
            {
                owner = await db.GetAsync(CloudProtocol.Owner(config.StationId), ct).ConfigureAwait(false);
            }
            catch (FirebaseException ex) when (ex.Kind == FirebaseErrorKind.PermissionDenied)
            {
                owner = null;
            }

            if (owner == null || owner.Type != JTokenType.String || (string)owner != session.Uid)
                throw new NotOwnerException("Account " + session.Email + " (uid " + session.Uid + ") is not the owner of station " +
                                            config.StationId + ". Provision it once with: tools\\cloud\\Setup-AeroAidCloud.ps1 -StationId " +
                                            config.StationId + " -Email " + session.Email);
        }

        private async Task PublishPresenceAsync(CancellationToken ct)
        {
            var t = Processor.Vehicle.Capture();
            lastDroneConnected = t.HasHeartbeat;
            var t0 = Stopwatch.GetTimestamp();
            var local0 = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var res = await db.PutAsync(CloudProtocol.Presence(config.StationId), new JObject
            {
                ["online"] = true,
                ["droneConnected"] = lastDroneConnected,
                ["lastSeen"] = ServerValue.Timestamp,
                ["protocolVersion"] = CloudProtocol.ProtocolVersion,
                ["simulated"] = config.Simulation,
                ["stationName"] = (config.StationName ?? "").Length > 64 ? config.StationName.Substring(0, 64) : config.StationName ?? ""
            }, ct).ConfigureAwait(false);
            UpdateClock(res as JObject, t0, local0);
        }

        private void UpdateClock(JObject written, long t0, long local0)
        {
            var rtt = (Stopwatch.GetTimestamp() - t0) * 1000 / Stopwatch.Frequency;
            LatencyMs = rtt;
            var seen = written?["lastSeen"];
            if (seen != null && (seen.Type == JTokenType.Integer || seen.Type == JTokenType.Float))
                Interlocked.Exchange(ref serverOffsetMs, (long)seen - (local0 + rtt / 2));
            LastHeartbeatUtc = DateTime.UtcNow;
        }

        private async Task HeartbeatLoop(CancellationToken ct)
        {
            var lastWebsite = DateTime.MinValue;
            var lastCodeCleanup = DateTime.MinValue;
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(config.HeartbeatIntervalMs, ct).ConfigureAwait(false);
                var t = Processor.Vehicle.Capture();
                lastDroneConnected = t.HasHeartbeat;
                var t0 = Stopwatch.GetTimestamp();
                var local0 = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var res = await db.PatchAsync(CloudProtocol.Presence(config.StationId), new JObject
                {
                    ["online"] = true, ["droneConnected"] = lastDroneConnected, ["lastSeen"] = ServerValue.Timestamp
                }, ct).ConfigureAwait(false);
                UpdateClock(res as JObject, t0, local0);
                await FlushEventsAsync(ct).ConfigureAwait(false);
                await FlushMissionAsync(ct).ConfigureAwait(false);
                if (DateTime.UtcNow - lastWebsite > TimeSpan.FromSeconds(60))
                {
                    lastWebsite = DateTime.UtcNow;
                    _ = CheckWebsiteAsync();
                }

                if (DateTime.UtcNow - lastCodeCleanup > TimeSpan.FromMinutes(5))
                {
                    lastCodeCleanup = DateTime.UtcNow;
                    _ = CleanupPairingCodesAsync();
                }

                Notify();
            }
        }

        private async Task TelemetryLoop(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                var started = DateTime.UtcNow;
                var t = Processor.Vehicle.Capture();
                var payload = TelemetryPayload.Build(t, Processor.MissionStatusText);
                try
                {
                    await db.PutAsync(CloudProtocol.Telemetry(config.StationId), payload, ct).ConfigureAwait(false);
                    LastTelemetrySyncUtc = DateTime.UtcNow;
                    consecutiveFailures = 0;
                }
                catch (FirebaseException ex) when (ex.IsTransient && ++consecutiveFailures < 3)
                {
                    Log.Add("warn", "Telemetry publish failed (" + consecutiveFailures + "): " + ex.Message);
                }

                if (t.HasHeartbeat != lastDroneConnected)
                {
                    lastDroneConnected = t.HasHeartbeat;
                    Log.Add(lastDroneConnected ? "info" : "warn", lastDroneConnected ? "Drone link up" : "Drone link lost - telemetry published as disconnected");
                    await db.PatchAsync(CloudProtocol.Presence(config.StationId), new JObject
                    {
                        ["droneConnected"] = lastDroneConnected, ["lastSeen"] = ServerValue.Timestamp
                    }, ct).ConfigureAwait(false);
                }

                await FlushMissionAsync(ct).ConfigureAwait(false);
                Notify();
                var wait = config.TelemetryIntervalMs - (int)(DateTime.UtcNow - started).TotalMilliseconds;
                await Task.Delay(Math.Max(50, wait), ct).ConfigureAwait(false);
            }
        }

        private async Task StreamRequests(CancellationToken ct)
        {
            var mirror = new JsonMirror();
            var synced = new TaskCompletionSource<bool>();
            var opened = false;
            var started = DateTime.UtcNow;
            using (var streamCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var listen = db.ListenAsync(CloudProtocol.Requests(config.StationId), ev =>
                {
                    mirror.Apply(ev);
                    LastRequestEventUtc = DateTime.UtcNow;
                    if (synced.TrySetResult(true))
                        Log.Add("info", "Request stream synchronised: " + mirror.Root.Count + " request(s) on record");
                    var snapshot = (JObject)mirror.Root.DeepClone();
                    Post(() => Processor.OnRequestsSnapshot(snapshot));
                }, streamCts.Token, () => opened = true);

                // watchdog: a stream that opens but never delivers its initial snapshot is dead - reconnect
                var first = await Task.WhenAny(listen, synced.Task, Task.Delay(10000, ct)).ConfigureAwait(false);
                if (first != listen && !synced.Task.IsCompleted)
                {
                    streamCts.Cancel();
                    try { await listen.ConfigureAwait(false); } catch (Exception) { }
                    ct.ThrowIfCancellationRequested();
                    throw new FirebaseException(FirebaseErrorKind.Network, opened
                        ? "Request stream opened but delivered no data within 10 s"
                        : "Request stream did not open within " + (int)(DateTime.UtcNow - started).TotalSeconds + " s");
                }

                await listen.ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Safety net next to the stream: re-reads /requests periodically so a silently stalled stream can never
        /// hide a request (validation is idempotent; nothing is ever executed from here).
        /// </summary>
        private async Task ReconcileRequests(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(60000, ct).ConfigureAwait(false);
                if (LastRequestEventUtc.HasValue && DateTime.UtcNow - LastRequestEventUtc.Value < TimeSpan.FromSeconds(30)) continue;
                try
                {
                    var all = await db.GetAsync(CloudProtocol.Requests(config.StationId), ct).ConfigureAwait(false) as JObject ?? new JObject();
                    Post(() => Processor.OnRequestsSnapshot(all));
                }
                catch (FirebaseException ex) when (ex.IsTransient)
                {
                    // the stream / heartbeat loops handle reconnection
                }
            }
        }

        /// <summary>Streams a location the rules may not let us list; a denial just disables the stream.</summary>
        private async Task StreamOptional(string path, ConcurrentDictionary<string, JObject> target, CancellationToken ct)
        {
            var mirror = new JsonMirror();
            try
            {
                await db.ListenAsync(path, ev =>
                {
                    mirror.Apply(ev);
                    target.Clear();
                    foreach (var p in mirror.Root.Properties())
                        if (p.Value is JObject o) target[p.Name] = o;
                    Notify();
                }, ct).ConfigureAwait(false);
            }
            catch (FirebaseException ex) when (ex.Kind == FirebaseErrorKind.PermissionDenied)
            {
                Log.Add("info", "Listing " + path.Substring(path.LastIndexOf('/') + 1) + " is not permitted by the rules; paired users are read individually.");
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            }
        }

        private async Task LoadBlockedAsync(CancellationToken ct)
        {
            try
            {
                var b = await db.GetAsync(CloudProtocol.BlockedClients(config.StationId), ct).ConfigureAwait(false) as JObject;
                blocked.Clear();
                if (b != null)
                    foreach (var p in b.Properties())
                        blocked[p.Name] = true;
            }
            catch (FirebaseException ex) when (ex.Kind == FirebaseErrorKind.PermissionDenied)
            {
                Log.Add("warn", "Cannot read the blocked-users list: " + ex.Message);
            }
        }

        // ------------------------------------------------------------------ ICloudLink

        public async Task<TransitionOutcome> TransitionAsync(string requestId, string[] from, string to, string message)
        {
            if (!online) return new TransitionOutcome { Kind = TransitionKind.Offline, Error = "Not connected to Firebase" };
            var path = CloudProtocol.Request(config.StationId, requestId);
            var sw = Stopwatch.StartNew();
            try
            {
                for (var attempt = 0; attempt < 4; attempt++)
                {
                    var got = await db.GetWithEtagAsync(path).ConfigureAwait(false);
                    var cur = got.Item1 as JObject;
                    if (cur == null) return new TransitionOutcome { Kind = TransitionKind.StatusChanged, Error = "The request no longer exists" };
                    var status = (string)cur["status"];
                    if (Array.IndexOf(from, status) < 0)
                        return new TransitionOutcome { Kind = TransitionKind.StatusChanged, Current = DeliveryRequest.Parse(requestId, cur), Error = "status is " + status };
                    var next = (JObject)cur.DeepClone();
                    next["status"] = to;
                    next["updatedAt"] = ServerValue.Timestamp;
                    if (!string.IsNullOrEmpty(message)) next["message"] = message.Length > 280 ? message.Substring(0, 280) : message;
                    try
                    {
                        var written = await db.PutIfMatchAsync(path, next, got.Item2).ConfigureAwait(false);
                        return new TransitionOutcome { Kind = TransitionKind.Committed, Current = DeliveryRequest.Parse(requestId, written) };
                    }
                    catch (FirebaseException ex) when (ex.Kind == FirebaseErrorKind.Conflict)
                    {
                        // changed between read and write (e.g. the requester cancelled) - re-read and re-check
                    }
                }

                return new TransitionOutcome { Kind = TransitionKind.Error, Error = "The request kept changing; try again" };
            }
            catch (FirebaseException ex)
            {
                Log.Add("warn", "Transition " + requestId + " → " + to + " failed after " + sw.ElapsedMilliseconds + " ms: " + ex.Message);
                return new TransitionOutcome
                {
                    Kind = ex.Kind == FirebaseErrorKind.PermissionDenied ? TransitionKind.Denied : ex.IsTransient ? TransitionKind.Offline : TransitionKind.Error,
                    Error = ex.Message
                };
            }
        }

        public async Task<JObject> GetClientAsync(string userId)
        {
            if (string.IsNullOrEmpty(userId) || userId.IndexOfAny(new[] { '/', '.', '#', '$', '[', ']' }) >= 0) return null;
            try
            {
                var c = await db.GetAsync(CloudProtocol.Client(config.StationId, userId)).ConfigureAwait(false) as JObject;
                if (c != null) clients[userId] = c;
                return c;
            }
            catch (FirebaseException ex)
            {
                Log.Add("warn", "Could not read client " + userId + ": " + ex.Message);
                return null;
            }
        }

        public async Task<bool> IsBlockedAsync(string userId)
        {
            if (string.IsNullOrEmpty(userId)) return true;
            try
            {
                var b = await db.GetAsync(CloudProtocol.BlockedClients(config.StationId) + "/" + userId).ConfigureAwait(false);
                var isBlocked = b != null && b.Type != JTokenType.Null;
                if (isBlocked) blocked[userId] = true;
                else blocked.TryRemove(userId, out _);
                return isBlocked;
            }
            catch (FirebaseException)
            {
                return blocked.ContainsKey(userId); // fall back to the last known list
            }
        }

        public void PublishMission(JObject mission)
        {
            lock (outbox)
            {
                pendingMission = mission;
                missionDirty = true;
            }

            if (online) _ = FlushMissionAsync(CancellationToken.None);
        }

        private async Task FlushMissionAsync(CancellationToken ct)
        {
            if (!online || db == null) return;
            await missionLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                JObject m;
                lock (outbox)
                {
                    if (!missionDirty) return;
                    m = pendingMission;
                    missionDirty = false;
                }

                try
                {
                    if (m == null) await db.DeleteAsync(CloudProtocol.Mission(config.StationId), ct).ConfigureAwait(false);
                    else await db.PutAsync(CloudProtocol.Mission(config.StationId), m, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    lock (outbox)
                    {
                        if (!missionDirty) { pendingMission = m; missionDirty = true; }
                    }

                    Log.Add("warn", "Mission status publish failed (will retry): " + ex.Message);
                }
            }
            finally
            {
                missionLock.Release();
            }
        }

        public void PublishEvent(string type, DeliveryRequest r, string message)
        {
            var id = PushId.Next(ServerNowMs());
            var e = new JObject
            {
                ["eventId"] = id,
                ["type"] = type,
                ["stationId"] = config?.StationId,
                ["createdAt"] = ServerValue.Timestamp
            };
            if (r?.Key != null) e["requestId"] = r.Key;
            if (r?.UserId != null) e["userId"] = r.UserId;
            if (r?.Status != null) e["status"] = r.Status;
            if (!string.IsNullOrEmpty(message)) e["message"] = message.Length > 280 ? message.Substring(0, 280) : message;
            outbox.Enqueue(Tuple.Create(id, e));
            if (online) _ = FlushEventsAsync(CancellationToken.None);
        }

        private async Task FlushEventsAsync(CancellationToken ct)
        {
            if (!online || db == null) return;
            if (!await eventLock.WaitAsync(0).ConfigureAwait(false)) return;
            try
            {
                while (outbox.TryPeek(out var e))
                {
                    try
                    {
                        await db.PutAsync(CloudProtocol.Event(config.StationId, e.Item1), e.Item2, ct).ConfigureAwait(false);
                        outbox.TryDequeue(out _);
                    }
                    catch (FirebaseException ex) when (ex.Kind == FirebaseErrorKind.PermissionDenied)
                    {
                        outbox.TryDequeue(out _);
                        Log.Add("error", "Event " + (string)e.Item2["type"] + " refused by the rules: " + ex.Message);
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException))
                    {
                        Log.Add("warn", "Event history write failed; " + outbox.Count + " queued for retry: " + ex.Message);
                        return;
                    }
                }
            }
            finally
            {
                eventLock.Release();
            }
        }

        // ------------------------------------------------------------------ pairing / clients

        /// <summary>Creates a one-time pairing code (valid 10 minutes) for a website user.</summary>
        public async Task<string> GeneratePairingCodeAsync()
        {
            if (!online) throw new InvalidOperationException("Connect to Firebase first.");
            var code = PairingCode.New();
            var expires = ServerNowMs() + PairingCode.LifetimeMs;
            await db.PutAsync(CloudProtocol.PairingCodes(config.StationId) + "/" + code, new JObject
            {
                ["createdAt"] = ServerValue.Timestamp,
                ["expiresAt"] = expires
            }).ConfigureAwait(false);
            PairingCodeValue = code;
            PairingCodeExpiresAt = expires;
            Log.Add("info", "Pairing code " + PairingCode.Format(code) + " created (valid 10 minutes)");
            Notify();
            return code;
        }

        private async Task CleanupPairingCodesAsync()
        {
            try
            {
                var all = await db.GetAsync(CloudProtocol.PairingCodes(config.StationId)).ConfigureAwait(false) as JObject;
                if (all == null) return;
                var now = ServerNowMs();
                foreach (var p in all.Properties())
                {
                    var exp = p.Value["expiresAt"];
                    if (exp != null && (exp.Type == JTokenType.Integer || exp.Type == JTokenType.Float) && (long)exp < now - 60000)
                        await db.DeleteAsync(CloudProtocol.PairingCodes(config.StationId) + "/" + p.Name).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Log.Add("warn", "Pairing-code cleanup failed: " + ex.Message);
            }
        }

        public async Task RevokeClientAsync(string uid, bool block)
        {
            await db.PatchAsync(CloudProtocol.Client(config.StationId, uid), new JObject
            {
                ["revoked"] = true, ["revokedAt"] = ServerValue.Timestamp
            }).ConfigureAwait(false);
            if (block)
            {
                await db.PutAsync(CloudProtocol.BlockedClients(config.StationId) + "/" + uid, new JObject { ["blockedAt"] = ServerValue.Timestamp })
                    .ConfigureAwait(false);
                blocked[uid] = true;
            }

            await GetClientAsync(uid).ConfigureAwait(false);
            Log.Add("info", (block ? "Blocked" : "Revoked") + " website user " + uid);
            PublishEvent(block ? "CLIENT_BLOCKED" : "CLIENT_REVOKED", new DeliveryRequest { UserId = uid }, null);
            Notify();
        }

        // ------------------------------------------------------------------ diagnostics

        public async Task CheckWebsiteAsync()
        {
            var url = config?.WebsiteUrl;
            if (string.IsNullOrWhiteSpace(url))
            {
                WebsiteReachable = null;
                WebsiteDetail = "Website URL not configured";
                Notify();
                return;
            }

            try
            {
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                using (var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
                {
                    WebsiteReachable = res.IsSuccessStatusCode;
                    WebsiteDetail = "HTTP " + (int)res.StatusCode;
                }
            }
            catch (Exception ex)
            {
                WebsiteReachable = false;
                WebsiteDetail = RestUtil.Describe(ex);
            }

            Notify();
        }

        /// <summary>Runs end-to-end connectivity checks without touching the aircraft.</summary>
        public async Task<List<CheckResult>> TestConnectionAsync(CloudConfig c)
        {
            var results = new List<CheckResult>();
            void Add(string n, bool ok, string d)
            {
                results.Add(new CheckResult { Name = n, Ok = ok, Detail = d });
                Log.Add(ok ? "info" : "error", "Test: " + (ok ? "PASS " : "FAIL ") + n + (string.IsNullOrEmpty(d) ? "" : " - " + d));
            }

            var problem = Validate(c);
            Add("Configuration", problem == null, problem ?? (c.StationId + (c.Simulation ? " (simulation)" : "")));
            if (problem != null) return results;
            if (config == null || !IsRunning) Configure(c);

            try
            {
                var sw = Stopwatch.StartNew();
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                using (var res = await http.GetAsync(c.DatabaseUrl.TrimEnd('/') + "/.json?shallow=true", cts.Token).ConfigureAwait(false))
                    Add("Internet / Firebase reachable", true, "HTTPS " + (int)res.StatusCode + " in " + sw.ElapsedMilliseconds + " ms (outbound only)");
            }
            catch (Exception ex)
            {
                Add("Internet / Firebase reachable", false, RestUtil.Describe(ex));
                return results;
            }

            if (!HasSignIn)
            {
                Add("Firebase Authentication", false, "Not signed in");
                return results;
            }

            try
            {
                await GetTokenAsync(CancellationToken.None).ConfigureAwait(false);
                Add("Firebase Authentication", true, session.Email + " (uid " + session.Uid + ")");
            }
            catch (Exception ex)
            {
                Add("Firebase Authentication", false, ex.Message);
                return results;
            }

            try
            {
                await VerifyOwnerAsync(CancellationToken.None).ConfigureAwait(false);
                Add("Station ownership", true, "This account owns " + c.StationId);
            }
            catch (Exception ex)
            {
                Add("Station ownership", false, ex.Message);
                return results;
            }

            try
            {
                var sw = Stopwatch.StartNew();
                var local0 = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var res = await db.PatchAsync(CloudProtocol.Presence(c.StationId), new JObject { ["lastSeen"] = ServerValue.Timestamp }).ConfigureAwait(false) as JObject;
                var seen = res?["lastSeen"];
                var offset = seen != null && seen.Type == JTokenType.Integer ? (long)seen - local0 - sw.ElapsedMilliseconds / 2 : 0;
                Add("Write + server time", true, "round trip " + sw.ElapsedMilliseconds + " ms, PC clock offset " + offset + " ms");
            }
            catch (Exception ex)
            {
                Add("Write + server time", false, ex.Message);
            }

            try
            {
                var req = await db.GetAsync(CloudProtocol.Requests(c.StationId), CancellationToken.None, "shallow=true").ConfigureAwait(false) as JObject;
                Add("Read delivery requests", true, (req?.Count ?? 0) + " request(s) on record");
            }
            catch (Exception ex)
            {
                Add("Read delivery requests", false, ex.Message);
            }

            var t = Processor?.Vehicle?.Capture();
            Add("Drone link", t != null && t.HasHeartbeat, t == null ? "no vehicle" : t.HasHeartbeat ? t.VehicleType + " " + t.Mode : "no heartbeat (telemetry is published as disconnected)");
            await CheckWebsiteAsync().ConfigureAwait(false);
            Add("Website reachable", WebsiteReachable == true, WebsiteDetail);
            return results;
        }

        public void Dispose()
        {
            try
            {
                DisconnectAsync().Wait(TimeSpan.FromSeconds(6));
            }
            catch (Exception)
            {
            }

            (Processor?.Vehicle as IDisposable)?.Dispose();
            http.Dispose();
        }
    }
}
