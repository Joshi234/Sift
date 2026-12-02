"""Engine tests. Run:  python -m pytest tests   (or just: python tests/test_engine.py)"""

import os
import sys
import tempfile

sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))

from engine import (  # noqa: E402
    QueryError, SearchOptions, _required_literal, parse_extensions, search_blocking,
)


def make_tree(root):
    files = {
        "src/App.cs": "using System;\r\nclass App {\r\n    void Run() { Console.WriteLine(\"Hello\"); }\r\n}\r\n",
        "src/util/helpers.py": "def hello():\n    return 'hello hello'\n\nHELLO = 1\n",
        "data/config.json": '{"greeting": "Hello world", "n": 3}',
        "notes.txt": "nothing here\n",
        "unicode.txt": "café \U0001F600 hello\n",
        "utf16.txt": "﻿hello from utf16\n".encode("utf-16-le").decode("latin-1"),
        "image.png": "hello",                          # binary extension: skipped
        "fake.txt": "hello\x00\x00\x00binary",          # NUL bytes: skipped
        "node_modules/lib/index.js": "hello",           # excluded dir
        "bin/Debug/out.cs": "hello",                    # excluded dir
        "Makefile": "all:\n\techo hello\n",
        "minified.js": "x" * 5000 + "hello" + "y" * 5000,
    }
    for rel, content in files.items():
        p = os.path.join(root, rel)
        os.makedirs(os.path.dirname(p), exist_ok=True)
        mode = "wb"
        data = content.encode("latin-1") if rel == "utf16.txt" else content.encode("utf-8")
        with open(p, mode) as fh:
            fh.write(data)


def run(root, query, **kw):
    from engine import DEFAULT_EXTENSIONS
    if "extensions" in kw and kw["extensions"] is not None:
        kw.setdefault("filenames", kw["extensions"])
    kw.setdefault("extensions", set(DEFAULT_EXTENSIONS))
    res, stats = search_blocking(SearchOptions(root=root, query=query, **kw))
    return {os.path.relpath(r.path, root).replace("\\", "/"): r for r in res}, stats


def test_all():
    with tempfile.TemporaryDirectory() as root:
        make_tree(root)

        r, _ = run(root, "hello")
        assert set(r) == {"src/App.cs", "src/util/helpers.py", "data/config.json", "unicode.txt",
                          "utf16.txt", "Makefile", "minified.js"}, set(r)
        h = r["src/util/helpers.py"]
        assert [x.line for x in h.hits] == [1, 2, 4] and h.match_count == 4
        assert h.hits[1].text == "return 'hello hello'" and h.hits[1].spans == [(8, 13), (14, 19)]
        assert h.hits[1].column == 13                      # column is before indent stripping
        cs = r["src/App.cs"].hits[0]
        assert cs.line == 3 and not cs.text.endswith("\r")
        assert r["minified.js"].hits[0].text.startswith("…")
        a, b = r["minified.js"].hits[0].spans[0]
        assert r["minified.js"].hits[0].text[a:b] == "hello"

        r, _ = run(root, "Hello", case_sensitive=True)
        assert set(r) == {"src/App.cs", "data/config.json"}

        r, _ = run(root, "hello", whole_word=True, case_sensitive=True)
        assert "src/util/helpers.py" in r and r["src/util/helpers.py"].match_count == 3

        r, _ = run(root, r"def \w+\(", regex=True)
        assert set(r) == {"src/util/helpers.py"}

        r, _ = run(root, r"greet(ing)?", regex=True)
        assert set(r) == {"data/config.json"}

        r, _ = run(root, "café")                        # non-ASCII needle
        assert set(r) == {"unicode.txt"}

        r, _ = run(root, "hello", extensions={"json"})
        assert set(r) == {"data/config.json"}

        r, _ = run(root, "hello", extensions=None)          # any non-binary file
        assert "image.png" not in r and "fake.txt" not in r

        try:
            run(root, "(unclosed", regex=True)
            raise AssertionError("expected QueryError")
        except QueryError:
            pass

    assert _required_literal("foo.*bar") == "foo"
    assert _required_literal("ab{2,3}cd") == "cd"
    assert _required_literal("colou?r") == "colo"
    assert _required_literal("a|b") is None
    assert _required_literal(r"Console\.Write") == "Console.Write"
    assert parse_extensions("cs, *.json .TXT") == {"cs", "json", "txt"}
    assert parse_extensions("*") is None


if __name__ == "__main__":
    test_all()
    print("all tests passed")
