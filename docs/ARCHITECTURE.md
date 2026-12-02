# Architecture

Sift has two programs that talk over a pipe:

* **sift-engine** (`rust/`): a Rust search engine. It reads folders, builds and keeps the index,
  and runs searches.
* **Sift** (`app/src/Sift.App`): a C# desktop app on Avalonia. It shows the results and the
  preview, and runs the engine as a child process.

The rules both sides follow are in `docs/DESIGN.md`. The on-disk index is described in
`docs/INDEX_FORMAT.md`. The messages between the two are in `docs/PROTOCOL.md`.

## 1. Components and process model

```
 +------------------------------+  stdin: one JSON request per line   +------------------------+
 | Sift.exe (.NET 8, Avalonia)  | ----------------------------------> | sift-engine serve      |
 |  UI thread, EngineClient,    |                                     |  Engine (sift-core)    |
 |  view models, preview        | <---------------------------------- |  worker threads        |
 +------------------------------+  stdout: one event per line         +-----------+------------+
          |                                                                        |
          | reads the file itself                                    reads folder  | reads and writes
          v                                                                        v
   the selected file                                              source folder   cache folder (*.sidx)
                                                                  (read-only)     %LOCALAPPDATA%\Sift\Index
```

* The app starts `sift-engine serve` lazily, on the first request, and keeps the process. One
  engine serves every search of the session.
* Requests carry an integer `id`. Events carry the `id` of the request they belong to. Events with
  `id: null` come from background index updates.
* If the engine exits, pending requests fail with a client-side `error` of kind `engine`. The
  next request starts a new process. The app then re-sends its settings and the folder
  (`MainViewModel.OnEngineRestarted`).
* On shutdown the app sends `shutdown`, waits a short grace period, then kills the process.
* The preview does not go through the engine. The app reads the selected file from disk itself.

## 2. Engine modules

All engine code is in `rust/crates/sift-core/src`. `sift-cli/src/main.rs` is the command-line front
end and the `serve` entry point. The library is also used by the tests and benchmarks.

* **`lib.rs`**: crate root. Re-exports `Engine`, `Config`, `QuerySpec`, `SearchParams`, `Summary`,
  `FileFilter`, `Error`.
* **`engine.rs`**: the stateful part. Keeps one `RootState` per cached folder, maps and loads
  indexes, decides which cached root serves a folder (`resolve`), runs searches, runs index
  updates (serialised per root, with a pending slot for requests that arrive during an update),
  preloads chunks into memory, and handles `status`, `configure` and `clear_cache`.
* **`search.rs`**: one search. Walks the folder, checks freshness against the index, asks the
  planner for candidate chunks, scans them in parallel (rayon), reads stale and new files from
  disk, applies the line limits, and passes results to the caller in batches.
* **`plan.rs`**: turns a query into clauses of alternative literals, looks them up in the
  dictionary, and returns the candidate chunks. Returns nothing when no word is usable, which makes
  the search scan every chunk.
* **`matcher.rs`**: the matcher. Works line by line. Literals use a fast substring search (memchr);
  regular expressions use the `regex` crate. Implements case, whole-word and regex semantics.
* **`tokenize.rs`**: splits text into words. A word is a run of `[A-Za-z0-9_]` bytes or a run of
  non-ASCII bytes, lower-cased with ASCII rules. Words longer than 64 bytes are not indexed.
* **`chunk.rs`**: cuts decoded text into chunks of at most 16 KiB, on line boundaries. A longer
  line becomes its own chunk.
* **`decode.rs`**: bytes to text. Handles UTF-8 and UTF-16 byte-order marks, detects UTF-16 without
  a mark, decodes UTF-8 with replacement characters and falls back to Latin-1 when more than 1 %
  of the bytes are invalid. A NUL byte in the first 8 KiB marks a file as binary.
* **`walk.rs`**: parallel directory walk (rayon). Does not enter skipped folders, filters files by
  name and size (files over 32 MiB are not read), does not follow symbolic links, and returns the
  files sorted by relative path.
* **`filters.rs`**: file-type lists (`DEFAULT_EXTENSIONS`, `DEFAULT_FILENAMES`, `BINARY_EXTENSIONS`),
  the default skip list, and `FileFilter`, which parses the Files and Skip strings. `union` builds
  the filter that covers everything an index has been asked for.
* **`hit.rs`**: the result types (`FileResult`, `Hit`) and the formatting of a matching line
  (indentation removal, 400-character window, UTF-16 columns and spans).
* **`postings.rs`**: variable-length integers, bit sets, and the two posting-list encodings (a
  delta list, or a bitmap when a word is in more than about one chunk in eight).
