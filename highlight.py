"""
Syntax highlighting for Sift, using the One Dark Pro color scheme.

Lexers are small regex tokenizers that work line by line and carry an integer
state between lines (for block comments, multi-line strings, tags that span
lines, <script> blocks inside HTML...). That is exactly the model Qt's
QSyntaxHighlighter uses, and it also lets the results list color a single line
and the Markdown renderer color fenced code blocks with the same code.

Everything except the SyntaxHighlighter class at the bottom is Qt-free.
"""

from __future__ import annotations

import html as _html
import os
import re

# --------------------------------------------------------------------------- #
# One Dark Pro
# --------------------------------------------------------------------------- #

COLORS = {
    "text": "#abb2bf",
    "comment": "#7f848e",
    "keyword": "#c678dd",
    "storage": "#c678dd",
    "constant": "#d19a66",
    "number": "#d19a66",
    "string": "#98c379",
    "escape": "#56b6c2",
    "function": "#61afef",
    "type": "#e5c07b",
    "property": "#e06c75",
    "variable": "#e06c75",
    "operator": "#56b6c2",
    "punct": "#abb2bf",
    "tag": "#e06c75",
    "attr": "#d19a66",
    "preproc": "#c678dd",
    "builtin": "#56b6c2",
    "key": "#e06c75",
    "selclass": "#d19a66",
    "selid": "#61afef",
    "heading": "#e06c75",
    "bold": "#d19a66",
    "italic": "#c678dd",
    "link": "#61afef",
    "code": "#98c379",
    "listmark": "#e06c75",
    "quote": "#7f848e",
}
ITALIC = {"comment", "italic", "quote"}
BOLD = {"heading", "bold"}

IDENT = object()   # rule marker: classify identifier via keyword sets / context


# --------------------------------------------------------------------------- #
# Generic regex lexer
# --------------------------------------------------------------------------- #

class RegexLexer:
    """Line tokenizer.

    multiline: [(start_regex, end_regex, token)]
        `end_regex` is *matched* (anchored) at the position right after the
        start, or at column 0 of following lines, and must consume the content
        up to and including the terminator, e.g. r".*?\\*/".
    rules: [(regex, token | IDENT)]
    """

    def __init__(self, name, rules, multiline=(), keywords=(), storage=(), constants=(),
                 builtins=(), ci=False, ident_default=None, member_props=True,
                 pascal_types=True, caps_constants=True):
        self.name = name
        self.ci = ci
        fold = (lambda ws: {w.lower() for w in ws}) if ci else set
        self.keywords = fold(keywords)
        self.storage = fold(storage)
        self.constants = fold(constants)
        self.builtins = fold(builtins)
        self.ident_default = ident_default
        self.member_props = member_props
        self.pascal_types = pascal_types
        self.caps_constants = caps_constants
        flags = re.IGNORECASE if ci else 0

        parts = []
        self.ml = []
        for i, (start, end, tok) in enumerate(multiline):
            parts.append(f"(?P<m{i}>{start})")
            self.ml.append((re.compile(end, flags), tok))
        self.rule_tok = []
        for j, (pat, tok) in enumerate(rules):
            parts.append(f"(?P<r{j}>{pat})")
            self.rule_tok.append(tok)
        self.master = re.compile("|".join(parts), flags | re.MULTILINE)

    def classify(self, text, s, e):
        w = text[s:e]
        k = w.lower() if self.ci else w
        if k in self.keywords:
            return "keyword"
        if k in self.storage:
            return "storage"
        if k in self.constants:
            return "constant"
        if k in self.builtins:
            return "builtin"
        n = len(text)
        j = e
        while j < n and text[j] == " ":
            j += 1
        if j < n and text[j] == "(":
            return "function"
        if self.member_props and s > 0 and text[s - 1] == ".":
            return "property"
        if self.caps_constants and len(w) > 1 and w.isupper():
            return "constant"
        if self.pascal_types and w[0].isupper():
            return "type"
        return self.ident_default

    def tokenize(self, text: str, state: int = 0):
        out = []
        pos = 0
        n = len(text)
        if state:
            end_re, tok = self.ml[state - 1]
            m = end_re.match(text, 0)
            if not m:
                out.append((0, n, tok))
                return out, state
            out.append((0, m.end(), tok))
            pos = m.end()

        master = self.master
        while pos < n:
            m = master.search(text, pos)
            if not m:
                break
            g = m.lastgroup
            s, e = m.span()
            if g[0] == "m":
                idx = int(g[1:])
                end_re, tok = self.ml[idx]
                em = end_re.match(text, e)
                if em:
                    out.append((s, em.end(), tok))
                    pos = em.end()
                    continue
                out.append((s, n, tok))
                return out, idx + 1
            tok = self.rule_tok[int(g[1:])]
            if tok is IDENT:
                tok = self.classify(text, s, e)
            if tok and e > s:
                out.append((s, e, tok))
            pos = e if e > s else s + 1
        return out, 0


