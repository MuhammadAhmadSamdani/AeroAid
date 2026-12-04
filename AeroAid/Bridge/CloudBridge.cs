using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using log4net;
using MissionPlanner.AeroAid.Telemetry;
using Newtonsoft.Json.Linq;

namespace MissionPlanner.AeroAid.Bridge
{
    public enum BridgeState
    {
        Disabled,
        Unpaired,
        Pairing,
        Connecting,
        Online,
        Offline,
        Error
    }

    /// <summary>
    /// Secure link between this ground station and the AeroAid cloud backend (Socket.IO namespace /gcs over
    /// HTTPS/WSS, authenticated with the station id + secret obtained by pairing). Streams telemetry and
    /// readiness, receives delivery requests and reports mission progress. It never flies anything by itself:
    /// see <see cref="DeliveryRequestManager"/>.
    /// </summary>
    public sealed class CloudBridge : IDeliveryLink
    {
        private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);
        public const int ProtocolVersion = 1;
        public static readonly string[] Capabilities = { "telemetry", "delivery.missions", "operator.approval" };

        public static CloudBridge Instance { get; } = new CloudBridge();

        private static readonly HttpClient http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        private Control ui;
        private SocketIoClient socket;
        private CancellationTokenSource loopCts;
        private long clockOffsetMs;
        private DateTime lastTelemetry = DateTime.MinValue;
        private bool subscribed;

        private CloudBridge()
        {
            Manager = new DeliveryRequestManager(new MavlinkDeliveryVehicle(), this);
            ApplyMissionSettings();
            Manager.Accepting = BridgeSettings.AcceptingRequests;
        }

        public DeliveryRequestManager Manager { get; }
        public BridgeState State { get; private set; } = BridgeState.Disabled;
        public string StatusText { get; private set; } = "Cloud link disabled";
        public string StationName { get; private set; } = "";
        public string PairingCode { get; private set; }
        public DateTime PairingExpires { get; private set; }

        /// <summary>Raised on the UI thread.</summary>
        public event Action StateChanged;

        public bool IsConnected => socket != null && socket.IsConnected;

        public long ServerNowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + Interlocked.Read(ref clockOffsetMs);

        /// <summary>Called once from AeroShell.Install. Connects only if the operator enabled the bridge.</summary>
        public void Install(Control uiThreadControl)
        {
            ui = uiThreadControl;
            Manager.NewRequest += r => System.Media.SystemSounds.Exclamation.Play();
            if (BridgeSettings.Enabled && BridgeSettings.IsPaired)
                Connect();
            else
                SetState(BridgeSettings.IsPaired ? BridgeState.Disabled : BridgeState.Unpaired,
                    BridgeSettings.IsPaired ? "Cloud link disabled" : "Not paired with an AeroAid server");
        }

        public void ApplyMissionSettings()
        {
            Manager.CruiseAltitude = BridgeSettings.CruiseAltitude;
            Manager.DropAltitude = BridgeSettings.DropAltitude;
            Manager.HoverSeconds = BridgeSettings.HoverSeconds;
        }

        // ------------------------------------------------------------------ operator commands (UI thread)

        public void Connect()
        {
            if (!BridgeSettings.IsPaired)
            {
                SetState(BridgeState.Unpaired, "Not paired with an AeroAid server");
                return;
            }

            BridgeSettings.Enabled = true;
            AeroSettings.Save();
            Stop();
            loopCts = new CancellationTokenSource();
            Subscribe(true);
            var ct = loopCts.Token;
            Task.Run(() => ConnectLoop(ct));
        }

        public void Disable()
        {
            BridgeSettings.Enabled = false;
            AeroSettings.Save();
            Stop();
            SetState(BridgeSettings.IsPaired ? BridgeState.Disabled : BridgeState.Unpaired, "Cloud link disabled");
        }

        public void Unpair()
        {
            if (Manager.Active != null && Manager.Active.IsFlying)
                throw new InvalidOperationException("A delivery is in progress.");
            Stop();
            BridgeSettings.ClearPairing();
            SetState(BridgeState.Unpaired, "Not paired with an AeroAid server");
        }

        public void SetAccepting(bool accepting)
        {
            Manager.Accepting = accepting;
            BridgeSettings.AcceptingRequests = accepting;
            AeroSettings.Save();
            var s = socket;
            if (s != null && s.IsConnected)
                Fire(s.EmitAsync("station:info", new JObject { ["acceptingRequests"] = accepting }));
            Raise();
        }

        /// <summary>Requests a pairing code and waits (in the background) until an operator claims it in the app.</summary>
        public void BeginPairing(string serverUrl, string stationName)
        {
            Stop();
            BridgeSettings.ServerUrl = serverUrl;
            BridgeSettings.StationName = stationName;
            AeroSettings.Save();
            loopCts = new CancellationTokenSource();
            var ct = loopCts.Token;
            SetState(BridgeState.Pairing, "Requesting a pairing code...");
            Task.Run(() => PairLoop(BridgeSettings.ServerUrl, stationName, ct));
        }