* **`index/format.rs`**: constants, header and record layouts, the FNV-1a hash, and checksums for
  the `.sidx` format.
* **`index/build.rs`**: writes an index. Reads and decodes files (or copies them from the old index),
  tokenises, ranks the dictionary by frequency, trains the zstd dictionary, compresses the chunks,
  encodes postings, builds the FST, and writes the file.
* **`index/read.rs`**: reads an index. Memory-maps the file, looks words up (exact and prefix through
  the FST, suffix and substring by scanning the token blob), reads postings, and decompresses single
  chunks with a `ChunkReader`.
* **`index/tests.rs`**: unit tests for the index (round trip, corruption, incremental build).
* **`cache.rs`**: `ChunkCache`, the in-memory cache of decompressed chunks. Bounded by a byte budget
  (`memory_limit_mb`), split into 16 shards, evicted with a second-chance (clock) rule.
* **`cache_dir.rs`**: the default cache folder for each system, the root key and the `.sidx` file
  name for a folder, sub-folder mapping (`relative_under`), total cache size, and the disk LRU
  (`enforce_disk_limit`).
* **`server.rs`**: the `serve` protocol. Parses requests, runs each search on its own worker thread,
  routes every event through one channel to a single writer thread, and tracks the current search so
  that a new search or `cancel` can stop it.
* **`error.rs`**: the error type. Its `kind()` gives the protocol's `kind` field (`query`, `io`,
  `index`, `internal`).

## 3. Index build pipeline

Used by `open_folder`, by background updates after a search, and by `sift-engine index`.

1. **Walk.** Find every file that passes the filters. Each file has a relative path, a size and a
   modification time.
2. **Reuse or read.** For each file: if the old index has the same size and modification time, the
   text is copied from the old index. Otherwise the file is read from disk. Files outside the scope
   of an update (a sub-folder search) are carried over unchanged.
3. **Decode and classify.** Decode the bytes (`decode.rs`). A binary or unreadable file is recorded
   with the binary flag and has no chunks.
4. **Chunk and tokenise.** Cut the text into chunks of at most 16 KiB (`chunk.rs`). Split each chunk
   into words (`tokenize.rs`). A chunk containing a word longer than 64 bytes gets the long-chunk
   flag.
5. **Rank the dictionary.** Every distinct word gets an id. Ids are ranks by document frequency, so
   the most common word has id 0.
6. **Train the dictionary.** Train a zstd dictionary on samples of the chunks (at most 8 MiB, 110 KiB
   dictionary). If the samples are too few, no dictionary is used.
7. **Compress.** Compress each chunk as its own zstd frame with the dictionary. Each frame can be
   decoded alone. When the new dictionary is identical to the old one, unchanged chunks are copied as
   compressed frames without being decompressed again.
8. **Postings.** Write each word's sorted list of chunk ids, as a delta list or a bitmap.
9. **Write.** Write the sections (meta, file records, chunk records, token table, FST, postings,
   zstd dictionary, chunk data) to a temporary file. Rename it over the index file, then memory-map the new file. On Windows
   the old mapping is dropped first, because a mapped file cannot be replaced there.
10. **Trim the cache.** Delete the oldest index files (whole roots) while the cache folder is over
    its disk limit. The root just written is never deleted.

## 4. Query pipeline

Used by every search that has an index. The search runs on the engine's thread pool.

```
 query "Player" (case-insensitive)
        |
        v
 [tokenise query]  -->  "player": one word, no word edges (matches inside a longer word)
        |
        v
 [dictionary lookup]  exact / prefix / suffix / substring, depending on the query's edges
        |                 matching words  ->  their postings (chunk ids)
        v
 [candidate chunks]   intersection over the query's clauses, union over alternatives
        |             plus long-word chunks when the lookup is not exact
        v
 [freshness walk]    every file: same size and mtime as the index?  stale / new -> disk list
        |             candidate chunks of fresh files only
        v
 [decompress]        chunk cache first; otherwise read and decompress the frame (parallel)
        |
        v
 [verify]            real matcher, line by line, on the decompressed text
        |             line number = first_line of the chunk + newlines before the match
        v
 [stream]            per file: hits (capped), counts; batches of about 20 ms or 200 files
        |
        v
 files events  -->  done event (plan, candidates, stale, walked, ...)
```

Steps in more detail:

1. **Parse and plan.** `plan::needs` turns the query into clauses. A literal query with ASCII text,
   or with case matching on, becomes one clause with one alternative. Other literals and all regexes
   go through `regex-syntax`, which finds literals that every match must contain. Each such literal
   becomes a clause or an alternative within one. If nothing usable is found, the plan is empty.
