using System.Diagnostics;
using System.Text;

namespace Sift.App.Engine;

/// <summary>Finds the engine binary: configured path, next to the exe, repo build output (dev), PATH.</summary>
public static class EnginePathResolver
{
    public static string ExeName => OperatingSystem.IsWindows() ? "sift-engine.exe" : "sift-engine";

    public static string? Resolve(string? configured, string? appDirectory = null, string? pathEnv = null,
        Func<string, bool>? fileExists = null)
    {
        fileExists ??= File.Exists;
        appDirectory ??= AppContext.BaseDirectory;
        pathEnv ??= Environment.GetEnvironmentVariable("PATH") ?? "";

        if (!string.IsNullOrWhiteSpace(configured))
        {
            var c = configured.Trim().Trim('"');
            if (fileExists(c)) return c;
        }
        var env = Environment.GetEnvironmentVariable("SIFT_ENGINE");
        if (!string.IsNullOrWhiteSpace(env) && fileExists(env)) return env;

        var beside = Path.Combine(appDirectory, ExeName);
        if (fileExists(beside)) return beside;

        // Dev layout: <repo>/app/src/Sift.App/bin/<cfg>/<tfm>/ -> walk up looking for rust/target/{release,debug}.
        var dir = new DirectoryInfo(appDirectory);
        for (int i = 0; i < 9 && dir is not null; i++, dir = dir.Parent)
        {
            foreach (var profile in new[] { "release", "debug" })
            {
                var p = Path.Combine(dir.FullName, "rust", "target", profile, ExeName);
                if (fileExists(p)) return p;
            }
        }

        foreach (var part in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var p = Path.Combine(part.Trim('"'), ExeName);
                if (fileExists(p)) return p;
            }
            catch (ArgumentException) { }
        }
        return null;
    }
}

public sealed class EngineNotFoundException : Exception
{
    public EngineNotFoundException() : base("sift-engine was not found next to the app, in rust/target/release, or on PATH.") { }
}

/// <summary>Launches <c>sift-engine serve</c> as a child process with redirected UTF-8 stdio.</summary>
public sealed class ProcessEngineLauncher : IEngineLauncher
{
    private readonly Func<string?> _resolve;
    public ProcessEngineLauncher(Func<string?> resolvePath) => _resolve = resolvePath;
    public ProcessEngineLauncher(string? configuredPath) : this(() => EnginePathResolver.Resolve(configuredPath)) { }

    public IEngineConnection Launch()
    {
        var exe = _resolve() ?? throw new EngineNotFoundException();
        var psi = new ProcessStartInfo(exe, "serve")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        var proc = Process.Start(psi) ?? throw new InvalidOperationException("could not start " + exe);
        // stderr carries logs only; drain it so the engine never blocks on a full pipe.
        proc.ErrorDataReceived += (_, _) => { };
        proc.BeginErrorReadLine();
        return new ProcessConnection(proc);
    }

    private sealed class ProcessConnection : IEngineConnection
    {
        private readonly Process _p;
        public ProcessConnection(Process p)
        {
            _p = p;
            var w = p.StandardInput;
            w.AutoFlush = false;
            Input = w;
            Output = p.StandardOutput;
        }
        public TextWriter Input { get; }
        public TextReader Output { get; }
        public void Kill()
        {
            try { if (!_p.HasExited) _p.Kill(entireProcessTree: true); } catch { }
        }
        public void Dispose()
        {
            Kill();
            _p.Dispose();
        }
    }
}
