# Testing

Sift has three kinds of tests:

* Rust tests for the engine (`rust/`): `cargo test`, plus `fmt` and `clippy` checks.
* .NET tests for the app (`app/tests/Sift.App.Tests`): xUnit, including headless UI tests.
* Benchmarks for the engine (`rust/crates/sift-core/benches`): criterion.

`build.bat` and `build.sh` run the Rust and .NET tests before they build (see "Quick reference").
CI runs the same checks on every push and pull request (see "CI").

## Quick reference

| task | command |
|---|---|
| all Rust tests | `cd rust` then `cargo test --workspace` |
| all Rust tests, release mode (as `build.bat` runs them) | `cd rust` then `cargo test --workspace --release` |
| formatting check | `cd rust` then `cargo fmt --all --check` |
| lints (warnings are errors) | `cd rust` then `cargo clippy --workspace --all-targets -- -D warnings` |
| all .NET tests | `dotnet test app/Sift.sln -c Release` |
| Windows: tests only, then stop | `build.bat --test-only` |
| Linux / macOS: tests only, then stop | `./build.sh --test-only` |
| engine benchmarks | `cd rust` then `cargo bench -p sift-core` |

Run from the repository root unless a line says `cd rust`.

## 1. Rust tests

The workspace has two crates, `sift-core` (the library) and `sift-cli` (the `sift-engine` binary).
Run one suite with `cargo test -p <crate> --test <name>`, or one test by name, for example
`cargo test -p sift-core --test engine_integration cancel_flag_stops_search`.

### 1.1 `sift-core` unit tests

Inside the modules under `rust/crates/sift-core/src`. Each module with logic has tests next to the
code. Notable groups:

* `index/tests.rs`: index round trip (text and line numbers), dictionary order and lookups compared
  with a brute-force reference, long-word flagging, binary files, sorted file records, corrupt file
  rejection, incremental build equals full build, a trained dictionary makes chunk data smaller,
  common words get the smallest ids, commit and open, a cancelled build leaves no file.
* `cache_dir.rs`: root keys and index file names, sub-folder mapping, the disk LRU (oldest whole
  files are removed first, `touch` changes the order), a missing cache folder.
* `matcher.rs`, `plan.rs`, `tokenize.rs`, `decode.rs`, `hit.rs`, `postings.rs`, `chunk.rs`,
  `cache.rs`, `filters.rs`, `walk.rs`, `index/format.rs`: matching semantics, planner clauses and
  scores, word splitting, text decoding, result formatting, posting encodings, chunk splitting, the
  memory cache, file-type and skip rules, the directory walk, and the header layout.

### 1.2 `tests/engine_integration.rs`

The engine on real temporary folders. Covers:

* search results with case, whole word, regex and non-ASCII text;
* include and skip rules;
* freshness: a modified file, a file with the same size and a new time, a deleted file, a new file, a
  file added in a sub-folder search;
* no index yet (a search reads from disk and then builds one);
* the line limits, with exact counts, and a zero total limit;
* cancellation and query errors;
* Latin-1, UTF-16, binary files and byte-order marks;
* sub-folder searches sharing the parent's cache, index persistence across an engine restart,
  `persist: false`, `cache_enabled: false`;
* the memory limit, preloading order, searches during a preload;
* the disk limit (whole roots removed), a corrupt index (rebuilt), `clear_cache`;
* rebuilds that reuse unchanged files and still give exact results;
* default configuration values.

### 1.3 `tests/differential.rs` (property test)

Compares the indexed search with a brute-force scan over random trees, random queries (literal,
case, whole word, regex) and random chunk sizes. It also covers files that are stale, new or deleted
after the index was built. The main test is `index_equals_bruteforce`, written with `proptest`.
Hand-written regression cases follow it (word edges with non-ASCII text, punctuation-only queries,
regex edge cases, huge lines, CRLF, missing final newline).

**Raising the number of cases.** The count is fixed in the test source:

```rust
#![proptest_config(ProptestConfig { cases: 120, max_shrink_iters: 200, .. ProptestConfig::default() })]
```

(near the `proptest!` block in `rust/crates/sift-core/tests/differential.rs`). Change `cases: 120` to a
larger number to run more random cases. The `PROPTEST_CASES` environment variable does not change this
value, because the `cases` field is set explicitly. Failing cases are saved in
`differential.proptest-regressions`, which is committed and must stay in the repository.

### 1.4 `tests/protocol.rs`

Drives the `serve` protocol in-process, through in-memory reader and writer objects. Covers:

* the shapes of `open_folder`, `search`, `done`;
* every search ends with exactly one `done`, or with a query error and no `done`;
* `cancel` of a finished search is a no-op;
* an invalid regex gives a `query` error;
* unknown commands and bad lines give `protocol` errors;
* `status`, `configure`, `clear_cache`, `shutdown`;
* restarts, a changed file followed by the background update, a search before `open_folder`;
* cache disabled, `persist: false`, memory limit from `configure`;
* a search while loading, sub-folder open and search, a missing folder;
* stdout carries only JSON lines.

### 1.5 `sift-cli/tests/cli.rs`

