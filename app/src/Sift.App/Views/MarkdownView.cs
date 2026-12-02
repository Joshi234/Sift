using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Sift.App.Highlighting;
using Sift.App.Markdown;
using Sift.App.Services;
using Sift.App.Theme;

namespace Sift.App.Views;

/// <summary>
/// Rendered Markdown: headings, paragraphs, lists, task lists, tables, quotes, rules, images (relative paths
/// work), links, fenced code blocks colored by language. Search matches are highlighted in the text and the
/// selected match is scrolled into view.
/// </summary>
public sealed class MarkdownView : UserControl
{
    private const double MaxImageWidth = 760;
    private static readonly Typeface Mono = new(Palette.MonoFont);
    private static readonly IBrush CodeBg = Palette.B(Palette.CodeBg);
    private static readonly IBrush InlineCodeBg = Palette.B(Palette.InlineCodeBg);
    private static readonly IBrush CodeFg = Palette.B(Color.Parse("#e06c75"));
    private static readonly IBrush QuoteBar = Palette.B(Palette.Button);

    private readonly ScrollViewer _scroll = new()
    {
        HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
    };
    private readonly StackPanel _root = new() { Margin = new Thickness(28), Spacing = 0 };
    private readonly List<Control> _topLevel = new();
    private Control? _targetControl;
    private string _baseDir = "";
    private MdDocument? _doc;
    private IReadOnlyList<(int Start, int End)> _matches = Array.Empty<(int, int)>();
    private (int Start, int End)? _target;

    public MarkdownView()
    {
        Content = _scroll;
        _scroll.Content = _root;
        Background = Palette.PanelBrush;
    }

    public Action<string>? OpenUrl { get; set; }
    public Action<string>? OpenPath { get; set; }
    public MdDocument? Document => _doc;
    public IReadOnlyList<Control> TopLevelControls => _topLevel;
    public ScrollViewer Scroller => _scroll;

    /// <summary>Build the page. <paramref name="matches"/> are the other matches, <paramref name="target"/> the selected one.</summary>
    public void Load(string markdown, string baseDir, IReadOnlyList<LineSpan> matches)
    {
        _baseDir = baseDir;
        _doc = MarkdownParser.Parse(markdown);
        _matches = MarkdownHighlights.ToSourceRanges(_doc, matches);
        _target = null;
        Rebuild();
        _scroll.Offset = default;
    }