        private void Stop()
        {
            loopCts?.Cancel();
            loopCts = null;
            var s = socket;
            socket = null;
            s?.Dispose();
            PairingCode = null;
            Subscribe(false);
        }

        // ------------------------------------------------------------------ pairing

        private async Task PairLoop(string server, string name, CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var start = await PostJson(server + "/api/pairing",
                        new JObject { ["stationName"] = name, ["adapter"] = BridgeSettings.Adapter }, ct);
                    var code = (string)start["code"];
                    var expires = DateTimeOffset.FromUnixTimeMilliseconds((long)start["expiresAt"]).UtcDateTime;
                    OnUi(() =>
                    {
                        PairingCode = code.Substring(0, 3) + "-" + code.Substring(3);
                        PairingExpires = expires;
                        SetState(BridgeState.Pairing, "Enter the code in the AeroAid app (operator > Settings > Pair a ground station)");
                    });
                    while (DateTime.UtcNow < expires && !ct.IsCancellationRequested)
                    {
                        await Task.Delay(3000, ct);
                        var p = await PostJson(server + "/api/pairing/" + Uri.EscapeDataString((string)start["pairingId"]) + "/poll",
                            new JObject { ["pollToken"] = start["pollToken"] }, ct);
                        var status = (string)p["status"];
                        if (status == "claimed")
                        {
                            var id = (string)p["stationId"];
                            var secret = (string)p["stationSecret"];
                            OnUi(() =>
                            {
                                BridgeSettings.StationId = id;
                                BridgeSettings.StationSecret = secret;
                                BridgeSettings.PairedServerUrl = BridgeSettings.ServerUrl;
                                PairingCode = null;
                                log.Info("Paired with the AeroAid cloud as station " + id);
                                Connect();
                            });
                            return;
                        }

                        if (status != "pending") break; // expired: request a new code
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                log.Warn("Pairing failed", ex);
                OnUi(() =>
                {
                    PairingCode = null;
                    SetState(BridgeState.Error, "Pairing failed: " + ex.Message);
                });
            }
        }

        private static async Task<JObject> PostJson(string url, JObject body, CancellationToken ct)
        {
            for (var attempt = 0; ; attempt++)
            {
                using (var content = new StringContent(body.ToString(), Encoding.UTF8, "application/json"))
                using (var res = await http.PostAsync(url, content, ct).ConfigureAwait(false))
                {
                    var text = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if ((int)res.StatusCode == 429 && attempt < 10)
                    {
                        var wait = res.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(10);
                        await Task.Delay(wait, ct).ConfigureAwait(false);
                        continue;
                    }

                    JObject j;
                    try { j = JObject.Parse(text); }
                    catch { j = new JObject(); }
                    if (!res.IsSuccessStatusCode)
                        throw new HttpRequestException((string)j["error"]?["message"] ?? ("HTTP " + (int)res.StatusCode));
                    return j;
                }
            }
        }

        // ------------------------------------------------------------------ connection

