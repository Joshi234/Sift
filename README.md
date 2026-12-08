# Sift

Sift is a find-in-files tool for source trees. Point it at a folder, type a string, and it lists every
matching line grouped by file, with a live preview.

## Features

* Searches source and text files, with case, whole-word and regular-expression options.
* Keeps an index of each folder, so repeat searches are fast.
* Syntax-highlighted preview, and rendered Markdown.
* Opens a match in VS Code, Cursor, VSCodium, Notepad++, Sublime Text, Rider, IntelliJ IDEA, CLion, or the system default.
* Explorer right-click entry, **Search with Sift** (Windows installer).
* A command-line tool, `sift-engine`, with grep-style output and a JSON protocol.

Sift has two parts:

* **sift-engine** (`rust/`), the search engine, written in Rust. It keeps the index and runs searches.
* **Sift** (`app/`), the desktop app, written in C# with Avalonia. It shows results and the preview, and
  runs one engine process.

Sift reads only source and text files: `.cs`, `.json`, `.txt`, `.py`, `.ts`, `.xml`, `.yaml`, `.sql` and
about 170 other types. Compiled output (`.exe`, `.dll`, images, archives and so on) is never opened. A file
with a NUL byte near its start is treated as binary and skipped.

The earlier Python version is in the git history.

## Installing

**Windows installer (recommended).** Run `Sift-Setup-<version>.exe`. It installs for your Windows account only,
so no administrator rights are needed. The default folder is `%LOCALAPPDATA%\Programs\Sift`.

* **Explorer context menu** (on by default). It adds **Search with Sift** to the right-click menu of a folder,
  a drive, and the empty background of an open folder. Sift opens with that folder filled in and the cursor in
  the search box. On Windows 11 the entry is under **Show more options**.
* **Start menu shortcut** (on by default) and **Desktop shortcut** (off by default).

Running a newer installer over an existing install upgrades it and keeps these choices. To remove Sift, use
*Settings → Apps → Installed apps → Sift → Uninstall*. The uninstaller keeps your settings and index cache
unless you tick *Remove my settings*, which deletes both. Silent install and uninstall: `Sift-Setup-<version>.exe /S`
and `Uninstall.exe /S` in the install folder.

**Portable (Windows).** `Sift-Portable.zip` contains `Sift.exe` and `sift-engine.exe`. Unzip it into any folder,
keep the two files together, and run `Sift.exe`. Nothing is installed.

**Linux and macOS.** `build.sh` writes `dist/Sift-<rid>.tar.gz`, for example `dist/Sift-linux-x64.tar.gz`. It
contains `Sift` and `sift-engine`. Keep both in the same folder.

**From source.** You need Rust and the .NET 8 SDK:

```
cd rust
cargo build --release
cd ..
dotnet run --project app/src/Sift.App
```

`Sift.exe` accepts a folder and opens with it filled in. If you pass a file, Sift uses the folder that contains
it: `Sift.exe "D:\code\MyGame"`.

<details>
<summary><b>Where the app finds the engine</b></summary>

In this order: the `engine_path` entry in `settings.json`, the `SIFT_ENGINE` environment variable,
`sift-engine` in the same folder as the app, `rust/target/release` or `rust/target/debug` in a parent folder
(for development), then `PATH`.

</details>

**Editor extensions.** Each release also has Sift for your editor, with the engine bundled, so nothing else
needs to be installed:

* **VS Code** (and Cursor, VSCodium): `Sift-VSCode-<platform>-<version>.vsix` for `win32-x64`, `linux-x64` and
  `darwin-arm64`. Install with *Extensions → … → Install from VSIX* or
  `code --install-extension Sift-VSCode-win32-x64-<version>.vsix`. Sift appears in the activity bar;
  **Ctrl+Alt+F** (**Cmd+Alt+F**) searches, and folders get **Search with Sift** in the Explorer.
  See `extensions/vscode/README.md`.
* **Visual Studio 2022** and later: `Sift-VisualStudio-<version>.vsix`. Double-click it to install. Open it from
  *View → Other Windows → Sift Search*, *Tools → Sift Search*, **Ctrl+Shift+Alt+F**, or **Search with Sift** in
  Solution Explorer. See `extensions/visualstudio/README.md`.

Both keep one `sift-engine serve` process running, so the folder's index stays warm between searches.

## Using it

Type a folder in the **In** box and the text in the query box, then press Enter or click **Search**. Sift does
not search while you type. Results are grouped by file. Click a line to see it in the preview.

### Keyboard shortcuts

