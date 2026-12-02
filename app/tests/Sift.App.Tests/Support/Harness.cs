using System.Text.Json;
using Sift.App.Engine;
using Sift.App.Models;
using Sift.App.Services;
using Sift.App.ViewModels;

namespace Sift.App.Tests.Support;

/// <summary>A MainViewModel wired to fakes (no engine process, no UI thread).</summary>
public sealed class Harness : IDisposable
{
    public FakeLauncher Launcher { get; } = new();
    public EngineClient Engine { get; }
    public TestScheduler Ui { get; } = new();
    public RecordingShell Shell { get; } = new();
    public FakeClipboard Clipboard { get; } = new();
    public FakePlatform Platform { get; } = new();
    public Dictionary<string, string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Dirs { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string TempDir { get; }
    public SettingsStore Store { get; }
    public MainViewModel Vm { get; }

    public Harness(bool useStore = false)
    {
        TempDir = Path.Combine(Path.GetTempPath(), "sift-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(TempDir);
        Store = new SettingsStore(Path.Combine(TempDir, "settings.json"));
        Engine = new EngineClient(Launcher);
        Dirs.Add(TestPaths.P(@"C:\proj"));
        Dirs.Add(TestPaths.P(@"C:\proj2"));
        Vm = new MainViewModel(Engine, Ui, Shell, Clipboard, Platform, useStore ? Store : null,
            readFile: p => Files.TryGetValue(p, out var t) ? new PreviewText(t, "") : new PreviewText(null, "Can't open file:\nmissing"),
            dirExists: p => Dirs.Contains(p.TrimEnd('\\')) || Dirs.Contains(p));
    }

    public IEnumerable<JsonElement> Requests(string cmd)
    {
        if (Launcher.Count == 0) return Enumerable.Empty<JsonElement>();
        return Launcher.Connections.ToList().SelectMany(c => c.Commands(cmd)).ToList();
    }

    public void Pump() => Ui.RunPending();
    public bool PumpUntil(Func<bool> c, int ms = 5000) => Ui.PumpUntil(c, ms);

    /// <summary>Wait until the engine has received the count-th request with this cmd.</summary>
    public JsonElement WaitRequest(string cmd, int count = 1, int ms = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            var found = Requests(cmd).ToList();
            if (found.Count >= count) return found[count - 1];
            Ui.RunPending();
            Thread.Sleep(1);
        }
        throw new TimeoutException("no " + cmd + " request");
    }

    public void Dispose()
    {
        Vm.Dispose();
        Engine.Dispose();
        try { Directory.Delete(TempDir, true); } catch { }
    }
}
