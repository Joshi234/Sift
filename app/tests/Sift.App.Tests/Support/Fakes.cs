using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Sift.App.Engine;
using Sift.App.Models;
using Sift.App.Protocol;
using Sift.App.Services;

namespace Sift.App.Tests.Support;

/// <summary>In-memory stand-in for a running sift-engine: records request lines, lets tests emit event lines.</summary>
public sealed class FakeConnection : IEngineConnection
{
    private readonly Channel<string> _out = Channel.CreateUnbounded<string>();
    private readonly List<string> _requests = new();
    private readonly object _lock = new();
    public event Action<string>? RequestReceived;
    public bool Killed { get; private set; }
    public bool BreakWrites { get; set; }

    public FakeConnection()
    {
        Input = new RecordingWriter(this);
        Output = new FakeReader(_out.Reader);
    }

    public TextWriter Input { get; }
    public TextReader Output { get; }

    public IReadOnlyList<string> Requests { get { lock (_lock) return _requests.ToList(); } }

    public IReadOnlyList<JsonElement> RequestDocs() =>
        Requests.Select(r => JsonDocument.Parse(r).RootElement.Clone()).ToList();

    public IEnumerable<JsonElement> Commands(string cmd) =>
        RequestDocs().Where(d => d.GetProperty("cmd").GetString() == cmd);

    public void Emit(string line) => _out.Writer.TryWrite(line);
    public void EmitMany(IEnumerable<string> lines) { foreach (var l in lines) Emit(l); }
    /// <summary>Simulate the process dying.</summary>
    public void Crash() => _out.Writer.TryComplete();
    public void Kill() { Killed = true; _out.Writer.TryComplete(); }
    public void Dispose() => Kill();

    private void Record(string line)
    {
        if (BreakWrites) throw new IOException("broken pipe");
        lock (_lock) _requests.Add(line);
        RequestReceived?.Invoke(line);
    }

    private sealed class RecordingWriter : TextWriter
    {
        private readonly FakeConnection _c;
        public RecordingWriter(FakeConnection c) => _c = c;
        public override Encoding Encoding => Encoding.UTF8;
        public override void Write(char value) { }
        public override void WriteLine(string? value) => _c.Record(value ?? "");
        public override void Flush() { }
    }

    private sealed class FakeReader : TextReader
    {
        private readonly ChannelReader<string> _r;
        public FakeReader(ChannelReader<string> r) => _r = r;
        public override async Task<string?> ReadLineAsync()
        {
            try { return await _r.ReadAsync().ConfigureAwait(false); }
            catch (ChannelClosedException) { return null; }
        }
        public override string? ReadLine() => ReadLineAsync().GetAwaiter().GetResult();
    }
}

public sealed class FakeLauncher : IEngineLauncher
{
    private readonly object _lock = new();
    public List<FakeConnection> Connections { get; } = new();
    public Action<FakeConnection>? OnLaunch { get; set; }
    public bool Fail { get; set; }

    public IEngineConnection Launch()
    {
        if (Fail) throw new EngineNotFoundException();
        var c = new FakeConnection();
        lock (_lock) Connections.Add(c);
        OnLaunch?.Invoke(c);
        return c;
    }

    public FakeConnection Current { get { lock (_lock) return Connections[^1]; } }
    public int Count { get { lock (_lock) return Connections.Count; } }
}

/// <summary>UI scheduler pumped by the test thread; delays are recorded but ignored.</summary>
public sealed class TestScheduler : IUiScheduler
{
    private readonly ConcurrentQueue<Action> _queue = new();
    public int PostedCount;
    public List<TimeSpan> Delays { get; } = new();

    public void Post(Action action) { Interlocked.Increment(ref PostedCount); _queue.Enqueue(action); }
    public void PostDelayed(Action action, TimeSpan delay) { lock (Delays) Delays.Add(delay); Post(action); }

    public int RunPending()
    {
        int n = 0;
        while (_queue.TryDequeue(out var a)) { a(); n++; }
        return n;
    }

    public bool PumpUntil(Func<bool> cond, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            RunPending();
            if (cond()) return true;
            Thread.Sleep(1);
        }
        RunPending();
        return cond();
    }
}

