"""
Markdown -> HTML for the preview pane.

Qt's rich-text engine understands a subset of HTML/CSS (no block padding, no
per-side borders), so a few constructs are rewritten into the tables Qt does
render well: code blocks get a padded dark panel, blockquotes get a colored
bar, headings get an underline rule. Fenced code is syntax-highlighted with
the same lexers as the source view.
"""

from __future__ import annotations

import html
import os
import re

from highlight import COLORS, highlight_html, lexer_for_lang

try:
    import markdown as _markdown
except ImportError:  # the preview falls back to Qt's built-in Markdown support
    _markdown = None

AVAILABLE = _markdown is not None

BG = "#282c34"
CODE_BG = "#21252b"
INLINE_CODE_BG = "#2c313a"
RULE = "#3e4452"
TEXT = COLORS["text"]
BRIGHT = "#d7dae0"
ACCENT = "#61afef"
MAX_IMAGE_WIDTH = 760


def stylesheet(ui_font: str, mono_font: str) -> str:
    return f"""
    body {{ color: {TEXT}; font-family: "{ui_font}"; font-size: 10.5pt; }}
    p {{ margin-top: 0px; margin-bottom: 12px; line-height: 145%; }}
    h1, h2, h3, h4, h5, h6 {{ color: {BRIGHT}; font-weight: 600; margin-bottom: 6px; }}
    h1 {{ font-size: 21pt; margin-top: 6px; }}
    h2 {{ font-size: 16pt; margin-top: 18px; }}
    h3 {{ font-size: 13pt; margin-top: 16px; }}
    h4 {{ font-size: 11.5pt; margin-top: 14px; }}
    h5, h6 {{ font-size: 10.5pt; margin-top: 12px; color: {COLORS['comment']}; }}
    a {{ color: {ACCENT}; text-decoration: none; }}
    code {{ font-family: "{mono_font}"; font-size: 9.5pt; color: {COLORS['property']};
            background-color: {INLINE_CODE_BG}; }}
    pre {{ font-family: "{mono_font}"; font-size: 9.5pt; color: {TEXT}; margin: 0px; }}
    ul, ol {{ margin-top: 0px; margin-bottom: 12px; }}
    li {{ margin-bottom: 4px; line-height: 140%; }}
    th {{ color: {BRIGHT}; font-weight: 600; }}
    strong {{ color: {BRIGHT}; }}
    """


def _rule(top=2, bottom=12):
    return (f'<table width="100%" cellspacing="0" cellpadding="0" style="margin-top:{top}px; '
            f'margin-bottom:{bottom}px"><tr><td height="1" style="background-color:{RULE}; '
            f'font-size:1px">&nbsp;</td></tr></table>')


_CODE_RE = re.compile(r'<pre><code(?: class="(?:language-)?([^"]*)")?>(.*?)</code></pre>', re.S)
_IMG_RE = re.compile(r'<img\b([^>]*?)\bsrc="([^"]+)"([^>]*)>')


def render(text: str, base_dir: str) -> str | None:
    """Return HTML for `text`, or None if python-markdown isn't installed."""
    if _markdown is None:
        return None
    body = _markdown.markdown(text, extensions=["fenced_code", "tables", "sane_lists"],
                              output_format="html")

    # Tables first, before we inject our own layout tables. Grid lines come from
    # 1px cell spacing over a colored table background: CSS borders on cells
    # render differently between Qt versions, this doesn't.
    body = body.replace(
        "<table>",
        f'<table cellspacing="1" cellpadding="7" bgcolor="{RULE}" style="margin-top: 2px; margin-bottom: 14px">')
    body = re.sub(r"<td(?=[\s>])", f'<td bgcolor="{BG}"', body)
    body = re.sub(r"<th(?=[\s>])", f'<th bgcolor="{INLINE_CODE_BG}"', body)

    def code_block(m):
        lang, code = m.group(1) or "", html.unescape(m.group(2)).rstrip("\n")
        colored = highlight_html(code, lexer_for_lang(lang))
        return (f'<table width="100%" cellspacing="0" cellpadding="12" style="background-color:{CODE_BG}; '
                f'margin-top:2px; margin-bottom:14px"><tr><td><pre>{colored}</pre></td></tr></table>')
    body = _CODE_RE.sub(code_block, body)

    body = body.replace(
        "<blockquote>",
        f'<table cellspacing="0" cellpadding="0" style="margin-top:6px; margin-bottom:12px"><tr>'
        f'<td width="3" style="background-color:#4d78cc"></td><td width="14"></td>'
        f'<td style="color:{COLORS["comment"]}">')
    body = body.replace("</blockquote>", "</td></tr></table>")

    body = re.sub(r"</h([12])>", lambda m: f"</h{m.group(1)}>" + _rule(0, 10), body)
    body = re.sub(r"<hr\s*/?>", _rule(8, 16), body)

    # Task lists.
    body = re.sub(r"<li>(\s*<p>)?\[ \]\s", lambda m: f"<li>{m.group(1) or ''}☐ ", body)
    body = re.sub(r"<li>(\s*<p>)?\[[xX]\]\s", lambda m: f"<li>{m.group(1) or ''}☑ ", body)

    # Checkbox lists don't need bullets as well.
    body = re.sub(r"<ul>((?:(?!</?ul>).)*?<li>(?:\s*<p>)?[\u2610\u2611])",
                  r'<ul style="list-style-type: none">\1', body, flags=re.S)

    body = _IMG_RE.sub(lambda m: _fit_image(m, base_dir), body)
    return f"<html><body>{body}</body></html>"


def _fit_image(m, base_dir):
    """Qt doesn't scale images to the page, so cap wide local images."""
    before, src, after = m.groups()
    if "width=" in before + after or re.match(r"[a-z]+://", src):
        return m.group(0)
    path = src if os.path.isabs(src) else os.path.join(base_dir, src)
    try:
        from PySide6.QtGui import QImageReader
        size = QImageReader(path).size()
        if size.width() > MAX_IMAGE_WIDTH:
            h = int(size.height() * MAX_IMAGE_WIDTH / size.width())
            return f'<img{before}src="{src}" width="{MAX_IMAGE_WIDTH}" height="{h}"{after}>'
    except Exception:
        pass
    return m.group(0)
