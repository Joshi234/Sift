using System.Globalization;

namespace Sift.App.Models;

public static class Formatting
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>1,234 style integers with an invariant grouping.</summary>
    public static string N(long n) => n.ToString("N0", Inv);

    public static string Plural(long n, string singular, string? plural = null) =>
        $"{N(n)} {(n == 1 ? singular : plural ?? singular + "s")}";

    /// <summary>Port of gui.format_size: B / KB without decimals, MB / GB with one.</summary>
    public static string Size(double n)
    {
        string[] units = { "B", "KB", "MB", "GB" };
        foreach (var unit in units)
        {
            if (n < 1024 || unit == "GB")
                return unit is "B" or "KB" ? $"{n.ToString("N0", Inv)} {unit}" : $"{n.ToString("N1", Inv)} {unit}";
            n /= 1024;
        }
        return n.ToString("N0", Inv);
    }

    /// <summary>"8 ms" below one second, "1.23 s" above; sub-10 ms values keep a decimal.</summary>
    public static string Elapsed(double ms)
    {
        if (ms < 10) return $"{ms.ToString("0.0", Inv)} ms";
        if (ms < 1000) return $"{ms.ToString("N0", Inv)} ms";
        return $"{(ms / 1000).ToString("N2", Inv)} s";
    }

    public static string MatchSummary(long matches, long files) =>
        $"{Plural(matches, "match", "matches")} in {Plural(files, "file")}";
}

/// <summary>Folder rules shared by open_folder / search.</summary>
public static class FolderRules
{
    /// <summary>
    /// Filesystem / drive / share roots and the home folder are never worth preloading
    /// (typing "D:\" on the way to a real path must not start indexing a whole drive).
    /// </summary>
    public static bool IsBroad(string path, string? home = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        string full;
        try { full = Path.GetFullPath(path); } catch (Exception) { return false; }
        string trimmed = full.TrimEnd('\\', '/');
        if (Path.GetPathRoot(full) is { } root && string.Equals(full.TrimEnd('\\', '/'), root.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)) return true;
        if (trimmed.Length == 0) return true;
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var parts = full.TrimStart('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length <= 2) return true;      // \\server\share
        }
        home ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home))
        {
            try
            {
                var h = Path.GetFullPath(home).TrimEnd('\\', '/');
                if (string.Equals(h, trimmed, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return true;
            }
            catch (Exception) { }
        }
        return false;
    }

    /// <summary>
    /// Folder passed on the command line (e.g. by an Explorer context menu). Explorer passes drive roots as
    /// "C:\" which the C runtime turns into C:" so that is repaired; unquoted paths with spaces that arrive in
    /// several pieces are joined back together; a file argument opens its folder.
    /// </summary>
    public static string? FromArgs(IReadOnlyList<string> args, Func<string, bool>? dirExists = null, Func<string, bool>? fileExists = null)
    {
        dirExists ??= Directory.Exists;
        fileExists ??= File.Exists;
        if (args.Count == 0) return null;
        foreach (var raw in new[] { args[0], string.Join(' ', args) })
        {
            var p = raw.Trim().Trim('"').Trim();
            if (p.Length == 2 && p[1] == ':') p += "\\";
            if (p.Length > 0 && dirExists(p)) return Path.GetFullPath(p);
            if (p.Length > 0 && fileExists(p)) return Path.GetDirectoryName(Path.GetFullPath(p));
        }
        return null;
    }
}