| Key | Action |
|---|---|
| **Enter** | Start the search (from the query, folder, Files or Skip field). In the results list, open the selected match |
| **Esc** | Stop a running search. Otherwise, if the query box has focus, clear the query |
| **↑ / ↓** | Move through results. The preview follows |
| **F8 / Shift+F8** | Next / previous match, across files |
| **F4**, **double-click**, or **Enter** on a result | Open the match in your editor at that line |
| **Ctrl+F** / **Ctrl+L** | Move to the query / folder field |
| **Alt+C** / **Alt+W** / **Alt+R** | Toggle match case / whole word / regular expression |
| **Ctrl+,** | Open Settings |
| **Right-click** a result | Open, open with the default app, show in Explorer, copy the path, relative path, path:line or line |

You can drag a folder onto the window. Dropping a file uses the folder that contains it. The folder box accepts
`~` and environment variables such as `%USERPROFILE%`.

**Files** narrows the search to some file types, for example `cs, json, txt`. You can also give exact file names
such as `Makefile`. Leave it empty for the built-in list of source and text types. Enter `*` to search every file
that is not binary.

**Skip** lists folder names that Sift never enters. Names match anywhere in the tree, ignoring case. The default
list is in the *Defaults* details below. Clear the field to search everything.

**Open in…** Sift finds the editors listed above and opens files at the line (and column). Pick one from the ▾ menu
next to the Open button. *System default* uses the Windows file association and does not go to the line. Your
choice, the folder, the filters, the toggles and the window layout are saved.

**Limits.** A search shows up to 1,000 lines per file and 50,000 lines in total. Past those limits every match is
still counted and every matching file is still listed, but the extra lines are not shown. A line longer than 400
characters is shown as a window around the match.

<details>
<summary><b>Defaults: Skip list and built-in file types</b></summary>

Skip: `.git .hg .svn .vs .vscode .idea node_modules bin obj packages __pycache__ .mypy_cache .pytest_cache .tox .venv venv env dist build out target .gradle .next .nuxt .cache coverage Library Temp Logs`.

The built-in file types include source, markup, data and text files, such as `c h cpp cs java js ts py go rs json
xml yaml sql md txt` and about 170 more, plus the names `Makefile`, `Dockerfile`, `README`, `LICENSE` and a few others.

</details>

## Preview

The preview shows the selected file, read from disk.

* **Syntax highlighting** covers C#, TypeScript and JavaScript (including JSX and TSX), HTML, XML, XAML and Razor,
  SQL, JSON, CSS, SCSS and Less, Python, YAML, INI and TOML, shell, PowerShell and batch, Markdown source, and a
  general C-family mode (C, C++, Java, Go, Rust, Kotlin, Swift, PHP, Dart and shader languages). Constructs that span
  lines, such as block comments and multi-line strings, are coloured correctly. The colours are One Dark Pro.
* Long lines are coloured only for their first 20,000 characters, so a minified file does not freeze the window.
  Files longer than 32 million characters are shown without colour.
* **Markdown** (`.md`, `.markdown`, `.mdx`) opens rendered: headings, lists, task lists, tables, block quotes,
  images (relative paths work), links (web links open in your browser) and fenced code. Search matches are
  highlighted, and the selected match is scrolled into view. **Preview / Source** switches views, and Sift remembers
  the choice.

## How searching works

Reading every file for every search is slow on a large tree. Sift keeps an **index** for each folder: a dictionary of
the words in the project. Each word points at the compressed pieces of text that contain it.

1. **Words.** A word is a run of letters, digits and underscores, lower-cased. `PlayerController.Update(x)` has the
   words `playercontroller`, `update` and `x`. Words longer than 64 bytes are not put in the dictionary.
2. **Pieces.** The text of each file is cut into pieces of about 16 KiB, at line breaks. Each piece is compressed on
   its own, so one piece can be read without the others.
3. **A search.** The query's words are looked up in the dictionary. Only the pieces that contain them are decompressed
   and checked with the full matcher. Every other piece is skipped. The matcher makes the final decision, so the
   results are exact.
4. **Queries the dictionary cannot help with.** A query with no letters, digits or underscores (such as `->` or `{`),
   and a regular expression with no required literal text, are checked against every piece.
5. **No index yet.** Sift reads the files from disk, then builds the index for the next search.
6. **Freshness.** Before each search Sift walks the folder and compares each file's size and last-modified time with
   the index. Changed and new files are read from disk for that search, and the index is updated afterwards. Deleted
   files are dropped.

```
 query "Player"
     |
     v
 dictionary:  player -> pieces 12, 40, 977, ...
     |
     v
 only those pieces: decompress -> match -> line numbers -> results
     ^
     |  before each search: walk the folder; changed or new files are read from disk
```

