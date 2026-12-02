using System.Text;
using Sift.App.Protocol;

namespace Sift.App.Services;

/// <summary>Marshals work onto the UI thread. Tests supply a manually pumped implementation.</summary>
public interface IUiScheduler
{
    void Post(Action action);
    void PostDelayed(Action action, TimeSpan delay);
}

/// <summary>Runs everything inline; handy for simple synchronous tests.</summary>
public sealed class ImmediateScheduler : IUiScheduler
{
    public void Post(Action action) => action();
    public void PostDelayed(Action action, TimeSpan delay) => action();
}

public interface IClipboardService
{
    Task SetTextAsync(string text);
}

public interface IFolderValidator
{
    bool DirectoryExists(string path);
}

public sealed class FileSystemFolderValidator : IFolderValidator
{
    public bool DirectoryExists(string path) => Directory.Exists(path);
}

/// <summary>Result of loading a file for preview.</summary>
public readonly record struct PreviewText(string? Text, string Error);

public static class FileText
{
    public const int BinaryProbe = 8192;

    /// <summary>
    /// Decode like the engine does: UTF-8 (invalid sequences -> U+FFFD), Latin-1 if more than 1 % of the
    /// text is invalid; NUL in the first 8 KiB = binary (returns null). Line endings are normalized to \n.
    /// </summary>
    public static string? Decode(byte[] data)
    {
        int probe = Math.Min(data.Length, BinaryProbe);
        if (Array.IndexOf(data, (byte)0, 0, probe) >= 0) return null;
        int start = data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF ? 3 : 0;
        var utf8 = new UTF8Encoding(false, false);
        string s = utf8.GetString(data, start, data.Length - start);
        int bad = 0;
        foreach (char c in s) if (c == '�') bad++;
        if (data.Length > 0 && bad * 100 > s.Length) s = Encoding.Latin1.GetString(data, start, data.Length - start);
        return s.Replace("\r\n", "\n").Replace('\r', '\n');
    }

    public static PreviewText Read(string path)
    {
        try
        {
            var text = Decode(File.ReadAllBytes(path));
            return text is null ? new PreviewText(null, "Binary file - no preview.") : new PreviewText(text, "");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new PreviewText(null, "Can't open file:\n" + e.Message);
        }
    }
}

/// <summary>A highlighted range inside the preview: 1-based line, 0-based column, length in UTF-16 units.</summary>
public readonly record struct LineSpan(int Line, int Column, int Length);

public static class HighlightMapper
{
    /// <summary>
    /// Map engine hits to ranges in the file text. <c>hit.col</c> is the column of the first match in the
    /// original line while <c>spans</c> are offsets inside the (possibly trimmed) <c>text</c>, so the line is
    /// anchored with col-1-spans[0].start. Lines whose text does not fit are skipped.
    /// </summary>
    public static List<LineSpan> Map(IEnumerable<Hit> hits, Func<int, string?> getLine, int limit = 20000)
    {
        var result = new List<LineSpan>();
        foreach (var hit in hits)
        {
            if (hit.Spans.Length == 0) continue;
            string? line = getLine(hit.Line);
            if (line is null) continue;
            int first = hit.Spans[0].Length > 0 ? hit.Spans[0][0] : 0;
            int offset = hit.Col - 1 - first;
            if (offset < 0) offset = 0;
            if (hit.Text.Length > 0 && !MatchesAt(line, hit.Text, offset))
            {
                int idx = line.IndexOf(hit.Text, StringComparison.Ordinal);
                if (idx < 0) continue;
                offset = idx;
            }
            foreach (var sp in hit.Spans)
            {
                if (sp.Length < 2) continue;
                int s = sp[0] + offset, e = sp[1] + offset;
                if (s < 0 || e <= s || e > line.Length) continue;
                result.Add(new LineSpan(hit.Line, s, e - s));
                if (result.Count >= limit) return result;
            }
        }
        return result;
    }

    private static bool MatchesAt(string line, string text, int offset) =>
        offset + text.Length <= line.Length && string.CompareOrdinal(line, offset, text, 0, text.Length) == 0;
}
