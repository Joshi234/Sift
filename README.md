# Sift

Find-in-files for source trees. Point it at a folder, type a string, and get every matching line grouped by file, with a live preview. One keystroke opens the match in your editor at the exact line and column.

The preview is syntax-highlighted in the One Dark Pro color scheme, and so are the result lines. Markdown files open rendered, with a toggle to switch to the source.

Sift only reads source and text files: `.cs`, `.json`, `.txt`, `.py`, `.ts`, `.xml`, `.yaml`, `.sql` and about 170 other types. Compiled output (`.exe`, `.dll`, `.pdb`, `.obj`, images, archives…) is never opened. Any file that still turns out to be binary (it contains NUL bytes) is skipped.

## Installing

**Installer (recommended):** run `Sift-Setup-1.3.0.exe`. It installs for your Windows account only, so you won't need administrator rights. The default location is `%LOCALAPPDATA%\Programs\Sift`. You can choose:

* **Explorer context menu** (on by default): adds **Search with Sift** when you right-click a folder, a drive, or the empty background of an open folder. Sift opens with that folder selected and the cursor in the search box. On Windows 11 the option is under **Show more options** (or Shift+right-click).
* **Start menu shortcut** (on by default) and **Desktop shortcut** (off by default).

Running the installer again upgrades in place and remembers these choices. To remove Sift, use *Settings → Apps → Installed apps → Sift → Uninstall*. The uninstaller keeps your saved settings unless you tick *Remove my settings*. Silent install and uninstall work too: `Sift-Setup-1.3.0.exe /S`, then `Uninstall.exe /S`.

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

## File cache

Most of a search's time goes into opening and reading files. Sift therefore keeps the files of the folder you're working in **in memory**, and loads them the moment the folder is opened, while you're still typing the query.

* **In memory.** File contents live in shared memory that every search process reads directly, so a search never opens those files. Each file's size and last-edit time are checked on every search. A file that changed since it was cached is read from disk, and the cache then picks up the new version. New files are added after the search that found them. Files beyond the memory limit (default **2 GB**) are read from disk, as before.
* **Saved between sessions.** The cache is written to disk in compressed form (lossless), so reopening a folder later doesn't have to read thousands of files again. Files are packed into 64 KB deflate blocks, grouped by file type. A dictionary trained on the project's own most frequent lines and identifiers primes the compressor; Sift keeps it only if it actually makes the cache smaller. On CPython's standard library (106 MB of source) the cache is about 20 MB, and loading it takes 0.25 s, against 1.9 s for reading the files themselves.
* **Bounded on disk.** Caches are stored in one fixed folder: `%LOCALAPPDATA%\Sift\Cache` on Windows, `~/Library/Caches/Sift` on macOS, `~/.cache/sift` on Linux. Each folder you search gets one cache file. When the total exceeds the limit (default **1 GB**), the least recently used ones are deleted.

**Settings** (the gear button, or **Ctrl+,**) turn the cache on or off, choose whether to preload when a folder is opened, and set the memory limit, the cache folder, the disk limit and the compression level. They also show current usage and let you clear the disk cache. **Search processes** sets how many worker processes run searches; *Auto* uses every core available to Sift.

## Command line

When run from source, the search engine is also available as a grep-style tool:

```
python sift.py --cli D:\code\MyGame "PlayerController" -i cs
python sift.py --cli . "TODO|FIXME" -r          # regex
python sift.py --cli . "Load" -c -w             # case-sensitive, whole word
python sift.py --cli . "Load" --cache           # load / build the saved file cache first
```

## Performance

Searching is built to stay fast on large trees:

* **Folders are pruned during the walk.** `node_modules`, `.git`, `bin/obj` and the like are never entered. Extension and size checks use the metadata `os.scandir` already returned, so they cost no extra disk calls.
* **A bytes-level prefilter runs before decoding.** Each file is read as raw bytes and checked with a C-speed substring test. Most files don't contain the query and are rejected without being decoded or split into lines. Regex queries get the same benefit when the pattern contains a fixed literal (e.g. `Find\w+\(` prefilters on `Find`).
* **Line numbers are computed only where matches are.** The pattern runs once over the whole file, and line numbers come from match offsets. Files are never split into a list of lines.
* **Real parallelism.** Files are scanned in batches by a pool of worker *processes*, one for every core Sift may use, so the work isn't serialized by Python's GIL. The pool starts while you're typing your first query and is reused by every search after it.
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

You need [Rust](https://rustup.rs) (cargo), the [.NET SDK](https://dotnet.microsoft.com/download) 8 or newer, and [NSIS 3](https://nsis.sourceforge.io) for the Windows installer. No virtual environment or Python is involved.

```
build.bat
```

That runs `cargo test --workspace` and `dotnet test app\Sift.sln -c Release`, then builds the engine (`cargo build --release` in `rust\`) and publishes the app self-contained for `win-x64`:

* `dist\app\win-x64\`: the folder build (`Sift.exe` plus `sift-engine.exe`) that the installer packages
* `dist\portable\`: a single-file `Sift.exe` with `sift-engine.exe` beside it (the app looks for the engine next to its exe first), also zipped as `dist\Sift-Portable.zip`
* `dist\Sift-Setup-<version>.exe`: the installer. This step is skipped if NSIS isn't installed.

Flags: `--test-only` runs the tests and stops, `--no-test` skips them, `--no-installer` skips NSIS. The version comes from the `VERSION` file. The installer script is `installer/sift.nsi`; `tools/make_nsis_filelist.ps1` generates its file list.

On Linux or macOS, `./build.sh` does the same for the current platform (`--test-only`, `--no-test`, `--rid <rid>`) and writes `dist/Sift-<rid>.tar.gz`.

**GitHub Actions:** the tests run on every push and pull request on Windows, Linux and macOS: `cargo fmt --check`, `cargo clippy -D warnings` and `cargo test` for the engine, `dotnet test` for the app, plus a legacy job for the old Python tests while that code is still in the tree. Builds and releases only run when started by hand: *Actions → Build → Run workflow*, or `gh workflow run build.yml`. Each run builds Windows (portable zip and installer), Linux and macOS (arm64), then publishes a release whose notes are the commit messages since the previous release. Cargo and NuGet are cached.

To regenerate the icon or the installer's wizard images, see `tools/make_icon.py` and `tools/make_installer_art.py`.

## Project layout

```
sift.py            entry point (kept tiny: worker processes re-import it)
engine.py          search engine: walking, filtering, matching. No dependencies.
cache.py           file cache: shared memory, compressed on-disk packs, trained dictionary
gui.py             Qt interface
highlight.py       syntax highlighting: lexers + One Dark Pro colors + lazy Qt highlighter
mdrender.py        Markdown to HTML for the rendered preview
tests/             engine, cache, highlighting and settings tests (python tools/run_tests.py)
sift.spec          PyInstaller build config
build.bat          one-step Windows build
build.sh           one-step Linux / macOS build
.github/workflows/ CI: tests on every push, manual builds + releases
assets/            icon + exe version metadata
installer/         NSIS installer script + wizard images
tools/             make_icon.py, make_installer_art.py, run_tests.py
```
