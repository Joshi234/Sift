using System.Collections.Concurrent;
using Sift.App.Engine;
using Sift.App.Protocol;
using Sift.App.Tests.Support;
using Xunit;

namespace Sift.App.Tests;

public class EngineClientTests
{
    private static bool WaitFor(Func<bool> cond, int ms = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms) { if (cond()) return true; Thread.Sleep(1); }
        return cond();
    }

    [Fact]
    public void Engine_is_started_lazily_on_first_request()
    {
        var l = new FakeLauncher();
        using var c = new EngineClient(l);
        Assert.Equal(0, l.Count);
        c.Send(new StatusCommand());
        Assert.Equal(1, l.Count);
        Assert.True(c.IsRunning);
    }

    [Fact]
    public void Ids_are_unique_and_increasing_and_written_into_the_request()
    {
        var l = new FakeLauncher();
        using var c = new EngineClient(l);
        int a = c.Send(new StatusCommand());
        int b = c.Send(new StatusCommand());
        Assert.True(b > a);
        var docs = l.Current.RequestDocs();
        Assert.Equal(a, docs[0].GetProperty("id").GetInt32());
        Assert.Equal(b, docs[1].GetProperty("id").GetInt32());
    }

    [Fact]
    public void Events_are_routed_by_request_id()
    {
        var l = new FakeLauncher();
        using var c = new EngineClient(l);
        var got1 = new ConcurrentQueue<EngineEvent>();
        var got2 = new ConcurrentQueue<EngineEvent>();
        int id1 = c.Send(new SearchCommand { Query = "a" }, got1.Enqueue);
        int id2 = c.Send(new SearchCommand { Query = "b" }, got2.Enqueue);
        l.Current.Emit(Lines.One(id2, "x.cs", 1, "bbb", 0, 3));
        l.Current.Emit(Lines.One(id1, "y.cs", 2, "aaa", 0, 3));
        l.Current.Emit(Lines.Done(id1, 1, 1, 1));
        l.Current.Emit(Lines.Done(id2, 1, 1, 1));
        Assert.True(WaitFor(() => got1.Count == 2 && got2.Count == 2));
        Assert.Equal("y.cs", Assert.IsType<FilesEvent>(got1.First()).Files[0].Path);
        Assert.Equal("x.cs", Assert.IsType<FilesEvent>(got2.First()).Files[0].Path);
        Assert.IsType<DoneEvent>(got1.Last());
    }

    [Fact]
    public void Terminal_event_unregisters_the_handler_and_late_events_become_unsolicited()
    {
        var l = new FakeLauncher();
        using var c = new EngineClient(l);
        var got = new ConcurrentQueue<EngineEvent>();
        var unsolicited = new ConcurrentQueue<EngineEvent>();
        c.Unsolicited += unsolicited.Enqueue;
        int id = c.Send(new OpenFolderCommand { Root = "r" }, got.Enqueue);
        l.Current.Emit(Lines.Progress(id, "r", 1, 2));
        l.Current.Emit(Lines.Ready(id, "r"));
        l.Current.Emit(Lines.Progress(id, "r", 5, 6));   // background rebuild after ready
        Assert.True(WaitFor(() => unsolicited.Count == 1));
        Assert.Equal(2, got.Count);
        Assert.IsType<IndexReadyEvent>(got.Last());
    }

    [Fact]
    public void Events_with_null_id_are_unsolicited()
    {
        var l = new FakeLauncher();
        using var c = new EngineClient(l);
        var unsolicited = new ConcurrentQueue<EngineEvent>();
        c.Unsolicited += unsolicited.Enqueue;
        c.Send(new StatusCommand());
        l.Current.Emit("{\"id\":null,\"ev\":\"index_ready\",\"root\":\"r\",\"files\":1,\"raw_bytes\":1,\"disk_bytes\":1,\"tokens\":1,\"chunks\":1,\"elapsed_ms\":1}");
        Assert.True(WaitFor(() => unsolicited.Count == 1));
        Assert.IsType<IndexReadyEvent>(unsolicited.First());
    }

    [Fact]
    public void Unknown_events_and_garbage_lines_are_ignored()
    {
        var l = new FakeLauncher();
        using var c = new EngineClient(l);
        var unsolicited = new ConcurrentQueue<EngineEvent>();
        var got = new ConcurrentQueue<EngineEvent>();
        c.Unsolicited += unsolicited.Enqueue;
        int id = c.Send(new StatusCommand(), got.Enqueue);
        l.Current.Emit("garbage");
        l.Current.Emit("{\"id\":null,\"ev\":\"telemetry\"}");
        l.Current.Emit("{\"id\":" + id + ",\"ev\":\"status\",\"indexed\":true}");
        Assert.True(WaitFor(() => got.Count == 1));
        Assert.Empty(unsolicited);
    }

    [Fact]
    public async Task RequestAsync_completes_on_the_terminal_event()
    {
        var l = new FakeLauncher();
        l.OnLaunch = conn => conn.RequestReceived += line =>
        {
            if (line.Contains("\"status\""))
            {
                var id = System.Text.Json.JsonDocument.Parse(line).RootElement.GetProperty("id").GetInt32();
                conn.Emit("{\"id\":" + id + ",\"ev\":\"status\",\"indexed\":true,\"files\":7,\"memory_bytes\":1024}");
            }
        };
        using var c = new EngineClient(l);
        var ev = await c.RequestAsync(id => new StatusCommand { Id = id }).WaitAsync(TimeSpan.FromSeconds(5));
        var s = Assert.IsType<StatusEvent>(ev);
        Assert.Equal(7, s.Files);
    }

    [Fact]
    public void Batches_of_many_events_arrive_complete_and_in_order()
    {
        var l = new FakeLauncher();
        using var c = new EngineClient(l);
        var got = new ConcurrentQueue<EngineEvent>();
        int id = c.Send(new SearchCommand { Query = "q" }, got.Enqueue);
        for (int i = 0; i < 2000; i++) l.Current.Emit(Lines.One(id, $"f{i}.cs", i + 1, "text", 0, 4));
        l.Current.Emit(Lines.Done(id, 2000, 2000, 2000));
        Assert.True(WaitFor(() => got.Count == 2001));
        var paths = got.OfType<FilesEvent>().Select(f => f.Files[0].Path).ToList();
        Assert.Equal(Enumerable.Range(0, 2000).Select(i => $"f{i}.cs"), paths);
    }

    [Fact]
    public void Cancel_sends_a_cancel_request_with_the_target_id()
    {
        var l = new FakeLauncher();
        using var c = new EngineClient(l);
        int id = c.Send(new SearchCommand { Query = "q" }, _ => { });
        c.Cancel(id);
        var cancel = Assert.Single(l.Current.Commands("cancel"));
        Assert.Equal(id, cancel.GetProperty("target").GetInt32());
    }

    [Fact]
    public void Cancelled_search_still_delivers_its_done_event()
    {
        var l = new FakeLauncher();
        using var c = new EngineClient(l);
        var got = new ConcurrentQueue<EngineEvent>();
        int id = c.Send(new SearchCommand { Query = "q" }, got.Enqueue);
        c.Cancel(id);
        l.Current.Emit(Lines.Done(id, 0, 0, 0, cancelled: true));
        Assert.True(WaitFor(() => got.Count == 1));
        Assert.True(Assert.IsType<DoneEvent>(got.First()).Cancelled);
    }

    [Fact]
    public void Forget_stops_delivery_of_a_superseded_search()
    {
        var l = new FakeLauncher();
        using var c = new EngineClient(l);
        var old = new ConcurrentQueue<EngineEvent>();
        var fresh = new ConcurrentQueue<EngineEvent>();
        int a = c.Send(new SearchCommand { Query = "a" }, old.Enqueue);
        c.Forget(a);
        int b = c.Send(new SearchCommand { Query = "b" }, fresh.Enqueue);
        l.Current.Emit(Lines.One(a, "old.cs", 1, "a", 0, 1));
        l.Current.Emit(Lines.One(b, "new.cs", 1, "b", 0, 1));
        Assert.True(WaitFor(() => fresh.Count == 1));
        Assert.Empty(old);
    }

    [Fact]
    public void Engine_crash_fails_pending_requests_with_an_engine_error()
    {
        var l = new FakeLauncher();
        using var c = new EngineClient(l);
        var got = new ConcurrentQueue<EngineEvent>();
        string? crashed = null;
        c.Crashed += m => crashed = m;
        int id = c.Send(new SearchCommand { Query = "q" }, got.Enqueue);
        l.Current.Crash();
        Assert.True(WaitFor(() => got.Count == 1));
        var err = Assert.IsType<ErrorEvent>(got.First());
        Assert.Equal("engine", err.Kind);
        Assert.Equal(id, err.Id);
        Assert.True(WaitFor(() => crashed is not null));
        Assert.False(c.IsRunning);
    }

    [Fact]
    public void Next_request_after_a_crash_starts_a_new_engine_and_raises_Restarted()
    {
        var l = new FakeLauncher();
        using var c = new EngineClient(l);
        int restarted = 0;
        c.Restarted += () => Interlocked.Increment(ref restarted);
        c.Send(new StatusCommand());
        l.Current.Crash();
        Assert.True(WaitFor(() => !c.IsRunning));
        c.Send(new StatusCommand());
        Assert.Equal(2, l.Count);
        Assert.True(WaitFor(() => restarted == 1));
        Assert.Equal(2, c.LaunchCount);
    }

    [Fact]
    public void First_launch_does_not_raise_Restarted()
    {
        var l = new FakeLauncher();
        using var c = new EngineClient(l);
        int restarted = 0;
        c.Restarted += () => restarted++;
        c.Send(new StatusCommand());
        Thread.Sleep(50);
        Assert.Equal(0, restarted);
    }

    [Fact]
    public void Broken_pipe_on_write_restarts_the_engine_and_still_sends()
    {
        var l = new FakeLauncher();
        using var c = new EngineClient(l);
        c.Send(new StatusCommand());
        l.Current.BreakWrites = true;
        c.Send(new StatusCommand());
        Assert.Equal(2, l.Count);
        Assert.Single(l.Current.Commands("status"));
    }

    [Fact]
    public void Missing_engine_binary_surfaces_as_EngineNotFoundException()
    {
        var l = new FakeLauncher { Fail = true };
        using var c = new EngineClient(l);
        Assert.Throws<EngineNotFoundException>(() => c.Send(new StatusCommand()));
        Assert.False(c.IsRunning);
    }

    [Fact]
    public void Shutdown_sends_the_shutdown_command_and_kills_the_process()
    {
        var l = new FakeLauncher();
        var c = new EngineClient(l);
        c.Send(new StatusCommand());
        var conn = l.Current;
        c.Shutdown();
        Assert.Single(conn.Commands("shutdown"));
        Assert.True(conn.Killed);
        Assert.Throws<ObjectDisposedException>(() => c.Send(new StatusCommand()));
    }

    [Fact]
    public void Shutdown_without_a_running_engine_is_harmless()
    {
        var c = new EngineClient(new FakeLauncher());
        c.Shutdown();
    }

    [Fact]
    public void A_throwing_handler_does_not_kill_the_reader()
    {
        var l = new FakeLauncher();
        using var c = new EngineClient(l);
        var got = new ConcurrentQueue<EngineEvent>();
        int a = c.Send(new SearchCommand(), _ => throw new InvalidOperationException("boom"));
        int b = c.Send(new SearchCommand(), got.Enqueue);
        l.Current.Emit(Lines.Done(a, 0, 0, 0));
        l.Current.Emit(Lines.Done(b, 0, 0, 0));
        Assert.True(WaitFor(() => got.Count == 1));
    }

    [Fact]
    public void Process_launcher_resolution_prefers_configured_then_exe_dir_then_repo_then_path()
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string exe = EnginePathResolver.ExeName;
        string app = Path.Combine(Path.GetTempPath(), "x", "app", "src", "Sift.App", "bin", "Release", "net8.0");
        string repo = Path.Combine(Path.GetTempPath(), "x");
        string Resolve(string? cfg) => EnginePathResolver.Resolve(cfg, app, Path.Combine(Path.GetTempPath(), "pathdir"), files.Contains)!;

        Assert.Null(EnginePathResolver.Resolve(null, app, "", files.Contains));
        string onPath = Path.Combine(Path.GetTempPath(), "pathdir", exe);
        files.Add(onPath);
        Assert.Equal(onPath, Resolve(null));
        string rel = Path.Combine(repo, "rust", "target", "release", exe);
        files.Add(rel);
        Assert.Equal(rel, Resolve(null));
        string beside = Path.Combine(app, exe);
        files.Add(beside);
        Assert.Equal(beside, Resolve(null));
        string cfg = Path.Combine(Path.GetTempPath(), "custom", exe);
        files.Add(cfg);
        Assert.Equal(cfg, Resolve(cfg));
        Assert.Equal(beside, Resolve(Path.Combine(Path.GetTempPath(), "nonexistent", exe)));
    }
}
