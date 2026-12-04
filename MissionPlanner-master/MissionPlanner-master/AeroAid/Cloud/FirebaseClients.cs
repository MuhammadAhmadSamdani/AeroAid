using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MissionPlanner.AeroAid.Cloud
{
    public enum FirebaseErrorKind
    {
        /// <summary>No route to Firebase (DNS, TCP, TLS, timeout) - retry later.</summary>
        Network,
        /// <summary>Token missing/expired/invalid - sign in again.</summary>
        Unauthenticated,
        /// <summary>Security rules refused the operation.</summary>
        PermissionDenied,
        /// <summary>Conditional write lost a race (ETag mismatch).</summary>
        Conflict,
        /// <summary>Bad e-mail/password, disabled account, etc.</summary>
        InvalidCredentials,
        Server
    }

    public sealed class FirebaseException : Exception
    {
        public FirebaseException(FirebaseErrorKind kind, string message, int status = 0, Exception inner = null)
            : base(message, inner)
        {
            Kind = kind;
            Status = status;
        }

        public FirebaseErrorKind Kind { get; }
        public int Status { get; }
        public bool IsTransient => Kind == FirebaseErrorKind.Network || (Kind == FirebaseErrorKind.Server && Status >= 500);
    }

    /// <summary>Signed-in Firebase Auth user. The refresh token is the only long-lived secret (stored with DPAPI).</summary>
    public sealed class FirebaseSession
    {
        public string Uid;
        public string Email;
        public string IdToken;
        public string RefreshToken;
        public DateTime ExpiresUtc;

        public bool NeedsRefresh => string.IsNullOrEmpty(IdToken) || DateTime.UtcNow > ExpiresUtc.AddMinutes(-5);
    }

    /// <summary>
    /// Firebase Authentication over the public Identity Toolkit / Secure Token REST endpoints (outbound HTTPS only).
    /// Only the public Web API key is used - never a service-account key.
    /// </summary>
    public sealed class FirebaseAuthClient
    {
        private readonly HttpClient http;
        private readonly string apiKey;

        public FirebaseAuthClient(HttpClient http, string apiKey)
        {
            this.http = http;
            this.apiKey = apiKey;
        }

        public Task<FirebaseSession> SignInAsync(string email, string password, CancellationToken ct = default(CancellationToken)) =>
            AccountCall("accounts:signInWithPassword", email, password, ct);

        /// <summary>Creates an e-mail/password account (setup and automated tests).</summary>
        public Task<FirebaseSession> SignUpAsync(string email, string password, CancellationToken ct = default(CancellationToken)) =>
            AccountCall("accounts:signUp", email, password, ct);

        private async Task<FirebaseSession> AccountCall(string op, string email, string password, CancellationToken ct)
        {
            var body = new JObject { ["email"] = email, ["password"] = password, ["returnSecureToken"] = true };
            var json = await Send(HttpMethod.Post, "https://identitytoolkit.googleapis.com/v1/" + op + "?key=" + Uri.EscapeDataString(apiKey),
                new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json"), ct).ConfigureAwait(false);
            return new FirebaseSession
            {
                Uid = (string)json["localId"],
                Email = (string)json["email"] ?? email,
                IdToken = (string)json["idToken"],
                RefreshToken = (string)json["refreshToken"],
                ExpiresUtc = DateTime.UtcNow.AddSeconds(ParseSeconds(json["expiresIn"]))
            };
        }

        public async Task<FirebaseSession> RefreshAsync(string refreshToken, string email, CancellationToken ct = default(CancellationToken))
        {
            var form = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("grant_type", "refresh_token"),
                new KeyValuePair<string, string>("refresh_token", refreshToken)
            });
            var json = await Send(HttpMethod.Post, "https://securetoken.googleapis.com/v1/token?key=" + Uri.EscapeDataString(apiKey), form, ct)
                .ConfigureAwait(false);
            return new FirebaseSession
            {
                Uid = (string)json["user_id"],
                Email = email,
                IdToken = (string)json["id_token"],
                RefreshToken = (string)json["refresh_token"] ?? refreshToken,
                ExpiresUtc = DateTime.UtcNow.AddSeconds(ParseSeconds(json["expires_in"]))
            };
        }

        /// <summary>Deletes the signed-in account (used to clean up temporary test accounts).</summary>
        public Task DeleteAccountAsync(string idToken, CancellationToken ct = default(CancellationToken))
        {
            var body = new JObject { ["idToken"] = idToken };
            return Send(HttpMethod.Post, "https://identitytoolkit.googleapis.com/v1/accounts:delete?key=" + Uri.EscapeDataString(apiKey),
                new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json"), ct);
        }

        private static double ParseSeconds(JToken t)
        {
            double s;
            return t != null && double.TryParse(t.ToString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out s) ? s : 3600;
        }

        private async Task<JObject> Send(HttpMethod method, string url, HttpContent content, CancellationToken ct)
        {
            HttpResponseMessage res;
            try
            {
                using (var req = new HttpRequestMessage(method, url) { Content = content })
                    res = await http.SendAsync(req, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException) || !ct.IsCancellationRequested)
            {
                throw new FirebaseException(FirebaseErrorKind.Network, "Cannot reach Firebase Authentication: " + RestUtil.Describe(ex), 0, ex);
            }

            using (res)
            {
                var text = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (res.IsSuccessStatusCode)
                    return JObject.Parse(text);
                string code = null;
                try
                {
                    code = (string)JObject.Parse(text)["error"]?["message"];
                }
                catch (JsonException)
                {
                }

                code = code ?? ("HTTP " + (int)res.StatusCode);
                var kind = (int)res.StatusCode >= 500 ? FirebaseErrorKind.Server
                    : code.Contains("TOKEN") || code.Contains("USER_NOT_FOUND") || code.Contains("USER_DISABLED") ? FirebaseErrorKind.Unauthenticated
                    : FirebaseErrorKind.InvalidCredentials;
                throw new FirebaseException(kind, "Firebase Authentication: " + FriendlyAuthError(code), (int)res.StatusCode);
            }
        }

        public static string FriendlyAuthError(string code)
        {
            if (code.StartsWith("INVALID_LOGIN_CREDENTIALS") || code.StartsWith("INVALID_PASSWORD") || code.StartsWith("EMAIL_NOT_FOUND"))
                return "incorrect e-mail or password.";
            if (code.StartsWith("USER_DISABLED")) return "this account has been disabled.";
            if (code.StartsWith("TOO_MANY_ATTEMPTS")) return "too many attempts - try again later.";
            if (code.StartsWith("EMAIL_EXISTS")) return "an account with this e-mail already exists.";
            if (code.StartsWith("WEAK_PASSWORD")) return "the password is too weak (at least 6 characters).";
            if (code.StartsWith("TOKEN_EXPIRED") || code.StartsWith("INVALID_REFRESH_TOKEN"))
                return "the saved sign-in has expired - sign in again.";
            if (code.Contains("API key not valid") || code.StartsWith("API_KEY")) return "the Firebase Web API key is not valid.";
            return code;
        }
    }

    /// <summary>A server-sent event from a Realtime Database REST stream.</summary>
    public sealed class StreamEvent
    {
        public string Event;
        public string Path;
        public JToken Data;
    }

    /// <summary>
    /// Firebase Realtime Database REST client: reads, writes, ETag conditional writes and SSE streaming.
    /// Writes go straight to the server (no offline queue), so nothing is ever replayed later by surprise.
    /// </summary>
    public sealed class FirebaseRestClient
    {
        private readonly HttpClient http;
        private readonly string baseUrl;
        private readonly Func<CancellationToken, Task<string>> token;

        public FirebaseRestClient(HttpClient http, string databaseUrl, Func<CancellationToken, Task<string>> idToken)
        {
            this.http = http;
            baseUrl = (databaseUrl ?? "").TrimEnd('/');
            token = idToken;
        }

        public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(15);

        private async Task<string> Url(string path, CancellationToken ct, string extraQuery = null)
        {
            var t = await token(ct).ConfigureAwait(false);
            var url = baseUrl + "/" + path.Trim('/') + ".json";
            var q = new List<string>();
            if (!string.IsNullOrEmpty(t)) q.Add("auth=" + Uri.EscapeDataString(t));
            if (!string.IsNullOrEmpty(extraQuery)) q.Add(extraQuery);
            return q.Count == 0 ? url : url + "?" + string.Join("&", q);
        }

        public async Task<JToken> GetAsync(string path, CancellationToken ct = default(CancellationToken), string query = null)
        {
            var r = await Send(HttpMethod.Get, path, null, ct, null, false, query).ConfigureAwait(false);
            return r.Item1;
        }

        public async Task<Tuple<JToken, string>> GetWithEtagAsync(string path, CancellationToken ct = default(CancellationToken))
        {
            var r = await Send(HttpMethod.Get, path, null, ct, null, true).ConfigureAwait(false);
            return Tuple.Create(r.Item1, r.Item2);
        }

        public async Task<JToken> PutAsync(string path, JToken value, CancellationToken ct = default(CancellationToken))
        {
            var r = await Send(HttpMethod.Put, path, value ?? JValue.CreateNull(), ct, null, false).ConfigureAwait(false);
            return r.Item1;
        }

        /// <summary>PUT only if the location still has <paramref name="etag"/>; Conflict otherwise.</summary>
        public async Task<JToken> PutIfMatchAsync(string path, JToken value, string etag, CancellationToken ct = default(CancellationToken))
        {
            var r = await Send(HttpMethod.Put, path, value ?? JValue.CreateNull(), ct, etag, false).ConfigureAwait(false);
            return r.Item1;
        }

        public async Task<JToken> PatchAsync(string path, JObject value, CancellationToken ct = default(CancellationToken))
        {
            var r = await Send(new HttpMethod("PATCH"), path, value, ct, null, false).ConfigureAwait(false);
            return r.Item1;
        }

        public Task DeleteAsync(string path, CancellationToken ct = default(CancellationToken)) =>
            Send(HttpMethod.Delete, path, null, ct, null, false);

        private async Task<Tuple<JToken, string>> Send(HttpMethod method, string path, JToken body, CancellationToken ct,
            string ifMatch, bool wantEtag, string query = null)
        {
            var url = await Url(path, ct, query).ConfigureAwait(false);
            HttpResponseMessage res;
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                cts.CancelAfter(Timeout);
                try
                {
                    using (var req = new HttpRequestMessage(method, url))
                    {
                        if (body != null)
                            req.Content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json");
                        if (wantEtag || ifMatch != null)
                            req.Headers.TryAddWithoutValidation("X-Firebase-ETag", "true");
                        if (ifMatch != null)
                            req.Headers.TryAddWithoutValidation("if-match", ifMatch);
                        res = await http.SendAsync(req, cts.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
                {
                    throw new FirebaseException(FirebaseErrorKind.Network, "Firebase did not respond within " + Timeout.TotalSeconds + " s", 0, ex);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    throw new FirebaseException(FirebaseErrorKind.Network, "Cannot reach Firebase: " + RestUtil.Describe(ex), 0, ex);
                }
            }

            using (res)
            {
                var text = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                IEnumerable<string> tags;
                var etag = res.Headers.TryGetValues("ETag", out tags) ? string.Join("", tags) : null;
                var status = (int)res.StatusCode;
                if (res.IsSuccessStatusCode)
                    return Tuple.Create(string.IsNullOrEmpty(text) ? (JToken)JValue.CreateNull() : JToken.Parse(text), etag);
                var msg = RestUtil.ErrorText(text) ?? ("HTTP " + status);
                if (status == 412)
                    throw new FirebaseException(FirebaseErrorKind.Conflict, "The data changed on the server (" + msg + ")", status);
                if (status == 401 && msg.IndexOf("Permission denied", StringComparison.OrdinalIgnoreCase) >= 0 || status == 403)
                    throw new FirebaseException(FirebaseErrorKind.PermissionDenied, "Permission denied by the Firebase security rules", status);
                if (status == 401)
                    throw new FirebaseException(FirebaseErrorKind.Unauthenticated, "Firebase rejected the sign-in token (" + msg + ")", status);
                throw new FirebaseException(FirebaseErrorKind.Server, "Firebase error " + status + ": " + msg, status);
            }
        }

        /// <summary>
        /// Streams changes at <paramref name="path"/> (server-sent events) until the connection drops, the token is
        /// revoked/expires, or <paramref name="ct"/> is cancelled. Always throws or returns; callers reconnect.
        /// </summary>
        public async Task ListenAsync(string path, Action<StreamEvent> onEvent, CancellationToken ct, Action onOpened = null)
        {
            var url = await Url(path, ct).ConfigureAwait(false);
            HttpResponseMessage res;
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            // A stream never ends on its own. On .NET Framework a pooled keep-alive connection is drained when its
            // response is disposed, which for an endless stream holds the connection forever and starves the pool.
            // Connection: close makes disposal close the socket instead.
            req.Headers.ConnectionClose = true;
            try
            {
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    cts.CancelAfter(Timeout);
                    res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new FirebaseException(FirebaseErrorKind.Network, "Stream connection timed out", 0, ex);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                throw new FirebaseException(FirebaseErrorKind.Network, "Cannot open the Firebase stream: " + RestUtil.Describe(ex), 0, ex);
            }

            using (res)
            {
                if (res.IsSuccessStatusCode) onOpened?.Invoke();
                if (!res.IsSuccessStatusCode)
                {
                    var text = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                    var st = (int)res.StatusCode;
                    var msg = RestUtil.ErrorText(text) ?? ("HTTP " + st);
                    if (st == 401 && msg.IndexOf("Permission denied", StringComparison.OrdinalIgnoreCase) >= 0 || st == 403)
                        throw new FirebaseException(FirebaseErrorKind.PermissionDenied, "Permission denied reading " + path, st);
                    if (st == 401)
                        throw new FirebaseException(FirebaseErrorKind.Unauthenticated, "Stream token rejected: " + msg, st);
                    throw new FirebaseException(FirebaseErrorKind.Server, "Stream error " + st + ": " + msg, st);
                }

                using (var stream = await res.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    // .NET Framework's ReadAsync on a close-delimited HTTP body (which is what an event stream is) can
                    // withhold received bytes indefinitely, while the synchronous Read returns them at once. Lines are
                    // therefore read synchronously on a dedicated thread; cancellation and silence detection both end a
                    // blocked read by disposing the stream.
                    var watch = new StreamWatch { LastTicks = DateTime.UtcNow.Ticks };
                    using (ct.Register(() => { try { stream.Dispose(); } catch { } }))
                    using (new Timer(_ =>
                    {
                        // Firebase sends keep-alive events every ~30 s; treat a silent 75 s as a dead connection
                        if (DateTime.UtcNow.Ticks - Interlocked.Read(ref watch.LastTicks) <= TimeSpan.FromSeconds(75).Ticks) return;
                        watch.Silent = true;
                        try { stream.Dispose(); } catch { }
                    }, null, 5000, 5000))
                    {
                        await Task.Factory.StartNew(() => ReadEvents(reader, watch, onEvent, ct), CancellationToken.None,
                            TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
                    }
                }
            }
        }

        private sealed class StreamWatch
        {
            public long LastTicks;
            public volatile bool Silent;
        }

        private static void ReadEvents(StreamReader reader, StreamWatch watch, Action<StreamEvent> onEvent, CancellationToken ct)
        {
            var parser = new SseParser();
            while (true)
            {
                string line;
                try
                {
                    line = reader.ReadLine();
                }
                catch (Exception ex)
                {
                    ct.ThrowIfCancellationRequested();
                    if (watch.Silent) throw new FirebaseException(FirebaseErrorKind.Network, "Stream went silent (no keep-alive)");
                    throw new FirebaseException(FirebaseErrorKind.Network, "Stream interrupted: " + RestUtil.Describe(ex), 0, ex);
                }

                ct.ThrowIfCancellationRequested();
                if (line == null)
                {
                    if (watch.Silent) throw new FirebaseException(FirebaseErrorKind.Network, "Stream went silent (no keep-alive)");
                    throw new FirebaseException(FirebaseErrorKind.Network, "Stream closed by the server");
                }

                Interlocked.Exchange(ref watch.LastTicks, DateTime.UtcNow.Ticks);
                var ev = parser.Feed(line);
                if (ev == null) continue;
                if (ev.Event == "keep-alive") continue;
                if (ev.Event == "auth_revoked")
                    throw new FirebaseException(FirebaseErrorKind.Unauthenticated, "Stream token expired");
                if (ev.Event == "cancel")
                    throw new FirebaseException(FirebaseErrorKind.PermissionDenied, "Stream cancelled by the security rules");
                onEvent(ev);
            }
        }
    }

    /// <summary>Incremental parser for text/event-stream lines.</summary>
    public sealed class SseParser
    {
        private string ev;
        private readonly StringBuilder data = new StringBuilder();

        /// <summary>Feeds one line; returns an event when a blank line completes it.</summary>
        public StreamEvent Feed(string line)
        {
            if (line.Length == 0)
            {
                if (ev == null && data.Length == 0) return null;
                var result = new StreamEvent { Event = ev ?? "message" };
                var raw = data.ToString();
                ev = null;
                data.Clear();
                if (raw.Length > 0 && raw != "null")
                {
                    try
                    {
                        var j = JToken.Parse(raw);
                        if (j is JObject o && o.ContainsKey("path"))
                        {
                            result.Path = (string)o["path"];
                            result.Data = o["data"];
                        }
                        else
                        {
                            result.Data = j;
                        }
                    }
                    catch (JsonException)
                    {
                        result.Data = raw;
                    }
                }

                return result;
            }

            if (line.StartsWith(":")) return null;
            var idx = line.IndexOf(':');
            var field = idx < 0 ? line : line.Substring(0, idx);
            var value = idx < 0 ? "" : line.Substring(idx + 1).TrimStart(' ');
            if (field == "event") ev = value;
            else if (field == "data")
            {
                if (data.Length > 0) data.Append('\n');
                data.Append(value);
            }

            return null;
        }
    }

    /// <summary>Local mirror of a streamed location: applies Firebase put/patch events.</summary>
    public sealed class JsonMirror
    {
        public JObject Root { get; private set; } = new JObject();

        public void Apply(StreamEvent e)
        {
            if (e == null || (e.Event != "put" && e.Event != "patch")) return;
            var segments = (e.Path ?? "/").Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (e.Event == "put")
                Set(segments, e.Data);
            else if (e.Data is JObject patch)
                foreach (var p in patch.Properties())
                {
                    var sub = new List<string>(segments);
                    sub.AddRange(p.Name.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries));
                    Set(sub.ToArray(), p.Value);
                }
        }

        private void Set(string[] segments, JToken value)
        {
            var isNull = value == null || value.Type == JTokenType.Null;
            if (segments.Length == 0)
            {
                Root = !isNull && value is JObject o ? (JObject)o.DeepClone() : new JObject();
                return;
            }

            var node = Root;
            for (var i = 0; i < segments.Length - 1; i++)
            {
                var next = node[segments[i]] as JObject;
                if (next == null)
                {
                    if (isNull) return;
                    next = new JObject();
                    node[segments[i]] = next;
                }

                node = next;
            }

            var last = segments[segments.Length - 1];
            if (isNull) node.Remove(last);
            else node[last] = value.DeepClone();
        }
    }

    internal static class RestUtil
    {
        public static string Describe(Exception ex)
        {
            while (ex is HttpRequestException && ex.InnerException != null) ex = ex.InnerException;
            if (ex is WebException we && we.InnerException != null) ex = we.InnerException;
            return ex.Message;
        }

        public static string ErrorText(string body)
        {
            if (string.IsNullOrEmpty(body)) return null;
            try
            {
                var j = JToken.Parse(body) as JObject;
                return j != null ? (string)j["error"] ?? body : body;
            }
            catch (JsonException)
            {
                return body.Length > 200 ? body.Substring(0, 200) : body;
            }
        }
    }
}