2. **Dictionary lookup.** Each alternative is split into words. A word in the middle of the query
   must match a dictionary word exactly. A word at the start may match as a suffix of a dictionary
   word, and a word at the end as a prefix. A query that is a single word matches anywhere inside a
   dictionary word. Whole-word queries pin the word edges.
3. **Candidates.** The postings of the matching words are combined: unions within a clause,
   intersection across clauses. Chunks that contain long words are always added when the lookup is
   not exact, because the dictionary does not hold those words.
4. **No candidates available.** If no word is usable (for example `->`, `{`, or a regex with no
   literal), the planner returns nothing and every chunk of every fresh, non-binary file is checked.
   This is plan `scan`.
5. **Freshness.** Done in the same step as the walk. Each walked file is compared with its index
   record. Files that match are fresh and use their index chunks. Files that differ or are not in the
   index are stale and are read from disk. Indexed files in scope that were not walked are counted as
   missing and are removed at the next update.
6. **Decompress.** Each candidate chunk is looked up in the in-memory chunk cache. On a miss it is
   read from the memory-mapped index, decompressed with the shared dictionary, and put in the cache.
7. **Verify.** The matcher runs on each chunk's text. Matches are counted for every line. Spans and
   the first column are recorded for lines that are sent, up to the per-file cap and the global
   budget.
8. **Stream.** Each file's result is sent to the collector thread, which forwards batches to the
   caller. The engine sends the `files` events and then the `done` event.

Without an index (`plan: disk`), the stale and new path is the only path: every walked file is read
from disk and checked.

Because the planner only ever narrows the candidates, the result is exact: the matcher decides each
match. A bug in the planner could only cause a missed match, which is why the differential test
compares indexed results with a brute-force scan (see `docs/TESTING.md`).

## 5. Freshness and incremental update

Every search walks the folder again. That walk is the fixed cost of every search. On the measured
corpus it takes most of the time for selective queries (see the Performance section of the README).

After a search, if any file was stale, new or missing, or if there is no index, the engine schedules
an update of the cached root. The update:

* re-reads changed and new files from disk;
* copies unchanged files from the old index;
* drops deleted files;
* writes a new index file and swaps it in.

The update runs on the search's worker thread after `done` has been sent, so the search itself is not
held up. Events from it carry `id: null`.

Updates for one root are serialised. If an update is already running, the new request is stored and
run after the current one finishes. If the new request covers a different scope, the scope is widened
to the whole root.

## 6. Caching and memory

Rules (from `docs/DESIGN.md`, implemented in `engine.rs`, `cache.rs` and `cache_dir.rs`):

* **Everything read is saved.** A file read from disk for a search, for an update, or during an
  `open_folder` ends up in the root's index. Only the disk LRU removes data, and it removes whole
  roots.
* **One index per root.** A search of a sub-folder of a cached root uses that root's index. No second
  copy is made. The sub-folder's freshness walk covers only the sub-folder.
* **Loaded when the folder is opened.** `open_folder` maps the index and starts a preload on a separate
  thread pool (at least two threads, and one quarter of the cores). The preload decompresses chunks
  into the memory cache, files that pass the current filters first, until the memory budget is full.
  Chunks that do not fit stay compressed on disk and are decompressed on demand.
* **Searches never wait for the preload.** A search uses whatever is in the cache and decompresses
  the rest.
* **The memory budget is for decompressed chunks only.** The memory-mapped index is held by the operating
  system's page cache and is not counted in `memory_limit_mb`.
* **Preload is cancelled by a newer generation.** Starting a new preload, replacing an index, or
  forgetting the roots increments a generation counter. An older preload stops at its next check.
* **Damaged indexes are removed.** If an index file cannot be opened (damaged, truncated, or from another
  version), the engine deletes it and rebuilds it.
* **Disk LRU.** `touch` marks an index as used when it is opened. After a build, the engine deletes the
  oldest index files (whole roots) while the folder is over the limit. The root just written is kept.
  Temporary `tmp*` files older than an hour are also removed.
* **Switches.** `cache_enabled: false` makes searches read from disk and nothing is built or kept.
  `persist: false` keeps indexes in memory only (a `Vec<u8>` instead of a file). `preload: false`
  disables the preload.

## 7. Frontend structure

Paths are relative to `app/src/Sift.App`.

* **`Program.cs`, `App.axaml(.cs)`**: startup. Reads the settings file, creates the engine client,
  opens the main window with the folder given on the command line (a folder, or the folder that
  contains a file).