    /// <summary>Mark the selected match and scroll to it (falls back to the block holding the line).</summary>
    public void GoTo(LineSpan? span)
    {
        if (_doc is null) return;
        if (span is null) { _target = null; Rebuild(); return; }
        var sp = span.Value;
        var newTarget = sp.Length > 0
            ? (_doc.Offset(sp.Line, sp.Column), _doc.Offset(sp.Line, sp.Column) + sp.Length)
            : ((int, int)?)null;
        if (newTarget != _target)
        {
            _target = newTarget;
            Rebuild();
        }
        int blockIndex = _doc.BlockIndexForLine(sp.Line);
        var ctrl = _targetControl ?? (blockIndex < _topLevel.Count ? _topLevel[blockIndex] : null);
        if (ctrl is null) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => ScrollTo(ctrl), Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void ScrollTo(Control c)
    {
        _scroll.UpdateLayout();
        var p = c.TranslatePoint(new Point(0, 0), _root);
        if (p is null) return;
        _scroll.Offset = new Vector(0, Math.Max(0, p.Value.Y - _scroll.Viewport.Height / 3));
    }

    // ------------------------------------------------------------------ building

    private void Rebuild()
    {
        _root.Children.Clear();
        _topLevel.Clear();
        _targetControl = null;
        if (_doc is null) return;
        foreach (var b in _doc.Blocks)
        {
            var c = Build(b, 0);
            _topLevel.Add(c);
            _root.Children.Add(c);
        }
    }

    private Control Build(MdBlock block, int depth)
    {
        switch (block)
        {
            case MdHeading h: return BuildHeading(h);
            case MdParagraph p:
            {
                var tb = NewText(p.Inlines, 14, 20);
                tb.Margin = new Thickness(0, 0, 0, 12);
                return tb;
            }
            case MdCodeBlock c: return BuildCode(c);
            case MdQuote q: return BuildQuote(q, depth);
            case MdList l: return BuildList(l, depth);
            case MdTable t: return BuildTable(t);
            case MdRule: return new Border { Height = 1, Background = Palette.RuleBrush, Margin = new Thickness(0, 8, 0, 16) };
            case MdImageBlock img: return BuildImage(img.Url, img.Alt, new Thickness(0, 0, 0, 12));
            default: return new Border();
        }
    }

    private Control BuildHeading(MdHeading h)
    {
        double[] sizes = { 28, 21.3, 17.3, 15.3, 14, 14 };
        double[] top = { 6, 18, 16, 14, 12, 12 };
        int i = h.Level - 1;
        var tb = NewText(h.Inlines, sizes[i], double.NaN);
        tb.FontWeight = FontWeight.SemiBold;
        tb.Foreground = h.Level >= 5 ? Palette.DimBrush : Palette.BrightBrush;
        tb.Margin = new Thickness(0, 0, 0, h.Level <= 2 ? 4 : 6);
        var panel = new StackPanel { Margin = new Thickness(0, top[i], 0, h.Level <= 2 ? 10 : 0) };
        panel.Children.Add(tb);
        if (h.Level <= 2) panel.Children.Add(new Border { Height = 1, Background = Palette.RuleBrush });
        return panel;
    }

    private Control BuildCode(MdCodeBlock code)
    {
        var tb = new SelectableTextBlock
        {
            FontFamily = new FontFamily(Palette.MonoFont), FontSize = 12.67, Foreground = Palette.TextBrush,
            TextWrapping = TextWrapping.NoWrap,
        };
        for (int li = 0; li < code.Lines.Count; li++)
        {
            var line = code.Lines[li];
            if (li > 0) tb.Inlines!.Add(new LineBreak());
            var pieces = MarkdownHighlights.ForRange(line.SrcStart, line.Text.Length, _matches, _target);
            AddCodeLine(tb, line, pieces);
        }
        if (code.Lines.Count == 0) tb.Text = " ";
        var scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = tb,
        };
        var border = new Border
        {
            Background = CodeBg, CornerRadius = new CornerRadius(4), Padding = new Thickness(12),
            Margin = new Thickness(0, 2, 0, 14), Child = scroll,
        };
        if (tb.Tag is Control target) _targetControl = target;
        return border;
    }

    private void AddCodeLine(SelectableTextBlock tb, MdCodeLine line, List<MarkdownHighlights.Piece> pieces)
    {
        // character -> (token, match state), then runs of equal formatting
        string text = line.Text;
        int n = text.Length;
        var tok = new string?[n];
        foreach (var t in line.Tokens)
            for (int i = Math.Max(0, t.Start); i < Math.Min(n, t.End); i++) tok[i] = t.Type;
        var match = new byte[n];
        foreach (var p in pieces)
            for (int i = p.Start; i < Math.Min(n, p.Start + p.Length); i++) match[i] = (byte)(p.IsTarget ? 2 : 1);
        int pos = 0;
        while (pos < n)
        {
            int end = pos + 1;
            while (end < n && tok[end] == tok[pos] && match[end] == match[pos]) end++;
            var run = new Run(text[pos..end]) { Foreground = tok[pos] is null ? Palette.TextBrush : Palette.TokenBrush(tok[pos]!) };
            if (tok[pos] is not null && TokenColors.Italic.Contains(tok[pos]!)) run.FontStyle = FontStyle.Italic;
            if (match[pos] == 2) { run.Background = Palette.TargetBgBrush; tb.Tag = tb; }
            else if (match[pos] == 1) run.Background = Palette.MatchBgBrush;
            tb.Inlines!.Add(run);
            pos = end;
        }
    }

