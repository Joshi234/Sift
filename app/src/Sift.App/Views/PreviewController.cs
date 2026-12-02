using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using Sift.App.Highlighting;
using Sift.App.Models;
using Sift.App.Services;
using Sift.App.Theme;
using Sift.App.ViewModels;

namespace Sift.App.Views;

/// <summary>Colors tokens in the preview editor with the lexers ported from Sift 1 (Python, see git history) (exact One Dark Pro colors).</summary>
public sealed class LexerColorizer : DocumentColorizingTransformer
{
    private LineStates? _states;
    private static readonly Typeface ItalicFace = new(Palette.MonoFont, FontStyle.Italic);

    public void SetStates(LineStates? states) => _states = states;

    protected override void ColorizeLine(DocumentLine line)
    {
        var states = _states;
        if (states is null) return;
        int idx = line.LineNumber - 1;
        List<Tok> toks;
        try { toks = states.TokenizeLine(idx); }
        catch (ArgumentOutOfRangeException) { return; }
        int len = line.Length;
        foreach (var t in toks)
        {
            int s = Math.Clamp(t.Start, 0, len), e = Math.Clamp(t.End, 0, len);
            if (e <= s) continue;
            var brush = Palette.TokenBrush(t.Type);
            bool italic = TokenColors.Italic.Contains(t.Type);
            ChangeLinePart(line.Offset + s, line.Offset + e, el =>
            {
                el.TextRunProperties.SetForegroundBrush(brush);
                if (italic) el.TextRunProperties.SetTypeface(ItalicFace);
            });
        }
    }
}

/// <summary>Draws MATCH_BG behind every match and TARGET_BG behind the selected one.</summary>
public sealed class MatchBackgroundRenderer : IBackgroundRenderer
{
    private Dictionary<int, List<LineSpan>> _byLine = new();
    private LineSpan? _target;

    public KnownLayer Layer => KnownLayer.Selection;

    public void Set(IReadOnlyList<LineSpan> matches, LineSpan? target)
    {
        _byLine = matches.GroupBy(m => m.Line).ToDictionary(g => g.Key, g => g.ToList());
        _target = target;
    }

    public void SetTarget(LineSpan? target) => _target = target;

    public void Draw(TextView textView, DrawingContext ctx)
    {
        if (textView.Document is null || !textView.VisualLinesValid) return;
        foreach (var vl in textView.VisualLines)
        {
            int number = vl.FirstDocumentLine.LineNumber;
            if (_byLine.TryGetValue(number, out var spans))
                foreach (var sp in spans) Fill(textView, ctx, vl.FirstDocumentLine, sp, Palette.MatchBgBrush);
            if (_target is { } t && t.Line == number && t.Length > 0)
                Fill(textView, ctx, vl.FirstDocumentLine, t, Palette.TargetBgBrush);
        }
    }

    private static void Fill(TextView tv, DrawingContext ctx, DocumentLine line, LineSpan sp, IBrush brush)
    {
        int start = line.Offset + Math.Min(sp.Column, line.Length);
        int end = Math.Min(line.EndOffset, start + sp.Length);
        if (end <= start) return;
        foreach (var r in BackgroundGeometryBuilder.GetRectsForSegment(tv, new TextSegment { StartOffset = start, EndOffset = end }))
            ctx.DrawRectangle(brush, null, new Rect(r.X, r.Y, r.Width, r.Height), 2, 2);
    }
}

/// <summary>Connects <see cref="PreviewViewModel"/> to the editor, the rendered Markdown view and the message pane.</summary>
public sealed class PreviewController
{
    /// <summary>Space left of the line numbers, and between the numbers and the code (px).</summary>
    public const double LineNumberPadLeft = 8, LineNumberPadRight = 12;

    private readonly TextEditor _editor;
    private readonly MarkdownView _md;
    private readonly Control _message;
    private readonly TextBlock _messageText;
    private readonly PreviewViewModel _vm;
    private readonly LexerColorizer _colorizer = new();
    private readonly MatchBackgroundRenderer _matches = new();
    private string? _loadedText;
    private string? _loadedPath;