* **`Protocol/`**: the message types (`Messages.cs`: one record per request and event) and the JSON
  reader and writer (`ProtocolJson.cs`, source-generated serializers). An unknown event name becomes
  `UnknownEvent` and is ignored by consumers.
* **`Engine/`**: `EngineClient` owns the connection. It assigns request ids, writes each request as one
  line, reads events on a reader thread, routes each event to the handler registered for its id,
  forwards `id: null` events to `Unsolicited`, handles crashes and restarts, and performs shutdown.
  `ProcessEngineLauncher.cs` finds the engine binary (in order: `engine_path` setting, `SIFT_ENGINE`,
  next to the app, `rust/target/{release,debug}` in a parent folder, `PATH`) and starts `serve` with
  UTF-8 redirected stdio.
* **`Models/`**: data and rules without UI. `AppSettings.cs` holds the settings record, `CacheSettings`
  and `SettingsStore` (reads and writes `settings.json`, tolerates bad values). `ResultsModel.cs` holds
  the grouped results (files and their matching lines, flattened into one list). `Editors.cs` detects
  installed editors and builds their command lines. `Formatting.cs` holds small helpers (for example
  the folder from the command-line arguments).
* **`ViewModels/`**: `MainViewModel` (search, folder, filters, toggles, batching of engine events,
  editor and clipboard actions, settings), `PreviewViewModel` (the selected file, its lines, its
  lexer, its match positions), `SettingsViewModel` (the settings dialog).
* **`Services/`**: small adapters. `Services.cs` reads and decodes the preview file (`FileText`),
  maps hits to line ranges (`HighlightMapper`), and defines the interfaces for the UI scheduler,
  clipboard and folder checks. `AvaloniaServices.cs` implements them with Avalonia.
* **`Highlighting/`**: syntax highlighting without a third-party grammar. `Languages.cs` maps file names
  and extensions to lexers (C#, TypeScript/JavaScript, SQL, Python, C-like, JSON, CSS, YAML, INI/TOML,
  shell, Markdown, HTML/XML/XAML, Razor). `Lexers.cs` holds the regex-based lexer engine and the colour
  tables. `LineStates.cs` keeps the lexer state at the start of each line, so lines are coloured lazily
  as they scroll into view. It colours at most 20,000 characters of a line.
* **`Markdown/`**: `MarkdownModel.cs` parses Markdown with Markdig (advanced extensions) into a block
  model: headings, lists, task lists, tables, quotes, images, code blocks, with source offsets for
  matches.
* **`Theme/Palette.cs`**: the One Dark Pro colours.
* **`Views/`**: Avalonia controls. `MainWindow.axaml(.cs)` (layout, keyboard handling, context menu,
  drag and drop, folder picker), `ResultRowView.cs` (one result row), `PreviewController.cs` (switches
  between the source editor, the Markdown view and the message pane, and draws match backgrounds),
  `MarkdownView.cs` (builds the rendered Markdown controls, routes links, scrolls to the selected
  match), `SettingsWindow.axaml(.cs)` (the settings dialog).

### 7.1 How results are batched and shown

1. The engine sends `files` events about every 20 ms or every 200 files.
2. The reader thread parses each line and queues the event. It does not touch the UI.
3. The UI side drains the queue on a timer about every 30 ms. Consecutive `files` events are merged
   into one update of the results list.
4. `ResultsModel` creates the rows for each file once: one header row and one row per sent hit.
   Rows are kept in a flat list, so the list control sees one collection.
5. The results are a `ListBox` over that flat list. Avalonia's default panel realises only the rows
   that are visible, so the cost of a large result set is paid for what is on screen.

Selection is kept by row object, so a result stays selected while batches arrive.

### 7.2 How the preview is shown

When a row is selected, the app reads the whole file from disk (`FileText.Read`), decodes it, and
shows it in an AvaloniaEdit editor with the lexer from `Languages`. Highlighting is off for text above
32 million characters. Markdown files open in `MarkdownView` by default. The Preview and Source buttons
switch views, and the choice is saved in the settings.

## 8. Tests

Summary only. See `docs/TESTING.md` for commands and what each suite covers.

* Rust: unit tests in each module, engine integration tests, a differential test of indexed search
  against a brute-force scan, protocol tests that drive `server.rs` in-process, and command-line tests
  that run the binary.
* .NET: xUnit tests for the protocol, the engine client (with a fake launcher), the view models, the
  highlighter and the Markdown model, and headless Avalonia UI tests.
