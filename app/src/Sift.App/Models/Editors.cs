using System.Diagnostics;

namespace Sift.App.Models;

public enum EditorKind { VsCodeLike, NotepadPlusPlus, Sublime, JetBrains, SystemDefault }

/// <summary>An installed editor. <see cref="Exe"/> is null for the system default.</summary>
public sealed record EditorInfo(string Label, EditorKind Kind, string? Exe)
{
    public const string SystemDefaultLabel = "System default";
    public bool IsSystemDefault => Kind == EditorKind.SystemDefault;
    public string OpenButtonText => IsSystemDefault ? "Open" : $"Open in {Label}";
}

/// <summary>A process to start: executable plus argument list (no shell quoting involved).</summary>
public sealed record LaunchCommand(string FileName, IReadOnlyList<string> Args);

public interface IPlatform
{
    bool IsWindows { get; }
    bool IsMac { get; }
    string? Env(string name);
    bool FileExists(string path);
    /// <summary>Find an executable on PATH (like shutil.which).</summary>
    string? Which(string name);
}

public sealed class SystemPlatform : IPlatform
{
    public bool IsWindows => OperatingSystem.IsWindows();
    public bool IsMac => OperatingSystem.IsMacOS();
    public string? Env(string name) => Environment.GetEnvironmentVariable(name);
    public bool FileExists(string path) => File.Exists(path);

    public string? Which(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        var exts = IsWindows
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : new[] { "" };
        bool hasExt = Path.HasExtension(name);
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var d = dir.Trim('"');
                if (hasExt || !IsWindows)
                {
                    var p = Path.Combine(d, name);
                    if (File.Exists(p)) return p;
                }
                if (IsWindows && !hasExt)
                    foreach (var e in exts)
                    {
                        var p = Path.Combine(d, name + e);
                        if (File.Exists(p)) return p;
                    }
            }
            catch (ArgumentException) { }
        }
        return null;
    }
}

/// <summary>Detects installed editors (VS Code, Cursor, VSCodium, Notepad++, Sublime, Rider, IntelliJ, CLion) and builds their command lines.</summary>
public static class EditorCatalog
{
    public static List<EditorInfo> Detect(IPlatform p)
    {
        var list = new List<EditorInfo>();
        string pf = p.Env("ProgramFiles") ?? "", pf86 = p.Env("ProgramFiles(x86)") ?? "", local = p.Env("LOCALAPPDATA") ?? "";

        string? First(params string[] paths) => paths.FirstOrDefault(x => !string.IsNullOrEmpty(x) && p.FileExists(x));
        string J(params string[] parts) => Path.Combine(parts);

        void VsCodeLike(string label, string[] exeNames, string[] winPaths, string macCli)
        {
            string? exe = p.IsWindows ? First(winPaths) : null;
            if (exe is null)
                foreach (var n in exeNames) { exe = p.Which(n); if (exe is not null) break; }
            if (p.IsMac && exe is null) exe = First(macCli);
            if (exe is not null) list.Add(new EditorInfo(label, EditorKind.VsCodeLike, exe));
        }

        VsCodeLike("VS Code", new[] { "code" },
            new[] { J(local, "Programs", "Microsoft VS Code", "Code.exe"), J(pf, "Microsoft VS Code", "Code.exe") },
            "/Applications/Visual Studio Code.app/Contents/Resources/app/bin/code");
        VsCodeLike("Cursor", new[] { "cursor" },
            new[] { J(local, "Programs", "cursor", "Cursor.exe") },
            "/Applications/Cursor.app/Contents/Resources/app/bin/cursor");
        VsCodeLike("VSCodium", new[] { "codium" },
            new[] { J(local, "Programs", "VSCodium", "VSCodium.exe"), J(pf, "VSCodium", "VSCodium.exe") },
            "/Applications/VSCodium.app/Contents/Resources/app/bin/codium");

        string? npp = p.IsWindows
            ? First(J(pf, "Notepad++", "notepad++.exe"), J(pf86, "Notepad++", "notepad++.exe"))
            : null;
        if (npp is not null) list.Add(new EditorInfo("Notepad++", EditorKind.NotepadPlusPlus, npp));

        string? subl = (p.IsWindows
            ? First(J(pf, "Sublime Text", "sublime_text.exe"), J(pf, "Sublime Text 3", "sublime_text.exe"))
            : null) ?? p.Which("subl");
        if (subl is not null) list.Add(new EditorInfo("Sublime Text", EditorKind.Sublime, subl));

        foreach (var (label, exeName) in new[] { ("Rider", "rider64.exe"), ("IntelliJ IDEA", "idea64.exe"), ("CLion", "clion64.exe") })
        {
            string? exe = p.Which(exeName.Replace("64.exe", "")) ?? (p.IsWindows ? p.Which(exeName) : null);
            if (exe is not null) list.Add(new EditorInfo(label, EditorKind.JetBrains, exe));
        }

        list.Add(new EditorInfo(EditorInfo.SystemDefaultLabel, EditorKind.SystemDefault, null));
        return list;
    }

    /// <summary>Command line that opens <paramref name="file"/> at line:col (both 1-based). Null for the system default.</summary>
    public static LaunchCommand? BuildCommand(EditorInfo editor, string file, int line, int col)
    {
        line = Math.Max(1, line);
        col = Math.Max(1, col);
        return editor.Kind switch
        {
            EditorKind.VsCodeLike => new LaunchCommand(editor.Exe!, new[] { "-g", $"{file}:{line}:{col}" }),
            EditorKind.NotepadPlusPlus => new LaunchCommand(editor.Exe!, new[] { $"-n{line}", $"-c{col}", file }),
            EditorKind.Sublime => new LaunchCommand(editor.Exe!, new[] { $"{file}:{line}:{col}" }),
            // JetBrains columns are 0-based.
            EditorKind.JetBrains => new LaunchCommand(editor.Exe!, new[] { "--line", line.ToString(), "--column", (col - 1).ToString(), file }),
            _ => null,
        };
    }
}

/// <summary>Opening files and folders in external programs; replaced by a recorder in tests.</summary>
public interface IShell
{
    void Run(LaunchCommand cmd);
    void OpenWithSystem(string path);
    void RevealInFolder(string path);
    void OpenUrl(string url);
}

public sealed class SystemShell : IShell
{
    public void Run(LaunchCommand cmd)
    {
        var psi = new ProcessStartInfo(cmd.FileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = false,
        };
        foreach (var a in cmd.Args) psi.ArgumentList.Add(a);
        using var _ = Process.Start(psi);
    }

    public void OpenWithSystem(string path)
    {
        if (OperatingSystem.IsWindows())
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
        else
            Run(new LaunchCommand(OperatingSystem.IsMacOS() ? "open" : "xdg-open", new[] { path }));
    }

    public void RevealInFolder(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            psi.ArgumentList.Add("/select," + Path.GetFullPath(path));
            Process.Start(psi)?.Dispose();
        }
        else if (OperatingSystem.IsMacOS()) Run(new LaunchCommand("open", new[] { "-R", path }));
        else Run(new LaunchCommand("xdg-open", new[] { Path.GetDirectoryName(path) ?? "/" }));
    }

    public void OpenUrl(string url)
    {
        if (OperatingSystem.IsWindows())
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
        else Run(new LaunchCommand(OperatingSystem.IsMacOS() ? "open" : "xdg-open", new[] { url }));
    }
}
