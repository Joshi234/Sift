using System.Text.RegularExpressions;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Sift.App.Highlighting;

namespace Sift.App.Markdown;

[Flags]
public enum RunStyle { None = 0, Bold = 1, Italic = 2, Code = 4, Strike = 8, Link = 16 }

/// <summary>Inline content of a block.</summary>
public abstract record MdInline;

/// <summary>
/// A run of text. <see cref="SrcStart"/> is the offset of its first character in the Markdown source, or -1
/// when the rendered text is not a 1:1 copy of the source (entities, escapes) - such runs can't carry match highlights.
/// </summary>
public sealed record MdRun(string Text, RunStyle Style, string? Url, int SrcStart) : MdInline;
public sealed record MdLineBreak(bool Hard) : MdInline;
public sealed record MdImageInline(string Url, string Alt) : MdInline;

public abstract record MdBlock(int Line);

public sealed record MdHeading(int Level, IReadOnlyList<MdInline> Inlines, int Line) : MdBlock(Line);
public sealed record MdParagraph(IReadOnlyList<MdInline> Inlines, int Line) : MdBlock(Line);
public sealed record MdRule(int Line) : MdBlock(Line);
public sealed record MdQuote(IReadOnlyList<MdBlock> Blocks, int Line) : MdBlock(Line);

/// <summary>One line of a code block with colored tokens; <see cref="SrcStart"/> = source offset of its first character.</summary>
public sealed record MdCodeLine(string Text, int SrcStart, IReadOnlyList<Tok> Tokens);
public sealed record MdCodeBlock(string Language, IReadOnlyList<MdCodeLine> Lines, int Line) : MdBlock(Line);

/// <summary><see cref="Checked"/> is null for ordinary items, true/false for task list items.</summary>
public sealed record MdListItem(IReadOnlyList<MdBlock> Blocks, bool? Checked);
public sealed record MdList(bool Ordered, int Start, IReadOnlyList<MdListItem> Items, int Line) : MdBlock(Line);

public sealed record MdTableCell(IReadOnlyList<MdInline> Inlines);
public sealed record MdTable(IReadOnlyList<IReadOnlyList<MdTableCell>> Rows, bool HasHeader, IReadOnlyList<int> Alignments, int Line) : MdBlock(Line);

public sealed record MdImageBlock(string Url, string Alt, int Line) : MdBlock(Line);

/// <summary>A parsed Markdown file ready to be turned into controls.</summary>
public sealed class MdDocument
{
    public MdDocument(IReadOnlyList<MdBlock> blocks, int[] lineStarts, int lineCount)
    {
        Blocks = blocks; LineStarts = lineStarts; LineCount = lineCount;
    }
    public IReadOnlyList<MdBlock> Blocks { get; }
    public int[] LineStarts { get; }
    public int LineCount { get; }

    /// <summary>Source offset of (1-based line, 0-based column).</summary>
    public int Offset(int line, int column)
    {
        int i = Math.Clamp(line - 1, 0, LineStarts.Length - 1);
        return LineStarts[i] + column;
    }

    /// <summary>Index of the top-level block that contains a (1-based) source line.</summary>
    public int BlockIndexForLine(int line)
    {
        int zero = line - 1, best = 0;
        for (int i = 0; i < Blocks.Count; i++)
        {
            if (Blocks[i].Line <= zero) best = i; else break;
        }
        return best;
    }
}

