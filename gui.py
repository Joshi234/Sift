"""Sift - the Qt user interface. Started through sift.py."""

from __future__ import annotations

import bisect
import os
import re
import shutil
import subprocess
import sys
import threading

from engine import (
    DEFAULT_EXCLUDED_DIRS, DEFAULT_EXTENSIONS, FileResult, LineHit, QueryError,
    Search, SearchOptions, decode, parse_extensions, shutdown_pool, warm_pool,
)

import mdrender
from highlight import COLORS, LazyHighlighter, lexer_for_path

APP_NAME = "Sift"
APP_VERSION = "1.2"
IS_WIN = sys.platform == "win32"
IS_MAC = sys.platform == "darwin"


# --------------------------------------------------------------------------- #
# GUI
# --------------------------------------------------------------------------- #

from PySide6.QtCore import (
    QAbstractItemModel, QDir, QModelIndex, QPoint, QRect, QRectF, QSettings,
    QSize, Qt, QTimer, QUrl, Signal,
)
from PySide6.QtGui import (
    QColor, QDesktopServices, QFont, QFontDatabase, QFontMetrics, QGuiApplication, QIcon,
    QKeySequence, QPainter, QPalette, QPen, QPixmap, QShortcut,
    QTextCharFormat, QTextCursor, QTextFormat,
)
from PySide6.QtWidgets import (
    QAbstractItemView, QApplication, QCompleter, QFileDialog, QFileSystemModel, QFrame,
    QHBoxLayout, QLabel, QLineEdit, QMainWindow, QMenu, QPlainTextEdit, QPushButton,
    QButtonGroup, QSplitter, QStackedWidget, QTextBrowser, QStyle, QStyledItemDelegate, QStyleOptionViewItem, QTextEdit, QToolButton,
    QTreeView, QVBoxLayout, QWidget,
)


class C:
    """One Dark Pro."""
    BG = QColor("#21252b")          # window chrome
    PANEL = QColor("#282c34")       # editor / lists
    INPUT = QColor("#1d1f23")
    RAISED = QColor("#2c313a")      # buttons, pills
    BORDER = QColor("#181a1f")
    RULE = QColor("#3e4452")
    TEXT = QColor("#abb2bf")
    BRIGHT = QColor("#d7dae0")
    DIM = QColor("#7f848e")
    FAINT = QColor("#5c6370")
    GUTTER = QColor("#495162")
    ACCENT = QColor("#61afef")
    BUTTON = QColor("#4d78cc")
    MATCH_BG = QColor("#314365")    # other matches in the preview
    HIT_BG = QColor("#42557b")      # matches in the results list
    TARGET_BG = QColor("#5a6f9c")   # the selected match
    SELECT = QColor("#323842")
    HOVER = QColor("#2c313a")
    CURLINE = QColor("#2c313c")
    TEXT_SELECT = QColor("#3e4451")
    ERROR = QColor("#e06c75")


# Token colors for painting result rows; plain text falls back to C.TEXT.
TOKEN_QCOLORS = {k: QColor(v) for k, v in COLORS.items() if k not in ("text", "punct")}


def stylesheet(ui_font: str) -> str:
    return f"""
    * {{ font-family: "{ui_font}"; }}
    QMainWindow, QWidget#root {{ background: {C.BG.name()}; }}
    QWidget {{ color: {C.TEXT.name()}; font-size: 9.5pt; }}
    QLabel#dim {{ color: {C.DIM.name()}; }}
    QLabel#fieldLabel {{ color: {C.DIM.name()}; font-size: 8.5pt; }}
    QLabel#previewPath {{ color: {C.TEXT.name()}; }}

    QLineEdit {{
        background: {C.INPUT.name()}; border: 1px solid {C.BORDER.name()};
        border-radius: 5px; padding: 5px 8px; selection-background-color: {C.TEXT_SELECT.name()};
        selection-color: {C.BRIGHT.name()};
    }}
    QLineEdit:focus {{ border-color: {C.BUTTON.name()}; }}
    QLineEdit#query {{ font-size: 11pt; padding: 7px 10px; }}
    QLineEdit[invalid="true"] {{ border-color: {C.ERROR.name()}; }}

    QToolButton, QPushButton {{
        background: {C.RAISED.name()}; border: 1px solid {C.BORDER.name()};
        border-radius: 5px; padding: 5px 10px; color: {C.TEXT.name()};
    }}
    QToolButton:hover, QPushButton:hover {{ background: #353b45; }}
    QToolButton:pressed, QPushButton:pressed {{ background: #262a31; }}
    QToolButton:disabled, QPushButton:disabled {{ color: {C.FAINT.name()}; }}
    QToolButton#toggle {{ font-family: "{{mono}}"; min-width: 26px; padding: 5px 6px; }}
    QToolButton#toggle:checked {{
        background: rgba(97,175,239,0.14); border-color: rgba(97,175,239,0.50); color: {C.ACCENT.name()};
    }}
    QToolButton#flat {{ background: transparent; border: none; color: {C.DIM.name()}; padding: 3px 6px; }}
    QToolButton#flat:hover {{ color: {C.TEXT.name()}; background: {C.RAISED.name()}; }}
    QToolButton#seg {{ background: transparent; border: 1px solid {C.RULE.name()}; color: {C.DIM.name()};
                       padding: 3px 10px; border-radius: 0; }}
    QToolButton#seg:hover {{ color: {C.TEXT.name()}; }}
    QToolButton#seg:checked {{ background: {C.RULE.name()}; color: {C.BRIGHT.name()}; }}
    QToolButton#seg[side="left"] {{ border-top-left-radius: 4px; border-bottom-left-radius: 4px; }}
    QToolButton#seg[side="right"] {{ border-top-right-radius: 4px; border-bottom-right-radius: 4px; border-left: none; }}
    QToolButton::menu-indicator {{ image: none; width: 0; }}
    QToolButton#split {{ border-top-left-radius: 0; border-bottom-left-radius: 0; padding: 5px 6px; border-left: none; }}
    QPushButton#primary {{
        background: {C.BUTTON.name()}; border: 1px solid {C.BUTTON.name()};
        color: #ffffff; font-weight: 600; padding: 7px 18px;
    }}
    QPushButton#primary:hover {{ background: #5a86d9; }}
    QPushButton#primary[running="true"] {{
        background: {C.RAISED.name()}; color: {C.TEXT.name()}; border-color: {C.RULE.name()};
    }}
    QPushButton#openBtn {{ border-top-right-radius: 0; border-bottom-right-radius: 0; }}

    QFrame#panel {{ background: {C.PANEL.name()}; border: 1px solid {C.BORDER.name()}; border-radius: 7px; }}
    QFrame#panelHeader {{ background: transparent; border: none; border-bottom: 1px solid {C.BORDER.name()}; }}

    QTreeView {{ background: {C.PANEL.name()}; border: none; outline: 0; }}
    QTreeView::item {{ border: none; }}
    QTreeView::branch {{ background: transparent; }}
    QTreeView::branch:selected {{ background: {C.SELECT.name()}; }}

    QPlainTextEdit {{
        background: {C.PANEL.name()}; border: none; color: {C.TEXT.name()};
        selection-background-color: {C.TEXT_SELECT.name()}; selection-color: {C.BRIGHT.name()};
        font-family: "{{mono}}"; font-size: 10pt;
    }}
    QTextBrowser {{
        background: {C.PANEL.name()}; border: none;
        selection-background-color: {C.TEXT_SELECT.name()}; selection-color: {C.BRIGHT.name()};
    }}

    QSplitter::handle {{ background: transparent; }}
    QSplitter::handle:horizontal {{ width: 8px; }}

    QScrollBar:vertical {{ background: transparent; width: 11px; margin: 2px; }}
    QScrollBar:horizontal {{ background: transparent; height: 11px; margin: 2px; }}
    QScrollBar::handle {{ background: rgba(78,86,102,0.55); border-radius: 3px; min-height: 28px; min-width: 28px; }}
    QScrollBar::handle:hover {{ background: rgba(90,99,117,0.75); }}
    QScrollBar::add-line, QScrollBar::sub-line {{ width: 0; height: 0; }}
    QScrollBar::add-page, QScrollBar::sub-page {{ background: transparent; }}

    QMenu {{ background: {C.BG.name()}; border: 1px solid {C.BORDER.name()}; padding: 4px; }}
    QMenu::item {{ padding: 5px 22px 5px 12px; border-radius: 4px; }}
    QMenu::item:selected {{ background: {C.SELECT.name()}; color: {C.BRIGHT.name()}; }}
    QMenu::separator {{ height: 1px; background: {C.RULE.name()}; margin: 4px 6px; }}

    QStatusBar {{ background: {C.BG.name()}; color: {C.DIM.name()}; padding: 0 8px 2px 8px; }}
    QStatusBar QLabel {{ padding: 0 6px; }}
    QToolTip {{ background: {C.BG.name()}; color: {C.TEXT.name()}; border: 1px solid {C.RULE.name()}; padding: 4px; }}
    """


