"""Highlighter + Markdown renderer tests. Run:  python tests/test_highlight.py"""

import os
import sys

sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))

import mdrender  # noqa: E402
from highlight import CSHARP, HTML, SQL, TYPESCRIPT, highlight_html, lexer_for_path  # noqa: E402


def toks(lexer, text, state=0):
    out, st = lexer.tokenize(text, state)
    return {text[s:e]: t for s, e, t in out}, st


def test_csharp():
    t, st = toks(CSHARP, 'public async Task<int> Load(string path) { var s = $"x {path}"; // done')
    assert t["public"] == "keyword" and t["Task"] == "type" and t["int"] == "storage"
    assert t["Load"] == "function" and t['$"x {path}"'] == "string" and t["// done"] == "comment"
    _, st = toks(CSHARP, 'var v = @"multi')
    assert st != 0                                  # verbatim string continues
    t, st = toks(CSHARP, 'line "" still"; int x = 1;', st)
    assert st == 0 and t['line "" still"'] == "string" and t["1"] == "number"
    _, st = toks(CSHARP, "/* open")
    t, st = toks(CSHARP, "still */ return;", st)
    assert t["still */"] == "comment" and t["return"] == "keyword" and st == 0


def test_typescript():
    t, st = toks(TYPESCRIPT, "const t = `a ${b}")
    assert t["const"] == "keyword" and st != 0
    t, st = toks(TYPESCRIPT, "c`; console.log(null);", st)
    assert t["c`"] == "string" and t["log"] == "function" and t["null"] == "constant" and st == 0


def test_html():
    t, st = toks(HTML, '<div class="a">x &amp; y<!-- c')
    assert t["div"] == "tag" and t["class"] == "attr" and t['"a"'] == "string" and t["&amp;"] == "constant"
    assert st == 1
    _, st = toks(HTML, '--> <script>let a = 1;', st)
    assert st >= 1000                               # inside script body
    t, st = toks(HTML, "a = 2;</script><p>", st)
    assert st == 0 and t["p"] == "tag"


def test_sql():
    t, _ = toks(SQL, "select COUNT(*) from Users where name like N'%x%' and @id = 5 -- c")
    assert t["select"] == "keyword" and t["COUNT"] == "builtin" and t["N'%x%'"] == "string"
    assert t["@id"] == "variable" and t["-- c"] == "comment"


def test_lookup_and_html():
    assert lexer_for_path("a/B.CS") is CSHARP and lexer_for_path("x.tsx") is TYPESCRIPT
    assert lexer_for_path("q.sql") is SQL and lexer_for_path("App.xaml") is HTML
    h = highlight_html('var s = "<b>";', CSHARP)
    assert "&lt;b&gt;" in h and "color:" in h


def test_markdown():
    if not mdrender.AVAILABLE:
        print("markdown package not installed; skipping render test")
        return
    out = mdrender.render("# T\n\n```cs\nvar x = 1;\n```\n\n- [ ] todo\n\n> q\n\n|a|b|\n|-|-|\n|1|2|\n", ".")
    assert "<h1>T</h1>" in out and "color:#c678dd" in out     # highlighted `var`
    assert "☐" in out and "list-style-type: none" in out
    assert 'cellspacing="1"' in out and "#4d78cc" in out      # table grid + blockquote bar


if __name__ == "__main__":
    for name, fn in list(globals().items()):
        if name.startswith("test_"):
            fn()
    print("all highlight tests passed")