# --------------------------------------------------------------------------- #
# Shared patterns
# --------------------------------------------------------------------------- #

DQ = r'"(?:[^"\\\n]|\\.)*"?'
SQ = r"'(?:[^'\\\n]|\\.)*'?"
NUM = r"\b(?:0[xX][\da-fA-F_]+|0[bB][01_]+|\d[\d_]*(?:\.\d[\d_]*)?(?:[eE][+-]?\d+)?)[a-zA-Z]{0,3}\b"
OPS = r"[+\-*/%=<>!&|^~?:]+"
WORD = r"[A-Za-z_][\w]*"
BLOCK_COMMENT = (r"/\*", r".*?\*/", "comment")


def _w(s):
    return s.split()


# --------------------------------------------------------------------------- #
# Languages
# --------------------------------------------------------------------------- #

CSHARP = RegexLexer(
    "C#",
    multiline=[
        BLOCK_COMMENT,
        (r'\$*"""', r'.*?"""', "string"),                    # raw string literal
        (r'(?:\$@|@\$|@)"', r'(?:[^"]|"")*"', "string"),      # verbatim string
    ],
    rules=[
        (r"//.*", "comment"),
        (r"^\s*#\s*\w+.*", "preproc"),
        (r'\$"(?:[^"\\\n]|\\.)*"?', "string"),
        (DQ, "string"),
        (r"'(?:[^'\\\n]|\\.)'", "string"),
        (NUM, "number"),
        (r"@?" + WORD, IDENT),
        (OPS, "operator"),
    ],
    keywords=_w("abstract as base break case catch checked class const continue default delegate do "
                "else enum event explicit extern finally fixed for foreach goto if implicit in interface "
                "internal is lock namespace new operator out override params private protected public "
                "readonly ref return sealed sizeof stackalloc static struct switch this throw try typeof "
                "unchecked unsafe using virtual volatile while async await get set init record yield when "
                "where nameof partial add remove global required file scoped with and or not managed "
                "unmanaged notnull from select orderby group into join let on equals by ascending descending"),
    storage=_w("bool byte sbyte char decimal double float int uint long ulong short ushort object string "
               "void var dynamic nint nuint"),
    constants=_w("true false null value"),
    ident_default="variable",
)

TS_KEYWORDS = _w(
    "break case catch class const continue debugger default delete do else export extends finally for "
    "function if import in instanceof let new return super switch this throw try typeof var void while "
    "with yield async await of static get set from as interface type enum implements namespace declare "
    "abstract private public protected readonly keyof infer is satisfies override module accessor")
TYPESCRIPT = RegexLexer(
    "TypeScript",
    multiline=[
        BLOCK_COMMENT,
        (r"`", r"(?:[^`\\]|\\.)*`", "string"),
    ],
    rules=[
        (r"//.*", "comment"),
        (DQ, "string"),
        (SQ, "string"),
        (NUM, "number"),
        (r"@" + WORD, "function"),
        (r"[A-Za-z_$][\w$]*", IDENT),
        (r"=>", "storage"),
        (OPS, "operator"),
    ],
    keywords=TS_KEYWORDS,
    storage=_w("any unknown never string number boolean symbol bigint object"),
    constants=_w("true false null undefined NaN Infinity"),
    builtins=_w("console window document globalThis process require"),
    ident_default="variable",
)

