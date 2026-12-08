using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;

namespace Sift.VisualStudio.Core
{
    /// <summary>Immutable snapshot of Tools > Options > Sift.</summary>
    public sealed class EngineSettings
    {
        public string EnginePath = "";
        public bool UseIndex = true;
        public string Include = "";
        /// <summary>true = send no "skip" field (engine's built-in list). false = send <see cref="Skip"/> as is ("" skips nothing).</summary>
        public bool UseDefaultSkip = true;
        public string Skip = "";
        public int MaxFiles = 2000;

        /// <summary>The "skip" value to send for the tool window's Skip box text: null = built-in list.</summary>
        public string EffectiveSkip(string boxText)
        {
            string t = (boxText ?? "").Trim();
            if (t.Length > 0) return t;
            return UseDefaultSkip ? null : (Skip ?? "").Trim();
        }
    }

    public sealed class IndexStatus
    {
        public enum StateKind { Unknown, Disabled, Building, Ready, Error }
        public StateKind State;
        public long Done;
        public long Total;
        public long Files;
        public double ElapsedMs;
        public string Message = "";

        public override string ToString()
        {
            switch (State)
            {
                case StateKind.Disabled: return "Index off";
                case StateKind.Building:
                    return Total > 0
                        ? string.Format(CultureInfo.InvariantCulture, "Indexing {0:N0} / {1:N0} files...", Done, Total)
                        : "Indexing...";
                case StateKind.Ready:
                    return Files > 0
                        ? string.Format(CultureInfo.InvariantCulture, "Index ready: {0:N0} files", Files)
                        : "Index ready";
                case StateKind.Error: return "Index: " + Message;
                default: return "";
            }
        }
    }

    public sealed class SearchParams
    {
        public string Root = "";
        public string Query = "";
        public bool MatchCase;
        public bool WholeWord;
        public bool Regex;
        public string Include = "";
        /// <summary>null = engine built-in skip list.</summary>
        public string Skip;
        public int MaxPerFile = 1000;
        public int MaxTotal = 50000;
    }

    /// <summary>Callbacks run on the engine reader thread (or the caller's thread for start failures).</summary>
    public interface ISearchListener
    {
        void OnFiles(List<FileHits> files);
        void OnDone(DoneEvent done);
        void OnError(string kind, string message);
    }

    /// <summary>
    /// The extension's single engine: lazy start, configure on every (re)start, open_folder to warm
    /// the index, one active search with stale-id filtering, index progress as a status stream.
    /// No Visual Studio dependencies.
    /// </summary>
    public sealed class EngineService : IDisposable
    {
        private readonly Func<EngineSettings> _settings;
        private readonly EngineClient _client;
        private readonly object _gate = new object();

        private int _searchId;
        private int _openId;
        private string _openRoot;
        private string _openInclude = "";
        private string _openSkip;
        private IndexStatus _status = new IndexStatus();
        private bool _disposed;

        public EngineService(Func<EngineSettings> settings, string packageDir, IEngineLauncher launcher = null)
        {
            _settings = settings;
            if (launcher == null)
                launcher = new ProcessEngineLauncher(() => EngineLocator.Resolve(_settings().EnginePath, packageDir));
            _client = new EngineClient(launcher, BuildInitCommands);
            _client.Unsolicited += OnUnsolicited;
            _client.Restarted += OnRestarted;
            _client.Crashed += OnCrashed;
        }

        /// <summary>Raised (any thread) when the index status changes.</summary>
        public event Action<IndexStatus> IndexChanged;

        public IndexStatus Status { get { lock (_gate) return _status; } }
        public int LaunchCount { get { return _client.LaunchCount; } }
        public bool IsRunning { get { return _client.IsRunning; } }

        private IList<EngineCommand> BuildInitCommands()
        {
            return new EngineCommand[] { new ConfigureCommand { CacheEnabled = _settings().UseIndex, Preload = true, Persist = true } };
        }

        // ------------------------------------------------------------------ index

        /// <summary>Starts (or restarts) the engine if needed and builds / refreshes the index of <paramref name="root"/> in the background.</summary>
        public void OpenFolder(string root, string include = "", string skip = null)
        {
            if (string.IsNullOrWhiteSpace(root)) return;
            lock (_gate)
            {
                _openRoot = root;
                _openInclude = include ?? "";
                _openSkip = skip;
            }
            if (!_settings().UseIndex)
            {
                Publish(new IndexStatus { State = IndexStatus.StateKind.Disabled });
                return;
            }
            Task.Run(() => SendOpenFolder());
        }

        private void SendOpenFolder()
        {
            string root, include, skip;
            lock (_gate)
            {
                if (_disposed) return;
                root = _openRoot; include = _openInclude; skip = _openSkip;
            }
            if (root == null) return;
            try
            {
                Publish(new IndexStatus { State = IndexStatus.StateKind.Building });
                _client.Send(id =>
                {
                    lock (_gate) _openId = id;
                    return new OpenFolderCommand { Root = root, Include = include, Skip = skip };
                }, OnOpenEvent);
            }
            catch (Exception e)
            {
                Publish(new IndexStatus { State = IndexStatus.StateKind.Error, Message = e.Message });
            }
        }