    private Control BuildQuote(MdQuote q, int depth)
    {
        var inner = new StackPanel();
        foreach (var b in q.Blocks) inner.Children.Add(Build(b, depth + 1));
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("3,14,*"), Margin = new Thickness(0, 6, 0, 12) };
        grid.Children.Add(new Border { Background = QuoteBar });
        TextElement.SetForeground(inner, Palette.DimBrush);
        Grid.SetColumn(inner, 2);
        grid.Children.Add(inner);
        return grid;
    }

    private Control BuildList(MdList l, int depth)
    {
        var panel = new StackPanel { Margin = new Thickness(depth > 0 ? 0 : 0, 0, 0, depth > 0 ? 4 : 12) };
        int n = l.Start;
        foreach (var item in l.Items)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("26,*"), Margin = new Thickness(0, 0, 0, 4) };
            string marker = item.Checked switch
            {
                true => "☑",
                false => "☐",
                _ => l.Ordered ? $"{n}." : "•",
            };
            n++;
            var m = new TextBlock
            {
                Text = marker, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 8, 0),
                Foreground = item.Checked is null ? Palette.DimBrush : Palette.AccentBrush, FontSize = 14, LineHeight = 20,
            };
            var content = new StackPanel();
            foreach (var b in item.Blocks)
            {
                var c = Build(b, depth + 1);
                if (c is SelectableTextBlock tb) tb.Margin = new Thickness(0);
                content.Children.Add(c);
            }
            Grid.SetColumn(content, 1);
            row.Children.Add(m);
            row.Children.Add(content);
            panel.Children.Add(row);
        }
        return panel;
    }

    private Control BuildTable(MdTable t)
    {
        int cols = t.Rows.Count == 0 ? 0 : t.Rows.Max(r => r.Count);
        var grid = new Grid();
        for (int c = 0; c < cols; c++) grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        for (int r = 0; r < t.Rows.Count; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            for (int c = 0; c < t.Rows[r].Count; c++)
            {
                bool head = t.HasHeader && r == 0;
                var tb = NewText(t.Rows[r][c].Inlines, 14, double.NaN);
                if (head) { tb.FontWeight = FontWeight.SemiBold; tb.Foreground = Palette.BrightBrush; }
                int al = c < t.Alignments.Count ? t.Alignments[c] : 0;
                tb.TextAlignment = al == 1 ? TextAlignment.Center : al == 2 ? TextAlignment.Right : TextAlignment.Left;
                var cell = new Border
                {
                    Background = head ? InlineCodeBg : Palette.PanelBrush, Padding = new Thickness(7),
                    Margin = new Thickness(0, 0, 1, 1), Child = tb,
                };
                Grid.SetRow(cell, r);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }
        }
        return new Border
        {
            Background = Palette.RuleBrush, Padding = new Thickness(1, 1, 0, 0), HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 2, 0, 14), Child = grid,
        };
    }

    private Control BuildImage(string url, string alt, Thickness margin)
    {
        var bmp = TryLoadBitmap(url);
        if (bmp is null)
        {
            return new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(alt) ? url : $"[{alt}]", Foreground = Palette.DimBrush,
                FontStyle = FontStyle.Italic, Margin = margin, TextWrapping = TextWrapping.Wrap,
            };
        }
        return new Image
        {
            Source = bmp, MaxWidth = Math.Min(MaxImageWidth, bmp.Size.Width), Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Left, Margin = margin,
        };
    }

    private Bitmap? TryLoadBitmap(string url)
    {
        try
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" or "data") return null;
            string path = Uri.UnescapeDataString(url.Split('#', '?')[0]);
            if (!Path.IsPathRooted(path)) path = Path.Combine(_baseDir, path);
            return File.Exists(path) ? new Bitmap(path) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ inlines

    private SelectableTextBlock NewText(IReadOnlyList<MdInline> inlines, double size, double lineHeight)
    {
        var tb = new SelectableTextBlock
        {
            FontSize = size, TextWrapping = TextWrapping.Wrap, Foreground = Palette.TextBrush,
            SelectionBrush = Palette.B(Palette.TextSelect),
        };
        if (!double.IsNaN(lineHeight)) tb.LineHeight = lineHeight;
        var links = new List<(int Start, int End, string Url)>();
        int pos = 0;
        foreach (var inl in inlines)
        {
            switch (inl)
            {
                case MdRun r:
                    pos += AddRun(tb, r, links, pos);
                    break;
                case MdLineBreak lb:
                    tb.Inlines!.Add(lb.Hard ? new LineBreak() : new Run(" "));
                    pos += lb.Hard ? 1 : 1;
                    break;
                case MdImageInline img:
                {
                    var c = TryLoadBitmap(img.Url);
                    if (c is null) { var r = new Run(string.IsNullOrWhiteSpace(img.Alt) ? img.Url : $"[{img.Alt}]") { Foreground = Palette.DimBrush }; tb.Inlines!.Add(r); pos += r.Text!.Length; }
                    else
                    {
                        tb.Inlines!.Add(new InlineUIContainer(new Image { Source = c, MaxWidth = Math.Min(MaxImageWidth, c.Size.Width), Height = Math.Min(c.Size.Height, 300), Stretch = Stretch.Uniform }));
                        pos += 1;
                    }
                    break;
                }
            }
        }
        if (links.Count > 0) AttachLinkHandling(tb, links);
        return tb;
    }

    private int AddRun(SelectableTextBlock tb, MdRun r, List<(int, int, string)> links, int offset)
    {
        var pieces = MarkdownHighlights.ForRange(r.SrcStart, r.Text.Length, _matches, _target);
        int added = 0;
        int cursor = 0;
        void Emit(int start, int len, byte match)
        {
            if (len <= 0) return;
            var run = new Run(r.Text.Substring(start, len));
            Style(run, r.Style);
            if (match == 2) { run.Background = Palette.TargetBgBrush; _targetControl = tb; }
            else if (match == 1) run.Background = Palette.MatchBgBrush;
            tb.Inlines!.Add(run);
            added += len;
        }
        foreach (var p in pieces)
        {
            Emit(cursor, p.Start - cursor, 0);
            Emit(p.Start, p.Length, (byte)(p.IsTarget ? 2 : 1));
            cursor = p.Start + p.Length;
        }
        Emit(cursor, r.Text.Length - cursor, 0);
        if (r.Url is not null && r.Text.Length > 0) links.Add((offset, offset + r.Text.Length, r.Url));
        return added;
    }

    private static void Style(Run run, RunStyle s)
    {
        if (s.HasFlag(RunStyle.Bold)) { run.FontWeight = FontWeight.Bold; run.Foreground = Palette.BrightBrush; }
        if (s.HasFlag(RunStyle.Italic)) run.FontStyle = FontStyle.Italic;
        if (s.HasFlag(RunStyle.Strike)) run.TextDecorations = TextDecorations.Strikethrough;
        if (s.HasFlag(RunStyle.Code))
        {
            run.FontFamily = new FontFamily(Palette.MonoFont);
            run.FontSize = 12.67;
            run.Foreground = CodeFg;
            run.Background = InlineCodeBg;
        }
        if (s.HasFlag(RunStyle.Link)) run.Foreground = Palette.AccentBrush;
    }

    private void AttachLinkHandling(SelectableTextBlock tb, List<(int Start, int End, string Url)> links)
    {
        Point down = default;
        tb.PointerPressed += (_, e) => down = e.GetPosition(tb);
        tb.PointerMoved += (_, e) =>
            tb.Cursor = FindLink(tb, links, e.GetPosition(tb)) is null ? null : new Cursor(StandardCursorType.Hand);
        tb.PointerReleased += (_, e) =>
        {
            var up = e.GetPosition(tb);
            if (Math.Abs(up.X - down.X) > 3 || Math.Abs(up.Y - down.Y) > 3) return;   // a selection drag
            if (FindLink(tb, links, up) is { } url) ActivateLink(url);
        };
    }

    private static string? FindLink(SelectableTextBlock tb, List<(int Start, int End, string Url)> links, Point p)
    {
        var layout = tb.TextLayout;
        var hit = layout.HitTestPoint(p);
        if (!hit.IsInside) return null;
        int pos = hit.TextPosition;
        foreach (var (s, e, url) in links) if (pos >= s && pos < e) return url;
        return null;
    }

    /// <summary>Web links open in the browser, #fragments scroll within the page, relative paths open with the system.</summary>
    public void ActivateLink(string url)
    {
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            OpenUrl?.Invoke(url);
            return;
        }
        if (url.StartsWith('#')) return;
        string path = Uri.UnescapeDataString(url.Split('#', '?')[0]);
        if (!Path.IsPathRooted(path)) path = Path.Combine(_baseDir, path);
        if (File.Exists(path) || Directory.Exists(path)) OpenPath?.Invoke(path);
    }
}
