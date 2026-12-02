using Sift.App.Protocol;

namespace Sift.App.Engine;

/// <summary>One running engine: a line-oriented stream pair. The seam tests replace with a fake.</summary>
public interface IEngineConnection : IDisposable
{
    /// <summary>Requests go here, one JSON object per line.</summary>
    TextWriter Input { get; }
    /// <summary>Events come from here, one JSON object per line. ReadLineAsync returns null at EOF.</summary>
    TextReader Output { get; }
    /// <summary>Stops the engine process (or closes the fake). Safe to call repeatedly.</summary>
    void Kill();
}

/// <summary>Starts (or restarts) the engine.</summary>
public interface IEngineLauncher
{
    IEngineConnection Launch();
}

public delegate void EngineEventHandler(EngineEvent ev);

/// <summary>
/// Talks to <c>sift-engine serve</c>: writes requests, reads event lines on a background task and
/// dispatches them to the handler registered for the request id. The handler runs on the reader
/// thread and is removed once a terminal event (done / error / ok / status / index_ready) arrives.
/// Events for ids nobody waits for (id null, or a finished request such as a background index
/// rebuild) go to <see cref="Unsolicited"/>. If the engine dies, every pending request receives a
/// synthetic <see cref="ErrorEvent"/> of kind "engine"; the next request starts a fresh process
/// and <see cref="Restarted"/> is raised so the owner can re-send configure / open_folder.
/// </summary>
public sealed class EngineClient : IDisposable
{
    private readonly IEngineLauncher _launcher;
    private readonly object _gate = new();
    private readonly Dictionary<int, EngineEventHandler> _handlers = new();
    private IEngineConnection? _conn;
    private int _nextId;
    private int _launchCount;
    private bool _disposed;

    public EngineClient(IEngineLauncher launcher) => _launcher = launcher;

    /// <summary>Raised on the reader thread for events no request is waiting for.</summary>
    public event Action<EngineEvent>? Unsolicited;
    /// <summary>Raised (thread pool) after the engine died and a new process was started for a request.</summary>
    public event Action? Restarted;
    /// <summary>Raised (reader thread) when the engine process ended without being asked to.</summary>
    public event Action<string>? Crashed;

    public int LaunchCount => _launchCount;
    public bool IsRunning { get { lock (_gate) return _conn is not null; } }

    public int NextId() => Interlocked.Increment(ref _nextId);

    /// <summary>Sends a command built from a fresh id; <paramref name="handler"/> receives its events.</summary>
    public int Send(Func<int, EngineCommand> build, EngineEventHandler? handler = null)
    {
        bool restarted = false;
        int id;
        string line;
        while (true)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                id = NextId();
                var cmd = build(id);
                line = ProtocolJson.Serialize(cmd);
                if (_conn is null)
                {
                    StartLocked();
                    restarted = _launchCount > 1;
                }
                if (handler is not null) _handlers[id] = handler;
                try
                {
                    _conn!.Input.WriteLine(line);
                    _conn.Input.Flush();
                    break;
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
                {
                    // Broken pipe: the engine is gone. Fail what is pending and retry once on a new process.
                    var dead = _conn;
                    _conn = null;
                    _handlers.Remove(id);
                    try { dead!.Kill(); dead.Dispose(); } catch { /* already gone */ }
                    if (!restarted)
                    {
                        continue;
                    }
                    throw;
                }
            }
        }
        if (restarted) ThreadPool.QueueUserWorkItem(_ => Restarted?.Invoke());
        return id;
    }

    public int Send(EngineCommand cmd, EngineEventHandler? handler = null) => Send(id => cmd with { Id = id }, handler);

    /// <summary>Convenience: send and await the single terminal event of the request.</summary>
    public Task<EngineEvent> RequestAsync(Func<int, EngineCommand> build, EngineEventHandler? progress = null)
    {
        var tcs = new TaskCompletionSource<EngineEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        Send(build, ev =>
        {
            progress?.Invoke(ev);
            if (ev.IsTerminal) tcs.TrySetResult(ev);
        });
        return tcs.Task;
    }

    /// <summary>Ask the engine to cancel request <paramref name="target"/> and forget its handler.</summary>
    public void Cancel(int target)
    {
        lock (_gate)
        {
            if (_conn is null) { _handlers.Remove(target); return; }
        }
        try { Send(id => new CancelCommand { Id = id, Target = target }); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    /// <summary>Drop the handler of a request without telling the engine (e.g. superseded by a new search).</summary>
    public void Forget(int id)
    {
        lock (_gate) _handlers.Remove(id);
    }

    /// <summary>Politely stop the engine (shutdown command), then kill it if it lingers.</summary>
    public void Shutdown(TimeSpan? grace = null)
    {
        IEngineConnection? conn;
        lock (_gate)
        {
            conn = _conn;
            _disposed = true;
            _conn = null;
            _handlers.Clear();
        }
        if (conn is null) return;
        try
        {
            conn.Input.WriteLine(ProtocolJson.Serialize(new ShutdownCommand { Id = NextId() }));
            conn.Input.Flush();
        }
        catch { /* already dead */ }
        if (grace is { } g && g > TimeSpan.Zero) Thread.Sleep(g);
        try { conn.Kill(); } catch { }
        conn.Dispose();
    }

    public void Dispose() => Shutdown(TimeSpan.FromMilliseconds(50));

    // ------------------------------------------------------------------ reader

    private void StartLocked()
    {
        var conn = _launcher.Launch();
        _conn = conn;
        _launchCount++;
        var reader = conn.Output;
        _ = Task.Factory.StartNew(() => ReadLoop(conn, reader), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private async Task ReadLoop(IEngineConnection conn, TextReader reader)
    {
        try
        {
            while (true)
            {
                string? line = await reader.ReadLineAsync().ConfigureAwait(false);
                if (line is null) break;
                var ev = ProtocolJson.ParseEvent(line);
                if (ev is null) continue;
                Dispatch(ev);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // treated like EOF
        }
        OnConnectionEnded(conn);
    }

    private void Dispatch(EngineEvent ev)
    {
        EngineEventHandler? handler = null;
        if (ev.Id is int id)
        {
            lock (_gate)
            {
                if (_handlers.TryGetValue(id, out handler) && ev.IsTerminal) _handlers.Remove(id);
            }
        }
        try
        {
            if (handler is not null) handler(ev);
            else if (ev is not UnknownEvent) Unsolicited?.Invoke(ev);
        }
        catch
        {
            // A faulty consumer must not kill the reader.
        }
    }

    private void OnConnectionEnded(IEngineConnection conn)
    {
        List<(int id, EngineEventHandler h)> pending;
        bool wasCurrent;
        lock (_gate)
        {
            wasCurrent = ReferenceEquals(_conn, conn);
            if (wasCurrent) _conn = null;
            pending = wasCurrent ? _handlers.Select(kv => (kv.Key, kv.Value)).ToList() : new();
            if (wasCurrent) _handlers.Clear();
        }
        if (!wasCurrent) return;
        try { conn.Dispose(); } catch { }
        if (_disposed) return;
        foreach (var (id, h) in pending)
        {
            try { h(new ErrorEvent { Id = id, Kind = "engine", Message = "The search engine stopped unexpectedly." }); }
            catch { }
        }
        Crashed?.Invoke("The search engine stopped unexpectedly.");
    }
}