Step 6 runs on every search. It takes time in proportion to the number of files. See *Performance*.

## File cache

* **In memory.** When a folder is opened, Sift loads its index and decompressed text into memory, while you are still
  typing. The memory limit (default **2048 MB**) caps this. Files beyond the limit are decompressed from disk on
  demand. Searches do not wait for loading.
* **Everything read is kept.** Each file Sift reads is saved in the index for its folder. A sub-folder search uses the
  index of the folder above it.
* **Changes are picked up.** A file whose size or last-modified time changed is read again and the index is updated.
  A change that keeps both the size and the time is not detected. The earlier Python version had the same limit.
* **Saved between sessions.** Indexes are written in compressed, lossless form, so reopening a folder does not read every
  file again.
* **Bounded on disk.** Each searched folder has one index file. When the cache folder is over the disk limit (default
  **1024 MB**), the least recently used index files are deleted.

Locations:

| | Settings | Index cache |
|---|---|---|
| Windows | `%APPDATA%\Sift\settings.json` | `%LOCALAPPDATA%\Sift\Index` |
| macOS | `~/Library/Application Support/Sift/settings.json` | `~/Library/Caches/Sift/Index` |
| Linux | `~/.config/sift/settings.json` | `~/.cache/sift/index` |

<details>
<summary><b>Cache settings (Ctrl+,)</b></summary>

| Setting | Default | Notes |
|---|---|---|
| Search threads | 0 (auto) | 0 uses every core |
| Enable file cache | on | off: every search reads files from disk and nothing is saved |
| Preload when a folder is opened | on | loads the index into memory on open |
| Memory limit | 2048 MB | 64 to 65536 MB |
| Keep cache on disk between sessions | on | off: indexes live in memory and are lost when Sift closes |
| Cache folder | default | Browse or Reset. Used only while the cache is kept on disk |
| Disk cache limit | 1024 MB | 16 to 1048576 MB |
| Compression level | 3 | 1 (fastest to write) to 19 (smallest on disk) |

The dialog shows current cache use. **Clear disk cache** deletes all saved indexes.

</details>

## Command line

`sift-engine` is in the installer and portable build (`sift-engine.exe` on Windows, `sift-engine` elsewhere).

```
sift-engine search D:\code\MyGame "PlayerController" -i cs
sift-engine search D:\code\MyGame "TODO|FIXME" -r
sift-engine search D:\code\MyGame "Load" -c -w
sift-engine index D:\code\MyGame
```

Plain output is one line per match, `path:line:col: text`, with the path relative to the root. A summary goes to stderr.

**Exit codes for `search`:** 0 = at least one match, 1 = no matches, 2 = error (bad query, missing folder).

<details>
<summary><b>Full options for search, index and serve</b></summary>

```
sift-engine search <root> <query> [-c] [-w] [-r] [-i <list>] [--skip <list>] [--json]
                   [--max-per-file N] [--max-total N] [--cache-dir DIR]
                   [--no-index] [--no-update] [--build] [-j N]

sift-engine index <root> [-i <list>] [--skip <list>] [--cache-dir DIR] [--level N] [--force] [--json] [-j N]

sift-engine serve [--cache-dir DIR]
```

| Option | Meaning |
|---|---|
| `-c`, `--case` | match case |
| `-w`, `--word` | whole word |
| `-r`, `--regex` | the query is a regular expression |
| `-i`, `--include` | file types or names, such as `cs,json`. Default: built-in list. `*` = every non-binary file |
| `--skip` | folder names to skip. Default: built-in list. `""` = skip nothing |
| `--json` | JSON lines: the same `files` and `done` events as `serve` |
| `--max-per-file`, `--max-total` | line limits (default 1000 and 50000) |
| `--cache-dir` | cache folder (default: the per-user folder) |
| `--no-index` | read files from disk, ignoring the index. Nothing is saved |
| `--no-update` | do not update the index after the search |
| `--build` | build an index if the folder has none. Without it, a one-off search creates none |
| `-j`, `--threads` | worker threads (0 = one per core) |

`index` builds or updates a folder's index and prints its size, word count and piece count. `--force` deletes the
existing index first. Exit code 0 on success, 2 on error.

`serve` runs the JSON-lines protocol on stdin and stdout, which the app uses. See `docs/PROTOCOL.md`. Exit code 0
when stdin closes or after `shutdown`.

Set `SIFT_TRACE` (to any value) to print the time of each search phase to stderr.

</details>

## Performance

Measured on Windows 11, 24 logical cores, NVMe disk, warm OS file cache. Corpus: the Rust package cache
(`~/.cargo/registry/src`), 18,844 text files, 561 MB of text. Release build.

