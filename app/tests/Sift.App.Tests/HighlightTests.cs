using System.Text.RegularExpressions;
using Sift.App.Highlighting;
using Xunit;

namespace Sift.App.Tests;

public class HighlightTests
{
    /// <summary>text of token -> type, plus the final state (like toks() in the Sift 1 highlight tests).</summary>
    private static (Dictionary<string, string> Tokens, int State) Toks(ILexer lexer, string text, int state = 0)
    {
        var (list, st) = lexer.Tokenize(text, state);
        var d = new Dictionary<string, string>();
        foreach (var t in list) d[text.Substring(t.Start, t.End - t.Start)] = t.Type;
        return (d, st);
    }

    // ---- ported from the Sift 1 highlight tests ------------------------------------------------

    [Fact]
    public void CSharp()
    {
        var (t, _) = Toks(Languages.CSharp, "public async Task<int> Load(string path) { var s = $\"x {path}\"; // done");
        Assert.Equal("keyword", t["public"]);
        Assert.Equal("type", t["Task"]);
        Assert.Equal("storage", t["int"]);
        Assert.Equal("function", t["Load"]);
        Assert.Equal("string", t["$\"x {path}\""]);
        Assert.Equal("comment", t["// done"]);

        var (_, st) = Toks(Languages.CSharp, "var v = @\"multi");
        Assert.NotEqual(0, st);                                   // verbatim string continues
        (t, st) = Toks(Languages.CSharp, "line \"\" still\"; int x = 1;", st);
        Assert.Equal(0, st);
        Assert.Equal("string", t["line \"\" still\""]);
        Assert.Equal("number", t["1"]);

        (_, st) = Toks(Languages.CSharp, "/* open");
        (t, st) = Toks(Languages.CSharp, "still */ return;", st);
        Assert.Equal("comment", t["still */"]);
        Assert.Equal("keyword", t["return"]);
        Assert.Equal(0, st);
    }

    [Fact]
    public void TypeScript()
    {
        var (t, st) = Toks(Languages.TypeScript, "const t = `a ${b}");
        Assert.Equal("keyword", t["const"]);
        Assert.NotEqual(0, st);
        (t, st) = Toks(Languages.TypeScript, "c`; console.log(null);", st);
        Assert.Equal("string", t["c`"]);
        Assert.Equal("function", t["log"]);
        Assert.Equal("constant", t["null"]);
        Assert.Equal(0, st);
    }

    [Fact]
    public void Html()
    {
        var (t, st) = Toks(Languages.Html, "<div class=\"a\">x &amp; y<!-- c");
        Assert.Equal("tag", t["div"]);
        Assert.Equal("attr", t["class"]);
        Assert.Equal("string", t["\"a\""]);
        Assert.Equal("constant", t["&amp;"]);
        Assert.Equal(1, st);
        (_, st) = Toks(Languages.Html, "--> <script>let a = 1;", st);
        Assert.True(st >= 1000);                                  // inside script body
        (t, st) = Toks(Languages.Html, "a = 2;</script><p>", st);
        Assert.Equal(0, st);
        Assert.Equal("tag", t["p"]);
    }

    [Fact]
    public void Sql()
    {
        var (t, _) = Toks(Languages.Sql, "select COUNT(*) from Users where name like N'%x%' and @id = 5 -- c");
        Assert.Equal("keyword", t["select"]);
        Assert.Equal("builtin", t["COUNT"]);
        Assert.Equal("string", t["N'%x%'"]);
        Assert.Equal("variable", t["@id"]);
        Assert.Equal("comment", t["-- c"]);
    }

    [Fact]
    public void Lookup_by_path()
    {
        Assert.Same(Languages.CSharp, Languages.ForPath("a/B.CS"));
        Assert.Same(Languages.TypeScript, Languages.ForPath("x.tsx"));
        Assert.Same(Languages.Sql, Languages.ForPath("q.sql"));
        Assert.Same(Languages.Html, Languages.ForPath("App.xaml"));
    }

    // ---- lookup tables ---------------------------------------------------------------------------