SQL = RegexLexer(
    "SQL",
    multiline=[BLOCK_COMMENT],
    rules=[
        (r"--.*", "comment"),
        (r"[nN]?'(?:[^']|'')*'?", "string"),
        (r'"[^"\n]*"?', "variable"),
        (r"\[[^\]\n]*\]", None),
        (r"@@?\w+", "variable"),
        (NUM, "number"),
        (WORD, IDENT),
        (r"[+\-*/%=<>!|]+", "operator"),
    ],
    keywords=_w(
        "select from where and or not insert into values update set delete create alter drop table view "
        "index procedure proc function trigger database schema as on join inner left right full outer cross "
        "apply group by order having union all distinct top limit offset fetch next rows only is null like "
        "in between exists case when then else end begin commit rollback transaction tran declare exec "
        "execute return if while primary key foreign references constraint default check unique identity "
        "asc desc with nolock go use grant revoke over partition merge output inserted deleted returns "
        "cursor open close deallocate print raiserror throw try catch truncate add column collate cascade "
        "temporary temp replace returning conflict do nothing lateral recursive window filter within"),
    storage=_w("int integer bigint smallint tinyint bit decimal numeric money float real date datetime "
               "datetime2 datetimeoffset time timestamp char varchar nchar nvarchar text ntext binary "
               "varbinary uniqueidentifier xml json jsonb boolean bool serial uuid blob clob double"),
    constants=_w("true false null"),
    builtins=_w("count sum avg min max coalesce isnull ifnull nullif cast convert getdate getutcdate now "
                "current_timestamp upper lower len length substring substr trim ltrim rtrim round floor ceiling "
                "abs datediff dateadd datepart year month day concat string_agg row_number rank dense_rank "
                "lag lead format replace charindex newid scope_identity object_id"),
    ci=True,
    member_props=False,
    pascal_types=False,
    caps_constants=False,
)

PYTHON = RegexLexer(
    "Python",
    multiline=[
        (r'\b[rRbBuUfF]{0,2}"""', r'.*?"""', "string"),
        (r"\b[rRbBuUfF]{0,2}'''", r".*?'''", "string"),
        (r'(?<![\w])"""', r'.*?"""', "string"),
        (r"(?<![\w])'''", r".*?'''", "string"),
    ],
    rules=[
        (r"#.*", "comment"),
        (r"\b[rRbBuUfF]{1,2}" + DQ, "string"),
        (r"\b[rRbBuUfF]{1,2}" + SQ, "string"),
        (DQ, "string"),
        (SQ, "string"),
        (r"^\s*@[\w.]+", "function"),
        (NUM, "number"),
        (WORD, IDENT),
        (r"[+\-*/%=<>!&|^~@]+", "operator"),
    ],
    keywords=_w("and as assert async await break class continue def del elif else except finally for from "
                "global if import in is lambda nonlocal not or pass raise return try while with yield match case"),
    constants=_w("True False None self cls"),
    builtins=_w("print len range open isinstance str int float list dict set tuple bool super type object "
                "enumerate zip map filter sorted reversed min max sum any all abs repr hasattr getattr setattr "
                "iter next id hash input round format vars dir callable classmethod staticmethod property"),
)

C_LIKE = RegexLexer(
    "C-like",
    multiline=[BLOCK_COMMENT, (r'r#*"', r'.*?"#*', "string")],
    rules=[
        (r"//.*", "comment"),
        (r"^\s*#\s*\w+.*", "preproc"),
        (DQ, "string"),
        (r"'(?:[^'\\\n]|\\.)'", "string"),
        (r"`[^`\n]*`?", "string"),
        (NUM, "number"),
        (r"@" + WORD, "type"),
        (r"[A-Za-z_$][\w$]*", IDENT),
        (OPS, "operator"),
    ],
    keywords=_w(
        "abstract break case catch class const continue default do else enum extends final finally for "
        "goto if implements import instanceof interface native new package private protected public return "
        "static super switch synchronized this throw throws transient try volatile while namespace using "
        "template typename struct union typedef sizeof inline extern virtual override friend operator "
        "constexpr noexcept delete auto register explicit mutable func go defer chan select range map type "
        "var fn let mut impl trait pub mod use crate match loop where as dyn move ref unsafe async await "
        "fun val object companion data sealed when is in out internal lateinit suspend init deinit guard "
        "extension protocol self Self def end module require include echo foreach elseif"),
    storage=_w("void int long short char float double bool boolean byte string String unsigned signed "
               "i8 i16 i32 i64 u8 u16 u32 u64 usize isize f32 f64 str size_t uint8_t int32_t uint32_t int64_t"),
    constants=_w("true false null nullptr nil None NULL"),
    ident_default=None,
)