def pick_font(candidates: list[str], fallback: QFont) -> str:
    families = set(QFontDatabase.families())
    for name in candidates:
        if name in families:
            return name
    return fallback.family()


def make_icon(size: int = 256) -> QPixmap:
    """App icon drawn in code: a lens over three text lines."""
    pm = QPixmap(size, size)
    pm.fill(Qt.GlobalColor.transparent)
    p = QPainter(pm)
    p.setRenderHint(QPainter.RenderHint.Antialiasing)
    s = size / 256

    p.setPen(Qt.PenStyle.NoPen)
    p.setBrush(QColor("#282c34"))
    p.drawRoundedRect(QRectF(8 * s, 8 * s, 240 * s, 240 * s), 52 * s, 52 * s)

    p.setBrush(QColor("#4b5263"))
    for i, w in enumerate((128, 96, 112)):
        p.drawRoundedRect(QRectF(48 * s, (70 + i * 34) * s, w * s, 14 * s), 7 * s, 7 * s)

    pen = QPen(C.ACCENT, 20 * s)
    pen.setCapStyle(Qt.PenCapStyle.RoundCap)
    p.setPen(pen)
    p.setBrush(QColor(97, 175, 239, 40))
    p.drawEllipse(QRectF(104 * s, 96 * s, 82 * s, 82 * s))
    p.drawLine(QPoint(int(176 * s), int(168 * s)), QPoint(int(208 * s), int(200 * s)))
    p.end()
    return pm


# --------------------------------------------------------------------------- #
# External editors
# --------------------------------------------------------------------------- #

def _first_existing(paths):
    for p in paths:
        if p and os.path.isfile(p):
            return p
    return None


def detect_editors() -> list[tuple[str, object]]:
    """[(label, launcher(path, line, col))]. System default is always last."""
    eds: list[tuple[str, object]] = []
    env = os.environ.get
    pf, pf86, local = env("ProgramFiles", ""), env("ProgramFiles(x86)", ""), env("LOCALAPPDATA", "")

    def vscode_like(label, exe_names, win_paths, mac_cli):
        exe = None
        if IS_WIN:
            exe = _first_existing(win_paths)
        if not exe:
            for n in exe_names:
                exe = shutil.which(n)
                if exe:
                    break
        if IS_MAC and not exe:
            exe = _first_existing([mac_cli])
        if exe:
            eds.append((label, lambda f, l, c, exe=exe: _spawn([exe, "-g", f"{f}:{l}:{c}"])))

    vscode_like("VS Code", ["code"], [
        os.path.join(local, "Programs", "Microsoft VS Code", "Code.exe"),
        os.path.join(pf, "Microsoft VS Code", "Code.exe"),
    ], "/Applications/Visual Studio Code.app/Contents/Resources/app/bin/code")
    vscode_like("Cursor", ["cursor"], [
        os.path.join(local, "Programs", "cursor", "Cursor.exe"),
    ], "/Applications/Cursor.app/Contents/Resources/app/bin/cursor")
    vscode_like("VSCodium", ["codium"], [
        os.path.join(local, "Programs", "VSCodium", "VSCodium.exe"),
        os.path.join(pf, "VSCodium", "VSCodium.exe"),
    ], "/Applications/VSCodium.app/Contents/Resources/app/bin/codium")

    npp = _first_existing([os.path.join(pf, "Notepad++", "notepad++.exe"),
                           os.path.join(pf86, "Notepad++", "notepad++.exe")]) if IS_WIN else None
    if npp:
        eds.append(("Notepad++", lambda f, l, c: _spawn([npp, f"-n{l}", f"-c{c}", f])))

    subl = (_first_existing([os.path.join(pf, "Sublime Text", "sublime_text.exe"),
                             os.path.join(pf, "Sublime Text 3", "sublime_text.exe")]) if IS_WIN else None) \
        or shutil.which("subl")
    if subl:
        eds.append(("Sublime Text", lambda f, l, c: _spawn([subl, f"{f}:{l}:{c}"])))

    for label, exe_name in (("Rider", "rider64.exe"), ("IntelliJ IDEA", "idea64.exe"), ("CLion", "clion64.exe")):
        exe = shutil.which(exe_name.replace("64.exe", "")) or (shutil.which(exe_name) if IS_WIN else None)
        if exe:
            eds.append((label, lambda f, l, c, exe=exe: _spawn([exe, "--line", str(l), "--column", str(c - 1), f])))

    eds.append(("System default", lambda f, l, c: open_with_system(f)))
    return eds


def _spawn(args: list[str]):
    kw = {}
    if IS_WIN:
        kw["creationflags"] = subprocess.DETACHED_PROCESS | subprocess.CREATE_NEW_PROCESS_GROUP
    subprocess.Popen(args, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                     stderr=subprocess.DEVNULL, close_fds=True, **kw)


def open_with_system(path: str):
    if IS_WIN:
        os.startfile(path)  # type: ignore[attr-defined]
    elif IS_MAC:
        _spawn(["open", path])
    else:
        _spawn(["xdg-open", path])


def reveal_in_folder(path: str):
    if IS_WIN:
        subprocess.Popen(f'explorer /select,"{os.path.normpath(path)}"')
    elif IS_MAC:
        _spawn(["open", "-R", path])
    else:
        _spawn(["xdg-open", os.path.dirname(path)])


# --------------------------------------------------------------------------- #
# Results model
# --------------------------------------------------------------------------- #

KIND_ROLE = Qt.ItemDataRole.UserRole + 1
DATA_ROLE = Qt.ItemDataRole.UserRole + 2
FILE, HIT = 1, 2


class FileNode:
    __slots__ = ("result", "name", "folder", "lexer")

    def __init__(self, result: FileResult, root: str):
        self.result = result
        self.lexer = lexer_for_path(result.path)
        rel = os.path.relpath(result.path, root)
        folder, self.name = os.path.split(rel)
        self.folder = folder.replace("\\", "/")