    [Theory]
    [InlineData("a.cs", "C#")]
    [InlineData("b.csx", "C#")]
    [InlineData("a.js", "TypeScript")]
    [InlineData("a.jsx", "TypeScript")]
    [InlineData("a.mjs", "TypeScript")]
    [InlineData("a.vue", "TypeScript")]
    [InlineData("a.html", "HTML")]
    [InlineData("a.xml", "HTML")]
    [InlineData("a.csproj", "HTML")]
    [InlineData("a.axaml", "HTML")]
    [InlineData("a.svg", "HTML")]
    [InlineData("a.cshtml", "HTML")]
    [InlineData("a.sql", "SQL")]
    [InlineData("a.py", "Python")]
    [InlineData("a.pyi", "Python")]
    [InlineData("a.json", "JSON")]
    [InlineData("a.jsonc", "JSON")]
    [InlineData("a.css", "CSS")]
    [InlineData("a.scss", "CSS")]
    [InlineData("a.yaml", "YAML")]
    [InlineData("a.yml", "YAML")]
    [InlineData("a.toml", "INI")]
    [InlineData("a.ini", "INI")]
    [InlineData("a.sh", "Shell")]
    [InlineData("a.ps1", "Shell")]
    [InlineData("a.bat", "Shell")]
    [InlineData("Dockerfile", "Shell")]
    [InlineData("Makefile", "Shell")]
    [InlineData("CMakeLists.txt", "Shell")]
    [InlineData("a.md", "Markdown")]
    [InlineData("a.mdx", "Markdown")]
    [InlineData("a.c", "C-like")]
    [InlineData("a.cpp", "C-like")]
    [InlineData("a.java", "C-like")]
    [InlineData("a.go", "C-like")]
    [InlineData("a.rs", "C-like")]
    [InlineData("a.kt", "C-like")]
    [InlineData("a.swift", "C-like")]
    [InlineData("a.php", "C-like")]
    [InlineData("a.hlsl", "C-like")]
    [InlineData("a.txt", "Plain text")]
    [InlineData("noext", "Plain text")]
    [InlineData(@"C:\dir.with.dots\readme", "Plain text")]
    public void Every_extension_maps_to_its_lexer(string path, string name) =>
        Assert.Equal(name, Languages.ForPath(path).Name);

    [Theory]
    [InlineData("cs", "C#")]
    [InlineData("csharp", "C#")]
    [InlineData("js", "TypeScript")]
    [InlineData("typescript", "TypeScript")]
    [InlineData("json", "JSON")]
    [InlineData("xml", "HTML")]
    [InlineData("sql", "SQL")]
    [InlineData("python", "Python")]
    [InlineData("yaml", "YAML")]
    [InlineData("bash", "Shell")]
    [InlineData("rust", "C-like")]
    [InlineData("CS", "C#")]
    [InlineData(" cs ", "C#")]
    [InlineData("klingon", "Plain text")]
    [InlineData("", "Plain text")]
    [InlineData(null, "Plain text")]
    public void Fence_languages_resolve(string? lang, string name) => Assert.Equal(name, Languages.ForLanguage(lang).Name);

    // ---- colors ---------------------------------------------------------------------------------

    private static readonly Dictionary<string, string> OneDarkColors = new()
    {
        ["text"] = "#abb2bf", ["comment"] = "#7f848e", ["keyword"] = "#c678dd", ["storage"] = "#c678dd",
        ["constant"] = "#d19a66", ["number"] = "#d19a66", ["string"] = "#98c379", ["escape"] = "#56b6c2",
        ["function"] = "#61afef", ["type"] = "#e5c07b", ["property"] = "#e06c75", ["variable"] = "#e06c75",
        ["operator"] = "#56b6c2", ["punct"] = "#abb2bf", ["tag"] = "#e06c75", ["attr"] = "#d19a66",
        ["preproc"] = "#c678dd", ["builtin"] = "#56b6c2", ["key"] = "#e06c75", ["selclass"] = "#d19a66",
        ["selid"] = "#61afef", ["heading"] = "#e06c75", ["bold"] = "#d19a66", ["italic"] = "#c678dd",
        ["link"] = "#61afef", ["code"] = "#98c379", ["listmark"] = "#e06c75", ["quote"] = "#7f848e",
    };

    [Fact]
    public void Token_color_table_equals_the_One_Dark_Pro_table()
    {
        Assert.Equal(OneDarkColors.OrderBy(kv => kv.Key), TokenColors.Hex.OrderBy(kv => kv.Key));
        Assert.Equal(new[] { "comment", "italic", "quote" }, TokenColors.Italic.OrderBy(x => x));
        Assert.Equal(new[] { "bold", "heading" }, TokenColors.Bold.OrderBy(x => x));
    }

