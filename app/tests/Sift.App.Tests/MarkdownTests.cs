using Sift.App.Markdown;
using Sift.App.Services;
using Sift.App.ViewModels;
using Xunit;

namespace Sift.App.Tests;

public class MarkdownTests
{
    private static string Plain(IReadOnlyList<MdInline> inl) =>
        string.Concat(inl.OfType<MdRun>().Select(r => r.Text));

    [Fact]
    public void Headings_have_levels()
    {
        var d = MarkdownParser.Parse("# One\n\n## Two\n\n###### Six\n");
        var h = d.Blocks.OfType<MdHeading>().ToList();
        Assert.Equal(new[] { 1, 2, 6 }, h.Select(x => x.Level));
        Assert.Equal("Two", Plain(h[1].Inlines));
    }

    [Fact]
    public void Inline_styles_are_recognised()
    {
        var d = MarkdownParser.Parse("a **b** *i* `c` ~~s~~ [l](http://x.y)\n");
        var runs = ((MdParagraph)d.Blocks[0]).Inlines.OfType<MdRun>().ToList();
        Assert.Contains(runs, r => r.Text == "b" && r.Style.HasFlag(RunStyle.Bold));
        Assert.Contains(runs, r => r.Text == "i" && r.Style.HasFlag(RunStyle.Italic));
        Assert.Contains(runs, r => r.Text == "c" && r.Style.HasFlag(RunStyle.Code));
        Assert.Contains(runs, r => r.Text == "s" && r.Style.HasFlag(RunStyle.Strike));
        Assert.Contains(runs, r => r.Text == "l" && r.Url == "http://x.y" && r.Style.HasFlag(RunStyle.Link));
    }

    [Fact]
    public void Lists_ordered_unordered_and_tasks()
    {
        var d = MarkdownParser.Parse("- a\n- b\n\n3. x\n4. y\n\n- [ ] todo\n- [x] done\n");
        var lists = d.Blocks.OfType<MdList>().ToList();
        Assert.Equal(3, lists.Count);
        Assert.False(lists[0].Ordered);
        Assert.True(lists[1].Ordered);
        Assert.Equal(3, lists[1].Start);
        Assert.Equal(new bool?[] { false, true }, lists[2].Items.Select(i => i.Checked));
        Assert.All(lists[0].Items, i => Assert.Null(i.Checked));
    }

    [Fact]
    public void Tables_have_header_and_alignment()
    {
        var d = MarkdownParser.Parse("| A | B |\n|:--|--:|\n| 1 | 2 |\n");
        var t = Assert.IsType<MdTable>(d.Blocks[0]);
        Assert.True(t.HasHeader);
        Assert.Equal(2, t.Rows.Count);
        Assert.Equal("1", Plain(t.Rows[1][0].Inlines));
        Assert.Equal(2, t.Alignments.Count);
        Assert.NotEqual(t.Alignments[0], t.Alignments[1]);
    }

    [Fact]
    public void Quote_contains_blocks()
    {
        var d = MarkdownParser.Parse("> quoted\n> more\n");
        var q = Assert.IsType<MdQuote>(d.Blocks[0]);
        Assert.IsType<MdParagraph>(q.Blocks[0]);
    }

    [Fact]
    public void Rule_and_image_blocks()
    {
        var d = MarkdownParser.Parse("---\n\n![alt](img/a.png)\n");
        Assert.Contains(d.Blocks, b => b is MdRule);
        var img = d.Blocks.OfType<MdImageBlock>().Single();
        Assert.Equal("img/a.png", img.Url);
        Assert.Equal("alt", img.Alt);
    }

    [Fact]
    public void Fenced_code_gets_language_tokens()
    {
        var d = MarkdownParser.Parse("```python\ndef f():\n    return 1\n```\n");
        var c = Assert.IsType<MdCodeBlock>(d.Blocks[0]);
        Assert.Equal("python", c.Language);
        Assert.Equal(2, c.Lines.Count);
        Assert.Equal("def f():", c.Lines[0].Text);
        Assert.NotEmpty(c.Lines[0].Tokens);
    }

    [Fact]
    public void Code_block_without_language_has_no_crash()
    {
        var d = MarkdownParser.Parse("```\nplain\n```\n");
        var c = Assert.IsType<MdCodeBlock>(d.Blocks[0]);
        Assert.Single(c.Lines);
    }

    [Fact]
    public void Run_source_offsets_point_at_the_text()
    {
        const string src = "# Title\n\nhello **world** here\n";
        var d = MarkdownParser.Parse(src);
        var p = (MdParagraph)d.Blocks[1];
        foreach (var r in p.Inlines.OfType<MdRun>())
            Assert.Equal(r.Text, src.Substring(r.SrcStart, r.Text.Length));
    }

    [Fact]
    public void Offset_and_BlockIndexForLine()
    {
        var d = MarkdownParser.Parse("# A\n\ntext\n\n- x\n");
        Assert.Equal(0, d.BlockIndexForLine(1));
        Assert.Equal(1, d.BlockIndexForLine(3));
        Assert.Equal(2, d.BlockIndexForLine(5));
        Assert.Equal(d.LineStarts[2] + 1, d.Offset(3, 1));
    }

    [Fact]
    public void ForRange_clips_matches_and_marks_target()
    {
        var m = new List<(int, int)> { (2, 5), (10, 14), (30, 35) };
        var r = MarkdownHighlights.ForRange(0, 12, m, (10, 14));
        Assert.Equal(2, r.Count);
        Assert.Equal(new MarkdownHighlights.Piece(2, 3, false), r[0]);
        Assert.Equal(new MarkdownHighlights.Piece(10, 2, true), r[1]);
        Assert.Empty(MarkdownHighlights.ForRange(20, 5, m, null));
        Assert.Empty(MarkdownHighlights.ForRange(-1, 5, m, null));
    }

    [Fact]
    public void ToSourceRanges_maps_line_spans_and_sorts()
    {
        var d = MarkdownParser.Parse("ab\ncd\n");
        var r = MarkdownHighlights.ToSourceRanges(d, new[] { new LineSpan(2, 1, 1), new LineSpan(1, 0, 2), new LineSpan(1, 0, 0) });
        Assert.Equal(new[] { (0, 2), (4, 5) }, r);
    }

    [Theory]
    [InlineData("a.md", true)]
    [InlineData("A.MARKDOWN", true)]
    [InlineData("x.mdx", true)]
    [InlineData("x.txt", false)]
    [InlineData("md", false)]
    public void IsMarkdownPath(string p, bool expected) => Assert.Equal(expected, PreviewViewModel.IsMarkdownPath(p));

    [Fact]
    public void Empty_and_weird_input_parse()
    {
        Assert.Empty(MarkdownParser.Parse("").Blocks);
        Assert.NotNull(MarkdownParser.Parse("\r\n\r\n* \n| |\n"));
    }
}