class ResultsModel(QAbstractItemModel):
    """Two-level tree: files -> matching lines.

    internalId 0 marks a file row; n > 0 marks a hit row whose parent is file n-1.
    Nothing is allocated per row, so hundreds of thousands of hits stay cheap.
    """

    def __init__(self):
        super().__init__()
        self.files: list[FileNode] = []
        self.root = ""
        self.total_hits = 0

    def reset(self, root: str):
        self.beginResetModel()
        self.files, self.root, self.total_hits = [], root, 0
        self.endResetModel()

    def append(self, results: list[FileResult]):
        if not results:
            return
        n = len(self.files)
        self.beginInsertRows(QModelIndex(), n, n + len(results) - 1)
        for r in results:
            self.files.append(FileNode(r, self.root))
            self.total_hits += r.match_count
        self.endInsertRows()

    def sort_by_path(self):
        self.layoutAboutToBeChanged.emit()
        old = self.persistentIndexList()
        old_nodes = [(i, self.files[i.row()] if i.internalId() == 0 else self.files[i.internalId() - 1]) for i in old]
        self.files.sort(key=lambda f: (f.folder.lower(), f.name.lower()))
        pos = {id(f): r for r, f in enumerate(self.files)}
        new = []
        for idx, node in old_nodes:
            r = pos[id(node)]
            new.append(self.createIndex(r, 0, 0) if idx.internalId() == 0 else self.createIndex(idx.row(), 0, r + 1))
        self.changePersistentIndexList(old, new)
        self.layoutChanged.emit()

    # Qt API --------------------------------------------------------------- #

    def index(self, row, column, parent=QModelIndex()):
        if column != 0 or row < 0:
            return QModelIndex()
        if not parent.isValid():
            return self.createIndex(row, 0, 0) if row < len(self.files) else QModelIndex()
        if parent.internalId() == 0:
            return self.createIndex(row, 0, parent.row() + 1)
        return QModelIndex()

    def parent(self, index=QModelIndex()):
        if not index.isValid() or index.internalId() == 0:
            return QModelIndex()
        return self.createIndex(index.internalId() - 1, 0, 0)

    def rowCount(self, parent=QModelIndex()):
        if not parent.isValid():
            return len(self.files)
        if parent.internalId() == 0:
            return len(self.files[parent.row()].result.hits)
        return 0

    def columnCount(self, parent=QModelIndex()):
        return 1

    def hasChildren(self, parent=QModelIndex()):
        return not parent.isValid() or parent.internalId() == 0

    def data(self, index, role=Qt.ItemDataRole.DisplayRole):
        if not index.isValid():
            return None
        fid = index.internalId()
        if fid == 0:
            node = self.files[index.row()]
            if role == KIND_ROLE:
                return FILE
            if role == DATA_ROLE:
                return node
            if role in (Qt.ItemDataRole.DisplayRole, Qt.ItemDataRole.ToolTipRole):
                return node.result.path
        else:
            node = self.files[fid - 1]
            hit = node.result.hits[index.row()]
            if role == KIND_ROLE:
                return HIT
            if role == DATA_ROLE:
                return node, hit
            if role == Qt.ItemDataRole.DisplayRole:
                return f"{hit.line}: {hit.text}"
        return None

    def node_and_hit(self, index) -> tuple[FileNode | None, LineHit | None]:
        if not index.isValid():
            return None, None
        if index.internalId() == 0:
            node = self.files[index.row()]
            return node, (node.result.hits[0] if node.result.hits else None)
        return self.data(index, DATA_ROLE)


class ResultDelegate(QStyledItemDelegate):
    FILE_H = 26
    HIT_H = 22
    GUTTER = 44

    def __init__(self, view: QTreeView, mono: QFont, ui: QFont):
        super().__init__(view)
        self.view = view
        self.mono = mono
        self.ui = ui
        self.ui_bold = QFont(ui)
        self.ui_bold.setWeight(QFont.Weight.DemiBold)
        self.small = QFont(ui)
        self.small.setPointSizeF(ui.pointSizeF() - 1)
        self.fm_mono = QFontMetrics(mono)
        self.fm_ui = QFontMetrics(ui)
        self.fm_bold = QFontMetrics(self.ui_bold)
        self.fm_small = QFontMetrics(self.small)
        self._tok_cache: dict = {}

    def sizeHint(self, option, index):
        return QSize(100, self.FILE_H if index.data(KIND_ROLE) == FILE else self.HIT_H)

    def paint(self, p: QPainter, option: QStyleOptionViewItem, index):
        p.save()
        r = QRect(option.rect)
        # Fill across the full row, including indentation, for a clean selection band.
        band = QRect(0, r.top(), self.view.viewport().width(), r.height())
        if option.state & QStyle.StateFlag.State_Selected:
            p.fillRect(band, C.SELECT)
        elif option.state & QStyle.StateFlag.State_MouseOver:
            p.fillRect(band, C.HOVER)

        if index.data(KIND_ROLE) == FILE:
            self._paint_file(p, r, index.data(DATA_ROLE))
        else:
            node, hit = index.data(DATA_ROLE)
            self._paint_hit(p, r, node, hit)
        p.restore()

    def _paint_file(self, p: QPainter, r: QRect, node: FileNode):
        x = r.left() + 2
        right = r.right() - 10
        cy = r.center().y()

        # Count pill on the right.
        res = node.result
        count = f"{res.match_count:,}"
        cw = self.fm_small.horizontalAdvance(count) + 14
        pill = QRectF(right - cw, cy - 9, cw, 18)
        p.setRenderHint(QPainter.RenderHint.Antialiasing)
        p.setPen(Qt.PenStyle.NoPen)
        p.setBrush(C.RAISED)
        p.drawRoundedRect(pill, 9, 9)
        p.setFont(self.small)
        p.setPen(C.DIM)
        p.drawText(pill, Qt.AlignmentFlag.AlignCenter, count)

        avail = int(pill.left()) - 10 - x
        p.setFont(self.ui_bold)
        p.setPen(C.BRIGHT)
        name = self.fm_bold.elidedText(node.name, Qt.TextElideMode.ElideMiddle, avail)
        p.drawText(QRect(x, r.top(), avail, r.height()), Qt.AlignmentFlag.AlignVCenter, name)
        x += self.fm_bold.horizontalAdvance(name) + 8
        avail = int(pill.left()) - 10 - x
        if node.folder and avail > 30:
            p.setFont(self.ui)
            p.setPen(C.FAINT)
            folder = self.fm_ui.elidedText(node.folder, Qt.TextElideMode.ElideLeft, avail)
            p.drawText(QRect(x, r.top(), avail, r.height()), Qt.AlignmentFlag.AlignVCenter, folder)

    def _tokens(self, lexer, text):
        key = (lexer.name, text)
        toks = self._tok_cache.get(key)
        if toks is None:
            if len(self._tok_cache) > 20000:
                self._tok_cache.clear()
            toks = lexer.tokenize(text, 0)[0]
            self._tok_cache[key] = toks
        return toks

    def _paint_hit(self, p: QPainter, r: QRect, node: FileNode, hit: LineHit):
        fm = self.fm_mono
        p.setFont(self.mono)
        p.setPen(C.GUTTER)
        gutter = QRect(r.left(), r.top(), self.GUTTER - 10, r.height())
        p.drawText(gutter, Qt.AlignmentFlag.AlignVCenter | Qt.AlignmentFlag.AlignRight, str(hit.line))

        x0 = r.left() + self.GUTTER
        right = r.right() - 8
        base = r.top() + (r.height() + fm.ascent() - fm.descent()) // 2
        text, spans = hit.text, hit.spans
        if "\t" in text:
            spans = _remap_spans_for_tabs(text, spans)
            text = text.replace("\t", "    ")
        n = len(text)
        if not n:
            return

        # Per-character color from the lexer, then draw runs of equal color.
        colors = [None] * n
        for s, e, t in self._tokens(node.lexer, text):
            c = TOKEN_QCOLORS.get(t)
            if c is not None:
                colors[s:e] = [c] * (e - s)

        # Match backgrounds underneath.
        p.setRenderHint(QPainter.RenderHint.Antialiasing)
        p.setPen(Qt.PenStyle.NoPen)
        p.setBrush(C.HIT_BG)
        for a, b in spans:
            xa = x0 + fm.horizontalAdvance(text, a)
            if xa >= right:
                break
            xb = min(right, x0 + fm.horizontalAdvance(text, b))
            p.drawRoundedRect(QRectF(xa - 1, r.top() + 3, xb - xa + 2, r.height() - 6), 3, 3)

        x = x0
        i = 0
        while i < n and x < right:
            c = colors[i]
            j = i + 1
            while j < n and colors[j] is c:
                j += 1
            seg = text[i:j]
            w = fm.horizontalAdvance(seg)
            if x + w > right:
                seg = fm.elidedText(seg, Qt.TextElideMode.ElideRight, right - x)
                w = fm.horizontalAdvance(seg)
            p.setPen(c or C.TEXT)
            p.drawText(x, base, seg)
            x += w
            i = j


