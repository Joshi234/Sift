# Sift

Find-in-files for source trees. Point it at a folder, type a string, and get every matching line grouped by file, with a live preview. One keystroke opens the match in your editor at the exact line and column.

The preview is syntax-highlighted in the One Dark Pro color scheme, and so are the result lines. Markdown files open rendered, with a toggle to switch to the source.

Sift only reads source and text files: `.cs`, `.json`, `.txt`, `.py`, `.ts`, `.xml`, `.yaml`, `.sql` and about 170 other types. Compiled output (`.exe`, `.dll`, `.pdb`, `.obj`, images, archives…) is never opened. Any file that still turns out to be binary (it contains NUL bytes) is skipped.

## Installing

**Installer (recommended):** run `Sift-Setup-1.2.0.exe`. It installs for your Windows account only, so you won't need administrator rights. The default location is `%LOCALAPPDATA%\Programs\Sift`. You can choose:

* **Explorer context menu** (on by default): adds **Search with Sift** when you right-click a folder, a drive, or the empty background of an open folder. Sift opens with that folder selected and the cursor in the search box. On Windows 11 the option is under **Show more options** (or Shift+right-click).
* **Start menu shortcut** (on by default) and **Desktop shortcut** (off by default).

Running the installer again upgrades in place and remembers these choices. To remove Sift, use *Settings → Apps → Installed apps → Sift → Uninstall*. The uninstaller keeps your saved settings unless you tick *Remove my settings*. Silent install and uninstall work too: `Sift-Setup-1.2.0.exe /S`, then `Uninstall.exe /S`.

**Portable:** `Sift-Portable.exe` is a single file that runs from anywhere without installing. It starts a little slower, because it unpacks itself on each launch.

**From source** (Python 3.10+):

```
pip install -r requirements.txt
python sift.py                    # open the app
python sift.py D:\code\MyGame     # open with a folder already filled in
```

The installed `Sift.exe` accepts a folder the same way, so you can call it from scripts or other tools: `Sift.exe "D:\code\MyGame"`.

## Using it

| | |
|---|---|
| **Enter** | Search (works from the query, folder, or filter fields) |
| **Esc** | Stop a running search, or clear the query |
| **↑ / ↓** | Move through results. The preview follows. |
| **F8 / Shift+F8** | Next / previous match, across files |
| **F4** or **double-click** or **Enter** on a result | Open in your editor at that line |
| **Ctrl+F** / **Ctrl+L** | Jump to the query / folder field |
| **Alt+C / Alt+W / Alt+R** | Toggle match case / whole word / regex |
| **Right-click** a result | Open with default app, show in Explorer, copy path / path:line / line |

You can also drag a folder onto the window.

**Files** narrows the search to specific types, e.g. `cs, json, txt`. You can include exact file names like `Makefile`. Leave it empty to use the built-in list of source and text types. Enter `*` to search every file that isn't binary.

**Skip** lists folder names Sift never enters. The defaults are `.git`, `node_modules`, `bin`, `obj`, `.vs`, `packages`, `dist`, `build`, `Library`, `Temp`, and a few more. Clear this field to search everything.

**Open in…**: Sift detects VS Code, Cursor, VSCodium, Notepad++, Sublime Text, Rider, IntelliJ and CLion, and opens files at the exact line and column. Pick one from the ▾ menu next to the Open button. *System default* uses whatever Windows associates with the file type. Your choice is remembered, along with the folder, filters, toggles and window layout.

## Preview

**Syntax highlighting** covers C#, TypeScript/JavaScript (including JSX/TSX), HTML/XML/XAML/Razor (with `<script>` and `<style>` blocks highlighted as JS and CSS), and SQL (T-SQL, Postgres and MySQL keywords). It also covers JSON, CSS/SCSS/Less, Python, YAML, INI/TOML, shell/PowerShell/batch, Markdown source, and a general C-family mode for C, C++, Java, Go, Rust, Kotlin, Swift, PHP and shader languages. Multi-line constructs are tracked across lines: block comments, C# verbatim and raw strings, JS template literals, and HTML tags whose attributes span several lines.

