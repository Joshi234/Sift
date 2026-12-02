using Xunit;

namespace Sift.App.Tests;

/// <summary>
/// Tests are written with Windows paths (<c>C:\proj\a.cs</c>). On Linux/macOS those are not rooted,
/// so the app would resolve them against the current directory; <see cref="P"/> maps them to the
/// native form (<c>/proj/a.cs</c>) so the same tests run on every CI platform.
/// </summary>
public static class TestPaths
{
    public static string P(string windowsPath)
    {
        if (OperatingSystem.IsWindows()) return windowsPath;
        string s = windowsPath.Replace('\\', '/');
        if (s.Length >= 2 && s[1] == ':') s = s[2..];
        return s.StartsWith('/') ? s : "/" + s;
    }

    /// <summary><paramref name="root"/> joined with a file name using the native separator.</summary>
    public static string In(string root, string name) => Path.Combine(root, name);
}

/// <summary>A fact about Windows-only path semantics (drive letters, quoting quirks of cmd.exe).</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Windows path semantics";
    }
}
