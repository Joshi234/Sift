using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sift.VisualStudio.Core
{
    /// <summary>One running engine: a line-oriented stream pair. Tests replace it with a fake.</summary>
    public interface IEngineConnection : IDisposable
    {
        /// <summary>Requests go here, one JSON object per line.</summary>
        TextWriter Input { get; }
        /// <summary>Events come from here, one JSON object per line. ReadLineAsync returns null at EOF.</summary>
        TextReader Output { get; }
        /// <summary>Last stderr lines, for crash messages. May be empty.</summary>
        string DiagnosticTail { get; }
        /// <summary>Stops the engine process. Safe to call repeatedly.</summary>
        void Kill();
    }

    public interface IEngineLauncher
    {
        IEngineConnection Launch();
    }

    public delegate void EngineEventHandler(EngineEvent ev);

    /// <summary>
    /// Talks to <c>sift-engine serve</c>: writes requests, reads event lines on a background task and
    /// dispatches them to the handler registered for the request id. The handler runs on the reader
    /// thread and is removed once a terminal event arrives. Events for ids nobody waits for (id null,
    /// a finished or forgotten request, a background index update) go to <see cref="Unsolicited"/>.
    /// If the engine dies, every pending request receives a synthetic ErrorEvent of kind "engine";
    /// the next request starts a fresh process, writes the init commands first, and raises
    /// <see cref="Restarted"/>.
    /// </summary>
    public sealed class EngineClient : IDisposable
    {
        private readonly IEngineLauncher _launcher;
        private readonly Func<IList<EngineCommand>> _initCommands;
        private readonly object _gate = new object();
        private readonly Dictionary<int, EngineEventHandler> _handlers = new Dictionary<int, EngineEventHandler>();
        private IEngineConnection _conn;
        private int _nextId;
        private int _launchCount;
        private bool _disposed;

        /// <param name="initCommands">Commands written (with fresh ids, no handler) right after every launch, e.g. configure.</param>
        public EngineClient(IEngineLauncher launcher, Func<IList<EngineCommand>> initCommands = null)
        {
            _launcher = launcher;
            _initCommands = initCommands;
        }

        /// <summary>Raised on the reader thread for events no request is waiting for.</summary>
        public event Action<EngineEvent> Unsolicited;
        /// <summary>Raised (thread pool) after a request had to start a new process because the old one died.</summary>
        public event Action Restarted;
        /// <summary>Raised (reader thread) when the engine process ended without being asked to.</summary>
        public event Action<string> Crashed;

        public int LaunchCount { get { return _launchCount; } }
        public bool IsRunning { get { lock (_gate) return _conn != null; } }

        private int NextId() { return Interlocked.Increment(ref _nextId); }

        /// <summary>
        /// Sends a command built from a fresh id; <paramref name="handler"/> receives its events.
        /// <paramref name="build"/> runs under the client lock, so state it sets is visible before any event.
        /// </summary>
        public int Send(Func<int, EngineCommand> build, EngineEventHandler handler = null)
        {
            bool restarted = false;
            bool retried = false;
            int id;
            while (true)
            {
                List<KeyValuePair<int, EngineEventHandler>> orphaned = null;
                lock (_gate)
                {
                    if (_disposed) throw new ObjectDisposedException("EngineClient");
                    id = NextId();
                    EngineCommand cmd = build(id);
                    cmd.Id = id;
                    string line = cmd.ToJson();
                    try
                    {
                        if (_conn == null)
                        {
                            StartLocked();
                            restarted = _launchCount > 1;
                        }
                        if (handler != null) _handlers[id] = handler;
                        _conn.Input.WriteLine(line);
                        _conn.Input.Flush();
                        if (restarted && Restarted != null) ThreadPool.QueueUserWorkItem(_ => Restarted());
                        return id;
                    }
                    catch (Exception e) when (e is IOException || e is ObjectDisposedException || e is InvalidOperationException)
                    {
                        // Broken pipe: the engine is gone. Fail what is pending and retry once on a new process.
                        _handlers.Remove(id);
                        IEngineConnection dead = _conn;
                        _conn = null;
                        if (dead != null)
                        {
                            orphaned = _handlers.ToList();
                            _handlers.Clear();
                            try { dead.Kill(); dead.Dispose(); } catch { }
                        }
                        if (retried || dead == null) throw; // dead == null: the launch itself failed
                        retried = true;
                    }
                }
                if (orphaned != null) FailPending(orphaned, "The search engine stopped unexpectedly.");
            }
        }

        public int Send(EngineCommand cmd, EngineEventHandler handler = null)
        {
            return Send(id => cmd, handler);
        }

        /// <summary>Ask the engine to cancel request <paramref name="target"/>. Its handler stays so it sees the cancelled "done".</summary>
        public void Cancel(int target)
        {
            lock (_gate)
            {
                if (_conn == null) { _handlers.Remove(target); return; }
            }
            try { Send(new CancelCommand { Target = target }); }
            catch (Exception e) when (e is IOException || e is ObjectDisposedException || e is InvalidOperationException) { }
        }

        /// <summary>Drop the handler of a request without telling the engine (e.g. superseded by a new search).</summary>
        public void Forget(int id)
        {
            lock (_gate) _handlers.Remove(id);
        }

        /// <summary>Politely stop the engine (shutdown command), then kill it. Further sends fail.</summary>
        public void Shutdown(TimeSpan? grace = null)
        {
            IEngineConnection conn;
            lock (_gate)
            {
                conn = _conn;
                _disposed = true;
                _conn = null;
                _handlers.Clear();
            }
            if (conn == null) return;
            try
            {
                conn.Input.WriteLine(new ShutdownCommand { Id = NextId() }.ToJson());
                conn.Input.Flush();
            }
            catch { /* already dead */ }
            if (grace.HasValue && grace.Value > TimeSpan.Zero) Thread.Sleep(grace.Value);
            try { conn.Kill(); } catch { }
            try { conn.Dispose(); } catch { }
        }

        public void Dispose() { Shutdown(TimeSpan.FromMilliseconds(50)); }

        // ------------------------------------------------------------------ reader

        private void StartLocked()
        {
            IEngineConnection conn = _launcher.Launch();
            _conn = conn;
            _launchCount++;
            if (_initCommands != null)
            {
                foreach (EngineCommand init in _initCommands())
                {
                    init.Id = NextId();
                    conn.Input.WriteLine(init.ToJson());
                }
                conn.Input.Flush();
            }
            TextReader reader = conn.Output;
            Task.Factory.StartNew(() => ReadLoop(conn, reader), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        private async Task ReadLoop(IEngineConnection conn, TextReader reader)
        {
            try
            {
                while (true)
                {
                    string line = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (line == null) break;
                    EngineEvent ev = ProtocolJson.ParseEvent(line);
                    if (ev == null) continue;
                    Dispatch(ev);
                }
            }
            catch (Exception e) when (e is IOException || e is ObjectDisposedException || e is InvalidOperationException)
            {
                // treated like EOF
            }
            OnConnectionEnded(conn);
        }

        private void Dispatch(EngineEvent ev)
        {
            EngineEventHandler handler = null;
            if (ev.Id.HasValue)
            {
                lock (_gate)
                {
                    if (_handlers.TryGetValue(ev.Id.Value, out handler) && ev.IsTerminal) _handlers.Remove(ev.Id.Value);
                }
            }
            try
            {
                if (handler != null) handler(ev);
                else if (!(ev is UnknownEvent) && Unsolicited != null) Unsolicited(ev);
            }
            catch
            {
                // A faulty consumer must not kill the reader.
            }
        }

        private void OnConnectionEnded(IEngineConnection conn)
        {
            List<KeyValuePair<int, EngineEventHandler>> pending;
            bool wasCurrent;
            lock (_gate)
            {
                wasCurrent = ReferenceEquals(_conn, conn);
                pending = new List<KeyValuePair<int, EngineEventHandler>>();
                if (wasCurrent)
                {
                    _conn = null;
                    pending = _handlers.ToList();
                    _handlers.Clear();
                }
            }
            if (!wasCurrent) return;
            string tail = null;
            try { tail = conn.DiagnosticTail; } catch { }
            try { conn.Dispose(); } catch { }
            if (_disposed) return;
            string message = "The search engine stopped unexpectedly." + (string.IsNullOrEmpty(tail) ? "" : " (" + tail + ")");
            FailPending(pending, message);
            Action<string> crashed = Crashed;
            if (crashed != null) { try { crashed(message); } catch { } }
        }

        private static void FailPending(List<KeyValuePair<int, EngineEventHandler>> pending, string message)
        {
            foreach (var kv in pending)
            {
                try { kv.Value(new ErrorEvent { Id = kv.Key, Kind = "engine", Message = message }); }
                catch { }
            }
        }
    }
}
