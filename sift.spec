# PyInstaller spec for Sift.
#
#   pyinstaller sift.spec --noconfirm                    -> dist/Sift.exe      (portable, one file)
#   set SIFT_MODE=onedir & pyinstaller sift.spec ...     -> dist/Sift/Sift.exe (folder build, used by the installer)
#
# The folder build starts faster: a one-file exe unpacks itself to a temp
# folder on every launch, the folder build is already unpacked.

import os
import sys

MODE = os.environ.get("SIFT_MODE", "onefile").lower()
WINDOWS = sys.platform == "win32"   # the .ico and version resource only exist for Windows builds
block_cipher = None

# Qt pieces the app never touches. Dropping them keeps the download small and
# startup fast.
QT_UNUSED = (
    "opengl32sw", "Qt6Pdf", "Qt6Qml", "Qt6Quick", "Qt6QmlModels", "Qt6QmlMeta",
    "Qt6QmlWorkerScript", "Qt6VirtualKeyboard", "Qt6Network", "Qt6OpenGL",
    "Qt6Svg", "qpdf", "qtvirtualkeyboard", "qwebgl", "qdirect2d", "qminimal",
    "qoffscreen", "qtuiotouch", "qnetworklistmanager", "qtiff", "qwebp",
    "qicns", "qtga", "qwbmp", "qsvg", "qsvgicon",
)

a = Analysis(
    ["sift.py"],
    pathex=["."],
    binaries=[],
    datas=[],
    hiddenimports=[
        "gui", "engine", "highlight", "mdrender", "cache",
        # python-markdown loads its extensions by name at runtime
        "markdown.extensions.fenced_code", "markdown.extensions.tables",
        "markdown.extensions.sane_lists",
    ],
    hookspath=[],
    runtime_hooks=[],
    excludes=[
        "tkinter", "unittest", "pydoc", "doctest", "xmlrpc", "http.server",
        "PySide6.QtNetwork", "PySide6.QtQml", "PySide6.QtQuick", "PySide6.QtOpenGL",
        "PySide6.QtSvg", "PySide6.QtPdf",
    ],
    noarchive=False,
    optimize=1,
)


def keep(entry):
    path = entry[0].replace("\\", "/").lower()
    name = path.rsplit("/", 1)[-1]
    if any(name.startswith(u.lower()) for u in QT_UNUSED):
        return False
    if "/translations/" in path:   # the UI is English only
        return False
    return True


a.binaries = [b for b in a.binaries if keep(b)]
a.datas = [d for d in a.datas if keep(d)]

pyz = PYZ(a.pure, a.zipped_data, cipher=block_cipher)

common = dict(
    name="Sift",
    console=False,
    debug=False,
    strip=False,
    upx=False,                 # UPX saves little and trips antivirus heuristics
    disable_windowed_traceback=False,
)
if WINDOWS:
    common["icon"] = "assets/sift.ico"
    common["version"] = "assets/version_info.txt"

if MODE == "onedir":
    exe = EXE(pyz, a.scripts, [], exclude_binaries=True, **common)
    coll = COLLECT(exe, a.binaries, a.datas, strip=False, upx=False, name="Sift")
else:
    exe = EXE(pyz, a.scripts, a.binaries, a.datas, [], runtime_tmpdir=None, **common)
