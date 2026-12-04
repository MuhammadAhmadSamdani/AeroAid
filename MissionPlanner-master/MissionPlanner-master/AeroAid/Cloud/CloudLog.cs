using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using log4net;

namespace MissionPlanner.AeroAid.Cloud
{
    public sealed class CloudLogEntry
    {
        public DateTime Time;
        public string Level;
        public string Message;
        public override string ToString() => Time.ToString("HH:mm:ss") + "  " + Level.ToUpperInvariant().PadRight(5) + "  " + Message;
    }

    /// <summary>Cloud diagnostics: in-memory ring buffer for the UI + aeroaid_cloud.log + log4net. Tokens are scrubbed.</summary>
    public sealed class CloudLog
    {
        private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);
        private static readonly Regex Secrets = new Regex(@"(auth|access_token|key|idToken|refresh_token)=[^&\s""]+", RegexOptions.IgnoreCase);
        private readonly object sync = new object();
        private readonly LinkedList<CloudLogEntry> entries = new LinkedList<CloudLogEntry>();
        private readonly string file;

        public CloudLog(string file = null)
        {
            this.file = file;
        }

        public event Action<CloudLogEntry> Added;

        public IReadOnlyList<CloudLogEntry> Entries
        {
            get { lock (sync) return entries.ToList(); }
        }

        public static string Scrub(string s) => s == null ? "" : Secrets.Replace(s, "$1=***");

        public void Add(string level, string message)
        {
            var e = new CloudLogEntry { Time = DateTime.Now, Level = level ?? "info", Message = Scrub(message) };
            lock (sync)
            {
                entries.AddLast(e);
                while (entries.Count > 500) entries.RemoveFirst();
            }

            if (e.Level == "error") log.Error(e.Message);
            else if (e.Level == "warn") log.Warn(e.Message);
            else log.Info(e.Message);
            if (file != null)
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        lock (file) File.AppendAllText(file, DateTime.UtcNow.ToString("u") + "  " + e.Level.ToUpperInvariant().PadRight(5) + "  " + e.Message + Environment.NewLine);
                    }
                    catch (Exception)
                    {
                        // diagnostics must never break the link
                    }
                });
            try
            {
                Added?.Invoke(e);
            }
            catch (Exception ex)
            {
                log.Error("Cloud log listener failed", ex);
            }
        }
    }

    /// <summary>
    /// A SynchronizationContext that runs posted work in order on one dedicated thread (headless / tests). The
    /// application uses the WinForms UI context instead.
    /// </summary>
    public sealed class SerialSynchronizationContext : SynchronizationContext, IDisposable
    {
        private readonly System.Collections.Concurrent.BlockingCollection<Tuple<SendOrPostCallback, object>> queue =
            new System.Collections.Concurrent.BlockingCollection<Tuple<SendOrPostCallback, object>>();
        private readonly Thread thread;

        public SerialSynchronizationContext(string name = "AeroAid cloud serial")
        {
            thread = new Thread(Run) { IsBackground = true, Name = name };
            thread.Start();
        }

        private void Run()
        {
            SetSynchronizationContext(this);
            foreach (var item in queue.GetConsumingEnumerable())
            {
                try
                {
                    item.Item1(item.Item2);
                }
                catch (Exception ex)
                {
                    LogManager.GetLogger(typeof(SerialSynchronizationContext)).Error("Posted work failed", ex);
                }
            }
        }

        public override void Post(SendOrPostCallback d, object state)
        {
            if (!queue.IsAddingCompleted) queue.Add(Tuple.Create(d, state));
        }

        public override void Send(SendOrPostCallback d, object state)
        {
            if (Thread.CurrentThread == thread)
            {
                d(state);
                return;
            }

            using (var done = new ManualResetEventSlim())
            {
                Exception error = null;
                Post(_ =>
                {
                    try { d(state); }
                    catch (Exception ex) { error = ex; }
                    finally { done.Set(); }
                }, null);
                done.Wait();
                if (error != null) throw error;
            }
        }

        /// <summary>Runs <paramref name="f"/> on the context thread and returns its task's result.</summary>
        public System.Threading.Tasks.Task<T> Run<T>(Func<System.Threading.Tasks.Task<T>> f)
        {
            var tcs = new System.Threading.Tasks.TaskCompletionSource<T>();
            Post(async _ =>
            {
                try { tcs.SetResult(await f()); }
                catch (Exception ex) { tcs.SetException(ex); }
            }, null);
            return tcs.Task;
        }

        public void Dispose() => queue.CompleteAdding();
    }
}