    [Fact]
    public void Palette_brushes_use_the_same_hex_values()
    {
        foreach (var (k, v) in TokenColors.Hex)
            Assert.Equal(Avalonia.Media.Color.Parse(v), ((Avalonia.Media.ISolidColorBrush)Theme.Palette.TokenBrush(k)).Color);
    }

    [Theory]
    [InlineData("C#", "public class Foo { }", "public", "#c678dd")]
    [InlineData("C#", "var x = \"s\";", "\"s\"", "#98c379")]
    [InlineData("C#", "int n = 42;", "42", "#d19a66")]
    [InlineData("C#", "// note", "// note", "#7f848e")]
    [InlineData("C#", "Foo.Bar();", "Bar", "#61afef")]
    [InlineData("C#", "#region x", "#region x", "#c678dd")]
    [InlineData("TypeScript", "const a = 1;", "const", "#c678dd")]
    [InlineData("TypeScript", "x => y", "=>", "#c678dd")]
    [InlineData("TypeScript", "@Component()", "@Component", "#61afef")]
    [InlineData("Python", "def f(): pass", "def", "#c678dd")]
    [InlineData("Python", "x = None", "None", "#d19a66")]
    [InlineData("Python", "print(1)", "print", "#56b6c2")]
    [InlineData("Python", "# c", "# c", "#7f848e")]
    [InlineData("JSON", "{\"a\": 1}", "\"a\"", "#e06c75")]
    [InlineData("JSON", "{\"a\": \"b\"}", "\"b\"", "#98c379")]
    [InlineData("JSON", "[true]", "true", "#d19a66")]
    [InlineData("HTML", "<div id=\"x\">", "div", "#e06c75")]
    [InlineData("HTML", "<div id=\"x\">", "id", "#d19a66")]
    [InlineData("HTML", "<div id=\"x\">", "\"x\"", "#98c379")]
    [InlineData("HTML", "<?xml version=\"1.0\"?>", "<?xml version=\"1.0\"?>", "#c678dd")]
    [InlineData("HTML", "<!DOCTYPE html>", "<!DOCTYPE html>", "#c678dd")]
    [InlineData("CSS", ".cls { color: red; }", ".cls", "#d19a66")]
    [InlineData("CSS", "#main { }", "#main", "#61afef")]
    [InlineData("CSS", "a { margin: 10px; }", "10px", "#d19a66")]
    [InlineData("CSS", "@media x", "@media", "#c678dd")]
    [InlineData("SQL", "SELECT 1", "SELECT", "#c678dd")]
    [InlineData("SQL", "x int", "int", "#c678dd")]
    [InlineData("YAML", "name: value", "name", "#e06c75")]
    [InlineData("YAML", "a: true", "true", "#d19a66")]
    [InlineData("YAML", "# c", "# c", "#7f848e")]
    [InlineData("INI", "[section]", "[section]", "#e5c07b")]
    [InlineData("INI", "key = 1", "key", "#e06c75")]
    [InlineData("Shell", "echo $HOME", "$HOME", "#e06c75")]
    [InlineData("Shell", "echo hi", "echo", "#c678dd")]
    [InlineData("Markdown", "# Title", "# Title", "#e06c75")]
    [InlineData("Markdown", "- item", "-", "#e06c75")]
    [InlineData("Markdown", "see `code` here", "`code`", "#98c379")]
    [InlineData("Markdown", "a **bold** b", "**bold**", "#d19a66")]
    [InlineData("Markdown", "a *it* b", "*it*", "#c678dd")]
    [InlineData("Markdown", "[t](http://x)", "[t](http://x)", "#61afef")]
    [InlineData("Markdown", "> quote", "> quote", "#7f848e")]
    [InlineData("C-like", "int x = 3;", "int", "#c678dd")]
    [InlineData("C-like", "#include <a.h>", "#include <a.h>", "#c678dd")]
    [InlineData("C-like", "return nullptr;", "nullptr", "#d19a66")]
    public void Token_gets_the_one_dark_pro_color(string language, string text, string token, string hex)
    {
        var lexer = Lexer(language);
        var (list, _) = lexer.Tokenize(text, 0);
        var tok = list.FirstOrDefault(t => text.Substring(t.Start, t.End - t.Start) == token);
        Assert.True(tok != default, $"no token '{token}' in: {string.Join(" | ", list.Select(t => text[t.Start..t.End] + ":" + t.Type))}");
        Assert.Equal(hex, TokenColors.HexFor(tok.Type));
    }