JSON = RegexLexer(
    "JSON",
    multiline=[BLOCK_COMMENT],
    rules=[
        (r"//.*", "comment"),
        (r'"(?:[^"\\\n]|\\.)*"(?=\s*:)', "key"),
        (DQ, "string"),
        (r"-?" + NUM, "number"),
        (r"\b(?:true|false|null)\b", "constant"),
    ],
)

CSS = RegexLexer(
    "CSS",
    multiline=[BLOCK_COMMENT],
    rules=[
        (r"//.*", "comment"),
        (DQ, "string"),
        (SQ, "string"),
        (r"#[0-9a-fA-F]{3,8}\b(?![\w-])", "number"),
        (r"@[\w-]+", "keyword"),
        (r"\$[\w-]+|--[\w-]+", "variable"),
        (r"\.[A-Za-z_-][\w-]*", "selclass"),
        (r"#[A-Za-z_-][\w-]*", "selid"),
        (r"-?\d*\.?\d+(?:px|em|rem|%|vh|vw|vmin|vmax|s|ms|deg|fr|pt|ch|ex)?\b", "number"),
        (r"!important", "keyword"),
        (r"[\w-]+(?=\s*\()", "function"),
        (r"[a-z][\w-]*(?=\s*:[^:])", None),
        (r"\b(?:a|abbr|article|aside|body|button|canvas|code|div|em|footer|form|h[1-6]|header|html|i|img|"
         r"input|label|li|main|nav|ol|p|pre|section|select|span|strong|svg|table|tbody|td|textarea|th|"
         r"thead|tr|ul|video)\b(?=[^;{}]*[{,])", "tag"),
    ],
)

YAML = RegexLexer(
    "YAML",
    rules=[
        (r"(?:^|\s)#.*", "comment"),
        (r"^\s*(?:-\s+)?[^\s:#'\"][^:#]*?(?=\s*:(?:\s|$))", "key"),
        (r"^\s*-(?=\s)", "listmark"),
        (DQ, "string"),
        (SQ, "string"),
        (r"[&*][\w-]+", "constant"),
        (r"-?" + NUM, "number"),
        (r"\b(?:true|false|null|yes|no|on|off|~)\b", "constant"),
        (r"^---|^\.\.\.", "comment"),
    ],
)

INI = RegexLexer(
    "INI",
    rules=[
        (r"^\s*[;#].*", "comment"),
        (r"^\s*\[[^\]\n]*\]", "type"),
        (r"^\s*[\w.\-\"' ]+?(?=\s*[=:])", "key"),
        (DQ, "string"),
        (SQ, "string"),
        (r"-?" + NUM, "number"),
        (r"\b(?:true|false|null)\b", "constant"),
    ],
)

SHELL = RegexLexer(
    "Shell",
    rules=[
        (r"(?:^|\s)#.*", "comment"),
        (r"^\s*(?:@?rem\b|::).*", "comment"),
        (DQ, "string"),
        (SQ, "string"),
        (r"\$\{[^}\n]*\}|\$[\w:]+|%~?\w+%|%%\w", "variable"),
        (NUM, "number"),
        (r"[A-Za-z_][\w-]*", IDENT),
        (r"[|&;<>]+", "operator"),
    ],
    keywords=_w("if then else elif fi for in do done while until case esac function return local export "
                "set echo exit foreach param begin process end try catch finally throw switch call goto "
                "setlocal endlocal not exist errorlevel defined"),
    constants=_w("true false null"),
    ci=True,
    member_props=False,
    pascal_types=False,
    caps_constants=False,
)

MARKDOWN_SOURCE = RegexLexer(
    "Markdown",
    multiline=[
        (r"^[ \t]*```.*", r"[ \t]*```+[ \t]*$", "code"),
        (r"^[ \t]*~~~.*", r"[ \t]*~~~+[ \t]*$", "code"),
        (r"<!--", r".*?-->", "comment"),
    ],
    rules=[
        (r"^#{1,6}\s.*", "heading"),
        (r"^\s*>.*", "quote"),
        (r"^\s*(?:[-*+]|\d+[.)])(?=\s)", "listmark"),
        (r"`[^`\n]+`", "code"),
        (r"\*\*[^*\n]+\*\*|__[^_\n]+__", "bold"),
        (r"(?<![*\w])\*[^*\s][^*\n]*\*(?!\*)|(?<![_\w])_[^_\s][^_\n]*_(?!\w)", "italic"),
        (r"!?\[[^\]\n]*\]\([^)\n]*\)|<https?://[^>\s]+>", "link"),
        (r"^\s*(?:-{3,}|\*{3,}|_{3,})\s*$", "comment"),
    ],
)


