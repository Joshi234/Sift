using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Sift.App.Highlighting;
using Sift.App.Models;
using Sift.App.Theme;

namespace Sift.App.Views;

/// <summary>
/// One row of the results list, drawn directly (no control tree per row): a file header (chevron, name, folder,
/// match-count pill) or a matching line (line number, syntax-colored text, HIT_BG behind the matches).
/// </summary>
public sealed class ResultRowView : Control
{
    public const double RowHeight = 24;
    public const double Indent = 16;
    public const double Gutter = 44;

    public static readonly StyledProperty<ResultRow?> RowProperty =
        AvaloniaProperty.Register<ResultRowView, ResultRow?>(nameof(Row));

    private static readonly Typeface Mono = new(Palette.MonoFont);
    private static readonly Typeface Ui = new(Palette.UiFont);
    private static readonly Typeface UiBold = new(Palette.UiFont, FontStyle.Normal, FontWeight.SemiBold);
    private static readonly Typeface MonoItalic = new(Palette.MonoFont, FontStyle.Italic);
    private static readonly IBrush PillBrush = Palette.B(Palette.Raised);
    private static readonly Geometry ChevronRight = Geometry.Parse("M3,1 L8,6 L3,11");
    private static readonly Geometry ChevronDown = Geometry.Parse("M1,3 L6,8 L11,3");

    static ResultRowView()
    {
        AffectsRender<ResultRowView>(RowProperty);
        AffectsMeasure<ResultRowView>(RowProperty);
    }

    public ResultRowView() => ClipToBounds = true;

    public ResultRow? Row
    {
        get => GetValue(RowProperty);
        set => SetValue(RowProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 200 : availableSize.Width, RowHeight);

    private static FormattedText Text(string s, Typeface tf, double size, IBrush brush) =>
        new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, size, brush);

    public override void Render(DrawingContext ctx)
    {
        base.Render(ctx);
        var row = Row;
        if (row is null) return;
        if (row.IsFile) DrawFile(ctx, row);
        else DrawHit(ctx, row);
    }

    private void DrawFile(DrawingContext ctx, ResultRow row)
    {
        var f = row.File;
        double w = Bounds.Width, cy = RowHeight / 2;
        // chevron
        var chev = f.Expanded ? ChevronDown : ChevronRight;
        using (ctx.PushTransform(Matrix.CreateTranslation(f.Expanded ? 4 : 6, cy - 6)))
            ctx.DrawGeometry(null, new Pen(Palette.FaintBrush, 1.4, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), chev);

        // count pill on the right
        string count = Formatting.N(f.Matches);
        var pillText = Text(count, Ui, 11.3, Palette.DimBrush);
        double pw = pillText.Width + 14;
        var pill = new Rect(w - 10 - pw, cy - 9, pw, 18);
        ctx.DrawRectangle(PillBrush, null, pill, 9, 9);
        ctx.DrawText(pillText, new Point(pill.X + 7, cy - pillText.Height / 2));

        double x = 22;
        double avail = pill.X - 10 - x;
        if (avail < 20) return;
        var name = Text(f.Name, UiBold, 12.67, Palette.BrightBrush);
        name.MaxTextWidth = avail;
        name.MaxLineCount = 1;
        name.Trimming = TextTrimming.CharacterEllipsis;
        ctx.DrawText(name, new Point(x, cy - name.Height / 2));
        x += name.Width + 8;
        avail = pill.X - 10 - x;
        if (f.Folder.Length > 0 && avail > 30)
        {
            var folder = Text(f.Folder, Ui, 12.67, Palette.FaintBrush);
            folder.MaxTextWidth = avail;
            folder.MaxLineCount = 1;
            folder.Trimming = TextTrimming.CharacterEllipsis;
            ctx.DrawText(folder, new Point(x, cy - folder.Height / 2));
        }
    }

    private void DrawHit(DrawingContext ctx, ResultRow row)
    {
        var hit = row.Hit!;
        double cy = RowHeight / 2;
        double left = Indent;
        string raw = hit.Text;

        // tabs -> 4 spaces, spans remapped
        string text = raw;
        var spans = hit.Spans;
        if (raw.Contains('\t'))
        {
            spans = spans.Select(s => new[] { Remap(raw, s[0]), Remap(raw, s[1]) }).ToArray();
            text = raw.Replace("\t", "    ");
        }

        var num = Text(hit.Line.ToString(CultureInfo.InvariantCulture), Mono, 12.67, Palette.GutterBrush);
        ctx.DrawText(num, new Point(left + Gutter - 10 - num.Width, cy - num.Height / 2));
        if (text.Length == 0) return;

        double x0 = left + Gutter;
        double right = Bounds.Width - 8;
        double avail = right - x0;
        if (avail < 10) return;

        var ft = Text(text, Mono, 12.67, Palette.TextBrush);
        foreach (var t in Tokens(row, text))
        {
            if (t.End > text.Length || t.Start >= t.End) continue;
            ft.SetForegroundBrush(Palette.TokenBrush(t.Type), t.Start, t.End - t.Start);
            if (TokenColors.Italic.Contains(t.Type)) ft.SetFontStyle(FontStyle.Italic, t.Start, t.End - t.Start);
        }

        // match backgrounds first
        foreach (var sp in spans)
        {
            if (sp.Length < 2 || sp[0] < 0 || sp[1] <= sp[0] || sp[1] > text.Length) continue;
            var geo = ft.BuildHighlightGeometry(new Point(x0, cy - ft.Height / 2), sp[0], sp[1] - sp[0]);
            if (geo is null) continue;
            var b = geo.Bounds;
            if (b.X >= right) break;
            double xb = Math.Min(right, b.Right);
            ctx.DrawRectangle(Palette.HitBgBrush, null, new Rect(b.X - 1, 3, xb - b.X + 2, RowHeight - 6), 3, 3);
        }
        ft.MaxTextWidth = avail;
        ft.MaxLineCount = 1;
        ft.Trimming = TextTrimming.CharacterEllipsis;
        ctx.DrawText(ft, new Point(x0, cy - ft.Height / 2));
    }

    private static int Remap(string text, int index)
    {
        index = Math.Clamp(index, 0, text.Length);
        int tabs = 0;
        for (int i = 0; i < index; i++) if (text[i] == '\t') tabs++;
        return index + 3 * tabs;
    }

    private static IReadOnlyList<Tok> Tokens(ResultRow row, string text) =>
        row.File.Lexer.Tokenize(text, 0).Tokens;
}