* Index build: 1.9 s. 47,991 pieces, 1,156,747 distinct words. The index is 153.1 MB on disk, 27.3 % of the raw text.

Query time of a one-off `sift-engine` process, warm cache, in milliseconds. "Naive" is the same matcher over a parallel
read of every file.

| Query | Indexed | Naive | Hits |
|---|---:|---:|---:|
| rare literal (`zzqxv_unlikely_ident`) | 171 | 409 | 0 |
| rare identifier (`CreateFileMappingW`) | 175 | 418 | 26 |
| common word (`value`, 100k cap) | 283 | 443 | 100,000 |
| mid-word substring (`ompute_hash`) | 180 | 424 | 143 |
| multi-token (`foo.bar(`) | 166 | 420 | 0 |
| case-sensitive (`-c HashMap`) | 171 | 413 | 4,286 |
| whole word (`-w widget`) | 159 | 413 | 26 |
| regex `Find\w+\(\d+\)` | 194 | 408 | 28 |
| regex `fn\s+\w+\s*\(` (50k cap) | 434 | 443 | 50,000 |
| non-word `->` (100k cap) | 374 | 437 | 100,000 |

A one-off process spends about 90 ms on start-up and the freshness walk. In the app, with the engine already running,
a rare literal took 82 ms: 70 ms for the walk, 5 ms for the freshness check, 2 ms for planning, and about 5 ms to check
958 of the 47,991 pieces.

* The freshness walk is the floor for selective queries. Most of the time is spent walking the folder, not in the index.
* On this corpus the index is about 2.4 times faster than a parallel full read. The gap should be larger with a cold disk,
  fewer cores or a bigger tree. Those were not measured.
* Common queries gain little, since they match most pieces. The speed-up was about 1.6 times for `value` and about 1.0
  for the regex `fn\s+\w+\s*\(`.
* Not measured: cold-disk numbers, and a comparison with the earlier Python version.

Benchmarks: `cargo bench -p sift-core`, see `docs/TESTING.md`.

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

**GitHub Actions:** the tests run on every push and pull request on Windows, Linux and macOS: `cargo fmt --check`, `cargo clippy -D warnings` and `cargo test` for the engine, `dotnet test` for the app. Builds and releases only run when started by hand: *Actions → Build → Run workflow*, or `gh workflow run build.yml`. Each run builds Windows (portable zip and installer), Linux and macOS (arm64), then publishes a release whose notes are the commit messages since the previous release. Cargo and NuGet are cached.

The icon (`assets/sift.ico`) and the installer's wizard images (`installer/*.bmp`) are checked in; the scripts that generated them are in the git history.


## Project layout

<details>
<summary><b>Repository tree</b></summary>

```
README.md              this file
VERSION                version number, read by build.bat, build.sh and the CI
build.bat              Windows build: tests, engine, app, portable zip, installer
build.sh               Linux and macOS build: tests, engine, app, tar.gz
app/
  Sift.sln
  src/Sift.App/        the app: Engine, Protocol, Models, Services, ViewModels, Views, Markdown,
                       Highlighting, Theme
  tests/Sift.App.Tests/  xUnit tests, including headless UI tests
  README.md            app build and test notes
rust/
  Cargo.toml           workspace
  crates/sift-core/    engine library: walk, filters, index, planner, matcher, cache, protocol server
    benches/           criterion benchmarks
    tests/             engine, differential and protocol tests
  crates/sift-cli/     sift-engine binary: search, index, serve
    tests/             command-line tests
docs/                  DESIGN.md, INDEX_FORMAT.md, ARCHITECTURE.md, PROTOCOL.md, TESTING.md
extensions/
  vscode/              VS Code extension (TypeScript), drives sift-engine serve
  visualstudio/        Visual Studio extension (C#, VSSDK), drives sift-engine serve
installer/             NSIS installer script and wizard images
assets/                icon and version information for the executable
tools/                 make_nsis_filelist.ps1 (lists the installer's files)
.github/workflows/     tests.yml (every push and pull request), build.yml (manual build and release,
                       including both editor extensions)
```

</details>

## Documentation

* [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md): components, data flow, index and query pipelines, memory rules.
* [docs/PROTOCOL.md](docs/PROTOCOL.md): every request and event of the `serve` protocol.
* [docs/DESIGN.md](docs/DESIGN.md): the contract between the engine and the app, and the design decisions.
* [docs/INDEX_FORMAT.md](docs/INDEX_FORMAT.md): the on-disk index format, the planner, and measurements.
* [docs/TESTING.md](docs/TESTING.md): how to run tests and benchmarks, and what CI runs.
* [app/README.md](app/README.md): building and testing the app.