        private void OnOpenEvent(EngineEvent ev)
        {
            lock (_gate) { if (ev.Id != _openId) return; }
            HandleIndexEvent(ev, true);
        }

        private void HandleIndexEvent(EngineEvent ev, bool fromOpen)
        {
            var p = ev as IndexProgressEvent;
            if (p != null)
            {
                Publish(new IndexStatus { State = IndexStatus.StateKind.Building, Done = p.FilesDone, Total = p.FilesTotal });
                return;
            }
            var r = ev as IndexReadyEvent;
            if (r != null)
            {
                Publish(new IndexStatus { State = IndexStatus.StateKind.Ready, Files = r.Files, ElapsedMs = r.ElapsedMs });
                return;
            }
            var e = ev as ErrorEvent;
            if (e != null && fromOpen)
            {
                Publish(new IndexStatus { State = IndexStatus.StateKind.Error, Message = e.Message });
                return;
            }
            if (ev is OkEvent && fromOpen)
            {
                // "ok" = update skipped (another update running) or cache disabled.
                if (!_settings().UseIndex) Publish(new IndexStatus { State = IndexStatus.StateKind.Disabled });
                else if (Status.State == IndexStatus.StateKind.Building) Publish(new IndexStatus { State = IndexStatus.StateKind.Ready });
            }
        }

        private void OnUnsolicited(EngineEvent ev)
        {
            // Background updates after a search (id null) and events of finished or forgotten requests.
            if (ev is IndexProgressEvent || ev is IndexReadyEvent) HandleIndexEvent(ev, false);
        }

        private void OnRestarted()
        {
            // New process: configure was already written by the client. Re-warm the index.
            if (_settings().UseIndex) Task.Run(() => SendOpenFolder());
        }

        private void OnCrashed(string message)
        {
            Publish(new IndexStatus { State = IndexStatus.StateKind.Error, Message = message });
        }

        private void Publish(IndexStatus s)
        {
            lock (_gate) _status = s;
            Action<IndexStatus> h = IndexChanged;
            if (h != null) { try { h(s); } catch { } }
        }

        /// <summary>Call after Tools > Options changed: re-sends configure and re-opens the folder if needed.</summary>
        public void ApplySettings()
        {
            EngineSettings s = _settings();
            if (_client.IsRunning)
            {
                try { _client.Send(new ConfigureCommand { CacheEnabled = s.UseIndex, Preload = true, Persist = true }); }
                catch { }
            }
            if (!s.UseIndex) Publish(new IndexStatus { State = IndexStatus.StateKind.Disabled });
            else
            {
                string root; lock (_gate) root = _openRoot;
                if (root != null) Task.Run(() => SendOpenFolder());
            }
        }

        // ------------------------------------------------------------------ search

        /// <summary>
        /// Starts a search. The engine cancels the previous one itself; events of the old id are ignored.
        /// Returns the request id, or 0 if the engine could not be started (the listener got OnError).
        /// </summary>
        public int StartSearch(SearchParams p, ISearchListener listener)
        {
            int previous;
            lock (_gate) previous = _searchId;
            try
            {
                int id = _client.Send(rid =>
                {
                    lock (_gate) _searchId = rid;
                    return new SearchCommand
                    {
                        Root = p.Root, Query = p.Query, Case = p.MatchCase, Word = p.WholeWord, Regex = p.Regex,
                        Include = p.Include ?? "", Skip = p.Skip, MaxPerFile = p.MaxPerFile, MaxTotal = p.MaxTotal,
                    };
                }, ev => OnSearchEvent(ev, listener));
                if (previous != 0) _client.Forget(previous);
                lock (_gate) { _openRoot = p.Root; _openInclude = p.Include ?? ""; _openSkip = p.Skip; }
                return id;
            }
            catch (Exception e)
            {
                lock (_gate) _searchId = 0;
                listener.OnError("engine", e.Message);
                return 0;
            }
        }

        private void OnSearchEvent(EngineEvent ev, ISearchListener listener)
        {
            lock (_gate) { if (ev.Id != _searchId) return; } // stale: an older search that was superseded
            var files = ev as FilesEvent;
            if (files != null) { listener.OnFiles(files.Files); return; }
            var done = ev as DoneEvent;
            if (done != null) { listener.OnDone(done); return; }
            var err = ev as ErrorEvent;
            if (err != null) listener.OnError(err.Kind, err.Message);
        }

        /// <summary>Stops the running search; its "done" (cancelled: true) still reaches the listener.</summary>
        public void CancelSearch()
        {
            int id;
            lock (_gate) id = _searchId;
            if (id != 0) _client.Cancel(id);
        }

        // ------------------------------------------------------------------ lifetime

        public void Shutdown()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
            }
            _client.Shutdown(TimeSpan.FromMilliseconds(100));
        }

        public void Dispose() { Shutdown(); }
    }
}