public sealed class RecordingShell : IShell
{
    public List<LaunchCommand> Runs { get; } = new();
    public List<string> Opened { get; } = new();
    public List<string> Revealed { get; } = new();
    public List<string> Urls { get; } = new();
    public Exception? Throw { get; set; }
    public void Run(LaunchCommand cmd) { if (Throw is not null) throw Throw; Runs.Add(cmd); }
    public void OpenWithSystem(string path) { if (Throw is not null) throw Throw; Opened.Add(path); }
    public void RevealInFolder(string path) => Revealed.Add(path);
    public void OpenUrl(string url) => Urls.Add(url);
}

public sealed class FakeClipboard : IClipboardService
{
    public List<string> Texts { get; } = new();
    public Task SetTextAsync(string text) { Texts.Add(text); return Task.CompletedTask; }
}

public sealed class FakePlatform : IPlatform
{
    public bool IsWindows { get; set; } = true;
    public bool IsMac { get; set; }
    public Dictionary<string, string> Environment { get; } = new();
    public HashSet<string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> OnPath { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string? Env(string name) => Environment.TryGetValue(name, out var v) ? v : null;
    // Detection builds paths with Path.Combine, which uses '/' when the tests run on Linux/macOS.
    public bool FileExists(string path) => Files.Contains(IsWindows ? path.Replace('/', '\\') : path);
    public string? Which(string name) => OnPath.TryGetValue(name, out var v) ? v : null;
}

/// <summary>Builders for engine event lines.</summary>
public static class Lines
{
    public static string Files(int id, params (string path, int matches, (int line, int col, string text, int[][] spans)[] hits)[] files)
    {
        var sb = new StringBuilder();
        sb.Append("{\"id\":").Append(id).Append(",\"ev\":\"files\",\"files\":[");
        for (int i = 0; i < files.Length; i++)
        {
            if (i > 0) sb.Append(',');
            var f = files[i];
            sb.Append("{\"path\":").Append(JsonSerializer.Serialize(f.path))
              .Append(",\"matches\":").Append(f.matches).Append(",\"truncated\":false,\"hits\":[");
            for (int h = 0; h < f.hits.Length; h++)
            {
                if (h > 0) sb.Append(',');
                var hit = f.hits[h];
                sb.Append("{\"line\":").Append(hit.line).Append(",\"col\":").Append(hit.col)
                  .Append(",\"text\":").Append(JsonSerializer.Serialize(hit.text)).Append(",\"spans\":[")
                  .Append(string.Join(",", hit.spans.Select(s => $"[{s[0]},{s[1]}]"))).Append("]}");
            }
            sb.Append("]}");
        }
        sb.Append("]}");
        return sb.ToString();
    }

    public static string One(int id, string path, int line, string text, int start, int end) =>
        Files(id, (path, 1, new[] { (line, start + 1, text, new[] { new[] { start, end } }) }));

    public static string Done(int id, long files, long matches, long linesSent, double ms = 8.4, string plan = "index", bool cancelled = false) =>
        $"{{\"id\":{id},\"ev\":\"done\",\"files\":{files},\"matches\":{matches},\"lines_sent\":{linesSent},\"elapsed_ms\":{ms.ToString(CultureInfo.InvariantCulture)},\"plan\":\"{plan}\",\"candidates\":57,\"total_chunks\":9120,\"cancelled\":{(cancelled ? "true" : "false")}}}";

    public static string Error(int id, string message, string kind = "query") =>
        $"{{\"id\":{id},\"ev\":\"error\",\"message\":{JsonSerializer.Serialize(message)},\"kind\":\"{kind}\"}}";

    public static string Ready(int id, string root, long files = 5000) =>
        $"{{\"id\":{id},\"ev\":\"index_ready\",\"root\":{JsonSerializer.Serialize(root)},\"files\":{files},\"raw_bytes\":104857600,\"disk_bytes\":20971520,\"tokens\":81234,\"chunks\":9120,\"elapsed_ms\":2100}}";

    public static string Progress(int id, string root, long done, long total) =>
        $"{{\"id\":{id},\"ev\":\"index_progress\",\"root\":{JsonSerializer.Serialize(root)},\"files_done\":{done},\"files_total\":{total}}}";
}