class HtmlLexer:
    """HTML / XML / XAML / Razor, with <script> and <style> handed to the
    TypeScript and CSS lexers. State: 0 text, 1 comment, 2 inside a tag,
    3/4 inside a <script>/<style> opening tag, 1000+n script body, 2000+n style body."""

    name = "HTML"
    TAG = re.compile(r"""(?P<open></?)(?P<name>[\w:.\-]+)|(?P<close>/?>)|(?P<str>"[^"]*"?|'[^']*'?)|(?P<eq>=)|(?P<attr>[^\s=<>"'/]+)|(?P<slash>/)""")
    TEXT = re.compile(r"<!--|<!\[CDATA\[|<![A-Za-z][^>]*>?|<\?[^>]*>?|<(?=/?[A-Za-z_])|&#?\w+;|@[\w.]+")

    def __init__(self, razor=False):
        self.razor = razor

    def tokenize(self, text: str, state: int = 0):
        out = []
        pos = 0
        n = len(text)
        while True:
            if state == 1:                                  # comment
                end = text.find("-->", pos)
                if end == -1:
                    out.append((pos, n, "comment"))
                    return out, 1
                out.append((pos, end + 3, "comment"))
                pos, state = end + 3, 0
            elif state in (2, 3, 4):                        # inside a tag
                pos, closed, _ = self._tag(text, pos, out, at_start=False)
                if not closed:
                    return out, state
                state = {2: 0, 3: 1000, 4: 2000}[state]
            elif state >= 1000:                             # script / style body
                sub_lexer, closer, base = (TYPESCRIPT, "</script", 1000) if state < 2000 else (CSS, "</style", 2000)
                end = text.lower().find(closer, pos)
                region = text[pos:] if end == -1 else text[pos:end]
                toks, sub = sub_lexer.tokenize(region, state - base)
                out.extend((a + pos, b + pos, t) for a, b, t in toks)
                if end == -1:
                    return out, base + sub
                pos, state = end, 0
            else:                                           # text
                m = self.TEXT.search(text, pos)
                if not m:
                    return out, 0
                s, e = m.span()
                tok = m.group()
                if tok == "<!--":
                    pos, state = s, 1
                elif tok.startswith("<![CDATA["):
                    end = text.find("]]>", e)
                    out.append((s, n if end == -1 else end + 3, "string"))
                    if end == -1:
                        return out, 0
                    pos = end + 3
                elif tok.startswith("<!"):
                    out.append((s, e, "keyword"))
                    pos = e
                elif tok.startswith("<?"):
                    out.append((s, e, "preproc"))
                    pos = e
                elif tok == "<":
                    pos, closed, name = self._tag(text, s, out, at_start=True)
                    lname = (name or "").lower()
                    opening = text[s + 1:s + 2] != "/"
                    special = opening and lname in ("script", "style") and not text[:pos].endswith("/>")
                    if not closed:
                        state = (3 if lname == "script" else 4) if special else 2
                        return out, state
                    if special:
                        state = 1000 if lname == "script" else 2000
                elif tok.startswith("&"):
                    out.append((s, e, "constant"))
                    pos = e
                elif tok.startswith("@"):
                    if self.razor:
                        out.append((s, e, "keyword"))
                    pos = e
            if pos >= n:
                return out, state

    def _tag(self, text, pos, out, at_start):
        n = len(text)
        name = None
        first = at_start
        while pos < n:
            while pos < n and text[pos] in " \t\r\n":
                pos += 1
            if pos >= n:
                break
            m = self.TAG.match(text, pos)
            if not m:
                pos += 1
                continue
            g = m.lastgroup
            if g == "name" or (m.group("open") is not None):
                if first:
                    out.append((m.start("open"), m.end("open"), "punct"))
                    out.append((m.start("name"), m.end("name"), "tag"))
                    name = m.group("name")
                else:
                    out.append((m.start(), m.end(), "punct"))
            elif g == "close":
                out.append((m.start(), m.end(), "punct"))
                return m.end(), True, name
            elif g == "str":
                out.append((m.start(), m.end(), "string"))
            elif g == "attr":
                out.append((m.start(), m.end(), "attr"))
            first = False
            pos = m.end()
        return n, False, name


