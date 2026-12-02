using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sift.App.Models;

/// <summary>Cache / engine settings (the settings dialog), mirroring Sift 1's cache settings.</summary>
public sealed record CacheSettings
{
    public const int MemoryMbMin = 64, MemoryMbMax = 65536;
    public const int DiskMbMin = 16, DiskMbMax = 1048576;
    public const int LevelMin = 1, LevelMax = 19;
    public const int PreloadFilesMin = 1000, PreloadFilesMax = 50_000_000;

    public bool Enabled { get; init; } = true;
    public bool Preload { get; init; } = true;
    public bool Persist { get; init; } = true;
    public int MemoryMb { get; init; } = 2048;
    public int DiskMb { get; init; } = 1024;
    public int Level { get; init; } = 3;
    /// <summary>Worker threads; 0 = automatic.</summary>
    public int Workers { get; init; }
    /// <summary>Null = the engine's default cache folder.</summary>
    public string? CacheDir { get; init; }
    /// <summary>Folders with more files than this are not preloaded.</summary>
    public int MaxPreloadFiles { get; init; } = 200_000;

    public static int MaxWorkers => Math.Max(1, Environment.ProcessorCount * 2);
}

/// <summary>Everything persisted between runs (settings.json).</summary>
public sealed record AppSettings
{
    public const string DefaultSkip =
        ".git .hg .svn .vs .vscode .idea node_modules bin obj packages __pycache__ " +
        ".mypy_cache .pytest_cache .tox .venv venv env dist build out target .gradle " +
        ".next .nuxt .cache coverage Library Temp Logs";

    public string Folder { get; init; } = "";
    public string Include { get; init; } = "";
    public string Skip { get; init; } = DefaultSkip;
    public bool MatchCase { get; init; }
    public bool WholeWord { get; init; }
    public bool Regex { get; init; }
    public bool MarkdownRendered { get; init; } = true;
    /// <summary>Label of the chosen editor ("VS Code", "System default", ...).</summary>
    public string Editor { get; init; } = "";
    public double WindowWidth { get; init; } = 1280;
    public double WindowHeight { get; init; } = 780;
    public double? WindowX { get; init; }
    public double? WindowY { get; init; }
    public bool Maximized { get; init; }
    /// <summary>Width share of the results panel (0.1 - 0.9); 0.4 matches the Python 480:720 split.</summary>
    public double SplitRatio { get; init; } = 0.4;
    /// <summary>Optional explicit path of sift-engine.</summary>
    public string? EnginePath { get; init; }
    public CacheSettings Cache { get; init; } = new();
}

/// <summary>Loads and saves settings.json, tolerating corrupt files and messy values.</summary>
public sealed class SettingsStore
{
    public string Path { get; }

    public SettingsStore(string path) => Path = path;