        private async Task ConnectLoop(CancellationToken ct)
        {
            var backoff = 2;
            while (!ct.IsCancellationRequested)
            {
                OnUi(() => SetState(BridgeState.Connecting, "Connecting to " + BridgeSettings.ServerUrl + "..."));
                var auth = new JObject
                {
                    ["protocol"] = ProtocolVersion,
                    ["adapter"] = BridgeSettings.Adapter,
                    ["stationId"] = BridgeSettings.StationId,
                    ["secret"] = BridgeSettings.StationSecret,
                    ["version"] = "AeroAid GCS " + Assembly.GetExecutingAssembly().GetName().Version,
                    ["capabilities"] = new JArray(Capabilities.Cast<object>().ToArray()),
                    ["acceptingRequests"] = Manager.Accepting,
                };
                var s = new SocketIoClient(BridgeSettings.ServerUrl, "/gcs", auth);
                var closed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                s.EventReceived += OnEvent;
                s.Disconnected += reason => closed.TrySetResult(reason);
                try
                {
                    socket = s;
                    await s.ConnectAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                    backoff = 2;
                    OnUi(() => SetState(BridgeState.Online, "Connected to the AeroAid cloud"));
                    using (ct.Register(() => closed.TrySetResult("stopped")))
                    {
                        var reason = await closed.Task.ConfigureAwait(false);
                        if (ct.IsCancellationRequested) return;
                        if (reason == "session replaced")
                        {
                            OnUi(() => SetState(BridgeState.Error, "Another ground station signed in with this station's credentials."));
                            return;
                        }

                        OnUi(() => SetState(BridgeState.Offline, "Cloud link lost (" + reason + ") - reconnecting"));
                    }
                }
                catch (UnauthorizedAccessException ex)
                {
                    if (ex.Message == "UNAUTHORIZED_STATION")
                    {
                        OnUi(() => SetState(BridgeState.Error, "This station was revoked or is unknown to the server. Pair it again."));
                        return;
                    }

                    OnUi(() => SetState(BridgeState.Offline, "Connection refused: " + ex.Message));
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested) return;
                    OnUi(() => SetState(BridgeState.Offline, "Server unreachable (" + ex.Message + ") - retrying"));
                }
                finally
                {
                    s.EventReceived -= OnEvent;
                    if (ReferenceEquals(socket, s)) socket = null;
                    s.Dispose();
                }

                try { await Task.Delay(TimeSpan.FromSeconds(backoff), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                backoff = Math.Min(30, backoff * 2);
            }
        }

        /// <summary>Socket thread: acknowledge immediately, handle on the UI thread.</summary>
        private void OnEvent(string name, JToken data, Action<JToken> ack)
        {
            switch (name)
            {
                case "server:hello":
                {
                    var serverTime = data?.Value<long?>("serverTime");
                    if (serverTime.HasValue)
                        Interlocked.Exchange(ref clockOffsetMs, serverTime.Value - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    var nm = (string)data?["stationName"] ?? "";
                    OnUi(() =>
                    {
                        StationName = nm;
                        Raise();
                    });
                    break;
                }
                case "requests:sync":
                {
                    var list = (data as JArray)?.Select(DeliveryRequest.FromJson).Where(r => r != null).ToList()
                               ?? new List<DeliveryRequest>();
                    OnUi(() => Manager.Sync(list));
                    break;
                }
                case "request:new":
                {
                    ack?.Invoke(new JObject { ["received"] = true });
                    var r = DeliveryRequest.FromJson(data);
                    if (r != null) OnUi(() => Manager.OnRequest(r));
                    break;
                }
                case "request:update":
                {
                    var r = DeliveryRequest.FromJson(data);
                    if (r != null) OnUi(() => Manager.OnUpdate(r));
                    break;
                }
                case "session:replaced":
                    socket?.Close("session replaced");
                    break;
            }
        }

        public async Task<TransitionResult> Transition(string requestId, string status, string message, JObject progress)
        {
            var s = socket;
            if (s == null || !s.IsConnected)
                return new TransitionResult { Ok = false, Code = "OFFLINE", Error = "The cloud link is offline." };
            var payload = new JObject { ["requestId"] = requestId, ["status"] = status };
            if (!string.IsNullOrEmpty(message)) payload["message"] = message.Length > 300 ? message.Substring(0, 300) : message;
            if (progress != null) payload["progress"] = progress;
            try
            {
                var res = await s.EmitWithAckAsync("request:transition", payload, TimeSpan.FromSeconds(10));
                return new TransitionResult
                {
                    Ok = res?.Value<bool?>("ok") == true,
                    Code = (string)res?["code"],
                    Error = (string)res?["error"],
                    Request = DeliveryRequest.FromJson(res?["request"]),
                };
            }
            catch (Exception ex)
            {
                log.Warn("Transition " + status + " failed", ex);
                return new TransitionResult { Ok = false, Code = "OFFLINE", Error = "No answer from the server: " + ex.Message };
            }
        }

        // ------------------------------------------------------------------ telemetry (UI thread, 5 Hz)

        private void Subscribe(bool on)
        {
            if (on == subscribed) return;
            subscribed = on;
            if (on) TelemetryManager.Updated += OnTelemetry;
            else TelemetryManager.Updated -= OnTelemetry;
        }

        private async void OnTelemetry(TelemetrySnapshot t)
        {
            try
            {
                var s = socket;
                if (s != null && s.IsConnected && (DateTime.UtcNow - lastTelemetry).TotalMilliseconds >= 450)
                {
                    lastTelemetry = DateTime.UtcNow;
                    var payload = BridgeTelemetry.Build(t, Manager.Readiness(), Manager.MissionTelemetry(t), ServerNowMs());
                    Fire(s.EmitAsync("telemetry", payload));
                }

                await Manager.TickAsync(t);
            }
            catch (Exception ex)
            {
                log.Warn("Bridge telemetry tick failed", ex);
            }
        }

        // ------------------------------------------------------------------ helpers

        private static void Fire(Task t) =>
            t.ContinueWith(x => log.Debug("bridge send failed", x.Exception), TaskContinuationOptions.OnlyOnFaulted);

        private void OnUi(Action a)
        {
            var c = ui;
            if (c == null || c.IsDisposed)
            {
                a();
                return;
            }

            if (!c.IsHandleCreated) return;
            try { c.BeginInvoke(a); }
            catch (InvalidOperationException) { }
        }

        private void SetState(BridgeState state, string text)
        {
            State = state;
            StatusText = text;
            Raise();
        }

        private void Raise()
        {
            try { StateChanged?.Invoke(); }
            catch (Exception ex) { log.Warn("Bridge StateChanged handler failed", ex); }
        }
    }
}