**Markdown** (`.md`, `.markdown`, `.mdx`) opens rendered. The rendering supports headings, lists, task lists, tables, block quotes, images (relative paths work), links (web links open in your browser), and fenced code blocks highlighted by language. Search matches are highlighted on the rendered page, and selecting a result scrolls to that match. Use **Preview / Source** in the preview header to switch views; Sift remembers which one you used.

## Command line

When run from source, the search engine is also available as a grep-style tool:

```
python sift.py --cli D:\code\MyGame "PlayerController" -i cs
python sift.py --cli . "TODO|FIXME" -r          # regex
python sift.py --cli . "Load" -c -w             # case-sensitive, whole word
```

## Performance

Searching is built to stay fast on large trees:

* **Folders are pruned during the walk.** `node_modules`, `.git`, `bin/obj` and the like are never entered. Extension and size checks use the metadata `os.scandir` already returned, so they cost no extra disk calls.
* **A bytes-level prefilter runs before decoding.** Each file is read as raw bytes and checked with a C-speed substring test. Most files don't contain the query and are rejected without being decoded or split into lines. Regex queries get the same benefit when the pattern contains a fixed literal (e.g. `Find\w+\(` prefilters on `Find`).
* **Line numbers are computed only where matches are.** The pattern runs once over the whole file, and line numbers come from match offsets. Files are never split into a list of lines.
* **Real parallelism.** Files are scanned in batches by a pool of worker *processes*, one per CPU core, so the work isn't serialized by Python's GIL. The pool starts while you're typing your first query and is reused by every search after it.
* **Bounded results.** Sift shows up to 1,000 lines per file and about 50,000 lines in total. Past that, every match is still counted exactly and every matching file is still listed, but the extra lines aren't built. A query matching a million lines finishes in about a second.
* **Lazy highlighting.** Only the lines on screen are colored, as they scroll into view. A 50,000-line file opens in about 0.1 s instead of 0.6 s. Jumping deep into it costs one quick pass to find where comments and strings start and end.
* **A UI that doesn't block.** Results stream in batches into a custom Qt model that allocates nothing per row. The preview pane is a native Qt text view that can handle multi-megabyte files.

Measured on a synthetic tree of 25,000 files / 430 MB on a 2-core machine:

| Query | Simple line-by-line search | Sift |
|---|---|---|
| Rare literal (241 hits) | 1,040 ms | 360 ms |
| Case-sensitive literal | – | 280 ms |
| Regex `Find\w+\(\d+\)` | – | 340 ms |
| Common word (1.27 M hits) | – | 1,360 ms |

Times shrink further as you add cores.

## Building it yourself

On Windows, with 64-bit Python 3.10+ (and [NSIS 3](https://nsis.sourceforge.io) for the installer):

```
build.bat
```

This creates a virtual environment, installs PySide6, Markdown and PyInstaller, runs the tests, and builds:

* `dist\portable\Sift.exe`: the single-file portable exe
* `dist\app\Sift\`: the folder build that the installer packages
* `dist\Sift-Setup-1.2.0.exe`: the installer. This step is skipped if NSIS isn't installed.

The PyInstaller settings are in `sift.spec`; set `SIFT_MODE=onedir` for the folder build. The installer script is `installer/sift.nsi`.

To regenerate the icon after changing `make_icon()` in `gui.py`, run `python tools/make_icon.py`. For the installer's wizard images, run `python tools/make_installer_art.py`.

## Project layout

```
sift.py            entry point (kept tiny: worker processes re-import it)
engine.py          search engine: walking, filtering, matching. No dependencies.
gui.py             Qt interface
highlight.py       syntax highlighting: lexers + One Dark Pro colors + lazy Qt highlighter
mdrender.py        Markdown to HTML for the rendered preview
tests/             python tests/test_engine.py  and  python tests/test_highlight.py
sift.spec          PyInstaller build config
build.bat          one-step Windows build
assets/            icon + exe version metadata
installer/         NSIS installer script + wizard images
tools/             make_icon.py, make_installer_art.py
```