    /// <summary>%APPDATA%\Sift2\settings.json (Windows), ~/Library/Application Support/Sift2 (macOS), $XDG_CONFIG_HOME/Sift2 or ~/.config/Sift2 (Linux).</summary>
    public static string DefaultPath(Func<string, string?>? env = null, string? os = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        os ??= OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";
        string home = env("USERPROFILE") ?? env("HOME") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string dir;
        switch (os)
        {
            case "windows":
                dir = System.IO.Path.Combine(
                    string.IsNullOrEmpty(env("APPDATA")) ? System.IO.Path.Combine(home, "AppData", "Roaming") : env("APPDATA")!,
                    "Sift2");
                break;
            case "macos":
                dir = System.IO.Path.Combine(env("HOME") ?? home, "Library", "Application Support", "Sift2");
                break;
            default:
                var xdg = env("XDG_CONFIG_HOME");
                dir = System.IO.Path.Combine(string.IsNullOrEmpty(xdg) ? System.IO.Path.Combine(env("HOME") ?? home, ".config") : xdg, "Sift2");
                break;
        }
        return System.IO.Path.Combine(dir, "settings.json");
    }

    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(Path)) return new AppSettings();
            var root = JsonNode.Parse(File.ReadAllText(Path), documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            }) as JsonObject;
            return root is null ? new AppSettings() : FromJson(root);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new AppSettings();
        }
    }

    public bool Save(AppSettings s)
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = Path + ".tmp";
            File.WriteAllText(tmp, ToJson(s).ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, Path, overwrite: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ conversion

    public static JsonObject ToJson(AppSettings s)
    {
        var c = Normalize(s.Cache);
        return new JsonObject
        {
            ["folder"] = s.Folder,
            ["include"] = s.Include,
            ["skip"] = s.Skip,
            ["case"] = s.MatchCase,
            ["word"] = s.WholeWord,
            ["regex"] = s.Regex,
            ["md_rendered"] = s.MarkdownRendered,
            ["editor"] = s.Editor,
            ["window"] = new JsonObject
            {
                ["width"] = s.WindowWidth, ["height"] = s.WindowHeight,
                ["x"] = s.WindowX, ["y"] = s.WindowY, ["maximized"] = s.Maximized,
            },
            ["split_ratio"] = s.SplitRatio,
            ["engine_path"] = s.EnginePath,
            ["cache"] = new JsonObject
            {
                ["enabled"] = c.Enabled, ["preload"] = c.Preload, ["persist"] = c.Persist,
                ["memory_mb"] = c.MemoryMb, ["disk_mb"] = c.DiskMb, ["level"] = c.Level,
                ["workers"] = c.Workers, ["cache_dir"] = c.CacheDir,
                ["max_preload_files"] = c.MaxPreloadFiles,
            },
        };
    }

    public static AppSettings FromJson(JsonObject o)
    {
        var win = o["window"] as JsonObject;
        var d = new AppSettings();
        return new AppSettings
        {
            Folder = AsString(o["folder"], d.Folder),
            Include = AsString(o["include"], d.Include),
            Skip = AsString(o["skip"], d.Skip),
            MatchCase = AsBool(o["case"], d.MatchCase),
            WholeWord = AsBool(o["word"], d.WholeWord),
            Regex = AsBool(o["regex"], d.Regex),
            MarkdownRendered = AsBool(o["md_rendered"], d.MarkdownRendered),
            Editor = AsString(o["editor"], d.Editor),
            WindowWidth = AsDouble(win?["width"], 300, 20000, d.WindowWidth),
            WindowHeight = AsDouble(win?["height"], 200, 20000, d.WindowHeight),
            WindowX = AsNullableDouble(win?["x"]),
            WindowY = AsNullableDouble(win?["y"]),
            Maximized = AsBool(win?["maximized"], false),
            SplitRatio = AsDouble(o["split_ratio"], 0.1, 0.9, d.SplitRatio),
            EnginePath = NullIfBlank(AsString(o["engine_path"], "")),
            Cache = NormalizeFromJson(o["cache"] as JsonObject),
        };
    }

    private static CacheSettings NormalizeFromJson(JsonObject? o)
    {
        var d = new CacheSettings();
        if (o is null) return d;
        return new CacheSettings
        {
            Enabled = AsBool(o["enabled"], d.Enabled),
            Preload = AsBool(o["preload"], d.Preload),
            Persist = AsBool(o["persist"], d.Persist),
            MemoryMb = AsInt(o["memory_mb"], CacheSettings.MemoryMbMin, CacheSettings.MemoryMbMax, d.MemoryMb),
            DiskMb = AsInt(o["disk_mb"], CacheSettings.DiskMbMin, CacheSettings.DiskMbMax, d.DiskMb),
            Level = AsInt(o["level"], CacheSettings.LevelMin, CacheSettings.LevelMax, d.Level),
            Workers = AsInt(o["workers"], 0, CacheSettings.MaxWorkers, 0),
            CacheDir = NullIfBlank(AsString(o["cache_dir"], "")),
            MaxPreloadFiles = AsInt(o["max_preload_files"], CacheSettings.PreloadFilesMin, CacheSettings.PreloadFilesMax, d.MaxPreloadFiles),
        };
    }

    /// <summary>Clamp every value into its valid range (what the dialog and the file loader both guarantee).</summary>
    public static CacheSettings Normalize(CacheSettings c) => c with
    {
        MemoryMb = Math.Clamp(c.MemoryMb, CacheSettings.MemoryMbMin, CacheSettings.MemoryMbMax),
        DiskMb = Math.Clamp(c.DiskMb, CacheSettings.DiskMbMin, CacheSettings.DiskMbMax),
        Level = Math.Clamp(c.Level, CacheSettings.LevelMin, CacheSettings.LevelMax),
        Workers = Math.Clamp(c.Workers, 0, CacheSettings.MaxWorkers),
        CacheDir = NullIfBlank(c.CacheDir),
        MaxPreloadFiles = Math.Clamp(c.MaxPreloadFiles, CacheSettings.PreloadFilesMin, CacheSettings.PreloadFilesMax),
    };

    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    public static string AsString(JsonNode? n, string def)
    {
        if (n is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        return def;
    }

    public static bool AsBool(JsonNode? n, bool def)
    {
        if (n is not JsonValue v) return def;
        if (v.TryGetValue<bool>(out var b)) return b;
        if (v.TryGetValue<double>(out var d)) return d != 0;
        if (v.TryGetValue<string>(out var s))
        {
            switch (s.Trim().ToLowerInvariant())
            {
                case "true": case "1": case "yes": case "on": return true;
                case "false": case "0": case "no": case "off": return false;
            }
        }
        return def;
    }

    public static int AsInt(JsonNode? n, int lo, int hi, int def)
    {
        double? val = AsNullableDouble(n);
        if (val is null || double.IsNaN(val.Value)) return def;
        double x = Math.Truncate(val.Value);
        return (int)Math.Clamp(x, lo, hi);
    }

    public static double AsDouble(JsonNode? n, double lo, double hi, double def)
    {
        double? val = AsNullableDouble(n);
        if (val is null || double.IsNaN(val.Value)) return def;
        return Math.Clamp(val.Value, lo, hi);
    }

    public static double? AsNullableDouble(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<string>(out var s) && double.TryParse(s.Trim(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var p)) return p;
        return null;
    }
}