    private static ILexer Lexer(string name) => name switch
    {
        "C#" => Languages.CSharp, "TypeScript" => Languages.TypeScript, "Python" => Languages.Python,
        "JSON" => Languages.Json, "HTML" => Languages.Html, "CSS" => Languages.Css, "SQL" => Languages.Sql,
        "YAML" => Languages.Yaml, "INI" => Languages.Ini, "Shell" => Languages.Shell,
        "Markdown" => Languages.MarkdownSource, "C-like" => Languages.CLike, _ => throw new ArgumentException(name),
    };

    [Fact]
    public void Unknown_token_types_fall_back_to_the_text_color() =>
        Assert.Equal("#abb2bf", TokenColors.HexFor("nonsense"));

    [Fact]
    public void Italic_and_bold_token_sets_match_the_python_ones()
    {
        Assert.Contains("comment", TokenColors.Italic);
        Assert.Contains("quote", TokenColors.Italic);
        Assert.DoesNotContain("string", TokenColors.Italic);
        Assert.Contains("heading", TokenColors.Bold);
    }

    // ---- multi-line state ------------------------------------------------------------------------

    [Fact]
    public void CSharp_block_comment_spans_three_lines()
    {
        var lines = LineStates.TokenizeAll(Languages.CSharp, "int a; /* start\nmiddle\nend */ int b;");
        Assert.Contains(lines[0], t => t.Type == "comment");
        Assert.Equal(new Tok(0, 6, "comment"), lines[1].Single());
        Assert.Contains(lines[2], t => t.Type == "comment" && t.End == 6);
        Assert.Contains(lines[2], t => t.Type == "storage");
    }

    [Fact]
    public void CSharp_raw_string_literal_spans_lines()
    {
        var (_, st) = Languages.CSharp.Tokenize("var s = \"\"\"");
        Assert.NotEqual(0, st);
        var (toks, st2) = Languages.CSharp.Tokenize("  hello \"quoted\" world", st);
        Assert.Equal(st, st2);
        Assert.Equal("string", toks.Single().Type);
        var (end, st3) = Languages.CSharp.Tokenize("\"\"\"; int x;", st2);
        Assert.Equal(0, st3);
        Assert.Equal("string", end[0].Type);
    }

    [Fact]
    public void CSharp_interpolated_verbatim_string_continues()
    {
        var (_, st) = Languages.CSharp.Tokenize("var q = $@\"select *");
        Assert.NotEqual(0, st);
        var (toks, st2) = Languages.CSharp.Tokenize("from t\";", st);
        Assert.Equal(0, st2);
        Assert.Equal("string", toks[0].Type);
    }

    [Fact]
    public void JavaScript_template_literal_spans_lines()
    {
        var lines = LineStates.TokenizeAll(Languages.TypeScript, "const s = `line1\nline2 ${x}\nline3`;");
        Assert.Contains(lines[0], t => t.Type == "string");
        Assert.Equal(new Tok(0, 10, "string"), lines[1].Single());
        Assert.Contains(lines[2], t => t.Type == "string" && t.End == 6);
    }

    [Fact]
    public void Python_docstring_spans_lines()
    {
        var lines = LineStates.TokenizeAll(Languages.Python, "def f():\n    \"\"\"doc\n    more\n    \"\"\"\n    return 1");
        Assert.Contains(lines[1], t => t.Type == "string");
        Assert.Equal("string", lines[2].Single().Type);
        Assert.Contains(lines[3], t => t.Type == "string");
        Assert.Contains(lines[4], t => t.Type == "keyword");
    }

    [Fact]
    public void Html_tag_spanning_lines_keeps_attribute_colors()
    {
        var lines = LineStates.TokenizeAll(Languages.Html, "<input\n   type=\"text\"\n   value=\"x\" />");
        Assert.Contains(lines[0], t => t.Type == "tag");
        Assert.Contains(lines[1], t => t.Type == "attr");
        Assert.Contains(lines[1], t => t.Type == "string");
        Assert.Contains(lines[2], t => t.Type == "attr");
        Assert.Contains(lines[2], t => t.Type == "punct" && t.End == 15);
    }