public static class MarkdownParser
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .UsePreciseSourceLocation()
        .Build();

    private static readonly Regex HtmlImg = new(@"<img\b[^>]*?\bsrc\s*=\s*[""']([^""']+)[""'][^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex HtmlTag = new(@"<[^>]+>", RegexOptions.CultureInvariant);

    public static MdDocument Parse(string text)
    {
        var starts = new List<int> { 0 };
        for (int i = 0; i < text.Length; i++) if (text[i] == '\n') starts.Add(i + 1);
        var doc = Markdig.Markdown.Parse(text, Pipeline);
        var blocks = new List<MdBlock>();
        foreach (var b in doc) Convert(b, text, blocks);
        return new MdDocument(blocks, starts.ToArray(), starts.Count);
    }

    private static void Convert(Block block, string source, List<MdBlock> into)
    {
        switch (block)
        {
            case HeadingBlock h:
                into.Add(new MdHeading(Math.Clamp(h.Level, 1, 6), Inlines(h.Inline, source), h.Line));
                break;
            case ParagraphBlock p:
            {
                var inl = Inlines(p.Inline, source);
                if (inl.Count == 1 && inl[0] is MdImageInline img)
                    into.Add(new MdImageBlock(img.Url, img.Alt, p.Line));
                else into.Add(new MdParagraph(inl, p.Line));
                break;
            }
            case FencedCodeBlock f:
                into.Add(CodeBlock(f, f.Info ?? "", source));
                break;
            case CodeBlock c:
                into.Add(CodeBlock(c, "", source));
                break;
            case QuoteBlock q:
            {
                var inner = new List<MdBlock>();
                foreach (var child in q) Convert(child, source, inner);
                into.Add(new MdQuote(inner, q.Line));
                break;
            }
            case ListBlock l:
                into.Add(List(l, source));
                break;
            case ThematicBreakBlock t:
                into.Add(new MdRule(t.Line));
                break;
            case Table t:
                into.Add(Table(t, source));
                break;
            case HtmlBlock html:
                HtmlToBlocks(html, source, into);
                break;
            case ContainerBlock container:
                foreach (var child in container) Convert(child, source, into);
                break;
            case LeafBlock leaf when leaf.Inline is not null:
                into.Add(new MdParagraph(Inlines(leaf.Inline, source), leaf.Line));
                break;
        }
    }

    private static void HtmlToBlocks(HtmlBlock html, string source, List<MdBlock> into)
    {
        string raw = html.Lines.ToString();
        foreach (Match m in HtmlImg.Matches(raw)) into.Add(new MdImageBlock(m.Groups[1].Value, "", html.Line));
        string plain = System.Net.WebUtility.HtmlDecode(HtmlTag.Replace(raw, "")).Trim();
        if (plain.Length > 0)
            into.Add(new MdParagraph(new MdInline[] { new MdRun(plain, RunStyle.None, null, -1) }, html.Line));
    }


    private static MdCodeBlock CodeBlock(LeafBlock block, string info, string source)
    {
        string lang = info.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        var lexer = Languages.ForLanguage(lang);
        var lines = new List<MdCodeLine>();
        int state = 0;
        var group = block.Lines;
        for (int i = 0; i < group.Count; i++)
        {
            var sl = group.Lines[i];
            string t = sl.Slice.ToString().TrimEnd('\r', '\n');
            var (tokens, next) = lexer.Tokenize(t, state);
            state = next;
            lines.Add(new MdCodeLine(t, sl.Slice.Start, tokens));
        }
        return new MdCodeBlock(lang, lines, block.Line);
    }

    private static MdList List(ListBlock l, string source)
    {
        var items = new List<MdListItem>();
        foreach (var child in l)
        {
            if (child is not ListItemBlock item) continue;
            bool? check = null;
            var blocks = new List<MdBlock>();
            foreach (var b in item)
            {
                if (check is null && b is ParagraphBlock pb && pb.Inline?.FirstChild is TaskList tl)
                {
                    check = tl.Checked;
                }
                Convert(b, source, blocks);
            }
            items.Add(new MdListItem(blocks, check));
        }
        int start = int.TryParse(l.OrderedStart, out var s) ? s : 1;
        return new MdList(l.IsOrdered, start, items, l.Line);
    }

    private static MdTable Table(Table t, string source)
    {
        var rows = new List<IReadOnlyList<MdTableCell>>();
        bool header = false;
        foreach (var rowObj in t)
        {
            if (rowObj is not TableRow row) continue;
            if (row.IsHeader) header = true;
            var cells = new List<MdTableCell>();
            foreach (var cellObj in row)
            {
                if (cellObj is not TableCell cell) continue;
                var inl = new List<MdInline>();
                foreach (var b in cell)
                    if (b is ParagraphBlock p) inl.AddRange(Inlines(p.Inline, source));
                cells.Add(new MdTableCell(inl));
            }
            rows.Add(cells);
        }
        var aligns = t.ColumnDefinitions.Select(c => c.Alignment switch
        {
            TableColumnAlign.Center => 1,
            TableColumnAlign.Right => 2,
            _ => 0,
        }).ToList();
        return new MdTable(rows, header, aligns, t.Line);
    }

    // ------------------------------------------------------------------ inlines

    private static IReadOnlyList<MdInline> Inlines(ContainerInline? container, string source)
    {
        var list = new List<MdInline>();
        if (container is not null) Walk(container, RunStyle.None, null, source, list);
        return list;
    }

    private static void Walk(ContainerInline container, RunStyle style, string? url, string source, List<MdInline> into)
    {
        for (var node = container.FirstChild; node is not null; node = node.NextSibling)
        {
            switch (node)
            {
                case TaskList:
                    break;
                case LiteralInline lit:
                {
                    string text = lit.Content.ToString();
                    int span = lit.Span.IsEmpty ? -1 : lit.Span.End - lit.Span.Start + 1;
                    int src = span == text.Length ? lit.Span.Start : -1;
                    if (text.Length > 0) into.Add(new MdRun(text, style | (url is null ? 0 : RunStyle.Link), url, src));
                    break;
                }
                case CodeInline code:
                {
                    int src = -1;
                    int delim = code.DelimiterCount;
                    if (!code.Span.IsEmpty && code.Span.End - code.Span.Start + 1 == code.Content.Length + 2 * delim) src = code.Span.Start + delim;
                    into.Add(new MdRun(code.Content, style | RunStyle.Code | (url is null ? 0 : RunStyle.Link), url, src));
                    break;
                }
                case EmphasisInline em:
                {
                    var s = style;
                    if (em.DelimiterChar is '~') s |= RunStyle.Strike;
                    else if (em.DelimiterCount >= 2) s |= RunStyle.Bold;
                    else s |= RunStyle.Italic;
                    Walk(em, s, url, source, into);
                    break;
                }
                case LinkInline link when link.IsImage:
                {
                    var alt = new List<MdInline>();
                    Walk(link, style, null, source, alt);
                    string altText = string.Concat(alt.OfType<MdRun>().Select(r => r.Text));
                    into.Add(new MdImageInline(link.Url ?? "", altText));
                    break;
                }
                case LinkInline link:
                    Walk(link, style, link.Url, source, into);
                    break;
                case AutolinkInline auto:
                    into.Add(new MdRun(auto.Url, style | RunStyle.Link, auto.Url, -1));
                    break;
                case LineBreakInline lb:
                    into.Add(new MdLineBreak(lb.IsHard));
                    break;
                case HtmlEntityInline ent:
                    into.Add(new MdRun(ent.Transcoded.ToString(), style, url, -1));
                    break;
                case HtmlInline:
                    break;
                case ContainerInline inner:
                    Walk(inner, style, url, source, into);
                    break;
            }
        }
    }
}

