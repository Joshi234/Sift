using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Sift.App.Highlighting;
using Sift.App.Protocol;

namespace Sift.App.Models;

public enum RowKind { File, Hit }

/// <summary>One matching file with its lines. Rows are created once so selection by reference works.</summary>
public sealed class ResultFile
{
    public ResultFile(FileHits source, string root)
    {
        Source = source;
        Path = source.Path;
        Lexer = Languages.ForPath(source.Path);
        string rel = RelativePath(source.Path, root);
        int slash = rel.LastIndexOf('/');
        Folder = slash >= 0 ? rel[..slash] : "";
        Name = slash >= 0 ? rel[(slash + 1)..] : rel;
        HeaderRow = new ResultRow(RowKind.File, this, null, -1);
        HitRows = new ResultRow[source.Hits.Count];
        for (int i = 0; i < HitRows.Length; i++) HitRows[i] = new ResultRow(RowKind.Hit, this, source.Hits[i], i);
    }

    public FileHits Source { get; }
    public string Path { get; }
    public string Name { get; }
    /// <summary>Folder relative to the search root, with '/' separators ("" for the root).</summary>
    public string Folder { get; }
    public string RelativeName => Folder.Length > 0 ? Folder + "/" + Name : Name;
    public int Matches => Source.Matches;
    public bool Truncated => Source.Truncated;
    public IReadOnlyList<Hit> Hits => Source.Hits;
    public ILexer Lexer { get; }
    public bool Expanded { get; internal set; }
    public ResultRow HeaderRow { get; }
    public ResultRow[] HitRows { get; }

    public static string RelativePath(string path, string root)
    {
        string p = path.Replace('\\', '/');
        string r = root.Replace('\\', '/').TrimEnd('/');
        if (r.Length > 0 && p.StartsWith(r + "/", StringComparison.OrdinalIgnoreCase)) return p[(r.Length + 1)..];
        return p;
    }
}

/// <summary>A row in the flattened results list: a file header or one matching line.</summary>
public sealed class ResultRow
{
    internal ResultRow(RowKind kind, ResultFile file, Hit? hit, int hitIndex)
    {
        Kind = kind; File = file; Hit = hit; HitIndex = hitIndex;
    }
    public RowKind Kind { get; }
    public ResultFile File { get; }
    public Hit? Hit { get; }
    public int HitIndex { get; }
    public bool IsFile => Kind == RowKind.File;
    /// <summary>The hit to show when this row is selected (a file row shows its first hit).</summary>
    public Hit? EffectiveHit => Hit ?? (File.Hits.Count > 0 ? File.Hits[0] : null);
    public override string ToString() => IsFile ? File.Path : $"{Hit!.Line}: {Hit.Text}";
}

/// <summary>ObservableCollection that can add or replace many items with one notification.</summary>
public sealed class RangeObservableCollection<T> : ObservableCollection<T>
{
    public void AddRange(IList<T> items)
    {
        if (items.Count == 0) return;
        int start = Items.Count;
        foreach (var i in items) Items.Add(i);
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, (System.Collections.IList)items, start));
    }

    public void ReplaceAll(IEnumerable<T> items)
    {
        Items.Clear();
        foreach (var i in items) Items.Add(i);
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

/// <summary>
/// Grouped results (files -> matching lines) flattened into <see cref="Rows"/> for a virtualized list.
/// UI-thread only. Appends raise one collection event per batch.
/// </summary>
public sealed class ResultsModel
{
    /// <summary>While fewer lines than this are listed, new files start expanded (like Sift 1).</summary>
    public const int AutoExpandBelow = 5000;

    private readonly List<ResultFile> _files = new();

    public RangeObservableCollection<ResultRow> Rows { get; } = new();
    public IReadOnlyList<ResultFile> Files => _files;
    public string Root { get; private set; } = "";
    /// <summary>Sum of per-file match counts as reported by the engine (lines past the limits included).</summary>
    public long TotalMatches { get; private set; }
    /// <summary>Lines actually listed.</summary>
    public int ListedLines { get; private set; }

    public void Reset(string root)
    {
        _files.Clear();
        Root = root;
        TotalMatches = 0;
        ListedLines = 0;
        Rows.ReplaceAll(Array.Empty<ResultRow>());
    }

    public void AddFiles(IEnumerable<FileHits> batch)
    {
        var added = new List<ResultFile>();
        foreach (var fh in batch)
        {
            var f = new ResultFile(fh, Root);
            _files.Add(f);
            added.Add(f);
            TotalMatches += fh.Matches;
            ListedLines += fh.Hits.Count;
        }
        if (added.Count == 0) return;
        bool expand = ListedLines < AutoExpandBelow;
        var rows = new List<ResultRow>(added.Count + (expand ? added.Sum(a => a.HitRows.Length) : 0));
        foreach (var f in added)
        {
            f.Expanded = expand;
            rows.Add(f.HeaderRow);
            if (expand) rows.AddRange(f.HitRows);
        }
        Rows.AddRange(rows);
    }

    public void SortByPath()
    {
        _files.Sort((a, b) =>
        {
            int c = string.Compare(a.Folder, b.Folder, StringComparison.OrdinalIgnoreCase);
            return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
        Rebuild();
    }

    public void SetExpanded(ResultFile file, bool expanded)
    {
        if (file.Expanded == expanded) return;
        file.Expanded = expanded;
        Rebuild();
    }

    public void ToggleExpanded(ResultFile file) => SetExpanded(file, !file.Expanded);

    public void SetAllExpanded(bool expanded)
    {
        foreach (var f in _files) f.Expanded = expanded;
        Rebuild();
    }

    private void Rebuild()
    {
        var rows = new List<ResultRow>(_files.Count + ListedLines);
        foreach (var f in _files)
        {
            rows.Add(f.HeaderRow);
            if (f.Expanded) rows.AddRange(f.HitRows);
        }
        Rows.ReplaceAll(rows);
    }

    public int IndexOf(ResultRow? row) => row is null ? -1 : Rows.IndexOf(row);

    /// <summary>The first line to show after a search: the first hit of the first file (or the file row if it has none).</summary>
    public ResultRow? FirstRow()
    {
        if (_files.Count == 0) return null;
        var f = _files[0];
        return f.HitRows.Length > 0 && f.Expanded ? f.HitRows[0] : f.HeaderRow;
    }

    /// <summary>
    /// F8 / Shift+F8: the next (or previous) matching line across files, expanding the file it lands in.
    /// With no current row, the first (or last) line. Returns null at the ends or when there are no results.
    /// </summary>
    public ResultRow? Step(ResultRow? current, int direction)
    {
        if (_files.Count == 0) return null;
        if (current is null) return StepFrom(direction > 0 ? 0 : _files.Count - 1, direction > 0 ? 0 : int.MaxValue, direction);
        int f = _files.IndexOf(current.File);
        if (f < 0) return null;
        // From a file header: forward enters that file, backward leaves it for the previous file's last line.
        int r = current.IsFile ? -1 : current.HitIndex;
        return StepFrom(f, r + direction, direction);
    }

    private ResultRow? StepFrom(int f, int r, int d)
    {
        while (f >= 0 && f < _files.Count)
        {
            int n = _files[f].Hits.Count;
            if (d < 0 && r >= n) r = n - 1;
            if (r >= 0 && r < n)
            {
                var file = _files[f];
                SetExpanded(file, true);
                return file.HitRows[r];
            }
            f += d;
            if (f >= 0 && f < _files.Count) r = d > 0 ? 0 : _files[f].Hits.Count - 1;
        }
        return null;
    }
}
