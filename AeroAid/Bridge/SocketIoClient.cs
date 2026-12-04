using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MissionPlanner.AeroAid.Bridge
{
    /// <summary>
    /// Minimal Socket.IO v4 client (Engine.IO protocol 4, WebSocket transport only) for one namespace.
    /// Supports what the AeroAid bridge needs: connect with an auth payload, events, acknowledgements in both
    /// directions, ping/pong and connect errors. Text frames only (no binary attachments).
    /// </summary>
    public sealed class SocketIoClient : IDisposable
    {
        private readonly Uri endpoint;
        private readonly string nsp;
        private readonly JObject auth;
        private readonly ConcurrentDictionary<int, TaskCompletionSource<JToken>> pendingAcks =
            new ConcurrentDictionary<int, TaskCompletionSource<JToken>>();
        private readonly SemaphoreSlim sendLock = new SemaphoreSlim(1, 1);
        private readonly CancellationTokenSource cts = new CancellationTokenSource();
        private ClientWebSocket ws;
        private int nextAckId;
        private int closed;

        /// <summary>Server event: (event name, payload, ack callback or null).</summary>
        public event Action<string, JToken, Action<JToken>> EventReceived;

        /// <summary>The namespace accepted the connection.</summary>
        public event Action Connected;

        /// <summary>The connection ended. Argument: reason (server message for connect errors).</summary>
        public event Action<string> Disconnected;

        public bool IsConnected { get; private set; }

        /// <param name="serverUrl">http(s)://host[:port] of the backend.</param>
        /// <param name="ns">Namespace, e.g. "/gcs".</param>
        public SocketIoClient(string serverUrl, string ns, JObject authPayload)
        {
            endpoint = BuildEndpoint(serverUrl);
            nsp = ns;
            auth = authPayload ?? new JObject();
        }

        public static Uri BuildEndpoint(string serverUrl)
        {
            var b = new UriBuilder(serverUrl.Trim());
            if (b.Scheme == "https" || b.Scheme == "wss") b.Scheme = "wss";
            else if (b.Scheme == "http" || b.Scheme == "ws") b.Scheme = "ws";
            else throw new ArgumentException("Server URL must start with http:// or https://");
            b.Path = b.Path.TrimEnd('/') + "/socket.io/";
            b.Query = "EIO=4&transport=websocket";
            return b.Uri;
        }

        public async Task ConnectAsync(TimeSpan timeout)
        {
            ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = TimeSpan.Zero; // Engine.IO has its own ping
            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
            {
                connectCts.CancelAfter(timeout);
                await ws.ConnectAsync(endpoint, connectCts.Token).ConfigureAwait(false);
            }

            // Engine.IO handshake: "0{sid,pingInterval,pingTimeout,...}"
            var open = await ReceiveTextAsync(cts.Token).ConfigureAwait(false);
            if (open == null || !open.StartsWith("0"))
                throw new IOException("Unexpected Engine.IO handshake: " + Truncate(open));
            var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            Action onConnected = () => ready.TrySetResult(null);
            Action<string> onFailed = reason => ready.TrySetResult(reason ?? "disconnected");
            Connected += onConnected;
            Disconnected += onFailed;
            try
            {
                var _ = Task.Run(ReceiveLoop);
                await SendRawAsync("40" + nsp + "," + auth.ToString(Formatting.None)).ConfigureAwait(false);
                var done = await Task.WhenAny(ready.Task, Task.Delay(timeout)).ConfigureAwait(false);
                if (done != ready.Task)
                {
                    Close("connect timeout");
                    throw new TimeoutException("The server did not accept the connection in time.");
                }

                if (ready.Task.Result != null)
                    throw new UnauthorizedAccessException(ready.Task.Result);
            }
            finally
            {
                Connected -= onConnected;
                Disconnected -= onFailed;
            }
        }

        /// <summary>Fire-and-forget event.</summary>
        public Task EmitAsync(string evt, JToken data)
        {
            var arr = new JArray(evt);
            if (data != null) arr.Add(data);
            return SendRawAsync("42" + nsp + "," + arr.ToString(Formatting.None));
        }

        /// <summary>Event with acknowledgement; returns the first ack argument.</summary>
        public async Task<JToken> EmitWithAckAsync(string evt, JToken data, TimeSpan timeout)
        {
            var id = Interlocked.Increment(ref nextAckId);
            var tcs = new TaskCompletionSource<JToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            pendingAcks[id] = tcs;
            var arr = new JArray(evt);
            if (data != null) arr.Add(data);
            try
            {
                await SendRawAsync("42" + nsp + "," + id + arr.ToString(Formatting.None)).ConfigureAwait(false);
                var done = await Task.WhenAny(tcs.Task, Task.Delay(timeout)).ConfigureAwait(false);
                if (done != tcs.Task)
                    throw new TimeoutException("No acknowledgement for " + evt);
                return tcs.Task.Result;
            }
            finally
            {
                TaskCompletionSource<JToken> _;
                pendingAcks.TryRemove(id, out _);
            }
        }

        private async Task SendRawAsync(string text)
        {
            var w = ws;
            if (w == null || w.State != WebSocketState.Open)
                throw new IOException("Not connected");
            var bytes = Encoding.UTF8.GetBytes(text);
            await sendLock.WaitAsync(cts.Token).ConfigureAwait(false);
            try
            {
                await w.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cts.Token).ConfigureAwait(false);
            }
            finally
            {
                sendLock.Release();
            }
        }

        private async Task<string> ReceiveTextAsync(CancellationToken ct)
        {
            var buffer = new byte[16 * 1024];
            using (var ms = new MemoryStream())
            {
                while (true)
                {
                    var r = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                    if (r.MessageType == WebSocketMessageType.Close)
                        return null;
                    ms.Write(buffer, 0, r.Count);
                    if (ms.Length > 1024 * 1024)
                        throw new IOException("Message too large");
                    if (r.EndOfMessage)
                        return r.MessageType == WebSocketMessageType.Text ? Encoding.UTF8.GetString(ms.ToArray()) : "";
                }
            }
        }

        private async Task ReceiveLoop()
        {
            string reason = "connection closed";
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var msg = await ReceiveTextAsync(cts.Token).ConfigureAwait(false);
                    if (msg == null) break;
                    if (msg.Length == 0) continue;
                    switch (msg[0])
                    {
                        case '2': // ping -> pong
                            await SendRawAsync("3").ConfigureAwait(false);
                            break;
                        case '1': // engine close
                            reason = "server closed the connection";
                            goto end;
                        case '4':
                            if (!HandlePacket(msg.Substring(1), ref reason))
                                goto end;
                            break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                reason = "closed";
            }
            catch (Exception ex)
            {
                reason = ex.Message;
            }

            end:
            Close(reason);
        }

        /// <summary>Handles a Socket.IO packet; false ends the connection.</summary>
        private bool HandlePacket(string p, ref string reason)
        {
            if (p.Length == 0) return true;
            var type = p[0];
            var rest = p.Substring(1);
            // namespace prefix "/gcs,"
            if (rest.StartsWith("/"))
            {
                var comma = rest.IndexOf(',');
                var ns = comma < 0 ? rest : rest.Substring(0, comma);
                if (ns != nsp) return true;
                rest = comma < 0 ? "" : rest.Substring(comma + 1);
            }
            else if (nsp != "/")
            {
                return true;
            }

            // optional ack id
            var i = 0;
            while (i < rest.Length && char.IsDigit(rest[i])) i++;
            int? ackId = i > 0 ? int.Parse(rest.Substring(0, i)) : (int?)null;
            var json = rest.Substring(i);

            switch (type)
            {
                case '0': // CONNECT accepted
                    IsConnected = true;
                    Connected?.Invoke();
                    return true;
                case '1': // DISCONNECT by server
                    reason = "disconnected by the server";
                    return false;
                case '4': // CONNECT_ERROR
                    try
                    {
                        reason = JObject.Parse(json).Value<string>("message") ?? "connect error";
                    }
                    catch
                    {
                        reason = "connect error";
                    }

                    return false;
                case '2': // EVENT
                {
                    var arr = JArray.Parse(json);
                    var name = arr.Count > 0 ? arr[0].Value<string>() : "";
                    var data = arr.Count > 1 ? arr[1] : null;
                    Action<JToken> ack = null;
                    if (ackId.HasValue)
                    {
                        var idCopy = ackId.Value;
                        ack = reply =>
                        {
                            var a = new JArray();
                            if (reply != null) a.Add(reply);
                            var __ = SendRawAsync("43" + nsp + "," + idCopy + a.ToString(Formatting.None));
                        };
                    }

                    try
                    {
                        EventReceived?.Invoke(name, data, ack);
                    }
                    catch
                    {
                        // a handler error must not drop the link
                    }

                    return true;
                }
                case '3': // ACK
                {
                    TaskCompletionSource<JToken> tcs;
                    if (ackId.HasValue && pendingAcks.TryRemove(ackId.Value, out tcs))
                    {
                        var arr = JArray.Parse(json);
                        tcs.TrySetResult(arr.Count > 0 ? arr[0] : null);
                    }

                    return true;
                }
                default:
                    return true;
            }
        }

        public void Close(string reason = "closed")
        {
            if (Interlocked.Exchange(ref closed, 1) == 1) return;
            IsConnected = false;
            try
            {
                if (ws != null && ws.State == WebSocketState.Open)
                {
                    var bytes = Encoding.UTF8.GetBytes("41" + nsp + ",");
                    ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None)
                        .Wait(500);
                    ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).Wait(500);
                }
            }
            catch
            {
                // best effort
            }

            cts.Cancel();
            foreach (var kv in pendingAcks)
                kv.Value.TrySetException(new IOException("Disconnected"));
            pendingAcks.Clear();
            Disconnected?.Invoke(reason);
        }

        private static string Truncate(string s) => s == null ? "(none)" : s.Length > 80 ? s.Substring(0, 80) : s;

        public void Dispose()
        {
            Close("disposed");
            ws?.Dispose();
            cts.Dispose();
        }
    }
}