Runs the real `sift-engine` binary as a child process. Covers exit codes for search (0 with matches,
1 without, 2 on error), `index` followed by `search` using the cache and `--json` output, and the
`serve` protocol over the child's stdin and stdout.

## 2. Benchmarks

`rust/crates/sift-core/benches/sift_bench.rs` uses criterion. It has one group `index` with `build`,
and one group `query` with eight queries: `rare_literal`, `common_word`, `substring`, `multi_token`,
`case_sensitive`, `whole_word`, `regex` and `non_word`.

```
cd rust
cargo bench -p sift-core
```

By default the corpus is synthetic: 1,500 generated C#-like files, created in a temporary folder.
To benchmark a real tree, set `SIFT_BENCH_ROOT` to its path:

```
PowerShell:  $env:SIFT_BENCH_ROOT = "D:\code\MyGame"; cargo bench -p sift-core
bash:        SIFT_BENCH_ROOT=/path/to/tree cargo bench -p sift-core
```

Results are written by criterion under `rust/target/criterion`. The numbers in
`docs/INDEX_FORMAT.md` section 6 come from a real tree on one machine. They are not reproducible
across machines.

For a breakdown of one search, set the environment variable `SIFT_TRACE` (to any value). The engine
then prints the time of each phase (walk, freshness, planning, task setup) to stderr.

## 3. .NET tests

Project: `app/tests/Sift.App.Tests` (xUnit, referenced from `app/Sift.sln`).

```
dotnet test app/Sift.sln -c Release
dotnet test app/tests/Sift.App.Tests -c Release --filter FullyQualifiedName~UiTests
```

The tests use fakes. `Support/Fakes.cs` provides a fake engine launcher and connection, and
`Support/Harness.cs` wires a `MainViewModel` to the fakes, with a temporary settings file and a fake
file system. No `sift-engine` process is started by these tests, so the engine does not have to be
built for them to run.

| file | covers |
|---|---|
| `ProtocolTests.cs` | request JSON matches the samples in `docs/DESIGN.md`; event parsing for every event; defaults for missing fields; unknown properties and events |
| `EngineClientTests.cs` | lazy start; unique ids; routing by id; terminal events; unsolicited events; unknown and garbage lines; `RequestAsync`; batches in order; `cancel`; a cancelled search still gets `done`; crash and restart (`Restarted` raised, pending requests fail with kind `engine`); broken pipe; missing binary; `shutdown`; engine path resolution order |
| `MainViewModelTests.cs` | the search, folder and filter flow; batching of results; status text; settings load and save; editor choice; clipboard and shell actions |
| `ModelTests.cs` | results model (rows, batches, expand and collapse, stepping); settings file (defaults, round trip, corrupt and messy values, default paths per system); editor detection and command lines; folder arguments; line-to-span mapping; file decoding (BOM, NUL bytes, Latin-1) |
| `HighlightTests.cs` | lexers and colours for each language; line state across lines |
| `LongLinePreviewTests.cs` | a line longer than the colouring limit is coloured only up to the limit; selecting a hit in minified JSON does not freeze (headless) |
| `MarkdownTests.cs` | Markdown model: headings, inline styles, lists and task lists, tables, quotes, rules and images, fenced code, source offsets, match ranges |
| `UiTests.cs` | headless UI: the window sends `open_folder` on start, results fill the list and the status bar, the preview switches between source and Markdown, Markdown links route, the rendered frame is not blank (headless) |

The headless tests use `[AvaloniaFact]` from `Avalonia.Headless.XUnit`. They run on Avalonia's
headless platform, so no window is shown.

## 4. Manual checks

No scripted checks exist for these. Check them by hand after a change to the UI or the installer:

* the installer: install, run the context menu entry on a folder, uninstall (with and without
  *Remove my settings*);
* the portable zip: unzip to a new folder and run `Sift.exe`;
* a large or minified file in the preview, and a Markdown file with a relative image.

## 5. CI

Two workflows in `.github/workflows`.

**`tests.yml`** runs on every push and every pull request (one run per branch at a time, newer pushes
cancel older runs):

* Job `rust` on Ubuntu, Windows and macOS: `cargo fmt --all --check`,
  `cargo clippy --workspace --all-targets -- -D warnings`, `cargo test --workspace`.
* Job `app` on Ubuntu, Windows and macOS: builds the engine (`cargo build --release`), then
  `dotnet test app/Sift.sln -c Release`.

**`build.yml`** runs only when started by hand (`workflow_dispatch`):

* Job `windows` on Windows: runs `cargo test --workspace --release` and `dotnet test`, installs NSIS
  with Chocolatey, then runs `build.bat --no-test`. It uploads the portable zip and the installer.
* Jobs `Linux` and `macOS` (Apple silicon) run `./build.sh --rid <rid>`. That script runs the tests
  before it builds, because `--no-test` is not passed.
* Job `release` creates a tag (for a manual run, `v<VERSION>-build.<run number>`) and a GitHub release
  with the uploaded files. The notes are the commit messages since the previous tag.

There is no Python test job in `tests.yml`. The Python tests belonged to the earlier Python version and are not run by CI.