    [Fact]
    public void Html_script_block_is_colored_as_javascript()
    {
        var lines = LineStates.TokenizeAll(Languages.Html, "<script>\nconst a = 1; // hi\n</script>\n<p>x</p>");
        Assert.Contains(lines[1], t => t.Type == "keyword" && t.Start == 0);
        Assert.Contains(lines[1], t => t.Type == "number");
        Assert.Contains(lines[1], t => t.Type == "comment");
        Assert.Contains(lines[2], t => t.Type == "tag");
        Assert.Contains(lines[3], t => t.Type == "tag");
    }

    [Fact]
    public void Html_script_with_attributes_over_several_lines()
    {
        var lines = LineStates.TokenizeAll(Languages.Html, "<script\n  type=\"module\">\nlet x = 2;\n</script>");
        Assert.Contains(lines[1], t => t.Type == "attr");
        Assert.Contains(lines[2], t => t.Type == "keyword");
    }

    [Fact]
    public void Html_style_block_is_colored_as_css()
    {
        var lines = LineStates.TokenizeAll(Languages.Html, "<style>\n.a { color: #fff; }\n</style>");
        Assert.Contains(lines[1], t => t.Type == "selclass");
        Assert.Contains(lines[1], t => t.Type == "number");
        Assert.Contains(lines[2], t => t.Type == "tag");
    }

    [Fact]
    public void Html_comment_and_cdata_spanning_lines()
    {
        var lines = LineStates.TokenizeAll(Languages.Html, "<!-- a\nb\nc --><p/>");
        Assert.Equal("comment", lines[0][0].Type);
        Assert.Equal("comment", lines[1].Single().Type);
        Assert.Equal("comment", lines[2][0].Type);
        Assert.Contains(lines[2], t => t.Type == "tag");
    }

    [Fact]
    public void Razor_colors_at_expressions_but_plain_html_does_not()
    {
        Assert.Contains(Languages.Razor.Tokenize("@Model.Name").Tokens, t => t.Type == "keyword");
        Assert.DoesNotContain(Languages.Html.Tokenize("@Model.Name").Tokens, t => t.Type == "keyword");
    }

    [Fact]
    public void Self_closing_script_tag_does_not_enter_script_state()
    {
        var (_, st) = Languages.Html.Tokenize("<script src=\"a.js\"/>");
        Assert.Equal(0, st);
    }

    [Fact]
    public void Markdown_fenced_code_spans_lines()
    {
        var lines = LineStates.TokenizeAll(Languages.MarkdownSource, "text\n```cs\nvar x = 1;\n```\nafter **b**");
        Assert.Equal("code", lines[1].Single().Type);
        Assert.Equal("code", lines[2].Single().Type);
        Assert.Equal("code", lines[3].Single().Type);
        Assert.Contains(lines[4], t => t.Type == "bold");
    }

    [Fact]
    public void C_block_comment_spans_lines()
    {
        var lines = LineStates.TokenizeAll(Languages.CLike, "/* a\nb */ int x;");
        Assert.Equal("comment", lines[0].Single().Type);
        Assert.Contains(lines[1], t => t.Type == "comment");
        Assert.Contains(lines[1], t => t.Type == "storage");
    }

    [Fact]
    public void Json_with_comments_and_keys()
    {
        var lines = LineStates.TokenizeAll(Languages.Json, "{\n  /* c */ \"k\": [1, 2.5e3, null],\n  \"s\": \"v\" // end\n}");
        Assert.Contains(lines[1], t => t.Type == "comment");
        Assert.Contains(lines[1], t => t.Type == "key");
        Assert.Equal(2, lines[1].Count(t => t.Type == "number"));
        Assert.Contains(lines[1], t => t.Type == "constant");
        Assert.Contains(lines[2], t => t.Type == "string");
    }

    // ---- classification details ------------------------------------------------------------------

    [Fact]
    public void Identifier_classification_rules()
    {
        var (t, _) = Toks(Languages.CSharp, "MAX_SIZE = Foo.bar + baz(1) + Qux");
        Assert.Equal("constant", t["MAX_SIZE"]);       // ALL CAPS
        Assert.Equal("type", t["Foo"]);                // PascalCase
        Assert.Equal("property", t["bar"]);            // after a dot
        Assert.Equal("function", t["baz"]);            // followed by (
        Assert.Equal("type", t["Qux"]);
    }