HTML = HtmlLexer()
RAZOR = HtmlLexer(razor=True)


class PlainLexer:
    name = "Plain text"

    def tokenize(self, text, state=0):
        return [], 0


PLAIN = PlainLexer()

_EXT = {}
for _lexer, _exts in (
    (CSHARP, "cs csx"),
    (TYPESCRIPT, "ts tsx mts cts js jsx mjs cjs vue svelte astro"),
    (HTML, "html htm xhtml xml xaml axaml csproj vbproj fsproj vcxproj props targets config resx "
           "nuspec manifest plist xsd xsl xslt svg settings ejs hbs handlebars"),
    (RAZOR, "razor cshtml vbhtml"),
    (SQL, "sql"),
    (PYTHON, "py pyi pyw"),
    (JSON, "json jsonc json5 avsc"),
    (CSS, "css scss sass less styl"),
    (YAML, "yaml yml"),
    (INI, "ini cfg conf toml properties editorconfig env"),
    (SHELL, "sh bash zsh fish ksh ps1 psm1 psd1 bat cmd"),
    (MARKDOWN_SOURCE, "md markdown mdx"),
    (C_LIKE, "c h cpp cc cxx hpp hh hxx inl ipp java kt kts groovy gradle scala go rs swift m mm dart "
             "php hlsl glsl vert frag shader compute cginc wgsl metal cu cuh d zig nim v proto"),
):
    for _e in _exts.split():
        _EXT[_e] = _lexer

_NAMES = {"dockerfile": SHELL, "makefile": SHELL, "cmakelists.txt": SHELL}


def lexer_for_path(path: str):
    name = os.path.basename(path).lower()
    if name in _NAMES:
        return _NAMES[name]
    dot = name.rfind(".")
    return _EXT.get(name[dot + 1:], PLAIN) if dot >= 0 else PLAIN


_LANG_ALIASES = {
    "cs": CSHARP, "csharp": CSHARP, "c#": CSHARP,
    "ts": TYPESCRIPT, "typescript": TYPESCRIPT, "js": TYPESCRIPT, "javascript": TYPESCRIPT,
    "jsx": TYPESCRIPT, "tsx": TYPESCRIPT, "json": JSON, "jsonc": JSON,
    "html": HTML, "xml": HTML, "xaml": HTML, "svg": HTML, "razor": RAZOR, "cshtml": RAZOR,
    "sql": SQL, "tsql": SQL, "mysql": SQL, "postgres": SQL, "postgresql": SQL, "sqlite": SQL,
    "py": PYTHON, "python": PYTHON, "css": CSS, "scss": CSS, "less": CSS,
    "yaml": YAML, "yml": YAML, "ini": INI, "toml": INI,
    "sh": SHELL, "bash": SHELL, "shell": SHELL, "powershell": SHELL, "ps1": SHELL, "bat": SHELL, "cmd": SHELL,
    "md": MARKDOWN_SOURCE, "markdown": MARKDOWN_SOURCE,
    "c": C_LIKE, "cpp": C_LIKE, "c++": C_LIKE, "java": C_LIKE, "go": C_LIKE, "rust": C_LIKE, "rs": C_LIKE,
    "kotlin": C_LIKE, "swift": C_LIKE, "php": C_LIKE, "dart": C_LIKE, "hlsl": C_LIKE, "glsl": C_LIKE,
}


def lexer_for_lang(lang: str):
    return _LANG_ALIASES.get((lang or "").strip().lower(), PLAIN)


def highlight_html(code: str, lexer) -> str:
    """Code -> HTML with inline One Dark Pro colors (used for Markdown code blocks)."""
    out = []
    state = 0
    for line in code.split("\n"):
        toks, state = lexer.tokenize(line, state)
        pos = 0
        for s, e, t in toks:
            if s < pos:
                continue
            if s > pos:
                out.append(_html.escape(line[pos:s], quote=False))
            style = f"color:{COLORS.get(t, COLORS['text'])}"
            if t in ITALIC:
                style += ";font-style:italic"
            out.append(f'<span style="{style}">{_html.escape(line[s:e], quote=False)}</span>')
            pos = e
        out.append(_html.escape(line[pos:], quote=False))
        out.append("\n")
    return "".join(out).rstrip("\n")