def _remap_spans_for_tabs(text: str, spans):
    out = []
    for a, b in spans:
        out.append((a + 3 * text.count("\t", 0, a), b + 3 * text.count("\t", 0, b)))
    return out


class ResultsView(QTreeView):
    activated_hit = Signal(QModelIndex)

    def __init__(self):
        super().__init__()
        self.placeholder = "Pick a folder, type what you're looking for, press Enter."
        self.setHeaderHidden(True)
        self.setUniformRowHeights(False)
        self.setMouseTracking(True)
        self.setIndentation(16)
        self.setAnimated(False)
        self.setExpandsOnDoubleClick(False)
        self.setSelectionMode(QAbstractItemView.SelectionMode.SingleSelection)
        self.setVerticalScrollMode(QAbstractItemView.ScrollMode.ScrollPerPixel)
        self.setHorizontalScrollBarPolicy(Qt.ScrollBarPolicy.ScrollBarAlwaysOff)
        self.setContextMenuPolicy(Qt.ContextMenuPolicy.CustomContextMenu)
        self.doubleClicked.connect(self._on_double)

    def _on_double(self, index):
        if index.data(KIND_ROLE) == FILE:
            self.setExpanded(index, not self.isExpanded(index))
        else:
            self.activated_hit.emit(index)

    def keyPressEvent(self, e):
        if e.key() in (Qt.Key.Key_Return, Qt.Key.Key_Enter):
            idx = self.currentIndex()
            if idx.isValid():
                self.activated_hit.emit(idx)
                return
        super().keyPressEvent(e)

    def paintEvent(self, e):
        super().paintEvent(e)
        if self.model() is not None and self.model().rowCount() == 0 and self.placeholder:
            p = QPainter(self.viewport())
            p.setPen(C.FAINT)
            r = self.viewport().rect().adjusted(24, 0, -24, 0)
            p.drawText(r, Qt.AlignmentFlag.AlignCenter | Qt.TextFlag.TextWordWrap, self.placeholder)


# --------------------------------------------------------------------------- #
# Preview
# --------------------------------------------------------------------------- #

_ASTRAL = re.compile("[\U00010000-\U0010FFFF]")


class LineNumberArea(QWidget):
    def __init__(self, editor: "CodeView"):
        super().__init__(editor)
        self.editor = editor

    def sizeHint(self):
        return QSize(self.editor.gutter_width(), 0)

    def paintEvent(self, e):
        self.editor.paint_gutter(e)


HIGHLIGHT_LIMIT = 32 * 1024 * 1024  # characters; larger files are shown uncolored
MD_EXTS = (".md", ".markdown", ".mdx")


def read_text(path: str) -> tuple[str | None, str]:
    """Read and decode a file for preview. Returns (text, error_message)."""
    try:
        with open(path, "rb") as fh:
            data = fh.read()
    except OSError as e:
        return None, f"Can't open file:\n{e}"
    text = decode(data)
    if text is None:
        return None, "Binary file - no preview."
    return text.replace("\r\n", "\n").replace("\r", "\n"), ""


def match_selections(doc, text: str, pattern: re.Pattern[str], fmt: QTextCharFormat, limit: int = 5000):
    """ExtraSelections for every match of `pattern` in `text` (the document's own text)."""
    has_astral = _ASTRAL.search(text) is not None
    sels = []
    last_i = last_u = 0
    for m in pattern.finditer(text):
        s, e = m.span()
        if s == e:
            continue
        if has_astral:  # Qt positions are UTF-16 code units
            us = last_u + (s - last_i) + len(_ASTRAL.findall(text, last_i, s))
            ue = us + (e - s) + len(_ASTRAL.findall(text, s, e))
            last_i, last_u = s, us
        else:
            us, ue = s, e
        cur = QTextCursor(doc)
        cur.setPosition(us)
        cur.setPosition(ue, QTextCursor.MoveMode.KeepAnchor)
        sel = QTextEdit.ExtraSelection()
        sel.cursor = cur
        sel.format = fmt
        sels.append(sel)
        if len(sels) >= limit:
            break
    return sels


def _fmt(bg: QColor, full_width=False) -> QTextCharFormat:
    f = QTextCharFormat()
    f.setBackground(bg)
    if full_width:
        f.setProperty(QTextFormat.Property.FullWidthSelection, True)
    return f