    [Fact]
    public void Sql_is_case_insensitive_and_has_no_type_guessing()
    {
        var (t, _) = Toks(Languages.Sql, "SeLeCt Name FROM [My Table] WHERE x = 1");
        Assert.Equal("keyword", t["SeLeCt"]);
        Assert.Equal("keyword", t["FROM"]);
        Assert.False(t.ContainsKey("Name"));
        Assert.False(t.ContainsKey("[My Table]"));     // plain, skipped
    }

    [Fact]
    public void Csharp_preprocessor_only_at_line_start()
    {
        Assert.Contains(Languages.CSharp.Tokenize("  #if DEBUG").Tokens, t => t.Type == "preproc");
        Assert.DoesNotContain(Languages.CSharp.Tokenize("x #if").Tokens, t => t.Type == "preproc");
    }

    [Fact]
    public void Empty_and_whitespace_lines_are_fine()
    {
        foreach (var l in new ILexer[] { Languages.CSharp, Languages.Html, Languages.Json, Languages.MarkdownSource, Languages.Plain })
        {
            Assert.Empty(l.Tokenize("").Tokens);
            Assert.DoesNotContain(l.Tokenize("   ").Tokens, t => t.Type != "operator");
        }
    }

    [Fact]
    public void Plain_lexer_has_no_tokens() => Assert.Empty(Languages.Plain.Tokenize("anything at all").Tokens);

    [Fact]
    public void Token_ranges_stay_inside_the_line_and_are_ordered()
    {
        string[] samples =
        {
            "var s = $\"x {y}\"; /* c */ // d", "<a href='x'>text &lt; <!-- c --> </a>", "{\"a\": [1, 2, {\"b\": null}]}",
            "SELECT [a], b FROM t -- c", "#!/bin/sh\necho \"$X\"", "- [ ] todo **x** `y` [z](u)",
        };
        foreach (var lexer in new ILexer[] { Languages.CSharp, Languages.Html, Languages.Json, Languages.Sql, Languages.Shell, Languages.MarkdownSource, Languages.Python, Languages.CLike, Languages.Css, Languages.Yaml, Languages.Ini, Languages.TypeScript })
            foreach (var s in samples)
            {
                int state = 0;
                foreach (var line in s.Split('\n'))
                {
                    var (toks, next) = lexer.Tokenize(line, state);
                    state = next;
                    int prevEnd = 0;
                    foreach (var t in toks)
                    {
                        Assert.InRange(t.Start, 0, line.Length);
                        Assert.InRange(t.End, t.Start, line.Length);
                        Assert.True(t.Start >= prevEnd, $"{lexer.Name}: overlapping tokens in '{line}'");
                        prevEnd = t.End;
                    }
                }
            }
    }

    [Fact]
    public void LineStates_computes_state_lazily_and_matches_a_full_pass()
    {
        var lines = Enumerable.Range(0, 1000).Select(i => i % 10 == 0 ? "/* start" : i % 10 == 5 ? "end */" : "int x;").ToArray();
        int calls = 0;
        var states = new LineStates(Languages.CSharp, lines.Length, i => { calls++; return lines[i]; });
        Assert.Equal(1, states.StateAt(3));
        Assert.True(calls < 10);
        Assert.Equal(0, states.StateAt(7));
        var full = LineStates.TokenizeAll(Languages.CSharp, string.Join("\n", lines));
        Assert.Equal(full[503], states.TokenizeLine(503));
        Assert.Equal(full[999].Count, states.TokenizeLine(999).Count);
    }

    [Fact]
    public void LineStates_clamps_out_of_range_lines()
    {
        var states = new LineStates(Languages.CSharp, 2, i => "x");
        Assert.Equal(0, states.StateAt(-5));
        Assert.Equal(0, states.StateAt(50));
    }

    // ---- golden token sequences (captured from the Sift 1 Python lexers) ---------------------------

    private sealed record Golden(string Path, string Lexer, string Text, string[] Rows);