    public PreviewController(TextEditor editor, MarkdownView md, Control message, TextBlock messageText, PreviewViewModel vm, IShell shell)
    {
        _editor = editor;
        _md = md;
        _message = message;
        _messageText = messageText;
        _vm = vm;

        editor.IsReadOnly = true;
        editor.ShowLineNumbers = true;
        editor.WordWrap = false;
        editor.Options.EnableHyperlinks = false;
        editor.Options.EnableEmailHyperlinks = false;
        editor.Options.HighlightCurrentLine = true;
        editor.Options.ShowTabs = false;
        editor.Options.IndentationSize = 4;
        editor.Options.AllowScrollBelowDocument = false;
        editor.FontFamily = new FontFamily(Palette.MonoFont);
        editor.FontSize = 13.33;
        editor.Background = Palette.PanelBrush;
        editor.Foreground = Palette.TextBrush;
        editor.LineNumbersForeground = Palette.GutterBrush;
        // Breathing room: a little space before the line numbers and between them and the code.
        foreach (var m in editor.TextArea.LeftMargins)
            if (m is LineNumberMargin)
                m.Margin = new Thickness(LineNumberPadLeft, 0, LineNumberPadRight, 0);
        editor.TextArea.TextView.CurrentLineBackground = Palette.B(Palette.CurLine);
        editor.TextArea.TextView.CurrentLineBorder = new Pen(null, 0);
        editor.TextArea.SelectionBrush = Palette.B(Palette.TextSelect);
        editor.TextArea.SelectionForeground = Palette.BrightBrush;
        editor.TextArea.TextView.LineTransformers.Add(_colorizer);
        editor.TextArea.TextView.BackgroundRenderers.Add(_matches);

        md.OpenUrl = shell.OpenUrl;
        md.OpenPath = shell.OpenWithSystem;

        vm.DocumentChanged += Reload;
        vm.TargetChanged += Retarget;
        Reload();
    }

    public void Reload()
    {
        if (_vm.Message is { } msg)
        {
            _messageText.Text = msg;
            Show(null, message: true);
            return;
        }
        var text = _vm.Text;
        if (text is null)
        {
            _editor.Document = new TextDocument();
            _loadedText = null;
            _colorizer.SetStates(null);
            Show(null, message: false);
            return;
        }
        if (_vm.RenderMarkdown)
        {
            if (!ReferenceEquals(_md.Tag, text))
            {
                _md.Tag = text;
                string dir = Path.GetDirectoryName(_vm.Path ?? "") ?? "";
                _md.Load(text, dir, _vm.Matches);
            }
            Show(_md, message: false);
        }
        else
        {
            if (!ReferenceEquals(_loadedText, text))
            {
                var lines = _vm.Lines;
                _editor.Document = new TextDocument(text);
                _colorizer.SetStates(_vm.Highlighting ? new LineStates(_vm.Lexer, lines.Length, i => i < lines.Length ? lines[i] : "") : null);
                _loadedText = text;
                _loadedPath = _vm.Path;
            }
            _matches.Set(_vm.Matches, _vm.Target);
            Show(_editor, message: false);
        }
        if (!_vm.RenderMarkdown) _md.Tag = null;
        Retarget();
    }

    private void Show(Control? visible, bool message)
    {
        _editor.IsVisible = ReferenceEquals(visible, _editor);
        _md.IsVisible = ReferenceEquals(visible, _md);
        _message.IsVisible = message;
    }

    public void Retarget()
    {
        var target = _vm.Target;
        if (_vm.Text is null || _vm.Message is not null) return;
        if (_vm.RenderMarkdown)
        {
            _md.GoTo(target);
            return;
        }
        _matches.Set(_vm.Matches, target);
        _editor.TextArea.TextView.InvalidateLayer(KnownLayer.Selection);
        if (target is not { } t || _editor.Document is null) return;
        var doc = _editor.Document;
        if (t.Line < 1 || t.Line > doc.LineCount) return;
        var line = doc.GetLineByNumber(t.Line);
        int offset = line.Offset + Math.Min(t.Column, line.Length);
        _editor.TextArea.Caret.Offset = offset;
        Dispatcher.UIThread.Post(() => ScrollToTarget(t), DispatcherPriority.Loaded);
    }

    private void ScrollToTarget(LineSpan t)
    {
        var tv = _editor.TextArea.TextView;
        if (_editor.Document is null || t.Line > _editor.Document.LineCount) return;
        double viewport = tv.Bounds.Height;
        if (viewport <= 0) { _editor.ScrollTo(t.Line, t.Column + 1); return; }
        double top = tv.GetVisualTopByDocumentLine(t.Line);
        _editor.ScrollToVerticalOffset(Math.Max(0, top - viewport / 3));
        var pos = tv.GetVisualPosition(new TextViewPosition(t.Line, t.Column + 1), VisualYPosition.LineTop);
        double x = pos.X - tv.ScrollOffset.X;
        if (x > tv.Bounds.Width - 40) _editor.ScrollToHorizontalOffset(Math.Max(0, pos.X - tv.Bounds.Width / 2));
        else if (t.Column < 40) _editor.ScrollToHorizontalOffset(0);
    }
}