/// <summary>Which parts of a run are search matches (offsets local to the run's text).</summary>
public static class MarkdownHighlights
{
    public readonly record struct Piece(int Start, int Length, bool IsTarget);

    /// <summary>
    /// Intersect source-offset matches with a run that starts at <paramref name="srcStart"/> and has
    /// <paramref name="length"/> characters. <paramref name="matches"/> are [start,end) source offsets.
    /// </summary>
    public static List<Piece> ForRange(int srcStart, int length, IReadOnlyList<(int Start, int End)> matches, (int Start, int End)? target)
    {
        var result = new List<Piece>();
        if (srcStart < 0 || length <= 0) return result;
        int runEnd = srcStart + length;
        foreach (var (s, e) in matches)
        {
            if (e <= srcStart) continue;
            if (s >= runEnd) break;
            int a = Math.Max(s, srcStart), b = Math.Min(e, runEnd);
            if (b > a)
            {
                bool isTarget = target is { } t && t.Start == s && t.End == e;
                result.Add(new Piece(a - srcStart, b - a, isTarget));
            }
        }
        return result;
    }

    /// <summary>Convert preview line spans to sorted source-offset ranges.</summary>
    public static List<(int Start, int End)> ToSourceRanges(MdDocument doc, IEnumerable<Services.LineSpan> spans)
    {
        var list = new List<(int, int)>();
        foreach (var sp in spans)
        {
            if (sp.Length <= 0) continue;
            int s = doc.Offset(sp.Line, sp.Column);
            list.Add((s, s + sp.Length));
        }
        list.Sort();
        return list;
    }
}