    private static readonly Golden[] Goldens =
    {
        new("a.cs", "C#", "using System;\nnamespace Foo {\n  /// <summary>doc</summary>\n  public class Bar : Base {\n    private readonly int n = 0x1F; // note\n    string s = \"a\n\" + @\"verb\";\n    /* multi\n       line */\n    #region x\n    public async Task<int> Run(string[] a) => a.Length;\n  }\n}\n",
            new[] {
                "0-5-keyword,6-12-type",
                "0-9-keyword,10-13-type",
                "2-28-comment",
                "2-8-keyword,9-14-keyword,15-18-type,19-20-operator,21-25-type",
                "4-11-keyword,12-20-keyword,21-24-storage,25-26-variable,27-28-operator,29-33-number,35-42-comment",
                "4-10-storage,11-12-variable,13-14-operator,15-17-string",
                "0-6-string,6-10-variable,10-12-string",
                "4-12-comment",
                "0-14-comment",
                "0-13-preproc",
                "4-10-keyword,11-16-keyword,17-21-type,21-22-operator,22-25-storage,25-26-operator,27-30-function,31-37-storage,40-41-variable,43-45-operator,46-47-variable,48-54-property",
                "",
                "",
                ""
            }),
        new("a.ts", "TypeScript", "import { A } from \"x\";\n@Component({})\nexport class C<T> extends B {\n  x: number = 1.5e3;\n  f = (a) => `t ${a}`;\n  /* c\n  */ y = /re+/g;\n}\n",
            new[] {
                "0-6-keyword,9-10-type,13-17-keyword,18-21-string",
                "0-10-function",
                "0-6-keyword,7-12-keyword,13-14-type,14-15-operator,15-16-type,16-17-operator,18-25-keyword,26-27-type",
                "2-3-variable,3-4-operator,5-11-storage,12-13-operator,14-19-number",
                "2-3-variable,4-5-operator,7-8-variable,10-12-storage,13-21-string",
                "2-6-comment",
                "0-4-comment,5-6-variable,7-8-operator,9-10-operator,10-12-variable,12-14-operator,14-15-variable",
                "",
                ""
            }),
        new("a.py", "Python", "import os\n@dec\nclass A(B):\n    \"\"\"doc\n    more\"\"\"\n    def f(self, x=None):\n        # comment\n        return f\"{x}\" + 's' + 0xff\nprint(1)\n",
            new[] {
                "0-6-keyword",
                "0-4-function",
                "0-5-keyword,6-7-function,8-9-type",
                "4-10-string",
                "0-11-string",
                "4-7-keyword,8-9-function,10-14-constant,17-18-operator,18-22-constant",
                "8-17-comment",
                "8-14-keyword,15-21-string,22-23-operator,24-27-string,28-29-operator,30-34-number",
                "0-5-builtin,6-7-number",
                ""
            }),
        new("a.html", "HTML", "<!DOCTYPE html>\n<div class=\"a\" id=b>\n  <!-- c\n  d -->\n  <script>var x = 1;</script>\n  <p>text &amp; more</p>\n</div>\n",
            new[] {
                "0-15-keyword",
                "0-1-punct,1-4-tag,5-10-attr,11-14-string,15-17-attr,18-19-attr,19-20-punct",
                "2-8-comment",
                "0-7-comment",
                "2-3-punct,3-9-tag,9-10-punct,10-13-keyword,14-15-variable,16-17-operator,18-19-number,20-22-punct,22-28-tag,28-29-punct",
                "2-3-punct,3-4-tag,4-5-punct,10-15-constant,20-22-punct,22-23-tag,23-24-punct",
                "0-2-punct,2-5-tag,5-6-punct",
                ""
            }),
        new("a.css", "CSS", "/* c */\n.a > #b:hover { color: #fff; margin: 1px 2em; }\n@media (max-width: 1px) {\n  a[href] { x: url(y) }\n}\n",
            new[] {
                "0-7-comment",
                "0-2-selclass,5-7-selid,23-27-number,37-40-number,41-44-number",
                "0-6-keyword,19-22-number",
                "2-3-tag,15-18-function",
                "",
                ""
            }),
        new("a.json", "JSON", "{\n  \"a\": [1, 2.5, true, null],\n  \"b\": {\"c\": \"d\n\"}\n}\n",
            new[] {
                "",
                "2-5-key,8-9-number,11-14-number,16-20-constant,22-26-constant",
                "2-5-key,8-11-key,13-15-string",
                "0-2-string",
                "",
                ""
            }),
        new("a.yaml", "YAML", "# c\nkey: value\nlist:\n  - a\n  - \"b\"\nn: 12\nflag: true\n",
            new[] {
                "0-3-comment",
                "0-3-key",
                "0-4-key",
                "0-3-listmark",
                "0-3-listmark,4-7-string",
                "0-1-key,3-5-number",
                "0-4-key,6-10-constant",
                ""
            }),
        new("a.ini", "INI", "; c\n[sec]\nkey = value\nn=3\n",
            new[] {
                "0-3-comment",
                "0-5-type",
                "0-3-key",
                "0-1-key,2-3-number",
                ""
            }),
        new("a.sql", "SQL", "-- c\nSELECT a, COUNT(*) FROM t WHERE x = 's' AND y > 10 /* m\n*/ ORDER BY a;\n",
            new[] {
                "0-4-comment",
                "0-6-keyword,10-15-builtin,16-17-operator,19-23-keyword,26-31-keyword,34-35-operator,36-39-string,40-43-keyword,46-47-operator,48-50-number,51-55-comment",
                "0-2-comment,3-8-keyword,9-11-keyword",
                ""
            }),
        new("a.sh", "Shell", "#!/bin/sh\n# c\nfor i in 1 2; do echo \"$i\" $HOME; done\nif [ -f x ]; then ls -la | grep 'a'; fi\n",
            new[] {
                "0-9-comment",
                "0-3-comment",
                "0-3-keyword,6-8-keyword,9-10-number,11-12-number,12-13-operator,14-16-keyword,17-21-keyword,22-26-string,27-32-variable,32-33-operator,34-38-keyword",
                "0-2-keyword,11-12-operator,13-17-keyword,25-26-operator,32-35-string,35-36-operator,37-39-keyword",
                ""
            }),
        new("a.md", "Markdown", "# Head\n\ntext **bold** and *it* and `code` and [l](http://x)\n\n- item\n> quote\n\n```py\nx = 1\n```\n1. one\n",
            new[] {
                "0-6-heading",
                "",
                "5-13-bold,18-22-italic,27-33-code,38-51-link",
                "",
                "0-1-listmark",
                "0-7-quote",
                "",
                "0-5-code",
                "0-5-code",
                "0-3-code",
                "0-2-listmark",
                ""
            }),
        new("a.c", "C-like", "#include <stdio.h>\nint main(void) {\n  // c\n  char *s = \"a	\";\n  return 0x10 + 1.5f;\n}\n",
            new[] {
                "0-18-preproc",
                "0-3-storage,4-8-function,9-13-storage",
                "2-6-comment",
                "2-6-storage,7-8-operator,10-11-operator,12-16-string",
                "2-8-keyword,9-13-number,14-15-operator,16-20-number",
                "",
                ""
            }),
        new("a.java", "C-like", "package a;\n@Override\npublic final class A<T> {\n  /** doc */\n  static int f() { return 1; }\n}\n",
            new[] {
                "0-7-keyword",
                "0-9-type",
                "0-6-keyword,7-12-keyword,13-18-keyword,19-20-type,20-21-operator,21-22-type,22-23-operator",
                "2-12-comment",
                "2-8-keyword,9-12-storage,13-14-function,19-25-keyword,26-27-number",
                "",
                ""
            })
    };

    public static IEnumerable<object[]> GoldenNames() => Goldens.Select(g => new object[] { g.Path });

    [Theory]
    [MemberData(nameof(GoldenNames))]
    public void Tokens_equal_the_golden_sequences(string path)
    {
        var g = Goldens.Single(x => x.Path == path);
        var lexer = Languages.ForPath(g.Path);
        Assert.Equal(g.Lexer, lexer.Name);
        int state = 0, lineNo = 0;
        foreach (var line in g.Text.Split('\n'))
        {
            var (toks, next) = lexer.Tokenize(line, state);
            state = next;
            var got = string.Join(",", toks.Select(t => $"{t.Start}-{t.End}-{t.Type ?? ""}"));
            Assert.True(g.Rows[lineNo] == got, $"{g.Path}:{lineNo + 1} '{line}'\n expected: {g.Rows[lineNo]}\n got:      {got}");
            lineNo++;
        }
        Assert.Equal(g.Rows.Length, lineNo);
    }
}