# --------------------------------------------------------------------------- #
# Qt glue
# --------------------------------------------------------------------------- #

def _u16_map(text: str):
    """Code-point index -> UTF-16 index, or None when they're identical."""
    if text.isascii() or not any(ord(c) > 0xFFFF for c in text):
        return None
    m, u = [], 0
    for c in text:
        m.append(u)
        u += 2 if ord(c) > 0xFFFF else 1
    m.append(u)
    return m


try:
    from PySide6.QtGui import QColor, QFont, QSyntaxHighlighter, QTextCharFormat, QTextLayout

    def make_formats() -> dict[str, QTextCharFormat]:
        fmts = {}
        for tok, col in COLORS.items():
            f = QTextCharFormat()
            f.setForeground(QColor(col))
            if tok in ITALIC:
                f.setFontItalic(True)
            if tok in BOLD:
                f.setFontWeight(QFont.Weight.Bold)
            fmts[tok] = f
        return fmts

    class SyntaxHighlighter(QSyntaxHighlighter):
        def __init__(self, document, lexer):
            super().__init__(document)
            self.lexer = lexer
            self.formats = make_formats()

        def highlightBlock(self, text):
            prev = self.previousBlockState()
            toks, state = self.lexer.tokenize(text, prev if prev > 0 else 0)
            if toks:
                m = _u16_map(text)
                fmts = self.formats
                for s, e, t in toks:
                    f = fmts.get(t)
                    if f is None:
                        continue
                    if m is not None:
                        s, e = m[s], m[e]
                    self.setFormat(s, e - s, f)
            self.setCurrentBlockState(state)
    class LazyHighlighter:
        """Colors only the lines on screen.

        QSyntaxHighlighter re-colors the entire document whenever it's attached,
        which costs ~10 us per line in Python: half a second for a 50k-line
        file, on every click. This instead tokenizes visible lines as they
        scroll into view. Lexer state at the start of each line is computed
        once, in order, and only as far down as the user has looked.
        """

        def __init__(self, editor, lexer):
            self.editor = editor
            self.doc = editor.document()
            self.lexer = lexer
            self.formats = make_formats()
            self.states = [0]          # lexer state at the start of block i
            self.done: set[int] = set()
            self._busy = False
            editor.updateRequest.connect(self._on_update)

        def detach(self):
            try:
                self.editor.updateRequest.disconnect(self._on_update)
            except (RuntimeError, TypeError):
                pass
            self.done.clear()

        def _on_update(self, *_):
            if not self._busy:
                self.refresh()

        def _ensure_states(self, upto: int):
            states = self.states
            if len(states) > upto:
                return
            block = self.doc.findBlockByNumber(len(states) - 1)
            st = states[-1]
            tokenize = self.lexer.tokenize
            while block.isValid() and len(states) <= upto:
                st = tokenize(block.text(), st)[1]
                states.append(st)
                block = block.next()

        def refresh(self):
            ed = self.editor
            first = ed.firstVisibleBlock()
            if not first.isValid():
                return
            n0 = first.blockNumber()
            spacing = max(1, ed.fontMetrics().lineSpacing())
            n1 = n0 + ed.viewport().height() // spacing + 2
            self._ensure_states(n1)
            self._busy = True
            try:
                block = first
                i = n0
                fmts = self.formats
                while block.isValid() and i <= n1:
                    if i not in self.done:
                        text = block.text()
                        toks = self.lexer.tokenize(text, self.states[i])[0]
                        m = _u16_map(text) if toks else None
                        ranges = []
                        for s, e, t in toks:
                            f = fmts.get(t)
                            if f is None:
                                continue
                            r = QTextLayout.FormatRange()
                            r.start, r.length = (m[s], m[e] - m[s]) if m else (s, e - s)
                            r.format = f
                            ranges.append(r)
                        block.layout().setFormats(ranges)
                        self.doc.markContentsDirty(block.position(), block.length())
                        self.done.add(i)
                    block = block.next()
                    i += 1
            finally:
                self._busy = False

except ImportError:  # engine-only environments
    pass