class CodeView(QPlainTextEdit):
    def __init__(self, mono: QFont):
        super().__init__()
        self.setReadOnly(True)
        self.setFont(mono)
        self.setLineWrapMode(QPlainTextEdit.LineWrapMode.NoWrap)
        self.setTextInteractionFlags(Qt.TextInteractionFlag.TextSelectableByMouse |
                                     Qt.TextInteractionFlag.TextSelectableByKeyboard)
        self.setTabStopDistance(QFontMetrics(mono).horizontalAdvance(" ") * 4)
        self.setCenterOnScroll(False)
        self.gutter = LineNumberArea(self)
        self.target_line = 0
        self.path = None
        self.highlighter: LazyHighlighter | None = None
        self._match_sel: list[QTextEdit.ExtraSelection] = []
        self.blockCountChanged.connect(self._update_margins)
        self.updateRequest.connect(self._update_gutter)
        self._update_margins()

    # gutter --------------------------------------------------------------- #

    def gutter_width(self):
        digits = max(3, len(str(self.blockCount())))
        return 22 + self.fontMetrics().horizontalAdvance("9") * digits

    def _update_margins(self, *_):
        self.setViewportMargins(self.gutter_width(), 0, 0, 0)

    def _update_gutter(self, rect, dy):
        if dy:
            self.gutter.scroll(0, dy)
        else:
            self.gutter.update(0, rect.y(), self.gutter.width(), rect.height())

    def resizeEvent(self, e):
        super().resizeEvent(e)
        cr = self.contentsRect()
        self.gutter.setGeometry(QRect(cr.left(), cr.top(), self.gutter_width(), cr.height()))

    def paint_gutter(self, e):
        p = QPainter(self.gutter)
        p.setFont(self.font())
        p.fillRect(e.rect(), C.PANEL)
        block = self.firstVisibleBlock()
        num = block.blockNumber()
        top = round(self.blockBoundingGeometry(block).translated(self.contentOffset()).top())
        h = round(self.blockBoundingRect(block).height())
        w = self.gutter.width() - 12
        while block.isValid() and top <= e.rect().bottom():
            if block.isVisible() and top + h >= e.rect().top():
                p.setPen(C.BRIGHT if num + 1 == self.target_line else C.GUTTER)
                p.drawText(0, top, w, h, Qt.AlignmentFlag.AlignRight | Qt.AlignmentFlag.AlignVCenter, str(num + 1))
            block = block.next()
            top += h
            num += 1

    # content -------------------------------------------------------------- #

    def _detach_highlighter(self):
        if self.highlighter is not None:
            self.highlighter.detach()
            self.highlighter = None

    def show_message(self, msg: str):
        self.path = None
        self.target_line = 0
        self._detach_highlighter()
        self.setExtraSelections([])
        self.setPlainText(msg)

    def load(self, path: str, text: str, pattern: re.Pattern[str] | None):
        self._detach_highlighter()     # don't color the old file's text again
        self.path = path
        self.setPlainText(text)
        lexer = lexer_for_path(path)
        if lexer.name != "Plain text" and len(text) <= HIGHLIGHT_LIMIT:
            self.highlighter = LazyHighlighter(self, lexer)
        self._match_sel = (match_selections(self.document(), text, pattern, _fmt(C.MATCH_BG))
                           if pattern else [])

    def goto(self, line: int, col: int, length: int):
        self.target_line = line
        doc = self.document()
        block = doc.findBlockByNumber(max(0, line - 1))
        if not block.isValid():
            return
        line_text = block.text()
        u_col = len(line_text[:col - 1].encode("utf-16-le")) // 2
        u_len = len(line_text[col - 1:col - 1 + length].encode("utf-16-le")) // 2

        cur_line = QTextEdit.ExtraSelection()
        cur_line.format = _fmt(C.CURLINE, full_width=True)
        cur_line.cursor = QTextCursor(block)

        target = QTextEdit.ExtraSelection()
        tc = QTextCursor(block)
        tc.setPosition(block.position() + u_col)
        tc.setPosition(block.position() + u_col + u_len, QTextCursor.MoveMode.KeepAnchor)
        target.cursor = tc
        target.format = _fmt(C.TARGET_BG)

        self.setExtraSelections([cur_line, *self._match_sel, target])

        # Scroll so the line sits about a third of the way down.
        c = QTextCursor(block)
        c.setPosition(block.position() + u_col)
        self.setTextCursor(c)
        sb = self.verticalScrollBar()
        visible = max(1, self.viewport().height() // max(1, self.fontMetrics().lineSpacing()))
        sb.setValue(max(0, line - 1 - visible // 3))
        hb = self.horizontalScrollBar()
        x = self.cursorRect(c).left()
        if x > self.viewport().width() - 40:
            hb.setValue(hb.value() + x - self.viewport().width() // 2)
        elif col < 40:
            hb.setValue(0)
        if self.highlighter is not None:
            self.highlighter.refresh()
        self.gutter.update()


class MarkdownView(QTextBrowser):
    """Rendered Markdown. Search matches are found again in the rendered text,
    and the n-th match in the source maps to the n-th match on the page."""

    def __init__(self, ui_family: str, mono_family: str):
        super().__init__()
        self.setOpenLinks(False)
        self.anchorClicked.connect(self._on_link)
        self.document().setDocumentMargin(28)
        self.css = mdrender.stylesheet(ui_family, mono_family)
        self.path = None
        self._line_starts: list[int] = [0]
        self._src_starts: list[int] = []
        self._sels: list[QTextEdit.ExtraSelection] = []

    def load(self, path: str, text: str, pattern: re.Pattern[str] | None):
        base = os.path.dirname(path)
        doc = self.document()
        doc.setDefaultStyleSheet(self.css)
        doc.setBaseUrl(QUrl.fromLocalFile(base + os.sep))
        self.setSearchPaths([base])
        rendered = mdrender.render(text, base)
        if rendered is None:
            self.setMarkdown(text)
        else:
            self.setHtml(rendered)
        self.path = path
        self._line_starts = [0] + [m.end() for m in re.finditer("\n", text)]
        self._src_starts = [m.start() for m in pattern.finditer(text) if m.end() > m.start()] if pattern else []
        self._sels = match_selections(doc, doc.toRawText(), pattern, _fmt(C.MATCH_BG)) if pattern else []
        self.setExtraSelections(self._sels)
        self.verticalScrollBar().setValue(0)

    def goto(self, line: int, col: int):
        sb = self.verticalScrollBar()
        if not self._sels:
            # The match only exists in Markdown syntax; land proportionally.
            sb.setValue(int(sb.maximum() * (line - 1) / max(1, len(self._line_starts) - 1)))
            return
        offset = self._line_starts[min(line, len(self._line_starts)) - 1] + col - 1
        k = min(bisect.bisect_left(self._src_starts, offset), len(self._sels) - 1)
        target = QTextEdit.ExtraSelection()
        target.cursor = self._sels[k].cursor
        target.format = _fmt(C.TARGET_BG)
        self.setExtraSelections([*self._sels, target])
        rect = self.cursorRect(target.cursor)
        sb.setValue(sb.value() + rect.top() - self.viewport().height() // 3)

    def _on_link(self, url: QUrl):
        if url.scheme() in ("http", "https", "mailto"):
            QDesktopServices.openUrl(url)
        elif url.hasFragment() and not url.path():
            self.scrollToAnchor(url.fragment())
        elif self.path:
            target = url.toLocalFile() if url.isLocalFile() else os.path.join(os.path.dirname(self.path), url.path())
            if os.path.exists(target):
                open_with_system(target)


# --------------------------------------------------------------------------- #
# Main window
# --------------------------------------------------------------------------- #

def _label(text, name="fieldLabel"):
    l = QLabel(text)
    l.setObjectName(name)
    return l


class MainWindow(QMainWindow):
    def __init__(self, initial_root: str | None = None):
        super().__init__()
        self.setWindowTitle(APP_NAME)
        self.setAcceptDrops(True)
        self.settings = QSettings(APP_NAME, APP_NAME)
        self.search: Search | None = None
        self.pattern: re.Pattern[str] | None = None
        self.editors = detect_editors()

        app_font = QApplication.font()
        self.ui_font = app_font
        self.mono = QFont(pick_font(["Cascadia Mono", "JetBrains Mono", "Consolas", "SF Mono", "Menlo",
                                     "DejaVu Sans Mono", "Liberation Mono"],
                                    QFontDatabase.systemFont(QFontDatabase.SystemFont.FixedFont)))
        self.mono.setPointSizeF(max(9.5, app_font.pointSizeF()))
        self.mono.setStyleHint(QFont.StyleHint.Monospace)

        self._build()
        self._restore(initial_root)

        self.pump = QTimer(self)
        self.pump.setInterval(40)
        self.pump.timeout.connect(self._drain)

    # layout --------------------------------------------------------------- #

    def _build(self):
        root = QWidget(objectName="root")
        outer = QVBoxLayout(root)
        outer.setContentsMargins(12, 12, 12, 6)
        outer.setSpacing(10)

        # Query row
        q_row = QHBoxLayout()
        q_row.setSpacing(6)
        self.query = QLineEdit(objectName="query")
        self.query.setPlaceholderText("Find in files")
        self.query.setClearButtonEnabled(True)
        self.query.returnPressed.connect(self.start_search)
        self.query.textChanged.connect(lambda: self._set_invalid(self.query, False))
        q_row.addWidget(self.query, 1)

        self.t_case = self._toggle("Aa", "Match case  (Alt+C)", "Alt+C")
        self.t_word = self._toggle("ab", "Whole word  (Alt+W)", "Alt+W")
        self.t_regex = self._toggle(".*", "Regular expression  (Alt+R)", "Alt+R")
        self.t_word.setText("\u2039ab\u203a")
        for t in (self.t_case, self.t_word, self.t_regex):
            t.setFixedHeight(34)
            q_row.addWidget(t)

        self.go = QPushButton("Search", objectName="primary")
        self.go.setFixedHeight(34)
        self.go.setMinimumWidth(92)
        self.go.clicked.connect(self._go_clicked)
        q_row.addWidget(self.go)
        outer.addLayout(q_row)

        # Scope row
        s_row = QHBoxLayout()
        s_row.setSpacing(6)
        s_row.addWidget(_label("In"))
        self.folder = QLineEdit()
        self.folder.setPlaceholderText("Folder to search")
        fs = QFileSystemModel(self)
        fs.setFilter(QDir.Filter.AllDirs | QDir.Filter.NoDotAndDotDot | QDir.Filter.Drives)
        fs.setRootPath("")
        comp = QCompleter(fs, self)
        comp.setCaseSensitivity(Qt.CaseSensitivity.CaseInsensitive)
        self.folder.setCompleter(comp)
        self.folder.returnPressed.connect(self.start_search)
        self.folder.textChanged.connect(lambda: self._set_invalid(self.folder, False))
        self.folder.textChanged.connect(self._update_title)
        s_row.addWidget(self.folder, 3)
        browse = QPushButton("Browse\u2026")
        browse.clicked.connect(self._browse)
        s_row.addWidget(browse)
        s_row.addSpacing(10)

        s_row.addWidget(_label("Files"))
        self.include = QLineEdit()
        self.include.setPlaceholderText("source & text files")
        self.include.setToolTip("Extensions to search, e.g.  cs, json, txt\n"
                                "Leave empty for the built-in list of source/text types.\n"
                                "Use * to search every file that isn't binary.")
        self.include.returnPressed.connect(self.start_search)
        s_row.addWidget(self.include, 2)
        s_row.addSpacing(10)

        s_row.addWidget(_label("Skip"))
        self.exclude = QLineEdit()
        self.exclude.setToolTip("Folder names that are never entered.")
        self.exclude.returnPressed.connect(self.start_search)
        s_row.addWidget(self.exclude, 2)
        outer.addLayout(s_row)

        # Panels
        split = QSplitter(Qt.Orientation.Horizontal)
        split.setChildrenCollapsible(False)
        self.split = split

        # results panel
        rp = QFrame(objectName="panel")
        rl = QVBoxLayout(rp)
        rl.setContentsMargins(1, 1, 1, 1)
        rl.setSpacing(0)
        rh = QFrame(objectName="panelHeader")
        rhl = QHBoxLayout(rh)
        rhl.setContentsMargins(12, 6, 6, 6)
        self.summary = _label("Results", "dim")
        rhl.addWidget(self.summary, 1)
        exp = QToolButton(objectName="flat", text="Expand all")
        exp.clicked.connect(lambda: self.view.expandAll())
        col = QToolButton(objectName="flat", text="Collapse all")
        col.clicked.connect(lambda: self.view.collapseAll())
        rhl.addWidget(exp)
        rhl.addWidget(col)
        rl.addWidget(rh)

        self.model = ResultsModel()
        self.view = ResultsView()
        self.view.setModel(self.model)
        self.view.setItemDelegate(ResultDelegate(self.view, self.mono, self.ui_font))
        self.view.selectionModel().currentChanged.connect(self._on_current)
        self.view.activated_hit.connect(self._open_index)
        self.view.customContextMenuRequested.connect(self._context_menu)
        rl.addWidget(self.view)
        split.addWidget(rp)

        # preview panel
        pp = QFrame(objectName="panel")
        pl = QVBoxLayout(pp)
        pl.setContentsMargins(1, 1, 1, 1)
        pl.setSpacing(0)
        ph = QFrame(objectName="panelHeader")
        phl = QHBoxLayout(ph)
        phl.setContentsMargins(12, 6, 6, 6)
        phl.setSpacing(0)
        self.preview_path = _label("", "previewPath")
        self.preview_path.setTextInteractionFlags(Qt.TextInteractionFlag.TextSelectableByMouse)
        phl.addWidget(self.preview_path, 1)

        self.md_toggle = QWidget()
        tl = QHBoxLayout(self.md_toggle)
        tl.setContentsMargins(0, 0, 10, 0)
        tl.setSpacing(0)
        self.md_group = QButtonGroup(self)
        for side, label in (("left", "Preview"), ("right", "Source")):
            b = QToolButton(objectName="seg", text=label)
            b.setProperty("side", side)
            b.setCheckable(True)
            b.setFocusPolicy(Qt.FocusPolicy.NoFocus)
            self.md_group.addButton(b)
            tl.addWidget(b)
        self.md_preview_btn, self.md_source_btn = self.md_group.buttons()
        self.md_group.buttonClicked.connect(self._md_mode_changed)
        self.md_toggle.setVisible(False)
        phl.addWidget(self.md_toggle)

        self.reveal_btn = QToolButton(objectName="flat", text="Show in folder")
        self.reveal_btn.clicked.connect(lambda: self._with_current(lambda n, h: reveal_in_folder(n.result.path)))
        phl.addWidget(self.reveal_btn)
        phl.addSpacing(6)

        self.open_btn = QPushButton(objectName="openBtn")
        self.open_btn.clicked.connect(lambda: self._open_index(self.view.currentIndex()))
        self.open_menu_btn = QToolButton(objectName="split", text="\u25be")
        self.open_menu_btn.setPopupMode(QToolButton.ToolButtonPopupMode.InstantPopup)
        menu = QMenu(self)
        for i, (label, _) in enumerate(self.editors):
            act = menu.addAction(label)
            act.triggered.connect(lambda _=False, i=i: self._choose_editor(i))
        self.open_menu_btn.setMenu(menu)
        phl.addWidget(self.open_btn)
        phl.addWidget(self.open_menu_btn)
        pl.addWidget(ph)

        self.code = CodeView(self.mono)
        self.mdview = MarkdownView(self.ui_font.family(), self.mono.family())
        self.stack = QStackedWidget()
        self.stack.addWidget(self.code)
        self.stack.addWidget(self.mdview)
        pl.addWidget(self.stack)
        split.addWidget(pp)
        split.setStretchFactor(0, 4)
        split.setStretchFactor(1, 6)
        outer.addWidget(split, 1)
        self.setCentralWidget(root)

        self.status = _label("", "dim")
        self.timing = _label("", "dim")
        sb = self.statusBar()
        sb.setSizeGripEnabled(False)
        sb.addWidget(self.status, 1)
        sb.addPermanentWidget(self.timing)

        QShortcut(QKeySequence("Ctrl+F"), self, lambda: (self.query.setFocus(), self.query.selectAll()))
        QShortcut(QKeySequence("Ctrl+L"), self, lambda: (self.folder.setFocus(), self.folder.selectAll()))
        QShortcut(QKeySequence("Escape"), self, self._escape)
        QShortcut(QKeySequence("F4"), self, lambda: self._open_index(self.view.currentIndex()))
        QShortcut(QKeySequence("F8"), self, lambda: self._step(1))
        QShortcut(QKeySequence("Shift+F8"), self, lambda: self._step(-1))
        self._set_preview_enabled(False)

    def _toggle(self, text, tip, shortcut):
        b = QToolButton(objectName="toggle", text=text)
        b.setCheckable(True)
        b.setToolTip(tip)
        b.setFont(self.mono)
        b.setFocusPolicy(Qt.FocusPolicy.NoFocus)
        QShortcut(QKeySequence(shortcut), self, b.toggle)
        return b

    # settings ------------------------------------------------------------- #

    def _restore(self, initial_root):
        s = self.settings
        geo = s.value("geometry")
        if geo is not None:
            self.restoreGeometry(geo)
        else:
            self.resize(1280, 780)
        st = s.value("splitter")
        if st is not None:
            self.split.restoreState(st)
        else:
            self.split.setSizes([480, 720])
        self.folder.setText(initial_root or s.value("folder", "", str))
        self.include.setText(s.value("include", "", str))
        self.exclude.setText(s.value("exclude", " ".join(DEFAULT_EXCLUDED_DIRS), str))
        self.exclude.setCursorPosition(0)
        self.t_case.setChecked(s.value("case", False, bool))
        self.t_word.setChecked(s.value("word", False, bool))
        self.t_regex.setChecked(s.value("regex", False, bool))
        (self.md_preview_btn if s.value("md_rendered", True, bool) else self.md_source_btn).setChecked(True)
        self.editor_index = min(s.value("editor", 0, int), len(self.editors) - 1)
        self._choose_editor(self.editor_index)

    def closeEvent(self, e):
        if self.search:
            self.search.cancel()
        shutdown_pool()
        s = self.settings
        s.setValue("geometry", self.saveGeometry())
        s.setValue("splitter", self.split.saveState())
        s.setValue("folder", self.folder.text())
        s.setValue("include", self.include.text())
        s.setValue("exclude", self.exclude.text())
        s.setValue("case", self.t_case.isChecked())
        s.setValue("word", self.t_word.isChecked())
        s.setValue("regex", self.t_regex.isChecked())
        s.setValue("editor", self.editor_index)
        s.setValue("md_rendered", self.md_preview_btn.isChecked())
        super().closeEvent(e)

    # actions -------------------------------------------------------------- #

    def _update_title(self, *_):
        p = self.folder.text().strip().rstrip("\\/")
        name = os.path.basename(p) or p
        self.setWindowTitle(f"{name} \u2013 {APP_NAME}" if name else APP_NAME)

    def _browse(self):
        d = QFileDialog.getExistingDirectory(self, "Folder to search", self.folder.text() or os.path.expanduser("~"))
        if d:
            self.folder.setText(os.path.normpath(d))
            self.query.setFocus()

    def _choose_editor(self, i):
        self.editor_index = i
        label = self.editors[i][0]
        self.open_btn.setText("Open" if label == "System default" else f"Open in {label}")
        self.open_btn.setToolTip("Open at the selected line  (F4)")

    def _escape(self):
        if self.search and not self.search.done.is_set():
            self.search.cancel()
        elif self.query.hasFocus() and self.query.text():
            self.query.clear()

    def _go_clicked(self):
        if self.search and not self.search.done.is_set():
            self.search.cancel()
        else:
            self.start_search()

    def _set_invalid(self, w: QLineEdit, bad: bool, tip: str = ""):
        if w.property("invalid") == bad:
            return
        w.setProperty("invalid", bad)
        w.style().unpolish(w)
        w.style().polish(w)
        if bad:
            self.status.setText(tip)

    def start_search(self):
        if self.search and not self.search.done.is_set():
            self.search.cancel()

        query = self.query.text()
        folder = os.path.expanduser(self.folder.text().strip().strip('"'))
        if not query:
            self.query.setFocus()
            return
        if not folder or not os.path.isdir(folder):
            self._set_invalid(self.folder, True, "That folder doesn't exist.")
            self.folder.setFocus()
            return
        folder = os.path.abspath(folder)

        inc = self.include.text().strip()
        exts = parse_extensions(inc) if inc else set(DEFAULT_EXTENSIONS)
        names = exts if inc and exts is not None else None  # typed names like "Makefile" also work
        excluded = {p.lower() for p in re.split(r"[,;\s]+", self.exclude.text()) if p}
        opts = SearchOptions(root=folder, query=query, regex=self.t_regex.isChecked(),
                             case_sensitive=self.t_case.isChecked(), whole_word=self.t_word.isChecked(),
                             extensions=exts, filenames=names, excluded_dirs=excluded)
        try:
            self.search = Search(opts)
        except QueryError as e:
            self._set_invalid(self.query, True, str(e))
            return
        self.pattern = self.search.pattern
        self.model.reset(folder)
        self.view.placeholder = ""
        self.code.show_message("")
        self.mdview.path = None
        self.stack.setCurrentWidget(self.code)
        self.md_toggle.setVisible(False)
        self.preview_path.setText("")
        self._set_preview_enabled(False)
        self._set_running(True)
        self.status.setText("Searching\u2026")
        self.search.start()
        self.pump.start()

    def _set_running(self, running: bool):
        self.go.setText("Stop" if running else "Search")
        self.go.setProperty("running", running)
        self.go.style().unpolish(self.go)
        self.go.style().polish(self.go)

    def _drain(self):
        s = self.search
        if s is None:
            return
        batch: list[FileResult] = []
        finished = False
        get = s.results.get_nowait
        try:
            for _ in range(2000):
                r = get()
                if r is None:
                    finished = True
                    break
                batch.append(r)
        except Exception:
            pass

        if batch:
            first = self.model.rowCount() == 0
            start = self.model.rowCount()
            self.model.append(batch)
            # Expand new files while the list is still small enough to read.
            if self.model.total_hits < 5000:
                for row in range(start, self.model.rowCount()):
                    self.view.setExpanded(self.model.index(row, 0), True)
            if first:
                self._select_first()
        self._update_summary(running=not finished)
        if finished:
            self.pump.stop()
            self._finish()

    def _finish(self):
        st = self.search.stats
        self._set_running(False)
        self.model.sort_by_path()
        if not self.view.currentIndex().isValid():
            self._select_first()
        mb = st.bytes_read / (1024 * 1024)
        state = "Stopped. " if st.cancelled else ""
        self.status.setText(f"{state}Searched {st.files_scanned:,} files ({mb:,.1f} MB)"
                            + (f", {st.errors} unreadable" if st.errors else ""))
        self.timing.setText(f"{st.elapsed * 1000:,.0f} ms" if st.elapsed < 1 else f"{st.elapsed:,.2f} s")
        if self.model.rowCount() == 0:
            self.view.placeholder = "No matches." if not st.cancelled else "Stopped."
            self.view.viewport().update()

    def _update_summary(self, running: bool):
        files, hits = self.model.rowCount(), self.model.total_hits
        if files == 0:
            self.summary.setText("Searching\u2026" if running else "No results")
        else:
            self.summary.setText(f"{hits:,} match{'es' if hits != 1 else ''} in {files:,} file{'s' if files != 1 else ''}")
        if running and self.search:
            self.timing.setText(f"{self.search.elapsed:.1f} s")

    def _select_first(self):
        if self.model.rowCount() == 0:
            return
        f = self.model.index(0, 0)
        idx = self.model.index(0, 0, f) if self.model.rowCount(f) else f
        self.view.setCurrentIndex(idx)

    def _set_preview_enabled(self, on: bool):
        self.open_btn.setEnabled(on)
        self.open_menu_btn.setEnabled(on)
        self.reveal_btn.setEnabled(on)

    def _on_current(self, cur: QModelIndex, _prev=None):
        node, hit = self.model.node_and_hit(cur)
        if node is None:
            return
        path = node.result.path
        is_md = path.lower().endswith(MD_EXTS)
        self.md_toggle.setVisible(is_md)
        rendered = is_md and self.md_preview_btn.isChecked()
        view = self.mdview if rendered else self.code

        if view.path != path:
            text, err = read_text(path)
            if text is None:
                self.code.show_message(err)
                self.stack.setCurrentWidget(self.code)
                self.preview_path.setText(path)
                self._set_preview_enabled(False)
                return
            view.load(path, text, self.pattern)
        self.stack.setCurrentWidget(view)
        self._set_preview_enabled(True)
        if hit:
            if rendered:
                self.mdview.goto(hit.line, hit.column)
            else:
                length = (hit.spans[0][1] - hit.spans[0][0]) if hit.spans else 0
                self.code.goto(hit.line, hit.column, length)
            rel = (node.folder + "/" if node.folder else "") + node.name
            self.preview_path.setText(f"{rel}<span style='color:{C.FAINT.name()}'>&nbsp;&nbsp;:{hit.line}</span>")

    def _md_mode_changed(self, *_):
        self._on_current(self.view.currentIndex())

    def _with_current(self, fn):
        node, hit = self.model.node_and_hit(self.view.currentIndex())
        if node is not None:
            fn(node, hit)

    def _open_index(self, index: QModelIndex):
        node, hit = self.model.node_and_hit(index)
        if node is None:
            return
        line, col = (hit.line, hit.column) if hit else (1, 1)
        label, launch = self.editors[self.editor_index]
        try:
            launch(node.result.path, line, col)
            self.status.setText(f"Opened in {label}" if label != "System default" else "Opened")
        except Exception as e:  # noqa: BLE001
            self.status.setText(f"Couldn't open: {e}")

    def _step(self, d: int):
        """F8 / Shift+F8: move to the next/previous matching line across files."""
        idx = self.view.currentIndex()
        m = self.model
        if m.rowCount() == 0:
            return
        if not idx.isValid():
            self._select_first()
            return
        if idx.internalId() == 0:
            f, r = idx.row(), -1 if d > 0 else m.rowCount(idx)
        else:
            f, r = idx.internalId() - 1, idx.row()
        r += d
        while 0 <= f < m.rowCount():
            n = len(m.files[f].result.hits)
            if 0 <= r < n:
                parent = m.index(f, 0)
                self.view.setExpanded(parent, True)
                self.view.setCurrentIndex(m.index(r, 0, parent))
                return
            f += d
            if 0 <= f < m.rowCount():
                r = 0 if d > 0 else len(m.files[f].result.hits) - 1

    def _context_menu(self, pos: QPoint):
        idx = self.view.indexAt(pos)
        node, hit = self.model.node_and_hit(idx)
        if node is None:
            return
        menu = QMenu(self)
        label = self.editors[self.editor_index][0]
        menu.addAction("Open" if label == "System default" else f"Open in {label}", lambda: self._open_index(idx))
        if label != "System default":
            menu.addAction("Open with default app", lambda: open_with_system(node.result.path))
        menu.addAction("Show in folder", lambda: reveal_in_folder(node.result.path))
        menu.addSeparator()
        clip = QGuiApplication.clipboard()
        menu.addAction("Copy full path", lambda: clip.setText(node.result.path))
        rel = (node.folder + "/" if node.folder else "") + node.name
        menu.addAction("Copy relative path", lambda: clip.setText(rel))
        if hit and idx.internalId() != 0:
            menu.addAction("Copy path:line", lambda: clip.setText(f"{node.result.path}:{hit.line}"))
            menu.addAction("Copy line", lambda: clip.setText(hit.text))
        menu.exec(self.view.viewport().mapToGlobal(pos))

    # drag & drop a folder onto the window --------------------------------- #

    def dragEnterEvent(self, e):
        if e.mimeData().hasUrls():
            e.acceptProposedAction()

    def dropEvent(self, e):
        for url in e.mimeData().urls():
            p = url.toLocalFile()
            if p:
                self.folder.setText(os.path.normpath(p if os.path.isdir(p) else os.path.dirname(p)))
                self.query.setFocus()
                break


def apply_theme(app: QApplication):
    app.setStyle("Fusion")
    pal = QPalette()
    for role, col in (
        (QPalette.ColorRole.Window, C.BG), (QPalette.ColorRole.Base, C.PANEL),
        (QPalette.ColorRole.AlternateBase, C.INPUT), (QPalette.ColorRole.Text, C.TEXT),
        (QPalette.ColorRole.WindowText, C.TEXT), (QPalette.ColorRole.Button, C.INPUT),
        (QPalette.ColorRole.ButtonText, C.TEXT), (QPalette.ColorRole.Highlight, C.SELECT),
        (QPalette.ColorRole.HighlightedText, C.TEXT), (QPalette.ColorRole.ToolTipBase, C.INPUT),
        (QPalette.ColorRole.ToolTipText, C.TEXT), (QPalette.ColorRole.PlaceholderText, C.FAINT),
        (QPalette.ColorRole.Link, C.ACCENT),
    ):
        pal.setColor(role, col)
    pal.setColor(QPalette.ColorGroup.Disabled, QPalette.ColorRole.Text, C.FAINT)
    pal.setColor(QPalette.ColorGroup.Disabled, QPalette.ColorRole.ButtonText, C.FAINT)
    app.setPalette(pal)

    ui = pick_font(["Segoe UI Variable Text", "Segoe UI", "SF Pro Text", "Inter", "Cantarell", "Noto Sans"],
                   app.font())
    f = QFont(ui)
    f.setPointSizeF(9.5)
    app.setFont(f)
    mono = pick_font(["Cascadia Mono", "JetBrains Mono", "Consolas", "SF Mono", "Menlo", "DejaVu Sans Mono"],
                     QFontDatabase.systemFont(QFontDatabase.SystemFont.FixedFont))
    app.setStyleSheet(stylesheet(ui).replace("{mono}", mono))


def folder_from_args(args: list[str]) -> str | None:
    """Folder passed on the command line, e.g. by the Explorer context menu.

    Explorer passes drive roots as "C:\\" which the C runtime turns into C:"
    (the backslash escapes the closing quote), so repair that. Paths with
    spaces that arrive unquoted in several pieces are joined back together.
    """
    if not args:
        return None
    candidates = [args[0], " ".join(args)]
    for raw in candidates:
        p = raw.strip().strip('"').strip()
        if len(p) == 2 and p[1] == ":":
            p += "\\"
        if p and os.path.isdir(p):
            return os.path.abspath(p)
        if p and os.path.isfile(p):
            return os.path.dirname(os.path.abspath(p))
    return None


def main():
    if IS_WIN:
        try:  # own taskbar group + icon instead of python.exe's
            import ctypes
            ctypes.windll.shell32.SetCurrentProcessExplicitAppUserModelID("sift.findinfiles")
        except Exception:
            pass

    if len(sys.argv) > 2 and sys.argv[1] == "--write-icon":
        app = QApplication(sys.argv[:1])
        make_icon(256).save(sys.argv[2])
        return

    app = QApplication(sys.argv)
    app.setApplicationName(APP_NAME)
    app.setApplicationVersion(APP_VERSION)
    apply_theme(app)
    icon = QIcon()
    for s in (16, 24, 32, 48, 64, 128, 256):
        icon.addPixmap(make_icon(s))
    app.setWindowIcon(icon)

    initial = folder_from_args(sys.argv[1:])
    w = MainWindow(initial)
    w.show()
    # Spin up worker processes while the user is still typing.
    threading.Thread(target=warm_pool, daemon=True).start()
    w.query.setFocus()
    sys.exit(app.exec())
